using System.Buffers.Binary;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Paneless.App.Localization;
using Paneless.Core;

namespace Paneless.App.Services;

public sealed partial class BrowserBridgeServer
{
    static bool FixedTimeTokenEquals(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided)) return false;
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    async Task<bool> HandleWebSocketUpgradeAsync(TcpClient tcp, NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        if (!req.Query.TryGetValue("token", out var token) || !FixedTimeTokenEquals(token, _wsToken)
            || !req.Headers.TryGetValue("origin", out var origin) || !IsAllowedOrigin(origin))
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

            scrcpy = await ScrcpyStreamSession.StartAsync(_s.Tools, _s.Adb, serial, launchOpts, startPkg, screenOff, ct, startUserId: remoteApp?.UserId ?? 0);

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

}
