using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// The only review surface: software that users requested from the tray / client Software Centre.
/// Approving assigns it to the requesting computer (and optionally other computers or a software list),
/// after which the agents deploy it and keep it updated.
/// </summary>
public partial class ReviewPage : UserControl, IPage
{
    public string Title => "Review";
    public string Subtitle => "Software requested by users on managed clients. Approved software deploys automatically to the systems you choose.";

    public sealed class ReviewRow
    {
        public ReviewItem R { get; init; } = new();
        public DateTimeOffset RequestedAt => R.RequestedAt;
        public string Hostname => R.Hostname;
        public string? RequestedBy => R.RequestedBy;
        public SoftwareItem Item => R.Item;
        public string Action => R.Action.ToString();
        public bool InstalledBeforeReview => R.InstalledBeforeReview;
        public ReviewStatus Status => R.Status;
        public string DecisionSummary => R.DecidedBy == null ? "" : $"{R.DecidedBy}{(string.IsNullOrWhiteSpace(R.DecisionNote) ? "" : " — " + R.DecisionNote)}{(R.DeployedTo.Count > 0 ? " → " + string.Join(", ", R.DeployedTo) : "")}";
    }

    public ReviewPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
    }

    public async Task OnShownAsync()
    {
        Render();
        await ServerContext.RefreshAsync();
    }

    void View_Changed(object sender, RoutedEventArgs e) => Render();

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null || Table == null) return;
        var pending = ShowPending.IsChecked == true;
        Table.ItemsSource = s.Reviews.Where(r => (r.Status == ReviewStatus.Pending) == pending).Select(r => new ReviewRow { R = r }).ToList();
        PolicyText.Text = s.Policy.SelfServiceMode == SelfServiceMode.RequireApproval
            ? "Current policy: requests wait here and are installed only after you approve them."
            : "Current policy: requested software installs immediately on the requesting PC and appears here for review afterwards. Rejecting can uninstall it.";
    }

    List<ReviewItem> Selected()
    {
        var list = Table.SelectedItems.OfType<ReviewRow>().Select(r => r.R).Where(r => r.Status == ReviewStatus.Pending).ToList();
        if (list.Count == 0) Ui.Info("Nothing selected", "Select one or more pending requests.");
        return list;
    }

    async void Approve_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        var s = ServerContext.Snapshot!;
        var requesting = sel.Select(r => r.ClientId).ToHashSet();
        var requesters = s.Clients.Where(c => requesting.Contains(c.Id)).ToList();
        var unassigned = requesters.Where(c => c.Record.PolicyNodeId == null && !c.IsServer).ToList();
        var others = s.Clients.Where(c => c.Record.Status == ClientStatus.Approved && !requesting.Contains(c.Id) && !c.IsServer).ToList();
        // Software lives in policies only (folders just organise), so approvals add to a policy.
        var nodes = s.Policies.Where(l => l.IsPolicy).Select(l => (ServerStore.PolicyPathOf(s.Policies, l.Id), l.Id)).OrderBy(x => x.Item1).ToList();
        string? PolicyFor(string? nodeId)
        {
            var n = s.Policies.FirstOrDefault(p => p.Id == nodeId);
            if (n == null) return null;
            if (n.IsPolicy) return n.Id;
            return n.ParentId == null ? n.InheritFromPolicyId : PolicyTree.NearestPolicyAbove(s.Policies, n);
        }
        const string NewPolicy = "__new";

        var form = new FormDialog(Window.GetWindow(this), "Approve software",
                $"Approve {string.Join(", ", sel.Select(r => r.Item.DisplayName).Distinct())} for {string.Join(", ", sel.Select(r => r.Hostname).Distinct())}.", "Approve and deploy");

        if (unassigned.Count > 0)
        {
            // To complete approval the computer must be in a policy: pick one or create it here, and the app is added to it.
            form.Note($"{string.Join(", ", unassigned.Select(c => c.Hostname))} {(unassigned.Count == 1 ? "is" : "are")} not in a policy yet. To complete the approval, choose a policy (or create one). The computer is placed in it and the software is added to it, so it is installed and kept up to date.")
                .Choice("assign", "Policy for this computer", new[] { ("Create a new policy…", NewPolicy) }.Concat(nodes), nodes.Count == 0 ? NewPolicy : nodes[0].Id)
                .Text("newName", "New policy name (if creating one)", "", "e.g. Office, Classroom 4")
                .Validate(f => f.V<string>("assign") == NewPolicy && f.S("newName").Length == 0 ? "Enter a name for the new policy." : null);
        }
        else
        {
            var current = requesters.Select(c => PolicyFor(c.Record.PolicyNodeId)).Distinct().ToList();
            var defaultNode = current.Count == 1 && current[0] != null ? current[0]! : "";
            form.Note("The software is added to a policy (so every computer that receives that policy gets it) or to the requesting computer only.")
                .Choice("list", "Add to", new[] { ("This computer only", "") }.Concat(nodes), defaultNode);
        }
        form.MultiCheck("clients", "Also deploy to (individually)", others.Select(c => ($"{c.Hostname}{(c.Online ? "" : "  (offline)")}", c.Id, false)), maxHeight: 140)
            .Text("note", "Note (optional)");
        if (!form.ShowForm()) return;

        var extra = form.L("clients");
        var assign = unassigned.Count > 0 ? form.V<string>("assign") : null;
        var newName = form.S("newName");
        var listId = unassigned.Count > 0 ? (assign == NewPolicy ? null : assign) : form.V<string>("list");

        await ServerContext.RunAsync(async c =>
        {
            foreach (var r in sel)
            {
                var req = new ApproveReviewRequest { ClientIds = extra, Note = form.S("note"), AddToPolicyNodeId = string.IsNullOrEmpty(listId) ? null : listId };
                if (unassigned.Any(u => u.Id == r.ClientId) || assign != null)
                {
                    if (assign == NewPolicy && listId == null) req.CreatePolicyName = newName;
                    else req.AssignClientToNodeId = listId;
                }
                await c.ApproveReviewAsync(r.Id, req);
                if (req.CreatePolicyName != null)
                {
                    // Created once; use it for the remaining requests.
                    var snap = await c.SnapshotAsync();
                    listId = snap.Policies.LastOrDefault(p => p.ParentId == null && p.IsPolicy && p.Name == newName)?.Id;
                }
            }
        });
    }

    async void Reject_Click(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        var form = new FormDialog(Window.GetWindow(this), "Reject request", $"Reject {sel.Count} request(s)?", "Reject")
            .Text("note", "Reason (optional)");
        if (sel.Any(r => r.InstalledBeforeReview))
            form.Check("uninstall", "Uninstall it from the computer(s) where it was already installed", true);
        if (!form.ShowForm()) return;
        await ServerContext.RunAsync(async c =>
        {
            foreach (var r in sel) await c.RejectReviewAsync(r.Id, new RejectRequest { Note = form.S("note") }, form.B("uninstall"));
        });
    }

    void Policy_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.Navigate("policy");
}
