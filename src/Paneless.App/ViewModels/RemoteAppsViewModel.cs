using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Localization;
using Paneless.App.Services;
using Paneless.Core;

namespace Paneless.App.ViewModels;

/// <summary>A window shape a remote app can have; Value is what's saved, Label what's shown.</summary>
public sealed record ShapeChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A UI scale choice for a remote app's virtual display; Value is percent (e.g. 75, 100, 125).</summary>
public sealed record ScaleChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Where a remote app's audio plays: on the device (--no-audio) or forwarded to this PC.</summary>
public sealed record AudioChoice(bool PlayOnPc, string Label)
{
    public override string ToString() => Label;
}

/// <summary>How a remote app opens by default: a native desktop window or a local browser tab.</summary>
public sealed record OpenModeChoice(bool OpenInBrowser, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Filter choice for Android user profiles in the Add-an-app view (null = all profiles).</summary>
public sealed record ProfileFilterChoice(int? UserId, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Sort mode choice for the configured Remote apps list.</summary>
public sealed record RemoteAppSortChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One remote app in the list; its settings are edited here and saved right away.</summary>
public sealed partial class RemoteAppItem : ObservableObject
{
    readonly RemoteAppsViewModel _page;
    public RemoteApp App { get; }

    public RemoteAppItem(RemoteAppsViewModel page, RemoteApp app)
    {
        _page = page;
        App = app;
        _loading = true;   // filling in the values isn't a change (it would forget the window's place)
        Name = app.Name;
        Shape = RemoteAppsViewModel.Shapes.FirstOrDefault(s => s.Value == app.Shape) ?? RemoteAppsViewModel.Shapes[0];
        Scale = RemoteAppsViewModel.Scales.FirstOrDefault(s => s.Value == app.ScalePercent)
                ?? RemoteAppsViewModel.Scales.First(s => s.Value == 100);
        Audio = RemoteAppsViewModel.AudioOutputs.First(a => a.PlayOnPc == app.Audio);
        OpenMode = RemoteAppsViewModel.OpenModes.First(m => m.OpenInBrowser == app.OpenInBrowser);
        CustomWidth = app.CustomWidth;
        CustomHeight = app.CustomHeight;
        ShowToolbar = app.ShowToolbar;
        PcKeyboardOnly = app.PcKeyboardOnly;
        OnTop = app.OnTop;
        ScreenOff = app.ScreenOff;
        _loading = false;
        ReloadIcon();
    }

    readonly bool _loading;

    [ObservableProperty] public partial Bitmap? Icon { get; set; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial ShapeChoice Shape { get; set; }
    [ObservableProperty] public partial ScaleChoice Scale { get; set; }
    [ObservableProperty] public partial AudioChoice Audio { get; set; }
    [ObservableProperty] public partial OpenModeChoice OpenMode { get; set; }
    [ObservableProperty] public partial decimal? CustomWidth { get; set; }
    [ObservableProperty] public partial decimal? CustomHeight { get; set; }
    [ObservableProperty] public partial bool ShowToolbar { get; set; }
    [ObservableProperty] public partial bool PcKeyboardOnly { get; set; }
    [ObservableProperty] public partial bool OnTop { get; set; }
    [ObservableProperty] public partial bool ScreenOff { get; set; }
    [ObservableProperty] public partial string DeviceText { get; set; } = "";
    [ObservableProperty] public partial IBrush DeviceBrush { get; set; } = Theme.Dim;
    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial bool IsOpening { get; set; }
    [ObservableProperty] public partial string OpeningStage { get; set; } = "";

    public string OpenButtonText => IsOpening ? Loc.T("Opening…") : Loc.T("Open");
    partial void OnIsOpeningChanged(bool value)
    {
        OnPropertyChanged(nameof(OpenButtonText));
        _page.NotifyOpeningChanged();
    }

    public bool IsCustom => Shape.Value == "custom";
    public bool HasShortcut => App.Shortcuts.Count > 0;
    public bool HasPlace => App.Window != null;
    public bool HasProfileBadge => App.UserId > 0;
    public string ProfileBadge => RemoteAppsViewModel.ProfileShortLabel(App.UserId, App.ProfileKind, App.ProfileName);
    public string PackageText => App.UserId > 0
        ? $"{App.Package} · {Loc.F("{0} (user {1})", RemoteAppsViewModel.ProfileLongLabel(App.UserId, App.ProfileKind, App.ProfileName), App.UserId)}"
        : App.Package;
    public string ShortcutButton => HasShortcut ? Loc.T("Update shortcuts") : Loc.T("Create shortcut");

    partial void OnNameChanged(string value)
    {
        if (_loading || string.IsNullOrWhiteSpace(value) || value == App.Name) return;
        App.Name = value.Trim();
        _page.Save();
        _page.OnAppNameChanged();
    }

    partial void OnShapeChanged(ShapeChoice value)
    {
        OnPropertyChanged(nameof(IsCustom));
        if (_loading || App.Shape == value.Value) return;
        App.Shape = value.Value;
        ForgetPlace();
        _page.NotifyLiveGeometryChanged(App, applyConfiguredShape: true, immediate: true);
    }

    partial void OnScaleChanged(ScaleChoice value)
    {
        if (_loading || value == null || App.ScalePercent == value.Value) return;
        App.ScalePercent = value.Value;
        _page.Save();
        _page.NotifyLiveGeometryChanged(App, applyConfiguredShape: false, immediate: false);
    }

    partial void OnAudioChanged(AudioChoice value)
    {
        if (_loading || value == null || App.Audio == value.PlayOnPc) return;
        App.Audio = value.PlayOnPc;
        _page.Save();
        _page.NotifyLiveGeometryChanged(App, applyConfiguredShape: false, immediate: true);
    }

    partial void OnOpenModeChanged(OpenModeChoice value)
    {
        if (_loading || value == null || App.OpenInBrowser == value.OpenInBrowser) return;
        App.OpenInBrowser = value.OpenInBrowser;
        _page.Save();
    }

    partial void OnCustomWidthChanged(decimal? value) { if (!_loading && value is { } v && (int)v != App.CustomWidth) { App.CustomWidth = (int)v; ForgetPlace(); _page.NotifyLiveGeometryChanged(App, applyConfiguredShape: true, immediate: false); } }
    partial void OnCustomHeightChanged(decimal? value) { if (!_loading && value is { } v && (int)v != App.CustomHeight) { App.CustomHeight = (int)v; ForgetPlace(); _page.NotifyLiveGeometryChanged(App, applyConfiguredShape: true, immediate: false); } }
    partial void OnShowToolbarChanged(bool value) { if (!_loading) { App.ShowToolbar = value; _page.Save(); } }
    partial void OnPcKeyboardOnlyChanged(bool value) { if (!_loading) { App.PcKeyboardOnly = value; _page.Save(); } }
    partial void OnOnTopChanged(bool value) { if (!_loading) { App.OnTop = value; _page.Save(); } }
    partial void OnScreenOffChanged(bool value) { if (!_loading) { App.ScreenOff = value; _page.Save(); } }

    /// <summary>A new size: the old window's shape doesn't fit any more.</summary>
    void ForgetPlace()
    {
        App.Window = null;
        OnPropertyChanged(nameof(HasPlace));
        _page.Save();
    }

    public void ReloadIcon()
    {
        if (RemoteAppIcons.Load(App.Id) is { } loaded) { Icon = loaded; return; }
        if (App.UserId > 0)
        {
            using var tile = RemoteAppIcons.LetterTile(App.Name, 128);
            Icon = RemoteAppIcons.ProfileBadged(tile, App.ProfileKind, 128);
            return;
        }
        Icon = RemoteAppIcons.LetterTile(App.Name, 128);
    }

    public void Changed()
    {
        OnPropertyChanged(nameof(HasShortcut));
        OnPropertyChanged(nameof(HasPlace));
        OnPropertyChanged(nameof(ShortcutButton));
    }
}

/// <summary>An app on the device that can be added (the "Add an app" list).</summary>
public sealed partial class AddableApp : ObservableObject
{
    public AddableApp(string package, string name, bool added, int userId = 0, string profileKind = "", string profileName = "", bool hasMultipleInstances = false)
    {
        Package = package;
        Name = name;
        Added = added;
        UserId = userId;
        ProfileKind = profileKind;
        ProfileName = profileName;
        HasMultipleInstances = hasMultipleInstances;
    }

    public string Package { get; }
    public string Name { get; }
    public bool Added { get; }
    public int UserId { get; }
    public string ProfileKind { get; }
    public string ProfileName { get; }
    public bool HasMultipleInstances { get; }

    public bool ShowPersonalBadge => UserId == 0 && HasMultipleInstances;
    public bool ShowSecondaryBadge => UserId > 0;
    public string ProfileBadge => RemoteAppsViewModel.ProfileShortLabel(UserId, ProfileKind, ProfileName);
    public string ProfileLong => RemoteAppsViewModel.ProfileLongLabel(UserId, ProfileKind, ProfileName);
    public string SuggestedRemoteName => UserId > 0 ? $"{Name} ({ProfileBadge})" : Name;
    public string Note => UserId == 0
        ? (Added ? Loc.T("added") : Package)
        : (Added ? $"{Loc.T("added")} · {ProfileLong}" : $"{Package} · {ProfileLong}");
    internal bool HasRealIcon { get; set; }
    [ObservableProperty] public partial Bitmap? Icon { get; set; }
}

/// <summary>The Remote apps page: Android apps that open in windows of their own, with their own shortcuts.</summary>
public sealed partial class RemoteAppsViewModel : ObservableObject
{
    readonly AppServices _s;
    readonly MainViewModel _main;
    readonly Dictionary<(string DeviceId, string Package, int UserId), Bitmap> _iconCache = new();
    List<AddableApp> _addAll = [];
    int _loadGeneration;

    public static string ProfileShortLabel(int userId, string? kind, string? profileName)
    {
        if (userId <= 0) return Loc.T("Personal");
        return kind switch
        {
            "work" => Loc.T("Work"),
            "clone" => Loc.T("Clone"),
            "private" => Loc.T("Private"),
            _ => !string.IsNullOrWhiteSpace(profileName) ? profileName : Loc.F("Profile {0}", userId),
        };
    }

    public static string ProfileLongLabel(int userId, string? kind, string? profileName)
    {
        if (userId <= 0) return Loc.T("Personal");
        if (!string.IsNullOrWhiteSpace(profileName)) return profileName;
        return kind switch
        {
            "work" => Loc.T("Work profile"),
            "clone" => Loc.T("Clone"),
            "private" => Loc.T("Private"),
            _ => Loc.F("Profile {0}", userId),
        };
    }

    public static readonly IReadOnlyList<ShapeChoice> Shapes =
    [
        new("phone", Loc.T("Phone (tall)")),
        new("tablet", Loc.T("Tablet (wide)")),
        new("custom", Loc.T("Custom size")),
    ];
    public IReadOnlyList<ShapeChoice> ShapeChoices => Shapes;

    public static readonly IReadOnlyList<ScaleChoice> Scales =
    [
        new(65, Loc.T("65 % (most fits)")),
        new(75, Loc.T("75 % (compact)")),
        new(85, "85 %"),
        new(100, Loc.T("100 % (default)")),
        new(125, Loc.T("125 % (larger)")),
        new(150, "150 %"),
    ];
    public IReadOnlyList<ScaleChoice> ScaleChoices => Scales;

    public static readonly IReadOnlyList<AudioChoice> AudioOutputs =
    [
        new(false, Loc.T("Play on device")),
        new(true, Loc.T("Play on this PC")),
    ];
    public IReadOnlyList<AudioChoice> AudioChoices => AudioOutputs;

    public static readonly IReadOnlyList<OpenModeChoice> OpenModes =
    [
        new(false, Loc.T("Native window")),
        new(true, Loc.T("Browser tab")),
    ];
    public IReadOnlyList<OpenModeChoice> OpenModeChoices => OpenModes;

    public static readonly IReadOnlyList<RemoteAppSortChoice> SortModes =
    [
        new(RemoteAppSorter.Custom, Loc.T("Custom order")),
        new(RemoteAppSorter.NameAsc, Loc.T("Name (A–Z)")),
        new(RemoteAppSorter.NameDesc, Loc.T("Name (Z–A)")),
        new(RemoteAppSorter.Device, Loc.T("Device")),
        new(RemoteAppSorter.Profile, Loc.T("Profile")),
    ];
    public IReadOnlyList<RemoteAppSortChoice> SortChoices => SortModes;

    bool _loadingSort;

    public RemoteAppsViewModel(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        foreach (var a in _s.RemoteApps.All) Items.Add(new RemoteAppItem(this, a));
        _loadingSort = true;
        var savedSort = RemoteAppSorter.Normalize(_s.Data.Settings.RemoteAppsSort);
        SelectedSort = SortModes.FirstOrDefault(m => m.Value == savedSort) ?? SortModes[0];
        _loadingSort = false;
        ApplySort();
        Selected = Items.FirstOrDefault();
        UpdateStates();
        _main.DevicesChanged += UpdateStates;
        if (_s.Mirrors != null)
            _s.Mirrors.Failed += (session, why) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (session.RemoteAppId == null) return;
                Say(Loc.F("Can't open {0}: {1}", session.Name, why), StatusKind.Error);
                UpdateStates();
            });
    }

    /// <summary>Set by the window.</summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }
    /// <summary>Set by the window: exports one or more remote apps for external remote tools or browser bookmarks.</summary>
    public Func<IReadOnlyList<RemoteApp>, Task<string?>>? ExportConnectionsAsync { get; set; }
    /// <summary>Set by the window: opens a remote app inside a local web browser tab.</summary>
    public Func<RemoteApp, Task<string?>>? OpenAppInBrowserAsync { get; set; }
    /// <summary>Set by the window: reopens an already-open remote app window cleanly in place when its shape or UI scale changes.</summary>
    public Func<RemoteApp, bool, Task>? ReopenLiveWindowAsync { get; set; }
    /// <summary>Set by the window: waits until a launched remote app's window is actually visible (or exits).</summary>
    public Func<string, Task>? WaitUntilWindowVisibleAsync { get; set; }

    CancellationTokenSource? _shapeDebounce;
    bool _pendingApplyConfiguredShape;

    internal void NotifyLiveGeometryChanged(RemoteApp app, bool applyConfiguredShape, bool immediate)
    {
        _shapeDebounce?.Cancel();
        _shapeDebounce?.Dispose();
        _shapeDebounce = null;
        _pendingApplyConfiguredShape |= applyConfiguredShape;
        if (immediate)
        {
            var applyShape = _pendingApplyConfiguredShape;
            _pendingApplyConfiguredShape = false;
            if (ReopenLiveWindowAsync != null) _ = ReopenLiveWindowAsync(app, applyShape);
            return;
        }
        var cts = _shapeDebounce = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(350, cts.Token); } catch (OperationCanceledException) { return; }
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                var applyShape = _pendingApplyConfiguredShape;
                _pendingApplyConfiguredShape = false;
                if (ReopenLiveWindowAsync != null) _ = ReopenLiveWindowAsync(app, applyShape);
            });
        });
    }

    public ObservableCollection<RemoteAppItem> Items { get; } = new();
    public bool IsEmpty => Items.Count == 0;
    public bool HasMultipleItems => Items.Count > 1;
    [ObservableProperty] public partial RemoteAppSortChoice SelectedSort { get; set; } = SortModes[0];

    partial void OnSelectedSortChanged(RemoteAppSortChoice value)
    {
        if (_loadingSort || value == null) return;
        _s.Data.Settings.RemoteAppsSort = value.Value;
        _s.Data.SaveSettings();
        ApplySort();
    }

    internal void OnAppNameChanged()
    {
        if (SelectedSort.Value != RemoteAppSorter.Custom) ApplySort();
    }

    internal void ApplySort()
    {
        if (Items.Count <= 1)
        {
            MoveUpCommand.NotifyCanExecuteChanged();
            MoveDownCommand.NotifyCanExecuteChanged();
            return;
        }
        var present = Items.Select(i => i.App).ToHashSet();
        var orderedApps = RemoteAppSorter.Sort(_s.RemoteApps.All.Where(present.Contains), SelectedSort.Value, _main.DeviceNameFor, NaturalComparer.Instance);
        var byApp = Items.ToDictionary(i => i.App);
        var selected = Selected;
        for (var targetIdx = 0; targetIdx < orderedApps.Count; targetIdx++)
        {
            var item = byApp[orderedApps[targetIdx]];
            var curIdx = Items.IndexOf(item);
            if (curIdx >= 0 && curIdx != targetIdx)
                Items.Move(curIdx, targetIdx);
        }
        if (Selected != selected) Selected = selected;
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }
    public bool CanCreateShortcuts => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    public string ShortcutHint => OperatingSystem.IsWindows()
        ? Loc.T("Opens this app straight from Windows, with its own icon (a small Paneless logo in the corner shows where it comes from). Paneless starts by itself in the notification area if it isn’t running.")
        : Loc.T("Opens this app straight from your desktop or application menu, with its own icon (a small Paneless logo in the corner shows where it comes from). Paneless starts by itself in the notification area if it isn’t running.");
    public string MenuShortcutLabel => OperatingSystem.IsWindows()
        ? Loc.T("In the Start menu")
        : Loc.T("In the application menu");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(OpenInBrowserCommand), nameof(ScreenshotCommand), nameof(ScrollingScreenshotCommand), nameof(RemoveCommand), nameof(ShortcutCommand), nameof(ForgetPlaceCommand), nameof(ReloadIconCommand), nameof(ExportSelectedCommand), nameof(MoveUpCommand), nameof(MoveDownCommand))]
    public partial RemoteAppItem? Selected { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ScrollingScreenshotMenuLabel))]
    public partial bool IsScrollingScreenshot { get; set; }
    CancellationTokenSource? _scrollShotCts;
    public string ScrollingScreenshotMenuLabel => IsScrollingScreenshot
        ? Loc.T("Stop scrolling screenshot")
        : Loc.T("Scrolling screenshot");
    public bool HasSelected => Selected != null;
    public string SelectedShortcutLabel => Selected?.ShortcutButton ?? Loc.T("Create shortcut");
    public bool SelectedHasPlace => Selected?.HasPlace == true;
    partial void OnSelectedChanged(RemoteAppItem? value)
    {
        OnPropertyChanged(nameof(HasSelected));
        OnPropertyChanged(nameof(SelectedShortcutLabel));
        OnPropertyChanged(nameof(SelectedHasPlace));
    }

    [ObservableProperty] public partial bool OnDesktop { get; set; } = true;
    [ObservableProperty] public partial bool InStartMenu { get; set; } = true;
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial IBrush MessageBrush { get; set; } = Theme.Dim;

    void Say(string text, StatusKind kind = StatusKind.Info) { Message = text; MessageBrush = Theme.For(kind); }

    public void Save() => _s.RemoteApps.Save();

    internal void NotifyOpeningChanged() => OpenCommand.NotifyCanExecuteChanged();

    /// <summary>Device and open/closed state of every app (devices come and go, windows open and close).</summary>
    public void UpdateStates()
    {
        foreach (var item in Items)
        {
            var row = _main.RowFor(item.App);
            item.IsOpen = _s.Mirrors?.RemoteAppSession(item.App.Id) != null;
            if (item.IsOpening)
            {
                var stage = string.IsNullOrEmpty(item.OpeningStage) ? Loc.T("Opening…") : item.OpeningStage;
                item.DeviceText = $"{_main.DeviceNameFor(item.App)} · {stage}";
                item.DeviceBrush = Theme.Accent;
            }
            else
            {
                var (state, brush) = row == null ? (Loc.T("Not on the network"), Theme.Dim) : Theme.Look(row.State);
                item.DeviceText = $"{_main.DeviceNameFor(item.App)} · {(item.IsOpen ? Loc.T("Open") : state)}";
                item.DeviceBrush = item.IsOpen ? Theme.Accent : brush;
            }
            item.Changed();   // a window that just closed has a place to remember now
        }
        if (SelectedSort?.Value == RemoteAppSorter.Device) ApplySort();
        OnPropertyChanged(nameof(SelectedShortcutLabel));
        OnPropertyChanged(nameof(SelectedHasPlace));
    }

    bool CanMoveUp() => Selected != null && Items.IndexOf(Selected) > 0;
    bool CanMoveDown() => Selected != null && Items.IndexOf(Selected) is >= 0 and var idx && idx < Items.Count - 1;

    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    void MoveUp() => MoveSelected(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    void MoveDown() => MoveSelected(1);

    void MoveSelected(int delta)
    {
        if (Selected is not { } item) return;
        var idx = Items.IndexOf(item);
        var target = idx + delta;
        if (idx < 0 || target < 0 || target >= Items.Count) return;
        if (SelectedSort.Value != RemoteAppSorter.Custom)
        {
            _loadingSort = true;
            SelectedSort = SortModes[0];
            _loadingSort = false;
            _s.Data.Settings.RemoteAppsSort = RemoteAppSorter.Custom;
            _s.Data.SaveSettings();
        }
        Items.Move(idx, target);
        _s.RemoteApps.All.Clear();
        _s.RemoteApps.All.AddRange(Items.Select(i => i.App));
        Save();
        if (Selected != item) Selected = item;
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    bool CanAct() => Selected != null;
    bool CanOpenSelected() => Selected is { IsOpening: false };

    [RelayCommand(CanExecute = nameof(CanOpenSelected))]
    Task Open() => Selected is { } item ? OpenItemInternalAsync(item) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task OpenInBrowser()
    {
        if (Selected is not { } item || OpenAppInBrowserAsync == null) return;
        var err = await OpenAppInBrowserAsync(item.App);
        if (err != null) Say(err, StatusKind.Error);
        else Say(Loc.F("Opening {0} in your browser…", item.App.Name), StatusKind.Ok);
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task Screenshot()
    {
        if (Selected is not { } item) return;
        if (_s.Demo) { Say(Loc.F("Demo mode: would take a screenshot of {0}.", item.App.Name), StatusKind.Ok); return; }
        if (_s.Adb == null) return;
        var session = _s.Mirrors?.RemoteAppSession(item.App.Id);
        if (session == null)
        {
            Say(Loc.F("Open {0} first to take a screenshot.", item.App.Name), StatusKind.Warn);
            return;
        }
        for (var i = 0; i < 30 && session.DisplayId == null && session.IsRunning; i++)
            await Task.Delay(100);

        Say(Loc.F("Taking a screenshot of {0}…", item.App.Name));
        Func<nint> hwndOf = () =>
        {
            if (!OperatingSystem.IsWindows()) return 0;
            try { session.Process.Refresh(); return session.Process.MainWindowHandle; }
            catch { return 0; }
        };
        var (png, _, err) = await ScreenshotService.CaptureSingleAsync(_s.Adb, session.Serial, session.DisplayId, hwndOf);
        if (png == null) { Say(err ?? Loc.T("Screenshot failed: the device didn't send an image."), StatusKind.Warn); return; }
        try
        {
            var file = await ScreenshotService.SaveAsync(item.App.Name, png, scrolling: false);
            Say(Loc.F("Screenshot saved: {0}", file), StatusKind.Ok);
            Reveal.File(file);
        }
        catch (Exception ex) { Say(Loc.T("Couldn't save the screenshot: ") + ex.Message, StatusKind.Error); }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task ScrollingScreenshot()
    {
        if (IsScrollingScreenshot)
        {
            _scrollShotCts?.Cancel();
            return;
        }
        if (Selected is not { } item) return;
        if (_s.Demo) { Say(Loc.F("Demo mode: would take a scrolling screenshot of {0}.", item.App.Name), StatusKind.Ok); return; }
        if (_s.Adb == null) return;
        var session = _s.Mirrors?.RemoteAppSession(item.App.Id);
        if (session == null)
        {
            Say(Loc.F("Open {0} first to take a screenshot.", item.App.Name), StatusKind.Warn);
            return;
        }
        for (var i = 0; i < 30 && session.DisplayId == null && session.IsRunning; i++)
            await Task.Delay(100);

        IsScrollingScreenshot = true;
        using var cts = new CancellationTokenSource();
        _scrollShotCts = cts;
        try
        {
            Say(Loc.F("Capturing scrolling screenshot of {0}…", item.App.Name));
            Func<nint> hwndOf = () =>
            {
                if (!OperatingSystem.IsWindows()) return 0;
                try { session.Process.Refresh(); return session.Process.MainWindowHandle; }
                catch { return 0; }
            };
            var res = await ScreenshotService.CaptureScrollingAsync(
                _s.Adb,
                session.Serial,
                session.DisplayId,
                control: null,
                fallbackWindow: hwndOf,
                onProgress: (pages, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (IsScrollingScreenshot)
                        Say(Loc.F("Capturing scrolling screenshot (page {0})… Click again to finish.", pages));
                }),
                ct: cts.Token);

            if (res.Png == null)
            {
                Say(res.Error ?? Loc.T("Screenshot failed: the device didn't send an image."), StatusKind.Warn);
                return;
            }
            var file = await ScreenshotService.SaveAsync(item.App.Name, res.Png, scrolling: true);
            Say(Loc.F("Scrolling screenshot saved ({0}): {1}", Loc.Count(res.Pages, "{0} page", "{0} pages"), file), StatusKind.Ok);
            Reveal.File(file);
        }
        catch (Exception ex) { Say(Loc.T("Couldn't save the screenshot: ") + ex.Message, StatusKind.Error); }
        finally
        {
            if (_scrollShotCts == cts) _scrollShotCts = null;
            IsScrollingScreenshot = false;
        }
    }

    /// <summary>Opens a remote app from the list by double-click.</summary>
    public Task OpenItemAsync(RemoteAppItem item) { Selected = item; return OpenItemInternalAsync(item); }

    async Task OpenItemInternalAsync(RemoteAppItem item)
    {
        if (item.App.OpenInBrowser && OpenAppInBrowserAsync != null)
        {
            var bErr = await OpenAppInBrowserAsync(item.App);
            if (bErr != null) Say(bErr, StatusKind.Error);
            else Say(Loc.F("Opening {0} in your browser…", item.App.Name), StatusKind.Ok);
            return;
        }
        if (item.IsOpening) return;
        if (_s.Mirrors?.RemoteAppSession(item.App.Id) != null)
        {
            await _main.OpenRemoteAppAsync(item.App);
            UpdateStates();
            return;
        }

        item.IsOpening = true;
        item.OpeningStage = Loc.T("Opening…");
        UpdateStates();
        try
        {
            Say(Loc.F("Opening {0}…", item.App.Name));
            var why = await _main.OpenRemoteAppAsync(item.App, onStage: stage => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!item.IsOpening) return;
                item.OpeningStage = stage;
                UpdateStates();
            }));
            if (why != null)
            {
                Say(Loc.F("Can't open {0}: {1}", item.App.Name, why), StatusKind.Warn);
                return;
            }
            if (_s.Demo)
            {
                Say(Loc.F("Demo mode: would open {0}.", item.App.Name), StatusKind.Ok);
                return;
            }
            item.OpeningStage = Loc.T("Opening window…");
            UpdateStates();
            if (WaitUntilWindowVisibleAsync != null) await WaitUntilWindowVisibleAsync(item.App.Id);
            Say(Loc.F("{0} is open in its own window.", item.App.Name), StatusKind.Ok);
        }
        finally
        {
            item.IsOpening = false;
            item.OpeningStage = "";
            UpdateStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task ExportSelected()
    {
        if (Selected is not { } item || ExportConnectionsAsync == null) return;
        if (await ExportConnectionsAsync([item.App]) is { Length: > 0 } msg) Say(msg, StatusKind.Ok);
    }

    [RelayCommand]
    async Task ExportAll()
    {
        if (Items.Count == 0 || ExportConnectionsAsync == null) return;
        if (await ExportConnectionsAsync(Items.Select(i => i.App).ToList()) is { Length: > 0 } msg) Say(msg, StatusKind.Ok);
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    void ForgetPlace()
    {
        Selected!.App.Window = null;
        Selected.Changed();
        OnPropertyChanged(nameof(SelectedHasPlace));
        Save();
        Say(Loc.F("{0} opens in its usual size and place next time.", Selected.App.Name), StatusKind.Ok);
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task ReloadIcon()
    {
        var item = Selected!;
        if (_s.Demo) { Say(Loc.T("Demo mode: nothing was changed."), StatusKind.Ok); return; }
        var row = _main.RowFor(item.App);
        if (row is not { CanMirror: true }) { Say(Loc.F("{0} needs to be on the network to read the icon.", _main.DeviceNameFor(item.App)), StatusKind.Warn); return; }
        Say(Loc.F("Reading the icon of {0}…", item.App.Name));
        var png = await ReadIconAsync(row, item.App.Package, item.App.UserId);
        RemoteAppIcons.Save(item.App, png);
        item.ReloadIcon();
        Say(png != null ? Loc.F("Updated the icon of {0}.", item.App.Name) : Loc.F("{0} didn't give its icon; it gets a letter instead.", _main.DeviceNameFor(item.App)),
            png != null ? StatusKind.Ok : StatusKind.Warn);
    }

    async Task<List<LauncherApp>?> LoadLauncherAppsAsync(string serial, bool isWatch)
    {
        if (_s.Helpers != null && await _s.Helpers.GetOrStartAsync(serial, isWatch) is { } helper)
            try { if (await helper.GetLauncherAppsAsync() is { Count: > 0 } fast) return fast; } catch { }
        return await _s.Adb!.GetLauncherAppsAsync(serial);
    }

    async Task<Dictionary<string, (string Name, byte[] Png)>> LoadAppIconsAsync(string serial, bool isWatch, int size, IEnumerable<string> packages, int userId = 0)
    {
        if (_s.Helpers != null && await _s.Helpers.GetOrStartAsync(serial, isWatch) is { } helper)
            try { var fast = await helper.GetAppIconsAsync(size, packages, userId); if (fast.Count > 0) return fast; } catch { }
        return await _s.Adb!.GetAppIconsAsync(serial, size, packages, userId);
    }

    async Task<byte[]?> ReadIconAsync(DeviceRow row, string package, int userId = 0)
    {
        try
        {
            var serial = await _s.Directory!.ConnectAsync(row);
            if (serial == null) return null;
            var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 256, [package], userId);
            return icons.TryGetValue(package, out var i) ? i.Png : null;
        }
        catch { return null; }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task Shortcut()
    {
        var item = Selected!;
        var app = item.App;
        if (!CanCreateShortcuts) { Say(Loc.T("Shortcuts work on Windows and Linux for now."), StatusKind.Warn); return; }
        if (!OnDesktop && !InStartMenu)
        {
            Say(OperatingSystem.IsWindows()
                ? Loc.T("Tick where the shortcut should go: the desktop, the Start menu or both.")
                : Loc.T("Tick where the shortcut should go: the desktop, the application menu or both."), StatusKind.Warn);
            return;
        }
        if (_s.Demo) { Say(Loc.T("Demo mode: nothing was changed."), StatusKind.Ok); return; }
        try
        {
            if (!File.Exists(RemoteAppStore.IconPng(app.Id))) RemoteAppIcons.Save(app, null);
            else RemoteAppIcons.WriteIco(app);   // the name (letter tile) may have changed
            foreach (var old in app.Shortcuts) SafeDeleteShortcut(old);
            app.Shortcuts.Clear();
            var exe = AppPaths.ExecutablePath;
            var description = Loc.F("{0} on {1}, opened with Paneless", app.Name, _main.DeviceNameFor(app));
            if (OperatingSystem.IsWindows())
            {
                var file = RemoteApp.ShortcutFileName(app.Name);
                var folders = new List<string>();
                if (OnDesktop) folders.Add(Platform.ShellLinks.DesktopFolder);
                if (InStartMenu) folders.Add(Platform.ShellLinks.StartMenuFolder);
                foreach (var folder in folders)
                {
                    var path = Path.Combine(folder, file);
                    Platform.ShellLinks.CreateShortcut(path, exe, "--open-app " + app.Id, RemoteAppStore.IconIco(app.Id), description, AppUserModelId(app));
                    app.Shortcuts.Add(path);
                }
            }
            else
            {
                var iconPng = RemoteAppStore.IconBadgedPng(app.Id);
                string[] openArgs = ["--open-app", app.Id];
                if (OnDesktop)
                {
                    var path = Path.Combine(Platform.LinuxShortcuts.DesktopFolder, RemoteApp.DesktopFileName(app.Name));
                    Platform.LinuxShortcuts.CreateShortcut(path, exe, openArgs, iconPng, app.Name, description, AppUserModelId(app));
                    app.Shortcuts.Add(path);
                }
                if (InStartMenu)
                {
                    var path = Path.Combine(Platform.LinuxShortcuts.ApplicationsFolder, $"paneless-app-{app.Id}.desktop");
                    Platform.LinuxShortcuts.CreateShortcut(path, exe, openArgs, iconPng, app.Name, description, AppUserModelId(app));
                    app.Shortcuts.Add(path);
                }
            }
            Save();
            item.Changed();
            OnPropertyChanged(nameof(SelectedShortcutLabel));
            if (OperatingSystem.IsWindows())
            {
                Say(OnDesktop && InStartMenu ? Loc.F("Shortcuts for {0} are on the desktop and in the Start menu (folder “Paneless Remote apps”).", app.Name)
                    : OnDesktop ? Loc.F("A shortcut for {0} is on the desktop.", app.Name)
                    : Loc.F("A shortcut for {0} is in the Start menu (folder “Paneless Remote apps”).", app.Name), StatusKind.Ok);
            }
            else
            {
                Say(OnDesktop && InStartMenu ? Loc.F("Shortcuts for {0} are on the desktop and in the application menu.", app.Name)
                    : OnDesktop ? Loc.F("A shortcut for {0} is on the desktop.", app.Name)
                    : Loc.F("A shortcut for {0} is in the application menu.", app.Name), StatusKind.Ok);
            }
        }
        catch (Exception ex) { Say(Loc.T("Couldn't create the shortcut: ") + ex.Message, StatusKind.Error); }
    }

    /// <summary>The taskbar identity of a remote app: its window and its shortcuts share it, so they're one taskbar button.</summary>
    public static string AppUserModelId(RemoteApp app) => "Paneless.RemoteApp." + app.Id;

    static void SafeDeleteShortcut(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var ext = Path.GetExtension(full);
            if (!string.Equals(ext, ".lnk", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(ext, ".desktop", StringComparison.OrdinalIgnoreCase))
                return;

            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string[] allowedRoots = OperatingSystem.IsWindows()
                ? [Platform.ShellLinks.DesktopFolder, Platform.ShellLinks.StartMenuFolder]
                : [Platform.LinuxShortcuts.DesktopFolder, Platform.LinuxShortcuts.ApplicationsFolder];

            foreach (var root in allowedRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
                if (full.StartsWith(normRoot, cmp) && File.Exists(full))
                {
                    File.Delete(full);
                    return;
                }
            }
        }
        catch { }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    async Task Remove()
    {
        var item = Selected!;
        var text = item.HasShortcut
            ? Loc.F("Remove {0} from Remote apps? Its shortcuts are deleted too. The app stays on the device.", item.App.Name)
            : Loc.F("Remove {0} from Remote apps? The app stays on the device.", item.App.Name);
        if (ConfirmAsync != null && !await ConfirmAsync(Loc.T("Remove remote app"), text)) return;
        if (!_s.Demo)
        {
            foreach (var f in item.App.Shortcuts) SafeDeleteShortcut(f);
            RemoteAppIcons.Delete(item.App.Id);
        }
        _s.RemoteApps.All.Remove(item.App);
        Save();
        var index = Items.IndexOf(item);
        Items.Remove(item);
        Selected = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasMultipleItems));
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        Say(Loc.F("Removed {0}.", item.App.Name), StatusKind.Ok);
    }

    // ---------------------------------------------------------------- adding

    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial bool IsLoadingApps { get; set; }
    [ObservableProperty] public partial string AddFilter { get; set; } = "";
    [ObservableProperty] public partial string AddMessage { get; set; } = "";
    [ObservableProperty] public partial DeviceRow? AddDevice { get; set; }
    [ObservableProperty] public partial ProfileFilterChoice? AddProfile { get; set; }
    [ObservableProperty] public partial bool HasMultipleProfiles { get; set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddCommand))]
    public partial AddableApp? AddSelected { get; set; }
    public ObservableCollection<DeviceRow> AddDevices { get; } = new();
    public ObservableCollection<ProfileFilterChoice> AddProfiles { get; } = new();
    public ObservableCollection<AddableApp> AddApps { get; } = new();

    partial void OnAddFilterChanged(string value) => ShowAddApps();
    partial void OnAddProfileChanged(ProfileFilterChoice? value) => ShowAddApps();
    partial void OnAddDeviceChanged(DeviceRow? value) { if (value != null && IsAdding) _ = LoadAddAppsAsync(value); }

    [RelayCommand]
    void StartAdd()
    {
        AddDevices.Clear();
        foreach (var r in _main.NetworkRows.Where(r => r.CanMirror && r.Sn != null).OrderBy(r => r.Name, NaturalComparer.Instance)) AddDevices.Add(r);
        IsAdding = true;
        AddFilter = "";
        if (AddDevices.Count == 0) { AddApps.Clear(); AddMessage = Loc.T("No device is connected. Connect one on the Devices page first."); return; }
        var preferred = Selected != null ? AddDevices.FirstOrDefault(r => r.GroupId == Selected.App.DeviceId) : null;
        if (AddDevice == (preferred ?? AddDevices[0]) && AddDevice != null) _ = LoadAddAppsAsync(AddDevice);
        else AddDevice = preferred ?? AddDevices[0];
    }

    [RelayCommand]
    void CancelAdd() { IsAdding = false; _loadGeneration++; }

    async Task LoadAddAppsAsync(DeviceRow row)
    {
        var generation = ++_loadGeneration;
        IsLoadingApps = true;
        AddApps.Clear();
        AddProfiles.Clear();
        AddProfile = null;
        HasMultipleProfiles = false;
        AddMessage = Loc.F("Reading the apps of {0}…", row.Name);
        try
        {
            bool Added(string p, int u) => _s.RemoteApps.Find(row.GroupId, p, u) != null;

            Bitmap MakePlaceholderIcon(LauncherApp a)
            {
                if (a.UserId > 0)
                {
                    using var tile = RemoteAppIcons.LetterTile(a.Name, 64);
                    return RemoteAppIcons.ProfileBadged(tile, a.ProfileKind, 64);
                }
                return RemoteAppIcons.LetterTile(a.Name, 64);
            }

            int PopulateFromApps(List<LauncherApp> apps)
            {
                var pkgCounts = apps.GroupBy(a => a.Package, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                var distinctProfiles = apps
                    .GroupBy(a => a.UserId)
                    .OrderBy(g => g.Key)
                    .Select(g =>
                    {
                        var first = g.First();
                        var label = g.Key == 0 ? Loc.T("Personal") : ProfileLongLabel(g.Key, first.ProfileKind, first.ProfileName);
                        return new ProfileFilterChoice(g.Key, label);
                    })
                    .ToList();

                AddProfiles.Clear();
                if (distinctProfiles.Count > 1)
                {
                    AddProfiles.Add(new ProfileFilterChoice(null, Loc.T("All profiles")));
                    foreach (var p in distinctProfiles) AddProfiles.Add(p);
                    HasMultipleProfiles = true;
                    AddProfile = AddProfiles[0];
                }
                else
                {
                    HasMultipleProfiles = false;
                    AddProfile = null;
                }

                _addAll = apps.Select(a =>
                {
                    var cached = _iconCache.GetValueOrDefault((row.GroupId, a.Package, a.UserId));
                    var multi = pkgCounts.GetValueOrDefault(a.Package) > 1;
                    return new AddableApp(a.Package, a.Name, Added(a.Package, a.UserId), a.UserId, a.ProfileKind, a.ProfileName, multi)
                    {
                        Icon = cached ?? MakePlaceholderIcon(a),
                        HasRealIcon = cached != null || _s.Demo,
                    };
                }).ToList();
                ShowAddApps();
                return distinctProfiles.Count;
            }

            if (_s.Demo)
            {
                string[] demo = ["Calculator", "Calendar", "Camera", "Chat", "Clock", "Files", "Maps", "Music", "Notes", "Photos", "Settings", "Weather"];
                var demoApps = demo.Select(n => new LauncherApp("com.example." + n.ToLowerInvariant(), n))
                    .Concat(
                    [
                        new LauncherApp("com.example.chat", "Chat", 10, "work", "Work profile"),
                        new LauncherApp("com.example.files", "Files", 10, "work", "Work profile"),
                        new LauncherApp("com.example.workmail", "Work Mail", 10, "work", "Work profile"),
                    ])
                    .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(a => a.UserId)
                    .ToList();
                var demoProfileCount = PopulateFromApps(demoApps);
                AddMessage = demoProfileCount > 1
                    ? Loc.F("{0} apps on {1} across {2} profiles. Pick one and click Add.", _addAll.Count, row.Name, demoProfileCount)
                    : Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
                return;
            }
            var serial = await _s.Directory!.ConnectAsync(row);
            if (generation != _loadGeneration) return;
            if (serial == null) { AddMessage = Loc.F("Couldn't connect to {0}.", row.Name); return; }
            var apps = await LoadLauncherAppsAsync(serial, row.Type == "Watch");
            var namesKnown = apps != null;
            // The helper couldn't run: fall back to the package names of the apps you installed across profiles.
            apps ??= await _s.Adb!.GetFallbackLauncherAppsAsync(serial);
            if (generation != _loadGeneration) return;
            var profileCount = PopulateFromApps(apps);
            if (!namesKnown)
            {
                AddMessage = Loc.F("{0} apps on {1} (names and icons couldn't be read). Pick one and click Add.", _addAll.Count, row.Name);
                IsLoadingApps = false;
                return;
            }
            var pending = _addAll.Where(a => !a.HasRealIcon).ToList();
            if (pending.Count == 0)
            {
                AddMessage = profileCount > 1
                    ? Loc.F("{0} apps on {1} across {2} profiles. Pick one and click Add.", _addAll.Count, row.Name, profileCount)
                    : Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
                IsLoadingApps = false;
                return;
            }
            AddMessage = profileCount > 1
                ? Loc.F("{0} apps on {1} across {2} profiles (loading icons…). Pick one and click Add.", _addAll.Count, row.Name, profileCount)
                : Loc.F("{0} apps on {1} (loading icons…). Pick one and click Add.", _addAll.Count, row.Name);
            IsLoadingApps = false;

            // Load visible/searched apps first (fast ~1.5 s batch of 20), then the rest in larger batches of 60 so
            // typing in Search gets real icons almost immediately instead of waiting for A..Z.
            var first = true;
            var attempted = new HashSet<(string Package, int UserId)>();
            while (generation == _loadGeneration)
            {
                var visible = AddApps.Where(a => !a.HasRealIcon && !attempted.Contains((a.Package, a.UserId))).Take(first ? 20 : 60).ToList();
                var batch = visible.Count > 0 ? visible : _addAll.Where(a => !a.HasRealIcon && !attempted.Contains((a.Package, a.UserId))).Take(60).ToList();
                if (batch.Count == 0) break;
                first = false;
                foreach (var a in batch) attempted.Add((a.Package, a.UserId));
                foreach (var grp in batch.GroupBy(a => a.UserId))
                {
                    var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 64, grp.Select(a => a.Package), grp.Key);
                    if (generation != _loadGeneration) return;
                    foreach (var a in grp)
                    {
                        if (icons.TryGetValue(a.Package, out var i) && RemoteAppIcons.FromPng(i.Png) is { } rawBmp)
                        {
                            Bitmap finalBmp = rawBmp;
                            if (a.UserId > 0)
                            {
                                finalBmp = RemoteAppIcons.ProfileBadged(rawBmp, a.ProfileKind, 64);
                                rawBmp.Dispose();
                            }
                            a.Icon = finalBmp;
                            a.HasRealIcon = true;
                            _iconCache[(row.GroupId, a.Package, a.UserId)] = finalBmp;
                        }
                    }
                }
            }
            if (generation == _loadGeneration)
                AddMessage = profileCount > 1
                    ? Loc.F("{0} apps on {1} across {2} profiles. Pick one and click Add.", _addAll.Count, row.Name, profileCount)
                    : Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
        }
        catch (Exception ex) { if (generation == _loadGeneration) AddMessage = Loc.T("Couldn't read the app list: ") + ex.Message; }
        finally { if (generation == _loadGeneration) IsLoadingApps = false; }
    }

    void ShowAddApps()
    {
        var q = AddFilter.Trim();
        var profileId = AddProfile?.UserId;
        AddApps.Clear();
        foreach (var a in _addAll.Where(a =>
            (profileId == null || a.UserId == profileId.Value)
            && (q.Length == 0
                || a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || a.Package.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (a.UserId > 0 && (a.ProfileBadge.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                     || a.ProfileLong.Contains(q, StringComparison.CurrentCultureIgnoreCase))))))
            AddApps.Add(a);
    }

    bool CanAdd() => AddSelected != null;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    async Task ConfirmAdd()
    {
        if (AddSelected is not { } a || AddDevice is not { } row) return;
        await AddAsync(row, a.Package, a.SuggestedRemoteName, a.UserId, a.ProfileName, a.ProfileKind);
        IsAdding = false;
    }

    /// <summary>Adds an app of a device (also from the app manager). Returns what happened, for a status line.</summary>
    public Task<string> AddAsync(DeviceRow row, string package, string? name = null) =>
        AddAsync(row, package, name, 0, null, null);

    /// <summary>Adds an app of a device for a specific Android user/profile. Returns what happened, for a status line.</summary>
    public async Task<string> AddAsync(DeviceRow row, string package, string? name, int userId, string? profileName, string? profileKind)
    {
        if (_s.RemoteApps.Find(row.GroupId, package, userId) is { } existing)
        {
            Selected = Items.FirstOrDefault(i => i.App == existing);
            var already = Loc.F("{0} is already one of your remote apps.", existing.Name);
            Say(already, StatusKind.Info);
            return already;
        }
        var app = new RemoteApp
        {
            DeviceId = row.GroupId,
            Package = package,
            UserId = Math.Max(0, userId),
            ProfileName = profileName ?? "",
            ProfileKind = profileKind ?? "",
            Name = name ?? package,
            Shape = row.Type == "Tablet" ? "tablet" : "phone",
        };
        byte[]? png = null;
        if (!_s.Demo)
        {
            Say(Loc.F("Reading the icon of {0}…", app.Name));
            var serial = await _s.Directory!.ConnectAsync(row);
            if (serial != null)
            {
                try
                {
                    var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 256, [package], app.UserId);
                    if (icons.TryGetValue(package, out var i)) { png = i.Png; if (name == null && i.Name.Length > 0) app.Name = i.Name; }
                }
                catch { }
            }
            RemoteAppIcons.Save(app, png);
        }
        _s.RemoteApps.All.Add(app);
        Save();
        var item = new RemoteAppItem(this, app);
        Items.Add(item);
        ApplySort();
        Selected = item;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasMultipleItems));
        UpdateStates();
        var done = Loc.F("Added {0}. Open it, or create a shortcut for it.", app.Name);
        Say(done, StatusKind.Ok);
        return done;
    }
}
