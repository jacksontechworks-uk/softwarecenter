using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Views;

public partial class RequestsPage : UserControl, IPage
{
    public string Title => "My requests";
    public string Subtitle => "Software you have asked for on this computer, and what your organisation has assigned.";

    public RequestsPage()
    {
        InitializeComponent();
        ClientContext.Changed += () => Dispatcher.BeginInvoke(Render);
    }

    public async Task OnShownAsync()
    {
        await ClientContext.RefreshAsync();
        Render();
    }

    void Render()
    {
        var s = ClientContext.Status;
        if (s == null)
        {
            AgentState.Text = "Not running";
            AgentState.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            ServerText.Text = LastCheckIn.Text = ModeText.Text = "—";
            return;
        }
        AgentState.Text = s.Status switch
        {
            ClientStatus.Approved => s.ServerReachable ? "Connected" : "Server unreachable",
            ClientStatus.Pending => "Awaiting approval",
            ClientStatus.Rejected => "Rejected",
            _ => "Starting",
        };
        AgentState.SetResourceReference(TextBlock.ForegroundProperty, s.Status == ClientStatus.Approved && s.ServerReachable ? "SuccessBrush" : "WarningBrush");
        ServerText.Text = $"{s.ServerUrl ?? "—"}\n{s.AgentCode} · {s.PolicyPath ?? "Unassigned"}";
        LastCheckIn.Text = Ui.Relative(s.LastCheckIn);
        ModeText.Text = s.SelfServiceMode == SelfServiceMode.RequireApproval ? "Approval before install" : "Install now, review after";
        Table.ItemsSource = s.Requests;
        Assigned.ItemsSource = s.Desired;
    }

    async void CheckIn_Click(object sender, RoutedEventArgs e)
    {
        await AgentPipe.SendAsync(new PipeRequest { Type = "checkin" });
        await Task.Delay(2500);
        await ClientContext.RefreshAsync();
    }
}
