using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Paneless.App.Platform;

/// <summary>Clipboard listener plus direct plain-text read/write helpers:
/// zero-polling AddClipboardFormatListener on Windows; wl-paste/wl-copy (Wayland) or xclip/xsel (X11) on Linux.</summary>
public sealed class ClipboardWatcher : IDisposable
{
    readonly object _gate = new();
    WinClipboard? _win;
    LinuxClipboard? _linux;
    bool _disposed;

    public event Action<string>? TextChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (OperatingSystem.IsWindows())
            {
                if (_win != null) return;
                _win = new WinClipboard(text => TextChanged?.Invoke(text));
                _win.Start();
            }
            else if (OperatingSystem.IsLinux())
            {
                _linux ??= new LinuxClipboard(text => TextChanged?.Invoke(text));
            }
        }
    }

    /// <summary>Enables or pauses background clipboard watching on Linux so idle sessions spawn zero subprocesses
    /// when ClipboardSync is turned off.</summary>
    public void SetWatching(bool active)
    {
        if (!OperatingSystem.IsLinux()) return;
        lock (_gate)
        {
            if (_disposed) return;
            _linux ??= new LinuxClipboard(text => TextChanged?.Invoke(text));
            _linux.SetWatching(active);
        }
    }

    public static string? GetText() =>
        OperatingSystem.IsWindows() ? WinClipboard.ReadUnicodeText() :
        OperatingSystem.IsLinux() ? LinuxClipboard.ReadText() : null;

    public static bool SetText(string text, bool sensitive = false) =>
        OperatingSystem.IsWindows() ? WinClipboard.WriteUnicodeText(text, sensitive) :
        OperatingSystem.IsLinux() && LinuxClipboard.WriteText(text);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            if (OperatingSystem.IsWindows()) _win?.Dispose();
            _win = null;
            _linux?.Dispose();
            _linux = null;
        }
    }
}

