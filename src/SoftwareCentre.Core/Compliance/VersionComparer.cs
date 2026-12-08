using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Compliance;

/// <summary>
/// Provider-specific version comparison (never plain string comparison): dpkg rules for apt, rpmvercmp for
/// dnf/yum/zypper, and numeric dotted comparison for winget and Chocolatey.
/// </summary>
public static class VersionComparer
{
    public static int Compare(string? a, string? b, PackageFamily? linuxFamily)
    {
        if (a == b) return 0;
        if (a == null) return -1;
        if (b == null) return 1;
        return linuxFamily switch
        {
            PackageFamily.Apt => Deb(a, b),
            PackageFamily.Dnf or PackageFamily.Yum or PackageFamily.Zypper => Rpm(a, b),
            _ => SemVer.Compare(a, b),
        };
    }

    /// <summary>First number of the version (for spotting major upgrades); null if there isn't one.</summary>
    public static int? Major(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var s = v.Trim();
        var colon = s.IndexOf(':');
        if (colon is > 0 and < 4 && s[..colon].All(char.IsDigit)) s = s[(colon + 1)..];
        var digits = new string(s.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var m) ? m : null;
    }

    // ---------------------------------------------------------------- Debian (dpkg)

    public static int Deb(string a, string b)
    {
        Split(a, out var ea, out var ua, out var ra);
        Split(b, out var eb, out var ub, out var rb);
        if (ea != eb) return ea.CompareTo(eb);
        var c = DebPart(ua, ub);
        return c != 0 ? c : DebPart(ra, rb);

        static void Split(string v, out long epoch, out string upstream, out string revision)
        {
            epoch = 0;
            var colon = v.IndexOf(':');
            if (colon > 0 && long.TryParse(v[..colon], out var e)) { epoch = e; v = v[(colon + 1)..]; }
            var dash = v.LastIndexOf('-');
            upstream = dash > 0 ? v[..dash] : v;
            revision = dash > 0 ? v[(dash + 1)..] : "";
        }
    }

    static int Order(char c) => c == '~' ? -1 : char.IsDigit(c) ? 0 : char.IsLetter(c) ? c : c + 256;

    static int DebPart(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            var firstDiff = 0;
            while ((i < a.Length && !char.IsDigit(a[i])) || (j < b.Length && !char.IsDigit(b[j])))
            {
                var ac = i < a.Length ? Order(a[i]) : 0;
                var bc = j < b.Length ? Order(b[j]) : 0;
                if (ac != bc) return ac - bc;
                i++;
                j++;
            }
            while (i < a.Length && a[i] == '0') i++;
            while (j < b.Length && b[j] == '0') j++;
            while (i < a.Length && char.IsDigit(a[i]) && j < b.Length && char.IsDigit(b[j]))
            {
                if (firstDiff == 0) firstDiff = a[i] - b[j];
                i++;
                j++;
            }
            if (i < a.Length && char.IsDigit(a[i])) return 1;
            if (j < b.Length && char.IsDigit(b[j])) return -1;
            if (firstDiff != 0) return firstDiff;
        }
        return 0;
    }

    // ---------------------------------------------------------------- RPM (rpmvercmp on epoch:version-release)

    public static int Rpm(string a, string b)
    {
        Split(a, out var ea, out var va, out var ra);
        Split(b, out var eb, out var vb, out var rb);
        if (ea != eb) return ea.CompareTo(eb);
        var c = RpmVerCmp(va, vb);
        return c != 0 || ra.Length == 0 || rb.Length == 0 ? c : RpmVerCmp(ra, rb);

        static void Split(string v, out long epoch, out string version, out string release)
        {
            epoch = 0;
            var colon = v.IndexOf(':');
            if (colon > 0 && long.TryParse(v[..colon], out var e)) { epoch = e; v = v[(colon + 1)..]; }
            var dash = v.LastIndexOf('-');
            version = dash > 0 ? v[..dash] : v;
            release = dash > 0 ? v[(dash + 1)..] : "";
        }
    }

    static int RpmVerCmp(string a, string b)
    {
        if (a == b) return 0;
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            while (i < a.Length && !char.IsLetterOrDigit(a[i]) && a[i] != '~' && a[i] != '^') i++;
            while (j < b.Length && !char.IsLetterOrDigit(b[j]) && b[j] != '~' && b[j] != '^') j++;
            var at = i < a.Length && a[i] == '~';
            var bt = j < b.Length && b[j] == '~';
            if (at || bt)
            {
                if (!at) return 1;
                if (!bt) return -1;
                i++; j++;
                continue;
            }
            var ac = i < a.Length && a[i] == '^';
            var bc = j < b.Length && b[j] == '^';
            if (ac || bc)
            {
                if (i >= a.Length) return -1;
                if (j >= b.Length) return 1;
                if (!ac) return 1;
                if (!bc) return -1;
                i++; j++;
                continue;
            }
            if (i >= a.Length || j >= b.Length) break;
            var numeric = char.IsDigit(a[i]);
            int si = i, sj = j;
            if (numeric)
            {
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;
            }
            else
            {
                while (i < a.Length && char.IsLetter(a[i])) i++;
                while (j < b.Length && char.IsLetter(b[j])) j++;
            }
            var sa = a[si..i];
            var sb = b[sj..j];
            if (sb.Length == 0) return numeric ? 1 : -1;
            if (numeric)
            {
                sa = sa.TrimStart('0');
                sb = sb.TrimStart('0');
                if (sa.Length != sb.Length) return sa.Length > sb.Length ? 1 : -1;
            }
            var c = string.CompareOrdinal(sa, sb);
            if (c != 0) return c < 0 ? -1 : 1;
        }
        if (i >= a.Length && j >= b.Length) return 0;
        return i >= a.Length ? -1 : 1;
    }
}
