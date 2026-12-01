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

        var b = Branding.Current;
        Title = mode == AppMode.Server ? $"{b.ProductName} — Management Server" : b.ProductName;
        BrandName.Text = b.ShortName;
        BrandCompany.Text = b.CompanyName;
        LogoImage.Source = Ui.Logo();
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/SoftwareCentre;component/Assets/app.ico")); } catch { }

        BuildNavigation();
        AuditLog.EntryAdded += e => Dispatcher.BeginInvoke(() => OnAudit(e));
        JobRunner.BusyChanged += busy => Dispatcher.BeginInvoke(() => SetBusy(busy));

        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => _poll.Stop();
    }

    // ------------------------------------------------------------------ navigation

    void BuildNavigation()
    {
        Section("SOFTWARE");
        Nav("discover", "", Mode == AppMode.Client ? "Get software" : "Discover", () => new DiscoverPage());
        Nav("installed", "", "Installed", () => new InstalledPage());
        Nav("updates", "", "Updates", () => new UpdatesPage());
        if (Mode == AppMode.Client) Nav("requests", "", "My requests", () => new RequestsPage());

        if (Mode == AppMode.Server)
        {
            Section("MANAGEMENT");
            Nav("dashboard", "", "Dashboard", () => new DashboardPage());
            Nav("clients", "", "Clients", () => new ClientsPage());
            Nav("lists", "", "Software lists", () => new ListsPage());
            Nav("rules", "", "Assignment rules", () => new RulesPage());
            Nav("review", "", "Review", () => new ReviewPage());
            Nav("detect", "", "Detection & deploy", () => new DetectionPage());
            Nav("policy", "", "Agent policy", () => new PolicyPage());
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
            _bannerWired = true;
        }

        switch (Mode)
        {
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

        _poll.Tick += async (_, _) => await PollAsync();
        _poll.Start();
        await CheckDependenciesAsync();
        await PollAsync();
    }

    async Task CheckDependenciesAsync()
    {
        var s = await DependencyBootstrapper.CheckAsync();
        DepsText.Text = $"winget {(s.WingetAvailable ? s.WingetVersion ?? "✓" : "not installed")}\nChocolatey {(s.ChocolateyAvailable ? s.ChocolateyVersion ?? "✓" : "not installed")}";
        if (Mode == AppMode.Client || !AppSettings.Current.CheckDependenciesOnStart) return;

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
        var unreachable = snap.Clients.Where(c => c.Record.Status == ClientStatus.Approved && !c.Online).ToList();
        SetBadge("clients", pendingClients);
        SetBadge("review", pendingReviews);

        if (unreachable.Count > 0)
            ShowBanner("danger", $"{unreachable.Count} managed agent(s) are not reachable: {string.Join(", ", unreachable.Take(6).Select(c => c.Hostname))}{(unreachable.Count > 6 ? "…" : "")}.",
                "View clients", () => Navigate("clients"));
        else if (pendingClients > 0)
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

        ModeDetail.Text = status.ServerUrl ?? "No server configured";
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
