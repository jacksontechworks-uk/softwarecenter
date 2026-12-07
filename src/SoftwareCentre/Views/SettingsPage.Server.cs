using System.IO;
using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;
using SoftwareCentre.Hosting;

namespace SoftwareCentre.Views;

/// <summary>Settings cards for the server: Linux computers (sign-ins, package cache) and notifications.</summary>
public partial class SettingsPage
{
    public sealed record ProfileRow(CredentialProfileView P)
    {
        public string Id => P.Id;
        public string Name => P.Name;
        public string Username => P.Username;
        public int UsedBy => P.UsedBy;
        public string TypeText => P.Type switch { CredentialType.FreeIpa => "FreeIPA", CredentialType.Password => "Password", _ => "SSH key" };
        public string SudoText => P.Sudo switch { SudoMode.Root => "signs in as root", SudoMode.WithPassword => "sudo with password", _ => "passwordless sudo" };
    }

    static readonly (NotifyEvent e, string text)[] Events =
    {
        (NotifyEvent.UpdatesSummary, "Daily summary of computers needing updates"),
        (NotifyEvent.NewVersions, "New versions found for policy software"),
        (NotifyEvent.UpdateFailed, "An install or update failed"),
        (NotifyEvent.Restart, "A computer restarted or needs a restart after updates"),
        (NotifyEvent.ComputerOffline, "A computer hasn't been in touch"),
        (NotifyEvent.LinuxUpdates, "Linux: new security updates waiting"),
        (NotifyEvent.LinuxRestartNeeded, "Linux: restart needed"),
        (NotifyEvent.LinuxUnreachable, "Linux: can't connect over SSH"),
    };
    readonly Dictionary<NotifyEvent, (CheckBox email, CheckBox ntfy)> _eventChecks = new();
    bool _notifyLoaded;

    async void LoadServerExtras()
    {
        if (ServerContext.Snapshot == null) await ServerContext.RefreshAsync();
        var snap = ServerContext.Snapshot;
        if (snap == null) return;

        ProfilesGrid.ItemsSource = snap.CredentialProfiles.OrderBy(p => p.Name).Select(p => new ProfileRow(p)).ToList();
        LinuxCacheEnabled.IsChecked = snap.Linux.PackageCacheEnabled;
        LinuxCachePort.Text = snap.Linux.PackageCachePort.ToString();
        LinuxParallel.Text = snap.Linux.MaxParallel.ToString();
        LinuxCacheInfo.Text = snap.Linux.PackageCacheEnabled
            ? $"Debian and Ubuntu computers in policies with \"Use the package cache\" ticked are pointed at http://<this server>:{snap.Linux.PackageCachePort} as their apt proxy. Sources on HTTPS still download directly; RPM (dnf / zypper) computers aren't cached in this version. Cached files live in ProgramData\\SoftwareCentre\\Updates\\linux and follow the update cache's age and size limits."
            : "Off. When on, apt downloads from your Linux computers go through this server and each package is downloaded from the internet once.";

        if (_notifyLoaded) return;
        _notifyLoaded = true;
        var n = snap.Notifications;
        SmtpEnabled.IsChecked = n.Smtp.Enabled;
        SmtpHost.Text = n.Smtp.Host;
        SmtpPort.Text = n.Smtp.Port.ToString();
        SmtpTls.IsChecked = n.Smtp.UseTls;
        SmtpUser.Text = n.Smtp.Username ?? "";
        SmtpFrom.Text = n.Smtp.From;
        SmtpTo.Text = n.Smtp.To;
        SmtpPasswordNote.Text = snap.HasSmtpPassword ? "saved — leave empty to keep" : "";
        NtfyEnabled.IsChecked = n.Ntfy.Enabled;
        NtfyUrl.Text = n.Ntfy.Url;
        NtfyTopic.Text = n.Ntfy.Topic;
        NtfyTokenNote.Text = snap.HasNtfyToken ? "saved — leave empty to keep" : "optional";
        NotifyBatch.Text = n.BatchMinutes.ToString();
        NotifySummaryHour.Text = n.SummaryHour.ToString();
        NotifyOffline.Text = n.OfflineHours.ToString();

        EventGrid.Children.Clear();
        EventGrid.RowDefinitions.Clear();
        _eventChecks.Clear();
        AddRow(0, new TextBlock { Text = "Event", FontWeight = FontWeights.SemiBold },
            new TextBlock { Text = "Email", FontWeight = FontWeights.SemiBold }, new TextBlock { Text = "ntfy", FontWeight = FontWeights.SemiBold });
        var row = 1;
        foreach (var (e, text) in Events)
        {
            var email = new CheckBox { IsChecked = n.EmailEvents.Contains(e) };
            var ntfy = new CheckBox { IsChecked = n.NtfyEvents.Contains(e) };
            _eventChecks[e] = (email, ntfy);
            AddRow(row++, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }, email, ntfy);
        }

