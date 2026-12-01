using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Server;
using SoftwareCentre.Dialogs;

namespace SoftwareCentre.Views;

public partial class RulesPage : UserControl, IPage
{
    public string Title => "Assignment rules";
    public string Subtitle => "Install software lists automatically based on each computer's hostname, MAC address or domain.";

    public sealed class RuleRow
    {
        public AssignmentRule Rule { get; init; } = new();
        public bool Enabled => Rule.Enabled;
        public string Name => Rule.Name;
        public string Pattern => Rule.Match == RuleMatch.AllClients ? "(every approved client)" : Rule.Pattern;
        public string MatchText => Rule.Match switch { RuleMatch.MacAddress => "MAC address", RuleMatch.AllClients => "All clients", RuleMatch.Domain => "Domain", _ => "Hostname" };
        public string ListNames { get; init; } = "";
        public string Matches { get; init; } = "";
    }

    public RulesPage()
    {
        InitializeComponent();
        ServerContext.Changed += () => Dispatcher.BeginInvoke(Render);
    }

    public async Task OnShownAsync()
    {
        Render();
        await ServerContext.RefreshAsync();
    }

    void Render()
    {
        var s = ServerContext.Snapshot;
        if (s == null) return;
        Table.ItemsSource = s.Rules.Select(r => new RuleRow
        {
            Rule = r,
            ListNames = string.Join(", ", r.ListIds.Select(id => s.Lists.FirstOrDefault(l => l.Id == id)?.Name).Where(n => n != null)),
            Matches = Summarise(s.Clients.Where(c => c.MatchedRuleNames.Contains(r.Name)).Select(c => c.Hostname).ToList()),
        }).ToList();
        Info.Text = $"{s.Rules.Count} rule(s), {s.Rules.Count(r => r.Enabled)} enabled.";
    }

    static string Summarise(List<string> names) => names.Count == 0 ? "none yet" : names.Count <= 4 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(4))} +{names.Count - 4}";

    AssignmentRule? SelectedRule => (Table.SelectedItem as RuleRow)?.Rule;

    void New_Click(object sender, RoutedEventArgs e) => _ = EditAsync(new AssignmentRule { Id = "", Name = "", Match = RuleMatch.Hostname });

    void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is { } r) _ = EditAsync(r);
    }

    async Task EditAsync(AssignmentRule rule)
    {
        var lists = ServerContext.Snapshot?.Lists ?? new List<SoftwareList>();
        if (lists.Count == 0)
        {
            Ui.Info("Create a software list first", "Rules assign software lists. Create one under Software lists, then come back.");
            return;
        }
        var form = new FormDialog(Window.GetWindow(this), string.IsNullOrEmpty(rule.Id) ? "New assignment rule" : "Edit assignment rule")
            .Text("name", "Rule name", rule.Name, required: true)
            .Choice("match", "Match computers by", new (string, RuleMatch)[]
            {
                ("Hostname (wildcards * and ?)", RuleMatch.Hostname),
                ("MAC address", RuleMatch.MacAddress),
                ("Domain", RuleMatch.Domain),
                ("All approved clients", RuleMatch.AllClients),
            }, rule.Match)
            .Text("pattern", "Pattern(s)", rule.Pattern, "e.g. FIN-*, RECEPTION01  ·  00-15-5D-01-02-03, 00:15:5d:aa:bb:cc  ·  CONTOSO*", multiline: true)
            .MultiCheck("lists", "Software lists to install", lists.Select(l => (l.Name, l.Id, rule.ListIds.Contains(l.Id))))
            .Check("enabled", "Rule enabled", rule.Enabled)
            .Validate(f => f.V<RuleMatch>("match") != RuleMatch.AllClients && f.S("pattern").Length == 0 ? "Enter at least one pattern." : null)
            .Validate(f => f.L("lists").Count == 0 ? "Choose at least one software list." : null);
        if (!form.ShowForm()) return;

        var updated = new AssignmentRule
        {
            Id = rule.Id,
            Name = form.S("name"),
            Match = form.V<RuleMatch>("match"),
            Pattern = form.S("pattern").Replace("\r", "").Replace("\n", ", "),
            ListIds = form.L("lists"),
            Enabled = form.B("enabled"),
        };
        await ServerContext.RunAsync(c => c.SaveRuleAsync(updated));
    }

    async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is not { } r) return;
        r.Enabled = !r.Enabled;
        await ServerContext.RunAsync(c => c.SaveRuleAsync(r));
    }

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRule is not { } r) return;
        if (!Ui.Confirm("Delete rule", $"Delete rule \"{r.Name}\"? Software already installed is not removed.", "Delete", danger: true)) return;
        await ServerContext.RunAsync(c => c.DeleteRuleAsync(r.Id));
    }
}
