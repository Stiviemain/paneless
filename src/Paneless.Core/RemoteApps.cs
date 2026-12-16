using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Paneless.Core;

/// <summary>An Android app you use like a Windows program: it opens in a window of its own (a separate virtual
/// screen of the device), can have its own shortcut, and remembers its window.</summary>
public sealed class RemoteApp
{
    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        foreach (var c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        }
        return true;
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    /// <summary>The device's id (its serial number), so it survives IP and port changes.</summary>
    public string DeviceId { get; set; } = "";
    public string Package { get; set; } = "";
    /// <summary>Android user/profile id (0 = personal/primary, >0 = work profile, Shelter, clone, private space).</summary>
    public int UserId { get; set; }
    /// <summary>Display name of the Android profile (e.g. "Work profile", "Shelter"), empty for personal user 0.</summary>
    public string ProfileName { get; set; } = "";
    /// <summary>Profile kind reported by Android ("personal", "work", "clone", "private", "profile").</summary>
    public string ProfileKind { get; set; } = "";
    [JsonIgnore]
    public bool IsSecondaryProfile => UserId > 0;
    /// <summary>What it's called in Paneless, its window and its shortcut.</summary>
    public string Name { get; set; } = "";
    /// <summary>"phone" (tall), "tablet" (wide) or "custom".</summary>
    public string Shape { get; set; } = "phone";
    public int CustomWidth { get; set; } = 1080;
    public int CustomHeight { get; set; } = 1920;
    /// <summary>UI scale in percent (e.g. 65, 75, 85, 100, 125, 150). Lower lowers DPI so more fits without scrolling.</summary>
    public int ScalePercent { get; set; } = 100;
    public bool ShowToolbar { get; set; }
    /// <summary>Hide Android's on-screen keyboard in the window: type with the PC's keyboard.</summary>
    public bool PcKeyboardOnly { get; set; } = true;
    public bool OnTop { get; set; }
    /// <summary>Keep the device's own screen off while the app is open.</summary>
    public bool ScreenOff { get; set; } = true;
    /// <summary>Play audio on this PC (true) or keep it on the device (false, --no-audio).</summary>
    public bool Audio { get; set; }
    /// <summary>Open by default as a tab in the PC's web browser (true) instead of a native desktop window (false).</summary>
    public bool OpenInBrowser { get; set; }
    /// <summary>Where the window was last (screen pixels, inside its frame); null until it was open once.</summary>
    public WindowPlace? Window { get; set; }
    /// <summary>Shortcut files Paneless made for it (to update or delete them later).</summary>
    public List<string> Shortcuts { get; set; } = [];

    /// <summary>The size of the virtual screen the app gets (it follows the window once open).</summary>
    public (int W, int H) DisplaySize() => Shape switch
    {
        "tablet" => (1920, 1200),
        "custom" => (Math.Clamp(CustomWidth, 320, 3840), Math.Clamp(CustomHeight, 320, 3840)),
        _ => (1080, 1920),
    };

    /// <summary>Scales <paramref name="targetW"/>×<paramref name="targetH"/> down proportionally if needed so it fits
    /// inside <paramref name="maxW"/>×<paramref name="maxH"/>, keeping both sides 16-pixel aligned (video-encoder-friendly)
    /// and at least 320 px.</summary>
    public static (int W, int H) FitToArea(int targetW, int targetH, int maxW, int maxH)
    {
        int limW = Math.Max(320, maxW), limH = Math.Max(320, maxH);
        double fit = Math.Min(1.0, Math.Min((double)limW / targetW, (double)limH / targetH));
        int w = Math.Max(320, ((int)Math.Round(targetW * fit)) & ~15);
        int h = Math.Max(320, ((int)Math.Round(targetH * fit)) & ~15);
        return (w, h);
    }

    /// <summary>Natural display density (DPI) for a virtual screen of <paramref name="w"/>×<paramref name="h"/> pixels:
    /// scrcpy defaults virtual displays to 160 dpi, which makes 1080×1920 look like a giant 1080dp desktop monitor
    /// (tiny UI, and triggers FREEFORM floating windows on tablets). Scaling around ~412 dp for portrait windows and
    /// ~800 dp for landscape tablet windows (interpolated smoothly across aspect ratios for custom/tablet windows),
    /// multiplied by <see cref="ScalePercent"/>, keeps layouts crisp down to Android's 120 dpi floor.</summary>
    public int DisplayDpi(int w, int h)
    {
        var shortSide = Math.Min(w, h);
        double targetDp;
        int maxDpi;
        if (Shape == "phone")
        {
            targetDp = 412.0;
            maxDpi = 480;
        }
        else
        {
            var aspect = (double)w / Math.Max(1, h);
            var t = Math.Clamp((aspect - 0.75) / 0.60, 0.0, 1.0);
            targetDp = 412.0 + t * (800.0 - 412.0);
            maxDpi = t >= 0.5 ? 360 : 480;
        }
        var scale = (ScalePercent is >= 50 and <= 200 ? ScalePercent : 100) / 100.0;
        var raw = (int)Math.Round(shortSide * 160.0 / targetDp * scale);
        return Math.Clamp((raw / 20) * 20, 120, maxDpi);
    }

