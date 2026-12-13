using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Paneless.Core;

namespace Paneless.App.Platform;

/// <summary>Desktop notifications ("toast"), e.g. for alerts. Uses Shell_NotifyIcon on Windows and notify-send on Linux.</summary>
public static class Toast
{
    public static void Show(string title, string text)
    {
        if (OperatingSystem.IsWindows()) WinToast.Show(title, text);
        else if (OperatingSystem.IsLinux()) LinuxToast.Show(title, text);
    }
}

[SupportedOSPlatform("windows")]
static class WinToast
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public nint hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int ExtractIconEx(string file, int index, out nint large, out nint small, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);

    const int NIM_ADD = 0, NIM_DELETE = 2, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10, NIIF_USER = 4, NIIF_LARGE_ICON = 0x20;
    static readonly object Gate = new();
    static int _nextId = 100;

    public static void Show(string title, string text)
    {
        var t = new Thread(() =>
        {
            nint hwnd = 0, large = 0, small = 0;
            try
            {
                hwnd = CreateWindowEx(0, "STATIC", "Paneless notification", 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, 0, 0, 0);
                ExtractIconEx(AppPaths.ExecutablePath, 0, out large, out small, 1);
                int id;
                lock (Gate) id = _nextId++;
                var data = new NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = id,
                    uFlags = NIF_ICON | NIF_TIP | NIF_INFO, hIcon = small, szTip = "Paneless",
                    szInfoTitle = Trim(title, 63), szInfo = Trim(text, 255), dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON,
                    hBalloonIcon = large,
                };
                Shell_NotifyIcon(NIM_ADD, ref data);
                Thread.Sleep(9000);
                Shell_NotifyIcon(NIM_DELETE, ref data);
            }
            catch { /* a notification is a nicety */ }
            finally
            {
                if (small != 0) DestroyIcon(small);
                if (large != 0) DestroyIcon(large);
                if (hwnd != 0) DestroyWindow(hwnd);
            }
        }) { IsBackground = true, Name = "Paneless notification" };
        t.Start();
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}

static class LinuxToast
{
    static readonly string? NotifySend = FindTool("notify-send");
    static readonly object IconGate = new();
    static string? _iconPath;

    static string? FindTool(string name)
    {
        foreach (var dir in new[] { "/usr/bin", "/usr/local/bin" })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    static string? EnsureIcon()
    {
        lock (IconGate)
        {
            if (_iconPath != null && File.Exists(_iconPath)) return _iconPath;
            try
            {
                AppPaths.EnsurePrivateDirectory(AppPaths.CacheDir);
                var path = Path.Combine(AppPaths.CacheDir, "paneless-icon.png");
                if (!File.Exists(path))
                {
                    using var src = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Paneless/Assets/Paneless.png"));
                    using var dst = File.Create(path);
                    src.CopyTo(dst);
                }
                _iconPath = path;
                return path;
            }
            catch { return null; }
        }
    }

    public static void Show(string title, string text)
    {
        if (NotifySend == null) return;
        _ = Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo(NotifySend)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("--app-name=Paneless");
                if (EnsureIcon() is { } icon) psi.ArgumentList.Add("--icon=" + icon);
                psi.ArgumentList.Add("--");
                psi.ArgumentList.Add(title);
                psi.ArgumentList.Add(text);
                using var p = Process.Start(psi);
            }
            catch { /* a notification is a nicety */ }
        });
    }
}
