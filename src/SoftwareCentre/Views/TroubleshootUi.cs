using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// Console side of troubleshooting (1.0.9.1): Recheck, Retry, Fix it, the agent run mode dialog, and the Troubleshoot
/// window for a computer (why things failed, what's been done, what to do next).
/// </summary>
public static class TroubleshootUi
{
    public static string RunModeText(AgentRunMode? m) => m switch
    {
        AgentRunMode.UserSession => "User session",
        AgentRunMode.Hybrid => "Hybrid",
        AgentRunMode.System => "System",
        _ => "—",
    };

    /// <summary>"Hybrid (set on the workstation)" etc., from what the agent reported and what the server set.</summary>
    public static string RunModeSummary(ClientRecord r)
    {
        if (r.ReportedRunMode == null)
            return r.RunMode != null ? $"{RunModeText(r.RunMode)} (set here; needs agent 1.0.9.1)" : "System";
        var where = r.RunModeSource switch { "workstation" => "set on the computer", "server" => r.RunModeLocked ? "set here, locked" : "set here", _ => "default" };
        var pending = r.RunMode != null && r.RunMode != r.ReportedRunMode && !(r.RunModeSource == "workstation" && !r.RunModeLocked) ? $" → {RunModeText(r.RunMode)} at next check-in" : "";
        return $"{RunModeText(r.ReportedRunMode)} ({where}){pending}";
    }

    /// <summary>Re-applies policies now (policies/folders at any depth, or computers) and opens the Tasks bar on it.</summary>
    public static async Task RecheckAsync(List<string> nodeIds, List<string> clientIds)
    {
        var lines = await ServerContext.GetAsync(c => c.RecheckAsync(nodeIds, clientIds));
        if (lines == null) return;
        MainWindow.Current?.Activity?.Show(starting: true);
        await ServerContext.RefreshAsync();
    }

    public static async Task FixAsync(List<string> clientIds, FixAction fix)
    {
        if (fix is FixAction.UseHybridMode or FixAction.UseUserSessionMode &&
            !Ui.Confirm("Change run mode", $"{Troubleshooter.FixText(fix)}?\n\n{RunModeHelp}", "Change"))
            return;
        var lines = await ServerContext.GetAsync(c => c.FixAsync(clientIds, fix));
        if (lines == null) return;
        MainWindow.Current?.Activity?.Show(starting: true);
        await ServerContext.RefreshAsync();
    }

    public static async Task RetryAsync(NotificationItem n)
    {
        if (n.ClientId == null || n.PackageId == null || n.Source == null) return;
        if (await ServerContext.RunAsync(c => c.RetryAsync(new RetryRequest { ClientId = n.ClientId, Source = n.Source.Value, PackageId = n.PackageId, Action = n.Action ?? Core.Packages.PackageAction.Install })))
            MainWindow.Current?.ShowBanner("info", $"Retry of {n.PackageName ?? n.PackageId} queued for {n.Computer}: it runs at the computer's next check-in.", null, null);
    }

    public const string RunModeHelp =
        "System: the agent runs package managers as SYSTEM (works with nobody signed in; needs the Visual C++ runtime, which it installs itself).\n" +
        "Hybrid: as SYSTEM first; if that can't work (e.g. winget can't start), the same job is retried in the signed-in user's session.\n" +
        "User session: always in the signed-in user's session — needs someone signed in. For administrators it uses their full rights; " +
        "for standard users the package's default scope is used, so some apps install for that user only.";

    /// <summary>Chooses the run mode for computers (and whether the workstation may change it).</summary>
    public static async Task RunModeDialogAsync(List<ClientRecord> computers)
    {
        if (computers.Count == 0) return;
        var first = computers[0];
        var form = new FormDialog(CUi.Owner, "Agent run mode", computers.Count == 1
                ? $"{first.Name}: now {RunModeSummary(first)}."
                : $"{computers.Count} computers.", "Apply", 560)
            .Choice("mode", "Run mode", new (string, AgentRunMode?)[]
            {
                ("Not set here — the computer's own choice (System unless set on it)", null),
                ("System — as the agent service (default)", AgentRunMode.System),
                ("Hybrid — System first, then the signed-in user's session", AgentRunMode.Hybrid),
                ("User session — always as the signed-in user", AgentRunMode.UserSession),
            }, first.RunMode, RunModeHelp)
            .Check("lock", "Lock it (administrators can't change it on the computer)", first.RunModeLocked);
        if (!form.ShowForm()) return;
        var mode = form.V<AgentRunMode?>("mode");
        var older = computers.Where(c => !c.Supports("runmode-1")).ToList();
        if (await ServerContext.RunAsync(c => c.SetRunModeAsync(computers.Select(x => x.Id).ToList(), mode, form.B("lock") && mode != null)) && older.Count > 0)
            Ui.Info("Agent run mode", $"Saved. {string.Join(", ", older.Select(o => o.Name))} {(older.Count == 1 ? "has" : "have")} an older agent: the run mode applies once it's updated to 1.0.9.1 (Computers → Actions → Update agent now).");
    }

    /// <summary>The Troubleshoot window for a Windows computer.</summary>
    public static void Open(string clientId) => CUi.Window("Troubleshoot", new TroubleshootView(clientId), 900, 640).Show();
}

/// <summary>A computer's problems: from its health check and from failed deployments, with why, what's been tried and Fix it.</summary>
public sealed class TroubleshootView : DockPanel
{
    readonly string _id;
    readonly StackPanel _body = new();

