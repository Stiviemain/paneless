using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Paneless.Core;

/// <summary>Server launch arguments for <c>com.genymobile.scrcpy.Server</c> (scrcpy 5.0.1+).</summary>
public sealed record ScrcpyServerLaunchOptions(
    uint Scid,
    int VideoBitRate = 8_000_000,
    int MaxFps = 0,
    int? MaxSize = null,
    bool Audio = false,
    (int Width, int Height, int Dpi)? NewDisplay = null,
    bool PcKeyboardOnly = false,
    bool KeepActive = true,
    bool FlexDisplay = true,
    string ServerVersion = ScrcpyProtocol.DefaultServerVersion,
    string RemoteServerJarPath = ScrcpyProtocol.RemoteServerJarPath);

/// <summary>Parsed 12-byte scrcpy stream frame header (or session metadata marker).</summary>
public readonly record struct ScrcpyPacketHeader(
    bool IsSessionMeta,
    bool IsConfig,
    bool IsKeyFrame,
    long PtsUs,
    int Width,
    int Height,
    int PayloadSize);

/// <summary>Pure scrcpy 5.0.1 wire protocol helpers: server command line, stream meta/frame headers, and big-endian control messages.</summary>
public static class ScrcpyProtocol
{
    public const string DefaultServerVersion = "5.0.1";
    public const string RemoteServerJarPath = "/data/local/tmp/paneless-scrcpy-server.jar";
    public const int MaxVideoPacketBytes = 16 * 1024 * 1024;
    public const int MaxAudioPacketBytes = 1 * 1024 * 1024;

