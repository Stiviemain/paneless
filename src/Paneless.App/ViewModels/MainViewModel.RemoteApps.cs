using Paneless.App.Localization;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.Core;

namespace Paneless.App.ViewModels;

public sealed partial class MainViewModel
{
    // ---------------------------------------------------------------- remote apps

    /// <summary>Set by the main window: a remote app's window started (give it its icon and taskbar button, remember its place).</summary>
    public Action<MirrorSession, RemoteApp>? RemoteAppStarted { get; set; }
    /// <summary>Set by the main window: maximum usable desktop client size (W, H) for fitting new remote app windows.</summary>
    public Func<(int MaxW, int MaxH)?>? RemoteAppClientLimit { get; set; }

    /// <summary>Set by the main window: adds an app of a device to Remote apps (from the app manager); returns what happened.</summary>
    public Func<DeviceRow, string, string?, Task<string>>? AddRemoteApp { get; set; }

    /// <summary>The device a remote app is on, if it's around (by its serial number, so IP changes don't matter).</summary>
    public DeviceRow? RowFor(RemoteApp app) => _rows.FirstOrDefault(x => x.GroupId == app.DeviceId);

    public string DeviceNameFor(RemoteApp app) => RowFor(app)?.Name ?? _s.KnownFor(app.DeviceId)?.Name ?? app.DeviceId;

    readonly HashSet<string> _openingRemoteApps = new();

    /// <summary>Opens a remote app in its own window, or brings it to the front if it's open. Null if it opened, else why not.</summary>
    public async Task<string?> OpenRemoteAppAsync(RemoteApp app, bool unlock = true, Action<string>? onStage = null)
    {
        if (_s.Mirrors?.RemoteAppSession(app.Id) is { } open) { BringToFront?.Invoke(open); return null; }
        if (!_openingRemoteApps.Add(app.Id)) return null;
        try
        {
            var r = RowFor(app);
            string? why = r == null ? Loc.F("{0} isn't on the network.", DeviceNameFor(app))
                : !r.CanMirror ? Loc.F("{0} can't be reached right now ({1}).", r.Name, Theme.Look(r.State).Text) : null;
            if (why != null) { SetStatus(Loc.F("Can't open {0}: {1}", app.Name, why), StatusKind.Warn); return why; }
            if (_s.Demo) { SetStatus(Loc.F("Demo mode: would open {0} of {1}.", app.Name, r!.Name), StatusKind.Ok); return null; }
            var title = $"{app.Name} – {r!.Name}";
            var limit = RemoteAppClientLimit?.Invoke();
            var session = await StartWindowAsync(r, app.Name, serial => _s.Mirrors!.StartRemoteApp(serial, app, title, Options(r), maxClientArea: limit, deviceId: r.GroupId),
                unlock: unlock, toolbar: app.ShowToolbar, screenOff: app.ScreenOff, setGlobalBusy: false, onStage: onStage);
            if (session == null) return StatusText;
            RemoteAppStarted?.Invoke(session, app);
            return null;
        }
        finally { _openingRemoteApps.Remove(app.Id); }
    }

    /// <summary>A shortcut asked for a remote app (Paneless may have just started): waits up to 20 s for its device to
    /// show up, then opens it. Null if it opened, else why not.</summary>
    public async Task<string?> OpenRemoteAppByIdAsync(string id, Action<string>? onStage = null)
    {
        var app = _s.RemoteApps.Get(id);
        if (app == null) return Loc.T("This shortcut's app isn't in Paneless any more. Add it again on the Remote apps page.");

        if (RowFor(app) is not { CanMirror: true })
        {
            onStage?.Invoke(Loc.F("Looking for {0}…", DeviceNameFor(app)));
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var start = DateTime.UtcNow;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDevices()
            {
                if (RowFor(app) is { CanMirror: true }) signal.TrySetResult();
            }
            DevicesChanged += OnDevices;
            try
            {
                OnDevices();
                while (!signal.Task.IsCompleted && DateTime.UtcNow < deadline)
                {
                    if (!_refreshing && Ready && !_s.Demo) _ = RefreshListAsync();
                    var probeDelay = DateTime.UtcNow - start < TimeSpan.FromSeconds(5) ? 500 : 1000;
                    await Task.WhenAny(signal.Task, Task.Delay(probeDelay));
                }
            }
            finally { DevicesChanged -= OnDevices; }
        }

        return await OpenRemoteAppAsync(app, unlock: true, onStage: onStage);
    }

