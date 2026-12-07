using System.Text.Json.Serialization;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Core.Linux;

public enum PolicyPlatform { Windows = 0, Linux = 1 }

public enum LinuxUpdateScope
{
    /// <summary>Every available package update (like apt upgrade / dnf upgrade).</summary>
    All = 0,
    /// <summary>Security updates only.</summary>
    SecurityOnly = 1,
}

/// <summary>Settings that only apply to Linux policies (Windows policies ignore them).</summary>
public sealed class LinuxPolicySettings
{
    public LinuxUpdateScope Scope { get; set; } = LinuxUpdateScope.All;
    /// <summary>How often the server checks each Linux computer for updates.</summary>
    public int CheckEveryHours { get; set; } = 6;
    /// <summary>Saved sign-in (Settings → Authentication) used for every computer in this policy; null = each computer's own.</summary>
    public string? AuthProfileId { get; set; }
    /// <summary>apt computers download packages through the server's package cache.</summary>
    public bool UsePackageCache { get; set; }
    /// <summary>Tell signed-in users in their terminals (wall) before updates and restarts.</summary>
    public bool NotifyTerminal { get; set; } = true;

    public LinuxPolicySettings Clone() => (LinuxPolicySettings)MemberwiseClone();
}

public enum PackageFamily { Unknown = 0, Apt = 1, Dnf = 2, Yum = 3, Zypper = 4 }

public sealed class LinuxOsInfo
{
    public string PrettyName { get; set; } = "";
    public string Id { get; set; } = "";
    public string IdLike { get; set; } = "";
    public string VersionId { get; set; } = "";
    public string Kernel { get; set; } = "";
    public PackageFamily Family { get; set; }
}

public sealed class LinuxUpdate
{
    public string Name { get; set; } = "";
    public string? Installed { get; set; }
    public string Available { get; set; } = "";
    public bool Security { get; set; }
    public string? Repo { get; set; }
}

public sealed class LinuxPackageState
{
    public string Name { get; set; } = "";
    /// <summary>Installed version, or null when the package isn't installed.</summary>
    public string? Version { get; set; }
}

/// <summary>A Linux computer managed over SSH (no agent).</summary>
public sealed class LinuxHost
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Short unique identifier, e.g. LNX-7K3M9Q.</summary>
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = 22;
    public string? PolicyNodeId { get; set; }
    /// <summary>Sign-in used for this computer when its policy doesn't set one.</summary>
    public string? AuthProfileId { get; set; }
    /// <summary>Pinned SSH host key: algorithm and SHA-256 fingerprint. A different key is refused.</summary>
    public string HostKeyAlgorithm { get; set; } = "";
    public string HostKeySha256 { get; set; } = "";
    public bool HostKeyVerifiedByIpa { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
    public string AddedBy { get; set; } = "";

    public LinuxOsInfo Os { get; set; } = new();
    public DateTimeOffset? LastCheck { get; set; }
    public DateTimeOffset? LastContact { get; set; }
    public string? LastError { get; set; }
    public bool IdentityMismatch { get; set; }
    public List<LinuxUpdate> Updates { get; set; } = new();
    public bool RebootRequired { get; set; }
    public List<LinuxPackageState> Packages { get; set; } = new();
    public List<DeploymentResult> History { get; set; } = new();
    /// <summary>Package names this computer received from its policy at the last apply (to uninstall removed ones).</summary>
    public List<string> AppliedPackages { get; set; } = new();
    public string? LastWindowKey { get; set; }
    public DateTimeOffset? RestartScheduledFor { get; set; }
    public bool OfflineNotified { get; set; }
    public bool RebootNotified { get; set; }

    [JsonIgnore] public bool Reachable => LastError == null && LastContact != null;
}

public enum CredentialType
{
    /// <summary>SSH user with a private key.</summary>
    SshKey = 0,
    /// <summary>SSH user with a password.</summary>
    Password = 1,
    /// <summary>A FreeIPA service user with an SSH key registered in IPA; IPA also lists hosts and their host keys.</summary>
    FreeIpa = 2,
    /// <summary>A Windows administrator account used to install the agent on computers remotely (not used over SSH).</summary>
    Windows = 3,
}

public enum SudoMode
{
    /// <summary>The user may run the package manager with sudo without a password (recommended: a NOPASSWD sudo rule).</summary>
    NoPassword = 0,
    /// <summary>sudo asks for the user's password (sent to sudo over the SSH channel).</summary>
    WithPassword = 1,
    /// <summary>The user is root: no sudo.</summary>
    Root = 2,
}

