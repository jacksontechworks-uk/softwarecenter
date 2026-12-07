using System.IO;
using System.Windows;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Dialogs;

/// <summary>
/// Creating and editing sign-ins: SSH (key, password or FreeIPA) for Linux computers, and Windows accounts for
/// installing the agent. They're set up from a policy or a computer; secrets are encrypted on the server and never
/// shown again.
/// </summary>
public static class SignInDialogs
{
    public static string TypeLabel(CredentialType t) => t switch
    {
        CredentialType.FreeIpa => "FreeIPA", CredentialType.Password => "password", CredentialType.Windows => "Windows account", _ => "SSH key",
    };

    public static string Describe(CredentialProfileView p) => p.Type == CredentialType.Windows
        ? $"{p.Name}   ({p.Username})"
        : $"{p.Name}   ({TypeLabel(p.Type)}, user {p.Username})";

    public static List<CredentialProfileView> Linux => (ServerContext.Snapshot?.CredentialProfiles ?? new()).Where(p => p.Type != CredentialType.Windows).OrderBy(p => p.Name).ToList();
    public static List<CredentialProfileView> Windows => (ServerContext.Snapshot?.CredentialProfiles ?? new()).Where(p => p.Type == CredentialType.Windows).OrderBy(p => p.Name).ToList();

    /// <summary>New Linux sign-in: asks the type, then the details. Returns the new sign-in's id.</summary>
    public static async Task<string?> NewLinuxAsync(Window? owner, string? suggestedName = null)
    {
        var pick = new FormDialog(owner, "New sign-in", "How should the server sign in to these Linux computers over SSH?", "Next")
            .Choice("t", "Type", new[]
            {
                ("SSH key — recommended", CredentialType.SshKey),
                ("Password", CredentialType.Password),
                ("FreeIPA — a service account in your IPA domain; also imports hosts and checks host keys", CredentialType.FreeIpa),
            }, CredentialType.SshKey);
        if (!pick.ShowForm()) return null;
        return await EditAsync(owner, null, pick.V<CredentialType>("t"), suggestedName);
    }

    public static Task<string?> NewWindowsAsync(Window? owner, string? suggestedName = null) => EditAsync(owner, null, CredentialType.Windows, suggestedName);

