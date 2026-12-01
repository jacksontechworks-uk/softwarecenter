namespace SoftwareCentre.Core.Packages;

/// <summary>Aggregates winget and Chocolatey. winget is the primary source; Chocolatey is the secondary.</summary>
public static class PackageManager
{
    public static WingetProvider Winget { get; } = new();
    public static ChocolateyProvider Chocolatey { get; } = new();
    public static IReadOnlyList<IPackageProvider> Providers { get; } = new IPackageProvider[] { Winget, Chocolatey };

    public static IPackageProvider Get(PackageSource source) => source == PackageSource.Winget ? Winget : Chocolatey;

    public static void Refresh()
    {
        foreach (var p in Providers) p.Refresh();
    }

    /// <summary>Problems from the last search (e.g. winget not available or failing), for display.</summary>
    public static List<string> LastSearchProblems { get; private set; } = new();

    public static async Task<List<PackageInfo>> SearchAsync(string query, CancellationToken ct = default)
    {
        var tasks = Providers.Select(p => SafeAsync(() => p.SearchAsync(query, ct), p, "Search")).ToList();
        var results = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();
        // Chocolatey simply not being installed is only worth mentioning when nothing was found at all.
        LastSearchProblems = Providers
            .Where(p => p.LastError != null && !(p.Source == PackageSource.Chocolatey && !p.IsAvailable && results.Count > 0))
            .Select(p => p.LastError!).ToList();
        foreach (var p in LastSearchProblems) AuditLog.Warn("Search", p);
        MarkManaged(results);
        // winget first, then exact/prefix matches first.
        return results
            .OrderBy(r => r.Source)
            .ThenByDescending(r => r.Name.Equals(query, StringComparison.OrdinalIgnoreCase) || r.Id.Equals(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static async Task<List<PackageInfo>> ListInstalledAsync(CancellationToken ct = default)
    {
        var tasks = Providers.Where(p => p.IsAvailable).Select(p => SafeAsync(() => p.ListInstalledAsync(ct), p, "Inventory")).ToList();
        var results = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();

        // Chocolatey packages usually also appear in winget's list as ARP entries; keep both but avoid exact dupes.
        results = results.GroupBy(r => r.Key).Select(g => g.First()).ToList();
        MarkManaged(results);
        return results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static async Task<List<PackageInfo>> ListUpgradesAsync(CancellationToken ct = default)
    {
        var tasks = Providers.Where(p => p.IsAvailable).Select(p => SafeAsync(() => p.ListUpgradesAsync(ct), p, "Updates")).ToList();
        var results = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();
        MarkManaged(results);
        return results.OrderByDescending(r => r.IsManaged).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void MarkManaged(List<PackageInfo> list)
    {
        var managed = ManagedPackageStore.All().GroupBy(m => m.Key).ToDictionary(g => g.Key, g => g.First());
        foreach (var p in list)
        {
            if (managed.TryGetValue(p.Key, out var m))
            {
                p.IsManaged = true;
                p.ManagedScope = m.Scope;
            }
        }
    }

    static async Task<IReadOnlyList<PackageInfo>> SafeAsync(Func<Task<IReadOnlyList<PackageInfo>>> f, IPackageProvider p, string what)
    {
        try { return await f(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AuditLog.Warn(what, $"{p.DisplayName}: {ex.Message}");
            return Array.Empty<PackageInfo>();
        }
    }
}
