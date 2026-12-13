using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Localization;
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
    public string ShortcutButton => HasShortcut ? Loc.T("Update shortcuts") : Loc.T("Create shortcut");

    partial void OnNameChanged(string value)
    {
        if (_loading || string.IsNullOrWhiteSpace(value) || value == App.Name) return;
        App.Name = value.Trim();
        _page.Save();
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

    public void ReloadIcon() => Icon = RemoteAppIcons.Load(App.Id) ?? RemoteAppIcons.LetterTile(App.Name, 128);

    public void Changed()
    {
        OnPropertyChanged(nameof(HasShortcut));
        OnPropertyChanged(nameof(HasPlace));
        OnPropertyChanged(nameof(ShortcutButton));
    }
}

/// <summary>An app on the device that can be added (the "Add an app" list).</summary>
public sealed partial class AddableApp(string package, string name, bool added) : ObservableObject
{
    public string Package { get; } = package;
    public string Name { get; } = name;
    public bool Added { get; } = added;
    public string Note => Added ? Loc.T("added") : Package;
    internal bool HasRealIcon { get; set; }
    [ObservableProperty] public partial Bitmap? Icon { get; set; }
}

/// <summary>The Remote apps page: Android apps that open in windows of their own, with their own shortcuts.</summary>
public sealed partial class RemoteAppsViewModel : ObservableObject
{
    readonly AppServices _s;
    readonly MainViewModel _main;
    readonly Dictionary<(string DeviceId, string Package), Bitmap> _iconCache = new();
    List<AddableApp> _addAll = [];
    int _loadGeneration;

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

