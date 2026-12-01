namespace SoftwareCentre.Core.Util;

/// <summary>Minimal semantic-version comparison (1.2.3, 1.2.3-beta.4). Pre-releases sort before the release.</summary>
public static class SemVer
{
    public static int Compare(string? a, string? b)
    {
        var (na, pa) = Split(a);
        var (nb, pb) = Split(b);
        for (int i = 0; i < Math.Max(na.Length, nb.Length); i++)
        {
            var x = i < na.Length ? na[i] : 0;
            var y = i < nb.Length ? nb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (pa.Length == 0 && pb.Length == 0) return 0;
        if (pa.Length == 0) return 1;
        if (pb.Length == 0) return -1;
        var sa = pa.Split('.');
        var sb = pb.Split('.');
        for (int i = 0; i < Math.Max(sa.Length, sb.Length); i++)
        {
            if (i >= sa.Length) return -1;
            if (i >= sb.Length) return 1;
            var ia = int.TryParse(sa[i], out var va);
            var ib = int.TryParse(sb[i], out var vb);
            int c = ia && ib ? va.CompareTo(vb) : ia ? -1 : ib ? 1 : string.CompareOrdinal(sa[i], sb[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;

    static (int[] nums, string pre) Split(string? v)
    {
        v = (v ?? "0").Trim().TrimStart('v', 'V').Split('+')[0];
        var dash = v.IndexOf('-');
        var core = dash >= 0 ? v[..dash] : v;
        var pre = dash >= 0 ? v[(dash + 1)..] : "";
        var nums = core.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        return (nums, pre);
    }
}
