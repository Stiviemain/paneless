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


    public void Dispose()
    {
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _transferCts?.Cancel();
        _transferCts?.Dispose();
        foreach (var item in _allItems) item.Thumbnail?.Dispose();
    }
}
