using System.Reflection;
using System.Windows.Threading;

namespace FSM3.Pages;

public partial class MorePage : UserControl
{
    private readonly MainWindow host;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private string? last;
    internal MorePage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
        Notes.Text = host.Settings.Notes;
        Build.Text = GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        Lines.ItemsSource = host.Logs;
        timer.Tick += (_, _) => UpdateLog();
        Loaded += (_, _) => timer.Start();
        Unloaded += (_, _) => timer.Stop();
    }

    internal void Refresh(int tab)
    {
        if (tab >= 0) Tabs.SelectedIndex = tab;
        UpdateLog();
    }

    private void UpdateLog()
    {
        Empty.Visibility = host.Logs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Tabs.SelectedIndex != 1 || Follow.IsChecked != true || host.Logs.Count == 0 || ReferenceEquals(last, host.Logs[^1])) return;
        last = host.Logs[^1];
        Lines.ScrollIntoView(last);
    }

    internal void Remember()
    {
        if (host.Settings.Notes == Notes.Text) return;
        host.Settings.Notes = Notes.Text;
        host.Save();
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (Lines.SelectedItems.Count == 0) { host.Notify("请先选择要复制的日志行。"); return; }
        Clipboard.SetText(string.Join(Environment.NewLine, Lines.SelectedItems.Cast<string>()));
        host.Notify("已复制选中的日志。");
    }
    private void FolderClick(object sender, RoutedEventArgs e)
    {
        string name = (string)((Button)sender).Tag;
        var folder = host.Folder;
        if (name == "root") Desktop.OpenFolder(folder.Root);
        else if (name == "logs") Desktop.OpenFolder(Paths.Under(folder.Cache, "logs"));
        else if (host.Selected.Length == 0) host.Notify("请先选择游戏版本。");
        else Desktop.OpenFolder(Paths.Under(folder.Game(host.Selected, InstanceSettings.Read(folder, host.Selected).Isolated), name));
    }

    private async void Feedback(object sender, RoutedEventArgs e) =>
        await Browser.FollowAsync(host, (Button)sender, "https://github.com/YUXUAN888/FSM3/issues");
    private async void Repository(object sender, RoutedEventArgs e) =>
        await Browser.FollowAsync(host, (Button)sender, "https://github.com/YUXUAN888/FSM3");
}
