using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Paneless.App.Localization;
using Paneless.App.ViewModels;

namespace Paneless.App.Views;

public partial class FilesWindow : Window
{
    bool _syncingSelection;

    public FilesWindow()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();

        DetailsList.SelectionChanged += (_, _) => SyncSelectionFromList(DetailsList);
        GridList.SelectionChanged += (_, _) => SyncSelectionFromList(GridList);

        DetailsList.DoubleTapped += (_, e) => HandleListDoubleTap(e);
        GridList.DoubleTapped += (_, e) => HandleListDoubleTap(e);

        DetailsList.AddHandler(PointerPressedEvent, (_, e) => HandleListRightClick(DetailsList, e), RoutingStrategies.Tunnel);
        GridList.AddHandler(PointerPressedEvent, (_, e) => HandleListRightClick(GridList, e), RoutingStrategies.Tunnel);

        AddressBarBorder.PointerPressed += (_, e) =>
        {
            if (DataContext is FilesViewModel vm && !vm.IsEditingPath && e.Source is Visual v && v.FindAncestorOfType<Button>() == null)
                vm.BeginEditPathCommand.Execute(null);
        };

        PathInput.KeyDown += (_, e) =>
        {
            if (DataContext is not FilesViewModel vm) return;
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = vm.CommitEditPathCommand.ExecuteAsync(null);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                vm.CancelEditPathCommand.Execute(null);
            }
        };
        PathInput.LostFocus += (_, _) =>
        {
            if (DataContext is FilesViewModel vm && vm.IsEditingPath)
                vm.CancelEditPathCommand.Execute(null);
        };

        FileDropArea.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var hasFiles = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
            FileDropArea.Classes.Set("dragover", hasFiles);
            if (DataContext is FilesViewModel vm)
            {
                var folderTarget = hasFiles ? FindDropFolderTarget(e) : null;
                vm.SetDropHighlight(folderTarget, hasFiles);
            }
        });
        FileDropArea.AddHandler(DragDrop.DragLeaveEvent, (_, _) =>
        {
            FileDropArea.Classes.Set("dragover", false);
            if (DataContext is FilesViewModel vm)
                vm.SetDropHighlight(null, false);
        });
        FileDropArea.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            FileDropArea.Classes.Set("dragover", false);
            var folderTarget = FindDropFolderTarget(e);
            if (DataContext is not FilesViewModel vm) return;
            vm.SetDropHighlight(null, false);
            var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
            if (paths.Count > 0)
                await vm.UploadPathsAsync(paths, folderTarget?.Path);
        });

        AddHandler(KeyDownEvent, HandleWindowKeyDown, RoutingStrategies.Tunnel);

        Closed += (_, _) =>
        {
            if (DataContext is FilesViewModel vm) vm.Dispose();
        };
    }

    public void AttachDialogs(FilesViewModel vm)
    {
        vm.PickSavePathAsync = async suggestedName =>
        {
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.T("Save file from device"),
                SuggestedFileName = suggestedName,
            });
            return f?.TryGetLocalPath();
        };
        vm.PickUploadFilesAsync = async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("Upload files to device"),
                AllowMultiple = true,
            });
            return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        };
        vm.PickUploadFoldersAsync = async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc.T("Upload folders to device"),
                AllowMultiple = true,
            });
            return folders.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        };
        vm.PickDownloadFolderAsync = async _ =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc.T("Choose destination folder on PC"),
                AllowMultiple = false,
            });
            return folders.FirstOrDefault()?.TryGetLocalPath();
        };
        vm.PromptAsync = (t, m, init) => PromptWindow.AskAsync(this, t, m, init);
        vm.ConfirmAsync = (t, m) => ConfirmWindow.AskAsync(this, t, m, null, Loc.T("Delete"));
        vm.CopyTextToClipboardAsync = async text =>
        {
            if (Clipboard is { } cb)
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, text);
        };

        vm.RequestSelectItems += items => Dispatcher.UIThread.Post(() => ApplySelectionToActiveList(items));
        vm.PropertyChanged += OnVmPropertyChanged;
    }

    void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not FilesViewModel vm) return;
        if (e.PropertyName == nameof(FilesViewModel.IsEditingPath) && vm.IsEditingPath)
        {
            Dispatcher.UIThread.Post(() =>
            {
                PathInput.Focus();
                PathInput.SelectAll();
            });
        }
        else if (e.PropertyName == nameof(FilesViewModel.IsGridView))
        {
            Dispatcher.UIThread.Post(() => ApplySelectionToActiveList(GetSelectedFromVm(vm)));
        }
    }

    static List<DeviceFileItem> GetSelectedFromVm(FilesViewModel vm) =>
        vm.FilteredItems.Where(i => vm.SelectedItemsContains(i)).ToList();

    ListBox ActiveList => DataContext is FilesViewModel { IsGridView: true } ? GridList : DetailsList;

    void SyncSelectionFromList(ListBox source)
    {
        if (_syncingSelection || DataContext is not FilesViewModel vm) return;
        if (!ReferenceEquals(source, ActiveList)) return;

        var selected = source.SelectedItems?.OfType<DeviceFileItem>().ToList() ?? [];
        _syncingSelection = true;
        try
        {
            vm.SetSelection(selected);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    void ApplySelectionToActiveList(IReadOnlyList<DeviceFileItem> items)
    {
        var list = ActiveList;
        if (list.SelectedItems == null) return;
        _syncingSelection = true;
        try
        {
            list.SelectedItems.Clear();
            foreach (var item in items) list.SelectedItems.Add(item);
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    void HandleListDoubleTap(TappedEventArgs e)
    {
        if (DataContext is not FilesViewModel vm) return;
        var lbi = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (lbi?.DataContext is DeviceFileItem item)
            _ = vm.ActivateItemAsync(item);
    }

    void HandleListRightClick(ListBox list, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(list).Properties.IsRightButtonPressed) return;
        var lbi = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (lbi?.DataContext is DeviceFileItem item)
        {
            if (list.SelectedItems != null && !list.SelectedItems.Contains(item))
            {
                list.SelectedItems.Clear();
                list.SelectedItems.Add(item);
            }
        }
        else
        {
            list.SelectedItems?.Clear();
        }
    }

    DeviceFileItem? FindDropFolderTarget(DragEventArgs e)
    {
        var list = ActiveList;
        var hit = list.InputHitTest(e.GetPosition(list)) as Visual;
        var lbi = hit?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        return lbi?.DataContext is DeviceFileItem { IsDir: true } dir ? dir : null;
    }

    void HandleWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not FilesViewModel vm) return;

        // Global navigation shortcuts that work even when search/path inputs don't need them.
        if (e.KeyModifiers == KeyModifiers.Alt)
        {
            if (e.Key == Key.Left && vm.CanGoBack) { e.Handled = true; _ = vm.GoBackCommand.ExecuteAsync(null); return; }
            if (e.Key == Key.Right && vm.CanGoForward) { e.Handled = true; _ = vm.GoForwardCommand.ExecuteAsync(null); return; }
            if (e.Key == Key.Up && vm.CanGoUp) { e.Handled = true; _ = vm.GoUpCommand.ExecuteAsync(null); return; }
            if (e.Key == Key.D) { e.Handled = true; vm.BeginEditPathCommand.Execute(null); return; }
        }

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.L) { e.Handled = true; vm.BeginEditPathCommand.Execute(null); return; }
            if (e.Key == Key.F) { e.Handled = true; SearchBox.Focus(); SearchBox.SelectAll(); return; }
            if (e.Key == Key.R) { e.Handled = true; _ = vm.RefreshCommand.ExecuteAsync(null); return; }
        }

        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.N)
        {
            e.Handled = true;
            _ = vm.NewFolderCommand.ExecuteAsync(null);
            return;
        }

        if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            _ = vm.RefreshCommand.ExecuteAsync(null);
            return;
        }

        // Let TextBox inputs handle editing keys (Backspace, Ctrl+A/C/X/V, Delete, Enter).
        if (FocusManager?.GetFocusedElement() is TextBox focused)
        {
            if (e.Key == Key.Escape && ReferenceEquals(focused, SearchBox))
            {
                e.Handled = true;
                if (vm.HasSearchText) vm.ClearSearchCommand.Execute(null);
                ActiveList.Focus();
            }
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.A) { e.Handled = true; ApplySelectionToActiveList(vm.FilteredItems.ToList()); return; }
            if (e.Key == Key.X && vm.CutCommand.CanExecute(null)) { e.Handled = true; vm.CutCommand.Execute(null); return; }
            if (e.Key == Key.C && vm.CopyCommand.CanExecute(null)) { e.Handled = true; vm.CopyCommand.Execute(null); return; }
            if (e.Key == Key.V && vm.PasteCommand.CanExecute(null)) { e.Handled = true; _ = vm.PasteCommand.ExecuteAsync(null); return; }
        }

        if (e.KeyModifiers != KeyModifiers.None) return;

        switch (e.Key)
        {
            case Key.Enter when vm.Selected is { } item:
                e.Handled = true;
                _ = vm.ActivateItemAsync(item);
                break;
            case Key.Back when vm.CanGoUp:
                e.Handled = true;
                _ = vm.GoUpCommand.ExecuteAsync(null);
                break;
            case Key.F2 when vm.RenameCommand.CanExecute(null):
                e.Handled = true;
                _ = vm.RenameCommand.ExecuteAsync(null);
                break;
            case Key.Delete when vm.DeleteCommand.CanExecute(null):
                e.Handled = true;
                _ = vm.DeleteCommand.ExecuteAsync(null);
                break;
            case Key.Escape:
                e.Handled = true;
                if (vm.HasSelection) ApplySelectionToActiveList([]);
                else if (vm.HasSearchText) vm.ClearSearchCommand.Execute(null);
                else if (vm.HasClipboard) vm.ClearClipboardCommand.Execute(null);
                break;
        }
    }
}
