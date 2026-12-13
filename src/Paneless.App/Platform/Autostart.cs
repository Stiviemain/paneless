using System.Text;
using Paneless.Core;

namespace Paneless.App.Platform;

/// <summary>"Start with Windows / Linux": on Windows a value under HKCU\...\Run; on Linux a `.desktop` file under
/// `~/.config/autostart/paneless.desktop`. Only changed when you tick or untick it in Settings.</summary>
public static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Paneless";

    public static bool IsSupported => OperatingSystem.IsLinux() || (OperatingSystem.IsWindows() && !AppPaths.IsWindowsPackaged);

    public static void OpenWindowsStartupSettings()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
        }
        catch { }
    }

    static string LinuxDesktopFile
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var config = !string.IsNullOrEmpty(xdg)
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(config, "autostart", "paneless.desktop");
        }
    }

    public static bool IsEnabled
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                if (AppPaths.IsWindowsPackaged) return false;
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
                    return key?.GetValue(ValueName) is string;
                }
                catch { return false; }
            }
            if (OperatingSystem.IsLinux())
                return File.Exists(LinuxDesktopFile);
            return false;
        }
    }

    public static bool Set(bool on)
    {
        if (OperatingSystem.IsWindows())
        {
            if (AppPaths.IsWindowsPackaged) return false;
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
                if (on)
                    key.SetValue(ValueName, $"\"{AppPaths.ExecutablePath}\" --tray");
                else
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }
            catch { return false; }
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var file = LinuxDesktopFile;
                if (on)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var content = DesktopEntry.Build(
                        "Paneless",
                        "Screen mirroring and device management for Android",
                        DesktopEntry.FormatExec(AppPaths.ExecutablePath, "--tray"),
                        iconPath: LinuxShortcuts.EnsureAppIcon(),
                        categories: "Utility;",
                        autostart: true);
                    File.WriteAllText(file, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
                else if (File.Exists(file))
                {
                    File.Delete(file);
                }
                return true;
            }
            catch { return false; }
        }
        return false;
    }
}
