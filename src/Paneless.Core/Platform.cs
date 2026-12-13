using System.Runtime.InteropServices;

namespace Paneless.Core;

/// <summary>Where Paneless keeps its data, and where it finds adb and scrcpy, on each OS.</summary>
public static class AppPaths
{
    public static bool IsWindowsPackaged { get; } = DetectWindowsPackaged();

    static bool DetectWindowsPackaged()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            uint length = 0;
            var rc = GetCurrentPackageFullName(ref length, nint.Zero);
            return rc == 0 || rc == 122;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);

    public static string DataDir
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paneless");
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Application Support", "Paneless");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "paneless");
        }
    }

    public static string LogDir
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Path.GetTempPath(), "paneless");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Logs", "Paneless");
            var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            return Path.Combine(string.IsNullOrEmpty(state) ? Path.Combine(home, ".local", "state") : state, "paneless", "logs");
        }
    }

    public static string CacheDir
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(DataDir, "cache");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Caches", "Paneless");
            var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            return Path.Combine(string.IsNullOrEmpty(cache) ? Path.Combine(home, ".cache") : cache, "paneless");
        }
    }

    /// <summary>The path to re-launch Paneless itself (on Linux inside an AppImage, Environment.ProcessPath points
    /// inside a temporary FUSE mount that vanishes on exit, so prefer $APPIMAGE when present; in a Windows Store
    /// MSIX package, prefer the stable AppExecutionAlias path).</summary>
    public static string ExecutablePath
    {
        get
        {
            if (OperatingSystem.IsLinux()
                && Environment.GetEnvironmentVariable("APPIMAGE") is { Length: > 0 } appImage
                && File.Exists(appImage))
                return appImage;
            var fallback = Environment.ProcessPath
                ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Paneless.exe" : "Paneless");
            return ResolveExecutablePath(
                IsWindowsPackaged,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                fallback);
        }
    }

    internal static string ResolveExecutablePath(
        bool isWindowsPackaged,
        string? localAppData,
        string fallback,
        Func<string, bool>? fileExists = null)
    {
        if (isWindowsPackaged && !string.IsNullOrEmpty(localAppData))
        {
            var alias = Path.Combine(localAppData, "Microsoft", "WindowsApps", "paneless.exe");
            if ((fileExists ?? File.Exists)(alias))
                return alias;
        }
        return fallback;
    }

    /// <summary>Creates a directory and restricts permissions to the current user (0700) on Unix.</summary>
    public static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch { }
        }
    }

    /// <summary>Creates the data folder.</summary>
    public static void EnsureDataDir() => EnsurePrivateDirectory(DataDir);
}

public sealed record ToolPaths(string Adb, string Scrcpy);

public static class ToolLocator
{
    static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    /// <summary>Finds scrcpy and the adb that belongs with it. Returns null if either is missing.</summary>
    public static ToolPaths? Find()
    {
        // A copy of scrcpy shipped with Paneless (the Windows installer bundles one) wins over anything else.
        var dirs = new List<string> { Path.Combine(AppContext.BaseDirectory, "scrcpy") };
        if (OperatingSystem.IsWindows())
        {
            var pkgs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(pkgs))
            {
                dirs.AddRange(Directory.EnumerateDirectories(pkgs, "Genymobile.scrcpy*")
                    .SelectMany(d => SafeFiles(d, "scrcpy.exe"))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Select(f => Path.GetDirectoryName(f)!));
            }
        }
        else
        {
            // GUI apps don't inherit the shell's PATH on macOS, so list the usual install places too.
            dirs.AddRange(new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/snap/bin" });
        }
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        string? scrcpy = null, adb = null;
        foreach (var d in dirs)
        {
            var s = Path.Combine(d, Exe("scrcpy"));
            if (scrcpy == null && File.Exists(s))
            {
                scrcpy = s;
                var bundled = Path.Combine(d, Exe("adb"));   // the Windows build of scrcpy ships its own adb
                if (File.Exists(bundled)) adb = bundled;
            }
        }
        if (adb == null)
            foreach (var d in dirs)
            {
                var a = Path.Combine(d, Exe("adb"));
                if (File.Exists(a)) { adb = a; break; }
            }
        return scrcpy != null && adb != null ? new ToolPaths(adb, scrcpy) : null;
    }

    static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static string InstallHint =>
        OperatingSystem.IsWindows() ? Text.T("Install it with:  winget install Genymobile.scrcpy") :
        OperatingSystem.IsMacOS() ? Text.T("Install it with:  brew install scrcpy android-platform-tools") :
        Text.T("Install it with your package manager, e.g.  sudo apt install scrcpy adb  (or snap install scrcpy)");
}
