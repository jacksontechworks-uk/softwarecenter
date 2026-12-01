using System.Diagnostics;
using System.Text;

namespace SoftwareCentre.Core.Util;

public sealed record ProcessResult(int ExitCode, string Output, string Error, bool TimedOut = false)
{
    public bool Success => ExitCode == 0 && !TimedOut;
}

public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        string arguments,
        Action<string>? onLine = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        Encoding? encoding = null)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = encoding ?? Encoding.UTF8,
            StandardErrorEncoding = encoding ?? Encoding.UTF8,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System),
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => Handle(e.Data, stdout);
        p.ErrorDataReceived += (_, e) => Handle(e.Data, stderr);

        void Handle(string? data, StringBuilder sb)
        {
            if (data == null) return;
            var line = Clean(data);
            lock (sb) sb.AppendLine(line);
            if (onLine != null && IsMeaningful(line)) onLine(line);
        }

        try
        {
            if (!p.Start()) return new ProcessResult(-1, "", "Process failed to start");
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, "", ex.Message);
        }

        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout.HasValue) cts.CancelAfter(timeout.Value);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return new ProcessResult(-1, stdout.ToString(), "Timed out", TimedOut: true);
        }

        try { p.WaitForExit(); } catch { }
        return new ProcessResult(p.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Strips carriage-return progress redraws and block-graphic progress bars that winget emits.</summary>
    public static string Clean(string line)
    {
        var idx = line.LastIndexOf('\r');
        if (idx >= 0) line = line[(idx + 1)..];
        var sb = new StringBuilder(line.Length);
        foreach (var c in line)
        {
            if (c is '█' or '▒' or '░' or '▓' or '\b') continue;
            sb.Append(c);
        }
        return sb.ToString().TrimEnd();
    }

    static bool IsMeaningful(string line)
    {
        var t = line.Trim();
        if (t.Length == 0) return false;
        if (t is "-" or "\\" or "|" or "/") return false;
        // "  12.0 MB / 56.3 MB" style progress
        if (t.Contains(" / ") && (t.EndsWith("MB") || t.EndsWith("KB") || t.EndsWith("GB"))) return false;
        if (t.EndsWith('%') && t.Length <= 5) return false;
        return true;
    }

    public static string PowerShellPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");

    public static Task<ProcessResult> RunPowerShellAsync(string script, Action<string>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        return RunAsync(PowerShellPath, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", onLine, timeout, ct, Encoding.UTF8);
    }

    public static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
}
