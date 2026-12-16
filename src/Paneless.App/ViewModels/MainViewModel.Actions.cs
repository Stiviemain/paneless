using Paneless.App.Localization;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Services;
using Paneless.Core;

namespace Paneless.App.ViewModels;

public sealed partial class MainViewModel
{
    // ---------------------------------------------------------------- mirroring

    bool CanMirror() => Ready && !IsBusy && Targets.Count > 0;

    [RelayCommand(CanExecute = nameof(CanMirror))]
    async Task MirrorAsync()
    {
        var targets = Targets;
        var mirrorable = targets.Where(r => r.CanMirror).ToList();
        if (mirrorable.Count == 0)
        {
            var r = targets[0];
            if (r.NeedsPairing) { if (ShowPairDialog != null) await ShowPairDialog(r.PairAddr); await RefreshListAsync(); }
            else if (r.State == DeviceState.Unauthorized) SetStatus(Loc.F("Unlock {0} and tap Allow on the debugging prompt.", r.Name), StatusKind.Warn);
            else if (r.State == DeviceState.NotFound) SetStatus(Loc.F("{0} isn't connected. Plug it in via USB or turn on Wireless debugging (same Wi-Fi as this computer).", r.Name), StatusKind.Warn);
            else SetStatus(!r.IsNetwork
                ? Loc.F("{0} is offline. Unplug and reconnect the USB cable, or toggle USB debugging.", r.Name)
                : Loc.F("{0} is offline. Turn Wireless debugging off and on again on the device.", r.Name), StatusKind.Warn);
            return;
        }
        await MirrorRowsAsync(mirrorable);
    }

    async Task MirrorRowsAsync(IReadOnlyList<DeviceRow> rows)
    {
        IsBusy = true;
        try { foreach (var r in rows) await MirrorOneAsync(r); }
        catch (Exception ex) { SetStatus(Loc.T("Couldn't start mirroring: ") + ex.Message, StatusKind.Error); }
        finally { IsBusy = false; }
        await RefreshListAsync();
    }

