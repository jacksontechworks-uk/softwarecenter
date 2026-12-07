using System.Windows;
using System.Windows.Controls;
using SoftwareCentre.Core.Linux;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre;

/// <summary>
/// Inline editing of a computer's details, used on the Computers and Policies pages. Linux: display name, address
/// (host name or IP) and SSH port — saving a new address reconnects straight away (the pinned SSH host key must still
/// match). Windows: display name; the IP address is reported by the agent at every check-in, so it updates by itself.
/// </summary>
public sealed class ComputerDetailsEditor : Border
{
    readonly TextBox _name = new();
    readonly TextBox _address = new();
    readonly TextBox _port = new() { Width = 64, Margin = new Thickness(8, 0, 0, 0) };
    readonly StackPanel _addressRow = new();
    readonly TextBlock _hostLine = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 6, 0, 0) };
    readonly Button _save = new() { Content = "Save", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
    readonly Button _undo = new() { Content = "Undo", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = false };
    string? _id;
    bool _linux;
    bool _loading;
    bool _dirty;
    (string Name, string Address, int Port) _original;

    public ComputerDetailsEditor()
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(12, 10, 12, 10);
        Margin = new Thickness(0, 12, 0, 0);
        SetResourceReference(BorderBrushProperty, "LineBrush");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _hostLine.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        _save.SetResourceReference(StyleProperty, "PrimaryButton");

        var panel = new StackPanel();
        panel.Children.Add(Label("Display name", 0));
        panel.Children.Add(_name);
        _addressRow.Children.Add(Label("Address (host name or IP) and SSH port", 8));
        var row = new DockPanel();
        DockPanel.SetDock(_port, Dock.Right);
        row.Children.Add(_port);
        row.Children.Add(_address);
        _addressRow.Children.Add(row);
        panel.Children.Add(_addressRow);
        panel.Children.Add(_hostLine);
        panel.Children.Add(_hint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(_save);
        buttons.Children.Add(_undo);
        panel.Children.Add(buttons);
        Child = panel;

        foreach (var tb in new[] { _name, _address, _port }) tb.TextChanged += (_, _) => Changed();
        _name.KeyDown += Enter;
        _address.KeyDown += Enter;
        _port.KeyDown += Enter;
        _save.Click += async (_, _) => await SaveAsync();
        _undo.Click += (_, _) => { _dirty = false; Fill(_original.Name, _original.Address, _original.Port); };
    }

    static TextBlock Label(string text, double top)
    {
        var t = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, top, 0, 3) };
        return t;
    }

    async void Enter(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter && _save.IsEnabled) { e.Handled = true; await SaveAsync(); }
    }

    void Changed()
    {
        if (_loading) return;
        _dirty = (_name.Text.Trim(), _address.Text.Trim(), int.TryParse(_port.Text.Trim(), out var p) ? p : -1) != _original;
        _save.IsEnabled = _undo.IsEnabled = _dirty;
    }

    void Fill(string name, string address, int port)
    {
        _loading = true;
        try
        {
            _name.Text = name;
            _address.Text = address;
            _port.Text = port.ToString();
        }
        finally { _loading = false; }
        _save.IsEnabled = _undo.IsEnabled = false;
    }

    /// <summary>Shows a Linux computer (keeps unsaved edits while the same computer stays selected).</summary>
    public void ShowLinux(LinuxHost h)
    {
        var same = _id == h.Id && _linux;
        _id = h.Id;
        _linux = true;
        _addressRow.Visibility = Visibility.Visible;
        _hostLine.Visibility = Visibility.Collapsed;
        _hint.Text = "Change the address if the computer's IP has changed: Software Centre reconnects straight away. Its SSH host key must still match, so a different machine at the new address is refused. Tip: use a DNS name so IP changes don't matter.";
        _original = (h.Name, h.Address, h.Port);
        if (same && _dirty) return;
        _dirty = false;
        Fill(h.Name, h.Address, h.Port);
    }

    /// <summary>Shows a Windows computer: display name editable; host name and IP addresses come from the agent.</summary>
    public void ShowWindows(ClientRecord r)
    {
        var same = _id == r.Id && !_linux;
        _id = r.Id;
        _linux = false;
        _addressRow.Visibility = Visibility.Collapsed;
        _hostLine.Visibility = Visibility.Visible;
        _hostLine.Text = $"Host name {r.Hostname} · IP {(r.IpAddresses.Count == 0 ? "not reported yet" : string.Join(", ", r.IpAddresses))} · last check-in {Ui.Relative(r.LastSeen)}";
        _hint.Text = "Leave the display name empty to show the host name. The agent reports its IP addresses at every check-in (and straight away when its network changes), so a new IP shows here by itself — the agent always connects to the server, so nothing needs re-connecting.";
        _original = (r.DisplayName ?? "", "", 0);
        if (same && _dirty) return;
        _dirty = false;
        Fill(r.DisplayName ?? "", "", 0);
        _name.Tag = r.Hostname;
    }

    async Task SaveAsync()
    {
        if (_id == null) return;
        var id = _id;
        var name = _name.Text.Trim();
        if (_linux)
        {
            if (!int.TryParse(_port.Text.Trim(), out var port) || port is < 1 or > 65535) { Ui.Error("SSH port", "Enter a port between 1 and 65535."); return; }
            var address = _address.Text.Trim();
            var moved = !address.Equals(_original.Address, StringComparison.OrdinalIgnoreCase) || port != _original.Port;
            if (!await ServerContext.RunAsync(c => c.EditLinuxHostDetailsAsync(id, new LinuxHostDetails { Name = name, Address = address, Port = port }))) return;
            _dirty = false;
            _original = (name, address, port);
            _save.IsEnabled = _undo.IsEnabled = false;
            await ServerContext.RefreshAsync();
            if (moved)
            {
                LinuxOpsMonitor.Kick();
                MainWindow.Current?.Activity?.Show(hostId: id, starting: true);
                MainWindow.Current?.ShowBanner("success", $"{name}: address changed to {address}:{port}. Reconnecting now — see the Tasks bar.");
            }
        }
        else
        {
            if (!await ServerContext.RunAsync(c => c.SetClientDetailsAsync(id, new ClientDetails { DisplayName = name.Length == 0 ? null : name }))) return;
            _dirty = false;
            _original = (name, "", 0);
            _save.IsEnabled = _undo.IsEnabled = false;
            await ServerContext.RefreshAsync();
        }
    }
}
