using FSM3;
using ThemeMode = FSM3.Core.ThemeMode;
using FSM3.Core;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Input;

internal static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var app = new App { PreviewMode = true, ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args.Contains("--live-browser")) await TestLiveBrowserAsync(args.Contains("--device-endpoint"));
                else if (args.Contains("--interaction"))
                {
                    await TestControlsAsync();
                    await TestBrowserAsync();
                }
                else await RenderAsync(args.Contains("--live-icons"));
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        };
        return app.Run();
    }

    private static T? FindChild<T>(DependencyObject source) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T match) return match;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }

    static async Task RenderAsync(bool liveIcons)
    {
        string root = Path.GetFullPath(".check/preview");
        Directory.CreateDirectory(root);
        var store = new SettingsStore(Path.Combine(root, "config"), root);
        var settings = new LauncherSettings { Animations = false };
        settings.SwitchTo(Path.Combine(root, "game"));
        var gameFolder = new GameFolder(settings.CurrentFolder);
        settings.Selection = "1.21.1";
        Data.Save(gameFolder.Json(settings.Selection), new
        {
            id = settings.Selection, mainClass = "Test", minecraftArguments = "--demo", javaVersion = new { majorVersion = 21 }
        });
        App.ApplyTheme(settings);
        var window = new MainWindow(store, settings, true)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000, Top = -16000
        };
        window.Show();
        window.Catalog = new Catalog([new("1.21.1", "release", "", "", DateTimeOffset.UnixEpoch)], "1.21.1", "", true);
        void Capture(string name, double scale = 1)
        {
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * scale),
                (int)Math.Ceiling(window.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(root, name + ".png"));
            encoder.Save(output);
        }
        foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
        {
            settings.Theme = theme;
            App.ApplyTheme(settings);
            window.UpdateThemeIcon();
            window.Width = theme == ThemeMode.Dark ? window.MinWidth : 946;
            window.Height = theme == ThemeMode.Dark ? window.MinHeight : 576;
            foreach (var section in Enum.GetValues<Section>())
            {
                if (section == Section.Instance && window.Selected.Length == 0) continue;
                int count = section switch { Section.Download or Section.Settings or Section.Instance => 4, Section.More => 3, _ => 1 };
                for (int tab = 0; tab < count; tab++)
                {
                    window.Navigate(section, tab);
                    await Task.Delay(100);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if (window.Current != section) throw new InvalidOperationException($"Navigation failed: {section}");
                    Capture($"{theme}-{section}-{tab}");
                    Console.WriteLine($"{theme} {section} {tab}");
                }
            }
        }
        window.Navigate(Section.Game);
        var home = (FSM3.Pages.GamePage)window.PageStack.Children[0];
        foreach (int tab in new[] { 0, 2, 1 })
        {
            home.IDTab.SelectedIndex = tab;
            await Task.Delay(60);
            Capture($"SmallLogin-{tab}");
        }
        window.Width = 1020;
        window.Height = 632;
        await Task.Delay(80);
        Capture("Night");
        settings.Theme = ThemeMode.Light;
        App.ApplyTheme(settings);
        window.UpdateThemeIcon();
        window.Navigate(Section.Game);
        await Task.Delay(75);
        Capture("Day");
        Capture("Day150", 1.5);
        window.MenuToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(60);
        Capture("Expanded");
        window.MenuToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.Navigate(Section.Settings, 0);
        await Task.Delay(65);
        var prefs = (FSM3.Pages.SettingsPage)window.PageStack.Children[0];
        prefs.Tabs.SelectedIndex = 1;
        await Task.Delay(65);
        prefs.Sources.IsDropDownOpen = true;
        await Task.Delay(90);
        if (!prefs.Sources.IsDropDownOpen || prefs.Sources.ItemContainerGenerator.ContainerFromIndex(1) is not ComboBoxItem { IsVisible: true })
            throw new Exception("Source menu did not expand.");
        prefs.Sources.SelectedIndex = 1;
        prefs.Sources.IsDropDownOpen = false;
        await Task.Delay(65);
        if (!prefs.Commit() || settings.Source != DownloadSource.Official) throw new Exception("Source was not applied");
        settings.Source = DownloadSource.Automatic;
        window.Navigate(Section.Game);
        string selected = settings.Selection;
        settings.Selection = "";
        window.Navigate(Section.Game);
        await Task.Delay(55);
        Capture("Empty");
        settings.Selection = selected;
        window.Navigate(Section.Game);
        window.Width = 1278;
        window.Height = 758;
        await Task.Delay(80);
        Capture("Wide");
        window.Width = 946;
        window.Height = 576;
        settings.Animations = true;
        App.ApplyTheme(settings);
        Console.WriteLine($"Animation {Motion.Active}, Windows {SystemParameters.ClientAreaAnimation}, tier {RenderCapability.Tier >> 16}");
        if (RenderCapability.Tier > 0 && !Motion.Active) throw new Exception("Animation unexpectedly disabled");
        var clock = Stopwatch.StartNew();
        var frames = new List<double>();
        void Tick(object? sender, EventArgs e) => frames.Add(clock.Elapsed.TotalMilliseconds);
        CompositionTarget.Rendering += Tick;
        for (int i = 0; i < 32; i++)
        {
            var section = (Section)(i % 5);
            window.Navigate(section, i % 3);
            await Task.Delay(48);
            if (window.Current != section || window.PageStack.Children.Cast<UserControl>().Count(p => p.IsHitTestVisible) != 1)
                throw new InvalidOperationException($"Interrupted navigation {i} failed");
        }
        window.Navigate(Section.Game);
        var game = (FSM3.Pages.GamePage)window.PageStack.Children.Cast<UserControl>().Single(p => p.IsHitTestVisible);
        for (int i = 0; i < 12; i++)
        {
            game.IDTab.SelectedIndex = i % 3;
            window.ThemeLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.MenuToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(55);
        }
        game.IDTab.SelectedIndex = 1;
        await Task.Delay(550);
        CompositionTarget.Rendering -= Tick;
        if (window.PageStack.Children.Count != 1 || game.Opacity != 1 || window.Shield.IsHitTestVisible ||
            Math.Abs(window.nvSample.ActualWidth - 60) > 1 || game.Offline.Visibility != Visibility.Visible)
            throw new InvalidOperationException("Interrupted animation did not settle");
        if (frames.Count > 1)
        {
            var gaps = frames.Zip(frames.Skip(1), (a,b) => b-a).Order().ToArray();
            Console.WriteLine($"Offscreen render callbacks {frames.Count}, median {gaps[gaps.Length/2]:F1} ms, p95 {gaps[(int)(gaps.Length*.95)]:F1} ms");
        }
        if (window.Logs.Count > 0) throw new InvalidOperationException(string.Join("\n", window.Logs));
        Capture("AfterInterrupt");
        var translation = game.IdentityThumb.RenderTransform as TranslateTransform;
        Console.WriteLine($"Login {game.IDTab.SelectedIndex} X={translation?.X} Base={translation?.GetAnimationBaseValue(TranslateTransform.XProperty)} width={game.IdentityThumb.ActualWidth}/{game.IDTab.ActualWidth}");
        if (game.IdentityThumb.RenderTransform is not TranslateTransform thumb ||
            Math.Abs(thumb.X - game.IDTab.ActualWidth / 3) > 1)
            throw new InvalidOperationException("Login thumb did not settle on the selected method");
        settings.Animations = false;
        App.ApplyTheme(settings);
        window.Navigate(Section.Settings, 0);
        prefs.Animate.SelectedIndex = 1;
        if (!settings.FollowSystemAnimations || Motion.Active != (SystemParameters.ClientAreaAnimation && RenderCapability.Tier > 0))
            throw new Exception("Follow Windows animation mode failed");
        prefs.Animate.SelectedIndex = 0;
        if (!settings.Animations || settings.FollowSystemAnimations || Motion.Active != (RenderCapability.Tier > 0))
            throw new Exception("Always-on animation mode failed");
        prefs.Animate.SelectedIndex = 2;
        if (Motion.Active || settings.Animations) throw new Exception("Reduced motion mode failed");
        Console.WriteLine("PASS explicit motion, reduced motion and follow Windows");
        prefs.Ram.Text = "0";
        int ram = settings.Ram;
        window.Navigate(Section.Download, 0);
        if (window.Current != Section.Download || settings.Ram != ram)
            throw new Exception("Invalid RAM trapped navigation or overwrote a valid setting");
        var download = (FSM3.Pages.DownloadPage)window.PageStack.Children[0];
        var releases = Enumerable.Range(1, 96).Select(n => new RemoteVersion($"1.20.{n}", "release",
            "", "", DateTimeOffset.UnixEpoch)).ToArray();
        window.Catalog = new Catalog(releases, releases[0].Id, "", true);
        download.Refresh(0);
        download.InstanceName.Text = "Workshop";
        download.Query.Text = "no matches";
        if (download.Install.IsEnabled || download.Versions.Items.Count != 0) throw new Exception("No results left install enabled");
        download.Query.Text = "1.20.5";
        if (download.Versions.SelectedItem != (object)releases[4] || download.InstanceName.Text != "Workshop")
            throw new Exception("Filter lost exact match or custom name");
        download.Loader.SelectedIndex = 1;
        download.Loader.SelectedIndex = 0;
        await Task.Delay(260);
        if (download.Builds.SelectedItem is not LoaderBuild { Loader: ModLoader.Vanilla } ||
            download.InstanceName.Text != "Workshop" || !download.Install.IsEnabled)
            throw new Exception("Stale loader response or lost user input");
        download.Query.Clear();
        settings.Animations = true;
        App.ApplyTheme(settings);
        await Task.Delay(90);
        var scroll = FindChild<ScrollViewer>(download.Versions) ?? throw new Exception("Missing version scroller");
        scroll.ScrollToTop();
        await Task.Delay(80);
        void Wheel(int delta)
        {
            var input = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            scroll.RaiseEvent(input);
            if (!input.Handled) throw new Exception($"Unhandled wheel: {Keyboard.Modifiers}, {scroll.IsVisible}, {scroll.VerticalOffset}/{scroll.ScrollableHeight}, {scroll.CanContentScroll}, {download.Versions.Items.Count}, {VirtualizingPanel.GetScrollUnit(download.Versions)}");
        }
        if (Motion.Active && SystemParameters.WheelScrollLines > 0)
        {
            for (int repeat = 0; repeat < 5; ++repeat) { Wheel(-120); await Task.Delay(22); }
            await Task.Delay(520);
            var lower = scroll.VerticalOffset;
            if (lower < 2) throw new Exception($"Wheel did not scroll: {scroll.VerticalOffset}/{scroll.ScrollableHeight}, visible={scroll.IsVisible}, active={Motion.Active}");
            Wheel(-120);
            await Task.Delay(20);
            Wheel(120);
            Wheel(120);
            await Task.Delay(510);
            if (scroll.VerticalOffset >= lower) throw new Exception("Wheel failed to reverse");
        }
        Console.WriteLine("PASS interruptions, login thumb, invalid settings, exact filter, loader cancellation, custom name, wheel");
        if (!ProjectIcon.Allowed(new Uri("https://cdn.modrinth.com/img.png")) ||
            ProjectIcon.Allowed(new Uri("https://cdn.modrinth.com.invalid/img.png")) ||
            ProjectIcon.Allowed(new Uri("http://media.forgecdn.net/img.png")) ||
            ProjectIcon.Decode(File.ReadAllBytes("src/FSM3.App/Assets/Steve.png")) is not { IsFrozen: true, PixelWidth: <= 96 })
            throw new Exception("Thumbnail rules or image decoding failed.");
        if (liveIcons)
        {
            window.Width = 1020;
            window.Height = 632;
            settings.Animations = false;
            App.ApplyTheme(settings);
            download.Tabs.SelectedIndex = 1;
            using var network = new Network();
            string? apiKey = Environment.GetEnvironmentVariable("FSM3_CURSEFORGE_KEY");
            var service = new ResourceCatalog(network, apiKey ?? "");
            using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            foreach (var provider in new[] { Provider.Modrinth, Provider.CurseForge })
            {
                if (provider == Provider.CurseForge && string.IsNullOrWhiteSpace(apiKey)) continue;
                download.ProviderBox.SelectedIndex = (int)provider;
                var projects = (await service.SearchAsync("", new ResourceFilter(ResourceType.Mod, settings.Selection,
                    Provider: provider), 0, timeoutSource.Token)).ToArray();
                download.Hits.ItemsSource = projects;
                download.Hits.SelectedIndex = 0;
                download.SearchNote.Text = "";
                window.UpdateLayout();
                int icons = 0;
                var timeout = Stopwatch.StartNew();
                do
                {
                    await Task.Delay(180);
                    icons = projects.Select(p => download.Hits.ItemContainerGenerator.ContainerFromItem(p))
                        .OfType<ListBoxItem>().Count(row => FindChild<ProjectIcon>(row)?.Background is ImageBrush);
                } while (icons < 5 && timeout.ElapsedMilliseconds < 11000);
                Capture(provider.ToString());
                Console.WriteLine($"Search {provider}: {projects.Length} projects, {icons} thumbnails");
                if (icons == 0) throw new Exception($"No icons displayed for {provider}.");
                download.Hits.ItemsSource = null;
            }
        }
        settings.Animations = false;
        App.ApplyTheme(settings);
        window.Navigate(Section.Game);
        window.Width = 1020;
        window.Height = 632;
        window.Error(new UnauthorizedAccessException("denied in isolated UI test"));
        await Task.Delay(100);
        Capture("AccessWarning");
        if (!window.Warning.IsVisible || !window.IsEnabled || !window.CloseButton.IsEnabled ||
            window.OwnedWindows.Count != 0 || !window.Logs[^1].Contains("denied in isolated UI test"))
            throw new Exception("Access failure opened a dialog or lost detail");
        if (!window.WarningText.Text.Contains("权限") || window.WarningText.Text.Contains("占用") ||
            !window.Logs[^1].Contains("Windows 5")) throw new Exception("Permission warning mislabeled as a lock");
        window.Error(new IOException("locked fixture.jar", unchecked((int)0x80070020)));
        if (!window.WarningText.Text.Contains("占用") || !window.Logs[^1].Contains("Windows 32") ||
            !window.Logs[^1].Contains("fixture.jar")) throw new Exception("Missing file sharing detail");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Error(new InvalidOperationException("文件目录不可写，请检查设置并选择另一个游戏目录。" + new string('长', 250) + "\n详细信息"));
        await Task.Delay(80);
        Capture("LongWarning");
        double right = window.Warning.TranslatePoint(new Point(window.Warning.ActualWidth, 0), window).X;
        double logLeft = window.LogLink.TranslatePoint(new Point(0, 0), window).X;
        if (right > logLeft || window.WarningText.Text.Contains("详细信息") || !window.Logs[^1].Contains("详细信息"))
            throw new Exception("Long warning overlapped the toolbar or lost log detail");
        window.Warning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (window.Current != Section.More || window.Warning.IsVisible ||
            window.PageStack.Children[0] is not FSM3.Pages.MorePage more || more.Tabs.SelectedIndex != 1)
            throw new Exception("Warning did not open logs");
        Console.WriteLine("PASS non-blocking warning, long message, title bar bounds and log link");
        string folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        string fallback = Path.Combine(folder, "alternative");
        var blocked = new SettingsStore(folder, folder, fallback);
        Directory.CreateDirectory(blocked.FilePath);
        var options = new LauncherSettings { Player = "TestPlayer", Animations = false };
        options.SwitchTo(Path.Combine(folder, "game"));
        blocked.Save(options);
        if (new SettingsStore(folder, folder, fallback).Load().Player != options.Player)
            throw new Exception("Fallback settings were not restored.");
        Directory.CreateDirectory(Path.Combine(folder, "accounts.dat"));
        var vault = new Vault([folder, fallback]);
        vault.Load();
        var testAccount = new PlayerSession { Name = "TestAccount", Uuid = Guid.NewGuid().ToString("N"),
            Kind = LoginKind.Microsoft, ClientId = LauncherSettings.DefaultClientId };
        string fakeRefresh = Guid.NewGuid().ToString();
        vault.Put(new MicrosoftLogin(testAccount, fakeRefresh));
        var reopened = new Vault([folder, fallback]);
        reopened.Load();
        if (reopened.Accounts.Single().Refresh != fakeRefresh ||
            File.ReadAllText(Path.Combine(fallback, "accounts.dat")).Contains(fakeRefresh))
            throw new Exception("Encrypted account was not restored from fallback.");
        reopened.Remove(testAccount.Uuid);
        reopened.Load();
        if (reopened.Accounts.Count > 0) throw new Exception("Removed account returned");
        var inaccessible = Path.Combine(folder, "private");
        var badFile = Path.Combine(inaccessible, "accounts.dat");
        Data.Write(badFile, [1, 2, 3, 4]);
        var corrupt = new Vault([inaccessible, Path.Combine(folder, "another-profile")]);
        corrupt.Load();
        if (!corrupt.ReadFailed) throw new Exception("An unreadable vault was silently accepted");
        corrupt.Put(new MicrosoftLogin(testAccount, fakeRefresh));
        if (!File.ReadAllBytes(badFile).SequenceEqual(new byte[] { 1, 2, 3, 4 }))
            throw new Exception("Unreadable accounts were overwritten");
        Console.WriteLine("PASS account fallback, DPAPI round trip, account removal and corrupt vault preservation");
        var readOnly = new SettingsStore(folder, folder, Path.Combine(folder, "blocked"));
        Directory.CreateDirectory(Path.Combine(folder, "blocked", "settings.json"));
        var test = new MainWindow(readOnly, options)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000, Top = -16000
        };
        test.Show();
        for (int i = 0; i < 5; ++i)
        {
            test.ThemeLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            test.Navigate(Section.Settings);
            test.Navigate(Section.Game);
            if (test.Current != Section.Game) throw new Exception("Save failure blocked navigation");
        }
        test.Navigate(Section.Settings);
        bool closed = false;
        test.Closed += (_, _) => closed = true;
        test.Close();
        Console.WriteLine($"On return: Closed={closed}, IsLoaded={test.IsLoaded}, IsVisible={test.IsVisible}, logs={test.Logs.Count}");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine($"After idle: Closed={closed}, IsLoaded={test.IsLoaded}, IsVisible={test.IsVisible}, logs={test.Logs.Count}");
        if (!closed || test.IsVisible || Application.Current.Windows.Cast<Window>().Contains(test))
            throw new Exception("The window stayed open");
        if (test.Logs.Count != 1) throw new Exception("Unexpected log entries: " + string.Join(" / ", test.Logs));
        Console.WriteLine("PASS fallback reload, denied writes, navigation, one warning, close");
    }
}
