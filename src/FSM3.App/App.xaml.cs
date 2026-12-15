using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace FSM3;

public partial class App : Application
{
    internal bool PreviewMode { get; init; }
    private MainWindow? shell;
    private bool reporting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (PreviewMode) return;
        DispatcherUnhandledException += HandleException;
        string location = AppContext.BaseDirectory;
        bool portable = File.Exists(Path.Combine(location, "FSM3.portable"));
        string dir = portable ? Path.Combine(location, "FSM") :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".fsm", "FSM3");
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FSM3",
            portable ? "Portable-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(location.ToUpperInvariant())))[..16] : "Settings");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var local = Path.Combine(location, "FSM", "Users", identity.User?.Value ?? Environment.UserName);
        var store = new SettingsStore(dir, location, fallback, local, detectSystemGame: !portable);
        var options = store.Load();
        ApplyTheme(options);
        shell = new MainWindow(store, options);
        MainWindow = shell;
        shell.Show();
        SystemParameters.StaticPropertyChanged += SystemChanged;
    }

    private void SystemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (shell?.Settings.Theme == AppTheme.System && e.PropertyName is "WindowGlassColor" or "HighContrast")
            Dispatcher.InvokeAsync(() => ApplyTheme(shell.Settings));
    }

    private void HandleException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (reporting || e.Exception is OutOfMemoryException or StackOverflowException) return;
        reporting = true;
        try
        {
            e.Handled = true;
            if (shell?.IsLoaded == true) shell.Error(e.Exception);
            else
            {
                MessageBox.Show(e.Exception.GetBaseException().Message, "FSM3.10", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }
        finally { reporting = false; }
    }

    public static bool Dark { get; private set; }
    private static string? appliedAccent;

    public static void ApplyTheme(LauncherSettings options)
    {
        bool useDark = options.Theme == AppTheme.Dark ||
            options.Theme == AppTheme.System && Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is 0;
        Motion.Enabled = options.Animations;
        Motion.FollowSystem = options.FollowSystemAnimations;
        if (!System.Text.RegularExpressions.Regex.IsMatch(options.Accent, "^#[0-9a-fA-F]{6}$")) options.Accent = "#0067C0";
        if (Dark == useDark && appliedAccent == options.Accent) return;
        Dark = useDark;
        appliedAccent = options.Accent;
#pragma warning disable WPF0001
        Current.ThemeMode = useDark ? System.Windows.ThemeMode.Dark : System.Windows.ThemeMode.Light;
#pragma warning restore WPF0001
        void Set(string key, string light, string dark)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(useDark ? dark : light));
            if (Motion.Active && Current.MainWindow?.IsLoaded == true && Current.Resources[key] is SolidColorBrush old && old.Color != brush.Color)
                brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(old.Color, brush.Color,
                    TimeSpan.FromMilliseconds(key is "HeroTitle" or "HeroSubtitle" ? 360 : 230)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                    FillBehavior = FillBehavior.Stop });
            else brush.Freeze();
            Current.Resources[key] = brush;
        }
        Set("Page", "#F3F5F9", "#14161C");
        Set("Shell", "#FBFCFE", "#1A1C23");
        Set("Card", "#FFFFFF", "#22252E");
        Set("Text", "#152036", "#F4F6FB");
        Set("Muted", "#56657C", "#ADB8CC");
        Set("Divider", "#D4DCE8", "#43495A");
        Set("Edge", "#E7EBF2", "#303440");
        Set("Field", "#F4F6FA", "#2C303B");
        Set("SwitchOff", "#ACB7C9", "#576071");
        Set("Track", "#EFF2F7", "#181B22");
        Set("Chip", "#FFFFFF", "#383E4B");
        Set("HeroTitle", "#123049", "#F4F9FF");
        Set("HeroSubtitle", "#264961", "#C9E2FA");
        Set("Soft", "#F0F3F8", "#2C303B");
        Set("Hover", "#E5EBF4", "#353C4A");
        Set("Danger", "#B52737", "#FF9D9D");
        var color = (Color)ColorConverter.ConvertFromString(options.Accent);
        Set("Accent", options.Accent, options.Accent);
        static Color Mix(Color a, Color b, double amount) => Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));
        var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        gradient.GradientStops.Add(new(Mix(color, Color.FromRgb(75, 150, 255), .26), 0));
        gradient.GradientStops.Add(new(color, .5));
        gradient.GradientStops.Add(new(Mix(color, Color.FromRgb(26, 26, 130), .26), 1));
        gradient.Freeze();
        Current.Resources["LaunchBrush"] = gradient;
        Color ink = useDark ? Color.FromRgb((byte)(color.R * .42 + 145), (byte)(color.G * .42 + 145),
            (byte)(color.B * .42 + 145)) : color;
        Current.Resources["AccentInk"] = new SolidColorBrush(ink);
        Current.Resources["AccentSoft"] = new SolidColorBrush(Color.FromArgb(useDark ? (byte)60 : (byte)24, ink.R, ink.G, ink.B));
    }

    private void SwitchChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsLoaded: true } box || !Motion.Active ||
            box.Template?.FindName("Knob", box) is not FrameworkElement knob) return;
        double offset = (knob.RenderTransform as TranslateTransform)?.X ?? 0;
        Motion.Move(knob, true, 0, 265, offset + (box.IsChecked == true ? -14 : 14));
    }

    private void EnterButton(object sender, MouseEventArgs e) => Motion.Button((Button)sender, true, false);
    private void LeaveButton(object sender, MouseEventArgs e) => Motion.Button((Button)sender, false, false);
    private void PressButton(object sender, MouseButtonEventArgs e) => Motion.Button((Button)sender, true, true);
    private void ReleaseButton(object sender, MouseButtonEventArgs e) => Motion.Button((Button)sender, ((Button)sender).IsMouseOver, false);
    private void ResetButton(object sender, MouseEventArgs e) => Motion.Button((Button)sender, ((Button)sender).IsMouseOver, false);
    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not TabControl tabs || e.OriginalSource != tabs || !tabs.IsLoaded || !Motion.Active ||
            e.RemovedItems.Count == 0 || e.AddedItems.Count == 0 || e.RemovedItems[0] is not TabItem prior ||
            e.AddedItems[0] is not TabItem next || !prior.IsLoaded || !next.IsLoaded) return;
        double offset = prior.TranslatePoint(new Point(prior.ActualWidth / 2, 0), tabs).X -
            next.TranslatePoint(new Point(next.ActualWidth / 2, 0), tabs).X;
        if (next.Template?.FindName("Selection", next) is Border indicator)
        {
            var old = prior.Template?.FindName("Selection", prior) as Border;
            if (old?.RenderTransform is TranslateTransform translation) offset += translation.X;
            Motion.Move(indicator, true, 0, 310, offset);
        }
        if (tabs.Template?.FindName("PART_SelectedContentHost", tabs) is ContentPresenter presenter)
        {
            Motion.Move(presenter, true, 0, 260, -Math.Sign(offset) * 8);
            Motion.Fade(presenter, 1, 175, from: .55);
        }
    }
}
