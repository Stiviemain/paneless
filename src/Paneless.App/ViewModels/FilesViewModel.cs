using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Paneless.App.Localization;
using Paneless.Core;

namespace Paneless.App.ViewModels;

/// <summary>One file or folder row/tile in the Files &amp; photos window.</summary>
public sealed partial class DeviceFileItem(DeviceFileEntry entry) : ObservableObject
{
    public DeviceFileEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Path => Entry.Path;
    public bool IsDir => Entry.IsDir;
    public string Kind => Entry.Kind;
    public long SizeBytes => Entry.Size;
    public DateTime Modified => Entry.Modified;
    public bool CanPreview => Kind is "image" or "video";

    public string IconGlyph => Kind switch
    {
        "dir" => "📁",
        "image" => "🖼",
        "video" => "🎬",
        "apk" => "📦",
        "audio" => "🎵",
        "doc" => "📄",
        _ => "📃",
    };

    public string TypeText => Kind switch
    {
        "dir" => Loc.T("Folder"),
        "image" => Loc.T("Image"),
        "video" => Loc.T("Video"),
        "audio" => Loc.T("Audio"),
        "apk" => Loc.T("APK"),
        "doc" => Loc.T("Document"),
        _ => Loc.T("File"),
    };

    public string SizeText => IsDir ? "" : DeviceFileOps.FormatBytes(Entry.Size);
    public string DateText => Entry.Modified > DateTime.MinValue ? Entry.Modified.ToString("g") : "";

    public string TooltipText
    {
        get
        {
            var parts = new List<string> { Name, TypeText };
            if (!IsDir) parts.Add(SizeText);
            if (DateText.Length > 0) parts.Add(DateText);
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] public partial Bitmap? Thumbnail { get; set; }
    public bool HasThumbnail => Thumbnail != null;
    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));

    [ObservableProperty] public partial bool IsCut { get; set; }
    public double ItemOpacity => IsCut ? 0.45 : 1.0;
    partial void OnIsCutChanged(bool value) => OnPropertyChanged(nameof(ItemOpacity));

    [ObservableProperty] public partial bool IsDropTarget { get; set; }
}

/// <summary>A pinned folder shortcut in the left Places sidebar.</summary>
public sealed partial class SidebarPlace(string label, string path, string iconGlyph, Func<Task> activate, string? aliasPath = null) : ObservableObject
{
    public string Label { get; } = label;
    public string Path { get; } = path;
    public string? AliasPath { get; } = aliasPath;
    public string IconGlyph { get; } = iconGlyph;
    public IRelayCommand ActivateCommand { get; } = new AsyncRelayCommand(activate);

    [ObservableProperty] public partial bool IsActive { get; set; }
}

/// <summary>A clickable segment in the top breadcrumb path bar.</summary>
public sealed class BreadcrumbSegment(string label, string path, bool isLast, bool showSeparator, Func<Task> activate)
{
    public string Label { get; } = label;
    public string Path { get; } = path;
    public bool IsLast { get; } = isLast;
    public bool ShowSeparator { get; } = showSeparator;
    public IRelayCommand ActivateCommand { get; } = new AsyncRelayCommand(activate);
}

sealed record FileClipboard(IReadOnlyList<DeviceFileEntry> Entries, bool IsCut, string SourceDir);

/// <summary>Desktop-grade file &amp; photo manager powered by the on-device helper daemon and ADB shell.</summary>
public sealed partial class FilesViewModel : ObservableObject, IDisposable
{
    readonly AppServices _s;
    readonly MainViewModel _main;
    readonly DeviceRow _row;
    readonly Stack<string> _backStack = new();
    readonly Stack<string> _forwardStack = new();
    readonly List<DeviceFileItem> _allItems = [];
    IReadOnlyList<DeviceFileItem> _selectedItems = [];
    CancellationTokenSource? _thumbCts;
    CancellationTokenSource? _transferCts;
    FileClipboard? _clipboard;
    long _lastProgressPostTick;

    // Virtual demo directory tree used in --demo mode for interactive testing and snapshots.
    Dictionary<string, List<DeviceFileEntry>>? _demoFs;

    public FilesViewModel(AppServices services, MainViewModel main, DeviceRow row)
    {
        _s = services;
        _main = main;
        _row = row;
        Title = Loc.F("Files & photos on {0}", row.Name);

        QuickPlaces =
        [
            MakePlace("Camera", "/sdcard/DCIM/Camera", "📷"),
            MakePlace("Screenshots", "/sdcard/Pictures/Screenshots", "🖥", "/sdcard/DCIM/Screenshots"),
            MakePlace("Downloads", "/sdcard/Download", "⬇"),
            MakePlace("Pictures", "/sdcard/Pictures", "🖼"),
            MakePlace("Documents", "/sdcard/Documents", "📄"),
            MakePlace("Music", "/sdcard/Music", "🎵"),
            MakePlace("Movies", "/sdcard/Movies", "🎬"),
        ];
        StoragePlaces =
        [
            MakePlace("Internal storage", "/sdcard", "📱"),
        ];

        RebuildBreadcrumbs();
        UpdateActivePlace();
        UpdateSelectionSummary();
    }

    SidebarPlace MakePlace(string englishLabel, string path, string glyph, string? alias = null)
    {
        var resolvedPath = path;
        return new SidebarPlace(Loc.T(englishLabel), path, glyph, () => NavigateAsync(resolvedPath), alias);
    }

    public string Title { get; }
    public ObservableCollection<SidebarPlace> QuickPlaces { get; }
    public ObservableCollection<SidebarPlace> StoragePlaces { get; }
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();
    public ObservableCollection<DeviceFileItem> FilteredItems { get; } = new();

