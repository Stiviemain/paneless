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
public sealed class BrowserBridgeServer : IAsyncDisposable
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
                tcp.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(tcp, ct), CancellationToken.None);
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

    async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        var keepAliveConsumedByWs = false;
        try
        {
            using var stream = tcp.GetStream();
            var req = await ReadHttpRequestAsync(stream, ct);
            if (req == null) return;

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
                var html = BuildHubHtml();
                await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct, noStore: true);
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

            if (TryParsePlayerRoute(req.Path, out var kind, out var targetId))
            {
                var html = BuildPlayerHtml(kind, targetId);
                await WriteHttpResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), ct, noStore: true);
                return;
            }

            await WriteHttpResponseAsync(stream, 404, "text/plain; charset=utf-8", "Not Found"u8.ToArray(), ct);
        }
        catch { }
        finally
        {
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
        if (string.IsNullOrWhiteSpace(origin)) return true;
        return string.Equals(origin.TrimEnd('/'), $"http://127.0.0.1:{_port}", StringComparison.OrdinalIgnoreCase)
               || string.Equals(origin.TrimEnd('/'), $"http://localhost:{_port}", StringComparison.OrdinalIgnoreCase);
    }

    async Task<bool> HandleWebSocketUpgradeAsync(TcpClient tcp, NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        if (!req.Query.TryGetValue("token", out var token) || !string.Equals(token, _wsToken, StringComparison.Ordinal)
            || (req.Headers.TryGetValue("origin", out var origin) && !IsAllowedOrigin(origin)))
        {
            await WriteHttpResponseAsync(stream, 403, "text/plain; charset=utf-8", "Forbidden"u8.ToArray(), ct);
            return false;
        }

        if (!req.Headers.TryGetValue("sec-websocket-key", out var wsKey) || string.IsNullOrWhiteSpace(wsKey)
            || !req.Headers.TryGetValue("upgrade", out var upgrade) || !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            await WriteHttpResponseAsync(stream, 400, "text/plain; charset=utf-8", "Bad WebSocket Request"u8.ToArray(), ct);
            return false;
        }

        var acceptBytes = SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
        var accept = Convert.ToBase64String(acceptBytes);
        var handshake = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);

        using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(25),
        });

        var kindStr = req.Query.GetValueOrDefault("kind", "app");
        var id = req.Query.GetValueOrDefault("id", "");
        var kind = kindStr switch
        {
            "screen" => ExportEntryKind.Screen,
            "mirror" => ExportEntryKind.Mirror,
            _ => ExportEntryKind.RemoteApp,
        };

        await RunWebSocketSessionAsync(ws, kind, id, ct);
        return true;
    }

    async Task RunWebSocketSessionAsync(WebSocket ws, ExportEntryKind kind, string targetId, CancellationToken serverCt)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        var outbound = Channel.CreateUnbounded<WsOutbound>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var ct = sessionCts.Token;
        var queued = 0;
        var droppedDelta = false;
        var videoQueueLock = new object();

        void EnqueueJson(object payload)
        {
            if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) return;
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (outbound.Writer.TryWrite(new WsOutbound(false, 0, 0, json)))
                Interlocked.Increment(ref queued);
        }

        void EnqueueBinary(byte tag, long ptsUs, byte[] payload)
        {
            if (ws.State != WebSocketState.Open || ct.IsCancellationRequested) return;

            if (tag == 0x12 && Volatile.Read(ref queued) > 45)
                return;

            if (tag is 0x02 or 0x03)
            {
                lock (videoQueueLock)
                {
                    if (tag == 0x03 && (droppedDelta || Volatile.Read(ref queued) > 60))
                    {
                        droppedDelta = true;
                        return;
                    }
                    if (tag == 0x02)
                        droppedDelta = false;
                }
            }

            if (outbound.Writer.TryWrite(new WsOutbound(true, tag, ptsUs, payload)))
                Interlocked.Increment(ref queued);
        }

        var writerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in outbound.Reader.ReadAllAsync(ct))
                {
                    Interlocked.Decrement(ref queued);
                    if (ws.State != WebSocketState.Open) break;
                    if (!item.IsBinary)
                    {
                        await ws.SendAsync(item.Payload, WebSocketMessageType.Text, endOfMessage: true, ct);
                    }
                    else
                    {
                        var frame = new byte[9 + item.Payload.Length];
                        frame[0] = item.Tag;
                        BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(1, 8), item.PtsUs);
                        if (item.Payload.Length > 0) item.Payload.CopyTo(frame, 9);
                        await ws.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
                    }
                }
            }
            catch { }
        }, CancellationToken.None);

        ScrcpyStreamSession? scrcpy = null;
        string? resolvedDeviceId = null;

        try
        {
            if (_s.Demo)
            {
                var (demoTitle, w, h, demoResizable) = DescribeTarget(kind, targetId);
                EnqueueJson(new { type = "status", state = "demo", title = demoTitle, message = Loc.T("Demo mode active in browser tab.") });
                EnqueueJson(new { type = "meta", width = w, height = h, audio = false, resizable = demoResizable, demo = true });
                _sessions[sessionId] = new WebSocketSessionEntry(resolvedDeviceId);
                await DrainWebSocketInputAsync(ws, null, (rw, rh) => EnqueueJson(new { type = "meta", width = rw, height = rh, audio = false, resizable = demoResizable, demo = true }), ct);
                return;
            }

            if (_s.Tools == null || _s.Adb == null)
            {
                EnqueueJson(new { type = "error", message = Loc.T("adb and scrcpy were not found.") });
                return;
            }

            RemoteApp? remoteApp = null;
            if (kind == ExportEntryKind.RemoteApp)
            {
                remoteApp = _s.RemoteApps.Get(targetId);
                if (remoteApp == null)
                {
                    EnqueueJson(new { type = "error", message = Loc.T("Remote app was not found in Paneless.") });
                    return;
                }
                resolvedDeviceId = remoteApp.DeviceId;
            }
            else
            {
                resolvedDeviceId = targetId;
            }

            _sessions[sessionId] = new WebSocketSessionEntry(resolvedDeviceId);

            EnqueueJson(new { type = "status", state = "connecting", message = Loc.T("Connecting to device…") });

            var (serial, row, connErr) = await _main.ConnectForBrowserAsync(
                resolvedDeviceId,
                unlock: true,
                wakeIfUnlocked: remoteApp == null || !remoteApp.ScreenOff,
                ct);
            if (serial == null || row == null)
            {
                EnqueueJson(new { type = "error", message = connErr ?? Loc.T("Couldn't connect to the device.") });
                return;
            }

            var eff = _s.EffectiveFor(row.GroupId);
            var quality = eff.ToMirrorOptions();
            ScrcpyServerLaunchOptions launchOpts;
            string? startPkg = null;
            bool screenOff;
            int initW = 0, initH = 0;
            bool resizable;

            if (remoteApp != null)
            {
                var (w, h) = remoteApp.DisplaySize();
                initW = Math.Max(320, w & ~15);
                initH = Math.Max(320, h & ~15);
                var dpi = remoteApp.DisplayDpi(initW, initH);
                launchOpts = new ScrcpyServerLaunchOptions(
                    Scid: 0,
                    VideoBitRate: Math.Clamp(quality.BitrateMbps, 1, 200) * 1_000_000,
                    MaxFps: quality.MaxFps,
                    MaxSize: null,
                    Audio: remoteApp.Audio,
                    NewDisplay: (initW, initH, dpi),
                    PcKeyboardOnly: remoteApp.PcKeyboardOnly,
                    KeepActive: quality.KeepScreensOn,
                    FlexDisplay: true);
                startPkg = remoteApp.Package;
                screenOff = remoteApp.ScreenOff;
                resizable = true;
            }
            else if (kind == ExportEntryKind.Screen)
            {
                initW = 1600;
                initH = 1000;
                launchOpts = new ScrcpyServerLaunchOptions(
                    Scid: 0,
                    VideoBitRate: Math.Clamp(quality.BitrateMbps, 1, 200) * 1_000_000,
                    MaxFps: quality.MaxFps,
                    MaxSize: null,
                    Audio: false,
                    NewDisplay: (initW, initH, 220),
                    PcKeyboardOnly: false,
                    KeepActive: quality.KeepScreensOn,
                    FlexDisplay: true);
                screenOff = quality.ScreenOff;
                resizable = true;
            }
            else
            {
                launchOpts = new ScrcpyServerLaunchOptions(
                    Scid: 0,
                    VideoBitRate: Math.Clamp(quality.BitrateMbps, 1, 200) * 1_000_000,
                    MaxFps: quality.MaxFps,
                    MaxSize: quality.MaxSize,
                    Audio: quality.Audio,
                    NewDisplay: null,
                    PcKeyboardOnly: false,
                    KeepActive: quality.KeepAwake || quality.ScreenOff,
                    FlexDisplay: false);
                screenOff = quality.ScreenOff;
                resizable = false;
            }

            EnqueueJson(new { type = "status", state = "starting", message = Loc.T("Starting video stream…") });

            scrcpy = await ScrcpyStreamSession.StartAsync(_s.Tools, _s.Adb, serial, launchOpts, startPkg, screenOff, ct);

            // Wire all handlers before starting the read loops so the initial SessionMeta & SPS/PPS config packet are never missed.
            scrcpy.SessionMetaReceived += (w, h) =>
                EnqueueJson(new { type = "meta", width = w, height = h, audio = scrcpy.HasAudio, resizable });
            scrcpy.VideoPacketReceived += (isConfig, isKey, ptsUs, payload) =>
                EnqueueBinary(isConfig ? (byte)0x01 : isKey ? (byte)0x02 : (byte)0x03, ptsUs, payload);
            scrcpy.AudioPacketReceived += (isConfig, ptsUs, payload) =>
                EnqueueBinary(isConfig ? (byte)0x11 : (byte)0x12, ptsUs, payload);
            scrcpy.ClipboardReceived += text =>
                EnqueueJson(new { type = "clipboard", text = text ?? "" });
            scrcpy.Closed += reason =>
            {
                EnqueueJson(new { type = "disconnected", message = string.IsNullOrEmpty(reason) ? Loc.T("Device stream ended.") : reason });
                outbound.Writer.TryComplete();
                try { sessionCts.Cancel(); } catch { }
            };

            if (initW > 0 && initH > 0)
                EnqueueJson(new { type = "meta", width = initW, height = initH, audio = scrcpy.HasAudio, resizable });
            EnqueueJson(new { type = "status", state = "live", message = Loc.T("Connected") });

            scrcpy.StartStreaming();

            await DrainWebSocketInputAsync(ws, scrcpy, null, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            EnqueueJson(new { type = "error", message = ex.Message });
        }
        finally
        {
            _sessions.TryRemove(sessionId, out _);
            if (scrcpy != null) await scrcpy.DisposeAsync();
            outbound.Writer.TryComplete();
            try { await Task.WhenAny(writerTask, Task.Delay(500)); } catch { }
            sessionCts.Cancel();
            try
            {
                if (ws.State == WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                else if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
            }
            catch { }

            await _lifecycleLock.WaitAsync();
            try
            {
                if (!_keepReady && _sessions.IsEmpty)
                    ScheduleIdleStopLocked();
            }
            finally { _lifecycleLock.Release(); }
        }
    }

    static async Task DrainWebSocketInputAsync(WebSocket ws, ScrcpyStreamSession? scrcpy, Action<int, int>? demoResize, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, ct);
                if (res.MessageType == WebSocketMessageType.Close) return;
                if (res.Count > 0) ms.Write(buf, 0, res.Count);
                if (ms.Length > 512 * 1024) return;
            } while (!res.EndOfMessage);

            if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
            var obj = JsonNode.Parse(ms.GetBuffer().AsSpan(0, (int)ms.Length)) as JsonObject;
            if (obj == null) continue;
            var kind = obj["type"]?.ToString() ?? "";

            if (scrcpy == null)
            {
                if (kind == "resize")
                {
                    var w = obj["width"]?.GetValue<int>() ?? 1080;
                    var h = obj["height"]?.GetValue<int>() ?? 1920;
                    demoResize?.Invoke(Math.Clamp(w & ~15, 320, 3840), Math.Clamp(h & ~15, 320, 3840));
                }
                continue;
            }

            switch (kind)
            {
                case "touch":
                {
                    var action = (byte)Math.Clamp(obj["action"]?.GetValue<int>() ?? 0, 0, 2);
                    var pointerId = obj["pointerId"]?.GetValue<long>() ?? -1L;
                    var x = obj["x"]?.GetValue<int>() ?? 0;
                    var y = obj["y"]?.GetValue<int>() ?? 0;
                    var sw = (ushort)Math.Clamp(obj["w"]?.GetValue<int>() ?? 1, 1, 65535);
                    var sh = (ushort)Math.Clamp(obj["h"]?.GetValue<int>() ?? 1, 1, 65535);
                    var pressure = action == 1 ? (ushort)0 : (ushort)0xFFFF;
                    var actionBtn = obj["actionButton"]?.GetValue<int>() ?? 0;
                    var buttons = obj["buttons"]?.GetValue<int>() ?? 0;
                    await scrcpy.SendControlAsync(
                        ScrcpyProtocol.EncodeInjectTouch(action, pointerId, x, y, sw, sh, pressure, actionBtn, buttons), ct);
                    break;
                }
                case "scroll":
                {
                    var x = obj["x"]?.GetValue<int>() ?? 0;
                    var y = obj["y"]?.GetValue<int>() ?? 0;
                    var sw = (ushort)Math.Clamp(obj["w"]?.GetValue<int>() ?? 1, 1, 65535);
                    var sh = (ushort)Math.Clamp(obj["h"]?.GetValue<int>() ?? 1, 1, 65535);
                    var hs = obj["hScroll"]?.GetValue<float>() ?? 0f;
                    var vs = obj["vScroll"]?.GetValue<float>() ?? 0f;
                    var buttons = obj["buttons"]?.GetValue<int>() ?? 0;
                    await scrcpy.SendControlAsync(
                        ScrcpyProtocol.EncodeInjectScroll(x, y, sw, sh, hs, vs, buttons), ct);
                    break;
                }
                case "key":
                {
                    var action = (byte)(obj["action"]?.GetValue<int>() == 1 ? 1 : 0);
                    var keycode = obj["keycode"]?.GetValue<int>() ?? 0;
                    var repeat = obj["repeat"]?.GetValue<int>() ?? 0;
                    var meta = obj["meta"]?.GetValue<int>() ?? 0;
                    if (keycode > 0)
                        await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectKeycode(action, keycode, repeat, meta), ct);
                    break;
                }
                case "text":
                {
                    var text = obj["text"]?.ToString() ?? "";
                    if (text.Length > 0)
                        await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectText(text), ct);
                    break;
                }
                case "back":
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeBackOrScreenOn(0), ct);
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeBackOrScreenOn(1), ct);
                    break;
                case "home":
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectKeycode(0, 3, 0, 0), ct);
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectKeycode(1, 3, 0, 0), ct);
                    break;
                case "recents":
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectKeycode(0, 187, 0, 0), ct);
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeInjectKeycode(1, 187, 0, 0), ct);
                    break;
                case "clipboard":
                {
                    var text = obj["text"]?.ToString() ?? "";
                    var paste = obj["paste"]?.GetValue<bool>() == true;
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeSetClipboard(1, paste, text), ct);
                    break;
                }
                case "resize":
                {
                    var w = obj["width"]?.GetValue<int>() ?? 1080;
                    var h = obj["height"]?.GetValue<int>() ?? 1920;
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeResizeDisplay(w, h), ct);
                    break;
                }
                case "reset_video":
                    await scrcpy.SendControlAsync(ScrcpyProtocol.EncodeResetVideo(), ct);
                    break;
            }
        }
    }

    (string Title, int W, int H, bool Resizable) DescribeTarget(ExportEntryKind kind, string targetId)
    {
        if (kind == ExportEntryKind.RemoteApp)
        {
            var app = _s.RemoteApps.Get(targetId);
            if (app == null) return (Loc.T("Remote app"), 1080, 1920, true);
            var (w, h) = app.DisplaySize();
            return ($"{app.Name} – {_main.DeviceNameFor(app)}", w, h, true);
        }
        var dev = _s.KnownFor(targetId)?.Name ?? targetId;
        return kind == ExportEntryKind.Screen
            ? ($"{dev} – {Loc.T("Second screen")}", 1600, 1000, true)
            : (dev, 1080, 2400, false);
    }

    async Task<byte[]?> GetAppIconPngAsync(string id)
    {
        var path = RemoteAppStore.IconPng(id);
        if (File.Exists(path))
        {
            try { return await File.ReadAllBytesAsync(path); } catch { }
        }
        var app = _s.RemoteApps.Get(id);
        if (app == null) return null;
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

    string BuildHubHtml()
    {
        var appCards = new StringBuilder();
        foreach (var app in _s.RemoteApps.All)
        {
            var dev = _main.DeviceNameFor(app);
            var url = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.RemoteApp, app.Id);
            appCards.Append($"""
                <a class="card" href="{WebUtility.HtmlEncode(url)}">
                  <img src="/icon/app/{Uri.EscapeDataString(app.Id)}.png" alt="" />
                  <div class="meta">
                    <div class="title">{WebUtility.HtmlEncode(app.Name)}</div>
                    <div class="sub">{WebUtility.HtmlEncode(dev)}</div>
                  </div>
                </a>
                """);
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var deviceCards = new StringBuilder();
        foreach (var item in _main.Items.OfType<DeviceItemViewModel>())
        {
            var r = item.Row;
            if (!seenIds.Add(r.GroupId)) continue;
            var mUrl = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.Mirror, r.GroupId);
            var sUrl = ConnectionExporters.BuildBrowserUrl(BaseUrl, ExportEntryKind.Screen, r.GroupId);
            deviceCards.Append($"""
                <div class="card dev">
                  <div class="meta">
                    <div class="title">{WebUtility.HtmlEncode(r.Name)}</div>
                    <div class="sub">{WebUtility.HtmlEncode(r.Model)} · {WebUtility.HtmlEncode(Theme.Look(r.State).Text)}</div>
                  </div>
                  <div class="links">
                    <a class="btn primary" href="{WebUtility.HtmlEncode(mUrl)}">{WebUtility.HtmlEncode(Loc.T("Mirror"))}</a>
                    <a class="btn" href="{WebUtility.HtmlEncode(sUrl)}">{WebUtility.HtmlEncode(Loc.T("Second screen"))}</a>
                  </div>
                </div>
                """);
        }

        var appsHtml = appCards.Length > 0
            ? appCards.ToString()
            : $"<p class=\"empty\">{WebUtility.HtmlEncode(Loc.T("No remote apps yet"))}</p>";
        var devsHtml = deviceCards.Length > 0
            ? deviceCards.ToString()
            : $"<p class=\"empty\">{WebUtility.HtmlEncode(Loc.T("No devices found yet"))}</p>";

        return $$"""
            <!doctype html>
            <html lang="{{WebUtility.HtmlEncode(Loc.Language)}}">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>Paneless</title>
              <link rel="icon" href="/icon/paneless.png" />
              <style>
                :root { color-scheme: dark light; --bg:#121318; --card:#1b1d24; --line:#2d303c; --text:#eef0f6; --dim:#989ca8; --acc:#4f8cff; }
                @media (prefers-color-scheme: light) { :root { --bg:#f4f5f8; --card:#ffffff; --line:#d9dde6; --text:#181a20; --dim:#5d6370; --acc:#2563eb; } }
                * { box-sizing:border-box; }
                body { margin:0; font:14px/1.45 system-ui,-apple-system,Segoe UI,sans-serif; background:var(--bg); color:var(--text); }
                .wrap { max-width:960px; margin:0 auto; padding:28px 20px; }
                header { display:flex; align-items:center; gap:12px; margin-bottom:26px; }
                header img { width:34px; height:34px; border-radius:8px; }
                header h1 { margin:0; font-size:20px; }
                header span { color:var(--dim); font-size:13px; }
                h2 { font-size:13px; text-transform:uppercase; letter-spacing:.06em; color:var(--dim); margin:24px 0 12px; }
                .grid { display:grid; grid-template-columns:repeat(auto-fill,minmax(240px,1fr)); gap:12px; }
                .card { display:flex; align-items:center; gap:12px; padding:12px 14px; background:var(--card); border:1px solid var(--line); border-radius:10px; text-decoration:none; color:inherit; }
                .card:hover { border-color:var(--acc); }
                .card img { width:40px; height:40px; border-radius:9px; flex:none; }
                .meta { min-width:0; flex:1; }
                .title { font-weight:600; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                .sub { color:var(--dim); font-size:12px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                .dev { flex-direction:column; align-items:stretch; gap:10px; }
                .links { display:flex; gap:8px; }
                .btn { flex:1; text-align:center; padding:6px 10px; border-radius:7px; border:1px solid var(--line); text-decoration:none; color:var(--text); font-size:12.5px; font-weight:500; }
                .btn:hover { border-color:var(--acc); }
                .btn.primary { background:var(--acc); border-color:var(--acc); color:#fff; }
                .empty { color:var(--dim); }
              </style>
            </head>
            <body>
              <div class="wrap">
                <header>
                  <img src="/icon/paneless.png" alt="" />
                  <div>
                    <h1>Paneless</h1>
                    <span>{{WebUtility.HtmlEncode(Loc.T("Bookmark any app or device below to open it directly in a browser tab."))}}</span>
                  </div>
                </header>
                <h2>{{WebUtility.HtmlEncode(Loc.T("Remote apps"))}}</h2>
                <div class="grid">{{appsHtml}}</div>
                <h2>{{WebUtility.HtmlEncode(Loc.T("Devices"))}}</h2>
                <div class="grid">{{devsHtml}}</div>
              </div>
            </body>
            </html>
            """;
    }

    string BuildPlayerHtml(ExportEntryKind kind, string targetId)
    {
        var (title, _, _, resizable) = DescribeTarget(kind, targetId);
        var kindParam = kind switch
        {
            ExportEntryKind.RemoteApp => "app",
            ExportEntryKind.Screen => "screen",
            _ => "mirror",
        };
        var favicon = kind == ExportEntryKind.RemoteApp
            ? $"/icon/app/{Uri.EscapeDataString(targetId)}.png"
            : "/icon/paneless.png";

        var tJson = JsonSerializer.Serialize(new
        {
            kind = kindParam,
            id = targetId,
            token = _wsToken,
            resizable,
            connecting = Loc.T("Connecting…"),
            live = Loc.T("Live"),
            reconnecting = Loc.T("Reconnecting…"),
            disconnected = Loc.T("Disconnected"),
            noWebCodecs = Loc.T("This browser does not support WebCodecs video decoding."),
            back = Loc.T("Back"),
            home = Loc.T("Home"),
            recents = Loc.T("Recents"),
            audio = Loc.T("Sound"),
            fit = Loc.T("Fit window"),
            reconnect = Loc.T("Reconnect"),
            fullscreen = Loc.T("Fullscreen"),
            hub = Loc.T("All apps"),
        });

        return $$"""
            <!doctype html>
            <html lang="{{WebUtility.HtmlEncode(Loc.Language)}}">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width,initial-scale=1" />
              <title>{{WebUtility.HtmlEncode(title)}}</title>
              <link rel="icon" href="{{WebUtility.HtmlEncode(favicon)}}" />
              <style>
                * { box-sizing:border-box; user-select:none; -webkit-user-select:none; }
                html, body { margin:0; width:100%; height:100%; background:#0b0c10; color:#eef0f6; font:13px/1.35 system-ui,-apple-system,Segoe UI,sans-serif; overflow:hidden; }
                body { display:flex; flex-direction:column; }
                .bar { display:flex; align-items:center; justify-content:space-between; gap:8px; padding:6px 12px; background:#14161d; border-bottom:1px solid #262936; flex:none; }
                .group { display:flex; align-items:center; gap:6px; min-width:0; }
                .dot { width:8px; height:8px; border-radius:50%; background:#9a9ca6; flex:none; }
                .dot.live { background:#35c47a; }
                .dot.err { background:#f06565; }
                .name { font-weight:600; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; max-width:34vw; }
                .status { color:#9a9ca6; font-size:12px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                button, a.btn { background:#1e212b; color:#eef0f6; border:1px solid #2f3342; border-radius:6px; padding:5px 9px; cursor:pointer; font:inherit; text-decoration:none; white-space:nowrap; }
                button:hover, a.btn:hover { background:#2a2e3c; border-color:#4f8cff; }
                button.on { background:#223557; border-color:#4f8cff; color:#a8c7ff; }
                .stage { position:relative; flex:1; display:flex; align-items:center; justify-content:center; padding:8px; min-height:0; outline:none; }
                canvas { max-width:100%; max-height:100%; border-radius:8px; background:#000; box-shadow:0 12px 40px rgba(0,0,0,.55); touch-action:none; cursor:default; }
                .overlay { position:absolute; inset:0; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:10px; background:rgba(11,12,16,.72); text-align:center; padding:24px; pointer-events:none; }
                .overlay.hidden { display:none; }
                .overlay .msg { font-size:15px; font-weight:500; max-width:420px; }
              </style>
            </head>
            <body>
              <div class="bar">
                <div class="group">
                  <span id="dot" class="dot"></span>
                  <span class="name">{{WebUtility.HtmlEncode(title)}}</span>
                  <span id="status" class="status"></span>
                </div>
                <div class="group">
                  <button id="btnBack" title="Alt+Left">←</button>
                  <button id="btnHome" title="Home">⌂</button>
                  <button id="btnRecents">▢</button>
                  <button id="btnAudio" class="on">🔊</button>
                  <button id="btnFit" style="display:none">↔</button>
                  <button id="btnReconnect">↻</button>
                  <button id="btnFull">⛶</button>
                  <a class="btn" href="/">⊞</a>
                </div>
              </div>
              <div id="stage" class="stage" tabindex="0">
                <canvas id="screen" width="540" height="960"></canvas>
                <div id="overlay" class="overlay"><div id="overlayMsg" class="msg"></div></div>
              </div>
              <script>
                (() => {
                  const cfg = {{tJson}};
                  const canvas = document.getElementById('screen');
                  const ctx = canvas.getContext('2d');
                  const stage = document.getElementById('stage');
                  const dot = document.getElementById('dot');
                  const statusEl = document.getElementById('status');
                  const overlay = document.getElementById('overlay');
                  const overlayMsg = document.getElementById('overlayMsg');
                  const btnBack = document.getElementById('btnBack');
                  const btnHome = document.getElementById('btnHome');
                  const btnRecents = document.getElementById('btnRecents');
                  const btnAudio = document.getElementById('btnAudio');
                  const btnFit = document.getElementById('btnFit');
                  const btnReconnect = document.getElementById('btnReconnect');
                  const btnFull = document.getElementById('btnFull');

                  btnBack.title = cfg.back;
                  btnHome.title = cfg.home;
                  btnRecents.title = cfg.recents;
                  btnAudio.title = cfg.audio;
                  btnFit.title = cfg.fit;
                  btnReconnect.title = cfg.reconnect;
                  btnFull.title = cfg.fullscreen;
                  if (cfg.resizable) btnFit.style.display = '';

                  let ws = null;
                  let screenW = 1080, screenH = 1920;
                  let vdec = null, adec = null, audioCtx = null;
                  let lastConfig = null, configuredCodec = null, gotKeyFrame = false;
                  let pendingFrame = null, rafScheduled = false;
                  let nextAudioTime = 0, audioMuted = false, closedByUser = false;
                  let retryTimer = null, retryDelay = 2000, lastErrorMsg = '';
                  let lastResetReq = 0, demoTick = 0, demoTimer = null;

                  function setStatus(text, mode) {
                    statusEl.textContent = text || '';
                    dot.className = 'dot' + (mode === 'live' ? ' live' : mode === 'err' ? ' err' : '');
                  }
                  function showOverlay(text) {
                    if (!text) { overlay.classList.add('hidden'); return; }
                    overlayMsg.textContent = text;
                    overlay.classList.remove('hidden');
                  }
                  function send(obj) {
                    if (ws && ws.readyState === 1) ws.send(JSON.stringify(obj));
                  }
                  function requestVideoReset() {
                    const now = Date.now();
                    if (now - lastResetReq < 500) return;
                    lastResetReq = now;
                    gotKeyFrame = false;
                    send({ type: 'reset_video' });
                  }

                  function ensureAudioCtx() {
                    if (audioMuted) return;
                    if (!audioCtx && (window.AudioContext || window.webkitAudioContext)) {
                      audioCtx = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: 48000 });
                    }
                    if (audioCtx && audioCtx.state === 'suspended') audioCtx.resume().catch(() => {});
                  }

                  function parseAvcCodec(annexb) {
                    for (let i = 0; i + 4 < annexb.length; i++) {
                      const start4 = annexb[i] === 0 && annexb[i+1] === 0 && annexb[i+2] === 0 && annexb[i+3] === 1;
                      const start3 = !start4 && annexb[i] === 0 && annexb[i+1] === 0 && annexb[i+2] === 1;
                      if (!start4 && !start3) continue;
                      const off = start4 ? i + 4 : i + 3;
                      if (off + 3 < annexb.length && (annexb[off] & 0x1f) === 7) {
                        const h = n => n.toString(16).padStart(2, '0').toUpperCase();
                        return `avc1.${h(annexb[off+1])}${h(annexb[off+2])}${h(annexb[off+3])}`;
                      }
                    }
                    return 'avc1.42E01F';
                  }

                  function scheduleFrame(frame) {
                    if (pendingFrame) pendingFrame.close();
                    pendingFrame = frame;
                    if (rafScheduled) return;
                    rafScheduled = true;
                    requestAnimationFrame(() => {
                      rafScheduled = false;
                      const f = pendingFrame;
                      pendingFrame = null;
                      if (!f) return;
                      if (canvas.width !== f.displayWidth || canvas.height !== f.displayHeight) {
                        canvas.width = f.displayWidth;
                        canvas.height = f.displayHeight;
                      }
                      ctx.drawImage(f, 0, 0, canvas.width, canvas.height);
                      f.close();
                      showOverlay('');
                    });
                  }

                  function ensureVideoDecoder(codec) {
                    if (typeof VideoDecoder === 'undefined') {
                      showOverlay(cfg.noWebCodecs);
                      return false;
                    }
                    if (vdec && configuredCodec === codec && vdec.state === 'configured') return true;
                    try { if (vdec && vdec.state !== 'closed') vdec.close(); } catch {}
                    configuredCodec = codec;
                    gotKeyFrame = false;
                    vdec = new VideoDecoder({
                      output: scheduleFrame,
                      error: () => { configuredCodec = null; requestVideoReset(); }
                    });
                    vdec.configure({ codec, optimizeForLatency: true, hardwareAcceleration: 'prefer-hardware' });
                    return true;
                  }

                  function ensureAudioDecoder() {
                    if (audioMuted || typeof AudioDecoder === 'undefined') return null;
                    if (adec && adec.state === 'configured') return adec;
                    try { if (adec && adec.state !== 'closed') adec.close(); } catch {}
                    adec = new AudioDecoder({
                      output: data => {
                        if (!audioCtx || audioCtx.state !== 'running' || audioMuted) { data.close(); return; }
                        const ch = data.numberOfChannels, frames = data.numberOfFrames, sr = data.sampleRate;
                        const ab = audioCtx.createBuffer(ch, frames, sr);
                        for (let c = 0; c < ch; c++) {
                          const plane = new Float32Array(frames);
                          data.copyTo(plane, { planeIndex: c, format: 'f32-planar' });
                          ab.copyToChannel(plane, c);
                        }
                        data.close();
                        const src = audioCtx.createBufferSource();
                        src.buffer = ab;
                        src.connect(audioCtx.destination);
                        const now = audioCtx.currentTime;
                        if (nextAudioTime < now || nextAudioTime > now + 0.18) nextAudioTime = now + 0.025;
                        src.start(nextAudioTime);
                        nextAudioTime += ab.duration;
                      },
                      error: () => { adec = null; }
                    });
                    adec.configure({ codec: 'opus', sampleRate: 48000, numberOfChannels: 2 });
                    return adec;
                  }

                  function handleBinary(buf) {
                    const view = new DataView(buf);
                    const tag = view.getUint8(0);
                    const ptsLo = view.getUint32(1, true);
                    const ptsHi = view.getInt32(5, true);
                    const pts = ptsHi * 4294967296 + ptsLo;
                    const payload = new Uint8Array(buf, 9);

                    if (tag === 0x01) {
                      lastConfig = payload.slice();
                      ensureVideoDecoder(parseAvcCodec(lastConfig));
                      return;
                    }
                    if (tag === 0x02 || tag === 0x03) {
                      const isKey = tag === 0x02;
                      if (!vdec || vdec.state !== 'configured') {
                        if (!lastConfig) return;
                        ensureVideoDecoder(parseAvcCodec(lastConfig));
                      }
                      if (!isKey && !gotKeyFrame) return;
                      let data = payload;
                      if (isKey && lastConfig) {
                        data = new Uint8Array(lastConfig.length + payload.length);
                        data.set(lastConfig, 0);
                        data.set(payload, lastConfig.length);
                      }
                      if (isKey) gotKeyFrame = true;
                      try {
                        vdec.decode(new EncodedVideoChunk({ type: isKey ? 'key' : 'delta', timestamp: pts, data }));
                      } catch {
                        configuredCodec = null;
                        requestVideoReset();
                      }
                      return;
                    }
                    if (tag === 0x11 || tag === 0x12) {
                      if (audioMuted) return;
                      const dec = ensureAudioDecoder();
                      if (dec && tag === 0x12) {
                        try {
                          dec.decode(new EncodedAudioChunk({ type: 'key', timestamp: pts, data: payload }));
                        } catch {
                          adec = null;
                        }
                      }
                    }
                  }

                  function drawDemo() {
                    if (canvas.width !== screenW || canvas.height !== screenH) {
                      canvas.width = screenW;
                      canvas.height = screenH;
                    }
                    demoTick++;
                    const g = ctx.createLinearGradient(0, 0, canvas.width, canvas.height);
                    g.addColorStop(0, '#16213e');
                    g.addColorStop(1, '#1d3557');
                    ctx.fillStyle = g;
                    ctx.fillRect(0, 0, canvas.width, canvas.height);
                    ctx.fillStyle = '#ffffff';
                    ctx.font = '600 32px system-ui, sans-serif';
                    ctx.textAlign = 'center';
                    ctx.fillText(document.title, canvas.width / 2, canvas.height / 2 - 20);
                    ctx.fillStyle = '#a8c7ff';
                    ctx.font = '18px system-ui, sans-serif';
                    ctx.fillText(`${screenW} × ${screenH} · Demo Mode (${demoTick})`, canvas.width / 2, canvas.height / 2 + 24);
                    showOverlay('');
                  }

                  function connect() {
                    clearTimeout(retryTimer);
                    clearInterval(demoTimer);
                    if (document.hidden && !closedByUser) {
                      retryTimer = setTimeout(connect, 1000);
                      return;
                    }
                    lastConfig = null; configuredCodec = null; gotKeyFrame = false; lastErrorMsg = '';
                    setStatus(cfg.connecting, '');
                    showOverlay(cfg.connecting);

                    const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
                    const sock = new WebSocket(`${proto}//${location.host}/ws/session?kind=${encodeURIComponent(cfg.kind)}&id=${encodeURIComponent(cfg.id)}&token=${encodeURIComponent(cfg.token)}`);
                    ws = sock;
                    sock.binaryType = 'arraybuffer';

                    sock.onmessage = ev => {
                      if (ws !== sock) return;
                      if (typeof ev.data === 'string') {
                        const m = JSON.parse(ev.data);
                        if (m.type === 'meta') {
                          if (m.width > 0 && m.height > 0) { screenW = m.width; screenH = m.height; }
                          btnAudio.style.display = m.audio ? '' : 'none';
                          if (m.demo) {
                            retryDelay = 2000;
                            setStatus(cfg.live, 'live');
                            drawDemo();
                            demoTimer = setInterval(drawDemo, 1000);
                          }
                        } else if (m.type === 'status') {
                          if (m.state === 'live') retryDelay = 2000;
                          setStatus(m.message, m.state === 'live' ? 'live' : '');
                          if (m.state !== 'live' && m.state !== 'demo') showOverlay(m.message);
                        } else if (m.type === 'error' || m.type === 'disconnected') {
                          lastErrorMsg = m.message || '';
                          setStatus(lastErrorMsg, 'err');
                          showOverlay(lastErrorMsg);
                        } else if (m.type === 'clipboard' && m.text && navigator.clipboard?.writeText) {
                          navigator.clipboard.writeText(m.text).catch(() => {});
                        }
                      } else {
                        handleBinary(ev.data);
                      }
                    };

                    sock.onclose = () => {
                      if (ws !== sock) return;
                      clearInterval(demoTimer);
                      if (closedByUser) return;
                      setStatus(cfg.reconnecting, 'err');
                      if (!lastErrorMsg) showOverlay(cfg.reconnecting);
                      const wait = retryDelay;
                      retryDelay = Math.min(8000, retryDelay * 2);
                      retryTimer = setTimeout(connect, wait);
                    };
                  }

                  document.addEventListener('visibilitychange', () => {
                    if (document.hidden) return;
                    if (ws && ws.readyState === 1) requestVideoReset();
                    else if (!closedByUser && (!ws || ws.readyState > 1)) {
                      retryDelay = 2000;
                      connect();
                    }
                  });

                  function toDevicePos(e) {
                    const rect = canvas.getBoundingClientRect();
                    const x = Math.round(Math.max(0, Math.min(1, (e.clientX - rect.left) / Math.max(1, rect.width))) * screenW);
                    const y = Math.round(Math.max(0, Math.min(1, (e.clientY - rect.top) / Math.max(1, rect.height))) * screenH);
                    return { x, y };
                  }

                  const BUTTON_PRIMARY = 1;
                  canvas.addEventListener('contextmenu', e => e.preventDefault());
                  canvas.addEventListener('pointerdown', e => {
                    stage.focus();
                    ensureAudioCtx();
                    if (e.button === 2) { send({ type: 'back' }); return; }
                    if (e.button === 1) { e.preventDefault(); send({ type: 'home' }); return; }
                    if (e.button !== 0) return;
                    canvas.setPointerCapture(e.pointerId);
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 0, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: BUTTON_PRIMARY, buttons: BUTTON_PRIMARY });
                  });
                  canvas.addEventListener('pointermove', e => {
                    if (e.buttons !== 1 && e.pointerType === 'mouse') return;
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 2, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: 0, buttons: e.buttons ? BUTTON_PRIMARY : 0 });
                  });
                  function pointerUp(e) {
                    if (e.button !== 0 && e.pointerType === 'mouse') return;
                    try { canvas.releasePointerCapture(e.pointerId); } catch {}
                    const p = toDevicePos(e);
                    send({ type: 'touch', action: 1, pointerId: e.pointerId, x: p.x, y: p.y, w: screenW, h: screenH, actionButton: BUTTON_PRIMARY, buttons: 0 });
                  }
                  canvas.addEventListener('pointerup', pointerUp);
                  canvas.addEventListener('pointercancel', pointerUp);
                  canvas.addEventListener('wheel', e => {
                    e.preventDefault();
                    const p = toDevicePos(e);
                    const hs = Math.max(-1, Math.min(1, -e.deltaX / 120));
                    const vs = Math.max(-1, Math.min(1, -e.deltaY / 120));
                    send({ type: 'scroll', x: p.x, y: p.y, w: screenW, h: screenH, hScroll: hs, vScroll: vs, buttons: e.buttons });
                  }, { passive: false });

                  const KEYMAP = {
                    Enter: 66, NumpadEnter: 66, Backspace: 67, Tab: 61, Space: 62, Escape: 111, Delete: 112,
                    ArrowUp: 19, ArrowDown: 20, ArrowLeft: 21, ArrowRight: 22, Home: 122, End: 123,
                    PageUp: 92, PageDown: 93, Insert: 124,
                    ShiftLeft: 59, ShiftRight: 60, ControlLeft: 113, ControlRight: 114, AltLeft: 57, AltRight: 58,
                    Minus: 69, Equal: 70, BracketLeft: 71, BracketRight: 72, Backslash: 73, Semicolon: 74,
                    Quote: 75, Slash: 76, Comma: 55, Period: 56, Backquote: 68
                  };
                  for (let i = 0; i < 26; i++) KEYMAP['Key' + String.fromCharCode(65 + i)] = 29 + i;
                  for (let i = 0; i < 10; i++) KEYMAP['Digit' + i] = 7 + i;

                  function metaFlags(e) {
                    let m = 0;
                    if (e.shiftKey) m |= 0x01;
                    if (e.altKey) m |= 0x02;
                    if (e.ctrlKey) m |= 0x1000;
                    return m;
                  }

                  stage.addEventListener('keydown', async e => {
                    ensureAudioCtx();
                    if ((e.ctrlKey || e.metaKey) && e.code === 'KeyV' && navigator.clipboard?.readText) {
                      e.preventDefault();
                      try {
                        const text = await navigator.clipboard.readText();
                        if (text) send({ type: 'clipboard', text, paste: true });
                      } catch {}
                      return;
                    }
                    if (!e.ctrlKey && !e.altKey && !e.metaKey && e.key && e.key.length === 1 && e.code !== 'Space') {
                      e.preventDefault();
                      send({ type: 'text', text: e.key });
                      return;
                    }
                    const kc = KEYMAP[e.code];
                    if (kc) {
                      e.preventDefault();
                      send({ type: 'key', action: 0, keycode: kc, repeat: e.repeat ? 1 : 0, meta: metaFlags(e) });
                    }
                  });
                  stage.addEventListener('keyup', e => {
                    const kc = KEYMAP[e.code];
                    if (kc) {
                      e.preventDefault();
                      send({ type: 'key', action: 1, keycode: kc, repeat: 0, meta: metaFlags(e) });
                    }
                  });

                  btnBack.onclick = () => send({ type: 'back' });
                  btnHome.onclick = () => send({ type: 'home' });
                  btnRecents.onclick = () => send({ type: 'recents' });
                  btnAudio.onclick = () => {
                    audioMuted = !audioMuted;
                    btnAudio.textContent = audioMuted ? '🔇' : '🔊';
                    btnAudio.className = audioMuted ? '' : 'on';
                    if (!audioMuted) ensureAudioCtx();
                  };
                  btnFit.onclick = () => {
                    const rw = Math.max(320, Math.min(3840, Math.round(stage.clientWidth - 16) & ~15));
                    const rh = Math.max(320, Math.min(3840, Math.round(stage.clientHeight - 16) & ~15));
                    send({ type: 'resize', width: rw, height: rh });
                  };
                  btnReconnect.onclick = () => {
                    closedByUser = false;
                    try { ws?.close(); } catch {}
                    connect();
                  };
                  btnFull.onclick = () => {
                    if (!document.fullscreenElement) document.documentElement.requestFullscreen?.();
                    else document.exitFullscreen?.();
                  };

                  window.addEventListener('beforeunload', () => {
                    closedByUser = true;
                    try { ws?.close(); } catch {}
                  });
                  connect();
                })();
              </script>
            </body>
            </html>
            """;
    }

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
        bool noStore = false)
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
