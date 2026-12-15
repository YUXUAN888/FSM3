using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace FSM3;

internal enum Section { Game, Download, Versions, More, Settings, Instance }

internal sealed class Job(GameFolder folder, LauncherSettings options, Network network,
    IProgress<WorkStatus> progress, CancellationToken token, string key)
{
    public GameFolder Folder { get; } = folder;
    public LauncherSettings Options { get; } = options;
    public Network Network { get; } = network;
    public IProgress<WorkStatus> Progress { get; } = progress;
    public CancellationToken Token { get; } = token;
    public ResourceCatalog Resources => new(Network, key);
    public Installer Installer => new(Folder, Network, Options);
}

public partial class MainWindow : Window
{
    internal LauncherSettings Settings { get; }
    internal SettingsStore Store { get; }
    internal GameFolder Folder => new(Settings.CurrentFolder);
    internal string Selected => Settings.Selection;
    internal Vault Vault { get; }
    internal bool PreviewMode { get; }
    internal bool Busy => active != null;
    internal bool Playing => Running != null && !Running.Completion.IsCompleted;
    internal RunningGame? Running { get; private set; }
    internal readonly ObservableCollection<string> Logs = [];
    internal Section Current { get; private set; }
    internal event Action? JobChanged;
    internal WorkStatus? Status { get; private set; }
    internal Catalog? Catalog { get; set; }
    internal PlayerSession? External { get; set; }
    internal PlayerSession? MicrosoftSession { get; private set; }
    private DateTimeOffset lastLogin;
    private CancellationTokenSource? active;
    private readonly DispatcherTimer saveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(330) };
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer warningTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private bool expanded, shuttingDown;
    private UserControl? currentPage;
    private int transition;
    private readonly Dictionary<Section, UserControl> pages = [];
    private Button[] Navigation => [NavGame, NavDownload, NavVersions, NavMore, NavSettings];

    internal MainWindow(SettingsStore store, LauncherSettings settings, bool previewMode = false)
    {
        Store = store;
        Settings = settings;
        PreviewMode = previewMode;
        Vault = new(store.Directories);
        InitializeComponent();
        var build = typeof(MainWindow).Assembly.GetName().Version;
        Revision.Text = $"修订 {build?.Build:00}";
        Revision.ToolTip = build?.ToString(3);
        PreviewMouseWheel += WheelMotion.OnWheel;
        saveTimer.Tick += (_, _) => Save();
        warningTimer.Tick += (_, _) =>
        {
            if (!Warning.IsMouseOver && !Warning.IsKeyboardFocused) DismissWarning();
        };
        toastTimer.Tick += (_, _) =>
        {
            toastTimer.Stop();
            Motion.Fade(Toast, 0, 165, () => { if (!toastTimer.IsEnabled) Toast.Visibility = Visibility.Collapsed; });
        };
        string? notice = store.Notice;
        Vault.Load();
        if (Vault.ReadFailed) notice = "部分本机账号无法读取，原文件已保留。";
        RefreshSelection();
        UpdateThemeIcon();
        Navigate(Section.Game);
        Loaded += (_, _) =>
        {
            UpdateMarker(false);
            if (notice != null) Notify(notice);
        };
        SizeChanged += (_, _) => Dispatcher.InvokeAsync(() => UpdateMarker(false), DispatcherPriority.Loaded);
    }

    internal void RefreshSelection()
    {
        try
        {
            var installed = Folder.Installed().ToList();
            if (!installed.Contains(Selected)) Settings.Selection = installed.FirstOrDefault() ?? "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Settings.Selection = "";
            Log(ex.Message);
        }
    }

    private bool saveWarningShown;
    internal void QueueSave()
    {
        if (PreviewMode || shuttingDown) return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    internal bool Save(bool manual = false)
    {
        saveTimer.Stop();
        if (PreviewMode) return true;
        try
        {
            Store.Save(Settings);
            saveWarningShown = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!saveWarningShown || manual)
            {
                saveWarningShown = true;
                Warn("设置暂时无法写入，本次会话中仍然有效。", "无法保存设置 · " + Store.FilePath + " · " + ex.Message);
            }
            return false;
        }
    }

    internal void SelectVersion(string id, bool home = true)
    {
        Settings.Selection = Paths.Name(id);
        Save();
        if (home) Navigate(Section.Game);
    }

    internal void Navigate(Section section, int tab = -1)
    {
        if (section == Section.Instance && Selected.Length == 0) section = Section.Versions;
        if (currentPage != null && section == Current && tab < 0 && section is not (Section.Game or Section.Versions))
        { SetMenu(false); return; }
        if (currentPage is SettingsPage old && !old.Commit()) return;
        if (currentPage is InstancePage oldInstance && !oldInstance.Commit(leaving: true)) return;
        if (currentPage is GamePage oldGame) oldGame.Remember();
        if (currentPage is MorePage oldMore) oldMore.Remember();
        SetMenu(false);
        var previous = Current;
        if (!pages.TryGetValue(section, out var page))
        {
            page = section switch
            {
                Section.Game => new GamePage(this),
                Section.Download => new DownloadPage(this),
                Section.More => new MorePage(this),
                Section.Settings => new SettingsPage(this),
                Section.Versions => new VersionsPage(this),
                Section.Instance => new InstancePage(this),
                _ => throw new ArgumentOutOfRangeException(nameof(section))
            };
            pages.Add(section, page);
        }
        try
        {
            switch (page)
            {
                case GamePage home: home.Refresh(); break;
                case DownloadPage download: download.Refresh(tab); break;
                case MorePage more: more.Refresh(tab); break;
                case SettingsPage preferences: preferences.Refresh(tab); break;
                case VersionsPage versions: versions.Refresh(); break;
                case InstancePage instance: instance.Refresh(tab); break;
            }
        }
        catch (Exception ex) { Error(ex); return; }
        Current = section;
        if (currentPage != page) ShowPage(page, previous);
        UpdateMarker(true);
    }

    private void ShowPage(UserControl page, Section previous)
    {
        var old = currentPage;
        currentPage = page;
        int revision = ++transition;
        bool animate = old != null && Motion.Active && IsLoaded;
        bool horizontal = previous == Section.Instance || Current == Section.Instance;
        int direction = Current > previous ? 1 : -1;
        bool returning = PageStack.Children.Contains(page);
        if (!returning) PageStack.Children.Add(page);
        page.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(page, KeyboardNavigationMode.Continue);
        Panel.SetZIndex(page, revision);
        void Finish()
        {
            if (revision != transition) return;
            for (int i = PageStack.Children.Count - 1; i >= 0; --i)
                if (PageStack.Children[i] != page) PageStack.Children.RemoveAt(i);
        }
        if (!animate)
        {
            Finish();
            Motion.Reset(page);
            return;
        }
        if (old!.IsKeyboardFocusWithin) Keyboard.ClearFocus();
        old.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(old, KeyboardNavigationMode.None);
        Motion.Move(old, horizontal, -direction * (horizontal ? 15 : 6), 210);
        Motion.Fade(old, 0, 155);
        Motion.Move(page, horizontal, 0, 340, returning ? null : direction * (horizontal ? 24 : 11));
        Motion.Fade(page, 1, 215, Finish, returning ? null : 0);
    }

    internal void Log(string message) => AppendLog($"[{DateTime.Now:HH:mm:ss}] {message}");

    private void AppendLog(string message)
    {
        if (shuttingDown) return;
        Logs.Add(message);
        if (Logs.Count > GameOutput.Capacity) Logs.RemoveAt(0);
    }

    internal void Error(Exception ex)
    {
        if (ex is UnauthorizedAccessException or System.Security.SecurityException ||
            ex is IOException io && (io.HResult & 0xffff) is 5 or 19 or 32 or 33)
        {
            Warn("文件只读或被占用，请检查所在目录。", "文件访问受限 · " + ex.Message);
            return;
        }
        string message = ex switch
        {
            OperationCanceledException => "操作已取消或网络请求超时。",
            JsonException => "数据格式有误。请刷新清单或检查版本配置。",
            System.Net.Http.HttpRequestException => "网络连接失败，请检查网络或稍后重试。",
            _ => ex.Message
        };
        Warn(message, message == ex.Message ? message : message + " " + ex.Message);
    }

    // Recoverable failures must not take keyboard focus or prevent closing the main window.
    private void Warn(string summary, string detail)
    {
        Log(detail);
        if (shuttingDown) return;
        toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
        bool hidden = Warning.Visibility != Visibility.Visible;
        WarningText.Text = summary.Split(['\r', '\n'], 2)[0];
        System.Windows.Automation.AutomationProperties.SetName(Warning, WarningText.Text + " 查看日志");
        Warning.IsHitTestVisible = true;
        Warning.Visibility = Visibility.Visible;
        Motion.Move(Warning, false, 0, 275, hidden ? -6 : null);
        Motion.Fade(Warning, 1, 165, from: hidden ? 0 : null);
        warningTimer.Stop();
        warningTimer.Start();
    }

    private void DismissWarning()
    {
        warningTimer.Stop();
        if (Warning.Visibility != Visibility.Visible) return;
        Warning.IsHitTestVisible = false;
        Motion.Fade(Warning, 0, 155, () => { if (!warningTimer.IsEnabled) Warning.Visibility = Visibility.Collapsed; });
    }

    internal void Notify(string text)
    {
        if (shuttingDown) return;
        warningTimer.Stop();
        Warning.Visibility = Visibility.Collapsed;
        ToastText.Text = text;
        bool hidden = Toast.Visibility != Visibility.Visible;
        Toast.Visibility = Visibility.Visible;
        Motion.Move(Toast, false, 0, 280, hidden ? -6 : null);
        Motion.Fade(Toast, 1, 170, from: hidden ? 0 : null);
        toastTimer.Stop();
        toastTimer.Start();
    }

    internal bool CanEdit()
    {
        if (Busy) { Notify("有任务正在进行，请先完成或取消。"); return false; }
        if (Playing) { Notify("请先退出游戏再进行此操作。"); return false; }
        return true;
    }

    internal async Task<bool> WorkAsync(string title, Func<Job, Task> work, string? success = null)
    {
        if (Busy) { Notify("有任务正在进行，请先完成或取消。"); return false; }
        using var cancel = new CancellationTokenSource();
        active = cancel;
        using var network = new Network(Settings.Source, Settings.Parallelism);
        JobStrip.Visibility = Visibility.Visible;
        Log(title);
        string previous = "";
        void Report(WorkStatus value)
        {
            if (active != cancel || shuttingDown) return;
            if (previous != value.Stage && value.Stage != title) Log(value.Stage);
            previous = value.Stage;
            Status = value;
            JobName.Text = value.Stage + (value.Detail.Length > 0 ? "  ·  " + value.Detail : "");
            JobName.ToolTip = JobName.Text;
            JobPercent.Text = value.Total == 0 ? "" : $"{value.Completed:N0} / {value.Total:N0}   {value.Percent:0}%";
            JobBar.IsIndeterminate = value.Total == 0;
            Motion.To(JobBar, RangeBase.ValueProperty, value.Percent, 160);
            JobChanged?.Invoke();
        }
        try
        {
            Report(new(title));
            var copy = JsonSerializer.Deserialize<LauncherSettings>(JsonSerializer.Serialize(Settings))!;
            var context = new Job(new(copy.CurrentFolder), copy, network, new Progress<WorkStatus>(Report),
                cancel.Token, Vault.CurseKey);
            await Task.Run(() => work(context), cancel.Token);
            if (success != null) { Notify(success); Log(success); }
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Log("已取消 " + title);
            Notify("任务已取消，已校验的文件会保留。");
            return false;
        }
        catch (Exception ex) { Error(ex); return false; }
        finally
        {
            JobStrip.Visibility = Visibility.Collapsed;
            Status = null;
            active = null;
            JobChanged?.Invoke();
        }
    }

    internal void SetMicrosoft(MicrosoftLogin login)
    {
        MicrosoftSession = login.Session;
        lastLogin = DateTimeOffset.UtcNow;
        try { Vault.Put(login); }
        catch (Exception ex) when (UserFile.StorageError(ex) || ex is System.Security.Cryptography.CryptographicException)
        {
            Log("账号未能保存到本机。");
            Notify("已登录。本机无法保存凭据，下次打开时请重新登录。");
        }
        Settings.AccountId = login.Session.Uuid;
        Settings.Login = LoginKind.Microsoft;
        Save();
    }

    internal void ForgetMicrosoft(string id)
    {
        Vault.Remove(id);
        MicrosoftSession = null;
        Settings.AccountId = Vault.Accounts.FirstOrDefault()?.Uuid ?? "";
        Save();
    }

    internal async Task<PlayerSession> AccountAsync(Job job)
    {
        var options = job.Options;
        if (options.Login == LoginKind.Offline) return PlayerSession.Offline(options.Player);
        if (options.Login == LoginKind.External)
            return External ?? throw new InvalidOperationException("请先在游戏页登录外置账号。");
        if (MicrosoftSession?.Uuid == options.AccountId && MicrosoftSession.ClientId == options.ClientId &&
            DateTimeOffset.UtcNow - lastLogin < TimeSpan.FromMinutes(45)) return MicrosoftSession;
        var account = Vault.Accounts.FirstOrDefault(a => a.Uuid == options.AccountId);
        if (account == null || account.Refresh.Length == 0 || account.ClientId != options.ClientId)
            throw new InvalidOperationException("请先在游戏页添加微软账号。");
        job.Progress.Report(new("刷新微软登录", account.Player));
        using var auth = new Accounts();
        var login = await auth.RefreshAsync(options.ClientId, account.Refresh, job.Token);
        await Dispatcher.InvokeAsync(() => SetMicrosoft(login));
        return login.Session;
    }

    internal async Task LaunchAsync(string? server = null, bool demo = false)
    {
        if (Busy || Playing) { Notify("请先完成当前任务或退出游戏。"); return; }
        if (Selected.Length == 0)
        {
            Navigate(Section.Download, 0);
            return;
        }
        if (currentPage is GamePage view) view.Remember();
        Save();
        RunningGame? run = null;
        using var output = new GameOutput(AppendLog);
        bool ok = await WorkAsync("准备启动 " + Selected, async job =>
        {
            var session = await AccountAsync(job);
            var profile = InstanceSettings.Read(job.Folder, job.Options.Selection);
            run = await new GameLauncher(job.Folder, job.Network).StartAsync(job.Options.Selection,
                job.Options, profile, session, job.Progress, output, job.Token, server, demo);
        });
        if (!ok || run == null) return;
        Running = run;
        JobChanged?.Invoke();
        Log("已启动游戏进程 " + run.ProcessId);
        if (Settings.MinimizeOnLaunch) WindowState = WindowState.Minimized;
        try
        {
            var exit = await run.Completion;
            Running = null;
            if (shuttingDown) return;
            if (WindowState == WindowState.Minimized && Settings.MinimizeOnLaunch) WindowState = WindowState.Normal;
            output.Flush();
            Log(exit.Summary);
            if (exit.Code == 0) Notify(exit.Summary);
            else if (Dialogs.Confirm(this, "游戏已退出", exit.Summary + "\n\n" + exit.LogFile, "查看日志"))
                Navigate(Section.More, 1);
        }
        catch (Exception ex) { Error(ex); }
        finally { Running = null; JobChanged?.Invoke(); }
    }

    private void UpdateMarker(bool animate)
    {
        var selected = Current == Section.Instance ? Section.Versions : Current;
        var activeButton = Navigation.First(b => b.Tag.ToString() == selected.ToString());
        foreach (var item in Navigation)
        {
            item.Background = Brushes.Transparent;
            item.SetResourceReference(ForegroundProperty, item == activeButton ? "AccentInk" : "Text");
        }
        if (!activeButton.IsLoaded) return;
        double y = activeButton.TranslatePoint(new Point(0, 0), nvSample).Y + (activeButton.ActualHeight - NavMarker.Height) / 2;
        Motion.To(MarkerShift, TranslateTransform.YProperty, y, animate ? 310 : 0);
    }

    private void SetMenu(bool value)
    {
        if (value == expanded) return;
        expanded = value;
        MenuToggle.ToolTip = value ? "收起菜单" : "展开菜单";
        Shield.Visibility = Visibility.Visible;
        Shield.IsHitTestVisible = value;
        Motion.Fade(Shield, value ? 1 : 0, 210, () => { if (!expanded) Shield.Visibility = Visibility.Collapsed; });
        int duration = value ? 320 : 265;
        Motion.To(nvSample, WidthProperty, value ? 185 : 60, duration);
        Motion.To(NavMarker, WidthProperty, value ? 171 : 46, duration);
    }

    internal void UpdateThemeIcon() => ThemeLink.Content = FindResource(App.Dark ? "SunSymbol" : "MoonSymbol");
    private void ToggleTheme(object sender, RoutedEventArgs e)
    {
        Settings.Theme = App.Dark ? AppTheme.Light : AppTheme.Dark;
        App.ApplyTheme(Settings);
        UpdateThemeIcon();
        if (currentPage is SettingsPage prefs) prefs.RefreshTheme();
        if (currentPage is GamePage page) page.RefreshTheme();
        QueueSave();
    }

    private void Item(object sender, RoutedEventArgs e) => Navigate(Enum.Parse<Section>((string)((Button)sender).Tag));
    private void OpenLogs(object sender, RoutedEventArgs e)
    {
        DismissWarning();
        Navigate(Section.More, 1);
    }
    private void MenuClick(object sender, RoutedEventArgs e) => SetMenu(!expanded);
    private void CloseMenu(object sender, MouseButtonEventArgs e) => SetMenu(false);
    private void MinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void MaximizeWindow(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void WindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, MaximizeButton.ToolTip.ToString());
    }
    private void StopWork(object sender, RoutedEventArgs e) => active?.Cancel();
    internal void CancelWork() => active?.Cancel();
    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (e.ClickCount == 2) MaximizeWindow(sender, e);
        else DragMove();
    }

    private async void KeyDownWindow(object sender, KeyEventArgs e)
    {
        // The open list owns Escape and Enter. Let ComboBox handle them before any window shortcut.
        if (Mouse.Captured is ComboBox { IsDropDownOpen: true } ||
            e.OriginalSource is ComboBox { IsDropDownOpen: true } or ComboBoxItem) return;
        if (e.Key == Key.Escape && expanded) { SetMenu(false); e.Handled = true; }
        else if (e.Key == Key.Escape && warningTimer.IsEnabled) { DismissWarning(); e.Handled = true; }
        else if (e.Key == Key.Escape && Current is Section.Instance or Section.Versions) { Navigate(Section.Game); e.Handled = true; }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.D1: Navigate(Section.Game); break;
            case Key.D2: Navigate(Section.Download); break;
            case Key.D3: Navigate(Section.Versions); break;
            case Key.D4: Navigate(Section.More); break;
            case Key.OemComma: Navigate(Section.Settings); break;
            case Key.Enter when Current == Section.Game:
                e.Handled = true;
                if (!e.IsRepeat) await LaunchAsync();
                return;
            default: return;
        }
        e.Handled = true;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (PreviewMode) return;
        if (Busy)
        {
            if (!Dialogs.Confirm(this, "任务还在进行", "取消当前任务并退出 FSM3？", "取消并退出")) { e.Cancel = true; return; }
            active?.Cancel();
        }
        if (Playing && !Dialogs.Confirm(this, "游戏仍在运行", "关闭启动器将停止收集日志，建议将窗口最小化。", "仍然关闭"))
        { e.Cancel = true; return; }
        shuttingDown = true;
        saveTimer.Stop();
        toastTimer.Stop();
        warningTimer.Stop();
        try
        {
            if (currentPage is SettingsPage prefs) prefs.Commit();
            if (currentPage is InstancePage instance) instance.Commit(leaving: true);
            if (currentPage is GamePage game) game.Remember();
            if (currentPage is MorePage more) more.Remember();
            Save();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A final best-effort save must never put another dialog in front of a closing window.
            Log("关闭时无法保存 · " + error.Message);
        }
    }
}
