using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Navigation;
using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Services;

namespace SteamEyaWinUI.Pages;

public sealed partial class AboutPage : Page, INotifyPropertyChanged
{
    private const double PageVerticalPadding = 40;
    private const double UpdatesHeaderHeight = 88;
    private const double UpdatesHeaderSpacing = 16;
    private const double UpdatesMinimumContentHeight = 420;

    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private bool _isDownloadingUpdate;
    private long _downloadBytesReceived;
    private long? _downloadTotalBytes;
    private CancellationTokenSource? _downloadCts;
    private bool _updatesOnlyView;

    // 更新日志卡片：优先读取随安装包分发的本地 TXT；缺失时才回退 GitHub Releases。
    private GitHubUpdateService.ReleaseChangelogInfo? _changelog;
    private bool _changelogLoading;
    private string? _changelogError;
    private bool _changelogFailedByNetwork;

    private IReadOnlyList<GitHubUpdateService.ReleaseChangelogInfo>? _releaseHistory;
    private bool _releaseHistoryLoading;
    private string? _releaseHistoryError;
    private bool _releaseHistoryFailedByNetwork;

    public AboutPage()
    {
        InitializeComponent();
        AppState.UpdateStateChanged += Render;
        Loc.LanguageChanged += OnLanguageChanged;
        Render();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>XAML 绑定入口：{x:Bind Strings.Get('Key'), Mode=OneWay}。</summary>
    internal LocalizedStrings Strings => Loc.Strings;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ApplyViewMode(string.Equals(e.Parameter as string, "updates", StringComparison.Ordinal));

        // 进页面时若还没查过更新，补一次（启动时的那次可能已被跳过）。
        if (AppState.LatestUpdate is null && !AppState.IsCheckingForUpdates)
        {
            _ = AppState.CheckForUpdatesAsync(isAutomatic: true);
        }

        // 更新日志同样按需实时拉取（已读到过就不重复请求）。
        _ = LoadChangelogAsync();
        _ = LoadReleaseHistoryAsync();
    }

    private void ApplyViewMode(bool updatesOnly)
    {
        _updatesOnlyView = updatesOnly;
        AboutIdentityHeader.Visibility = updatesOnly ? Visibility.Visible : Visibility.Collapsed;
        VersionUpdateModulesGrid.Visibility = updatesOnly ? Visibility.Visible : Visibility.Collapsed;
        AboutModulesSection.Visibility = updatesOnly ? Visibility.Collapsed : Visibility.Visible;
        AboutFooterInfo.Visibility = updatesOnly ? Visibility.Collapsed : Visibility.Visible;
        LegacyAboutContent.VerticalScrollBarVisibility =
            updatesOnly ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        LegacyAboutContent.VerticalScrollMode =
            updatesOnly ? ScrollMode.Disabled : ScrollMode.Auto;
        AboutPageContentStack.VerticalAlignment =
            updatesOnly ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        UpdateLayoutHeights(ActualHeight);
    }

    private void AboutPageRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (AboutModulesSection is null)
        {
            return;
        }

