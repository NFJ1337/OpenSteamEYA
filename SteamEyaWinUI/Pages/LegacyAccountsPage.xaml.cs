using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Models;
using SteamEyaWinUI.Services;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace SteamEyaWinUI.Pages;

/// <summary>
/// 旧版（Qt「账号管理系统」）风格的账号页；左侧「账号查询」子导航复用同一实例与账号库。
///   · 布局照老版来：一行工具栏（添加/导出/刷新 + 5 个 ID 生成）+ 一行筛选 + 紧凑表格；
///   · 数据与新版共用同一份账号库（白号），账号查询走批量 Steam Web 资料读取链路；
///   · 老版特有、而新数据模型里没有的字段（快捷方式、隐藏）不还原，避免为了外观塞进无意义的字段。
/// </summary>
public sealed partial class LegacyAccountsPage : Page, INotifyPropertyChanged
{
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly Brush _rowHoverBrush;
    private readonly Brush _statusAvailableBrush;
    private readonly Brush _statusCooldownBrush;
    private readonly Brush _statusVacBrush;
    private readonly PointerEventHandler _legacyAccountListPointerMovedHandler;

    /// <summary>冷却到期轮询（30 秒一次）：只原地刷有冷却的行，不整表重建。</summary>
    private readonly DispatcherQueueTimer _cooldownTimer;
    private TaskCompletionSource<bool>? _addAccountDialogCompletion;
    private string _addAccountSelectedGroupId = string.Empty;

    /// <summary>上一轮是否还有活着的冷却，用于判断「刚刚全部到期」需要重建一次列表。</summary>
    private bool _lastTickHadLiveCooldown;

    /// <summary>账号管理表当前内容指纹：相同内容不再 Clear/Add，避免切页返回时滚动条反复伸缩。</summary>
    private int? _managementRowsFingerprint;

