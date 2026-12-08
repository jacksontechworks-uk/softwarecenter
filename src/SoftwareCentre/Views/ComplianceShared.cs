using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>
/// Compliance state for the console (Compliance Policies, assessments, rollouts, exceptions, emergency suspensions),
/// polled from the server every 15 seconds while the console is open.
/// </summary>
public static class ComplianceContext
{
    public static ComplianceSnapshot? Snapshot { get; private set; }
    public static event Action? Changed;
    static DispatcherTimer? _timer;
    static bool _polling;

    public static void Start()
    {
        if (_timer != null) return;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync();
    }

    public static async Task RefreshAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            using var client = AdminClient.TryCreate();
            if (client == null) return;
            Snapshot = await client.ComplianceAsync();
            Changed?.Invoke();
        }
        catch { }
        finally { _polling = false; }
    }

    /// <summary>Runs a change, reports errors, then refreshes both the server and the compliance snapshots.</summary>
    public static async Task<bool> RunAsync(Func<AdminClient, Task> op)
    {
        var ok = await ServerContext.RunAsync(op);
        await RefreshAsync();
        return ok;
    }

    public static IReadOnlyList<CompliancePolicy> Policies => Snapshot?.Policies ?? new List<CompliancePolicy>();
    public static CompliancePolicy? Policy(string? id) => id == null ? null : Snapshot?.Policies.FirstOrDefault(p => p.Id == id);
    public static PolicyAssessment? Assessment(string? id) => id == null ? null : Snapshot?.Assessments.FirstOrDefault(a => a.PolicyId == id);
    public static List<EmergencySuspension> ActiveSuspensions => Snapshot?.Suspensions.Where(s => s.IsActive).ToList() ?? new();

    /// <summary>The Compliance Policy controlling a placement (nearest assignment up the tree), if any.</summary>
    public static (CompliancePolicy? Policy, PolicyNode? AssignedAt) Effective(IReadOnlyList<PolicyNode> nodes, string? nodeId, bool linux)
    {
        var r = ComplianceEngine.Resolve(nodes, nodeId, linux);
        if (r.CompliancePolicyId == null) return (null, null);
        return (Policy(r.CompliancePolicyId), nodes.FirstOrDefault(n => n.Id == r.AssigningPolicyId));
    }

    /// <summary>The compliance assessment of one computer (from whichever policy assesses it).</summary>
    public static EndpointAssessment? Endpoint(string endpointId) =>
        Snapshot?.Assessments.SelectMany(a => a.Endpoints).FirstOrDefault(e => e.EndpointId == endpointId);

    // ------------------------------------------------------------------ wording and colours (shared so every view agrees)

    public static string StatusText(ComplianceStatus s) => s switch
    {
        ComplianceStatus.Compliant => "Compliant",
        ComplianceStatus.Pending => "Pending",
        ComplianceStatus.NonCompliant => "Non-compliant",
        ComplianceStatus.Unknown => "Unknown",
        ComplianceStatus.Exempt => "Exempt",
        _ => "Not evaluated",
    };

    public static string StatusTone(ComplianceStatus s) => s switch
    {
        ComplianceStatus.Compliant => "success",
        ComplianceStatus.Pending => "warning",
        ComplianceStatus.NonCompliant => "danger",
        ComplianceStatus.Exempt => "info",
        _ => "neutral",
    };

    /// <summary>Icons: tick, clock, cross, question mark, shield-off, dash. Shape plus colour, so it doesn't rely on colour alone.</summary>
    public static string StatusGlyph(ComplianceStatus s) => s switch
    {
        ComplianceStatus.Compliant => "",
        ComplianceStatus.Pending => "",
        ComplianceStatus.NonCompliant => "",
        ComplianceStatus.Unknown => "",
        ComplianceStatus.Exempt => "",
        _ => "",
    };

    public static string ModeText(EnforcementMode m) => m switch
    {
        EnforcementMode.Automatic => "Automatic Enforcement",
        EnforcementMode.Suspended => "Temporarily Suspended",
        _ => "Audit Only",
    };

    public static string ModeTone(EnforcementMode m) => m switch
    {
        EnforcementMode.Automatic => "success",
        EnforcementMode.Suspended => "warning",
        _ => "info",
    };

    public static string RolloutText(RolloutState s) => s switch
    {
        RolloutState.AwaitingApproval => "Awaiting approval",
        RolloutState.WaitingForRing => "Waiting for ring",
        RolloutState.AwaitingPromotion => "Awaiting promotion",
        _ => s.ToString(),
    };

    public static string RolloutTone(RolloutState s) => s switch
    {
        RolloutState.Completed => "success",
        RolloutState.Failed => "danger",
        RolloutState.Paused or RolloutState.AwaitingApproval or RolloutState.AwaitingPromotion => "warning",
        RolloutState.Deploying or RolloutState.Observing => "info",
        _ => "neutral",
    };

    public static string Percent(double? p) => p == null ? "—" : $"{p:0.#}%";
}

