using System.Windows.Media;
using SoftwareCentre.Core.Packages;
using SoftwareCentre.Core.Protocol;

namespace SoftwareCentre.Views;

/// <summary>Bindable wrapper around a package for lists and grids.</summary>
public sealed class PackageRow : ObservableObject
{
    bool _selected;
    string? _status;
    bool _canAct = true;
    string _actionText = "Install";

    public PackageRow(PackageInfo info) => Info = info;

    public PackageInfo Info { get; }
    public string Name => Info.Name;
    public string Id => Info.Id;
    public string? Version => Info.Version;
    public string? AvailableVersion => Info.AvailableVersion;
    public string SourceLabel => Info.SourceLabel;
    public bool IsManaged => Info.IsManaged;
    public string ManagedText => Info.IsManaged ? $"Managed ({(Info.ManagedScope == InstallScope.Machine ? "all users" : "user")})" : "";
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim()[0].ToString().ToUpperInvariant();
    public Brush AvatarBrush => Ui.AvatarBrush(Info.Id);

    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string? Status { get => _status; set => Set(ref _status, value); }
    public bool CanAct { get => _canAct; set => Set(ref _canAct, value); }
    public string ActionText { get => _actionText; set => Set(ref _actionText, value); }

    public SoftwareItem ToItem() => new() { Source = Info.Source, Id = Info.Id, Name = Info.Name, Scope = InstallScope.Machine };
}
