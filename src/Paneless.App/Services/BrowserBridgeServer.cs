using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Paneless.App.Localization;
using Paneless.App.ViewModels;
using Paneless.Core;

namespace Paneless.App.Services;

/// <summary>Localhost-only HTTP &amp; WebSocket server that streams Android mirrors, second screens,
/// and existing Remote Apps directly into Chrome / Edge / Brave / Firefox tabs via WebCodecs.</summary>
public sealed partial class BrowserBridgeServer : IAsyncDisposable
{
    readonly AppServices _s;
    readonly MainViewModel _main;
    readonly ConcurrentDictionary<string, WebSocketSessionEntry> _sessions = new();
    readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    TcpListener? _listener;
    CancellationTokenSource? _listenerCts;
    Task? _acceptTask;
    CancellationTokenSource? _idleStopCts;
    string _wsToken = GenerateToken();
    int _port;
    bool _keepReady;
    int _disposed;
    int _activeClients;
    const int MaxConcurrentClients = 64;

    public BrowserBridgeServer(AppServices services, MainViewModel main)
    {
        _s = services;
        _main = main;
        _port = ClampPort(_s.Data.Settings.BrowserServerPort);
        _keepReady = _s.Data.Settings.BrowserServerKeepReady;
    }

    public int Port => _port;
    public bool IsRunning => _listener != null && _disposed == 0;
    public int ActiveSessionCount => _sessions.Count;
    public string BaseUrl => $"http://127.0.0.1:{_port}";

    public bool HasActiveSessionFor(string deviceGroupId) =>
        _sessions.Values.Any(s => string.Equals(s.DeviceGroupId, deviceGroupId, StringComparison.Ordinal));

