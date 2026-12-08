using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using SoftwareCentre.Core.Compliance;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Views;

/// <summary>
/// The Compliance Policy wizard: ten steps from organisational requirements to assignment, ending with a read-only
/// simulation (the production engine on a copy of the data) before anything is saved. New policies default to Audit Only.
/// </summary>
public sealed class ComplianceWizard : Window
{
    static readonly string[] Steps =
    {
        "Policy information", "Organisational requirements", "Application scope", "Enforcement mode", "Deployment rings",
        "Maintenance windows", "Failure protection", "Availability and exceptions", "Assign to Operating Policies", "Simulation and review",
    };

    readonly CompliancePolicy _p;
    readonly bool _isNew;
    readonly HashSet<string> _assign;
    readonly List<PolicyNode> _nodes;
    readonly ListBox _stepList = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Width = 230 };
    readonly ContentControl _page = new() { Focusable = false };
    readonly Button _back = new() { Content = "Back", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
    readonly Button _next = new() { Content = "Next", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
    readonly Button _save = new() { Content = "Save", MinWidth = 110, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly List<Func<string?>> _commit = new();
    int _step;
    ComplianceEngine.SimulationResult? _simulation;
    string? _simulatedFingerprint;
    bool _confirmAutomatic;

    public string? SavedId { get; private set; }

    ComplianceWizard(CompliancePolicy policy, bool isNew, IEnumerable<string> assigned)
    {
        _p = policy;
        _isNew = isNew;
        _assign = assigned.ToHashSet();
        _nodes = ServerContext.Snapshot?.Policies ?? new();
        Title = isNew ? "New Compliance Policy" : $"Edit Compliance Policy — {policy.Name}";
        Width = 1080;
        Height = 760;
        MinWidth = 900;
        MinHeight = 600;
        Owner = CUi.Owner;
        WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 13;
        UseLayoutRounding = true;

        for (var i = 0; i < Steps.Length; i++) _stepList.Items.Add($"{i + 1}.  {Steps[i]}");
        _stepList.SelectionChanged += (_, _) =>
        {
            if (_stepList.SelectedIndex >= 0 && _stepList.SelectedIndex != _step && Commit()) Go(_stepList.SelectedIndex);
            else _stepList.SelectedIndex = _step;
        };
        _back.Click += (_, _) => { if (Commit()) Go(_step - 1); };
        _next.Click += (_, _) => { if (Commit()) Go(_step + 1); };
        _save.SetResourceReference(StyleProperty, "PrimaryButton");
        _save.Click += async (_, _) => await SaveAsync();
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");

        var footerButtons = CUi.Row(_back, _next, _save);
        var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        cancel.Click += (_, _) => Close();
        footerButtons.Children.Insert(0, cancel);
        var footerDock = new DockPanel();
        DockPanel.SetDock(footerButtons, Dock.Right);
        footerDock.Children.Add(footerButtons);
        footerDock.Children.Add(_error);
        var footer = new Border { Child = footerDock, Padding = new Thickness(20, 12, 20, 12), BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BackgroundProperty, "SurfaceAltBrush");
        footer.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var side = new DockPanel { Margin = new Thickness(16, 18, 8, 12) };
        var sideHead = CUi.Text(isNew ? "New Compliance Policy" : policy.Name, 15, true, margin: new Thickness(6, 0, 0, 12));
        DockPanel.SetDock(sideHead, Dock.Top);
        side.Children.Add(sideHead);
        side.Children.Add(_stepList);
        var sideBorder = new Border { Child = side, BorderThickness = new Thickness(0, 0, 1, 0) };
        sideBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        sideBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceAltBrush");

        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        DockPanel.SetDock(sideBorder, Dock.Left);
        root.Children.Add(sideBorder);
        root.Children.Add(new ScrollViewer { Content = _page, Padding = new Thickness(28, 20, 28, 20), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = root;
        Go(0);
    }

    /// <summary>Opens the wizard for a new policy (optionally assigned straight away) or to edit one. Returns the saved id.</summary>
    public static async Task<string?> RunAsync(CompliancePolicy? existing = null, IEnumerable<string>? assignTo = null)
    {
        await ServerContext.RefreshAsync();
        await ComplianceContext.RefreshAsync();
        var isNew = existing == null;
        var policy = existing?.Clone() ?? new CompliancePolicy
        {
            Rings = CompliancePolicy.RingTemplate(4),
            Maintenance = new MaintenanceSettings(),
        };
        if (isNew) policy.DefaultRingId = policy.Rings.ElementAtOrDefault(2)?.Id ?? policy.Rings.Last().Id;
        var assigned = assignTo?.ToList() ?? (ServerContext.Snapshot?.Policies.Where(n => existing != null && n.CompliancePolicyId == existing.Id).Select(n => n.Id).ToList() ?? new());
        if (isNew && assigned.Count > 0)
        {
            // Match the platform of the policy it's being created for.
            var nodes = ServerContext.Snapshot?.Policies ?? new();
            policy.IncludeLinux = assigned.Any(id => nodes.FirstOrDefault(n => n.Id == id)?.IsLinux == true);
            policy.IncludeWindows = assigned.Any(id => nodes.FirstOrDefault(n => n.Id == id)?.IsLinux == false) || !policy.IncludeLinux;
        }
        var w = new ComplianceWizard(policy, isNew, assigned);
        w.ShowDialog();
        if (w.SavedId != null) await ComplianceContext.RefreshAsync();
        return w.SavedId;
    }

    // ------------------------------------------------------------------ navigation

    void Go(int step)
    {
        _step = Math.Clamp(step, 0, Steps.Length - 1);
        _stepList.SelectedIndex = _step;
        _error.Text = "";
        _commit.Clear();
        var page = new StackPanel { MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        var h = CUi.Text(Steps[_step], 20, true, margin: new Thickness(0, 0, 0, 4));
        page.Children.Add(h);
        switch (_step)
        {
            case 0: PageInfo(page); break;
            case 1: PageRequirements(page); break;
            case 2: PageScope(page); break;
            case 3: PageMode(page); break;
            case 4: PageRings(page); break;
            case 5: PageMaintenance(page); break;
            case 6: PageFailure(page); break;
            case 7: PageAvailability(page); break;
            case 8: PageAssign(page); break;
            default: PageReview(page); break;
        }
        _page.Content = page;
        _back.IsEnabled = _step > 0;
        _next.Visibility = _step < Steps.Length - 1 ? Visibility.Visible : Visibility.Collapsed;
        _save.Content = _isNew ? "Create policy" : "Save changes";
        _save.Visibility = _step == Steps.Length - 1 || !_isNew ? Visibility.Visible : Visibility.Collapsed;
    }

    bool Commit()
    {
        foreach (var c in _commit)
        {
            var error = c();
            if (error != null) { _error.Text = error; return false; }
        }
        _error.Text = "";
        return true;
    }

    static TextBlock Intro(StackPanel page, string text)
    {
        var t = CUi.Muted(text, 12.5, new Thickness(0, 0, 0, 16));
        page.Children.Add(t);
        return t;
    }

    // ------------------------------------------------------------------ 1. information

    void PageInfo(StackPanel page)
    {
        Intro(page, "A Compliance Policy is a reusable set of rules: deadlines, scope, enforcement, rings and maintenance windows. Assign it to one or more Operating Policies; while it's assigned and enabled, it controls their update deployment settings.");
        var name = CUi.Input(_p.Name, 420);
        var desc = CUi.Input(_p.Description, 0, true);
        var win = new CheckBox { Content = "Windows computers", IsChecked = _p.IncludeWindows, Margin = new Thickness(0, 0, 16, 0) };
        var lin = new CheckBox { Content = "Linux computers", IsChecked = _p.IncludeLinux };
        var reference = CUi.Input(_p.Reference, 300);
        var owner = CUi.Input(_p.Owner, 300);
        var enabled = new CheckBox { Content = "Enabled", IsChecked = _p.Enabled };
        page.Children.Add(CUi.Field("Name", name));
        page.Children.Add(CUi.Field("Description", desc));
        page.Children.Add(CUi.Field("Applies to", CUi.Row(win, lin), "Which kinds of computers it can be assigned to (a policy for both can be assigned to Windows and Linux Operating Policies)."));
        page.Children.Add(CUi.Field("Policy reference", reference, "e.g. your organisation's patching standard, ISMS control or Cyber Essentials requirement"));
        page.Children.Add(CUi.Field("Owner", owner, "Who is responsible for this policy"));
        page.Children.Add(CUi.Field("Status", enabled, "Disabled policies stay assigned but don't control anything: the Operating Policies' own settings apply."));
        if (!_isNew) page.Children.Add(CUi.Muted($"{_p.Code} · revision {_p.Revision} · created {_p.CreatedAt:d MMM yyyy} by {_p.CreatedBy} · last changed {_p.ModifiedAt:d MMM yyyy HH:mm} by {_p.ModifiedBy}", 11.5));
        _commit.Add(() =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return "Enter a name for the policy.";
            if (win.IsChecked != true && lin.IsChecked != true) return "Choose Windows, Linux or both.";
            if (ComplianceContext.Policies.Any(p => p.Id != _p.Id && p.Name.Equals(name.Text.Trim(), StringComparison.OrdinalIgnoreCase))) return "Another Compliance Policy has that name.";
            _p.Name = name.Text.Trim();
            _p.Description = string.IsNullOrWhiteSpace(desc.Text) ? null : desc.Text.Trim();
            _p.IncludeWindows = win.IsChecked == true;
            _p.IncludeLinux = lin.IsChecked == true;
            _p.Reference = string.IsNullOrWhiteSpace(reference.Text) ? null : reference.Text.Trim();
            _p.Owner = string.IsNullOrWhiteSpace(owner.Text) ? null : owner.Text.Trim();
            _p.Enabled = enabled.IsChecked == true;
            // Drop assignments that no longer fit the platforms.
            _assign.RemoveWhere(id => _nodes.FirstOrDefault(n => n.Id == id) is { } n && !_p.Supports(n.IsLinux));
            return null;
        });
    }

    // ------------------------------------------------------------------ 2. organisational requirements and deadlines

    void PageRequirements(StackPanel page)
    {
        Intro(page, "Deadlines say how long a computer has to install an update before it counts as non-compliant. The clock starts at the basis you choose below.");
        var q = new StackPanel { Orientation = Orientation.Horizontal };
        var yes = new RadioButton { Content = "Yes", GroupName = "org", IsChecked = _p.OrgPolicy == OrgPolicyAnswer.Yes, Margin = new Thickness(0, 0, 16, 0) };
        var no = new RadioButton { Content = "No", GroupName = "org", IsChecked = _p.OrgPolicy == OrgPolicyAnswer.No, Margin = new Thickness(0, 0, 16, 0) };
        var unsure = new RadioButton { Content = "Not sure", GroupName = "org", IsChecked = _p.OrgPolicy == OrgPolicyAnswer.Unsure };
        q.Children.Add(yes);
        q.Children.Add(no);
        q.Children.Add(unsure);
        page.Children.Add(CUi.Field("Does your organisation have a written patching policy?", q, "If yes, enter its deadlines below. If not, the defaults follow common practice (Cyber Essentials asks for high and critical fixes within 14 days)."));

        var rows = new List<(string Label, DeadlineRule Rule, string? Note)>
        {
            ("Critical security updates", _p.Deadlines.Critical, "Not applied: none of the supported package managers report severity, so this deadline can't be enforced yet."),
            ("Security updates", _p.Deadlines.Security, "Linux: packages from security repositories. Windows: winget and Chocolatey don't classify updates, so Windows uses the standard or major deadline."),
            ("Standard updates", _p.Deadlines.Standard, null),
            ("Major version upgrades", _p.Deadlines.Major, "When the first number of the version changes (e.g. 119 → 120)."),
            ("Operating system updates", _p.Deadlines.OperatingSystem, "Linux core packages (kernel, systemd, libc, openssl…). Windows Update isn't managed by Software Centre."),
        };
        var editors = new List<(DeadlineRule Rule, CheckBox On, TextBox Value, ComboBox Unit)>();
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var r = 0;
        foreach (var (label, rule, note) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var on = new CheckBox { Content = label, IsChecked = rule.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) };
            var days = rule.Hours % 24 == 0;
            var value = CUi.Number(days ? rule.Hours / 24 : rule.Hours, 64);
            var unit = CUi.Combo(new[] { "hours", "days" }, days ? 1 : 0, 90);
            unit.Margin = new Thickness(6, 0, 0, 0);
            var ctrl = CUi.Row(value, unit);
            ctrl.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(on, r); grid.Children.Add(on);
            Grid.SetRow(ctrl, r); Grid.SetColumn(ctrl, 1); grid.Children.Add(ctrl);
            if (note != null)
            {
                var n = CUi.Muted(note, 11.5, new Thickness(14, 0, 0, 0));
                n.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(n, r); Grid.SetColumn(n, 2); grid.Children.Add(n);
            }
            editors.Add((rule, on, value, unit));
            r++;
        }
        page.Children.Add(CUi.Heading("Deadlines", new Thickness(0, 6, 0, 0)));
        page.Children.Add(grid);

        var basis = CUi.Combo(new[] { "Publication date (when known)", "When first detected on the computer", "When approved (apps that need approval)" }, (int)_p.Deadlines.Basis, 360);
        var fallback = CUi.Combo(new[] { "When first detected on the computer", "When approved" }, _p.Deadlines.Fallback == DeadlineBasis.Approval ? 1 : 0, 360);
        page.Children.Add(CUi.Field("Deadline starts", basis, "Publication dates aren't provided by winget, Chocolatey, apt, dnf or zypper, so that choice always uses the fallback below."));
        page.Children.Add(CUi.Field("Fallback", fallback));

        _commit.Add(() =>
        {
            foreach (var (rule, on, value, unit) in editors)
            {
                var v = CUi.Num(value, -1);
                if (on.IsChecked == true && v <= 0) return "Deadlines must be greater than zero.";
                rule.Enabled = on.IsChecked == true;
                if (v > 0) rule.Hours = (int)Math.Round(unit.SelectedIndex == 1 ? v * 24 : v);
            }
            _p.OrgPolicy = yes.IsChecked == true ? OrgPolicyAnswer.Yes : no.IsChecked == true ? OrgPolicyAnswer.No : OrgPolicyAnswer.Unsure;
            _p.Deadlines.Basis = (DeadlineBasis)Math.Max(0, basis.SelectedIndex);
            _p.Deadlines.Fallback = fallback.SelectedIndex == 1 ? DeadlineBasis.Approval : DeadlineBasis.FirstDetected;
            return null;
        });
    }

    // ------------------------------------------------------------------ 3. application scope

    static readonly string[] BehaviourNames =
    {
        "Keep updated", "Install if missing (and keep updated)", "Update only if installed", "Minimum version", "Fixed version",
        "Require approval for each update", "Audit only (report, never deploy)", "Prohibited (must not be installed)", "Excluded from compliance",
    };

    public sealed class RuleRow : ObservableObject
    {
        public AppRule Rule { get; }
        public RuleRow(AppRule r) => Rule = r;
        public string App => $"{Rule.DisplayName}  ({Rule.Source})";
        public int Behaviour { get => (int)Rule.Behaviour; set { Rule.Behaviour = (AppBehaviour)value; Raise(); } }
        public string Version { get => Rule.Version ?? ""; set => Rule.Version = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); }
        public string Excluded
        {
            get => string.Join(", ", Rule.ExcludedVersions);
            set => Rule.ExcludedVersions = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }
    }

    void PageScope(StackPanel page)
    {
        Intro(page, "Which software the policy assesses and keeps up to date on its computers. Rules below override the general scope for individual applications.");
        var assigned = new CheckBox { Content = "Software assigned by the Operating Policies (recommended)", IsChecked = _p.Scope.AssignedApps, Margin = new Thickness(0, 0, 0, 6) };
        var all = new CheckBox { Content = "All installed software that Software Centre can update (winget / Chocolatey)", IsChecked = _p.Scope.AllInstalled, Margin = new Thickness(0, 0, 0, 6) };
        var security = new CheckBox { Content = "Security-critical software: browsers, runtimes, document readers, remote access tools; Linux security updates", IsChecked = _p.Scope.SecurityCritical, Margin = new Thickness(0, 0, 0, 6) };
        var os = new CheckBox { Content = "Linux operating-system packages (all available updates on Linux computers)", IsChecked = _p.Scope.OperatingSystem, Margin = new Thickness(0, 0, 0, 6) };
        page.Children.Add(assigned);
        page.Children.Add(all);
        page.Children.Add(security);
        page.Children.Add(os);

        page.Children.Add(CUi.Heading("Application rules"));
        var rows = new ObservableCollection<RuleRow>(_p.Scope.Rules.Select(x => new RuleRow(x.Clone())));
        var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 32, MinHeight = 120, MaxHeight = 300, HeadersVisibility = DataGridHeadersVisibility.Column, ItemsSource = rows };
        grid.Columns.Add(new DataGridTextColumn { Header = "Application", Binding = new Binding("App") { Mode = BindingMode.OneWay }, IsReadOnly = true, Width = new DataGridLength(1.4, DataGridLengthUnitType.Star) });
        var behaviour = new DataGridComboBoxColumn { Header = "Rule", ItemsSource = BehaviourNames.Select((n, i) => new KeyValuePair<int, string>(i, n)).ToList(), SelectedValuePath = "Key", DisplayMemberPath = "Value", Width = new DataGridLength(1.6, DataGridLengthUnitType.Star) };
        behaviour.SelectedValueBinding = new Binding("Behaviour") { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };
        grid.Columns.Add(behaviour);
        grid.Columns.Add(new DataGridTextColumn { Header = "Version", Binding = new Binding("Version") { Mode = BindingMode.TwoWay }, Width = new DataGridLength(110) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Excluded versions", Binding = new Binding("Excluded") { Mode = BindingMode.TwoWay }, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        page.Children.Add(grid);
        page.Children.Add(CUi.Muted("Version: the minimum or fixed version for those rules. Excluded versions (comma-separated) are never deployed — rollouts wait for the next version.", 11.5, new Thickness(0, 4, 0, 6)));

        var picker = new ComboBox { Width = 380, IsEditable = true, DisplayMemberPath = "Label", HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var item in _nodes.SelectMany(n => n.Items).GroupBy(i => i.Key).Select(g => g.First()).OrderBy(i => i.DisplayName))
            picker.Items.Add(new Pick($"{item.DisplayName}  ({item.Source}: {item.Id})", item.Key, item));
        var add = CUi.Button("Add rule", () =>
        {
            AppRule rule;
            if (picker.SelectedItem is Pick { Item: SoftwareItem item })
            {
                rule = new AppRule { Source = item.Source, Id = item.Id, Name = item.DisplayName };
            }
            else
            {
                // Typed: "winget:Vendor.App", "choco:app" or "linux:package".
                var text = picker.Text.Trim();
                if (text.Length == 0) return;
                var source = PackageSource.Winget;
                var id = text;
                var colon = text.IndexOf(':');
                if (colon > 0)
                {
                    var prefix = text[..colon].ToLowerInvariant();
                    id = text[(colon + 1)..].Trim();
                    source = prefix.StartsWith("choco") ? PackageSource.Chocolatey : prefix.StartsWith("lin") || prefix is "apt" or "dnf" or "rpm" ? PackageSource.Linux : PackageSource.Winget;
                }
                rule = new AppRule { Source = source, Id = id, Name = id };
            }
            if (rows.Any(x => x.Rule.Key == rule.Key)) return;
            rows.Add(new RuleRow(rule));
            picker.Text = "";
            picker.SelectedItem = null;
        }, margin: new Thickness(8, 0, 0, 0));
        var remove = CUi.Button("Remove selected", () => { if (grid.SelectedItem is RuleRow row) rows.Remove(row); }, margin: new Thickness(8, 0, 0, 0));
        page.Children.Add(CUi.Row(picker, add, remove));
        page.Children.Add(CUi.Muted("Pick software from your policies, or type winget:Vendor.App, choco:package or linux:package.", 11.5, new Thickness(0, 4, 0, 0)));

        _commit.Add(() =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            foreach (var row in rows)
                if (row.Rule.Behaviour is AppBehaviour.MinimumVersion or AppBehaviour.FixedVersion && string.IsNullOrWhiteSpace(row.Rule.Version))
                    return $"{row.Rule.DisplayName}: enter the version for the \"{BehaviourNames[(int)row.Rule.Behaviour]}\" rule.";
            if (assigned.IsChecked != true && all.IsChecked != true && security.IsChecked != true && os.IsChecked != true && rows.Count == 0)
                return "Choose at least one kind of software, or add an application rule.";
            _p.Scope.AssignedApps = assigned.IsChecked == true;
            _p.Scope.AllInstalled = all.IsChecked == true;
            _p.Scope.SecurityCritical = security.IsChecked == true;
            _p.Scope.OperatingSystem = os.IsChecked == true;
            _p.Scope.Rules = rows.Select(x => x.Rule).ToList();
            return null;
        });
    }

    // ------------------------------------------------------------------ 4. enforcement mode

    void PageMode(StackPanel page)
    {
        Intro(page, "What the policy does about what it finds. Compliance is assessed and reported in every mode.");
        RadioButton Option(string title, string text, EnforcementMode mode, string tone)
        {
            var content = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
            content.Children.Add(CUi.Row(CUi.Text(title, 14, true), new Border { Width = 8 }, CUi.Badge(ComplianceContext.ModeText(mode), tone)));
            content.Children.Add(CUi.Muted(text, 12, new Thickness(0, 3, 0, 0)));
            return new RadioButton { Content = content, GroupName = "mode", IsChecked = _p.Mode == mode, Margin = new Thickness(0, 0, 0, 14), VerticalContentAlignment = VerticalAlignment.Top };
        }
        var audit = Option("Audit Only (recommended to start)", "Assesses and reports compliance and shows what would be deployed. Deploys nothing automatically and switches off the assigned Operating Policies' automatic updates, installs and restarts. Manual deployments by administrators still work.", EnforcementMode.AuditOnly, "info");
        var auto = Option("Automatic Enforcement", "Deploys required updates through the deployment rings, inside the maintenance windows, with failure protection. The Operating Policies' own automatic update schedules stop: the rollouts replace them.", EnforcementMode.Automatic, "success");
        var suspended = Option("Temporarily Suspended", "Keeps assessing and reporting but holds all automatic remediation, e.g. while an issue is investigated. Manual deployments still work.", EnforcementMode.Suspended, "warning");
        page.Children.Add(audit);
        page.Children.Add(auto);
        page.Children.Add(suspended);
        var confirm = new CheckBox { Content = "I understand that Automatic Enforcement installs, updates and may remove software and restart computers on its own.", IsChecked = _confirmAutomatic, Margin = new Thickness(26, 0, 0, 0) };
        page.Children.Add(confirm);
        void Sync() => confirm.Visibility = auto.IsChecked == true && _p.Mode != EnforcementMode.Automatic || auto.IsChecked == true && _isNew ? Visibility.Visible : Visibility.Collapsed;
        auto.Checked += (_, _) => Sync();
        audit.Checked += (_, _) => Sync();
        suspended.Checked += (_, _) => Sync();
        Sync();
        page.Children.Add(CUi.Muted("Tip: run in Audit Only first and look at the simulation and the endpoint view before switching to Automatic Enforcement.", 11.5, new Thickness(0, 14, 0, 0)));
        var original = _p.Mode;
        _commit.Add(() =>
        {
            var mode = auto.IsChecked == true ? EnforcementMode.Automatic : suspended.IsChecked == true ? EnforcementMode.Suspended : EnforcementMode.AuditOnly;
            if (mode == EnforcementMode.Automatic && (original != EnforcementMode.Automatic || _isNew) && confirm.IsChecked != true)
                return "Tick the confirmation to use Automatic Enforcement.";
            _confirmAutomatic = mode == EnforcementMode.Automatic && confirm.IsChecked == true;
            _p.Mode = mode;
            return null;
        });
    }

    // ------------------------------------------------------------------ 5. rings

    public sealed class RingRow : ObservableObject
    {
        public DeploymentRing Ring { get; }
        public RingRow(DeploymentRing r) => Ring = r;
        public string Name { get => Ring.Name; set => Ring.Name = value; }
        public double DelayDays { get => Ring.DelayHours / 24.0; set => Ring.DelayHours = (int)Math.Round(Math.Max(0, value) * 24); }
        public int MinSuccess { get => Ring.MinSuccess; set => Ring.MinSuccess = Math.Max(0, value); }
        public int MinSamples { get => Ring.MinSamples; set => Ring.MinSamples = Math.Max(0, value); }
        public double ObserveHours { get => Ring.ObservationHours; set => Ring.ObservationHours = (int)Math.Max(0, value); }
        public bool Manual { get => Ring.ManualPromotion; set => Ring.ManualPromotion = value; }
        public bool Approval { get => Ring.RequireApproval; set => Ring.RequireApproval = value; }
    }

    public sealed record TargetRow(string Kind, string Target, string Ring, RingAssignment A);

    void PageRings(StackPanel page)
    {
        Intro(page, "Updates go to the rings in order: each ring waits its delay after the update is found, and for the ring before it to meet its success criteria. Each application and version has its own rollout.");
        var rows = new ObservableCollection<RingRow>(_p.Rings.Select(r => new RingRow(r.Clone())));
        var template = CUi.Combo(new[] { "Choose a template…", "1 stage (all computers at once)", "2 stages (pilot, then everyone)", "3 stages", "4 stages (IT, pilot, standard, critical)" }, 0, 300);
        template.SelectionChanged += (_, _) =>
        {
            if (template.SelectedIndex <= 0) return;
            if (rows.Count > 0 && !Ui.Confirm("Ring template", "Replace the current rings with the template?", "Replace")) { template.SelectedIndex = 0; return; }
            rows.Clear();
            foreach (var r in CompliancePolicy.RingTemplate(template.SelectedIndex)) rows.Add(new RingRow(r));
            template.SelectedIndex = 0;
        };
        page.Children.Add(CUi.Field("Template", template));

        var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 32, MinHeight = 120, MaxHeight = 260, HeadersVisibility = DataGridHeadersVisibility.Column, ItemsSource = rows };
        grid.Columns.Add(new DataGridTextColumn { Header = "Ring", Binding = new Binding("Name"), Width = new DataGridLength(1.6, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Delay (days)", Binding = new Binding("DelayDays"), Width = new DataGridLength(90) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Success needed", Binding = new Binding("MinSuccess"), Width = new DataGridLength(100) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Min. results", Binding = new Binding("MinSamples"), Width = new DataGridLength(90) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Observe (h)", Binding = new Binding("ObserveHours"), Width = new DataGridLength(90) });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Manual promotion", Binding = new Binding("Manual"), Width = new DataGridLength(110) });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Approval", Binding = new Binding("Approval"), Width = new DataGridLength(70) });
        page.Children.Add(grid);
        var addRing = CUi.Button("Add ring", () => rows.Add(new RingRow(new DeploymentRing { Name = $"Ring {rows.Count}", DelayHours = 24 })));
        var removeRing = CUi.Button("Remove selected", () => { if (grid.SelectedItem is RingRow r && rows.Count > 1) rows.Remove(r); });
        var up = CUi.Button("Move up", () => { if (grid.SelectedItem is RingRow r && rows.IndexOf(r) > 0) rows.Move(rows.IndexOf(r), rows.IndexOf(r) - 1); });
        var down = CUi.Button("Move down", () => { if (grid.SelectedItem is RingRow r && rows.IndexOf(r) < rows.Count - 1) rows.Move(rows.IndexOf(r), rows.IndexOf(r) + 1); });
        var buttons = CUi.Row(addRing, removeRing, up, down);
        buttons.Margin = new Thickness(0, 6, 0, 0);
        page.Children.Add(buttons);
        page.Children.Add(CUi.Muted("Success needed: successful computers before the next ring may start; Min. results: finished deployments needed before the success rate is judged; Observe: hours to wait after the criteria are met. Approval: the first ring's approval holds a new rollout until an administrator approves it.", 11.5, new Thickness(0, 6, 0, 0)));

        // Default ring and assignments
        page.Children.Add(CUi.Heading("Which computers are in which ring"));
        var defaultRing = new ComboBox { Width = 300, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Name" };
        void FillDefault()
        {
            var keep = (defaultRing.SelectedItem as RingRow)?.Ring.Id ?? _p.DefaultRingId;
            defaultRing.ItemsSource = rows.ToList();
            defaultRing.SelectedItem = rows.FirstOrDefault(r => r.Ring.Id == keep) ?? rows.LastOrDefault();
        }
        rows.CollectionChanged += (_, _) => FillDefault();
        FillDefault();
        page.Children.Add(CUi.Field("Default ring", defaultRing, "For computers not placed in a ring below. Computers are in exactly one ring: a computer's own assignment beats its folder, which beats its Operating Policy."));

        var assignments = new ObservableCollection<RingAssignment>(_p.RingAssignments.Select(a => new RingAssignment { Kind = a.Kind, TargetId = a.TargetId, RingId = a.RingId }));
        var list = CUi.Grid(("Applies to", "Kind", 130), ("Target", "Target", 0), ("Ring", "Ring", 200));
        list.MaxHeight = 200;
        list.MinHeight = 80;
        var clients = ServerContext.Snapshot?.Clients ?? new();
        var hosts = ServerContext.Snapshot?.LinuxHosts ?? new();
        string TargetName(RingAssignment a) => a.Kind switch
        {
            RingTargetKind.Endpoint => clients.FirstOrDefault(c => c.Id == a.TargetId)?.Name ?? hosts.FirstOrDefault(h => h.Id == a.TargetId)?.Name ?? a.TargetId,
            _ => _nodes.FirstOrDefault(n => n.Id == a.TargetId)?.Name ?? a.TargetId,
        };
        void RenderAssignments() => list.ItemsSource = assignments.Select(a => new TargetRow(a.Kind switch { RingTargetKind.Endpoint => "Computer", RingTargetKind.Folder => "Folder", _ => "Operating Policy" },
            TargetName(a), rows.FirstOrDefault(r => r.Ring.Id == a.RingId)?.Name ?? "(removed ring)", a)).ToList();
        RenderAssignments();
        page.Children.Add(list);

        var kind = CUi.Combo(new[] { "Operating Policy", "Folder", "Computer" }, 0, 150);
        var target = new ComboBox { Width = 260, DisplayMemberPath = "Label", Margin = new Thickness(6, 0, 0, 0), IsEditable = false };
        var ring = new ComboBox { Width = 200, DisplayMemberPath = "Name", Margin = new Thickness(6, 0, 0, 0) };
        void FillTargets()
        {
            target.Items.Clear();
            IEnumerable<(string Label, string Id)> items = kind.SelectedIndex switch
            {
                1 => _nodes.Where(n => !n.IsPolicy).Select(n => (n.Name, n.Id)),
                2 => clients.Where(c => !c.IsServer).Select(c => ($"{c.Name} (Windows)", c.Id)).Concat(hosts.Select(h => ($"{h.Name} (Linux)", h.Id))),
                _ => _nodes.Where(n => n.IsPolicy && _p.Supports(n.IsLinux)).Select(n => ($"{n.Name} ({(n.IsLinux ? "Linux" : "Windows")})", n.Id)),
            };
            foreach (var (label, id) in items.OrderBy(i => i.Item1)) target.Items.Add(new Pick(label, id));
            if (target.Items.Count > 0) target.SelectedIndex = 0;
            ring.ItemsSource = rows.ToList();
            if (rows.Count > 0) ring.SelectedIndex = 0;
        }
        kind.SelectionChanged += (_, _) => FillTargets();
        FillTargets();
        var addA = CUi.Button("Add", () =>
        {
            if (target.SelectedItem is not Pick { Id: { } id } || ring.SelectedItem is not RingRow rr) return;
            var k = (RingTargetKind)kind.SelectedIndex;
            assignments.Remove(assignments.FirstOrDefault(a => a.Kind == k && a.TargetId == id)!);
            assignments.Add(new RingAssignment { Kind = k, TargetId = id, RingId = rr.Ring.Id });
            RenderAssignments();
        }, margin: new Thickness(6, 0, 0, 0));
        var removeA = CUi.Button("Remove", () =>
        {
            if (list.SelectedItem is TargetRow tr) { assignments.Remove(tr.A); RenderAssignments(); }
        }, margin: new Thickness(6, 0, 0, 0));
        var addRow = CUi.Row(kind, target, ring, addA, removeA);
        addRow.Margin = new Thickness(0, 6, 0, 0);
        page.Children.Add(addRow);

        _commit.Add(() =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            if (rows.Count == 0) return "Add at least one ring.";
            if (rows.Any(r => string.IsNullOrWhiteSpace(r.Name))) return "Every ring needs a name.";
            _p.Rings = rows.Select(r => r.Ring).ToList();
            _p.DefaultRingId = (defaultRing.SelectedItem as RingRow)?.Ring.Id ?? _p.Rings.Last().Id;
            _p.RingAssignments = assignments.Where(a => _p.Rings.Any(r => r.Id == a.RingId)).ToList();
            return null;
        });
    }

    // ------------------------------------------------------------------ 6. maintenance windows

    /// <summary>Edits a <see cref="TimeWindow"/>: any time, or chosen days between two hours (overnight windows allowed).</summary>
    sealed class WindowEditor : StackPanel
    {
        readonly TimeWindow _w;
        readonly CheckBox _any;
        readonly List<CheckBox> _days = new();
        readonly ComboBox _start = CUi.Combo(Enumerable.Range(0, 24).Select(h => $"{h:00}:00"), 0, 80);
        readonly ComboBox _end = CUi.Combo(Enumerable.Range(0, 24).Select(h => $"{h:00}:00"), 0, 80);
        readonly StackPanel _detail = new() { Margin = new Thickness(22, 6, 0, 0) };

        public WindowEditor(TimeWindow w, string anyText)
        {
            _w = w;
            _any = new CheckBox { Content = anyText, IsChecked = w.AnyTime };
            Children.Add(_any);
            var days = new WrapPanel();
            foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
            {
                var c = new CheckBox { Content = d.ToString()[..3], Tag = d, IsChecked = w.Days.Contains(d), Margin = new Thickness(0, 0, 12, 0) };
                _days.Add(c);
                days.Children.Add(c);
            }
            _start.SelectedIndex = w.StartHour;
            _end.SelectedIndex = w.EndHour;
            _detail.Children.Add(days);
            var hours = CUi.Row(CUi.Muted("From ", 12.5), _start, CUi.Muted("  to  ", 12.5), _end, CUi.Muted("   (an end before the start runs past midnight; the same hour = all day)", 11.5));
            hours.Margin = new Thickness(0, 6, 0, 0);
            _detail.Children.Add(hours);
            Children.Add(_detail);
            _any.Click += (_, _) => _detail.Visibility = _any.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            _detail.Visibility = w.AnyTime ? Visibility.Collapsed : Visibility.Visible;
        }

        public string? Apply(string name)
        {
            var days = _days.Where(c => c.IsChecked == true).Select(c => (DayOfWeek)c.Tag).ToList();
            if (_any.IsChecked != true && days.Count == 0) return $"{name}: choose at least one day, or allow any time.";
            _w.AnyTime = _any.IsChecked == true;
            _w.Days = days;
            _w.StartHour = Math.Max(0, _start.SelectedIndex);
            _w.EndHour = Math.Max(0, _end.SelectedIndex);
            return null;
        }
    }

    void PageMaintenance(StackPanel page)
    {
        Intro(page, "When the policy may deploy. Windows are checked on the server, in the time zone below. Overdue updates still wait for the window (there is no automatic emergency override; use a manual deployment if something can't wait).");
        var m = _p.Maintenance;
        var install = new WindowEditor(m.Install, "Install at any time");
        var restart = new WindowEditor(m.Restart, "Restart at any time");
        var download = new WindowEditor(m.Download, "Download at any time");
        page.Children.Add(CUi.Field("Install window", install));
        page.Children.Add(CUi.Field("Restart window", restart, "Restarts needed after updates wait for this window."));
        if (_p.IncludeLinux) page.Children.Add(CUi.Field("Download window (Linux)", download, "On Linux, downloading and installing happen together, so installs also need this window to be open. Windows agents download as part of the install."));

        var zones = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Label" };
        zones.Items.Add(new Pick($"The server's time zone ({TimeZoneInfo.Local.DisplayName})", null));
        foreach (var z in TimeZoneInfo.GetSystemTimeZones()) zones.Items.Add(new Pick(z.DisplayName, z.Id));
        zones.SelectedIndex = 0;
        for (var i = 1; i < zones.Items.Count; i++) if (zones.Items[i] is Pick { Id: { } zid } && zid == m.TimeZoneId) { zones.SelectedIndex = i; break; }
        page.Children.Add(CUi.Field("Time zone", zones));

        var reboot = CUi.Combo(new[] { "Never restart automatically", "Restart when an update needs it", "Restart after any update" }, (int)m.Reboot, 300);
        page.Children.Add(CUi.Field("Restarts", reboot));
        var concurrent = CUi.Number(m.MaxConcurrent);
        var random = CUi.Number(m.RandomDelayMinutes);
        var retryEvery = CUi.Number(m.RetryIntervalMinutes);
        var retries = CUi.Number(m.MaxRetries);
        page.Children.Add(CUi.Field("Computers at a time", concurrent, "The most computers deploying at once for this policy."));
        page.Children.Add(CUi.Field("Random delay (minutes)", random, "Spreads the start so computers don't all download together."));
        page.Children.Add(CUi.Field("Retry failed deployments", CUi.Row(retries, CUi.Muted("  times, every  ", 12.5), retryEvery, CUi.Muted("  minutes", 12.5))));
        var reconnect = new CheckBox { Content = "Deploy when an offline computer comes back (if the window is open)", IsChecked = m.RetryOnReconnect };
        var pending = new CheckBox { Content = "Report computers waiting for a restart", IsChecked = m.ReportPendingRestart, Margin = new Thickness(0, 6, 0, 0) };
        var opts = new StackPanel();
        opts.Children.Add(reconnect);
        opts.Children.Add(pending);
        page.Children.Add(CUi.Field("Options", opts));

        _commit.Add(() =>
        {
            var e = install.Apply("Install window") ?? restart.Apply("Restart window") ?? (_p.IncludeLinux ? download.Apply("Download window") : null);
            if (e != null) return e;
            m.TimeZoneId = (zones.SelectedItem as Pick)?.Id;
            m.Reboot = (RebootBehaviour)Math.Max(0, reboot.SelectedIndex);
            m.MaxConcurrent = (int)Math.Clamp(CUi.Num(concurrent, 10), 1, 10000);
            m.RandomDelayMinutes = (int)Math.Clamp(CUi.Num(random, 15), 0, 1440);
            m.RetryIntervalMinutes = (int)Math.Clamp(CUi.Num(retryEvery, 60), 5, 10080);
            m.MaxRetries = (int)Math.Clamp(CUi.Num(retries, 2), 0, 50);
            m.RetryOnReconnect = reconnect.IsChecked == true;
            m.ReportPendingRestart = pending.IsChecked == true;
            return null;
        });
    }

    // ------------------------------------------------------------------ 7. failure protection

    void PageFailure(StackPanel page)
    {
        Intro(page, "Stops a bad update spreading. Failures are counted per rollout (one application and version), once per computer however many retries it took.");
        var f = _p.Failure;
        var auto = new CheckBox { Content = "Pause the rollout automatically when failures pass a threshold", IsChecked = f.AutoSuspend };
        var percent = CUi.Number(f.MaxFailurePercent);
        var count = CUi.Number(f.MaxFailures);
        var sample = CUi.Number(f.MinSample);
        var notify = new CheckBox { Content = "Notify administrators when a rollout is paused", IsChecked = f.Notify };
        var approve = new CheckBox { Content = "An administrator must resume a paused rollout (it never resumes by itself)", IsChecked = f.ApprovalToResume, Margin = new Thickness(0, 6, 0, 0) };
        page.Children.Add(auto);
        page.Children.Add(CUi.Field("Failure rate above (%)", percent, "Judged once at least the minimum number of computers have finished."));
        page.Children.Add(CUi.Field("Minimum finished", sample));
        page.Children.Add(CUi.Field("Or more than (failures)", count, "Absolute number of failed computers; 0 = don't use."));
        var opts = new StackPanel();
        opts.Children.Add(notify);
        opts.Children.Add(approve);
        page.Children.Add(CUi.Field("When paused", opts));
        page.Children.Add(CUi.Muted("A paused rollout affects only that application and version; other rollouts carry on.", 11.5));
        _commit.Add(() =>
        {
            f.AutoSuspend = auto.IsChecked == true;
            f.MaxFailurePercent = Math.Clamp(CUi.Num(percent, 10), 0, 100);
            f.MaxFailures = (int)Math.Max(0, CUi.Num(count, 3));
            f.MinSample = (int)Math.Max(1, CUi.Num(sample, 5));
            f.Notify = notify.IsChecked == true;
            f.ApprovalToResume = approve.IsChecked == true;
            return null;
        });
    }

    // ------------------------------------------------------------------ 8. availability and exceptions

    void PageAvailability(StackPanel page)
    {
        Intro(page, "How old information may be before a computer's compliance can't be confirmed. Offline or stale computers are never reported as compliant.");
        var a = _p.Availability;
        var checkin = CUi.Number(a.MaxCheckInHours);
        var inventory = CUi.Number(a.MaxInventoryHours);
        var assess = CUi.Number(a.MaxAssessmentHours);
        var offline = CUi.Combo(new[] { "Report as Unknown", "Report as Non-compliant" }, (int)a.Offline, 240);
        var stale = CUi.Combo(new[] { "Report as Unknown", "Report as Non-compliant" }, (int)a.Stale, 240);
        var restart = CUi.Combo(new[] { "Pending until restarted", "Ignore (count as installed)" }, (int)a.PendingRestart, 240);
        page.Children.Add(CUi.Field("Offline after (hours without check-in)", checkin));
        page.Children.Add(CUi.Field("Inventory stale after (hours)", inventory, "Linux computers are checked at least every quarter of this time while the policy is assigned."));
        page.Children.Add(CUi.Field("Reassess at least every (hours)", assess));
        page.Children.Add(CUi.Field("Offline computers", offline));
        page.Children.Add(CUi.Field("Stale information", stale));
        page.Children.Add(CUi.Field("Waiting for a restart", restart, "Linux computers report a needed restart; Windows agents don't report this yet."));
        page.Children.Add(CUi.Heading("Exceptions"));
        var count = ComplianceContext.Snapshot?.Exceptions.Count(x => x.PolicyId == _p.Id && x.IsActive(DateTimeOffset.Now)) ?? 0;
        page.Children.Add(CUi.Muted(_isNew
            ? "Exceptions (a computer, application, version or folder that is exempt, with a reason and an expiry) are added after the policy is created, on its Exceptions tab."
            : $"{count} active exception(s). Add or revoke them on the policy's Exceptions tab.", 12));
        _commit.Add(() =>
        {
            a.MaxCheckInHours = (int)Math.Clamp(CUi.Num(checkin, 72), 1, 24 * 90);
            a.MaxInventoryHours = (int)Math.Clamp(CUi.Num(inventory, 48), 1, 24 * 90);
            a.MaxAssessmentHours = (int)Math.Clamp(CUi.Num(assess, 24), 1, 24 * 30);
            a.Offline = (UnavailableHandling)Math.Max(0, offline.SelectedIndex);
            a.Stale = (UnavailableHandling)Math.Max(0, stale.SelectedIndex);
            a.PendingRestart = (PendingRestartHandling)Math.Max(0, restart.SelectedIndex);
            return null;
        });
    }

    // ------------------------------------------------------------------ 9. assignment

    void PageAssign(StackPanel page)
    {
        Intro(page, "Assign the policy to Operating Policies. Each Operating Policy has at most one Compliance Policy; one Compliance Policy can serve many. Computers in sub-folders inherit it.");
        page.Children.Add(CUi.Notice("info", "", CUi.Text("While assigned and enabled, these Operating Policy settings are controlled by the Compliance Policy and can't be edited there: " +
                                                                 string.Join("; ", ComplianceEngine.LockedSettings) + ". The Operating Policy's own values are kept, and apply again when the Compliance Policy is unassigned.", 12), new Thickness(0, 0, 0, 12)));
        var list = new StackPanel();
        var boxes = new List<CheckBox>();
        foreach (var n in _nodes.Where(n => n.IsPolicy).OrderBy(n => n.IsLinux).ThenBy(n => PathOf(n)))
        {
            var supported = _p.Supports(n.IsLinux);
            var other = n.CompliancePolicyId != null && n.CompliancePolicyId != _p.Id ? ComplianceContext.Policy(n.CompliancePolicyId) : null;
            var content = new StackPanel();
            content.Children.Add(CUi.Row(CUi.Text(PathOf(n), 13, true), new Border { Width = 8 }, CUi.Badge(n.IsLinux ? "Linux" : "Windows", n.IsLinux ? "warning" : "info")));
            var computers = (ServerContext.Snapshot?.Clients.Count(c => c.Record.PolicyNodeId != null && PolicyTree.Receives(_nodes, c.Record.PolicyNodeId, n.Id)) ?? 0)
                            + (ServerContext.Snapshot?.LinuxHosts.Count(h => h.PolicyNodeId != null && PolicyTree.Receives(_nodes, h.PolicyNodeId, n.Id)) ?? 0);
            content.Children.Add(CUi.Muted($"{computers} computer(s)" + (!supported ? $" · this policy doesn't include {(n.IsLinux ? "Linux" : "Windows")}" : "") +
                                           (other != null ? $" · currently \"{other.Name}\" — it will be replaced" : ""), 11.5));
            var box = new CheckBox { Content = content, Tag = n.Id, IsChecked = _assign.Contains(n.Id), IsEnabled = supported, Margin = new Thickness(0, 0, 0, 8), VerticalContentAlignment = VerticalAlignment.Top };
            boxes.Add(box);
            list.Children.Add(box);
        }
        if (boxes.Count == 0) list.Children.Add(CUi.Muted("There are no Operating Policies yet. You can assign the policy later from an Operating Policy."));
        page.Children.Add(list);
        page.Children.Add(CUi.Muted("You can also leave it unassigned and assign it later from an Operating Policy's Compliance section.", 11.5, new Thickness(0, 8, 0, 0)));
        _commit.Add(() =>
        {
            _assign.Clear();
            foreach (var b in boxes.Where(b => b.IsChecked == true)) _assign.Add((string)b.Tag);
            return null;
        });
    }

    string PathOf(PolicyNode n)
    {
        var parts = new List<string>();
        var guard = 0;
        for (var cur = n; cur != null && guard++ < 50; cur = cur.ParentId == null ? null : _nodes.FirstOrDefault(x => x.Id == cur.ParentId)) parts.Insert(0, cur.Name);
        return string.Join(" › ", parts);
    }

    // ------------------------------------------------------------------ 10. simulation and review

    void PageReview(StackPanel page)
    {
        Intro(page, "Check the settings, then run a simulation: the real compliance engine works out what would happen on a copy of your data. Nothing is saved, assigned or deployed by the simulation.");
        var summary = new StackPanel();
        void Line(string label, string value) => summary.Children.Add(CUi.Field(label, CUi.Text(value, 12.5), labelWidth: 180));
        Line("Name", $"{_p.Name}{(_p.Reference != null ? $" · {_p.Reference}" : "")}{(_p.Owner != null ? $" · owner {_p.Owner}" : "")}");
        Line("Applies to", _p.Platforms + (_p.Enabled ? "" : " · disabled"));
        Line("Enforcement", ComplianceContext.ModeText(_p.Mode));
        Line("Deadlines", string.Join(" · ", new[] { ("Security", _p.Deadlines.Security), ("Standard", _p.Deadlines.Standard), ("Major", _p.Deadlines.Major), ("OS", _p.Deadlines.OperatingSystem) }
            .Where(x => x.Item2.Enabled).Select(x => $"{x.Item1} {DeadlineRule.Describe(x.Item2.Hours)}")));
        Line("Scope", string.Join(", ", new[] { _p.Scope.AssignedApps ? "assigned software" : null, _p.Scope.AllInstalled ? "all updatable software" : null, _p.Scope.SecurityCritical ? "security-critical software" : null, _p.Scope.OperatingSystem ? "Linux OS packages" : null }.Where(x => x != null))
                      + (_p.Scope.Rules.Count > 0 ? $" · {_p.Scope.Rules.Count} application rule(s)" : ""));
        Line("Rings", string.Join(" → ", _p.Rings.Select(r => $"{r.Name}{(r.DelayHours > 0 ? $" (+{DeadlineRule.Describe(r.DelayHours)})" : "")}")));
        Line("Maintenance", $"install {_p.Maintenance.Install.Describe()} · restart {_p.Maintenance.Restart.Describe()} · {_p.Maintenance.MaxConcurrent} at a time");
        Line("Failure protection", _p.Failure.AutoSuspend ? $"pause above {_p.Failure.MaxFailurePercent:0.#}% (after {_p.Failure.MinSample} results){(_p.Failure.MaxFailures > 0 ? $" or {_p.Failure.MaxFailures} failures" : "")}" : "off");
        Line("Assigned to", _assign.Count == 0 ? "nothing yet" : string.Join(", ", _assign.Select(id => _nodes.FirstOrDefault(n => n.Id == id)?.Name ?? id)));
        page.Children.Add(CUi.Box(summary, "SurfaceAltBrush"));

        var result = new ContentControl { Focusable = false };
        var simulate = CUi.Button("Run simulation", async () =>
        {
            result.Content = CUi.Muted("Simulating…");
            var sim = await ServerContext.GetAsync(c => c.SimulateComplianceAsync(new SimulateRequest { Policy = _p.Clone(), AssignTo = _assign.ToList() }));
            if (sim == null) { result.Content = CUi.Muted("The simulation failed."); return; }
            _simulation = sim;
            _simulatedFingerprint = Fingerprint();
            result.Content = new SimulationView(sim, compact: true);
        }, "PrimaryButton");
        var open = CUi.Button("Open full results", () => { if (_simulation != null) SimulationView.Open(_simulation); });
        page.Children.Add(CUi.Row(simulate, open));
        page.Children.Add(new Border { Height = 10 });
        page.Children.Add(result);
        if (_simulation != null && _simulatedFingerprint == Fingerprint()) result.Content = new SimulationView(_simulation, compact: true);
    }

    string Fingerprint() => Core.Util.Json.Serialize(_p) + "|" + string.Join(",", _assign.OrderBy(x => x));

    // ------------------------------------------------------------------ save

    async Task SaveAsync()
    {
        if (!Commit()) return;
        if (string.IsNullOrWhiteSpace(_p.Name)) { Go(0); _error.Text = "Enter a name for the policy."; return; }
        if (_simulation == null || _simulatedFingerprint != Fingerprint())
        {
            if (!Ui.Confirm("Save without simulating?", "The settings haven't been simulated since your last change. Simulating shows which computers would be affected and what would be deployed.\n\nSave anyway?", "Save anyway")) { Go(Steps.Length - 1); return; }
        }
        var assigning = _assign.Select(id => _nodes.FirstOrDefault(n => n.Id == id)).Where(n => n != null).ToList();
        var replacing = assigning.Where(n => n!.CompliancePolicyId != null && n.CompliancePolicyId != _p.Id).ToList();
        var message = $"{(_isNew ? "Create" : "Save")} \"{_p.Name}\" in {ComplianceContext.ModeText(_p.Mode)} mode" +
                      (assigning.Count > 0 ? $" and assign it to {string.Join(", ", assigning.Select(n => n!.Name))}" : "") + "?" +
                      (replacing.Count > 0 ? $"\n\nThis replaces the Compliance Policy currently assigned to {string.Join(", ", replacing.Select(n => n!.Name))}." : "") +
                      (assigning.Count > 0 && _p.Enabled ? "\n\nThe assigned Operating Policies' update settings will be controlled by this policy (their own values are kept)." : "") +
                      (_p.Mode == EnforcementMode.Automatic ? "\n\nAutomatic Enforcement will start deploying through the rings, inside the maintenance windows." : "");
        if (!Ui.Confirm(_isNew ? "Create Compliance Policy" : "Save Compliance Policy", message, _isNew ? "Create" : "Save")) return;
        _save.IsEnabled = false;
        try
        {
            string? id = null;
            var assignList = _isNew && _assign.Count == 0 ? null : _assign.ToList();
            var ok = await ComplianceContext.RunAsync(async c => id = await c.SaveCompliancePolicyAsync(new ComplianceSaveRequest { Policy = _p, AssignTo = assignList, ConfirmAutomatic = _confirmAutomatic }));
            if (!ok) return;
            SavedId = id;
            Close();
        }
        finally { _save.IsEnabled = true; }
    }
}

