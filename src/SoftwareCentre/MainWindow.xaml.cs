using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Core.Util;
using SoftwareCentre.Hosting;
using SoftwareCentre.Views;

namespace SoftwareCentre;

public interface IPage
{
    string Title { get; }
    string Subtitle { get; }
    Task OnShownAsync();
}

public partial class MainWindow : Window
{
    public static MainWindow? Current { get; private set; }
    /// <summary>The pull-up task bar (server console only).</summary>
    public ActivityBar? Activity { get; private set; }
    public Views.EmergencyControls? Emergency { get; private set; }
    public AppMode Mode { get; }

    readonly Dictionary<string, Func<FrameworkElement>> _factories = new();
    readonly Dictionary<string, FrameworkElement> _pages = new();
    readonly Dictionary<string, RadioButton> _nav = new();
    readonly Dictionary<string, (Border badge, TextBlock text)> _badges = new();
    readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(15) };
    string? _current;
    int _busy;

    public MainWindow(AppMode mode)
    {
        Mode = mode;
        Current = this;
        InitializeComponent();

        RefreshBranding(reload: false);
        try { Icon = Ui.AppIcon(); } catch { }
        Action brandingChanged = () => RefreshBranding(reload: false);
        Ui.BrandingChanged += brandingChanged;
        Closed += (_, _) => Ui.BrandingChanged -= brandingChanged;

        BuildNavigation();
        RenderThemeToggle();
        Ui.ThemeChanged += RenderThemeToggle;
        Closed += (_, _) => Ui.ThemeChanged -= RenderThemeToggle;
        AuditLog.EntryAdded += e => Dispatcher.BeginInvoke(() => OnAudit(e));
        JobRunner.BusyChanged += busy => Dispatcher.BeginInvoke(() => SetBusy(busy));

        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { _poll.Stop(); _diskTimer.Stop(); _disk.Dispose(); };
    }

    /// <summary>Re-reads branding and updates the window immediately (title, sidebar name/company, logo, accent colour).</summary>
    public void RefreshBranding(bool reload = true)
    {
        if (reload)
        {
            Branding.Reload();
            Ui.ApplyBranding(Application.Current);
        }
        var b = Branding.Current;
        Title = Mode == AppMode.Server ? $"{b.ProductName} — Management Server" : b.ProductName;
        BrandName.Text = b.ShortName;
        BrandCompany.Text = b.CompanyName;
        BrandCompany.Visibility = string.IsNullOrWhiteSpace(b.CompanyName) ? Visibility.Collapsed : Visibility.Visible;
        LogoImage.Source = Ui.Logo();
        try { Icon = Ui.AppIcon(); } catch { }
    }

    /// <summary>The services start the tray icon for signed-in users; this also starts it right away if it isn't running here.</summary>
    void EnsureTrayRunning()
    {
        try
        {
            if (!ServerRoleInstaller.IsInstalled && !Core.Agent.AgentInstaller.IsInstalled) return;
            var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            if (System.Threading.Mutex.TryOpenExisting(TrayLauncher.MutexName(session), out var m)) { m.Dispose(); return; }
            var exe = File.Exists(AppPaths.InstalledExe) ? AppPaths.InstalledExe : AppPaths.ExePath;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--tray") { UseShellExecute = false });
        }
        catch (Exception ex) { AuditLog.Debug("Tray", $"Could not start the tray icon: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ This PC panel

    readonly DiskMonitor _disk = new();
    readonly DispatcherTimer _diskTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly Queue<double> _diskSamples = new();
    int _tick;

    void StartThisPcPanel()
    {
        PcHost.Text = SystemInfo.Hostname + (SystemInfo.IsDomainJoined ? $"  ·  {SystemInfo.Domain}" : "");
        PcOs.Text = SystemInfo.OsDescription;
        PcOs.ToolTip = SystemInfo.OsDescription;
        PcNet.Text = $"IP  {SystemInfo.PrimaryIPv4}";
        PcMac.Text = $"MAC {SystemInfo.MacAddresses().FirstOrDefault() ?? "—"}";
        PcMac.ToolTip = string.Join("\n", SystemInfo.MacAddresses());
        _diskTimer.Tick += (_, _) => SampleDisk();
        _diskTimer.Start();
        SampleDisk();
        _ = UpdateAgentLineAsync();
    }

    void SampleDisk()
    {
        var v = _disk.Sample() ?? 0;
        _diskSamples.Enqueue(v);
        while (_diskSamples.Count > 60) _diskSamples.Dequeue();
        DiskActText.Text = $"{v:0}%";
        var pts = new PointCollection();
        double w = 200, h = 24;
        var arr = _diskSamples.ToArray();
        for (int i = 0; i < arr.Length; i++)
            pts.Add(new Point(w - (arr.Length - 1 - i) * (w / 59.0), h - arr[i] / 100.0 * (h - 2) + 1));
        DiskSpark.Points = pts;
        DiskSpark.SetResourceReference(Shape.StrokeProperty, v > 80 ? "WarningBrush" : "AccentBrush");

        if (_tick++ % 30 == 0)
        {
            var (total, free) = SystemInfo.SystemDrive();
            if (total > 0)
            {
                DiskSpaceText.Text = $"{free:0} GB free of {total:0} GB";
                DiskSpaceBar.Value = (total - free) / total * 100;
                DiskSpaceBar.SetResourceReference(ProgressBar.ForegroundProperty, free / total < 0.1 ? "DangerBrush" : "AccentBrush");
            }
        }
    }

    async Task UpdateAgentLineAsync()
    {
        var state = ServiceControl.Query(AppPaths.AgentServiceName);
        string text;
        string tone;
        if (state == ServiceState.NotInstalled) { text = "Agent: not installed"; tone = "SidebarMutedBrush"; }
        else if (state != ServiceState.Running) { text = $"Agent: service {state.ToString().ToLowerInvariant()}"; tone = "DangerBrush"; }
        else
        {
            var st = (await Core.Agent.AgentPipe.StatusAsync())?.Status;
            if (st == null) { text = "Agent: not responding"; tone = "DangerBrush"; }
            else
            {
                var conn = st.Status switch
                {
                    ClientStatus.Approved => st.ServerReachable ? "connected" : "server unreachable",
                    ClientStatus.Pending => "awaiting approval",
                    ClientStatus.Rejected => "rejected",
                    _ => "starting",
                };
                text = string.IsNullOrEmpty(st.AgentCode) ? $"Agent: {conn}" : $"Agent {st.AgentCode}: {conn}";
                tone = st.Status == ClientStatus.Approved && st.ServerReachable ? "SuccessBrush" : "WarningBrush";
                AgentText.ToolTip = $"Identifier: {st.AgentCode}\nPolicy: {st.PolicyPath ?? "Unassigned"}\nServer: {st.ServerUrl}\nLast check-in: {Ui.Relative(st.LastCheckIn)}";
            }
        }
        AgentText.Text = text;
        AgentDot.SetResourceReference(Shape.FillProperty, tone);
    }

    // ------------------------------------------------------------------ application updates

    Core.Updates.AvailableUpdate? _update;

    async Task CheckForAppUpdateAsync()
    {
        var s = AppSettings.Current;
        if (!s.CheckForAppUpdates) return;
        try
        {
            _update = await Core.Updates.AppUpdater.CheckAsync(s.UpdateRepository, s.IncludePreReleases || SystemInfo.AppVersion.Contains('-'));
        }
        catch (Exception ex)
        {
            AuditLog.Debug("Update", $"Update check failed: {ex.Message}");
            return;
        }
        if (_update == null || _update.Version == s.SkippedVersion) return;
        AuditLog.Info("Update", $"Software Centre {_update.Version} is available (this is {SystemInfo.AppVersion}).");
        UpdateText.Text = $"{Branding.Current.ShortName} {_update.Version} is available (you have {SystemInfo.AppVersion}). Updating stops the Software Centre services, installs the new version, restarts them and relaunches the app."
                          + (Mode == AppMode.Server ? " Agents then update according to Agent settings." : "");
        UpdateNow.IsEnabled = true;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    public async Task InstallUpdateAsync()
    {
        if (_update == null) return;
        UpdateNow.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p => UpdateText.Text = $"Downloading {_update.Version}… {p:0}%");
            var file = await Busy(() => Core.Updates.AppUpdater.DownloadAsync(_update, progress));
            UpdateText.Text = $"Installing {_update.Version}…";
            var ok = await Busy(() => ElevatedActions.InvokeWithAsync(file, "apply-update", "--target", AppPaths.ExePath));
            if (!ok)
            {
                UpdateText.Text = "The update could not be installed. See the Activity log.";
                UpdateNow.IsEnabled = true;
                return;
            }
            AuditLog.Success("Update", $"Updated to {_update.Version}. Relaunching…");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppPaths.ExePath, $"--after {Environment.ProcessId}") { UseShellExecute = true });
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateText.Text = $"Update failed: {ex.Message}";
            UpdateNow.IsEnabled = true;
        }
    }

    /// <summary>Settings → "Check for updates now".</summary>
    public async Task<bool> CheckForUpdateNowAsync()
    {
        AppSettings.Current.SkippedVersion = null;
        AppSettings.Current.Save();
        await CheckForAppUpdateAsync();
        return _update != null;
    }

    // ------------------------------------------------------------------ navigation

    void BuildNavigation()
    {
        if (Mode == AppMode.Setup)
        {
            Section("GET STARTED");
            Nav("setup", "\uE768", "Set up Software Centre", () => new SetupPage());
            Section("SYSTEM");
            Nav("activity", "\uE81C", "Activity log", () => new ActivityPage());
            return;
        }

        Section(Mode == AppMode.Server ? "THIS COMPUTER" : "SOFTWARE");
        Nav("discover", "", Mode == AppMode.Client ? "Get software" : "Discover", () => new DiscoverPage());
        Nav("installed", "", "Installed", () => new InstalledPage());
        Nav("updates", "", "Updates", () => new UpdatesPage());
        if (Mode == AppMode.Client) Nav("requests", "", "My requests", () => new RequestsPage());

        if (Mode == AppMode.Server)
        {
            Section("MANAGEMENT");
            Nav("dashboard", "\uE80F", "Dashboard", () => new DashboardPage());
            Nav("policies", "\uE8B7", "Policies", () => new PoliciesPage());
            AddPolicyTreeNav();
            Nav("clients", "\uE7F4", "Computers", () => new ClientsPage());
            Nav("review", "\uE73E", "Review", () => new ReviewPage());
            Nav("vulns", "\uE72E", "Vulnerabilities", () => new VulnerabilitiesPage());
            Nav("detect", "\uE968", "Detection & deploy", () => new DetectionPage());
            Nav("policy", "\uE713", "Agent settings", () => new PolicyPage());
            Nav("notifications", "\uEA8F", "Notifications", () => new NotificationsPage());
        }

        if (Mode == AppMode.Server && Activity == null)
        {
            Activity = new ActivityBar(ActivityButtons, ActivityDrawerHost);
            // Emergency Stop button (always in the status bar) and the red banner while deployments are suspended.
            Emergency = new Views.EmergencyControls(BannerStack, ActivityButtons);
        }

        Section("SYSTEM");
        Nav("activity", "", "Activity log", () => new ActivityPage());
        Nav("settings", "", "Settings", () => new SettingsPage());
    }

    void Section(string text) => NavPanel.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("SectionLabel") });

    void Nav(string key, string glyph, string text, Func<FrameworkElement> factory)
    {
        var label = new DockPanel();
        var badgeText = new TextBlock { FontSize = 11, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold };
        var badge = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 1, 7, 1), Child = badgeText, Visibility = Visibility.Collapsed, Margin = new Thickness(6, 0, 0, 0) };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        DockPanel.SetDock(badge, Dock.Right);
        label.Children.Add(badge);
        label.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });

        var rb = new RadioButton { Style = (Style)FindResource("NavButton"), Tag = glyph, Content = label };
        rb.Checked += async (_, _) => await ShowPageAsync(key);
        NavPanel.Children.Add(rb);
        _nav[key] = rb;
        _factories[key] = factory;
        _badges[key] = (badge, badgeText);
    }

    // ------------------------------------------------------------------ sidebar policy tree

    TreeView? _policyNavTree;
    TextBlock? _policyChevron;
    string _policyNavSignature = "";
    bool _policyNavOpen = true;
    bool _policyNavSyncing;
    readonly HashSet<string> _policyNavCollapsed = new();

    /// <summary>
    /// Expandable tree under "Policies" in the sidebar. It mirrors the tree in the Policies page (including changes
    /// that haven't been applied yet) and opens the folder or policy you click.
    /// </summary>
    void AddPolicyTreeNav()
    {
        if (!_nav.TryGetValue("policies", out var rb) || rb.Content is not DockPanel label) return;
        _policyChevron = new TextBlock { Text = "\uE70D", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        var toggle = new Button { Content = _policyChevron, Style = (Style)FindResource("NavTreeButton"), Padding = new Thickness(4, 2, 4, 2), ToolTip = "Show or hide the policy tree" };
        toggle.Click += (_, e) => { _policyNavOpen = !_policyNavOpen; UpdatePolicyNavVisibility(); e.Handled = true; };
        DockPanel.SetDock(toggle, Dock.Right);
        label.Children.Insert(0, toggle);

        _policyNavTree = new TreeView { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(30, 0, 0, 4), Focusable = false };
        ScrollViewer.SetHorizontalScrollBarVisibility(_policyNavTree, ScrollBarVisibility.Disabled);
        _policyNavTree.PreviewMouseWheel += (_, e) =>
        {
            // Let the sidebar scroll instead of the (non-scrolling) tree swallowing the wheel.
            e.Handled = true;
            var args = new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = _policyNavTree };
            (_policyNavTree.Parent as UIElement)?.RaiseEvent(args);
        };
        _policyNavTree.SelectedItemChanged += (_, e) =>
        {
            if (_policyNavSyncing || e.NewValue is not TreeViewItem { Tag: string id }) return;
            PoliciesPage.RequestSelect(id);
            Navigate("policies");
        };
        NavPanel.Children.Add(_policyNavTree);
        ServerContext.Changed += () => Dispatcher.BeginInvoke(() => { if (PoliciesPage.StagedNodes == null) RebuildPolicyNav(ServerContext.Snapshot?.Policies, null); });
        PoliciesPage.TreeShown += (nodes, selected) => Dispatcher.BeginInvoke(() => RebuildPolicyNav(nodes, selected));
        RebuildPolicyNav(ServerContext.Snapshot?.Policies, null);
        UpdatePolicyNavVisibility();
    }

    void UpdatePolicyNavVisibility()
    {
        if (_policyNavTree == null || _policyChevron == null) return;
        _policyNavTree.Visibility = _policyNavOpen && _policyNavTree.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _policyChevron.Text = _policyNavOpen ? "\uE70D" : "\uE76C";
    }

    void RebuildPolicyNav(IReadOnlyList<PolicyNode>? source, string? selectedId)
    {
        if (_policyNavTree == null) return;
        var nodes = source?.ToList() ?? new List<PolicyNode>();
        var sig = Json.Serialize(nodes.Select(n => new { n.Id, n.ParentId, n.Name, n.Kind, n.Order, n.InheritParent, n.InheritFromPolicyId, n.Enabled }));
        if (sig != _policyNavSignature)
        {
            _policyNavSignature = sig;
            _policyNavTree.Items.Clear();
            var style = (Style)FindResource("NavTreeItem");

            void Add(ItemsControl parent, string? parentId)
            {
                foreach (var n in nodes.Where(x => x.ParentId == parentId).OrderBy(x => x.IsPolicy ? 1 : 0).ThenBy(x => x.Order).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var glyph = n.IsPolicy ? "\uEA18" : PolicyTree.Inherits(nodes, n) ? "\uE8F7" : "\uE8B7";
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
                    var icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
                    if (n.IsPolicy) icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                    row.Children.Add(icon);
                    row.Children.Add(new TextBlock { Text = n.Name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 128, VerticalAlignment = VerticalAlignment.Center });
                    var id = n.Id;
                    if (n.IsPolicy && !n.Enabled) row.Opacity = 0.5;
                    var item = new TreeViewItem
                    {
                        Header = row, Tag = id, Style = style, IsExpanded = !_policyNavCollapsed.Contains(id),
                        ToolTip = $"{ServerStore.PolicyPathOf(nodes, n.Id)}  ({(n.IsPolicy ? "policy" : n.ParentId == null ? "folder" : "sub-folder")}{(string.IsNullOrEmpty(n.Code) ? "" : ", " + n.Code)})",
                    };
                    item.Expanded += (_, e) => { _policyNavCollapsed.Remove(id); e.Handled = true; };
                    item.Collapsed += (_, e) => { _policyNavCollapsed.Add(id); e.Handled = true; };
                    // Open on click of the name (also when it is already selected).
                    row.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        PoliciesPage.RequestSelect(id);
                        Navigate("policies");
                    };
                    parent.Items.Add(item);
                    Add(item, n.Id);
                }
            }
            Add(_policyNavTree, null);
        }
        if (selectedId != null || source != null)
        {
            _policyNavSyncing = true;
            foreach (var item in AllItems(_policyNavTree)) item.IsSelected = (string)item.Tag == selectedId;
            _policyNavSyncing = false;
        }
        UpdatePolicyNavVisibility();
    }

    static IEnumerable<TreeViewItem> AllItems(ItemsControl parent)
    {
        foreach (var i in parent.Items.OfType<TreeViewItem>())
        {
            yield return i;
            foreach (var c in AllItems(i)) yield return c;
        }
    }

    void AgentCounts_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => Navigate("clients");
    void StoragePanel_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => Navigate("settings");

    void ThemeToggle_Click(object sender, RoutedEventArgs e) => Ui.SetDarkMode(!Ui.IsDark);

    void RenderThemeToggle()
    {
        // Re-render the open page so colours chosen in code (status tones, charts) follow the theme too.
        if (_current != null && IsLoaded) _ = ShowPageAsync(_current);
        ThemeGlyph.Text = Ui.IsDark ? "\uE706" : "\uE708";
        ThemeText.Text = Ui.IsDark ? "Light mode" : "Dark mode";
    }

    public void Navigate(string key)
    {
        if (_nav.TryGetValue(key, out var rb)) rb.IsChecked = true;
    }

    async Task ShowPageAsync(string key)
    {
        if (!_pages.TryGetValue(key, out var page))
        {
            page = _factories[key]();
            _pages[key] = page;
        }
        _current = key;
        PageHost.Content = page;
        if (page is IPage p)
        {
            PageTitle.Text = p.Title;
            PageSubtitle.Text = p.Subtitle;
            try { await p.OnShownAsync(); }
            catch (Exception ex) { AuditLog.Error("UI", ex.Message); }
        }
    }

    public void SetBadge(string key, int count)
    {
        if (!_badges.TryGetValue(key, out var b)) return;
        b.badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        b.text.Text = count > 99 ? "99+" : count.ToString();
    }

    // ------------------------------------------------------------------ chrome helpers

    public void SetBusy(bool busy)
    {
        _busy = Math.Max(0, _busy + (busy ? 1 : -1));
        BusyBar.Visibility = _busy > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task<T> Busy<T>(Func<Task<T>> work)
    {
        SetBusy(true);
        try { return await work(); }
        finally { SetBusy(false); }
    }

    public async Task Busy(Func<Task> work)
    {
        SetBusy(true);
        try { await work(); }
        finally { SetBusy(false); }
    }

    public void ShowBanner(string tone, string text, string? buttonText = null, Action? onClick = null)
    {
        var (bg, fg, glyph) = tone switch
        {
            "danger" => ("DangerSoftBrush", "DangerBrush", ""),
            "warning" => ("WarningSoftBrush", "WarningBrush", ""),
            "success" => ("SuccessSoftBrush", "SuccessBrush", ""),
            _ => ("AccentSoftBrush", "AccentBrush", ""),
        };
        Banner.SetResourceReference(Border.BackgroundProperty, bg);
        Banner.SetResourceReference(Border.BorderBrushProperty, bg);
        BannerIcon.SetResourceReference(TextBlock.ForegroundProperty, fg);
        BannerIcon.Text = glyph;
        BannerText.Text = text;
        Banner.Visibility = Visibility.Visible;
        BannerButton.Visibility = buttonText != null ? Visibility.Visible : Visibility.Collapsed;
        BannerButton.Content = buttonText;
        _bannerAction = onClick;
    }

    Action? _bannerAction;
    bool _bannerWired;

    public void HideBanner() => Banner.Visibility = Visibility.Collapsed;

    /// <summary>Restarts the UI (optionally elevated) after a role change.</summary>
    public static void RestartApp(bool elevated)
    {
        var args = $"--after {Environment.ProcessId}";
        if (elevated && !SystemInfo.IsElevated)
        {
            if (SystemInfo.StartElevated(args, hidden: false) == null) return;
        }
        else
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppPaths.ExePath, args) { UseShellExecute = true });
        }
        Application.Current.Shutdown();
    }

    void OnAudit(AuditEntry e)
    {
        if (e.Level == AuditLevel.Debug) return;
        StatusText.Text = $"{e.Timestamp:HH:mm:ss}  {e.Category}: {e.Message}";
        StatusDot.SetResourceReference(Shape.FillProperty, e.Level switch
        {
            AuditLevel.Success => "SuccessBrush",
            AuditLevel.Warning => "WarningBrush",
            AuditLevel.Error => "DangerBrush",
            _ => "AccentBrush",
        });
    }

    // ------------------------------------------------------------------ start-up

    async Task StartAsync()
    {
        if (!_bannerWired)
        {
            BannerButton.Click += (_, _) => _bannerAction?.Invoke();
            UpdateNow.Click += async (_, _) => await InstallUpdateAsync();
            UpdateLater.Click += (_, _) =>
            {
                AppSettings.Current.SkippedVersion = _update?.Version;
                AppSettings.Current.Save();
                UpdateBanner.Visibility = Visibility.Collapsed;
            };
            _bannerWired = true;
        }
        StartThisPcPanel();
        EnsureTrayRunning();

        switch (Mode)
        {
            case AppMode.Setup:
                ModeText.Text = "Not set up yet";
                ModeDetail.Text = "Choose server, client or standalone.";
                ModeDot.Fill = Brushes.Orange;
                Navigate("setup");
                break;
            case AppMode.Standalone:
                ModeText.Text = "Standalone";
                ModeDetail.Text = "Installs and updates software on this PC.";
                Navigate("discover");
                break;
            case AppMode.Server:
                ModeText.Text = "Management server";
                ModeDetail.Text = $"https://{Environment.MachineName}:{ServerHost.LoadConfig().Port}";
                Navigate("dashboard");
                break;
            case AppMode.Client:
                ModeText.Text = "Managed client";
                ModeDetail.Text = "Connecting to agent…";
                Navigate("discover");
                break;
        }

        AuditLog.Info("Software Centre", $"{Branding.Current.ProductName} {SystemInfo.AppVersion} started ({Mode} mode) as {SystemInfo.CurrentUser}{(SystemInfo.IsElevated ? " [administrator]" : "")}.");
        StatusRight.Text = $"v{SystemInfo.AppVersion}  ·  {SystemInfo.CurrentUser}{(SystemInfo.IsElevated ? "  ·  Administrator" : "")}";

        _poll.Tick += async (_, _) => { await PollAsync(); await UpdateAgentLineAsync(); };
        _poll.Start();
        await CheckDependenciesAsync();
        await PollAsync();
        await CheckForAppUpdateAsync();
    }

    async Task CheckDependenciesAsync()
    {
        var s = await DependencyBootstrapper.CheckAsync();
        DepsText.Text = $"winget {(s.WingetAvailable ? s.WingetVersion ?? "✓" : "not installed")}\nChocolatey {(s.ChocolateyAvailable ? s.ChocolateyVersion ?? "✓" : "not installed")}";
        if (Mode is AppMode.Client or AppMode.Setup || !AppSettings.Current.CheckDependenciesOnStart) return;

        if (!s.WingetAvailable)
        {
            ShowBanner("warning", "winget (Windows Package Manager) is not available on this PC. It is the primary software source for Software Centre.",
                "Install winget", async () =>
                {
                    HideBanner();
                    var ok = await Busy(() => DependencyBootstrapper.EnsureWingetAsync());
                    if (!ok) ok = await Busy(() => ElevatedActions.InvokeAsync("bootstrap", "--winget"));
                    await CheckDependenciesAsync();
                });
        }
        else if (!s.ChocolateyAvailable)
        {
            ShowBanner("info", "Chocolatey is not installed. It is used as a secondary source for software that is not in winget.",
                "Install Chocolatey", async () =>
                {
                    HideBanner();
                    var extra = string.IsNullOrWhiteSpace(AppSettings.Current.ChocolateyInstallScript)
                        ? new[] { "--choco" } : new[] { "--choco", "--script", AppSettings.Current.ChocolateyInstallScript! };
                    await Busy(() => ElevatedActions.InvokeAsync("bootstrap", extra));
                    await CheckDependenciesAsync();
                });
        }
    }

    public Task RefreshDependenciesAsync() => CheckDependenciesAsync();

    async Task PollAsync()
    {
        if (Mode == AppMode.Server) await PollServerAsync();
        else if (Mode == AppMode.Client) await PollClientAsync();
    }

    async Task PollServerAsync()
    {
        var state = ServiceControl.Query(AppPaths.ServerServiceName);
        if (state != ServiceState.Running)
        {
            ModeDot.Fill = Brushes.OrangeRed;
            ShowBanner("danger", "The management server service is not running, so agents cannot check in.", "Start service",
                async () => { HideBanner(); await Busy(() => ElevatedActions.InvokeAsync("restart-server")); await PollAsync(); });
            return;
        }
        if (!AdminClient.KeyReadable)
        {
            ModeDot.Fill = Brushes.Orange;
            ShowBanner("warning", "The server console needs administrator rights to manage clients, lists and approvals.", "Restart as administrator", () =>
            {
                RestartApp(elevated: true);
            });
            return;
        }

        var ok = await ServerContext.RefreshAsync();
        ModeDot.Fill = ok ? new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)) : Brushes.OrangeRed;
        if (!ok)
        {
            ShowBanner("danger", $"Cannot talk to the local server service: {ServerContext.Error}");
            return;
        }

        var snap = ServerContext.Snapshot!;
        var pendingClients = snap.Clients.Count(c => c.Record.Status == ClientStatus.Pending);
        var pendingReviews = snap.Reviews.Count(r => r.Status == ReviewStatus.Pending);
        SetBadge("clients", pendingClients);
        SetBadge("review", pendingReviews);
        SetBadge("notifications", snap.UnreadNotifications);

        // Counts only: a list of names doesn't scale (the Computers page has the detail).
        var agents = snap.Clients.Where(c => c.Record.Status == ClientStatus.Approved && !c.IsServer).ToList();
        var online = agents.Count(c => c.Online) + snap.LinuxHosts.Count(h => h.Reachable);
        var offline = agents.Count(c => !c.Online) + snap.LinuxHosts.Count(h => !h.Reachable);
        AgentCounts.Visibility = Visibility.Visible;
        OnlineCount.Text = $"{online} online";
        OfflineCount.Text = $"{offline} offline";
        AgentCounts.ToolTip = "Computers online and offline (Windows agents and Linux computers). Click to open Computers.";

        // Space used on this server by the update cache and the local repository.
        StoragePanel.Visibility = Visibility.Visible;
        var cache = snap.Cache;
        if (cache != null)
        {
            var quota = cache.Settings.QuotaGb;
            CacheSizeText.Text = cache.Settings.Enabled ? $"{cache.TotalBytes / 1073741824.0:N1} / {quota} GB" : cache.TotalBytes > 0 ? $"off · {cache.TotalBytes / 1073741824.0:N1} GB" : "off";
            CacheSizeBar.Value = cache.Settings.Enabled ? Math.Min(100, cache.TotalBytes * 100.0 / Math.Max(1, cache.QuotaBytes)) : 0;
            CacheSizeBar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, cache.TotalBytes > cache.QuotaBytes * 0.9 ? "WarningBrush" : "AccentBrush");
            StoragePanel.ToolTip = $"Update cache: {cache.Folder}\n{cache.Packages.Count} cached version(s){(cache.LastScan != null ? $" · last scan {Ui.Relative(cache.LastScan)}" : "")}\nClick for the update cache settings.";
        }
        RepoSizeRow.Visibility = snap.RepositoryEnabled || snap.RepositoryBytes > 0 ? Visibility.Visible : Visibility.Collapsed;
        RepoSizeText.Text = $"{snap.RepositoryBytes / 1073741824.0:N1} GB";

        if (pendingClients > 0)
            ShowBanner("warning", $"{pendingClients} new agent(s) are waiting for approval.", "Review clients", () => Navigate("clients"));
        else if (pendingReviews > 0)
            ShowBanner("info", $"{pendingReviews} software request(s) from clients are waiting for review.", "Open review", () => Navigate("review"));
        else
            HideBanner();
    }

    async Task PollClientAsync()
    {
        var status = await ClientContext.RefreshAsync();
        if (status == null)
        {
            ModeDot.Fill = Brushes.OrangeRed;
            ModeDetail.Text = "Agent not running";
            ShowBanner("danger", "The Software Centre agent service is not running or not reachable on this computer. Requests cannot be sent to your administrator.",
                "Restart agent", async () => { HideBanner(); await Busy(() => ElevatedActions.InvokeAsync("restart-agent")); await PollAsync(); });
            return;
        }

        ModeDetail.Text = $"{status.AgentCode} · {status.PolicyPath ?? "Unassigned"}";
        SetBadge("requests", status.Requests.Count(r => r.Decision == SelfServiceDecision.PendingReview));
        if (status.Status == ClientStatus.Rejected)
        {
            ModeDot.Fill = Brushes.OrangeRed;
            ShowBanner("danger", "This computer was rejected by the management server administrator.");
        }
        else if (!status.ServerReachable)
        {
            ModeDot.Fill = Brushes.OrangeRed;
            ShowBanner("danger", $"The agent cannot reach the management server ({status.ServerUrl}). Last contact: {Ui.Relative(status.LastCheckIn)}. {status.LastError}");
        }
        else if (status.Status == ClientStatus.Pending)
        {
            ModeDot.Fill = Brushes.Orange;
            ShowBanner("warning", "This computer is registered and waiting for approval on the management server.");
        }
        else
        {
            ModeDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            if (status.Busy) ShowBanner("info", $"Your organisation is installing software: {status.CurrentActivity}");
            else HideBanner();
        }
    }
}