    /// <summary>The scrcpy options for this app's window (after "-s serial").</summary>
    public List<string> ScrcpyArgs(string title, MirrorOptions quality, bool embedded = false, (int MaxW, int MaxH)? maxClientArea = null)
    {
        var hasSaved = !embedded && Window is { W: > 100, H: > 100 };
        var (rawW, rawH) = hasSaved && Window is { } place
            ? (Math.Clamp(place.W, 320, 3840), Math.Clamp(place.H, 320, 3840))
            : DisplaySize();
        if (!embedded && maxClientArea is { MaxW: >= 320, MaxH: >= 320 } lim
            && (!hasSaved || rawW > lim.MaxW || rawH > lim.MaxH))
        {
            (rawW, rawH) = FitToArea(rawW, rawH, lim.MaxW, lim.MaxH);
        }
        int w = Math.Max(320, rawW & ~15);
        int h = Math.Max(320, rawH & ~15);
        var dpi = DisplayDpi(w, h);
        // Standalone windows use --flex-display so dragging the window border adapts the virtual display.
        // Embedded tabs (e.g. RDM) are much wider than a phone, so omit --flex-display and let --render-fit=letterbox
        // preserve the configured phone/tablet/custom shape crisply centered inside the tab.
        var args = new List<string> { "--window-title", title, $"--new-display={w}x{h}/{dpi}", "--render-fit=letterbox" };
        // scrcpy's --start-app only launches user 0; secondary profiles are launched by Paneless via `am start --user` once the virtual display exists.
        if (UserId <= 0) args.Add("--start-app=" + Package);
        args.Add("--no-vd-system-decorations");
        if (!Audio) args.Add("--no-audio");
        if (embedded) args.Add("--window-borderless");
        else args.Add("--flex-display");
        if (PcKeyboardOnly) args.Add("--display-ime-policy=hide");
        args.Add("--video-codec=" + quality.VideoCodec);
        args.Add($"--video-bit-rate={Math.Clamp(quality.BitrateMbps, 1, 200)}M");
        if (quality.MaxFps > 0) args.Add($"--max-fps={quality.MaxFps}");
        if (ScreenOff) args.Add("--turn-screen-off");
        if (!embedded && OnTop) args.Add("--always-on-top");
        // Android (e.g. 17 on Pixels) turns a virtual screen off a few seconds after the device's own screen goes off;
        // simulated user activity keeps just this screen on (the device still locks and its own screen stays off).
        if (quality.KeepScreensOn) args.Add("--keep-active");
        // scrcpy 5.x rejects --window-width/--window-height when --flex-display is on;
        // --new-display=WxH above already restores the remembered size, so only pass position here.
        if (!embedded && Window is { W: > 100, H: > 100 } p)
            args.AddRange([$"--window-x={Math.Max(0, p.X)}", $"--window-y={Math.Max(0, p.Y)}"]);
        return args;
    }

    /// <summary>A file name for its shortcut ("WhatsApp.lnk"), without characters Windows doesn't allow.</summary>
    public static string ShortcutFileName(string name) => SafeShortcutName(name, ".lnk");

    /// <summary>A file name for a Linux desktop launcher ("WhatsApp.desktop").</summary>
    public static string DesktopFileName(string name) => SafeShortcutName(name, ".desktop");

    static string SafeShortcutName(string name, string ext)
    {
        var bad = new HashSet<char>(Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']));
        var clean = new string(name.Select(c => bad.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length == 0) clean = "App";
        return (clean.Length > 80 ? clean[..80] : clean) + ext;
    }
}

public sealed class WindowPlace
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
}

/// <summary>Your remote apps (remote-apps.json); in demo mode in memory only.</summary>
public sealed class RemoteAppStore
{
    public const string FileName = "remote-apps.json";
    readonly bool _persist;
    public RemoteAppStore() : this(JsonFile.Load<List<RemoteApp>>(FileName), true) { }
    public RemoteAppStore(List<RemoteApp> apps, bool persist) { All = apps; _persist = persist; }
    public List<RemoteApp> All { get; }
    public event Action? Changed;
    public RemoteApp? Get(string id) => All.FirstOrDefault(a => a.Id == id);
    public RemoteApp? Find(string deviceId, string package, int userId = 0) =>
        All.FirstOrDefault(a => a.DeviceId == deviceId && a.Package == package && a.UserId == userId);

