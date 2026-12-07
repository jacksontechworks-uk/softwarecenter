using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre.Dialogs;

/// <summary>
/// Search Linux repositories while typing a package name, so the name is checked before it goes into a policy.
/// Results come from a managed computer of each family when there is one (its real repositories), otherwise from
/// public package indexes. Picking a result fills in the apt name, the RPM name and the display name.
/// </summary>
public sealed class LinuxPackagePicker : DialogShell
{
    readonly TextBox _query = new();
    readonly DataGrid _grid = new() { Height = 300, IsReadOnly = true, AutoGenerateColumns = false, SelectionMode = DataGridSelectionMode.Single, HeadersVisibility = DataGridHeadersVisibility.Column };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    readonly Dictionary<RepoFamily, CheckBox> _families = new();
    readonly TextBox _apt = new(), _rpm = new(), _display = new();
    readonly TextBlock _verdict = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontWeight = FontWeights.SemiBold };
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(600) };
    readonly bool _forInstall;
    int _searchNo;
    List<LinuxPackageHit> _hits = new();

    public SoftwareItem? Result { get; private set; }

    /// <param name="forInstall">Choosing a package to install on a computer now (just the name), rather than adding it to a policy.</param>
    public LinuxPackagePicker(Window? owner, string title = "Add package", IEnumerable<RepoFamily>? families = null, bool forInstall = false) : base(owner, title, 760)
    {
        _forInstall = forInstall;
        AddHeading(title);
        AddText(forInstall
            ? "Type a package name: the computer's repositories are searched as you type. Installed packages are kept up to date by the policy's updates."
            : "Type a package name: repositories are searched as you type so you can check the exact name. Choose a result to fill in the names below. Packages are installed on every computer in the policy and kept up to date.");

        var fam = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        fam.Children.Add(new TextBlock { Text = "Search:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        var wanted = (families ?? DefaultFamilies()).ToHashSet();
        foreach (var f in Enum.GetValues<RepoFamily>())
        {
            var cb = new CheckBox { Content = f switch { RepoFamily.Debian => "Debian / Ubuntu", RepoFamily.RedHat => "Red Hat / Rocky / Fedora", RepoFamily.Suse => "openSUSE", _ => "Arch" }, IsChecked = wanted.Contains(f), Margin = new Thickness(0, 0, 14, 0) };
            cb.Click += (_, _) => Search(now: true);
            _families[f] = cb;
            fam.Children.Add(cb);
        }
        Body.Children.Add(fam);

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var go = new Button { Content = "Search", Margin = new Thickness(8, 0, 0, 0) };
        go.Click += (_, _) => Search(now: true);
        DockPanel.SetDock(go, Dock.Right);
        bar.Children.Add(go);
        bar.Children.Add(_query);
        Body.Children.Add(bar);

        _grid.Columns.Add(new DataGridTextColumn { Header = "Package", Binding = new Binding(nameof(LinuxPackageHit.Name)), Width = new DataGridLength(1.1, DataGridLengthUnitType.Star), FontWeight = FontWeights.SemiBold });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Version", Binding = new Binding(nameof(LinuxPackageHit.Version)), Width = new DataGridLength(0.8, DataGridLengthUnitType.Star) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Family", Binding = new Binding(nameof(LinuxPackageHit.Family)), Width = new DataGridLength(70) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Description", Binding = new Binding(nameof(LinuxPackageHit.Summary)), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Found on", Binding = new Binding(nameof(LinuxPackageHit.Source)), Width = new DataGridLength(1.2, DataGridLengthUnitType.Star) });
        _grid.SelectionChanged += (_, _) => { if (_grid.SelectedItem is LinuxPackageHit h) Pick(h); };
        Body.Children.Add(_grid);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _status.FontSize = 11.5;
        Body.Children.Add(_status);

        var fields = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(int r, string label, TextBox box, string? tip)
        {
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 4) };
            Grid.SetRow(l, r);
            Grid.SetRow(box, r);
            Grid.SetColumn(box, 1);
            box.Margin = new Thickness(0, 4, 0, 4);
            box.ToolTip = tip;
            fields.Children.Add(l);
            fields.Children.Add(box);
        }
        Row(0, forInstall ? "Package name" : "Package name (apt / Debian, Ubuntu)", _apt, "The name used by apt, or by every system when it's the same everywhere.");
        if (!forInstall)
        {
            Row(1, "Name on RPM systems, if different", _rpm, "e.g. vim-enhanced for vim on Rocky / Alma / RHEL. Leave empty when it's the same.");
            Row(2, "Display name", _display, "Shown in Software Centre.");
        }
        Body.Children.Add(fields);
        Body.Children.Add(_verdict);

        _debounce.Tick += (_, _) => { _debounce.Stop(); Search(now: true); };
        _query.TextChanged += (_, _) => Search(now: false);
        _apt.TextChanged += (_, _) => UpdateVerdict();
        _rpm.TextChanged += (_, _) => UpdateVerdict();

        AddCancel();
        AddButton(forInstall ? "Install now" : "Add to policy", true, Accept);
        Buttons.Children.OfType<Button>().Last().IsDefault = false;
        Loaded += (_, _) => _query.Focus();
    }

    /// <summary>Families of the managed Linux computers (all three supported ones when there are none).</summary>
    static IEnumerable<RepoFamily> DefaultFamilies()
    {
        var have = (ServerContext.Snapshot?.LinuxHosts ?? new()).Select(h => LinuxPackageSearch.FamilyOf(h.Os.Family)).Where(f => f != null).Select(f => f!.Value).Distinct().ToList();
        return have.Count > 0 ? have : new[] { RepoFamily.Debian, RepoFamily.RedHat };
    }

    public string Query { get => _query.Text; set => _query.Text = value; }

    void Search(bool now)
    {
        _debounce.Stop();
        if (!now) { _debounce.Start(); return; }
        _ = SearchAsync();
    }

    async Task SearchAsync()
    {
        var q = _query.Text.Trim().ToLowerInvariant();
        var families = _families.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        if (q.Length < 2) { _status.Text = "Type at least two characters."; return; }
        if (!LinuxPackageSearch.IsValidQuery(q)) { _status.Text = "Package names use letters, digits and . + _ - only."; return; }
        if (families.Count == 0) { _status.Text = "Tick at least one repository family."; return; }
        var no = ++_searchNo;
        _status.Text = $"Searching for \"{q}\"…";
        try
        {
            using var client = AdminClient.TryCreate() ?? throw new InvalidOperationException("Run Software Centre as administrator.");
            var result = await client.SearchLinuxPackagesAsync(q, families);
            if (no != _searchNo) return;
            _hits = result.Hits;
            _grid.ItemsSource = _hits;
            var exact = _hits.Where(h => h.Exact).ToList();
            _status.Text = (_hits.Count == 0 ? $"No packages found for \"{q}\". " : exact.Count > 0 ? $"✓ \"{q}\" exists ({string.Join(", ", exact.Select(e => e.Family).Distinct())}). {_hits.Count} result(s). " : $"{_hits.Count} result(s), no exact match for \"{q}\". ")
                           + string.Join(" ", result.Notes);
            if (_apt.Text.Length == 0 && exact.FirstOrDefault() is { } first) Pick(first);
            UpdateVerdict();
        }
        catch (Exception ex)
        {
            if (no == _searchNo) _status.Text = $"Search failed: {ex.Message}";
        }
    }

    void Pick(LinuxPackageHit h)
    {
        if (h.Family is RepoFamily.RedHat or RepoFamily.Suse)
        {
            if (_forInstall || _apt.Text.Length == 0) _apt.Text = h.Name;
            else if (!_apt.Text.Equals(h.Name, StringComparison.Ordinal)) _rpm.Text = h.Name;
        }
        else
        {
            _apt.Text = h.Name;
        }
        if (!_forInstall && (_display.Text.Length == 0 || _hits.Any(x => x.Name == _display.Text))) _display.Text = h.Name;
        UpdateVerdict();
    }

    void UpdateVerdict()
    {
        var apt = _apt.Text.Trim();
        if (apt.Length == 0) { _verdict.Text = ""; return; }
        var found = _hits.Where(h => h.Name == apt).Select(h => h.Family).Distinct().ToList();
        var rpm = _rpm.Text.Trim();
        var rpmFound = rpm.Length > 0 && _hits.Any(h => h.Name == rpm && h.Family is RepoFamily.RedHat or RepoFamily.Suse);
        var searched = _families.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        var missing = searched.Where(f => !found.Contains(f) && !(rpmFound && f is RepoFamily.RedHat or RepoFamily.Suse) && f != RepoFamily.Arch).ToList();
        if (_hits.Count == 0) { _verdict.Text = ""; return; }
        _verdict.Text = missing.Count == 0
            ? $"✓ {apt}{(rpm.Length > 0 ? $" / {rpm}" : "")} found in every family searched."
            : $"⚠ \"{(missing.All(m => m is RepoFamily.RedHat or RepoFamily.Suse) && rpm.Length > 0 ? rpm : apt)}\" wasn't found for: {string.Join(", ", missing.Select(LinuxPackageSearch.FamilyLabel))}. Check the name{(_forInstall ? "" : ", or set the RPM name")}.";
        _verdict.SetResourceReference(TextBlock.ForegroundProperty, missing.Count == 0 ? "SuccessBrush" : "WarningBrush");
    }

    void Accept()
    {
        var apt = _apt.Text.Trim();
        var rpm = _rpm.Text.Trim();
        if (!LinuxOps.IsSafePackageName(apt)) { Ui.Error("Package name", "Enter a valid package name (letters, digits and . + _ : ~ -)."); return; }
        if (rpm.Length > 0 && !LinuxOps.IsSafePackageName(rpm)) { Ui.Error("Package name", "The RPM name isn't a valid package name."); return; }
        if (_hits.Count > 0 && _hits.All(h => h.Name != apt && h.Name != rpm) &&
            !Ui.Confirm("Package not found", $"\"{apt}\" wasn't found in the repositories searched. Use it anyway?", "Use anyway")) return;
        Result = new SoftwareItem
        {
            Source = PackageSource.Linux, Id = apt,
            Name = _display.Text.Trim().Length > 0 ? _display.Text.Trim() : apt,
            RpmName = rpm.Length > 0 && rpm != apt ? rpm : null,
        };
        DialogResult = true;
    }
}
