using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

/// <summary>Linux computers, credential profiles and notifications.</summary>
public sealed partial class ServerStore
{
    /// <summary>Raised for events worth telling the administrator about (wired to the notification hub).</summary>
    public Action<NotifyEvent, NotifySeverity, string, string, string?>? Notify { get; set; }

    public List<PolicyNode> PoliciesSnapshot() => Locked(() => Clone(_state.Policies));
    public List<LinuxHost> LinuxHostsSnapshot() => Locked(() => Clone(_state.LinuxHosts));
    public LinuxSettings LinuxSettings => Locked(() => Clone(_state.Linux));

    public void SetLinuxSettings(LinuxSettings s, string by)
    {
        s.PackageCachePort = Math.Clamp(s.PackageCachePort, 1, 65535);
        s.MaxParallel = Math.Clamp(s.MaxParallel, 1, 16);
        Mutate(() => _state.Linux = s);
        AuditLog.Info("Linux", $"Linux settings changed by {by}: package cache {(s.PackageCacheEnabled ? $"on (port {s.PackageCachePort})" : "off")}, {s.MaxParallel} computer(s) at a time.");
    }

    public void UpdateLinuxHost(string id, Action<LinuxHost> change) => Mutate(() =>
    {
        var h = _state.LinuxHosts.FirstOrDefault(x => x.Id == id);
        if (h != null) change(h);
    });

    static string NewLinuxCode(IEnumerable<LinuxHost> hosts)
    {
        const string chars = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var used = hosts.Select(h => h.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var code = "LNX-" + new string(Enumerable.Range(0, 6).Select(_ => chars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
            if (!used.Contains(code)) return code;
        }
    }

    /// <summary>Adds a Linux computer whose host key the administrator confirmed (or FreeIPA verified).</summary>
    public string? AddLinuxHost(LinuxHostInput input, LinuxProbeResult probe, string by)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(input.Address)) return "Enter the computer's address.";
            var name = string.IsNullOrWhiteSpace(input.Name) ? input.Address.Split('.')[0] : input.Name.Trim();
            if (_state.LinuxHosts.Any(h => h.Address.Equals(input.Address.Trim(), StringComparison.OrdinalIgnoreCase) && h.Port == input.Port))
                return $"{input.Address} is already added.";
            if (_state.LinuxHosts.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return $"A Linux computer called {name} already exists.";
            if (!probe.Connected || string.IsNullOrEmpty(probe.HostKeySha256)) return probe.Error ?? "Couldn't connect.";
            if (probe.HostKeyMismatch) return "FreeIPA has a different SSH host key on record for this computer. Not adding it.";
            if (!probe.HostKeyVerifiedByIpa && !string.Equals(input.AcceptHostKeySha256?.TrimEnd('='), probe.HostKeySha256, StringComparison.Ordinal))
                return "Confirm the computer's SSH host key fingerprint first.";
            var target = input.PolicyNodeId != null && _state.Policies.FirstOrDefault(p => p.Id == input.PolicyNodeId) is { } node
                ? (node.IsPolicy && !node.IsLinux ? null : node.Id) : null;
            var host = new LinuxHost
            {
                Code = NewLinuxCode(_state.LinuxHosts), Name = name, Address = input.Address.Trim(), Port = input.Port is > 0 and < 65536 ? input.Port : 22,
                PolicyNodeId = target, AuthProfileId = input.AuthProfileId, HostKeyAlgorithm = probe.HostKeyAlgorithm, HostKeySha256 = probe.HostKeySha256,
                HostKeyVerifiedByIpa = probe.HostKeyVerifiedByIpa, AddedBy = by, Os = probe.Os ?? new LinuxOsInfo(),
            };
            _state.LinuxHosts.Add(host);
            Save();
            AuditLog.Success("Linux", $"Linux computer added by {by}: {host.Name} ({host.Address}:{host.Port}, {host.Os.PrettyName}), {host.Code}, host key {host.HostKeyAlgorithm} SHA256:{host.HostKeySha256}{(host.HostKeyVerifiedByIpa ? " (verified by FreeIPA)" : " (confirmed by the administrator)")}.");
            return null;
        }
    }

