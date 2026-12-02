using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

public sealed class ChocolateyProvider : IPackageProvider
{
    string? _path;
    bool _resolved;
    string? _version;

    /// <summary>Optional custom/internal repository URL (null = Chocolatey's configured sources).</summary>
    public static string? CustomSource { get; set; }

    public PackageSource Source => PackageSource.Chocolatey;
    public string DisplayName => "Chocolatey";

    public string? ExecutablePath
    {
        get
        {
            if (!_resolved) { _path = Resolve(); _resolved = true; }
            return _path;
        }
    }

    public bool IsAvailable => ExecutablePath != null;
    public void Refresh() { _resolved = false; _version = null; }

    static string? Resolve()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("ChocolateyInstall", EnvironmentVariableTarget.Machine)
                  ?? Environment.GetEnvironmentVariable("ChocolateyInstall");
        if (!string.IsNullOrWhiteSpace(env)) candidates.Add(Path.Combine(env, "bin", "choco.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin", "choco.exe"));
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(dir.Trim(), "choco.exe")); } catch { }
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    string SourceArg => string.IsNullOrWhiteSpace(CustomSource) ? "" : $" --source={ProcessRunner.Quote(CustomSource!)}";

    async Task<ProcessResult> Run(string args, Action<string>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var exe = ExecutablePath ?? throw new InvalidOperationException("Chocolatey is not installed.");
        return await ProcessRunner.RunAsync(exe, args, onLine, timeout ?? TimeSpan.FromMinutes(5), ct);
    }

    public async Task<string?> GetVersionAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return null;
        if (_version != null) return _version;
        var r = await Run("--version", timeout: TimeSpan.FromSeconds(30), ct: ct);
        _version = r.Success ? r.Output.Trim().Split('\n').LastOrDefault()?.Trim() : null;
        return _version;
    }

    async Task<bool> IsV1Async(CancellationToken ct) => (await GetVersionAsync(ct))?.StartsWith("1.") == true;

    public string? LastError { get; private set; }

    public async Task<IReadOnlyList<PackageInfo>> SearchAsync(string query, CancellationToken ct = default)
    {
        LastError = null;
        if (!IsAvailable) Refresh();
        if (!IsAvailable || string.IsNullOrWhiteSpace(query))
        {
            if (!IsAvailable) LastError = "Chocolatey isn't installed on this computer.";
            return Array.Empty<PackageInfo>();
        }
        var r = await Run($"search {ProcessRunner.Quote(query)} --limit-output --page-size=50{SourceArg}", ct: ct);
        if (!r.Success) LastError = $"Chocolatey search failed (exit {r.ExitCode}). {r.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0)}";
        return ParsePipe(r.Output).Select(c => new PackageInfo
        {
            Source = PackageSource.Chocolatey,
            Id = c[0],
            Name = Prettify(c[0]),
            Version = c.Length > 1 ? c[1] : null,
        }).ToList();
    }

    public async Task<IReadOnlyList<PackageInfo>> ListInstalledAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return Array.Empty<PackageInfo>();
        var args = await IsV1Async(ct) ? "list --local-only --limit-output" : "list --limit-output";
        var r = await Run(args, ct: ct);
        return ParsePipe(r.Output).Select(c => new PackageInfo
        {
            Source = PackageSource.Chocolatey,
            Id = c[0],
            Name = Prettify(c[0]),
            Version = c.Length > 1 ? c[1] : null,
            IsInstalled = true,
        }).ToList();
    }

    public async Task<IReadOnlyList<PackageInfo>> ListUpgradesAsync(CancellationToken ct = default)
    {
        if (!IsAvailable) return Array.Empty<PackageInfo>();
        var r = await Run($"outdated --limit-output --ignore-pinned{SourceArg}", timeout: TimeSpan.FromMinutes(10), ct: ct);
        return ParsePipe(r.Output).Where(c => c.Length >= 3).Select(c => new PackageInfo
        {
            Source = PackageSource.Chocolatey,
            Id = c[0],
            Name = Prettify(c[0]),
            Version = c[1],
            AvailableVersion = c[2],
            IsInstalled = true,
        }).ToList();
    }

    // Chocolatey installs are machine-wide and need administrative rights.
    public bool RequiresElevation(PackageJob job) => !SystemInfo.IsElevated;

    public async Task<OperationResult> ExecuteAsync(PackageJob job, Action<string>? onLine, CancellationToken ct = default)
    {
        if (!IsAvailable) return new OperationResult(false, -1, "Chocolatey is not installed on this system.");
        var id = ProcessRunner.Quote(job.Id);
        var version = string.IsNullOrWhiteSpace(job.Version) ? "" : $" --version={ProcessRunner.Quote(job.Version)}";
        if (job.AllowDowngrade) version += " --allow-downgrade";
        var source = job.SourceOverride != null ? $" --source={ProcessRunner.Quote(job.SourceOverride)}" : SourceArg;
        string args = job.Action switch
        {
            PackageAction.Install => $"{(job.AllowDowngrade ? "upgrade" : "install")} {id} -y --no-progress{version}{source}",
            PackageAction.Upgrade => $"upgrade {id} -y --no-progress{version}{source}",
            PackageAction.Uninstall => $"uninstall {id} -y --no-progress",
            _ => throw new ArgumentOutOfRangeException(),
        };
        var r = await Run(args, onLine, TimeSpan.FromMinutes(60), ct);
        if (r.TimedOut) return new OperationResult(false, -1, "Timed out waiting for Chocolatey.");
        return r.ExitCode switch
        {
            0 => new OperationResult(true, 0, "Completed successfully."),
            1641 or 3010 => new OperationResult(true, r.ExitCode, "Completed. A restart is required to finish.", RebootRequired: true),
            _ => new OperationResult(false, r.ExitCode, $"Chocolatey exited with code {r.ExitCode}. " +
                 (r.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "")),
        };
    }

    static IEnumerable<string[]> ParsePipe(string output) =>
        output.Replace("\r", "").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains('|') && !l.StartsWith("Chocolatey v", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Split('|'))
            .Where(c => c[0].Length > 0 && !c[0].Contains(' '));

    static string Prettify(string id)
    {
        var words = id.Replace(".install", "").Replace(".portable", "").Split('-', '.', '_')
            .Where(w => w.Length > 0)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]);
        return string.Join(' ', words);
    }
}
