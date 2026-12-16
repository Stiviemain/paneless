using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Paneless.Core;

public sealed class KnownDevice
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public string Type { get; set; } = "";
}

/// <summary>Defaults for every device (settings.json). Devices and groups can override them (see DeviceProfile).</summary>
public sealed class AppSettings
{
    public bool ScreenOff { get; set; }
    public bool Audio { get; set; } = true;
    public bool OnTop { get; set; }
    public bool KeepAwake { get; set; } = true;
    public bool LockOnClose { get; set; }
    /// <summary>Keep second screens and app windows showing while the device is locked (scrcpy --keep-active).</summary>
    public bool KeepScreensOn { get; set; } = true;
    public string MaxSize { get; set; } = "1920 px";

    public string VideoCodec { get; set; } = "h264";
    public int BitrateMbps { get; set; } = 8;
    public int MaxFps { get; set; }
    public string PushTarget { get; set; } = "/sdcard/Download/";
    /// <summary>Connect to devices that were paired before as soon as they show up on the network.</summary>
    public bool AutoConnect { get; set; } = true;
    /// <summary>Disconnect idle Wi-Fi devices after 5 minutes when Paneless is minimized or in the notification area,
    /// and reconnect automatically as soon as Paneless is opened or a shortcut/action uses the device.</summary>
    public bool DisconnectInBackground { get; set; } = true;
    /// <summary>Closing the window keeps Paneless running in the notification area.</summary>
    public bool CloseToTray { get; set; }
    /// <summary>Extra Velopack update feed (a web address or folder). Empty = the GitHub releases of Paneless.</summary>
    public string UpdateSource { get; set; } = "";
    /// <summary>Look for a new version at start-up and every few hours.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Also offer beta versions.</summary>
    public bool BetaUpdates { get; set; } = true;
    /// <summary>"" = Windows' language, or "en", "de", "fr".</summary>
    public string Language { get; set; } = "";
    /// <summary>"" = system default, or "light", "dark".</summary>
    public string Theme { get; set; } = "";
    /// <summary>Let Claude (Claude Desktop / Claude Code) use Paneless through MCP.</summary>
    public bool AssistantsEnabled { get; set; }
    /// <summary>What Claude may do on devices without a setting of their own.</summary>
    public AssistantAccess AssistantDefaultAccess { get; set; } = AssistantAccess.Read;
    /// <summary>Ask in Paneless before Claude changes anything (taps, installs, commands).</summary>
    public bool AssistantConfirm { get; set; } = true;
    /// <summary>Live wall: seconds between pictures.</summary>
    public int WallSeconds { get; set; } = 5;
    /// <summary>Live wall: order, sizes and hidden devices.</summary>
    public WallLayout Wall { get; set; } = new();
    /// <summary>Sync text clipboard two-way between this PC and connected devices (even without a mirror open).</summary>
    public bool ClipboardSync { get; set; }
    /// <summary>Automatically copy newly taken photos and screenshots from connected devices to Documents\Paneless\Media.</summary>
    public bool AutoDownloadMedia { get; set; }
    /// <summary>Opt-in: watch notifications via on-device accessibility to preview and auto-copy 2FA verification codes.</summary>
    public bool AutoCopyOtp { get; set; }
    /// <summary>Whether the first-run setup guide has been completed or skipped.</summary>
    public bool OnboardingCompleted { get; set; }
    /// <summary>Keep the localhost HTTP/WebSocket browser bridge ready while Paneless runs so saved bookmarks work anytime.</summary>
    public bool BrowserServerKeepReady { get; set; }
    /// <summary>Fixed localhost port for browser tabs and saved bookmarks (default 47831).</summary>
    public int BrowserServerPort { get; set; } = 47831;
    /// <summary>Sort mode for the Remote apps list ("custom", "name", "name-desc", "device", or "profile").</summary>
    public string RemoteAppsSort { get; set; } = RemoteAppSorter.Custom;
}

public sealed class UnlockEntry
{
    /// <summary>Windows: the DPAPI-encrypted code (hex, as PowerShell's ConvertFrom-SecureString). macOS/Linux: a marker; the code is in the OS keychain.</summary>
    public string? Secret { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>Small JSON files in the data folder, written atomically.</summary>
public static class JsonFile
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    static readonly ConcurrentDictionary<string, object> FileLocks = new(StringComparer.OrdinalIgnoreCase);

    static object LockFor(string path) => FileLocks.GetOrAdd(Path.GetFullPath(path), _ => new object());

    public static T Load<T>(string name) where T : new()
    {
        var path = Path.Combine(AppPaths.DataDir, name);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return new T();
                // ReadAllText also copes with a byte-order mark (e.g. a file saved by PowerShell or Notepad).
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
            }
            catch (JsonException ex)
            {
                PreserveCorruptFile(path, ex);
                return new T();
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(25 * (attempt + 1));
            }
            catch
            {
                return new T();
            }
        }
        return new T();
    }

    static void PreserveCorruptFile(string path, Exception ex)
    {
        try
        {
            if (File.Exists(path))
            {
                var backup = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
                File.Move(path, backup, overwrite: true);
            }
        }
        catch { }
        try
        {
            AppPaths.EnsurePrivateDirectory(AppPaths.LogDir);
            File.AppendAllText(Path.Combine(AppPaths.LogDir, "errors.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Backed up corrupt settings file '{Path.GetFileName(path)}': {ex.Message}{Environment.NewLine}");
        }
        catch { }
    }

    public static void Save<T>(string name, T value)
    {
        AppPaths.EnsurePrivateDirectory(AppPaths.DataDir);
        var path = Path.Combine(AppPaths.DataDir, name);
        var json = JsonSerializer.Serialize(value, Options);
        lock (LockFor(path))
        {
            var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
    }
}

public sealed class DataStore
{
    readonly bool _persist;

    public DataStore() : this(load: true, persist: true) { }

    /// <summary>For isolated tests: starts empty in memory and never touches the data folder.</summary>
    public DataStore(bool load, bool persist)
    {
        _persist = persist;
        Known = load ? JsonFile.Load<Dictionary<string, KnownDevice>>("known-devices.json") : new();
        Settings = load ? JsonFile.Load<AppSettings>("settings.json") : new();
        Unlock = load ? JsonFile.Load<Dictionary<string, UnlockEntry>>("unlock-codes.json") : new();
    }

    public Dictionary<string, KnownDevice> Known { get; }
    public AppSettings Settings { get; }
    public Dictionary<string, UnlockEntry> Unlock { get; }

    public void SaveKnown() { if (_persist) JsonFile.Save("known-devices.json", Known); }
    public void SaveSettings() { if (_persist) JsonFile.Save("settings.json", Settings); }
    public void SaveUnlock() { if (_persist) JsonFile.Save("unlock-codes.json", Unlock); }
}
