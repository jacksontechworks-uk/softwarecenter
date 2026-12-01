namespace SoftwareCentre.Core;

/// <summary>Well-known locations. The internal folder/service names never change; only the display brand does.</summary>
public static class AppPaths
{
    public const string InternalName = "SoftwareCentre";
    public const string ExeName = "SoftwareCentre.exe";
    public const string AgentServiceName = "SoftwareCentreAgent";
    public const string ServerServiceName = "SoftwareCentreServer";
    public const string SetupServiceName = "SoftwareCentreSetup";
    public const string AgentPipeName = "SoftwareCentreAgent";
    public const string TrayRunValueName = "SoftwareCentreTray";
    public const string AgentRegistryKey = @"SOFTWARE\SoftwareCentre\Agent";
    public const int DefaultServerPort = 8531;

    public static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);
    public static string ExeDirectory => Path.GetDirectoryName(ExePath) ?? AppContext.BaseDirectory;

    public static string MachineData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), InternalName);
    public static string UserData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), InternalName);
    public static string ServerData => Path.Combine(MachineData, "Server");
    public static string AgentData => Path.Combine(MachineData, "Agent");
    public static string MachineLogs => Path.Combine(MachineData, "Logs");
    public static string UserLogs => Path.Combine(UserData, "Logs");

    /// <summary>Where the server role and the agent run from (services need a stable path).</summary>
    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), InternalName);
    public static string InstalledExe => Path.Combine(InstallDirectory, ExeName);

    /// <summary>Per-user stable copy used by the user-level auto-update scheduled task.</summary>
    public static string UserInstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", InternalName);

    public static string Ensure(string directory)
    {
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static bool IsRunningFromInstallDirectory =>
        string.Equals(Path.GetFullPath(ExeDirectory).TrimEnd('\\'), Path.GetFullPath(InstallDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
