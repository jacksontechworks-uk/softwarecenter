using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Views;

public partial class PolicyPage : UserControl, IPage
{
    public string Title => "Agent policy";
    public string Subtitle => "How managed clients behave: self-service approval, check-in frequency and automatic updates.";

    public PolicyPage() => InitializeComponent();

    public async Task OnShownAsync()
    {
        if (ServerContext.Snapshot == null) await ServerContext.RefreshAsync();
        var p = ServerContext.Snapshot?.Policy ?? new AgentPolicy();
        RequireApproval.IsChecked = p.SelfServiceMode == SelfServiceMode.RequireApproval;
        InstallThenReview.IsChecked = p.SelfServiceMode == SelfServiceMode.InstallThenReview;
        CheckIn.Text = p.CheckInSeconds.ToString();
        UpdateHours.Text = p.UpdateCheckHours.ToString();
        InventoryHours.Text = p.InventoryHours.ToString();
        AutoUpdate.IsChecked = p.AutoUpdateManaged;
        InstallWinget.IsChecked = p.InstallWingetIfMissing;
        InstallChoco.IsChecked = p.InstallChocolateyIfMissing;
        ChocoSource.Text = p.ChocolateySource ?? "";
    }

    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(CheckIn.Text, out var ci) || ci < 15 || ci > 3600) { Ui.Info("Check the values", "Check-in interval must be between 15 and 3600 seconds."); return; }
        if (!int.TryParse(UpdateHours.Text, out var uh) || uh < 1) { Ui.Info("Check the values", "Update interval must be at least 1 hour."); return; }
        if (!int.TryParse(InventoryHours.Text, out var ih) || ih < 1) { Ui.Info("Check the values", "Inventory interval must be at least 1 hour."); return; }

        var policy = new AgentPolicy
        {
            SelfServiceMode = InstallThenReview.IsChecked == true ? SelfServiceMode.InstallThenReview : SelfServiceMode.RequireApproval,
            CheckInSeconds = ci,
            UpdateCheckHours = uh,
            InventoryHours = ih,
            AutoUpdateManaged = AutoUpdate.IsChecked == true,
            InstallWingetIfMissing = InstallWinget.IsChecked == true,
            InstallChocolateyIfMissing = InstallChoco.IsChecked == true,
            ChocolateySource = string.IsNullOrWhiteSpace(ChocoSource.Text) ? null : ChocoSource.Text.Trim(),
        };
        if (await ServerContext.RunAsync(c => c.SetPolicyAsync(policy)))
            Ui.Info("Policy saved", "Agents pick up the new policy at their next check-in.");
    }
}