    public void Save()
    {
        if (_persist) { try { JsonFile.Save(FileName, All); } catch { } }
        Changed?.Invoke();
    }

    /// <summary>Where its icons live: id.png (the app's own), id.ico (Windows shortcut), and id-badged.png (Linux shortcut).</summary>
    public static string IconDir => Path.Combine(AppPaths.DataDir, "remote-apps");
    public static string IconPng(string id) => Path.Combine(IconDir, id + ".png");
    public static string IconIco(string id) => Path.Combine(IconDir, id + ".ico");
    public static string IconBadgedPng(string id) => Path.Combine(IconDir, id + "-badged.png");
}

/// <summary>Sort modes and deterministic ordering for the Remote apps list.</summary>
public static class RemoteAppSorter
{
    public const string Custom = "custom";
    public const string NameAsc = "name";
    public const string NameDesc = "name-desc";
    public const string Device = "device";
    public const string Profile = "profile";

    public static string Normalize(string? mode) => mode switch
    {
        Custom or NameAsc or NameDesc or Device or Profile => mode,
        _ => Custom,
    };

    public static List<RemoteApp> Sort(
        IEnumerable<RemoteApp> apps,
        string? mode,
        Func<RemoteApp, string> deviceNameOf,
        IComparer<string>? nameComparer = null)
    {
        var cmp = nameComparer ?? StringComparer.CurrentCultureIgnoreCase;
        return Normalize(mode) switch
        {
            NameAsc => apps
                .OrderBy(a => a.Name, cmp)
                .ThenBy(a => a.UserId)
                .ThenBy(a => deviceNameOf(a), cmp)
                .ToList(),
            NameDesc => apps
                .OrderByDescending(a => a.Name, cmp)
                .ThenBy(a => a.UserId)
                .ThenBy(a => deviceNameOf(a), cmp)
                .ToList(),
            Device => apps
                .OrderBy(a => deviceNameOf(a), cmp)
                .ThenBy(a => a.Name, cmp)
                .ThenBy(a => a.UserId)
                .ToList(),
            Profile => apps
                .OrderBy(a => a.UserId == 0 ? 0 : 1)
                .ThenBy(a => a.UserId)
                .ThenBy(a => a.Name, cmp)
                .ThenBy(a => deviceNameOf(a), cmp)
                .ToList(),
            _ => apps.ToList(),
        };
    }
}

/// <summary>An app with a launcher icon on a device, as the helper reports it.</summary>
public sealed record LauncherApp(string Package, string Name, int UserId = 0, string ProfileKind = "", string ProfileName = "");

/// <summary>An Android user/profile on a device (user 0 = personal, &gt;0 = work profile / Shelter / clone / private space).</summary>
public sealed record DeviceUserProfile(int UserId, string Kind, string Name);

/// <summary>Reads app names and launcher icons with Paneless' small helper on the device (tools/android-helper):
/// started like scrcpy's own server with app_process, it only reads, and nothing gets installed.</summary>
public sealed partial class AdbClient
{
    internal const string HelperRemote = "/data/local/tmp/paneless-helper.jar";
    const string HelperRun = "CLASSPATH=" + HelperRemote + " app_process / app.paneless.helper.Main";
    readonly HashSet<string> _helperPushed = new();
    readonly SemaphoreSlim _helperLock = new(1, 1);

    internal async Task<bool> PushHelperAsync(string serial, bool force = false)
    {
        if (!force) lock (_helperPushed) if (_helperPushed.Contains(serial)) return true;
        await _helperLock.WaitAsync();
        try
        {
            if (!force) lock (_helperPushed) if (_helperPushed.Contains(serial)) return true;
            AppPaths.EnsurePrivateDirectory(AppPaths.CacheDir);
            var local = Path.Combine(AppPaths.CacheDir, "paneless-helper.jar");
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("Paneless.Core.paneless-helper.jar"))
            {
                if (res == null) return false;
                using var f = File.Create(local);
                await res.CopyToAsync(f);
            }
            var r = await RunAsync(TimeSpan.FromSeconds(20), "-s", serial, "push", local, HelperRemote);
            if (!r.Ok) return false;
            try { await ShellAsync(serial, "chmod 0444 " + HelperRemote, TimeSpan.FromSeconds(5)); } catch { }
            lock (_helperPushed) _helperPushed.Add(serial);
            return true;
        }
        finally { _helperLock.Release(); }
    }