    async Task MirrorOneAsync(DeviceRow r)
    {
        if (r.State == DeviceState.Mirroring) { SetStatus(Loc.F("{0} is already being mirrored.", r.Name), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would mirror {0}.", r.Name), StatusKind.Ok); return; }
        if (r.State == DeviceState.Available) SetStatus(Loc.F("Connecting to {0}…", r.Name));
        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null)
        {
            SetStatus(Loc.F("Couldn't connect to {0}. If Wireless debugging was reset on it, pair it again.", r.Name), StatusKind.Error);
            return;
        }
        string? note = null;
        var opts = Options(r);
        if (_s.Unlock!.IsReady(r.Sn))
        {
            SetStatus(Loc.F("Unlocking {0}…", r.Name));
            var res = await _s.Unlock.UnlockAsync(serial, r.Sn!, r.Name, wakeIfUnlocked: true);
            if (!res.Ok) note = res.Message;
        }
        else if (await _s.Adb!.IsScreenOnAsync(serial) == false)
        {
            // Android 17 Pixels in DOZE/OFF state send black frames to Display 0 until explicitly woken.
            await _s.Adb.ShellAsync(serial, "input keyevent KEYCODE_WAKEUP", TimeSpan.FromSeconds(5));
            await Task.Delay(350);
        }
        var session = _s.Mirrors!.Start(serial, r.Name, opts, deviceId: r.GroupId);
        MirrorStarted?.Invoke(session, r);
        if (note != null) SetStatus(Loc.F("Mirroring {0}, but: {1}", r.Name, note), StatusKind.Warn);
        else SetStatus(Loc.F("Mirroring {0}. Close its window to stop.", r.Name), StatusKind.Ok);
    }

    // ---------------------------------------------------------------- other device actions

    bool CanAct() => Ready && !IsBusy;

    [RelayCommand]
    void RunScript() => ShowScripts?.Invoke(_selectedKeys.Count > 0 ? SelectedRows.Select(r => r.Key).ToList() : null);

    [RelayCommand]
    void OpenScripts() => ShowScripts?.Invoke(null);

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task PairAsync()
    {
        if (ShowPairDialog == null) return;
        await ShowPairDialog(Selected.Select(s => s.Row.PairAddr).FirstOrDefault(a => a != null));
        await RefreshListAsync();
    }

    bool CanSetUpUnlock() => Ready && !IsBusy && UnlockTarget != null;

    [RelayCommand(CanExecute = nameof(CanSetUpUnlock))]
    async Task AutoUnlockAsync()
    {
        if (UnlockTarget is { } row && ShowUnlockDialog != null) await ShowUnlockDialog(row);
        await RefreshListAsync();
    }

    bool CanUnlockNow() => CanSetUpUnlock() && _s.Unlock != null && _s.Unlock.IsReady(UnlockTarget!.Sn);

    [RelayCommand(CanExecute = nameof(CanUnlockNow))]
    async Task UnlockNowAsync()
    {
        var row = UnlockTarget!;
        IsBusy = true;
        try
        {
            if (row.State == DeviceState.Available) SetStatus(Loc.F("Connecting to {0}…", row.Name));
            var serial = await _s.Directory!.ConnectAsync(row);
            if (serial == null) { SetStatus(Loc.F("Couldn't connect to {0}.", row.Name), StatusKind.Error); return; }
            SetStatus(Loc.F("Unlocking {0}…", row.Name));
            var res = await _s.Unlock!.UnlockAsync(serial, row.Sn!, row.Name);
            SetStatus(res.Message, res.Ok ? StatusKind.Ok : StatusKind.Warn);
        }
        finally { IsBusy = false; }
        await RefreshListAsync();
    }

    bool CanPowerTargets() => Ready && !IsBusy && Targets.Any(r => r.CanMirror);

    [RelayCommand(CanExecute = nameof(CanPowerTargets))]
    Task WakeScreenAsync() => SendPowerKeyAsync("KEYCODE_WAKEUP", "Demo mode: would wake {0}.", "Woke {0}.");

    [RelayCommand(CanExecute = nameof(CanPowerTargets))]
    Task TurnScreenOffAsync() => SendPowerKeyAsync("KEYCODE_SLEEP", "Demo mode: would turn off the screen on {0}.", "Turned off the screen on {0}.");

    async Task SendPowerKeyAsync(string keycode, string demoKey, string doneKey)
    {
        var rows = Targets.Where(r => r.CanMirror).ToList();
        if (rows.Count == 0) return;
        var who = rows.Count == 1 ? rows[0].Name : Loc.Count(rows.Count, "{0} device", "{0} devices");
        if (_s.Demo) { SetStatus(Loc.F(demoKey, who), StatusKind.Ok); return; }
        IsBusy = true;
        try
        {
            var count = 0;
            await Task.WhenAll(rows.Select(async r =>
            {
                var serial = await _s.Directory!.ConnectAsync(r);
                if (serial == null || _s.Adb == null) return;
                await _s.Adb.ShellAsync(serial, "input keyevent " + keycode, TimeSpan.FromSeconds(5));
                Interlocked.Increment(ref count);
            }));
            if (count > 0) SetStatus(Loc.F(doneKey, who), StatusKind.Ok);
            else SetStatus(Loc.F("Couldn't connect to {0}.", who), StatusKind.Error);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task RefreshAsync()
    {
        await RefreshListAsync(forceBattery: true);
        SetStatus(Loc.T("List refreshed."));
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task ConnectAsync()
    {
        var addr = ManualAddress.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(addr, @"^\d{1,3}(\.\d{1,3}){3}$")) addr += ":5555";
        if (!AdbClient.IsIpPort(addr))
        {
            SetStatus(Loc.T("Type the IP address and port shown under Wireless debugging, e.g. 192.168.2.40:37123."), StatusKind.Warn);
            return;
        }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would connect to {0}.", addr), StatusKind.Ok); return; }
        IsBusy = true;
        try
        {
            SetStatus(Loc.F("Connecting to {0}…", addr));
            var r = await _s.Adb!.ConnectAsync(addr);
            if (await _s.Adb.WaitReadyAsync(addr, TimeSpan.FromSeconds(4)))
            {
                SetStatus(Loc.F("Connected to {0}.", addr), StatusKind.Ok);
                ManualAddress = "";
            }
            else
            {
                var why = r.TimedOut ? Loc.T("no answer (same Wi-Fi? a VPN blocking the local network?)") : r.LastLine;
                SetStatus(Loc.F("Couldn't connect to {0}: {1}", addr, why), StatusKind.Error);
            }
        }
        finally { IsBusy = false; }
        await RefreshListAsync();
    }

    // ---------------------------------------------------------------- settings, apps, windows

    /// <summary>Opens the Settings page (optionally focused on a category).</summary>
    public Action<string?>? ShowSettings { get; set; }
    public Action<string?, string, DeviceGroup?>? ShowDeviceSettings { get; set; }
    public Action<DeviceRow>? ShowApps { get; set; }
    public Action<DeviceRow>? ShowFiles { get; set; }
    public Action<DeviceRow>? ShowControls { get; set; }
    public Func<Task<IReadOnlyList<string>>>? PickFilesAsync { get; set; }
    public Action<IReadOnlyList<MirrorSession>>? ArrangeWindows { get; set; }
    public Action<MirrorSession>? BringToFront { get; set; }

    /// <summary>The one device an action is for: the single selected one, or the only device around.</summary>
    DeviceRow? One => Selected is [var only] ? only.Row : _selectedKeys.Count == 0 && _rows.Count == 1 ? _rows[0] : null;

    DeviceRow? SwitchToWifiTarget =>
        One is { IsNetwork: false, Serial: { } s, State: DeviceState.Connected or DeviceState.Mirroring } r
        && !DeviceDirectory.IsEmulatorSerial(s) ? r : null;

    public bool CanSwitchToWifi => SwitchToWifiTarget != null;

    bool CanRunSwitchToWifi() => Ready && !IsBusy && SwitchToWifiTarget != null;

    [RelayCommand(CanExecute = nameof(CanRunSwitchToWifi))]
    async Task SwitchToWifiAsync()
    {
        if (SwitchToWifiTarget is not { Serial: { } serial } r) return;
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would switch {0} to Wi-Fi.", r.Name), StatusKind.Ok); return; }
        IsBusy = true;
        try
        {
            SetStatus(Loc.F("Switching {0} to Wi-Fi…", r.Name));
            var (ok, addr, msg) = await _s.Adb!.SwitchToWifiAsync(serial);
            if (ok && addr != null)
                SetStatus(Loc.F("Switched {0} to Wi-Fi ({1}). You can unplug the USB cable now.", r.Name, addr), StatusKind.Ok);
            else
                SetStatus(addr != null ? Loc.F("{0} ({1}): {2}", r.Name, addr, msg) : Loc.F("{0}: {1}", r.Name, msg), StatusKind.Error);
        }
        finally { IsBusy = false; }
        await RefreshListAsync();
    }

    [RelayCommand]
    void OpenSettings(string? category = null) => ShowSettings?.Invoke(category);

    [RelayCommand]
    void DeviceSettings()
    {
        if (One is not { } r) { SetStatus(Loc.T("Select one device first."), StatusKind.Warn); return; }
        if (r.Sn == null) { SetStatus(Loc.F("{0} needs to be paired first.", r.Name), StatusKind.Warn); return; }
        ShowDeviceSettings?.Invoke(r.GroupId, r.Name, null);
    }

    public void GroupSettings(GroupHeaderViewModel h)
    {
        if (h.Group is { } g) ShowDeviceSettings?.Invoke(null, g.Name, g);
    }

    [RelayCommand]
    void Apps()
    {
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        ShowApps?.Invoke(r);
    }

    [RelayCommand]
    void Files()
    {
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        ShowFiles?.Invoke(r);
    }

    [RelayCommand]
    void QuickControls()
    {
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        ShowControls?.Invoke(r);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScrollingScreenshotMenuLabel))]
    public partial bool IsScrollingScreenshot { get; set; }
    CancellationTokenSource? _scrollShotCts;
    public string ScrollingScreenshotMenuLabel => IsScrollingScreenshot
        ? Loc.T("Stop scrolling screenshot")
        : Loc.T("Scrolling screenshot");

    Func<nint> MirrorHwndFor(string serial) => () =>
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var session = _s.Mirrors?.Sessions.FirstOrDefault(s => s.Serial == serial && s.Kind == SessionKind.Mirror);
        if (session == null) return 0;
        try { session.Process.Refresh(); return session.Process.MainWindowHandle; }
        catch { return 0; }
    };

