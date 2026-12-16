using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Paneless.Core;

/// <summary>A saved set of adb commands, one per line. Lines starting with # are comments.
/// Fields like {package} or {dpi=420} are asked for when the script runs.</summary>
public sealed class AdbScript
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Commands { get; set; } = "";
    /// <summary>Ask for confirmation before running.</summary>
    public bool Confirm { get; set; }

    [JsonIgnore] public bool BuiltIn { get; init; }
    [JsonIgnore] public string Category { get; init; } = "My scripts";
    /// <summary>Shown in amber, e.g. "Disconnects wireless debugging".</summary>
    [JsonIgnore] public string? Warning { get; init; }
}

public sealed record Placeholder(string Name, string? Default);

public static partial class ScriptText
{
    /// <summary>Fields the user fills in. {device}, {serial} and {time} are filled automatically.</summary>
    public static readonly string[] Automatic = ["device", "serial", "time"];

    public static IReadOnlyList<string> Lines(string commands) =>
        commands.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    public static IReadOnlyList<Placeholder> Placeholders(string commands)
    {
        var list = new List<Placeholder>();
        foreach (Match m in PlaceholderRx().Matches(commands))
        {
            var name = m.Groups[1].Value;
            if (Automatic.Contains(name, StringComparer.OrdinalIgnoreCase) || list.Any(p => p.Name == name)) continue;
            list.Add(new Placeholder(name, m.Groups[2].Success ? m.Groups[2].Value : null));
        }
        return list;
    }

    /// <summary>Turns one script line into adb arguments. "adb" in front is optional.
    /// Everything after "shell" or "exec-out" runs on the device, so pipes like "| grep" work on Windows too.</summary>
    public static (string[]? Args, string? Error) ToAdbArgs(string line, IReadOnlyDictionary<string, string> values)
    {
        var text = line.StartsWith("adb ", StringComparison.OrdinalIgnoreCase) ? line[4..].TrimStart() : line;
        var tokens = Tokenize(text);
        if (tokens.Count == 0) return (null, Text.T("Empty command."));

        var first = tokens[0].ToLowerInvariant();
        if (first is "-s" or "-t" or "-d" or "-e" or "-h" or "-p" or "-l")
            return (null, Text.T("Leave out device options like -s: Paneless runs the script on the devices you tick."));
        if (first is "kill-server" or "start-server" or "connect" or "disconnect" or "pair" or "devices" or "wait-for-device"
            or "forward" or "reverse" or "backup" or "restore" or "root" or "unroot")
            return (null, Text.F("\"adb {0}\" manages Paneless's own connections and can't be used in a script.", first));

        if (first is "shell" or "exec-out")
        {
            // Keep raw tail after the unquoted or quoted subcommand so pipes/redirects work on-device.
            var afterCmd = text.TrimStart();
            if (afterCmd.StartsWith('"') || afterCmd.StartsWith('\''))
            {
                var q = afterCmd[0];
                var endQ = afterCmd.IndexOf(q, 1);
                afterCmd = endQ > 0 ? afterCmd[(endQ + 1)..].Trim() : "";
            }
            else if (afterCmd.Length >= tokens[0].Length)
            {
                afterCmd = afterCmd[tokens[0].Length..].Trim();
            }
            if (afterCmd.Length == 0)
                return (null, Text.T("\"adb shell\" needs a command after it (an interactive shell isn't possible here)."));
            return ([first, Fill(afterCmd, values, forShell: true)], null);
        }

        var filled = tokens.Select(t => Fill(t, values, forShell: false)).ToArray();
        if (first is "pull" or "push")
        {
            var positional = new List<string>();
            for (var i = 1; i < filled.Length; i++)
            {
                if (filled[i] == "-z" && i + 1 < filled.Length) { i++; continue; }
                if (filled[i].StartsWith('-')) continue;
                positional.Add(filled[i]);
            }
            if (first == "pull" && positional.Count >= 2 && !IsInsideOutputDir(positional[^1]))
                return (null, Text.T("Scripts can only save pulled files inside Paneless's output folder."));
            if (first == "push" && positional.Count >= 2)
            {
                for (var i = 0; i < positional.Count - 1; i++)
                {
                    if (!IsInsideOutputDir(positional[i]))
                        return (null, Text.T("Scripts can only push local files from inside Paneless's output folder."));
                }
            }
        }
        return (filled, null);
    }

