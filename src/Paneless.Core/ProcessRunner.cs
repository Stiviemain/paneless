using System.Diagnostics;

namespace Paneless.Core;

public sealed record ProcessResult(bool Ok, bool TimedOut, int ExitCode, string Output, string Stdout = "", string Stderr = "")
{
    public string LastLine =>
        Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
}

/// <summary>Runs a command-line tool with a timeout and collects its output.</summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string exe, IEnumerable<string> args, TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env = null, string? stdin = null, CancellationToken ct = default,
        string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;

        using var p = new Process { StartInfo = psi };
        try { p.Start(); }
        catch (Exception ex) { return new ProcessResult(false, false, -1, ex.Message, "", ex.Message); }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);

        var timedOut = false;
        try
        {
            if (stdin != null)
            {
                await p.StandardInput.WriteAsync(stdin.AsMemory(), cts.Token);
                await p.StandardInput.FlushAsync(cts.Token);
            }
            p.StandardInput.Close();
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { p.StandardInput.Close(); } catch { }
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }

        // A background child (e.g. the adb server) can keep the pipes open; don't wait on it forever.
        var stdout = await Task.WhenAny(outTask, Task.Delay(1500, CancellationToken.None)) == outTask ? outTask.Result : "";
        var stderr = await Task.WhenAny(errTask, Task.Delay(500, CancellationToken.None)) == errTask ? errTask.Result : "";
        var combined = string.IsNullOrEmpty(stderr) ? stdout : (string.IsNullOrEmpty(stdout) ? stderr : stdout + "\n" + stderr);

        var code = -1;
        if (!timedOut) { try { code = p.ExitCode; } catch { /* not available */ } }
        return new ProcessResult(!timedOut && code == 0, timedOut, code, combined.Trim(), stdout, stderr);
    }
}