/// <summary>An item for combo boxes and lists: what's shown, an id, and anything else needed.</summary>
public sealed record Pick(string Label, string? Id, object? Item = null)
{
    public override string ToString() => Label;
}

/// <summary>Small builders for code-built compliance views.</summary>
public static class CUi
{
    public static TextBlock Text(string text, double size = 13, bool bold = false, string? brush = null, bool wrap = true, Thickness? margin = null)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = margin ?? new Thickness(0) };
        if (!wrap) t.TextTrimming = TextTrimming.CharacterEllipsis;
        if (bold) t.FontWeight = FontWeights.SemiBold;
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    public static TextBlock Muted(string text, double size = 12, Thickness? margin = null) => Text(text, size, brush: "TextSecondaryBrush", margin: margin);

    public static TextBlock Heading(string text, Thickness? margin = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0, 14, 0, 6) };
        t.SetResourceReference(FrameworkElement.StyleProperty, "H3");
        return t;
    }

    public static (string Soft, string Strong) ToneKeys(string tone) => tone switch
    {
        "success" => ("SuccessSoftBrush", "SuccessBrush"),
        "warning" => ("WarningSoftBrush", "WarningBrush"),
        "danger" => ("DangerSoftBrush", "DangerBrush"),
        "info" or "accent" => ("AccentSoftBrush", "AccentBrush"),
        _ => ("NeutralSoftBrush", "TextSecondaryBrush"),
    };

    public static Border Badge(string text, string tone, string? glyph = null, string? tip = null)
    {
        var (soft, strong) = ToneKeys(tone);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph != null)
        {
            var g = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10.5, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            g.SetResourceReference(TextBlock.ForegroundProperty, strong);
            panel.Children.Add(g);
        }
        var t = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, strong);
        panel.Children.Add(t);
        var b = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 2), Child = panel, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip };
        b.SetResourceReference(Border.BackgroundProperty, soft);
        return b;
    }

    public static TextBlock Glyph(string glyph, string tone, double size = 14)
    {
        var t = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, ToneKeys(tone).Strong);
        return t;
    }

    public static Button Button(string text, Action onClick, string? style = null, string? tip = null, Thickness? margin = null)
    {
        var b = new Button { Content = text, Margin = margin ?? new Thickness(0, 0, 8, 0), ToolTip = tip, Padding = new Thickness(12, 5, 12, 5) };
        if (style != null) b.SetResourceReference(FrameworkElement.StyleProperty, style);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static Button Button(string text, Func<Task> onClick, string? style = null, string? tip = null, Thickness? margin = null)
    {
        var b = new Button { Content = text, Margin = margin ?? new Thickness(0, 0, 8, 0), ToolTip = tip, Padding = new Thickness(12, 5, 12, 5) };
        if (style != null) b.SetResourceReference(FrameworkElement.StyleProperty, style);
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await onClick(); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    public static Border Box(UIElement child, string? background = null, Thickness? margin = null, Thickness? padding = null)
    {
        var b = new Border { Child = child, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = padding ?? new Thickness(14, 12, 14, 12), Margin = margin ?? new Thickness(0, 0, 0, 10) };
        b.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        if (background != null) b.SetResourceReference(Border.BackgroundProperty, background);
        return b;
    }

    /// <summary>A coloured notice (e.g. the lock banner on a compliance-controlled Operating Policy).</summary>
    public static Border Notice(string tone, string glyph, UIElement content, Thickness? margin = null)
    {
        var (soft, strong) = ToneKeys(tone);
        var dock = new DockPanel();
        var g = Glyph(glyph, tone, 15);
        g.Margin = new Thickness(0, 1, 10, 0);
        g.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(g, Dock.Left);
        dock.Children.Add(g);
        dock.Children.Add(content);
        var b = new Border { Child = dock, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 9, 12, 9), Margin = margin ?? new Thickness(0, 10, 0, 0) };
        b.SetResourceReference(Border.BackgroundProperty, soft);
        _ = strong;
        return b;
    }

    public static StackPanel Row(params UIElement[] children)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var c in children) p.Children.Add(c);
        return p;
    }

    /// <summary>Label + control row used in forms.</summary>
    public static DockPanel Field(string label, UIElement control, string? help = null, double labelWidth = 190)
    {
        var d = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var l = new TextBlock { Text = label, Width = labelWidth, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        l.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        DockPanel.SetDock(l, Dock.Left);
        d.Children.Add(l);
        var right = new StackPanel();
        right.Children.Add(control);
        if (help != null) right.Children.Add(Muted(help, 11.5, new Thickness(0, 3, 0, 0)));
        d.Children.Add(right);
        return d;
    }

    public static DataGrid Grid(params (string Header, string Path, double Width)[] columns)
    {
        var g = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, RowHeight = 30, SelectionMode = DataGridSelectionMode.Extended, HeadersVisibility = DataGridHeadersVisibility.Column };
        foreach (var (h, p, w) in columns)
            g.Columns.Add(new DataGridTextColumn
            {
                Header = h, Binding = new Binding(p), Width = w <= 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(w),
            });
        return g;
    }

    public static TextBox Input(string? text = null, double width = 0, bool multiline = false)
    {
        var t = new TextBox { Text = text ?? "" };
        if (width > 0) { t.Width = width; t.HorizontalAlignment = HorizontalAlignment.Left; }
        if (multiline) { t.AcceptsReturn = true; t.TextWrapping = TextWrapping.Wrap; t.MinHeight = 60; t.VerticalContentAlignment = VerticalAlignment.Top; }
        return t;
    }

    public static ComboBox Combo(IEnumerable<string> items, int selected = 0, double width = 320)
    {
        var c = new ComboBox { Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var i in items) c.Items.Add(i);
        c.SelectedIndex = c.Items.Count == 0 ? -1 : Math.Clamp(selected, 0, c.Items.Count - 1);
        return c;
    }

    /// <summary>A number box: returns the parsed value or the fallback.</summary>
    public static TextBox Number(double value, double width = 80) => new() { Text = value.ToString("0.##"), Width = width, HorizontalAlignment = HorizontalAlignment.Left };
    public static double Num(TextBox t, double fallback) => double.TryParse(t.Text.Trim(), out var v) ? v : fallback;

    public static Window? Owner => Application.Current?.MainWindow is { IsLoaded: true } w ? w : null;

    /// <summary>A resizable window for larger compliance views.</summary>
    public static Window Window(string title, FrameworkElement content, double width = 1000, double height = 680)
    {
        var w = new Window
        {
            Title = title, Width = width, Height = height, Owner = Owner, WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Content = content, FontSize = 13, UseLayoutRounding = true,
        };
        w.SetResourceReference(System.Windows.Window.BackgroundProperty, "SurfaceBrush");
        w.SetResourceReference(System.Windows.Window.ForegroundProperty, "TextBrush");
        w.SetResourceReference(System.Windows.Window.FontFamilyProperty, "UiFont");
        return w;
    }

    public static void ExportCsv(string fileName, string header, IEnumerable<string> lines)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV file|*.csv", FileName = fileName };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, header + "\r\n" + string.Join("\r\n", lines) + "\r\n", System.Text.Encoding.UTF8);
        Core.AuditLog.Info("Compliance", $"Exported {fileName} to {dlg.FileName}.");
    }

    public static string Csv(object? v) => "\"" + (v?.ToString() ?? "").Replace("\"", "\"\"") + "\"";
}

