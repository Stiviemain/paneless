using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Paneless.Core;

/// <summary>Direct bridge to <c>scrcpy-server</c> over ADB forward TCP sockets (video H.264, audio Opus, control input),
/// used to stream a device screen, second screen, or remote app into a local browser tab without opening a desktop window.</summary>
public sealed class ScrcpyStreamSession : IAsyncDisposable
{
    static readonly SemaphoreSlim PushLock = new(1, 1);
    static string? _cachedServerVersion;

    readonly AdbClient _adb;
    readonly Process _serverProcess;
    readonly int _localPort;
    readonly TcpClient _videoClient;
    readonly TcpClient? _audioClient;
    readonly TcpClient _controlClient;
    readonly NetworkStream _videoStream;
    readonly NetworkStream? _audioStream;
    readonly NetworkStream _controlStream;
    readonly SemaphoreSlim _controlLock = new(1, 1);
    readonly CancellationTokenSource _cts = new();
    readonly StringBuilder _serverLog = new();
    int _started;
    int _disposed;

    ScrcpyStreamSession(
        string serial,
        AdbClient adb,
        Process serverProcess,
        int localPort,
        TcpClient videoClient,
        TcpClient? audioClient,
        TcpClient controlClient)
    {
        Serial = serial;
        _adb = adb;
        _serverProcess = serverProcess;
        _localPort = localPort;
        _videoClient = videoClient;
        _audioClient = audioClient;
        _controlClient = controlClient;
        _videoStream = videoClient.GetStream();
        _audioStream = audioClient?.GetStream();
        _controlStream = controlClient.GetStream();
    }

