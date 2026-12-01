using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Util;

namespace SoftwareCentre;

/// <summary>
/// What users see on an agent-only workstation (tray icon click or running the app):
/// "This workstation is managed by SERVER", its identifier, policy, status and assigned software.
/// </summary>
public partial class ManagedWindow : Window
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(10) };

    sealed record Line(string Name, string State);

    public ManagedWindow()
    {
        InitializeComponent();
        var b = Branding.Current;
        Title = b.ProductName;
        ProductText.Text = string.IsNullOrWhiteSpace(b.CompanyName) ? b.ProductName : $"{b.ProductName} · {b.CompanyName}";
        LogoImage.Source = Ui.Logo();
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/SoftwareCentre;component/Assets/app.ico")); } catch { }
        var support = string.Join("  ·  ", new[] { b.SupportEmail, b.SupportUrl }.Where(x => !string.IsNullOrWhiteSpace(x)));
        SupportText.Text = support.Length > 0 ? $"Need help? {support}" : "Software on this computer is installed and kept up to date by your IT administrator.";
        HostText.Text = SystemInfo.Hostname;
        NetText.Text = $"{SystemInfo.PrimaryIPv4}   {SystemInfo.MacAddresses().FirstOrDefault()}";
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    void State(string tone, string text)
    {
        var (soft, strong) = tone switch
        {
            "success" => ("SuccessSoftBrush", "SuccessBrush"),
            "warning" => ("WarningSoftBrush", "WarningBrush"),
            _ => ("DangerSoftBrush", "DangerBrush"),
        };
        StateBanner.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, soft);
        StateDot.SetResourceReference(Shape.FillProperty, strong);
        StateText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, strong);
        StateText.Text = text;
    }

    async Task RefreshAsync()
    {
        var s = (await AgentPipe.StatusAsync())?.Status;
        if (s == null)
        {
            ServerText.Text = AgentConfig.ReadRegistry().url is { } u ? new Uri(u).Host : "your organisation";
            State("danger", "The Software Centre agent service is not running on this computer.");
            RequestButton.Visibility = Visibility.Collapsed;
            AgentText.Text = ServiceControl.Query(AppPaths.AgentServiceName).ToString();
            return;
        }

        ServerText.Text = s.ServerName ?? (s.ServerUrl != null ? new Uri(s.ServerUrl).Host : "your organisation");
        CodeText.Text = s.AgentCode ?? "—";
        PolicyText.Text = s.PolicyPath ?? "Not yet placed in a policy";
        CheckInText.Text = s.LastCheckIn == null ? "never" : $"{Ui.Relative(s.LastCheckIn)} ({s.LastCheckIn.Value.LocalDateTime:HH:mm})";
        AgentText.Text = $"Version {s.AgentVersion} · running";

        if (s.Status == null && s.LastError != null) State("danger", s.LastError);
        else if (s.Status == ClientStatus.Rejected) State("danger", "This computer was removed from management by the administrator.");
        else if (!s.ServerReachable) State("danger", $"Cannot reach {ServerText.Text} right now. Last contact {Ui.Relative(s.LastCheckIn)}.");
        else if (s.Status == ClientStatus.Pending) State("warning", "Joined. Waiting for the administrator to approve this computer.");
        else if (s.Busy) State("warning", $"Installing software: {s.CurrentActivity}");
        else State("success", "Connected. Software is up to date with your organisation's policy.");

        RequestButton.Visibility = s.Status == ClientStatus.Approved && s.AllowSelfService ? Visibility.Visible : Visibility.Collapsed;

        var managed = ManagedPackageStore.Machine.Load().Select(m => m.Key).ToHashSet();
        SoftwareList.ItemsSource = s.Desired.OrderBy(d => d.DisplayName)
            .Select(d => new Line(d.DisplayName, managed.Contains(d.Key) ? "Installed ✓" : "Pending")).ToList();
    }

    async void CheckIn_Click(object sender, RoutedEventArgs e)
    {
        await AgentPipe.SendAsync(new PipeRequest { Type = "checkin" });
        await Task.Delay(2500);
        await RefreshAsync();
    }

    /// <summary>Opens the self-service window (search and request software; requests go to the server's Review page).</summary>
    void Request_Click(object sender, RoutedEventArgs e)
    {
        var main = new MainWindow(AppMode.Client);
        Application.Current.MainWindow = main;
        main.Show();
        Close();
    }
}
