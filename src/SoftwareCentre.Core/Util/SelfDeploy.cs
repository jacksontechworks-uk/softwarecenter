using System.Security.AccessControl;
using System.Security.Principal;

namespace SoftwareCentre.Core.Util;

/// <summary>
/// There is no installer: services and scheduled tasks run from a copy of this same exe in Program Files.
/// </summary>
public static class SelfDeploy
{
    public static bool CopySelfTo(string destination)
    {
        var src = AppPaths.ExePath;
        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        if (File.Exists(destination))
        {
            var s = new FileInfo(src);
            var d = new FileInfo(destination);
            if (s.Length == d.Length && FileVersion(src) == FileVersion(destination)) return false;
            // Rename the running/locked copy out of the way, then copy.
            var old = destination + ".old";
            try { if (File.Exists(old)) File.Delete(old); } catch { }
            try { File.Move(destination, old); } catch { }
        }
        File.Copy(src, destination, true);

        // Carry branding alongside the exe.
        foreach (var extra in new[] { "branding.json", "logo.png" })
        {
            var e = Path.Combine(AppPaths.ExeDirectory, extra);
            if (File.Exists(e))
            {
                try { File.Copy(e, Path.Combine(Path.GetDirectoryName(destination)!, extra), true); } catch { }
            }
        }
        return true;
    }

    /// <summary>Ensures %ProgramFiles%\SoftwareCentre\SoftwareCentre.exe exists and is current. Requires elevation.</summary>
    public static string EnsureInstalledCopy()
    {
        CopySelfTo(AppPaths.InstalledExe);
        return AppPaths.InstalledExe;
    }

    public static string? FileVersion(string path)
    {
        try { return System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion; } catch { return null; }
    }

    /// <summary>Restricts a folder to SYSTEM + Administrators (used for server keys and agent tokens).</summary>
    public static void LockDownDirectory(string dir)
    {
        Directory.CreateDirectory(dir);
        var info = new DirectoryInfo(dir);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(true, false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(sec);
    }
}