    /// <summary>Reopens a mirror, second screen or remote app after a network disconnect, keeping its last window bounds.</summary>
    public async Task<string?> ReconnectSessionAsync(SessionKind kind, string deviceId, string? remoteAppId, (int X, int Y, int W, int H)? windowPlace, Action<string>? onStage = null)
    {
        var r = _rows.FirstOrDefault(x => x.GroupId == deviceId && x.CanMirror);
        if (r == null) return Loc.T("Device is not ready yet.");

        if (kind == SessionKind.App && remoteAppId != null)
        {
            var app = _s.RemoteApps.Get(remoteAppId);
            if (app == null) return Loc.T("App removed.");
            return await OpenRemoteAppAsync(app, unlock: true, onStage: onStage);
        }

        if (kind == SessionKind.Screen)
        {
            var session = await StartWindowAsync(r, Loc.T("a second screen"),
                serial => _s.Mirrors!.StartScreen(serial, r.Name, Options(r), deviceId: r.GroupId, windowPlace: windowPlace),
                unlock: true, setGlobalBusy: false, onStage: onStage);
            return session != null ? null : StatusText;
        }

        if (kind == SessionKind.Mirror)
        {
            if (_s.Mirrors?.ActiveSerials.Contains(r.Serial ?? "") == true) return null;
            if (r.State == DeviceState.Available) onStage?.Invoke(Loc.F("Connecting to {0}…", r.Name));
            var serial = await _s.Directory!.ConnectAsync(r);
            if (serial == null) return Loc.F("Couldn't connect to {0}.", r.Name);
            var opts = Options(r);
            if (_s.Unlock!.IsReady(r.Sn))
            {
                onStage?.Invoke(Loc.F("Unlocking {0}…", r.Name));
                await _s.Unlock.UnlockAsync(serial, r.Sn!, r.Name, wakeIfUnlocked: true);
            }
            else if (await _s.Adb!.IsScreenOnAsync(serial) == false)
            {
                await _s.Adb.ShellAsync(serial, "input keyevent KEYCODE_WAKEUP", TimeSpan.FromSeconds(5));
                await Task.Delay(350);
            }
            onStage?.Invoke(Loc.T("Opening window…"));
            var session = _s.Mirrors!.Start(serial, r.Name, opts, deviceId: r.GroupId, windowPlace: windowPlace);
            MirrorStarted?.Invoke(session, r);
            SetStatus(Loc.F("Mirroring {0}. Close its window to stop.", r.Name), StatusKind.Ok);
            await RefreshListAsync();
            return null;
        }

        return null;
    }

    [RelayCommand]
    async Task SendFiles()
    {
        var targets = Targets;
        if (targets.Count == 0) { SetStatus(Loc.T("Select the devices to send files to."), StatusKind.Warn); return; }
        if (PickFilesAsync == null) return;
        var files = await PickFilesAsync();
        await SendFilesAsync(files, targets);
    }

    public async Task SendFilesToGroupAsync(GroupHeaderViewModel h)
    {
        if (PickFilesAsync == null) return;
        var files = await PickFilesAsync();
        await SendFilesAsync(files, Members(h).Select(m => m.Row).ToList());
    }

    /// <summary>Set by the window: exports one or more devices as connection entries for external remote tools.</summary>
    public Func<IReadOnlyList<DeviceRow>, string?, Task<string?>>? ExportDevicesAsync { get; set; }

    [RelayCommand]
    async Task ExportConnections()
    {
        if (ExportDevicesAsync == null) return;
        var picked = SelectedRows.Where(r => !r.NeedsPairing).ToList();
        if (picked.Count == 0)
            picked = Items.OfType<DeviceItemViewModel>().Select(d => d.Row).Where(r => !r.NeedsPairing).ToList();
        if (picked.Count == 0) { SetStatus(Loc.T("No paired devices to export."), StatusKind.Warn); return; }
        if (await ExportDevicesAsync(picked, null) is { Length: > 0 } msg) SetStatus(msg, StatusKind.Ok);
    }

