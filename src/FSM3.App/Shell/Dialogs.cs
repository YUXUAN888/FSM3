using System.Windows.Shell;

namespace FSM3;

internal static class Dialogs
{
    private static (Window dialog, StackPanel content, StackPanel buttons) Shell(Window owner, string title, string message)
    {
        var window = new Window
        {
            Title = title, Owner = owner, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Width = 424, WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = 13, UseLayoutRounding = true,
            Background = (Brush)owner.FindResource("Card"), Foreground = (Brush)owner.FindResource("Text")
        };
        WindowChrome.SetWindowChrome(window, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(10) });
        var panel = new StackPanel { Margin = new Thickness(22, 19, 22, 18) };
        var header = new TextBlock { Text = title, Style = (Style)owner.FindResource("SectionTitle"), Margin = new Thickness(0, 0, 0, 10) };
        header.MouseLeftButtonDown += (_, _) => window.DragMove();
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer
        {
            MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock
            {
                Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Foreground = (Brush)owner.FindResource("Muted")
            }
        });
        var inner = new StackPanel();
        panel.Children.Add(inner);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0)
        };
        panel.Children.Add(actions);
        window.Content = new Border
        {
            BorderBrush = (Brush)owner.FindResource("Divider"), BorderThickness = new Thickness(1), Child = panel
        };
        window.Loaded += (_, _) => Motion.Enter(panel, 5);
        return (window, inner, actions);
    }

    private static Button Action(Window dialog, StackPanel panel, string title, bool primary = false)
    {
        var button = new Button { Content = title, MinWidth = 82, Margin = new Thickness(8, 0, 0, 0) };
        if (primary) button.Style = (Style)dialog.FindResource("AccentButtonStyle");
        panel.Children.Add(button);
        return button;
    }

    public static bool Confirm(Window owner, string title, string message, string ok, string cancel = "取消")
    {
        var (dialog, _, panel) = Shell(owner, title, message);
        if (cancel != "") Action(dialog, panel, cancel).IsCancel = true;
        var primary = Action(dialog, panel, ok, true);
        primary.IsDefault = true;
        primary.Click += (_, _) => dialog.DialogResult = true;
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.DialogResult = false; };
        return dialog.ShowDialog() == true;
    }

    public static void Alert(Window owner, string title, string message) => Confirm(owner, title, message, "知道了", "");

    public static string? Input(Window owner, string title, string message, string value, string ok = "确定")
    {
        var (dialog, content, panel) = Shell(owner, title, message);
        var input = new TextBox { Text = value, Margin = new Thickness(0, 12, 0, 0), MaxLength = 140 };
        content.Children.Add(input);
        Action(dialog, panel, "取消").IsCancel = true;
        var submit = Action(dialog, panel, ok, true);
        submit.IsDefault = true;
        submit.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(input.Text)) dialog.DialogResult = true; };
        dialog.ContentRendered += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    public static T? Select<T>(Window owner, string title, string message, IReadOnlyList<T> items, string display,
        string ok = "选择") where T : class
    {
        if (items.Count == 0) { Alert(owner, title, "暂无可选择的项目。"); return null; }
        var (dialog, content, panel) = Shell(owner, title, message);
        var list = new ListBox { ItemsSource = items, DisplayMemberPath = display, MaxHeight = 245,
            SelectedIndex = 0, Margin = new Thickness(0, 10, 0, 0) };
        content.Children.Add(list);
        Action(dialog, panel, "取消").IsCancel = true;
        var submit = Action(dialog, panel, ok, true);
        submit.IsDefault = true;
        submit.Click += (_, _) => dialog.DialogResult = true;
        list.MouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is ListBoxItem)
                dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? list.SelectedItem as T : null;
    }

    private static TextBox LinkField(string address)
    {
        var field = new TextBox
        {
            Text = Paths.Https(address).AbsoluteUri, IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap, MaxHeight = 84, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 10, 0, 0)
        };
        System.Windows.Automation.AutomationProperties.SetName(field, "网页地址");
        return field;
    }

    private static TextBlock Message(Window owner)
    {
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 10, 0, 0),
            Foreground = (Brush)owner.FindResource("Muted"), LineHeight = 18
        };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(status, System.Windows.Automation.AutomationLiveSetting.Polite);
        return status;
    }

    private static void Copy(TextBox value, TextBlock status, string success)
    {
        try
        {
            Clipboard.SetText(value.Text);
            status.Text = success;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException or
                                      System.Security.SecurityException or UnauthorizedAccessException)
        {
            value.Focus();
            value.SelectAll();
            status.Text = "剪贴板暂时不可用，已选中文字。可按 Ctrl + C 手动复制。";
        }
    }

    internal static void Website(MainWindow owner, string address, BrowserResult result)
    {
        var (dialog, content, panel) = Shell(owner, "在浏览器中打开",
            result == BrowserResult.Delayed ? "浏览器暂未响应。若网页没有打开，可将下方网址复制到浏览器。" :
            "Windows 未能打开默认浏览器。请复制下方网址，或检查默认浏览器设置。");
        var field = LinkField(address);
        var status = Message(owner);
        content.Children.Add(field);
        content.Children.Add(status);
        Action(dialog, panel, "关闭").Click += (_, _) => dialog.Close();
        Action(dialog, panel, "复制网址", true).Click += (_, _) => Copy(field, status, "网址已复制。");
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Show();
    }

    public static Window Device(MainWindow owner, DevicePrompt code, Browser? browser = null)
    {
        var checkApp = owner.Settings.ClientId == LauncherSettings.DefaultClientId
            ? "核对应用名称为「FSM」后再授权。" : "核对应用名称后再授权。";
        var (dialog, content, panel) = Shell(owner, "登录 Microsoft 账号",
            $"请在微软网页输入下方代码，{checkApp}代码约 {Math.Ceiling(code.ExpiresSeconds / 60d)} 分钟内有效。");
        var text = new TextBox
        {
            Text = code.UserCode, IsReadOnly = true, HorizontalContentAlignment = HorizontalAlignment.Center,
            FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0)
        };
        System.Windows.Automation.AutomationProperties.SetName(text, "微软登录代码");
        var field = LinkField(code.Url);
        var status = Message(owner);
        content.Children.Add(text);
        content.Children.Add(field);
        content.Children.Add(status);
        var lifetime = new CancellationTokenSource();
        var cancel = Action(dialog, panel, "取消登录");
        var copy = Action(dialog, panel, "复制代码");
        var open = Action(dialog, panel, "打开浏览器", true);

        async Task OpenAsync()
        {
            if (!open.IsEnabled || !dialog.IsVisible || lifetime.IsCancellationRequested) return;
            open.IsEnabled = false;
            status.Text = "正在打开默认浏览器…";
            try
            {
                var outcome = await (browser ?? Browser.Default).OpenAsync(code.Url, lifetime.Token);
                if (lifetime.IsCancellationRequested || !dialog.IsVisible) return;
                open.Content = outcome == BrowserResult.Opened ? "重新打开" : "重试打开";
                status.Text = outcome switch
                {
                    BrowserResult.Opened => "已请求打开浏览器。若网页没有出现，可复制上方网址。",
                    BrowserResult.Delayed => "浏览器响应较慢。若网页没有打开，可复制上方网址。",
                    _ => "未能打开默认浏览器，请复制上方网址到浏览器。"
                };
            }
            finally { if (dialog.IsVisible) open.IsEnabled = true; }
        }

        cancel.Click += (_, _) => dialog.Close();
        copy.Click += (_, _) => Copy(text, status, "代码已复制，请在微软网页粘贴。");
        open.Click += async (_, _) => await OpenAsync();
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Closed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
            if (owner.Busy) owner.CancelWork();
        };
        // Only a user-initiated sign-in creates this window. Show the code before handing off to Windows.
        dialog.ContentRendered += FirstRender;
        async void FirstRender(object? sender, EventArgs e)
        {
            dialog.ContentRendered -= FirstRender;
            await OpenAsync();
        }
        dialog.Show();
        return dialog;
    }
}
