using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public sealed class ClientRow
{
    public ClientRow(ClientView v) => View = v;
    public ClientView View { get; }
    public ClientRecord R => View.Record;
    public string Id => R.Id;
    public string Hostname => R.Hostname;
    public string Code => R.Code;
    public string PolicyPath => View.PolicyPath;
    public string Disk => R.DiskTotalGb > 0 ? $"{R.DiskFreeGb:0} GB" : "—";
    public string StatusText => View.StatusText;
    public string Tone => R.Status switch
    {
        ClientStatus.Pending => "warning",
        ClientStatus.PreStaged => "neutral",
        ClientStatus.Rejected => "danger",
        _ => View.Online ? "success" : "danger",
    };
    public string Ip => R.IpAddresses.FirstOrDefault() ?? "";
    public string Mac => R.Macs.FirstOrDefault() ?? "";
    public string User => R.LoggedOnUser ?? "";
    public string LastSeen => Ui.Relative(R.LastSeen);
    public string SoftwareText => View.Desired.Count == 0 ? "—" : View.OutstandingCount == 0 ? $"{View.Desired.Count} ✓" : $"{View.Desired.Count - View.OutstandingCount}/{View.Desired.Count}";
}

public partial class ClientsPage : UserControl, IPage
{
    readonly ObservableCollection<ClientRow> _rows = new();
    readonly ICollectionView _view;

    public string Title => "Computers";
    public string Subtitle => "Every agent has its own identifier. Approve new agents, see who is online, and place computers into policies.";

    public ClientsPage()
    {
        InitializeComponent();
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => o is ClientRow r && Matches(r);
        Table.ItemsSource = _view;
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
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
            1 => r.R.Status == ClientStatus.Pending,
            2 => r.R.Status == ClientStatus.Approved && !r.View.Online,
            3 => r.R.Status == ClientStatus.Approved && r.View.Online,
            4 => r.R.Status == ClientStatus.PreStaged,
            _ => true,
        };
        if (!ok) return false;
        var f = Filter?.Text.Trim() ?? "";
        return f.Length == 0 || r.Hostname.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Ip.Contains(f) ||
               r.R.Macs.Any(m => m.Contains(f, StringComparison.OrdinalIgnoreCase)) || r.User.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        var selected = Selected().Select(r => r.Id).ToHashSet();
        _rows.Clear();
        foreach (var c in s.Clients) _rows.Add(new ClientRow(c));
        foreach (var r in _rows.Where(r => selected.Contains(r.Id))) Table.SelectedItems.Add(r);
        RenderDetails();
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();
    void Filter_Changed(object sender, SelectionChangedEventArgs e) => _view?.Refresh();
    void Table_SelectionChanged(object sender, SelectionChangedEventArgs e) => RenderDetails();

    List<ClientRow> Selected() => Table.SelectedItems.OfType<ClientRow>().ToList();

    List<ClientRow> RequireSelection()
    {
        var s = Selected();
        if (s.Count == 0) Ui.Info("No client selected", "Select one or more clients first.");
        return s;
    }

    sealed record DesiredLine(string Name, string State);
    sealed record HistoryLine(string Title, string Detail);

    void RenderDetails()
    {
        var sel = Selected();
        if (sel.Count != 1)
        {
            Details.Visibility = Visibility.Collapsed;
            NoSelection.Visibility = Visibility.Visible;
            NoSelection.Text = sel.Count == 0 ? "Select a client to see details" : $"{sel.Count} clients selected";
            return;
        }
        var c = sel[0];
        var r = c.R;
        Details.Visibility = Visibility.Visible;
        NoSelection.Visibility = Visibility.Collapsed;
        DHost.Text = r.Hostname;
        DSummary.Text =
            $"Identifier {r.Code} · {c.StatusText}{(r.Busy ? " · installing" : "")}\n" +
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
        if (!Ui.Confirm("Reject clients", $"Reject {string.Join(", ", sel.Select(s => s.Hostname))}? Their agents will stop receiving software.", "Reject", danger: true)) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.RejectClientAsync(r.Id); });
    }

    async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        if (!Ui.Confirm("Remove clients", $"Remove {string.Join(", ", sel.Select(s => s.Hostname))} from the server? If the agent is still installed it will register again and wait for approval.", "Remove", danger: true)) return;
        await ServerContext.RunAsync(async c => { foreach (var r in sel) await c.DeleteClientAsync(r.Id); });
    }

    static List<(string, string)> NodeOptions()
    {
        var nodes = ServerContext.Snapshot?.Policies ?? new List<PolicyNode>();
        var list = new List<(string, string)> { ("Unassigned", "") };
        list.AddRange(nodes.Select(n => (ServerStore.PolicyPathOf(nodes, n.Id), n.Id)).OrderBy(o => o.Item1));
        return list;
    }

    async void MoveToPolicy_Click(object sender, RoutedEventArgs e)
    {
        var sel = RequireSelection();
        if (sel.Count == 0) return;
        var form = new FormDialog(Window.GetWindow(this), sel.Count == 1 ? $"Move {sel[0].Hostname}" : $"Move {sel.Count} computers",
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
        if (c == null) return;
        var w = new Window
        {
            Title = $"Inventory — {c.Hostname}",
            Owner = Window.GetWindow(this),
            Width = 900, Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (System.Windows.Media.Brush)FindResource("WindowBrush"),
        };
        var grid = new DataGrid { Margin = new Thickness(16), ItemsSource = c.R.Inventory };
        grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding("Name"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Id", Binding = new Binding("Id"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Version", Binding = new Binding("Version"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Update", Binding = new Binding("Available"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Source", Binding = new Binding("Source"), Width = new DataGridLength(90) });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Managed", Binding = new Binding("Managed"), Width = new DataGridLength(80) });
        var dock = new DockPanel();
        var info = new TextBlock { Text = c.R.InventoryAt == null ? "No inventory received yet. Use Actions → Collect inventory now." : $"{c.R.Inventory.Count} packages · collected {Ui.Relative(c.R.InventoryAt)}", Margin = new Thickness(16, 12, 16, 0) };
        DockPanel.SetDock(info, Dock.Top);
        dock.Children.Add(info);
        dock.Children.Add(grid);
        w.Content = dock;
        w.ShowDialog();
    }
}
