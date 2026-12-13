using Paneless.App.Localization;
using Paneless.App.Platform;
using Paneless.App.ViewModels;
using Paneless.Core;

namespace Paneless.App.Views;

public partial class MainWindow
{
    void StartMirrorAndCameraTracking()
    {
            // Remember where windows are (cameras, mirrors, second screens), so disconnects reopen in place.
            if (_services?.Mirrors is { } mm)
            {
                if (OperatingSystem.IsWindows())
                {
                    var track = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                    track.Tick += (_, _) =>
                    {
                        if (!OperatingSystem.IsWindows()) return;
                        foreach (var s in mm.Sessions.Where(x => x.Kind is SessionKind.Camera or SessionKind.Mirror or SessionKind.Screen))
                        {
                            try { s.Process.Refresh(); } catch { continue; }
                            if (s.Process.MainWindowHandle is var h and not 0 && !Platform.Win32.IsIconic(h) && !Platform.Win32.IsZoomed(h)
                                && Platform.Win32.ClientBounds(h) is { } c && c.Right - c.Left > 100 && c.Bottom - c.Top > 100)
                                mm.LastWindow[s] = (c.Left, c.Top, c.Right - c.Left, c.Bottom - c.Top);
                        }
                    };
                    track.Start();
                }

                // Follow how the phone is held: prefer instant helper sensor events while a camera window is open
                // (automatically unregistered when the camera closes so idle battery stays 0%), with dumpsys fallback.
                var asking = new HashSet<MirrorSession>();
                var pending = new Dictionary<MirrorSession, (int Turn, int Seen)>();
                var camWatched = new HashSet<string>();
                var camOrient = new Dictionary<string, (int? Back, int? Front)>();
                if (_services.Helpers != null)
                {
                    _services.Helpers.EventReceived += ev =>
                    {
                        if (ev.Name != "orientation") return;
                        var rot = ev.Data["rotation"]?.GetValue<int>() ?? -1;
                        if (rot is < 0 or > 3) return;
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (!camOrient.TryGetValue(ev.Serial, out var orient)) return;
                            foreach (var cam in mm.Sessions.Where(x => x.Kind == SessionKind.Camera && x.Serial == ev.Serial))
                            {
                                if (DateTime.UtcNow - cam.Started < TimeSpan.FromSeconds(2)) continue;
                                var front = MirrorManager.IsFrontCamera(cam);
                                var sensor = front ? orient.Front : orient.Back;
                                if (sensor is not { } s) continue;
                                var deg = rot * 90;
                                var turn = front ? (s + deg) % 360 : (s - deg + 360) % 360;
                                if (turn != MirrorManager.TurnOf(cam))
                                    _ = Task.Run(() => mm.TurnCamera(cam, turn));
                            }
                        });
                    };
                }
                var follow = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                follow.Tick += (_, _) =>
                {
                    var activeCamSerials = mm.Sessions.Where(x => x.Kind == SessionKind.Camera).Select(x => x.Serial).ToHashSet();
                    // Immediately stop sensor listener when camera windows close (zero idle battery drain).
                    foreach (var old in camWatched.Where(s => !activeCamSerials.Contains(s)).ToList())
                    {
                        camWatched.Remove(old);
                        if (_services.Helpers?.TryGet(old) is { } h && h.Supports("camera_watch"))
                            _ = Task.Run(async () => { try { await h.WatchCameraOrientationAsync(false); } catch { } });
                    }
                    foreach (var cam in mm.Sessions.Where(x => x.Kind == SessionKind.Camera))
                    {
                        if (_services.Helpers != null && !camWatched.Contains(cam.Serial))
                        {
                            camWatched.Add(cam.Serial);
                            var s = cam.Serial;
                            _ = Task.Run(async () =>
                            {
                                var h = await _services.Helpers.GetOrStartAsync(s);
                                if (h == null || !h.Supports("camera_watch")) { Avalonia.Threading.Dispatcher.UIThread.Post(() => camWatched.Remove(s)); return; }
                                var o = await h.GetCameraOrientationsAsync();
                                if (o != null) Avalonia.Threading.Dispatcher.UIThread.Post(() => camOrient[s] = o.Value);
                                await h.WatchCameraOrientationAsync(true);
                            });
                        }
                        if (camOrient.ContainsKey(cam.Serial)) continue; // handled live via push events
                        if (asking.Contains(cam) || DateTime.UtcNow - cam.Started < TimeSpan.FromSeconds(3) || _services.Adb is not { } adb) continue;
                        asking.Add(cam);
                        _ = Task.Run(async () =>
                        {
                            int? turn = null;
                            try { turn = await adb.GetCameraUprightTurnAsync(cam.Serial, MirrorManager.IsFrontCamera(cam)); } catch { }
                            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                            {
                                asking.Remove(cam);
                                if (turn is not { } t || !cam.IsRunning || t == MirrorManager.TurnOf(cam)) { pending.Remove(cam); return; }
                                var seen = pending.TryGetValue(cam, out var p) && p.Turn == t ? p.Seen + 1 : 1;
                                pending[cam] = (t, seen);
                                if (seen < 2) return;
                                pending.Remove(cam);
                                _ = Task.Run(() => mm.TurnCamera(cam, t));   // waits for the old window to close: not on the UI thread
                            });
                        });
                    }
                };
                follow.Start();
                // When the camera reopens (the device was just turned), turn the picture for the new way it's held.
                mm.CameraTurn = (serial, front) => _services.Adb?.GetCameraUprightTurnAsync(serial, front).GetAwaiter().GetResult();
                mm.Reopened += (_, next) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    Vm?.Report(Loc.F("{0}: reopened, turned to match how the phone is held.", next.Name), StatusKind.Info));
            }
    }

    /// <summary>Remote app windows: on Windows, give each its own icon and taskbar button and remember window placement;
    /// across Windows and Linux, handle live reopen on setting changes and desktop-mode fullscreen enforcement.</summary>
    void TrackRemoteApps(MainViewModel vm)
    {
        var open = new Dictionary<MirrorSession, (RemoteApp App, int Dressed, bool FullscreenEnsured)>();
        var reopening = new HashSet<string>();
        var pendingReopen = new Dictionary<string, bool>();
        vm.RemoteAppClientLimit = () => OperatingSystem.IsWindows() ? Platform.Win32.WorkAreaClientLimit(TryGetPlatformHandle()?.Handle ?? 0) : null;
        vm.RemoteAppStarted = (session, app) =>
        {
            open[session] = (app, 0, false);
            RemoteApps?.UpdateStates();
        };
        if (RemoteApps != null)
            RemoteApps.ReopenLiveWindowAsync = async (app, applyConfiguredShape) =>
            {
                if (!reopening.Add(app.Id))
                {
                    pendingReopen[app.Id] = pendingReopen.GetValueOrDefault(app.Id) || applyConfiguredShape;
                    return;
                }
                try
                {
                    while (true)
                    {
                        var session = _services?.Mirrors?.RemoteAppSession(app.Id);
                        if (session == null) break;
                        nint h = 0;
                        if (OperatingSystem.IsWindows())
                        {
                            try { session.Process.Refresh(); h = session.Process.MainWindowHandle; } catch { }
                        }

                        if (applyConfiguredShape)
                        {
                            var (tw, th) = app.DisplaySize();
                            app.Window = OperatingSystem.IsWindows() && h != 0 && Platform.Win32.ComputeClientPlaceOnScreen(h, tw, th) is { } place
                                ? new WindowPlace { X = place.X, Y = place.Y, W = place.W, H = place.H }
                                : null;
                        }
                        else if (OperatingSystem.IsWindows() && h != 0 && session.DisplayId != null && !Platform.Win32.IsIconic(h) && !Platform.Win32.IsZoomed(h)
                                 && Platform.Win32.ClientBounds(h) is { } c
                                 && c.Right - c.Left >= 320 && c.Bottom - c.Top >= 320)
                        {
                            app.Window = new WindowPlace { X = c.Left, Y = c.Top, W = c.Right - c.Left, H = c.Bottom - c.Top };
                        }
                        _services?.RemoteApps.Save();

                        // Close gracefully first so scrcpy/Android tear down the virtual display and activity cleanly.
                        open.Remove(session);
                        session.StoppedByUs = true;
                        session.SuppressLockOnClose = true;
                        var closedCleanly = OperatingSystem.IsWindows() && h != 0 && Platform.Win32.CloseWindowGracefully(h)
                            && await Task.Run(() => { try { return session.Process.WaitForExit(1500); } catch { return true; } });
                        if (!closedCleanly)
                        {
                            MirrorManager.Stop(session);
                            await Task.Run(() => { try { session.Process.WaitForExit(1500); } catch { } });
                        }
                        await Task.Delay(400);

                        if (pendingReopen.Remove(app.Id, out var duringClose) && duringClose)
                        {
                            app.Window = null;
                            _services?.RemoteApps.Save();
                        }

                        var err = await vm.OpenRemoteAppAsync(app, unlock: false);
                        if (err == null) await Task.Delay(600);
                        if (err != null || _services?.Mirrors?.RemoteAppSession(app.Id) == null)
                        {
                            await Task.Delay(600);
                            await vm.OpenRemoteAppAsync(app, unlock: false);
                        }
                        RemoteApps?.UpdateStates();

                        if (!pendingReopen.Remove(app.Id, out var queuedApply)) break;
                        for (var i = 0; i < 16; i++)
                        {
                            var next = _services?.Mirrors?.RemoteAppSession(app.Id);
                            if (next == null || next.DisplayId != null) break;
                            await Task.Delay(150);
                        }
                        applyConfiguredShape = queuedApply;
                    }
                }
                finally
                {
                    reopening.Remove(app.Id);
                    pendingReopen.Remove(app.Id);
                }
            };
        if (_services?.Mirrors != null)
            _services.Mirrors.Failed += (session, why) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (session.RemoteAppId != null && !IsVisible) Toast.Show(session.Name, why);
            });
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (open.Count == 0) return;
            foreach (var (session, (app, dressed, fullscreenEnsured)) in open.ToList())
            {
                if (!session.IsRunning)
                {
                    open.Remove(session);
                    _services!.RemoteApps.Save();   // keeps the window's last place
                    RemoteApps?.UpdateStates();
                    continue;
                }
                int curW = 0, curH = 0;
                if (OperatingSystem.IsWindows())
                {
                    try { session.Process.Refresh(); } catch { continue; }
                    var h = session.Process.MainWindowHandle;
                    if (h == 0) continue;
                    // Dressed twice (when it shows, and a few seconds later) in case the window sets its own icon late.
                    if (dressed == 0 || dressed == 4)
                    {
                        try
                        {
                            if (!File.Exists(RemoteAppStore.IconIco(app.Id))) RemoteAppIcons.WriteIco(app);
                            var ico = RemoteAppStore.IconIco(app.Id);
                            ShellLinks.SetWindowIcon(h, ico);
                            var exe = AppPaths.ExecutablePath;
                            ShellLinks.SetWindowIdentity(h, RemoteAppsViewModel.AppUserModelId(app), $"\"{exe}\" --open-app {app.Id}", app.Name, ico);
                        }
                        catch { /* cosmetic: the app works without it */ }
                    }
                    if (!reopening.Contains(app.Id) && session.DisplayId != null && dressed >= 2
                        && !Platform.Win32.IsIconic(h) && !Platform.Win32.IsZoomed(h)
                        && Platform.Win32.ClientBounds(h) is { } c && c.Right - c.Left >= 320 && c.Bottom - c.Top >= 320)
                    {
                        curW = c.Right - c.Left;
                        curH = c.Bottom - c.Top;
                        app.Window = new WindowPlace { X = c.Left, Y = c.Top, W = curW, H = curH };
                    }
                }
                // On tablets with Desktop/Freeform mode (e.g. Xiaomi HyperOS), force the virtual display to fullscreen
                // once it appears (after MirrorManager's startup retries finish) instead of re-applying on every drag resize.
                var ensured = fullscreenEnsured;
                if (!ensured && dressed >= 2 && session.DisplayId is { } did && did > 0 && _services?.Helpers != null)
                {
                    ensured = true;
                    var serial = session.Serial;
                    var pkg = app.Package;
                    var w = curW; var ht = curH;
                    _ = Task.Run(async () =>
                    {
                        var helper = await _services.Helpers.GetOrStartAsync(serial);
                        if (helper != null && helper.Supports("display_fullscreen"))
                            try { await helper.EnsureDisplayFullscreenAsync(did, pkg, w, ht); } catch { }
                    });
                }
                open[session] = (app, Math.Min(dressed + 1, 5), ensured);
            }
        };
        timer.Start();
    }

    /// <summary>Docks a toolbar to a freshly started mirror window.</summary>
    public MirrorToolbar AddToolbar(MirrorSession session, DeviceRow row)
    {
        var vm = new ToolbarViewModel(_services!, session, row);
        var toolbar = new MirrorToolbar(session, vm);
        vm.OpenScripts = () => ShowScripts([row.Key]);
        vm.OpenControls = () => ShowControls(Vm?.NetworkRows.FirstOrDefault(r => r.GroupId == row.GroupId) ?? row);
        vm.OpenKeymapEditor = () => OpenKeymapEditor(session.Serial, row, vm);
        vm.OpenSecondScreen = () => _ = Vm?.OpenSecondScreenAsync(Vm.NetworkRows.FirstOrDefault(r => r.GroupId == row.GroupId) ?? row);
        vm.PopOutCurrentApp = () => _ = Vm?.PopOutCurrentAppAsync(Vm.NetworkRows.FirstOrDefault(r => r.GroupId == row.GroupId) ?? row);
        vm.OpenCamera = () =>
        {
            _ = Vm?.OpenCameraAsync(Vm.NetworkRows.FirstOrDefault(r => r.GroupId == row.GroupId) ?? row, front: false);
            vm.Hint = Loc.T("Opening the back camera (Alt+← / Alt+→ in its window turn the picture)…");
        };
        vm.GroupPeers = () =>
        {
            var group = _services?.Groups.GroupOf(row.GroupId);
            if (group == null || Vm == null) return (null, []);
            var others = Vm.NetworkRows.Where(r => r.GroupId != row.GroupId && group.Members.Contains(r.GroupId)
                                                   && r.State is DeviceState.Connected or DeviceState.Mirroring or DeviceState.Available).ToList();
            return (group.Name, others);
        };
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarViewModel.Hint) && vm.Hint.Length > 0) Vm?.Report($"{row.Name}: {vm.Hint}");
        };
        toolbar.Start();
        return toolbar;
    }

    readonly Dictionary<string, KeymapEditor> _editors = new();

    public KeymapEditor OpenKeymapEditor(string serial, DeviceRow row, ToolbarViewModel? toolbar)
    {
        if (_editors.TryGetValue(serial, out var open)) { open.Activate(); return open; }
        var editor = new KeymapEditor(_services!, serial, row, () => { if (toolbar != null) _ = toolbar.ReloadKeymapAsync(); });
        _editors[serial] = editor;
        editor.Closed += (_, _) => _editors.Remove(serial);
        editor.Show();
        return editor;
    }
}
