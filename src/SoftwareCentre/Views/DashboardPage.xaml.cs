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
        ComplianceContext.Changed += () => Dispatcher.BeginInvoke(Render);
        ComplianceContext.Start();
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
        Deployments.ItemsSource = history.Select(x => (Host: x.c.Name, x: x.h)).Concat(linuxHistory)
            .OrderByDescending(x => x.x.Timestamp).Take(200).Select(x => new Deployment(
                x.x.Timestamp.LocalDateTime.ToString("dd MMM HH:mm"), x.Host, string.IsNullOrEmpty(x.x.Name) ? x.x.Id : x.x.Name,
                x.x.Action.ToString(), x.x.Success ? "Success" : "Failed", x.x.Trigger)).ToList();

        var attention = new List<AttentionItem>();
        foreach (var c in approved.Where(c => !c.Online))
            attention.Add(new AttentionItem($"{c.Name} is not reachable", $"Last seen {Ui.Relative(c.Record.LastSeen)}. Check the PC is on and the agent service is running.", "", B("DangerBrush")));
        foreach (var c in clients.Where(c => c.Record.Status == ClientStatus.Pending))
            attention.Add(new AttentionItem($"{c.Name} is waiting for approval", $"{c.Record.MacSummary} · registered {Ui.Relative(c.Record.RegisteredAt)}", "", B("WarningBrush")));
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
            attention.Add(new AttentionItem($"{op.HostName}: {op.Title}", $"{op.Step}… · started {op.Started:HH:mm}. Click to see its stages and output.", "\uE895", (Brush)FindResource("AccentBrush"), () => MainWindow.Current?.Activity?.Show(op.Id)));
        foreach (var x in s.LinuxHosts.SelectMany(h => h.History.Where(x => !x.Success && x.Timestamp > since).Select(x => (h, x))).OrderByDescending(x => x.x.Timestamp).Take(5))
            attention.Add(new AttentionItem($"{x.x.Name} failed on {x.h.Name} (Linux)", x.x.Message, "\uE783", B("DangerBrush"), () => OpenPolicyItem(x.h.Id)));
        foreach (var x in history.Where(x => !x.h.Success && x.h.Timestamp > since).Take(10))
            attention.Add(new AttentionItem($"{x.h.Name} failed on {x.c.Name}", x.h.Message, "", B("DangerBrush")));
        foreach (var h in s.LinuxHosts.Where(h => h.LastError != null || h.IdentityMismatch).OrderBy(h => h.Name))
            attention.Add(new AttentionItem($"{h.Name} (Linux) can't be reached", h.IdentityMismatch ? "Its SSH host key changed — Software Centre won't connect until you check it." : h.LastError!, "\uE756", B("DangerBrush"), () => OpenPolicyItem(h.Id)));
        var lxSecurity = s.LinuxHosts.Where(h => h.LastError == null && h.Updates.Any(u => u.Security)).ToList();
        if (lxSecurity.Count > 0)
            attention.Add(new AttentionItem($"{lxSecurity.Count} Linux computer(s) have security updates waiting", string.Join(", ", lxSecurity.Take(6).Select(h => $"{h.Name} ({h.Updates.Count(u => u.Security)})")) + ". Click to review.", "\uE756", B("WarningBrush"), () => OpenPolicyItem(lxSecurity[0].Id)));
        var lxReboot = s.LinuxHosts.Where(h => h.RebootRequired).ToList();
        if (lxReboot.Count > 0)
            attention.Add(new AttentionItem($"{lxReboot.Count} Linux computer(s) need a restart", string.Join(", ", lxReboot.Take(6).Select(h => h.Name)), "\uE756", B("WarningBrush"), () => OpenPolicyItem(lxReboot[0].Id)));
        // Troubleshooting: problems that stop deployments on a computer (from its health check or failed jobs), with a fix.
        foreach (var c in approved)
        {
            var open = c.Record.Health.Where(h => !h.Fixed).Concat(c.Record.Problems.Where(p => p.At > DateTimeOffset.Now.AddDays(-2) && Core.Agent.Troubleshooter.BlocksEverything(Enum.TryParse<Core.Agent.ProblemCode>(p.Code, out var pc) ? pc : Core.Agent.ProblemCode.Unknown)
                                                                                    && c.Record.Health.All(h => h.Code != p.Code || h.Fixed))).FirstOrDefault();
            if (open == null) continue;
            var id = c.Id;
            var d = Core.Agent.Troubleshooter.Describe(Enum.TryParse<Core.Agent.ProblemCode>(open.Code, out var code) ? code : Core.Agent.ProblemCode.Unknown);
            attention.Add(new AttentionItem($"{c.Name}: {d.Title}", $"{d.Why} Click to troubleshoot (Fix it: {Core.Agent.Troubleshooter.FixText(d.Fix).ToLowerInvariant()}).", "\uE90F", B("DangerBrush"), () => TroubleshootUi.Open(id)));
        }

        // Compliance: suspensions, paused rollouts, approvals and non-compliant computers.
        var cs = ComplianceContext.Snapshot;
        foreach (var x in ComplianceContext.ActiveSuspensions)
            attention.Add(new AttentionItem($"Deployments suspended: {x.Describe}", $"Since {x.At:ddd HH:mm} by {x.By} — {x.Reason}. Click to review or resume.", "\uE7BA", B("DangerBrush"), SuspensionsView.Open));
        foreach (var r in (cs?.Rollouts ?? new()).Where(r => !r.IsClosed && r.Paused).Take(5))
            attention.Add(new AttentionItem($"Rollout paused: {r.AppName} {r.TargetVersion}", $"{r.PauseReason} · {r.FailedCount} failed of {r.Completed}. Click to review.", "\uE769", B("WarningBrush"), () => RolloutView.Open(r.Id)));
        var approvals = (cs?.Rollouts ?? new()).Where(r => r.State == Core.Compliance.RolloutState.AwaitingApproval).ToList();
        if (approvals.Count > 0)
            attention.Add(new AttentionItem($"{approvals.Count} rollout(s) waiting for approval", string.Join(", ", approvals.Take(5).Select(r => $"{r.AppName} {r.TargetVersion}")), "\uE72E", B("WarningBrush"), () => PoliciesPage.RequestSelectCompliance(approvals[0].PolicyId)));
        foreach (var a in (cs?.Assessments ?? new()).Where(a => a.NonCompliant > 0))
            attention.Add(new AttentionItem($"{a.NonCompliant} computer(s) non-compliant with \"{ComplianceContext.Policy(a.PolicyId)?.Name}\"", "Requirements are past their deadlines. Click to see which computers and why.", "\uE711", B("DangerBrush"), () => PoliciesPage.RequestSelectCompliance(a.PolicyId)));
        if (cs?.LastError != null) attention.Add(new AttentionItem("Compliance assessment failed", cs.LastError, "\uE783", B("DangerBrush")));
        RenderCompliance();

        if (attention.Count == 0) attention.Add(new AttentionItem("All good", "Nothing needs your attention right now.", "", B("SuccessBrush")));
        Attention.ItemsSource = attention;
    }

    /// <summary>The compliance card: overall figures across Compliance Policies, the four states, and the engine status.</summary>
    void RenderCompliance()
    {
        var cs = ComplianceContext.Snapshot;
        if (cs == null || cs.Policies.Count == 0) { ComplianceCard.Visibility = Visibility.Collapsed; return; }
        ComplianceCard.Visibility = Visibility.Visible;
        var endpoints = cs.Assessments.SelectMany(a => a.Endpoints).ToList();
        int N(Core.Compliance.ComplianceStatus st) => endpoints.Count(e => e.Status == st);
        var exempt = N(Core.Compliance.ComplianceStatus.Exempt);
        var percent = endpoints.Count - exempt > 0 ? N(Core.Compliance.ComplianceStatus.Compliant) * 100.0 / (endpoints.Count - exempt) : (double?)null;
        var root = new StackPanel();
        var head = new DockPanel();
        var open = CUi.Button("Open Compliance Policies", () => MainWindow.Current?.Navigate("policies"));
        DockPanel.SetDock(open, Dock.Right);
        head.Children.Add(open);
        head.Children.Add(CUi.Text("Compliance", 15, true));
        root.Children.Add(head);
        var tiles = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 10, 0, 6) };
        void Tile(string label, string value, string tone)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            sp.Children.Add(CUi.Muted(label, 11.5));
            sp.Children.Add(CUi.Text(value, 20, true, CUi.ToneKeys(tone).Strong));
            tiles.Children.Add(sp);
        }
        Tile("Overall", ComplianceContext.Percent(percent), N(Core.Compliance.ComplianceStatus.NonCompliant) > 0 ? "danger" : "success");
        Tile("Compliant", N(Core.Compliance.ComplianceStatus.Compliant).ToString(), "success");
        Tile("Pending", N(Core.Compliance.ComplianceStatus.Pending).ToString(), "warning");
        Tile("Non-compliant", N(Core.Compliance.ComplianceStatus.NonCompliant).ToString(), "danger");
        Tile("Unknown / not evaluated", $"{N(Core.Compliance.ComplianceStatus.Unknown)} / {N(Core.Compliance.ComplianceStatus.NotEvaluated)}", "neutral");
        var active = cs.Rollouts.Count(r => !r.IsClosed);
        Tile("Active rollouts", active.ToString(), cs.Rollouts.Any(r => !r.IsClosed && r.Paused) ? "warning" : "neutral");
        root.Children.Add(tiles);
        var modes = cs.Policies.GroupBy(p => p.Enabled ? ComplianceContext.ModeText(p.Mode) : "Disabled").Select(g => $"{g.Count()} {g.Key}");
        var suspended = ComplianceContext.ActiveSuspensions.Count;
        root.Children.Add(CUi.Muted($"{cs.Policies.Count} Compliance Polic{(cs.Policies.Count == 1 ? "y" : "ies")}: {string.Join(", ", modes)} · " +
                                    (suspended > 0 ? $"{suspended} emergency suspension(s) active · " : "no emergency suspensions · ") +
                                    $"engine: {cs.EngineStatus}{(cs.LastRun is { } t ? $", last assessed {Ui.Relative(t)}" : "")}", 12));
        ComplianceCard.Child = root;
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