    public RemoteAppsViewModel(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        foreach (var a in _s.RemoteApps.All) Items.Add(new RemoteAppItem(this, a));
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
    public bool CanCreateShortcuts => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    public string ShortcutHint => OperatingSystem.IsWindows()
        ? Loc.T("Opens this app straight from Windows, with its own icon (a small Paneless logo in the corner shows where it comes from). Paneless starts by itself in the notification area if it isn’t running.")
        : Loc.T("Opens this app straight from your desktop or application menu, with its own icon (a small Paneless logo in the corner shows where it comes from). Paneless starts by itself in the notification area if it isn’t running.");
    public string MenuShortcutLabel => OperatingSystem.IsWindows()
        ? Loc.T("In the Start menu")
        : Loc.T("In the application menu");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(OpenInBrowserCommand), nameof(RemoveCommand), nameof(ShortcutCommand), nameof(ForgetPlaceCommand), nameof(ReloadIconCommand), nameof(ExportSelectedCommand))]
    public partial RemoteAppItem? Selected { get; set; }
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
        OnPropertyChanged(nameof(SelectedShortcutLabel));
        OnPropertyChanged(nameof(SelectedHasPlace));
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
        var png = await ReadIconAsync(row, item.App.Package);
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

    async Task<Dictionary<string, (string Name, byte[] Png)>> LoadAppIconsAsync(string serial, bool isWatch, int size, IEnumerable<string> packages)
    {
        if (_s.Helpers != null && await _s.Helpers.GetOrStartAsync(serial, isWatch) is { } helper)
            try { var fast = await helper.GetAppIconsAsync(size, packages); if (fast.Count > 0) return fast; } catch { }
        return await _s.Adb!.GetAppIconsAsync(serial, size, packages);
    }

    async Task<byte[]?> ReadIconAsync(DeviceRow row, string package)
    {
        try
        {
            var serial = await _s.Directory!.ConnectAsync(row);
            if (serial == null) return null;
            var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 256, [package]);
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
        Say(Loc.F("Removed {0}.", item.App.Name), StatusKind.Ok);
    }

    // ---------------------------------------------------------------- adding

    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial bool IsLoadingApps { get; set; }
    [ObservableProperty] public partial string AddFilter { get; set; } = "";
    [ObservableProperty] public partial string AddMessage { get; set; } = "";
    [ObservableProperty] public partial DeviceRow? AddDevice { get; set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmAddCommand))]
    public partial AddableApp? AddSelected { get; set; }
    public ObservableCollection<DeviceRow> AddDevices { get; } = new();
    public ObservableCollection<AddableApp> AddApps { get; } = new();

    partial void OnAddFilterChanged(string value) => ShowAddApps();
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
        AddMessage = Loc.F("Reading the apps of {0}…", row.Name);
        try
        {
            bool Added(string p) => _s.RemoteApps.Find(row.GroupId, p) != null;
            if (_s.Demo)
            {
                string[] demo = ["Calculator", "Calendar", "Camera", "Chat", "Clock", "Files", "Maps", "Music", "Notes", "Photos", "Settings", "Weather"];
                _addAll = demo.Select(n => new AddableApp("com.example." + n.ToLowerInvariant(), n, Added("com.example." + n.ToLowerInvariant()))
                    { Icon = RemoteAppIcons.LetterTile(n, 64) }).ToList();
                ShowAddApps();
                AddMessage = Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
                return;
            }
            var serial = await _s.Directory!.ConnectAsync(row);
            if (generation != _loadGeneration) return;
            if (serial == null) { AddMessage = Loc.F("Couldn't connect to {0}.", row.Name); return; }
            var apps = await LoadLauncherAppsAsync(serial, row.Type == "Watch");
            var namesKnown = apps != null;
            // The helper couldn't run: fall back to the package names of the apps you installed.
            apps ??= (await _s.Adb!.GetPackagesAsync(serial, false)).Select(p => new LauncherApp(p.Name, p.Name)).ToList();
            if (generation != _loadGeneration) return;
            _addAll = apps.Select(a =>
            {
                var cached = _iconCache.GetValueOrDefault((row.GroupId, a.Package));
                return new AddableApp(a.Package, a.Name, Added(a.Package))
                {
                    Icon = cached ?? RemoteAppIcons.LetterTile(a.Name, 64),
                    HasRealIcon = cached != null,
                };
            }).ToList();
            ShowAddApps();
            if (!namesKnown)
            {
                AddMessage = Loc.F("{0} apps on {1} (names and icons couldn't be read). Pick one and click Add.", _addAll.Count, row.Name);
                IsLoadingApps = false;
                return;
            }
            var pending = _addAll.Where(a => !a.HasRealIcon).ToList();
            if (pending.Count == 0)
            {
                AddMessage = Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
                IsLoadingApps = false;
                return;
            }
            AddMessage = Loc.F("{0} apps on {1} (loading icons…). Pick one and click Add.", _addAll.Count, row.Name);
            IsLoadingApps = false;

            // Load visible/searched apps first (fast ~1.5 s batch of 20), then the rest in larger batches of 60 so
            // typing in Search gets real icons almost immediately instead of waiting for A..Z.
            var first = true;
            var attempted = new HashSet<string>();
            while (generation == _loadGeneration)
            {
                var visible = AddApps.Where(a => !a.HasRealIcon && !attempted.Contains(a.Package)).Take(first ? 20 : 60).ToList();
                var batch = visible.Count > 0 ? visible : _addAll.Where(a => !a.HasRealIcon && !attempted.Contains(a.Package)).Take(60).ToList();
                if (batch.Count == 0) break;
                first = false;
                foreach (var a in batch) attempted.Add(a.Package);
                var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 64, batch.Select(a => a.Package));
                if (generation != _loadGeneration) return;
                foreach (var a in batch)
                {
                    if (icons.TryGetValue(a.Package, out var i) && RemoteAppIcons.FromPng(i.Png) is { } bmp)
                    {
                        a.Icon = bmp;
                        a.HasRealIcon = true;
                        _iconCache[(row.GroupId, a.Package)] = bmp;
                    }
                }
            }
            if (generation == _loadGeneration)
                AddMessage = Loc.F("{0} apps on {1}. Pick one and click Add.", _addAll.Count, row.Name);
        }
        catch (Exception ex) { if (generation == _loadGeneration) AddMessage = Loc.T("Couldn't read the app list: ") + ex.Message; }
        finally { if (generation == _loadGeneration) IsLoadingApps = false; }
    }

    void ShowAddApps()
    {
        var q = AddFilter.Trim();
        AddApps.Clear();
        foreach (var a in _addAll.Where(a => q.Length == 0 || a.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || a.Package.Contains(q, StringComparison.OrdinalIgnoreCase)))
            AddApps.Add(a);
    }

    bool CanAdd() => AddSelected != null;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    async Task ConfirmAdd()
    {
        if (AddSelected is not { } a || AddDevice is not { } row) return;
        await AddAsync(row, a.Package, a.Name);
        IsAdding = false;
    }

    /// <summary>Adds an app of a device (also from the app manager). Returns what happened, for a status line.</summary>
    public async Task<string> AddAsync(DeviceRow row, string package, string? name = null)
    {
        if (_s.RemoteApps.Find(row.GroupId, package) is { } existing)
        {
            Selected = Items.FirstOrDefault(i => i.App == existing);
            var already = Loc.F("{0} is already one of your remote apps.", existing.Name);
            Say(already, StatusKind.Info);
            return already;
        }
        var app = new RemoteApp
        {
            DeviceId = row.GroupId, Package = package, Name = name ?? package,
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
                    var icons = await LoadAppIconsAsync(serial, row.Type == "Watch", 256, [package]);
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
        Selected = item;
        OnPropertyChanged(nameof(IsEmpty));
        UpdateStates();
        var done = Loc.F("Added {0}. Open it, or create a shortcut for it.", app.Name);
        Say(done, StatusKind.Ok);
        return done;
    }
}
