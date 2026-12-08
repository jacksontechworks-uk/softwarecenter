using System.Windows;
using System.Windows.Media;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

/// <summary>Discover → Linux: search Linux repositories, add packages to Linux policies or install them now.</summary>
public partial class DiscoverPage
{
    void Platform_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || PlatformLinux == null) return;
        var linux = PlatformLinux.IsChecked == true;
        WindowsSources.Visibility = ScopePanel.Visibility = InstallSelected.Visibility = Suggestions.Visibility = linux ? Visibility.Collapsed : Visibility.Visible;
        if (_client) ScopePanel.Visibility = Visibility.Collapsed;
        LinuxSources.Visibility = LinuxActions.Visibility = linux ? Visibility.Visible : Visibility.Collapsed;
        LinuxResultsBorder.Visibility = linux && LinuxResults.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Results.Visibility = linux ? Visibility.Collapsed : Visibility.Visible;
        Placeholder.Text = linux ? "Search Linux repositories, e.g. htop, nginx, git, python3…" : "Search Windows software (winget, Chocolatey), e.g. Chrome, 7-Zip, VLC…";
        // Make it obvious which repository is being searched.
        var colour = new SolidColorBrush(linux ? Color.FromRgb(0xE9, 0x54, 0x20) : Color.FromRgb(0x00, 0x78, 0xD4));
        colour.Freeze();
        SearchEdge.Background = colour;
        SearchEdge.Visibility = PlatformPanel.Visibility;
        SearchIcon.Foreground = colour;
        EmptyState.Visibility = (linux ? LinuxResults.Items.Count : _rows.Count) == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = linux ? "Find Linux packages" : "Find software";
        EmptyText.Text = linux
            ? "Searches the repositories of your managed Linux computers (exactly what they can install), or public package indexes for families you don't manage yet. Use it to check a package's exact name before adding it to a policy."
            : "Search the winget and Chocolatey catalogues. Software installed here is tracked and kept up to date by Software Centre.";
        ResultInfo.Text = linux ? "" : ResultInfo.Text;
    }

    List<RepoFamily> LinuxFamilies()
    {
        var list = new List<RepoFamily>();
        if (LxDebian.IsChecked == true) list.Add(RepoFamily.Debian);
        if (LxRedHat.IsChecked == true) list.Add(RepoFamily.RedHat);
        if (LxSuse.IsChecked == true) list.Add(RepoFamily.Suse);
        if (LxArch.IsChecked == true) list.Add(RepoFamily.Arch);
        return list;
    }

    async Task SearchLinuxAsync()
    {
        var q = QueryBox.Text.Trim().ToLowerInvariant();
        if (q.Length < 2) return;
        if (!LinuxPackageSearch.IsValidQuery(q)) { ResultInfo.Text = "Package names use letters, digits and . + _ - only."; return; }
        var families = LinuxFamilies();
        if (families.Count == 0) { ResultInfo.Text = "Tick at least one repository family."; return; }
        EmptyState.Visibility = Visibility.Visible;
        LinuxResultsBorder.Visibility = Visibility.Collapsed;
        EmptyTitle.Text = "Searching…";
        EmptyText.Text = $"Looking for \"{q}\" in Linux repositories.";
        SearchButton.IsEnabled = false;
        try
        {
            var result = await MainWindow.Current!.Busy(async () =>
            {
                using var client = AdminClient.TryCreate() ?? throw new InvalidOperationException("Run Software Centre as administrator.");
                return await client.SearchLinuxPackagesAsync(q, families);
            });
            LinuxResults.ItemsSource = result.Hits;
            var exact = result.Hits.Where(h => h.Exact).Select(h => h.Family).Distinct().ToList();
            ResultInfo.Text = (result.Hits.Count == 0 ? "No packages found. " : exact.Count > 0 ? $"✓ \"{q}\" exists ({string.Join(", ", exact)}). {result.Hits.Count} result(s). " : $"{result.Hits.Count} result(s), no exact match. ")
                              + string.Join(" ", result.Notes);
            EmptyState.Visibility = result.Hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LinuxResultsBorder.Visibility = result.Hits.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (result.Hits.Count == 0) { EmptyTitle.Text = "Nothing found"; EmptyText.Text = $"No package names match \"{q}\" in the repositories searched."; }
        }
        catch (Exception ex)
        {
            EmptyTitle.Text = "Search failed";
            EmptyText.Text = ex.Message;
        }
        finally { SearchButton.IsEnabled = true; }
    }

    List<LinuxPackageHit> SelectedLinuxHits()
    {
        var sel = LinuxResults.SelectedItems.OfType<LinuxPackageHit>().ToList();
        if (sel.Count == 0) Ui.Info("Nothing selected", "Select one or more packages in the results.");
        return sel;
    }

    async void LinuxAddToPolicy_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedLinuxHits();
        if (sel.Count == 0) return;
        var snap = ServerContext.Snapshot;
        var policies = snap?.Policies.Where(p => p.IsLinux).ToList() ?? new();
        if (policies.Count == 0) { Ui.Info("No Linux policies", "Create a Linux policy first (Policies → New policy → Linux, or Computers → Add computer → Linux)."); return; }
        var names = sel.Select(h => h.Name).Distinct().ToList();
        var form = new FormDialog(Window.GetWindow(this), "Add to a Linux policy",
                $"Adds {string.Join(", ", names)} to the policy. They're installed on its computers at their next check and kept up to date.", "Add")
            .Choice("p", "Policy", policies.Select(p => (ServerStore.PolicyPathOf(snap!.Policies, p.Id), p.Id)).OrderBy(x => x.Item1), policies[0].Id);
        if (!form.ShowForm()) return;
        var nodes = snap!.Policies.Select(n => n.Clone()).ToList();
        var policy = nodes.First(n => n.Id == form.V<string>("p"));
        var added = new List<string>();
        foreach (var name in names.Where(n => policy.Items.All(i => !i.Id.Equals(n, StringComparison.OrdinalIgnoreCase) && i.RpmName != n)))
        {
            // A Red Hat / SUSE-only hit with the same name on Debian is common; one name covers both unless they differ.
            policy.Items.Add(new SoftwareItem { Source = PackageSource.Linux, Id = name, Name = name });
            added.Add(name);
        }
        if (added.Count == 0) { Ui.Info("Already there", "Those packages are already in the policy."); return; }
        if (await ServerContext.RunAsync(c => c.ApplyPoliciesAsync(new PolicyTreeUpdate { Nodes = nodes })))
        {
            await ServerContext.RefreshAsync();
            Ui.Info("Added", $"{string.Join(", ", added)} added to \"{policy.Name}\". If a package has a different name on RPM systems, set it in the policy (double-click the package).");
        }
    }

    async void LinuxInstall_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedLinuxHits();
        if (sel.Count == 0) return;
        var hosts = ServerContext.Snapshot?.LinuxHosts ?? new();
        if (hosts.Count == 0) { Ui.Info("No Linux computers", "Add a Linux computer first (Computers → Add computer → Linux)."); return; }
        var names = sel.Select(h => h.Name).Distinct().ToList();
        var form = new FormDialog(Window.GetWindow(this), "Install on Linux computers",
                $"Installs {string.Join(", ", names)} now. They're then kept up to date by each computer's policy updates (they aren't added to the policy, so they aren't reinstalled if removed).", "Install")
            .MultiCheck("hosts", "Computers", hosts.OrderBy(h => h.Name).Select(h => ($"{h.Name}   ({h.Os.PrettyName})", h.Id, false)), maxHeight: 300);
        if (!form.ShowForm()) return;
        var ids = form.L("hosts");
        if (ids.Count == 0) return;
        if (await ServerContext.RunAsync(c => c.LinuxActionAsync(new LinuxActionRequest { Action = "install", HostIds = ids, Packages = names })))
        {
            LinuxOpsMonitor.Kick();
            MainWindow.Current?.Activity?.Show();
        }
    }
}
