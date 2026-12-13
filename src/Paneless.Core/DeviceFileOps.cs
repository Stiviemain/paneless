using System.Globalization;

namespace Paneless.Core;

public sealed record LocalUploadFile(string LocalPath, string RemotePath, long SizeBytes);

public sealed record LocalUploadPlan(
    IReadOnlyList<string> RemoteDirectories,
    IReadOnlyList<LocalUploadFile> Files,
    long TotalBytes,
    int RootFolderCount,
    int RootFileCount);

public sealed record RemoteDownloadFile(string RemotePath, string LocalPath, string Name, long SizeBytes);

public sealed record RemoteDownloadPlan(
    IReadOnlyList<string> LocalDirectories,
    IReadOnlyList<RemoteDownloadFile> Files,
    long TotalBytes);

public sealed record RemoteBreadcrumb(string Label, string Path, bool IsLast);

public sealed record DeviceStorageUsage(long TotalBytes, long UsedBytes, long FreeBytes)
{
    public double UsedPercent => TotalBytes > 0 ? Math.Clamp(UsedBytes * 100.0 / TotalBytes, 0, 100) : 0;
}

public sealed record TransferProgress(
    string CurrentItemName,
    int CompletedItems,
    int TotalItems,
    long TransferredBytes,
    long TotalBytes,
    double BytesPerSecond,
    bool IsIndeterminate)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp(TransferredBytes * 100.0 / TotalBytes, 0, 100)
        : (TotalItems > 0 ? Math.Clamp(CompletedItems * 100.0 / TotalItems, 0, 100) : 0);
}

