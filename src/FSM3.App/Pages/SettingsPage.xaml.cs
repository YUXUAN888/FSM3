using Microsoft.Win32;

namespace FSM3.Pages;

public partial class SettingsPage : UserControl
{
    private readonly MainWindow host;
    private bool updating = true;

    internal SettingsPage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
        string[] names = ["湖蓝", "靛蓝", "淡紫色", "绯红", "中国红", "橙色", "青色", "青草绿", "高端灰"];
        string[] colors = ["#0067C0", "#4356CC", "#8052C7", "#C53669", "#C43535", "#BD551C", "#087E87", "#24814E", "#53677F"];
        foreach (var (name, color) in names.Zip(colors))
        {
            var b = new Button
            {
                Tag = color, ToolTip = name, Height = 38, Width = 42, Margin = new Thickness(0, 0, 12, 7),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)),
                Foreground = Brushes.White, Padding = new Thickness(0), FontSize = 16,
                FontFamily = (FontFamily)FindResource("Icons")
            };
            System.Windows.Automation.AutomationProperties.SetName(b, name);
            b.Click += (_, _) => { host.Settings.Accent = color; Apply(); };
            Palette.Children.Add(b);
        }
    }

    internal void Refresh(int tab)
    {
        updating = true;
        var s = host.Settings;
        if (tab >= 0) Tabs.SelectedIndex = tab;
        AutoJava.IsChecked = s.AutoJava;
        JavaPath.Text = s.JavaPath;
        AutoDownload.IsChecked = s.DownloadJava;
        AutoDownload.IsEnabled = s.AutoJava;
        Ram.Text = s.Ram.ToString();
        GameWidth.Text = s.Width.ToString();
        GameHeight.Text = s.Height.ToString();
        Fullscreen.IsChecked = s.FullScreen;
        Repair.IsChecked = s.RepairBeforeLaunch;
        Isolate.IsChecked = s.IsolateNew;
        Minimize.IsChecked = s.MinimizeOnLaunch;
        Sources.SelectedIndex = (int)s.Source;
        Threads.Text = s.Parallelism.ToString();
        JvmArgs.Text = s.JvmArguments;
        GameArgs.Text = s.GameArguments;
        RefreshTheme();
        updating = false;
    }

    internal void RefreshTheme()
    {
        bool previous = updating;
        updating = true;
        Theme.SelectedIndex = (int)host.Settings.Theme;
        Animate.SelectedIndex = !host.Settings.Animations ? 2 : host.Settings.FollowSystemAnimations ? 1 : 0;
        foreach (var chip in Palette.Children.OfType<Button>()) chip.Content = (string)chip.Tag == host.Settings.Accent ? "\uE73E" : "";
        updating = previous;
    }


    private void Apply()
    {
        host.Settings.Theme = (AppTheme)Theme.SelectedIndex;
        host.Settings.Animations = Animate.SelectedIndex != 2;
        host.Settings.FollowSystemAnimations = Animate.SelectedIndex == 1;
        App.ApplyTheme(host.Settings);
        host.UpdateThemeIcon();
        RefreshTheme();
    }

    private void ColorsChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && Theme.SelectedIndex >= 0) Apply();
    }

    internal static int ReadInt(TextBox box, string label, int min, int max)
    {
        if (int.TryParse(box.Text.Trim(), out var value) && value >= min && value <= max) return value;
        box.Focus();
        box.SelectAll();
        throw new InvalidDataException($"{label}须为 {min} 至 {max} 之间的整数。");
    }

    internal bool Commit(bool requireSave = false)
    {
        if (updating) return true;
        int tab = 0;
        try
        {
            int ram = ReadInt(Ram, "游戏内存", 512, 131072);
            int width = ReadInt(GameWidth, "游戏宽度", 320, 16384);
            int height = ReadInt(GameHeight, "游戏高度", 240, 16384);
            tab = 1;
            int threads = ReadInt(Threads, "并行下载数", 1, 32);
            tab = 3;
            string jvm = JvmArgs.Text.Trim();
            string args = GameArgs.Text.Trim();
            LaunchArguments.Split(jvm);
            LaunchArguments.Split(args);
            tab = 0;
            if (AutoJava.IsChecked != true && JavaRuntime.Inspect(JavaPath.Text) == null)
                throw new InvalidDataException("请选择有效的 Java 路径，或勾选自动选择 Java。");
            var s = host.Settings;
            s.AutoJava = AutoJava.IsChecked == true;
            s.JavaPath = JavaPath.Text.Trim();
            s.DownloadJava = AutoDownload.IsChecked == true;
            s.Ram = ram;
            s.Width = width;
            s.Height = height;
            s.FullScreen = Fullscreen.IsChecked == true;
            s.RepairBeforeLaunch = Repair.IsChecked == true;
            s.IsolateNew = Isolate.IsChecked == true;
            s.MinimizeOnLaunch = Minimize.IsChecked == true;
            if (s.Source != (DownloadSource)Sources.SelectedIndex) host.Catalog = null;
            s.Source = (DownloadSource)Sources.SelectedIndex;
            s.Parallelism = threads;
            s.JvmArguments = jvm;
            s.GameArguments = args;
            bool saved = host.Save(requireSave);
            return saved || !requireSave;
        }
        catch (InvalidDataException ex)
        {
            if (requireSave) Tabs.SelectedIndex = tab;
            host.Notify(requireSave ? ex.Message : ex.Message + " 已保留上次有效设置。");
            return !requireSave;
        }
        catch (Exception e) { host.Error(e); return false; }
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (Commit(requireSave: true)) host.Notify("设置已保存。");
    }

    private void BrowseJava(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择 Java", Filter = "Java 运行环境|java.exe;javaw.exe" };
        if (dialog.ShowDialog(host) == true)
        {
            JavaPath.Text = dialog.FileName;
            AutoJava.IsChecked = false;
            AutoDownload.IsEnabled = false;
        }
    }

    private async void DetectJava(object sender, RoutedEventArgs e)
    {
        using var network = new Network();
        string root = host.Folder.Root;
        var entries = await Task.Run(new JavaRuntime(host.Folder, network).Discover);
        if (!IsLoaded || host.Current != Section.Settings || host.Folder.Root != root) return;
        if (entries.Count == 0) { host.Notify("未检测到 Java，可以使用自动补装。"); return; }
        var choice = Dialogs.Select(host, "检测到 " + entries.Count + " 个 Java", "选择运行环境后将切换至手动模式。", entries, "");
        if (choice == null) return;
        JavaPath.Text = choice.Executable;
        AutoJava.IsChecked = false;
        AutoDownload.IsEnabled = false;
    }

    private void JavaPathChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || !JavaPath.IsKeyboardFocusWithin) return;
        AutoJava.IsChecked = string.IsNullOrWhiteSpace(JavaPath.Text);
        AutoDownload.IsEnabled = AutoJava.IsChecked == true;
    }

    private void JavaModeClick(object sender, RoutedEventArgs e) => AutoDownload.IsEnabled = AutoJava.IsChecked == true;

    private sealed record RuntimeChoice(int Value)
    {
        public override string ToString() => "Java " + Value;
    }

    private async void DownloadJava(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit()) return;
        var selected = Dialogs.Select(host, "下载 Java", "从 Mojang 下载到 FSM 的本机目录。多个游戏目录可以共用，无需修改系统环境变量。",
            new[] { 25, 21, 17, 16, 8 }.Select(n => new RuntimeChoice(n)).ToArray(), "", "下载");
        if (selected == null) return;
        JavaInstallation? installed = null;
        if (await host.WorkAsync("下载 Java", async job =>
            installed = await new JavaRuntime(job.Folder, job.Network).InstallAsync(JavaRuntime.Component(selected.Value),
                selected.Value, job.Progress, job.Token), $"{selected} 已准备好。") && installed != null)
            host.Log($"Java {installed.Version}  ·  {installed.Executable}");
    }


    private void ConfigFolder(object sender, RoutedEventArgs e) => Desktop.OpenFolder(Path.GetDirectoryName(host.Store.FilePath)!);
}
