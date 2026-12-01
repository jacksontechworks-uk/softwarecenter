using System.Diagnostics;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Dialogs;
using SoftwareCentre.Hosting;

namespace SoftwareCentre.Views;

public partial class SettingsPage : UserControl, IPage
{
    readonly AppMode _mode = MainWindow.Current?.Mode ?? AppMode.Standalone;

    public string Title => "Settings";
    public string Subtitle => "Role, package sources, preferences and branding.";

    public SettingsPage()
    {
        InitializeComponent();
        LoadPreferences();
        LoadBranding();
        RenderRole();
        AboutText.Text =
            $"{Branding.Current.ProductName} {SystemInfo.AppVersion}\n" +
            $"Running from {AppPaths.ExePath}\n" +
            $"User data: {AppPaths.UserData}\nMachine data: {AppPaths.MachineData}\n" +
            $"Signed in as {SystemInfo.CurrentUser}{(SystemInfo.IsElevated ? " (administrator)" : "")} on {SystemInfo.Hostname}{(SystemInfo.IsDomainJoined ? " · domain " + SystemInfo.Domain : "")}";
    }

    public async Task OnShownAsync()
    {
        RenderRole();
        var s = await DependencyBootstrapper.CheckAsync();
        WingetStatus.Text = s.WingetAvailable ? $"Installed ({s.WingetVersion})" : "Not installed";
        WingetStatus.Foreground = (Brush)FindResource(s.WingetAvailable ? "SuccessBrush" : "DangerBrush");
        ChocoStatus.Text = s.ChocolateyAvailable ? $"Installed ({s.ChocolateyVersion})" : "Not installed";
        ChocoStatus.Foreground = (Brush)FindResource(s.ChocolateyAvailable ? "SuccessBrush" : "WarningBrush");
        ChocoButton.IsEnabled = !s.ChocolateyAvailable;
    }

    // ------------------------------------------------------------------ role

    void RenderRole()
    {
        var serverInstalled = ServerRoleInstaller.IsInstalled;
        var agentInstalled = AgentInstaller.IsInstalled;

        EnableServerButton.Visibility = !serverInstalled && !agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Visibility = !serverInstalled ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Content = agentInstalled ? "Connect to a different server…" : "Connect this PC to a server…";
        DisableServerButton.Visibility = serverInstalled ? Visibility.Visible : Visibility.Collapsed;
        RemoveAgentButton.Visibility = agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        RestartServiceButton.Visibility = serverInstalled || agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        ServerDetails.Visibility = serverInstalled ? Visibility.Visible : Visibility.Collapsed;
        AgentDetails.Visibility = agentInstalled ? Visibility.Visible : Visibility.Collapsed;

        if (serverInstalled)
        {
            RoleBadgeText.Text = "MANAGEMENT SERVER";
            RoleBadge.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
            RoleText.Text = "This PC runs the Software Centre server as a Windows service. Agents check in here, receive their software lists and send self-service requests for review.";
            var port = ServerHost.LoadConfig().Port;
            var url = $"https://{Environment.MachineName}:{port}";
            string thumb = "";
            try { thumb = File.ReadAllText(ServerCertificate.ThumbprintPath).Trim(); } catch { }
            ServerUrl.Text = url;
            ServerThumb.Text = thumb.Length > 0 ? ServerCertificate.Format(thumb) : "(start the server service to generate)";
            MsiCommand.Text = $"msiexec /i SoftwareCentre-Agent.msi SERVERURL={url} THUMBPRINT={thumb} /qn";
            ExeCommand.Text = $"SoftwareCentre.exe --install-agent --server {url} --thumbprint {thumb}";
        }
        else if (agentInstalled)
        {
            RoleBadgeText.Text = "MANAGED CLIENT";
            RoleBadge.SetResourceReference(Border.BackgroundProperty, "SuccessSoftBrush");
            var (url, _, _) = AgentConfig.ReadRegistry();
            RoleText.Text = "The Software Centre agent runs on this PC as a Windows service and receives software from your management server.";
            var st = ServiceControl.Query(AppPaths.AgentServiceName);
            AgentDetailText.Text = $"Server: {url ?? "(not set)"}\nAgent service: {st}";
        }
        else
        {
            RoleBadgeText.Text = "STANDALONE";
            RoleBadge.SetResourceReference(Border.BackgroundProperty, "NeutralSoftBrush");
            RoleText.Text = "Software Centre manages software on this PC only. Enable the server role on your management machine first, then connect clients to it.";
        }
    }

