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
    public sealed record AttentionItem(string Title, string Detail, string Glyph, Brush Brush);

    public DashboardPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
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
        var history = clients.SelectMany(c => c.Record.History.Select(h => (c, h))).OrderByDescending(x => x.h.Timestamp).ToList();

        Stats.ItemsSource = new[]
        {
            new Stat("Managed clients", approved.Count.ToString(), "", B("TextBrush")),
            new Stat("Online", online.ToString(), "", B("SuccessBrush")),
            new Stat("Unreachable", (approved.Count - online).ToString(), "", approved.Count - online > 0 ? B("DangerBrush") : B("TextBrush")),
            new Stat("Awaiting approval", clients.Count(c => c.Record.Status == ClientStatus.Pending).ToString(), "", B("WarningBrush")),
            new Stat("Requests to review", s.Reviews.Count(r => r.Status == ReviewStatus.Pending).ToString(), "", (Brush)FindResource("AccentBrush")),
            new Stat("Failed (24 h)", history.Count(x => !x.h.Success && x.h.Timestamp > since).ToString(), "", B("DangerBrush")),
        };

        UrlRun.Text = $"https://{s.Info.ServerName}:{ServerHost.LoadConfig().Port}";
        ThumbRun.Text = ServerCertificate.Format(s.Info.Thumbprint);

        Deployments.ItemsSource = history.Take(200).Select(x => new Deployment(
            x.h.Timestamp.LocalDateTime.ToString("dd MMM HH:mm"), x.c.Hostname, string.IsNullOrEmpty(x.h.Name) ? x.h.Id : x.h.Name,
            x.h.Action.ToString(), x.h.Success ? "Success" : "Failed", x.h.Trigger)).ToList();

        var attention = new List<AttentionItem>();
        foreach (var c in approved.Where(c => !c.Online))
            attention.Add(new AttentionItem($"{c.Hostname} is not reachable", $"Last seen {Ui.Relative(c.Record.LastSeen)}. Check the PC is on and the agent service is running.", "", B("DangerBrush")));
        foreach (var c in clients.Where(c => c.Record.Status == ClientStatus.Pending))
            attention.Add(new AttentionItem($"{c.Hostname} is waiting for approval", $"{c.Record.MacSummary} · registered {Ui.Relative(c.Record.RegisteredAt)}", "", B("WarningBrush")));
        foreach (var r in s.Reviews.Where(r => r.Status == ReviewStatus.Pending).Take(10))
            attention.Add(new AttentionItem($"{r.Item.DisplayName} requested on {r.Hostname}", $"by {r.RequestedBy} · {Ui.Relative(r.RequestedAt)}{(r.InstalledBeforeReview ? " · already installed" : "")}", "", (Brush)FindResource("AccentBrush")));
        foreach (var x in history.Where(x => !x.h.Success && x.h.Timestamp > since).Take(10))
            attention.Add(new AttentionItem($"{x.h.Name} failed on {x.c.Hostname}", x.h.Message, "", B("DangerBrush")));
        if (attention.Count == 0) attention.Add(new AttentionItem("All good", "Nothing needs your attention right now.", "", B("SuccessBrush")));
        Attention.ItemsSource = attention;
    }

    void CopyMsi_Click(object sender, RoutedEventArgs e)
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        Ui.CopyToClipboard($"msiexec /i SoftwareCentre-Agent.msi SERVERURL=https://{s.Info.ServerName}:{ServerHost.LoadConfig().Port} THUMBPRINT={s.Info.Thumbprint} /qn");
    }

    void Detect_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.Navigate("detect");
}
