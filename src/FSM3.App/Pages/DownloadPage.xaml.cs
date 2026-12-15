using Microsoft.Win32;

namespace FSM3.Pages;

public partial class DownloadPage : UserControl
{
    private readonly MainWindow host;
    private bool ready, filtering, suggesting;
    private string? customName;
    private string lastSuggestion = "";
    private DownloadSource? catalogSource;
    private CancellationTokenSource? catalogRequest, loaderRequest, searchRequest;
    private ResourceFilter? resultsFilter;
    private int page;
    private string targetKey = "";
    private string SearchTarget => $"{host.Folder.Root}|{host.Selected}|{TypeBox.SelectedIndex}|{ProviderBox.SelectedIndex}";
    private string catalogRoot = "";
    private RemoteVersion? Release => Versions.SelectedItem as RemoteVersion;
    private LoaderBuild? Build => Builds.SelectedItem as LoaderBuild;

    internal DownloadPage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
        host.JobChanged += UpdateJob;
        Unloaded += (_, _) =>
        {
            catalogRequest?.Cancel();
            loaderRequest?.Cancel();
            searchRequest?.Cancel();
        };
    }

    internal void Refresh(int tab)
    {
        ready = false;
        if (tab >= 10) { TypeBox.SelectedIndex = tab - 10; tab = 1; }
        if (tab >= 0) Tabs.SelectedIndex = tab;
        var key = SearchTarget;
        if (key != targetKey || resultsFilter == null && searchRequest?.IsCancellationRequested != false) ResetSearch();
        targetKey = key;
        UpdateTarget();
        if (catalogRoot != host.Folder.Root || catalogSource != host.Settings.Source)
        {
            catalogRequest?.Cancel();
            loaderRequest?.Cancel();
            if (catalogSource != null) host.Catalog = null;
            catalogSource = host.Settings.Source;
            Versions.ItemsSource = null;
            Builds.ItemsSource = null;
            Install.IsEnabled = false;
            customName = null;
            Isolated.IsChecked = host.Settings.IsolateNew;
            catalogRoot = host.Folder.Root;
        }
        ready = true;
        UpdateJob();
        UpdateSourceLabel();
        EnsureCatalog();
    }

    private void UpdateJob()
    {
        var status = host.Status;
        Cancel.IsEnabled = host.Busy;
        Stage.Text = status?.Stage ?? "当前无下载进程";
        Detail.Text = status?.Detail ?? "";
        Bar.IsIndeterminate = status?.Total == 0;
        Bar.Value = status?.Percent ?? 0;
        Speed.Text = status == null ? "" : $"{status.Completed:N0} / {status.Total:N0}    ·    {Desktop.Size(status.Bytes)}    ·    {Desktop.Size((long)status.BytesPerSecond)}/s";
        if (host.Busy || host.Playing) Install.IsEnabled = false;
        else ValidateName();
    }

    private void EnsureCatalog()
    {
        if (!ready || Tabs.SelectedIndex != 0) return;
        if (host.Catalog == null || Versions.ItemsSource == null)
        {
            if (catalogRequest?.IsCancellationRequested != false) LoadCatalog(false);
        }
        else if (Release != null && Build == null && loaderRequest?.IsCancellationRequested != false) LoadBuilds();
    }

    private void UpdateSourceLabel()
    {
        RefreshButton.Visibility = Tabs.SelectedIndex < 2 ? Visibility.Visible : Visibility.Collapsed;
        SourceLabel.Visibility = RefreshButton.Visibility;
        RefreshButton.ToolTip = Tabs.SelectedIndex == 1 ? "刷新搜索结果" : "刷新版本列表";
        System.Windows.Automation.AutomationProperties.SetName(RefreshButton, RefreshButton.ToolTip.ToString());
        if (Tabs.SelectedIndex == 1)
        {
            SourceLabel.Text = (Provider)ProviderBox.SelectedIndex + " · 在线资源";
            return;
        }
        SourceLabel.Text = host.Catalog?.Cached == true ? "离线缓存 · 点击右侧刷新" : host.Settings.Source switch
        {
            DownloadSource.Official => "Minecraft 官方源",
            DownloadSource.Bmcl => "优先使用 BMCLAPI 镜像",
            _ => "自动选择 · 镜像由 BMCLAPI 提供"
        };
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || e.OriginalSource != Tabs) return;
        UpdateSourceLabel();
        EnsureCatalog();
    }

    private void Reload(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedIndex == 1) SearchPage(0);
        else
        {
            ready = false;
            Tabs.SelectedIndex = 0;
            ready = true;
            LoadCatalog(true);
        }
    }

    private async void LoadCatalog(bool force)
    {
        catalogRequest?.Cancel();
        using var request = new CancellationTokenSource();
        catalogRequest = request;
        try
        {
            if (host.Catalog == null || force)
            {
                loaderRequest?.Cancel();
                Versions.ItemsSource = null;
                Builds.ItemsSource = null;
                Install.IsEnabled = false;
                ShowStatus("正在获取版本列表…");
                if (host.PreviewMode) return;
                var folder = host.Folder;
                using var network = new Network(host.Settings.Source);
                var catalog = await Task.Run(() => new VersionCatalog(folder, network).LoadAsync(request.Token));
                if (catalogRequest != request || request.IsCancellationRequested || host.Folder.Root != folder.Root ||
                    host.Settings.Source != catalogSource) return;
                host.Catalog = catalog;
            }
            UpdateSourceLabel();
            Filter();
        }
        catch (Exception ex) { if (!request.IsCancellationRequested) ShowStatus(ex.Message, true); }
        finally { if (catalogRequest == request) catalogRequest = null; }
    }

    private void ShowStatus(string message, bool retry = false)
    {
        CatalogStatus.Text = message;
        Loading.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CategoryChanged(object sender, SelectionChangedEventArgs e) => Filter();
    private void FilterChanged(object sender, TextChangedEventArgs e) => Filter();
    private void Filter()
    {
        if (!ready) return;
        QueryHint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (host.Catalog == null || catalogRequest?.IsCancellationRequested == true) return;
        string text = Query.Text.Trim();
        string? type = Category.SelectedIndex switch { 0 => "release", 1 => "snapshot", 2 => "old_beta", 3 => "old_alpha", _ => null };
        var list = host.Catalog.Versions.Where(v => (type == null || v.Type == type) &&
            (Category.SelectedIndex != 4 || v.AprilFools) && v.Id.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        var previous = Release?.Id;
        filtering = true;
        try
        {
            Versions.ItemsSource = list;
            Versions.SelectedItem = list.FirstOrDefault(v => v.Id.Equals(text, StringComparison.OrdinalIgnoreCase))
                ?? list.FirstOrDefault(v => v.Id == previous) ?? list.FirstOrDefault();
        }
        finally { filtering = false; }
        if (Release != null) Versions.ScrollIntoView(Release);
        ShowStatus(list.Length == 0 ? "没有匹配的版本，请更换分类或关键词。" : "");
        if (Release == null || previous != Release.Id || Build == null && loaderRequest?.IsCancellationRequested != false) LoadBuilds();
    }

    private void VersionChanged(object sender, SelectionChangedEventArgs e) => LoadBuilds();
    private void LoaderChanged(object sender, SelectionChangedEventArgs e) => LoadBuilds();
    private async void LoadBuilds()
    {
        if (!ready || filtering) return;
        loaderRequest?.Cancel();
        Builds.ItemsSource = null;
        InstanceName.IsEnabled = false;
        if (customName == null)
        {
            suggesting = true;
            InstanceName.Clear();
            suggesting = false;
        }
        SelectedLabel.Text = Release?.Id ?? "";
        Install.IsEnabled = false;
        InstallNote.SetResourceReference(ForegroundProperty, "Muted");
        InstallNote.Text = "";
        if (Release is not { } version) return;
        var loader = (ModLoader)Loader.SelectedIndex;
        Builds.IsEnabled = loader != ModLoader.Vanilla;
        using var request = new CancellationTokenSource();
        loaderRequest = request;
        try
        {
            IReadOnlyList<LoaderBuild> builds = [LoaderBuild.Vanilla];
            if (loader != ModLoader.Vanilla)
            {
                InstallNote.Text = "查找兼容的加载器…";
                await Task.Delay(220, request.Token);
                using var network = new Network(host.Settings.Source);
                builds = await new LoaderCatalog(network).ListAsync(loader, version.Id, request.Token);
            }
            if (request.IsCancellationRequested || loaderRequest != request || version != Release ||
                (int)loader != Loader.SelectedIndex) return;
            Builds.ItemsSource = builds;
            Builds.SelectedItem = builds.FirstOrDefault(b => b.Stable) ?? builds.FirstOrDefault();
            if (Build == null) InstallNote.Text = "没有兼容的加载器，请更换版本。";
        }
        catch (Exception ex) { if (!request.IsCancellationRequested) InstallNote.Text = ex.Message; }
        finally { if (loaderRequest == request) loaderRequest = null; }
    }

    private void BuildChanged(object sender, SelectionChangedEventArgs e) => SuggestName();

    private void SuggestName()
    {
        if (!ready || Release == null || Build == null) return;
        string name = Build.DefaultId(Release.Id);
        string candidate = name;
        for (int n = 2; n <= 99 && Directory.Exists(host.Folder.Version(candidate)); n++) candidate = $"{name}-{n}";
        lastSuggestion = candidate;
        InstanceName.IsEnabled = true;
        suggesting = true;
        InstanceName.Text = customName ?? candidate;
        suggesting = false;
        ValidateName();
    }

    private void NameChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || suggesting) return;
        customName = string.IsNullOrWhiteSpace(InstanceName.Text) || InstanceName.Text == lastSuggestion ? null : InstanceName.Text;
        ValidateName();
    }
    private void ValidateName()
    {
        if (!ready) return;
        if (Build == null || Release == null) { Install.IsEnabled = false; return; }
        try
        {
            string id = Paths.Name(InstanceName.Text.Trim());
            if (id.StartsWith(".fsm-", StringComparison.OrdinalIgnoreCase) || id.Length > 100)
                throw new InvalidDataException("名称请勿以 .fsm- 开头，长度最多 100 个字符。");
            if (Directory.Exists(host.Folder.Version(id)) || File.Exists(host.Folder.Version(id)) ||
                ((Build.Loader != ModLoader.Vanilla || id != Release.Id) && id.Equals(Release.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("版本名已占用，请换一个名称。");
            InstallNote.SetResourceReference(ForegroundProperty, "Muted");
            InstallNote.Text = "自动校验游戏文件和依赖。";
            Install.IsEnabled = !host.Busy && !host.Playing;
        }
        catch (Exception ex)
        {
            InstallNote.SetResourceReference(ForegroundProperty, "Danger");
            InstallNote.Text = ex.Message;
            Install.IsEnabled = false;
        }
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || Release is not { } version || Build is not { } build) return;
        string id = InstanceName.Text.Trim();
        bool isolated = Isolated.IsChecked == true;
        if (await host.WorkAsync("安装 " + id, job => job.Installer.InstallAsync(version, build, id, isolated, job.Progress, job.Token), "已安装 " + id))
        {
            if (InstanceName.Text.Trim() == id) { customName = null; SuggestName(); }
            Installed(id);
        }
    }

    private void Installed(string id)
    {
        if (host.Current == Section.Download) host.SelectVersion(id);
        else host.Notify("已安装 " + id + "，可在版本列表中选择。");
    }

    private void ResetSearch()
    {
        searchRequest?.Cancel();
        resultsFilter = null;
        Hits.ItemsSource = null;
        Prev.IsEnabled = Next.IsEnabled = false;
        PageLabel.Text = "1";
        SearchNote.Text = "输入关键词搜索，或直接点「搜索」查看热门资源";
    }

    private void CriteriaChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        targetKey = SearchTarget;
        UpdateSourceLabel();
        UpdateTarget();
        ResetSearch();
    }
    private void UpdateTarget()
    {
        bool pack = TypeBox.SelectedIndex == (int)ResourceType.Modpack;
        Compatible.Visibility = !pack && host.Selected.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Target.Text = pack ? "整合包将创建新的独立版本" : host.Selected.Length == 0 ? "未选择游戏版本" : "安装到  ·  " + host.Selected;
    }
    private void Compatibility(object sender, RoutedEventArgs e) => ResetSearch();
    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResetSearch();
    }
    private void SearchKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) SearchPage(0); }
    private void SearchClick(object sender, RoutedEventArgs e) => SearchPage(0);
    private void PrevClick(object sender, RoutedEventArgs e) => SearchPage(page - 1);
    private void NextClick(object sender, RoutedEventArgs e) => SearchPage(page + 1);
    private async void SearchPage(int index)
    {
        ResetSearch();
        using var request = new CancellationTokenSource();
        searchRequest = request;
        SearchNote.Text = "正在搜索…";
        try
        {
            var type = (ResourceType)TypeBox.SelectedIndex;
            var filter = new ResourceFilter(type, Provider: (Provider)ProviderBox.SelectedIndex);
            if (Compatible.IsChecked == true && host.Selected.Length != 0 && type != ResourceType.Modpack)
            {
                var version = VersionInfo.Resolve(host.Folder, host.Selected);
                filter = filter with { Game = version.BaseId, Loader = version.Loader };
            }
            using var network = new Network(host.Settings.Source);
            var results = await new ResourceCatalog(network, host.Vault.CurseKey).SearchAsync(Search.Text.Trim(), filter, index, request.Token);
            if (request.IsCancellationRequested) return;
            resultsFilter = filter;
            page = index;
            Hits.ItemsSource = results;
            SearchNote.Text = results.Count == 0 ? "没有符合条件的项目" : "";
            PageLabel.Text = (page + 1).ToString();
            Prev.IsEnabled = page > 0;
            Next.IsEnabled = results.Count == ResourceCatalog.PageSize;
        }
        catch (Exception ex) { if (!request.IsCancellationRequested) SearchNote.Text = ex.Message; }
        finally { if (searchRequest == request) searchRequest = null; }
    }

    private void HitChanged(object sender, SelectionChangedEventArgs e) =>
        GetFile.IsEnabled = ResourceLink.IsEnabled = Hits.SelectedItem != null;
    private void HitDouble(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Hits, e.OriginalSource as DependencyObject) != null) GetFileClick(sender, e);
    }
    private async void OpenProject(object sender, RoutedEventArgs e)
    {
        if (Hits.SelectedItem is ProjectHit hit) await Browser.FollowAsync(host, (Button)sender, hit.Link);
    }

    private async void GetFileClick(object sender, RoutedEventArgs e)
    {
        if (!host.CanEdit() || Hits.SelectedItem is not ProjectHit hit || resultsFilter is not { } filter) return;
        bool pack = filter.Type == ResourceType.Modpack;
        string id = host.Selected;
        if (!pack && id.Length == 0) { host.Notify("请先选择要安装到的游戏版本。"); return; }
        IReadOnlyList<ResourceFile> files = [];
        if (filter.Type == ResourceType.Mod && VersionInfo.Resolve(host.Folder, id).Loader == ModLoader.Vanilla &&
            !Dialogs.Confirm(host, "当前选择的是原版", "该版本没有模组加载器，通常无法加载模组。可以先在 Minecraft 下载页安装 Fabric、Quilt、Forge 或 NeoForge，再选择新版本。", "仍然下载")) return;
        if (!await host.WorkAsync("获取可用文件", async job =>
            files = await job.Resources.FilesAsync(hit.Id, filter, job.Token)) || host.Current != Section.Download || Tabs.SelectedIndex != 1 ||
            resultsFilter != filter || !ReferenceEquals(Hits.SelectedItem, hit) || host.Selected != id) return;
        if (files.Count == 0) { host.Notify("没有匹配的文件。"); return; }
        string? world = null;
        if (filter.Type == ResourceType.Datapack)
        {
            string game = host.Folder.Game(id, InstanceSettings.Read(host.Folder, id).Isolated);
            var worlds = LocalContent.Worlds(game).Select(name => new { Name = name }).ToArray();
            if (worlds.Length == 0) { host.Notify("此版本还没有世界，请先创建或恢复存档。"); return; }
            world = Dialogs.Select(host, "选择世界", "数据包仅安装到所选世界，建议先备份存档。", worlds, "Name")?.Name;
            if (world == null) return;
        }
        var file = Dialogs.Select(host, hit.Name, pack ? "选择整合包版本" : $"安装到 {world ?? id}，请确认版本兼容且来源可信。", files, nameof(ResourceFile.Display), "下载");
        if (file == null) return;
        if (pack)
        {
            string path = "";
            if (await host.WorkAsync("下载整合包", async job =>
            {
                var transfer = file.ToTransfer(Paths.Under(job.Folder.Cache, "packs/" + Guid.NewGuid().ToString("N")));
                path = transfer.FileName;
                await job.Network.FetchAsync(transfer, job.Token);
            })) await ImportPack(path);
            return;
        }
        await host.WorkAsync("安装游戏资源", async job =>
        {
            var profile = InstanceSettings.Read(job.Folder, id);
            var selected = filter.Type == ResourceType.Mod
                ? await job.Resources.WithDependenciesAsync(file, filter, job.Progress, job.Token) : [file];
            string game = job.Folder.Game(id, profile.Isolated);
            if (world != null) game = Paths.Under(game, "saves/" + Paths.Name(world));
            await job.Resources.InstallAsync(game, filter.Type, selected, job.Progress, job.Token);
        }, "已安装到 " + (world ?? id));
    }

    private async Task ImportPack(string path)
    {
        if (!host.CanEdit()) return;
        PackInfo? info = null;
        if (!await host.WorkAsync("读取整合包", _ => { info = Packs.Inspect(path); return Task.CompletedTask; }) || info == null) return;
        string? id = Dialogs.Input(host, "为整合包创建独立版本", info.Summary + "\n仅安装来源可信的整合包。请填写版本名。", info.Name, "安装");
        if (string.IsNullOrWhiteSpace(id)) return;
        id = id.Trim();
        var catalog = host.Catalog;
        if (await host.WorkAsync("安装整合包", async job =>
        {
            catalog ??= await new VersionCatalog(job.Folder, job.Network).LoadAsync(job.Token);
            await new Packs(job.Folder, job.Network, job.Options, job.Resources).InstallAsync(path, id, catalog, job.Progress, job.Token);
        }, "整合包已安装")) Installed(id);
    }

    private async void PackDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files) await ImportPack(files[0]);
        else host.Notify("请一次拖入一个整合包。");
    }
    private async void ChoosePack(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "整合包|*.mrpack;*.zip" };
        if (picker.ShowDialog(host) == true) await ImportPack(picker.FileName);
    }
    private void FindPack(object sender, RoutedEventArgs e) { TypeBox.SelectedIndex = 3; Tabs.SelectedIndex = 1; SearchPage(0); }
    private void CancelClick(object sender, RoutedEventArgs e) => host.CancelWork();
    private void ViewLogs(object sender, RoutedEventArgs e) => host.Navigate(Section.More, 1);
}
