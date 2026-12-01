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
        var others = s.Clients.Where(c => c.Record.Status == ClientStatus.Approved && !requesting.Contains(c.Id)).ToList();

        var form = new FormDialog(Window.GetWindow(this), "Approve software",
                $"Approve {string.Join(", ", sel.Select(r => r.Item.DisplayName).Distinct())} for {string.Join(", ", sel.Select(r => r.Hostname).Distinct())}.", "Approve and deploy")
            .Note("The requesting computer(s) always receive the software. You can also deploy it to other computers now, or add it to a policy or folder so every computer in it gets it.")
            .MultiCheck("clients", "Also deploy to", others.Select(c => ($"{c.Hostname}{(c.Online ? "" : "  (offline)")}", c.Id, false)))
            .Choice("list", "Add to policy / folder", new[] { ("Don't add to a policy", "") }.Concat(s.Policies.Select(l => (ServerStore.PolicyPathOf(s.Policies, l.Id), l.Id)).OrderBy(x => x.Item1)), "")
            .Text("note", "Note (optional)");
        if (!form.ShowForm()) return;

        var extra = form.L("clients");
        var listId = form.V<string>("list");
        await ServerContext.RunAsync(async c =>
        {
            foreach (var r in sel)
                await c.ApproveReviewAsync(r.Id, new ApproveReviewRequest { ClientIds = extra, AddToPolicyNodeId = string.IsNullOrEmpty(listId) ? null : listId, Note = form.S("note") });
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