    public async Task ExportGroupConnectionsAsync(GroupHeaderViewModel h)
    {
        if (ExportDevicesAsync == null) return;
        var rows = Members(h).Select(m => m.Row).Where(r => !r.NeedsPairing).ToList();
        if (rows.Count == 0) { SetStatus(Loc.T("No paired devices in this group to export."), StatusKind.Warn); return; }
        if (await ExportDevicesAsync(rows, h.Name) is { Length: > 0 } msg) SetStatus(msg, StatusKind.Ok);
    }

    [RelayCommand]
    void ArrangeAll() => Arrange(null);

    public void ArrangeGroup(GroupHeaderViewModel h) => Arrange(Members(h).Select(m => m.Row.Serial).OfType<string>().ToHashSet());

    void Arrange(ISet<string>? serials)
    {
        if (!OperatingSystem.IsWindows()) { SetStatus(Loc.T("Arranging windows works on Windows for now."), StatusKind.Warn); return; }
        var sessions = (_s.Mirrors?.Sessions ?? []).Where(x => x.Kind != SessionKind.Recording && (serials == null || serials.Contains(x.Serial)))
            .OrderBy(x => x.Name, NaturalComparer.Instance).ToList();
        if (sessions.Count == 0) { SetStatus(Loc.T("No mirror windows are open."), StatusKind.Warn); return; }
        ArrangeWindows?.Invoke(sessions);
        SetStatus(Loc.F("Arranged {0}.", Loc.Count(sessions.Count, "{0} window", "{0} windows")), StatusKind.Ok);
    }

    // ---------------------------------------------------------------- shortcuts

    /// <summary>Registers every device's shortcut (Windows).</summary>
    public void UpdateHotkeys()
    {
        if (!OperatingSystem.IsWindows() || _s.Demo) return;
        var map = new Dictionary<string, string>();
        foreach (var (id, p) in _s.Profiles.All)
            if (p.Hotkey is { Length: > 0 } hk) map.TryAdd(hk, id);
        GlobalHotkeys.Set(map);
        if (GlobalHotkeys.Failed.Count > 0)
            SetStatus(Loc.F("Shortcut {0} is already used by another program.", string.Join(", ", GlobalHotkeys.Failed)), StatusKind.Warn);
    }

    /// <summary>A device's shortcut was pressed: mirror it, or bring its mirror to the front.</summary>
    public async Task MirrorByIdAsync(string id)
    {
        var r = _rows.FirstOrDefault(x => x.GroupId == id);
        if (r == null) { SetStatus(Loc.F("{0} isn't on the network.", _s.KnownFor(id)?.Name ?? id), StatusKind.Warn); return; }
        if (r.State == DeviceState.Mirroring && _s.Mirrors?.Sessions.FirstOrDefault(x => x.Serial == r.Serial && x.Kind == SessionKind.Mirror) is { } session)
        {
            BringToFront?.Invoke(session);
            return;
        }
        if (!r.CanMirror) { SetStatus(Loc.F("{0} can't be mirrored right now.", r.Name), StatusKind.Warn); return; }
        await MirrorRowsAsync([r]);
    }

    // ---------------------------------------------------------------- groups

    bool HasSelection() => _selectedKeys.Count > 0;

    /// <summary>Moves the selected devices into a group; null takes them out of their group.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    void MoveToGroup(DeviceGroup? group)
    {
        var rows = SelectedRows;
        if (rows.Count == 0) return;
        _s.Groups.Assign(rows.Select(r => r.GroupId), group);
        var who = rows.Count == 1 ? rows[0].Name : Loc.Count(rows.Count, "{0} device", "{0} devices");
        SetStatus(group == null ? Loc.F(rows.Count == 1 ? "Took {0} out of its group." : "Took {0} out of their groups.", who) : Loc.F("Moved {0} to {1}.", who, group.Name), StatusKind.Ok);
    }