/// <summary>Server console state shared by the management pages.</summary>
public static class ServerContext
{
    static AdminClient? _client;
    public static AdminSnapshot? Snapshot { get; private set; }
    public static string? Error { get; private set; }
    public static event Action? Changed;

    /// <summary>Forget the cached connection (e.g. after the server certificate was restored).</summary>
    public static void Reset()
    {
        _client?.Dispose();
        _client = null;
    }

    public static async Task<bool> RefreshAsync()
    {
        _client ??= AdminClient.TryCreate();
        if (_client == null)
        {
            Error = "The server's admin key could not be read (run as administrator).";
            return false;
        }
        try
        {
            Snapshot = await _client.SnapshotAsync();
            Error = null;
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            return false;
        }
    }

    /// <summary>Runs an admin operation, reports errors, refreshes the snapshot.</summary>
    public static async Task<bool> RunAsync(Func<AdminClient, Task> op)
    {
        _client ??= AdminClient.TryCreate();
        if (_client == null)
        {
            Ui.Error("Server unavailable", "The server's admin key could not be read. Restart Software Centre as administrator.");
            return false;
        }
        try
        {
            await op(_client);
            await RefreshAsync();
            return true;
        }
        catch (Exception ex)
        {
            Ui.Error("The server rejected the change", ex.Message);
            return false;
        }
    }

    public static async Task<T?> GetAsync<T>(Func<AdminClient, Task<T>> op)
    {
        _client ??= AdminClient.TryCreate();
        if (_client == null) return default;
        try { return await op(_client); }
        catch (Exception ex) { Ui.Error("Server error", ex.Message); return default; }
    }
}

/// <summary>Managed-client state (from the local agent over the named pipe).</summary>
public static class ClientContext
{
    public static AgentStatus? Status { get; private set; }
    public static event Action? Changed;

    public static async Task<AgentStatus?> RefreshAsync()
    {
        var r = await Core.Agent.AgentPipe.StatusAsync();
        Status = r?.Status;
        Changed?.Invoke();
        return Status;
    }
}