// ====================================================================== emergency stop

/// <summary>
/// The Emergency Stop: suspends deployments immediately for a chosen scope (the whole estate by default). A reason is
/// mandatory. Active suspensions survive restarts, show a red banner on every page, and are lifted only with Resume.
/// </summary>
public sealed class EmergencyStopDialog : DialogShell
{
    readonly ComboBox _scope = CUi.Combo(new[]
    {
        "Entire managed estate", "All Windows computers", "All Linux computers", "A Compliance Policy", "An Operating Policy",
        "A folder", "A deployment ring", "An application", "A specific application version",
    }, 0, 360);
    readonly ComboBox _target = new() { Width = 360, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Label" };
    readonly ComboBox _ring = new() { Width = 360, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Label" };
    readonly ComboBox _app = new() { Width = 360, HorizontalAlignment = HorizontalAlignment.Left, IsEditable = true, DisplayMemberPath = "Label" };
    readonly TextBox _version = CUi.Input(width: 200);
    readonly TextBox _reason = CUi.Input(multiline: true);
    readonly TextBox _incident = CUi.Input(width: 200);
    readonly ComboBox _review = CUi.Combo(new[] { "No review reminder", "In 1 hour", "In 4 hours", "In 24 hours", "In 3 days" }, 2, 200);
    readonly TextBlock _impact = CUi.Muted("", 12);
    readonly FrameworkElement _targetRow, _ringRow, _appRow, _versionRow;
    readonly TextBlock _error = CUi.Text("", 12, brush: "DangerBrush");

    sealed record Choice(string Label, string Id, string? Extra = null);

    public EmergencyStopDialog(Window? owner) : base(owner, "Emergency Stop", 620)
    {
        AddHeading("Stop deployments now");
        AddText("Holds new installs, updates, removals, restarts and rollout progress for the scope you choose, including manual deployments. " +
                "Running Linux tasks are allowed to finish (stopping a package manager midway can damage a computer); Windows agents revalidate before " +
                "each job. Inventory, check-ins and compliance assessment carry on. Nothing is uninstalled or reversed.");
        Body.Children.Add(CUi.Field("Suspend", _scope));
        _targetRow = CUi.Field("Which one", _target);
        _ringRow = CUi.Field("Ring", _ring);
        _appRow = CUi.Field("Application", _app, "Pick from the software in your policies and rollouts, or type a package key such as winget:google.chrome");
        _versionRow = CUi.Field("Version", _version);
        foreach (var r in new[] { _targetRow, _ringRow, _appRow, _versionRow }) Body.Children.Add(r);
        Body.Children.Add(CUi.Field("Reason (required)", _reason, "Recorded in the audit log, shown in the banner and sent in the notification."));
        Body.Children.Add(CUi.Field("Incident or ticket", _incident));
        Body.Children.Add(CUi.Field("Review reminder", _review, "A notification reminds administrators to review the suspension (it never resumes on its own)."));
        Body.Children.Add(CUi.Box(_impact, "SurfaceAltBrush", new Thickness(0, 4, 0, 6)));
        Body.Children.Add(_error);

        _scope.SelectionChanged += (_, _) => { Fill(); _ = PreviewAsync(); };
        _target.SelectionChanged += (_, _) => { FillRings(); _ = PreviewAsync(); };
        _ring.SelectionChanged += (_, _) => _ = PreviewAsync();
        _app.LostFocus += (_, _) => _ = PreviewAsync();

        AddCancel();
        AddButton("Stop deployments", true, async () => await ConfirmAsync(), danger: true);
        Fill();
        Loaded += (_, _) => { _reason.Focus(); _ = PreviewAsync(); };
    }

    void Fill()
    {
        var scope = (SuspensionScope)_scope.SelectedIndex;
        var snap = ServerContext.Snapshot;
        _target.Items.Clear();
        IEnumerable<Choice> items = scope switch
        {
            SuspensionScope.CompliancePolicy or SuspensionScope.Ring => ComplianceContext.Policies.Select(p => new Choice($"{p.Name} ({p.Code})", p.Id)),
            SuspensionScope.OperatingPolicy => snap?.Policies.Where(n => n.IsPolicy).Select(n => new Choice($"{n.Name} ({(n.IsLinux ? "Linux" : "Windows")})", n.Id)) ?? Enumerable.Empty<Choice>(),
            SuspensionScope.Folder => snap?.Policies.Where(n => !n.IsPolicy).Select(n => new Choice(n.Name, n.Id)) ?? Enumerable.Empty<Choice>(),
            _ => Enumerable.Empty<Choice>(),
        };
        foreach (var c in items.OrderBy(c => c.Label)) _target.Items.Add(c);
        if (_target.Items.Count > 0) _target.SelectedIndex = 0;

        if (_app.Items.Count == 0)
        {
            var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in ComplianceContext.Snapshot?.Rollouts ?? new()) apps[r.AppKey] = r.AppName;
            foreach (var n in snap?.Policies ?? new())
                foreach (var i in n.Items) apps.TryAdd(i.Key, i.DisplayName);
            foreach (var (key, name) in apps.OrderBy(a => a.Value)) _app.Items.Add(new Choice($"{name}  ({key})", key, name));
        }

        _targetRow.Visibility = scope is SuspensionScope.CompliancePolicy or SuspensionScope.OperatingPolicy or SuspensionScope.Folder or SuspensionScope.Ring ? Visibility.Visible : Visibility.Collapsed;
        _ringRow.Visibility = scope == SuspensionScope.Ring ? Visibility.Visible : Visibility.Collapsed;
        _appRow.Visibility = scope is SuspensionScope.Application or SuspensionScope.ApplicationVersion ? Visibility.Visible : Visibility.Collapsed;
        _versionRow.Visibility = scope == SuspensionScope.ApplicationVersion ? Visibility.Visible : Visibility.Collapsed;
        FillRings();
    }

    void FillRings()
    {
        _ring.Items.Clear();
        if ((SuspensionScope)_scope.SelectedIndex != SuspensionScope.Ring || _target.SelectedItem is not Choice c) return;
        foreach (var r in ComplianceContext.Policy(c.Id)?.Rings ?? new()) _ring.Items.Add(new Choice(r.Name, r.Id));
        if (_ring.Items.Count > 0) _ring.SelectedIndex = 0;
    }

    EmergencySuspension Build()
    {
        var scope = (SuspensionScope)_scope.SelectedIndex;
        var s = new EmergencySuspension { Scope = scope, Reason = _reason.Text.Trim(), Incident = string.IsNullOrWhiteSpace(_incident.Text) ? null : _incident.Text.Trim() };
        if (_target.SelectedItem is Choice t && _targetRow.Visibility == Visibility.Visible) { s.TargetId = t.Id; s.TargetName = t.Label; }
        if (scope == SuspensionScope.Ring && _ring.SelectedItem is Choice r) { s.RingId = r.Id; s.TargetName = $"{r.Label} of {s.TargetName}"; }
        if (scope is SuspensionScope.Application or SuspensionScope.ApplicationVersion)
        {
            if (_app.SelectedItem is Choice a) { s.AppKey = a.Id; s.TargetName = a.Extra; }
            else if (!string.IsNullOrWhiteSpace(_app.Text)) { s.AppKey = _app.Text.Trim().ToLowerInvariant(); s.TargetName = _app.Text.Trim(); }
            if (scope == SuspensionScope.ApplicationVersion) s.Version = _version.Text.Trim();
        }
        s.ReviewAt = _review.SelectedIndex switch
        {
            1 => DateTimeOffset.Now.AddHours(1), 2 => DateTimeOffset.Now.AddHours(4), 3 => DateTimeOffset.Now.AddHours(24), 4 => DateTimeOffset.Now.AddDays(3), _ => null,
        };
        return s;
    }

    async Task PreviewAsync()
    {
        var s = Build();
        if (s.Reason.Length == 0) s.Reason = "preview";
        var impact = await ServerContext.GetAsync(c => c.SuspensionImpactAsync(s));
        if (impact == null) { _impact.Text = "Impact: couldn't be worked out."; return; }
        _impact.Text = $"Affects {impact.Endpoints} computer(s) ({impact.Windows} Windows, {impact.Linux} Linux)" +
                       (impact.CompliancePolicies.Count > 0 ? $"\nCompliance Policies: {string.Join(", ", impact.CompliancePolicies.Take(8))}" : "") +
                       (impact.OperatingPolicies.Count > 0 ? $"\nOperating Policies: {string.Join(", ", impact.OperatingPolicies.Take(8))}{(impact.OperatingPolicies.Count > 8 ? "…" : "")}" : "") +
                       $"\n{impact.QueuedJobs} queued job(s) will be held." +
                       (impact.Running > 0 ? $"\n{impact.Running} task(s) running now will be allowed to finish safely: {string.Join(", ", impact.RunningNames.Take(5))}" : "");
    }

    async Task ConfirmAsync()
    {
        var s = Build();
        _error.Text = s.Reason.Length == 0 ? "Enter the reason for the suspension." : "";
        if (_error.Text.Length > 0) return;
        if (!Ui.Confirm("Emergency Stop", $"Suspend deployments for: {s.Describe}?\n\nReason: {s.Reason}\n\nDeployments stay suspended until an administrator resumes them.", "Stop deployments", danger: true)) return;
        if (await ComplianceContext.RunAsync(c => c.SuspendDeploymentsAsync(s))) DialogResult = true;
    }

    public static async Task ShowAsync()
    {
        await ComplianceContext.RefreshAsync();
        new EmergencyStopDialog(CUi.Owner).ShowDialog();
        MainWindow.Current?.Activity?.Show();
    }
}

/// <summary>Controlled resume: shows what will restart, optionally with reduced concurrency for a while.</summary>
public sealed class ResumeDialog : DialogShell
{
    readonly EmergencySuspension _s;
    readonly TextBox _note = CUi.Input(multiline: true);
    readonly CheckBox _reduce = new() { Content = "Resume gradually: limit concurrent deployments", IsChecked = true };
    readonly TextBox _concurrency = CUi.Number(2, 60);
    readonly TextBox _hours = CUi.Number(4, 60);

