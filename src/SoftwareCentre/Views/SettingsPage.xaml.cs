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
        RenderTheme();
        Ui.ThemeChanged += () => Dispatcher.BeginInvoke(RenderTheme);
        LoadPreferences();
        LoadBranding();
        RenderRole();
        AboutText.Text =
            $"{Branding.Current.ProductName} {SystemInfo.AppVersion}\n" +
            $"Running from {AppPaths.ExePath}\n" +
            $"User data: {AppPaths.UserData}\nMachine data: {AppPaths.MachineData}\n" +
            $"Signed in as {SystemInfo.CurrentUser}{(SystemInfo.IsElevated ? " (administrator)" : "")} on {SystemInfo.Hostname}{(SystemInfo.IsDomainJoined ? " · domain " + SystemInfo.Domain : "")}";
    }

    readonly System.Windows.Threading.DispatcherTimer _repoTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    bool _repoLoaded;

    bool _themeLoading;

    void RenderTheme()
    {
        _themeLoading = true;
        ThemeDark.IsChecked = Ui.IsDark;
        ThemeLight.IsChecked = !Ui.IsDark;
        _themeLoading = false;
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_themeLoading) return;
        Ui.SetDarkMode(ThemeDark.IsChecked == true);
    }

    public async Task OnShownAsync()
    {
        RenderRole();
        RepoCard.Visibility = _mode == AppMode.Server ? Visibility.Visible : Visibility.Collapsed;
        if (_mode == AppMode.Server) await RefreshRepoAsync(loadSettings: !_repoLoaded);
        if (_mode == AppMode.Server && ServerRoleInstaller.IsInstalled) await LoadNetworkAsync();
        CacheCard.Visibility = _mode == AppMode.Server ? Visibility.Visible : Visibility.Collapsed;
        LinuxCard.Visibility = NotifyCard.Visibility = CacheCard.Visibility;
        if (_mode == AppMode.Server) LoadServerExtras();
        if (_mode == AppMode.Server) await RefreshCacheAsync(loadSettings: !_cacheLoaded);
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
        ConnectButton.Content = agentInstalled ? "Join a different server…" : "Join this PC to a server…";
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
            var key = ServerContext.Snapshot?.JoinKey ?? "<join key>";
            MsiCommand.Text = $"msiexec /i SoftwareCentre-Agent.msi SERVERURL={url} THUMBPRINT={thumb} JOINKEY={key} /qn";
            ExeCommand.Text = $"SoftwareCentre.exe --install-agent --server {url} --thumbprint {thumb} --joinkey {key}";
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

    // ------------------------------------------------------------------ update cache and scanning (server)

    bool _cacheLoaded;
    System.Windows.Threading.DispatcherTimer? _cacheTimer;

    async Task RefreshCacheAsync(bool loadSettings)
    {
        Core.Repository.UpdateCacheStatus? st;
        using (var client = AdminClient.TryCreate())
        {
            if (client == null) { CacheStatusText.Text = "Run Software Centre as administrator to manage the update cache."; return; }
            try { st = await client.CacheAsync(); }
            catch (Exception ex) { CacheStatusText.Text = $"The server service isn't answering ({ex.Message})."; return; }
        }
        if (loadSettings)
        {
            var s = st.Settings;
            ScanEnabled.IsChecked = s.ScanEnabled;
            ScanHours.Text = s.ScanEveryHours.ToString();
            CacheEnabled.IsChecked = s.Enabled;
            CacheKeep.Text = s.KeepVersions.ToString();
            CacheDays.Text = s.MaxAgeDays.ToString();
            CacheQuota.Text = s.QuotaGb.ToString();
            CacheChoco.IsChecked = s.IncludeChocolatey;
            _cacheLoaded = true;
        }
        CacheOptions.IsEnabled = CacheEnabled.IsChecked == true;
        CacheCleanButton.IsEnabled = CacheClearButton.IsEnabled = st.Settings.Enabled;
        CacheBadgeText.Text = st.Settings.Enabled ? "CACHE ON" : "CACHE OFF";
        CacheBadge.SetResourceReference(Border.BackgroundProperty, st.Settings.Enabled ? "SuccessSoftBrush" : "NeutralSoftBrush");
        var apps = st.Packages.Select(p => p.Key).Distinct().Count();
        var newer = st.Latest.Count(l => l.Latest != null);
        CacheStatusText.Text =
            (st.Settings.Enabled
                ? $"Cache: {Core.Repository.LocalRepository.Gb(st.TotalBytes)} of {st.Settings.QuotaGb} GB · {st.Packages.Count} version(s) of {apps} app(s) · {st.Folder}\n"
                : $"Cache off{(st.TotalBytes > 0 ? $" ({Core.Repository.LocalRepository.Gb(st.TotalBytes)} still on disk; Empty the cache to free it)" : "")}.\n") +
            $"Last scan: {(st.LastScan == null ? "never" : $"{Ui.Relative(st.LastScan)} ({newer} app(s) checked)")}" +
            (st.NextScan != null ? $" · next around {st.NextScan.Value.LocalDateTime:ddd HH:mm}" : " · scheduled scanning is off") +
            (st.Running ? $"\nRunning: {st.Progress}" : "") +
            (st.LastError != null ? $"\nLast error: {st.LastError}" : "");
        CacheProgress.Visibility = st.Running ? Visibility.Visible : Visibility.Collapsed;
        ScanNowButton.IsEnabled = !st.Running;
        ScanStopButton.Visibility = st.Running ? Visibility.Visible : Visibility.Collapsed;
        if (st.Running && _cacheTimer == null)
        {
            _cacheTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _cacheTimer.Tick += async (_, _) => await RefreshCacheAsync(false);
            _cacheTimer.Start();
        }
        else if (!st.Running && _cacheTimer != null) { _cacheTimer.Stop(); _cacheTimer = null; }
    }

    void CacheEnabled_Click(object sender, RoutedEventArgs e) => CacheOptions.IsEnabled = CacheEnabled.IsChecked == true;

    async void CacheSave_Click(object sender, RoutedEventArgs e)
    {
        static int Num(TextBox t, int min, int max, int fallback) => int.TryParse(t.Text.Trim(), out var v) ? Math.Clamp(v, min, max) : fallback;
        var settings = new Core.Repository.UpdateCacheSettings
        {
            ScanEnabled = ScanEnabled.IsChecked == true,
            ScanEveryHours = Num(ScanHours, 1, 168, 6),
            Enabled = CacheEnabled.IsChecked == true,
            KeepVersions = Num(CacheKeep, 1, 50, 3),
            MaxAgeDays = Num(CacheDays, 0, 3650, 60),
            QuotaGb = Num(CacheQuota, 1, 10000, 5),
            IncludeChocolatey = CacheChoco.IsChecked == true,
        };
        if (await ServerContext.RunAsync(c => c.SaveCacheSettingsAsync(settings)))
        {
            await RefreshCacheAsync(loadSettings: true);
            Ui.Info("Saved", settings.Enabled ? "The update cache is on. The next scan downloads new versions of policy software, and agents install cached versions from this server." : "Settings saved.");
        }
    }

    async void ScanNow_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.ScanUpdatesAsync())) await RefreshCacheAsync(false);
    }

    async void ScanStop_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.StopScanAsync())) await RefreshCacheAsync(false);
    }

    async void CacheClean_Click(object sender, RoutedEventArgs e)
    {
        if (await ServerContext.RunAsync(c => c.CleanCacheAsync())) await RefreshCacheAsync(false);
    }

    async void CacheClear_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Empty the update cache", "Delete every cached update? Agents download from the internet until the next scan caches new versions, and roll-backs can't use cached versions.", "Empty", danger: true)) return;
        if (await ServerContext.RunAsync(c => c.ClearCacheAsync())) await RefreshCacheAsync(false);
    }

    void CacheFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(Core.Repository.UpdateCache.Root); Process.Start(new ProcessStartInfo("explorer.exe", Core.Repository.UpdateCache.Root) { UseShellExecute = true }); } catch { }
    }

    // ------------------------------------------------------------------ server network settings

    sealed record InterfaceLine(string? Address, string Label) { public override string ToString() => Label; }
    ServerNetworkSettings? _net;

    async Task LoadNetworkAsync()
    {
        using var client = AdminClient.TryCreate();
        if (client == null) { NetInfo.Text = "Run Software Centre as administrator to change the server's network settings."; return; }
        try { _net = await client.NetworkAsync(); }
        catch (Exception ex) { NetInfo.Text = $"The server service isn't answering ({ex.Message}). Start it to change its network settings."; return; }
        var lines = new List<InterfaceLine> { new(null, "All network interfaces (recommended)") };
        lines.AddRange(_net.Interfaces.Select(i => new InterfaceLine(i.Address, $"{i.Address}   ·   {i.Name}")));
        NetInterface.ItemsSource = lines;
        NetInterface.SelectedItem = lines.FirstOrDefault(l => l.Address == _net.BindAddress) ?? lines[0];
        NetPort.Text = _net.Port.ToString();
        var info = $"Agents connect to {_net.PreferredUrl}. Also reachable at: {string.Join(", ", _net.Endpoints.Where(u => u != _net.PreferredUrl))}.";
        if (_net.PreviousPort != null) info += $"\nThe previous port {_net.PreviousPort} stays open until {_net.PreviousPortUntil:dd MMM yyyy} so agents that are offline can move over.";
        if (_net.RestartRequired) info += "\nSaved changes take effect when the server service restarts.";
        NetInfo.Text = info + "\nChanging these doesn't change the server's identity (its certificate): agents verify it and follow the new address automatically.";
    }

    async void SaveNetwork_Click(object sender, RoutedEventArgs e)
    {
        if (_net == null) return;
        if (!int.TryParse(NetPort.Text.Trim(), out var port) || port is < 1 or > 65535) { Ui.Error("Port", "Enter a TCP port between 1 and 65535."); return; }
        var bind = (NetInterface.SelectedItem as InterfaceLine)?.Address;
        if (port == _net.Port && bind == _net.BindAddress) { Ui.Info("No changes", "The port and interface are unchanged."); return; }
        var portChanged = port != _net.Port;
        if (!Ui.Confirm("Change server network settings",
                $"The server will listen on {(bind ?? "all interfaces")}, port {port}. The firewall rule is updated and the server service restarts (agents reconnect within a minute or two).\n\n" +
                (portChanged ? $"Agents are told the new port at check-in and switch after checking it's the same server. Port {_net.Port} also stays open for 14 days for agents that are offline now.\n\n" : "") +
                "The server's identity doesn't change, so you don't need to reconfigure agents. Agents can't reach the server on an interface you exclude.",
                "Save and restart")) return;

        using (var client = AdminClient.TryCreate())
        {
            if (client == null) { Ui.Error("Not saved", "Run Software Centre as administrator."); return; }
            try { await MainWindow.Current!.Busy(() => client.SaveNetworkAsync(new ServerNetworkSettings { Port = port, BindAddress = bind })); }
            catch (Exception ex) { Ui.Error("Not saved", ex.Message); return; }
        }
        await MainWindow.Current!.Busy(async () =>
        {
            await ElevatedActions.InvokeAsync("restart-server");
            ServerContext.Reset();
            for (var i = 0; i < 20 && !await ServerContext.RefreshAsync(); i++) await Task.Delay(1500);
        });
        RenderRole();
        await LoadNetworkAsync();
        Ui.Info("Network settings saved", $"The server now listens on port {port}{(bind != null ? $" ({bind})" : "")}. Use “Copy connection details” for anything you set up by hand.");
    }

    void OpenServerPage_Click(object sender, RoutedEventArgs e)
    {
        var url = _net?.PreferredUrl ?? ServerUrl.Text;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    void CopyConnection_Click(object sender, RoutedEventArgs e)
    {
        var thumb = ServerCertificate.Normalise(ServerThumb.Text);
        var url = _net?.PreferredUrl ?? ServerUrl.Text;
        var key = ServerContext.Snapshot?.JoinKey ?? "(see Dashboard)";
        var text = $"Software Centre server\r\nAddress:      {url}\r\nFingerprint:  {ServerCertificate.Format(thumb)}\r\nJoin key:     {key}" +
                   (_net?.Endpoints is { Count: > 1 } eps ? $"\r\nAlso at:      {string.Join(", ", eps.Where(u => u != url))}" : "");
        Ui.CopyToClipboard(text);
        Ui.Info("Copied", "The server address, fingerprint and join key are on the clipboard. On an agent, open Server details → Change server and paste them.");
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

    // Staged choices: null = keep, "" = built-in, otherwise a PNG path.
    string? _pendingLogo, _pendingIcon;

    void LoadBranding()
    {
        _pendingLogo = _pendingIcon = null;
        BrandingCard.Visibility = _mode == AppMode.Client ? Visibility.Collapsed : Visibility.Visible;
        BrandingIntro.Text = "Replace the logo and the app icon with your organisation's. The name Software Centre, its version and its colours don't change, so the app keeps its identity. " +
            (_mode == AppMode.Server
                ? "Agents receive the logo and icon from this server at their next check-in (checked with a SHA-256 hash). "
                : "") +
            "They are stored in ProgramData, separate from the program, so app updates never undo them. If an image can't be read, the built-in one is used.";
        if (SamplePanel.Children.Count == 0)
            foreach (var sample in Ui.SampleIcons())
            {
                var img = new Image { Width = 44, Height = 44, Stretch = Stretch.Uniform };
                try { img.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(sample.Path)); } catch { }
                var btn = new Button { Content = new StackPanel { Children = { img, new TextBlock { Text = sample.Name, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) } } },
                                       Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 8, 8), ToolTip = $"Preview \"{sample.Name}\" as the logo and icon" };
                var path = sample.Path;
                btn.Click += (_, _) => { _pendingLogo = path; _pendingIcon = path; RenderBrandingPreview(); };
                SamplePanel.Children.Add(btn);
            }
        RenderBrandingPreview();
    }

    static ImageSource? TryLoad(string path)
    {
        try
        {
            var bmp = new System.Windows.Media.Imaging.BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bmp.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    void RenderBrandingPreview()
    {
        var builtInLogo = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/SoftwareCentre;component/Assets/logo.png"));
        var builtInIcon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/SoftwareCentre;component/Assets/app.ico"));
        ImageSource logo = _pendingLogo switch { null => Ui.Logo(), "" => builtInLogo, var p => TryLoad(p) ?? builtInLogo };
        ImageSource icon = _pendingIcon switch { null => Ui.AppIcon(), "" => builtInIcon, var p => TryLoad(p) ?? builtInIcon };
        LogoPreview.Source = PreviewSidebarLogo.Source = logo;
        IconPreview.Source = PreviewTitleIcon.Source = PreviewTrayIcon.Source = PreviewTaskbarIcon.Source = icon;
        var b = Branding.Current;
        LogoState.Text = _pendingLogo switch { null => b.ResolvedLogoPath != null ? "Custom logo" : "Built-in logo", "" => "Built-in logo (not saved yet)", _ => "New logo (not saved yet)" };
        IconState.Text = _pendingIcon switch { null => b.ResolvedIconPath != null ? "Custom icon" : "Built-in icon", "" => "Built-in icon (not saved yet)", _ => "New icon (not saved yet)" };
        BrandingPending.Visibility = _pendingLogo != null || _pendingIcon != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Lets the user pick any common image; it is converted to a square PNG for use as the logo or icon.</summary>
    string? PickImage(string title, int size)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = "Images|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif|All files|*.*" };
        if (dlg.ShowDialog() != true) return null;
        try
        {
            var dest = Path.Combine(Path.GetTempPath(), "SoftwareCentre", "branding", $"{Guid.NewGuid():N}.png");
            return Ui.ToSquarePng(dlg.FileName, size, dest);
        }
        catch (Exception ex)
        {
            Ui.Error("Image not usable", $"That file couldn't be read as an image.\n\n{ex.Message}");
            return null;
        }
    }

    void BrowseLogo_Click(object sender, RoutedEventArgs e)
    {
        if (PickImage("Choose a logo (square works best)", 512) is { } p) { _pendingLogo = p; RenderBrandingPreview(); }
    }

    void BrowseIcon_Click(object sender, RoutedEventArgs e)
    {
        if (PickImage("Choose an app icon (square, simple shapes work best at small sizes)", 256) is { } p) { _pendingIcon = p; RenderBrandingPreview(); }
    }

    void DefaultLogo_Click(object sender, RoutedEventArgs e) { _pendingLogo = ""; RenderBrandingPreview(); }
    void DefaultIcon_Click(object sender, RoutedEventArgs e) { _pendingIcon = ""; RenderBrandingPreview(); }

    async void SaveBranding_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingLogo == null && _pendingIcon == null) { Ui.Info("Nothing to save", "Choose a logo or icon (or a sample) first."); return; }
        await SaveBrandingAsync(_pendingLogo, _pendingIcon);
    }

    async void ResetBranding_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Reset logo and icon", "Go back to the built-in Software Centre logo and icon?" + (_mode == AppMode.Server ? " Agents follow at their next check-in." : ""), "Reset")) return;
        await SaveBrandingAsync("", "");
    }

    async Task SaveBrandingAsync(string? logo, string? icon)
    {
        var args = new List<string>();
        if (logo != null) { args.Add("--logo"); args.Add(logo.Length == 0 ? "default" : logo); }
        if (icon != null) { args.Add("--icon"); args.Add(icon.Length == 0 ? "default" : icon); }
        var ok = await MainWindow.Current!.Busy(() => ElevatedActions.InvokeAsync("save-branding", args.ToArray()));
        if (!ok) { Ui.Error("Not saved", "The logo and icon could not be saved. See the Activity log."); return; }
        Ui.CheckBranding(force: true);
        LoadBranding();
        Ui.Info("Logo and icon saved", "They now show in the sidebar, title bars, taskbar and the icon by the clock." +
            (_mode == AppMode.Server ? " Agents pick them up at their next check-in, and the server's web page shows them straight away." : ""));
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

    // ------------------------------------------------------------------ local repository (server)

    async Task RefreshRepoAsync(bool loadSettings)
    {
        var st = await ServerContext.GetAsync(c => c.RepositoryAsync());
        if (st == null) return;
        var policy = ServerContext.Snapshot?.Policy ?? new AgentPolicy();
        if (loadSettings)
        {
            _repoLoaded = true;
            RepoEnabled.IsChecked = st.Settings.Enabled;
            RepoScopePolicies.IsChecked = st.Settings.Scope == Core.Repository.RepositoryScope.Policies;
            RepoScopeCatalogue.IsChecked = st.Settings.Scope == Core.Repository.RepositoryScope.Catalogue;
            RepoPath.Text = st.Settings.Path;
            RepoHours.Text = st.Settings.RefreshHours.ToString();
            RepoReserve.Text = st.Settings.ReserveGb.ToString();
            RepoAgentsUse.IsChecked = policy.UseServerRepository;
            RepoFallback.IsChecked = policy.RepositoryInternetFallback;
            _repoTimer.Tick -= RepoTick;
            _repoTimer.Tick += RepoTick;
        }

        RepoBadgeText.Text = !st.Settings.Enabled ? "OFF" : st.Running ? "WORKING" : "ON";
        RepoBadge.SetResourceReference(Border.BackgroundProperty, !st.Settings.Enabled ? "NeutralSoftBrush" : st.Running ? "WarningSoftBrush" : "SuccessSoftBrush");
        var gb = Core.Repository.LocalRepository.Gb(st.TotalBytes);
        RepoStatusText.Text = st.Running
            ? $"{st.Phase}: {st.Progress}"
            : $"{st.PackageCount:N0} package(s) held ({gb}) · {Core.Repository.LocalRepository.Gb(st.FreeBytes)} free on the drive · last update {(st.LastSync == null ? "never" : Ui.Relative(st.LastSync))}"
              + (st.LastError != null ? $" · last problem: {st.LastError}" : "");
        RepoProgress.Visibility = st.Running ? Visibility.Visible : Visibility.Collapsed;
        RepoProgress.Maximum = Math.Max(1, st.Total);
        RepoProgress.Value = st.Done;

        var e = st.Estimate;
        if (e == null) RepoEstimateText.Text = "No size estimate yet.";
        else
        {
            RepoEstimateText.Text = $"Estimate ({e.Scope}, {Ui.Relative(e.At)}): {e.Packages:N0} packages, ≈{Core.Repository.LocalRepository.Gb(e.TotalBytes)} measured"
                                    + (e.UnknownSize > 0 ? $" + {e.UnknownSize:N0} of unknown size" : "")
                                    + $". Needs ≈{Core.Repository.LocalRepository.Gb(e.RequiredBytes)} including the reserve; {Core.Repository.LocalRepository.Gb(e.FreeBytes)} free on {e.Drive}. "
                                    + (e.Fits ? "✓ Enough disk space." : "✗ NOT enough disk space. Choose a larger drive or the recommended scope.");
            RepoEstimateText.SetResourceReference(TextBlock.ForegroundProperty, e.Fits ? "SuccessBrush" : "DangerBrush");
        }
        RepoEstimateButton.IsEnabled = RepoSyncButton.IsEnabled = !st.Running;
        RepoStopButton.IsEnabled = st.Running;
        if (st.Running) _repoTimer.Start(); else _repoTimer.Stop();
        _repoStatus = st;
    }

    Core.Repository.RepositoryStatus? _repoStatus;

    async void RepoTick(object? sender, EventArgs e) => await RefreshRepoAsync(false);

    Core.Repository.RepositorySettings? ReadRepoSettings()
    {
        if (!int.TryParse(RepoHours.Text, out var h) || h < 1) { Ui.Info("Check the values", "The update interval must be at least 1 hour."); return null; }
        if (!int.TryParse(RepoReserve.Text, out var r) || r < 1) { Ui.Info("Check the values", "Keep at least 1 GB free."); return null; }
        if (RepoPath.Text.Trim().Length < 3) { Ui.Info("Check the values", "Choose a storage folder."); return null; }
        return new Core.Repository.RepositorySettings
        {
            Enabled = RepoEnabled.IsChecked == true,
            Scope = RepoScopeCatalogue.IsChecked == true ? Core.Repository.RepositoryScope.Catalogue : Core.Repository.RepositoryScope.Policies,
            Path = RepoPath.Text.Trim(),
            RefreshHours = h,
            ReserveGb = r,
        };
    }

    async Task<bool> SaveRepoAsync()
    {
        var settings = ReadRepoSettings();
        if (settings == null) return false;
        var policy = ServerContext.Snapshot?.Policy ?? new AgentPolicy();
        policy.UseServerRepository = RepoAgentsUse.IsChecked == true && settings.Enabled;
        policy.RepositoryInternetFallback = RepoFallback.IsChecked == true;
        return await ServerContext.RunAsync(async c =>
        {
            await c.SetRepositorySettingsAsync(settings);
            await c.SetPolicyAsync(policy);
        });
    }

    async void RepoSave_Click(object sender, RoutedEventArgs e)
    {
        if (await SaveRepoAsync())
        {
            await RefreshRepoAsync(false);
            Ui.Info("Repository settings saved", RepoEnabled.IsChecked == true
                ? "Saved. Run Estimate size & check disk, then Download / update now. After that the repository updates itself on schedule."
                : "Saved. The local repository is off.");
        }
    }

    void RepoBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose where to store the repository" };
        if (dlg.ShowDialog() == true) RepoPath.Text = dlg.FolderName;
    }

    async void RepoEstimate_Click(object sender, RoutedEventArgs e)
    {
        if (!await SaveRepoAsync()) return;
        if (RepoScopeCatalogue.IsChecked == true && !Ui.Confirm("Estimate the entire catalogue",
                "Measuring the entire winget catalogue queries every package and can take 30–60 minutes. Nothing is downloaded until you choose Download.", "Start estimate")) return;
        await ServerContext.RunAsync(c => c.StartRepositoryEstimateAsync());
        await Task.Delay(800);
        await RefreshRepoAsync(false);
    }

    async void RepoSync_Click(object sender, RoutedEventArgs e)
    {
        if (!await SaveRepoAsync()) return;
        var est = _repoStatus?.Estimate;
        if (RepoScopeCatalogue.IsChecked == true)
        {
            if (est is not { Scope: Core.Repository.RepositoryScope.Catalogue })
            {
                Ui.Info("Estimate first", "The size of the entire catalogue has to be measured and checked against the free disk space first. Click Estimate size & check disk.");
                return;
            }
            if (!est.Fits)
            {
                Ui.Error("Not enough disk space", $"The catalogue needs about {Core.Repository.LocalRepository.Gb(est.RequiredBytes)} but only {Core.Repository.LocalRepository.Gb(est.FreeBytes)} is free on {est.Drive}. Choose a larger drive or the recommended scope.");
                return;
            }
            if (!Ui.Confirm("Download the entire catalogue", $"Download about {Core.Repository.LocalRepository.Gb(est.TotalBytes)} into {RepoPath.Text}? This can take many hours. You can stop it at any time and it resumes where it left off.", "Download")) return;
        }
        else if (est is { Fits: false, Scope: Core.Repository.RepositoryScope.Policies })
        {
            Ui.Error("Not enough disk space", $"The last estimate shows only {Core.Repository.LocalRepository.Gb(est.FreeBytes)} free; about {Core.Repository.LocalRepository.Gb(est.RequiredBytes)} is needed.");
            return;
        }
        await ServerContext.RunAsync(c => c.StartRepositorySyncAsync());
        await Task.Delay(800);
        await RefreshRepoAsync(false);
    }

    async void RepoStop_Click(object sender, RoutedEventArgs e)
    {
        await ServerContext.RunAsync(c => c.StopRepositoryAsync());
        await Task.Delay(800);
        await RefreshRepoAsync(false);
    }

    async void RepoClear_Click(object sender, RoutedEventArgs e)
    {
        if (!Ui.Confirm("Empty repository", "Delete every package held in the local repository? Agents fall back to the internet (if allowed) until it is downloaded again.", "Empty", danger: true)) return;
        await ServerContext.RunAsync(c => c.ClearRepositoryAsync());
        await RefreshRepoAsync(false);
    }

    static string Fallback(string s, string d) => string.IsNullOrWhiteSpace(s) ? d : s.Trim();
    static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    void OpenData_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.Ensure(AppPaths.UserData)}\"") { UseShellExecute = true });

    void GitHub_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://github.com/jacksontechworks-uk/softwarecentre") { UseShellExecute = true });
}
