using System.Net;
using System.Net.Mail;
using System.Text;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre.Core.Server;

public enum NotifyEvent
{
    /// <summary>The scheduled scan found new versions of policy software.</summary>
    NewVersions = 0,
    /// <summary>Daily summary of every computer that needs updates.</summary>
    UpdatesSummary = 1,
    /// <summary>An install or update failed on a computer.</summary>
    UpdateFailed = 2,
    /// <summary>A computer is restarting (or will restart) after updates.</summary>
    Restart = 3,
    /// <summary>An agent hasn't checked in for longer than the set time.</summary>
    ComputerOffline = 4,
    /// <summary>A Linux computer has updates waiting.</summary>
    LinuxUpdates = 5,
    /// <summary>A Linux computer needs a restart to finish updates.</summary>
    LinuxRestartNeeded = 6,
    /// <summary>A Linux computer can't be reached, or its SSH host key changed.</summary>
    LinuxUnreachable = 7,
    /// <summary>A test message from Settings.</summary>
    Test = 8,
}

public enum NotifySeverity { Info = 0, Warning = 1, Error = 2 }

public sealed class SmtpSettings
{
    public bool Enabled { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    /// <summary>STARTTLS (ports 587/25). Implicit TLS on port 465 isn't supported by the .NET mail client.</summary>
    public bool UseTls { get; set; } = true;
    public string? Username { get; set; }
    public string? EncPassword { get; set; }
    public string From { get; set; } = "";
    /// <summary>Recipients, separated by commas or semicolons.</summary>
    public string To { get; set; } = "";
}

public sealed class NtfySettings
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "https://ntfy.sh";
    public string Topic { get; set; } = "";
    public string? EncToken { get; set; }
}

public sealed class NotificationSettings
{
    public SmtpSettings Smtp { get; set; } = new();
    public NtfySettings Ntfy { get; set; } = new();
    /// <summary>Events sent by email (all events always appear in the console).</summary>
    public List<NotifyEvent> EmailEvents { get; set; } = new() { NotifyEvent.UpdatesSummary, NotifyEvent.UpdateFailed, NotifyEvent.ComputerOffline, NotifyEvent.LinuxUnreachable, NotifyEvent.NewVersions };
    public List<NotifyEvent> NtfyEvents { get; set; } = new() { NotifyEvent.UpdateFailed, NotifyEvent.ComputerOffline, NotifyEvent.LinuxUnreachable, NotifyEvent.LinuxRestartNeeded };
    /// <summary>Messages are collected for this long and sent together, so a busy morning doesn't mean 50 emails.</summary>
    public int BatchMinutes { get; set; } = 15;
    /// <summary>Hour (0–23) for the daily "computers needing updates" summary; -1 = off.</summary>
    public int SummaryHour { get; set; } = 8;
    /// <summary>Hours without check-in before an agent counts as offline.</summary>
    public int OfflineHours { get; set; } = 24;
}

/// <summary>Settings as sent by the console: plain-text secrets (null = keep the stored one, "" = clear).</summary>
public sealed class NotificationSettingsInput
{
    public NotificationSettings Settings { get; set; } = new();
    public string? SmtpPassword { get; set; }
    public string? NtfyToken { get; set; }
}

public sealed class NotificationItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset At { get; set; } = DateTimeOffset.Now;
    public NotifyEvent Event { get; set; }
    public NotifySeverity Severity { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Computer { get; set; }
    public bool Read { get; set; }
    // A failed deployment (1.0.9.1): which computer and package, why, and the suggested fix (for Retry / Fix it).
    public string? ClientId { get; set; }
    public Packages.PackageSource? Source { get; set; }
    public string? PackageId { get; set; }
    public string? PackageName { get; set; }
    public Packages.PackageAction? Action { get; set; }
    public string? Cause { get; set; }
    public string? Fix { get; set; }
    /// <summary>Where it was sent (e.g. "email, ntfy"), filled in once delivered.</summary>
    public string? SentTo { get; set; }
}

/// <summary>
/// Collects notifications from the whole server (updates, failures, restarts, offline computers, Linux) and delivers
/// them: always to the console's Notifications page, and by email (SMTP) and ntfy for the events chosen in Settings.
/// External messages are batched every few minutes.
/// </summary>
public sealed class NotificationHub
{
    readonly Func<NotificationSettings> _settings;
    readonly Action<NotificationItem> _store;
    readonly Action<string, string> _markSent;
    readonly List<NotificationItem> _queue = new();
    readonly object _gate = new();
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public NotificationHub(Func<NotificationSettings> settings, Action<NotificationItem> store, Action<string, string> markSent)
    {
        _settings = settings;
        _store = store;
        _markSent = markSent;
    }

    public void Raise(NotifyEvent ev, NotifySeverity severity, string title, string body, string? computer = null) =>
        Raise(new NotificationItem { Event = ev, Severity = severity, Title = title, Body = body, Computer = computer });

