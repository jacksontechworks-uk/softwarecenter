using System.Text.RegularExpressions;

namespace SoftwareCentre.Core.Linux;

/// <summary>Distro-specific commands and output parsing for apt, dnf/yum and zypper.</summary>
public static class LinuxOps
{
    public static string Quote(string s) => "'" + s.Replace("'", "'\"'\"'") + "'";

    static readonly Regex SafeName = new(@"^[A-Za-z0-9][A-Za-z0-9.+_:~-]*$");
    public static bool IsSafePackageName(string name) => SafeName.IsMatch(name);

    public const string ProbeCommand =
        "cat /etc/os-release 2>/dev/null; echo '---'; uname -r; echo '---'; " +
        "for m in apt-get dnf yum zypper; do command -v $m >/dev/null 2>&1 && echo $m; done";

    public static LinuxOsInfo ParseProbe(string output)
    {
        var parts = output.Split("---");
        var os = new LinuxOsInfo();
        foreach (var line in parts[0].Split('\n'))
        {
            var i = line.IndexOf('=');
            if (i <= 0) continue;
            var key = line[..i].Trim();
            var value = line[(i + 1)..].Trim().Trim('"');
            switch (key)
            {
                case "PRETTY_NAME": os.PrettyName = value; break;
                case "ID": os.Id = value; break;
                case "ID_LIKE": os.IdLike = value; break;
                case "VERSION_ID": os.VersionId = value; break;
            }
        }
        if (parts.Length > 1) os.Kernel = parts[1].Trim();
        var managers = parts.Length > 2 ? parts[2].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : Array.Empty<string>();
        os.Family = managers.Contains("apt-get") ? PackageFamily.Apt
            : managers.Contains("dnf") ? PackageFamily.Dnf
            : managers.Contains("yum") ? PackageFamily.Yum
            : managers.Contains("zypper") ? PackageFamily.Zypper
            : PackageFamily.Unknown;
        if (os.PrettyName.Length == 0) os.PrettyName = $"{os.Id} {os.VersionId}".Trim();
        return os;
    }

    /// <summary>Name of a policy package on this family (RPM name override for dnf/yum/zypper).</summary>
    public static string NameFor(PackageFamily f, string aptName, string? rpmName) =>
        f is PackageFamily.Dnf or PackageFamily.Yum or PackageFamily.Zypper && !string.IsNullOrWhiteSpace(rpmName) ? rpmName! : aptName;

    /// <summary>Finishes any dpkg work a stopped or crashed run left half-done.</summary>
    const string AptFix = "dpkg --configure -a 1>&2; ";
    const string Apt = "DEBIAN_FRONTEND=noninteractive apt-get -y -q -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold";

    /// <summary>Refreshes package lists and lists available updates (one line per package, parsed by <see cref="ParseUpdates"/>).</summary>
    public static string CheckUpdatesCommand(PackageFamily f) => f switch
    {
        PackageFamily.Apt => "apt-get update -q 1>&2; apt list --upgradable 2>/dev/null",
        PackageFamily.Dnf => "dnf -q check-update --refresh 2>/dev/null; echo '---SECURITY---'; dnf -q updateinfo list --security --updates 2>/dev/null",
        PackageFamily.Yum => "yum -q check-update 2>/dev/null; echo '---SECURITY---'; yum -q updateinfo list security 2>/dev/null",
        PackageFamily.Zypper => "zypper -n refresh 1>&2; zypper -q -n list-updates 2>/dev/null; echo '---SECURITY---'; zypper -q -n list-patches --category security 2>/dev/null",
        _ => "true",
    };

    /// <summary>Refreshes the package lists (its output is shown live).</summary>
    public static string RefreshCommand(PackageFamily f) => f switch
    {
        PackageFamily.Apt => "apt-get update",
        PackageFamily.Dnf => "dnf makecache --refresh",
        PackageFamily.Yum => "yum makecache",
        PackageFamily.Zypper => "zypper -n refresh",
        _ => "true",
    };

    /// <summary>Lists updates from the package lists already refreshed.</summary>
    public static string ListUpdatesCommand(PackageFamily f) =>
        CheckUpdatesCommand(f).Replace("apt-get update -q 1>&2; ", "").Replace(" --refresh", "").Replace("zypper -n refresh 1>&2; ", "");

    /// <summary>Compares versions as package managers print them, ignoring an epoch prefix ("1:").</summary>
    public static bool SameVersion(string? a, string? b)
    {
        static string Norm(string? v) { v = (v ?? "").Trim(); var i = v.IndexOf(':'); return i is > 0 and < 4 && v[..i].All(char.IsDigit) ? v[(i + 1)..] : v; }
        return a != null && b != null && Norm(a) == Norm(b);
    }

