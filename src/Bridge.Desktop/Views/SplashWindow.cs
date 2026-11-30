using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Bridge.Core.Util;

namespace Bridge.Desktop.Views;

/// <summary>Borderless start-up splash: logo, product name, version and build number, and a status line.</summary>
public sealed class SplashWindow : Window
{
    private readonly TextBlock _status;

    public SplashWindow(BuildInfo build)
    {
        Title = "Starting AI Browser Bridge";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Topmost = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/app.ico"));
        AutomationProperties_SetId(this, "SplashWindow");

        var white = Brushes.White;
        var subtle = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        var faint = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));

        var logo = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/Assets/logo-256.png")),
            Width = 88, Height = 88, Margin = new Thickness(0, 0, 0, 18), HorizontalAlignment = HorizontalAlignment.Left,
        };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        logo.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.35 };

        _status = new TextBlock { Text = "Starting…", Foreground = subtle, FontSize = 12, Margin = new Thickness(0, 26, 0, 0) };
        _status.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "SplashStatus");

        var version = new TextBlock { Text = $"Version {build.Version}  ·  Build {build.BuildNumber}", Foreground = white, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) };
        version.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, "SplashVersion");
        var detail = build.Commit is null ? "" : $"Commit {build.Commit}{(build.LocalChanges ? " + local changes" : "")}";
        if (build.BuiltUtc is { } t) detail += (detail.Length > 0 ? "  ·  " : "") + $"Built {t.ToLocalTime():yyyy-MM-dd HH:mm}";

        var stack = new StackPanel
        {
            Children =
            {
                logo,
                new TextBlock { Text = "AI Browser Bridge", Foreground = white, FontSize = 28, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = "Governed browser access for AI agents", Foreground = subtle, FontSize = 14, Margin = new Thickness(0, 4, 0, 0) },
                version,
                new TextBlock { Text = detail, Foreground = faint, FontSize = 11.5, Margin = new Thickness(0, 3, 0, 0) },
                _status,
                new ProgressBar
                {
                    IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 8, 0, 0), BorderThickness = new Thickness(0),
                    Foreground = white, Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                },
            },
        };

        Content = new Border
        {
            Width = 480,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(40, 36, 40, 30),
            Margin = new Thickness(16), // room for the shadow
            Background = new LinearGradientBrush(Color.FromRgb(0x14, 0x3E, 0x8C), Color.FromRgb(0x0B, 0x6E, 0x7C), new Point(0, 0), new Point(1, 1)),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Opacity = 0.4 },
            Child = stack,
        };
        TextElement_SetFont((Border)Content);
    }

    public void SetStatus(string text) => _status.Text = text;

    private static void AutomationProperties_SetId(DependencyObject o, string id) =>
        o.SetValue(System.Windows.Automation.AutomationProperties.AutomationIdProperty, id);

    private static void TextElement_SetFont(DependencyObject o) =>
        o.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, new FontFamily("Segoe UI Variable Display, Segoe UI"));
}