/// <summary>A saved sign-in: SSH for Linux computers, or a Windows account for installing the agent. Set up from a policy or a computer; secrets are stored encrypted.</summary>
public sealed class CredentialProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public CredentialType Type { get; set; }
    public string Username { get; set; } = "";
    public SudoMode Sudo { get; set; } = SudoMode.NoPassword;
    public string? EncPassword { get; set; }
    public string? EncPrivateKey { get; set; }
    public string? EncPassphrase { get; set; }

    // FreeIPA
    public string? IpaUrl { get; set; }
    public string? IpaUser { get; set; }
    public string? EncIpaPassword { get; set; }
    public string? IpaHostGroup { get; set; }
    /// <summary>Pinned SHA-256 thumbprint of the IPA server's HTTPS certificate (recorded on the first successful test).</summary>
    public string? IpaCertThumbprint { get; set; }
    /// <summary>Check computers' SSH host keys against the keys IPA has on record.</summary>
    public bool VerifyHostKeysWithIpa { get; set; } = true;
}

/// <summary>A credential profile as the console sees it: no secrets, just whether each one is set.</summary>
public sealed class CredentialProfileView
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public CredentialType Type { get; set; }
    public string Username { get; set; } = "";
    public SudoMode Sudo { get; set; }
    public bool HasPassword { get; set; }
    public bool HasPrivateKey { get; set; }
    public bool HasPassphrase { get; set; }
    public string? IpaUrl { get; set; }
    public string? IpaUser { get; set; }
    public bool HasIpaPassword { get; set; }
    public string? IpaHostGroup { get; set; }
    public string? IpaCertThumbprint { get; set; }
    public bool VerifyHostKeysWithIpa { get; set; }
    public int UsedBy { get; set; }

    public static CredentialProfileView From(CredentialProfile p, int usedBy) => new()
    {
        Id = p.Id, Name = p.Name, Type = p.Type, Username = p.Username, Sudo = p.Sudo,
        HasPassword = p.EncPassword != null, HasPrivateKey = p.EncPrivateKey != null, HasPassphrase = p.EncPassphrase != null,
        IpaUrl = p.IpaUrl, IpaUser = p.IpaUser, HasIpaPassword = p.EncIpaPassword != null, IpaHostGroup = p.IpaHostGroup,
        IpaCertThumbprint = p.IpaCertThumbprint, VerifyHostKeysWithIpa = p.VerifyHostKeysWithIpa, UsedBy = usedBy,
    };
}

/// <summary>Create/update a credential profile. Null secrets keep the stored value; "" clears it.</summary>
public sealed class CredentialProfileInput
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public CredentialType Type { get; set; }
    public string Username { get; set; } = "";
    public SudoMode Sudo { get; set; }
    public string? Password { get; set; }
    public string? PrivateKey { get; set; }
    public string? Passphrase { get; set; }
    public string? IpaUrl { get; set; }
    public string? IpaUser { get; set; }
    public string? IpaPassword { get; set; }
    public string? IpaHostGroup { get; set; }
    public bool VerifyHostKeysWithIpa { get; set; } = true;
}

/// <summary>Editable details of a Linux computer.</summary>
public sealed class LinuxHostDetails
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = 22;
}

/// <summary>Add (or test) a Linux computer.</summary>
public sealed class LinuxHostInput
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Port { get; set; } = 22;
    public string? PolicyNodeId { get; set; }
    public string? AuthProfileId { get; set; }
    /// <summary>The host key fingerprint the administrator confirmed after a test (required to add without IPA verification).</summary>
    public string? AcceptHostKeySha256 { get; set; }
}

public sealed class LinuxProbeResult
{
    public bool Connected { get; set; }
    public string? Error { get; set; }
    public string HostKeyAlgorithm { get; set; } = "";
    public string HostKeySha256 { get; set; } = "";
    public bool HostKeyVerifiedByIpa { get; set; }
    public bool HostKeyMismatch { get; set; }
    public LinuxOsInfo? Os { get; set; }
    public bool SudoOk { get; set; }
    public string? SudoMessage { get; set; }
}

public sealed class LinuxActionRequest
{
    /// <summary>check | update | install | restart | security</summary>
    public string Action { get; set; } = "check";
    public List<string> HostIds { get; set; } = new();
    /// <summary>For "update": only these packages (empty = everything allowed by the policy).</summary>
    public List<string> Packages { get; set; } = new();
}

public sealed class IpaHost
{
    public string Fqdn { get; set; } = "";
    public List<string> SshKeyFingerprints { get; set; } = new();
    public bool AlreadyAdded { get; set; }
}

/// <summary>Server-wide Linux settings.</summary>
public sealed class LinuxSettings
{
    /// <summary>Caching proxy for apt computers (plain HTTP; packages stay verified by the distro's own signatures).</summary>
    public bool PackageCacheEnabled { get; set; }
    public int PackageCachePort { get; set; } = 8532;
    public int MaxParallel { get; set; } = 4;
}