/// <summary>Simulation results: estimated status, actions, ring schedule, warnings and the computers in scope.</summary>
public sealed class SimulationView : StackPanel
{
    public sealed record EndpointRow(string Name, string Platform, string Status, string Ring, string Policy, int Outstanding, string Reason);

    public SimulationView(ComplianceEngine.SimulationResult sim, bool compact = false)
    {
        var a = sim.Proposed;
        Children.Add(CUi.Notice("info", "", CUi.Text($"Simulation of \"{sim.PolicyName}\" at {sim.At:HH:mm:ss} · nothing was saved or deployed · inventory from {(sim.OldestInventory is { } o ? Ui.Relative(o) : "—")} to {(sim.NewestInventory is { } n ? Ui.Relative(n) : "—")}", 12), new Thickness(0, 0, 0, 10)));

        var tiles = new UniformGrid { Rows = 1, Margin = new Thickness(0, 0, 0, 10) };
        void Tile(string label, string value, string tone, string? before = null)
        {
            var s = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            s.Children.Add(CUi.Muted(label, 11.5));
            s.Children.Add(CUi.Text(value, 20, true, ToneBrush(tone)));
            if (before != null) s.Children.Add(CUi.Muted($"now {before}", 11));
            tiles.Children.Add(s);
        }
        var cur = sim.Current;
        Tile("In scope", a.Total.ToString(), "neutral", cur?.Total.ToString());
        Tile("Compliant", $"{a.Compliant} ({ComplianceContext.Percent(a.Percent)})", "success", cur != null ? $"{cur.Compliant} ({ComplianceContext.Percent(cur.Percent)})" : null);
        Tile("Pending", a.Pending.ToString(), "warning", cur?.Pending.ToString());
        Tile("Non-compliant", a.NonCompliant.ToString(), "danger", cur?.NonCompliant.ToString());
        Tile("Unknown / not evaluated", $"{a.Unknown} / {a.NotEvaluated}", "neutral");
        Tile("Exempt", a.Exempt.ToString(), "info");
        Children.Add(tiles);

        Children.Add(CUi.Text($"Estimated actions: {sim.Installs} install(s), {sim.Updates} update(s), {sim.Removals} removal(s), {sim.Restarts} possible restart(s)" +
                              (sim.Policy.Mode != EnforcementMode.Automatic ? $" — none would run in {ComplianceContext.ModeText(sim.Policy.Mode)} mode." : "."), 12.5, margin: new Thickness(0, 0, 0, 8)));
        if (sim.OperatingPolicies.Count > 0) Children.Add(CUi.Muted("Operating Policies: " + string.Join(", ", sim.OperatingPolicies), 12));
        if (sim.Replaced.Count > 0) Children.Add(CUi.Text("Replaces: " + string.Join("; ", sim.Replaced), 12, brush: "WarningBrush"));

        if (sim.Rings.Count > 0)
        {
            Children.Add(CUi.Heading("Ring schedule (for an update found now)"));
            foreach (var r in sim.Rings)
            {
                var line = $"{r.Name}: {r.Endpoints} computer(s) ({r.Windows} Windows, {r.Linux} Linux) · eligible {r.EarliestEligible:ddd d MMM HH:mm}" +
                           (r.WindowOpens != null && r.WindowOpens != r.EarliestEligible ? $", window opens {r.WindowOpens:ddd d MMM HH:mm}" : "") +
                           (r.NeedsApproval ? " · needs approval" : "") + (r.ManualPromotion ? " · manual promotion" : "");
                Children.Add(CUi.Text(line, 12.5, margin: new Thickness(0, 2, 0, 0)));
                foreach (var w in r.Warnings) Children.Add(CUi.Text("   ⚠ " + w, 12, brush: "WarningBrush"));
            }
        }
        if (sim.Warnings.Count > 0)
        {
            Children.Add(CUi.Heading("Warnings"));
            foreach (var w in sim.Warnings) Children.Add(CUi.Text("⚠ " + w, 12, brush: "WarningBrush", margin: new Thickness(0, 0, 0, 3)));
        }
        if (sim.Unsupported.Count > 0)
        {
            Children.Add(CUi.Heading("Not supported by the providers"));
            foreach (var u in sim.Unsupported) Children.Add(CUi.Muted("• " + u, 12, new Thickness(0, 0, 0, 2)));
        }
        if (sim.LockedSettings.Count > 0)
        {
            Children.Add(CUi.Heading("Operating Policy settings that would be controlled"));
            Children.Add(CUi.Muted(string.Join("; ", sim.LockedSettings), 12));
        }

        Children.Add(CUi.Heading("Computers"));
        var rows = a.Endpoints.OrderByDescending(e => e.Status == ComplianceStatus.NonCompliant).ThenBy(e => e.Name)
            .Select(e => new EndpointRow(e.Name, e.Linux ? "Linux" : "Windows", ComplianceContext.StatusText(e.Status), e.RingName ?? "", e.OperatingPolicyName ?? "", e.Outstanding, e.Reason)).ToList();
        var grid = CUi.Grid(("Computer", "Name", 160), ("OS", "Platform", 70), ("Status", "Status", 110), ("Ring", "Ring", 160), ("Operating Policy", "Policy", 150), ("Outstanding", "Outstanding", 90), ("Why", "Reason", 0));
        grid.ItemsSource = rows;
        grid.MaxHeight = compact ? 260 : 600;
        Children.Add(grid);
        var export = CUi.Button("Export CSV…", () => CUi.ExportCsv($"simulation-{sim.PolicyName}-{sim.At:yyyyMMdd-HHmm}.csv".Replace(' ', '-'), "Computer,OS,Status,Ring,Operating policy,Outstanding,Reason",
            rows.Select(r => string.Join(",", CUi.Csv(r.Name), r.Platform, r.Status, CUi.Csv(r.Ring), CUi.Csv(r.Policy), r.Outstanding, CUi.Csv(r.Reason)))), margin: new Thickness(0, 8, 0, 0));
        export.HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(export);
    }

    static string ToneBrush(string tone) => CUi.ToneKeys(tone).Strong;

    public static void Open(ComplianceEngine.SimulationResult sim) =>
        CUi.Window($"Simulation — {sim.PolicyName}", new ScrollViewer { Content = new SimulationView(sim) { Margin = new Thickness(24) }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 1100, 760).Show();
}