    void CopyUrl_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ServerUrl.Text);
    void CopyThumb_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ServerCertificate.Normalise(ServerThumb.Text));
    void CopyMsi_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(MsiCommand.Text);
    void CopyExe_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ExeCommand.Text);

    async void EnableServer_Click(object sender, RoutedEventArgs e)
    {
        var form = new FormDialog(Window.GetWindow(this), "Enable server role",
                "Installs the Software Centre server as a Windows service on this PC, generates its HTTPS certificate and opens the firewall port for domain/private networks.", "Enable")
            .Text("port", "Port", AppPaths.DefaultServerPort.ToString(), "Agents connect to https://" + Environment.MachineName + ":<port>", required: true)
            .Validate(f => int.TryParse(f.S("port"), out var p) && p is > 0 and < 65536 ? null : "Enter a valid TCP port.");
        if (!form.ShowForm()) return;

        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("enable-server", "--port", form.S("port")));
        if (!ok)
        {
            Ui.Error("Server role not enabled", "See the Activity log for details.");
            return;
        }
        Ui.Info("Server role enabled", "The management server is running. Software Centre will now restart as administrator in server mode.");
        Restart(elevated: true);
    }

    async void DisableServer_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Disable server role", "Stop and remove the server service? Managed agents will no longer receive software. Server data is kept so you can re-enable later.", "Disable", danger: true)) return;
        if (await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("disable-server"))) Restart(false);
    }

    async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var form = new FormDialog(Window.GetWindow(this), "Connect this PC to a server",
                "Installs the Software Centre agent as a Windows service on this PC. The server must already be running (Enable server role on your management machine first).", "Next")
            .Text("server", "Server address", AppSettings.Current.LastServerUrl ?? "", "Host name or https://host:port of the management server.", required: true);
        if (!form.ShowForm()) return;

        string url;
        try { url = ServerCertificate.NormaliseServerUrl(form.S("server")); }
        catch { Ui.Error("Invalid address", "Enter a host name such as MGMT-SRV01 or https://mgmt-srv01:8531."); return; }

        string? observed = null;
        ServerInfo? info = null;
        try
        {
            using var http = ServerCertificate.CreatePinnedClient(url, null, tp => observed = tp, TimeSpan.FromSeconds(15));
            info = await MainWindow.Current!.Busy(() => http.GetFromJsonAsync<ServerInfo>("api/info", Json.Options));
        }
        catch (Exception ex)
        {
            Ui.Error("Server not reachable", $"Could not contact {url}.\n\n{ex.Message}\n\nCheck the server role is enabled, the service is running and TCP {new Uri(url).Port} is allowed through the server's firewall.");
            return;
        }
        if (info == null || observed == null) { Ui.Error("Unexpected response", "That address did not respond like a Software Centre server."); return; }

        if (!Ui.Confirm("Confirm server identity",
                $"Server: {info.ServerName} ({info.ProductName} {info.Version})\n\nCertificate fingerprint:\n{ServerCertificate.Format(observed)}\n\n" +
                "Check this matches the fingerprint shown on the server under Settings → This computer's role. The agent will only ever trust this certificate.",
                "Trust and install agent")) return;

        AppSettings.Current.LastServerUrl = url;
        AppSettings.Current.Save();
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("install-agent", "--server", url, "--thumbprint", observed));
        if (!ok)
        {
            Ui.Error("Agent not installed", "See the Activity log for details.");
            return;
        }
        Ui.Info("Agent installed", "The agent is running and has reported to the server. An administrator must approve this PC under Clients on the server.\n\nSoftware Centre will now restart in managed-client mode, and the agent icon will appear in the system tray.");
        try { Process.Start(new ProcessStartInfo(AppPaths.InstalledExe, "--tray") { UseShellExecute = false }); } catch { }
        Restart(false);
    }

    async void RemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Remove agent", "Remove the Software Centre agent service from this PC? Installed software is not removed.", "Remove agent", danger: true)) return;
        if (await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("uninstall-agent"))) Restart(false);
    }

    async void RestartService_Click(object sender, RoutedEventArgs e)
    {
        var action = ServerRoleInstaller.IsInstalled ? "restart-server" : "restart-agent";
        await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync(action));
        RenderRole();
    }

    static void Restart(bool elevated)
    {
        MainWindow.RestartApp(elevated);
    }

    // ------------------------------------------------------------------ package managers

    async void Winget_Click(object sender, RoutedEventArgs e)
    {
        PackageManager.Winget.Refresh();
        var ok = await MainWindow.Current!.Busy(() => DependencyBootstrapper.EnsureWingetAsync());
        if (!ok) ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("bootstrap", "--winget"));
        await OnShownAsync();
        await MainWindow.Current!.RefreshDependenciesAsync();
    }

    async void Choco_Click(object sender, RoutedEventArgs e)
    {
        var args = new List<string> { "--choco" };
        if (ChocoScript.Text.Trim().Length > 0) { args.Add("--script"); args.Add(ChocoScript.Text.Trim()); }
        await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("bootstrap", args.ToArray()));
        await OnShownAsync();
        await MainWindow.Current!.RefreshDependenciesAsync();
    }

    // ------------------------------------------------------------------ preferences

    void LoadPreferences()
    {
        var s = AppSettings.Current;
        DefaultScope.SelectedIndex = s.DefaultScope == InstallScope.Machine ? 1 : 0;
        CheckDeps.IsChecked = s.CheckDependenciesOnStart;
        ShowDebug.IsChecked = s.ShowDebugOutput;
        ChocoSource.Text = s.ChocolateySource ?? "";
        ChocoScript.Text = s.ChocolateyInstallScript ?? "";
    }

    void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var s = AppSettings.Current;
        s.DefaultScope = DefaultScope.SelectedIndex == 1 ? InstallScope.Machine : InstallScope.User;
        s.CheckDependenciesOnStart = CheckDeps.IsChecked == true;
        s.ShowDebugOutput = ShowDebug.IsChecked == true;
        s.ChocolateySource = ChocoSource.Text.Trim().Length == 0 ? null : ChocoSource.Text.Trim();
        s.ChocolateyInstallScript = ChocoScript.Text.Trim().Length == 0 ? null : ChocoScript.Text.Trim();
        s.Save();
        AuditLog.Info("Settings", "Settings saved.");
        Ui.Info("Saved", "Your settings have been saved.");
    }

    // ------------------------------------------------------------------ branding

    void LoadBranding()
    {
        var b = Branding.Current;
        BrandProduct.Text = b.ProductName;
        BrandShort.Text = b.ShortName;
        BrandCompany.Text = b.CompanyName;
        BrandAccent.Text = b.AccentColor;
        BrandUrl.Text = b.SupportUrl ?? "";
        BrandEmail.Text = b.SupportEmail ?? "";
        BrandLogo.Text = b.ResolvedLogoPath ?? "";
        LogoPreview.Source = Ui.Logo();
        PreviewName.Text = b.ShortName;
        PreviewCompany.Text = b.CompanyName;
    }

    void BrandAccent_TextChanged(object sender, TextChangedEventArgs e)
    {
        AccentSwatch.Background = new SolidColorBrush(Ui.ParseColor(BrandAccent.Text, Colors.Transparent));
    }

    void BrowseLogo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "PNG image|*.png" };
        if (dlg.ShowDialog() != true) return;
        BrandLogo.Text = dlg.FileName;
        try { LogoPreview.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(dlg.FileName)); } catch { }
    }

    async void SaveBranding_Click(object sender, RoutedEventArgs e)
    {
        var b = new Branding
        {
            ProductName = Fallback(BrandProduct.Text, "Software Centre"),
            ShortName = Fallback(BrandShort.Text, "Software Centre"),
            CompanyName = BrandCompany.Text.Trim(),
            AccentColor = Fallback(BrandAccent.Text, "#0F6CBD"),
            SupportUrl = NullIfEmpty(BrandUrl.Text),
            SupportEmail = NullIfEmpty(BrandEmail.Text),
            LogoFile = Branding.Current.LogoFile,
        };
        var tmp = Path.Combine(Path.GetTempPath(), $"sc-branding-{Guid.NewGuid():N}.json");
        Json.WriteFile(tmp, b);
        var args = new List<string> { "--file", tmp };
        var logo = BrandLogo.Text.Trim();
        if (logo.Length > 0 && File.Exists(logo) && !string.Equals(logo, Branding.Current.ResolvedLogoPath, StringComparison.OrdinalIgnoreCase)) { args.Add("--logo"); args.Add(logo); }
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("save-branding", args.ToArray()));
        try { File.Delete(tmp); } catch { }
        if (!ok) return;
        Branding.Reload();
        Ui.Info("Branding saved", "Restart Software Centre to see the new branding everywhere." + (_mode == AppMode.Server ? " Managed clients pick it up at their next check-in." : ""));
        LoadBranding();
    }

    async void ResetBranding_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Reset branding", "Remove custom branding saved on this PC?", "Reset")) return;
        if (await ElevatedActions.InvokeAsync("reset-branding")) { Branding.Reload(); LoadBranding(); }
    }

    static string Fallback(string s, string d) => string.IsNullOrWhiteSpace(s) ? d : s.Trim();
    static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    void OpenData_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Ensure(AppPaths.UserData)}\"") { UseShellExecute = true });

    void GitHub_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://github.com/jacksontechworks-uk/softwarecenter") { UseShellExecute = true });
}
