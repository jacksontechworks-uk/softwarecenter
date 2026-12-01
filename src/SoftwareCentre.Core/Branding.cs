using System.Text.Json.Serialization;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core;

/// <summary>
/// White-label settings. Resolution order (first found wins):
///   1. %ProgramData%\SoftwareCentre\branding.json  (set in Settings, or pushed by the server to agents)
///   2. branding.json next to SoftwareCentre.exe   (ship your own brand with the exe)
///   3. Built-in defaults.
/// A logo.png in the same folder is picked up automatically.
/// </summary>
public sealed class Branding
{
    public string ProductName { get; set; } = "Sterling Software Centre";
    public string ShortName { get; set; } = "Software Centre";
    public string CompanyName { get; set; } = "Sterling Tech";
    public string AccentColor { get; set; } = "#0F6CBD";
    public string? SupportUrl { get; set; }
    public string? SupportEmail { get; set; }
    public string? LogoFile { get; set; }

    [JsonIgnore] public string? ResolvedLogoPath { get; set; }
    [JsonIgnore] public string? LoadedFrom { get; set; }

    static Branding? _current;
    public static Branding Current => _current ??= Load();
    public static void Reload() => _current = Load();

    static Branding Load()
    {
        foreach (var dir in new[] { AppPaths.MachineData, AppPaths.ExeDirectory })
        {
            var file = Path.Combine(dir, "branding.json");
            var b = Json.ReadFile<Branding>(file);
            if (b == null) continue;
            b.LoadedFrom = file;
            b.ResolvedLogoPath = ResolveLogo(dir, b.LogoFile);
            return b;
        }
        var d = new Branding();
        d.ResolvedLogoPath = ResolveLogo(AppPaths.ExeDirectory, null);
        return d;
    }

    static string? ResolveLogo(string dir, string? logo)
    {
        if (!string.IsNullOrWhiteSpace(logo))
        {
            var p = Path.IsPathRooted(logo) ? logo : Path.Combine(dir, logo);
            if (File.Exists(p)) return p;
        }
        var def = Path.Combine(dir, "logo.png");
        return File.Exists(def) ? def : null;
    }

    /// <summary>Saves machine-wide branding (requires write access to ProgramData\SoftwareCentre).</summary>
    public void SaveMachine(string? newLogoSource)
    {
        AppPaths.Ensure(AppPaths.MachineData);
        if (!string.IsNullOrWhiteSpace(newLogoSource) && File.Exists(newLogoSource))
        {
            var dest = Path.Combine(AppPaths.MachineData, "logo.png");
            if (!string.Equals(Path.GetFullPath(newLogoSource), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                File.Copy(newLogoSource, dest, true);
            LogoFile = "logo.png";
        }
        Json.WriteFile(Path.Combine(AppPaths.MachineData, "branding.json"), this);
        Reload();
    }

    public static void ResetMachine()
    {
        foreach (var f in new[] { "branding.json", "logo.png" })
        {
            var p = Path.Combine(AppPaths.MachineData, f);
            if (File.Exists(p)) File.Delete(p);
        }
        Reload();
    }

    public Branding Clone() => (Branding)MemberwiseClone();
}
