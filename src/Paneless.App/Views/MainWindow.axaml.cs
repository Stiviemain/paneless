using Paneless.App.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Paneless.App.Assistants;
using Paneless.App.Platform;
using Paneless.App.ViewModels;
using Paneless.Core;

namespace Paneless.App.Views;

public partial class MainWindow : Window
{
    readonly AppServices? _services;
    bool _restoring;
    bool _opened;

    public bool SuppressAutoOnboarding { get; set; }

    public MainWindow() => InitializeComponent();   // for the XAML previewer

    public MainWindow(AppServices services) : this()
    {
        _services = services;
        DeviceList.SelectionChanged += (_, _) => OnSelectionChanged();
        DeviceList.DoubleTapped += (_, e) =>
        {
            if (IsInHeading(e.Source) || (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null) return;
            if (Vm?.MirrorCommand.CanExecute(null) == true) Vm.MirrorCommand.Execute(null);
        };
        DeviceList.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Vm?.MirrorCommand.CanExecute(null) != true) return;
            e.Handled = true;
            Vm.MirrorCommand.Execute(null);
        };
        KeyDown += (_, e) =>
        {
            var ctrlOnly = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)) == KeyModifiers.Control;
            if (!ctrlOnly || Vm == null) return;
            if (e.Key == Key.F && Vm.IsDevicesPage) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return; }
            if (e.Key == Key.OemComma) { Vm.OpenSettingsCommand.Execute(null); e.Handled = true; return; }
            var page = e.Key switch
            {
                Key.D1 => "Devices",
                Key.D2 => "RemoteApps",
                Key.D3 => "Wall",
                Key.D4 => "Automation",
                Key.D5 => "Inventory",
                Key.D6 => "Assistants",
                Key.D7 => "Logs",
                _ => null,
            };
            if (page != null) { Vm.Page = page; e.Handled = true; }
        };
        SearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Vm != null) { Vm.Search = ""; DeviceList.Focus(); e.Handled = true; }
        };

        // Files dropped on a device (or the selected devices, or a group heading) are copied, APKs installed.
        DeviceList.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var target = (e.Source as StyledElement)?.DataContext;
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) && target is DeviceItemViewModel or GroupHeaderViewModel
                ? DragDropEffects.Copy : DragDropEffects.None;
        });
        DeviceList.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            if (Vm == null) return;
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            var targets = Vm.DropTargets((e.Source as StyledElement)?.DataContext);
            if (files.Count > 0 && targets.Count > 0) await Vm.SendFilesAsync(files, targets);
        });

        Opened += async (_, _) =>
        {
            if (_opened || Vm == null) return;
            _opened = true;
            Vm.ShowSettings = category => ShowSettings(category);
            Vm.ShowDeviceSettings = (id, name, group) => ShowDeviceSettings(id, name, group);
            Vm.ShowApps = row => ShowApps(row);
            Vm.ShowFiles = row => ShowFiles(row);
            Vm.ShowControls = row => ShowControls(row);
            Vm.PickFilesAsync = PickFilesAsync;
            Vm.ExportDevicesAsync = ExportDevicesAsync;
            Vm.ArrangeWindows = sessions => { if (OperatingSystem.IsWindows()) WindowArranger.Arrange(sessions, TryGetPlatformHandle()?.Handle ?? 0); };
            // Remember where windows are (cameras, mirrors, second screens), so disconnects reopen in place.
            if (OperatingSystem.IsWindows() && _services?.Mirrors is { } mm)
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
            Vm.BringToFront = session =>
            {
                if (!OperatingSystem.IsWindows()) return;
                session.Process.Refresh();
                if (session.Process.MainWindowHandle is var h and not 0) Platform.Win32.Activate(h);
            };
            // Right-click › Move to group lists your groups; it's rebuilt whenever they change
            // (filling a menu while it opens doesn't work reliably).
            FillMoveMenu();
            Vm.Groups.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(FillMoveMenu);
            Vm.ShowGroups = group => ShowGroups(group);
            Vm.ShowOnboarding = () => ShowOnboarding();
            Vm.BeforeNetworkReconnectStop = CaptureSessionBounds;
            Vm.ShowPairDialog = ShowPairAsync;
            Vm.ShowUnlockDialog = ShowUnlockAsync;
            Vm.ShowScripts = keys => ShowScripts(keys);
            Vm.MirrorStarted = (session, row) =>
            {
                if (session.Kind == SessionKind.Mirror) _ = Wall?.RestoreDimAsync(session.Serial);
                AddToolbar(session, row);
            };
            Vm.PromptAsync = (title, message, initial) => PromptWindow.AskAsync(this, title, message, initial);
            Vm.ConfirmAsync = (title, message) => ConfirmWindow.AskAsync(this, title, message, null, Loc.T("Delete"));
            Vm.ListSynced += RestoreSelection;
            if (_services?.Mirrors is { } mirrors)
                mirrors.NetworkDisconnected += s => Avalonia.Threading.Dispatcher.UIThread.Post(() => QueueNetworkReconnect(s));
            Vm.DevicesChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(TryProcessPendingReconnects);
            SetUpPages(Vm);
            await Vm.StartAsync();
            MaybeShowFirstRunOnboarding();
        };
    }

    MainViewModel? Vm => DataContext as MainViewModel;

    void OpenLink(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => AppLinks.OpenTag(sender, e);

    void OpenOnboardingFromFlyout(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        AddDeviceButton.Flyout?.Hide();
        ShowOnboarding();
    }

    static bool IsInHeading(object? source) => (source as StyledElement)?.DataContext is GroupHeaderViewModel;

    void OpenDeviceRowMenu(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control c && c.DataContext is DeviceItemViewModel item && Vm is { } vm)
        {
            if (!vm.SelectedKeys.Contains(item.Key))
            {
                vm.SetSelection([item]);
                RestoreSelection();
            }
            DeviceList.ContextMenu?.Open(c);
            e.Handled = true;
        }
    }

    void OpenGroupRowMenu(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control c && c.FindAncestorOfType<Grid>() is { ContextMenu: { } menu })
        {
            menu.Open(c);
            e.Handled = true;
        }
    }

    // ---------------------------------------------------------------- selection

    void OnSelectionChanged()
    {
        if (Vm == null || _restoring || Vm.Syncing) return;
        var selected = DeviceList.SelectedItems?.Cast<object>().ToList() ?? [];
        if (selected.OfType<GroupHeaderViewModel>().Any())
        {
            // Group headings aren't selectable. A right-click or arrow key on one keeps the devices that were selected;
            // Ctrl+A keeps all the devices.
            if (!selected.OfType<DeviceItemViewModel>().Any()) { RestoreSelection(); return; }
            _restoring = true;
            try { foreach (var h in selected.OfType<GroupHeaderViewModel>()) DeviceList.SelectedItems!.Remove(h); }
            finally { _restoring = false; }
        }
        Vm.SetSelection(DeviceList.SelectedItems?.OfType<DeviceItemViewModel>() ?? []);
    }

    /// <summary>Makes the list's selection match the view model's (after a rebuild, or a click on a heading).</summary>
    void RestoreSelection()
    {
        if (Vm == null) return;
        var keys = Vm.SelectedKeys;
        var current = DeviceList.SelectedItems?.Cast<object>().ToList() ?? [];
        if (current.Count == keys.Count && current.All(o => o is DeviceItemViewModel d && keys.Contains(d.Key))) return;
        _restoring = true;
        try
        {
            var sel = DeviceList.Selection;
            sel.BeginBatchUpdate();
            sel.Clear();
            for (var i = 0; i < Vm.Items.Count; i++)
                if (Vm.Items[i] is DeviceItemViewModel d && keys.Contains(d.Key)) sel.Select(i);
            sel.EndBatchUpdate();
        }
        finally { _restoring = false; }
    }

    void FillMoveMenu()
    {
        if (Vm is not { } vm || DeviceList.ContextMenu?.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "MoveMenu") is not { } move) return;
        var items = move.Items;
        items.Clear();
        foreach (var g in vm.Groups.Groups)
            items.Add(new MenuItem { Header = g.Name, Command = vm.MoveToGroupCommand, CommandParameter = g });
        if (vm.Groups.Any)
        {
            items.Add(new MenuItem { Header = Loc.T("Take out of its group"), Command = vm.MoveToGroupCommand, CommandParameter = null });
            items.Add(new Separator());
        }
        items.Add(new MenuItem { Header = Loc.T("New group with these devices…"), Command = vm.NewGroupCommand });
        items.Add(new MenuItem { Header = Loc.T("Manage groups…"), Command = vm.ManageGroupsCommand });
    }

    // ---------------------------------------------------------------- pages

    public WallViewModel? Wall { get; private set; }
    public LogsViewModel? Logs { get; private set; }
    public InventoryViewModel? Inventory { get; private set; }
    public AutomationViewModel? Automation { get; private set; }
    public AssistantsViewModel? Assistants { get; private set; }
    public RemoteAppsViewModel? RemoteApps { get; private set; }
    public SettingsViewModel? Settings { get; private set; }
    McpServer? _mcp;
    HelperCoordinator? _helperCoord;

    void SetUpPages(MainViewModel vm)
    {
        var s = _services!;
        var automation = new AutomationService(s, vm);
        _helperCoord = new HelperCoordinator(s, vm);
        var tools = new AssistantTools(s, vm)
        {
            AskAsync = (title, message) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => AssistantConfirmWindow.AskAsync(title, message)),
        };
        _mcp = new McpServer(tools);

        WallPage.DataContext = Wall = new WallViewModel(s, vm);
        LogsPage.DataContext = Logs = new LogsViewModel(s, vm) { SaveAsAsync = SaveAsAsync };
        InventoryPage.DataContext = Inventory = new InventoryViewModel(s, vm) { SaveAsAsync = SaveAsAsync };
        Automation = new AutomationViewModel(s, vm, automation);
        Automation.Recipes.PickFileAsync = PickOneFileAsync;
        Automation.Recipes.ConfirmAsync = (t, m) => ConfirmWindow.AskAsync(this, t, m, null);
        Automation.Schedules.ConfirmAsync = (t, m) => ConfirmWindow.AskAsync(this, t, m, null, Localization.Loc.T("Delete"));
        AutomationPage.DataContext = Automation;
        AssistantsPage.DataContext = Assistants = new AssistantsViewModel(s, vm, _mcp, tools)
        {
            CopyAsync = async text => { if (Clipboard is { } cb) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, text); },
            ConfirmAsync = (t, m) => ConfirmWindow.AskAsync(this, t, m, null, Localization.Loc.T("Add")),
        };
        RemoteAppsPage.DataContext = RemoteApps = new RemoteAppsViewModel(s, vm)
        {
            ConfirmAsync = (t, m) => ConfirmWindow.AskAsync(this, t, m, null, Localization.Loc.T("Remove")),
            ExportConnectionsAsync = ExportRemoteAppsAsync,
            OpenAppInBrowserAsync = app => s.BrowserBridge!.OpenTargetInBrowserAsync(ExportEntryKind.RemoteApp, app.Id),
            WaitUntilWindowVisibleAsync = id => WaitUntilRemoteAppWindowVisibleAsync(id, TimeSpan.FromSeconds(12)),
        };
        s.BrowserBridge = new Services.BrowserBridgeServer(s, vm);
        vm.OpenInBrowserAsync = (kind, id) => s.BrowserBridge.OpenTargetInBrowserAsync(kind, id);
        if (s.Data.Settings.BrowserServerKeepReady)
            _ = s.BrowserBridge.SyncKeepReadyAsync(true, s.Data.Settings.BrowserServerPort);

        SettingsPage.DataContext = Settings = new SettingsViewModel(s)
        {
            CheckUpdatesAsync = async () => (await Updates.CheckAsync(s, interactive: true)).Message,
            ConfirmAsync = (title, message, confirmLabel) => ConfirmWindow.AskAsync(this, title, message, null, confirmLabel ?? Loc.T("Go ahead")),
            OpenOnboarding = () => ShowOnboarding(),
            OpenBrowserHubAsync = () => s.BrowserBridge.OpenHubInBrowserAsync(),
            BrowserServerChanged = (keepReady, port) => _ = s.BrowserBridge.SyncKeepReadyAsync(keepReady, port),
            PickSaveFileAsync = async suggestedName =>
            {
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Loc.T("Export Paneless settings"),
                    SuggestedFileName = suggestedName + ".json",
                    DefaultExtension = "json",
                    FileTypeChoices = [new FilePickerFileType(Loc.T("Paneless settings backup")) { Patterns = ["*.json"] }],
                });
                return file?.TryGetLocalPath();
            },
            PickOpenFileAsync = async () =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Loc.T("Import Paneless settings"),
                    AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType(Loc.T("Paneless settings backup")) { Patterns = ["*.json"] }],
                });
                return files.FirstOrDefault()?.TryGetLocalPath();
            },
        };
        Settings.Saved += () => { vm.SettingsChanged(); _ = _helperCoord?.SyncWatchersAsync(); };
        Settings.Reloaded += () => { _ = vm.RefreshCommand.ExecuteAsync(null); };
        vm.AddRemoteApp = RemoteApps.AddAsync;
        if (OperatingSystem.IsWindows()) TrackRemoteApps(vm);
        automation.Start();

        // Subtle sidebar status dots: green on AI when active, amber on Logs when crashes were seen.
        void SyncSidebarDots()
        {
            vm.IsAiActive = Assistants is { Enabled: true, Paused: false };
            vm.HasLogCrashes = Logs is { HasCrashes: true };
        }
        Assistants.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AssistantsViewModel.Enabled) or nameof(AssistantsViewModel.Paused)) SyncSidebarDots();
        };
        Logs.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LogsViewModel.HasCrashes)) SyncSidebarDots();
        };
        SyncSidebarDots();

        // The wall takes pictures only while it's on screen; the inventory shows what it knows when opened.
        // Also track foreground/background state for battery-saving polling and idle Wi-Fi disconnect.
        bool HasOpenWindowForKey(string key) => _apps.ContainsKey(key) || _files.ContainsKey(key) || _controls.ContainsKey(key);
        vm.IsHelperPinned = serial =>
        {
            if (_helperCoord?.HasActiveWatchers(serial) == true) return true;
            if (vm.IsWallPage && IsVisible && WindowState != WindowState.Minimized) return true;
            if (s.Mirrors != null && s.Mirrors.Sessions.Any(x => x.IsRunning && x.Kind == SessionKind.Camera && x.Serial == serial)) return true;
            var row = vm.NetworkRows.FirstOrDefault(r => r.Serial == serial);
            return row != null && HasOpenWindowForKey(row.Key);
        };
        vm.IsDeviceBusyInUi = row =>
            HasOpenWindowForKey(row.Key)
            || (s.BrowserBridge?.HasActiveSessionFor(row.GroupId) == true)
            || (row.Serial != null && _helperCoord?.HasActiveWatchers(row.Serial) == true)
            || (row.Serial != null && Logs is { IsRunning: true } && Logs.Device?.Serial == row.Serial);

        void UpdateActive()
        {
            var foreground = IsVisible && WindowState != WindowState.Minimized;
            vm.SetForeground(foreground);
            Wall?.SetActive(vm.IsWallPage && foreground);
        }
        UpdateActive();
        vm.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.Page)) return;
            UpdateActive();
            if (vm.IsInventoryPage && Inventory is { } inv)
            {
                inv.ShowCached();
                if (inv.IsEmpty) await inv.Refresh();
            }
            if (vm.IsSettingsPage) Settings?.RefreshFromStore();
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty) UpdateActive(); };
        Closed += (_, _) =>
        {
            Wall?.SetActive(false);
            Logs?.Dispose();
            _mcp?.Stop();
            _helperCoord?.Dispose();
            if (s.BrowserBridge != null) _ = s.BrowserBridge.DisposeAsync();
            _pendingReconnects.Clear();
            foreach (var p in _launchPills.ToList()) p.CloseSafe();
            _launchPills.Clear();
        };
    }

    /// <summary>Remote app windows: give each its own icon and taskbar button once it shows, remember where it is, and
    /// save that when it closes.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    void TrackRemoteApps(MainViewModel vm)
    {
        var open = new Dictionary<MirrorSession, (RemoteApp App, int Dressed, bool FullscreenEnsured)>();
        var reopening = new HashSet<string>();
        var pendingReopen = new Dictionary<string, bool>();
        vm.RemoteAppClientLimit = () => Platform.Win32.WorkAreaClientLimit(TryGetPlatformHandle()?.Handle ?? 0);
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
                        try { session.Process.Refresh(); h = session.Process.MainWindowHandle; } catch { }

                        if (applyConfiguredShape)
                        {
                            var (tw, th) = app.DisplaySize();
                            app.Window = h != 0 && Platform.Win32.ComputeClientPlaceOnScreen(h, tw, th) is { } place
                                ? new WindowPlace { X = place.X, Y = place.Y, W = place.W, H = place.H }
                                : null;
                        }
                        else if (h != 0 && session.DisplayId != null && !Platform.Win32.IsIconic(h) && !Platform.Win32.IsZoomed(h)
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
                        var closedCleanly = h != 0 && Platform.Win32.CloseWindowGracefully(h)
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
                int curW = 0, curH = 0;
                if (!reopening.Contains(app.Id) && session.DisplayId != null && dressed >= 2
                    && !Platform.Win32.IsIconic(h) && !Platform.Win32.IsZoomed(h)
                    && Platform.Win32.ClientBounds(h) is { } c && c.Right - c.Left >= 320 && c.Bottom - c.Top >= 320)
                {
                    curW = c.Right - c.Left;
                    curH = c.Bottom - c.Top;
                    app.Window = new WindowPlace { X = c.Left, Y = c.Top, W = curW, H = curH };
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

    readonly List<LaunchStatusWindow> _launchPills = [];
    readonly List<PendingReconnect> _pendingReconnects = [];

    sealed class PendingReconnect
    {
        public required SessionKind Kind { get; init; }
        public required string DeviceId { get; init; }
        public string? RemoteAppId { get; init; }
        public required string DisplayName { get; init; }
        public (int X, int Y, int W, int H)? LastWindow { get; init; }
        public required LaunchStatusWindow Pill { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime NextAttemptAt { get; set; }
        public bool InFlight { get; set; }
    }

    void CaptureSessionBounds(MirrorSession s)
    {
        if (!OperatingSystem.IsWindows() || _services?.Mirrors is not { } mm) return;
        try { s.Process.Refresh(); } catch { return; }
        if (s.Process.MainWindowHandle is not (var h and not 0) || Platform.Win32.IsIconic(h) || Platform.Win32.IsZoomed(h)) return;
        if (Platform.Win32.ClientBounds(h) is not { } c || c.Right - c.Left <= 100 || c.Bottom - c.Top <= 100) return;

        var rect = (c.Left, c.Top, c.Right - c.Left, c.Bottom - c.Top);
        mm.LastWindow[s] = rect;
        if (s.RemoteAppId != null && _services.RemoteApps.Get(s.RemoteAppId) is { } app && rect.Item3 >= 320 && rect.Item4 >= 320)
        {
            app.Window = new WindowPlace { X = rect.Left, Y = rect.Top, W = rect.Item3, H = rect.Item4 };
            _services.RemoteApps.Save();
        }
    }

    bool IsSessionAlreadyOpen(SessionKind kind, string deviceId, string? remoteAppId)
    {
        if (_services?.Mirrors is not { } mm) return false;
        if (kind == SessionKind.App && remoteAppId != null) return mm.RemoteAppSession(remoteAppId) != null;
        return mm.Sessions.Any(s => s.IsRunning && !s.StoppedByUs && s.Kind == kind && s.DeviceId == deviceId);
    }

    void QueueNetworkReconnect(MirrorSession s)
    {
        if (_services == null || _services.Demo || Vm == null || _services.Mirrors is not { } mm) return;
        if (string.IsNullOrEmpty(s.DeviceId)) return;
        if (IsSessionAlreadyOpen(s.Kind, s.DeviceId, s.RemoteAppId)) return;
        if (_pendingReconnects.Any(p => p.Kind == s.Kind && p.DeviceId == s.DeviceId && p.RemoteAppId == s.RemoteAppId)) return;

        mm.LastWindow.TryGetValue(s, out var lastWindow);
        (int X, int Y, int W, int H)? place = lastWindow.W > 100 && lastWindow.H > 100 ? lastWindow : null;

        RemoteApp? app = s.RemoteAppId != null ? _services.RemoteApps.Get(s.RemoteAppId) : null;
        if (s.RemoteAppId != null && app == null) return;

        var displayName = app?.Name ?? _services.KnownFor(s.DeviceId)?.Name ?? s.Name;
        var icon = app != null
            ? (RemoteAppIcons.Load(app.Id) ?? RemoteAppIcons.LetterTile(app.Name, 64))
            : RemoteAppIcons.FromPng(RemoteAppIcons.PanelessPng(64));

        var pill = new LaunchStatusWindow(displayName, icon, Loc.T("Connection lost — waiting to reconnect…"), _launchPills.Count);
        var entry = new PendingReconnect
        {
            Kind = s.Kind,
            DeviceId = s.DeviceId,
            RemoteAppId = s.RemoteAppId,
            DisplayName = displayName,
            LastWindow = place,
            Pill = pill,
            ExpiresAt = DateTime.UtcNow.AddMinutes(30),
            NextAttemptAt = DateTime.UtcNow,
        };

        _launchPills.Add(pill);
        _pendingReconnects.Add(entry);
        pill.Closed += (_, _) => _launchPills.Remove(pill);
        pill.DismissedByUser += () => _pendingReconnects.Remove(entry);
        pill.Show();
        Vm.Report(Loc.F("{0} left the network — will reconnect when it's back.", displayName), StatusKind.Warn);
    }

    void TryProcessPendingReconnects()
    {
        if (Vm == null || _pendingReconnects.Count == 0) return;
        var now = DateTime.UtcNow;
        foreach (var p in _pendingReconnects.ToList())
        {
            if (now >= p.ExpiresAt || IsSessionAlreadyOpen(p.Kind, p.DeviceId, p.RemoteAppId))
            {
                _pendingReconnects.Remove(p);
                p.Pill.CloseSafe();
                continue;
            }
            if (p.InFlight || now < p.NextAttemptAt) continue;
            if (Vm.NetworkRows.Any(r => r.GroupId == p.DeviceId && r.CanMirror))
                _ = ReconnectPendingAsync(p);
        }
    }

    async Task ReconnectPendingAsync(PendingReconnect p)
    {
        if (Vm == null) return;
        p.InFlight = true;
        try
        {
            p.Pill.SetStage(Loc.F("Reconnecting to {0}…", p.DisplayName));
            var err = await Vm.ReconnectSessionAsync(p.Kind, p.DeviceId, p.RemoteAppId, p.LastWindow,
                onStage: st => p.Pill.SetStage(st));
            if (!_pendingReconnects.Contains(p)) return;

            if (err == null)
            {
                await WaitUntilSessionVisibleAsync(p.Kind, p.DeviceId, p.RemoteAppId, TimeSpan.FromSeconds(12));
                _pendingReconnects.Remove(p);
                p.Pill.CloseSafe();
                Vm.Report(Loc.F("Reconnected to {0}.", p.DisplayName), StatusKind.Ok);
            }
            else
            {
                p.NextAttemptAt = DateTime.UtcNow.AddSeconds(4);
                p.Pill.SetStage(Loc.T("Connection lost — waiting to reconnect…"));
            }
        }
        finally
        {
            p.InFlight = false;
        }
    }

    async Task WaitUntilSessionVisibleAsync(SessionKind kind, string deviceId, string? remoteAppId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var session = kind == SessionKind.App && remoteAppId != null
                ? _services?.Mirrors?.RemoteAppSession(remoteAppId)
                : _services?.Mirrors?.Sessions.FirstOrDefault(s => s.IsRunning && !s.StoppedByUs && s.Kind == kind && s.DeviceId == deviceId);
            if (session == null || !session.IsRunning) return;
            if (OperatingSystem.IsWindows())
            {
                nint h = 0;
                try { session.Process.Refresh(); h = session.Process.MainWindowHandle; } catch { }
                if (h != 0 && Platform.Win32.IsWindowVisible(h)) return;
            }
            else if (session.DisplayId != null)
            {
                return;
            }
            await Task.Delay(120);
        }
    }

    async Task WaitUntilRemoteAppWindowVisibleAsync(string appId, TimeSpan timeout)
        => await WaitUntilSessionVisibleAsync(SessionKind.App, "", appId, timeout);

    /// <summary>A shortcut asked for a remote app (Paneless may have just started hidden).</summary>
    public async Task OpenRemoteAppFromShortcutAsync(string id)
    {
        if (Vm == null) return;
        string? why;
        if (_services?.Mirrors?.RemoteAppSession(id) != null || _services?.RemoteApps.Get(id) is not { } app)
        {
            why = await Vm.OpenRemoteAppByIdAsync(id);
        }
        else if (app.OpenInBrowser && _services?.BrowserBridge != null)
        {
            why = await _services.BrowserBridge.OpenTargetInBrowserAsync(ExportEntryKind.RemoteApp, app.Id);
        }
        else
        {
            var icon = RemoteAppIcons.Load(app.Id) ?? RemoteAppIcons.LetterTile(app.Name, 64);
            var pill = new LaunchStatusWindow(app.Name, icon, Loc.F("Looking for {0}…", Vm.DeviceNameFor(app)), _launchPills.Count);
            _launchPills.Add(pill);
            pill.Closed += (_, _) => _launchPills.Remove(pill);
            pill.Show();
            try
            {
                why = await Vm.OpenRemoteAppByIdAsync(id, onStage: s => pill.SetStage(s));
                if (why == null && _services is { Demo: false })
                {
                    pill.SetStage(Loc.T("Opening window…"));
                    await WaitUntilRemoteAppWindowVisibleAsync(id, TimeSpan.FromSeconds(12));
                }
            }
            finally
            {
                _launchPills.Remove(pill);
                pill.CloseSafe();
            }
        }
        if (why == null) return;
        if (IsVisible) { Vm.Page = "RemoteApps"; return; }
        Toast.Show("Paneless", why);
    }

    /// <summary>A shortcut asked to mirror a device (Paneless may have just started hidden).</summary>
    public async Task OpenMirrorFromShortcutAsync(string deviceId)
    {
        if (Vm == null) return;
        for (var i = 0; i < 20 && !Vm.NetworkRows.Any(r => (r.GroupId == deviceId || r.Serial == deviceId) && r.CanMirror); i++)
            await Task.Delay(1000);
        await Vm.MirrorByIdAsync(deviceId);
    }

    /// <summary>Testing aid (demo mode): starts the AI server even though demo mode normally keeps it off.</summary>
    public void StartAssistantServerForTest() => _mcp?.Start();

    async Task<string?> SaveAsAsync(string suggestedName, string ext)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedName + "." + ext,
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(ext.ToUpperInvariant()) { Patterns = ["*." + ext] }],
        });
        return file?.TryGetLocalPath();
    }

    async Task<string?> ExportDevicesAsync(IReadOnlyList<DeviceRow> rows, string? groupLabel)
    {
        if (_services == null || rows.Count == 0) return null;
        var icon = RemoteAppIcons.PanelessPng(48);
        var entries = rows.Select(r => new ExportEntry(
            StableKey: "paneless:mirror:" + r.GroupId,
            Name: r.Name,
            Folder: _services.Groups.GroupOf(r.GroupId)?.Name,
            Description: Loc.F("{0}, mirrored with Paneless", r.Name),
            Kind: ExportEntryKind.Mirror,
            TargetId: r.GroupId,
            IconPng: icon)).ToList();
        var summary = rows.Count == 1 ? rows[0].Name
            : groupLabel != null ? Loc.F("{0} in {1}", Loc.Count(rows.Count, "{0} device", "{0} devices"), groupLabel)
            : Loc.Count(rows.Count, "{0} device", "{0} devices");
        return await ExportEntriesAsync(entries, summary, ConnectionExporters.SuggestedFileName(entries, groupLabel ?? "Paneless-devices"));
    }

    async Task<string?> ExportRemoteAppsAsync(IReadOnlyList<RemoteApp> apps)
    {
        if (_services == null || Vm == null || apps.Count == 0) return null;
        var entries = apps.Select(app =>
        {
            var devName = Vm.DeviceNameFor(app);
            return new ExportEntry(
                StableKey: "paneless:remote-app:" + app.Id,
                Name: app.Name,
                Folder: "Remote apps",
                Description: Loc.F("{0} on {1} ({2}), opened with Paneless", app.Name, devName, app.Package),
                Kind: ExportEntryKind.RemoteApp,
                TargetId: app.Id,
                IconPng: RemoteAppIcons.BadgedPng(app, 48));
        }).ToList();
        var summary = apps.Count == 1 ? apps[0].Name : Loc.Count(apps.Count, "{0} remote app", "{0} remote apps");
        return await ExportEntriesAsync(entries, summary, ConnectionExporters.SuggestedFileName(entries, "Paneless-remote-apps"));
    }

    async Task<string?> ExportEntriesAsync(IReadOnlyList<ExportEntry> entries, string summary, string suggestedName)
    {
        if (_services == null) return null;
        var choice = await ConnectionExportWindow.AskAsync(this, summary);
        if (choice == null) return null;
        if (_services.Demo) return Loc.F("Demo mode: would export {0}.", summary);

        var ext = choice.Exporter.FileExtension;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = suggestedName + "." + ext,
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(choice.Exporter.FileTypeName) { Patterns = ["*." + ext] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return null;

        var isBookmarks = choice.Exporter.Id == "browser-bookmarks";
        var exe = isBookmarks
            ? $"http://127.0.0.1:{Math.Clamp(_services.Data.Settings.BrowserServerPort, 1024, 65535)}"
            : AppPaths.ExecutablePath;
        if (!isBookmarks && OperatingSystem.IsWindows()) exe = Platform.Win32.GetShortPath(exe);
        var content = choice.Exporter.Export(entries, exe, choice.DisplayMode, choice.RootFolder);
        await File.WriteAllTextAsync(path, content, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (isBookmarks && !_services.Data.Settings.BrowserServerKeepReady)
        {
            _services.Data.Settings.BrowserServerKeepReady = true;
            _services.SaveSettings();
            if (_services.BrowserBridge != null)
                _ = _services.BrowserBridge.SyncKeepReadyAsync(true, _services.Data.Settings.BrowserServerPort);
            Settings?.RefreshFromStore();
        }
        return Loc.F("Exported {0} to {1}.", summary, Path.GetFileName(path));
    }

    async Task<string?> PickOneFileAsync(string title, string[] patterns)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = patterns.Contains("*") ? null : [new FilePickerFileType(title) { Patterns = patterns }],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = Loc.T("Files or apps (APK) to send"),
            AllowMultiple = true,
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public void ShowSettings(string? category = null)
    {
        if (!string.IsNullOrEmpty(category) && Settings != null) Settings.Category = category;
        if (Vm != null) Vm.Page = "Settings";
        Settings?.RefreshFromStore();
    }

    readonly Dictionary<string, DeviceSettingsWindow> _deviceSettings = new();

    public DeviceSettingsWindow ShowDeviceSettings(string? deviceId, string name, DeviceGroup? group)
    {
        var key = deviceId ?? "group:" + group?.Name;
        if (_deviceSettings.TryGetValue(key, out var open)) { open.Activate(); return open; }
        var editorVm = new ProfileEditorViewModel(_services!, deviceId, name, group);
        var w = new DeviceSettingsWindow { DataContext = editorVm };
        if (deviceId != null)
        {
            editorVm.OpenAutoUnlockAsync = async () =>
            {
                var row = Vm?.NetworkRows.FirstOrDefault(r => r.GroupId == deviceId)
                          ?? new DeviceRow(deviceId, null, deviceId, true, name, "", "", "", DeviceState.NotFound, null, null, UnlockStatus.None);
                var uvm = new UnlockViewModel(_services?.Unlock, row);
                var dlg = new UnlockWindow { DataContext = uvm };
                uvm.Close = () => dlg.Close();
                await dlg.ShowDialog(w);
                if (Vm != null) await Vm.RefreshCommand.ExecuteAsync(null);
            };
        }
        _deviceSettings[key] = w;
        w.Closed += (_, _) => _deviceSettings.Remove(key);
        w.Show(this);
        return w;
    }

    readonly Dictionary<string, AppsWindow> _apps = new();

    public AppsWindow ShowApps(DeviceRow row)
    {
        if (_apps.TryGetValue(row.Key, out var open)) { open.Activate(); return open; }
        var vm = new AppsViewModel(_services!, Vm!, row);
        var w = new AppsWindow { DataContext = vm };
        _apps[row.Key] = w;
        w.Closed += (_, _) => _apps.Remove(row.Key);
        w.Show(this);
        _ = vm.LoadAsync();
        return w;
    }

    readonly Dictionary<string, FilesWindow> _files = new();

    public FilesWindow ShowFiles(DeviceRow row)
    {
        if (_files.TryGetValue(row.Key, out var open)) { open.Activate(); return open; }
        var vm = new FilesViewModel(_services!, Vm!, row);
        var w = new FilesWindow { DataContext = vm };
        w.AttachDialogs(vm);
        _files[row.Key] = w;
        w.Closed += (_, _) => _files.Remove(row.Key);
        w.Show(this);
        _ = vm.LoadAsync();
        return w;
    }

    readonly Dictionary<string, QuickControlsWindow> _controls = new();

    public QuickControlsWindow ShowControls(DeviceRow row)
    {
        if (_controls.TryGetValue(row.Key, out var open)) { open.Activate(); return open; }
        var vm = new QuickControlsViewModel(_services!, row);
        var w = new QuickControlsWindow { DataContext = vm };
        _controls[row.Key] = w;
        w.Closed += (_, _) => _controls.Remove(row.Key);
        w.Show(this);
        _ = vm.LoadAsync();
        return w;
    }

    GroupsWindow? _groups;

    /// <summary>Opens (or brings forward) the group manager.</summary>
    public GroupsWindow ShowGroups(DeviceGroup? select = null)
    {
        if (_groups == null)
        {
            _groups = new GroupsWindow { DataContext = new GroupsViewModel(_services!, Vm!, select) };
            _groups.Closed += (_, _) => _groups = null;
            _groups.Show(this);
        }
        else
        {
            _groups.Activate();
            if (select != null && _groups.DataContext is GroupsViewModel gvm) gvm.SelectedGroup = gvm.Groups.FirstOrDefault(g => g.Group == select);
        }
        return _groups;
    }

    // ---------------------------------------------------------------- other windows

    ScriptsWindow? _scripts;

    /// <summary>Opens (or brings forward) the Scripts window; with keys, exactly those devices are ticked.</summary>
    public ScriptsWindow ShowScripts(IReadOnlyCollection<string>? tickKeys = null)
    {
        if (_scripts == null)
        {
            _scripts = new ScriptsWindow { DataContext = new ScriptsViewModel(_services!, Vm!, tickKeys) };
            _scripts.Closed += (_, _) => _scripts = null;
            _scripts.Show(this);
        }
        else
        {
            _scripts.Activate();
            if (tickKeys != null && _scripts.DataContext is ScriptsViewModel svm) svm.SelectTargets(tickKeys);
        }
        return _scripts;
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

    // ---------------------------------------------------------------- testing aids (snapshots)

    public int DeviceListCount => Vm?.Items.OfType<DeviceItemViewModel>().Count() ?? 0;
    public int SelectedCount => DeviceList.SelectedItems?.Count ?? 0;

    /// <summary>Selects the first n devices of the list.</summary>
    public void SelectFirst(int n = 1)
    {
        if (Vm == null) return;
        var sel = DeviceList.Selection;
        sel.Clear();
        var picked = 0;
        for (var i = 0; i < Vm.Items.Count && picked < n; i++)
            if (Vm.Items[i] is DeviceItemViewModel) { sel.Select(i); picked++; }
    }

    OnboardingWindow? _onboarding;

    /// <summary>Opens (or brings forward) the quick setup guide for USB and Wireless debugging.</summary>
    public OnboardingWindow ShowOnboarding(int initialStep = 0)
    {
        if (_onboarding != null)
        {
            _onboarding.Activate();
            if (initialStep is >= 0 and <= 3 && _onboarding.DataContext is OnboardingViewModel existing)
                existing.Step = initialStep;
            return _onboarding;
        }
        var vm = new OnboardingViewModel(_services!, Vm!, initialStep);
        var w = new OnboardingWindow { DataContext = vm };
        vm.Close = () => w.Close();
        vm.OpenPairDialog = () => { if (Vm?.PairCommand.CanExecute(null) == true) Vm.PairCommand.Execute(null); };
        _onboarding = w;
        w.Closed += (_, _) =>
        {
            _onboarding = null;
            MarkOnboardingCompleted();
        };
        w.Show(this);
        return w;
    }

    void MarkOnboardingCompleted()
    {
        if (_services == null || _services.Demo || _services.Data.Settings.OnboardingCompleted) return;
        _services.Data.Settings.OnboardingCompleted = true;
        try { _services.Data.SaveSettings(); } catch { }
    }

    void MaybeShowFirstRunOnboarding()
    {
        if (SuppressAutoOnboarding || _services == null || _services.Demo || _services.Data.Settings.OnboardingCompleted) return;
        // Existing users with saved devices, groups or remote apps don't need the first-run guide popped up automatically.
        if (_services.Data.Known.Count > 0 || _services.Groups.Any || _services.RemoteApps.All.Count > 0)
        {
            MarkOnboardingCompleted();
            return;
        }
        ShowOnboarding();
    }

    async Task ShowPairAsync(string? prefill)
    {
        var vm = new PairViewModel(_services?.Adb, prefill);
        var dialog = new PairWindow { DataContext = vm };
        vm.Close = ok => dialog.Close(ok);
        await dialog.ShowDialog<bool>(this);
    }

    async Task ShowUnlockAsync(DeviceRow row)
    {
        var vm = new UnlockViewModel(_services?.Unlock, row);
        var dialog = new UnlockWindow { DataContext = vm };
        vm.Close = () => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
