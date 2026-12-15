using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FSM3;
using FSM3.Core;

internal static partial class Program
{
    private static async Task TestBrowserAsync()
    {
        const string link = "https://www.microsoft.com/link";
        var time = TimeSpan.FromSeconds(4);
        int sent = 0, fallback = 0;
        Task Shell(Uri uri)
        {
            if (uri.AbsoluteUri != link) throw new Exception("Unexpected link");
            fallback++;
            return Task.CompletedTask;
        }
        var none = new Browser(_ => Task.FromResult(false), Shell, time);
        if (await none.OpenAsync(link) != BrowserResult.Opened || fallback != 1) throw new Exception("Shell fallback missing");
        var fail = new Browser(_ => throw new InvalidOperationException(), Shell, time);
        if (await fail.OpenAsync(link) != BrowserResult.Opened || fallback != 2) throw new Exception("Failed browser activation not recovered");
        var pending = new TaskCompletionSource<bool>();
        var slow = new Browser(_ => pending.Task, Shell, TimeSpan.FromMilliseconds(90));
        if (await slow.OpenAsync(link) != BrowserResult.Delayed || fallback != 2) throw new Exception("Duplicate launch on timeout");
        pending.SetResult(true);
        var broken = new Browser(_ => Task.FromResult(false), _ => throw new InvalidOperationException(), time);
        if (await broken.OpenAsync(link) != BrowserResult.NotAvailable) throw new Exception("Failure not reported");
        var cancelled = new CancellationTokenSource();
        var closing = new Browser(_ => { cancelled.Cancel(); return Task.FromResult(false); }, Shell, time);
        if (await closing.OpenAsync(link, cancelled.Token) != BrowserResult.Cancelled || fallback != 2)
            throw new Exception("Dispatched browser after cancellation");
        foreach (string url in new[] { "file:///c:/test", "http://www.microsoft.com", "https://user@example.com" })
        {
            try { await none.OpenAsync(url); throw new Exception("Unacceptable URI opened"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS browser fallback, cancellation, timeout, failed handlers and invalid URLs");

        var root = Path.GetFullPath(Path.Combine(".check", "links-" + Guid.NewGuid().ToString("N")));
        var settings = new LauncherSettings { Animations = false };
        settings.SwitchTo(Path.Combine(root, "game"));
        App.ApplyTheme(settings);
        var owner = new MainWindow(new SettingsStore(root, root), settings, true)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -16000, Top = -16000
        };
        owner.Show();
        try
        {
            var device = new DevicePrompt(link, "TEST-ONLY", 900);
            var browser = new Browser(uri =>
            {
                sent++;
                return Task.FromResult(uri.AbsoluteUri == link);
            }, Shell, time);
            var view = Dialogs.Device(owner, device, browser);
            await Task.Delay(260);
            if (sent != 1 || fallback != 2) throw new Exception("Device window did not open the verification URL exactly once");
            CaptureDialog(view, "TestDevice");
            view.Close();
            var error = Dialogs.Device(owner, device, broken);
            await Task.Delay(240);
            CaptureDialog(error, "TestDeviceFailure");
            if (!error.IsVisible || !owner.IsEnabled) throw new Exception("Browser failure blocked the launcher");
            error.Close();
            Dialogs.Website(owner, "https://example.com/very-long/" + new string('x', 240), BrowserResult.NotAvailable);
            await Task.Delay(150);
            CaptureDialog(owner.OwnedWindows.Cast<Window>().Single(), "TestWebFailure");
            owner.OwnedWindows.Cast<Window>().Single().Close();
            Console.WriteLine("PASS one automatic open of a code-free URL and usable manual fallbacks with a simulated device code");
        }
        finally { owner.Close(); }
    }

    private static void CaptureDialog(Window dialog, string name)
    {
        dialog.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth), (int)Math.Ceiling(dialog.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(dialog);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        Directory.CreateDirectory(".check/preview");
        using var output = File.Create(Path.Combine(".check/preview", name + ".png"));
        encoder.Save(output);
    }

    private sealed class StopAtPrompt(CancellationTokenSource source) : IProgress<DevicePrompt>
    {
        public Uri? VerificationUri { get; private set; }
        public void Report(DevicePrompt prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt.UserCode)) throw new Exception("Missing code");
            VerificationUri = Paths.Https(prompt.Url);
            source.Cancel();
        }
    }

    private static async Task TestLiveBrowserAsync(bool device)
    {
        string address = "https://github.com/YUXUAN888/FSM3";
        if (device)
        {
            // No account, browser automation, code output or token polling.
            using var auth = new Accounts();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(28));
            var capture = new StopAtPrompt(stop);
            try { await auth.SignInAsync(LauncherSettings.DefaultClientId, capture, stop.Token); }
            catch (OperationCanceledException) when (capture.VerificationUri != null) { }
            if (capture.VerificationUri is not { IsDefaultPort: true, Query: "", Fragment: "" } uri)
                throw new Exception("Expected a public HTTPS verification address without parameters");
            address = uri.AbsoluteUri;
            Console.WriteLine($"PASS Microsoft device endpoint, verification host {uri.Host}; stopped before polling");
        }
        if (!device)
        {
            // Use the real project command from the About tab, never a custom URL from the command line.
            string root = Path.GetFullPath(Path.Combine(".check", "web-" + Guid.NewGuid().ToString("N")));
            var options = new LauncherSettings { Animations = false };
            options.SwitchTo(Path.Combine(root, "game"));
            App.ApplyTheme(options);
            var window = new MainWindow(new SettingsStore(root, root), options, true);
            window.Show();
            try
            {
                window.Navigate(Section.More, 2);
                await Task.Delay(380);
                var page = (FSM3.Pages.MorePage)window.PageStack.Children[0];
                if (!page.RepositoryButton.IsVisible || !page.RepositoryButton.IsEnabled)
                    throw new Exception("About link is not visible");
                Console.WriteLine($"About link ready; WPF active={window.IsActive}");
                page.RepositoryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(2300);
                if (window.OwnedWindows.Count != 0 || window.Logs.Count != 0)
                    throw new Exception("About page reported a browser error");
                Console.WriteLine("About page invoked the launcher project command; check default browser for the page");
            }
            finally { window.Close(); }
            return;
        }
        var view = new Window
        {
            Title = "FSM3.10 · 浏览器测试", Height = 145, Width = 365, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new TextBlock { Text = "正在验证默认浏览器的网页打开功能…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        view.Show();
        try
        {
            await Task.Delay(280);
            var watch = Stopwatch.StartNew();
            Console.WriteLine($"Requesting {new Uri(address).Host}, WPF active={view.IsActive}");
            var status = await Browser.Default.OpenAsync(address);
            Console.WriteLine($"Browser dispatch: {status}, {watch.ElapsedMilliseconds} ms");
            if (status != BrowserResult.Opened) throw new Exception("No browser acknowledgement");
        }
        finally { view.Close(); }
    }
}