    public TroubleshootView(string clientId)
    {
        _id = clientId;
        Margin = new Thickness(22);
        Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        ServerContext.Changed += Render;
        Unloaded += (_, _) => ServerContext.Changed -= Render;
        Render();
    }

    void Render()
    {
        _body.Children.Clear();
        var c = ServerContext.Snapshot?.Clients.FirstOrDefault(x => x.Id == _id);
        if (c == null) { _body.Children.Add(CUi.Muted("This computer no longer exists.")); return; }
        var r = c.Record;
        _body.Children.Add(CUi.Text(c.Name, 18, true));
        _body.Children.Add(CUi.Muted($"{r.Code} · agent {r.AgentVersion ?? "?"} · {(c.Online ? "online" : "offline")} · run mode {TroubleshootUi.RunModeSummary(r)}" +
                                     $" · winget {(r.WingetAvailable ? "available" : "not available")}", 12));
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 6) };
        actions.Children.Add(CUi.Button("Recheck now", async () => await TroubleshootUi.RecheckAsync(new(), new() { _id }), "PrimaryButton", "Re-apply the policy: retry failed installs and install anything missing"));
        actions.Children.Add(CUi.Button("Change run mode…", async () => await TroubleshootUi.RunModeDialogAsync(new() { r })));
        actions.Children.Add(CUi.Button("Collect inventory", async () => await ServerContext.RunAsync(cl => cl.QueueActionAsync(_id, new AgentAction { Type = AgentActionType.Inventory, Trigger = "Admin" }))));
        if (!r.Supports("actions-2"))
            actions.Children.Add(CUi.Button("Update agent now", async () => await ServerContext.RunAsync(cl => cl.QueueActionAsync(_id, new AgentAction { Type = AgentActionType.UpdateAgent, Trigger = "Admin" })),
                tip: "1.0.9.1 agents diagnose and fix problems by themselves"));
        _body.Children.Add(actions);
        if (!r.Supports("actions-2"))
            _body.Children.Add(CUi.Notice("info", "", CUi.Text($"This computer's agent ({r.AgentVersion ?? "older"}) doesn't run fixes or report its health. Causes below are worked out by the server from its results; Fix it updates the agent first.", 12), new Thickness(0, 0, 0, 8)));

        var problems = r.Health.Where(h => !h.Fixed).Select(h => (h, Source: "Health check"))
            .Concat(r.Problems.Where(p => r.Health.All(h => h.Code != p.Code || h.Fixed)).Select(p => (h: p, Source: "Failed deployment")))
            .ToList();
        var fixedOnes = r.Health.Where(h => h.Fixed).ToList();
        _body.Children.Add(CUi.Heading(problems.Count == 0 ? "No problems reported" : $"Problems ({problems.Count})"));
        if (problems.Count == 0)
            _body.Children.Add(CUi.Muted("Nothing has failed recently on this computer." + (r.Supports("health-1") ? " Its agent also checks every hour that winget can run." : ""), 12.5));
        foreach (var (p, source) in problems)
        {
            var code = Enum.TryParse<ProblemCode>(p.Code, out var pc) ? pc : ProblemCode.Unknown;
            var d = Troubleshooter.Describe(code);
            var box = new StackPanel();
            box.Children.Add(CUi.Row(CUi.Badge(source, source == "Health check" ? "warning" : "danger"), CUi.Text(d.Title, 14, true)));
            box.Children.Add(CUi.Muted($"{p.At:ddd d MMM HH:mm} · {p.Detail}", 12, new Thickness(0, 4, 0, 0)));
            box.Children.Add(CUi.Text("Why: " + d.Why, 12.5, margin: new Thickness(0, 6, 0, 0)));
            box.Children.Add(CUi.Text("What to do: " + d.WhatToDo, 12.5, margin: new Thickness(0, 4, 0, 0)));
            if (p.Remediation != null) box.Children.Add(CUi.Muted("Already tried: " + p.Remediation, 12, new Thickness(0, 4, 0, 0)));
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (d.Fix is not (FixAction.None or FixAction.Retry or FixAction.RestartComputer))
                buttons.Children.Add(CUi.Button("Fix it: " + Troubleshooter.FixText(d.Fix), async () => await TroubleshootUi.FixAsync(new() { _id }, d.Fix), "PrimaryButton"));
            buttons.Children.Add(CUi.Button("Retry", async () => await TroubleshootUi.RecheckAsync(new(), new() { _id })));
            if (Troubleshooter.UserSessionMayHelp(code) && r.ReportedRunMode is null or AgentRunMode.System && d.Fix != FixAction.UseHybridMode)
                buttons.Children.Add(CUi.Button("Use Hybrid run mode", async () => await TroubleshootUi.FixAsync(new() { _id }, FixAction.UseHybridMode)));
            box.Children.Add(buttons);
            _body.Children.Add(CUi.Box(box));
        }
        if (fixedOnes.Count > 0)
        {
            _body.Children.Add(CUi.Heading("Fixed automatically"));
            foreach (var f in fixedOnes) _body.Children.Add(CUi.Text($"✓ {f.Title} — {f.Remediation} ({f.At:ddd d MMM HH:mm})", 12.5, brush: "SuccessBrush", margin: new Thickness(0, 0, 0, 4)));
        }
    }
}