    static int ClampPort(int p) => p is >= 1024 and <= 65535 ? p : 47831;
    static string GenerateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /// <summary>Applies user settings: keeps the listener ready in background when requested, or stops when idle.</summary>
    public async Task SyncKeepReadyAsync(bool keepReady, int port)
    {
        if (_disposed != 0) return;
        port = ClampPort(port);
        await _lifecycleLock.WaitAsync();
        try
        {
            var portChanged = port != _port;
            _keepReady = keepReady;
            _port = port;

            if (portChanged && _listener != null && _sessions.IsEmpty)
                await StopListenerLockedAsync();

            if (_keepReady && _listener == null)
                StartListenerLocked();
            else if (!_keepReady && _sessions.IsEmpty && _listener != null)
                ScheduleIdleStopLocked();
            else if (_keepReady)
                CancelIdleStopLocked();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>Ensures the localhost server is listening (used when clicking Open in browser).</summary>
    public async Task<string?> EnsureStartedAsync()
    {
        if (_disposed != 0) return Loc.T("Browser server is shutting down.");
        await _lifecycleLock.WaitAsync();
        try
        {
            _port = ClampPort(_s.Data.Settings.BrowserServerPort);
            _keepReady = _s.Data.Settings.BrowserServerKeepReady;
            CancelIdleStopLocked();
            if (_listener == null)
                StartListenerLocked();
            return null;
        }
        catch (Exception ex)
        {
            return Loc.F("Couldn't start the local browser server on port {0}: {1}", _port, ex.Message);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>Starts the local bridge on demand if needed and opens a Remote App, Mirror, or Second Screen in the browser.</summary>
    public async Task<string?> OpenTargetInBrowserAsync(ExportEntryKind kind, string targetId)
    {
        var err = await EnsureStartedAsync();
        if (err != null) return err;
        var url = ConnectionExporters.BuildBrowserUrl(BaseUrl, kind, targetId);
        return LaunchBrowserUrl(url);
    }

    /// <summary>Starts the local bridge on demand if needed and opens the Paneless Browser Hub (<c>/</c>).</summary>
    public async Task<string?> OpenHubInBrowserAsync()
    {
        var err = await EnsureStartedAsync();
        if (err != null) return err;
        return LaunchBrowserUrl(BaseUrl + "/");
    }

    static string? LaunchBrowserUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    void StartListenerLocked()
    {
        _wsToken = GenerateToken();
        var l = new TcpListener(IPAddress.Loopback, _port);
        l.Start();
        _listener = l;
        _listenerCts = new CancellationTokenSource();
        var ct = _listenerCts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(l, ct), CancellationToken.None);
    }

    async Task StopListenerLockedAsync()
    {
        CancelIdleStopLocked();
        var l = _listener;
        var cts = _listenerCts;
        var task = _acceptTask;
        _listener = null;
        _listenerCts = null;
        _acceptTask = null;
        try { cts?.Cancel(); } catch { }
        try { l?.Stop(); } catch { }
        if (task != null)
        {
            try { await Task.WhenAny(task, Task.Delay(1000)); } catch { }
        }
        cts?.Dispose();
    }

    void CancelIdleStopLocked()
    {
        try { _idleStopCts?.Cancel(); } catch { }
        _idleStopCts?.Dispose();
        _idleStopCts = null;
    }

    void ScheduleIdleStopLocked()
    {
        CancelIdleStopLocked();
        if (_keepReady || _disposed != 0) return;
        var cts = new CancellationTokenSource();
        _idleStopCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), cts.Token);
                await _lifecycleLock.WaitAsync(cts.Token);
                try
                {
                    if (!_keepReady && _sessions.IsEmpty && _listener != null && !cts.IsCancellationRequested)
                        await StopListenerLockedAsync();
                }
                finally { _lifecycleLock.Release(); }
            }
            catch { }
        }, CancellationToken.None);
    }

    void TouchIdleTimer()
    {
        if (!_lifecycleLock.Wait(0)) return;
        try { CancelIdleStopLocked(); }
        finally { _lifecycleLock.Release(); }
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct);
                if (Interlocked.Increment(ref _activeClients) > MaxConcurrentClients)
                {
                    Interlocked.Decrement(ref _activeClients);
                    tcp.Dispose();
                    continue;
                }
                tcp.NoDelay = true;
                var client = tcp;
                tcp = null;
                try
                {
                    _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
                }
                catch
                {
                    Interlocked.Decrement(ref _activeClients);
                    client.Dispose();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch
            {
                tcp?.Dispose();
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(50, ct); } catch { break; }
            }
        }
    }

    bool IsAllowedHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim();
        return string.Equals(h, $"127.0.0.1:{_port}", StringComparison.OrdinalIgnoreCase)
               || string.Equals(h, $"localhost:{_port}", StringComparison.OrdinalIgnoreCase);
    }

    bool TargetExists(ExportEntryKind kind, string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return false;
        if (kind == ExportEntryKind.RemoteApp)
            return RemoteApp.IsValidId(targetId) && _s.RemoteApps.Get(targetId) != null;
        if (_s.Demo) return true;
        return _s.KnownFor(targetId) != null
               || _main.Items.OfType<DeviceItemViewModel>().Any(d => d.Row.GroupId == targetId || d.Row.Serial == targetId);
    }

    async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        var keepAliveConsumedByWs = false;
        try
        {
            using var stream = tcp.GetStream();
            HttpRequest? req;
            using (var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hdrCts.CancelAfter(TimeSpan.FromSeconds(5));
                req = await ReadHttpRequestAsync(stream, hdrCts.Token);
            }
            if (req == null) return;

            if (!req.Headers.TryGetValue("host", out var host) || !IsAllowedHost(host))
            {
                await WriteHttpResponseAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden"u8.ToArray(), ct);
                return;
            }

            TouchIdleTimer();

            if (!string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(req.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, 405, "text/plain; charset=utf-8", "Method Not Allowed"u8.ToArray(), ct);
                return;
            }

            if (string.Equals(req.Path, "/ws/session", StringComparison.Ordinal))
            {
                keepAliveConsumedByWs = await HandleWebSocketUpgradeAsync(tcp, stream, req, ct);
                return;
            }

            if (string.Equals(req.Path, "/", StringComparison.Ordinal))
            {
                var (html, csp) = BuildHubHtml();
                await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct, noStore: true, csp: csp);
                return;
            }

            if (string.Equals(req.Path, "/icon/paneless.png", StringComparison.Ordinal))
            {
                var png = await GetPanelessLogoPngAsync();
                await WriteHttpResponseAsync(stream, 200, "image/png", png, ct, noStore: true);
                return;
            }

            if (req.Path.StartsWith("/icon/app/", StringComparison.Ordinal) && req.Path.EndsWith(".png", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(req.Path["/icon/app/".Length..^".png".Length]);
                var png = await GetAppIconPngAsync(id);
                if (png == null)
                {
                    await WriteHttpResponseAsync(stream, 404, "text/plain; charset=utf-8", "Icon not found"u8.ToArray(), ct);
                    return;
                }
                await WriteHttpResponseAsync(stream, 200, "image/png", png, ct, noStore: true);
                return;
            }

            if (TryParsePlayerRoute(req.Path, out var kind, out var targetId) && TargetExists(kind, targetId))
            {
                var (html, csp) = BuildPlayerHtml(kind, targetId);
                await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct, noStore: true, csp: csp);
                return;
            }

            await WriteHttpResponseAsync(stream, 404, "text/plain; charset=utf-8", "Not Found"u8.ToArray(), ct);
        }
        catch { }
        finally
        {
            Interlocked.Decrement(ref _activeClients);
            if (!keepAliveConsumedByWs)
            {
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    static bool TryParsePlayerRoute(string path, out ExportEntryKind kind, out string targetId)
    {
        if (path.StartsWith("/app/", StringComparison.Ordinal))
        {
            kind = ExportEntryKind.RemoteApp;
            targetId = Uri.UnescapeDataString(path["/app/".Length..]);
            return targetId.Length > 0;
        }
        if (path.StartsWith("/screen/", StringComparison.Ordinal))
        {
            kind = ExportEntryKind.Screen;
            targetId = Uri.UnescapeDataString(path["/screen/".Length..]);
            return targetId.Length > 0;
        }
        if (path.StartsWith("/mirror/", StringComparison.Ordinal))
        {
            kind = ExportEntryKind.Mirror;
            targetId = Uri.UnescapeDataString(path["/mirror/".Length..]);
            return targetId.Length > 0;
        }
        kind = default;
        targetId = "";
        return false;
    }

    bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        var o = origin.Trim().TrimEnd('/');
        return string.Equals(o, $"http://127.0.0.1:{_port}", StringComparison.OrdinalIgnoreCase)
               || string.Equals(o, $"http://localhost:{_port}", StringComparison.OrdinalIgnoreCase);
    }


    async Task<byte[]?> GetAppIconPngAsync(string id)
    {
        if (!RemoteApp.IsValidId(id)) return null;
        var app = _s.RemoteApps.Get(id);
        if (app == null) return null;

        var iconRoot = Path.GetFullPath(RemoteAppStore.IconDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(RemoteAppStore.IconPng(app.Id));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (path.StartsWith(iconRoot, cmp) && File.Exists(path))
        {
            try { return await File.ReadAllBytesAsync(path); } catch { }
        }
        return await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            using var tile = RemoteAppIcons.LetterTile(app.Name, 128);
            using var ms = new MemoryStream();
#pragma warning disable CS0618
            tile.Save(ms);
#pragma warning restore CS0618
            return ms.ToArray();
        });
    }

    static Task<byte[]> GetPanelessLogoPngAsync() =>
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => RemoteAppIcons.PanelessPng(64)).GetTask();


    static async Task<HttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        var filled = 0;
        var headerEnd = -1;
        while (filled < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(filled, buf.Length - filled), ct);
            if (n == 0) return null;
            filled += n;
            headerEnd = IndexOfHeaderEnd(buf.AsSpan(0, filled));
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        var raw = Encoding.ASCII.GetString(buf, 0, headerEnd);
        var lines = raw.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0) return null;
        var parts = lines[0].Split(' ', 3);
        if (parts.Length < 2) return null;

        var target = parts[1];
        var qIdx = target.IndexOf('?');
        var path = qIdx >= 0 ? target[..qIdx] : target;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (qIdx >= 0 && qIdx + 1 < target.Length)
        {
            foreach (var pair in target[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0)
                    query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
                else
                    query[Uri.UnescapeDataString(pair)] = "";
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }

        return new HttpRequest(parts[0], path, query, headers);
    }

    static int IndexOfHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string contentType,
        byte[] body,
        CancellationToken ct,
        bool noStore = false,
        string? csp = null)
    {
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "Error",
        };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {body.Length}\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
        if (!string.IsNullOrEmpty(csp)) sb.Append($"Content-Security-Policy: {csp}\r\n");
        if (noStore) sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var hdr = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(hdr, ct);
        if (body.Length > 0) await stream.WriteAsync(body, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopListenerLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
        _lifecycleLock.Dispose();
    }

    sealed record HttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers);

    sealed record WebSocketSessionEntry(string? DeviceGroupId);

    readonly record struct WsOutbound(bool IsBinary, byte Tag, long PtsUs, byte[] Payload);
}