    public static bool IsValidServerVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 32) return false;
        var parts = version.Split('.');
        if (parts.Length < 2) return false;
        foreach (var p in parts)
        {
            if (p.Length == 0) return false;
            foreach (var c in p) if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    public const int CodecIdH264 = 0x68323634;
    public const int CodecIdOpus = 0x6f707573;

    public const ulong PacketFlagSession = 1UL << 63;
    public const ulong PacketFlagConfig = 1UL << 62;
    public const ulong PacketFlagKeyFrame = 1UL << 61;
    public const ulong PtsMask = 0x1FFF_FFFF_FFFF_FFFFUL;

    // ControlMessage types (verified against scrcpy-server 5.0.1 classes.dex)
    public const byte TypeInjectKeycode = 0;
    public const byte TypeInjectText = 1;
    public const byte TypeInjectTouchEvent = 2;
    public const byte TypeInjectScrollEvent = 3;
    public const byte TypeBackOrScreenOn = 4;
    public const byte TypeExpandNotificationPanel = 5;
    public const byte TypeExpandSettingsPanel = 6;
    public const byte TypeCollapsePanels = 7;
    public const byte TypeGetClipboard = 8;
    public const byte TypeSetClipboard = 9;
    public const byte TypeSetDisplayPower = 10;
    public const byte TypeRotateDevice = 11;
    public const byte TypeStartApp = 16;
    public const byte TypeResetVideo = 17;
    public const byte TypeResizeDisplay = 21;

    /// <summary>Builds the exact POSIX shell command to launch <c>scrcpy-server</c> via <c>app_process</c>.</summary>
    public static string BuildServerLaunchCommand(ScrcpyServerLaunchOptions o)
    {
        if (!IsValidServerVersion(o.ServerVersion))
            throw new ArgumentException("Invalid scrcpy server version.", nameof(o));
        if (string.IsNullOrWhiteSpace(o.RemoteServerJarPath)
            || o.RemoteServerJarPath.Any(ch => char.IsWhiteSpace(ch) || ch is '\'' or '"' or ';' or '&' or '|' or '$' or '`'))
            throw new ArgumentException("Invalid remote scrcpy server jar path.", nameof(o));
        var scidHex = (o.Scid & 0x7FFF_FFFFu).ToString("x8", CultureInfo.InvariantCulture);
        var parts = new List<string>
        {
            $"CLASSPATH={o.RemoteServerJarPath}",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            o.ServerVersion,
            $"scid={scidHex}",
            "tunnel_forward=true",
            "video=true",
            "video_codec=h264",
            $"video_bit_rate={Math.Clamp(o.VideoBitRate, 500_000, 200_000_000)}",
            o.Audio ? "audio=true" : "audio=false",
        };
        if (o.Audio)
            parts.Add("audio_codec=opus");
        parts.Add("control=true");
        parts.Add("send_device_meta=false");
        parts.Add("send_stream_meta=true");
        parts.Add("send_frame_meta=true");
        parts.Add("send_dummy_byte=true");
        parts.Add("cleanup=true");
        parts.Add("power_on=true");
        parts.Add("power_off_on_close=false");
        parts.Add("clipboard_autosync=false");

        if (o.MaxFps > 0)
            parts.Add($"max_fps={Math.Clamp(o.MaxFps, 1, 240)}");
        if (o.MaxSize is { } maxSize && maxSize >= 128 && o.NewDisplay == null)
            parts.Add($"max_size={Math.Clamp(maxSize, 128, 4096)}");

        if (o.NewDisplay is { } nd)
        {
            var w = Math.Max(320, nd.Width & ~15);
            var h = Math.Max(320, nd.Height & ~15);
            var dpi = Math.Clamp(nd.Dpi, 120, 480);
            parts.Add($"new_display={w}x{h}/{dpi}");
            parts.Add("vd_system_decorations=false");
            if (o.FlexDisplay) parts.Add("flex_display=true");
            if (o.PcKeyboardOnly) parts.Add("display_ime_policy=hide");
            if (o.KeepActive) parts.Add("keep_active=true");
        }
        else if (o.KeepActive)
        {
            parts.Add("stay_awake=true");
        }

        return string.Join(' ', parts);
    }

    /// <summary>Parses a 12-byte big-endian scrcpy 5.0.1 frame or session metadata header.</summary>
    public static ScrcpyPacketHeader ParseVideoHeader12(ReadOnlySpan<byte> header12)
    {
        if (header12.Length < 12)
            throw new ArgumentException("Expected at least 12 bytes.", nameof(header12));

        var ptsFlags = BinaryPrimitives.ReadUInt64BigEndian(header12[..8]);
        var word3 = BinaryPrimitives.ReadInt32BigEndian(header12[8..12]);

        if ((ptsFlags & PacketFlagSession) != 0)
        {
            var width = (int)(ptsFlags & 0xFFFF_FFFFUL);
            var height = word3;
            return new ScrcpyPacketHeader(
                IsSessionMeta: true,
                IsConfig: false,
                IsKeyFrame: false,
                PtsUs: 0,
                Width: Math.Max(0, width),
                Height: Math.Max(0, height),
                PayloadSize: 0);
        }

        if (word3 < 0)
            throw new InvalidDataException($"Negative scrcpy packet length: {word3}");

        var isConfig = (ptsFlags & PacketFlagConfig) != 0;
        var isKeyFrame = (ptsFlags & PacketFlagKeyFrame) != 0;
        var ptsUs = (long)(ptsFlags & PtsMask);
        return new ScrcpyPacketHeader(
            IsSessionMeta: false,
            IsConfig: isConfig,
            IsKeyFrame: isKeyFrame,
            PtsUs: ptsUs,
            Width: 0,
            Height: 0,
            PayloadSize: word3);
    }

    public static byte[] EncodeInjectKeycode(byte action, int keycode, int repeat, int metastate)
    {
        var buf = new byte[14];
        buf[0] = TypeInjectKeycode;
        buf[1] = action;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(2, 4), keycode);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(6, 4), repeat);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), metastate);
        return buf;
    }

    public static byte[] EncodeInjectText(string text)
    {
        var bytes = Utf8Bounded(text ?? "", 300);
        var buf = new byte[5 + bytes.Length];
        buf[0] = TypeInjectText;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), bytes.Length);
        bytes.CopyTo(buf, 5);
        return buf;
    }

    public static byte[] EncodeInjectTouch(
        byte action,
        long pointerId,
        int x,
        int y,
        ushort screenWidth,
        ushort screenHeight,
        ushort pressure,
        int actionButton,
        int buttons)
    {
        var buf = new byte[32];
        buf[0] = TypeInjectTouchEvent;
        buf[1] = action;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(2, 8), pointerId);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(14, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(18, 2), screenWidth);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), screenHeight);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), pressure);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(24, 4), actionButton);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(28, 4), buttons);
        return buf;
    }

    public static byte[] EncodeInjectScroll(
        int x,
        int y,
        ushort screenWidth,
        ushort screenHeight,
        float hScroll,
        float vScroll,
        int buttons)
    {
        var hFixed = (short)Math.Clamp((int)MathF.Round(Math.Clamp(hScroll, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);
        var vFixed = (short)Math.Clamp((int)MathF.Round(Math.Clamp(vScroll, -1f, 1f) * 32767f), short.MinValue, short.MaxValue);
        var buf = new byte[21];
        buf[0] = TypeInjectScrollEvent;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(1, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(5, 4), y);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(9, 2), screenWidth);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(11, 2), screenHeight);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(13, 2), hFixed);
        BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(15, 2), vFixed);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(17, 4), buttons);
        return buf;
    }

    public static byte[] EncodeBackOrScreenOn(byte action) => [TypeBackOrScreenOn, action];

    public static byte[] EncodeSimpleCommand(byte type) => [type];

    public static byte[] EncodeSetClipboard(long sequence, bool paste, string text)
    {
        var bytes = Utf8Bounded(text ?? "", 260_000);
        var buf = new byte[14 + bytes.Length];
        buf[0] = TypeSetClipboard;
        BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan(1, 8), sequence);
        buf[9] = paste ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(10, 4), bytes.Length);
        bytes.CopyTo(buf, 14);
        return buf;
    }

    public static byte[] EncodeSetDisplayPower(bool on) => [TypeSetDisplayPower, on ? (byte)1 : (byte)0];

    /// <summary>Encodes <c>TYPE_START_APP</c> (scrcpy 5.0.1 uses a 1-byte unsigned UTF-8 length prefix).</summary>
    public static byte[] EncodeStartApp(string packageName)
    {
        var bytes = Utf8Bounded(packageName ?? "", 255);
        var buf = new byte[2 + bytes.Length];
        buf[0] = TypeStartApp;
        buf[1] = (byte)bytes.Length;
        bytes.CopyTo(buf, 2);
        return buf;
    }

    public static byte[] EncodeResetVideo() => [TypeResetVideo];

    public static byte[] EncodeResizeDisplay(int width, int height)
    {
        var w = (ushort)Math.Clamp(width & ~15, 320, 3840);
        var h = (ushort)Math.Clamp(height & ~15, 320, 3840);
        var buf = new byte[5];
        buf[0] = TypeResizeDisplay;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), w);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), h);
        return buf;
    }

    static byte[] Utf8Bounded(string value, int maxBytes)
    {
        if (value.Length == 0 || maxBytes <= 0) return [];
        var full = Encoding.UTF8.GetBytes(value);
        if (full.Length <= maxBytes) return full;
        // Trim cleanly at a rune boundary so multi-byte UTF-8 characters are never split.
        var len = maxBytes;
        while (len > 0 && (full[len] & 0b1100_0000) == 0b1000_0000)
            len--;
        return full[..len];
    }
}