    public ResumeDialog(Window? owner, EmergencySuspension s, SuspensionImpact? impact) : base(owner, "Resume deployments", 600)
    {
        _s = s;
        AddHeading($"Resume: {s.Describe}");
        AddText($"Suspended {s.At:ddd d MMM HH:mm} by {s.By}. Reason: {s.Reason}{(s.Incident != null ? $" (incident {s.Incident})" : "")}.", muted: false);
        var overlapping = ComplianceContext.ActiveSuspensions.Where(x => x.Id != s.Id).ToList();
        if (overlapping.Count > 0)
            Body.Children.Add(CUi.Notice("warning", "", CUi.Text($"Other suspensions stay in force: {string.Join("; ", overlapping.Select(x => x.Describe))}. Computers they cover stay suspended.", 12), new Thickness(0, 0, 0, 10)));
        if (impact != null)
            AddText($"When resumed: {impact.QueuedJobs} held job(s) and any due rollouts can run again on {impact.Endpoints} computer(s), subject to " +
                    "maintenance windows, ring rules and each Compliance Policy's mode. Expired deadlines may make several updates due at once.");
        var row = CUi.Row(_reduce);
        Body.Children.Add(row);
        Body.Children.Add(CUi.Row(CUi.Muted("At most ", 12.5), _concurrency, CUi.Muted(" computers at a time for ", 12.5), _hours, CUi.Muted(" hours", 12.5)));
        Body.Children.Add(CUi.Field("Resume note", _note, "Why it's safe to resume (recorded in the audit log)."));
        AddCancel();
        AddButton("Resume deployments", true, async () => await ResumeAsync());
    }

