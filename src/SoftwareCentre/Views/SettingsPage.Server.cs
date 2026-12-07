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
