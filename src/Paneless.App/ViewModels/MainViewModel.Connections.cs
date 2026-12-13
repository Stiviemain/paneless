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
    // ---------------------------------------------------------------- when devices connect

    readonly Dictionary<MirrorSession, int> _staleNetworkStrikes = new();

    void CheckStaleNetworkSessions()
    {
        if (_s.Mirrors == null) return;
        var active = _s.Mirrors.Sessions;
        foreach (var dead in _staleNetworkStrikes.Keys.Where(s => !active.Contains(s)).ToList())
            _staleNetworkStrikes.Remove(dead);

        var healthy = _rows
            .Where(r => r.Serial != null && r.State is DeviceState.Connected or DeviceState.Mirroring)
            .Select(r => r.Serial!)
            .ToHashSet();

        foreach (var s in active)
        {
            if (s.StoppedByUs || s.Kind is not (SessionKind.Mirror or SessionKind.Screen or SessionKind.App)) continue;
            if (!DeviceDirectory.IsNetworkSerial(s.Serial)) continue;
            if (DateTime.UtcNow - s.Started < TimeSpan.FromSeconds(8)) continue;

            if (healthy.Contains(s.Serial))
            {
                _staleNetworkStrikes.Remove(s);
                continue;
            }

            var strikes = _staleNetworkStrikes.GetValueOrDefault(s) + 1;
            if (strikes < 2)
            {
                _staleNetworkStrikes[s] = strikes;
                continue;
            }

            _staleNetworkStrikes.Remove(s);
            BeforeNetworkReconnectStop?.Invoke(s);
            MirrorManager.StopForReconnect(s);
            var serial = s.Serial;
            _ = Task.Run(async () =>
            {
                try { if (_s.Adb != null) await _s.Adb.DisconnectAsync(serial); } catch { }
            });
        }
    }

    static readonly TimeSpan BackgroundIdleDisconnectDelay = TimeSpan.FromMinutes(5);
    readonly HashSet<string> _handledSerials = new();             // connections whose on-connect actions already ran
    readonly HashSet<string> _sleptGroupIds = new();              // devices Paneless itself disconnected in background
    readonly HashSet<string> _disconnectingSerials = new();       // in-flight background disconnects
    readonly Dictionary<string, DateTime> _connectTried = new();  // by device id: last automatic connect attempt

    bool NeedsBackgroundConnection(DeviceRow r)
    {
        var p = _s.EffectiveFor(r.GroupId);
        var isWatch = r.Type == "Watch";
        var devP = _s.Profiles.Get(r.GroupId);
        var wantSync = (p.ClipboardSync && (!isWatch || devP?.ClipboardSync == true))
                    || (p.AutoDownloadMedia && (!isWatch || devP?.AutoDownloadMedia == true))
                    || (p.AutoCopyOtp && (!isWatch || devP?.AutoCopyOtp == true));
        return wantSync || p.AutoMirror || p.OnConnectScripts.Count > 0;
    }

    /// <summary>Connects known devices by themselves, runs their on-connect scripts once per connection,
    /// and starts mirroring for devices set to mirror by themselves.</summary>
    void Automate()
    {
        if (_s.Demo || _s.Directory == null) return;
        var connected = _rows.Where(r => r.Serial != null && r.State is DeviceState.Connected or DeviceState.Mirroring).ToList();
        _handledSerials.IntersectWith(connected.Select(r => r.Serial!));   // a device that left counts as new when it's back
        // If a sleeping device completely left Wi-Fi (no longer seen via mDNS), forget its sleep marker so returning later runs on-connect actions.
        var seenGroups = _rows.Select(r => r.GroupId).ToHashSet();
        _sleptGroupIds.IntersectWith(seenGroups);

        if (S.AutoConnect && !IsBusy)
            foreach (var r in _rows.Where(r => r.State == DeviceState.Available && r.Sn != null))
            {
                // While Paneless is in the background with battery-saving enabled, leave idle Wi-Fi devices sleeping in Available state.
                if (!IsForeground && S.DisconnectInBackground && !NeedsBackgroundConnection(r)) continue;
                if (_connectTried.TryGetValue(r.GroupId, out var t) && DateTime.UtcNow - t < TimeSpan.FromSeconds(30)) continue;
                _connectTried[r.GroupId] = DateTime.UtcNow;
                _ = AutoConnectAsync(r);
            }

        foreach (var r in connected)
        {
            if (!_handledSerials.Add(r.Serial!)) continue;
            // Reconnecting after Paneless's own background sleep shouldn't re-run on-connect scripts or pop open AutoMirror.
            if (_sleptGroupIds.Remove(r.GroupId)) continue;
            var p = _s.EffectiveFor(r.GroupId);
            if (p.OnConnectScripts.Count > 0) _ = RunOnConnectAsync(r, p.OnConnectScripts);
            if (p.AutoMirror && r.State == DeviceState.Connected) _ = MirrorRowsAsync([r]);
        }
    }

    /// <summary>When Paneless has been minimized or in the notification area for 5 minutes, drops idle Wi-Fi ADB
    /// connections so phones can enter Android Deep Doze. Reconnects automatically as soon as Paneless is opened
    /// or any action/shortcut/MCP tool targets the device.</summary>
    void DisconnectIdleInBackground()
    {
        if (IsForeground || !S.DisconnectInBackground || _s.Adb == null) return;
        if (_backgroundSince is not { } bg || DateTime.UtcNow - bg < BackgroundIdleDisconnectDelay) return;

        foreach (var r in _rows.Where(r => r.IsNetwork && r.Serial != null && r.State == DeviceState.Connected))
        {
            var serial = r.Serial!;
            if (_disconnectingSerials.Contains(serial)) continue;
            if (NeedsBackgroundConnection(r)) continue;
            if (IsDeviceBusyInUi?.Invoke(r) == true) continue;
            if (_s.Mirrors != null && _s.Mirrors.Sessions.Any(s => s.IsRunning && s.Serial == serial)) continue;
            // Don't interrupt a recent helper/MCP call.
            if (_s.Helpers?.TryGet(serial) is { } h && DateTime.UtcNow - h.LastUsed < TimeSpan.FromMinutes(2)) continue;

            _disconnectingSerials.Add(serial);
            _sleptGroupIds.Add(r.GroupId);
            var connectAddr = r.ConnectAddr;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_s.Helpers != null) await _s.Helpers.DisconnectAsync(serial);
                    await _s.Adb.DisconnectAsync(serial);
                    if (!string.IsNullOrEmpty(connectAddr) && !string.Equals(connectAddr, serial, StringComparison.OrdinalIgnoreCase))
                        await _s.Adb.DisconnectAsync(connectAddr);
                }
                catch { }
                finally { Dispatcher.UIThread.Post(() => _disconnectingSerials.Remove(serial)); }
            });
        }
    }

    async Task AutoConnectAsync(DeviceRow r)
    {
        try
        {
            if (await _s.Directory!.ConnectAsync(r) != null)
            {
                SetStatus(Loc.F("Connected to {0}.", r.Name), StatusKind.Ok);
                await RefreshListAsync();
            }
        }
        catch { /* tried again in 30 s */ }
    }

    async Task RunOnConnectAsync(DeviceRow r, IReadOnlyList<string> scriptIds)
    {
        var all = _s.AllScripts();
        var scripts = scriptIds.Select(id => all.FirstOrDefault(s => s.Id == id)).OfType<AdbScript>().ToList();
        if (scripts.Count == 0 || _s.Adb == null) return;
        var runner = new ScriptRunner(_s.Adb);
        var results = new List<string>();
        var log = new System.Text.StringBuilder();
        foreach (var sc in scripts)
        {
            var values = ScriptText.Placeholders(sc.Commands).ToDictionary(p => p.Name, p => p.Default ?? "");
            try
            {
                var res = await runner.RunAsync(r.Serial!, r.Name, sc, values);
                results.Add($"{sc.Name} {(res.Ok ? "✓" : "✗")}");
                log.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {r.Name}: {sc.Name} {(res.Ok ? "ok" : "FAILED")}");
                foreach (var st in res.Steps) log.AppendLine($"  $ {st.Command}\n  {st.Result.Output.Trim().Replace("\n", "\n  ")}{(st.Error != null ? "\n  ! " + st.Error : "")}");
            }
            catch (Exception ex) { results.Add($"{sc.Name} ✗"); log.AppendLine($"{r.Name}: {sc.Name} error {ex.Message}"); }
        }
        try { Directory.CreateDirectory(AppPaths.LogDir); await File.AppendAllTextAsync(Path.Combine(AppPaths.LogDir, "on-connect.log"), log.ToString()); } catch { }
        var ok = results.All(x => x.EndsWith('✓'));
        Dispatcher.UIThread.Post(() => SetStatus(Loc.F("{0} connected: ran {1}", r.Name, string.Join(", ", results)), ok ? StatusKind.Ok : StatusKind.Warn));
    }

    // ---------------------------------------------------------------- files

    /// <summary>Installs APKs and copies other files to devices (from a drop on the list or "Send files…").</summary>
    public async Task SendFilesAsync(IReadOnlyList<string> files, IReadOnlyList<DeviceRow> targets)
    {
        var rows = targets.Where(t => t.CanMirror).ToList();
        if (files.Count == 0) return;
        if (rows.Count == 0) { SetStatus(Loc.T("None of those devices is on the network."), StatusKind.Warn); return; }
        if (_s.Demo) { SetStatus(Loc.F("Demo mode: would send {0} to {1}.", Loc.Count(files.Count, "{0} file", "{0} files"), Loc.Count(rows.Count, "{0} device", "{0} devices")), StatusKind.Ok); return; }
        var apks = files.Count(f => f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));
        SetStatus(Loc.F("Sending {0} to {1}…", Loc.Count(files.Count, "{0} file", "{0} files"), (rows.Count == 1 ? rows[0].Name : Loc.Count(rows.Count, "{0} device", "{0} devices"))));
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.WhenAll(rows.Select(async r =>
        {
            var serial = await _s.Directory!.ConnectAsync(r);
            if (serial == null) { failures.Add(Loc.F("{0}: couldn't connect", r.Name)); return; }
            var target = _s.EffectiveFor(r.GroupId).PushTarget;
            foreach (var f in files)
            {
                var res = f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
                    ? await _s.Adb!.InstallAsync(serial, f)
                    : await _s.Adb!.PushAsync(serial, f, target);
                if (!res.Ok) failures.Add($"{r.Name}: {Path.GetFileName(f)} – {res.LastLine}");
            }
        }));
        var what = apks == files.Count ? Loc.F("Installed {0}", Loc.Count(apks, "{0} app", "{0} apps")) : apks == 0 ? Loc.F("Copied {0}", Loc.Count(files.Count, "{0} file", "{0} files")) : Loc.F("Installed {0} and copied {1}", Loc.Count(apks, "{0} app", "{0} apps"), Loc.Count(files.Count - apks, "{0} file", "{0} files"));
        if (failures.IsEmpty) SetStatus(Loc.F("{0} on {1}.", what, (rows.Count == 1 ? rows[0].Name : Loc.Count(rows.Count, "{0} device", "{0} devices"))), StatusKind.Ok);
        else SetStatus(Loc.F("Some didn't work: {0}", string.Join("; ", failures.Take(3))), StatusKind.Error);
    }

    /// <summary>The devices a drop on this list item means: a group's devices, or the selection if the item is part of it.</summary>
    public IReadOnlyList<DeviceRow> DropTargets(object? item) => item switch
    {
        GroupHeaderViewModel h => Members(h).Select(m => m.Row).ToList(),
        DeviceItemViewModel d when _selectedKeys.Contains(d.Key) => SelectedRows,
        DeviceItemViewModel d => [d.Row],
        _ => [],
    };

    /// <summary>Usable devices first, then ones that still need pairing, then group members that aren't around.</summary>
    static int Rank(DeviceItemViewModel d) => d.Row.State == DeviceState.NotFound ? 2 : d.Row.NeedsPairing ? 1 : 0;

    static string CountText(List<DeviceItemViewModel> members)
    {
        if (members.Count == 0) return Loc.T("empty: right-click a device › Move to group");
        var online = members.Count(m => !m.IsMissing);
        var mirroring = members.Count(m => m.Row.State == DeviceState.Mirroring);
        var text = online == members.Count ? Loc.Count(members.Count, "{0} device", "{0} devices") : Loc.F("{0} of {1} on the network", online, members.Count);
        return mirroring > 0 ? Loc.F("{0} · {1} mirroring", text, mirroring) : text;
    }


    /// <summary>Makes <paramref name="target"/> equal to <paramref name="want"/> with as few changes as possible,
    /// so the list keeps its scroll position.</summary>
    static void SyncList(ObservableCollection<object> target, List<object> want)
    {
        var wanted = new HashSet<object>(want, ReferenceEqualityComparer.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!wanted.Contains(target[i])) target.RemoveAt(i);
        for (var i = 0; i < want.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], want[i])) continue;
            var at = -1;
            for (var j = i + 1; j < target.Count; j++) if (ReferenceEquals(target[j], want[i])) { at = j; break; }
            if (at >= 0) target.RemoveAt(at);
            target.Insert(i, want[i]);
        }
        while (target.Count > want.Count) target.RemoveAt(target.Count - 1);
    }

    void SetStatus(string text, StatusKind kind = StatusKind.Info)
    {
        StatusText = text;
        StatusBrush = Theme.For(kind);
    }

    // ---------------------------------------------------------------- selection

    public IReadOnlyCollection<string> SelectedKeys => _selectedKeys;

    public void SetSelection(IEnumerable<DeviceItemViewModel> items)
    {
        _selectedKeys.Clear();
        foreach (var i in items) _selectedKeys.Add(i.Key);
        UpdateSelectionState();
    }

    List<DeviceItemViewModel> Selected => _selectedKeys.Select(k => _items.GetValueOrDefault(k)).OfType<DeviceItemViewModel>().ToList();
    public IReadOnlyList<DeviceRow> SelectedRows => Selected.Select(s => s.Row).ToList();
    public bool SelectionHasGroup => Selected.Any(s => _s.Groups.GroupOf(s.Row.GroupId) != null);

    /// <summary>The selected devices; with nothing selected and just one device around, that one.</summary>
    IReadOnlyList<DeviceRow> Targets =>
        _selectedKeys.Count > 0 ? SelectedRows
        : _rows.Count == 1 ? [_rows[0]] : [];

    DeviceRow? UnlockTarget => Selected is [{ Row.CanSetUpUnlock: true } one] ? one.Row : null;

    void UpdateSelectionState()
    {
        var sel = Selected;
        MirrorLabel = sel is [{ Row.NeedsPairing: true }] ? Loc.T("Pair…") : sel.Count > 1 ? Loc.F("Mirror {0}", sel.Count) : Loc.T("Mirror");
        SelectionText = sel.Count > 1 ? Loc.F("{0} selected", sel.Count) : "";
        MirrorCommand.NotifyCanExecuteChanged();
        AutoUnlockCommand.NotifyCanExecuteChanged();
        UnlockNowCommand.NotifyCanExecuteChanged();
        WakeScreenCommand.NotifyCanExecuteChanged();
        TurnScreenOffCommand.NotifyCanExecuteChanged();
        MoveToGroupCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSwitchToWifi));
        SwitchToWifiCommand.NotifyCanExecuteChanged();
        SelectionChanged?.Invoke();
    }

    /// <summary>Opens the group manager at the group of the first selected device.</summary>
    [RelayCommand]
    void ManageGroups() => ShowGroups?.Invoke(Selected.Select(s => _s.Groups.GroupOf(s.Row.GroupId)).FirstOrDefault(g => g != null));

    /// <summary>Selects exactly these devices (expanding their group so they can be seen).</summary>
    void Select(IEnumerable<string> keys)
    {
        _selectedKeys.Clear();
        _selectedKeys.UnionWith(keys);
        Rebuild();
    }

}