    async Task ResumeAsync()
    {
        if (string.IsNullOrWhiteSpace(_note.Text) && !Ui.Confirm("Resume", "Resume without a note?", "Resume")) return;
        var req = new ResumeRequest
        {
            Note = _note.Text.Trim(), ReducedConcurrency = _reduce.IsChecked == true ? (int)Math.Max(1, CUi.Num(_concurrency, 2)) : null,
            Hours = (int)Math.Clamp(CUi.Num(_hours, 4), 1, 72),
        };
        if (await ComplianceContext.RunAsync(c => c.ResumeDeploymentsAsync(_s.Id, req))) DialogResult = true;
    }

    public static async Task ShowAsync(EmergencySuspension s)
    {
        var impact = await ServerContext.GetAsync(c => c.SuspensionImpactAsync(s));
        new ResumeDialog(CUi.Owner, s, impact).ShowDialog();
    }
}

/// <summary>Active and recent emergency suspensions with agent acknowledgements.</summary>
public sealed class SuspensionsView : DockPanel
{
    readonly StackPanel _list = new();
    readonly DataGrid _acks = CUi.Grid(("Computer", "Name", 200), ("Acknowledgement", "State", 0), ("Sent", "SentText", 130), ("Confirmed", "AckText", 130), ("Agent", "AgentVersion", 90));

