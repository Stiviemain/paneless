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

public sealed partial class FilesViewModel
{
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

            string? target;
            if (PickSavePathAsync != null)
            {
                target = await PickSavePathAsync(item.Name);
            }
            else if (DeviceFileOps.TryResolveSafeLocalPath(ScriptRunner.OutputDir, item.Name, out var fallback))
            {
                target = fallback;
            }
            else
            {
                Say(Loc.F("Blocked unsafe file name from device: {0}", item.Name), StatusKind.Error);
                return;
            }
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

}
