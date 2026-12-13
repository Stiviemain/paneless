using Paneless.App.Localization;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.Core;

namespace Paneless.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    readonly AppServices _s;
    readonly DispatcherTimer _timer;
    bool _refreshing;
    IReadOnlyList<DeviceRow> _rows = [];
    readonly Dictionary<string, DeviceItemViewModel> _items = new();          // by key: on the network + missing group members
    readonly Dictionary<DeviceGroup, GroupHeaderViewModel> _headers = new();
    GroupHeaderViewModel? _othersHeader;
    readonly HashSet<string> _selectedKeys = new();

    public MainViewModel(AppServices services)
    {
        _s = services;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => { if (!IsBusy) await RefreshListAsync(); };
        if (_s.Mirrors != null)
            _s.Mirrors.Failed += (session, why) => Dispatcher.UIThread.Post(() =>
                SetStatus(Loc.F("Mirroring {0} stopped. {1}", session.Name, why), StatusKind.Error));
        _s.Groups.Changed += () => Dispatcher.UIThread.Post(Rebuild);
        _s.Profiles.Changed += () => Dispatcher.UIThread.Post(UpdateHotkeys);
        if (OperatingSystem.IsWindows())
            GlobalHotkeys.Pressed += id => Dispatcher.UIThread.Post(() => _ = MirrorByIdAsync(id));
    }

    // ---------------------------------------------------------------- set by the window

    /// <summary>Opens the pair dialog (optionally pre-filled) and waits for it to close.</summary>
    public Func<string?, Task>? ShowPairDialog { get; set; }
    /// <summary>Opens the auto-unlock dialog for a device.</summary>
    public Func<DeviceRow, Task>? ShowUnlockDialog { get; set; }
    /// <summary>Opens (or brings forward) the Scripts window; with keys, exactly those devices are ticked.</summary>
    public Action<IReadOnlyCollection<string>?>? ShowScripts { get; set; }
    /// <summary>A mirror just started (the window adds its toolbar).</summary>
    public Action<MirrorSession, DeviceRow>? MirrorStarted { get; set; }
    /// <summary>Asks for a line of text (title, message, initial value); null = cancelled.</summary>
    public Func<string, string, string, Task<string?>>? PromptAsync { get; set; }
    /// <summary>Asks to confirm (title, message); true = go ahead.</summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    /// <summary>Opens (or brings forward) the group manager, showing this group.</summary>
    public Action<DeviceGroup?>? ShowGroups { get; set; }
    /// <summary>Opens (or brings forward) the quick setup guide.</summary>
    public Action? ShowOnboarding { get; set; }
    /// <summary>Called before closing a hung/black network session for reconnect so its window position can be saved.</summary>
    public Action<MirrorSession>? BeforeNetworkReconnectStop { get; set; }
    /// <summary>Raised when the selected devices change.</summary>
    public event Action? SelectionChanged;

    /// <summary>Raised after the list was rebuilt: the window re-applies <see cref="SelectedKeys"/>.</summary>
    public event Action? ListSynced;
    /// <summary>Raised after every refresh (the Scripts window keeps its device list up to date with it).</summary>
    public event Action? DevicesChanged;

    // ---------------------------------------------------------------- pages (navigation bar)

    /// <summary>Devices, Wall, Logs, Automation, Inventory or Claude.</summary>
    [ObservableProperty] public partial string Page { get; set; } = "Devices";
    public bool IsDevicesPage => Page == "Devices";
    public bool IsWallPage => Page == "Wall";
    public bool IsLogsPage => Page == "Logs";
    public bool IsAutomationPage => Page == "Automation";
    public bool IsInventoryPage => Page == "Inventory";
    public bool IsAssistantsPage => Page == "Assistants";
    public bool IsRemoteAppsPage => Page == "RemoteApps";
    public bool IsSettingsPage => Page == "Settings";

    partial void OnPageChanged(string value)
    {
        foreach (var p in new[] { nameof(IsDevicesPage), nameof(IsWallPage), nameof(IsLogsPage), nameof(IsAutomationPage), nameof(IsInventoryPage), nameof(IsAssistantsPage), nameof(IsRemoteAppsPage), nameof(IsSettingsPage) })
            OnPropertyChanged(p);
    }

    [RelayCommand]
    void Go(string page) => Page = page;

    [RelayCommand]
    void OpenOnboarding() => ShowOnboarding?.Invoke();

    /// <summary>Runs scripts, recipes, restarts and commands on devices (Recipes, Scheduled tasks, Claude).</summary>
    public DeviceActions Actions => _actions ??= new DeviceActions(_s, () => _rows);
    DeviceActions? _actions;

    /// <summary>The battery reading of a device (by adb serial), if known.</summary>
    public BatteryInfo? BatteryOf(string serial) => _battery.TryGetValue(serial, out var b) ? b.Info : null;

    /// <summary>Lets other windows (toolbars) show a message in the status line.</summary>
    public void Report(string text, StatusKind kind = StatusKind.Info) => SetStatus(text, kind);

    // ---------------------------------------------------------------- what the window shows

    public string Title => $"Paneless {AppServices.Version}";
    public GroupStore Groups => _s.Groups;

    /// <summary>The list as shown: group headings and the devices under them.</summary>
    public ObservableCollection<object> Items { get; } = new();

    /// <summary>Devices on the network (not missing group members), for the Scripts window.</summary>
    public IReadOnlyList<DeviceRow> NetworkRows => _rows;

    public IReadOnlyList<SizeChoice> MaxSizes { get; } = [new("Full resolution", Loc.T("Full resolution")), new("1920 px", "1920 px"), new("1600 px", "1600 px"), new("1280 px", "1280 px"), new("1024 px", "1024 px")];
    public string Tip => OperatingSystem.IsMacOS()
        ? Loc.T("⌘- or Shift-click to select several · double-click to mirror · right-click for more")
        : Loc.T("Ctrl- or Shift-click to select several · double-click to mirror · right-click for more");

    [ObservableProperty] public partial string StatusText { get; set; } = Loc.T("Starting…");
    [ObservableProperty] public partial IBrush StatusBrush { get; set; } = Theme.Dim;
    [ObservableProperty] public partial bool IsEmpty { get; set; } = true;
    [ObservableProperty] public partial string EmptyText { get; set; } = Loc.T("Looking for devices…");
    public bool ShowEmptySetupGuide => IsEmpty && !HasSearch && Ready;
    [ObservableProperty] public partial string ManualAddress { get; set; } = "";
    [ObservableProperty] public partial string MirrorLabel { get; set; } = Loc.T("Mirror");
    [ObservableProperty] public partial string Summary { get; set; } = Loc.T("Plug in a device via USB or turn on Wireless debugging");
    [ObservableProperty] public partial string SelectionText { get; set; } = "";
    public bool ShowSelectionBadge => !string.IsNullOrEmpty(SelectionText);
    partial void OnSelectionTextChanged(string value) => OnPropertyChanged(nameof(ShowSelectionBadge));

    [ObservableProperty] public partial string Search { get; set; } = "";
    public bool HasSearch => !string.IsNullOrEmpty(Search);

    [ObservableProperty] public partial bool IsAiActive { get; set; }
    [ObservableProperty] public partial bool HasLogCrashes { get; set; }

    /// <summary>True while the list is being rebuilt: selection changes then come from the rebuild, not the user.</summary>
    public bool Syncing { get; private set; }

    partial void OnSearchChanged(string value) { OnPropertyChanged(nameof(HasSearch)); OnPropertyChanged(nameof(ShowEmptySetupGuide)); Rebuild(); }

    [RelayCommand]
    void ClearSearch() => Search = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MirrorCommand), nameof(PairCommand), nameof(AutoUnlockCommand),
                                nameof(UnlockNowCommand), nameof(WakeScreenCommand), nameof(TurnScreenOffCommand),
                                nameof(RefreshCommand), nameof(ConnectCommand), nameof(SwitchToWifiCommand))]
    public partial bool IsBusy { get; set; }

    bool Ready => _s.Tools != null || _s.Demo;

    // ---------------------------------------------------------------- mirror options (saved in settings.json)

    AppSettings S => _s.Data.Settings;
    void SaveSettings() { if (_s.Demo) return; try { _s.Data.SaveSettings(); } catch { /* not fatal */ } }

    public bool ScreenOff
    {
        get => S.ScreenOff;
        set
        {
            if (S.ScreenOff == value) return;
            S.ScreenOff = value; SaveSettings();
            OnPropertyChanged(); OnPropertyChanged(nameof(KeepAwake)); OnPropertyChanged(nameof(KeepAwakeEnabled));
        }
    }

    /// <summary>A dark screen still counts as "on" for Android and would time out and lock mid-mirror,
    /// so Keep awake is forced on while the screen is kept off.</summary>
    public bool KeepAwake
    {
        get => S.ScreenOff || S.KeepAwake;
        set { if (S.ScreenOff || S.KeepAwake == value) return; S.KeepAwake = value; SaveSettings(); OnPropertyChanged(); }
    }

    public bool KeepAwakeEnabled => !S.ScreenOff;
    public bool LockOnClose { get => S.LockOnClose; set { if (S.LockOnClose == value) return; S.LockOnClose = value; SaveSettings(); OnPropertyChanged(); } }
    public bool Audio { get => S.Audio; set { if (S.Audio == value) return; S.Audio = value; SaveSettings(); OnPropertyChanged(); } }
    public bool OnTop { get => S.OnTop; set { if (S.OnTop == value) return; S.OnTop = value; SaveSettings(); OnPropertyChanged(); } }

    public SizeChoice MaxSize
    {
        get => MaxSizes.FirstOrDefault(c => c.Value == S.MaxSize) ?? MaxSizes[1];
        set { if (value == null || S.MaxSize == value.Value) return; S.MaxSize = value.Value; SaveSettings(); OnPropertyChanged(); }
    }

    /// <summary>Re-reads the mirror options (after the Settings window changed them).</summary>
    public void SettingsChanged()
    {
        OnPropertyChanged(nameof(ScreenOff)); OnPropertyChanged(nameof(KeepAwake)); OnPropertyChanged(nameof(KeepAwakeEnabled));
        OnPropertyChanged(nameof(LockOnClose));
        OnPropertyChanged(nameof(Audio)); OnPropertyChanged(nameof(OnTop)); OnPropertyChanged(nameof(MaxSize));
        UpdateHotkeys();
    }

    /// <summary>A device's own settings, else its group's, else the defaults.</summary>
    MirrorOptions Options(DeviceRow r) => _s.EffectiveFor(r.GroupId).ToMirrorOptions();

    // ---------------------------------------------------------------- start-up and refresh

    public async Task StartAsync()
    {
        if (!Ready)
        {
            OnPropertyChanged(nameof(ShowEmptySetupGuide));
            EmptyText = Loc.F("scrcpy wasn't found on this computer.\n\n{0}\n\nThen restart Paneless.", ToolLocator.InstallHint);
            SetStatus(Loc.T("scrcpy and adb are needed to mirror devices."), StatusKind.Error);
            return;
        }
        if (!_s.Demo)
        {
            SetStatus(Loc.T("Starting…"));
            await _s.Adb!.StartServerAsync();
            var discoveryTask = _s.Adb.IsDiscoveryAvailableAsync();
            await RefreshListAsync();
            var discovery = await discoveryTask;
            SetStatus(discovery
                ? Loc.T("Watching the network. The list updates every few seconds.")
                : Loc.T("Automatic discovery isn't available here; use Add device › Connect by address."),
                discovery ? StatusKind.Info : StatusKind.Warn);
        }
        else
        {
            await RefreshListAsync();
            SetStatus(Loc.T("Watching the network. The list updates every few seconds."));
        }
        UpdateHotkeys();
        _timer.Start();
    }

    /// <summary>True when the main Paneless window is visible and not minimized.</summary>
    public bool IsForeground { get; private set; } = true;
    DateTime? _backgroundSince;
    /// <summary>Set by MainWindow: returns true while a helper daemon on <c>serial</c> is needed by a background watcher or open tool window.</summary>
    public Func<string, bool>? IsHelperPinned { get; set; }
    /// <summary>Set by MainWindow: returns true while <c>row</c> has an open tool window, live logcat, active mirror or background sync watcher.</summary>
    public Func<DeviceRow, bool>? IsDeviceBusyInUi { get; set; }

    /// <summary>Tracks whether Paneless is in the foreground (visible & not minimized) vs background/tray.
    /// Returning to the foreground immediately reconnects any Wi-Fi devices that went to sleep in the background.</summary>
    public void SetForeground(bool active)
    {
        if (IsForeground == active) return;
        IsForeground = active;
        if (active)
        {
            _backgroundSince = null;
            _connectTried.Clear();
            if (Ready && !_s.Demo) _ = RefreshListAsync();
        }
        else
        {
            _backgroundSince = DateTime.UtcNow;
        }
    }

    public async Task RefreshListAsync(bool forceBattery = false)
    {
        if (_refreshing || !Ready) return;
        _refreshing = true;
        try
        {
            _rows = _s.Demo ? AppServices.DemoRows() : await _s.Directory!.GetRowsAsync(_s.Mirrors!.ActiveSerials);
            Rebuild();
            if (!_s.Demo) CheckStaleNetworkSessions();
            Automate();
            UpdateBatteries(forceBattery);
            if (!_s.Demo && _s.Helpers != null)
            {
                var connected = _rows.Where(r => r.Serial != null && r.State is DeviceState.Connected or DeviceState.Mirroring)
                    .Select(r => r.Serial!).ToHashSet();
                _s.Helpers.PruneDisconnected(connected);
                _s.Helpers.PruneIdle(IsHelperPinned);
            }
            if (!_s.Demo) DisconnectIdleInBackground();
        }
        catch (Exception ex) { SetStatus(Loc.T("Refresh failed: ") + ex.Message, StatusKind.Error); }
        finally { _refreshing = false; }
    }

    /// <summary>Builds the list as shown: one section per group (in your order), then "Other devices".
    /// Without any groups it's a plain list, as before.</summary>
    void Rebuild()
    {
        var groups = _s.Groups;
        var q = Search.Trim();
        var searching = q.Length > 0;

        // Device items: one per device on the network, plus group members that aren't on it.
        var keep = new HashSet<string>();
        foreach (var r in _rows) keep.Add(Upsert(r).Key);
        var onNetwork = _rows.Select(r => r.GroupId).ToHashSet();
        var groupOf = new Dictionary<string, DeviceGroup>();
        foreach (var g in groups.Groups)
            foreach (var id in g.Members)
            {
                groupOf.TryAdd(id, g);
                if (!onNetwork.Contains(id)) keep.Add(Upsert(DeviceRow.Missing(id, _s.KnownFor(id))).Key);
            }
        foreach (var k in _items.Keys.Where(k => !keep.Contains(k)).ToList()) _items.Remove(k);
        foreach (var g in _headers.Keys.Where(g => !groups.Groups.Contains(g)).ToList()) _headers.Remove(g);

        var want = new List<object>();
        void Section(GroupHeaderViewModel? header, List<DeviceItemViewModel> members, bool collapsed)
        {
            var shown = !searching || (header?.IsUserGroup == true && header.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                ? members : members.Where(m => m.Matches(q)).ToList();
            if (searching && shown.Count == 0) return;
            if (header != null)
            {
                header.IsCollapsed = collapsed && !searching;
                header.CountText = CountText(members);
                header.CanMirrorAll = members.Any(m => m.Row.CanMirror && m.Row.State != DeviceState.Mirroring);
                header.Refresh();
                want.Add(header);
                if (header.IsCollapsed) return;
            }
            foreach (var m in shown.OrderBy(Rank).ThenBy(m => m.Name, NaturalComparer.Instance))
            {
                m.InGroup = header != null;
                want.Add(m);
            }
        }

        var all = _items.Values.ToList();
        foreach (var g in groups.Groups)
        {
            if (!_headers.TryGetValue(g, out var h)) _headers[g] = h = new GroupHeaderViewModel(this, g);
            Section(h, all.Where(i => groupOf.GetValueOrDefault(i.Row.GroupId) == g).ToList(), g.Collapsed);
        }
        var others = all.Where(i => !groupOf.ContainsKey(i.Row.GroupId)).ToList();
        if (groups.Any)
        {
            _othersHeader ??= new GroupHeaderViewModel(this, null);
            if (others.Count > 0) Section(_othersHeader, others, groups.Data.OthersCollapsed);
        }
        else Section(null, others, false);

        Syncing = true;
        try
        {
            SyncList(Items, want);
            _selectedKeys.IntersectWith(want.OfType<DeviceItemViewModel>().Select(d => d.Key));
            ListSynced?.Invoke();
        }
        finally { Syncing = false; }

        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(ShowEmptySetupGuide));
        if (IsEmpty)
            EmptyText = searching ? Loc.F("No devices match \"{0}\".", q)
                : Loc.T("No devices found yet.\n\nPlug a device in via USB (with USB debugging on), or turn on\nSettings › System › Developer options › Wireless debugging.\n\nFirst time over Wi-Fi? Click Add device › Pair with a code.");
        var mirroring = _rows.Count(r => r.State == DeviceState.Mirroring);
        Summary = _rows.Count == 0 ? Loc.T("Plug in a device via USB or turn on Wireless debugging")
            : Loc.Count(_rows.Count, "{0} device", "{0} devices")
              + (mirroring > 0 ? Loc.F(" · {0} mirroring", mirroring) : "")
              + (groups.Any ? $" · {Loc.Count(groups.Groups.Count, "{0} group", "{0} groups")}" : "");
        UpdateSelectionState();
        DevicesChanged?.Invoke();
    }

    DeviceItemViewModel Upsert(DeviceRow r)
    {
        if (_items.TryGetValue(r.Key, out var item)) item.Row = r;
        else _items[r.Key] = item = new DeviceItemViewModel(r);
        if (r.Serial != null && _battery.TryGetValue(r.Serial, out var b) && r.State is DeviceState.Connected or DeviceState.Mirroring)
            item.Battery = b.Info;
        else if (r.State is not (DeviceState.Connected or DeviceState.Mirroring)) item.Battery = null;
        return item;
    }

    // ---------------------------------------------------------------- battery

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (BatteryInfo? Info, DateTime At)> _battery = new();
    readonly HashSet<string> _batteryBusy = new();

    /// <summary>How often to poll battery over ADB so idle phones can stay in Deep Doze:
    /// 3 min while the Devices page is visible, 15 min in the background only if a Low Battery alert is on, else paused.</summary>
    public static TimeSpan? BatteryPollInterval(bool isForeground, bool isDevicesPage, bool lowBatteryAlertEnabled) =>
        isForeground && isDevicesPage ? TimeSpan.FromMinutes(3)
        : lowBatteryAlertEnabled ? TimeSpan.FromMinutes(15)
        : null;

    /// <summary>Reads the battery of each connected device on a battery-friendly schedule.</summary>
    void UpdateBatteries(bool force = false)
    {
        var lowBatteryAlert = _s.Alerts.Data.Rules.Any(r => r.Enabled && r.Kind == AlertKind.LowBattery);
        var interval = BatteryPollInterval(IsForeground, IsDevicesPage, lowBatteryAlert);
        if (!force && interval == null) return;

        foreach (var r in _rows.Where(r => r.Serial != null && r.State is DeviceState.Connected or DeviceState.Mirroring))
        {
            var serial = r.Serial!;
            if (_batteryBusy.Contains(serial)) continue;
            if (!force && _battery.TryGetValue(serial, out var b) && DateTime.UtcNow - b.At < interval!.Value) continue;
            if (_s.Demo)
            {
                var level = 35 + Math.Abs(serial.GetHashCode() % 64);
                _battery[serial] = (new BatteryInfo(level, level % 3 == 0, false), DateTime.UtcNow);
                if (_items.TryGetValue(r.Key, out var di)) di.Battery = _battery[serial].Info;
                continue;
            }
            _batteryBusy.Add(serial);
            _ = Task.Run(async () =>
            {
                BatteryInfo? info = null;
                try { info = await _s.Adb!.GetBatteryAsync(serial); } catch { }
                Dispatcher.UIThread.Post(() =>
                {
                    _batteryBusy.Remove(serial);
                    _battery[serial] = (info, DateTime.UtcNow);
                    if (_items.TryGetValue(r.Key, out var item)) item.Battery = info;
                });
            });
        }
    }

}

/// <summary>Sorts "Lab phone 2" before "Lab phone 10".</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        a ??= ""; b ??= "";
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0'); var nb = b[sj..j].TrimStart('0');
                var c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                var c = string.Compare(a[i].ToString(), b[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}

/// <summary>A maximum mirror size: the stored value and what the list shows.</summary>
public sealed record SizeChoice(string Value, string Label)
{
    public override string ToString() => Label;
}
