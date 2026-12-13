using System.Diagnostics;

namespace Paneless.App;

/// <summary>Shows a file in the system's file manager.</summary>
public static class Reveal
{
    public static void File(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
            {
                if (full.Contains('"')) return;
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = false });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", ["-R", "--", full]);
            }
            else
            {
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Process.Start("xdg-open", [dir]);
            }
        }
        catch { /* the status line still says where it is */ }
    }

    public static void Folder(string dir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var full = Path.GetFullPath(dir);
            Directory.CreateDirectory(full);
            if (!Directory.Exists(full)) return;
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", ["--", full]);
            else Process.Start("xdg-open", [full]);
        }
        catch { }
    }
}