[SupportedOSPlatform("windows")]
sealed class WinClipboard(Action<string> onChanged) : IDisposable
{
    delegate nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nuint wParam; public nint lParam; public uint time; public int x; public int y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool UnregisterClass(string cls, nint hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern nint DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern bool PostMessage(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint format, nint hMem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint hMem);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint hMem);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);

    const uint WM_CLIPBOARDUPDATE = 0x031D, WM_CLOSE = 0x0010, CF_UNICODETEXT = 13, GMEM_MOVEABLE = 0x0002;
    const int MAX_CHARS = 256 * 1024;
    static readonly uint FmtExcludeMonitor = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    static readonly uint FmtClipboardHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    static readonly uint FmtCloudClipboard = RegisterClipboardFormat("CanUploadToCloudClipboard");
    static readonly uint FmtViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");

    nint _hwnd;
    Thread? _thread;

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Paneless clipboard watcher" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    void Run()
    {
        WndProc proc = HandleMessage;
        var cls = "PanelessClipboard_" + Guid.NewGuid().ToString("N");
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = cls,
        };
        if (RegisterClassEx(ref wc) == 0) return;
        _hwnd = CreateWindowEx(0, cls, "Paneless clipboard", 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, 0, wc.hInstance, 0);
        if (_hwnd == 0) { UnregisterClass(cls, wc.hInstance); return; }
        AddClipboardFormatListener(_hwnd);
        try
        {
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                if (msg.message == WM_CLOSE) break;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            RemoveClipboardFormatListener(_hwnd);
            DestroyWindow(_hwnd);
            UnregisterClass(cls, wc.hInstance);
            _hwnd = 0;
            GC.KeepAlive(proc);
        }
    }

    nint HandleMessage(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_CLIPBOARDUPDATE)
        {
            var text = ReadUnicodeText();
            if (!string.IsNullOrEmpty(text) && text.Length <= MAX_CHARS)
                try { onChanged(text); } catch { }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    static bool IsClipboardDwordZero(uint format)
    {
        if (format == 0 || !IsClipboardFormatAvailable(format)) return false;
        var h = GetClipboardData(format);
        if (h == 0 || GlobalSize(h) < 4) return false;
        var ptr = GlobalLock(h);
        if (ptr == 0) return false;
        try { return Marshal.ReadInt32(ptr) == 0; }
        finally { GlobalUnlock(h); }
    }

    static bool IsSensitiveClipboardOpen()
    {
        if (FmtExcludeMonitor != 0 && IsClipboardFormatAvailable(FmtExcludeMonitor)) return true;
        if (FmtViewerIgnore != 0 && IsClipboardFormatAvailable(FmtViewerIgnore)) return true;
        if (IsClipboardDwordZero(FmtClipboardHistory)) return true;
        if (IsClipboardDwordZero(FmtCloudClipboard)) return true;
        return false;
    }

    static void SetDwordFormat(uint format, int value)
    {
        if (format == 0) return;
        var h = GlobalAlloc(GMEM_MOVEABLE, 4);
        if (h == 0) return;
        var ptr = GlobalLock(h);
        if (ptr == 0) { GlobalFree(h); return; }
        try { Marshal.WriteInt32(ptr, value); }
        finally { GlobalUnlock(h); }
        if (SetClipboardData(format, h) == 0) GlobalFree(h);
    }

    public static string? ReadUnicodeText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT)) return null;
        for (var i = 0; i < 4; i++)
        {
            if (OpenClipboard(0))
            {
                try
                {
                    if (IsSensitiveClipboardOpen()) return null;
                    var h = GetClipboardData(CF_UNICODETEXT);
                    if (h == 0) return null;
                    var ptr = GlobalLock(h);
                    if (ptr == 0) return null;
                    try { return Marshal.PtrToStringUni(ptr); }
                    finally { GlobalUnlock(h); }
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(25);
        }
        return null;
    }

    public static bool WriteUnicodeText(string text, bool sensitive = false)
    {
        for (var i = 0; i < 4; i++)
        {
            if (OpenClipboard(0))
            {
                try
                {
                    EmptyClipboard();
                    var bytes = (nuint)((text.Length + 1) * 2);
                    var h = GlobalAlloc(GMEM_MOVEABLE, bytes);
                    if (h == 0) return false;
                    var ptr = GlobalLock(h);
                    if (ptr == 0) { GlobalFree(h); return false; }
                    try
                    {
                        Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                        Marshal.WriteInt16(ptr, text.Length * 2, 0);
                    }
                    finally { GlobalUnlock(h); }
                    if (SetClipboardData(CF_UNICODETEXT, h) == 0) { GlobalFree(h); return false; }
                    if (sensitive)
                    {
                        SetDwordFormat(FmtExcludeMonitor, 0);
                        SetDwordFormat(FmtClipboardHistory, 0);
                        SetDwordFormat(FmtCloudClipboard, 0);
                    }
                    return true;
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(25);
        }
        return false;
    }

    public void Dispose()
    {
        var h = _hwnd;
        if (h != 0) PostMessage(h, WM_CLOSE, 0, 0);
    }
}

sealed class LinuxClipboard(Action<string> onChanged) : IDisposable
{
    enum Backend { None, Wayland, Xclip, Xsel }

    const int MaxChars = 256 * 1024;
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    static readonly Lazy<(Backend Kind, string ReadTool, string WriteTool)> Tools = new(DetectBackend);

    readonly object _gate = new();
    CancellationTokenSource? _cts;
    Process? _watchProc;
    bool _watching;
    bool _disposed;
    string _lastSeen = "";

    static (Backend, string, string) DetectBackend()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            var paste = FindTool("wl-paste");
            var copy = FindTool("wl-copy");
            if (paste != null && copy != null) return (Backend.Wayland, paste, copy);
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            if (FindTool("xclip") is { } xclip) return (Backend.Xclip, xclip, xclip);
            if (FindTool("xsel") is { } xsel) return (Backend.Xsel, xsel, xsel);
        }
        return (Backend.None, "", "");
    }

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

    static bool IsSensitiveMimeOffered(Backend kind, string tool)
    {
        if (kind == Backend.Xsel) return false;
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (kind == Backend.Wayland) psi.ArgumentList.Add("--list-types");
        else { psi.ArgumentList.Add("-selection"); psi.ArgumentList.Add("clipboard"); psi.ArgumentList.Add("-t"); psi.ArgumentList.Add("TARGETS"); psi.ArgumentList.Add("-o"); }
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return false;
            var readTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(1000)) { try { p.Kill(entireProcessTree: true); } catch { } return false; }
            if (p.ExitCode != 0) return false;
            var types = readTask.Wait(300) ? readTask.Result : "";
            return types.Contains("x-kde-passwordManagerHint", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static string? ReadText()
    {
        var (kind, tool, _) = Tools.Value;
        if (kind == Backend.None) return null;
        if (IsSensitiveMimeOffered(kind, tool)) return null;
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        if (kind == Backend.Wayland) { psi.ArgumentList.Add("--no-newline"); psi.ArgumentList.Add("--type"); psi.ArgumentList.Add("text/plain"); }
        else if (kind == Backend.Xclip) { psi.ArgumentList.Add("-selection"); psi.ArgumentList.Add("clipboard"); psi.ArgumentList.Add("-o"); }
        else { psi.ArgumentList.Add("--clipboard"); psi.ArgumentList.Add("--output"); }

        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            var readTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(1500))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (p.ExitCode != 0) return null;
            var text = readTask.Wait(500) ? readTask.Result : null;
            return !string.IsNullOrEmpty(text) && text.Length <= MaxChars ? text : null;
        }
        catch { return null; }
    }

    public static bool WriteText(string text)
    {
        var (kind, _, tool) = Tools.Value;
        if (kind == Backend.None) return false;
        // Never redirect stdout/stderr here: wl-copy/xclip/xsel fork a background selection owner that inherits pipes.
        var psi = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            StandardInputEncoding = Utf8NoBom,
        };
        if (kind == Backend.Wayland) { psi.ArgumentList.Add("--type"); psi.ArgumentList.Add("text/plain"); }
        else if (kind == Backend.Xclip) { psi.ArgumentList.Add("-selection"); psi.ArgumentList.Add("clipboard"); psi.ArgumentList.Add("-i"); }
        else { psi.ArgumentList.Add("--clipboard"); psi.ArgumentList.Add("--input"); }

        try
        {
            using var p = Process.Start(psi);
            if (p == null) return false;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            if (!p.WaitForExit(1500)) return false;
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    public void SetWatching(bool active)
    {
        lock (_gate)
        {
            if (_disposed || _watching == active) return;
            _watching = active;
            StopLoopLocked();
            if (!active || Tools.Value.Kind == Backend.None) return;
            _lastSeen = ReadText() ?? "";
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            if (Tools.Value.Kind == Backend.Wayland)
                _ = Task.Run(() => WatchWaylandAsync(ct), ct);
            else
                _ = Task.Run(() => PollX11Async(ct), ct);
        }
    }

    async Task WatchWaylandAsync(CancellationToken ct)
    {
        var (_, tool, _) = Tools.Value;
        while (!ct.IsCancellationRequested)
        {
            Process? proc = null;
            try
            {
                var psi = new ProcessStartInfo(tool)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("--type");
                psi.ArgumentList.Add("text/plain");
                psi.ArgumentList.Add("--watch");
                psi.ArgumentList.Add("sh");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add("echo __PANELESS_CLIP__");
                proc = Process.Start(psi);
                lock (_gate) _watchProc = proc;
                if (proc == null) break;

                while (!ct.IsCancellationRequested && await proc.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    if (!line.Contains("__PANELESS_CLIP__", StringComparison.Ordinal)) continue;
                    var text = ReadText();
                    if (!string.IsNullOrEmpty(text) && text != _lastSeen)
                    {
                        _lastSeen = text;
                        try { onChanged(text); } catch { }
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
            finally
            {
                lock (_gate) { if (_watchProc == proc) _watchProc = null; }
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                proc?.Dispose();
            }
            try { await Task.Delay(1500, ct); } catch { break; }
        }
    }

    async Task PollX11Async(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                var text = ReadText();
                if (!string.IsNullOrEmpty(text) && text != _lastSeen)
                {
                    _lastSeen = text;
                    try { onChanged(text); } catch { }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    void StopLoopLocked()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        try { if (_watchProc is { HasExited: false }) _watchProc.Kill(entireProcessTree: true); } catch { }
        _watchProc = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _watching = false;
            StopLoopLocked();
        }
    }
}
