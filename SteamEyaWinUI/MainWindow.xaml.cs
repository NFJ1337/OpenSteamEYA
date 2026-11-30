using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using SteamEyaWinUI.Controls;
using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Models;
using SteamEyaWinUI.Pages;
using SteamEyaWinUI.Services;
using Windows.Graphics;
using Windows.Media.Core;
using Windows.Media.Playback;
using Microsoft.Web.WebView2.Core;

namespace SteamEyaWinUI;

public sealed partial class MainWindow : Window
{
    public const int DefaultWindowWidth = 1380;
    public const int DefaultWindowHeight = 810;
    public const int MinimumWindowWidth = 1180;
    public const int MinimumWindowHeight = 700;
    public const int MaximumWindowWidth = 10000;
    public const int MaximumWindowHeight = 10000;
    private const string CachedAccountsPageTag = "cachedAccounts";
    // [备用页面] 缓存账号页暂时隐藏，页面/路由/数据全部保留；恢复时只需改回 true。
    private const bool CachedAccountsPageEnabled = false;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmSize = 0x0005;
    private const int SizeMinimized = 1;
    private const nuint WindowSubclassId = 1;
    private const double IntroVideoVolume = 0.1;

    private static nint s_hwnd;
    private static int s_pendingExternalActivation;

    // 状态栏提示的自动收起时间：用户要求所有页面、所有等级（含警告/错误）统一 3 秒。
    // 详情不会丢：警告/错误同时写入 logs\steameya.log，状态栏只做即时反馈。
    private static readonly TimeSpan StatusAutoDismissDelay = TimeSpan.FromSeconds(3);
    // 提示条底色画刷：不透明，颜色 = 对话框底色 与 UI 主题色 的混合（每次显示前重算，换主题色立即生效）。
    private readonly SolidColorBrush _statusPanelBrush = new();
    private bool _statusPanelBrushAttached;
    private readonly DispatcherQueueTimer _statusDismissTimer;
    private readonly DispatcherQueueTimer _windowRestoreCoverTimer;
    private MediaPlayer? _introMediaPlayer;
    private bool _introVideoActive;
    private bool _startupInitializationStarted;
    private TaskCompletionSource<bool>? _introPlaybackCompletion;
    private bool _introPlaybackStartsApp;
    private TrayIconService? _trayIconService;
    private bool _shutdownConfirmed;
    private bool _closePromptOpen;
    private bool _externalActivationReady;
    private bool _cs2TrackerWarmupInitialized;
    private Task? _cs2TrackerWarmupTask;
    private CancellationTokenSource? _autoBackgroundRefreshCts;
    private string? _currentAutomaticBackgroundFile;
    private int _backgroundImageLoadGeneration;
    private bool _initialReleaseNotesDialogShown;

    public static MainWindow? Instance { get; private set; }

    /// <summary>主窗口句柄，供文件/目录选择器等 WinRT 互操作（InitializeWithWindow）使用；在 ConfigureWindowSize 中赋值。</summary>
    public static nint Hwnd => s_hwnd;

    internal Panel ThemedDialogHost => DialogHost;

    /// <summary>
    /// 打开软件就预热 Steam 侧连接（CM 列表 / DNS / TLS），让「一键查询 / 清空无效账号」
    /// 的第一次点击也不用等冷启动。后台进行、失败只写日志，不占用窗口初始化。
    /// </summary>
    private static async Task PrewarmSteamConnectionsAsync()
    {
        try
        {
            await CsPremierScoreService.PrewarmAsync();
        }
        catch (Exception ex)
        {
            AppLog.Info($"Steam 连接预热异常：{ex.Message}");
        }
    }

