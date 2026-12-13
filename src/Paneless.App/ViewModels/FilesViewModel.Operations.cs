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

}