    /// <summary>Changes the density (DPI) of a virtual display (&gt; 0) live without restarting the app.</summary>
    public async Task SetDisplayDensityAsync(string serial, int displayId, int dpi)
    {
        if (displayId <= 0) return;
        await ShellAsync(serial, $"wm density {Math.Clamp(dpi, 120, 480)} -d {displayId}", TimeSpan.FromSeconds(5));
    }

    /// <summary>Every app with a launcher icon, with its name; null if the helper couldn't run.</summary>
    public async Task<List<LauncherApp>?> GetLauncherAppsAsync(string serial)
    {
        if (!await PushHelperAsync(serial)) return null;
        var r = await ShellAsync(serial, HelperRun + " apps", TimeSpan.FromSeconds(30));
        var apps = ParseLauncherApps(r.Output);
        return apps.Count > 0 ? apps : null;
    }

    /// <summary>Launcher icons (PNG, size × size, in the device's icon shape) and names of some apps. Apps the device
    /// doesn't know, or can't draw, are left out.</summary>
    public async Task<Dictionary<string, (string Name, byte[] Png)>> GetAppIconsAsync(string serial, int size, IEnumerable<string> packages, int userId = 0)
    {
        var result = new Dictionary<string, (string, byte[])>();
        if (!await PushHelperAsync(serial)) return result;
        var userArg = userId > 0 ? $"--user {userId.ToString(CultureInfo.InvariantCulture)} " : "";
        foreach (var chunk in packages.Where(IsPackageName).Distinct().Chunk(60))
        {
            var r = await ShellAsync(serial, $"{HelperRun} icons {size.ToString(CultureInfo.InvariantCulture)} {userArg}{string.Join(' ', chunk)}", TimeSpan.FromSeconds(60));
            foreach (var (pkg, name, png) in ParseIcons(r.Output)) result[pkg] = (name, png);
        }
        return result;
    }

    static bool IsPackageName(string p) => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_');

    [GeneratedRegex(@"UserInfo\{(\d+):([^:]*):([0-9a-fA-F]+)\}")]
    private static partial Regex UserInfoLineRx();

