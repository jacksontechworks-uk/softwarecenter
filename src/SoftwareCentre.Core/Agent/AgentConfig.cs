using Microsoft.Win32;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Agent;

/// <summary>
/// Agent connection settings. Seeded from HKLM\SOFTWARE\SoftwareCentre\Agent (written by the MSI, the in-app
/// installer and remote deployment) and persisted with the issued credentials in %ProgramData%\SoftwareCentre\Agent\agent.json
/// (folder restricted to SYSTEM and Administrators).
/// </summary>
public sealed class AgentConfig
{
    public string? ServerUrl { get; set; }
    public string? Thumbprint { get; set; }
    public string? EnrolmentToken { get; set; }
    public string? AgentId { get; set; }
    public string? Token { get; set; }
    public string? Code { get; set; }
    public string? ReplaceCode { get; set; }
    public string? JoinKey { get; set; }
    /// <summary>Identifier of the policy this computer is in (sent when joining another server).</summary>
    public string? PolicyCode { get; set; }
    /// <summary>Addresses the server said it can be reached on (tried, with the same certificate pin, if the usual one fails).</summary>
    public List<string> KnownEndpoints { get; set; } = new();

    // Run mode (1.0.9.1). Set on the server (Computers page) or on the workstation (by an administrator). The newer
    // choice wins, unless the server has locked it.
    public Protocol.AgentRunMode? LocalRunMode { get; set; }
    public DateTimeOffset? LocalRunModeAt { get; set; }
    public Protocol.AgentRunMode? ServerRunMode { get; set; }
    public DateTimeOffset? ServerRunModeAt { get; set; }
    public bool RunModeLocked { get; set; }

    /// <summary>The run mode in effect and where it came from ("server", "workstation" or "default").</summary>
    public (Protocol.AgentRunMode Mode, string Source) EffectiveRunMode()
    {
        if (ServerRunMode is { } locked && RunModeLocked) return (locked, "server");
        if (LocalRunMode is { } local && (ServerRunMode == null || (LocalRunModeAt ?? DateTimeOffset.MinValue) >= (ServerRunModeAt ?? DateTimeOffset.MinValue)))
            return (local, "workstation");
        if (ServerRunMode is { } server) return (server, "server");
        return (Protocol.AgentRunMode.System, "default");
    }

    static string FilePath => Path.Combine(AppPaths.AgentData, "agent.json");

    public bool HasServer => !string.IsNullOrWhiteSpace(ServerUrl);
    public bool IsRegistered => !string.IsNullOrWhiteSpace(AgentId) && !string.IsNullOrWhiteSpace(Token);

    public static AgentConfig Load()
    {
        var cfg = Json.ReadFile<AgentConfig>(FilePath) ?? new AgentConfig();
        var (url, thumb, enrol) = ReadRegistry();
        var replace = ReadRegistryValue("ReplaceCode");
        if (!string.IsNullOrWhiteSpace(replace) && !cfg.IsRegistered) cfg.ReplaceCode = replace;
        var join = ReadRegistryValue("JoinKey");
        if (!string.IsNullOrWhiteSpace(join)) cfg.JoinKey = join;
        if (!string.IsNullOrWhiteSpace(url))
        {
            var normalised = ServerCertificate.NormaliseServerUrl(url);
            var serverChanged = !string.Equals(normalised, cfg.ServerUrl, StringComparison.OrdinalIgnoreCase)
                                || !string.Equals(ServerCertificate.Normalise(thumb), ServerCertificate.Normalise(cfg.Thumbprint), StringComparison.OrdinalIgnoreCase);
            if (serverChanged)
            {
                cfg.ServerUrl = normalised;
                cfg.Thumbprint = ServerCertificate.Normalise(thumb);
                cfg.AgentId = null;
                cfg.Token = null;
                cfg.KnownEndpoints.Clear();      // addresses of the previous server
            }
            if (!string.IsNullOrWhiteSpace(enrol)) cfg.EnrolmentToken = enrol;
        }
        return cfg;
    }

    public void Save()
    {
        SelfDeploy.LockDownDirectory(AppPaths.AgentData);
        Json.WriteFile(FilePath, this);
    }

    public static (string? url, string? thumb, string? enrol) ReadRegistry()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(AppPaths.AgentRegistryKey);
            return (k?.GetValue("ServerUrl") as string, k?.GetValue("Thumbprint") as string, k?.GetValue("EnrolmentToken") as string);
        }
        catch { return (null, null, null); }
    }

    static string? ReadRegistryValue(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(AppPaths.AgentRegistryKey);
            return k?.GetValue(name) as string;
        }
        catch { return null; }
    }

    public static void WriteRegistry(string serverUrl, string thumbprint, string? enrolmentToken, string? replaceCode = null, string? joinKey = null)
    {
        using var k = Registry.LocalMachine.CreateSubKey(AppPaths.AgentRegistryKey);
        if (string.IsNullOrWhiteSpace(joinKey)) k.DeleteValue("JoinKey", false);
        else k.SetValue("JoinKey", joinKey.Trim());
        if (string.IsNullOrWhiteSpace(replaceCode)) k.DeleteValue("ReplaceCode", false);
        else k.SetValue("ReplaceCode", replaceCode.Trim().ToUpperInvariant());
        k.SetValue("ServerUrl", serverUrl);
        k.SetValue("Thumbprint", ServerCertificate.Normalise(thumbprint));
        if (string.IsNullOrWhiteSpace(enrolmentToken)) k.DeleteValue("EnrolmentToken", false);
        else k.SetValue("EnrolmentToken", enrolmentToken);
    }

    /// <summary>Moves the agent to another address of the same server (same certificate), keeping its registration.</summary>
    public void SwitchServerUrl(string url)
    {
        ServerUrl = ServerCertificate.NormaliseServerUrl(url);
        Save();
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey(AppPaths.AgentRegistryKey);
            k.SetValue("ServerUrl", ServerUrl);
        }
        catch { }
    }

    /// <summary>The enrolment token is single-purpose; remove it from the registry once registration succeeds.</summary>
    public static void ClearRegistryEnrolmentToken()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(AppPaths.AgentRegistryKey, true);
            k?.DeleteValue("EnrolmentToken", false);
            k?.DeleteValue("ReplaceCode", false);
            k?.DeleteValue("JoinKey", false);
        }
        catch { }
    }
}
