using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public sealed class ClientRow
{
    public ClientRow(ClientView v) => View = v;
    public ClientRow(LinuxHost h, string policyPath) { Lx = h; _policyPath = policyPath; }
    readonly string? _policyPath;
    public ClientView? View { get; }
    /// <summary>Set for Linux computers (managed over SSH, no agent).</summary>
    public LinuxHost? Lx { get; }
    public bool IsLinux => Lx != null;
    public ClientRecord R => View!.Record;
    public string Id => Lx?.Id ?? R.Id;
    /// <summary>Real host name (Windows) or address (Linux): used to connect.</summary>
    public string Hostname => Lx?.Address ?? R.Hostname;
    /// <summary>Name shown in the console: the display name, or the host name.</summary>
    public string Name => Lx?.Name ?? R.Name;
    public string Code => Lx?.Code ?? R.Code;
    public string PolicyPath => _policyPath ?? View!.PolicyPath;
    public string OsText => Lx != null
        ? $"Linux{(Lx.Os.PrettyName.Length > 0 ? " · " + Lx.Os.PrettyName : "")}"
        : string.IsNullOrWhiteSpace(R.OsVersion) ? "Windows" : R.OsVersion.Replace("Microsoft ", "");
    public string OsSort => (IsLinux ? "2 " : "1 ") + OsText;
    public string Disk => Lx != null || R.DiskTotalGb <= 0 ? "—" : $"{R.DiskFreeGb:0} GB";
    public string VerifiedText => Lx != null ? "—" : R.Verification switch { null => "—", { Ok: true } => "✓", { Ok: false } => "✗ mismatch", _ => "pending" };
    public string StatusText => Lx is { } h
        ? (LinuxOpsMonitor.Running.Any(o => o.HostId == h.Id) ? "Working…"
            : h.IdentityMismatch ? "Host key changed"
            : h.LastError != null ? "Unreachable"
            : h.LastCheck == null ? "Not checked yet"
            : h.RebootRequired ? "Restart needed"
            : h.Updates.Count > 0 ? $"{h.Updates.Count} update(s)"
            : "Up to date")
        : View!.StatusText;
    public string Tone => Lx is { } h
        ? (LinuxOpsMonitor.Running.Any(o => o.HostId == h.Id) ? "accent"
            : h.IdentityMismatch || h.LastError != null ? "danger"
            : h.LastCheck == null ? "neutral"
            : h.RebootRequired || h.Updates.Count > 0 ? "warning" : "success")
        : R.Status switch
        {
            ClientStatus.Pending => "warning",
            ClientStatus.PreStaged => "neutral",
            ClientStatus.Rejected => "danger",
            _ => View!.Online ? "success" : "danger",
        };
    /// <summary>Problems first when sorting by status.</summary>
    public int StatusRank => Tone switch { "danger" => 0, "warning" => 1, "accent" => 2, "neutral" => 3, _ => 4 };
    public string Ip => Lx?.Address ?? R.IpAddresses.FirstOrDefault() ?? "";
    /// <summary>The most recent unresolved problem (health check or failed deployment), or "" when none.</summary>
    public string ProblemText
    {
        get
        {
            if (Lx != null) return "";
            var open = R.Health.Where(h => !h.Fixed).Concat(R.Problems.Where(p => p.At > DateTimeOffset.Now.AddDays(-7) && R.Health.All(h => h.Code != p.Code || h.Fixed))).OrderByDescending(p => p.At).ToList();
            return open.Count == 0 ? "" : open.Count == 1 ? open[0].Title : $"{open[0].Title} (+{open.Count - 1})";
        }
    }
    public string RunModeText => Lx != null ? "SSH" : TroubleshootUi.RunModeText(R.ReportedRunMode ?? R.RunMode ?? Core.Protocol.AgentRunMode.System) + (R.RunModeSource == "workstation" ? " (local)" : R.RunModeLocked ? " (locked)" : "");
    /// <summary>Compliance status from the Compliance Policy that assesses this computer ("—" when none does).</summary>
    public string ComplianceText => ComplianceContext.Endpoint(Id) is { } e
        ? ComplianceContext.StatusText(e.Status) + (e.Overdue > 0 ? $" ({e.Overdue})" : "")
        : "—";
    public string Mac => Lx != null ? "—" : R.Macs.FirstOrDefault() ?? "";
    public string User => Lx != null ? "" : R.LoggedOnUser ?? "";
    public string LastSeen => Ui.Relative(Lx != null ? Lx.LastContact : R.LastSeen);
    public string SoftwareText => Lx is { } h
        ? (h.Packages.Count == 0 ? "—" : $"{h.Packages.Count(p => p.Version != null)}/{h.Packages.Count}")
        : View!.Desired.Count == 0 ? "—" : View.OutstandingCount == 0 ? $"{View.Desired.Count} ✓" : $"{View.Desired.Count - View.OutstandingCount}/{View.Desired.Count}";
}

