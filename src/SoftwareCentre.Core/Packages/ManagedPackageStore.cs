using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Packages;

/// <summary>A package that Software Centre installed and is therefore responsible for keeping up to date.</summary>
public sealed class ManagedPackage
{
    public PackageSource Source { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public InstallScope Scope { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastUpdated { get; set; }
    public string? InstalledBy { get; set; }
    public string Origin { get; set; } = "Software Centre";

    [System.Text.Json.Serialization.JsonIgnore] public string Key => PackageInfo.MakeKey(Source, Id);
}

/// <summary>
/// Two stores: per-user (%LocalAppData%) for user-scope installs and machine-wide (%ProgramData%) for
/// machine-scope / Chocolatey installs. The auto-updater and the agent only update what is listed here.
/// </summary>
public sealed class ManagedPackageStore
{
    static readonly object Gate = new();
    readonly string _path;

    public ManagedPackageStore(string path) => _path = path;

    public static ManagedPackageStore User => new(Path.Combine(AppPaths.UserData, "managed-packages.json"));
    public static ManagedPackageStore Machine => new(Path.Combine(AppPaths.MachineData, "managed-packages.json"));
    public static ManagedPackageStore For(InstallScope scope) => scope == InstallScope.Machine ? Machine : User;

    public string FilePath => _path;

    public List<ManagedPackage> Load()
    {
        lock (Gate) return Json.ReadFile<List<ManagedPackage>>(_path) ?? new List<ManagedPackage>();
    }

    public void Upsert(ManagedPackage pkg)
    {
        lock (Gate)
        {
            var list = Load();
            var existing = list.FirstOrDefault(p => p.Key == pkg.Key);
            if (existing == null) list.Add(pkg);
            else
            {
                existing.Name = string.IsNullOrWhiteSpace(pkg.Name) ? existing.Name : pkg.Name;
                existing.Version = pkg.Version ?? existing.Version;
                existing.LastUpdated = DateTimeOffset.Now;
                existing.Scope = pkg.Scope;
            }
            Json.WriteFile(_path, list);
        }
    }

    public void Remove(PackageSource source, string id)
    {
        lock (Gate)
        {
            var list = Load();
            if (list.RemoveAll(p => p.Key == PackageInfo.MakeKey(source, id)) > 0) Json.WriteFile(_path, list);
        }
    }

    public bool Contains(PackageSource source, string id) => Load().Any(p => p.Key == PackageInfo.MakeKey(source, id));

    public static IEnumerable<ManagedPackage> All()
    {
        IEnumerable<ManagedPackage> SafeLoad(ManagedPackageStore s) { try { return s.Load(); } catch { return Array.Empty<ManagedPackage>(); } }
        return SafeLoad(User).Concat(SafeLoad(Machine));
    }
}
