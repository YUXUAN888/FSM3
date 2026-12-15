using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FSM3;
using FSM3.Core;
using FSM3.Pages;

internal static partial class Program
{
    private static async Task TestControlsAsync()
    {
        string folder = Path.GetFullPath(Path.Combine(".check", "controls-" + Guid.NewGuid().ToString("N")));
        var tail = new List<string>();
        using (var output = new GameOutput(tail.Add))
        {
            for (int i = 0; i < 100000; i++) output.Report("line-" + i);
            if (tail.Count != 0) throw new Exception("Game output invoked the UI synchronously");
        }
        if (tail.Count != GameOutput.Capacity || !tail[0].EndsWith("line-99200") || !tail[^1].EndsWith("line-99999"))
            throw new Exception("Game log buffer dropped recent output");
        Console.WriteLine("PASS 100,000 log lines yield a bounded ordered UI tail");
        var settings = new LauncherSettings { Animations = false };
        settings.SwitchTo(Path.Combine(folder, "game"));
        const string version = "1.21.1";
        var game = new GameFolder(settings.CurrentFolder);
        Data.Save(game.Json(version), new { id = version, mainClass = "Test", minecraftArguments = "--demo" });
        App.ApplyTheme(settings);
        var window = new MainWindow(new SettingsStore(folder, folder), settings, true)
        {
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000, Top = -16000
        };
        window.Show();
        try
        {
            window.Navigate(Section.Settings, 1);
            await Layout();
            var prefs = (SettingsPage)window.PageStack.Children[0];
            await TryCombo(prefs.Sources);
            prefs.Tabs.SelectedIndex = 2;
            await Layout();
            await TryCombo(prefs.Theme);
            await TryCombo(prefs.Animate);
            settings.Animations = false;
            App.ApplyTheme(settings);
            window.Catalog = new Catalog([new(version, "release", "", "", DateTimeOffset.UnixEpoch)], version, "", true);
            window.Navigate(Section.Download, 0);
            await Layout();
            var download = (DownloadPage)window.PageStack.Children[0];
            await TryCombo(download.Category);
            await TryCombo(download.Loader);
            download.Builds.ItemsSource = new LoaderBuild[] {
                new(ModLoader.Fabric, "0.16.5", true, ""), new(ModLoader.Fabric, "0.16.6", true, "") };
            download.Builds.IsEnabled = true;
            download.Builds.SelectedIndex = 0;
            await Layout();
            await TryCombo(download.Builds);
            download.Tabs.SelectedIndex = 1;
            await Layout();
            await TryCombo(download.ProviderBox);
            await TryCombo(download.TypeBox);
            window.Navigate(Section.Instance, 0);
            await Layout();
            var instance = (InstancePage)window.PageStack.Children[0];
            await TryCombo(instance.Icons);
            await TryEscape(instance.Icons, window);
            instance.Tabs.SelectedIndex = 1;
            await Layout();
            await TryCombo(instance.ContentType);
            await TryBatchAsync(instance, window, game);
            for (int i = 0; i < 2; i++)
                window.Vault.Put(new MicrosoftLogin(new PlayerSession
                {
                    Name = "Test" + i, Uuid = Guid.NewGuid().ToString("N"),
                    Kind = LoginKind.Microsoft, ClientId = LauncherSettings.DefaultClientId
                }, Guid.NewGuid().ToString("N")));
            window.Settings.AccountId = window.Vault.Accounts[0].Uuid;
            window.Navigate(Section.Game);
            var home = (GamePage)window.PageStack.Children[0];
            home.IDTab.SelectedIndex = 0;
            await Layout();
            await TryCombo(home.AccountsList);
            if (window.Settings.AccountId != window.Vault.Accounts[0].Uuid)
                throw new Exception("Account switch did not retain the chosen ID");
            Console.WriteLine("PASS all 11 combo boxes, text/chevron hit testing, press, release, selection and dismissal");
        }
        finally { window.Close(); }
    }

