using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Dialogs;

public enum MessageKind { Info, Question, Error, Danger }

/// <summary>Shared look for all dialogs: title, body, right-aligned buttons.</summary>
public class DialogShell : Window
{
    protected readonly StackPanel Body = new();
    protected readonly StackPanel Buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

    public DialogShell(Window? owner, string title, double width = 480)
    {
        Title = title;
        Owner = owner;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = width;
        ShowInTaskbar = owner == null;
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        FontSize = 13;
        UseLayoutRounding = true;

        var root = new DockPanel();
        var footer = new Border
        {
            Background = (Brush)Application.Current.FindResource("SurfaceAltBrush"),
            BorderBrush = (Brush)Application.Current.FindResource("LineBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(20, 12, 20, 12),
            Child = Buttons,
        };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        Body.Margin = new Thickness(24, 20, 24, 20);
        root.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 640 });
        Content = root;
    }

    protected TextBlock AddHeading(string text)
    {
        var t = new TextBlock { Text = text, Style = (Style)Application.Current.FindResource("H2"), TextWrapping = TextWrapping.Wrap };
        Body.Children.Add(t);
        return t;
    }

    protected TextBlock AddText(string text, bool muted = true)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        if (muted) t.Foreground = (Brush)Application.Current.FindResource("TextSecondaryBrush");
        Body.Children.Add(t);
        return t;
    }

    protected Button AddButton(string text, bool primary, Action onClick, bool danger = false)
    {
        var b = new Button { Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        if (primary) b.Style = (Style)Application.Current.FindResource(danger ? "DangerButton" : "PrimaryButton");
        if (primary) b.IsDefault = true;
        b.Click += (_, _) => onClick();
        Buttons.Children.Add(b);
        return b;
    }

    protected void AddCancel(string text = "Cancel")
    {
        var b = new Button { Content = text, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        b.Click += (_, _) => { DialogResult = false; };
        Buttons.Children.Add(b);
    }
}

public sealed class MessageDialog : DialogShell
{
    MessageDialog(Window? owner, string title, string message, MessageKind kind, string ok) : base(owner, kind == MessageKind.Error ? "Error" : Branding.Current.ShortName, 460)
    {
        var row = new DockPanel { LastChildFill = true };
        var glyph = kind switch { MessageKind.Error or MessageKind.Danger => "", MessageKind.Question => "", _ => "" };
        var brush = kind is MessageKind.Error or MessageKind.Danger ? "DangerBrush" : "AccentBrush";
        var icon = new TextBlock { Text = glyph, Style = (Style)Application.Current.FindResource("Icon"), FontSize = 26, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
        icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("H2"), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBox { Text = message, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), Foreground = (Brush)Application.Current.FindResource("TextSecondaryBrush") });
        row.Children.Add(stack);
        Body.Children.Add(row);

        if (kind is MessageKind.Question or MessageKind.Danger)
        {
            AddCancel();
            AddButton(ok, true, () => DialogResult = true, kind == MessageKind.Danger);
        }
        else
        {
            AddButton("OK", true, () => DialogResult = true);
        }
    }

    public static bool Show(Window? owner, string title, string message, MessageKind kind, string ok = "OK")
    {
        var d = new MessageDialog(owner, title, message, kind, ok);
        return d.ShowDialog() == true;
    }
}

