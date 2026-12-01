using System.Windows;
using System.Windows.Controls;

namespace SoftwareCentre.Views;

public partial class SetupPage : UserControl, IPage
{
    public string Title => "Welcome — how will this computer be used?";
    public string Subtitle => "Choose a role. You can change it later in Settings.";

    public SetupPage() => InitializeComponent();
    public Task OnShownAsync() => Task.CompletedTask;

    async void Server_Click(object sender, RoutedEventArgs e) => await RoleSetup.EnableServerAsync(Window.GetWindow(this));
    async void Client_Click(object sender, RoutedEventArgs e) => await RoleSetup.ConnectToServerAsync(Window.GetWindow(this));
    void Standalone_Click(object sender, RoutedEventArgs e) => RoleSetup.UseStandalone();
}
