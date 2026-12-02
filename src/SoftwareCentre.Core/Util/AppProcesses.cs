using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace SoftwareCentre.Core.Util;

/// <summary>
/// Finds running processes that belong to an installed app (best effort): the app's install folders come from its
/// Windows "Programs and Features" entries (InstallLocation, DisplayIcon, uninstaller path), and any process whose
/// executable lives in one of those folders counts as the app being open.
/// </summary>
public static class AppProcesses
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);
    const uint QueryLimitedInformation = 0x1000;

    static string? ImagePath(Process p)
    {
        var h = OpenProcess(QueryLimitedInformation, false, p.Id);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Folders the app is installed in, found by matching its name against installed programs.</summary>
    public static List<string> InstallFolders(string appName)
    {
        var want = Norm(appName);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (want.Length < 3) return folders.ToList();
        var roots = new List<RegistryKey>();
        try
        {
            roots.Add(Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")!);
            roots.Add(Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")!);
            foreach (var sid in Registry.Users.GetSubKeyNames().Where(n => n.StartsWith("S-1-5-21-") && !n.EndsWith("_Classes")))
                roots.Add(Registry.Users.OpenSubKey($@"{sid}\Software\Microsoft\Windows\CurrentVersion\Uninstall")!);
        }
        catch { }

        foreach (var root in roots.Where(r => r != null))
        {
            using (root)
            {
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var k = root.OpenSubKey(name);
                        var display = k?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(display)) continue;
                        var have = Norm(display);
                        if (have.Length < 3 || !(have.StartsWith(want) || want.StartsWith(have))) continue;
                        Add(k!.GetValue("InstallLocation") as string, isFile: false);
                        Add(k.GetValue("DisplayIcon") as string, isFile: true);
                        Add(k.GetValue("UninstallString") as string, isFile: true);
                    }
                    catch { }
                }
            }
        }
        return folders.ToList();

        void Add(string? value, bool isFile)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var v = value.Trim();
            if (v.StartsWith('"'))
            {
                var end = v.IndexOf('"', 1);
                v = end > 0 ? v[1..end] : v.Trim('"');
            }
            else if (isFile)
            {
                var i = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (i > 0) v = v[..(i + 4)];
            }
            v = v.Split(',')[0].Trim();
            if (v.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                var dir = isFile ? Path.GetDirectoryName(v) : v;
                if (string.IsNullOrWhiteSpace(dir)) return;
                dir = Path.GetFullPath(dir).TrimEnd('\\');
                // Never treat shared or system folders as the app's folder.
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                var shared = new[]
                {
                    windows, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                };
                if (dir.Length < 8 || shared.Any(s => string.Equals(s.TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase))
                    || dir.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
                    || dir.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) || dir.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase)) return;
                folders.Add(dir);
            }
            catch { }
        }
    }

    /// <summary>Running processes of the app (by name match against installed programs).</summary>
    public static List<Process> Find(string appName)
    {
        var folders = InstallFolders(appName).Select(f => f + "\\").ToList();
        var list = new List<Process>();
        if (folders.Count == 0) return list;
        var self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            if (p.Id == self || p.Id <= 4) { p.Dispose(); continue; }
            var path = ImagePath(p);
            if (path != null && folders.Any(f => path.StartsWith(f, StringComparison.OrdinalIgnoreCase))) list.Add(p);
            else p.Dispose();
        }
        return list;
    }

    /// <summary>Closes the processes: politely (close the main window) first, then forcibly.</summary>
    public static async Task CloseAsync(List<Process> processes, CancellationToken ct)
    {
        foreach (var p in processes) { try { p.CloseMainWindow(); } catch { } }
        await Task.Delay(TimeSpan.FromSeconds(8), ct);
        foreach (var p in processes)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
    }
}
