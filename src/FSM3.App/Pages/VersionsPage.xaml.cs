using Microsoft.Win32;

namespace FSM3.Pages;

internal sealed record VersionRow(string Id, string Description, string Icon, bool Valid)
{
    internal static VersionRow Read(GameFolder folder, string id)
    {
        try
        {
            var v = VersionInfo.Resolve(folder, id);
            var profile = InstanceSettings.Read(folder, id);
            var detail = !string.IsNullOrWhiteSpace(profile.Description) ? profile.Description :
                $"{v.LoaderName} · {v.BaseId} · Java {v.JavaMajor}" + (profile.Isolated ? " · 独立目录" : "");
            return new(id, detail, Desktop.Icon(profile.Icon, v.Loader), true);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new(id, "配置异常 · " + e.Message, Desktop.Icon("0E867560"), false);
        }
    }
}

public partial class VersionsPage : UserControl
{
    private sealed record FolderRow(string Location)
    {
        public string Name => new DirectoryInfo(Location).Name;
    }

    private readonly MainWindow host;
    private bool updating = true;
    private int generation;
    private List<VersionRow> installed = [];

    internal VersionsPage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
    }

    private void Rescan(object sender, RoutedEventArgs e) => Refresh();

    internal async void Refresh()
    {
        int key = ++generation;
        updating = true;
        var folder = host.Folder;
        var roots = host.Settings.Folders.Select(f => new FolderRow(f)).ToArray();
        PathsList.ItemsSource = roots;
        PathsList.SelectedItem = roots.FirstOrDefault(f => f.Location == folder.Root);
        Forget.IsEnabled = roots.Length > 1;
        Filter.Clear();
        installed = [];
        Versions.ItemsSource = null;
        Empty.Visibility = Visibility.Collapsed;
        Count.Text = "扫描中";
        Confirm.IsEnabled = false;
        updating = false;
        try
        {
            var rows = await Task.Run(() => folder.Installed().Select(id => VersionRow.Read(folder, id)).ToList());
            if (generation != key) return;
            installed = rows;
            FilterList();

        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (generation != key) return;
            installed = [];
            FilterList();
            EmptyText.Text = "无法读取该目录";
            host.Log(ex.Message);
        }
    }

    private void FilterList()
    {
        string query = Filter.Text.Trim();
        var shown = installed.Where(v => v.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            v.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var previous = (Versions.SelectedItem as VersionRow)?.Id;
        Versions.ItemsSource = shown;
        Versions.SelectedItem = shown.FirstOrDefault(r => r.Id == previous)
            ?? shown.FirstOrDefault(r => r.Id == host.Selected) ?? shown.FirstOrDefault(r => r.Valid) ?? shown.FirstOrDefault();
        if (Versions.SelectedItem != null) Versions.ScrollIntoView(Versions.SelectedItem);
        Count.Text = $"已安装  {shown.Length}";
        Empty.Visibility = shown.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = query.Length == 0 ? "这个目录还没有安装版本" : "没有找到匹配的版本";
    }

    private void FilterChanged(object sender, TextChangedEventArgs e) { if (!updating) FilterList(); }

    private void SwitchFolder(object sender, SelectionChangedEventArgs e)
    {
        if (updating || PathsList.SelectedItem is not FolderRow row || row.Location == host.Settings.CurrentFolder) return;
        if (!host.CanEdit()) { Refresh(); return; }
        host.Settings.SwitchTo(row.Location);
        host.RefreshSelection();
        host.Catalog = null;
        host.External = null;
        host.Save();
        Refresh();
    }

    private void AddFolder(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit()) return;
        var dialog = new OpenFolderDialog { Title = "选择游戏根目录（通常为 .minecraft）" };
        if (dialog.ShowDialog(host) != true) return;
        string folder = dialog.FolderName;
        if (Path.GetFileName(folder).Equals("versions", StringComparison.OrdinalIgnoreCase))
            folder = Path.GetDirectoryName(folder)!;
        host.Settings.SwitchTo(folder);
        host.RefreshSelection();
        host.Catalog = null;
        host.External = null;
        host.Save();
        Refresh();
    }

    private void ForgetFolder(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || host.Settings.Folders.Count <= 1) return;
        string path = host.Folder.Root;
        if (!Dialogs.Confirm(host, "移除游戏目录", $"从列表中移除 {path}？目录中的游戏和存档都会保留。", "移除")) return;
        host.Settings.Folders.Remove(path);
        host.Settings.SwitchTo(host.Settings.Folders[0]);
        host.RefreshSelection();
        host.Catalog = null;
        host.External = null;
        host.Save();
        Refresh();
    }

    private void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (Confirm != null) Confirm.IsEnabled = Versions.SelectedItem is VersionRow;
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        if (Versions.SelectedItem is not VersionRow v || !host.CanEdit()) return;
        if (!v.Valid)
        {
            host.Error(new InvalidDataException(v.Description));
            return;
        }
        host.SelectVersion(v.Id);
    }

    private void DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Versions, e.OriginalSource as DependencyObject) is ListBoxItem) Choose(sender, e);
    }

    private void VersionKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Versions.SelectedItem == null) return;
        e.Handled = true;
        Choose(sender, e);
    }
    private void Back(object sender, RoutedEventArgs e) => host.Navigate(Section.Game);
    private void OpenPath(object sender, RoutedEventArgs e) => Desktop.OpenFolder(host.Folder.Root);
    private void Download(object sender, RoutedEventArgs e) => host.Navigate(Section.Download, 0);
    private void ImportPack(object sender, RoutedEventArgs e) => host.Navigate(Section.Download, 2);

    private void Restore(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit()) return;
        string removed = Paths.Under(host.Folder.LocalCache, "removed");
        var entries = Directory.Exists(removed) ? Directory.GetDirectories(removed)
            .OrderDescending().SelectMany(f => Directory.GetDirectories(f))
            .Select(f => new { Location = f, Label = Path.GetFileName(f) + "   ·   " + Path.GetFileName(Path.GetDirectoryName(f)) }).ToList() : [];
        var entry = Dialogs.Select(host, "恢复版本", "选择移走的版本。已存在的同名版本不会被覆盖。", entries, "Label", "恢复");
        if (entry == null) return;
        LocalContent.RestoreVersion(host.Folder, entry.Location);
        host.RefreshSelection();
        Refresh();
        host.Notify("已恢复版本。");
    }
}