    public string Serial { get; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public bool HasAudio { get; private set; }

    public event Action<int, int>? SessionMetaReceived;
    public event Action<bool, bool, long, byte[]>? VideoPacketReceived;
    public event Action<bool, long, byte[]>? AudioPacketReceived;
    public event Action<string?>? ClipboardReceived;
    public event Action<string?>? Closed;

    public static string? FindServerJar(ToolPaths tools)
    {
        var dir = Path.GetDirectoryName(tools.Scrcpy);
        if (!string.IsNullOrEmpty(dir))
        {
            foreach (var name in new[] { "scrcpy-server", "scrcpy-server.jar" })
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        }
        foreach (var candidate in new[] { "/usr/share/scrcpy/scrcpy-server", "/usr/local/share/scrcpy/scrcpy-server", "/opt/homebrew/share/scrcpy/scrcpy-server" })
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static async Task<string> DetectServerVersionAsync(ToolPaths tools, CancellationToken ct = default)
    {
        if (_cachedServerVersion != null) return _cachedServerVersion;
        try
        {
            var res = await ProcessRunner.RunAsync(tools.Scrcpy, ["--version"], TimeSpan.FromSeconds(4), ct: ct);
            if (res.Ok)
            {
                var first = res.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
                var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Equals("scrcpy", StringComparison.OrdinalIgnoreCase))
                {
                    _cachedServerVersion = parts[1].Trim();
                    return _cachedServerVersion;
                }
            }
        }
        catch { }
        return ScrcpyProtocol.DefaultServerVersion;
    }

    static async Task EnsureServerPushedAsync(AdbClient adb, string serial, string localServerPath, CancellationToken ct)
    {
        var expectedSize = new FileInfo(localServerPath).Length;
        await PushLock.WaitAsync(ct);
        try
        {
            // scrcpy-server deletes its own jar via cleanup=true on launch, so verify live presence + exact byte size on the device.
            var probe = await adb.ShellAsync(
                serial,
                $"wc -c < {DeviceFileOps.ShellQuote(ScrcpyProtocol.RemoteServerJarPath)} 2>/dev/null",
                TimeSpan.FromSeconds(5));
            if (probe.Ok && long.TryParse(probe.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remoteSize)
                && remoteSize == expectedSize)
                return;

            var res = await adb.RunAsync(TimeSpan.FromSeconds(20), "-s", serial, "push", localServerPath, ScrcpyProtocol.RemoteServerJarPath);
            if (!res.Ok)
                throw new InvalidOperationException(res.LastLine.Length > 0 ? res.LastLine : Text.T("Couldn't push scrcpy-server to the device."));
        }
        finally
        {
            PushLock.Release();
        }
    }

    static int PickFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    /// <summary>Starts <c>scrcpy-server</c> on <paramref name="serial"/>, connects video/audio/control sockets,
    /// optionally launches <paramref name="startPackage"/>, and returns a live session ready for streaming.</summary>
    public static async Task<ScrcpyStreamSession> StartAsync(
        ToolPaths tools,
        AdbClient adb,
        string serial,
        ScrcpyServerLaunchOptions options,
        string? startPackage = null,
        bool screenOff = false,
        CancellationToken ct = default)
    {
        var serverJar = FindServerJar(tools)
                        ?? throw new FileNotFoundException(Text.T("scrcpy-server was not found next to scrcpy."));
        var version = await DetectServerVersionAsync(tools, ct);
        await EnsureServerPushedAsync(adb, serial, serverJar, ct);

        var scid = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var opts = options with { Scid = scid, ServerVersion = version };
        var localPort = PickFreeLoopbackPort();
        var abstractSocket = $"localabstract:scrcpy_{(scid & 0x7FFF_FFFFu):x8}";

        var fwd = await adb.RunAsync(TimeSpan.FromSeconds(6), "-s", serial, "forward", $"tcp:{localPort}", abstractSocket);
        if (!fwd.Ok)
            throw new InvalidOperationException(fwd.LastLine.Length > 0 ? fwd.LastLine : Text.T("Couldn't forward scrcpy socket."));

        var shellCmd = ScrcpyProtocol.BuildServerLaunchCommand(opts);
        var psi = new ProcessStartInfo(adb.AdbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("shell");
        psi.ArgumentList.Add(shellCmd);

        var proc = new Process { StartInfo = psi };
        TcpClient? videoClient = null;
        TcpClient? audioClient = null;
        TcpClient? controlClient = null;

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException(Text.T("Couldn't start scrcpy-server on the device."));

            var logBuf = new StringBuilder();
            void AppendLog(string? line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (logBuf) { if (logBuf.Length < 4096) logBuf.AppendLine(line.Trim()); }
            }
            proc.OutputDataReceived += (_, e) => AppendLog(e.Data);
            proc.ErrorDataReceived += (_, e) => AppendLog(e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            videoClient = await ConnectVideoWithDummyRetryAsync(localPort, proc, logBuf, ct);

            if (opts.Audio)
            {
                audioClient = new TcpClient { NoDelay = true };
                await audioClient.ConnectAsync(IPAddress.Loopback, localPort, ct);
            }

            controlClient = new TcpClient { NoDelay = true };
            await controlClient.ConnectAsync(IPAddress.Loopback, localPort, ct);

            var session = new ScrcpyStreamSession(serial, adb, proc, localPort, videoClient, audioClient, controlClient);
            lock (logBuf) session._serverLog.Append(logBuf);

            // Read 4-byte video codec ID header (scrcpy 5.0.1 send_stream_meta=true, send_device_meta=false).
            var codecBuf = new byte[4];
            if (!await ReadExactOrEofAsync(session._videoStream, codecBuf, ct))
            {
                string diag;
                lock (logBuf) diag = logBuf.ToString().Trim();
                throw new IOException(diag.Length > 0 ? diag : Text.T("Video stream closed during handshake."));
            }
            var videoCodecId = BinaryPrimitives.ReadInt32BigEndian(codecBuf);
            if (videoCodecId is 0 or 1)
                throw new InvalidOperationException(Text.T("Device rejected the video stream."));

            if (session._audioStream != null)
            {
                if (await ReadExactOrEofAsync(session._audioStream, codecBuf, ct))
                {
                    var audioCodecId = BinaryPrimitives.ReadInt32BigEndian(codecBuf);
                    session.HasAudio = audioCodecId > 1;
                }
            }

            if (!string.IsNullOrWhiteSpace(startPackage))
                await session.SendControlAsync(ScrcpyProtocol.EncodeStartApp(startPackage.Trim()), ct);

            if (screenOff)
                await session.SendControlAsync(ScrcpyProtocol.EncodeSetDisplayPower(false), ct);

            return session;
        }
        catch
        {
            videoClient?.Dispose();
            audioClient?.Dispose();
            controlClient?.Dispose();
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            _ = adb.RunAsync(TimeSpan.FromSeconds(3), "-s", serial, "forward", "--remove", $"tcp:{localPort}");
            throw;
        }
    }

    static async Task<TcpClient> ConnectVideoWithDummyRetryAsync(int localPort, Process serverProc, StringBuilder logBuf, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 12000;
        var dummy = new byte[1];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (serverProc.HasExited)
            {
                await Task.Delay(80, ct);
                string diag;
                lock (logBuf) diag = logBuf.ToString().Trim();
                throw new InvalidOperationException(diag.Length > 0
                    ? diag
                    : Text.T("Couldn't connect to scrcpy-server on the device."));
            }

            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, localPort, ct);
                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter(4000);
                var n = await client.GetStream().ReadAsync(dummy.AsMemory(0, 1), stepCts.Token);
                if (n == 1)
                    return client;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { }
            catch (IOException) { }

            client.Dispose();
            if (serverProc.HasExited || Environment.TickCount64 >= deadline)
            {
                await Task.Delay(80, ct);
                string diag;
                lock (logBuf) diag = logBuf.ToString().Trim();
                throw new InvalidOperationException(diag.Length > 0
                    ? diag
                    : Text.T("Couldn't connect to scrcpy-server on the device."));
            }
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Starts reading video, audio, and control streams after the caller has attached event handlers.</summary>
    public void StartStreaming()
    {
        if (_disposed != 0 || Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(() => ReadVideoLoopAsync(_cts.Token), CancellationToken.None);
        if (HasAudio && _audioStream != null)
            _ = Task.Run(() => ReadAudioLoopAsync(_cts.Token), CancellationToken.None);
        _ = Task.Run(() => ReadControlLoopAsync(_cts.Token), CancellationToken.None);
    }

    async Task ReadVideoLoopAsync(CancellationToken ct)
    {
        string? closeReason = null;
        var header = new byte[12];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(_videoStream, header, ct))
                    break;
                var info = ScrcpyProtocol.ParseVideoHeader12(header);
                if (info.IsSessionMeta)
                {
                    if (info.Width > 0 && info.Height > 0)
                    {
                        VideoWidth = info.Width;
                        VideoHeight = info.Height;
                        SessionMetaReceived?.Invoke(info.Width, info.Height);
                    }
                    continue;
                }
                var payload = info.PayloadSize == 0 ? [] : new byte[info.PayloadSize];
                if (info.PayloadSize > 0 && !await ReadExactOrEofAsync(_videoStream, payload, ct))
                    break;
                VideoPacketReceived?.Invoke(info.IsConfig, info.IsKeyFrame, info.PtsUs, payload);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { closeReason = ex.Message; }
        finally
        {
            if (_disposed == 0) Closed?.Invoke(closeReason);
        }
    }

    async Task ReadAudioLoopAsync(CancellationToken ct)
    {
        var header = new byte[12];
        try
        {
            while (!ct.IsCancellationRequested && _audioStream != null)
            {
                if (!await ReadExactOrEofAsync(_audioStream, header, ct))
                    break;
                var info = ScrcpyProtocol.ParseVideoHeader12(header);
                if (info.IsSessionMeta || info.PayloadSize <= 0) continue;
                var payload = new byte[info.PayloadSize];
                if (!await ReadExactOrEofAsync(_audioStream, payload, ct))
                    break;
                AudioPacketReceived?.Invoke(info.IsConfig, info.PtsUs, payload);
            }
        }
        catch { }
    }

    async Task ReadControlLoopAsync(CancellationToken ct)
    {
        var typeBuf = new byte[1];
        var lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactOrEofAsync(_controlStream, typeBuf, ct))
                    break;
                switch (typeBuf[0])
                {
                    case 0: // TYPE_CLIPBOARD: i32 len + UTF-8
                        if (!await ReadExactOrEofAsync(_controlStream, lenBuf, ct)) return;
                        var clipLen = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
                        if (clipLen < 0 || clipLen > 262_144) return;
                        var clipBytes = clipLen == 0 ? [] : new byte[clipLen];
                        if (clipLen > 0 && !await ReadExactOrEofAsync(_controlStream, clipBytes, ct)) return;
                        ClipboardReceived?.Invoke(Encoding.UTF8.GetString(clipBytes));
                        break;
                    case 1: // TYPE_ACK_CLIPBOARD: i64 seq
                        var seqBuf = new byte[8];
                        if (!await ReadExactOrEofAsync(_controlStream, seqBuf, ct)) return;
                        break;
                    case 2: // TYPE_UHID_OUTPUT: u16 id + u16 size + bytes
                        var hdr = new byte[4];
                        if (!await ReadExactOrEofAsync(_controlStream, hdr, ct)) return;
                        var uhidLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2));
                        if (uhidLen > 0)
                        {
                            var skip = new byte[uhidLen];
                            if (!await ReadExactOrEofAsync(_controlStream, skip, ct)) return;
                        }
                        break;
                    default:
                        return;
                }
            }
        }
        catch { }
    }

    public async Task SendControlAsync(byte[] message, CancellationToken ct = default)
    {
        if (_disposed != 0 || message.Length == 0) return;
        await _controlLock.WaitAsync(ct);
        try
        {
            if (_disposed != 0) return;
            await _controlStream.WriteAsync(message, ct);
        }
        finally
        {
            _controlLock.Release();
        }
    }

    static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buf, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(offset), ct);
            if (n == 0) return false;
            offset += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _videoClient.Dispose(); } catch { }
        try { _audioClient?.Dispose(); } catch { }
        try { _controlClient.Dispose(); } catch { }
        try { if (!_serverProcess.HasExited) _serverProcess.Kill(entireProcessTree: true); } catch { }
        try { _serverProcess.Dispose(); } catch { }
        try { await _adb.RunAsync(TimeSpan.FromSeconds(3), "-s", Serial, "forward", "--remove", $"tcp:{_localPort}"); } catch { }
        _cts.Dispose();
        _controlLock.Dispose();
    }
}
