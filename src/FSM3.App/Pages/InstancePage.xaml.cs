using Microsoft.Win32;
using System.Windows.Media.Imaging;

namespace FSM3.Pages;

public partial class InstancePage : UserControl
{
    private static readonly string[] IconKeys = ["", "YB", "0E867560", "Forge", "Fabric", "0E830D70"];
    private readonly MainWindow host;
    private bool updating = true, restoringSelection;
    private string id = "";
    private GameFolder folder = null!;
    private VersionInfo info = null!;
    private InstanceSettings profile = null!;
    private IReadOnlyList<InstalledContent> entries = [];
    private CancellationTokenSource? scanRequest;
    private string original = "";
    private string FormValue() => System.Text.Json.JsonSerializer.Serialize(new
    {
        Ram = Ram.Text.Trim(), Java = JavaPath.Text.Trim(), Description = Description.Text.Trim(),
        Icon = Icons.SelectedIndex, Jvm = JvmArgs.Text.Trim(), Args = GameArgs.Text.Trim(),
        Server = Server.Text.Trim(), Isolated = Isolate.IsChecked
    });
    private ResourceType Type => (ResourceType)ContentType.SelectedIndex;
    private string Game => folder.Game(id, Isolate.IsChecked == true);

    internal InstancePage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
        Unloaded += (_, _) => scanRequest?.Cancel();
    }

    internal void Refresh(int tab)
    {
        updating = true;
        scanRequest?.Cancel();
        folder = host.Folder;
        id = host.Selected;
        info = VersionInfo.Resolve(folder, id);
        profile = InstanceSettings.Read(folder, id);
        VersionName.Text = id;
        VersionInfoText.Text = $"{info.LoaderName} · Minecraft {info.BaseId} · Java {info.JavaMajor}";
        Description.Text = profile.Description;
        Icons.SelectedIndex = Math.Max(0, Array.IndexOf(IconKeys, profile.Icon));
        SetIcon();
        JavaPath.Text = profile.JavaPath;
        Ram.Text = profile.Ram?.ToString() ?? "";
        JvmArgs.Text = profile.JvmArguments;
        GameArgs.Text = profile.GameArguments;
        Server.Text = profile.Server;
        Isolate.IsChecked = profile.Isolated;
        GamePath.Text = Game;
        if (tab >= 0) Tabs.SelectedIndex = tab;
        Search.Clear();
        original = FormValue();
        updating = false;
        RefreshTab();
    }

    internal bool Commit(bool leaving = false)
    {
        if (updating || id.Length == 0 || host.PreviewMode || original == FormValue() || !File.Exists(folder.Json(id))) return true;
        try
        {
            int? ram = string.IsNullOrWhiteSpace(Ram.Text) ? null : SettingsPage.ReadInt(Ram, "版本内存", 512, 131072);
            if (Server.Text.Trim().Length > 0) ServerAddress.Parse(Server.Text);
            if (!string.IsNullOrWhiteSpace(JavaPath.Text) && JavaRuntime.Inspect(JavaPath.Text) == null)
                throw new InvalidDataException("所选 Java 无效。留空可使用通用设置。");
            LaunchArguments.Split(JvmArgs.Text);
            LaunchArguments.Split(GameArgs.Text);
            profile.Ram = ram;
            profile.JavaPath = JavaPath.Text.Trim();
            profile.Description = Description.Text.Trim();
            profile.Icon = IconKeys[Math.Max(0, Icons.SelectedIndex)];
            profile.JvmArguments = JvmArgs.Text.Trim();
            profile.GameArguments = GameArgs.Text.Trim();
            profile.Server = Server.Text.Trim();
            profile.Isolated = Isolate.IsChecked == true;
            profile.Save(folder, id);
            original = FormValue();
            return true;
        }
        catch (InvalidDataException ex) when (leaving)
        {
            host.Notify(ex.Message + " 已保留上次有效设置。");
            return true;
        }
        catch (Exception ex) when (leaving && UserFile.StorageError(ex))
        {
            host.Log("版本设置未保存 · " + ex.Message);
            host.Notify("版本目录不可写，未保存版本设置。");
            return true;
        }
        catch (Exception ex) { host.Error(ex); return false; }
    }

    private void RefreshTab()
    {
        ExportRoot.Text = (Isolate.IsChecked == true ? "独立目录  ·  " : "共享目录  ·  ") + Game;
        if (Tabs.SelectedIndex == 1) Scan();
        if (Tabs.SelectedIndex == 2)
        {
            var worlds = LocalContent.Worlds(Game).ToList();
            Worlds.ItemsSource = worlds;
            EmptyWorlds.Visibility = worlds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Worlds.SelectedIndex = 0;
        }
    }

    private void ChangedTab(object sender, SelectionChangedEventArgs e)
    {
        if (updating || e.OriginalSource != Tabs) return;
        RefreshTab();
    }

    private void SetIcon() => VersionIcon.Source = new BitmapImage(new Uri(Desktop.Icon(IconKeys[Math.Max(0, Icons.SelectedIndex)], info.Loader)));
    private void IconChanged(object sender, SelectionChangedEventArgs e) { if (!updating) SetIcon(); }
    private void Back(object sender, RoutedEventArgs e) => host.Navigate(Section.Game);
    private void OpenVersion(object sender, RoutedEventArgs e) => Desktop.OpenFolder(folder.Version(id));
    private void SaveClick(object sender, RoutedEventArgs e) { if (Commit()) host.Notify("版本设置已保存。"); }

    private void BrowseJava(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Java 运行环境|java.exe;javaw.exe" };
        if (dialog.ShowDialog(host) == true) JavaPath.Text = dialog.FileName;
    }

    private void IsolationChanged(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || !Dialogs.Confirm(host, "切换游戏目录",
            $"游戏会从以下目录读取模组和存档。旧文件会留在原处。\n\n{Game}", "切换"))
            Isolate.IsChecked = Isolate.IsChecked != true;
        GamePath.Text = Game;
    }

    private async void Repair(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || !Commit()) return;
        string selected = id;
        await host.WorkAsync("检查游戏完整性", async job =>
        {
            await new GameFiles(job.Folder, job.Network).RepairAsync(selected, job.Options, job.Progress, job.Token);
        }, "本体、依赖库和资源校验完成。");
    }

    private void Archive(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || !Commit() || !Dialogs.Confirm(host, "移走此版本",
            $"将 {id} 及该目录中的独立存档移入 .fsm3/removed。可在「版本选择」中恢复。共享存档不会移动。", "移走")) return;
        LocalContent.ArchiveVersion(folder, id);
        updating = true;
        host.RefreshSelection();
        host.Save();
        host.Navigate(Section.Versions);
    }

    private void ContentTypeChanged(object sender, SelectionChangedEventArgs e) { if (!updating) Scan(); }
    private void RefreshContent(object sender, RoutedEventArgs e) => Scan();
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (!updating) FilterContent(); }
    private void SelectedMod(object sender, SelectionChangedEventArgs e)
    {
        if (Toggle == null || restoringSelection) return;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var selected = Mods.SelectedItems.Cast<InstalledContent>().ToArray();
        bool enabled = selected.Any(x => x.Enabled);
        bool disabled = selected.Any(x => !x.Enabled);
        Toggle.IsEnabled = selected.Length != 0;
        Toggle.Content = !enabled && disabled ? "启用" : "禁用";
        EnableSelected.Visibility = enabled && disabled ? Visibility.Visible : Visibility.Collapsed;
        ChangeFile.IsEnabled = selected.Length == 1;
        ChangeFile.Visibility = selected.Length > 1 ? Visibility.Collapsed : Visibility.Visible;
        UpdateCount();
    }

    private async void Scan(HashSet<string>? restore = null)
    {
        string game = Game;
        var kind = Type;
        scanRequest?.Cancel();
        using var request = new CancellationTokenSource();
        scanRequest = request;
        entries = [];
        Mods.ItemsSource = null;
        EmptyContent.Text = "正在读取本地文件…";
        EmptyContent.Visibility = Visibility.Visible;
        ContentCount.Text = "";
        try
        {
            var result = await Task.Run(() => LocalContent.Scan(game, kind, request.Token), request.Token);
            if (request.IsCancellationRequested || scanRequest != request) return;
            entries = result;
            FilterContent();
            if (restore == null || restore.Count == 0) return;
            var keep = Mods.Items.Cast<InstalledContent>().Where(x => restore.Contains(x.FileName)).ToArray();
            restoringSelection = true;
            try
            {
                if (keep.Length == Mods.Items.Count) Mods.SelectAll();
                else foreach (var item in keep) Mods.SelectedItems.Add(item);
            }
            finally { restoringSelection = false; }
            UpdateSelection();
            if (keep.Length > 0) Mods.ScrollIntoView(keep[0]);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested) EmptyContent.Text = "无法读取本地文件。 " + ex.Message;
        }
        finally { if (scanRequest == request) scanRequest = null; }
    }

    private void UpdateCount()
    {
        int count = Mods.SelectedItems.Count;
        ContentCount.Text = count > 0
            ? $"已选 {count} / {Mods.Items.Count} 个文件" + (count == 1 ? "   ·   Ctrl 或 Shift 多选" : "")
            : $"{Mods.Items.Count} 个文件   ·   {Mods.Items.Cast<InstalledContent>().Count(x => x.Enabled)} 个启用" +
              (Type == ResourceType.Mod && info.Loader == ModLoader.Vanilla ? "   ·   原版通常需要安装加载器才能使用模组" : "");
    }

    private void FilterContent()
    {
        string query = Search.Text.Trim();
        var matches = entries.Where(x => x.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            x.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        Mods.UnselectAll();
        Mods.ItemsSource = matches;
        UpdateSelection();
        EmptyContent.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyContent.Text = query != "" ? "没有匹配的文件" : "暂无文件，可以导入或在线下载";
    }

    private void ToggleDouble(object sender, MouseButtonEventArgs e)
    {
        if (Mods.SelectedItems.Count == 1 && ItemsControl.ContainerFromElement(Mods, e.OriginalSource as DependencyObject)
            is ListBoxItem { IsSelected: true }) ToggleContent(sender, e);
    }

    private async void ToggleContent(object sender, RoutedEventArgs e)
    {
        var selected = Mods.SelectedItems.Cast<InstalledContent>().ToArray();
        if (selected.Length == 0 || !host.CanEdit()) return;
        bool enable = sender == EnableSelected || selected.All(x => !x.Enabled);
        string game = Game;
        var kind = Type;
        int changed = 0;
        bool success = await host.WorkAsync(enable ? "启用所选文件" : "禁用所选文件", job =>
        {
            changed = LocalContent.SetEnabled(game, kind, selected, enable, job.Token);
            return Task.CompletedTask;
        });
        if (success && selected.Length > 1) host.Notify($"已{(enable ? "启用" : "禁用")} {changed} 个文件。");
        if (host.Current != Section.Instance || game != Game || kind != Type) return;
        var keep = selected.Select(x => x.Enabled == enable ? x.FileName : enable ? x.FileName[..^9] : x.FileName + ".disabled");
        Scan(success ? keep.ToHashSet(StringComparer.OrdinalIgnoreCase) : null);
    }

    private void OpenContent(object sender, RoutedEventArgs e) => Desktop.OpenFolder(LocalContent.DirectoryFor(Game, Type));

    private async void ChangeFileClick(object sender, RoutedEventArgs e)
    {
        if (Mods.SelectedItem is not InstalledContent item || !host.CanEdit()) return;
        var filter = new ResourceFilter(Type, info.BaseId, info.Loader);
        string game = Game;
        ResourceMatch? match = null;
        if (!await host.WorkAsync("在 Modrinth 匹配所选文件", async job =>
            match = await new ResourceUpdates(job.Network).LookupAsync(game, item, filter, job.Token)) ||
            match == null || host.Current != Section.Instance || Game != game || Type != filter.Type) return;
        if (match.Versions.Count == 0) { host.Notify("没有其他兼容版本。"); return; }
        var selected = Dialogs.Select(host, "切换资源版本", $"当前为 {match.Current.Name}。旧文件将备份到游戏目录的 .fsm3/content-backups，启用状态保持不变。",
            match.Versions, nameof(ResourceFile.Display), "切换");
        if (selected == null) return;
        if (selected.Required.Count != 0 && !Dialogs.Confirm(host, "检查前置依赖",
            $"所选版本声明了 {selected.Required.Count} 个前置依赖。本次只替换选中的文件，确认这些依赖已安装且兼容？", "继续")) return;
        string backup = "";
        if (await host.WorkAsync("切换资源版本", async job =>
            backup = await new ResourceUpdates(job.Network).ReplaceAsync(game, filter.Type, match, selected, job.Progress, job.Token),
            "已切换版本，原文件已备份。"))
        {
            host.Log("原文件备份  ·  " + backup);
            Scan();
        }
    }

    private async void Import(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit()) return;
        var dialog = new OpenFileDialog { Multiselect = true, Filter = Type == ResourceType.Mod ? "模组|*.jar" : "资源文件|*.zip" };
        if (dialog.ShowDialog(host) != true) return;
        string game = Game;
        var kind = Type;
        string[] files = dialog.FileNames;
        bool success = await host.WorkAsync("导入本地资源",
            job => LocalContent.ImportAsync(game, kind, files, job.Progress, job.Token), $"已导入 {files.Length} 个文件。");
        if (host.Current == Section.Instance && game == Game && kind == Type)
            Scan(success ? files.Select(file => Path.GetFileName(file)).ToHashSet(StringComparer.OrdinalIgnoreCase) : null);
    }

    private void Fetch(object sender, RoutedEventArgs e) => host.Navigate(Section.Download, 10 + (int)Type);
    private void DataPacks(object sender, RoutedEventArgs e) => host.Navigate(Section.Download, 10 + (int)ResourceType.Datapack);
    private async void ExportPack(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || !Commit()) return;
        var dialog = new SaveFileDialog { Filter = "Modrinth 整合包|*.mrpack", FileName = id + ".mrpack", DefaultExt = ".mrpack" };
        if (dialog.ShowDialog(host) != true) return;
        string output = dialog.FileName;
        var options = new ExportOptions(PackMods.IsChecked == true, PackResources.IsChecked == true,
            PackShaders.IsChecked == true, PackConfig.IsChecked == true);
        int count = 0;
        if (await host.WorkAsync("准备导出整合包", async job =>
            count = await InstanceExport.WriteAsync(job.Folder, job.Options.Selection, output, options, job.Progress, job.Token)))
            host.Notify($"已导出 {count} 个资源文件到 {Path.GetFileName(output)}。");
    }
    private void OpenBackups(object sender, RoutedEventArgs e) => Desktop.OpenFolder(Paths.Under(Game, "backups"));

    private async void Backup(object sender, RoutedEventArgs e)
    {
        if (Worlds.SelectedItem is not string name) { host.Notify("请先选择存档。"); return; }
        if (!host.CanEdit()) return;
        string game = Game;
        await host.WorkAsync("备份世界", async job =>
        {
            await LocalContent.BackupWorldAsync(game, name, job.Progress, job.Token);
        }, "存档已备份至 backups 目录。");
    }

    private async void Restore(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit()) return;
        var dialog = new OpenFileDialog { Filter = "Minecraft 存档|*.zip", InitialDirectory = Paths.Under(Game, "backups") };
        if (dialog.ShowDialog(host) != true) return;
        string? name = Dialogs.Input(host, "恢复存档", "输入一个新的世界文件夹名称。", Path.GetFileNameWithoutExtension(dialog.FileName), "恢复");
        if (name == null) return;
        string game = Game, file = dialog.FileName;
        if (await host.WorkAsync("恢复存档", job => LocalContent.RestoreWorldAsync(game, file, name, job.Token), "已恢复存档。"))
            RefreshTab();
    }
}
