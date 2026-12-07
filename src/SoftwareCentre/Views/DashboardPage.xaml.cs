using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Views;

public partial class DashboardPage : UserControl, IPage
{
    public string Title => "Dashboard";
    public string Subtitle => "Managed clients, approvals and deployments at a glance.";

    public sealed record Stat(string Label, string Value, string Glyph, Brush Brush);
    public sealed record Deployment(string When, string Client, string Software, string Action, string Result, string Trigger);
    public sealed record AttentionItem(string Title, string Detail, string Glyph, Brush Brush, Action? Open = null);

    public DashboardPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
        LinuxOpsMonitor.Finished += _ => Dispatcher.BeginInvoke(Render);
    }

    public async Task OnShownAsync()
    {
        Render();
        await ServerContext.RefreshAsync();
    }

    Brush B(string key) => (Brush)FindResource(key);

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        var clients = s.Clients;
        var approved = clients.Where(c => c.Record.Status == ClientStatus.Approved).ToList();
        var online = approved.Count(c => c.Online);
        var since = DateTimeOffset.Now.AddHours(-24);
        var updates = PolicyTree.PendingUpdates(s.Policies, clients.Where(c => !c.IsServer).Select(c => c.Record));
        var history = clients.SelectMany(c => c.Record.History.Select(h => (c, h))).OrderByDescending(x => x.h.Timestamp).ToList();

        Stats.ItemsSource = new[]
        {
            new Stat("Managed clients", approved.Count.ToString(), "", B("TextBrush")),
            new Stat("Online", online.ToString(), "", B("SuccessBrush")),
            new Stat("Unreachable", (approved.Count - online).ToString(), "", approved.Count - online > 0 ? B("DangerBrush") : B("TextBrush")),
            new Stat("Awaiting approval", clients.Count(c => c.Record.Status == ClientStatus.Pending).ToString(), "", B("WarningBrush")),
            new Stat("Requests to review", s.Reviews.Count(r => r.Status == ReviewStatus.Pending).ToString(), "", (Brush)FindResource("AccentBrush")),
            new Stat("Policy updates", updates.Count(u => !u.Hold).ToString(), "\uE896", updates.Any(u => !u.Hold) ? (Brush)FindResource("AccentBrush") : B("TextBrush")),
            new Stat("Linux computers", s.LinuxHosts.Count.ToString(), "\uE756", s.LinuxHosts.Any(h => h.LastError != null) ? B("DangerBrush") : s.LinuxHosts.Any(h => h.Updates.Count > 0) ? B("WarningBrush") : B("TextBrush")),
            new Stat("Failed (24 h)", (history.Count(x => !x.h.Success && x.h.Timestamp > since) + s.LinuxHosts.Sum(h => h.History.Count(x => !x.Success && x.Timestamp > since))).ToString(), "", B("DangerBrush")),
        };

        UrlRun.Text = $"https://{s.Info.ServerName}:{ServerHost.LoadConfig().Port}";
        ThumbRun.Text = ServerCertificate.Format(s.Info.Thumbprint);
        JoinKeyText.Text = FormatKey(s.JoinKey);

        // Windows agents' and Linux computers' results together, newest first.
        var linuxHistory = s.LinuxHosts.SelectMany(h => h.History.Select(x => (Host: h.Name + " (Linux)", x)));
        Deployments.ItemsSource = history.Select(x => (Host: x.c.Hostname, x: x.h)).Concat(linuxHistory)
            .OrderByDescending(x => x.x.Timestamp).Take(200).Select(x => new Deployment(
                x.x.Timestamp.LocalDateTime.ToString("dd MMM HH:mm"), x.Host, string.IsNullOrEmpty(x.x.Name) ? x.x.Id : x.x.Name,
                x.x.Action.ToString(), x.x.Success ? "Success" : "Failed", x.x.Trigger)).ToList();

        var attention = new List<AttentionItem>();
        foreach (var c in approved.Where(c => !c.Online))
            attention.Add(new AttentionItem($"{c.Hostname} is not reachable", $"Last seen {Ui.Relative(c.Record.LastSeen)}. Check the PC is on and the agent service is running.", "", B("DangerBrush")));
        foreach (var c in clients.Where(c => c.Record.Status == ClientStatus.Pending))
            attention.Add(new AttentionItem($"{c.Hostname} is waiting for approval", $"{c.Record.MacSummary} · registered {Ui.Relative(c.Record.RegisteredAt)}", "", B("WarningBrush")));
        foreach (var r in s.Reviews.Where(r => r.Status == ReviewStatus.Pending).Take(10))
            attention.Add(new AttentionItem($"{r.Item.DisplayName} requested on {r.Hostname}", $"by {r.RequestedBy} · {Ui.Relative(r.RequestedAt)}{(r.InstalledBeforeReview ? " · already installed" : "")}", "", (Brush)FindResource("AccentBrush")));
        foreach (var g in updates.Where(u => !u.Hold).GroupBy(u => u.PolicyId).Take(10))
        {
            var first = g.First();
            var apps = string.Join(", ", g.Select(u => $"{u.Item.DisplayName} {u.Available}").Take(4)) + (g.Count() > 4 ? $" and {g.Count() - 4} more" : "");
            var pcs = g.SelectMany(u => u.Computers.Select(c => c.ClientId)).Distinct().Count();
            attention.Add(new AttentionItem($"{g.Count()} update(s) for policy \"{first.PolicyPath}\"", $"{apps} · {pcs} computer(s) · {(first.Mode == PolicyUpdateMode.Manual ? "waiting for you to deploy" : "agents update automatically")}. Click to review.",
                "\uE896", (Brush)FindResource("AccentBrush"), () => { PoliciesPage.RequestSelect("__updates"); MainWindow.Current?.Navigate("policies"); }));
        }
        foreach (var op in LinuxOpsMonitor.Running)
            attention.Add(new AttentionItem($"{op.HostName}: {op.Title}", $"{op.Step}… · started {op.Started:HH:mm}. Click to watch it in the terminal.", "\uE895", (Brush)FindResource("AccentBrush"), () => MainWindow.Current?.Activity?.Show(op.Id)));
        foreach (var x in s.LinuxHosts.SelectMany(h => h.History.Where(x => !x.Success && x.Timestamp > since).Select(x => (h, x))).OrderByDescending(x => x.x.Timestamp).Take(5))
            attention.Add(new AttentionItem($"{x.x.Name} failed on {x.h.Name} (Linux)", x.x.Message, "\uE783", B("DangerBrush"), () => OpenPolicyItem(x.h.Id)));
        foreach (var x in history.Where(x => !x.h.Success && x.h.Timestamp > since).Take(10))
            attention.Add(new AttentionItem($"{x.h.Name} failed on {x.c.Hostname}", x.h.Message, "", B("DangerBrush")));
        foreach (var h in s.LinuxHosts.Where(h => h.LastError != null || h.IdentityMismatch).OrderBy(h => h.Name))
            attention.Add(new AttentionItem($"{h.Name} (Linux) can't be reached", h.IdentityMismatch ? "Its SSH host key changed — Software Centre won't connect until you check it." : h.LastError!, "\uE756", B("DangerBrush"), () => OpenPolicyItem(h.Id)));
        var lxSecurity = s.LinuxHosts.Where(h => h.LastError == null && h.Updates.Any(u => u.Security)).ToList();
        if (lxSecurity.Count > 0)
            attention.Add(new AttentionItem($"{lxSecurity.Count} Linux computer(s) have security updates waiting", string.Join(", ", lxSecurity.Take(6).Select(h => $"{h.Name} ({h.Updates.Count(u => u.Security)})")) + ". Click to review.", "\uE756", B("WarningBrush"), () => OpenPolicyItem(lxSecurity[0].Id)));
        var lxReboot = s.LinuxHosts.Where(h => h.RebootRequired).ToList();
        if (lxReboot.Count > 0)
            attention.Add(new AttentionItem($"{lxReboot.Count} Linux computer(s) need a restart", string.Join(", ", lxReboot.Take(6).Select(h => h.Name)), "\uE756", B("WarningBrush"), () => OpenPolicyItem(lxReboot[0].Id)));
        if (attention.Count == 0) attention.Add(new AttentionItem("All good", "Nothing needs your attention right now.", "", B("SuccessBrush")));
        Attention.ItemsSource = attention;
    }

    static void OpenPolicyItem(string id)
    {
        PoliciesPage.RequestSelect(id);
        MainWindow.Current?.Navigate("policies");
    }

    void Attention_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Attention.SelectedItem is AttentionItem { Open: { } open })
        {
            Attention.SelectedItem = null;
            open();
        }
    }

    public static string FormatKey(string key) => key.Length == 8 ? $"{key[..4]} {key[4..]}" : key;

    void CopyMsi_Click(object sender, RoutedEventArgs e)
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        Ui.CopyToClipboard($"msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://{s.Info.ServerName}:{ServerHost.LoadConfig().Port} THUMBPRINT={s.Info.Thumbprint} JOINKEY={s.JoinKey} /qn");
    }

    void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        if (ServerContext.Snapshot is { } s) Ui.CopyToClipboard(s.JoinKey);
    }

    async void RegenerateKey_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("New join key", "Create a new join key? The current key stops working for new computers. Computers that have already joined are not affected.", "Create new key")) return;
        await ServerContext.RunAsync(async c => await c.RegenerateJoinKeyAsync());
    }

    void Detect_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.Navigate("detect");
}
