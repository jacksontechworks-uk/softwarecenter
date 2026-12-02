using System.Text.Json.Serialization;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core;

/// <summary>
/// Branding is limited to the <b>logo</b> and the <b>app icon</b>. The product name, version and colours are fixed so the
/// app keeps its identity.
///
/// Files live in %ProgramData%\SoftwareCentre (logo.png, icon.png, branding.json). App updates only replace the exe,
/// so branding survives updates. If a file is missing or can't be read, the built-in artwork is used. On agents the
/// files are written by the agent service from the server at check-in.
/// </summary>
public sealed class Branding
{
    public const string Product = "Software Centre";

    // Fixed identity (kept as properties so existing code and older branding.json files keep working).
    [JsonIgnore] public string ProductName => Product;
    [JsonIgnore] public string ShortName => Product;
    [JsonIgnore] public string CompanyName => "";
    [JsonIgnore] public string AccentColor => "#0F6CBD";
    [JsonIgnore] public string? SupportUrl => null;
    [JsonIgnore] public string? SupportEmail => null;

    public string? LogoFile { get; set; }
    public string? IconFile { get; set; }
    /// <summary>Changes whenever the branding is saved (used to notice changes in running windows and tray icons).</summary>
    public DateTimeOffset? SavedAt { get; set; }

    [JsonIgnore] public string? ResolvedLogoPath { get; set; }
    [JsonIgnore] public string? ResolvedIconPath { get; set; }
    [JsonIgnore] public string? LoadedFrom { get; set; }
    [JsonIgnore] public bool IsCustom => ResolvedLogoPath != null || ResolvedIconPath != null;

    static Branding? _current;
    public static Branding Current => _current ??= Load();
    public static void Reload() => _current = Load();

    public static string LogoPath => Path.Combine(AppPaths.MachineData, "logo.png");
    public static string IconPath => Path.Combine(AppPaths.MachineData, "icon.png");

    static Branding Load()
    {
        var file = Path.Combine(AppPaths.MachineData, "branding.json");
        Branding b;
        try { b = Json.ReadFile<Branding>(file) ?? new Branding(); }
        catch { b = new Branding(); }
        b.LoadedFrom = File.Exists(file) ? file : null;
        b.ResolvedLogoPath = Usable(LogoPath);
        b.ResolvedIconPath = Usable(IconPath);
        return b;
    }

    /// <summary>A branding image is used only if it exists and looks like a PNG; otherwise the built-in artwork is used.</summary>
    static string? Usable(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length < 8 || info.Length > 5 * 1024 * 1024) return null;
            Span<byte> sig = stackalloc byte[8];
            using var fs = File.OpenRead(path);
            if (fs.Read(sig) != 8) return null;
            return sig[0] == 0x89 && sig[1] == 0x50 && sig[2] == 0x4E && sig[3] == 0x47 ? path : null;
        }
        catch { return null; }
    }

    /// <summary>A value that changes when any branding file changes (cheap to poll).</summary>
    public static string Stamp()
    {
        static string S(string p) { try { var f = new FileInfo(p); return f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : "-"; } catch { return "?"; } }
        return $"{S(Path.Combine(AppPaths.MachineData, "branding.json"))}|{S(LogoPath)}|{S(IconPath)}";
    }

    public static string? Sha256(string? path)
    {
        try { return path != null && File.Exists(path) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))) : null; }
        catch { return null; }
    }

    /// <summary>
    /// Saves machine-wide branding (requires write access to ProgramData\SoftwareCentre). Pass a PNG path to replace an
    /// image, "" to remove it (use the built-in one), or null to keep it.
    /// </summary>
    public static void SaveMachine(string? newLogo, string? newIcon)
    {
        AppPaths.Ensure(AppPaths.MachineData);
        Replace(LogoPath, newLogo);
        Replace(IconPath, newIcon);
        var b = new Branding
        {
            LogoFile = File.Exists(LogoPath) ? "logo.png" : null,
            IconFile = File.Exists(IconPath) ? "icon.png" : null,
            SavedAt = DateTimeOffset.Now,
        };
        Json.WriteFile(Path.Combine(AppPaths.MachineData, "branding.json"), b);
        Reload();
    }

    static void Replace(string dest, string? source)
    {
        if (source == null) return;
        if (source.Length == 0)
        {
            if (File.Exists(dest)) File.Delete(dest);
            return;
        }
        if (!File.Exists(source) || Usable(source) == null) throw new InvalidDataException($"{Path.GetFileName(source)} is not a PNG image.");
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) return;
        var tmp = dest + ".tmp";
        File.Copy(source, tmp, true);
        File.Move(tmp, dest, true);
    }

    public static void ResetMachine() => SaveMachine("", "");
}