        UpdateLayoutHeights(e.NewSize.Height);
    }

    private void UpdateLayoutHeights(double pageHeight)
    {
        var contentHeight = Math.Max(0, pageHeight - PageVerticalPadding);
        AboutPageContentStack.MinHeight = 0;
        AboutPageContentStack.Height = _updatesOnlyView ? contentHeight : double.NaN;

        if (VersionUpdateModulesGrid is null)
        {
            return;
        }

        // 版本更新页不使用外层滚动：三卡区域吃掉页头之外的剩余高度，
        // 主窗口高度来自选项配置保存值，因此卡片会随窗口恢复/缩放同步调整。
        VersionUpdateModulesGrid.Height = _updatesOnlyView
            ? Math.Max(
                UpdatesMinimumContentHeight,
                contentHeight - UpdatesHeaderHeight - UpdatesHeaderSpacing)
            : double.NaN;
        VersionUpdateModulesGrid.MinHeight = 0;

        // 版本概述页仍保持原来的可滚动行为，主模块背景跟随窗口高度增长。
        AboutModulesSection.MinHeight = _updatesOnlyView
            ? 0
            : Math.Max(0, pageHeight - 120);
    }

    private void OnLanguageChanged()
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            // 静态 x:Bind 文本随 Strings 重算；命令式文本（版本/更新状态）重跑 Render 即可换语言。
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Strings)));
            Render();
            RenderChangelog();
            RenderReleaseHistory();
        });
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.CheckForUpdatesAsync(isAutomatic: false);
        // 手动检查时把更新日志也拉一次，保证看到的是发布页上的最新内容。
        await LoadChangelogAsync(force: true);
        await LoadReleaseHistoryAsync(force: true);
    }

    private void RefreshChangelogButton_Click(object sender, RoutedEventArgs e) => _ = LoadChangelogAsync(force: true);

    private void RefreshHistoryButton_Click(object sender, RoutedEventArgs e) =>
        _ = LoadReleaseHistoryAsync(force: true);

    private async void MoreHistoryButton_Click(object sender, RoutedEventArgs e) =>
        await AppState.OpenUrlAsync(GitHubUpdateService.ReleasesUrl);

    /// <summary>读取当前版本的本地更新日志；文件缺失时才回退到 GitHub Releases。</summary>
    private async Task LoadChangelogAsync(bool force = false)
    {
        if (_changelogLoading || (!force && _changelog is not null))
        {
            return;
        }

        _changelogLoading = true;
        RenderChangelog();
        try
        {
            _changelog = LocalReleaseNotesService.TryLoad();
            if (_changelog is null)
            {
                _changelog = await AppState.UpdateService.FetchChangelogAsync();
            }

            _changelogError = null;
            _changelogFailedByNetwork = false;
        }
        catch (Exception ex)
        {
            _changelogError = ex.Message;
            _changelogFailedByNetwork = AppState.IsNetworkFailure(ex);
        }
        finally
        {
            _changelogLoading = false;
            RenderChangelog();
            RenderReleaseHistory();
        }
    }

    /// <summary>读取最近发布记录；内容来自 GitHub Releases 列表。</summary>
    private async Task LoadReleaseHistoryAsync(bool force = false)
    {
        if (_releaseHistoryLoading || (!force && _releaseHistory is not null))
        {
            return;
        }

        _releaseHistoryLoading = true;
        RenderReleaseHistory();
        try
        {
            _releaseHistory = await AppState.UpdateService.FetchReleaseHistoryAsync();
            _releaseHistoryError = null;
            _releaseHistoryFailedByNetwork = false;
        }
        catch (Exception ex)
        {
            _releaseHistoryError = ex.Message;
            _releaseHistoryFailedByNetwork = AppState.IsNetworkFailure(ex);
        }
        finally
        {
            _releaseHistoryLoading = false;
            RenderReleaseHistory();
        }
    }

    /// <summary>把更新日志渲染进卡片：加载中 / 失败 / 空 / 逐行内容 四种状态。</summary>
    private void RenderChangelog()
    {
        if (ChangelogLoadingRing is null)
        {
            return;
        }

        ChangelogLoadingRing.IsActive = _changelogLoading;
        ChangelogLoadingRing.Visibility = _changelogLoading ? Visibility.Visible : Visibility.Collapsed;
        RefreshChangelogButton.IsEnabled = !_changelogLoading;

        if (_changelog is null)
        {
            ChangelogVersionText.Text = string.Empty;
            ChangelogStatusText.Text = !_changelogLoading && _changelogError is not null
                ? (_changelogFailedByNetwork
                    ? Loc.T("About_Changelog_Network_Error")
                    : Loc.Tf("About_Changelog_Error_Format", _changelogError))
                : Loc.T("About_Changelog_Loading");
            ChangelogStatusText.Visibility = Visibility.Visible;
            ChangelogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        ChangelogVersionText.Text = Loc.Tf("About_Changelog_Version_Format", _changelog.Version);
        if (_changelog.Lines.Count == 0)
        {
            ChangelogStatusText.Text = Loc.T("About_Changelog_Empty");
            ChangelogStatusText.Visibility = Visibility.Visible;
            ChangelogScroll.Visibility = Visibility.Collapsed;
            return;
        }

        ChangelogStatusText.Visibility = Visibility.Collapsed;
        ChangelogScroll.Visibility = Visibility.Visible;
        ChangelogPanel.Children.Clear();
        foreach (var line in _changelog.Lines)
        {
            AddChangelogLine(ChangelogPanel, line);
        }
    }

    private void RenderReleaseHistory()
    {
        if (UpdateHistoryLoadingRing is null)
        {
            return;
        }

        UpdateHistoryLoadingRing.IsActive = _releaseHistoryLoading;
        UpdateHistoryLoadingRing.Visibility = _releaseHistoryLoading ? Visibility.Visible : Visibility.Collapsed;
        RefreshHistoryButton.IsEnabled = !_releaseHistoryLoading;

        if (_releaseHistory is null)
        {
            UpdateHistoryStatusText.Text = !_releaseHistoryLoading && _releaseHistoryError is not null
                ? (_releaseHistoryFailedByNetwork
                    ? Loc.T("About_History_Network_Error")
                    : Loc.Tf("About_History_Error_Format", _releaseHistoryError))
                : Loc.T("About_History_Loading");
            UpdateHistoryStatusText.Visibility = Visibility.Visible;
            UpdateHistoryScroll.Visibility = Visibility.Collapsed;
            return;
        }

        var latestTag = _changelog?.Tag;
        var latestVersion = _changelog?.Version;
        var history = _releaseHistory
            .Where(item =>
                !string.Equals(item.Tag, latestTag, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(item.Version, latestVersion, StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToArray();

        if (history.Length == 0)
        {
            UpdateHistoryStatusText.Text = Loc.T("About_History_Empty");
            UpdateHistoryStatusText.Visibility = Visibility.Visible;
            UpdateHistoryScroll.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateHistoryStatusText.Visibility = Visibility.Collapsed;
        UpdateHistoryScroll.Visibility = Visibility.Visible;
        UpdateHistoryPanel.Children.Clear();
        for (var index = 0; index < history.Length; index++)
        {
            var release = history[index];
            if (index > 0)
            {
                UpdateHistoryPanel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 4, 0, 2),
                    Background = ThemeBrush("AuroraGlassBorderBrush")
                });
            }

            var header = new Grid { ColumnSpacing = 8 };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.Children.Add(new TextBlock
            {
                Text = Loc.Tf("About_History_Version_Format", release.Version),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeBrush("AuroraTextHeadingBrush")
            });
            if (release.PublishedAt is { } publishedAt)
            {
                var date = new TextBlock
                {
                    Text = Loc.Tf(
                        "About_History_Published_Format",
                        publishedAt.ToLocalTime().ToString("yyyy-MM-dd")),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = ThemeBrush("AuroraTextMutedBrush")
                };
                Grid.SetColumn(date, 1);
                header.Children.Add(date);
            }

            UpdateHistoryPanel.Children.Add(header);
            if (!string.IsNullOrWhiteSpace(release.Title) &&
                !string.Equals(release.Title, release.Version, StringComparison.OrdinalIgnoreCase))
            {
                UpdateHistoryPanel.Children.Add(new TextBlock
                {
                    Text = release.Title,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = ThemeBrush("AuroraTextBodyBrush")
                });
            }

            if (release.Lines.Count == 0)
            {
                UpdateHistoryPanel.Children.Add(new TextBlock
                {
                    Text = Loc.T("About_Changelog_Empty"),
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = ThemeBrush("AuroraTextMutedBrush"),
                    TextWrapping = TextWrapping.Wrap
                });
                continue;
            }

            foreach (var line in release.Lines)
            {
                AddChangelogLine(UpdateHistoryPanel, line);
            }
        }
    }

    /// <summary>逐行添加：去掉 Markdown 记号，标题加粗、「- 」转项目符号、--- 画成分隔线。</summary>
    private static void AddChangelogLine(StackPanel target, string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (text.All(ch => ch is '-' or '*' or '_' or ' '))
        {
            var separator = new Border
            {
                Height = 1,
                Margin = new Thickness(0, 6, 0, 2),
                Background = ThemeBrush("AuroraGlassBorderBrush")
            };
            target.Children.Add(separator);
            return;
        }

        var isHeading = text.StartsWith('#');
        if (isHeading)
        {
            text = text.TrimStart('#').Trim();
        }

        var isBullet = text.StartsWith("- ") || text.StartsWith("* ");
        if (isBullet)
        {
            text = text[2..].Trim();
        }

        text = text.Replace("**", string.Empty).Replace("`", string.Empty);
        if (text.Length == 0)
        {
            return;
        }

        var block = new TextBlock
        {
            Text = isBullet ? "•  " + text : text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = isHeading ? 14 : 13,
            FontWeight = isHeading ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ThemeBrush(isHeading ? "AuroraTextHeadingBrush" : "AuroraTextBodyBrush")
        };
        if (isBullet)
        {
            block.Margin = new Thickness(2, 0, 0, 0);
        }

        target.Children.Add(block);
    }

    private static Brush ThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private async void DownloadUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var update = AppState.LatestUpdate;
        var url = update?.ArtifactUrl ?? update?.ReleaseUrl;
        if (update is null || string.IsNullOrWhiteSpace(url))
        {
            AppState.ShowStatus(Loc.T("About_NoDownloadInfo"), InfoBarSeverity.Warning);
            return;
        }

        if (!update.IsUpdateAvailable)
        {
            AppState.ShowStatus(Loc.Tf("About_Update_UpToDate_Format", update.LatestTag), InfoBarSeverity.Success);
            return;
        }

        if (_isDownloadingUpdate)
        {
            return;
        }

        // 若最新产物不是安装器，退化为打开发布页。
        if (!url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(update.ArtifactType, "exe-installer", StringComparison.OrdinalIgnoreCase))
        {
            await AppState.OpenUrlAsync(url);
            return;
        }

        var dialog = new ContentDialog
        {
            Title = Loc.T("About_UpdateInstallConfirm_Title"),
            Content = Loc.Tf("About_UpdateInstallConfirm_Content_Format", update.LatestTag),
            PrimaryButtonText = Loc.T("About_UpdateInstallConfirm_Install"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        var result = await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog);
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        _isDownloadingUpdate = true;
        _downloadBytesReceived = 0;
        _downloadTotalBytes = null;
        _downloadCts = new CancellationTokenSource();
        Render();

        // ---------- 阶段 1：下载安装包 ----------
        string installerPath;
        try
        {
            AppState.ShowStatus(Loc.T("About_Update_Downloading"), InfoBarSeverity.Informational);

            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                _downloadBytesReceived = p.BytesReceived;
                _downloadTotalBytes = p.TotalBytes;
                Render();
            });

            installerPath = await AppState.UpdateInstallerService.DownloadInstallerAsync(
                update, progress, _downloadCts.Token);
            AppState.ShowStatus(Loc.T("About_Update_Downloaded"), InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("About_Update_DownloadCanceled"), InfoBarSeverity.Informational);
            return;
        }
        catch (TimeoutException ex)
        {
            AppLog.Warn($"下载更新安装包超时：{ex.Message}");
            AppState.ShowStatus(ex.Message, InfoBarSeverity.Warning);
            return;
        }
        catch (Exception ex)
        {
            // 只有「下载」这一阶段的失败才叫下载失败。
            AppLog.Error("下载更新安装包失败。", ex);
            AppState.ShowStatus(Loc.Tf("About_Update_DownloadFailed_Format", ex.Message), InfoBarSeverity.Error);
            return;
        }
        finally
        {
            _downloadCts?.Dispose();
            _downloadCts = null;
            _isDownloadingUpdate = false;
            _downloadBytesReceived = 0;
            _downloadTotalBytes = null;
            Render();
        }

        // ---------- 阶段 2：安排“主程序退出后”再启动安装器 ----------
        // 这一段出错以前会被上面的总 catch 说成「下载安装包失败」（下载其实已经成功），
        // 现在单独报「安装器启动失败」并保留安装包，用户可以直接双击那个文件装。
        try
        {
            using var current = Process.GetCurrentProcess();
            AppState.UpdateInstallerService.ForceCloseOtherInstances(
                current.ProcessName,
                current.Id);
            if (!AppState.UpdateInstallerService.LaunchInstallerAfterExit(
                    installerPath,
                    current.Id))
            {
                AppState.ShowStatus(
                    Loc.Tf("About_Update_InstallerLaunchFailed_Format", Loc.T("About_Update_InstallerLaunchFailed"), installerPath),
                    InfoBarSeverity.Error);
                return;
            }

            AppState.ShowStatus(Loc.T("About_Update_InstallerLaunched"), InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            AppLog.Error($"启动更新安装器失败（安装包已保留：{installerPath}）。", ex);
            AppState.ShowStatus(
                Loc.Tf("About_Update_InstallerLaunchFailed_Format", ex.Message, installerPath),
                InfoBarSeverity.Error);
            return;
        }

        // ---------- 阶段 3：结束自身，让安装器覆盖文件 ----------
        ExitForUpdate();
    }

    /// <summary>
    /// 撤掉托盘图标并结束本进程；安装器由独立的等待进程稍后启动。
    /// </summary>
    private void ExitForUpdate()
    {
        if (MainWindow.Instance is { } mainWindow)
        {
            mainWindow.ExitForUpdate();
            return;
        }

        Environment.Exit(0);
    }
    private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
    }

    private async void OpenReleaseButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(AppState.LatestUpdate?.ReleaseUrl ?? GitHubUpdateService.ReleasesUrl);
    }

    /// <summary>B 站作者主页（「点点关注不迷路」卡片）。</summary>
    private const string BilibiliAuthorSpaceUrl = "https://space.bilibili.com/674984847";

    private async void OpenGitHubButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(GitHubUpdateService.RepositoryUrl);
    }

    /// <summary>版本号下方那行开源地址的点击处理（独立方法）。</summary>
    private async void AboutHeaderRepoLink_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(GitHubUpdateService.RepositoryUrl);
    }

    private async void OpenBilibiliButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(BilibiliAuthorSpaceUrl);
    }

    private async void JoinAuthorQqButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(
            "https://wpa.qq.com/msgrd?v=3&uin=261064327&site=qq&menu=yes");
    }

    private async void OpenFaqButton_Click(object sender, RoutedEventArgs e)
    {
        await AppState.OpenUrlAsync(GitHubUpdateService.RepositoryUrl);
    }

    private Storyboard? _downloadHighlightPulse;

    /// <summary>「下载更新」按钮的高亮提示：有新版时亮起主题色描边并轻微呼吸，否则收起。</summary>
    private void UpdateDownloadHighlightState(bool highlight)
    {
        if (!highlight)
        {
            _downloadHighlightPulse?.Stop();
            UpdateDownloadHighlight.Opacity = 1;
            // 只把描边收成透明：下载按钮本身必须一直看得见（之前折叠外圈把按钮一起藏了）。
            UpdateDownloadHighlight.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            return;
        }

        // 高亮 = 描边换成当前主题色 + 轻微呼吸。
        UpdateDownloadHighlight.BorderBrush = Application.Current.Resources.TryGetValue("CustomUiBrush", out var accentBrush) &&
            accentBrush is Brush accent
            ? accent
            : new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
        try
        {
            if (_downloadHighlightPulse is null)
            {
                var pulse = new DoubleAnimation
                {
                    From = 1,
                    To = 0.4,
                    Duration = new Duration(TimeSpan.FromMilliseconds(700)),
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                Storyboard.SetTarget(pulse, UpdateDownloadHighlight);
                Storyboard.SetTargetProperty(pulse, "Opacity");

                _downloadHighlightPulse = new Storyboard();
                _downloadHighlightPulse.Children.Add(pulse);
            }

            _downloadHighlightPulse.Begin();
        }
        catch (Exception ex)
        {
            // 动画失败只影响观感，绝不能让更新提示崩掉页面。
            AppLog.Warn($"更新按钮高亮动画启动失败（不影响使用）：{ex.Message}");
        }
    }

    /// <summary>刷新版本号、更新状态、最新成品、检查时间与更新日志。</summary>
    private void Render()
    {
        var update = AppState.LatestUpdate;
        var isChecking = AppState.IsCheckingForUpdates;

        UpdateCheckingRing.IsActive = isChecking;
        UpdateCheckingRing.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdateButton.IsEnabled = !isChecking && !_isDownloadingUpdate;
        var updateAvailable = update is { IsUpdateAvailable: true };
        DownloadUpdateButton.IsEnabled = !isChecking &&
            !_isDownloadingUpdate &&
            updateAvailable &&
            !string.IsNullOrWhiteSpace(update?.ArtifactUrl);

        // 有新版：描边描起来 + 轻微呼吸，提示点这里下载（下载只由用户点击触发）。
        UpdateDownloadHighlightState(updateAvailable && !_isDownloadingUpdate);

        UpdateDownloadProgressPanel.Visibility = _isDownloadingUpdate ? Visibility.Visible : Visibility.Collapsed;
        // 下载期间用进度区替换次要信息与操作行，避免横向按钮和进度区把固定高度的左侧卡片撑出边界。
        UpdateActionsPanel.Visibility = _isDownloadingUpdate ? Visibility.Collapsed : Visibility.Visible;
        AboutArtifactText.Visibility = _isDownloadingUpdate ? Visibility.Collapsed : Visibility.Visible;
        AboutUpdateCheckedText.Visibility = _isDownloadingUpdate ? Visibility.Collapsed : Visibility.Visible;
        if (_isDownloadingUpdate)
        {
            if (_downloadTotalBytes is > 0)
            {
                var percent = Math.Clamp(_downloadBytesReceived * 100d / _downloadTotalBytes.Value, 0d, 100d);
                UpdateDownloadProgressBar.IsIndeterminate = false;
                UpdateDownloadProgressBar.Value = percent;
                UpdateDownloadProgressText.Text = Loc.Tf(
                    "About_Update_DownloadProgress_Format",
                    percent.ToString("F1"),
                    FormatHelper.FormatFileSize(_downloadBytesReceived),
                    FormatHelper.FormatFileSize(_downloadTotalBytes.Value));
            }
            else
            {
                UpdateDownloadProgressBar.IsIndeterminate = true;
                UpdateDownloadProgressText.Text = Loc.T("About_Update_DownloadProgress_Unknown");
            }
        }

        var displayedVersion = update?.CurrentVersion ?? GitHubUpdateService.CurrentVersion;
        AboutVersionText.Text = Loc.Tf("About_Version_Format", displayedVersion);
        if (AboutHeroVersionText is not null)
        {
            AboutHeroVersionText.Text = $"v{displayedVersion}";
        }
        if (AboutModulesHeroVersionText is not null)
        {
            AboutModulesHeroVersionText.Text = $"v{displayedVersion}";
        }

        // 版本号下面那行：链接文字直接取常量，改仓库地址时只改一处。
        AboutHeaderRepoLink.Content = GitHubUpdateService.RepositoryUrl;

        if (isChecking)
        {
            AboutUpdateStatusText.Text = Loc.T("About_Update_Connecting");
            AboutUpdateCheckedText.Text = Loc.T("About_CheckedAt_Checking");
            return;
        }

        if (AppState.UpdateCheckError is { } error)
        {
            // 网络/代理不通这类失败给「查看网络或使用VPN」的提示，其它错误照实显示原因。
            AboutUpdateStatusText.Text = AppState.UpdateCheckFailedByNetwork
                ? Loc.T("About_Update_NetworkError")
                : Loc.Tf("About_Update_ConnectFail_Format", error);
            AboutArtifactText.Text = Loc.T("About_Artifact_ReadFail");
            AboutUpdateCheckedText.Text = AppState.UpdateCheckedAt.HasValue
                ? Loc.Tf("About_CheckedAt_Format", FormatHelper.FormatDateTime(AppState.UpdateCheckedAt.Value))
                : Loc.T("About_CheckedAt_Never");
            return;
        }

        if (update is null)
        {
            AboutUpdateStatusText.Text = Loc.T("About_Update_AutoHint");
            AboutArtifactText.Text = Loc.T("About_Artifact_Never");
            AboutUpdateCheckedText.Text = Loc.T("About_CheckedAt_Never");
            return;
        }

        // 兜底路径（仓库没发 latest.json、tag 又不是版本号）会给一句提示，优先显示它，
        // 避免把「无法比较」写成「已是最新」。
        AboutUpdateStatusText.Text = update.MetadataNotice is { Length: > 0 } notice
            ? notice
            : update.IsUpdateAvailable
                ? Loc.Tf("About_Update_Available_Format", update.LatestVersion)
                : Loc.Tf("About_Update_UpToDate_Format", update.LatestVersion);   // 显示版本号，不显示 tag
        AboutArtifactText.Text = string.IsNullOrWhiteSpace(update.ArtifactName)
            ? Loc.T("About_Artifact_NoAsset")
            : Loc.Tf("About_Artifact_Format", update.ArtifactName, FormatHelper.FormatFileSize(update.ArtifactSize));
        AboutUpdateCheckedText.Text = Loc.Tf("About_CheckedAt_Format", FormatHelper.FormatDateTime(update.CheckedAt));
    }
}
