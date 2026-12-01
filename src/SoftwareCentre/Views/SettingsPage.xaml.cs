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
        UpdateInfo.Text = $"You are running {SystemInfo.AppVersion}. Updates come from github.com/{AppSettings.Current.UpdateRepository}. Installing an update stops the Software Centre services, replaces the program, restarts the services and relaunches the app. Agents follow the server's agent update setting.";
        AutoCheck.IsChecked = AppSettings.Current.CheckForAppUpdates;
        PreReleases.IsChecked = AppSettings.Current.IncludePreReleases;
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

        var standalone = AppSettings.Current.StandaloneMode;
        EnableServerButton.Visibility = !serverInstalled && !agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        LocalAgentButton.Visibility = serverInstalled && !agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        StandaloneButton.Visibility = !serverInstalled && !agentInstalled ? Visibility.Visible : Visibility.Collapsed;
        StandaloneButton.Content = standalone ? "Leave standalone mode" : "Use standalone mode";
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
            RoleText.Text = "This PC runs the Software Centre server as a Windows service. Agents check in here, receive the software of their policy and send self-service requests for review."
                            + (agentInstalled ? " The agent is also installed here, so this server is managed too." : " You can also install the agent here so the server manages its own software.");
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
            var status = ClientContext.Status;
            AgentDetailText.Text = $"Server: {url ?? "(not set)"}\nAgent service: {st}\nIdentifier: {status?.AgentCode ?? "(waiting for the agent)"}\nPolicy: {status?.PolicyPath ?? "Unassigned"}";
        }
        else
        {
            RoleBadgeText.Text = standalone ? "STANDALONE" : "NOT SET UP";
            RoleBadge.SetResourceReference(Border.BackgroundProperty, "NeutralSoftBrush");
            RoleText.Text = standalone
                ? "Standalone mode: Software Centre manages software on this PC only. Client/server is the normal way to run it: set up the server on your management machine first, then connect this PC to it."
                : "Client/server is the default. Set up the server on your management machine first, then connect this PC to it.";
        }
    }

    void CopyUrl_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ServerUrl.Text);
    void CopyThumb_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ServerCertificate.Normalise(ServerThumb.Text));
    void CopyMsi_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(MsiCommand.Text);
    void CopyExe_Click(object sender, RoutedEventArgs e) => Ui.CopyToClipboard(ExeCommand.Text);

    async void EnableServer_Click(object sender, RoutedEventArgs e) => await RoleSetup.EnableServerAsync(Window.GetWindow(this));

    async void LocalAgent_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Install agent on this server", "Install the agent on this computer so the server manages its own software too? It is approved automatically and appears under Computers.", "Install agent")) return;
        if (await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("install-local-agent")))
        {
            try { Process.Start(new ProcessStartInfo(AppPaths.InstalledExe, "--tray") { UseShellExecute = false }); } catch { }
            Ui.Info("Agent installed", "This server is now also a managed computer. Place it in a policy on the Policies page.");
        }
        RenderRole();
    }

    void Standalone_Click(object sender, RoutedEventArgs e)
    {
        if (AppSettings.Current.StandaloneMode) RoleSetup.LeaveStandalone();
        else RoleSetup.UseStandalone();
    }

    async void DisableServer_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Disable server role", "Stop and remove the server service? Managed agents will no longer receive software. Server data is kept so you can re-enable later.", "Disable", danger: true)) return;
        if (await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("disable-server"))) Restart(false);
    }

    async void Connect_Click(object sender, RoutedEventArgs e) => await RoleSetup.ConnectToServerAsync(Window.GetWindow(this));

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
        MainWindow.Current?.RefreshBranding();
        LoadBranding();
        Ui.Info("Branding saved", "The new name, company, colour and logo are applied." + (_mode == AppMode.Server ? " Managed computers pick them up at their next check-in." : ""));
    }

    async void ResetBranding_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Reset branding", "Remove custom branding saved on this PC?", "Reset")) return;
        if (await ElevatedActions.InvokeAsync("reset-branding")) { MainWindow.Current?.RefreshBranding(); LoadBranding(); }
    }

    async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        SaveUpdates_Click(sender, e);
        var found = await MainWindow.Current!.Busy(() => MainWindow.Current!.CheckForUpdateNowAsync());
        if (!found) Ui.Info("Up to date", $"You are running the latest version ({SystemInfo.AppVersion}).");
    }

    void SaveUpdates_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.CheckForAppUpdates = AutoCheck.IsChecked == true;
        AppSettings.Current.IncludePreReleases = PreReleases.IsChecked == true;
        AppSettings.Current.Save();
    }

    static string Fallback(string s, string d) => string.IsNullOrWhiteSpace(s) ? d : s.Trim();
    static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    void OpenData_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Ensure(AppPaths.UserData)}\"") { UseShellExecute = true });

    void GitHub_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://github.com/jacksontechworks-uk/softwarecenter") { UseShellExecute = true });
}