    /// <summary>Parses <c>pm list users</c> output into personal (0) and profile (&gt;0) entries.</summary>
    public static List<DeviceUserProfile> ParseUsers(string output)
    {
        var byId = new Dictionary<int, DeviceUserProfile>
        {
            [0] = new(0, "personal", ""),
        };
        foreach (Match m in UserInfoLineRx().Matches(output))
        {
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0)
                continue;
            if (byId.ContainsKey(id)) continue;
            var rawName = m.Groups[2].Value.Trim();
            if (!int.TryParse(m.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags))
                flags = 0;
            var managed = (flags & 0x20) != 0;
            var clone = id is 95 or 999;
            if (!managed && (flags & 0x1000) == 0 && !clone) continue;
            var kind = managed ? "work" : clone ? "clone" : "profile";
            byId[id] = new DeviceUserProfile(id, kind, rawName);
        }
        return byId.Values.OrderBy(p => p.UserId).ToList();
    }

    /// <summary>Fallback app listing across user profiles when the on-device helper cannot run.</summary>
    public async Task<List<LauncherApp>> GetFallbackLauncherAppsAsync(string serial)
    {
        var usersOut = await ShellAsync(serial, "pm list users", TimeSpan.FromSeconds(8));
        var profiles = ParseUsers(usersOut.Output);
        var list = new List<LauncherApp>();
        foreach (var p in profiles)
        {
            var r = await ShellAsync(serial, $"pm list packages -3 --user {p.UserId.ToString(CultureInfo.InvariantCulture)}", TimeSpan.FromSeconds(20));
            foreach (var line in Lines(r.Output))
            {
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;
                var pkg = line[8..].Trim();
                if (IsPackageName(pkg))
                    list.Add(new LauncherApp(pkg, pkg, p.UserId, p.Kind, p.Name));
            }
        }
        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.UserId)
            .ToList();
    }

    /// <summary>Builds a shell command that launches <paramref name="package"/> for <paramref name="userId"/> on virtual display <paramref name="displayId"/>.</summary>
    public static string? BuildLaunchAppOnDisplayCommand(string package, int displayId, int userId)
    {
        if (!IsPackageName(package) || displayId <= 0 || userId < 0) return null;
        var d = displayId.ToString(CultureInfo.InvariantCulture);
        var u = userId.ToString(CultureInfo.InvariantCulture);
        return $"wm set-display-windowing-mode -d {d} 1 2>/dev/null; {HelperRun} launch {package} {u} {d}";
    }

    /// <summary>Interprets the output of <see cref="BuildLaunchAppOnDisplayCommand"/> for user-friendly profile error reporting.</summary>
    public static (bool Ok, string? Error) EvaluateLaunchOutput(ProcessResult r, string package, int userId)
    {
        var outText = r.Output ?? "";
        var failed = !r.Ok
            || outText.Contains("Error:", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("Exception", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("not running", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("stopped", StringComparison.OrdinalIgnoreCase);
        if (!failed) return (true, null);
        if (outText.Contains("not running", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("quiet", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("paused", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("locked", StringComparison.OrdinalIgnoreCase)
            || outText.Contains("stopped", StringComparison.OrdinalIgnoreCase))
        {
            return (false, Text.T("Make sure the work profile is turned on and unlocked on the device."));
        }
        var lines = outText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var detail = lines.FirstOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) is { } errLine
                ? errLine[6..].Trim()
            : lines.FirstOrDefault(l => l.Contains("Exception:", StringComparison.OrdinalIgnoreCase)
                                     || l.Contains("Error:", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(l => !l.StartsWith("at ", StringComparison.Ordinal))
            ?? r.LastLine;
        return (false, Text.F("Couldn't start {0} in profile {1}: {2}", package, userId, detail));
    }

    /// <summary>Launches <paramref name="package"/> in <paramref name="userId"/> onto virtual display <paramref name="displayId"/>.</summary>
    public async Task<(bool Ok, string? Error)> LaunchAppOnDisplayAsync(string serial, string package, int displayId, int userId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cmd = BuildLaunchAppOnDisplayCommand(package, displayId, userId);
        if (cmd == null) return (false, Text.T("Couldn't start the app in the work profile."));
        if (!await PushHelperAsync(serial)) return (false, Text.T("Couldn't copy the helper to the device."));
        var r = await ShellAsync(serial, cmd, TimeSpan.FromSeconds(12));
        return EvaluateLaunchOutput(r, package, userId);
    }

    public static List<LauncherApp> ParseLauncherApps(string output)
    {
        var list = new List<LauncherApp>();
        foreach (var raw in output.Split('\n'))
        {
            var p = raw.TrimEnd('\r').Split('\t');
            if (p.Length < 2 || p.Length > 5 || !IsPackageName(p[0])) continue;
            var userId = 0;
            if (p.Length >= 3 && (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out userId) || userId < 0))
                continue;
            var kind = p.Length >= 4 ? p[3] : "";
            var profileName = p.Length >= 5 ? p[4] : "";
            var name = p[1].Length > 0 ? p[1] : p[0];
            list.Add(new LauncherApp(p[0], name, userId, kind, profileName));
        }
        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.UserId)
            .ToList();
    }

    public static IEnumerable<(string Package, string Name, byte[] Png)> ParseIcons(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var p = line.TrimEnd('\r').Split('\t');
            if (p.Length != 3 || !IsPackageName(p[0]) || p[2].Length == 0) continue;
            byte[] png;
            try { png = Convert.FromBase64String(p[2]); } catch (FormatException) { continue; }
            if (png.Length > 8 && png[0] == 0x89 && png[1] == (byte)'P') yield return (p[0], p[1], png);
        }
    }
}

/// <summary>Writes a Windows .ico file from PNG pictures (one per size; Windows Vista and later read PNG inside ICO).</summary>
public static class IcoFile
{
    public static byte[] FromPngs(IReadOnlyList<(int Size, byte[] Png)> images)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)images.Count);   // reserved, type icon, count
        var offset = 6 + 16 * images.Count;
        foreach (var (size, png) in images)
        {
            w.Write((byte)(size >= 256 ? 0 : size)); w.Write((byte)(size >= 256 ? 0 : size));   // 0 means 256
            w.Write((byte)0); w.Write((byte)0);        // no palette, reserved
            w.Write((ushort)1); w.Write((ushort)32);   // planes, bits per pixel
            w.Write(png.Length); w.Write(offset);
            offset += png.Length;
        }
        foreach (var (_, png) in images) w.Write(png);
        w.Flush();
        return ms.ToArray();
    }
}