    /// <summary>Creates a group, with the selected devices in it.</summary>
    [RelayCommand]
    async Task NewGroupAsync()
    {
        if (PromptAsync == null) return;
        var rows = SelectedRows;
        var name = await PromptAsync(Loc.T("New group"),
            rows.Count > 0 ? Loc.F("A name for the group. The {0} go into it.", Loc.Count(rows.Count, "{0} selected device", "{0} selected devices")) : Loc.T("A name for the group, e.g. Test lab or Family tablets."),
            "");
        if (GroupStore.Clean(name) is not { } clean) return;
        var existed = _s.Groups.Find(clean) != null;
        var group = _s.Groups.Create(clean);
        if (rows.Count > 0) _s.Groups.Assign(rows.Select(r => r.GroupId), group);
        SetStatus(existed ? Loc.F("Moved the selected devices to {0}.", group.Name) : Loc.F("Created the group {0}.", group.Name), StatusKind.Ok);
    }

    [RelayCommand]
    void CollapseAll() => SetAllCollapsed(true);

    [RelayCommand]
    void ExpandAll() => SetAllCollapsed(false);

    void SetAllCollapsed(bool collapsed)
    {
        foreach (var g in _s.Groups.Groups) g.Collapsed = collapsed;
        _s.Groups.Data.OthersCollapsed = collapsed;
        _s.Groups.Save();
    }

    IEnumerable<DeviceItemViewModel> Members(GroupHeaderViewModel h)
    {
        if (h.Group is { } g) return _items.Values.Where(i => g.Members.Contains(i.Row.GroupId));
        return _items.Values.Where(i => _s.Groups.GroupOf(i.Row.GroupId) == null);
    }

    public void ToggleGroup(GroupHeaderViewModel h) => _s.Groups.SetCollapsed(h.Group, !h.IsCollapsed);

    public void SelectGroup(GroupHeaderViewModel h)
    {
        if (h.IsCollapsed) _s.Groups.SetCollapsed(h.Group, false);
        Select(Members(h).Select(m => m.Key));
    }

    public Task MirrorGroupAsync(GroupHeaderViewModel h)
    {
        var rows = Members(h).Select(m => m.Row).Where(r => r.CanMirror && r.State != DeviceState.Mirroring)
            .OrderBy(r => r.Name, NaturalComparer.Instance).ToList();
        if (rows.Count == 0) { SetStatus(Loc.F("Nothing in {0} to mirror right now.", h.Name), StatusKind.Warn); return Task.CompletedTask; }
        return MirrorRowsAsync(rows);
    }

    public void RunScriptOnGroup(GroupHeaderViewModel h) =>
        ShowScripts?.Invoke(Members(h).Where(m => m.Row.CanMirror).Select(m => m.Key).ToList());

    public async Task RenameGroupAsync(GroupHeaderViewModel h)
    {
        if (h.Group is not { } g || PromptAsync == null) return;
        var name = await PromptAsync(Loc.T("Rename group"), Loc.T("A new name for the group."), g.Name);
        if (name == null || GroupStore.Clean(name) == g.Name) return;
        if (!_s.Groups.Rename(g, name))
            SetStatus(GroupStore.Clean(name) == null ? Loc.T("A group needs a name.") : Loc.F("There's already a group called {0}.", GroupStore.Clean(name)), StatusKind.Warn);
    }

    public async Task DeleteGroupAsync(GroupHeaderViewModel h)
    {
        if (h.Group is not { } g) return;
        if (g.Members.Count > 0 && ConfirmAsync != null
            && !await ConfirmAsync(Loc.T("Delete group"), Loc.F("Delete the group \"{0}\"? Its {1} move to Other devices; nothing changes on the devices themselves.", g.Name, Loc.Count(g.Members.Count, "{0} device", "{0} devices"))))
            return;
        _s.Groups.Delete(g);
        SetStatus(Loc.F("Deleted the group {0}.", g.Name));
    }

    public void MoveGroup(GroupHeaderViewModel h, int delta)
    {
        if (h.Group is { } g) _s.Groups.Move(g, delta);
    }
}
