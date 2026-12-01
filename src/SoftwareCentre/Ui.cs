using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoftwareCentre.Core;
using SoftwareCentre.Core.Agent;
using SoftwareCentre.Core.Server;

namespace SoftwareCentre;

public enum AppMode { Setup, Standalone, Server, Client }

public static class AppModeDetector
{
    public static AppMode Detect(bool forceClient)
    {
        if (forceClient) return AppMode.Client;
        if (ServerRoleInstaller.IsInstalled) return AppMode.Server;
        if (AgentInstaller.IsInstalled) return AppMode.Client;
        // Client/server is the default way to run; standalone has to be chosen explicitly in first-run setup.
        return Core.AppSettings.Current.StandaloneMode ? AppMode.Standalone : AppMode.Setup;
    }
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public static class Ui
{
    public static Color ParseColor(string? hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex ?? ""); } catch { return fallback; }
    }

    public static bool IsDark { get; private set; }
    public static event Action? ThemeChanged;

    /// <summary>Loads the light or dark palette plus the shared styles (palette first, so styles can find its brushes).</summary>
    public static void LoadTheme(Application app, bool dark)
    {
        IsDark = dark;
        app.Resources.MergedDictionaries.Clear();
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/SoftwareCentre;component/Themes/{(dark ? "Dark" : "Light")}.xaml") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/SoftwareCentre;component/Themes/Theme.xaml") });
        ApplyBranding(app);
        if (!_titleBarHooked)
        {
            _titleBarHooked = true;
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) => { if (sender is Window w) ApplyTitleBar(w); }));
        }
    }

    static bool _titleBarHooked;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Dark or light Windows title bar to match the theme (Windows 10 20H1+ / Windows 11).</summary>
    public static void ApplyTitleBar(Window w)
    {
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (handle == IntPtr.Zero) return;
            var value = IsDark ? 1 : 0;
            DwmSetWindowAttribute(handle, 20, ref value, sizeof(int));
        }
        catch { }
    }

    /// <summary>Switches between light and dark while the app is running (all colours are dynamic resources).</summary>
    public static void SetDarkMode(bool dark)
    {
        if (dark == IsDark) return;
        IsDark = dark;
        var app = Application.Current;
        app.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"pack://application:,,,/SoftwareCentre;component/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        ApplyBranding(app);
        AppSettings.Current.DarkMode = dark;
        AppSettings.Current.Save();
        foreach (Window w in app.Windows) ApplyTitleBar(w);
        ThemeChanged?.Invoke();
    }

    public static void ApplyBranding(Application app)
    {
        var b = Branding.Current;
        var accent = ParseColor(b.AccentColor, Color.FromRgb(0x0F, 0x6C, 0xBD));
        if (IsDark)
        {
            // Lighter accent for text and icons on dark surfaces; soft accent is a dark tint for selections.
            var surface = Color.FromRgb(0x17, 0x1D, 0x26);
            var bright = Blend(accent, Colors.White, 0.22);
            app.Resources["AccentBrush"] = Frozen(bright);
            app.Resources["AccentDarkBrush"] = Frozen(accent);
            app.Resources["AccentSoftBrush"] = Frozen(Blend(accent, surface, 0.72));
        }
        else
        {
            app.Resources["AccentBrush"] = Frozen(accent);
            app.Resources["AccentDarkBrush"] = Frozen(Blend(accent, Colors.Black, 0.18));
            app.Resources["AccentSoftBrush"] = Frozen(Blend(accent, Colors.White, 0.88));
        }
    }

    static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public static ImageSource Logo()
    {
        var path = Branding.Current.ResolvedLogoPath;
        try
        {
            if (path != null && File.Exists(path))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
        }
        catch { }
        return new BitmapImage(new Uri("pack://application:,,,/SoftwareCentre;component/Assets/logo.png"));
    }

    static Window? Owner => Application.Current?.MainWindow is { IsLoaded: true } w ? w : null;

    public static void Info(string title, string message) => Dialogs.MessageDialog.Show(Owner, title, message, Dialogs.MessageKind.Info);
    public static void Error(string title, string message) => Dialogs.MessageDialog.Show(Owner, title, message, Dialogs.MessageKind.Error);
    public static bool Confirm(string title, string message, string ok = "Continue", bool danger = false) =>
        Dialogs.MessageDialog.Show(Owner, title, message, danger ? Dialogs.MessageKind.Danger : Dialogs.MessageKind.Question, ok);

    public static void CopyToClipboard(string text)
    {
        try { Clipboard.SetText(text); } catch { }
    }

    public static string Relative(DateTimeOffset? when)
    {
        if (when == null) return "never";
        var d = DateTimeOffset.Now - when.Value;
        if (d.TotalSeconds < 60) return "just now";
        if (d.TotalMinutes < 60) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalHours < 24) return $"{(int)d.TotalHours} h ago";
        if (d.TotalDays < 14) return $"{(int)d.TotalDays} d ago";
        return when.Value.LocalDateTime.ToString("d MMM yyyy");
    }

    static readonly Color[] AvatarColors =
    {
        Color.FromRgb(0x0F, 0x6C, 0xBD), Color.FromRgb(0x8E, 0x44, 0xAD), Color.FromRgb(0x16, 0xA0, 0x85), Color.FromRgb(0xD3, 0x54, 0x00),
        Color.FromRgb(0xC0, 0x39, 0x2B), Color.FromRgb(0x27, 0xAE, 0x60), Color.FromRgb(0x2C, 0x3E, 0x50), Color.FromRgb(0xB7, 0x95, 0x0B),
    };

    public static Brush AvatarBrush(string key)
    {
        int h = 0;
        foreach (var c in key) h = (h * 31 + c) & 0x7FFFFFFF;
        return Frozen(AvatarColors[h % AvatarColors.Length]);
    }
}

/// <summary>Maps semantic keys (success/warning/danger/info/neutral/accent) to brushes for badges and dots.</summary>
public sealed class ToneBrushConverter : IValueConverter
{
    public bool Soft { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var tone = value?.ToString()?.ToLowerInvariant() ?? "neutral";
        var key = tone switch
        {
            "success" or "online" or "approved" => Soft ? "SuccessSoftBrush" : "SuccessBrush",
            "warning" or "pending" or "prestaged" => Soft ? "WarningSoftBrush" : "WarningBrush",
            "danger" or "error" or "offline" or "rejected" => Soft ? "DangerSoftBrush" : "DangerBrush",
            "accent" or "info" => Soft ? "AccentSoftBrush" : "AccentBrush",
            _ => Soft ? "NeutralSoftBrush" : "TextSecondaryBrush",
        };
        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value == null || (value is string s && s.Length == 0) || (value is bool b && !b) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