    sealed record AckRow(string Name, string State, string SentText, string AckText, string? AgentVersion);

    public SuspensionsView()
    {
        Margin = new Thickness(20);
        var top = CUi.Row(CUi.Button("Emergency Stop…", async () => { await EmergencyStopDialog.ShowAsync(); Render(); }, "DangerButton"),
                          CUi.Button("Refresh", async () => { await ComplianceContext.RefreshAsync(); Render(); }));
        top.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(top, Dock.Top);
        Children.Add(top);
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var ackHead = CUi.Heading("Agent acknowledgements (restrictions confirmed by Windows agents)");
        Grid.SetRow(ackHead, 1);
        grid.Children.Add(ackHead);
        Grid.SetRow(_acks, 2);
        grid.Children.Add(_acks);
        Children.Add(grid);
        ComplianceContext.Changed += Render;
        Unloaded += (_, _) => ComplianceContext.Changed -= Render;
        Render();
    }

    void Render()
    {
        _list.Children.Clear();
        var all = ComplianceContext.Snapshot?.Suspensions.OrderByDescending(s => s.IsActive).ThenByDescending(s => s.At).Take(40).ToList() ?? new();
        if (all.Count == 0) _list.Children.Add(CUi.Muted("No emergency suspensions have been used."));
        foreach (var s in all)
        {
            var dock = new DockPanel();
            if (s.IsActive)
            {
                var resume = CUi.Button("Resume…", async () => { await ResumeDialog.ShowAsync(s); Render(); }, "PrimaryButton", margin: new Thickness(10, 0, 0, 0));
                resume.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(resume, Dock.Right);
                dock.Children.Add(resume);
            }
            var info = new StackPanel();
            info.Children.Add(CUi.Row(CUi.Badge(s.IsActive ? "ACTIVE" : "Resumed", s.IsActive ? "danger" : "neutral"), CUi.Text($"{s.Describe}  ·  {s.Id}", 13, true)));
            info.Children.Add(CUi.Muted($"Suspended {s.At:ddd d MMM HH:mm} by {s.By}. Reason: {s.Reason}{(s.Incident != null ? $" · incident {s.Incident}" : "")}" +
                                        (s.ReviewAt != null && s.IsActive ? $" · review {s.ReviewAt:ddd d MMM HH:mm}" : "") +
                                        (!s.IsActive ? $"\nResumed {s.ResumedAt:ddd d MMM HH:mm} by {s.ResumedBy}{(string.IsNullOrEmpty(s.ResumeNote) ? "" : $": {s.ResumeNote}")}" : ""), 12, new Thickness(0, 4, 0, 0)));
            dock.Children.Add(info);
            _list.Children.Add(CUi.Box(dock, s.IsActive ? "DangerSoftBrush" : null));
        }
        _acks.ItemsSource = (ComplianceContext.Snapshot?.Acks ?? new()).Select(a => new AckRow(a.Name, a.State,
            a.SentAt is { } sent ? Ui.Relative(sent) : "—", a.AckAt is { } ack ? Ui.Relative(ack) : "—", a.AgentVersion)).ToList();
    }

