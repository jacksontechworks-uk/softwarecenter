using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Views;

public partial class PolicyPage : UserControl, IPage
{
    public string Title => "Agent settings";
    public string Subtitle => "How every agent behaves: self-service approval, check-in frequency, software updates and agent updates.";

    public PolicyPage()
    {
        InitializeComponent();
        UpdHour.ItemsSource = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToList();
    }

    public async Task OnShownAsync()
    {
        if (ServerContext.Snapshot == null) await ServerContext.RefreshAsync();
        var p = ServerContext.Snapshot?.Policy ?? new AgentPolicy();
        RequireJoinKey.IsChecked = p.RequireJoinKey;
        WaitForPolicies.IsChecked = p.WaitForPoliciesOnJoin;
        AllowSelfService.IsChecked = p.AllowSelfService;
        RequireApproval.IsChecked = p.SelfServiceMode == SelfServiceMode.RequireApproval;
        InstallThenReview.IsChecked = p.SelfServiceMode == SelfServiceMode.InstallThenReview;
        CheckIn.Text = p.CheckInSeconds.ToString();
        UpdateHours.Text = p.UpdateCheckHours.ToString();
        InventoryHours.Text = p.InventoryHours.ToString();
        AutoUpdate.IsChecked = p.AutoUpdateManaged;
        InstallWinget.IsChecked = p.InstallWingetIfMissing;
        InstallChoco.IsChecked = p.InstallChocolateyIfMissing;
        ChocoSource.Text = p.ChocolateySource ?? "";
        UpdAuto.IsChecked = p.AgentUpdateMode == AgentUpdateMode.Automatic;
        UpdScheduled.IsChecked = p.AgentUpdateMode == AgentUpdateMode.Scheduled;
        UpdManual.IsChecked = p.AgentUpdateMode == AgentUpdateMode.Manual;
        UpdHour.SelectedIndex = Math.Clamp(p.AgentUpdateHour, 0, 23);
        var clients = ServerContext.Snapshot?.Clients.Where(c => c.Record.Status == ClientStatus.Approved).ToList() ?? new();
        var current = clients.Count(c => c.Record.AgentVersion == Core.Util.SystemInfo.AppVersion);
        AgentVersionText.Text = $"Agents update themselves to this server's version ({Core.Util.SystemInfo.AppVersion}). {current} of {clients.Count} approved agent(s) are on it. Update the server itself from the banner when a new release is available.";
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CheckIn.Text, out var ci) || ci < 15 || ci > 3600) { Ui.Info("Check the values", "Check-in interval must be between 15 and 3600 seconds."); return; }
        if (!int.TryParse(UpdateHours.Text, out var uh) || uh < 1) { Ui.Info("Check the values", "Update interval must be at least 1 hour."); return; }
        if (!int.TryParse(InventoryHours.Text, out var ih) || ih < 1) { Ui.Info("Check the values", "Inventory interval must be at least 1 hour."); return; }

        var current = ServerContext.Snapshot?.Policy ?? new AgentPolicy();
        var policy = new AgentPolicy
        {
            RequireJoinKey = RequireJoinKey.IsChecked == true,
            WaitForPoliciesOnJoin = WaitForPolicies.IsChecked == true,
            AllowSelfService = AllowSelfService.IsChecked == true,
            UseServerRepository = current.UseServerRepository,
            RepositoryInternetFallback = current.RepositoryInternetFallback,
            SelfServiceMode = InstallThenReview.IsChecked == true ? SelfServiceMode.InstallThenReview : SelfServiceMode.RequireApproval,
            CheckInSeconds = ci,
            UpdateCheckHours = uh,
            InventoryHours = ih,
            AutoUpdateManaged = AutoUpdate.IsChecked == true,
            InstallWingetIfMissing = InstallWinget.IsChecked == true,
            InstallChocolateyIfMissing = InstallChoco.IsChecked == true,
            ChocolateySource = string.IsNullOrWhiteSpace(ChocoSource.Text) ? null : ChocoSource.Text.Trim(),
            AgentUpdateMode = UpdManual.IsChecked == true ? AgentUpdateMode.Manual : UpdScheduled.IsChecked == true ? AgentUpdateMode.Scheduled : AgentUpdateMode.Automatic,
            AgentUpdateHour = Math.Max(0, UpdHour.SelectedIndex),
        };
        if (await ServerContext.RunAsync(c => c.SetPolicyAsync(policy)))
            Ui.Info("Agent settings saved", "Agents pick up the new settings at their next check-in.");
    }
}
