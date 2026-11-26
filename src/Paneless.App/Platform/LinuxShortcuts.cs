using System.Text;
using Paneless.Core;

namespace Paneless.App.Platform;

/// <summary>Creates Freedesktop `.desktop` launchers on Linux for Remote apps and caches the Paneless icon.</summary>
internal static class LinuxShortcuts
{
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ApplicationsFolder
    {
        get
        {
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(dataHome))
                dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(dataHome, "applications");
        }
    }

    public static string DesktopFolder
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            try
            {
                var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                var configDir = string.IsNullOrEmpty(xdgConfig) ? Path.Combine(home, ".config") : xdgConfig;
                var userDirs = Path.Combine(configDir, "user-dirs.dirs");
                if (File.Exists(userDirs))
                {
                    foreach (var line in File.ReadLines(userDirs))
                    {
                        var t = line.Trim();
                        if (!t.StartsWith("XDG_DESKTOP_DIR=", StringComparison.Ordinal)) continue;
                        var val = t["XDG_DESKTOP_DIR=".Length..].Trim().Trim('"');
                        if (val.StartsWith("$HOME/", StringComparison.Ordinal))
                            val = Path.Combine(home, val["$HOME/".Length..]);
                        else if (val == "$HOME")
                            val = home;
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
            }
            catch { }
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            return !string.IsNullOrEmpty(desktop) ? desktop : Path.Combine(home, "Desktop");
        }
    }

    /// <summary>Extracts Paneless.png into the config directory so autostart `.desktop` entries have an icon.</summary>
    public static string? EnsureAppIcon()
    {
        try
        {
            AppPaths.EnsureDataDir();
            var path = Path.Combine(AppPaths.DataDir, "paneless.png");
            if (!File.Exists(path))
            {
                using var src = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Paneless/Assets/Paneless.png"));
                using var dst = File.Create(path);
                src.CopyTo(dst);
            }
            return path;
        }
        catch { return null; }
    }

    public static void CreateShortcut(string file, string exe, string[] args, string iconPng, string name, string description, string wmClass)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var exec = DesktopEntry.FormatExec(exe, args);
        var content = DesktopEntry.Build(name, description, exec, iconPng, wmClass, "Utility;");
        File.WriteAllText(file, content, Utf8NoBom);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