    public static void Open() => CUi.Window("Emergency suspensions", new SuspensionsView(), 980, 640).Show();
}

/// <summary>
/// The persistent red banner and the Emergency Stop button: shown on every page of the server console while any
/// suspension is active (not dismissible), with Resume and details.
/// </summary>
public sealed class EmergencyControls
{
    readonly Border _banner;
    readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White };
    readonly Button _stop;

    public EmergencyControls(Panel bannerHost, Panel buttonHost)
    {
        var details = new Button { Content = "Details", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        details.Click += (_, _) => SuspensionsView.Open();
        var resume = new Button { Content = "Resume…", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 4) };
        resume.Click += async (_, _) =>
        {
            var active = ComplianceContext.ActiveSuspensions;
            if (active.Count == 1) await ResumeDialog.ShowAsync(active[0]);
            else SuspensionsView.Open();
        };
        var buttons = CUi.Row(details, resume);
        DockPanel.SetDock(buttons, Dock.Right);
        var icon = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 16, Foreground = Brushes.White, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var dock = new DockPanel();
        dock.Children.Add(buttons);
        dock.Children.Add(icon);
        dock.Children.Add(_text);
        _banner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 14, 0, 0), Child = dock, Visibility = Visibility.Collapsed,
        };
        bannerHost.Children.Insert(0, _banner);

        _stop = new Button { Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(10, 2, 10, 2), ToolTip = "Emergency Stop: suspend deployments immediately (estate-wide or for a chosen scope)" };
        _stop.SetResourceReference(FrameworkElement.StyleProperty, "DangerButton");
        _stop.Content = CUi.Row(new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center },
                                new TextBlock { Text = "Emergency Stop", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        _stop.Click += async (_, _) => await EmergencyStopDialog.ShowAsync();
        buttonHost.Children.Insert(0, _stop);

        ComplianceContext.Changed += Render;
        ComplianceContext.Start();
        Render();
    }

    void Render()
    {
        var active = ComplianceContext.ActiveSuspensions;
        _banner.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (active.Count == 0) return;
        var first = active.OrderBy(s => s.At).First();
        _text.Inlines.Clear();
        _text.Inlines.Add(new System.Windows.Documents.Run("DEPLOYMENTS SUSPENDED  ") { FontWeight = FontWeights.Bold });
        _text.Inlines.Add(new System.Windows.Documents.Run(active.Count == 1
            ? $"{first.Describe} · since {first.At:ddd HH:mm} by {first.By} · {first.Reason}"
            : $"{active.Count} suspensions active: {string.Join("; ", active.Select(s => s.Describe))}"));
        var acks = ComplianceContext.Snapshot?.Acks ?? new();
        var awaiting = acks.Count(a => a.State.StartsWith("Awaiting", StringComparison.Ordinal));
        if (awaiting > 0) _text.Inlines.Add(new System.Windows.Documents.Run($"  ·  {awaiting} agent(s) yet to acknowledge") { FontSize = 11.5 });
    }
}