    public static List<LinuxUpdate> ParseUpdates(PackageFamily f, string output)
    {
        var list = new List<LinuxUpdate>();
        if (f == PackageFamily.Apt)
        {
            // name/suite version arch [upgradable from: old]
            var rx = new Regex(@"^(?<name>[^/\s]+)/(?<suite>\S+)\s+(?<ver>\S+)\s+\S+(?:\s+\[upgradable from:\s*(?<old>[^\]]+)\])?");
            foreach (var line in output.Split('\n'))
            {
                var m = rx.Match(line.Trim());
                if (!m.Success) continue;
                var suite = m.Groups["suite"].Value;
                list.Add(new LinuxUpdate
                {
                    Name = m.Groups["name"].Value, Available = m.Groups["ver"].Value, Installed = m.Groups["old"].Success ? m.Groups["old"].Value.Trim() : null,
                    Repo = suite, Security = suite.Contains("security", StringComparison.OrdinalIgnoreCase),
                });
            }
            return list;
        }

        var halves = output.Split("---SECURITY---");
        var security = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (halves.Length > 1)
        {
            foreach (var line in halves[1].Split('\n'))
            {
                var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f == PackageFamily.Zypper)
                {
                    // zypper list-patches is a table of patches, not packages: note the patch names.
                    var c = line.Split('|').Select(x => x.Trim()).ToArray();
                    if (c.Length > 2 && c[1].Length > 0 && c[1] != "Name") security.Add(c[1]);
                    continue;
                }
                // ALSA-2024:1234 Important/Sec. package-1.2-3.el9.x86_64
                if (cols.Length >= 3) security.Add(StripNevra(cols[^1]));
            }
        }
        foreach (var line in halves[0].Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith("Obsoleting", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Last metadata", StringComparison.OrdinalIgnoreCase)) continue;
            if (f == PackageFamily.Zypper)
            {
                // v | Repository | Name | Current Version | Available Version | Arch
                var c = t.Split('|').Select(x => x.Trim()).ToArray();
                if (c.Length >= 6 && c[0] == "v")
                    list.Add(new LinuxUpdate { Name = c[2], Installed = c[3], Available = c[4], Repo = c[1] });
                continue;
            }
            // name.arch  version  repo
            var cols = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length != 3 || !cols[0].Contains('.')) continue;
            var name = cols[0][..cols[0].LastIndexOf('.')];
            list.Add(new LinuxUpdate { Name = name, Available = cols[1], Repo = cols[2], Security = security.Contains(name) });
        }
        return list;
    }

    /// <summary>"openssl-libs-3.0.7-25.el9_3.x86_64" → "openssl-libs".</summary>
    static string StripNevra(string nevra)
    {
        var s = nevra;
        var dot = s.LastIndexOf('.');
        if (dot > 0) s = s[..dot];                          // arch
        for (var i = 0; i < 2; i++)                           // release, version
        {
            var dash = s.LastIndexOf('-');
            if (dash > 0) s = s[..dash];
        }
        return s;
    }

    public static string RebootRequiredCommand(PackageFamily f) => f switch
    {
        PackageFamily.Apt => "[ -f /var/run/reboot-required ] && echo REBOOT || echo OK",
        PackageFamily.Dnf or PackageFamily.Yum => "if command -v needs-restarting >/dev/null 2>&1; then needs-restarting -r >/dev/null 2>&1 && echo OK || echo REBOOT; else echo OK; fi",
        PackageFamily.Zypper => "zypper -q needs-rebooting >/dev/null 2>&1; [ $? -eq 102 ] && echo REBOOT || echo OK",
        _ => "echo OK",
    };

    public static string InstalledCommand(PackageFamily f, IEnumerable<string> names)
    {
        var list = string.Join(" ", names.Where(IsSafePackageName).Select(Quote));
        if (list.Length == 0) return "true";
        return f == PackageFamily.Apt
            ? $"for p in {list}; do v=$(dpkg-query -W -f='${{Status}} ${{Version}}' \"$p\" 2>/dev/null); case \"$v\" in 'install ok installed '*) echo \"$p ${{v##* }}\";; *) echo \"$p -\";; esac; done"
            : $"for p in {list}; do v=$(rpm -q --qf '%{{VERSION}}-%{{RELEASE}}' \"$p\" 2>/dev/null) && echo \"$p $v\" || echo \"$p -\"; done";
    }

    public static List<LinuxPackageState> ParseInstalled(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(' ', 2))
            .Where(p => p.Length == 2)
            .Select(p => new LinuxPackageState { Name = p[0], Version = p[1] == "-" ? null : p[1] })
            .ToList();

    public static string InstallCommand(PackageFamily f, IEnumerable<string> names)
    {
        var list = string.Join(" ", names.Where(IsSafePackageName).Select(Quote));
        return f switch
        {
            PackageFamily.Apt => $"{AptFix}{Apt} install {list}",
            PackageFamily.Dnf => $"dnf -y install {list}",
            PackageFamily.Yum => $"yum -y install {list}",
            PackageFamily.Zypper => $"zypper -n install {list}",
            _ => "false",
        };
    }

    public static string RemoveCommand(PackageFamily f, IEnumerable<string> names)
    {
        var list = string.Join(" ", names.Where(IsSafePackageName).Select(Quote));
        return f switch
        {
            PackageFamily.Apt => $"{Apt} remove {list}",
            PackageFamily.Dnf => $"dnf -y remove {list}",
            PackageFamily.Yum => $"yum -y remove {list}",
            PackageFamily.Zypper => $"zypper -n remove {list}",
            _ => "false",
        };
    }

    /// <summary>
    /// Installs updates: all, security-only, or just the named packages. Held packages are left out (apt: marked held
    /// for the duration; dnf/yum: --exclude; zypper: package locks).
    /// </summary>
    public static string UpgradeCommand(PackageFamily f, LinuxUpdateScope scope, IReadOnlyCollection<string> only, IReadOnlyCollection<string> held, IReadOnlyCollection<string> securityNames)
    {
        var onlyList = string.Join(" ", only.Where(IsSafePackageName).Select(Quote));
        var heldSafe = held.Where(IsSafePackageName).ToList();
        switch (f)
        {
            case PackageFamily.Apt:
            {
                var hold = heldSafe.Count > 0 ? $"apt-mark hold {string.Join(" ", heldSafe.Select(Quote))} >/dev/null; " : "";
                var unhold = heldSafe.Count > 0 ? $"; rc=$?; apt-mark unhold {string.Join(" ", heldSafe.Select(Quote))} >/dev/null; exit $rc" : "";
                if (onlyList.Length > 0) return $"{AptFix}{hold}{Apt} install --only-upgrade {onlyList}{unhold}";
                if (scope == LinuxUpdateScope.SecurityOnly)
                {
                    var sec = string.Join(" ", securityNames.Where(n => IsSafePackageName(n) && !heldSafe.Contains(n)).Select(Quote));
                    return sec.Length == 0 ? "echo 'No security updates.'" : $"{AptFix}{Apt} install --only-upgrade {sec}";
                }
                return $"{AptFix}{hold}{Apt} upgrade{unhold}";
            }
            case PackageFamily.Dnf:
            case PackageFamily.Yum:
            {
                var tool = f == PackageFamily.Dnf ? "dnf" : "yum";
                var exclude = heldSafe.Count > 0 ? " " + string.Join(" ", heldSafe.Select(h => $"--exclude={Quote(h)}")) : "";
                if (onlyList.Length > 0) return $"{tool} -y upgrade{exclude} {onlyList}";
                return scope == LinuxUpdateScope.SecurityOnly ? $"{tool} -y upgrade --security{exclude}" : $"{tool} -y upgrade{exclude}";
            }
            case PackageFamily.Zypper:
            {
                var lockCmd = heldSafe.Count > 0 ? $"zypper -q addlock {string.Join(" ", heldSafe.Select(Quote))}; " : "";
                var unlock = heldSafe.Count > 0 ? $"; rc=$?; zypper -q removelock {string.Join(" ", heldSafe.Select(Quote))}; exit $rc" : "";
                if (onlyList.Length > 0) return $"{lockCmd}zypper -n update {onlyList}{unlock}";
                return scope == LinuxUpdateScope.SecurityOnly ? $"{lockCmd}zypper -n patch --category security{unlock}" : $"{lockCmd}zypper -n update{unlock}";
            }
            default: return "false";
        }
    }

    public static string WallCommand(string message) => $"echo {Quote(message)} | wall 2>/dev/null || true";

    /// <summary>shutdown -r +minutes or at HH:MM, with a message to signed-in users.</summary>
    public static string RestartCommand(string when, string message) => $"shutdown -r {when} {Quote(message)}";

    /// <summary>Points apt at the server's caching proxy for plain-HTTP sources (HTTPS sources keep going direct).</summary>
    public static string AptProxyOnCommand(string proxyUrl) =>
        $"printf '%s\\n' {Quote($"// Managed by Software Centre: download packages through the server's cache.")} {Quote($"Acquire::http::Proxy \"{proxyUrl}\";")} > /etc/apt/apt.conf.d/90softwarecentre-proxy";

    public const string AptProxyOffCommand = "rm -f /etc/apt/apt.conf.d/90softwarecentre-proxy";
}
