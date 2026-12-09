using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareCentre.Core.Linux;

/// <summary>Which repositories to search for a package name.</summary>
public enum RepoFamily { Debian = 0, RedHat = 1, Suse = 2, Arch = 3 }

public sealed class LinuxPackageHit
{
    public string Name { get; set; } = "";
    public string? Version { get; set; }
    public string Summary { get; set; } = "";
    public RepoFamily Family { get; set; }
    /// <summary>Where it was found, e.g. "web01 (Ubuntu 24.04)" or "archlinux.org".</summary>
    public string Source { get; set; } = "";
    public bool Exact { get; set; }
}

public sealed class LinuxPackageSearchResult
{
    public List<LinuxPackageHit> Hits { get; set; } = new();
    /// <summary>Per-family notes, e.g. "Debian/Ubuntu: searched web01 (Ubuntu 24.04)".</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// Looks up Linux package names. The most reliable answer comes from a managed computer of that family (its own
/// repositories, as configured), searched over SSH without root. When there's no such computer, public sources are
/// used: archlinux.org, Fedora's metadata service (exact names), and sources.debian.org (source package names).
/// </summary>
public static class LinuxPackageSearch
{
    static readonly Regex SafeQuery = new(@"^[a-z0-9][a-z0-9.+_-]{0,62}$");
    public static bool IsValidQuery(string q) => SafeQuery.IsMatch(q);

    public static string FamilyLabel(RepoFamily f) => f switch
    {
        RepoFamily.Debian => "Debian / Ubuntu (apt)",
        RepoFamily.RedHat => "Red Hat / Rocky / Alma / Fedora (dnf)",
        RepoFamily.Suse => "openSUSE / SLES (zypper)",
        _ => "Arch (pacman)",
    };

    public static RepoFamily? FamilyOf(PackageFamily f) => f switch
    {
        PackageFamily.Apt => RepoFamily.Debian,
        PackageFamily.Dnf or PackageFamily.Yum => RepoFamily.RedHat,
        PackageFamily.Zypper => RepoFamily.Suse,
        _ => null,
    };

    /// <summary>Command run on a computer (as root for dnf, which reads the system cache) and how to parse it.</summary>
    public static (string Command, bool Root) Command(PackageFamily f, string q)
    {
        var rx = Regex.Escape(q).Replace("'", "");
        return f switch
        {
            PackageFamily.Apt => ($"apt-cache search --names-only -- '{rx}' 2>/dev/null | head -80; echo '---EXACT---'; apt-cache policy -- '{q}' 2>/dev/null | head -3", false),
            PackageFamily.Dnf => ($"dnf -q -C repoquery --latest-limit 1 --qf '%{{name}}|%{{version}}|%{{summary}}\\n' '*{q}*' 2>/dev/null | sort -u | head -80", true),
            PackageFamily.Yum => ($"yum -q -C list available '*{q}*' 2>/dev/null | head -80", true),
            PackageFamily.Zypper => ($"zypper -q -n --no-refresh search -t package -- '{q}' 2>/dev/null | head -80", false),
            _ => ("true", false),
        };
    }