    public void Raise(NotificationItem item)
    {
        var ev = item.Event;
        _store(item);
        var s = _settings();
        if ((s.Smtp.Enabled && s.EmailEvents.Contains(ev)) || (s.Ntfy.Enabled && s.NtfyEvents.Contains(ev)))
            lock (_gate) _queue.Add(item);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                List<NotificationItem> batch;
                var s = _settings();
                lock (_gate)
                {
                    if (_queue.Count == 0) continue;
                    var oldest = _queue.Min(q => q.At);
                    var urgent = _queue.Any(q => q.Severity == NotifySeverity.Error) && DateTimeOffset.Now - oldest > TimeSpan.FromMinutes(1);
                    if (!urgent && DateTimeOffset.Now - oldest < TimeSpan.FromMinutes(Math.Max(1, s.BatchMinutes))) continue;
                    batch = _queue.ToList();
                    _queue.Clear();
                }
                await DeliverAsync(s, batch, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Sends now (used for the daily summary and for tests). Returns an error message, or null.</summary>
    public async Task<string?> SendNowAsync(NotificationItem item, bool email, bool ntfy, CancellationToken ct)
    {
        var s = _settings();
        var errors = new List<string>();
        var sent = new List<string>();
        if (email && s.Smtp.Enabled)
        {
            try { await SendEmailAsync(s.Smtp, item.Title, Plain(new[] { item }), ct); sent.Add("email"); }
            catch (Exception ex) { errors.Add($"Email: {ex.Message}"); }
        }
        if (ntfy && s.Ntfy.Enabled)
        {
            try { await SendNtfyAsync(s.Ntfy, item.Title, item.Body, item.Severity, ct); sent.Add("ntfy"); }
            catch (Exception ex) { errors.Add($"ntfy: {ex.Message}"); }
        }
        if (sent.Count > 0) _markSent(item.Id, string.Join(", ", sent));
        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    async Task DeliverAsync(NotificationSettings s, List<NotificationItem> batch, CancellationToken ct)
    {
        var email = batch.Where(b => s.Smtp.Enabled && s.EmailEvents.Contains(b.Event)).ToList();
        var ntfy = batch.Where(b => s.Ntfy.Enabled && s.NtfyEvents.Contains(b.Event)).ToList();
        if (email.Count > 0)
        {
            try
            {
                var subject = email.Count == 1 ? email[0].Title : $"{email.Count} notifications from {Environment.MachineName}" +
                    (email.Any(e => e.Severity == NotifySeverity.Error) ? " (includes failures)" : "");
                await SendEmailAsync(s.Smtp, subject, Plain(email), ct);
                foreach (var e in email) _markSent(e.Id, "email");
            }
            catch (Exception ex) { AuditLog.Warn("Notifications", $"Email not sent: {ex.Message}"); }
        }
        if (ntfy.Count > 0)
        {
            try
            {
                var title = ntfy.Count == 1 ? ntfy[0].Title : $"{ntfy.Count} notifications from {Environment.MachineName}";
                var body = ntfy.Count == 1 ? ntfy[0].Body : string.Join("\n", ntfy.Take(20).Select(n => "• " + n.Title)) + (ntfy.Count > 20 ? $"\n…and {ntfy.Count - 20} more" : "");
                await SendNtfyAsync(s.Ntfy, title, body, ntfy.Max(n => n.Severity), ct);
                foreach (var n in ntfy) _markSent(n.Id, "ntfy");
            }
            catch (Exception ex) { AuditLog.Warn("Notifications", $"ntfy message not sent: {ex.Message}"); }
        }
    }

    static string Plain(IEnumerable<NotificationItem> items)
    {
        var sb = new StringBuilder();
        foreach (var i in items)
        {
            sb.AppendLine($"[{i.Severity}] {i.Title}  ({i.At:ddd dd MMM HH:mm})");
            if (i.Computer != null) sb.AppendLine($"Computer: {i.Computer}");
            sb.AppendLine(i.Body);
            sb.AppendLine();
        }
        sb.AppendLine($"— Software Centre management server {Environment.MachineName}");
        return sb.ToString();
    }

    public static async Task SendEmailAsync(SmtpSettings s, string subject, string body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Host) || string.IsNullOrWhiteSpace(s.From) || string.IsNullOrWhiteSpace(s.To))
            throw new InvalidOperationException("SMTP server, sender and recipient are required.");
        using var msg = new MailMessage { From = new MailAddress(s.From), Subject = subject, Body = body, IsBodyHtml = false };
        foreach (var to in s.To.Split(',', ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) msg.To.Add(to);
        using var smtp = new SmtpClient(s.Host, s.Port) { EnableSsl = s.UseTls, DeliveryMethod = SmtpDeliveryMethod.Network, Timeout = 30000 };
        if (!string.IsNullOrWhiteSpace(s.Username))
            smtp.Credentials = new NetworkCredential(s.Username, SecretBox.Unprotect(s.EncPassword) ?? "");
        await smtp.SendMailAsync(msg, ct);
    }

    public static async Task SendNtfyAsync(NtfySettings s, string title, string body, NotifySeverity severity, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.Topic)) throw new InvalidOperationException("An ntfy topic is required.");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{s.Url.TrimEnd('/')}/{Uri.EscapeDataString(s.Topic)}")
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };
        // Non-ASCII titles must be RFC 2047-encoded in headers.
        req.Headers.TryAddWithoutValidation("Title", title.All(c => c < 128) ? title : $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(title))}?=");
        req.Headers.TryAddWithoutValidation("Priority", severity switch { NotifySeverity.Error => "high", NotifySeverity.Warning => "default", _ => "low" });
        req.Headers.TryAddWithoutValidation("Tags", severity switch { NotifySeverity.Error => "rotating_light", NotifySeverity.Warning => "warning", _ => "package" });
        var token = SecretBox.Unprotect(s.EncToken);
        if (!string.IsNullOrEmpty(token)) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"ntfy returned {(int)resp.StatusCode} {resp.ReasonPhrase}.");
    }
}