    public LegacyAccountsPage()
    {
        InitializeComponent();
        _rowHoverBrush = (Brush)Resources["LegacyRowHoverBrush"];
        _statusAvailableBrush = (Brush)Resources["LegacyStatusAvailableBrush"];
        _statusCooldownBrush = (Brush)Resources["LegacyStatusCooldownBrush"];
        _statusVacBrush = (Brush)Resources["LegacyStatusVacBrush"];
        _legacyAccountListPointerMovedHandler = LegacyAccountList_PointerMoved;
        BuildGenIdMenu();
        InitializeAccountQueryTab();

        // 行高亮统一在这里处理：行上的 Tapped 在点在复选框等自己处理指针的子控件上时收不到，
        // handledEventsToo: true 才能保证「点哪一行都算」。
        LegacyAccountList.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(LegacyAccountList_PointerPressed),
            handledEventsToo: true);
        // 右键菜单在「松开」这一刻弹：框架的 RightTapped 还要等手势判定，实测慢约 110 ms。
        LegacyAccountList.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(LegacyAccountList_PointerReleased),
            handledEventsToo: true);
        LegacyAccountList.AddHandler(
            UIElement.PointerCanceledEvent,
            new PointerEventHandler(LegacyAccountList_PointerCanceled),
            handledEventsToo: true);
        LegacyAccountList.AddHandler(
            UIElement.PointerCaptureLostEvent,
            new PointerEventHandler(LegacyAccountList_PointerCaptureLost),
            handledEventsToo: true);
        Loc.LanguageChanged += OnLanguageChanged;

        _cooldownTimer = _dispatcherQueue.CreateTimer();
        _cooldownTimer.Interval = TimeSpan.FromSeconds(30);
        _cooldownTimer.Tick += OnCooldownTick;
    }


    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>XAML 绑定入口。</summary>
    internal LocalizedStrings Strings => Loc.Strings;

    /// <summary>表格行（勾选 + 展示用文本）。</summary>
    public ObservableCollection<LegacyAccountRow> Rows { get; } = [];

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        RefreshHighlightBrush();
        ApplyLegacyPageMode(string.Equals(
            e.Parameter as string,
            "accountQuery",
            StringComparison.Ordinal));
        AppState.ReloadWhiteAccounts();
        LoadLegacyGroups();
        UpdateBatchButtonsState();
        RebuildRows(highlightFirst: false);
        RefreshAccountQueryRows();
        RefreshLastLoginAccountText();

        // 白号库是账号管理页统一读写的账号库：订阅变化事件后，
        // 查询 / 备注 / 冷却等改动都会让本页立即重建，避免界面停留在旧状态。
        AppState.WhiteAccountsChanged -= OnWhiteAccountsChanged;
        AppState.WhiteAccountsChanged += OnWhiteAccountsChanged;
        _cooldownTimer.Start();

        // 取消入口：一键查询这类长流程进行中显示「取消」按钮（与历史账号 / 黑号登录页同一个通道）。
        AppState.BusyChanged -= OnBusyChanged;
        AppState.BusyChanged += OnBusyChanged;
        OnBusyChanged(AppState.IsBusy);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        AppState.WhiteAccountsChanged -= OnWhiteAccountsChanged;
        AppState.BusyChanged -= OnBusyChanged;
        _cooldownTimer.Stop();
    }

    /// <summary>
    /// 忙碌状态联动：一键查询（VAC 查询）进行中显示「取消」按钮，结束后收起；
    /// 同时刷新批量按钮可用性，避免查询途中再点一次「一键查询」。
    /// </summary>
    private void OnBusyChanged(bool isBusy)
    {
        if (LegacyCancelQueryButton is not null)
        {
            LegacyCancelQueryButton.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateBatchButtonsState();
        UpdateAccountQueryButtonState();
    }

    /// <summary>取消正在进行的查询：走全局忙碌取消（AppState.CancelBusyOperation），与历史页同一套。</summary>
    private void LegacyCancelQueryButton_Click(object sender, RoutedEventArgs e)
    {
        AppState.ShowStatus(Loc.T("History_Status_Canceling"), InfoBarSeverity.Informational);
        AppState.CancelBusyOperation();
    }

    /// <summary>
    /// 白号库变化 → 重建表格（保留原高亮行）。查询 / 备注 / 冷却等改动都会走到这里，
    /// 保证界面状态与落盘数据一致。
    /// </summary>
    private void OnWhiteAccountsChanged(string? selectSteamId) =>
        _dispatcherQueue.TryEnqueue(() =>
        {
            // 事件带 SteamID 就以它为准；没带（例如本页自己刚查完、随后又显式定位过）就沿用当前高亮行，
            // 免得这次重建把刚定位好的高亮清掉。
            var focusSteamId = string.IsNullOrWhiteSpace(selectSteamId)
                ? _highlightedRow?.Item.SteamId
                : selectSteamId;
            RebuildRows(highlightFirst: false);
            RefreshAccountQueryRows();
            if (!string.IsNullOrWhiteSpace(focusSteamId))
            {
                var account = AppState.WhiteAccounts.FirstOrDefault(item =>
                    string.Equals(item.SteamId, focusSteamId, StringComparison.Ordinal));
                if (account is not null)
                {
                    FocusRowForAccount(account);
                }
            }
        });

    /// <summary>
    /// 冷却到期轮询：查询回来的冷却是带锚点的，随时间自然减少；这里每 30 秒把「有冷却 / VAC」的行
    /// 原地刷一遍（不整表重建），冷却结束时本页也会自己变成「可用」。
    /// </summary>
    private void OnCooldownTick(DispatcherQueueTimer sender, object args)
    {
        var anyLiveCooldown = false;
        foreach (var row in Rows)
        {
            var item = row.Item;
            if (item.GcVacBanned != true && (item.CooldownSeconds ?? 0) == 0)
            {
                continue;
            }

            row.RefreshStateFromItem();
            anyLiveCooldown |= item.HasLiveCooldown;
        }

        // 上一轮还有冷却、这一轮全到期：状态与「显示可用」筛选结果都变了，重建一次。
        if (_lastTickHadLiveCooldown && !anyLiveCooldown)
        {
            RebuildRows(highlightFirst: false);
        }

        _lastTickHadLiveCooldown = anyLiveCooldown;
        UpdateAccountManagementFooter();
    }

    private void OnLanguageChanged() => _dispatcherQueue.TryEnqueue(() =>
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Strings)));
        UpdateGenIdMenuTexts();
        LoadLegacyGroups();
        RebuildRows();
        RefreshAccountQueryRows();
        UpdateAccountQueryLocalizedChrome();
        RefreshLastLoginAccountText();
    });

    // ---------- 视图：两个标签 / 搜索 / 筛选 ----------

    private void LegacySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RebuildRows();

    /// <summary>表格右上角搜索框的关键字。</summary>
    private string SearchText => LegacySearchBox?.Text?.Trim() ?? string.Empty;

    private void LegacyFilter_Changed(object sender, RoutedEventArgs e) => RebuildRows();

    /// <summary>「显示隐藏」：两列一直在，只是默认用 ******** 遮住内容；勾选后显示真实值。</summary>
    private void LegacyShowHiddenCheck_Changed(object sender, RoutedEventArgs e)
    {
        var revealHiddenContent = RevealHiddenContent;
        foreach (var row in Rows)
        {
            row.SetHiddenContentVisible(revealHiddenContent);
        }
    }

    /// <summary>是否显示密码 / 其他两列的真实内容（默认遮住）。</summary>
    private bool RevealHiddenContent => LegacyShowHiddenCheck?.IsChecked == true;

    private void RebuildRows(bool highlightFirst = true)
    {
        var keyword = SearchText;
        var availableOnly = LegacyShowAvailableCheck?.IsChecked == true;
        var remarkedOnly = LegacyShowRemarkedCheck?.IsChecked == true;
        var revealHiddenContent = RevealHiddenContent;
        var settings = AppState.SettingsService.Load();
        var sortField = AccountTableSortFields.Normalize(settings.AccountTableSortField);
        var sortDirection = AccountTableSortDirections.Normalize(settings.AccountTableSortDirection);
        var secondarySortField = AccountTableSecondarySortFields.Normalize(
            settings.AccountTableSecondarySortField);
        var fingerprint = ComputeWhiteAccountsFingerprint(
            "management",
            keyword,
            _legacyManagementGroupFilter,
            availableOnly,
            remarkedOnly,
            revealHiddenContent,
            sortField,
            sortDirection,
            secondarySortField);
        if (_managementRowsFingerprint == fingerprint)
        {
            UpdateBatchButtonsState();
            return;
        }

        var preserveScroll = !highlightFirst;
        var scrollOffset = preserveScroll ? FindDescendant<ScrollViewer>(LegacyAccountList)?.VerticalOffset : null;

        Rows.Clear();
        var index = 0;
        var accounts = AppState.WhiteAccounts.Where(account =>
            (keyword.Length == 0 || Matches(account, keyword)) &&
            MatchesLegacyManagementGroupFilter(account) &&
            (!availableOnly || IsAvailable(account)) &&
            (!remarkedOnly || !string.IsNullOrWhiteSpace(account.Note)));
        foreach (var account in AccountTableSort.Apply(
                     accounts,
                     sortField,
                     sortDirection,
                     secondarySortField))
        {
            var row = new LegacyAccountRow(
                account,
                ++index,
                revealHiddenContent,
                _rowHoverBrush,
                _statusAvailableBrush,
                _statusCooldownBrush,
                _statusVacBrush);
            row.PropertyChanged += LegacyAccountRow_PropertyChanged;
            Rows.Add(row);
        }

        _managementRowsFingerprint = fingerprint;
        UpdateBatchButtonsState();

        // 仅首次/筛选重建时高亮第一行；右键操作后的行重建由 FocusRowForAccount 恢复原行。
        if (highlightFirst && Rows.Count > 0)
        {
            HighlightRow(Rows[0], scrollToTop: false);
        }
        else
        {
            _highlightedRow = null;
        }

        // ListView 在 Clear/Add 后会回到顶部；右键操作后的重建需要恢复原滚动偏移。
        if (scrollOffset is { } offset && LegacyAccountList is not null)
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                var scrollViewer = FindDescendant<ScrollViewer>(LegacyAccountList);
                scrollViewer?.ChangeView(null, offset, null, disableAnimation: true);
            });
        }
    }

    /// <summary>
    /// 生成账号库内容指纹。用于区分「切页返回但数据没变」和「后台确实改过账号数据」。
    /// </summary>
    private static int ComputeWhiteAccountsFingerprint(params object?[] filters)
    {
        var hash = new HashCode();
        hash.Add(Loc.CurrentCode);
        foreach (var filter in filters)
        {
            hash.Add(filter);
        }

        foreach (var account in AppState.WhiteAccounts)
        {
            hash.Add(account.AccountName);
            hash.Add(account.SteamId);
            hash.Add(account.EyaToken);
            hash.Add(account.Password);
            hash.Add(account.SharedSecret);
            hash.Add(account.Email);
            hash.Add(account.EmailPassword);
            hash.Add(account.IsWhiteAccount);
            hash.Add(account.PersonaName);
            hash.Add(account.CsProfileRank);
            hash.Add(account.Cs2PlaytimeHours);
            hash.Add(account.Region);
            hash.Add(account.LastGameLoginText);
            hash.Add(account.BanExpiresAt);
            hash.Add(account.AccountQueryBanChecked);
            hash.Add(account.AccountQueryStatus);
            hash.Add(account.AccountQueryMessage);
            hash.Add(account.AccountQueryUpdatedAt);
            hash.Add(account.AvatarUrl);
            hash.Add(account.AvatarPath);
            hash.Add(account.LastLoginAt);
            hash.Add(account.LastSteamLoginAt);
            hash.Add(account.TokenExpiresAt);
            hash.Add(account.CompetitiveScore);
            hash.Add(account.AccountStatus);
            hash.Add(account.JwtAvailable);
            hash.Add(account.JwtStatus);
            hash.Add(account.JwtValidatedAt);
            hash.Add(account.PremierScore);
            hash.Add(account.PremierWins);
            hash.Add(account.PremierScoreUpdatedAt);
            hash.Add(account.CooldownSeconds);
            hash.Add(account.CooldownReason);
            hash.Add(account.GcVacBanned);
            hash.Add(account.CsPlayerLevel);
            hash.Add(account.InCsMatch);
            hash.Add(account.Cs2IsChina);
            hash.Add(account.CsStatusUpdatedAt);
            hash.Add(account.Note);
            hash.Add(account.GroupIds?.Count ?? -1);
            if (account.GroupIds is { Count: > 0 } groupIds)
            {
                foreach (var groupId in groupIds)
                {
                    hash.Add(groupId);
                }
            }
        }

        return hash.ToHashCode();
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
        {
            return null;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private void LegacyAccountRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LegacyAccountRow.IsChecked))
        {
            UpdateBatchButtonsState();
        }
    }

    /// <summary>没有勾选任何账号时，「批量备注」与「删除」不可点；勾选任一行或点「全选」后恢复可用。</summary>
    private void UpdateBatchButtonsState()
    {
        var hasChecked = Rows.Any(row => row.IsChecked);
        if (LegacyBatchQueryButton is not null)
        {
            // 查询进行中禁用「一键查询」，避免重复启动第二轮（取消按钮此时才可见）。
            LegacyBatchQueryButton.IsEnabled = hasChecked && !AppState.IsBusy;
        }

        if (LegacyBatchNoteButton is not null)
        {
            LegacyBatchNoteButton.IsEnabled = hasChecked;
        }

        if (LegacyBatchGroupButton is not null)
        {
            LegacyBatchGroupButton.IsEnabled = hasChecked && !AppState.IsBusy;
        }

        if (LegacyDeleteButton is not null)
        {
            LegacyDeleteButton.IsEnabled = hasChecked;
        }

        if (LegacyGroupFilterButton is not null)
        {
            LegacyGroupFilterButton.IsEnabled = !AppState.IsBusy;
        }

        if (LegacyManageGroupsButton is not null)
        {
            LegacyManageGroupsButton.IsEnabled = !AppState.IsBusy;
        }

        UpdateAccountManagementFooter();
    }

    private void UpdateAccountManagementFooter()
    {
        if (LegacyManagementTotalCountText is null)
        {
            return;
        }

        var selected = Rows.Count(row => row.IsChecked);
        var available = Rows.Count(row => IsAvailable(row.Item));
        var cooldown = Rows.Count(row =>
            row.Item.GcVacBanned != true &&
            row.Item.RemainingCooldownSeconds is > 0);
        var vac = Rows.Count(row => row.Item.GcVacBanned == true);

        LegacyManagementSelectedCountText.Text = Loc.Tf("Legacy_Query_Selected_Format", selected);
        LegacyManagementTotalCountText.Text = Loc.Tf("Legacy_Query_Total_Format", Rows.Count);
        LegacyManagementAvailableCountText.Text = Loc.Tf("Legacy_Management_Available_Format", available);
        LegacyManagementCooldownCountText.Text = Loc.Tf("Legacy_Management_Cooldown_Format", cooldown);
        LegacyManagementVacCountText.Text = Loc.Tf("Legacy_Management_Vac_Format", vac);
    }

    private void RefreshLastLoginAccountText()
    {
        var settings = AppState.SettingsService.Load();
        var accountName = settings.LastLegacyLoginAccountName;
        var lastLoginAccount = string.IsNullOrWhiteSpace(accountName)
            ? null
            : AppState.WhiteAccounts.FirstOrDefault(account => string.Equals(
                account.AccountName,
                accountName,
                StringComparison.OrdinalIgnoreCase));
        var hasLastLoginAccount = lastLoginAccount is not null;
        // 登录时保存的是昵称快照；个性化或后续刷新改名后，优先显示账号库里的最新昵称。
        var personaName = string.IsNullOrWhiteSpace(lastLoginAccount?.PersonaName)
            ? settings.LastLegacyLoginAccountPersonaName
            : lastLoginAccount.PersonaName;
        if (LegacyManagementLocateLastLoginButton is not null)
        {
            LegacyManagementLocateLastLoginButton.IsEnabled = hasLastLoginAccount;
        }

        if (LegacyAccountQueryLocateLastLoginButton is not null)
        {
            LegacyAccountQueryLocateLastLoginButton.IsEnabled = hasLastLoginAccount;
        }

        var managementIndexText = Rows
            .FirstOrDefault(row => string.Equals(
                row.AccountName,
                accountName,
                StringComparison.OrdinalIgnoreCase))
            ?.IndexText;
        var queryIndexText = AccountQueryRows
            .FirstOrDefault(row => string.Equals(
                row.AccountName,
                accountName,
                StringComparison.OrdinalIgnoreCase))
            ?.IndexText;

        if (LegacyManagementLastLoginAccountText is not null)
        {
            LegacyManagementLastLoginAccountText.Text = FormatLastLoginAccountText(
                managementIndexText ?? settings.LastLegacyLoginAccountIndex,
                accountName,
                personaName);
        }

        if (LegacyAccountQueryLastLoginAccountText is not null)
        {
            LegacyAccountQueryLastLoginAccountText.Text = FormatLastLoginAccountText(
                queryIndexText ?? settings.LastLegacyLoginAccountIndex,
                accountName,
                personaName);
        }
    }

    private SteamAccountHistoryItem? GetLastLoginAccount()
    {
        var accountName = AppState.SettingsService.Load().LastLegacyLoginAccountName;
        return string.IsNullOrWhiteSpace(accountName)
            ? null
            : AppState.WhiteAccounts.FirstOrDefault(account => string.Equals(
                account.AccountName,
                accountName,
                StringComparison.OrdinalIgnoreCase));
    }

    private void LegacyManagementLocateLastLoginButton_Click(object sender, RoutedEventArgs e)
    {
        var account = GetLastLoginAccount();
        if (account is null)
        {
            AppState.ShowStatus(Loc.T("Legacy_LastLoginAccount_None"), InfoBarSeverity.Warning);
            return;
        }

        var row = Rows.FirstOrDefault(candidate => string.Equals(
            candidate.Item.AccountName,
            account.AccountName,
            StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            _legacyGroupFilter = null;
            RebuildLegacyGroupFilterMenu();
            if (LegacySearchBox is not null)
            {
                LegacySearchBox.Text = string.Empty;
            }

            if (LegacyShowAvailableCheck is not null)
            {
                LegacyShowAvailableCheck.IsChecked = false;
            }

            if (LegacyShowRemarkedCheck is not null)
            {
                LegacyShowRemarkedCheck.IsChecked = false;
            }

            RebuildRows(highlightFirst: false);
            row = Rows.FirstOrDefault(candidate => string.Equals(
                candidate.Item.AccountName,
                account.AccountName,
                StringComparison.OrdinalIgnoreCase));
        }

        if (row is null)
        {
            AppState.ShowStatus(Loc.T("Legacy_LastLoginAccount_None"), InfoBarSeverity.Warning);
            return;
        }

        HighlightRow(row, scrollToTop: false);
        ScrollListRowToFifth(LegacyAccountList, Rows, row);
    }

    private static string FormatLastLoginAccountText(
        string? indexText,
        string? accountName,
        string? personaName)
    {
        return !string.IsNullOrWhiteSpace(indexText) &&
               !string.IsNullOrWhiteSpace(accountName)
            ? Loc.Tf(
                "Legacy_LastLoginAccount_Format",
                indexText!,
                accountName!,
                string.IsNullOrWhiteSpace(personaName) ? "-" : personaName!)
            : Loc.T("Legacy_LastLoginAccount_None");
    }

    private void RecordLastLoginAccount(string? indexText, SteamAccountHistoryItem account)
    {
        try
        {
            var settings = AppState.SettingsService.Load();
            settings.LastLegacyLoginAccountIndex = string.IsNullOrWhiteSpace(indexText)
                ? "-"
                : indexText;
            settings.LastLegacyLoginAccountName = account.AccountName;
            settings.LastLegacyLoginAccountPersonaName = string.IsNullOrWhiteSpace(account.PersonaName)
                ? "-"
                : account.PersonaName;
            AppState.SettingsService.Save(settings);
            RefreshLastLoginAccountText();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"记录上次登录账号失败：{ex.Message}");
        }
    }

    private static bool Matches(SteamAccountHistoryItem account, string keyword) =>
        account.AccountName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
        (account.PersonaName?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (account.SteamId?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (account.Note?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// 老版「显示可用」= 既没在冷却、也没有 VAC 标记。冷却按「剩余秒数」算，
    /// 不能只看快照秒数，否则冷却早就到期了这里还显示冷却中。
    /// </summary>
    private static bool IsAvailable(SteamAccountHistoryItem account) =>
        account.GcVacBanned != true && (account.RemainingCooldownSeconds ?? 0) == 0;


    /// <summary>
    /// 重建列表后把视图定位回刚才操作的那一行：重新选中（高亮）并滚动到可见，
    /// 否则菜单操作一次就会丢失位置、高亮也没了。
    /// </summary>
    /// <summary>当前高亮行（自己管理，不用 ListView 的选中态：它会在列表刷新时被清掉）。</summary>
    private LegacyAccountRow? _highlightedRow;

    /// <summary>高亮画刷：颜色取自主题色（半透明，叠在行背景上）。</summary>
    private readonly SolidColorBrush _highlightBrush = new();

    private void RefreshHighlightBrush()
    {
        var settings = AppState.SettingsService.Load();
        if (UiColorService.UsesCustomUiColor(settings.Theme))
        {
            // 自定义主题继续使用用户选定的颜色和原有强度。
            var accent = AppState.UiColorService.BaseColor;
            _highlightBrush.Color = Color.FromArgb(0x66, accent.R, accent.G, accent.B);
            return;
        }

        // 标准浅色/深色主题保持灰阶，只把原有选中亮度适度加深。
        var dark = string.Equals(
            UiColorService.ResolveEffectiveTheme(settings.Theme, settings.UiColor),
            "Dark",
            StringComparison.OrdinalIgnoreCase);
        _highlightBrush.Color = dark
            ? Color.FromArgb(0x78, 90, 90, 90)
            : Color.FromArgb(0x78, 210, 210, 210);
    }

    /// <summary>鼠标右键也在 PointerReleased 里立刻弹过菜单，RightTapped 只留给触屏/手写笔兜底；
    /// 这是压掉「同一次右键又走一遍 RightTapped」的时间窗（毫秒）。</summary>
    private const long ContextMenuSuppressMs = 600;

    /// <summary>上一次由指针事件直接弹出右键菜单的时间（TickCount64）。</summary>
    private long _contextMenuShownAt;

    private LegacyAccountRow? _checkboxDragAnchor;
    private bool _checkboxDragActive;
    private bool _checkboxDragSelectValue;
    private uint _checkboxDragPointerId;
    private LegacyAccountRow? _rightPressedRow;
    private uint _rightPressedPointerId;
    private readonly HashSet<string> _vacPlaytimeQueriesInFlight =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _cooldownRefreshOperations =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cooldownRefreshGate = new();

    /// <summary>
    /// 列表上的指针按下：左键、右键一视同仁，都把那行切成高亮（不滚动列表），
    /// 这样右键也能「选中」行，和左键行为一致。
    /// </summary>
    private void LegacyAccountList_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(LegacyAccountList);
        var props = point.Properties;
        if (!props.IsLeftButtonPressed && !props.IsRightButtonPressed)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        var rootPosition = e.GetCurrentPoint(null).Position;

        if (props.IsLeftButtonPressed &&
            TryResolveCheckboxColumnRow(rootPosition, source, out var checkboxRow))
        {
            BeginCheckboxDrag(checkboxRow, e);
            e.Handled = true;
            return;
        }

        // 勾选复选框时只做勾选，不切高亮（用户要求）。
        if (IsCheckBoxClick(source))
        {
            return;
        }

        var row = ResolveRowAt(rootPosition, source);
        if (row is not null)
        {
            if (props.IsRightButtonPressed)
            {
                _rightPressedRow = row;
                _rightPressedPointerId = e.Pointer.PointerId;
            }

            HighlightRow(row, scrollToTop: false);
        }
    }

    private bool TryResolveCheckboxColumnRow(
        Windows.Foundation.Point rootPosition,
        DependencyObject? source,
        out LegacyAccountRow row)
    {
        row = null!;
        if (!string.Equals(FindColumnTagAt(rootPosition), "checkbox", StringComparison.Ordinal))
        {
            return false;
        }

        var resolved = ResolveRowAt(rootPosition, source);
        if (resolved is null)
        {
            return false;
        }

        row = resolved;
        return true;
    }

    private void BeginCheckboxDrag(LegacyAccountRow row, PointerRoutedEventArgs e)
    {
        _checkboxDragAnchor = row;
        _checkboxDragActive = true;
        _checkboxDragSelectValue = !row.IsChecked;
        _checkboxDragPointerId = e.Pointer.PointerId;
        LegacyAccountList.AddHandler(
            UIElement.PointerMovedEvent,
            _legacyAccountListPointerMovedHandler,
            handledEventsToo: true);
        LegacyAccountList.CapturePointer(e.Pointer);
        ApplyCheckboxDragRange(row);
    }

    private void ApplyCheckboxDragRange(LegacyAccountRow row)
    {
        if (!_checkboxDragActive || _checkboxDragAnchor is null)
        {
            return;
        }

        var startIndex = Rows.IndexOf(_checkboxDragAnchor);
        var endIndex = Rows.IndexOf(row);
        if (startIndex < 0 || endIndex < 0)
        {
            return;
        }

        var first = Math.Min(startIndex, endIndex);
        var last = Math.Max(startIndex, endIndex);
        for (var index = first; index <= last; index++)
        {
            Rows[index].IsChecked = _checkboxDragSelectValue;
        }

    }

    private void EndCheckboxDrag()
    {
        if (!_checkboxDragActive)
        {
            return;
        }

        _checkboxDragActive = false;
        _checkboxDragAnchor = null;
        LegacyAccountList.RemoveHandler(
            UIElement.PointerMovedEvent,
            _legacyAccountListPointerMovedHandler);
        LegacyAccountList.ReleasePointerCaptures();
        UpdateBatchButtonsState();
    }

    private void LegacyAccountRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LegacyAccountRow row)
        {
            row.IsPointerOver = true;
        }
    }

    private void LegacyAccountRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LegacyAccountRow row)
        {
            row.IsPointerOver = false;
        }
    }

    private void LegacyAccountList_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_checkboxDragActive || e.Pointer.PointerId != _checkboxDragPointerId)
        {
            return;
        }

        var point = e.GetCurrentPoint(LegacyAccountList);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndCheckboxDrag();
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        var rootPosition = e.GetCurrentPoint(null).Position;
        if (TryResolveCheckboxColumnRow(rootPosition, source, out var row))
        {
            ApplyCheckboxDragRange(row);
            e.Handled = true;
        }
    }

    private void LegacyAccountList_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_checkboxDragActive && e.Pointer.PointerId == _checkboxDragPointerId)
        {
            EndCheckboxDrag();
            e.Handled = true;
        }

        if (e.Pointer.PointerId == _rightPressedPointerId)
        {
            _rightPressedRow = null;
            _rightPressedPointerId = 0;
        }
    }

    private void LegacyAccountList_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_checkboxDragActive && e.Pointer.PointerId == _checkboxDragPointerId)
        {
            EndCheckboxDrag();
        }

        if (e.Pointer.PointerId == _rightPressedPointerId)
        {
            _rightPressedRow = null;
            _rightPressedPointerId = 0;
        }
    }

    /// <summary>
    /// 右键松开：立刻弹出该列对应的菜单。
    /// 不用等 RightTapped —— 框架要等手势判定，实测比松开晚约 110 ms，右键就「慢半拍」。
    /// </summary>
    private void LegacyAccountList_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(LegacyAccountList);
        if (_checkboxDragActive && e.Pointer.PointerId == _checkboxDragPointerId)
        {
            var dragSource = e.OriginalSource as DependencyObject;
            var dragPosition = e.GetCurrentPoint(null).Position;
            if (TryResolveCheckboxColumnRow(dragPosition, dragSource, out var dragRow))
            {
                ApplyCheckboxDragRange(dragRow);
            }

            EndCheckboxDrag();
            e.Handled = true;
            return;
        }

        if (point.Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (source is not FrameworkElement element)
        {
            return;
        }

        // 命中测试的坐标是根元素坐标系（窗口内坐标），不是列表自己的坐标。
        var rootPosition = e.GetCurrentPoint(null).Position;
        // 以“松开时实际命中的行”为准。按下与松开之间如果列表滚动、行复用或指针
        // 轻微位移，旧实现会优先使用按下时缓存的行，表现为偶尔对错账号/弹错列。
        var row = ResolveRowAt(rootPosition, source);
        if (row is null &&
            e.Pointer.PointerId == _rightPressedPointerId &&
            _rightPressedRow is not null &&
            IsPointInsideRow(_rightPressedRow, rootPosition))
        {
            row = _rightPressedRow;
        }

        _rightPressedRow = null;
        _rightPressedPointerId = 0;
        if (row is null)
        {
            return;
        }

        var column = ResolveColumnAt(rootPosition, source, row);
        if (column is null)
        {
            return;   // 这一列没有菜单：既不弹，也不吃掉事件，交给后面的 RightTapped 兜底逻辑
        }

        // 先把时间戳打上：框架的 RightTapped 有时会跟这次「松开」挤在同一毫秒里到，
        // 不压掉就会连开两个菜单（前一个被后一个挤掉，白闪一下）。
        _contextMenuShownAt = Environment.TickCount64;

        // 关键：不要在这次「松开」的事件里直接 ShowAt —— 弹层会在同一次按键抬起里被当成外部点击，
        // 刚开就关。排到本轮输入处理之后（同一帧，实测十几毫秒）再弹，既跟手又稳。
        // 位置是相对锚点元素的：ShowAt 的 Position 参数用的是锚点坐标系。
        var position = e.GetCurrentPoint(element).Position;
        _dispatcherQueue.TryEnqueue(() => ShowColumnMenu(column, row, element, position));
        e.Handled = true;
    }

    /// <summary>
    /// 定位点的是哪一行：先顺着事件源往上找；行与行之间的空隙、行内上下留白这些地方，
    /// 事件源是行的容器而不是行里的控件，就再按坐标做一次命中测试。
    /// </summary>
    private LegacyAccountRow? ResolveRowAt(Windows.Foundation.Point rootPosition, DependencyObject? source)
    {
        if (FindRowFromSource(source) is { } fromSource)
        {
            return fromSource;
        }

        foreach (var hit in VisualTreeHelper.FindElementsInHostCoordinates(rootPosition, LegacyAccountList))
        {
            if (hit is FrameworkElement { DataContext: LegacyAccountRow row })
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>
    /// 定位点的是哪一列：先顺着事件源往上找（点中的就是单元格文本时最准）。
    /// 行与行之间的空隙、行内上下留白命中的是行容器、拿不到列，这时改到「这一行的中间高度」
    /// 那条线上按 x 命中 —— 行的中间一定有单元格，列就定得下来，于是空隙处点右键也能弹出对应列的菜单。
    /// </summary>
    private string? ResolveColumnAt(Windows.Foundation.Point rootPosition, DependencyObject? source, LegacyAccountRow row)
    {
        if (FindColumnTag(source) is { } fromSource)
        {
            return fromSource;
        }

        if (FindRowElement(row) is { } rowElement)
        {
            var top = rowElement.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            var midLine = new Windows.Foundation.Point(rootPosition.X, top.Y + rowElement.ActualHeight / 2);
            if (FindColumnTagAt(midLine) is { } fromMidLine)
            {
                return fromMidLine;
            }
        }

        return FindColumnTagAt(rootPosition);
    }

    /// <summary>
    /// 按坐标在列表里命中一次，找出该点下面带列标记的单元格。
    /// 注意：坐标是根元素坐标系（窗口内坐标）——实测传列表自己的坐标会命中不到任何元素。
    /// </summary>
    private string? FindColumnTagAt(Windows.Foundation.Point rootPosition)
    {
        foreach (var hit in VisualTreeHelper.FindElementsInHostCoordinates(rootPosition, LegacyAccountList))
        {
            if (FindColumnTag(hit) is { } fromHit)
            {
                return fromHit;
            }
        }

        return null;
    }

    /// <summary>取这一行在列表里的容器（列表虚拟化，没滚到的行没有容器）。</summary>
    private FrameworkElement? FindRowElement(LegacyAccountRow row)
    {
        var index = Rows.IndexOf(row);
        return index >= 0 ? LegacyAccountList.ContainerFromIndex(index) as FrameworkElement : null;
    }

    private bool IsPointInsideRow(LegacyAccountRow row, Windows.Foundation.Point rootPosition)
    {
        if (FindRowElement(row) is not { } element)
        {
            return false;
        }

        var topLeft = element
            .TransformToVisual(null)
            .TransformPoint(new Windows.Foundation.Point(0, 0));
        return rootPosition.X >= topLeft.X &&
            rootPosition.X <= topLeft.X + element.ActualWidth &&
            rootPosition.Y >= topLeft.Y &&
            rootPosition.Y <= topLeft.Y + element.ActualHeight;
    }

    /// <summary>从被点元素往上找最近的列标记（XAML 里给各列 TextBlock 的 Tag 标了列名）。</summary>
    private static string? FindColumnTag(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is FrameworkElement { Tag: string tag })
            {
                return tag;
            }

            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 按列弹右键菜单：账号列 = 登录 / 查询VAC；备注列 = 清空备注 / 自定义备注；冷却时间列 = 预设时长 / 自定义。
    /// 返回 true 表示这一列有菜单（调用方据此决定要不要吃掉这次右键事件）。
    /// </summary>
    private bool ShowColumnMenu(string? column, LegacyAccountRow row, FrameworkElement element, Windows.Foundation.Point position)
    {
        var flyout = new MenuFlyout();

        switch (column)
        {
            case "account":
                _contextAccount = row.Item;
                _contextAccountIndexText = row.IndexText;

                // 与备注列右键完全同一套菜单样式：MenuFlyout + 带图标的菜单项。
                var login = new MenuFlyoutItem
                {
                    Text = Loc.T("WhiteAccounts_Btn_Login"),
                    Icon = new FontIcon { Glyph = "\uE8D4" }
                };
                login.Click += LegacyRowLogin_Click;
                flyout.Items.Add(login);

                var queryVac = new MenuFlyoutItem
                {
                    Text = Loc.T("Legacy_Btn_QueryVac"),
                    Icon = new FontIcon { Glyph = "\uE9D9" }
                };
                queryVac.Click += LegacyRowQueryVac_Click;
                flyout.Items.Add(queryVac);
                break;

            case "note":
                AddNoteMenuItems(flyout, row);
                break;

            case "cooldownEnd":
                AddCooldownMenuItems(flyout, row);
                break;

            default:
                return false;
        }

        if (flyout.Items.Count == 0)
        {
            return false;
        }

        flyout.ShowAt(element, new FlyoutShowOptions { Position = position });
        return true;
    }


    /// <summary>被点中的是不是行前面那个勾选框。</summary>
    private static bool IsCheckBoxClick(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is CheckBox)
            {
                return true;
            }

            if (current is FrameworkElement { DataContext: LegacyAccountRow })
            {
                return false;   // 已经走到行本身还没遇到勾选框 → 不是勾选框上的点击
            }

            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>从被点中的元素往上找它所属的行（子控件也带同一个 DataContext）。</summary>
    private static LegacyAccountRow? FindRowFromSource(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: LegacyAccountRow row })
            {
                return row;
            }

            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch
            {
                // 非可视元素（例如文本内联）没有父级：就此结束。
                return null;
            }
        }

        return null;
    }

    /// <summary>把高亮切到指定行（其余行取消）；默认不改变当前滚动位置。</summary>
    private void HighlightRow(LegacyAccountRow row, bool scrollToTop = false)
    {
        foreach (var item in Rows)
        {
            item.HighlightBrush = ReferenceEquals(item, row) ? _highlightBrush : null;
        }

        _highlightedRow = row;

        if (scrollToTop && LegacyAccountList is not null)
        {
            LegacyAccountList.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        }
    }

    /// <summary>把目标行滚到可视区第 5 行；靠近顶部或底部时按实际可滚动范围收敛。</summary>
    private void ScrollListRowToFifth<T>(ListView listView, IList<T> rows, T row)
    {
        var index = rows.IndexOf(row);
        if (index < 0)
        {
            return;
        }

        var scrollViewer = FindDescendant<ScrollViewer>(listView);
        if (scrollViewer is null)
        {
            listView.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
            return;
        }

        // 先把目标行真实生成出来，再按该行实际高度计算“位于可视区第 5 行”的偏移。
        // 不能用 ExtentHeight / 行数估算：虚拟化列表会产生误差，滚动越远偶尔偏得越多。
        listView.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
        listView.UpdateLayout();
        if (listView.ContainerFromItem(row) is FrameworkElement container &&
            container.ActualHeight > 0)
        {
            var topInViewport = container
                .TransformToVisual(scrollViewer)
                .TransformPoint(new Windows.Foundation.Point(0, 0))
                .Y;
            var targetOffset = Math.Max(
                0,
                scrollViewer.VerticalOffset + topInViewport - container.ActualHeight * 4);
            var maxOffset = Math.Max(0, scrollViewer.ExtentHeight - scrollViewer.ViewportHeight);
            scrollViewer.ChangeView(
                null,
                Math.Min(targetOffset, maxOffset),
                null,
                disableAnimation: false);
            return;
        }

        var estimatedRowHeight = rows.Count > 0 ? scrollViewer.ExtentHeight / rows.Count : 0;
        var fallbackOffset = estimatedRowHeight > 0
            ? Math.Max(0, (index - 4) * estimatedRowHeight)
            : 0;
        scrollViewer.ChangeView(null, fallbackOffset, null, disableAnimation: false);
    }

    private void FocusRowForAccount(SteamAccountHistoryItem account)
    {
        if (LegacyAccountList is null || Rows.Count == 0)
        {
            return;
        }

        var row = Rows.FirstOrDefault(item =>
            (!string.IsNullOrWhiteSpace(account.AccountName) &&
             string.Equals(item.Item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(account.SteamId) &&
             string.Equals(item.Item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase)));

        if (row is null)
        {
            return;
        }

        HighlightRow(row, scrollToTop: false);
    }

    private List<SteamAccountHistoryItem> CheckedAccounts() =>
        Rows.Where(row => row.IsChecked).Select(row => row.Item).ToList();

    // ---------- 账号管理标签 ----------

    private void LegacyRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in Rows)
        {
            row.IsChecked = false;
        }

        AppState.ReloadWhiteAccounts();
        RebuildRows();
        AppState.ShowStatus(Loc.Tf("Legacy_Status_Refreshed_Format", Rows.Count), InfoBarSeverity.Success);
    }

    private void LegacySelectAllButton_Click(object sender, RoutedEventArgs e) => ToggleSelectAll();


    private void ToggleSelectAll()
    {
        var select = Rows.Any(row => !row.IsChecked);
        foreach (var row in Rows)
        {
            row.IsChecked = select;
        }

        UpdateBatchButtonsState();
    }

    private void LegacyExportButton_Click(object sender, RoutedEventArgs e)
    {
        var accounts = CheckedAccounts();
        if (accounts.Count == 0)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        // 老版的导出格式：每行「账号----密码」。
        var text = string.Join(Environment.NewLine, accounts.Select(a => $"{a.AccountName}----{a.Password}"));
        CopyToClipboard(text);
        AppState.ShowStatus(Loc.Tf("Legacy_Status_Exported_Format", accounts.Count), InfoBarSeverity.Success);
    }

    private async void LegacyAddButton_Click(object sender, RoutedEventArgs e)
    {
        var text = await ShowAddAccountDialogAsync();
        if (text is null)
        {
            return;
        }

        var selectedGroupId = _addAccountSelectedGroupId;
        var parsed = WhiteAccountLineParser.Parse(text, allowMissingPassword: true);
        var entries = parsed.Select(entry => new SteamAccountHistoryItem
        {
            AccountName = entry.AccountName,
            Password = entry.Password,
            SharedSecret = entry.SharedSecret,
            Email = entry.Email,
            EmailPassword = entry.EmailPassword,
            IsWhiteAccount = true,
            LastLoginAt = DateTimeOffset.Now,
            GroupIds = string.IsNullOrWhiteSpace(selectedGroupId)
                ? []
                : [selectedGroupId]
        }).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        var added = AppState.WhiteAccountService.ImportWhiteAccounts(entries);
        AppState.ReloadWhiteAccounts();
        RebuildRows();
        AppState.ShowStatus(Loc.Tf("Legacy_Status_Imported_Format", added), InfoBarSeverity.Success);
    }

    private async Task<string?> ShowAddAccountDialogAsync()
    {
        if (_addAccountDialogCompletion is not null)
        {
            return null;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _addAccountDialogCompletion = completion;
        PopulateAddAccountGroupOptions();
        LegacyAddAccountTextBox.Text = string.Empty;
        LegacyAddAccountDialogOverlay.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
        {
            LegacyAddAccountDialogOverlay.Focus(FocusState.Programmatic);
            LegacyAddAccountTextBox.Focus(FocusState.Programmatic);
        });

        try
        {
            return await completion.Task ? LegacyAddAccountTextBox.Text : null;
        }
        finally
        {
            LegacyAddAccountDialogOverlay.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(_addAccountDialogCompletion, completion))
            {
                _addAccountDialogCompletion = null;
            }
        }
    }

    private void PopulateAddAccountGroupOptions(string? preferredGroupId = null)
    {
        LoadLegacyGroups();
        LegacyAddAccountGroupFlyout.Items.Clear();
        AddItem(Loc.T("History_Group_Filter_Ungrouped"), string.Empty);
        foreach (var group in _legacyGroups)
        {
            AddItem(group.Name, group.Id);
        }

        var selectedGroup = _legacyGroups.FirstOrDefault(group =>
            string.Equals(group.Id, preferredGroupId, StringComparison.Ordinal));
        SetAddAccountGroupSelection(
            selectedGroup?.Id ?? string.Empty,
            selectedGroup?.Name ?? Loc.T("History_Group_Filter_Ungrouped"));
        return;

        void AddItem(string text, string groupId)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Tag = groupId
            };
            item.Click += (_, _) => SetAddAccountGroupSelection(groupId, text);
            LegacyAddAccountGroupFlyout.Items.Add(item);
        }
    }

    private void SetAddAccountGroupSelection(string groupId, string name)
    {
        _addAccountSelectedGroupId = groupId;
        LegacyAddAccountGroupText.Text =
            string.IsNullOrWhiteSpace(name)
                ? Loc.T("History_Group_Filter_Ungrouped")
                : name;
    }

    private async void LegacyAddAccountManageGroupsButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedGroupId = _addAccountSelectedGroupId;
        await ManageLegacyGroupsAsync();
        PopulateAddAccountGroupOptions(selectedGroupId);
    }

    private void LegacyAddAccountDialogConfirm_Click(object sender, RoutedEventArgs e) =>
        _addAccountDialogCompletion?.TrySetResult(true);

    private void LegacyAddAccountDialogCancel_Click(object sender, RoutedEventArgs e) =>
        _addAccountDialogCompletion?.TrySetResult(false);

    private void LegacyAddAccountDialogOverlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape)
        {
            return;
        }

        e.Handled = true;
        _addAccountDialogCompletion?.TrySetResult(false);
    }

    /// <summary>
    /// 「一键查询」：对勾选的账号逐个优先复用令牌，没有可用令牌才走「账号 + 密码登录 Steam」，
    /// 再读冷却/VAC；结果与登录成功后拿到的令牌一并写回账号，刷新表格。需要 Steam Guard 会弹验证码框。
    /// </summary>
    private async void LegacyBatchQueryButton_Click(object sender, RoutedEventArgs e)
    {
        var accounts = CheckedAccounts();
        if (accounts.Count == 0)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        var cancellationToken = AppState.BeginBusyOperation();
        var succeeded = 0;
        var failed = 0;
        var loginThrottled = false;
        var successfulSteamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            for (var i = 0; i < accounts.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var account = accounts[i];
                if (string.IsNullOrWhiteSpace(account.Password) &&
                    string.IsNullOrWhiteSpace(account.EyaToken))
                {
                    failed++;
                    continue;
                }

                // 进度计数（如 1/61）始终跟在状态栏最前面：查询过程自己的提示会覆盖状态栏，
                // 这里把计数拼在每条提示前，避免用户看不出进行到第几个。
                var position = i + 1;
                var total = accounts.Count;
                AppState.ShowStatus(
                    Loc.Tf("Legacy_Status_BatchQuerying_Format", position, total),
                    InfoBarSeverity.Informational);

                try
                {
                    var progress = new Progress<string>(message =>
                        AppState.ShowStatus(
                            Loc.Tf("Legacy_Status_BatchProgress_Format", position, total, message),
                            InfoBarSeverity.Informational));
                    var result = await AppState.AccountValidationService.QueryAsync(
                        account.AccountName,
                        account.Password,
                        account.EyaToken,
                        (prompt, token) => PromptGuardCodeAsync(prompt, token, account),
                        progress,
                        cancellationToken);

                    SaveValidationResult(account, result);
                    if (!string.IsNullOrWhiteSpace(result.SteamId))
                    {
                        successfulSteamIds.Add(result.SteamId);
                    }
                    succeeded++;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SteamCredentialsAuthException ex) when (ex.EResult == 87)
                {
                    failed++;
                    loginThrottled = true;
                    AppLog.Warn($"一键查询被 Steam 限流：{account.AccountName}，{ex.Message}");
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    AppLog.Warn($"一键查询失败（{account.AccountName}）：{ex.Message}");
                }
            }

            if (successfulSteamIds.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                AppState.ShowStatus(
                    Loc.T("History_Status_ProfileSyncing"),
                    InfoBarSeverity.Informational);
                try
                {
                    await AppState.WhiteAccountService.RefreshProfilesAsync(successfulSteamIds);
                }
                catch (Exception ex)
                {
                    // 资料同步失败不影响已经确认的冷却/VAC 结果。
                    AppLog.Warn($"一键查询后同步 Steam 资料失败：{ex.Message}");
                }
            }
        }
        finally
        {
            AppState.EndBusyOperation();
        }

        AppState.ReloadWhiteAccounts();
        RebuildRows();

        // 结束提示同样带进度（如 61/61），一眼能看出整轮跑完了。
        var doneText = loginThrottled
            ? Loc.T("Creds_Error_LoginThrottled")
            : Loc.Tf("Legacy_Status_BatchDone_Format", succeeded, failed);
        AppState.ShowStatus(
            Loc.Tf("Legacy_Status_BatchProgress_Format", accounts.Count, accounts.Count, doneText),
            failed == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private async void LegacyBatchNoteButton_Click(object sender, RoutedEventArgs e)
    {
        var accounts = CheckedAccounts();
        if (accounts.Count == 0)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var box = new TextBox { IsSpellCheckEnabled = false };
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T("Legacy_Dialog_Note_Title"),
            Content = box,
            PrimaryButtonText = Loc.T("Common_Confirm"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var note = box.Text?.Trim();
        foreach (var account in accounts)
        {
            AppState.WhiteAccountService.SetNote(account, note);
        }

        AppState.ReloadWhiteAccounts();
        RebuildRows();
        AppState.ShowStatus(Loc.Tf("Legacy_Status_NoteSaved_Format", accounts.Count), InfoBarSeverity.Success);
    }

    private async void LegacyDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var accounts = CheckedAccounts();
        if (accounts.Count == 0)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T("Legacy_Btn_Delete"),
            Content = Loc.Tf("Legacy_Dialog_Delete_Format", accounts.Count),
            PrimaryButtonText = Loc.T("Common_Confirm"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var removed = AppState.WhiteAccountService.DeleteAccounts(accounts);
        AppState.ReloadWhiteAccounts();
        RebuildRows();
        AppState.ShowStatus(Loc.Tf("Legacy_Status_Deleted_Format", removed), InfoBarSeverity.Success);
    }

    // ---------- 右键行：账号 + 密码登录 ----------

    /// <summary>右键点中的那一行（菜单项点击时用它取账号）。</summary>
    private SteamAccountHistoryItem? _contextAccount;

    private string? _contextAccountIndexText;

    /// <summary>触屏/手写笔的右键手势兜底（鼠标右键已经在 PointerReleased 里弹过了）。</summary>
    private void LegacyAccountRow_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not LegacyAccountRow row)
        {
            return;
        }

        if (Environment.TickCount64 - _contextMenuShownAt < ContextMenuSuppressMs)
        {
            e.Handled = true;
            return;
        }

        if (ShowColumnMenu("account", row, element, e.GetPosition(element)))
        {
            _contextMenuShownAt = Environment.TickCount64;
            e.Handled = true;
        }
    }


    // ---------- 右键：备注列 / 冷却（可用时间）列 / 其他列 —— 照旧版 Qt 版的右键菜单 ----------

    /// <summary>
    /// 旧版右键菜单对应关系：备注列 = 清空备注 / 自定义备注（弹窗，可选历史备注）；
    /// 可用时间列 = 立即可用 / 20 小时 / 7 天 / 31 天 / 181 天 / 自定义天+小时。
    /// 新数据模型里冷却存的是「剩余秒数」，所以这里改的是剩余时长（效果与旧版设置可用时间一致）。
    /// </summary>
    private void LegacyAccountCell_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string column } element ||
            element.DataContext is not LegacyAccountRow row)
        {
            return;
        }

        if (Environment.TickCount64 - _contextMenuShownAt < ContextMenuSuppressMs)
        {
            e.Handled = true;
            return;
        }

        if (ShowColumnMenu(column, row, element, e.GetPosition(element)))
        {
            _contextMenuShownAt = Environment.TickCount64;
            e.Handled = true;
        }
    }


    private void AddNoteMenuItems(MenuFlyout flyout, LegacyAccountRow row)
    {
        var clear = new MenuFlyoutItem
        {
            Text = Loc.T("Legacy_Menu_ClearNote"),
            Icon = new FontIcon { Glyph = "\uE75C" }
        };
        clear.Click += (_, _) => ApplyNote(row, null);
        flyout.Items.Add(clear);

        flyout.Items.Add(new MenuFlyoutSeparator());

        var custom = new MenuFlyoutItem
        {
            Text = Loc.T("Legacy_Menu_CustomNote"),
            Icon = new FontIcon { Glyph = "\uE70F" }
        };
        custom.Click += async (_, _) => await PromptCustomNoteAsync(row);
        flyout.Items.Add(custom);
    }

    private void AddCooldownMenuItems(MenuFlyout flyout, LegacyAccountRow row)
    {
        // 旧版对已标记 VAC 的账号不给改可用时间。
        if (row.Item.GcVacBanned == true)
        {
            var blocked = new MenuFlyoutItem
            {
                Text = Loc.T("Legacy_Status_VacNoEdit"),
                IsEnabled = false
            };
            flyout.Items.Add(blocked);
            return;
        }

        void Add(string key, string glyph, uint seconds)
        {
            var item = new MenuFlyoutItem
            {
                Text = Loc.T(key),
                Icon = new FontIcon { Glyph = glyph }
            };
            item.Click += (_, _) => ApplyCooldown(row, seconds);
            flyout.Items.Add(item);
        }

        Add("Legacy_Menu_AvailableNow", "\uE73E", 0);
        flyout.Items.Add(new MenuFlyoutSeparator());
        Add("Legacy_Menu_Cooldown20h", "\uE823", 20 * 3600);
        Add("Legacy_Menu_Cooldown7d", "\uE823", 7 * 24 * 3600);
        Add("Legacy_Menu_Cooldown31d", "\uE823", 31 * 24 * 3600);
        Add("Legacy_Menu_Cooldown181d", "\uE823", 181 * 24 * 3600);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var custom = new MenuFlyoutItem
        {
            Text = Loc.T("Legacy_Menu_CustomCooldown"),
            Icon = new FontIcon { Glyph = "\uE916" }
        };
        custom.Click += async (_, _) => await PromptCustomCooldownAsync(row);
        flyout.Items.Add(custom);
    }

    private void ApplyNote(LegacyAccountRow row, string? note)
    {
        var account = row.Item;
        var normalized = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        AppState.WhiteAccountService.SetNote(account, normalized);
        account.Note = normalized;
        row.RefreshStateFromItem();
    }

    private async Task PromptCustomNoteAsync(LegacyAccountRow row)
    {
        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        // 旧版的「自定义备注」弹窗里能直接挑之前用过的备注。
        var history = AppState.WhiteAccounts
            .Select(account => account.Note?.Trim())
            .Where(note => !string.IsNullOrEmpty(note))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(note => note, StringComparer.Ordinal)
            .ToList();

        var box = new TextBox
        {
            Text = row.Item.Note ?? string.Empty,
            IsSpellCheckEnabled = false,
            Header = new TextBlock
            {
                Text = Loc.T("Legacy_Dialog_Note_Header"),
                Foreground = FormatHelper.GetPrimaryTextBrush()
            }
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(box);

        if (history.Count > 0)
        {
            var list = new ListView
            {
                MaxHeight = 160,
                SelectionMode = ListViewSelectionMode.Single
            };
            foreach (var note in history)
            {
                list.Items.Add(new TextBlock { Text = note, TextTrimming = TextTrimming.CharacterEllipsis });
            }

            // 点历史备注即填进输入框，可直接确定。
            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedItem is TextBlock { Text: { } picked })
                {
                    box.Text = picked;
                }
            };

            content.Children.Add(new TextBlock
            {
                Text = Loc.T("Legacy_Dialog_Note_Saved"),
                Style = (Style)Application.Current.Resources["FieldLabelTextStyle"]
            });
            content.Children.Add(list);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T("Legacy_Dialog_CustomNote_Title"),
            Content = content,
            PrimaryButtonText = Loc.T("Common_Confirm"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        ApplyNote(row, box.Text?.Trim());
    }

    private void ApplyCooldown(LegacyAccountRow row, uint seconds)
    {
        var account = row.Item;
        var updatedAt = AppState.WhiteAccountService.SetCooldownManually(
            account.AccountName,
            account.SteamId,
            seconds) ?? DateTimeOffset.Now;
        ApplyCooldownToAccount(account, seconds, updatedAt);

        // 表格排序读取 AppState.WhiteAccounts，而不是重新读 JSON；这里同步后台内存对象，
        // 保证不点刷新也能立即按新状态重排。
        var stateItem = AppState.WhiteAccounts.FirstOrDefault(candidate =>
            (!string.IsNullOrWhiteSpace(account.SteamId) &&
             string.Equals(candidate.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(account.AccountName) &&
             string.Equals(
                 candidate.AccountName,
                 account.AccountName,
                 StringComparison.OrdinalIgnoreCase)));
        if (stateItem is not null && !ReferenceEquals(stateItem, account))
        {
            ApplyCooldownToAccount(stateItem, seconds, updatedAt);
        }

        // 冷却会参与“状态”及二级游戏时间排序；只重建表格视图，不重新加载 JSON。
        ReapplyCurrentTableSort(account);
        QueueCs2PlaytimeQueryAfterCooldown(account);
    }

    private static void ApplyCooldownToAccount(
        SteamAccountHistoryItem account,
        uint seconds,
        DateTimeOffset updatedAt)
    {
        account.CooldownSeconds = seconds;
        account.CooldownReason = null;
        account.CsStatusUpdatedAt = updatedAt;
        account.BanExpiresAt = seconds == 0 ? null : updatedAt.AddSeconds(seconds);
        account.AccountQueryBanChecked = true;
    }

    /// <summary>数据变更后重新执行当前一级、二级排序，并把高亮恢复到同一账号。</summary>
    private void ReapplyCurrentTableSort(SteamAccountHistoryItem account)
    {
        var checkedKeys = Rows
            .Where(row => row.IsChecked)
            .Select(row => AccountHistoryService.GetAccountKey(row.Item))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        RebuildRows(highlightFirst: false);
        foreach (var row in Rows)
        {
            row.IsChecked = checkedKeys.Contains(AccountHistoryService.GetAccountKey(row.Item));
        }

        RefreshAccountQueryRows();
        FocusRowForAccount(account);
        UpdateBatchButtonsState();
        UpdateAccountManagementFooter();
    }

    private async Task PromptCustomCooldownAsync(LegacyAccountRow row)
    {
        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var remaining = TimeSpan.FromSeconds(row.Item.CooldownSeconds ?? 0);
        var days = new NumberBox
        {
            Header = Loc.T("Legacy_Dialog_Cooldown_Days"),
            Minimum = 0,
            Maximum = 3650,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Value = Math.Floor(remaining.TotalDays)
        };
        var hours = new NumberBox
        {
            Header = Loc.T("Legacy_Dialog_Cooldown_Hours"),
            Minimum = 0,
            Maximum = 23,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Value = remaining.Hours
        };

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(days);
        content.Children.Add(hours);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T("Legacy_Dialog_Cooldown_Title"),
            Content = content,
            PrimaryButtonText = Loc.T("Common_Confirm"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var totalDays = double.IsNaN(days.Value) ? 0 : days.Value;
        var totalHours = double.IsNaN(hours.Value) ? 0 : hours.Value;
        var seconds = (uint)Math.Max(0, Math.Round((totalDays * 24 + totalHours) * 3600));
        ApplyCooldown(row, seconds);
    }

    /// <summary>
    /// 双击账号 / 密码 / 其他三列：把该单元格的<b>真实内容</b>复制到剪贴板。
    /// 密码与邮箱列平时显示 ********，但复制的是真值 —— 否则复制没有意义。
    /// 状态栏只确认「复制了什么列」，不回显密码与邮箱明文。
    /// </summary>
    private void LegacyAccountCell_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string column } element ||
            element.DataContext is not LegacyAccountRow row)
        {
            return;
        }

        switch (column)
        {
            case "account":
                if (string.IsNullOrWhiteSpace(row.Item.AccountName))
                {
                    return;
                }

                CopyToClipboard(row.Item.AccountName);
                AppState.ShowStatus(
                    Loc.Tf("Legacy_Status_CopiedAccount_Format", row.Item.AccountName),
                    InfoBarSeverity.Success);
                break;

            case "password":
                if (string.IsNullOrWhiteSpace(row.Item.Password))
                {
                    return;
                }

                CopyToClipboard(row.Item.Password);
                AppState.ShowStatus(Loc.T("Legacy_Status_CopiedPassword"), InfoBarSeverity.Success);
                break;

            case "others":
                if (string.IsNullOrWhiteSpace(row.Others))
                {
                    return;
                }

                CopyToClipboard(row.Others);
                AppState.ShowStatus(Loc.T("Legacy_Status_CopiedOthers"), InfoBarSeverity.Success);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>右键弹窗里的「查询VAC」：优先复用令牌，没有可用令牌才用账号+密码登录 Steam 读冷却/VAC 页。</summary>
    private async void LegacyRowQueryVac_Click(object sender, RoutedEventArgs e)
    {
        if (_contextAccount is not { } account)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(account.Password) &&
            string.IsNullOrWhiteSpace(account.EyaToken))
        {
            AppState.ShowStatus(Loc.T("Creds_Error_PasswordRequired"), InfoBarSeverity.Error);
            return;
        }

        var cancellationToken = AppState.BeginBusyOperation();
        AppState.ShowStatus(Loc.Tf("Legacy_Status_VacQuerying_Format", 1, 1), InfoBarSeverity.Informational);
        var progress = new Progress<string>(message => AppState.ShowStatus(message, InfoBarSeverity.Informational));

        try
        {
            var result = await AppState.AccountValidationService.QueryAsync(
                account.AccountName,
                account.Password,
                account.EyaToken,
                (prompt, token) => PromptGuardCodeAsync(prompt, token, account),
                progress,
                cancellationToken);

            SaveValidationResult(account, result);
            QueueCs2PlaytimeQueryAfterVac(account, result.WebSession);
            if (!string.IsNullOrWhiteSpace(result.SteamId))
            {
                try
                {
                    await AppState.WhiteAccountService.RefreshProfilesAsync(new[] { result.SteamId });
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"VAC 查询后同步 Steam 资料失败：{ex.Message}");
                }
            }

            AppState.ReloadWhiteAccounts();
            RebuildRows(highlightFirst: false);
            FocusRowForAccount(account);
            AppState.ShowStatus(
                Loc.Tf("Legacy_Status_VacDoneOne_Format", account.AccountName, result.SummaryText),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("History_Status_LoginCanceled"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("查询 VAC 失败。", ex);
            AppState.ShowStatus(Loc.Tf("Legacy_Status_VacFailed_Format", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            AppState.EndBusyOperation();
        }
    }

    private static void SaveValidationResult(
        SteamAccountHistoryItem account,
        SteamAccountValidationResult result)
    {
        DateTimeOffset? tokenExpiresAt = null;
        if (!string.IsNullOrWhiteSpace(result.RefreshToken))
        {
            tokenExpiresAt = AppState.JwtTokenService.Inspect(result.RefreshToken).ExpiresAt;
            account.EyaToken = result.RefreshToken;
            account.TokenExpiresAt = tokenExpiresAt;
        }

        if (!string.IsNullOrWhiteSpace(result.SteamId))
        {
            account.SteamId = result.SteamId;
        }

        AppState.WhiteAccountService.SaveValidationStatus(
            account.AccountName,
            result.SteamId,
            result.CooldownSeconds ?? 0,
            result.VacBanned,
            result.RefreshToken,
            tokenExpiresAt);
    }

    private void QueueCs2PlaytimeQueryAfterVac(
        SteamAccountHistoryItem account,
        SteamWebSession? webSession)
    {
        if (string.IsNullOrWhiteSpace(account.SteamId) || webSession is null)
        {
            return;
        }

        var key = account.SteamId;
        if (!_vacPlaytimeQueriesInFlight.Add(key))
        {
            return;
        }

        _ = QueryCs2PlaytimeAfterVacAsync(account, key, webSession);
        AppLog.Info($"VAC 设置完成，已开始异步查询 CS2 游戏时间：{account.AccountName}");
    }

    private async Task QueryCs2PlaytimeAfterVacAsync(
        SteamAccountHistoryItem account,
        string queryKey,
        SteamWebSession webSession)
    {
        try
        {
            var hours = await AppState.AccountQueryService.QueryCs2PlaytimeAsync(
                webSession,
                account.SteamId,
                CancellationToken.None);
            if (!hours.HasValue)
            {
                AppLog.Warn($"VAC 设置后未获取到 CS2 游戏时间：{account.AccountName}");
                return;
            }

            var playtimeHours = hours.Value;
            ApplyCs2PlaytimeResult(account, playtimeHours, "VAC 设置后");
            ReapplyCurrentTableSort(account);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"VAC 设置后异步查询 CS2 游戏时间失败（{account.AccountName}）：{ex.Message}");
        }
        finally
        {
            _vacPlaytimeQueriesInFlight.Remove(queryKey);
        }
    }

    private void QueueCs2PlaytimeQueryAfterCooldown(SteamAccountHistoryItem account)
    {
        if (string.IsNullOrWhiteSpace(account.SteamId) ||
            (string.IsNullOrWhiteSpace(account.Password) &&
             string.IsNullOrWhiteSpace(account.EyaToken)))
        {
            return;
        }

        var key = string.IsNullOrWhiteSpace(account.SteamId)
            ? account.AccountName
            : account.SteamId;
        var cancellation = new CancellationTokenSource();
        lock (_cooldownRefreshGate)
        {
            if (_cooldownRefreshOperations.TryGetValue(key, out var previous))
            {
                // 同一账号连续选择多个菜单项时，以最后一次确认为准，确保每次都真正重新查询。
                previous.Cancel();
            }

            _cooldownRefreshOperations[key] = cancellation;
        }

        AppLog.Info($"冷却设置完成，已开始异步查询 CS2 游戏时间：{account.AccountName}");
        _ = QueryCs2PlaytimeAfterCooldownAsync(account, key, cancellation);
    }

    private async Task QueryCs2PlaytimeAfterCooldownAsync(
        SteamAccountHistoryItem account,
        string queryKey,
        CancellationTokenSource cancellation)
    {
        try
        {
            var result = await AppState.AccountQueryService.QueryCs2PlaytimeAndPersonaAsync(
                account,
                (prompt, token) => PromptGuardCodeAsync(prompt, token, account),
                cancellation.Token);

            if (result.Cs2PlaytimeHours is { } hours)
            {
                ApplyCs2PlaytimeResult(account, hours, "冷却设置后");
            }
            else
            {
                AppLog.Warn($"冷却设置后未获取到 CS2 游戏时间：{account.AccountName}");
            }

            if (!string.IsNullOrWhiteSpace(result.PersonaName))
            {
                ApplyPersonaNameResult(account, result.PersonaName, "冷却设置后");
            }
            else
            {
                AppLog.Warn($"冷却设置后未获取到 Steam 昵称：{account.AccountName}");
            }

            ReapplyCurrentTableSort(account);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 用户连续确认了新的冷却选项，上一轮结果直接丢弃。
        }
        catch (Exception ex)
        {
            AppLog.Warn($"冷却设置后异步查询 CS2 游戏时间/昵称失败（{account.AccountName}）：{ex.Message}");
        }
        finally
        {
            lock (_cooldownRefreshGate)
            {
                if (_cooldownRefreshOperations.TryGetValue(queryKey, out var current) &&
                    ReferenceEquals(current, cancellation))
                {
                    _cooldownRefreshOperations.Remove(queryKey);
                }
            }

            cancellation.Dispose();
        }
    }

    private void ApplyCs2PlaytimeResult(
        SteamAccountHistoryItem account,
        double playtimeHours,
        string operation)
    {
        if (!AppState.WhiteAccountService.SetCs2Playtime(
                account.AccountName,
                account.SteamId,
                playtimeHours))
        {
            AppLog.Warn($"{operation}保存 CS2 游戏时间失败：{account.AccountName}");
            return;
        }

        account.Cs2PlaytimeHours = playtimeHours;
        var stateItem = AppState.WhiteAccounts.FirstOrDefault(item =>
            string.Equals(item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (stateItem is not null)
        {
            stateItem.Cs2PlaytimeHours = playtimeHours;
        }

        var managementRow = Rows.FirstOrDefault(row =>
            string.Equals(row.Item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(row.Item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (managementRow is not null)
        {
            managementRow.Item.Cs2PlaytimeHours = playtimeHours;
            managementRow.RefreshCs2PlaytimeFromItem();
        }

        var queryRow = AccountQueryRows.FirstOrDefault(row =>
            string.Equals(row.Item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(row.Item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (queryRow is not null)
        {
            queryRow.Item.Cs2PlaytimeHours = playtimeHours;
            queryRow.RefreshCs2PlaytimeFromItem();
        }

        AppLog.Info(
            $"{operation}CS2 游戏时间已更新：{account.AccountName}，" +
            $"{FormatHelper.FormatCs2PlaytimeText(playtimeHours)}");
    }

    private void ApplyPersonaNameResult(
        SteamAccountHistoryItem account,
        string personaName,
        string operation)
    {
        var normalized = personaName.Trim();
        if (string.IsNullOrWhiteSpace(normalized) ||
            !AppState.WhiteAccountService.SetPersonaName(
                account.AccountName,
                account.SteamId,
                normalized))
        {
            AppLog.Warn($"{operation}保存 Steam 昵称失败：{account.AccountName}");
            return;
        }

        account.PersonaName = normalized;
        var stateItem = AppState.WhiteAccounts.FirstOrDefault(item =>
            string.Equals(item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (stateItem is not null)
        {
            stateItem.PersonaName = normalized;
        }

        var managementRow = Rows.FirstOrDefault(row =>
            string.Equals(row.Item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(row.Item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (managementRow is not null)
        {
            managementRow.Item.PersonaName = normalized;
            managementRow.RefreshPersonaNameFromItem();
        }

        var queryRow = AccountQueryRows.FirstOrDefault(row =>
            string.Equals(row.Item.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(row.Item.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        if (queryRow is not null)
        {
            queryRow.Item.PersonaName = normalized;
            queryRow.RefreshPersonaNameFromItem();
        }

        AppLog.Info($"{operation}Steam 昵称已更新：{account.AccountName} -> {normalized}");
        RefreshLastLoginAccountText();
    }

    /// <summary>需要 Steam Guard 时弹框要验证码（与历史页同一套交互，页面各自持有）。</summary>
    private async Task<string?> PromptGuardCodeAsync(SteamGuardPrompt prompt, CancellationToken cancellationToken, SteamAccountHistoryItem account)
    {
        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return null;
        }

        if (prompt.Type == SteamGuardType.DeviceCode && !string.IsNullOrWhiteSpace(account.SharedSecret))
        {
            var code = SteamTotp.GenerateAuthCode(account.SharedSecret);
            if (!string.IsNullOrEmpty(code))
            {
                return code;
            }
        }

        var isMobile = prompt.Type == SteamGuardType.DeviceCode;
        var box = new TextBox
        {
            PlaceholderText = Loc.T("Creds_Guard_CodePlaceholder"),
            IsSpellCheckEnabled = false
        };

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(prompt.AssociatedMessage)
                ? Loc.T(isMobile ? "Creds_Guard_MobileMessage" : "Creds_Guard_EmailMessage")
                : prompt.AssociatedMessage,
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(box);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T(isMobile ? "Creds_Guard_MobileTitle" : "Creds_Guard_EmailTitle"),
            Content = content,
            PrimaryButtonText = Loc.T("Common_Confirm"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };

        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return box.Text?.Trim();
    }

    private async void LegacyRowLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_contextAccount is not { } account)
        {
            return;
        }

        var contextIndexText = _contextAccountIndexText;

        if (string.IsNullOrWhiteSpace(account.AccountName))
        {
            AppState.ShowStatus(Loc.T("Creds_Error_AccountRequired"), InfoBarSeverity.Error);
            return;
        }

        if (string.IsNullOrWhiteSpace(account.Password))
        {
            AppState.ShowStatus(Loc.T("Creds_Error_PasswordRequired"), InfoBarSeverity.Error);
            return;
        }

        if (!await SteamPathCoordinator.EnsureResolvedAsync())
        {
            AppState.ShowStatus(Loc.T("SteamPath_Status_Required"), InfoBarSeverity.Warning);
            return;
        }

        var cancellationToken = AppState.BeginBusyOperation();
        AppState.ShowStatus(
            Loc.Tf("History_Status_LoggingIn_Format", account.AccountTitle),
            InfoBarSeverity.Informational);
        var progress = new Progress<string>(message =>
            AppState.ShowStatus(message, InfoBarSeverity.Informational));

        try
        {
            await Task.Run(
                () => AppState.LoginService.LoginWithPassword(
                    account.AccountName,
                    account.Password,
                    progress,
                    account.SteamId),
                cancellationToken);
            RecordLastLoginAccount(contextIndexText, account);
            AppState.ShowStatus(
                Loc.Tf("History_Status_LoginStarted_Format", account.AccountTitle, account.SteamId),
                InfoBarSeverity.Success);
            await RunConfiguredAccountManagementPostLoginActionsAsync(
                account,
                cancellationToken,
                progress);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("History_Status_LoginCanceled"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("账号密码登录失败。", ex);
            AppState.ShowStatus(
                Loc.Tf("History_Status_LoginFail_Format", ex.Message, AppLog.LogFilePath),
                InfoBarSeverity.Error);
        }
        finally
        {
            AppState.EndBusyOperation();
        }
    }

    private async Task RunConfiguredAccountManagementPostLoginActionsAsync(
        SteamAccountHistoryItem account,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        var settings = AppState.SettingsService.Load();
        if (!settings.Cs2ApplyLoadoutOnLogin && !settings.Cs2PersonalizeOnLogin)
        {
            return;
        }

        var credentials = await ResolvePersonalizationCredentialsAsync(
            account,
            progress,
            cancellationToken);
        if (credentials is null)
        {
            return;
        }

        if (settings.Cs2ApplyLoadoutOnLogin)
        {
            await RunAccountManagementPostLoginActionSafelyAsync(
                "一键装配",
                async () =>
                {
                    var preset = settings.Loadout;
                    if (preset.T.Count == 0 && preset.Ct.Count == 0)
                    {
                        AppState.ShowStatus(Loc.T("Login_Loadout_EmptyPreset"), InfoBarSeverity.Warning);
                        return;
                    }

                    AppState.ShowStatus(Loc.T("Login_Status_ApplyingLoadout"), InfoBarSeverity.Informational);
                    var result = await AppState.LoadoutService.ApplyPresetAsync(
                        preset,
                        credentials.Value.Token,
                        credentials.Value.SteamId,
                        cancellationToken);
                    if (result.IsSuccess)
                    {
                        AppState.ShowStatus(
                            Loc.Tf("Login_Status_LoadoutApplied_Format", result.Confirmed),
                            InfoBarSeverity.Success);
                        return;
                    }

                    var failures = string.Join("、", result.Failures.Take(6));
                    if (result.Failures.Count > 6)
                    {
                        failures += "…";
                    }
                    AppState.ShowStatus(
                        Loc.Tf(
                            "Login_Status_LoadoutPartial_Format",
                            result.Confirmed,
                            result.Requested,
                            failures),
                        InfoBarSeverity.Warning);
                },
                cancellationToken);
        }

        if (settings.Cs2PersonalizeOnLogin)
        {
            await RunAccountManagementPostLoginActionSafelyAsync(
                "一键个性化",
                () => RunAccountManagementPostLoginPersonalizationAsync(
                    account,
                    settings,
                    credentials.Value.Token,
                    credentials.Value.SteamId,
                    cancellationToken,
                    progress),
                cancellationToken);
        }
    }

    private async Task RunAccountManagementPostLoginPersonalizationAsync(
        SteamAccountHistoryItem account,
        AppSettings settings,
        string token,
        string steamId,
        CancellationToken cancellationToken,
        IProgress<string>? progress)
    {
        var personaName = settings.PersonaName;
        var avatarPath = AppState.SettingsService.PersonalizationAvatarPath;
        var hasName = !string.IsNullOrWhiteSpace(personaName);
        var hasRealName = !string.IsNullOrWhiteSpace(settings.ProfileRealName);
        var hasSummary = !string.IsNullOrWhiteSpace(settings.ProfileSummary);
        var hasAvatar = File.Exists(avatarPath);
        var clearAliases = settings.ClearAliasHistoryOnPersonalize;
        if (!hasName && !hasRealName && !hasSummary && !hasAvatar && !clearAliases)
        {
            AppState.ShowStatus(Loc.T("Login_Personalize_Empty"), InfoBarSeverity.Warning);
            return;
        }

        var result = await AppState.ProfileService.ApplyAsync(
            token,
            new SteamProfileApplyRequest(
                hasName ? personaName : null,
                hasRealName ? settings.ProfileRealName : null,
                hasSummary ? settings.ProfileSummary : null,
                hasAvatar ? avatarPath : null,
                clearAliases),
            progress,
            cancellationToken);
        if (result.NameApplied || result.AvatarApplied)
        {
            await ApplyPersonalizationProfileLocallyAsync(
                account,
                steamId,
                result.NameApplied ? personaName : null,
                result.AvatarApplied ? avatarPath : null);
        }

        if (result.IsFullSuccess)
        {
            AppState.ShowStatus(Loc.T("Login_Status_Personalized"), InfoBarSeverity.Success);
        }
        else if (result.NameAppliedDirectly && result.WebCommunityUnavailable)
        {
            AppState.ShowStatus(Loc.T("Login_Status_PersonalizeNameOnly"), InfoBarSeverity.Warning);
        }
        else
        {
            var failures = new List<string>();
            if (result.ProfileRequested && !result.ProfileApplied)
            {
                failures.Add(result.ProfileError ?? Loc.T("Profile_Error_Unknown"));
            }
            if (result.AvatarRequested && !result.AvatarApplied)
            {
                failures.Add(result.AvatarError ?? Loc.T("Profile_Error_Unknown"));
            }
            if (result.AliasClearRequested && !result.AliasesCleared)
            {
                failures.Add(result.AliasClearError ?? Loc.T("Profile_Error_Unknown"));
            }
            AppState.ShowStatus(
                Loc.Tf(
                    "Login_Status_PersonalizePartial_Format",
                    string.Join("; ", failures.Distinct(StringComparer.Ordinal))),
                InfoBarSeverity.Warning);
        }
    }

    private async Task RunAccountManagementPostLoginActionSafelyAsync(
        string actionName,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"账号管理登录后自动执行{actionName}失败：{ex.Message}");
            AppState.ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>当前操作目标：优先当前高亮行，其次右键选中的账号。</summary>
    private SteamAccountHistoryItem? GetActionTargetAccount() => _highlightedRow?.Item ?? _contextAccount;

    /// <summary>取账号可用令牌并校验；失败时直接写状态栏。</summary>
    private bool TryGetActionToken(
        SteamAccountHistoryItem account, string actionName, out string token, out string steamId)
    {
        token = account.EyaToken?.Trim() ?? string.Empty;
        steamId = account.SteamId?.Trim() ?? string.Empty;
        var info = AppState.JwtTokenService.Inspect(token);
        if (info.IsValid && !string.IsNullOrWhiteSpace(info.SteamId))
        {
            steamId = info.SteamId;
            return true;
        }

        AppState.ShowStatus(
            Loc.Tf("Login_Error_StatusCannotAction_Format", info.Status, Loc.T(actionName)),
            InfoBarSeverity.Error);
        return false;
    }

    /// <summary>用当前高亮/右键账号的令牌或密码建立 Steam 网页会话，并在内置浏览器中打开。</summary>
    private async void LegacyInternalLoginButton_Click(object sender, RoutedEventArgs e)
    {
        var account = GetActionTargetAccount();
        if (account is null)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        if (AppState.IsBusy)
        {
            AppState.ShowStatus(Loc.T("Legacy_Query_OtherBusy"), InfoBarSeverity.Warning);
            return;
        }

        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = Loc.T("Legacy_InternalLogin_DialogTitle"),
            Content = Loc.Tf("Legacy_InternalLogin_DialogMessage_Format", account.AccountTitle),
            PrimaryButtonText = Loc.T("Legacy_InternalLogin_Button"),
            CloseButtonText = Loc.T("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await SteamEyaWinUI.Services.ThemedDialogService.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
        }

        var token = account.EyaToken?.Trim() ?? string.Empty;
        var tokenInfo = AppState.JwtTokenService.Inspect(token);
        var canUseToken = tokenInfo.IsValid && !string.IsNullOrWhiteSpace(tokenInfo.SteamId);
        var canUsePassword =
            !string.IsNullOrWhiteSpace(account.AccountName) &&
            !string.IsNullOrWhiteSpace(account.Password);
        if (!canUseToken && !canUsePassword)
        {
            AppState.ShowStatus(Loc.T("Legacy_InternalLogin_NoCredential"), InfoBarSeverity.Warning);
            return;
        }

        LegacyInternalLoginButton.IsEnabled = false;
        var cancellationToken = AppState.BeginBusyOperation();
        AppState.ShowStatus(
            Loc.Tf("Legacy_InternalLogin_Logging_Format", account.AccountTitle),
            InfoBarSeverity.Informational);
        try
        {
            SteamBrowserSession session;
            if (canUseToken)
            {
                session = await SteamBrowserLoginService.CreateSessionFromTokenAsync(token, cancellationToken);
            }
            else
            {
                var progress = new Progress<string>(message =>
                    AppState.ShowStatus(message, InfoBarSeverity.Informational));
                session = await SteamBrowserLoginService.CreateSessionAsync(
                    account.AccountName,
                    account.Password,
                    progress,
                    cancellationToken);
            }

            SteamBrowserWindow.Show(session);
            AppState.ShowStatus(
                Loc.Tf("Legacy_InternalLogin_Opened_Format", account.AccountTitle),
                InfoBarSeverity.Success);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("Login_Status_LoginCancelled"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Steam 内置登录失败：{ex.Message}");
            AppState.ShowStatus(
                Loc.Tf("Legacy_InternalLogin_Error_Format", ex.Message),
                InfoBarSeverity.Error);
        }
        finally
        {
            AppState.EndBusyOperation();
            LegacyInternalLoginButton.IsEnabled = true;
        }
    }

    /// <summary>一键装配：用配装页预设 + 当前账号令牌，走与黑号登录页相同的装配服务。</summary>
    private async void LegacyApplyLoadoutButton_Click(object sender, RoutedEventArgs e)
    {
        var account = GetActionTargetAccount();
        if (account is null)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        var preset = AppState.SettingsService.Load().Loadout;
        if (preset.T.Count == 0 && preset.Ct.Count == 0)
        {
            AppState.ShowStatus(Loc.T("Login_Loadout_EmptyPreset"), InfoBarSeverity.Warning);
            return;
        }

        if (!TryGetActionToken(account, "Login_Action_ApplyLoadout", out var token, out var steamId))
        {
            return;
        }

        var cancellationToken = AppState.BeginBusyOperation();
        try
        {
            AppState.ShowStatus(Loc.T("Login_Status_ApplyingLoadout"), InfoBarSeverity.Informational);
            var result = await AppState.LoadoutService.ApplyPresetAsync(preset, token, steamId, cancellationToken);
            if (result.IsSuccess)
            {
                AppState.ShowStatus(
                    Loc.Tf("Login_Status_LoadoutApplied_Format", result.Confirmed), InfoBarSeverity.Success);
                return;
            }

            var failures = string.Join("、", result.Failures.Take(6));
            if (result.Failures.Count > 6)
            {
                failures += "…";
            }

            AppState.ShowStatus(
                Loc.Tf("Login_Status_LoadoutPartial_Format", result.Confirmed, result.Requested, failures),
                InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("Login_Status_LoadoutCancelled"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLog.Error("一键装配失败。", ex);
            AppState.ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            AppState.EndBusyOperation();
        }
    }

    /// <summary>一键个性化：用个性化页保存的昵称/简介/头像/清曾用名，走与黑号登录页相同的资料服务。</summary>
    private async void LegacyPersonalizeButton_Click(object sender, RoutedEventArgs e)
    {
        var account = GetActionTargetAccount();
        if (account is null)
        {
            AppState.ShowStatus(Loc.T("Legacy_Status_NoSelection"), InfoBarSeverity.Warning);
            return;
        }

        var settings = AppState.SettingsService.Load();
        var personaName = settings.PersonaName;
        var avatarPath = AppState.SettingsService.PersonalizationAvatarPath;
        var hasName = !string.IsNullOrWhiteSpace(personaName);
        var hasRealName = !string.IsNullOrWhiteSpace(settings.ProfileRealName);
        var hasSummary = !string.IsNullOrWhiteSpace(settings.ProfileSummary);
        var hasAvatar = File.Exists(avatarPath);
        var clearAliases = settings.ClearAliasHistoryOnPersonalize;
        if (!hasName && !hasRealName && !hasSummary && !hasAvatar && !clearAliases)
        {
            AppState.ShowStatus(Loc.T("Login_Personalize_Empty"), InfoBarSeverity.Warning);
            return;
        }

        var cancellationToken = AppState.BeginBusyOperation();
        var progress = new Progress<string>(message =>
            AppState.ShowStatus(message, InfoBarSeverity.Informational));
        try
        {
            var credentials = await ResolvePersonalizationCredentialsAsync(
                account,
                progress,
                cancellationToken);
            if (credentials is null)
            {
                return;
            }

            var result = await AppState.ProfileService.ApplyAsync(
                credentials.Value.Token,
                new SteamProfileApplyRequest(
                    hasName ? personaName : null,
                    hasRealName ? settings.ProfileRealName : null,
                    hasSummary ? settings.ProfileSummary : null,
                    hasAvatar ? avatarPath : null,
                    clearAliases),
                progress,
                cancellationToken);

            if (result.NameApplied || result.AvatarApplied)
            {
                await ApplyPersonalizationProfileLocallyAsync(
                    account,
                    credentials.Value.SteamId,
                    result.NameApplied ? personaName : null,
                    result.AvatarApplied ? avatarPath : null);
            }

            if (result.NameAppliedDirectly &&
                result.WebCommunityUnavailable &&
                !result.IsFullSuccess)
            {
                AppState.ShowStatus(
                    Loc.T("Login_Status_PersonalizeNameOnly"),
                    InfoBarSeverity.Warning);
                return;
            }

            if (result.IsFullSuccess)
            {
                AppState.ShowStatus(Loc.T("Login_Status_Personalized"), InfoBarSeverity.Success);
                return;
            }

            var failures = new List<string>();
            if (result.ProfileRequested && !result.ProfileApplied)
            {
                failures.Add(result.ProfileError ?? Loc.T("Profile_Error_Unknown"));
            }

            if (result.AvatarRequested && !result.AvatarApplied)
            {
                failures.Add(result.AvatarError ?? Loc.T("Profile_Error_Unknown"));
            }

            if (result.AliasClearRequested && !result.AliasesCleared)
            {
                failures.Add(result.AliasClearError ?? Loc.T("Profile_Error_Unknown"));
            }

            AppState.ShowStatus(
                Loc.Tf(
                    "Login_Status_PersonalizePartial_Format",
                    string.Join("; ", failures.Distinct(StringComparer.Ordinal))),
                InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException)
        {
            AppState.ShowStatus(Loc.T("Login_Status_PersonalizeCancelled"), InfoBarSeverity.Informational);
        }
        catch (SteamCmException ex) when (ex.IsTokenFailure)
        {
            AppState.ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
        catch (Exception ex)
        {
            AppLog.Error("一键个性化失败。", ex);
            AppState.ShowStatus(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            AppState.EndBusyOperation();
        }
    }

    /// <summary>
    /// 与黑号登录页一致：先复用有效令牌；令牌失效时用账号管理中保存的密码重新登录并写回新令牌。
    /// </summary>
    private async Task<(string Token, string SteamId)?> ResolvePersonalizationCredentialsAsync(
        SteamAccountHistoryItem account,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var cachedToken = account.EyaToken?.Trim() ?? string.Empty;
        var tokenInfo = AppState.JwtTokenService.Inspect(cachedToken);
        if (tokenInfo.IsValid && !string.IsNullOrWhiteSpace(tokenInfo.SteamId))
        {
            return (cachedToken, tokenInfo.SteamId);
        }

        if (string.IsNullOrWhiteSpace(account.Password))
        {
            AppState.ShowStatus(
                Loc.Tf(
                    "Login_Error_StatusCannotAction_Format",
                    tokenInfo.Status,
                    Loc.T("Login_Action_Personalize")),
                InfoBarSeverity.Error);
            return null;
        }

        progress?.Report(Loc.T("Legacy_Query_StatusLoggingIn"));
        var auth = await AppState.CredentialsAuthService.GetRefreshTokenAsync(
            account.AccountName,
            account.Password,
            (prompt, token) => PromptGuardCodeAsync(prompt, token, account),
            progress,
            cancellationToken);
        var refreshToken = FormatHelper.NormalizeToken(auth.RefreshToken);
        var refreshTokenInfo = AppState.JwtTokenService.Inspect(refreshToken);
        var steamId = !string.IsNullOrWhiteSpace(auth.SteamId)
            ? auth.SteamId
            : refreshTokenInfo.SteamId;
        if (string.IsNullOrWhiteSpace(steamId))
        {
            throw new InvalidOperationException(Loc.T("Login_Error_TokenMissingSteamIdPersonalize"));
        }

        account.SteamId = steamId;
        account.EyaToken = refreshToken;
        account.TokenExpiresAt = refreshTokenInfo.ExpiresAt;
        account.JwtAvailable = true;
        account.JwtStatus = Loc.T("Account_Jwt_Valid");
        account.JwtValidatedAt = DateTimeOffset.Now;
        if (!AppState.WhiteAccountService.SaveRefreshToken(
                account.AccountName,
                steamId,
                refreshToken,
                refreshTokenInfo.ExpiresAt))
        {
            AppLog.Warn($"一键个性化：密码登录成功，但保存新令牌失败：{account.AccountName}");
        }

        AppLog.Info($"一键个性化：令牌失效，已通过密码登录刷新令牌：{account.AccountName}");
        return (refreshToken, steamId);
    }

    /// <summary>昵称和头像成功后，像黑号登录页一样立即写回白号账号库。</summary>
    private async Task ApplyPersonalizationProfileLocallyAsync(
        SteamAccountHistoryItem account,
        string steamId,
        string? personaName,
        string? avatarPath)
    {
        await Task.Run(() => AppState.WhiteAccountService.UpdateProfileLocally(
            steamId,
            string.IsNullOrWhiteSpace(personaName) ? null : personaName,
            string.IsNullOrWhiteSpace(avatarPath) ? null : avatarPath));

        AppState.ReloadWhiteAccounts();
        RebuildRows(highlightFirst: false);
        FocusRowForAccount(account);
        RefreshLastLoginAccountText();
    }

    // ---------- 生成 ID（合并成下拉框：点开选类型，生成后复制到剪贴板） ----------

    /// <summary>菜单项文案键 → 生成规则标记。</summary>
    private static readonly (string Key, string Tag)[] GenIdItems =
    [
        ("Legacy_Btn_GenEn", "en"),
        ("Legacy_Btn_GenJa", "ja"),
        ("Legacy_Btn_GenRu", "ru"),
        ("Legacy_Btn_GenNum", "num"),
        ("Legacy_Btn_GenAlnum", "alnum")
    ];

    private void BuildGenIdMenu()
    {
        foreach (var (key, tag) in GenIdItems)
        {
            var item = new MenuFlyoutItem
            {
                Text = Loc.T(key),
                Tag = tag
            };
            item.Click += LegacyGenIdMenuItem_Click;
            LegacyGenIdFlyout.Items.Add(item);
        }
    }

    private void UpdateGenIdMenuTexts()
    {
        foreach (var item in LegacyGenIdFlyout.Items.OfType<MenuFlyoutItem>())
        {
            var match = GenIdItems.FirstOrDefault(entry => entry.Tag == (item.Tag as string));
            if (match.Key is not null)
            {
                item.Text = Loc.T(match.Key);
            }
        }
    }

    private void LegacyGenIdMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string tag })
        {
            return;
        }

        var id = tag switch
        {
            "en" => RandomId(EnglishChars, Random.Shared.Next(4, 10), upperFirst: true),
            "ja" => RandomId(JapaneseChars, Random.Shared.Next(4, 10)),
            "ru" => RandomId(RussianChars, Random.Shared.Next(4, 10)),
            "num" => RandomId("0123456789", Random.Shared.Next(7, 10)),
            _ => RandomId(EnglishChars, 5) + RandomId("0123456789", 5)
        };

        CopyGeneratedId(id);
    }

    private const string EnglishChars = "abcdefghijklmnopqrstuvwxyz";
    private const string RussianChars = "абвгдежзиклмнопрстуфхцчшщыэюя";
    private const string JapaneseChars = "ぁあぃいぅうぇえぉおかがきぎくぐけげこごさざしじすずせぜそぞただちぢっつづてでとどなにぬねのはばぱひびぴふぶぺへべぽほぼまみむめもやゆよらりるれろわをん";

    private static string RandomId(string pool, int length, bool upperFirst = false)
    {
        var buffer = new char[length];
        for (var i = 0; i < length; i++)
        {
            buffer[i] = pool[Random.Shared.Next(pool.Length)];
        }

        if (upperFirst && buffer.Length > 0)
        {
            buffer[0] = char.ToUpperInvariant(buffer[0]);
        }

        return new string(buffer);
    }

    private void CopyGeneratedId(string id)
    {
        CopyToClipboard(id);
        AppState.ShowStatus(Loc.Tf("Legacy_Status_Generated_Format", id), InfoBarSeverity.Success);
    }

    private static void CopyToClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);

        try
        {
            // 账号/生成的 ID 都可能被当凭据用：不进 Win+V 历史、不随云剪贴板漫游。
            var options = new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false
            };
            if (!Clipboard.SetContentWithOptions(package, options))
            {
                Clipboard.SetContent(package);
            }

            // Flush 后数据由系统剪贴板持有；否则本进程退出后内容随即失效。
            Clipboard.Flush();
        }
        catch (COMException)
        {
            AppState.ShowStatus(Loc.T("History_Status_ClipboardWriteFail"), InfoBarSeverity.Error);
        }
    }

    // ---------- VAC查询标签 ----------


}

/// <summary>旧版表格的一行：勾选状态 + 展示文本，包住真实账号对象。</summary>
public sealed partial class LegacyAccountRow : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _isPointerOver;
    private readonly Brush _rowHoverBrush;
    private readonly Brush _statusAvailableBrush;
    private readonly Brush _statusCooldownBrush;
    private readonly Brush _statusVacBrush;

    /// <summary>遮住内容时统一用 8 个星号（列本身始终显示）。</summary>
    private const string Mask = "********";

    internal LegacyAccountRow(
        SteamAccountHistoryItem item,
        int index,
        bool revealHiddenContent,
        Brush rowHoverBrush,
        Brush statusAvailableBrush,
        Brush statusCooldownBrush,
        Brush statusVacBrush)
    {
        Item = item;
        IndexText = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _rowHoverBrush = rowHoverBrush;
        _statusAvailableBrush = statusAvailableBrush;
        _statusCooldownBrush = statusCooldownBrush;
        _statusVacBrush = statusVacBrush;

        AccountName = item.AccountName;
        Password = item.Password;
        _revealHiddenContent = revealHiddenContent;
        Note = item.Note ?? string.Empty;
        // 冷却按「剩余秒数」判定：快照冷却早已到期时本页也要显示「可用」。
        var hasCooldown = item.GcVacBanned != true && (item.RemainingCooldownSeconds ?? 0) > 0;
        StatusText = item.GcVacBanned == true
            ? Loc.T("Legacy_Status_Vac")
            : hasCooldown ? Loc.T("Legacy_Status_Cooldown") : Loc.T("Legacy_Status_Available");

        // 本页固定为深梅色冰态玻璃，状态色使用页面专用高亮画刷，避免跟随全局浅色主题变暗。
        _statusBrush = ResolveStatusBrush(item.GcVacBanned == true, hasCooldown);

        // 冷却时间列：冷却结束的绝对时间（本地时间，按查询锚点折算）；VAC 直接写 VAC。
        CooldownEndText = item.GcVacBanned == true
            ? "VAC"
            : item.CooldownTimeDisplayText;

        // 老版「其他」列放邮箱信息：邮箱----邮箱密码。
        Others = string.IsNullOrWhiteSpace(item.Email)
            ? string.Empty
            : string.IsNullOrWhiteSpace(item.EmailPassword) ? item.Email! : $"{item.Email}----{item.EmailPassword}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal SteamAccountHistoryItem Item { get; }

    private Brush? _highlightBrush;

    /// <summary>
    /// 行背景（高亮时用主题色画刷，否则为 null = 透明）。
    /// 必须触发 PropertyChanged：XAML 用的是 x:Bind OneWay，不通知就不会重绘（表现为点了没高亮）。
    /// </summary>
    public Brush? HighlightBrush
    {
        get => _highlightBrush;
        set
        {
            if (ReferenceEquals(_highlightBrush, value))
            {
                return;
            }

            _highlightBrush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HighlightBrush)));
        }
    }

    public string IndexText { get; }

    public Brush? HoverBrush => _isPointerOver ? _rowHoverBrush : null;

    public bool IsPointerOver
    {
        get => _isPointerOver;
        set
        {
            if (_isPointerOver == value)
            {
                return;
            }

            _isPointerOver = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HoverBrush)));
        }
    }

    public string AccountName { get; }

    public string PersonaName => string.IsNullOrWhiteSpace(Item.PersonaName)
        ? "-"
        : Item.PersonaName!;

    public string Password { get; }

    private bool _revealHiddenContent;

    /// <summary>密码列显示内容：默认 ********，勾选「显示隐藏」后是真实密码。</summary>
    public string PasswordText => _revealHiddenContent ? Password : Mask;

    public string Cs2PlaytimeText => Item.Cs2PlaytimeText;

    public void RefreshCs2PlaytimeFromItem() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cs2PlaytimeText)));

    public void RefreshPersonaNameFromItem() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PersonaName)));

    private string _statusText = string.Empty;

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value)
            {
                return;
            }

            _statusText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    /// <summary>状态列的文字颜色：可用=绿、冷却中=橙、VAC 封禁=红。</summary>
    private Brush _statusBrush;

    public Brush StatusBrush
    {
        get => _statusBrush;
        private set
        {
            if (ReferenceEquals(_statusBrush, value))
            {
                return;
            }

            _statusBrush = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBrush)));
        }
    }

    private string _note = string.Empty;

    public string Note
    {
        get => _note;
        private set
        {
            if (_note == value)
            {
                return;
            }

            _note = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Note)));
        }
    }

    /// <summary>「冷却时间」列：冷却结束的绝对时间（VAC 显示 VAC，无冷却为空）。</summary>
    private string _cooldownEndText = string.Empty;

    public string CooldownEndText
    {
        get => _cooldownEndText;
        private set
        {
            if (_cooldownEndText == value)
            {
                return;
            }

            _cooldownEndText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CooldownEndText)));
        }
    }

    public string Others { get; }

    /// <summary>其他列显示内容：默认 ********，勾选后是「邮箱----邮箱密码」。</summary>
    public string OthersText => string.IsNullOrEmpty(Others)
        ? string.Empty
        : _revealHiddenContent ? Others : Mask;

    public void SetHiddenContentVisible(bool reveal)
    {
        if (_revealHiddenContent == reveal)
        {
            return;
        }

        _revealHiddenContent = reveal;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PasswordText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OthersText)));
    }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    /// <summary>备注或冷却状态原地保存后，只刷新当前行绑定，不重建整个列表。</summary>
    public void RefreshStateFromItem()
    {
        Note = Item.Note ?? string.Empty;

        var isVacBanned = Item.GcVacBanned == true;
        var hasCooldown = !isVacBanned && (Item.RemainingCooldownSeconds ?? 0) > 0;
        StatusText = isVacBanned
            ? Loc.T("Legacy_Status_Vac")
            : hasCooldown ? Loc.T("Legacy_Status_Cooldown") : Loc.T("Legacy_Status_Available");
        StatusBrush = ResolveStatusBrush(isVacBanned, hasCooldown);
        CooldownEndText = isVacBanned
            ? "VAC"
            : Item.CooldownTimeDisplayText;
    }

    private Brush ResolveStatusBrush(bool isVacBanned, bool hasCooldown) =>
        isVacBanned
            ? _statusVacBrush
            : hasCooldown ? _statusCooldownBrush : _statusAvailableBrush;
}