        void AddRow(int r, UIElement a, UIElement b, UIElement c)
        {
            EventGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
            foreach (var (el, col) in new[] { (a, 0), (b, 1), (c, 2) })
            {
                Grid.SetRow(el, r);
                Grid.SetColumn(el, col);
                EventGrid.Children.Add(el);
            }
        }
    }

    static int Num(TextBox t, int min, int max, int fallback) => int.TryParse(t.Text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;

    // ------------------------------------------------------------------ Linux

    async void LinuxSave_Click(object sender, RoutedEventArgs e)
    {
        var current = ServerContext.Snapshot?.Linux ?? new LinuxSettings();
        var s = new LinuxSettings
        {
            PackageCacheEnabled = LinuxCacheEnabled.IsChecked == true,
            PackageCachePort = Num(LinuxCachePort, 1, 65535, current.PackageCachePort),
            MaxParallel = Num(LinuxParallel, 1, 32, current.MaxParallel),
        };
        if (s.PackageCacheEnabled && !current.PackageCacheEnabled &&
            !Ui.Confirm("Linux package cache", $"The server starts listening on port {s.PackageCachePort} (plain HTTP) and opens it in Windows Firewall. Only Linux computers you've added are allowed to use it, and apt still checks every package's signature. Continue?", "Turn on"))
            return;
        if (!await ServerContext.RunAsync(c => c.SaveLinuxSettingsAsync(s))) return;
        if (s.PackageCacheEnabled != current.PackageCacheEnabled || (s.PackageCacheEnabled && s.PackageCachePort != current.PackageCachePort))
        {
            // The cache listens on its own port, which Kestrel opens when the service starts.
            await MainWindow.Current!.Busy(async () =>
            {
                await ElevatedActions.InvokeAsync("restart-server");
                ServerContext.Reset();
                for (var i = 0; i < 20 && !await ServerContext.RefreshAsync(); i++) await Task.Delay(1500);
                return true;
            });
            Ui.Info("Saved", "Saved and the server service restarted. Linux computers pick up the change at their next check (or use Check now).");
        }
        else
        {
            await ServerContext.RefreshAsync();
            Ui.Info("Saved", "Saved.");
        }
        LoadServerExtras();
    }

    ProfileRow? SelectedProfile => ProfilesGrid.SelectedItem as ProfileRow;

    void ProfileNew_Click(object sender, RoutedEventArgs e)
    {
        var pick = new FormDialog(Window.GetWindow(this), "New sign-in", "How should the server sign in to Linux computers?", "Next")
            .Choice("t", "Type", new[]
            {
                ("SSH key — recommended", CredentialType.SshKey),
                ("Password", CredentialType.Password),
                ("FreeIPA — a service account in your IPA domain; also imports hosts and checks host keys", CredentialType.FreeIpa),
            }, CredentialType.SshKey);
        if (!pick.ShowForm()) return;
        _ = EditProfileAsync(null, pick.V<CredentialType>("t"));
    }

    void ProfileEdit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } p) { if (e is not System.Windows.Input.MouseButtonEventArgs) Ui.Info("Nothing selected", "Select a sign-in."); return; }
        _ = EditProfileAsync(p.P, p.P.Type);
    }

    async Task EditProfileAsync(CredentialProfileView? existing, CredentialType type)
    {
        var keep = existing == null ? "" : " Leave empty to keep the saved one.";
        var form = new FormDialog(Window.GetWindow(this), existing == null ? "New sign-in" : $"Edit {existing.Name}",
                "Secrets are encrypted on the server and never shown again.", "Save", 560)
            .Text("name", "Name", existing?.Name ?? "", "e.g. Web servers, Lab machines", required: true);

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
        if (type == CredentialType.SshKey || type == CredentialType.FreeIpa)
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
        if (!form.ShowForm()) return;

        string? Secret(string key) => form.S(key).Length > 0 ? form.S(key) : null;   // null = keep
        var keyPath = form.S("keyfile").Trim().Trim('"');
        string? privateKey = null;
        try { if (keyPath.Length > 0) privateKey = await File.ReadAllTextAsync(keyPath); }
        catch (Exception ex) { Ui.Error("Couldn't read the key", ex.Message); return; }
        if (privateKey != null && !privateKey.Contains("PRIVATE KEY"))
        {
            Ui.Error("Not a private key", "That file doesn't look like an OpenSSH or PEM private key (it may be the .pub public key, or a PuTTY .ppk — convert those with PuTTYgen → Conversions → Export OpenSSH key).");
            return;
        }
        var input = new CredentialProfileInput
        {
            Id = existing?.Id, Name = form.S("name").Trim(), Type = type, Username = form.S("user").Trim(), Sudo = form.V<SudoMode>("sudo"),
            Password = Secret("password"), PrivateKey = privateKey, Passphrase = Secret("passphrase"),
            IpaUrl = type == CredentialType.FreeIpa ? form.S("url").Trim().TrimEnd('/') : null,
            IpaUser = type == CredentialType.FreeIpa ? form.S("ipauser").Trim() : null,
            IpaPassword = type == CredentialType.FreeIpa ? Secret("ipapass") : null,
            IpaHostGroup = type == CredentialType.FreeIpa && form.S("group").Trim().Length > 0 ? form.S("group").Trim() : null,
            VerifyHostKeysWithIpa = type != CredentialType.FreeIpa || form.B("verify"),
        };
        var id = await ServerContext.GetAsync(c => c.SaveCredentialProfileAsync(input));
        if (id == null) return;
        await ServerContext.RefreshAsync();
        LoadServerExtras();
        if (type == CredentialType.FreeIpa && Ui.Confirm("Test FreeIPA", "Sign in to FreeIPA now to check the details? The server's certificate is remembered on first use.", "Test"))
            await TestProfileAsync(id);
    }

    async void ProfileTest_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } p) { Ui.Info("Nothing selected", "Select a FreeIPA sign-in."); return; }
        if (p.P.Type != CredentialType.FreeIpa) { Ui.Info("SSH sign-ins", "SSH sign-ins are tested when you add a computer (Policies → + Linux computer), which also shows its host key."); return; }
        await TestProfileAsync(p.Id);
    }

    async Task TestProfileAsync(string id)
    {
        var result = await ServerContext.GetAsync(c => c.TestCredentialProfileAsync(id));
        if (result != null) Ui.Info("FreeIPA", result);
    }

    async void ProfileDelete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } p) { Ui.Info("Nothing selected", "Select a sign-in."); return; }
        if (!Ui.Confirm("Delete sign-in", p.UsedBy > 0
                ? $"\"{p.Name}\" is used by {p.UsedBy} policy(ies) or computer(s). They won't be able to connect until you choose another sign-in. Delete it?"
                : $"Delete \"{p.Name}\"?", "Delete", danger: true)) return;
        if (await ServerContext.RunAsync(c => c.DeleteCredentialProfileAsync(p.Id)))
        {
            await ServerContext.RefreshAsync();
            LoadServerExtras();
        }
    }

    // ------------------------------------------------------------------ notifications

    NotificationSettingsInput? ReadNotificationSettings()
    {
        var current = ServerContext.Snapshot?.Notifications ?? new NotificationSettings();
        var s = new NotificationSettings
        {
            Smtp = new SmtpSettings
            {
                Enabled = SmtpEnabled.IsChecked == true, Host = SmtpHost.Text.Trim(), Port = Num(SmtpPort, 1, 65535, 587), UseTls = SmtpTls.IsChecked == true,
                Username = SmtpUser.Text.Trim().Length > 0 ? SmtpUser.Text.Trim() : null, From = SmtpFrom.Text.Trim(), To = SmtpTo.Text.Trim(),
            },
            Ntfy = new NtfySettings { Enabled = NtfyEnabled.IsChecked == true, Url = NtfyUrl.Text.Trim().TrimEnd('/'), Topic = NtfyTopic.Text.Trim() },
            EmailEvents = _eventChecks.Where(kv => kv.Value.email.IsChecked == true).Select(kv => kv.Key).ToList(),
            NtfyEvents = _eventChecks.Where(kv => kv.Value.ntfy.IsChecked == true).Select(kv => kv.Key).ToList(),
            BatchMinutes = Num(NotifyBatch, 1, 1440, current.BatchMinutes),
            SummaryHour = Num(NotifySummaryHour, 0, 23, current.SummaryHour),
            OfflineHours = Num(NotifyOffline, 1, 24 * 30, current.OfflineHours),
        };
        if (s.Smtp.Enabled && (s.Smtp.Host.Length == 0 || s.Smtp.From.Length == 0 || s.Smtp.To.Length == 0))
        {
            Ui.Error("Email", "Fill in the SMTP server, From and To addresses, or untick \"Send email\".");
            return null;
        }
        if (s.Smtp.Enabled && s.Smtp.Port == 465)
        {
            Ui.Error("Email", "Port 465 (implicit TLS) isn't supported. Use port 587 with STARTTLS — most providers offer both.");
            return null;
        }
        if (s.Ntfy.Enabled && (!Uri.TryCreate(s.Ntfy.Url, UriKind.Absolute, out _) || s.Ntfy.Topic.Length == 0))
        {
            Ui.Error("ntfy", "Enter the ntfy server address (e.g. https://ntfy.sh) and a topic, or untick \"Send to ntfy\".");
            return null;
        }
        return new NotificationSettingsInput
        {
            Settings = s,
            SmtpPassword = SmtpPassword.Password.Length > 0 ? SmtpPassword.Password : null,
            NtfyToken = NtfyToken.Password.Length > 0 ? NtfyToken.Password : null,
        };
    }

    async Task<bool> SaveNotificationsAsync()
    {
        if (ReadNotificationSettings() is not { } input) return false;
        if (!await ServerContext.RunAsync(c => c.SaveNotificationSettingsAsync(input))) return false;
        SmtpPassword.Clear();
        NtfyToken.Clear();
        await ServerContext.RefreshAsync();
        _notifyLoaded = false;
        LoadServerExtras();
        return true;
    }

    async void NotifySave_Click(object sender, RoutedEventArgs e)
    {
        if (await SaveNotificationsAsync()) Ui.Info("Saved", "Notification settings saved.");
    }

    async void TestEmail_Click(object sender, RoutedEventArgs e) => await TestChannelAsync("email", SmtpEnabled.IsChecked == true, "Tick \"Send email\" first.");
    async void TestNtfy_Click(object sender, RoutedEventArgs e) => await TestChannelAsync("ntfy", NtfyEnabled.IsChecked == true, "Tick \"Send to ntfy\" first.");

    async Task TestChannelAsync(string channel, bool enabled, string hint)
    {
        if (!enabled) { Ui.Info("Not turned on", hint); return; }
        if (!await SaveNotificationsAsync()) return;
        if (await ServerContext.RunAsync(c => c.TestNotificationAsync(channel)))
            Ui.Info("Sent", channel == "email" ? $"A test email was sent to {SmtpTo.Text}." : $"A test notification was sent to {NtfyUrl.Text}/{NtfyTopic.Text}.");
    }
}