    public MainWindow()
    {
        Instance = this;

        InitializeComponent();

        // 背景视频的播放器：MediaPlayerElement.MediaPlayer 不会自动创建（只读属性，XAML 里也赋不了），
        // 必须像入场动画那样显式 new 一个再 SetMediaPlayer，否则永远是 null、视频播不出来。
        _backgroundPlayer = new MediaPlayer
        {
            IsLoopingEnabled = true,
            IsMuted = true
        };
        CustomBackgroundMedia.SetMediaPlayer(_backgroundPlayer);

        // 自动背景图优先发起网络加载；维护任务移到首页导航之后。
        var startupSettings = AppState.SettingsService.Load();
        ApplyCustomBackground(startupSettings);

        // 关窗口时停掉背景视频：及时释放解码器与文件句柄。
        Closed += (_, _) =>
        {
            CancelAutomaticBackgroundRefresh();
            StopBackgroundVideo();
        };
        WebViewDataHost.DataMoveFinished += OnWebViewDataMoveFinished;

        StatusInfoBar.RegisterPropertyChangedCallback(
            InfoBar.IsOpenProperty,
            (_, _) => StatusOverlay.Visibility = StatusInfoBar.IsOpen ? Visibility.Visible : Visibility.Collapsed);
        RootLayoutGrid.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnIntroPointerPressed),
            handledEventsToo: true);
        RootLayoutGrid.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler(OnIntroKeyDown),
            handledEventsToo: true);

        // 背景层按系统能力挑：Windows 11 用 Mica；Windows 10 退到桌面亚克力。
        SystemBackdrop = CreateDefaultSystemBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        RootLayoutGrid.ActualThemeChanged += (_, _) => UpdateTitleBarButtonColors();
        SetWindowIcon();
        TitleVersionText.Text = $"v{GitHubUpdateService.CurrentVersion}";

        ApplyTheme(ParseTheme(startupSettings.Theme, startupSettings.UiColor));
        RefreshNavText();
        Loc.LanguageChanged += RefreshNavText;

        _statusDismissTimer = DispatcherQueue.CreateTimer();
        _statusDismissTimer.Interval = StatusAutoDismissDelay;
        _statusDismissTimer.IsRepeating = false;
        _statusDismissTimer.Tick += (_, _) => StatusInfoBar.IsOpen = false;

        // 恢复窗口时合成器需要重新挂载内容；主题底色多保留一小段，避免首帧黑屏。
        _windowRestoreCoverTimer = DispatcherQueue.CreateTimer();
        _windowRestoreCoverTimer.Interval = TimeSpan.FromMilliseconds(120);
        _windowRestoreCoverTimer.IsRepeating = false;
        _windowRestoreCoverTimer.Tick += (_, _) =>
        {
            _windowRestoreCoverTimer.Stop();
            if (AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                WindowActivationCover.Visibility = Visibility.Collapsed;
            }
        };

        AppState.StatusReporter = ShowStatus;
        AppState.BusyChanged += OnBusyChanged;
        AppState.UpdateStateChanged += RefreshUpdateBadge;
        RefreshUpdateBadge();

        ConfigureWindowSize();

        // 预载历史账号，登录页的头像/资料复用依赖该缓存。
        AppState.ReloadHistory();

        // 启动时预构造登录页并保留在 Frame 缓存中，供历史页快速登录和查询复用。
        EnsureLoginPageInitialized();
        // 启动后进入第一个可见的导航页：默认仍是「账号管理」（旧版布局那页），
        // 用户在设置里把它隐藏了就不再进这一页。登录页仍会预构造，导航或历史账号也能快捷进入。
        ApplyNavPageVisibility();
        SelectFirstVisibleNavItem();

        // 首页已开始呈现，再执行不会阻塞背景图与首屏的后台维护任务。
        _ = PrewarmSteamConnectionsAsync();
        _ = RunBackgroundStartupActionAsync(
            "清理已移除的音乐缓存",
            LegacyCacheCleaner.CleanRemovedMusicCacheOnce);
        if (AppPaths.ImportedFromLegacy is { } legacyRoot)
        {
            AppLog.Info($"已从旧数据目录导入：\"{legacyRoot}\" → \"{AppPaths.DataRoot}\"（原目录保持原样，旧版仍可用）");
        }
        _ = RunBackgroundStartupActionAsync(
            "执行每日数据备份",
            DailyBackupService.RunForTodayIfNeeded);

        // 首次启动即解析并持久化 Steam 安装路径（之后上号直接复用，不再每次探测）。
        // 等内容进入可视树（XamlRoot 就绪）后再跑，检测失败才需要弹框。
        RootLayoutGrid.Loaded += OnRootLayoutGridLoaded;

        _ = RunStartupUpdateCheckAsync();
        MarkExternalActivationReady();
    }

    /// <summary>
    /// 启动时的更新检查。
    ///   · 先等一拍再查，避开窗口首帧与启动任务，减少对启动阶段的干扰；
    ///   · 自动检查原本只在失败时写日志、界面上完全静默，用户会误以为「没检测到新版本」——
    ///     所以这里失败会多试两轮（6 秒 / 15 秒），并把每一轮结果都记进日志，方便排查。
    /// 注意整个过程留在 UI 线程（async/await 不切上下文），UpdateStateChanged 的订阅方才能安全刷 UI。
    /// </summary>
    private async Task RunStartupUpdateCheckAsync()
    {
        var startupSettings = AppState.SettingsService.Load();
        var initialDelay = startupSettings.HasShownInitialReleaseNotes
            ? TimeSpan.FromSeconds(8)
            : TimeSpan.FromSeconds(2);
        try
        {
            await Task.Delay(initialDelay);
        }
        catch
        {
            // 取消/异常都不影响后续检查
        }

        var delays = new[] { TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(15) };
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            await AppState.CheckForUpdatesAsync(isAutomatic: true);

            if (AppState.UpdateCheckError is null)
            {
                var latest = AppState.LatestUpdate;
                AppLog.Info(
                    $"更新检查完成：本机 {GitHubUpdateService.CurrentVersion}，" +
                    $"线上 {latest?.LatestVersion ?? "未知"}（有更新：{latest?.IsUpdateAvailable == true}）。");
                return;
            }

            AppLog.Warn($"启动更新检查第 {attempt + 1} 次失败：{AppState.UpdateCheckError}");

            if (attempt >= delays.Length)
            {
                break;
            }

            try
            {
                await Task.Delay(delays[attempt]);
            }
            catch
            {
                return;
            }
        }
    }

    /// <summary>
    /// 首次安装后的首次启动展示一次随安装包分发的本地更新日志。
    /// 不依赖网络；文件缺失时不写已读标记，后续版本补回文件后仍可提示。
    /// </summary>
    private async Task ShowInitialReleaseNotesIfNeededAsync()
    {
        var installNoticePending = LocalReleaseNotesService.HasPendingInstallNotice();
        if (!installNoticePending &&
            AppState.SettingsService.Load().HasShownInitialReleaseNotes)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        catch
        {
            return;
        }

        await TryShowInitialReleaseNotesAsync();
    }

    private async Task TryShowInitialReleaseNotesAsync()
    {
        if (_initialReleaseNotesDialogShown)
        {
            return;
        }

        var settings = AppState.SettingsService.Load();
        if (!LocalReleaseNotesService.HasPendingInstallNotice() &&
            settings.HasShownInitialReleaseNotes)
        {
            return;
        }

        var releaseNotes = LocalReleaseNotesService.TryLoad();
        if (releaseNotes is null)
        {
            AppLog.Warn($"首次安装更新日志未显示：找不到本地文件 {LocalReleaseNotesService.FilePath}");
            return;
        }

        _initialReleaseNotesDialogShown = true;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }

            if (RootLayoutGrid.XamlRoot is not { } xamlRoot)
            {
                continue;
            }

            var content = new StackPanel
            {
                Spacing = 10
            };
            content.Children.Add(new TextBlock
            {
                Text = Loc.Tf(
                    "About_Changelog_Version_Format",
                    releaseNotes.Tag ?? releaseNotes.Version),
                Style = (Style)Application.Current.Resources["SectionTitleTextStyle"]
            });

            if (releaseNotes.Lines.Count == 0)
            {
                content.Children.Add(new TextBlock
                {
                    Text = Loc.T("About_Changelog_Empty"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else
            {
                var lines = new StackPanel
                {
                    Spacing = 8
                };
                foreach (var line in releaseNotes.Lines)
                {
                    lines.Children.Add(new TextBlock
                    {
                        Text = $"• {line}",
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                content.Children.Add(new ScrollViewer
                {
                    Content = lines,
                    MaxHeight = 360,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                });
            }

            var dialog = new ContentDialog
            {
                Title = Loc.T("About_Changelog_Title"),
                Content = content,
                CloseButtonText = Loc.T("Common_Close"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot
            };

            try
            {
                await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog);
                settings.HasShownInitialReleaseNotes = true;
                AppState.SettingsService.Save(settings);
                LocalReleaseNotesService.ClearPendingInstallNotice();
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"首次安装更新日志弹窗未能显示：{ex.Message}");
            }
        }
    }

    private async void OnRootLayoutGridLoaded(object sender, RoutedEventArgs e)
    {
        RootLayoutGrid.Loaded -= OnRootLayoutGridLoaded;
        StartCs2TrackerWarmup();
        if (LegacyCredentialMigration.HasPassphraseProtectedAccountFiles())
        {
            await MigratePassphraseProtectedAccountsAsync();
        }

        if (!TryStartIntroVideo())
        {
            StartStartupInitialization();
        }
    }

    private void StartCs2TrackerWarmup()
    {
        _cs2TrackerWarmupTask ??= PrewarmCs2TrackerAsync();
    }

    private async Task PrewarmCs2TrackerAsync()
    {
        try
        {
            var language = Loc.CurrentCode.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
                ? "zh-TW"
                : Loc.CurrentCode.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                    ? "en-US"
                    : "zh-CN";
            var environment = await Cs2TrackerWebSession.GetEnvironmentAsync(language);
            if (!_cs2TrackerWarmupInitialized)
            {
                await Cs2TrackerWarmupBrowser.EnsureCoreWebView2Async(environment);
                WebViewDataHost.Track(Cs2TrackerWarmupBrowser.CoreWebView2);
                _cs2TrackerWarmupInitialized = true;
            }

            var core = Cs2TrackerWarmupBrowser.CoreWebView2;
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                sender.NavigationCompleted -= OnNavigationCompleted;
                completed.TrySetResult(args.IsSuccess);
            }

            core.NavigationCompleted += OnNavigationCompleted;
            core.Navigate(Cs2TrackerWebSession.HomeUrl);
            var success = await completed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            AppLog.Info(success
                ? "CS2Tracker 启动预热完成。"
                : "CS2Tracker 启动预热导航未成功，将在打开页面时重试。");
        }
        catch (Exception ex)
        {
            AppLog.Info($"CS2Tracker 启动预热异常：{ex.Message}");
        }
        finally
        {
            _cs2TrackerWarmupTask = null;
        }
    }

    private void OnWebViewDataMoveFinished()
    {
        _cs2TrackerWarmupInitialized = false;
        _cs2TrackerWarmupTask = null;
        DispatcherQueue.TryEnqueue(StartCs2TrackerWarmup);
    }

    /// <summary>
    /// 旧版可选口令仅用于首次升级迁移。成功后会移除加密头并改写为明文，之后不再提示。
    /// </summary>
    private async Task MigratePassphraseProtectedAccountsAsync()
    {
        while (LegacyCredentialMigration.HasPassphraseProtectedAccountFiles())
        {
            var passwordBox = new PasswordBox
            {
                PasswordRevealMode = PasswordRevealMode.Peek
            };
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.T("LegacyMigration_Passphrase_Desc"),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(passwordBox);

            var dialog = new ContentDialog
            {
                Title = Loc.T("LegacyMigration_Passphrase_Title"),
                Content = content,
                PrimaryButtonText = Loc.T("LegacyMigration_Passphrase_Button"),
                CloseButtonText = Loc.T("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootLayoutGrid.XamlRoot
            };

            if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                ShowStatus(
                    Loc.T("LegacyMigration_Passphrase_Cancelled"),
                    InfoBarSeverity.Warning);
                return;
            }

            var results = LegacyCredentialMigration.MigrateAccountFiles(passwordBox.Password);
            if (results.Any(result => result.Status == LegacyCredentialMigrationStatus.WrongPassphrase))
            {
                ShowStatus(
                    Loc.T("LegacyMigration_Passphrase_Wrong"),
                    InfoBarSeverity.Error);
                continue;
            }

            var failure = results.FirstOrDefault(
                result => result.Status == LegacyCredentialMigrationStatus.Failed);
            if (failure is not null)
            {
                AppLog.Error(
                    $"旧口令账号库迁移失败：{Path.GetFileName(failure.FilePath)}：{failure.Error}");
                ShowStatus(
                    Loc.Tf("LegacyMigration_Passphrase_Failed_Format", failure.Error ?? string.Empty),
                    InfoBarSeverity.Error);
                return;
            }

            AppState.ReloadHistory();
            AppState.ReloadWhiteAccounts();
            ShowStatus(
                Loc.T("LegacyMigration_Passphrase_Done"),
                InfoBarSeverity.Success);
            return;
        }
    }

    /// <summary>启动内置入场视频；文件不存在或初始化失败时直接进入软件。</summary>
    private bool TryStartIntroVideo()
    {
        var settings = AppState.SettingsService.Load();
        if (!settings.IntroVideoEnabled)
        {
            return false;
        }

        var videoPath = AppState.SettingsService.GetCustomIntroVideoPath(settings)
            ?? Path.Combine(AppContext.BaseDirectory, "Assets", "Startup.mp4");
        if (!File.Exists(videoPath))
        {
            AppLog.Warn($"未找到启动视频：{videoPath}");
            return false;
        }

        return TryStartVideoPlayback(videoPath, completion: null, startAppAfterPlayback: true);
    }

    /// <summary>百宝箱专用：强制播放原神机密动画，返回是否完整播放结束。</summary>
    internal Task<bool> PlaySecretVideoAsync()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            var dispatched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    dispatched.TrySetResult(await PlaySecretVideoAsync());
                }
                catch (Exception ex)
                {
                    AppLog.Error("调度原神机密动画失败。", ex);
                    dispatched.TrySetResult(false);
                }
            }))
            {
                dispatched.TrySetResult(false);
            }

            return dispatched.Task;
        }

        var videoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "GenshinSecret.mp4");
        if (!File.Exists(videoPath))
        {
            AppLog.Warn($"未找到原神机密动画：{videoPath}");
            return Task.FromResult(false);
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryStartVideoPlayback(videoPath, completion, startAppAfterPlayback: false))
        {
            completion.TrySetResult(false);
        }

        return completion.Task;
    }

    private bool TryStartVideoPlayback(
        string videoPath,
        TaskCompletionSource<bool>? completion,
        bool startAppAfterPlayback)
    {
        if (_introVideoActive)
        {
            completion?.TrySetResult(false);
            return false;
        }

        try
        {
            _introPlaybackCompletion = completion;
            _introPlaybackStartsApp = startAppAfterPlayback;
            _introMediaPlayer = new MediaPlayer
            {
                IsLoopingEnabled = false,
                IsMuted = false,
                Volume = IntroVideoVolume
            };
            _introMediaPlayer.MediaEnded += OnIntroMediaEnded;
            _introMediaPlayer.MediaFailed += OnIntroMediaFailed;

            IntroMediaPlayerElement.SetMediaPlayer(_introMediaPlayer);
            _introMediaPlayer.Source = MediaSource.CreateFromUri(new Uri(videoPath, UriKind.Absolute));
            IntroVideoOverlay.Visibility = Visibility.Visible;
            _introVideoActive = true;
            _introMediaPlayer.Play();
            IntroSkipButton.Focus(FocusState.Programmatic);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("播放动画失败。", ex);
            EndIntroVideo(completed: false);
            return false;
        }
    }

    private void OnIntroPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_introVideoActive)
        {
            return;
        }

        e.Handled = true;
        EndIntroVideo(completed: false);
    }

    private void OnIntroKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_introVideoActive)
        {
            return;
        }

        e.Handled = true;
        EndIntroVideo(completed: false);
    }

    private void IntroSkipButton_Click(object sender, RoutedEventArgs e) => EndIntroVideo(completed: false);

    private void OnIntroMediaEnded(MediaPlayer sender, object args)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => EndIntroVideo(completed: true));
            return;
        }

        EndIntroVideo(completed: true);
    }

    private void OnIntroMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        AppLog.Warn($"动画播放失败：{args.ErrorMessage}");
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => EndIntroVideo(completed: false));
            return;
        }

        EndIntroVideo(completed: false);
    }

    /// <summary>关闭动画层并释放媒体资源；重复调用安全。</summary>
    private void EndIntroVideo(bool completed)
    {
        var completion = _introPlaybackCompletion;
        var startAppAfterPlayback = _introPlaybackStartsApp;
        _introPlaybackCompletion = null;
        _introPlaybackStartsApp = false;

        if (!_introVideoActive && IntroVideoOverlay.Visibility == Visibility.Collapsed && completion is null)
        {
            return;
        }

        _introVideoActive = false;
        IntroVideoOverlay.Visibility = Visibility.Collapsed;
        DisposeIntroMediaPlayer();

        if (startAppAfterPlayback)
        {
            StartStartupInitialization();
        }

        completion?.TrySetResult(completed);
    }
    private void DisposeIntroMediaPlayer()
    {
        IntroMediaPlayerElement.SetMediaPlayer(null);
        if (_introMediaPlayer is not { } player)
        {
            return;
        }

        player.MediaEnded -= OnIntroMediaEnded;
        player.MediaFailed -= OnIntroMediaFailed;
        player.Source = null;
        player.Dispose();
        _introMediaPlayer = null;
    }

    private void StartStartupInitialization()
    {
        if (_startupInitializationStarted)
        {
            return;
        }

        _startupInitializationStarted = true;
        // 启动业务全部独立运行：任何一项都不等待其它任务完成。
        _ = ObserveStartupTaskAsync(
            ResolveSteamPathAfterStartupAsync(),
            "Steam 安装路径解析");
        _ = ObserveStartupTaskAsync(
            ShowInitialReleaseNotesIfNeededAsync(),
            "本地更新日志");
        _ = ObserveStartupTaskAsync(
            RunStartupClashCheckAsync(),
            "Clash 静默检查");
    }

    private static async Task ObserveStartupTaskAsync(Task task, string operation)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{operation}后台流程异常结束：{ex.GetBaseException().Message}");
        }
    }

    private static async Task RunBackgroundStartupActionAsync(string operation, Action action)
    {
        try
        {
            await Task.Run(action);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{operation}后台流程异常结束：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 启动后独立静默检查 Clash：连接 API、读取代理组、测试所选组全部节点延迟。
    /// 成功和失败都不显示状态栏或弹窗，只在运行日志中留下诊断信息。
    /// </summary>
    private static async Task RunStartupClashCheckAsync()
    {
        var settings = AppState.SettingsService.Load();
        if (string.IsNullOrWhiteSpace(settings.ClashApiUrl))
        {
            AppLog.Info("Clash 启动静默检查：尚未配置 API，跳过。");
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            var result = await ClashProxyWorkflowService.ConnectAndTestAllAsync(
                settings.ClashApiUrl,
                settings.ClashApiSecret ?? string.Empty,
                settings.ClashProxyGroup,
                timeout.Token);
            var succeeded = result.Delays.Count(item => item.Value.HasValue);
            var failed = result.Delays.Count - succeeded;
            AppLog.Info(
                $"Clash 启动静默检查完成：代理组「{result.GroupName}」，" +
                $"节点 {result.Delays.Count} 个，成功 {succeeded}，失败 {failed}。");
        }
        catch (OperationCanceledException)
        {
            AppLog.Warn("Clash 启动静默检查超时，本次不再重试。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Clash 启动静默检查失败：{ex.Message}");
        }
    }

    /// <summary>启动后台解析 Steam 安装路径（失败只记日志，不打扰用户）。</summary>
    private async Task ResolveSteamPathAfterStartupAsync()
    {
        try
        {
            await SteamPathCoordinator.EnsureResolvedAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("启动时解析 Steam 安装路径失败。", ex);
        }
    }

    public void ShowStatus(string message, InfoBarSeverity severity)
    {
        // 状态可能来自后台线程（如登录后的 CS2 云推送进度），统一封送到 UI 线程。
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ShowStatus(message, severity));
            return;
        }

        UpdateStatusPanelBrush();
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;

        // 不分等级：任何提示都在 3 秒后自动收起（含警告/错误，避免常驻占位）。
        // 例外：批量查询/清空无效账号这类长流程整段挂在忙碌状态上，单步（CM 连接、逐页抓取）常超过 3 秒，
        // 期间让提示常驻，否则每查一个账号都会「消失一块」再重新弹出来；
        // 流程结束由 OnBusyChanged(false) 再按原规则收起。
        _statusDismissTimer.Stop();
        if (!AppState.IsBusy)
        {
            _statusDismissTimer.Start();
        }
    }

    /// <summary>立即收起全局状态条，用于上游明确无账号时的静默返回。</summary>
    public void HideStatus()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(HideStatus);
            return;
        }

        _statusDismissTimer.Stop();
        StatusInfoBar.IsOpen = false;
    }

    private static SystemBackdrop? CreateDefaultSystemBackdrop() =>
        MicaController.IsSupported()
            ? new MicaBackdrop()
            : DesktopAcrylicController.IsSupported()
                ? new DesktopAcrylicBackdrop()
                : null;

    /// <summary>
    /// 提示条底色：取对话框底色与当前 UI 主题色做不透明混合（不吃透背后的内容），
    /// 每次显示提示前重算，因此在设置里改主题色后立刻生效。混合比例固定 22% 主题色。
    /// </summary>
    private void UpdateStatusPanelBrush()
    {
        var baseColor = Application.Current.Resources.TryGetValue("CustomUiDialogBrush", out var value) && value is SolidColorBrush dialog
            ? dialog.Color
            : Microsoft.UI.Colors.Black;
        var accent = AppState.UiColorService.BaseColor;
        const double tint = 0.22;

        _statusPanelBrush.Color = Windows.UI.Color.FromArgb(
            255,
            (byte)Math.Round(baseColor.R * (1 - tint) + accent.R * tint),
            (byte)Math.Round(baseColor.G * (1 - tint) + accent.G * tint),
            (byte)Math.Round(baseColor.B * (1 - tint) + accent.B * tint));

        if (!_statusPanelBrushAttached)
        {
            _statusPanelBrushAttached = true;
            StatusPanel.Background = _statusPanelBrush;
        }
    }
    /// <summary>有新版本时在「关于」导航项上亮红点，代替曾经常驻底部的更新横幅。</summary>
    private void RefreshUpdateBadge()
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(RefreshUpdateBadge);
            return;
        }

        AboutNavItem.InfoBadge = AppState.LatestUpdate?.IsUpdateAvailable == true
            ? new InfoBadge()
            : null;
    }

    /// <summary>历史页“载入到登录页”：切到登录页并在导航完成后填充账号。</summary>
    public void LoadAccountIntoLogin(SteamAccountHistoryItem account)
    {
        _pendingLoginAccount = account;
        NavigateTo("login");
        RootNavigationView.SelectedItem = LoginNavItem;
    }

    /// <summary>从选项配置页打开 Clash 代理管理页面。</summary>
    public void OpenClashManagement()
    {
        NavigateTo("clash");
        RootNavigationView.SelectedItem = ClashNavItem;
    }

    private void EnsureLoginPageInitialized()
    {
        if (AppState.LoginPage is not null)
        {
            return;
        }

        ContentFrame.Navigate(
            typeof(LoginPage),
            null,
            new SuppressNavigationTransitionInfo());
        ContentFrame.BackStack.Clear();
    }

    private void RootNavigationView_SelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        var pageName = args.SelectedItemContainer?.Tag as string
            ?? (args.SelectedItem as NavigationViewItem)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(pageName))
        {
            NavigateTo(pageName);
        }
    }

    private string? _currentPageName;
    private SteamAccountHistoryItem? _pendingLoginAccount;

    private void NavigateTo(string pageName)
    {
        var pageType = pageName switch
        {
            "legacyAccounts" => typeof(LegacyAccountsPage),
            "legacyAccountQuery" => typeof(LegacyAccountsPage),
            "history" => typeof(HistoryPage),
            CachedAccountsPageTag => typeof(CachedAccountsPage), // [备用页面] 路由保留，入口默认隐藏。
            "loadout" => typeof(LoadoutPage),
            "personalization" => typeof(PersonalizationPage),
            "cs2Tracker" => typeof(Cs2TrackerPage),
            "clash" => typeof(ClashPage),
            "treasureBox" => typeof(TreasureBoxPage),
            "settings" => typeof(SettingsPage),
            "about" => typeof(AboutPage),
            _ => typeof(LoginPage)
        };

        var loginAccount = pageName == "login" ? _pendingLoginAccount : null;
        object? parameter = pageName switch
        {
            "login" => loginAccount,
            "legacyAccountQuery" => "accountQuery",
            _ => null
        };
        var isSamePage =
            ContentFrame.CurrentSourcePageType == pageType &&
            string.Equals(_currentPageName, pageName, StringComparison.Ordinal);
        if (!isSamePage)
        {
            ContentFrame.Navigate(pageType, parameter, new EntranceNavigationTransitionInfo());
            ContentFrame.BackStack.Clear();
            _currentPageName = pageName;
            if (pageName == "login")
            {
                _pendingLoginAccount = null;
            }
        }
        else if (loginAccount is not null && ContentFrame.Content is LoginPage loginPage)
        {
            _pendingLoginAccount = null;
            loginPage.LoadHistoryAccount(loginAccount);
        }
    }

    private void OnBusyChanged(bool isBusy)
    {
        BusyRing.IsActive = isBusy;
        BusyRing.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;

        // 长流程收尾：最后一条提示（如「批量查询完成」）按原规则再留 3 秒再收起。
        if (!isBusy && StatusInfoBar.IsOpen)
        {
            _statusDismissTimer.Stop();
            _statusDismissTimer.Start();
        }
    }

    /// <summary>把主题套用到内容根（无打包下 Application.RequestedTheme 不可后置，故走根元素 RequestedTheme）。</summary>
    public void ApplyTheme(ElementTheme theme)
    {
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme;
        }

        UpdateTitleBarButtonColors();
    }

    /// <summary>系统标题栏按钮不随内容根主题自动换色，这里按实际明暗主题同步三枚按钮的前景色。</summary>
    private void UpdateTitleBarButtonColors()
    {
        if (_shutdownConfirmed || RootLayoutGrid is null)
        {
            return;
        }

        var root = RootLayoutGrid;
        var titleBar = AppWindow?.TitleBar;
        if (titleBar is null)
        {
            return;
        }

        var foreground = root.ActualTheme == ElementTheme.Dark
            ? Microsoft.UI.Colors.White
            : Microsoft.UI.Colors.Black;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = foreground;
        titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonHoverBackgroundColor = root.ActualTheme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x14, 0x00, 0x00, 0x00);
        titleBar.ButtonPressedBackgroundColor = root.ActualTheme == ElementTheme.Dark
            ? Windows.UI.Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x24, 0x00, 0x00, 0x00);
    }

    /// <summary>让背景图的布局尺寸始终跟随窗口客户区，GIF 和大图也能实时缩放。</summary>
    private void RootLayoutGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
        {
            return;
        }

        CustomBackgroundImage.Width = e.NewSize.Width;
        CustomBackgroundImage.Height = e.NewSize.Height;
    }

    /// <summary>按当前设置加载自定义背景图片。</summary>
    internal void ApplyCustomBackground(AppSettings settings)
    {
        if (!UiColorService.UsesCustomUiColor(settings.Theme))
        {
            CancelAutomaticBackgroundRefresh();
            RefreshBackgroundButton.Visibility = Visibility.Collapsed;
            ApplyCustomBackground(
                path: null,
                enabled: false,
                settings.CustomBackgroundOpacity);
            return;
        }

        RefreshBackgroundButton.Visibility = settings.AutoBackgroundEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (settings.AutoBackgroundEnabled)
        {
            var apiPaths = AlcyBackgroundService
                .NormalizeApiPaths(settings.AutoBackgroundImageApiPaths)
                .ToList();
            if (apiPaths.Count == 0 &&
                AlcyBackgroundService.TryNormalizeApiPath(
                    settings.AutoBackgroundImageApiPath,
                    out var legacyApiPath))
            {
                apiPaths.Add(legacyApiPath);
            }
            ApplyAutomaticBackground(
                apiPaths,
                settings.CustomBackgroundOpacity);
            return;
        }

        CancelAutomaticBackgroundRefresh();
        ApplyCustomBackground(
            AppState.SettingsService.GetCustomBackgroundImagePath(settings),
            settings.CustomBackgroundEnabled,
            settings.CustomBackgroundOpacity);
    }

    private async void RefreshBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.SettingsService.Load();
        if (!UiColorService.UsesCustomUiColor(settings.Theme) ||
            !settings.AutoBackgroundEnabled)
        {
            RefreshBackgroundButton.Visibility = Visibility.Collapsed;
            return;
        }

        var apiPaths = AlcyBackgroundService
            .NormalizeApiPaths(settings.AutoBackgroundImageApiPaths)
            .ToList();
        if (apiPaths.Count == 0 &&
            AlcyBackgroundService.TryNormalizeApiPath(
                settings.AutoBackgroundImageApiPath,
                out var legacyApiPath))
        {
            apiPaths.Add(legacyApiPath);
        }

        if (apiPaths.Count == 0)
        {
            return;
        }

        RefreshBackgroundButton.IsEnabled = false;

        var cacheFolder = AppState.SettingsService.AutoBackgroundCacheFolderPath;
        CancelAutomaticBackgroundRefresh();
        var cancellation = new CancellationTokenSource();
        _autoBackgroundRefreshCts = cancellation;
        try
        {
            var cached = AlcyBackgroundService.GetCachedBackgroundFiles(cacheFolder);
            string? consumedFile = null;
            if (cached.Count > 0)
            {
                consumedFile = PickAutomaticBackgroundFile(cached);
                ApplyAutomaticBackgroundFile(
                    consumedFile,
                    settings.CustomBackgroundOpacity);
            }

            await ReplenishAutomaticBackgroundAsync(
                apiPaths,
                settings.CustomBackgroundOpacity,
                cacheFolder,
                consumedFile,
                cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"手动刷新自动背景图失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_autoBackgroundRefreshCts, cancellation))
            {
                _autoBackgroundRefreshCts = null;
                cancellation.Dispose();
            }

            RefreshBackgroundButton.IsEnabled = true;
        }
    }

    private void ApplyAutomaticBackground(
        IReadOnlyList<string> apiPaths,
        double opacity)
    {
        CancelAutomaticBackgroundRefresh();
        StopBackgroundVideo();
        if (apiPaths.Count == 0)
        {
            HideBackgroundImage();
            return;
        }

        var cacheFolder = AppState.SettingsService.AutoBackgroundCacheFolderPath;
        var cached = AlcyBackgroundService.GetCachedBackgroundFiles(cacheFolder);
        string? consumedFile = null;
        if (cached.Count > 0)
        {
            consumedFile = PickAutomaticBackgroundFile(cached);
            ApplyAutomaticBackgroundFile(
                consumedFile,
                opacity);
        }

        var cancellation = new CancellationTokenSource();
        _autoBackgroundRefreshCts = cancellation;
        _ = ReplenishAutomaticBackgroundAsync(
            apiPaths,
            opacity,
            cacheFolder,
            consumedFile,
            cancellation.Token);
    }

    private async Task ReplenishAutomaticBackgroundAsync(
        IReadOnlyList<string> apiPaths,
        double opacity,
        string cacheFolder,
        string? consumedFile,
        CancellationToken cancellationToken)
    {
        var cancellation = _autoBackgroundRefreshCts;
        if (cancellation is null || cancellation.IsCancellationRequested)
        {
            return;
        }

        try
        {
            var files = await AlcyBackgroundService.EnsureBackgroundCacheAsync(
                apiPaths,
                cacheFolder,
                cancellationToken);
            if (cancellation.IsCancellationRequested ||
                !ReferenceEquals(_autoBackgroundRefreshCts, cancellation))
            {
                return;
            }

            if (consumedFile is null)
            {
                if (files.Count == 0)
                {
                    return;
                }

                consumedFile = PickAutomaticBackgroundFile(files);
                ApplyAutomaticBackgroundFile(consumedFile, opacity);
            }

            await AlcyBackgroundService.ReplenishOneBackgroundAsync(
                apiPaths,
                cacheFolder,
                consumedFile,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn($"更新自动背景图缓存失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_autoBackgroundRefreshCts, cancellation))
            {
                _autoBackgroundRefreshCts = null;
            }

            cancellation.Dispose();
        }
    }

    private string PickAutomaticBackgroundFile(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
        {
            throw new InvalidOperationException("自动背景图缓存为空。");
        }

        var candidates = files.Count > 1 &&
            !string.IsNullOrWhiteSpace(_currentAutomaticBackgroundFile)
            ? files
                .Where(path => !string.Equals(
                    path,
                    _currentAutomaticBackgroundFile,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : files.ToArray();
        if (candidates.Length == 0)
        {
            candidates = files.ToArray();
        }

        return candidates[Random.Shared.Next(candidates.Length)];
    }

    private void ApplyAutomaticBackgroundFile(string path, double opacity)
    {
        try
        {
            _currentAutomaticBackgroundFile = Path.GetFullPath(path);
            LoadBackgroundImage(
                _currentAutomaticBackgroundFile,
                opacity,
                decodePixelWidth: 1920);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载自动背景图缓存失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 图片可能来自刚执行完安装器的进程，文件/解码器会短暂繁忙；失败时做三次短重试，
    /// 避免首次启动必须手动重启才能恢复背景。
    /// </summary>
    private void LoadBackgroundImage(
        string path,
        double opacity,
        int? decodePixelWidth = null)
    {
        var fullPath = Path.GetFullPath(path);
        var generation = ++_backgroundImageLoadGeneration;
        TryLoadBackgroundImage(
            fullPath,
            opacity,
            decodePixelWidth,
            generation,
            attempt: 0);
    }

    private void TryLoadBackgroundImage(
        string fullPath,
        double opacity,
        int? decodePixelWidth,
        int generation,
        int attempt)
    {
        if (generation != _backgroundImageLoadGeneration || !File.Exists(fullPath))
        {
            return;
        }

        try
        {
            var image = new BitmapImage
            {
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
            if (decodePixelWidth is { } width)
            {
                image.DecodePixelWidth = width;
            }

            image.ImageOpened += (_, _) =>
            {
                if (generation != _backgroundImageLoadGeneration)
                {
                    return;
                }

                CustomBackgroundImage.Opacity = Math.Clamp(opacity, 0.1, 0.9);
                CustomBackgroundImage.Visibility = Visibility.Visible;
            };
            image.ImageFailed += (_, _) =>
            {
                if (generation != _backgroundImageLoadGeneration || attempt >= 3)
                {
                    return;
                }

                AppLog.Warn($"背景图加载失败，准备第 {attempt + 1} 次重试：{fullPath}");
                _ = RetryBackgroundImageAsync(
                    fullPath,
                    opacity,
                    decodePixelWidth,
                    generation,
                    attempt + 1);
            };
            image.UriSource = new Uri(fullPath, UriKind.Absolute);
            CustomBackgroundImage.Source = image;
            CustomBackgroundImage.Opacity = Math.Clamp(opacity, 0.1, 0.9);
            CustomBackgroundImage.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"设置背景图源失败：{ex.Message}");
        }
    }

    private async Task RetryBackgroundImageAsync(
        string fullPath,
        double opacity,
        int? decodePixelWidth,
        int generation,
        int attempt)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt));
        if (generation != _backgroundImageLoadGeneration)
        {
            return;
        }

        TryLoadBackgroundImage(
            fullPath,
            opacity,
            decodePixelWidth,
            generation,
            attempt);
    }

    private void CancelAutomaticBackgroundRefresh()
    {
        var cancellation = _autoBackgroundRefreshCts;
        _autoBackgroundRefreshCts = null;
        cancellation?.Cancel();
    }

    internal void SetCustomBackgroundOpacity(double opacity)
    {
        var clamped = Math.Clamp(opacity, 0.1, 0.9);
        if (CustomBackgroundImage.Visibility == Visibility.Visible)
        {
            CustomBackgroundImage.Opacity = clamped;
        }

        if (CustomBackgroundMedia.Visibility == Visibility.Visible)
        {
            CustomBackgroundMedia.Opacity = clamped;
        }
    }

    /// <summary>自定义背景视频的播放器（静音循环）。</summary>
    private readonly MediaPlayer? _backgroundPlayer;

    /// <summary>视频类背景扩展名（与设置页文件选择器、SettingsService 白名单保持一致）。</summary>
    private static readonly string[] CustomBackgroundVideoExtensions =
        [".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv"];

    /// <summary>应用或隐藏自定义背景：图片走 Image（保留 GIF 动画），视频走 MediaPlayerElement（静音循环）。</summary>
    internal void ApplyCustomBackground(string? path, bool enabled, double opacity)
    {
        // 两层先都收起来：图片与视频互斥，切换后不能叠在一起。
        HideBackgroundImage();
        StopBackgroundVideo();

        if (!enabled || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        var clamped = Math.Clamp(opacity, 0.1, 0.9);
        if (CustomBackgroundVideoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            PlayBackgroundVideo(path, clamped);
            return;
        }

        try
        {
            LoadBackgroundImage(path, clamped);
        }
        catch (Exception ex)
        {
            HideBackgroundImage();
            AppLog.Warn($"加载自定义背景失败：{ex.Message}");
        }
    }

    private void PlayBackgroundVideo(string path, double opacity)
    {
        try
        {
            var player = _backgroundPlayer
                ?? throw new InvalidOperationException("背景视频的播放器未初始化。");

            player.Source = MediaSource.CreateFromUri(new Uri(Path.GetFullPath(path), UriKind.Absolute));

            CustomBackgroundMedia.Opacity = opacity;
            CustomBackgroundMedia.Visibility = Visibility.Visible;
            player.Play();
        }
        catch (Exception ex)
        {
            StopBackgroundVideo();
            AppLog.Warn($"加载自定义背景视频失败：{ex.Message}");
        }
    }

    private void StopBackgroundVideo()
    {
        try
        {
            if (_backgroundPlayer is { } player)
            {
                player.Pause();
                player.Source = null;   // 释放文件句柄，否则换背景/删文件会被占用
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"停止背景视频失败：{ex.Message}");
        }

        CustomBackgroundMedia.Opacity = 0;
        CustomBackgroundMedia.Visibility = Visibility.Collapsed;
    }

    private void HideBackgroundImage()
    {
        _backgroundImageLoadGeneration++;
        _currentAutomaticBackgroundFile = null;
        CustomBackgroundImage.Source = null;
        CustomBackgroundImage.Opacity = 0;
        CustomBackgroundImage.Visibility = Visibility.Collapsed;
    }

    private static ElementTheme ParseTheme(string theme, string? customColor) =>
        UiColorService.ResolveElementTheme(theme, customColor);
    /// <summary>本地化导航项文字；语言切换时由 Loc.LanguageChanged 再次调用。</summary>
    private void RefreshNavText()
    {
        LoginNavItem.Content = Loc.T("Nav_Login");
        HistoryNavItem.Content = Loc.T("Nav_History");
        LegacyAccountsNavItem.Content = Loc.T("Nav_LegacyAccounts");
        LegacyAccountQueryNavItem.Content = Loc.T("Legacy_Tab_AccountQuery");
        CachedAccountsNavItem.Content = Loc.T("Nav_CachedAccounts");
        LoadoutNavItem.Content = Loc.T("Nav_Loadout");
        PersonalizationNavItem.Content = Loc.T("Nav_Personalization");
        Cs2TrackerNavItem.Content = Loc.T("Nav_Cs2Tracker");
        ClashNavItem.Content = Loc.T("Nav_Clash");
        TreasureBoxNavItem.Content = Loc.T("Nav_TreasureBox");
        SettingsNavItem.Content = Loc.T("Nav_Settings");
        AboutNavItem.Content = Loc.T("Nav_About");
        RefreshBackgroundButton.Content = Loc.T("MainWindow_RefreshBackground");
        ToolTipService.SetToolTip(
            RefreshBackgroundButton,
            Loc.T("MainWindow_RefreshBackground"));
    }

    private void SetWindowIcon()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
        }
    }

    private unsafe void ConfigureWindowSize()
    {
        s_hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var settings = AppState.SettingsService.Load();

        ApplyWindowSizeCore(
            settings.WindowWidth ?? DefaultWindowWidth,
            settings.WindowHeight ?? DefaultWindowHeight);
        if (settings.RememberWindowPosition && settings.WindowX is int savedX && settings.WindowY is int savedY)
        {
            TryMoveToPosition(savedX, savedY);
        }

        // 用 WM_GETMINMAXINFO 子类化实时按当前 DPI 计算最小尺寸，
        // 跨多显示器 / DPI 变化时 OverlappedPresenter.PreferredMinimum*（启动时固定的物理像素）会失效。
        SetWindowSubclass(s_hwnd, &SubclassProc, WindowSubclassId, 0);
        try
        {
            _trayIconService = new TrayIconService(
                s_hwnd,
                Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
                () => DispatcherQueue.TryEnqueue(ShowMainWindowFromTray),
                () => DispatcherQueue.TryEnqueue(RequestApplicationExit));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"初始化任务栏托盘图标失败：{ex.Message}");
        }

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnClosed;
    }

    /// <summary>按逻辑像素（DIP）应用主窗口宽高，并限制在当前显示器可用区域内。</summary>
    public (int Width, int Height) ApplyWindowSize(int width, int height)
    {
        if (s_hwnd == 0)
        {
            return (width, height);
        }

        return ApplyWindowSizeCore(width, height);
    }

    private (int Width, int Height) ApplyWindowSizeCore(int width, int height)
    {
        var logicalWidth = Math.Clamp(width, MinimumWindowWidth, MaximumWindowWidth);
        var logicalHeight = Math.Clamp(height, MinimumWindowHeight, MaximumWindowHeight);
        var scale = GetDpiForWindow(s_hwnd) / 96.0;

        var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        var minPhysicalWidth = Math.Min((int)Math.Ceiling(MinimumWindowWidth * scale), workArea.Width);
        var minPhysicalHeight = Math.Min((int)Math.Ceiling(MinimumWindowHeight * scale), workArea.Height);
        var targetPhysicalWidth = (int)Math.Ceiling(logicalWidth * scale);
        var targetPhysicalHeight = (int)Math.Ceiling(logicalHeight * scale);
        var physicalWidth = Math.Clamp(targetPhysicalWidth, minPhysicalWidth, workArea.Width);
        var physicalHeight = Math.Clamp(targetPhysicalHeight, minPhysicalHeight, workArea.Height);

        var x = workArea.X + Math.Max(0, (workArea.Width - physicalWidth) / 2);
        var y = workArea.Y + Math.Max(0, (workArea.Height - physicalHeight) / 2);
        AppWindow.MoveAndResize(new RectInt32(x, y, physicalWidth, physicalHeight));

        var actualWidth = Math.Max(MinimumWindowWidth, (int)Math.Round(physicalWidth / scale));
        var actualHeight = Math.Max(MinimumWindowHeight, (int)Math.Round(physicalHeight / scale));
        return (actualWidth, actualHeight);
    }

    /// <summary>导航栏里的一个页面条目（供设置页「选择显示的页面」列出，顺序与导航栏一致）。</summary>
    public sealed record NavPageEntry(string Tag, string Title, bool AlwaysVisible);

    /// <summary>不允许隐藏的页面标签：设置页一旦被藏掉就再也改不回来。</summary>
    private const string LockedNavTag = "settings";

    /// <summary>按导航栏顺序列出所有页面（菜单项 + 底部项），标题用导航项当前的语言文案。</summary>
    public IReadOnlyList<NavPageEntry> GetNavPageEntries()
    {
        var entries = new List<NavPageEntry>();
        foreach (var item in EnumerateNavItems())
        {
            if (item.Tag is not string tag)
            {
                continue;
            }

            if (IsReservedHiddenNavTag(tag))
            {
                continue;
            }

            entries.Add(new NavPageEntry(tag, item.Content as string ?? tag, IsNavTagLocked(tag)));
        }

        return entries;
    }

    private static bool IsNavTagLocked(string tag) =>
        string.Equals(tag, LockedNavTag, StringComparison.Ordinal);

    /// <summary>[备用页面] 永久隐藏的导航项不参与设置页列表和可见性恢复。</summary>
    private static bool IsReservedHiddenNavTag(string tag) =>
        !CachedAccountsPageEnabled &&
        string.Equals(tag, CachedAccountsPageTag, StringComparison.Ordinal);

    private IEnumerable<NavigationViewItem> EnumerateNavItems()
    {
        foreach (var entry in RootNavigationView.MenuItems)
        {
            if (entry is NavigationViewItem item)
            {
                yield return item;
            }
        }

        foreach (var entry in RootNavigationView.FooterMenuItems)
        {
            if (entry is NavigationViewItem item)
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// 按设置显示 / 隐藏导航项（启动时与设置页改动后调用）。
    /// 当前所在页被隐藏时就切到第一个可见页，免得停在一个导航栏里已经点不到的页面上。
    /// </summary>
    public void ApplyNavPageVisibility()
    {
        if (RootNavigationView is null)
        {
            return;
        }

        var hiddenTags = new HashSet<string>(AppState.SettingsService.Load().HiddenNavPages ?? [], StringComparer.Ordinal);
        foreach (var item in EnumerateNavItems())
        {
            if (item.Tag is not string tag)
            {
                continue;
            }

            var show = !IsReservedHiddenNavTag(tag) &&
                (!hiddenTags.Contains(tag) || IsNavTagLocked(tag));
            item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_currentPageName is { } current &&
            (IsReservedHiddenNavTag(current) ||
             (!IsNavTagLocked(current) && hiddenTags.Contains(current))))
        {
            SelectFirstVisibleNavItem();
        }
    }

    /// <summary>选中第一个可见的导航项（启动默认页，以及当前页被隐藏后的落点）。</summary>
    private void SelectFirstVisibleNavItem()
    {
        foreach (var item in EnumerateNavItems())
        {
            if (item.Visibility == Visibility.Visible)
            {
                RootNavigationView.SelectedItem = item;
                return;
            }
        }
    }

    public (int X, int Y) GetCurrentWindowPosition()
    {
        var position = AppWindow.Position;
        return (position.X, position.Y);
    }

    private void TryMoveToPosition(int x, int y)
    {
        var displayArea = DisplayArea.GetFromPoint(
            new PointInt32(x, y),
            DisplayAreaFallback.None);
        if (displayArea is null)
        {
            return;
        }

        var workArea = displayArea.WorkArea;
        var size = AppWindow.Size;
        var maxX = workArea.X + Math.Max(0, workArea.Width - size.Width);
        var maxY = workArea.Y + Math.Max(0, workArea.Height - size.Height);
        var clampedX = Math.Clamp(x, workArea.X, maxX);
        var clampedY = Math.Clamp(y, workArea.Y, maxY);
        AppWindow.Move(new PointInt32(clampedX, clampedY));
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownConfirmed)
        {
            return;
        }

        var behavior = CloseButtonBehaviors.Normalize(
            AppState.SettingsService.Load().CloseButtonBehavior);
        if (string.Equals(behavior, CloseButtonBehaviors.Exit, StringComparison.Ordinal))
        {
            args.Cancel = true;
            DispatcherQueue.TryEnqueue(RequestApplicationExit);
            return;
        }

        args.Cancel = true;
        if (string.Equals(behavior, CloseButtonBehaviors.HideToTray, StringComparison.Ordinal))
        {
            HideMainWindowToTray();
            return;
        }

        if (!_closePromptOpen)
        {
            _ = PromptForCloseActionAsync();
        }
    }

    private async Task PromptForCloseActionAsync()
    {
        _closePromptOpen = true;
        try
        {
            var doNotAskAgain = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = Loc.T("CloseDialog_DontAsk"),
                    Foreground = FormatHelper.GetPrimaryTextBrush(),
                    TextWrapping = TextWrapping.Wrap
                },
                Style = (Style)Application.Current.Resources["WhiteDialogCheckBoxStyle"]
            };
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = Loc.T("CloseDialog_Content"),
                TextWrapping = TextWrapping.Wrap
            });
            content.Children.Add(doNotAskAgain);

            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = Loc.T("CloseDialog_Title"),
                Content = content,
                PrimaryButtonText = Loc.T("Settings_CloseBehavior_Hide"),
                SecondaryButtonText = Loc.T("Settings_CloseBehavior_Exit"),
                CloseButtonText = Loc.T("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };

            var result = await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog);
            if (result is not (ContentDialogResult.Primary or ContentDialogResult.Secondary))
            {
                return;
            }

            var behavior = result == ContentDialogResult.Primary
                ? CloseButtonBehaviors.HideToTray
                : CloseButtonBehaviors.Exit;
            if (doNotAskAgain.IsChecked == true)
            {
                var settings = AppState.SettingsService.Load();
                settings.CloseButtonBehavior = behavior;
                AppState.SettingsService.Save(settings);
            }

            if (result == ContentDialogResult.Primary)
            {
                HideMainWindowToTray();
            }
            else
            {
                RequestApplicationExit();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("显示关闭方式选择框失败。", ex);
            AppState.ShowStatus(Loc.T("CloseDialog_Error"), InfoBarSeverity.Error);
        }
        finally
        {
            _closePromptOpen = false;
        }
    }

    private void HideMainWindowToTray()
    {
        if (_trayIconService is null)
        {
            AppState.ShowStatus(Loc.T("Tray_InitFailed"), InfoBarSeverity.Error);
            return;
        }

        _trayIconService.EnsureVisible();
        if (!_trayIconService.IsVisible)
        {
            AppState.ShowStatus(Loc.T("Tray_InitFailed"), InfoBarSeverity.Error);
            return;
        }

        AppWindow.Hide();
        AppLog.Info("主窗口已隐藏到任务栏托盘。");
    }

    private void ShowMainWindowFromTray()
    {
        if (_shutdownConfirmed)
        {
            return;
        }

        if (AppWindow.Presenter is OverlappedPresenter
            {
                State: OverlappedPresenterState.Minimized
            })
        {
            ShowWindowActivationCover();
        }

        AppWindow.Show(true);
        if (AppWindow.Presenter is OverlappedPresenter
            {
                State: OverlappedPresenterState.Minimized
            } presenter)
        {
            presenter.Restore();
        }

        Activate();
        ScheduleWindowActivationCoverDismiss();
        UpdateTitleBarButtonColors();
        if (ContentFrame.Content is SettingsPage settingsPage)
        {
            settingsPage.RefreshCloseBehaviorFromSettings();
        }
    }

    private static void MarkPendingExternalActivation()
    {
        if (Interlocked.Exchange(ref s_pendingExternalActivation, 0) == 1 &&
            Instance is { _externalActivationReady: true } window)
        {
            window.DispatcherQueue.TryEnqueue(window.ShowMainWindowFromTray);
        }
    }

    private void MarkExternalActivationReady()
    {
        _externalActivationReady = true;
        MarkPendingExternalActivation();
    }

    /// <summary>第二个进程启动时调用：唤起已有实例，而不是创建重复窗口。</summary>
    internal static void RequestExternalActivation()
    {
        if (Instance is { _externalActivationReady: true, _shutdownConfirmed: false } window)
        {
            window.DispatcherQueue.TryEnqueue(window.ShowMainWindowFromTray);
            return;
        }

        Interlocked.Exchange(ref s_pendingExternalActivation, 1);
    }

    internal void RequestApplicationExit()
    {
        if (_shutdownConfirmed)
        {
            return;
        }

        _shutdownConfirmed = true;
        SaveWindowPositionBeforeExit();
        _trayIconService?.Dispose();
        _trayIconService = null;
        Application.Current.Exit();
    }

    /// <summary>
    /// 自动更新专用退出：先撤掉窗口和托盘图标，再结束 WinUI；若框架退出被挂住，2 秒后强制终止进程。
    /// 安装器由独立等待进程在主程序退出后才启动。
    /// </summary>
    internal void ExitForUpdate()
    {
        _shutdownConfirmed = true;
        SaveWindowPositionBeforeExit();
        try
        {
            AppWindow.Hide();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"更新前隐藏主窗口失败：{ex.Message}");
        }

        _trayIconService?.Dispose();
        _trayIconService = null;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            Environment.Exit(0);
        });
        Application.Current.Exit();
    }

    private void SaveWindowPositionBeforeExit()
    {
        try
        {
            var settings = AppState.SettingsService.Load();
            if (!settings.RememberWindowPosition)
            {
                return;
            }

            var position = AppWindow.Position;
            settings.WindowX = position.X;
            settings.WindowY = position.Y;
            AppState.SettingsService.Save(settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存窗口位置失败：{ex.Message}");
        }
    }

    private unsafe void OnClosed(object sender, WindowEventArgs args)
    {
        _trayIconService?.Dispose();
        _trayIconService = null;
        SaveWindowPositionBeforeExit();

        _introVideoActive = false;
        _introPlaybackCompletion?.TrySetResult(false);
        _introPlaybackCompletion = null;
        _introPlaybackStartsApp = false;
        DisposeIntroMediaPlayer();
        RemoveWindowSubclass(s_hwnd, &SubclassProc, WindowSubclassId);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint SubclassProc(
        nint hWnd,
        uint message,
        nint wParam,
        nint lParam,
        nuint subclassId,
        nuint referenceData)
    {
        if (message == WmGetMinMaxInfo)
        {
            var scale = GetDpiForWindow(hWnd) / 96.0;
            var info = (MinMaxInfo*)lParam;
            info->MinTrackSize.X = (int)Math.Ceiling(MinimumWindowWidth * scale);
            info->MinTrackSize.Y = (int)Math.Ceiling(MinimumWindowHeight * scale);
            return 0;
        }

        if (message == WmSize)
        {
            var sizeType = (int)(wParam.ToInt64() & 0xFFFF);
            if (sizeType == SizeMinimized)
            {
                Instance?.ShowWindowActivationCover();
            }
            else
            {
                Instance?.ScheduleWindowActivationCoverDismiss();
            }
        }

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void ShowWindowActivationCover()
    {
        _windowRestoreCoverTimer.Stop();
        WindowActivationCover.Visibility = Visibility.Visible;
    }

    private void ScheduleWindowActivationCoverDismiss()
    {
        if (WindowActivationCover.Visibility != Visibility.Visible)
        {
            return;
        }

        _windowRestoreCoverTimer.Stop();
        _windowRestoreCoverTimer.Start();
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetWindowSubclass(
        nint hWnd,
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> callback,
        nuint subclassId,
        nuint referenceData);

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool RemoveWindowSubclass(
        nint hWnd,
        delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> callback,
        nuint subclassId);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hWnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }
}