    private static async Task TryBatchAsync(InstancePage instance, MainWindow host, GameFolder folder)
    {
        var dir = LocalContent.DirectoryFor(folder.Root, ResourceType.Mod);
        Data.Write(Paths.Under(dir, "first.jar"), [1, 2, 3]);
        Data.Write(Paths.Under(dir, "second.jar.disabled"), [4, 5, 6]);
        instance.ContentType.SelectedIndex = 1;
        instance.ContentType.SelectedIndex = 0;
        async Task WaitForList(int enabled)
        {
            for (int i = 0; i < 80; i++)
            {
                await Layout();
                if (!host.Busy && instance.Mods.Items.Count == 2 &&
                    instance.Mods.Items.Cast<InstalledContent>().Count(x => x.Enabled) == enabled) return;
            }
            throw new Exception($"Batch selection did not settle ({instance.Mods.Items.Count}, {host.Logs.LastOrDefault()})");
        }
        await WaitForList(1);
        instance.Mods.SelectAll();
        if (!instance.EnableSelected.IsVisible || instance.ChangeFile.IsVisible || !instance.Toggle.IsEnabled)
            throw new Exception("Mixed selection actions unavailable");
        instance.EnableSelected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForList(2);
        if (instance.Mods.SelectedItems.Count != 2 || instance.EnableSelected.IsVisible)
            throw new Exception("Batch enable lost selection");
        instance.Toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForList(0);
        instance.Search.Text = "second";
        if (instance.Mods.Items.Count != 1 || instance.Mods.SelectedItems.Count != 0 || instance.Toggle.IsEnabled || !instance.ChangeFile.IsVisible)
            throw new Exception("Filtered results retained stale selection");
        instance.Mods.SelectedIndex = 0;
        if (!instance.ChangeFile.IsEnabled || instance.Toggle.Content?.ToString() != "启用")
            throw new Exception($"Single item actions did not recover: {instance.Mods.SelectedItems.Count} items / {instance.Toggle.Content} / {instance.ChangeFile.IsEnabled}");
        Console.WriteLine("PASS cancelled scans, mixed multi-selection, enable and disable all, filter and reselect");
    }

    private static async Task Layout()
    {
        await Task.Delay(40);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static async Task TryEscape(ComboBox box, MainWindow owner)
    {
        int before = box.SelectedIndex;
        var section = owner.Current;
        box.Focus();
        var source = PresentationSource.FromVisual(box) ?? throw new InvalidOperationException();
        void KeyPress(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            box.RaiseEvent(args);
            if (args.Handled) return;
            args.RoutedEvent = Keyboard.KeyDownEvent;
            box.RaiseEvent(args);
        }
        KeyPress(Key.F4);
        await Layout();
        if (!box.IsDropDownOpen) throw new Exception("F4 did not open the dropdown");
        KeyPress(Key.Escape);
        await Layout();
        if (box.IsDropDownOpen || owner.Current != section || box.SelectedIndex != before)
            throw new Exception($"Escape should dismiss the list without leaving {section} (now {owner.Current})");
        Console.WriteLine("PASS F4 and Escape preserve screen and selection");
    }

    private static void MouseInput(UIElement target, RoutedEvent kind) =>
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = kind });

    // Drive the same hit target as a pointer, not IsDropDownOpen or the accessibility expand action.
    private static async Task TryCombo(ComboBox box)
    {
        box.BringIntoView();
        await Layout();
        var toggle = FindChild<ToggleButton>(box);
        var popup = box.Template?.FindName("PART_Popup", box) as Popup;
        if (!box.IsEnabled || !box.IsVisible || box.ActualWidth < 10 || toggle == null || popup == null ||
            Math.Abs(toggle.ActualWidth - box.ActualWidth) > 1 || Math.Abs(toggle.ActualHeight - box.ActualHeight) > 1)
            throw new Exception($"{box.Name} input surface does not cover its field");
        var root = Window.GetWindow(box);
        foreach (var (x, index) in new[] { (20d, 1), (box.ActualWidth - 15, 0) })
        {
            var point = box.TranslatePoint(new Point(x, box.ActualHeight * .5), root);
            if (root.InputHitTest(point) is not UIElement target || !toggle.IsAncestorOf(target))
                throw new Exception($"{box.Name} at {x} missed the toggle");
            MouseInput(target, Mouse.MouseDownEvent);
            await Layout();
            MouseInput(target, Mouse.MouseUpEvent);
            await Layout();
            if (!box.IsDropDownOpen || !popup.IsOpen ||
                box.ItemContainerGenerator.ContainerFromIndex(index) is not ComboBoxItem { IsVisible: true } item ||
                item.ActualHeight < 8 || item.ActualWidth < box.ActualWidth - 24)
                throw new Exception($"{box.Name} at {x} did not stay open with visible items");
            if (item.InputHitTest(new Point(item.ActualWidth * .5, item.ActualHeight * .5)) is not UIElement choice)
                throw new Exception($"{box.Name} missing choice");
            MouseInput(choice, Mouse.MouseDownEvent);
            MouseInput(choice, Mouse.MouseUpEvent);
            await Layout();
            if (box.IsDropDownOpen || popup.IsOpen || box.SelectedIndex != index || Mouse.Captured == box)
                throw new Exception($"{box.Name} failed to commit {index} and close: selected={box.SelectedIndex}, open={box.IsDropDownOpen}");
        }
        Console.WriteLine($"PASS {box.Name} {box.ActualWidth:N0}x{box.ActualHeight:N0}");
    }
}