    public string? EditLinuxHost(LinuxHostInput input, string by)
    {
        lock (_gate)
        {
            var h = _state.LinuxHosts.FirstOrDefault(x => x.Id == input.Id);
            if (h == null) return "Computer not found.";
            var name = input.Name.Trim();
            if (name.Length > 0 && _state.LinuxHosts.Any(x => x != h && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return $"A Linux computer called {name} already exists.";
            if (name.Length > 0) h.Name = name;
            h.AuthProfileId = input.AuthProfileId;
            Save();
            AuditLog.Info("Linux", $"{h.Name} edited by {by}.");
            return null;
        }
    }

    /// <summary>
    /// Changes a Linux computer's display name, address or SSH port (e.g. after its IP address changed). The pinned host
    /// key stays, so a different machine at the new address is refused. Returns an error, or null.
    /// </summary>
    public string? EditLinuxHostDetails(string id, LinuxHostDetails d, string by, out bool addressChanged)
    {
        addressChanged = false;
        lock (_gate)
        {
            var h = _state.LinuxHosts.FirstOrDefault(x => x.Id == id);
            if (h == null) return "Computer not found.";
            var name = (d.Name ?? "").Trim();
            var address = (d.Address ?? "").Trim();
            if (name.Length == 0) return "Enter a name.";
            if (address.Length == 0 || address.Any(char.IsWhiteSpace) || address.Contains('/')) return "Enter a host name or IP address.";
            if (d.Port is < 1 or > 65535) return "Enter a valid SSH port.";
            if (_state.LinuxHosts.Any(x => x != h && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return $"Another Linux computer is called {name}.";
            if (_state.LinuxHosts.Any(x => x != h && x.Address.Equals(address, StringComparison.OrdinalIgnoreCase) && x.Port == d.Port)) return $"{address}:{d.Port} is already added as another computer.";
            var changes = new List<string>();
            if (h.Name != name) { changes.Add($"name {h.Name} → {name}"); h.Name = name; }
            if (!h.Address.Equals(address, StringComparison.OrdinalIgnoreCase) || h.Port != d.Port)
            {
                changes.Add($"address {h.Address}:{h.Port} → {address}:{d.Port}");
                h.Address = address;
                h.Port = d.Port;
                h.LastError = null;
                h.OfflineNotified = false;
                h.LastCheck = null;   // check again now
                addressChanged = true;
            }
            if (changes.Count == 0) return null;
            Save();
            AuditLog.Info("Linux", $"{h.Code} edited by {by}: {string.Join("; ", changes)}.");
            return null;
        }
    }

    /// <summary>Sets the name shown for a Windows computer (its real host name is kept and still reported by the agent).</summary>
    public string? SetClientDisplayName(string id, string? displayName, string by)
    {
        lock (_gate)
        {
            var c = _state.Clients.FirstOrDefault(x => x.Id == id);
            if (c == null) return "Computer not found.";
            var name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
            if (name != null && name.Length > 64) return "Keep the name under 64 characters.";
            if (c.DisplayName == name) return null;
            AuditLog.Info("Computers", $"{c.Hostname} ({c.Code}) display name {(name == null ? "cleared" : $"set to \"{name}\"")} by {by}.");
            c.DisplayName = name;
            Save();
            return null;
        }
    }

    public bool RemoveLinuxHost(string id, string by)
    {
        lock (_gate)
        {
            var h = _state.LinuxHosts.FirstOrDefault(x => x.Id == id);
            if (h == null) return false;
            _state.LinuxHosts.Remove(h);
            Save();
            AuditLog.Warn("Linux", $"Linux computer {h.Name} ({h.Address}) removed by {by}. Nothing was changed on the computer.");
            return true;
        }
    }

    // ------------------------------------------------------------------ credential profiles

    public CredentialProfile? CredentialProfileRaw(string id) => Locked(() => _state.CredentialProfiles.FirstOrDefault(p => p.Id == id) is { } p ? Clone(p) : null);

    public string? SaveCredentialProfile(CredentialProfileInput input, string by, out string id)
    {
        lock (_gate)
        {
            id = input.Id ?? "";
            if (string.IsNullOrWhiteSpace(input.Name)) return "Give the sign-in a name.";
            if (string.IsNullOrWhiteSpace(input.Username)) return input.Type == CredentialType.Windows ? "Enter the account name." : "Enter the SSH user name.";
            var existing = input.Id == null ? null : _state.CredentialProfiles.FirstOrDefault(p => p.Id == input.Id);
            if (_state.CredentialProfiles.Any(p => p != existing && p.Name.Equals(input.Name.Trim(), StringComparison.OrdinalIgnoreCase))) return $"A sign-in called {input.Name} already exists.";
            var p = existing ?? new CredentialProfile();
            p.Name = input.Name.Trim();
            p.Type = input.Type;
            p.Username = input.Username.Trim();
            p.Sudo = input.Sudo;
            static string? Seal(string? newValue, string? current) => newValue == null ? current : newValue.Length == 0 ? null : SecretBox.Protect(newValue);
            p.EncPassword = Seal(input.Password, p.EncPassword);
            p.EncPrivateKey = Seal(input.PrivateKey, p.EncPrivateKey);
            p.EncPassphrase = Seal(input.Passphrase, p.EncPassphrase);
            p.EncIpaPassword = Seal(input.IpaPassword, p.EncIpaPassword);
            if (!string.Equals(p.IpaUrl, input.IpaUrl?.Trim(), StringComparison.OrdinalIgnoreCase)) p.IpaCertThumbprint = null;   // new server: pin again
            p.IpaUrl = string.IsNullOrWhiteSpace(input.IpaUrl) ? null : input.IpaUrl.Trim();
            p.IpaUser = string.IsNullOrWhiteSpace(input.IpaUser) ? null : input.IpaUser.Trim();
            p.IpaHostGroup = string.IsNullOrWhiteSpace(input.IpaHostGroup) ? null : input.IpaHostGroup.Trim();
            p.VerifyHostKeysWithIpa = input.VerifyHostKeysWithIpa;
            if (p.Type == CredentialType.Windows && p.EncPassword == null) return "Enter the account's password.";
            if (p.EncPassword == null && p.EncPrivateKey == null) return "Add a password or an SSH private key.";
            if (p.Type == CredentialType.FreeIpa && p.IpaUrl == null) return "Enter the FreeIPA server address.";
            if (p.Sudo == SudoMode.WithPassword && p.EncPassword == null) return "sudo with a password needs the user's password.";
            if (existing == null) _state.CredentialProfiles.Add(p);
            id = p.Id;
            Save();
            AuditLog.Info("Linux", $"Sign-in \"{p.Name}\" ({p.Type}, user {p.Username}) {(existing == null ? "created" : "updated")} by {by}.");
            return null;
        }
    }

    public string? DeleteCredentialProfile(string id, string by)
    {
        lock (_gate)
        {
            var p = _state.CredentialProfiles.FirstOrDefault(x => x.Id == id);
            if (p == null) return "Not found.";
            var used = _state.LinuxHosts.Count(h => h.AuthProfileId == id) + _state.Policies.Count(n => (n.IsLinux && n.Linux.AuthProfileId == id) || n.DeployProfileId == id);
            if (used > 0) return $"\"{p.Name}\" is used by {used} computer(s) or policy(ies). Choose another sign-in for them first.";
            _state.CredentialProfiles.Remove(p);
            Save();
            AuditLog.Warn("Linux", $"Sign-in \"{p.Name}\" deleted by {by}.");
            return null;
        }
    }

    /// <summary>The account name and password of a Windows deployment sign-in, for the console to install the agent with.</summary>
    public (string User, string Password)? WindowsDeployAccount(string id, string by)
    {
        lock (_gate)
        {
            var p = _state.CredentialProfiles.FirstOrDefault(x => x.Id == id && x.Type == CredentialType.Windows);
            if (p == null || SecretBox.Unprotect(p.EncPassword) is not { } pw) return null;
            AuditLog.Info("Deploy", $"Agent install account \"{p.Name}\" ({p.Username}) used by {by}.");
            return (p.Username, pw);
        }
    }

    public void PinIpaCertificate(string profileId, string thumbprint) => Mutate(() =>
    {
        var p = _state.CredentialProfiles.FirstOrDefault(x => x.Id == profileId);
        if (p != null && string.IsNullOrEmpty(p.IpaCertThumbprint))
        {
            p.IpaCertThumbprint = thumbprint;
            AuditLog.Info("Linux", $"FreeIPA certificate for \"{p.Name}\" pinned: {ServerCertificate.Format(thumbprint)}.");
        }
    });

    // ------------------------------------------------------------------ notifications

    public NotificationSettings NotificationSettings => Locked(() => Clone(_state.Notifications));

    NotificationSettings NotificationSettingsNoSecrets()
    {
        var s = Clone(_state.Notifications);
        s.Smtp.EncPassword = null;
        s.Ntfy.EncToken = null;
        return s;
    }

    public void SaveNotificationSettings(NotificationSettingsInput input, string by)
    {
        Mutate(() =>
        {
            var s = input.Settings;
            var old = _state.Notifications;
            s.Smtp.EncPassword = input.SmtpPassword == null ? old.Smtp.EncPassword : input.SmtpPassword.Length == 0 ? null : SecretBox.Protect(input.SmtpPassword);
            s.Ntfy.EncToken = input.NtfyToken == null ? old.Ntfy.EncToken : input.NtfyToken.Length == 0 ? null : SecretBox.Protect(input.NtfyToken);
            s.BatchMinutes = Math.Clamp(s.BatchMinutes, 1, 1440);
            s.SummaryHour = Math.Clamp(s.SummaryHour, -1, 23);
            s.OfflineHours = Math.Clamp(s.OfflineHours, 1, 720);
            _state.Notifications = s;
        });
        AuditLog.Info("Notifications", $"Notification settings changed by {by}: email {(input.Settings.Smtp.Enabled ? "on" : "off")}, ntfy {(input.Settings.Ntfy.Enabled ? "on" : "off")}.");
    }

    public void AddNotification(NotificationItem item) => Mutate(() =>
    {
        _state.NotificationFeed.Insert(0, item);
        if (_state.NotificationFeed.Count > 300) _state.NotificationFeed.RemoveRange(300, _state.NotificationFeed.Count - 300);
    });

    public void MarkNotificationSent(string id, string to) => Mutate(() =>
    {
        var n = _state.NotificationFeed.FirstOrDefault(x => x.Id == id);
        if (n != null) n.SentTo = n.SentTo == null ? to : n.SentTo.Contains(to) ? n.SentTo : $"{n.SentTo}, {to}";
    });

    public void MarkNotificationsRead() => Mutate(() => { foreach (var n in _state.NotificationFeed) n.Read = true; });
    public void ClearNotifications() => Mutate(() => _state.NotificationFeed.Clear());

    /// <summary>Agents not seen for the configured time (each reported once until it checks in again).</summary>
    public List<string> NewlyOfflineAgents(int hours)
    {
        lock (_gate)
        {
            var list = new List<string>();
            foreach (var c in _state.Clients.Where(c => c.Status == ClientStatus.Approved && !IsServerRecord(c)))
            {
                var offline = c.LastSeen != null && DateTimeOffset.Now - c.LastSeen > TimeSpan.FromHours(hours);
                if (offline && !c.OfflineNotified) { c.OfflineNotified = true; list.Add($"{c.Hostname} (last seen {c.LastSeen:ddd dd MMM HH:mm})"); }
                else if (!offline && c.OfflineNotified) c.OfflineNotified = false;
            }
            if (list.Count > 0) Save();
            return list;
        }
    }

    /// <summary>
    /// Daily summary text: every Windows and Linux computer that needs updates, grouped by policy. Null when nothing
    /// needs updating (or it was already sent today).
    /// </summary>
    public (string Title, string Body)? DailySummary(int hour)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.Now;
            if (hour < 0 || now.Hour < hour || _state.LastSummaryAt?.Date == now.Date) return null;
            _state.LastSummaryAt = now;
            Save();
            var lines = new List<string>();
            var windows = PolicyTree.PendingUpdates(_state.Policies, _state.Clients).Where(u => !u.Hold && !u.Excluded).ToList();
            var pcs = windows.SelectMany(u => u.Computers.Select(c => (c.Hostname, App: $"{u.Item.DisplayName} {c.Installed ?? "?"} → {c.Available}", u.PolicyPath)))
                .GroupBy(x => x.Hostname).OrderBy(g => g.Key).ToList();
            foreach (var g in pcs) lines.Add($"{g.Key} ({g.First().PolicyPath}): {string.Join(", ", g.Select(x => x.App))}");
            var linux = _state.LinuxHosts.Where(h => h.Updates.Count > 0 || h.RebootRequired).OrderBy(h => h.Name).ToList();
            foreach (var h in linux)
                lines.Add($"{h.Name} ({h.Os.PrettyName}, {PolicyPathOf(_state.Policies, h.PolicyNodeId)}): {h.Updates.Count} update(s), {h.Updates.Count(u => u.Security)} security{(h.RebootRequired ? ", restart needed" : "")}");
            if (lines.Count == 0) return null;
            return ($"{pcs.Count + linux.Count} computer(s) need updates", string.Join("\n", lines));
        }
    }
}