    /// <summary>Creates or edits a sign-in. Returns its id, or null if cancelled.</summary>
    public static async Task<string?> EditAsync(Window? owner, CredentialProfileView? existing, CredentialType type, string? suggestedName = null)
    {
        var keep = existing == null ? "" : " Leave empty to keep the saved one.";
        var form = new FormDialog(owner, existing == null ? (type == CredentialType.Windows ? "New agent install account" : "New sign-in") : $"Edit {existing.Name}",
                type == CredentialType.Windows
                    ? "An administrator account on the computers, used to install the agent remotely. The password is encrypted on the server; it's only used when you add or reinstall a computer."
                    : "Secrets are encrypted on the server and never shown again.", "Save", 560)
            .Text("name", "Name", existing?.Name ?? suggestedName ?? "", type == CredentialType.Windows ? "e.g. Domain deploy account" : "e.g. Web servers, Lab machines", required: true);

        if (type == CredentialType.Windows)
        {
            var defaultUser = Core.Util.SystemInfo.IsDomainJoined ? $"{Core.Util.SystemInfo.Domain.Split('.')[0].ToUpperInvariant()}\\" : ".\\Administrator";
            form.Text("user", "Account", existing?.Username ?? defaultUser, "DOMAIN\\user, user@domain, or .\\LocalAdmin for workgroup computers.", required: true)
                .Password("password", "Password", existing?.HasPassword == true ? "Saved." + keep : null);
            form.Validate(f => f.S("password").Length == 0 && existing?.HasPassword != true ? "Enter the password." : null);
        }
        else
        {
            if (type == CredentialType.FreeIpa)
            {
                form.Text("url", "FreeIPA server", existing?.IpaUrl ?? "", "e.g. https://ipa.example.local", required: true)
                    .Text("ipauser", "IPA service account", existing?.IpaUser ?? "", "Needs read access to hosts (e.g. a member of a role with the \"Host Administrators\" read permissions).", required: true)
                    .Password("ipapass", "IPA password", existing?.HasIpaPassword == true ? "Saved." + keep : null)
                    .Text("group", "Host group (optional)", existing?.IpaHostGroup ?? "", "Only list hosts in this IPA host group when importing.")
                    .Check("verify", "Check SSH host keys against FreeIPA", existing?.VerifyHostKeysWithIpa ?? true, "Computers whose key matches IPA's record are trusted without you confirming the fingerprint.")
                    .Note("SSH sign-in to the computers (an IPA user, e.g. a service account allowed by HBAC rules):");
            }
            form.Text("user", "SSH username", existing?.Username ?? "", "e.g. softwarecentre", required: true);
            if (type is CredentialType.SshKey or CredentialType.FreeIpa)
                form.Text("keyfile", "Private key file", "", (existing?.HasPrivateKey == true ? "A key is saved." + keep + " " : "") + "Path to an OpenSSH private key (ed25519 or RSA), e.g. C:\\keys\\softwarecentre. It's read and stored on the server; you can delete the file afterwards.")
                    .Password("passphrase", "Key passphrase (if any)", existing?.HasPassphrase == true ? "Saved." + keep : null);
            form.Password("password", type == CredentialType.Password ? "Password" : "Password (for sudo, or instead of a key)",
                existing?.HasPassword == true ? "Saved." + keep : type == CredentialType.FreeIpa ? "The IPA user's password: used to sign in if no key is given, and for sudo." : null);
            form.Choice("sudo", "Root access", new[]
            {
                ("Passwordless sudo (NOPASSWD) — recommended", SudoMode.NoPassword),
                ("sudo with the password above", SudoMode.WithPassword),
                ("Signs in as root", SudoMode.Root),
            }, existing?.Sudo ?? SudoMode.NoPassword, "Commands run through sudo sh -c, so the account effectively needs full sudo rights.");
            form.Validate(f =>
            {
                var path = f.S("keyfile").Trim().Trim('"');
                if (path.Length > 0 && !File.Exists(path)) return $"Key file not found: {path}";
                var hasKey = path.Length > 0 || existing?.HasPrivateKey == true;
                var hasPass = f.S("password").Length > 0 || existing?.HasPassword == true;
                if (type == CredentialType.SshKey && !hasKey) return "Choose the private key file.";
                if (type == CredentialType.Password && !hasPass) return "Enter the password.";
                if (type == CredentialType.FreeIpa && !hasKey && !hasPass) return "Give a private key or a password for signing in to the computers.";
                if (f.V<SudoMode>("sudo") == SudoMode.WithPassword && !hasPass) return "sudo with a password needs the password.";
                if (type == CredentialType.FreeIpa && f.S("ipapass").Length == 0 && existing?.HasIpaPassword != true) return "Enter the IPA password.";
                if (type == CredentialType.FreeIpa && !f.S("url").StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "The FreeIPA address must start with https://";
                return null;
            });
        }
        if (!form.ShowForm()) return null;

        string? Secret(string key) => form.S(key).Length > 0 ? form.S(key) : null;   // null = keep
        string? privateKey = null;
        var keyPath = form.S("keyfile").Trim().Trim('"');
        if (keyPath.Length > 0)
        {
            try { privateKey = await File.ReadAllTextAsync(keyPath); }
            catch (Exception ex) { Ui.Error("Couldn't read the key", ex.Message); return null; }
            if (!privateKey.Contains("PRIVATE KEY"))
            {
                Ui.Error("Not a private key", "That file doesn't look like an OpenSSH or PEM private key (it may be the .pub public key, or a PuTTY .ppk — convert those with PuTTYgen → Conversions → Export OpenSSH key).");
                return null;
            }
        }
        var ipa = type == CredentialType.FreeIpa;
        var input = new CredentialProfileInput
        {
            Id = existing?.Id, Name = form.S("name").Trim(), Type = type, Username = form.S("user").Trim(),
            Sudo = type == CredentialType.Windows ? SudoMode.NoPassword : form.V<SudoMode>("sudo"),
            Password = Secret("password"), PrivateKey = privateKey, Passphrase = Secret("passphrase"),
            IpaUrl = ipa ? form.S("url").Trim().TrimEnd('/') : null,
            IpaUser = ipa ? form.S("ipauser").Trim() : null,
            IpaPassword = ipa ? Secret("ipapass") : null,
            IpaHostGroup = ipa && form.S("group").Trim().Length > 0 ? form.S("group").Trim() : null,
            VerifyHostKeysWithIpa = !ipa || form.B("verify"),
        };
        var id = await ServerContext.GetAsync(c => c.SaveCredentialProfileAsync(input));
        if (id == null) return null;
        await ServerContext.RefreshAsync();
        if (ipa && Ui.Confirm("Test FreeIPA", "Sign in to FreeIPA now to check the details? The server's certificate is remembered on first use.", "Test"))
        {
            var result = await ServerContext.GetAsync(c => c.TestCredentialProfileAsync(id));
            if (result != null) Ui.Info("FreeIPA", result);
        }
        return id;
    }

    public static async Task<bool> DeleteAsync(CredentialProfileView p)
    {
        if (!Ui.Confirm("Delete sign-in", $"Delete \"{p.Name}\"? It's removed from the server.", "Delete", danger: true)) return false;
        if (!await ServerContext.RunAsync(c => c.DeleteCredentialProfileAsync(p.Id))) return false;
        await ServerContext.RefreshAsync();
        return true;
    }
}