    public Func<string, Task<string?>>? PickSavePathAsync { get; set; }
    public Func<Task<IReadOnlyList<string>>>? PickUploadFilesAsync { get; set; }
    public Func<Task<IReadOnlyList<string>>>? PickUploadFoldersAsync { get; set; }
    public Func<string, Task<string?>>? PickDownloadFolderAsync { get; set; }
    public Func<string, string, string, Task<string?>>? PromptAsync { get; set; }
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }
    public Func<string, Task>? CopyTextToClipboardAsync { get; set; }

    public event Action<IReadOnlyList<DeviceFileItem>>? RequestSelectItems;

    [ObservableProperty] public partial string CurrentPath { get; set; } = "/sdcard/DCIM/Camera";
    [ObservableProperty] public partial bool IsEditingPath { get; set; }
    [ObservableProperty] public partial string EditablePath { get; set; } = "/sdcard/DCIM/Camera";

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string SortColumn { get; set; } = "date";
    [ObservableProperty] public partial bool SortDescending { get; set; } = true;
    [ObservableProperty] public partial bool IsGridView { get; set; }
    [ObservableProperty] public partial bool ShowHidden { get; set; }

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial IBrush MessageBrush { get; set; } = Theme.Dim;

    [ObservableProperty] public partial bool HasStorageUsage { get; set; }
    [ObservableProperty] public partial string StorageSummaryText { get; set; } = "";
    [ObservableProperty] public partial double StorageUsedPercent { get; set; }

    [ObservableProperty] public partial bool IsTransferring { get; set; }
    [ObservableProperty] public partial string TransferTitle { get; set; } = "";
    [ObservableProperty] public partial string TransferDetail { get; set; } = "";
    [ObservableProperty] public partial string TransferMetrics { get; set; } = "";
    [ObservableProperty] public partial double TransferPercent { get; set; }
    [ObservableProperty] public partial bool TransferIndeterminate { get; set; }

    [ObservableProperty] public partial bool IsDragOver { get; set; }
    [ObservableProperty] public partial string DragOverPrompt { get; set; } = "";

    public bool IsDetailsView => !IsGridView;
    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);
    public bool IsEmpty => !IsLoading && FilteredItems.Count == 0;
    public string EmptyMessage => HasSearchText
        ? Loc.F("No items match “{0}”.", SearchText)
        : Loc.T("This folder is empty.");

    public bool CanGoBack => _backStack.Count > 0;
    public bool CanGoForward => _forwardStack.Count > 0;
    public bool CanGoUp => DeviceFileOps.NormalizeRemotePath(CurrentPath) != "/";

    public int SelectedCount => _selectedItems.Count;
    public DeviceFileItem? Selected => _selectedItems.Count > 0 ? _selectedItems[0] : null;
    public bool SelectedItemsContains(DeviceFileItem item) => _selectedItems.Contains(item);
    public bool HasSelection => _selectedItems.Count > 0;
    public bool IsSingleSelection => _selectedItems.Count == 1;
    public bool IsSingleDirSelected => _selectedItems.Count == 1 && _selectedItems[0].IsDir;
    public bool CanDownloadSelection => !IsTransferring && _selectedItems.Count > 0;
    public bool CanCancelTransfer => IsTransferring && _transferCts is { IsCancellationRequested: false };

    public bool HasClipboard => _clipboard is { Entries.Count: > 0 };
    public string PasteButtonLabel => _clipboard is { Entries.Count: > 0 } c
        ? Loc.F("Paste ({0})", c.Entries.Count)
        : Loc.T("Paste");
    public string ClipboardBannerText => _clipboard is { Entries.Count: > 0 } c
        ? (c.IsCut
            ? Loc.Count(c.Entries.Count, "{0} item ready to move", "{0} items ready to move")
            : Loc.Count(c.Entries.Count, "{0} item copied", "{0} items copied"))
        : "";

    [ObservableProperty] public partial string SelectionSummaryText { get; set; } = "";

    public string SortSummaryLabel
    {
        get
        {
            var col = SortColumn switch
            {
                "name" => Loc.T("Name"),
                "date" => Loc.T("Modified"),
                "size" => Loc.T("Size"),
                "type" => Loc.T("Type"),
                _ => Loc.T("Name"),
            };
            return col + (SortDescending ? " ↓" : " ↑");
        }
    }

    public string NameSortGlyph => SortColumn == "name" ? (SortDescending ? "↓" : "↑") : "";
    public string DateSortGlyph => SortColumn == "date" ? (SortDescending ? "↓" : "↑") : "";
    public string TypeSortGlyph => SortColumn == "type" ? (SortDescending ? "↓" : "↑") : "";
    public string SizeSortGlyph => SortColumn == "size" ? (SortDescending ? "↓" : "↑") : "";

    public string SortNameMenuHeader => (SortColumn == "name" ? "✓ " : "    ") + Loc.T("Name");
    public string SortDateMenuHeader => (SortColumn == "date" ? "✓ " : "    ") + Loc.T("Modified");
    public string SortSizeMenuHeader => (SortColumn == "size" ? "✓ " : "    ") + Loc.T("Size");
    public string SortTypeMenuHeader => (SortColumn == "type" ? "✓ " : "    ") + Loc.T("Type");
    public string SortAscMenuHeader => (!SortDescending ? "✓ " : "    ") + Loc.T("Ascending");
    public string SortDescMenuHeader => (SortDescending ? "✓ " : "    ") + Loc.T("Descending");
    public string ShowHiddenMenuHeader => (ShowHidden ? "✓ " : "    ") + Loc.T("Show hidden files");

    partial void OnCurrentPathChanged(string value)
    {
        OnPropertyChanged(nameof(CanGoUp));
        GoUpCommand.NotifyCanExecuteChanged();
        RebuildBreadcrumbs();
        UpdateActivePlace();
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        ApplyFilterAndSort();
    }

    partial void OnSortColumnChanged(string value)
    {
        NotifySortProperties();
        ApplyFilterAndSort();
    }

    partial void OnSortDescendingChanged(bool value)
    {
        NotifySortProperties();
        ApplyFilterAndSort();
    }

    partial void OnIsGridViewChanged(bool value) => OnPropertyChanged(nameof(IsDetailsView));

    partial void OnShowHiddenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowHiddenMenuHeader));
        _ = LoadAsync();
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyMessage));
    }

    partial void OnIsTransferringChanged(bool value)
    {
        UploadFilesCommand.NotifyCanExecuteChanged();
        UploadFolderCommand.NotifyCanExecuteChanged();
        DownloadCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        NewFolderCommand.NotifyCanExecuteChanged();
        CancelTransferCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanDownloadSelection));
        OnPropertyChanged(nameof(CanCancelTransfer));
    }

    void NotifySortProperties()
    {
        OnPropertyChanged(nameof(SortSummaryLabel));
        OnPropertyChanged(nameof(NameSortGlyph));
        OnPropertyChanged(nameof(DateSortGlyph));
        OnPropertyChanged(nameof(TypeSortGlyph));
        OnPropertyChanged(nameof(SizeSortGlyph));
        OnPropertyChanged(nameof(SortNameMenuHeader));
        OnPropertyChanged(nameof(SortDateMenuHeader));
        OnPropertyChanged(nameof(SortSizeMenuHeader));
        OnPropertyChanged(nameof(SortTypeMenuHeader));
        OnPropertyChanged(nameof(SortAscMenuHeader));
        OnPropertyChanged(nameof(SortDescMenuHeader));
    }

    void Say(string text, StatusKind kind = StatusKind.Info)
    {
        Message = text;
        MessageBrush = Theme.For(kind);
    }

    void RebuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        var raw = DeviceFileOps.BuildBreadcrumbs(CurrentPath, Loc.T("Internal storage"));
        for (var i = 0; i < raw.Count; i++)
        {
            var c = raw[i];
            var path = c.Path;
            Breadcrumbs.Add(new BreadcrumbSegment(c.Label, path, c.IsLast, i > 0, () => NavigateAsync(path)));
        }
    }

    void UpdateActivePlace()
    {
        var cur = DeviceFileOps.NormalizeRemotePath(CurrentPath);
        foreach (var p in QuickPlaces.Concat(StoragePlaces))
        {
            p.IsActive = string.Equals(cur, p.Path, StringComparison.Ordinal)
                         || (p.AliasPath != null && string.Equals(cur, p.AliasPath, StringComparison.Ordinal));
        }
    }

    public void SetSelection(IReadOnlyList<DeviceFileItem> items)
    {
        _selectedItems = items.ToList();
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsSingleSelection));
        OnPropertyChanged(nameof(IsSingleDirSelected));
        OnPropertyChanged(nameof(CanDownloadSelection));

        OpenFolderCommand.NotifyCanExecuteChanged();
        DownloadCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        CutCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        UpdateSelectionSummary();
    }

    void UpdateSelectionSummary()
    {
        var totalPart = Loc.Count(FilteredItems.Count, "{0} item", "{0} items");
        if (_selectedItems.Count == 0)
        {
            SelectionSummaryText = totalPart;
            return;
        }
        var selectedPart = Loc.Count(_selectedItems.Count, "{0} selected", "{0} selected");
        long fileBytes = 0;
        var hasFile = false;
        foreach (var item in _selectedItems)
        {
            if (!item.IsDir)
            {
                fileBytes += item.SizeBytes;
                hasFile = true;
            }
        }
        SelectionSummaryText = hasFile
            ? $"{totalPart} · {selectedPart} ({DeviceFileOps.FormatBytes(fileBytes)})"
            : $"{totalPart} · {selectedPart}";
    }

    void NotifyClipboardChanged()
    {
        OnPropertyChanged(nameof(HasClipboard));
        OnPropertyChanged(nameof(PasteButtonLabel));
        OnPropertyChanged(nameof(ClipboardBannerText));
        PasteCommand.NotifyCanExecuteChanged();
        ClearClipboardCommand.NotifyCanExecuteChanged();
        SyncCutVisualState();
    }

    void SyncCutVisualState()
    {
        var cutSet = _clipboard is { IsCut: true } clip
            ? clip.Entries.Select(e => DeviceFileOps.NormalizeRemotePath(e.Path)).ToHashSet(StringComparer.Ordinal)
            : null;
        foreach (var item in _allItems)
            item.IsCut = cutSet != null && cutSet.Contains(DeviceFileOps.NormalizeRemotePath(item.Path));
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    Task GoBack()
    {
        if (_backStack.Count == 0) return Task.CompletedTask;
        var target = _backStack.Pop();
        _forwardStack.Push(CurrentPath);
        NotifyHistoryChanged();
        return NavigateInternalAsync(target, recordHistory: false);
    }

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    Task GoForward()
    {
        if (_forwardStack.Count == 0) return Task.CompletedTask;
        var target = _forwardStack.Pop();
        _backStack.Push(CurrentPath);
        NotifyHistoryChanged();
        return NavigateInternalAsync(target, recordHistory: false);
    }

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    Task GoUp() => NavigateAsync(DeviceFileOps.ParentRemotePath(CurrentPath));

    [RelayCommand]
    Task Refresh() => LoadAsync();

    void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    void BeginEditPath()
    {
        EditablePath = CurrentPath;
        IsEditingPath = true;
    }

    [RelayCommand]
    async Task CommitEditPath()
    {
        var target = DeviceFileOps.NormalizeRemotePath(EditablePath);
        IsEditingPath = false;
        if (!string.Equals(target, CurrentPath, StringComparison.Ordinal))
            await NavigateAsync(target);
    }

    [RelayCommand]
    void CancelEditPath()
    {
        IsEditingPath = false;
        EditablePath = CurrentPath;
    }

    [RelayCommand]
    void ClearSearch() => SearchText = "";

    [RelayCommand]
    void SetDetailsView() => IsGridView = false;

    [RelayCommand]
    void SetGridView() => IsGridView = true;

    [RelayCommand]
    void ToggleShowHidden() => ShowHidden = !ShowHidden;

    [RelayCommand]
    void SortBy(string column)
    {
        if (string.IsNullOrEmpty(column)) return;
        if (string.Equals(SortColumn, column, StringComparison.Ordinal))
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = column is "date" or "size";
        }
    }

    [RelayCommand]
    void SetSortDirection(string dir) => SortDescending = string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase);

    public Task NavigateAsync(string path, string? sort = null) =>
        NavigateInternalAsync(path, recordHistory: true, sort: sort);

    Task NavigateInternalAsync(string path, bool recordHistory, string? sort = null)
    {
        var target = DeviceFileOps.NormalizeRemotePath(path);
        IsEditingPath = false;
        if (recordHistory && !string.Equals(target, CurrentPath, StringComparison.Ordinal))
        {
            _backStack.Push(CurrentPath);
            _forwardStack.Clear();
            NotifyHistoryChanged();
        }
        if (sort != null)
        {
            SortColumn = sort;
            SortDescending = sort is "date" or "size";
        }
        if (!string.IsNullOrEmpty(SearchText)) SearchText = "";
        CurrentPath = target;
        return LoadAsync();
    }

    public async Task LoadAsync(IReadOnlyCollection<string>? selectPathsAfterLoad = null)
    {
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();
        var ct = _thumbCts.Token;

        IsLoading = true;
        foreach (var old in _allItems) old.Thumbnail?.Dispose();
        _allItems.Clear();
        FilteredItems.Clear();
        SetSelection([]);
        Say(Loc.F("Reading {0}…", CurrentPath));

        try
        {
            if (_s.Demo)
            {
                EnsureDemoFs();
                var norm = DeviceFileOps.NormalizeRemotePath(CurrentPath);
                if (!_demoFs!.TryGetValue(norm, out var demoList))
                {
                    if (norm == "/sdcard/Pictures/Screenshots" && _demoFs.TryGetValue("/sdcard/DCIM/Screenshots", out var altList))
                    {
                        CurrentPath = "/sdcard/DCIM/Screenshots";
                        demoList = altList;
                    }
                }
                if (demoList == null)
                {
                    Say(Loc.F("Folder not found: {0}", CurrentPath), StatusKind.Warn);
                    return;
                }
                foreach (var e in demoList)
                {
                    if (!ShowHidden && e.Name.StartsWith('.')) continue;
                    _allItems.Add(new DeviceFileItem(e));
                }
                SyncCutVisualState();
                ApplyFilterAndSort(selectPathsAfterLoad);
                HasStorageUsage = true;
                var total = 128L * 1024 * 1024 * 1024;
                var used = 63_800_000_000L;
                StorageUsedPercent = used * 100.0 / total;
                StorageSummaryText = Loc.F("{0} free of {1}", DeviceFileOps.FormatBytes(total - used), DeviceFileOps.FormatBytes(total));
                Say("");
                return;
            }

            var serial = await _s.Directory!.ConnectAsync(_row);
            if (serial == null || _s.Helpers == null)
            {
                Say(Loc.F("Couldn't connect to {0}.", _row.Name), StatusKind.Error);
                return;
            }
            var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch", ct);
            if (helper == null || !helper.Supports("files_ls"))
            {
                Say(Loc.T("Couldn't start the on-device file helper."), StatusKind.Error);
                return;
            }

            var serverSort = SortColumn == "date" ? "date" : "name";
            var entries = await helper.ListFilesAsync(CurrentPath, serverSort, ShowHidden, 2000, ct);
            if (entries == null && CurrentPath == "/sdcard/Pictures/Screenshots")
            {
                entries = await helper.ListFilesAsync("/sdcard/DCIM/Screenshots", serverSort, ShowHidden, 2000, ct);
                if (entries != null) CurrentPath = "/sdcard/DCIM/Screenshots";
            }
            if (entries == null)
            {
                Say(Loc.F("Folder not found: {0}", CurrentPath), StatusKind.Warn);
                return;
            }

            foreach (var e in entries) _allItems.Add(new DeviceFileItem(e));
            SyncCutVisualState();
            ApplyFilterAndSort(selectPathsAfterLoad);
            Say("");
            IsLoading = false;

            _ = RefreshStorageUsageAsync(helper, ct);

            // Load thumbnails lazily on-device (fast compressed JPEGs) without blocking the UI.
            var previewItems = FilteredItems.Where(i => i.CanPreview).Take(120).ToList();
            _ = Task.Run(async () =>
            {
                foreach (var item in previewItems)
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var jpg = await helper.GetThumbnailAsync(item.Path, 260, ct);
                        if (jpg == null || ct.IsCancellationRequested) continue;
                        using var ms = new MemoryStream(jpg);
                        var bmp = new Bitmap(ms);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (ct.IsCancellationRequested) bmp.Dispose();
                            else item.Thumbnail = bmp;
                        });
                    }
                    catch { }
                }
            }, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Say(Loc.T("Couldn't read folder: ") + ex.Message, StatusKind.Error); }
        finally { IsLoading = false; }
    }

    async Task RefreshStorageUsageAsync(DeviceHelperClient? helper = null, CancellationToken ct = default)
    {
        if (_s.Demo) return;
        try
        {
            if (helper == null)
            {
                var serial = await _s.Directory!.ConnectAsync(_row);
                if (serial == null || _s.Helpers == null) return;
                helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch", ct);
            }
            if (helper == null) return;
            var usage = await helper.GetStorageUsageAsync(CurrentPath, ct);
            if (usage == null || ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested) return;
                HasStorageUsage = true;
                StorageUsedPercent = usage.UsedPercent;
                StorageSummaryText = Loc.F("{0} free of {1}",
                    DeviceFileOps.FormatBytes(usage.FreeBytes),
                    DeviceFileOps.FormatBytes(usage.TotalBytes));
            });
        }
        catch { }
    }

    void ApplyFilterAndSort(IReadOnlyCollection<string>? selectPaths = null)
    {
        var query = SearchText.Trim();
        var prevSelected = selectPaths != null
            ? selectPaths.Select(DeviceFileOps.NormalizeRemotePath).ToHashSet(StringComparer.Ordinal)
            : _selectedItems.Select(i => DeviceFileOps.NormalizeRemotePath(i.Path)).ToHashSet(StringComparer.Ordinal);

        IEnumerable<DeviceFileItem> seq = _allItems;
        if (query.Length > 0)
            seq = seq.Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase));

        var sorted = seq.OrderBy(i => i.IsDir ? 0 : 1);
        sorted = (SortColumn, SortDescending) switch
        {
            ("date", false) => sorted.ThenBy(i => i.Modified).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("date", true) => sorted.ThenByDescending(i => i.Modified).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("size", false) => sorted.ThenBy(i => i.SizeBytes).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("size", true) => sorted.ThenByDescending(i => i.SizeBytes).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("type", false) => sorted.ThenBy(i => i.TypeText, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            ("type", true) => sorted.ThenByDescending(i => i.TypeText, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            (_, true) => sorted.ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => sorted.ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
        };

        var result = sorted.ToList();
        FilteredItems.Clear();
        foreach (var item in result) FilteredItems.Add(item);

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyMessage));

        var toReselect = prevSelected.Count > 0
            ? result.Where(i => prevSelected.Contains(DeviceFileOps.NormalizeRemotePath(i.Path))).ToList()
            : [];
        SetSelection(toReselect);
        RequestSelectItems?.Invoke(toReselect);
    }

    bool CanOpenFolder() => Selected is { IsDir: true } && _selectedItems.Count == 1;

    [RelayCommand(CanExecute = nameof(CanOpenFolder))]
    Task OpenFolder() => Selected is { IsDir: true } d ? NavigateAsync(d.Path) : Task.CompletedTask;

    public Task ActivateItemAsync(DeviceFileItem item) => item.IsDir ? NavigateAsync(item.Path) : DownloadAsync();

    [RelayCommand(CanExecute = nameof(CanDownloadSelection))]
    Task Download() => DownloadAsync();

    async Task DownloadAsync()
    {
        if (IsTransferring || _selectedItems.Count == 0) return;

        // Single file: ask exact save path via SaveFilePicker.
        if (_selectedItems.Count == 1 && !_selectedItems[0].IsDir)
        {
            var item = _selectedItems[0];
            if (_s.Demo)
            {
                await RunDemoTransferAsync(
                    Loc.F("Downloading {0}…", item.Name),
                    [item.Name],
                    Math.Max(1, item.SizeBytes));
                Say(Loc.F("Demo mode: would save {0}.", item.Name), StatusKind.Ok);
                return;
            }

            var target = PickSavePathAsync != null
                ? await PickSavePathAsync(item.Name)
                : Path.Combine(ScriptRunner.OutputDir, item.Name);
            if (string.IsNullOrEmpty(target)) return;

            var serial = await _s.Directory!.ConnectAsync(_row);
            if (serial == null || _s.Helpers == null) { Say(Loc.F("Couldn't connect to {0}.", _row.Name), StatusKind.Error); return; }
            var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
            if (helper == null) return;

            StartTransfer(Loc.F("Downloading {0}…", item.Name), item.Name, indeterminate: false);
            var ct = _transferCts!.Token;
            var sw = Stopwatch.StartNew();
            try
            {
                var ok = await helper.DownloadFileAsync(item.Path, target, (received, total) =>
                {
                    var effTotal = total > 0 ? total : item.SizeBytes;
                    var speed = received / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                    PostProgress(new TransferProgress(item.Name, 0, 1, received, effTotal, speed, effTotal <= 0));
                }, ct);

                if (ok)
                {
                    Say(Loc.F("Saved: {0}", target), StatusKind.Ok);
                    _main.Report(Loc.F("Saved {0} from {1}.", item.Name, _row.Name), StatusKind.Ok);
                    ToolbarViewModel.Reveal(target);
                }
                else
                {
                    Say(Loc.F("Couldn't save {0}.", item.Name), StatusKind.Error);
                }
            }
            catch (OperationCanceledException)
            {
                Say(Loc.T("Download cancelled."), StatusKind.Warn);
            }
            catch (Exception ex)
            {
                Say(Loc.F("Couldn't save {0}: {1}", item.Name, ex.Message), StatusKind.Error);
            }
            finally
            {
                FinishTransfer();
            }
            return;
        }

        // Folder(s) or multiple selected items: ask destination PC folder and mirror structure recursively.
        var selectionSnapshot = _selectedItems.Select(i => i.Entry).ToList();
        if (_s.Demo)
        {
            await RunDemoTransferAsync(
                Loc.T("Downloading selection…"),
                selectionSnapshot.Select(e => e.Name).ToList(),
                Math.Max(1, selectionSnapshot.Sum(e => Math.Max(64_000, e.Size))));
            Say(Loc.Count(selectionSnapshot.Count, "Demo mode: would save {0} item.", "Demo mode: would save {0} items."), StatusKind.Ok);
            return;
        }

        var suggestedFolderName = Path.GetFileName(CurrentPath.TrimEnd('/'));
        var targetDir = PickDownloadFolderAsync != null
            ? await PickDownloadFolderAsync(string.IsNullOrEmpty(suggestedFolderName) ? _row.Name : suggestedFolderName)
            : ScriptRunner.OutputDir;
        if (string.IsNullOrEmpty(targetDir)) return;

        var s2 = await _s.Directory!.ConnectAsync(_row);
        if (s2 == null || _s.Helpers == null) { Say(Loc.F("Couldn't connect to {0}.", _row.Name), StatusKind.Error); return; }
        var helper2 = await _s.Helpers.GetOrStartAsync(s2, _row.Type == "Watch");
        if (helper2 == null) return;

        StartTransfer(Loc.T("Preparing download…"), Loc.T("Scanning selected folders on device…"), indeterminate: true);
        var ct2 = _transferCts!.Token;
        try
        {
            var plan = await helper2.BuildDownloadPlanAsync(selectionSnapshot, targetDir, ct2);
            TransferTitle = Loc.F("Downloading to {0}…", Path.GetFileName(targetDir) is { Length: > 0 } n ? n : targetDir);
            TransferIndeterminate = false;

            var (okFiles, failFiles) = await helper2.DownloadPlanAsync(plan, PostProgress, ct2);
            if (plan.Files.Count == 0 && plan.LocalDirectories.Count > 0)
            {
                Say(Loc.Count(plan.LocalDirectories.Count - 1, "Saved {0} empty folder.", "Saved {0} empty folders."), StatusKind.Ok);
                ToolbarViewModel.Reveal(targetDir);
            }
            else if (failFiles == 0)
            {
                var summary = Loc.F("Saved {0} ({1}) to {2}.",
                    Loc.Count(okFiles, "{0} file", "{0} files"),
                    DeviceFileOps.FormatBytes(plan.TotalBytes),
                    targetDir);
                Say(summary, StatusKind.Ok);
                _main.Report(summary, StatusKind.Ok);
                ToolbarViewModel.Reveal(targetDir);
            }
            else
            {
                Say(Loc.F("Downloaded {0} of {1} files ({2} failed).", okFiles, plan.Files.Count, failFiles), StatusKind.Warn);
            }
        }
        catch (OperationCanceledException)
        {
            Say(Loc.T("Download cancelled."), StatusKind.Warn);
        }
        catch (Exception ex)
        {
            Say(Loc.T("Download failed: ") + ex.Message, StatusKind.Error);
        }
        finally
        {
            FinishTransfer();
        }
    }

    bool CanStartTransfer() => !IsTransferring;

    [RelayCommand(CanExecute = nameof(CanStartTransfer))]
    async Task UploadFiles()
    {
        if (PickUploadFilesAsync == null) return;
        var files = await PickUploadFilesAsync();
        if (files.Count == 0) return;
        await UploadPathsAsync(files);
    }

    [RelayCommand(CanExecute = nameof(CanStartTransfer))]
    async Task UploadFolder()
    {
        if (PickUploadFoldersAsync == null) return;
        var folders = await PickUploadFoldersAsync();
        if (folders.Count == 0) return;
        await UploadPathsAsync(folders);
    }

    /// <summary>Uploads one or more local files and/or folders (recursively) into <paramref name="targetRemoteDir"/> (or <see cref="CurrentPath"/>).</summary>
    public async Task UploadPathsAsync(IReadOnlyList<string> paths, string? targetRemoteDir = null)
    {
        if (paths.Count == 0) return;
        if (IsTransferring) { Say(Loc.T("A transfer is already in progress."), StatusKind.Warn); return; }

        var destDir = DeviceFileOps.NormalizeRemotePath(targetRemoteDir ?? CurrentPath);
        StartTransfer(Loc.T("Preparing upload…"), Loc.T("Scanning selected files and folders…"), indeterminate: true);
        var ct = _transferCts!.Token;

        LocalUploadPlan plan;
        try
        {
            plan = await Task.Run(() => DeviceFileOps.BuildUploadPlan(paths, destDir), ct);
        }
        catch (OperationCanceledException)
        {
            FinishTransfer();
            Say(Loc.T("Upload cancelled."), StatusKind.Warn);
            return;
        }
        catch (Exception ex)
        {
            FinishTransfer();
            Say(Loc.T("Upload failed: ") + ex.Message, StatusKind.Error);
            return;
        }

        if (plan.Files.Count == 0 && plan.RemoteDirectories.Count == 0)
        {
            FinishTransfer();
            Say(Loc.T("No files or folders found to upload."), StatusKind.Warn);
            return;
        }

        if (_s.Demo)
        {
            try
            {
                var names = plan.Files.Select(f => Path.GetFileName(f.LocalPath)).ToList();
                if (names.Count == 0) names = plan.RemoteDirectories.Select(d => Path.GetFileName(d)).ToList();
                await RunDemoTransferBodyAsync(
                    Loc.F("Uploading to {0}…", Path.GetFileName(destDir) is { Length: > 0 } leaf ? leaf : destDir),
                    names,
                    Math.Max(1, plan.TotalBytes),
                    ct);
                AddUploadPlanToDemoFs(plan, destDir);
                Say(Loc.F("Demo mode: uploaded {0} ({1}).",
                    Loc.Count(plan.Files.Count, "{0} file", "{0} files"),
                    DeviceFileOps.FormatBytes(plan.TotalBytes)), StatusKind.Ok);
                await LoadAsync();
            }
            catch (OperationCanceledException)
            {
                Say(Loc.T("Upload cancelled."), StatusKind.Warn);
            }
            finally
            {
                FinishTransfer();
            }
            return;
        }

        var serial = await _s.Directory!.ConnectAsync(_row);
        if (serial == null || _s.Helpers == null)
        {
            FinishTransfer();
            Say(Loc.F("Couldn't connect to {0}.", _row.Name), StatusKind.Error);
            return;
        }
        var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
        if (helper == null)
        {
            FinishTransfer();
            Say(Loc.T("Couldn't start the on-device file helper."), StatusKind.Error);
            return;
        }

        var folderLeaf = Path.GetFileName(destDir.TrimEnd('/'));
        TransferTitle = Loc.F("Uploading to {0}…", string.IsNullOrEmpty(folderLeaf) ? destDir : folderLeaf);
        TransferIndeterminate = false;

        var refreshedNeeded = false;
        try
        {
            var (okFiles, failFiles, createdDirs) = await helper.UploadPlanAsync(plan, PostProgress, ct);
            refreshedNeeded = okFiles > 0 || createdDirs > 0;
            if (plan.Files.Count == 0)
            {
                Say(Loc.Count(createdDirs, "Created {0} empty folder.", "Created {0} empty folders."), StatusKind.Ok);
            }
            else if (failFiles == 0)
            {
                var summary = plan.RootFolderCount > 0
                    ? Loc.F("Uploaded {0} and {1} ({2}).",
                        Loc.Count(plan.RootFolderCount, "{0} folder", "{0} folders"),
                        Loc.Count(okFiles, "{0} file", "{0} files"),
                        DeviceFileOps.FormatBytes(plan.TotalBytes))
                    : Loc.F("Uploaded {0} ({1}).",
                        Loc.Count(okFiles, "{0} file", "{0} files"),
                        DeviceFileOps.FormatBytes(plan.TotalBytes));
                Say(summary, StatusKind.Ok);
                _main.Report(summary, StatusKind.Ok);
            }
            else
            {
                Say(Loc.F("Uploaded {0} of {1} files ({2} failed).", okFiles, plan.Files.Count, failFiles), StatusKind.Warn);
            }
        }
        catch (OperationCanceledException)
        {
            refreshedNeeded = true;
            Say(Loc.T("Upload cancelled."), StatusKind.Warn);
        }
        catch (Exception ex)
        {
            refreshedNeeded = true;
            Say(Loc.T("Upload failed: ") + ex.Message, StatusKind.Error);
        }
        finally
        {
            FinishTransfer();
        }

        if (refreshedNeeded && string.Equals(destDir, DeviceFileOps.NormalizeRemotePath(CurrentPath), StringComparison.Ordinal))
            await LoadAsync();
        else if (refreshedNeeded)
            _ = RefreshStorageUsageAsync(helper);
    }

    void StartTransfer(string title, string detail, bool indeterminate)
    {
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        _lastProgressPostTick = 0;
        TransferTitle = title;
        TransferDetail = detail;
        TransferMetrics = "";
        TransferPercent = 0;
        TransferIndeterminate = indeterminate;
        IsTransferring = true;
    }

    void PostProgress(TransferProgress p)
    {
        var now = Environment.TickCount64;
        var done = p.TotalBytes > 0 ? p.TransferredBytes >= p.TotalBytes : p.CompletedItems >= p.TotalItems;
        if (!done && now - _lastProgressPostTick < 60) return;
        _lastProgressPostTick = now;

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsTransferring) return;
            TransferIndeterminate = p.IsIndeterminate;
            TransferPercent = p.Percent;
            if (p.TotalItems > 0)
            {
                var currentIdx = p.CompletedItems < p.TotalItems ? p.CompletedItems + 1 : p.TotalItems;
                TransferDetail = Loc.F("{0} of {1}: {2}", currentIdx, p.TotalItems, p.CurrentItemName);
            }
            else if (!string.IsNullOrEmpty(p.CurrentItemName))
            {
                TransferDetail = p.CurrentItemName;
            }

            if (p.TotalBytes > 0)
            {
                var pct = (int)Math.Round(p.Percent);
                var bytes = $"{DeviceFileOps.FormatBytes(p.TransferredBytes)} / {DeviceFileOps.FormatBytes(p.TotalBytes)}";
                var speed = DeviceFileOps.FormatSpeed(p.BytesPerSecond);
                TransferMetrics = speed.Length > 0 ? $"{bytes} · {pct}% · {speed}" : $"{bytes} · {pct}%";
            }
            else if (p.TotalItems > 0)
            {
                TransferMetrics = $"{(int)Math.Round(p.Percent)}%";
            }
        });
    }

    void FinishTransfer()
    {
        IsTransferring = false;
        TransferIndeterminate = false;
        _transferCts?.Dispose();
        _transferCts = null;
        CancelTransferCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCancelTransfer));
    }

    [RelayCommand(CanExecute = nameof(CanCancelTransfer))]
    void CancelTransfer()
    {
        if (_transferCts == null || _transferCts.IsCancellationRequested) return;
        _transferCts.Cancel();
        TransferDetail = Loc.T("Cancelling transfer…");
        CancelTransferCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanCancelTransfer));
    }

    bool CanCreateFolder() => !IsTransferring;

    [RelayCommand(CanExecute = nameof(CanCreateFolder))]
    async Task NewFolder()
    {
        if (PromptAsync == null) return;
        var raw = await PromptAsync(Loc.T("New folder"), Loc.T("Folder name:"), "");
        if (raw == null) return;
        var (cleanName, err) = DeviceFileOps.ValidateEntryName(raw);
        if (cleanName == null)
        {
            Say(err ?? Loc.T("Invalid name."), StatusKind.Warn);
            return;
        }

        var newPath = DeviceFileOps.JoinRemotePath(CurrentPath, cleanName);
        if (_s.Demo)
        {
            EnsureDemoFs();
            var list = GetOrCreateDemoDir(CurrentPath);
            if (list.Any(e => string.Equals(e.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                Say(Loc.T("An item with that name already exists."), StatusKind.Error);
                return;
            }
            list.Add(new DeviceFileEntry(cleanName, newPath, true, 0, DateTime.Now, "dir"));
            GetOrCreateDemoDir(newPath);
            Say(Loc.F("Created {0}.", cleanName), StatusKind.Ok);
            await LoadAsync([newPath]);
            return;
        }

        var serial = await _s.Directory!.ConnectAsync(_row);
        if (serial == null || _s.Helpers == null) return;
        var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
        if (helper == null) return;

        var ok = await helper.MakeDirAsync(newPath);
        Say(ok ? Loc.F("Created {0}.", cleanName) : Loc.T("Couldn't create the folder."), ok ? StatusKind.Ok : StatusKind.Error);
        if (ok) await LoadAsync([newPath]);
    }

    bool CanRename() => !IsTransferring && _selectedItems.Count == 1;

    [RelayCommand(CanExecute = nameof(CanRename))]
    async Task Rename()
    {
        if (_selectedItems.Count != 1 || PromptAsync == null) return;
        var item = _selectedItems[0];
        var raw = await PromptAsync(Loc.T("Rename"), Loc.T("New name:"), item.Name);
        if (raw == null) return;

        var (cleanName, err) = DeviceFileOps.ValidateEntryName(raw);
        if (cleanName == null)
        {
            Say(err ?? Loc.T("Invalid name."), StatusKind.Warn);
            return;
        }
        if (string.Equals(cleanName, item.Name, StringComparison.Ordinal)) return;

        var dst = DeviceFileOps.JoinRemotePath(DeviceFileOps.ParentRemotePath(item.Path), cleanName);
        if (_s.Demo)
        {
            EnsureDemoFs();
            var list = GetOrCreateDemoDir(CurrentPath);
            var sameCaseOnly = string.Equals(cleanName, item.Name, StringComparison.OrdinalIgnoreCase);
            if (!sameCaseOnly && list.Any(e => string.Equals(e.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
            {
                Say(Loc.T("An item with that name already exists."), StatusKind.Error);
                return;
            }
            var idx = list.FindIndex(e => string.Equals(e.Path, item.Path, StringComparison.Ordinal));
            if (idx >= 0)
            {
                var old = list[idx];
                list[idx] = old with { Name = cleanName, Path = dst, Modified = DateTime.Now };
                if (old.IsDir) RenameDemoSubtree(old.Path, dst);
            }
            Say(Loc.F("Renamed to {0}.", cleanName), StatusKind.Ok);
            await LoadAsync([dst]);
            return;
        }

        var serial = await _s.Directory!.ConnectAsync(_row);
        if (serial == null || _s.Helpers == null) return;
        var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
        if (helper == null) return;

        var (ok, moveErr) = await helper.RenameOrMoveAsync(item.Path, dst);
        if (ok)
        {
            Say(Loc.F("Renamed to {0}.", cleanName), StatusKind.Ok);
            await LoadAsync([dst]);
        }
        else
        {
            Say(moveErr ?? Loc.T("Couldn't rename the item."), StatusKind.Error);
        }
    }

    bool CanCutOrCopy() => _selectedItems.Count > 0;

    [RelayCommand(CanExecute = nameof(CanCutOrCopy))]
    void Cut()
    {
        if (_selectedItems.Count == 0) return;
        _clipboard = new FileClipboard(_selectedItems.Select(i => i.Entry).ToList(), IsCut: true, DeviceFileOps.NormalizeRemotePath(CurrentPath));
        NotifyClipboardChanged();
        Say(Loc.Count(_clipboard.Entries.Count, "{0} item ready to move.", "{0} items ready to move."));
    }

    [RelayCommand(CanExecute = nameof(CanCutOrCopy))]
    void Copy()
    {
        if (_selectedItems.Count == 0) return;
        _clipboard = new FileClipboard(_selectedItems.Select(i => i.Entry).ToList(), IsCut: false, DeviceFileOps.NormalizeRemotePath(CurrentPath));
        NotifyClipboardChanged();
        Say(Loc.Count(_clipboard.Entries.Count, "{0} item copied.", "{0} items copied."));
    }

    [RelayCommand(CanExecute = nameof(HasClipboard))]
    void ClearClipboard()
    {
        _clipboard = null;
        NotifyClipboardChanged();
    }

    bool CanPaste() => !IsTransferring && HasClipboard;

    [RelayCommand(CanExecute = nameof(CanPaste))]
    async Task Paste()
    {
        if (_clipboard is not { Entries.Count: > 0 } clip || IsTransferring) return;
        var destDir = DeviceFileOps.NormalizeRemotePath(CurrentPath);
        if (clip.IsCut && string.Equals(destDir, clip.SourceDir, StringComparison.Ordinal))
        {
            Say(Loc.T("Items are already in this folder."), StatusKind.Info);
            ClearClipboard();
            return;
        }

        foreach (var entry in clip.Entries)
        {
            if (entry.IsDir && DeviceFileOps.IsSameOrDescendantPath(entry.Path, destDir))
            {
                Say(clip.IsCut ? Loc.T("Cannot move a folder into itself.") : Loc.T("Cannot copy a folder into itself."), StatusKind.Error);
                return;
            }
        }

        if (_s.Demo)
        {
            EnsureDemoFs();
            var targetList = GetOrCreateDemoDir(destDir);
            var createdPaths = new List<string>();
            foreach (var entry in clip.Entries)
            {
                var targetName = entry.Name;
                if (!clip.IsCut && string.Equals(destDir, clip.SourceDir, StringComparison.Ordinal))
                    targetName = UniqueDemoCopyName(targetList, entry.Name, entry.IsDir);
                else if (targetList.Any(e => string.Equals(e.Name, targetName, StringComparison.OrdinalIgnoreCase)))
                {
                    Say(Loc.T("An item with that name already exists."), StatusKind.Error);
                    return;
                }

                var dst = DeviceFileOps.JoinRemotePath(destDir, targetName);
                targetList.Add(entry with { Name = targetName, Path = dst, Modified = DateTime.Now });
                if (entry.IsDir) CopyDemoSubtree(entry.Path, dst);
                if (clip.IsCut && _demoFs!.TryGetValue(clip.SourceDir, out var srcList))
                {
                    srcList.RemoveAll(e => string.Equals(e.Path, entry.Path, StringComparison.Ordinal));
                    if (entry.IsDir) _demoFs.Remove(DeviceFileOps.NormalizeRemotePath(entry.Path));
                }
                createdPaths.Add(dst);
            }
            var actionDone = clip.IsCut
                ? Loc.Count(createdPaths.Count, "Moved {0} item.", "Moved {0} items.")
                : Loc.Count(createdPaths.Count, "Copied {0} item.", "Copied {0} items.");
            if (clip.IsCut) ClearClipboard();
            Say(actionDone, StatusKind.Ok);
            await LoadAsync(createdPaths);
            return;
        }

        var serial = await _s.Directory!.ConnectAsync(_row);
        if (serial == null || _s.Helpers == null) return;
        var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
        if (helper == null) return;

        var total = clip.Entries.Count;
        var okCount = 0;
        var pastedPaths = new List<string>();
        string? firstErr = null;
        var cancelled = false;

        if (total > 1)
            StartTransfer(clip.IsCut ? Loc.T("Moving items…") : Loc.T("Copying items…"), "", indeterminate: false);
        var ct = _transferCts?.Token ?? CancellationToken.None;

        try
        {
            for (var i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = clip.Entries[i];
                if (total > 1)
                    PostProgress(new TransferProgress(entry.Name, i, total, 0, 0, 0, false));

                var targetName = entry.Name;
                if (!clip.IsCut && string.Equals(destDir, clip.SourceDir, StringComparison.Ordinal))
                    targetName = UniqueRemoteCopyName(targetName, entry.IsDir);

                var dst = DeviceFileOps.JoinRemotePath(destDir, targetName);
                var (ok, err) = clip.IsCut
                    ? await helper.RenameOrMoveAsync(entry.Path, dst, ct)
                    : await helper.CopyAsync(entry.Path, dst, ct);

                if (ok)
                {
                    okCount++;
                    pastedPaths.Add(dst);
                }
                else
                {
                    firstErr ??= err;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            if (total > 1) FinishTransfer();
        }

        if (clip.IsCut && okCount == total)
            ClearClipboard();

        if (cancelled)
            Say(Loc.T("Operation cancelled."), StatusKind.Warn);
        else if (okCount == total)
            Say(clip.IsCut
                ? Loc.Count(okCount, "Moved {0} item.", "Moved {0} items.")
                : Loc.Count(okCount, "Copied {0} item.", "Copied {0} items."), StatusKind.Ok);
        else
            Say(firstErr ?? Loc.F("Completed {0} of {1}.", okCount, total), StatusKind.Warn);

        await LoadAsync(pastedPaths);
    }

    string UniqueRemoteCopyName(string name, bool isDir)
    {
        var existing = _allItems.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? "" : Path.GetExtension(name);
        var candidate = $"{stem} - Copy{ext}";
        var n = 2;
        while (existing.Contains(candidate))
        {
            candidate = $"{stem} - Copy ({n}){ext}";
            n++;
        }
        return candidate;
    }

    static string UniqueDemoCopyName(List<DeviceFileEntry> list, string name, bool isDir)
    {
        var existing = list.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? "" : Path.GetExtension(name);
        var candidate = $"{stem} - Copy{ext}";
        var n = 2;
        while (existing.Contains(candidate))
        {
            candidate = $"{stem} - Copy ({n}){ext}";
            n++;
        }
        return candidate;
    }

    bool CanDelete() => !IsTransferring && _selectedItems.Count > 0;

    [RelayCommand(CanExecute = nameof(CanDelete))]
    async Task Delete()
    {
        if (_selectedItems.Count == 0 || IsTransferring) return;
        var targets = _selectedItems.ToList();
        var prompt = targets.Count == 1
            ? Loc.F("Delete “{0}” from {1}? This can’t be undone.", targets[0].Name, _row.Name)
            : Loc.F("Delete {0} items from {1}? This can’t be undone.", targets.Count, _row.Name);

        if (ConfirmAsync != null && !await ConfirmAsync(Loc.T("Delete from device"), prompt))
            return;

        if (_s.Demo)
        {
            EnsureDemoFs();
            var list = GetOrCreateDemoDir(CurrentPath);
            foreach (var item in targets)
            {
                list.RemoveAll(e => string.Equals(e.Path, item.Path, StringComparison.Ordinal));
                if (item.IsDir) _demoFs!.Remove(DeviceFileOps.NormalizeRemotePath(item.Path));
                item.Thumbnail?.Dispose();
                _allItems.Remove(item);
            }
            ApplyFilterAndSort();
            Say(Loc.T("Demo mode: nothing was deleted."), StatusKind.Ok);
            return;
        }

        var serial = await _s.Directory!.ConnectAsync(_row);
        if (serial == null || _s.Helpers == null) return;
        var helper = await _s.Helpers.GetOrStartAsync(serial, _row.Type == "Watch");
        if (helper == null) return;

        var deleted = 0;
        if (targets.Count > 1)
            StartTransfer(Loc.T("Deleting items…"), "", indeterminate: false);
        var ct = _transferCts?.Token ?? CancellationToken.None;

        try
        {
            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = targets[i];
                if (targets.Count > 1)
                    PostProgress(new TransferProgress(item.Name, i, targets.Count, 0, 0, 0, false));
                if (await helper.DeleteFileAsync(item.Path, ct))
                {
                    deleted++;
                    item.Thumbnail?.Dispose();
                    _allItems.Remove(item);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (targets.Count > 1) FinishTransfer();
        }

        ApplyFilterAndSort();
        if (deleted == targets.Count)
        {
            Say(targets.Count == 1
                ? Loc.F("Deleted {0}.", targets[0].Name)
                : Loc.Count(deleted, "Deleted {0} item.", "Deleted {0} items."), StatusKind.Ok);
        }
        else
        {
            Say(Loc.F("Deleted {0} of {1}.", deleted, targets.Count), StatusKind.Warn);
        }
        _ = RefreshStorageUsageAsync(helper);
    }

    [RelayCommand]
    async Task CopyPath()
    {
        if (CopyTextToClipboardAsync == null) return;
        var text = _selectedItems.Count > 0
            ? string.Join(Environment.NewLine, _selectedItems.Select(i => i.Path))
            : CurrentPath;
        await CopyTextToClipboardAsync(text);
        Say(Loc.T("Path copied to clipboard."), StatusKind.Ok);
    }

    public void SetDropHighlight(DeviceFileItem? folderTarget, bool active)
    {
        IsDragOver = active;
        if (active)
        {
            DragOverPrompt = folderTarget != null
                ? Loc.F("Drop to upload into “{0}”", folderTarget.Name)
                : Loc.F("Drop files or folders to upload to {0}", Path.GetFileName(CurrentPath.TrimEnd('/')) is { Length: > 0 } leaf ? leaf : CurrentPath);
        }
        else
        {
            DragOverPrompt = "";
        }

        foreach (var item in FilteredItems)
            item.IsDropTarget = active && ReferenceEquals(item, folderTarget);
    }

    async Task RunDemoTransferAsync(string title, IReadOnlyList<string> itemNames, long totalBytes)
    {
        StartTransfer(title, "", indeterminate: false);
        try
        {
            await RunDemoTransferBodyAsync(title, itemNames, totalBytes, _transferCts!.Token);
        }
        catch (OperationCanceledException)
        {
            Say(Loc.T("Transfer cancelled."), StatusKind.Warn);
        }
        finally
        {
            FinishTransfer();
        }
    }

    async Task RunDemoTransferBodyAsync(string title, IReadOnlyList<string> itemNames, long totalBytes, CancellationToken ct)
    {
        TransferTitle = title;
        TransferIndeterminate = false;
        var count = Math.Max(1, itemNames.Count);
        const int steps = 8;
        for (var s = 1; s <= steps; s++)
        {
            ct.ThrowIfCancellationRequested();
            var idx = Math.Min(count - 1, (s - 1) * count / steps);
            var sent = totalBytes * s / steps;
            var name = itemNames.Count > 0 ? itemNames[idx] : "item";
            PostProgress(new TransferProgress(name, idx, count, sent, totalBytes, totalBytes * 2.5, false));
            await Task.Delay(35, ct);
        }
    }

    void EnsureDemoFs()
    {
        if (_demoFs != null) return;
        var now = DateTime.Now;
        _demoFs = new Dictionary<string, List<DeviceFileEntry>>(StringComparer.Ordinal)
        {
            ["/sdcard"] =
            [
                new("DCIM", "/sdcard/DCIM", true, 0, now.AddHours(-2), "dir"),
                new("Documents", "/sdcard/Documents", true, 0, now.AddDays(-1), "dir"),
                new("Download", "/sdcard/Download", true, 0, now.AddHours(-5), "dir"),
                new("Movies", "/sdcard/Movies", true, 0, now.AddDays(-6), "dir"),
                new("Music", "/sdcard/Music", true, 0, now.AddDays(-12), "dir"),
                new("Pictures", "/sdcard/Pictures", true, 0, now.AddHours(-1), "dir"),
                new("backup-notes.txt", "/sdcard/backup-notes.txt", false, 14_200, now.AddDays(-3), "doc"),
                new(".nomedia", "/sdcard/.nomedia", false, 0, now.AddDays(-30), "file"),
            ],
            ["/sdcard/DCIM"] =
            [
                new("Camera", "/sdcard/DCIM/Camera", true, 0, now.AddMinutes(-8), "dir"),
                new("Restored", "/sdcard/DCIM/Restored", true, 0, now.AddDays(-4), "dir"),
            ],
            ["/sdcard/DCIM/Camera"] =
            [
                new("Vacation 2026", "/sdcard/DCIM/Camera/Vacation 2026", true, 0, now.AddDays(-1), "dir"),
                new("RAW DNG", "/sdcard/DCIM/Camera/RAW DNG", true, 0, now.AddDays(-5), "dir"),
                new("IMG_20261201_142011.jpg", "/sdcard/DCIM/Camera/IMG_20261201_142011.jpg", false, 4_280_000, now.AddMinutes(-8), "image"),
                new("IMG_20261201_140502.jpg", "/sdcard/DCIM/Camera/IMG_20261201_140502.jpg", false, 3_640_000, now.AddMinutes(-24), "image"),
                new("PXL_20261130_184519.jpg", "/sdcard/DCIM/Camera/PXL_20261130_184519.jpg", false, 5_120_000, now.AddHours(-19), "image"),
                new("VID_20261129_193012.mp4", "/sdcard/DCIM/Camera/VID_20261129_193012.mp4", false, 48_800_000, now.AddDays(-2), "video"),
                new("PXL_20261128_112004.NIGHT.jpg", "/sdcard/DCIM/Camera/PXL_20261128_112004.NIGHT.jpg", false, 6_450_000, now.AddDays(-3), "image"),
                new("receipt_scan.pdf", "/sdcard/DCIM/Camera/receipt_scan.pdf", false, 245_000, now.AddDays(-4), "doc"),
            ],
            ["/sdcard/DCIM/Camera/Vacation 2026"] =
            [
                new("sunset_coast.jpg", "/sdcard/DCIM/Camera/Vacation 2026/sunset_coast.jpg", false, 4_910_000, now.AddDays(-1), "image"),
                new("harbor_clip.mp4", "/sdcard/DCIM/Camera/Vacation 2026/harbor_clip.mp4", false, 31_200_000, now.AddDays(-1), "video"),
            ],
            ["/sdcard/DCIM/Camera/RAW DNG"] = [],
            ["/sdcard/Pictures"] =
            [
                new("Screenshots", "/sdcard/Pictures/Screenshots", true, 0, now.AddMinutes(-35), "dir"),
            ],
            ["/sdcard/Pictures/Screenshots"] =
            [
                new("Screenshot_20261201-132500.png", "/sdcard/Pictures/Screenshots/Screenshot_20261201-132500.png", false, 912_000, now.AddMinutes(-35), "image"),
                new("Screenshot_20261130-211410.png", "/sdcard/Pictures/Screenshots/Screenshot_20261130-211410.png", false, 1_140_000, now.AddHours(-17), "image"),
            ],
            ["/sdcard/Download"] =
            [
                new("Builds", "/sdcard/Download/Builds", true, 0, now.AddHours(-5), "dir"),
                new("boarding-pass.pdf", "/sdcard/Download/boarding-pass.pdf", false, 420_000, now.AddHours(-3), "doc"),
                new("paneless-helper-test.apk", "/sdcard/Download/paneless-helper-test.apk", false, 18_400_000, now.AddDays(-1), "apk"),
                new("archive-2026.zip", "/sdcard/Download/archive-2026.zip", false, 12_600_000, now.AddDays(-3), "doc"),
            ],
            ["/sdcard/Download/Builds"] = [],
            ["/sdcard/Documents"] =
            [
                new("expenses-2026.csv", "/sdcard/Documents/expenses-2026.csv", false, 64_500, now.AddDays(-2), "doc"),
            ],
            ["/sdcard/Music"] =
            [
                new("ambient-loop.flac", "/sdcard/Music/ambient-loop.flac", false, 28_400_000, now.AddDays(-9), "audio"),
            ],
            ["/sdcard/Movies"] = [],
        };
    }

    List<DeviceFileEntry> GetOrCreateDemoDir(string path)
    {
        var norm = DeviceFileOps.NormalizeRemotePath(path);
        if (!_demoFs!.TryGetValue(norm, out var list))
        {
            list = [];
            _demoFs[norm] = list;
        }
        return list;
    }

    void RenameDemoSubtree(string oldPrefix, string newPrefix)
    {
        var oldNorm = DeviceFileOps.NormalizeRemotePath(oldPrefix);
        var newNorm = DeviceFileOps.NormalizeRemotePath(newPrefix);
        var matching = _demoFs!.Keys.Where(k => DeviceFileOps.IsSameOrDescendantPath(oldNorm, k)).ToList();
        foreach (var key in matching)
        {
            var entries = _demoFs[key];
            _demoFs.Remove(key);
            var suffix = key.Length > oldNorm.Length ? key[oldNorm.Length..] : "";
            var updatedKey = newNorm + suffix;
            _demoFs[updatedKey] = entries.Select(e =>
            {
                var esuf = e.Path.Length > oldNorm.Length ? e.Path[oldNorm.Length..] : "";
                return e with { Path = newNorm + esuf };
            }).ToList();
        }
    }

    void CopyDemoSubtree(string oldPrefix, string newPrefix)
    {
        var oldNorm = DeviceFileOps.NormalizeRemotePath(oldPrefix);
        var newNorm = DeviceFileOps.NormalizeRemotePath(newPrefix);
        var matching = _demoFs!.Keys.Where(k => DeviceFileOps.IsSameOrDescendantPath(oldNorm, k)).ToList();
        foreach (var key in matching)
        {
            var suffix = key.Length > oldNorm.Length ? key[oldNorm.Length..] : "";
            var updatedKey = newNorm + suffix;
            _demoFs[updatedKey] = _demoFs[key].Select(e =>
            {
                var esuf = e.Path.Length > oldNorm.Length ? e.Path[oldNorm.Length..] : "";
                return e with { Path = newNorm + esuf, Modified = DateTime.Now };
            }).ToList();
        }
    }

    void AddUploadPlanToDemoFs(LocalUploadPlan plan, string destDir)
    {
        EnsureDemoFs();
        foreach (var dir in plan.RemoteDirectories)
        {
            var parent = DeviceFileOps.ParentRemotePath(dir);
            var name = Path.GetFileName(dir);
            var parentList = GetOrCreateDemoDir(parent);
            if (!parentList.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
                parentList.Add(new DeviceFileEntry(name, dir, true, 0, DateTime.Now, "dir"));
            GetOrCreateDemoDir(dir);
        }
        foreach (var file in plan.Files)
        {
            var parent = DeviceFileOps.ParentRemotePath(file.RemotePath);
            var name = Path.GetFileName(file.RemotePath);
            var parentList = GetOrCreateDemoDir(parent);
            parentList.RemoveAll(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            parentList.Add(new DeviceFileEntry(name, file.RemotePath, false, file.SizeBytes, DateTime.Now, "file"));
        }
    }

    public void Dispose()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        foreach (var item in _allItems) item.Thumbnail?.Dispose();
    }
}