public partial class ClientsPage : UserControl, IPage
{
    readonly ObservableCollection<ClientRow> _rows = new();
    string _busySignature = "";
    readonly ICollectionView _view;

    public string Title => "Computers";
    public string Subtitle => "All managed computers — Windows (agent) and Linux (SSH). Add computers, approve new agents, see what needs attention, and place computers into policies.";

    public ClientsPage()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is ClientRow r && Matches(r);
        Table.ItemsSource = _view;
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
        // Linux rows show "Working…" while a task runs: refresh only when the set of busy computers changes.
        LinuxOpsMonitor.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            var busy = string.Join(",", LinuxOpsMonitor.Running.Select(o => o.HostId).Distinct().OrderBy(x => x));
            if (busy == _busySignature || !_rows.Any(r => r.IsLinux)) return;
            _busySignature = busy;
            Render();
        });
        ApplySort();
    }

    public async Task OnShownAsync()
    {
        Render();
        await ServerContext.RefreshAsync();
    }

    bool Matches(ClientRow r)
    {
        var ok = StatusFilter?.SelectedIndex switch
        {
            1 => !r.IsLinux && r.R.Status == ClientStatus.Pending,
            2 => r.IsLinux ? r.Lx!.LastError != null || r.Lx.IdentityMismatch : r.R.Status == ClientStatus.Approved && !r.View!.Online,
            3 => r.IsLinux ? r.Lx!.LastError == null && r.Lx.LastContact != null : r.R.Status == ClientStatus.Approved && r.View!.Online,
            4 => !r.IsLinux && r.R.Status == ClientStatus.PreStaged,
            5 => !r.IsLinux,
            6 => r.IsLinux,
            7 => r.Tone is "warning" or "danger",
            _ => true,
        };
        if (!ok) return false;
        var f = Filter?.Text.Trim() ?? "";
        return f.Length == 0 || r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Hostname.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Ip.Contains(f) || r.OsText.Contains(f, StringComparison.OrdinalIgnoreCase) ||
               (!r.IsLinux && r.R.Macs.Any(m => m.Contains(f, StringComparison.OrdinalIgnoreCase))) || r.User.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        var selected = Table.SelectedItems.OfType<ClientRow>().Select(r => r.Id).ToHashSet();
        _rows.Clear();
        foreach (var c in s.Clients.Where(c => !c.IsServer)) _rows.Add(new ClientRow(c));
        foreach (var h in s.LinuxHosts) _rows.Add(new ClientRow(h, h.PolicyNodeId == null ? "Unassigned" : ServerStore.PolicyPathOf(s.Policies, h.PolicyNodeId)));
        RenderSelf(s);
        foreach (var r in _rows.Where(r => selected.Contains(r.Id))) Table.SelectedItems.Add(r);
        RenderDetails();
    }

    ClientView? _self;

    /// <summary>The server is shown in its own section and never placed in a policy.</summary>
    void RenderSelf(AdminSnapshot s)
    {
        _self = s.Clients.FirstOrDefault(c => c.IsServer);
        var agent = Core.Util.ServiceControl.Query(Core.AppPaths.AgentServiceName);
        SelfText.Text = $"{Environment.MachineName} · {Core.Util.SystemInfo.OsDescription} · {Core.Util.SystemInfo.PrimaryIPv4} · "
                        + (_self == null
                            ? (agent == Core.Util.ServiceState.NotInstalled ? "agent not installed (not required on the server)" : $"agent service {agent.ToString().ToLowerInvariant()}")
                            : $"agent {_self.Record.Code}, {_self.StatusText.ToLowerInvariant()}, last seen {Ui.Relative(_self.Record.LastSeen)} · not part of any policy");
        SelfInstallButton.Visibility = agent == Core.Util.ServiceState.NotInstalled ? Visibility.Visible : Visibility.Collapsed;
        SelfInventoryButton.Visibility = _self != null ? Visibility.Visible : Visibility.Collapsed;
    }

    async void SelfInstall_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Install agent on this computer", "Optional: the agent lets the server keep its own software up to date. The server is not placed in any policy. Install it?", "Install agent")) return;
        await MainWindow.Current!.Busy(() => Hosting.ElevatedActions.InvokeAsync("install-local-agent"));
        await ServerContext.RefreshAsync();
    }

    void SelfInventory_Click(object sender, RoutedEventArgs e)
    {
        if (_self != null) ShowInventory(new ClientRow(_self));
    }

    async void Verify_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.VerifyClientAsync(r.Id); });
    }

    async void Reinstall_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        await AgentDeployFlow.DeployAsync(Window.GetWindow(this), sel.Select(s => s.Hostname).ToList(), reinstall: true);
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();
    void Filter_Changed(object sender, SelectionChangedEventArgs e) => _view?.Refresh();
    void Table_SelectionChanged(object sender, SelectionChangedEventArgs e) => RenderDetails();

    /// <summary>Selected Windows computers (agent actions apply to these).</summary>
    List<ClientRow> Selected() => Table.SelectedItems.OfType<ClientRow>().Where(r => !r.IsLinux).ToList();
    List<ClientRow> SelectedLinux() => Table.SelectedItems.OfType<ClientRow>().Where(r => r.IsLinux).ToList();

    List<ClientRow> RequireSelection()
    {
        var s = Selected();
        if (s.Count == 0)
            Ui.Info("No Windows computer selected", SelectedLinux().Count > 0
                ? "That's for Windows computers (agents). For Linux computers use the buttons in the details panel, or open them in Policies."
                : "Select one or more computers first.");
        return s;
    }

    // ------------------------------------------------------------------ add computer, sorting, Linux

    void AddComputer_Click(object sender, RoutedEventArgs e)
    {
        AddButton.ContextMenu.PlacementTarget = AddButton;
        AddButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        AddButton.ContextMenu.IsOpen = true;
    }

    async void AddWindows_Click(object sender, RoutedEventArgs e) => await AddComputerFlow.AddWindowsAsync(Window.GetWindow(this));
    async void AddLinux_Click(object sender, RoutedEventArgs e) => await AddComputerFlow.AddLinuxAsync(Window.GetWindow(this));

    void Sort_Changed(object sender, SelectionChangedEventArgs e) => ApplySort();

    void ApplySort()
    {
        if (_view == null) return;
        using (_view.DeferRefresh())
        {
            _view.SortDescriptions.Clear();
            switch (SortBox?.SelectedIndex ?? 0)
            {
                case 1:
                    _view.SortDescriptions.Add(new SortDescription(nameof(ClientRow.OsSort), ListSortDirection.Ascending));
                    break;
                case 2:
                    break;
                case 3:
                    _view.SortDescriptions.Add(new SortDescription(nameof(ClientRow.PolicyPath), ListSortDirection.Ascending));
                    break;
                default:
                    _view.SortDescriptions.Add(new SortDescription(nameof(ClientRow.StatusRank), ListSortDirection.Ascending));
                    break;
            }
            _view.SortDescriptions.Add(new SortDescription(nameof(ClientRow.Name), ListSortDirection.Ascending));
        }
    }

    ClientRow? SingleLinux => Table.SelectedItems.Count == 1 && Table.SelectedItem is ClientRow { IsLinux: true } r ? r : null;

    async Task LinuxActionAsync(string action, IEnumerable<string> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return;
        if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = action, HostIds = list })))
        {
            LinuxOpsMonitor.Kick();
            MainWindow.Current?.Activity?.Show(hostId: list.Count == 1 ? list[0] : null, starting: true);
        }
    }

    async void LxCheck_Click(object sender, RoutedEventArgs e) => await LinuxActionAsync("check", SelectedLinux().Select(r => r.Id));

    async void LxUpdate_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedLinux();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Install updates", $"Install updates on {string.Join(", ", sel.Select(r => r.Name))} now? The policy's restart setting applies afterwards.", "Install")) return;
        await LinuxActionAsync("update", sel.Select(r => r.Id));
    }

    async void LxRestart_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedLinux();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Restart", $"Restart {string.Join(", ", sel.Select(r => r.Name))} in 1 minute? Signed-in users are told in their terminal.", "Restart", danger: true)) return;
        await LinuxActionAsync("restart", sel.Select(r => r.Id));
    }

    void LxOpen_Click(object sender, RoutedEventArgs e)
    {
        if (SingleLinux is not { } r) return;
        PoliciesPage.RequestSelect(r.Id);
        MainWindow.Current?.Navigate("policies");
    }

    async void LxRemove_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedLinux();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Remove Linux computers", $"Stop managing {string.Join(", ", sel.Select(r => r.Name))}? Nothing is changed or uninstalled on the computers.", "Remove", danger: true)) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.RemoveLinuxHostAsync(r.Id); });
        await ServerContext.RefreshAsync();
    }

    sealed record DesiredLine(string Name, string State);
    sealed record HistoryLine(string Title, string Detail);

    void RenderDetails()
    {
        var all = Table.SelectedItems.OfType<ClientRow>().ToList();
        LinuxDetailButtons.Visibility = all.Count > 0 && all.All(r => r.IsLinux) ? Visibility.Visible : Visibility.Collapsed;
        WindowsDetailButtons.Visibility = all.Count == 1 && !all[0].IsLinux ? Visibility.Visible : Visibility.Collapsed;
        DEditor.Visibility = all.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (all.Count == 1 && all[0].IsLinux) { DEditor.ShowLinux(all[0].Lx!); RenderLinuxDetails(all[0].Lx!, all[0].PolicyPath); return; }
        var sel = Selected();
        if (sel.Count != 1)
        {
            Details.Visibility = Visibility.Collapsed;
            NoSelection.Visibility = Visibility.Visible;
            NoSelection.Text = all.Count == 0 ? "Select a computer to see details" : $"{all.Count} computers selected";
            if (all.Count > 1 && all.All(r => r.IsLinux)) { Details.Visibility = Visibility.Visible; NoSelection.Visibility = Visibility.Collapsed; DHost.Text = $"{all.Count} Linux computers"; DSummary.Text = ""; DRules.Text = ""; DDesired.ItemsSource = null; DHistory.ItemsSource = null; }
            return;
        }
        var c = sel[0];
        var r = c.R;
        Details.Visibility = Visibility.Visible;
        NoSelection.Visibility = Visibility.Collapsed;
        DHost.Text = r.Name;
        DEditor.ShowWindows(r);
        DSummary.Text =
            $"Identifier {r.Code} · {c.StatusText}{(r.Busy ? " · installing" : "")}\n" +
            $"Host name: {r.Hostname}\n" +
            $"{r.OsVersion}\n" +
            $"Domain: {(string.IsNullOrEmpty(r.Domain) ? "workgroup" : r.Domain)}\n" +
            $"IP: {string.Join(", ", r.IpAddresses)}\n" +
            $"MAC: {string.Join(", ", r.Macs)}\n" +
            $"User: {r.LoggedOnUser ?? "—"}\n" +
            (r.DiskTotalGb > 0 ? $"System drive: {r.DiskFreeGb:0} GB free of {r.DiskTotalGb:0} GB\n" : "") +
            $"Agent {r.AgentVersion ?? "—"} · last seen {Ui.Relative(r.LastSeen)}\n" +
            $"winget {(r.WingetAvailable ? "✓" : "✗")} · Chocolatey {(r.ChocolateyAvailable ? "✓" : "✗")}" +
            (string.IsNullOrWhiteSpace(r.Notes) ? "" : $"\nNotes: {r.Notes}");

        DRules.Text = $"Policy: {c.View.PolicyPath} · Computer-specific items: {r.Items.Count}";
        var managed = r.Managed.Select(m => m.Key).ToHashSet();
        DDesired.ItemsSource = c.View.Desired.Select(d => new DesiredLine($"{d.DisplayName} ({d.SourceLabel})", managed.Contains(d.Key) ? "installed ✓" : "pending")).ToList();
        DHistory.ItemsSource = r.History.Take(15).Select(h => new HistoryLine(
            $"{(h.Success ? "✓" : "✗")} {h.Action} {h.Name}", $"{h.Timestamp.LocalDateTime:dd MMM HH:mm} · {h.Trigger} · {h.Message}")).ToList();
    }

    void RenderLinuxDetails(LinuxHost h, string policyPath)
    {
        Details.Visibility = Visibility.Visible;
        NoSelection.Visibility = Visibility.Collapsed;
        DHost.Text = h.Name;
        var busy = LinuxOpsMonitor.Running.FirstOrDefault(o => o.HostId == h.Id);
        DSummary.Text =
            $"{h.Code} · Linux, managed over SSH (no agent)\n" +
            $"{(h.Os.PrettyName.Length > 0 ? h.Os.PrettyName : "OS not read yet")}{(h.Os.Kernel.Length > 0 ? $" · kernel {h.Os.Kernel}" : "")}\n" +
            $"Address: {h.Address}:{h.Port}\n" +
            $"Last contact: {Ui.Relative(h.LastContact)} · last check {Ui.Relative(h.LastCheck)}\n" +
            $"Updates waiting: {h.Updates.Count} ({h.Updates.Count(u => u.Security)} security){(h.RebootRequired ? " · restart needed" : "")}" +
            (busy != null ? $"\nNow: {busy.Step}…" : h.LastError != null ? $"\nProblem: {h.LastError}" : "");
        DRules.Text = $"Policy: {policyPath}";
        DDesired.ItemsSource = h.Packages.Select(p => new DesiredLine(p.Name, p.Version != null ? $"{p.Version} ✓" : "not installed")).ToList();
        DHistory.ItemsSource = h.History.Take(15).Select(x => new HistoryLine(
            $"{(x.Success ? "✓" : "✗")} {x.Action} {x.Name}", $"{x.Timestamp.LocalDateTime:dd MMM HH:mm} · {x.Trigger} · {x.Message}")).ToList();
    }

    async void Approve_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.ApproveClientAsync(r.Id); });
    }

    async void Reject_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Reject clients", $"Reject {string.Join(", ", sel.Select(s => s.Name))}? Their agents will stop receiving software.", "Reject", danger: true)) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.RejectClientAsync(r.Id); });
    }

    async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Remove clients", $"Remove {string.Join(", ", sel.Select(s => s.Name))} from the server? If the agent is still installed it will register again and wait for approval.", "Remove", danger: true)) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.DeleteClientAsync(r.Id); });
    }

    static List<(string, string)> NodeOptions()
    {
        var nodes = ServerContext.Snapshot?.Policies ?? new List<PolicyNode>();
        var list = new List<(string, string)> { ("Unassigned", "") };
        list.AddRange(nodes.Select(n => (ServerStore.PolicyPathOf(nodes, n.Id) + (n.IsFolder ? "  (folder)" : ""), n.Id)).OrderBy(o => o.Item1));
        return list;
    }

    async void MoveToPolicy_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        var form = new FormDialog(Window.GetWindow(this), sel.Count == 1 ? $"Move {sel[0].Name}" : $"Move {sel.Count} computers",
                "Computers receive the software of the policy or folder they are in. You can also drag computers on the Policies page.", "Move")
            .Choice("node", "Policy or folder", NodeOptions(), sel[0].R.PolicyNodeId ?? "");
        if (!form.ShowForm()) return;
        var target = form.V<string>("node");
        var snap = ServerContext.Snapshot!;
        var placements = snap.Clients.ToDictionary(c => c.Id, c => c.Record.PolicyNodeId);
        foreach (var r in sel) placements[r.Id] = string.IsNullOrEmpty(target) ? null : target;
        await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(new PolicyTreeUpdate { Nodes = snap.Policies, Placements = placements }));
    }

    async void AddSoftware_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        var picker = new PackagePickerDialog(Window.GetWindow(this));
        if (picker.ShowDialog() != true) return;
        await ServerContext.RunAsync(async c =>
        {
            foreach (var r in sel)
            {
                var items = r.R.Items.Concat(picker.Selected).GroupBy(i => i.Key).Select(g => g.First()).ToList();
                await c.SetAssignmentsAsync(r.Id, new AssignmentUpdate { Items = items });
            }
        });
        Ui.Info("Software assigned", $"{picker.Selected.Count} item(s) assigned to the selected computer(s) only, in addition to their policy. Agents install them at their next check-in and keep them up to date.");
    }

    void Actions_Click(object sender, RoutedEventArgs e)
    {
        ActionsButton.ContextMenu.PlacementTarget = ActionsButton;
        ActionsButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        ActionsButton.ContextMenu.IsOpen = true;
    }

    async Task QueueAsync(AgentActionType type, SoftwareItem? item = null)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        await ServerContext.RunAsync(async c =>
        {
            foreach (var r in sel) await c.QueueActionAsync(r.Id, new AgentAction { Type = type, Item = item, Trigger = "Admin" });
        });
    }

    async void InstallNow_Click(object sender, RoutedEventArgs e)
    {
        if (RequireSelection().Count == 0) return;
        var picker = new PackagePickerDialog(Window.GetWindow(this));
        if (picker.ShowDialog() != true) return;
        foreach (var item in picker.Selected) await QueueAsync(AgentActionType.Install, item);
        Ui.Info("Queued", "One-off install queued. Use Add software… instead if it should stay assigned and be kept up to date.");
    }

    async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        var candidates = sel.SelectMany(s => s.R.Managed.Concat(s.View.Desired)).GroupBy(i => i.Key).Select(g => g.First()).ToList();
        if (candidates.Count == 0) { Ui.Info("Nothing to uninstall", "No managed software is recorded for the selected client(s)."); return; }
        var form = new FormDialog(Window.GetWindow(this), "Uninstall software", "The agent uninstalls the selected software. Remove it from lists/assignments too, or it will be reinstalled.", "Uninstall")
            .MultiCheck("items", "Software", candidates.Select(i => ($"{i.DisplayName} ({i.SourceLabel})", i.Key, false)));
        if (!form.ShowForm()) return;
        foreach (var key in form.L("items"))
            await QueueAsync(AgentActionType.Uninstall, candidates.First(c => c.Key == key));
    }

    async void UpdateAll_Click(object sender, RoutedEventArgs e) => await QueueAsync(AgentActionType.UpdateAll);
    async void Inventory_Click(object sender, RoutedEventArgs e) => await QueueAsync(AgentActionType.Inventory);

    async void Recheck_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        await TroubleshootUi.RecheckAsync(new(), sel.Select(r => r.Id).ToList());
    }

    void Troubleshoot_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        foreach (var r in sel.Where(r => !r.IsLinux).Take(5)) TroubleshootUi.Open(r.Id);
        if (sel.Count > 0 && sel.All(r => r.IsLinux)) Ui.Info("Troubleshoot", "Linux computers show their task stages and output in the Tasks bar (Details and output on the computer).");
    }

    async void RunMode_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection().Where(r => !r.IsLinux).Select(r => r.R).ToList();
        if (sel.Count == 0) { Ui.Info("Agent run mode", "Select one or more Windows computers (Linux computers are managed over SSH)."); return; }
        await TroubleshootUi.RunModeDialogAsync(sel);
    }

    void ComplianceDetails_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        foreach (var r in sel.Take(5)) EndpointComplianceView.Open(r.Id);
    }

    async void UpdateAgent_Click(object sender, RoutedEventArgs e) => await QueueAsync(AgentActionType.UpdateAgent);

    async void Replace_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count != 1) { if (sel.Count > 1) Ui.Info("Select one computer", "Select the single new computer that replaces an old one."); return; }
        var nu = sel[0];
        var others = ServerContext.Snapshot?.Clients.Where(c => c.Id != nu.Id).OrderBy(c => c.Hostname).ToList() ?? new();
        var form = new FormDialog(Window.GetWindow(this), $"{nu.Hostname} replaces an old computer",
                "Use this when hardware is replaced and the old computer's MAC address is no longer on the network. The new computer takes over the old one's identifier, policy, computer-specific software and history, is approved, and installs that software. The old record is removed.", "Replace")
            .Text("code", "Old computer's identifier", "", "e.g. SC-7F3K-92QD. Shown on the old computer's agent and in this list.")
            .Choice("pick", "…or choose it", new[] { ("(type the identifier above)", "") }.Concat(others.Select(o => ($"{o.Hostname} — {o.Record.Code} — {o.PolicyPath}", o.Id))), "")
            .Validate(f => f.S("code").Length == 0 && string.IsNullOrEmpty(f.V<string>("pick")) ? "Enter or choose the old computer." : null);
        if (!form.ShowForm()) return;
        var old = form.S("code").Length > 0 ? form.S("code") : form.V<string>("pick")!;
        if (!await ServerContext.RunAsync(c => c.ReplaceClientAsync(nu.Id, old)))
            Ui.Error("Not replaced", "No computer with that identifier was found.");
    }

    async void PreStage_Click(object sender, RoutedEventArgs e)
    {
        var form = new FormDialog(Window.GetWindow(this), "Pre-stage a computer",
                "Record a computer's hostname and/or MAC address before its agent is installed. When the agent registers it is matched to this record (MAC first, then hostname) and receives its policy's software once approved.", "Pre-stage")
            .Text("host", "Hostname", required: true)
            .Text("macs", "MAC address(es)", help: "Optional. Comma separated, any format (AA-BB-CC-DD-EE-FF, aa:bb:…).")
            .Text("notes", "Notes")
            .Choice("node", "Policy or folder", NodeOptions(), "");
        if (!form.ShowForm()) return;
        var node = form.V<string>("node");
        await ServerContext.RunAsync(c => c.PreStageAsync(new PreStageRequest
        {
            Hostname = form.S("host").ToUpperInvariant(),
            Macs = form.S("macs").Split(',', ';', ' ').Where(m => m.Trim().Length > 0).ToList(),
            Notes = form.S("notes"),
            PolicyNodeId = string.IsNullOrEmpty(node) ? null : node,
        }));
    }

    void Inventory_View_Click(object sender, RoutedEventArgs e)
    {
        var c = Selected().FirstOrDefault();
        if (c != null) ShowInventory(c);
    }

    public sealed class InventoryRow : ObservableObject
    {
        bool _managed;
        public InstalledPackage P { get; init; } = new();
        public string Name => P.Name;
        public string Id => P.Id;
        public string? Version => P.Version;
        public string? Available => P.Available;
        public string Source => P.Source == Core.Packages.PackageSource.Winget ? "winget" : "choco";
        public bool Managed { get => _managed; set => Set(ref _managed, value); }
        public bool WasManaged { get; init; }
        public string? Status { get; set; }
    }

    /// <summary>
    /// Inventory. Ticking "Managed" on an app asks the computer's agent to raise a request for it (it appears under
    /// Review). Approving it there adds the app to the computer's policy (or a new one) so it is kept up to date.
    /// </summary>
    void ShowInventory(ClientRow c)
    {
        var w = new Window
        {
            Title = $"Inventory — {c.Hostname}",
            Owner = Window.GetWindow(this),
            Width = 980, Height = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("WindowBrush"),
        };
        var rows = c.R.Inventory.OrderBy(p => p.Name).Select(p => new InventoryRow { P = p, Managed = p.Managed, WasManaged = p.Managed }).ToList();
        var grid = new DataGrid { Margin = new Thickness(16, 8, 16, 8), ItemsSource = rows, IsReadOnly = false };
        grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star), IsReadOnly = true });
        grid.Columns.Add(new DataGridTextColumn { Header = "Id", Binding = new Binding("Id"), Width = new DataGridLength(2, DataGridLengthUnitType.Star), IsReadOnly = true });
        grid.Columns.Add(new DataGridTextColumn { Header = "Version", Binding = new Binding("Version"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
        grid.Columns.Add(new DataGridTextColumn { Header = "Update", Binding = new Binding("Available"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
        grid.Columns.Add(new DataGridTextColumn { Header = "Source", Binding = new Binding("Source"), Width = new DataGridLength(70), IsReadOnly = true });
        var tick = new FrameworkElementFactory(typeof(CheckBox));
        tick.SetBinding(CheckBox.IsCheckedProperty, new Binding("Managed") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        tick.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        grid.Columns.Add(new DataGridTemplateColumn { Header = "Managed", CellTemplate = new DataTemplate { VisualTree = tick }, Width = new DataGridLength(80) });

        var info = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16, 12, 16, 0),
            Text = (c.R.InventoryAt == null ? "No inventory received yet. Use Actions → Collect inventory now. " : $"{c.R.Inventory.Count} packages · collected {Ui.Relative(c.R.InventoryAt)}. ")
                   + "Tick Managed on installed apps you want Software Centre to manage: the agent sends a request to Review, and once approved the app is added to this computer's policy and kept up to date.",
        };
        var send = new Button { Content = "Request management for ticked apps", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(16, 0, 16, 14), HorizontalAlignment = HorizontalAlignment.Right };
        send.Click += async (_, _) =>
        {
            var ticked = rows.Where(r => r.Managed && !r.WasManaged && !r.P.Id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase)).ToList();
            if (ticked.Count == 0) { Ui.Info("Nothing new ticked", "Tick Managed on apps that aren't managed yet."); return; }
            if (await ServerContext.RunAsync(async a =>
                {
                    foreach (var r in ticked)
                        await a.RequestManageAsync(c.Id, new SoftwareItem { Source = r.P.Source, Id = r.P.Id, Name = r.P.Name, Scope = Core.Packages.InstallScope.Machine });
                }))
            {
                Ui.Info("Requests sent", $"{c.Hostname}'s agent raises {ticked.Count} request(s) at its next check-in. Approve them under Review"
                        + (c.R.PolicyNodeId == null && !c.View.IsServer ? "; as this computer has no policy yet, you'll be asked to choose or create one." : "."));
                w.Close();
            }
        };
        var dock = new DockPanel();
        DockPanel.SetDock(info, Dock.Top);
        DockPanel.SetDock(send, Dock.Bottom);
        dock.Children.Add(info);
        dock.Children.Add(send);
        dock.Children.Add(grid);
        w.Content = dock;
        w.ShowDialog();
    }
}