/// <summary>Generic form dialog: add fields, show, read values.</summary>
public sealed class FormDialog : DialogShell
{
    readonly Dictionary<string, Func<object?>> _readers = new();
    readonly List<(string key, Func<string?> validate)> _validators = new();
    readonly TextBlock _error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };

    public FormDialog(Window? owner, string title, string? intro = null, string ok = "Save", double width = 520) : base(owner, title, width)
    {
        AddHeading(title);
        if (intro != null) AddText(intro);
        AddCancel();
        AddButton(ok, true, Submit);
        Loaded += (_, _) =>
        {
            Body.Children.Add(_error);
            var first = Body.Children.OfType<FrameworkElement>().SelectMany(Descendants).OfType<Control>().FirstOrDefault(c => c is TextBox or PasswordBox);
            first?.Focus();
        };
    }

    static IEnumerable<FrameworkElement> Descendants(FrameworkElement e)
    {
        yield return e;
        if (e is Panel p)
            foreach (var c in p.Children.OfType<FrameworkElement>())
                foreach (var d in Descendants(c)) yield return d;
    }

    void Submit()
    {
        foreach (var (_, v) in _validators)
        {
            var msg = v();
            if (msg != null)
            {
                _error.Text = msg;
                _error.Visibility = Visibility.Visible;
                return;
            }
        }
        DialogResult = true;
    }

    StackPanel Field(string label)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        sp.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        Body.Children.Add(sp);
        return sp;
    }

    static void Help(StackPanel sp, string? help)
    {
        if (help != null)
            sp.Children.Add(new TextBlock { Text = help, Style = (Style)Application.Current.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
    }

    public FormDialog Text(string key, string label, string? value = null, string? help = null, bool required = false, bool multiline = false)
    {
        var sp = Field(label);
        var tb = new TextBox { Text = value ?? "", AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 70 : 0, VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center };
        sp.Children.Add(tb);
        Help(sp, help);
        _readers[key] = () => tb.Text.Trim();
        if (required) _validators.Add((key, () => tb.Text.Trim().Length == 0 ? $"{label} is required." : null));
        return this;
    }

    public FormDialog Password(string key, string label, string? help = null)
    {
        var sp = Field(label);
        var pb = new PasswordBox();
        sp.Children.Add(pb);
        Help(sp, help);
        _readers[key] = () => pb.Password;
        return this;
    }

    public FormDialog Check(string key, string label, bool value = false, string? help = null)
    {
        var cb = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 0, 0, help == null ? 12 : 2) };
        Body.Children.Add(cb);
        if (help != null) Body.Children.Add(new TextBlock { Text = help, Style = (Style)Application.Current.FindResource("Caption"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(24, 0, 0, 12) });
        _readers[key] = () => cb.IsChecked == true;
        return this;
    }

    public FormDialog Choice<T>(string key, string label, IEnumerable<(string text, T value)> options, T selected, string? help = null)
    {
        var sp = Field(label);
        var list = options.ToList();
        var cb = new ComboBox { ItemsSource = list.Select(o => o.text).ToList() };
        var idx = list.FindIndex(o => EqualityComparer<T>.Default.Equals(o.value, selected));
        cb.SelectedIndex = idx < 0 ? 0 : idx;
        sp.Children.Add(cb);
        Help(sp, help);
        _readers[key] = () => cb.SelectedIndex >= 0 ? list[cb.SelectedIndex].value : default;
        return this;
    }

    public FormDialog MultiCheck(string key, string label, IEnumerable<(string text, string value, bool isChecked)> items, string? help = null, double maxHeight = 200)
    {
        var sp = Field(label);
        var panel = new StackPanel();
        var boxes = new List<(CheckBox box, string value)>();
        foreach (var (text, value, isChecked) in items)
        {
            var c = new CheckBox { Content = text, IsChecked = isChecked, Margin = new Thickness(2, 3, 2, 3) };
            boxes.Add((c, value));
            panel.Children.Add(c);
        }
        if (boxes.Count == 0) panel.Children.Add(new TextBlock { Text = "(none available)", Style = (Style)Application.Current.FindResource("Caption") });
        sp.Children.Add(new Border
        {
            BorderBrush = (Brush)Application.Current.FindResource("LineBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4, 8, 4), Child = new ScrollViewer { Content = panel, MaxHeight = maxHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        });
        Help(sp, help);
        _readers[key] = () => boxes.Where(b => b.box.IsChecked == true).Select(b => b.value).ToList();
        return this;
    }

    public FormDialog Note(string text)
    {
        var b = new Border { Background = (Brush)Application.Current.FindResource("AccentSoftBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 14) };
        b.Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Body.Children.Add(b);
        return this;
    }

    public FormDialog Validate(Func<FormDialog, string?> rule)
    {
        _validators.Add(("*", () => rule(this)));
        return this;
    }

    public bool ShowForm() => ShowDialog() == true;

    public string S(string key) => _readers.TryGetValue(key, out var r) ? r() as string ?? "" : "";
    public bool B(string key) => _readers.TryGetValue(key, out var r) && r() is true;
    public T? V<T>(string key) => _readers.TryGetValue(key, out var r) && r() is T t ? t : default;
    public List<string> L(string key) => _readers.TryGetValue(key, out var r) && r() is List<string> l ? l : new List<string>();
}

/// <summary>Search winget + Chocolatey and pick packages (used to build software lists on the server).</summary>
public sealed class PackagePickerDialog : DialogShell
{
    readonly TextBox _query = new() { MinWidth = 300 };
    readonly ListBox _results = new() { Height = 320, SelectionMode = SelectionMode.Extended, BorderThickness = new Thickness(1) };
    readonly TextBlock _status = new() { Style = (Style)Application.Current.FindResource("Caption"), Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBox _manualId = new();
    readonly ComboBox _manualSource = new() { ItemsSource = new[] { "winget", "choco" }, SelectedIndex = 0, Width = 90, Margin = new Thickness(8, 0, 0, 0) };

    public List<SoftwareItem> Selected { get; } = new();

    public PackagePickerDialog(Window? owner) : base(owner, "Add software", 640)
    {
        AddHeading("Add software");
        AddText("Search winget and Chocolatey, then select one or more packages. Hold Ctrl or Shift to select several.");

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var go = new Button { Content = "Search", Margin = new Thickness(8, 0, 0, 0), Style = (Style)Application.Current.FindResource("PrimaryButton") };
        DockPanel.SetDock(go, Dock.Right);
        bar.Children.Add(go);
        bar.Children.Add(_query);
        Body.Children.Add(bar);
        _results.ItemTemplate = BuildTemplate();
        Body.Children.Add(_results);
        Body.Children.Add(_status);

        Body.Children.Add(new TextBlock { Text = "Or add by exact package Id", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 5) });
        var manual = new DockPanel();
        DockPanel.SetDock(_manualSource, Dock.Right);
        manual.Children.Add(_manualSource);
        manual.Children.Add(_manualId);
        Body.Children.Add(manual);

        go.Click += async (_, _) => await SearchAsync();
        _query.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; await SearchAsync(); } };

        AddCancel();
        AddButton("Add selected", true, () =>
        {
            foreach (PackageInfo p in _results.SelectedItems)
                Selected.Add(new SoftwareItem { Source = p.Source, Id = p.Id, Name = p.Name, Scope = InstallScope.Machine });
            if (_manualId.Text.Trim().Length > 0)
                Selected.Add(new SoftwareItem { Source = _manualSource.SelectedIndex == 1 ? PackageSource.Chocolatey : PackageSource.Winget, Id = _manualId.Text.Trim(), Name = _manualId.Text.Trim(), Scope = InstallScope.Machine });
            DialogResult = Selected.Count > 0;
        });
        Loaded += (_, _) => _query.Focus();
        // Avoid Enter in the search box triggering "Add selected".
        Buttons.Children.OfType<Button>().Last().IsDefault = false;
    }

    static DataTemplate BuildTemplate()
    {
        var f = new FrameworkElementFactory(typeof(StackPanel));
        f.SetValue(StackPanel.MarginProperty, new Thickness(6, 4, 6, 4));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(PackageInfo.Name)));
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        f.AppendChild(name);
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        var mb = new System.Windows.Data.MultiBinding { StringFormat = "{0}  ·  {1}  ·  {2}" };
        mb.Bindings.Add(new System.Windows.Data.Binding(nameof(PackageInfo.Id)));
        mb.Bindings.Add(new System.Windows.Data.Binding(nameof(PackageInfo.Version)));
        mb.Bindings.Add(new System.Windows.Data.Binding(nameof(PackageInfo.SourceLabel)));
        detail.SetBinding(TextBlock.TextProperty, mb);
        detail.SetValue(TextBlock.ForegroundProperty, Brushes.Gray);
        detail.SetValue(TextBlock.FontSizeProperty, 11.5);
        f.AppendChild(detail);
        return new DataTemplate { VisualTree = f };
    }

    async Task SearchAsync()
    {
        var q = _query.Text.Trim();
        if (q.Length == 0) return;
        _status.Text = "Searching…";
        try
        {
            var results = await PackageManager.SearchAsync(q);
            _results.ItemsSource = results;
            var problems = PackageManager.LastSearchProblems;
            _status.Text = results.Count > 0 ? $"{results.Count} result(s)."
                : problems.Count > 0 ? string.Join(" ", problems) + " Open Discover and use Repair winget, or add the package by exact Id below."
                : "No packages found.";
            _status.TextWrapping = TextWrapping.Wrap;
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
    }
}
