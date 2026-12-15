using Microsoft.Win32;
using System.Windows.Media.Imaging;

namespace FSM3.Pages;

public partial class GamePage : UserControl
{
    private readonly MainWindow host;
    private bool updating = true;
    private int tipIndex;
    private static readonly Lazy<BitmapImage> DefaultFace = new(() =>
        new(new Uri("pack://application:,,,/FSM3.10;component/Assets/Steve.png")));
    private string? currentSkin;
    private readonly Dictionary<string, string> skinFiles = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] Tips =
    [
        "开启版本隔离后，每个版本都有自己的模组、存档和设置。",
        "按 Ctrl + Enter 启动游戏，按 Ctrl + 1 至 4 切换页面。",
        "找不到旧存档？看看「版本设置」里是否开启了版本隔离。",
        "游戏突然闪退？试试在「模组管理」里停用最近添加的模组。",
        "在「版本设置」里点击「校验修复」，可以补全缺失的游戏文件。",
        "洞庭有归客，潇湘逢故人。今天也别忘了给喜欢的世界做一份备份。"
    ];

    internal GamePage(MainWindow owner)
    {
        host = owner;
        InitializeComponent();
        OfflineName.Text = host.Settings.Player;
        Scene.SizeChanged += (_, _) =>
        {
            var compact = Scene.ActualHeight < 222 || Scene.ActualWidth < 390;
            Greeting.Margin = compact ? new Thickness(16, 12, 0, 0) : new Thickness(22, 19, 0, 0);
            Welcome.FontSize = compact ? 18 : 21;
            Poem.FontSize = compact ? 12 : 13;
            Poem.LineHeight = compact ? 17 : 21;
            Poem.Margin = new Thickness(0, compact ? 4 : 7, 0, 0);
        };
        Server.Text = host.Settings.ExternalServer;
        IDTab.SelectedIndex = (int)host.Settings.Login;
        RP.Text = Tips[tipIndex];
        updating = false;
        host.JobChanged += UpdateAction;
    }

    public void Refresh()
    {
        updating = true;
        try
        {
            UpdateAction();
            RefreshTheme();
            NowV.Text = host.Selected.Length == 0 ? "选择 Minecraft 版本" : host.Selected;
            NowV.ToolTip = host.Selected;
            var account = host.Vault.Accounts.FirstOrDefault(a => a.Uuid == host.Settings.AccountId);
            AccountsList.ItemsSource = host.Vault.Accounts.ToList();
            AccountsList.SelectedItem = account;
            AccountsList.Visibility = host.Vault.Accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            MsLogo.Visibility = account == null ? Visibility.Visible : Visibility.Collapsed;
            MicrosoftFace.Visibility = Forget.Visibility = OnlineSkin.Visibility = account == null ? Visibility.Collapsed : Visibility.Visible;
            MsNotice.Visibility = account == null ? Visibility.Visible : Visibility.Collapsed;
            MsTitle.Text = account == null ? "Microsoft 账号" : "Minecraft · Java 版";
            if (account != null) _ = LoadFaceAsync(account);
            ServerTitle.Text = host.External == null ? "外置登录 · Yggdrasil" : "已登录  " + host.External.Name;
            ExternalButton.Content = host.External == null ? "登录" : "退出登录";
            Server.IsEnabled = Username.IsEnabled = Password.IsEnabled = host.External == null;
            ShowSkin();
            ShowIdentity(false);
        }
        finally { updating = false; }
    }

    public void RefreshTheme() => Scene.Refresh();

    private void FindSkins()
    {
        skinFiles.Clear();
        foreach (var directory in host.Store.Directories)
        {
            try
            {
                var root = Paths.Under(directory, "skins");
                if (!Directory.Exists(root)) continue;
                foreach (string path in Directory.EnumerateFiles(root, "*.png"))
                {
                    string name = Path.GetFileName(path);
                    if (!skinFiles.TryGetValue(name, out var previous) ||
                        File.GetLastWriteTimeUtc(path) > File.GetLastWriteTimeUtc(previous))
                        skinFiles[name] = Paths.Under(root, name);
                }
            }
            catch (Exception ex) when (UserFile.StorageError(ex) || ex is InvalidDataException)
            { host.Log("部分离线头像无法读取。"); }
        }
    }

    private void ShowSkin()
    {
        if (currentSkin == host.Settings.Skin) return;
        currentSkin = host.Settings.Skin;
        Face.ImageSource = DefaultFace.Value;
        if (string.IsNullOrEmpty(currentSkin)) return;
        try
        {
            FindSkins();
            if (skinFiles.TryGetValue(currentSkin, out string? path) && new FileInfo(path).Length <= 4194304)
                Face.ImageSource = Desktop.SkinFace(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (UserFile.StorageError(ex) || ex is InvalidDataException or NotSupportedException or FileFormatException)
        { host.Log("自定义头像不可用，已恢复默认头像。"); }
    }

    private async Task LoadFaceAsync(SavedAccount account)
    {
        MicrosoftFace.Source = DefaultFace.Value;
        if (string.IsNullOrEmpty(account.Skin) || host.PreviewMode) return;
        try
        {
            var url = Paths.Https(account.Skin.Replace("http://textures.minecraft.net/", "https://textures.minecraft.net/"));
            if (url.Host != "textures.minecraft.net") return;
            using var net = new Network(DownloadSource.Official);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string target = Paths.Under(host.Store.DirectoryPath, $"skins-online/{Paths.Name(Path.GetFileName(url.LocalPath))}.png");
            await net.FetchAsync(new(url.AbsoluteUri, target), cts.Token);
            if (account.Uuid == host.Settings.AccountId) MicrosoftFace.Source = Desktop.SkinFace(await File.ReadAllBytesAsync(target, cts.Token));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FileFormatException or
            NotSupportedException or UnauthorizedAccessException or OperationCanceledException) { host.Log("未获取到在线头像。"); }
    }

    private void UpdateAction()
    {
        LaunchTitle.Text = host.Playing ? "游戏运行中" : host.Busy ? "任务进行中" :
            host.Selected.Length == 0 ? "安装游戏" : "启动游戏";
        StartGame.IsEnabled = !host.Busy && !host.Playing;
        IDTab.IsEnabled = !host.Busy;
        Identities.IsEnabled = !host.Busy;
    }

    public void Remember()
    {
        if (updating) return;
        host.Settings.Player = OfflineName.Text.Trim();
        host.Settings.ExternalServer = Server.Text.Trim();
        host.Settings.Login = (LoginKind)IDTab.SelectedIndex;
    }

    private void PlayerChanged(object sender, TextChangedEventArgs e)
    {
        if (NickHelp == null) return;
        NameCount.Text = $"{OfflineName.Text.Length} / 16";
        bool valid = PlayerSession.IsValidOfflineName(OfflineName.Text);
        NickHelp.SetResourceReference(ForegroundProperty, valid ? "Muted" : "Danger");
        NickHelp.Text = valid ? "3–16 个英文字母、数字或下划线" :
            OfflineName.Text.Trim().Length < 3 ? "请至少输入 3 个字符" : "只能使用英文字母、数字或下划线";
    }

    private void IdentityHeightChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = Identities.ActualHeight < 265;
        var size = compact ? 100 : Math.Clamp(Identities.ActualHeight * .38, 112, 147);
        Portrait.Height = size;
        Portrait.Width = 116 * size / 108;
        NameLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        NameField.Margin = compact ? new Thickness(0, 13, 0, 0) : default;
    }

    private void IdentitySizeChanged(object sender, SizeChangedEventArgs e) => PositionThumb(false);
    private void PositionThumb(bool animate)
    {
        if (IDTab.ActualWidth < 1) return;
        IdentityThumb.Width = IDTab.ActualWidth / 3;
        double x = Math.Max(0, IDTab.SelectedIndex) * IdentityThumb.Width;
        Motion.Move(IdentityThumb, true, x, animate ? 310 : 0);
    }

    private void ShowIdentity(bool animate)
    {
        PositionThumb(animate);
        Microsoft.Visibility = IDTab.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        Offline.Visibility = IDTab.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        External.Visibility = IDTab.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (animate) Motion.Enter(Identities, 6);
    }

    private void IdentityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || e.OriginalSource != IDTab) return;
        Remember();
        ShowIdentity(true);
        host.QueueSave();
    }

    private void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || AccountsList.SelectedItem is not SavedAccount account) return;
        host.Settings.AccountId = account.Uuid;
        host.Save();
        Refresh();
    }

    private void RememberName(object sender, RoutedEventArgs e)
    {
        if (updating || host.Settings.Player == OfflineName.Text.Trim()) return;
        Remember();
        host.QueueSave();
    }
    private async void NameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await host.LaunchAsync();
    }

    private async void LoginMicrosoft(object sender, RoutedEventArgs e)
    {
        Window? dialog = null;
        MicrosoftLogin? result = null;
        bool awaitingPrompt = true;
        var prompt = new Progress<DevicePrompt>(code =>
        {
            if (awaitingPrompt && host.Busy && host.IsLoaded && dialog == null) dialog = Dialogs.Device(host, code);
        });
        var ok = await host.WorkAsync("等待 Microsoft 授权", async job =>
        {
            using var auth = new Accounts();
            result = await auth.SignInAsync(job.Options.ClientId, prompt, job.Token);
        }, "微软账号已添加。");
        awaitingPrompt = false;
        if (dialog?.IsVisible == true) dialog.Close();
        if (ok && result != null)
        {
            host.SetMicrosoft(result);
            Refresh();
        }
    }

    private void ForgetAccount(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not SavedAccount account ||
            !Dialogs.Confirm(host, "移除账号", $"从这台电脑的 FSM3 中移除 {account.Player}？云端账号不受影响。", "移除")) return;
        host.ForgetMicrosoft(account.Uuid);
        Refresh();
    }

    private async void ExternalLogin(object sender, RoutedEventArgs e)
    {
        if (host.External != null) { host.External = null; Refresh(); return; }
        string address = Server.Text.Trim(), user = Username.Text.Trim();
        var url = Paths.Https(address);
        if (!Dialogs.Confirm(host, "确认外置登录服务器",
            $"本次将把外置账号和密码发送给 {url.Host}，并使用 authlib-injector 加载该服务器的身份服务。请只使用可信的服务器和独立密码。", "登录")) return;
        string password = Password.Password;
        Password.Clear();
        Remember();
        PlayerSession? account = null;
        if (await host.WorkAsync("登录外置账号", async job =>
        {
            using var auth = new Accounts();
            account = await auth.ExternalAsync(address, user, password, job.Folder, job.Network, async profiles =>
                await Dispatcher.InvokeAsync(() => Dialogs.Select(host, "选择角色", "该服务器有多个可用角色。", profiles,
                    nameof(ExternalProfile.Name)) ?? throw new OperationCanceledException()), job.Token);
        }, "外置登录成功。"))
        {
            host.External = account;
            Refresh();
        }
    }

    private sealed record SkinChoice(string Label, string? Name);

    private void ChooseSkin(object sender, RoutedEventArgs e)
    {
        FindSkins();
        var items = new List<SkinChoice> { new("＋  导入 PNG 皮肤", null), new("Steve · 默认", "") };
        items.AddRange(skinFiles.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(file =>
            new SkinChoice(Path.GetFileNameWithoutExtension(file), file)));
        var choice = Dialogs.Select(host, "皮肤库（离线）", "离线皮肤用于启动器头像。游戏内显示需要相应的皮肤模组。", items, "Label");
        if (choice == null) return;
        string? name = choice.Name;
        if (name == null)
        {
            var dialog = new OpenFileDialog { Title = "选择离线皮肤", Filter = "Minecraft 皮肤|*.png" };
            if (dialog.ShowDialog(host) != true) return;
            var bytes = File.ReadAllBytes(dialog.FileName);
            _ = Desktop.SkinFace(bytes);
            name = Path.GetFileName(dialog.FileName);
            if (skinFiles.ContainsKey(name) && !Dialogs.Confirm(host, "同名皮肤", $"要替换皮肤库中的 {name} 吗？", "替换")) return;
            new UserFile(host.Store.Directories.Select(dir => Paths.Under(dir, "skins")), name).Write(bytes);
        }
        currentSkin = null;
        host.Settings.Skin = name;
        host.Save();
        ShowSkin();
        Motion.Enter(Offline, 6);
    }

    private async void UploadSkin(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "更换正版皮肤", Filter = "Minecraft 皮肤|*.png" };
        if (dialog.ShowDialog(host) != true) return;
        var bytes = File.ReadAllBytes(dialog.FileName);
        _ = Desktop.SkinFace(bytes);
        var model = Dialogs.Select(host, "更换正版皮肤", "选择手臂模型。上传会更改该微软账号的在线皮肤。",
            new[] { new SkinChoice("经典 · Steve", "classic"), new SkinChoice("纤细 · Alex", "slim") }, "Label", "确认上传");
        if (model == null) return;
        await host.WorkAsync("上传皮肤", async job =>
        {
            var account = await host.AccountAsync(job);
            using var auth = new Accounts();
            await auth.UploadSkinAsync(account, bytes, model.Name == "slim", job.Token);
        }, "皮肤已上传，可能需要一些时间同步。");
    }

    private void RotateTip(object sender, RoutedEventArgs e)
    {
        tipIndex = (tipIndex + 1) % Tips.Length;
        RP.Text = Tips[tipIndex];
        if (Motion.Active)
        {
            double start = (NextTip.RenderTransform as RotateTransform)?.Angle ?? 0;
            var turn = new RotateTransform();
            NextTip.RenderTransformOrigin = new(.5, .5);
            NextTip.RenderTransform = turn;
            Motion.To(turn, RotateTransform.AngleProperty, 360, 480, start % 360);
        }
        Motion.Enter(RP, 5);
    }

    private void FolderClick(object sender, RoutedEventArgs e)
    {
        string path = host.Selected.Length == 0 ? host.Folder.Root :
            host.Folder.Game(host.Selected, InstanceSettings.Read(host.Folder, host.Selected).Isolated);
        Desktop.OpenFolder(path);
    }

    private void ModsClick(object sender, RoutedEventArgs e) => host.Navigate(Section.Instance, 1);
    private void InstallClick(object sender, RoutedEventArgs e) => host.Navigate(Section.Download, 0);
    private void VersionsClick(object sender, RoutedEventArgs e) => host.Navigate(Section.Versions);
    private void InstanceClick(object sender, RoutedEventArgs e) => host.Navigate(Section.Instance, 0);
    private async void LaunchClick(object sender, RoutedEventArgs e) => await host.LaunchAsync();
}