    static bool IsInsideOutputDir(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || Path.IsPathRooted(localPath)) return false;
        if (localPath[0] is '/' or '\\') return false;
        if (localPath.Length >= 2 && char.IsAsciiLetter(localPath[0]) && localPath[1] == ':') return false;
        try
        {
            var root = Path.GetFullPath(ScriptRunner.OutputDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var normalized = localPath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(root, normalized));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return candidate.StartsWith(root, cmp);
        }
        catch { return false; }
    }

    static string Fill(string text, IReadOnlyDictionary<string, string> values, bool forShell) =>
        PlaceholderRx().Replace(text, m =>
        {
            var v = values.TryGetValue(m.Groups[1].Value, out var given) ? given : m.Groups[2].Success ? m.Groups[2].Value : "";
            return forShell ? ShellQuote(v) : v;
        });

    /// <summary>Plain values stay as they are; anything else is single-quoted so it can't change the command.</summary>
    public static string ShellQuote(string v) =>
        v.Length > 0 && SafeRx().IsMatch(v) ? v : "'" + v.Replace("'", "'\\''") + "'";

    static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        var any = false;
        foreach (var c in s)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else sb.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; any = true; continue; }
            if (char.IsWhiteSpace(c)) { if (sb.Length > 0 || any) { list.Add(sb.ToString()); sb.Clear(); any = false; } continue; }
            sb.Append(c);
        }
        if (sb.Length > 0 || any) list.Add(sb.ToString());
        return list;
    }

    [GeneratedRegex(@"\{([A-Za-z][\w]*)(?:=([^}]*))?\}")]
    private static partial Regex PlaceholderRx();
    [GeneratedRegex(@"^[\w.:/@%+=,-]+$")]
    private static partial Regex SafeRx();
}

public sealed record StepResult(string Command, ProcessResult Result, string? Error);

public sealed record DeviceRunResult(string Device, IReadOnlyList<StepResult> Steps, TimeSpan Elapsed)
{
    public bool Ok => Steps.All(s => s.Error == null && s.Result.Ok);
}

public sealed class ScriptRunner(AdbClient adb)
{
    /// <summary>Where files from "adb pull" (screenshots, recordings) end up.</summary>
    public static string OutputDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs ? docs : Path.GetTempPath(), "Paneless");

    public async Task<DeviceRunResult> RunAsync(string serial, string deviceName, AdbScript script,
        IReadOnlyDictionary<string, string> values, CancellationToken ct = default)
    {
        Directory.CreateDirectory(OutputDir);
        var all = new Dictionary<string, string>(values)
        {
            ["device"] = string.Concat(deviceName.Select(c => char.IsLetterOrDigit(c) ? c : '-')),
            ["serial"] = serial,
            ["time"] = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
        };
        var sw = Stopwatch.StartNew();
        var steps = new List<StepResult>();
        foreach (var line in ScriptText.Lines(script.Commands))
        {
            ct.ThrowIfCancellationRequested();
            var (args, error) = ScriptText.ToAdbArgs(line, all);
            if (args == null) { steps.Add(new StepResult(line, new ProcessResult(false, false, -1, ""), error)); break; }
            var full = new[] { "-s", serial }.Concat(args);
            var r = await ProcessRunner.RunAsync(adb.AdbPath, full, TimeSpan.FromSeconds(45), workingDirectory: OutputDir, ct: ct);
            steps.Add(new StepResult(line, r, r.TimedOut ? Text.T("Stopped after 45 seconds.") : null));
            if (r.TimedOut) break;
        }
        return new DeviceRunResult(deviceName, steps, sw.Elapsed);
    }
}

public sealed class ScriptStore
{
    const string File = "scripts.json";
    readonly bool _persist;

    public ScriptStore() : this(JsonFile.Load<List<AdbScript>>(File), persist: true) { }
    public ScriptStore(List<AdbScript> mine, bool persist) { Mine = mine; _persist = persist; }

    public List<AdbScript> Mine { get; }
    public void Save() { if (_persist) JsonFile.Save(File, Mine); }
}