    public static List<LinuxPackageHit> Parse(PackageFamily f, string output, string q, string source)
    {
        var hits = new List<LinuxPackageHit>();
        var family = FamilyOf(f) ?? RepoFamily.Debian;
        switch (f)
        {
            case PackageFamily.Apt:
            {
                var parts = output.Split("---EXACT---");
                foreach (var line in parts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var i = line.IndexOf(" - ", StringComparison.Ordinal);
                    if (i <= 0) continue;
                    hits.Add(new LinuxPackageHit { Name = line[..i].Trim(), Summary = line[(i + 3)..].Trim(), Family = family, Source = source });
                }
                // apt-cache policy NAME: "  Candidate: 1.2-3"
                var candidate = parts.Length > 1 ? Regex.Match(parts[1], @"Candidate:\s*(\S+)") : Match.Empty;
                if (candidate.Success && candidate.Groups[1].Value != "(none)")
                {
                    var hit = hits.FirstOrDefault(h => h.Name == q);
                    if (hit == null) hits.Add(hit = new LinuxPackageHit { Name = q, Family = family, Source = source });
                    hit.Version = candidate.Groups[1].Value;
                }
                break;
            }
            case PackageFamily.Dnf:
                foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var p = line.Split('|', 3);
                    if (p.Length == 3 && LinuxOps.IsSafePackageName(p[0]) && hits.All(h => h.Name != p[0]))
                        hits.Add(new LinuxPackageHit { Name = p[0], Version = p[1], Summary = p[2], Family = family, Source = source });
                }
                break;
            case PackageFamily.Yum:
                // name.arch   version   repo
                foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 3 || !p[0].Contains('.')) continue;
                    var name = p[0][..p[0].LastIndexOf('.')];
                    if (LinuxOps.IsSafePackageName(name) && hits.All(h => h.Name != name))
                        hits.Add(new LinuxPackageHit { Name = name, Version = p[1], Summary = $"from {p[2]}", Family = family, Source = source });
                }
                break;
            case PackageFamily.Zypper:
                // S | Name | Summary | Type
                foreach (var line in output.Split('\n'))
                {
                    var p = line.Split('|');
                    if (p.Length < 4) continue;
                    var name = p[1].Trim();
                    if (name == "Name" || !LinuxOps.IsSafePackageName(name) || hits.Any(h => h.Name == name)) continue;
                    hits.Add(new LinuxPackageHit { Name = name, Summary = p[2].Trim(), Family = family, Source = source });
                }
                break;
        }
        foreach (var h in hits) h.Exact = h.Name == q;
        return hits;
    }

    // ------------------------------------------------------------------ public sources (no managed computer of that family)

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    static LinuxPackageSearch() => Http.DefaultRequestHeaders.UserAgent.ParseAdd("SoftwareCentre (+https://github.com/jacksontechworks-uk/softwarecentre)");

    public static async Task<(List<LinuxPackageHit> Hits, string Note)> OnlineAsync(RepoFamily family, string q, CancellationToken ct)
    {
        var hits = new List<LinuxPackageHit>();
        try
        {
            switch (family)
            {
                case RepoFamily.Arch:
                {
                    using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://archlinux.org/packages/search/json/?q={Uri.EscapeDataString(q)}", ct));
                    foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray().Take(60))
                    {
                        var name = r.GetProperty("pkgname").GetString() ?? "";
                        if (hits.Any(h => h.Name == name)) continue;
                        hits.Add(new LinuxPackageHit
                        {
                            Name = name, Version = $"{r.GetProperty("pkgver").GetString()}-{r.GetProperty("pkgrel").GetString()}",
                            Summary = r.GetProperty("pkgdesc").GetString() ?? "", Family = family, Source = $"archlinux.org ({r.GetProperty("repo").GetString()})",
                        });
                    }
                    return (Mark(hits, q), "Arch: searched archlinux.org. Note: Arch computers can't be managed yet (pacman isn't supported).");
                }
                case RepoFamily.RedHat:
                {
                    using var res = await Http.GetAsync($"https://mdapi.fedoraproject.org/rawhide/pkg/{Uri.EscapeDataString(q)}", ct);
                    if (res.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                        hits.Add(new LinuxPackageHit
                        {
                            Name = doc.RootElement.TryGetProperty("basename", out var b) ? b.GetString() ?? q : q,
                            Version = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null,
                            Summary = doc.RootElement.TryGetProperty("summary", out var s) ? s.GetString() ?? "" : "",
                            Family = family, Source = "Fedora (mdapi)",
                        });
                    }
                    return (Mark(hits, q), "Red Hat: no Red Hat-family computer to search, so checked the exact name in Fedora's repositories (RHEL / Rocky / Alma may differ; EPEL packages aren't included).");
                }
                case RepoFamily.Debian:
                {
                    using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://sources.debian.org/api/search/{Uri.EscapeDataString(q)}/", ct));
                    var results = doc.RootElement.GetProperty("results");
                    if (results.TryGetProperty("exact", out var exact) && exact.ValueKind == JsonValueKind.Object)
                        hits.Add(new LinuxPackageHit { Name = exact.GetProperty("name").GetString() ?? q, Summary = "Debian source package", Family = family, Source = "sources.debian.org" });
                    if (results.TryGetProperty("other", out var other))
                        foreach (var o in other.EnumerateArray().Take(40))
                            hits.Add(new LinuxPackageHit { Name = o.GetProperty("name").GetString() ?? "", Summary = "Debian source package", Family = family, Source = "sources.debian.org" });
                    return (Mark(hits, q), "Debian / Ubuntu: no apt computer to search, so searched Debian's source packages online. Installable package names can differ from source names: add an apt computer for exact results.");
                }
                default:
                    return (hits, "openSUSE: add an openSUSE / SLES computer to search its repositories.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (hits, $"{FamilyLabel(family)}: online search failed ({ex.Message}).");
        }
    }

    static List<LinuxPackageHit> Mark(List<LinuxPackageHit> hits, string q)
    {
        foreach (var h in hits) h.Exact = h.Name == q;
        return hits;
    }

    /// <summary>Best matches first: exact name, then names starting with the query, then the rest.</summary>
    public static List<LinuxPackageHit> Rank(IEnumerable<LinuxPackageHit> hits, string q) =>
        hits.OrderByDescending(h => h.Exact).ThenByDescending(h => h.Name.StartsWith(q, StringComparison.Ordinal)).ThenBy(h => h.Name.Length).ThenBy(h => h.Name).Take(150).ToList();
}
