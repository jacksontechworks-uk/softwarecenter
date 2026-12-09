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
        Title = Branding.Product;
        ProductText.Text = Branding.Product;
        LogoImage.Source = Ui.Logo();
        try { Icon = Ui.AppIcon(); } catch { }
        Action brandingChanged = () => { LogoImage.Source = Ui.Logo(); };
        Ui.BrandingChanged += brandingChanged;
        Closed += (_, _) => Ui.BrandingChanged -= brandingChanged;
        SupportText.Text = "Software on this computer is installed and kept up to date by your IT administrator.";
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
        RunModeText.Text = $"{Views.TroubleshootUi.RunModeText(s.RunMode)}{(s.RunModeSource switch { "server" => s.RunModeLocked ? " (set by your administrator, locked)" : " (set by your administrator)", "workstation" => " (set on this computer)", _ => "" })}";
        RunModeButton.IsEnabled = !s.RunModeLocked;
        var problem = s.Health.FirstOrDefault(h => !h.Fixed);

        _last = s;
        if (s.IdentityMismatch) State("danger", "Server identity could not be verified, so this computer is not connecting. If the server was moved or re-installed, an administrator can enter its new details under Server details → Change server.");
        else if (s.Status == null && s.LastError != null) State("danger", s.LastError);
        else if (s.Status == ClientStatus.Rejected) State("danger", "This computer was removed from management by the administrator.");
        else if (!s.ServerReachable) State("danger", $"Cannot reach {ServerText.Text} right now. Last contact {Ui.Relative(s.LastCheckIn)}.");
        else if (s.Status == ClientStatus.Pending) State("warning", "Joined. Waiting for the administrator to approve this computer.");
        else if (s.AwaitingPolicyCode != null) State("warning", $"Connected. Waiting for policy {s.AwaitingPolicyCode} to be imported on the server; nothing changes on this computer until then.");
        else if (s.Busy) State("warning", $"Installing software: {s.CurrentActivity}");
        else if (problem != null) State("warning", $"{problem.Title}. {problem.Detail}");
        else State("success", "Connected. Software is up to date with your organisation's policy.");

        RequestButton.Visibility = s.Status == ClientStatus.Approved && s.AllowSelfService ? Visibility.Visible : Visibility.Collapsed;

        var managed = ManagedPackageStore.Machine.Load().Select(m => m.Key).ToHashSet();
        SoftwareList.ItemsSource = s.Desired.OrderBy(d => d.DisplayName)
            .Select(d => new Line(d.DisplayName, managed.Contains(d.Key) ? "Installed ✓" : "Pending")).ToList();
    }

    AgentStatus? _last;

    async void ServerDetails_Click(object sender, RoutedEventArgs e)
    {
        var s = _last;
        var (regUrl, regThumb, _) = AgentConfig.ReadRegistry();
        var url = s?.ServerUrl ?? regUrl;
        var thumb = s?.Thumbprint ?? regThumb;
        var lines = new List<string>
        {
            $"Server: {s?.ServerName ?? (url != null ? new Uri(url).Host : "(not set)")}",
            $"Address: {url ?? "(not set)"}",
            $"Certificate fingerprint: {(string.IsNullOrWhiteSpace(thumb) ? "(not set)" : Core.Server.ServerCertificate.Format(thumb))}",
            $"Status: {(s == null ? "agent service not running" : s.IdentityMismatch ? "identity NOT verified, disconnected" : s.ServerReachable ? "connected, identity verified" : "not reachable")}",
            $"Last check-in: {(s?.LastCheckIn == null ? "never" : Ui.Relative(s.LastCheckIn))}",
            $"This computer: {s?.AgentCode ?? "—"} · policy {s?.PolicyPath ?? "none"}{(s?.PolicyCode != null ? $" ({s.PolicyCode})" : "")}",
        };
        if (s?.KnownEndpoints is { Count: > 0 } eps) lines.Add($"Other addresses of this server: {string.Join(", ", eps.Where(x => !string.Equals(x, url, StringComparison.OrdinalIgnoreCase)))}");
        var form = new Dialogs.FormDialog(this, "Server details",
                "The agent only talks to a server that presents this exact certificate. If the server moves to another port or interface, the agent follows automatically after checking it is the same server.",
                "Change server…").Note(string.Join("\n", lines));
        if (!form.ShowForm()) return;
        if (await Views.RoleSetup.ChangeServerAsync(this)) await RefreshAsync();
    }

    /// <summary>
    /// Changes how the agent runs package managers on this computer. Needs an administrator: if this window isn't
    /// elevated, a UAC prompt starts a small elevated helper that asks the agent. A server lock overrides it.
    /// </summary>
    async void RunMode_Click(object sender, RoutedEventArgs e)
    {
        var s = _last;
        if (s == null) return;
        var form = new Dialogs.FormDialog(this, "Agent run mode", "How the Software Centre agent runs winget on this computer. Your administrator can also set this from the server; the newer choice applies unless they've locked it.", "Change")
            .Choice("mode", "Run mode", new[]
            {
                ("System — as the agent service (works with nobody signed in)", Core.Protocol.AgentRunMode.System),
                ("Hybrid — as SYSTEM first, then in the signed-in user's session", Core.Protocol.AgentRunMode.Hybrid),
                ("User session — always as the signed-in user (needs someone signed in)", Core.Protocol.AgentRunMode.UserSession),
            }, s.RunMode, Views.TroubleshootUi.RunModeHelp);
        if (!form.ShowForm()) return;
        var mode = form.V<Core.Protocol.AgentRunMode>("mode");
        string? error = null;
        if (SystemInfo.IsElevated)
        {
            var resp = await AgentPipe.SendAsync(new PipeRequest { Type = "runmode", RunMode = mode });
            error = resp == null ? "The agent service didn't answer." : resp.Ok ? null : resp.Error;
        }
        else
        {
            var p = SystemInfo.StartElevated($"--set-run-mode {mode}");
            if (p == null) return;     // UAC prompt cancelled
            await p.WaitForExitAsync();
            error = p.ExitCode switch
            {
                0 => null,
                1 => "The agent refused the change (the run mode may be locked by your administrator).",
                _ => "The agent service didn't answer.",
            };
        }
        if (error != null) Ui.Info("Agent run mode", error);
        await Task.Delay(800);
        await RefreshAsync();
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