/// <summary>Pure file-manager path, transfer-planning, validation, and formatting helpers for Android storage.</summary>
public static class DeviceFileOps
{
    static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Normalizes a POSIX remote path (forward slashes, collapses '.' and '..', leading slash, no trailing slash except "/").</summary>
    public static string NormalizeRemotePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/sdcard";
        var s = path.Trim().Replace('\\', '/');
        var stack = new List<string>();
        foreach (var part in s.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack);
    }

    /// <summary>Resolves a single untrusted remote file/folder name strictly inside <paramref name="rootDir"/>,
    /// rejecting traversal segments, path separators, rooted paths, control chars, and Windows reserved device names.</summary>
    public static bool TryResolveSafeLocalPath(string rootDir, string? segment, out string resolvedPath)
    {
        resolvedPath = "";
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(segment)) return false;

        var clean = segment.Trim();
        if (clean is "." or "..") return false;
        if (clean.IndexOfAny(['/', '\\', ':', '\0']) >= 0) return false;
        if (Path.IsPathRooted(clean)) return false;
        if (clean.EndsWith('.') || clean.EndsWith(' ')) return false;

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in clean)
        {
            if (c < 0x20 || Array.IndexOf(invalid, c) >= 0) return false;
        }

        var dot = clean.IndexOf('.');
        var stem = dot >= 0 ? clean[..dot] : clean;
        if (ReservedWindowsNames.Contains(stem)) return false;

        try
        {
            var rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(rootFull, clean));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!candidate.StartsWith(rootFull, cmp) || candidate.Length <= rootFull.Length)
                return false;
            resolvedPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Joins a remote directory path and a child name into a normalized remote path.</summary>
    public static string JoinRemotePath(string dir, string name)
    {
        var baseDir = NormalizeRemotePath(dir);
        var child = name.Trim().Replace('\\', '/').Trim('/');
        if (child.Length == 0) return baseDir;
        return baseDir == "/" ? "/" + child : baseDir + "/" + child;
    }

    /// <summary>Returns the parent directory of a remote path, clamped at "/".</summary>
    public static string ParentRemotePath(string path)
    {
        var norm = NormalizeRemotePath(path);
        if (norm == "/") return "/";
        var slash = norm.LastIndexOf('/');
        return slash <= 0 ? "/" : norm[..slash];
    }

    /// <summary>Validates a single file or folder name before creating or renaming on Android storage.</summary>
    public static (string? CleanName, string? Error) ValidateEntryName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return (null, Text.T("Name cannot be empty."));
        var name = rawName.Trim();
        if (name is "." or "..")
            return (null, Text.T("Name cannot be '.' or '..'."));
        if (name.Contains('/') || name.Contains('\\'))
            return (null, Text.T("Name cannot contain slashes."));
        foreach (var c in name)
        {
            if (c < 0x20)
                return (null, Text.T("Name contains invalid characters."));
        }
        return (name, null);
    }

    /// <summary>Returns true when <paramref name="candidate"/> equals <paramref name="ancestor"/> or lives inside it.</summary>
    public static bool IsSameOrDescendantPath(string ancestor, string candidate)
    {
        var a = NormalizeRemotePath(ancestor);
        var c = NormalizeRemotePath(candidate);
        if (string.Equals(a, c, StringComparison.Ordinal)) return true;
        var prefix = a == "/" ? "/" : a + "/";
        return c.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>Quotes a string for POSIX <c>sh</c> on the device using single-quote escaping.</summary>
    public static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Splits a remote path into clickable breadcrumbs, collapsing <c>/sdcard</c> or <c>/storage/emulated/0</c> as storage root.</summary>
    public static IReadOnlyList<RemoteBreadcrumb> BuildBreadcrumbs(string remotePath, string storageRootLabel = "Internal storage")
    {
        var norm = NormalizeRemotePath(remotePath);
        var crumbs = new List<RemoteBreadcrumb>();

        string? prefix = null;
        if (norm == "/sdcard" || norm.StartsWith("/sdcard/", StringComparison.Ordinal))
            prefix = "/sdcard";
        else if (norm == "/storage/emulated/0" || norm.StartsWith("/storage/emulated/0/", StringComparison.Ordinal))
            prefix = "/storage/emulated/0";

        if (prefix != null)
        {
            var rest = norm.Length > prefix.Length ? norm[(prefix.Length + 1)..] : "";
            var parts = rest.Length == 0 ? Array.Empty<string>() : rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            crumbs.Add(new RemoteBreadcrumb(storageRootLabel, prefix, parts.Length == 0));
            var acc = prefix;
            for (var i = 0; i < parts.Length; i++)
            {
                acc += "/" + parts[i];
                crumbs.Add(new RemoteBreadcrumb(parts[i], acc, i == parts.Length - 1));
            }
            return crumbs;
        }

        if (norm == "/")
        {
            crumbs.Add(new RemoteBreadcrumb("/", "/", true));
            return crumbs;
        }

        var segments = norm[1..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        crumbs.Add(new RemoteBreadcrumb("/", "/", false));
        var cur = "";
        for (var i = 0; i < segments.Length; i++)
        {
            cur += "/" + segments[i];
            crumbs.Add(new RemoteBreadcrumb(segments[i], cur, i == segments.Length - 1));
        }
        return crumbs;
    }

    /// <summary>Scans selected local files and folders into a top-down upload plan preserving subdirectories and empty folders.</summary>
    public static LocalUploadPlan BuildUploadPlan(IEnumerable<string> localPaths, string targetRemoteDir)
    {
        var remoteBase = NormalizeRemotePath(targetRemoteDir);
        var pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hashCmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var rawFull = new List<string>();
        var seen = new HashSet<string>(hashCmp);
        foreach (var raw in localPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw.Trim()); }
            catch { continue; }
            if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!File.Exists(full) && !Directory.Exists(full)) continue;
            if (seen.Add(full)) rawFull.Add(full);
        }

        // Skip entries already nested beneath another selected folder in the same batch.
        rawFull.Sort((a, b) => a.Length.CompareTo(b.Length));
        var selectedDirs = new List<string>();
        var roots = new List<string>();
        foreach (var p in rawFull)
        {
            var isCovered = false;
            foreach (var d in selectedDirs)
            {
                var dPrefix = d.EndsWith(Path.DirectorySeparatorChar) ? d : d + Path.DirectorySeparatorChar;
                if (p.StartsWith(dPrefix, pathCmp)) { isCovered = true; break; }
            }
            if (isCovered) continue;
            roots.Add(p);
            if (Directory.Exists(p)) selectedDirs.Add(p);
        }

        var remoteDirs = new List<string>();
        var remoteDirSet = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<LocalUploadFile>();
        long totalBytes = 0;
        var rootFolders = 0;
        var rootFiles = 0;

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false,
        };

        void AddRemoteDir(string rDir)
        {
            if (remoteDirSet.Add(rDir)) remoteDirs.Add(rDir);
        }

        void WalkDir(string localDir, string remoteDir)
        {
            AddRemoteDir(remoteDir);
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(localDir, "*", enumOpts); }
            catch { subDirs = []; }
            foreach (var sub in subDirs.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name)) continue;
                WalkDir(sub, JoinRemotePath(remoteDir, name));
            }

            IEnumerable<string> dirFiles;
            try { dirFiles = Directory.EnumerateFiles(localDir, "*", enumOpts); }
            catch { dirFiles = []; }
            foreach (var f in dirFiles.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(f);
                if (string.IsNullOrEmpty(name)) continue;
                try
                {
                    var fi = new FileInfo(f);
                    if (!fi.Exists) continue;
                    files.Add(new LocalUploadFile(f, JoinRemotePath(remoteDir, name), fi.Length));
                    totalBytes += fi.Length;
                }
                catch { }
            }
        }

        foreach (var root in roots)
        {
            if (Directory.Exists(root))
            {
                rootFolders++;
                var folderName = Path.GetFileName(root);
                if (string.IsNullOrEmpty(folderName)) folderName = "folder";
                WalkDir(root, JoinRemotePath(remoteBase, folderName));
            }
            else if (File.Exists(root))
            {
                try
                {
                    var fi = new FileInfo(root);
                    if (!fi.Exists) continue;
                    rootFiles++;
                    files.Add(new LocalUploadFile(root, JoinRemotePath(remoteBase, fi.Name), fi.Length));
                    totalBytes += fi.Length;
                }
                catch { }
            }
        }

        return new LocalUploadPlan(remoteDirs, files, totalBytes, rootFolders, rootFiles);
    }

    /// <summary>Parses <c>df -k &lt;path&gt;</c> output (including wrapped 2-line filesystem entries) into storage usage metrics.</summary>
    public static DeviceStorageUsage? ParseStorageUsage(string? dfOutput)
    {
        if (string.IsNullOrWhiteSpace(dfOutput)) return null;
        var lines = dfOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count < 2) return null;

        // Collect all tokens from non-header lines and match [1K-blocks] [Used] [Available] [<N%>].
        for (var i = 1; i < lines.Count; i++)
        {
            var tokens = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (var j = 0; j + 2 < tokens.Length; j++)
            {
                if (long.TryParse(tokens[j], NumberStyles.Integer, CultureInfo.InvariantCulture, out var blocks)
                    && long.TryParse(tokens[j + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used)
                    && long.TryParse(tokens[j + 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var avail)
                    && blocks > 0 && used >= 0 && avail >= 0)
                {
                    // Prefer the row whose next token ends with "%" when present.
                    if (j + 3 < tokens.Length && !tokens[j + 3].EndsWith('%'))
                        continue;
                    return new DeviceStorageUsage(blocks * 1024L, used * 1024L, avail * 1024L);
                }
            }
        }
        return null;
    }

    /// <summary>Formats byte counts cleanly for desktop file listings and transfer progress bars.</summary>
    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024 * 1024):0.##} TB",
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        >= 1024L => $"{bytes / 1024.0:0.#} KB",
        _ => $"{Math.Max(0, bytes)} B",
    };

    /// <summary>Formats transfer throughput cleanly (e.g. "14.8 MB/s").</summary>
    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
            return "";
        return FormatBytes((long)bytesPerSecond) + "/s";
    }
}