    [RelayCommand]
    async Task ScreenshotAsync()
    {
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would take a screenshot of {0}.", r.Name), StatusKind.Ok); return; }
        if (_s.Adb == null) return;
        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null) { SetStatus(Loc.F("Couldn't connect to {0}.", r.Name), StatusKind.Error); return; }

        SetStatus(Loc.F("Taking a screenshot of {0}…", r.Name));
        var (png, _, err) = await ScreenshotService.CaptureSingleAsync(_s.Adb, serial, displayId: 0, MirrorHwndFor(serial));
        if (png == null) { SetStatus(err ?? Loc.T("Screenshot failed: the device didn't send an image."), StatusKind.Warn); return; }
        try
        {
            var file = await ScreenshotService.SaveAsync(r.Name, png, scrolling: false);
            SetStatus(Loc.F("Screenshot saved: {0}", file), StatusKind.Ok);
            Reveal.File(file);
        }
        catch (Exception ex) { SetStatus(Loc.T("Couldn't save the screenshot: ") + ex.Message, StatusKind.Error); }
    }

    [RelayCommand]
    async Task ScrollingScreenshotAsync()
    {
        if (IsScrollingScreenshot)
        {
            _scrollShotCts?.Cancel();
            return;
        }
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would take a scrolling screenshot of {0}.", r.Name), StatusKind.Ok); return; }
        if (_s.Adb == null) return;
        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null) { SetStatus(Loc.F("Couldn't connect to {0}.", r.Name), StatusKind.Error); return; }

        IsScrollingScreenshot = true;
        using var cts = new CancellationTokenSource();
        _scrollShotCts = cts;
        try
        {
            SetStatus(Loc.F("Capturing scrolling screenshot of {0}…", r.Name));
            var res = await ScreenshotService.CaptureScrollingAsync(
                _s.Adb,
                serial,
                displayId: 0,
                control: null,
                fallbackWindow: MirrorHwndFor(serial),
                onProgress: (pages, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (IsScrollingScreenshot)
                        SetStatus(Loc.F("Capturing scrolling screenshot (page {0})… Click again to finish.", pages));
                }),
                ct: cts.Token);

            if (res.Png == null)
            {
                SetStatus(res.Error ?? Loc.T("Screenshot failed: the device didn't send an image."), StatusKind.Warn);
                return;
            }
            var file = await ScreenshotService.SaveAsync(r.Name, res.Png, scrolling: true);
            SetStatus(Loc.F("Scrolling screenshot saved ({0}): {1}", Loc.Count(res.Pages, "{0} page", "{0} pages"), file), StatusKind.Ok);
            Reveal.File(file);
        }
        catch (Exception ex) { SetStatus(Loc.T("Couldn't save the screenshot: ") + ex.Message, StatusKind.Error); }
        finally
        {
            if (_scrollShotCts == cts) _scrollShotCts = null;
            IsScrollingScreenshot = false;
        }
    }

    [RelayCommand]
    public async Task LocateAsync(DeviceRow? target = null)
    {
        var r = target ?? One;
        if (r is not { CanMirror: true }) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would flash and chime {0}.", r.Name), StatusKind.Ok); return; }
        SetStatus(Loc.F("Locating {0} (flashing & chiming)…", r.Name));
        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null || _s.Helpers == null) { SetStatus(Loc.F("Couldn't connect to {0}.", r.Name), StatusKind.Error); return; }
        var helper = await _s.Helpers.GetOrStartAsync(serial, r.Type == "Watch");
        if (helper == null || !helper.Supports("locate")) { SetStatus(Loc.F("Couldn't locate {0}.", r.Name), StatusKind.Error); return; }
        var res = await helper.LocateDeviceAsync();
        SetStatus(res.Ok ? Loc.F("Signalled {0}.", r.Name) : Loc.F("Couldn't locate {0}.", r.Name), res.Ok ? StatusKind.Ok : StatusKind.Warn);
    }

    [RelayCommand]
    public async Task PopOutCurrentAppAsync(DeviceRow? target = null)
    {
        var r = target ?? One;
        if (r is not { CanMirror: true }) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would pop out the current app of {0}.", r.Name), StatusKind.Ok); return; }
        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null || _s.Helpers == null) { SetStatus(Loc.F("Couldn't connect to {0}.", r.Name), StatusKind.Error); return; }
        var helper = await _s.Helpers.GetOrStartAsync(serial, r.Type == "Watch");
        var tasks = helper != null ? await helper.ListTasksAsync() : null;
        var current = tasks?.FirstOrDefault(t => t.DisplayId == 0 && t.Visible && !IsSystemLauncher(t.Package))
                      ?? tasks?.FirstOrDefault(t => t.DisplayId == 0 && !IsSystemLauncher(t.Package));
        if (current == null) { SetStatus(Loc.F("No open app found on {0}.", r.Name), StatusKind.Warn); return; }
        await OpenAppWindowAsync(r, current.Package);
    }

    static bool IsSystemLauncher(string pkg) =>
        pkg.Contains("launcher", StringComparison.OrdinalIgnoreCase) || pkg == "com.android.systemui";

    /// <summary>Starts a scrcpy window of another kind (app, second screen, camera) for one device.</summary>
    async Task<MirrorSession?> StartWindowAsync(DeviceRow? r, string what, Func<string, MirrorSession> start, Func<string, Task>? prepare = null,
        bool unlock = false, bool toolbar = true, bool? screenOff = null, bool setGlobalBusy = true, Action<string>? onStage = null)
    {
        if (r is not { CanMirror: true }) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return null; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would open {0} of {1}.", what, r.Name), StatusKind.Ok); return null; }
        MirrorSession? session = null;
        if (setGlobalBusy) IsBusy = true;
        var connected = false;
        try
        {
            if (r.State == DeviceState.Available)
            {
                var msg = Loc.F("Connecting to {0}…", r.Name);
                SetStatus(msg);
                onStage?.Invoke(msg);
            }
            var serial = await _s.Directory!.ConnectAsync(r);
            if (serial == null) { SetStatus(Loc.F("Couldn't connect to {0}.", r.Name), StatusKind.Error); return null; }
            connected = r.State == DeviceState.Available;
            string? note = null;
            if (unlock && _s.Unlock!.IsReady(r.Sn))
            {
                var msg = Loc.F("Unlocking {0}…", r.Name);
                SetStatus(msg);
                onStage?.Invoke(msg);
                var res = await _s.Unlock.UnlockAsync(serial, r.Sn!, r.Name, wakeIfUnlocked: !(screenOff ?? Options(r).ScreenOff));
                if (!res.Ok) note = res.Message;
            }
            if (prepare != null) await prepare(serial);
            onStage?.Invoke(Loc.T("Opening window…"));
            session = start(serial);
            // Second screens and app windows get a toolbar of their own (remote apps only if they want one).
            if (toolbar && session.Kind is SessionKind.Screen or SessionKind.App) MirrorStarted?.Invoke(session, r);
            if (note != null) SetStatus(Loc.F("Opening {0} of {1}, but: {2}", what, r.Name, note), StatusKind.Warn);
            else SetStatus(Loc.F("Opening {0} of {1}…", what, r.Name), StatusKind.Ok);
        }
        finally { if (setGlobalBusy) IsBusy = false; }
        if (connected) await RefreshListAsync();
        return session;
    }

    /// <summary>Opens a mirror or second screen in a local browser tab (set by MainWindow).</summary>
    public Func<ExportEntryKind, string, Task<string?>>? OpenInBrowserAsync { get; set; }

    [RelayCommand]
    Task MirrorInBrowser() => OpenDeviceInBrowserAsync(ExportEntryKind.Mirror);

    [RelayCommand]
    Task SecondScreenInBrowser() => OpenDeviceInBrowserAsync(ExportEntryKind.Screen);

    async Task OpenDeviceInBrowserAsync(ExportEntryKind kind)
    {
        if (One is not { CanMirror: true } r) { SetStatus(Loc.T("Select one available device first."), StatusKind.Warn); return; }
        if (OpenInBrowserAsync == null) return;
        var err = await OpenInBrowserAsync(kind, r.GroupId);
        if (err != null) SetStatus(err, StatusKind.Error);
        else SetStatus(Loc.F("Opening {0} in browser…", r.Name), StatusKind.Ok);
    }

    /// <summary>Connects and (if configured) unlocks a device on behalf of a local browser tab session.</summary>
    public async Task<(string? Serial, DeviceRow? Row, string? Error)> ConnectForBrowserAsync(
        string deviceId, bool unlock, bool wakeIfUnlocked, CancellationToken ct)
    {
        DeviceRow? r = _rows.FirstOrDefault(x => x.GroupId == deviceId || x.Serial == deviceId);
        if (r is not { CanMirror: true })
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (!_refreshing && Ready && !_s.Demo) await RefreshListAsync();
                r = _rows.FirstOrDefault(x => x.GroupId == deviceId || x.Serial == deviceId);
                if (r is { CanMirror: true }) break;
                await Task.Delay(400, ct);
            }
        }
        if (r == null) return (null, null, Loc.F("{0} isn't on the network.", _s.KnownFor(deviceId)?.Name ?? deviceId));
        if (!r.CanMirror) return (null, r, Loc.F("{0} can't be reached right now ({1}).", r.Name, Theme.Look(r.State).Text));

        var serial = await _s.Directory!.ConnectAsync(r);
        if (serial == null) return (null, r, Loc.F("Couldn't connect to {0}.", r.Name));

        if (unlock && _s.Unlock!.IsReady(r.Sn))
        {
            await _s.Unlock.UnlockAsync(serial, r.Sn!, r.Name, wakeIfUnlocked: wakeIfUnlocked);
        }
        else if (wakeIfUnlocked && await _s.Adb!.IsScreenOnAsync(serial) == false)
        {
            await _s.Adb.ShellAsync(serial, "input keyevent KEYCODE_WAKEUP", TimeSpan.FromSeconds(5));
            await Task.Delay(350, ct);
        }
        return (serial, r, null);
    }

    [RelayCommand]
    Task SecondScreen() => OpenSecondScreenAsync(One);

    /// <summary>Opens a second screen of a device (also from its mirror's toolbar).</summary>
    public Task OpenSecondScreenAsync(DeviceRow? r) =>
        StartWindowAsync(r, Loc.T("a second screen"), serial => _s.Mirrors!.StartScreen(serial, r!.Name, Options(r!), deviceId: r!.GroupId), unlock: true);

    [RelayCommand]
    Task CameraBack() => OpenCameraAsync(One, false);

    [RelayCommand]
    Task CameraFront() => OpenCameraAsync(One, true);

    /// <summary>Opens a camera, turned so the picture is upright for how the device is held (Alt+←/→ turn it further).</summary>
    public Task OpenCameraAsync(DeviceRow? r, bool front)
    {
        int? turn = null;
        return StartWindowAsync(r, front ? Loc.T("the front camera") : Loc.T("the back camera"),
            serial => _s.Mirrors!.StartCamera(serial, r!.Name, front, Options(r!), turn),
            async serial => { try { turn = await _s.Adb!.GetCameraUprightTurnAsync(serial, front); } catch { } });
    }

    /// <summary>Opens one app of a device in a window of its own (from the app manager).</summary>
    public Task OpenAppWindowAsync(DeviceRow r, string package) =>
        StartWindowAsync(r, package, serial => _s.Mirrors!.StartApp(serial, r.Name, package, Options(r)), unlock: true);

}
