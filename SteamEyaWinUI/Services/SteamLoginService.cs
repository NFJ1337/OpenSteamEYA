using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Models;

namespace SteamEyaWinUI.Services;

internal sealed class SteamLoginService
{
    private readonly JwtTokenService _jwtTokenService = new();
    private readonly SteamCryptoService _steamCryptoService = new();
    private readonly SteamConfigService _steamConfigService = new();
    private readonly SteamProcessService _steamProcessService = new();
    private readonly SteamLoginCacheService _loginCacheService = new();
    private readonly AccountHistoryService _accountHistoryService = new();

    public LoginResult Login(string accountName, string eyaToken, IProgress<string>? progress = null)
    {
        AppLog.Info(
            $"==== 开始上号：账号=\"{accountName}\"  OS={Environment.OSVersion}  64位进程={Environment.Is64BitProcess} ====");
        try
        {
            progress?.Report(Loc.T("Steam_Progress_ValidatingToken"));
            var token = _jwtTokenService.Validate(eyaToken);
            AppLog.Info($"EYA 令牌校验通过：SteamID={token.SteamId} 过期={token.ExpiresAt:yyyy-MM-dd HH:mm:ss}");

            progress?.Report(Loc.T("Steam_Progress_LocatingInstall"));
            var paths = SteamPathCoordinator.ResolvePathsOrThrow();
            var cachedAccountCandidates = _steamConfigService.GetLoginAccounts(paths);

            progress?.Report(Loc.T("Steam_Progress_EncryptingToken"));
            var encryptedJwt = _steamCryptoService.EncryptToHex(eyaToken, accountName);
            var accountCrc32 = Crc32.ComputeSteamAccountKey(accountName);
            AppLog.Info($"令牌已加密（{encryptedJwt.Length} hex 字符）；ConnectCache key={accountCrc32}");

            _steamProcessService.EnsureSteamStopped(paths, progress);
            TrySyncCs2UserdataFolders(paths, token.SteamId, progress);

            progress?.Report(Loc.T("Steam_Progress_WritingConfig"));
            if (cachedAccountCandidates.Count == 0)
            {
                cachedAccountCandidates = _steamConfigService.GetLoginAccounts(paths);
            }

            _loginCacheService.MarkEyaLogin(accountName, token.SteamId);
            CacheLoginAccounts(cachedAccountCandidates, accountName, token.SteamId);
            _steamConfigService.UpdateLoginFiles(
                paths,
                accountName,
                token.SteamId,
                encryptedJwt,
                accountCrc32);
            ApplyConfiguredCs2LaunchOptions(paths, token.SteamId, progress);

            progress?.Report(Loc.T("Steam_Progress_StartingSteam"));
            _steamProcessService.LaunchSteamWithLogin(paths, accountName, progress);

            TryPushCs2Cloud(paths, token.SteamId, progress);

            AppLog.Info("==== 上号流程完成（已请求启动 Steam）====");
            return new LoginResult(accountName, token.SteamId, token.ExpiresAt);
        }
        catch (Exception ex)
        {
            AppLog.Error("上号流程失败。", ex);
            throw;
        }
    }

    public void LoginWithPassword(string accountName, string password, IProgress<string>? progress = null, string? targetSteamId = null)
    {
        accountName = accountName.Trim();
        if (string.IsNullOrWhiteSpace(accountName))
        {
            throw new ArgumentException(Loc.T("Creds_Error_AccountRequired"), nameof(accountName));
        }
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new ArgumentException(Loc.T("Creds_Error_PasswordRequired"), nameof(password));
        }

        var paths = SteamPathCoordinator.ResolvePathsOrThrow();
        targetSteamId = ResolveTargetSteamId(paths, accountName, targetSteamId);
        _steamProcessService.EnsureCs2Stopped();
        _steamProcessService.EnsureSteamStopped(paths, progress);
        if (!string.IsNullOrWhiteSpace(targetSteamId))
        {
            TrySyncCs2UserdataFolders(paths, targetSteamId, progress);
            progress?.Report(Loc.T("Steam_Progress_WritingConfig"));
            _steamConfigService.RememberLoginAccount(paths, accountName, targetSteamId);
            ApplyConfiguredCs2LaunchOptions(paths, targetSteamId, progress);
        }
        _steamProcessService.LaunchSteamWithPassword(paths, accountName, password, progress);

        // 与 Token 登录保持一致：启动 Steam 后按设置开关同步来源账号的 CS2 云端设置。
        if (!string.IsNullOrWhiteSpace(targetSteamId))
        {
            TryPushCs2Cloud(paths, targetSteamId, progress);
            return;
        }

        // 账号库里没有 SteamID，且本机记录里也查不到：等 Steam 用这次输入的账号登录后，
        // 从 loginusers.vdf 补出 SteamID，再推 CS2 云端设置（登录失败则超时退出，绝不推错账号）。
        _ = Task.Run(() => ResolveTargetAndPushAfterPasswordLoginAsync(paths, accountName, progress));
    }

    /// <summary>
    /// 账密登录时账号库/本机缓存都没有目标 SteamID 的兜底：密码登录成功后 Steam 会把账号写进
    /// loginusers.vdf，这里轮询解析出 SteamID 再执行 CS2 云推送。全程失败只记日志，不影响登录本身。
    /// </summary>
    private async Task ResolveTargetAndPushAfterPasswordLoginAsync(
        SteamPaths paths, string accountName, IProgress<string>? progress)
    {
        try
        {
            for (var attempt = 0; attempt < 90; attempt++)
            {
                var matched = _steamConfigService.GetLoginAccounts(paths)
                    .FirstOrDefault(account => IsSameCachedAccount(account, accountName));
                if (matched is not null)
                {
                    AppLog.Info($"账号密码登录：Steam 登录后解析到 SteamID={matched.SteamId}（{accountName}），开始 CS2 云推送。");
                    _steamConfigService.RememberLoginAccount(paths, accountName, matched.SteamId);
                    ApplyConfiguredCs2LaunchOptions(paths, matched.SteamId, progress);
                    TryPushCs2Cloud(paths, matched.SteamId, progress);
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(2));
            }

            AppLog.Warn($"账号密码登录：等待 {accountName} 登录后解析 SteamID 超时，未能推送 CS2 设置。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"账号密码登录：登录后解析 SteamID 或推送 CS2 设置失败（{accountName}）：{ex.Message}");
        }
    }

    /// <summary>
    /// 账号管理页右键「登录」等账密登录路径可能只带账号名，账号库里的 SteamID 为空。
    /// 这里按账号名从 Steam 本机记录（loginusers.vdf / config.vdf）和本地登录缓存补齐 SteamID；
    /// 补不到就明确记日志，避免登录后静默跳过 CS2 同步与云推送。
    /// </summary>
    private string? ResolveTargetSteamId(SteamPaths paths, string accountName, string? targetSteamId)
    {
        if (!string.IsNullOrWhiteSpace(targetSteamId))
        {
            return targetSteamId;
        }

        // 很多白号库条目直接把 SteamID64 当账号名存（token 流程遗留），可直接复用。
        if (ulong.TryParse(accountName, out var numericId) && numericId > 76561197960265728UL)
        {
            AppLog.Info($"账号密码登录：账号名即 SteamID64，使用 {accountName} 作为 CS2 同步目标。");
            return accountName;
        }

        try
        {
            var matched = _steamConfigService.GetLoginAccounts(paths)
                .FirstOrDefault(account => IsSameCachedAccount(account, accountName));
            if (matched is not null)
            {
                AppLog.Info($"账号密码登录：按账号名从 Steam 记录解析到 SteamID={matched.SteamId}（{accountName}）。");
                return matched.SteamId;
            }

            matched = _loginCacheService.LoadAll()
                .FirstOrDefault(account => IsSameCachedAccount(account, accountName));
            if (matched is not null)
            {
                AppLog.Info($"账号密码登录：按账号名从本地登录缓存解析到 SteamID={matched.SteamId}（{accountName}）。");
                return matched.SteamId;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"账号密码登录：解析 SteamID 失败，CS2 同步/推送将跳过（{accountName}）：{ex.Message}");
            return targetSteamId;
        }

        AppLog.Warn($"账号密码登录：账号 {accountName} 没有现成 SteamID，等待 Steam 登录成功后再解析并推送 CS2 设置。");
        return targetSteamId;
    }

    private static bool IsSameCachedAccount(CachedSteamLoginAccount account, string accountName) =>
        string.Equals(account.AccountName, accountName, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(account.SteamId);

    public IReadOnlyList<CachedSteamLoginAccount> GetCachedLoginAccounts()
    {
        return _loginCacheService.LoadAll()
            .Where(account => !IsKnownEyaAccount(account))
            .ToList();
    }

    public CachedSteamLoginAccount RestoreCachedLogin(
        CachedSteamLoginAccount account,
        IProgress<string>? progress = null)
    {
        AppLog.Info("==== 开始恢复缓存 Steam 账号 ====");

        try
        {
            progress?.Report(Loc.T("Steam_Progress_LocatingInstall"));
            var paths = SteamPathCoordinator.ResolvePathsOrThrow();

            _steamProcessService.EnsureSteamStopped(paths, progress);
            TrySyncCs2UserdataFolders(paths, account.SteamId, progress);

            progress?.Report(Loc.T("Steam_Progress_RestoringConfig"));
            _steamConfigService.RestoreLoginFiles(paths, account);
            ApplyConfiguredCs2LaunchOptions(paths, account.SteamId, progress);

            progress?.Report(Loc.T("Steam_Progress_StartingSteam"));
            _steamProcessService.LaunchSteamWithLogin(paths, account.AccountName, progress);

            TryPushCs2Cloud(paths, account.SteamId, progress);

            AppLog.Info($"==== 已请求恢复缓存账号：{account.AccountName} ({account.SteamId}) ====");
            return account;
        }
        catch (Exception ex)
        {
            AppLog.Error("恢复缓存 Steam 账号失败。", ex);
            throw;
        }
    }

    public int DeleteCachedLoginAccounts(IReadOnlyCollection<CachedSteamLoginAccount> accounts)
    {
        return _loginCacheService.Delete(accounts);
    }

    public int ClearCachedLoginAccounts()
    {
        return _loginCacheService.ClearAll();
    }

    public Task<int> RefreshCachedLoginProfilesAsync(IReadOnlyCollection<CachedSteamLoginAccount> accounts)
    {
        return _loginCacheService.RefreshProfilesAsync(accounts);
    }

    // 登录前把来源账号 userdata 下的 7 / 730 / config 三个目录覆盖同步到目标账号目录。
    // 只复制不删除，避免清掉目标账号里来源没有的文件。
    internal void TrySyncCs2UserdataFolders(SteamPaths paths, string targetSteamId, IProgress<string>? progress)
    {
        try
        {
            var settings = AppState.SettingsService.Load();
            if (!settings.Cs2SyncOnLogin || string.IsNullOrWhiteSpace(settings.Cs2SyncSourceSteamId))
            {
                return;
            }

            if (!TryAccountId(settings.Cs2SyncSourceSteamId, out var sourceAccountId) ||
                !TryAccountId(targetSteamId, out var targetAccountId) ||
                sourceAccountId == targetAccountId)
            {
                return;
            }

            var sourceRoot = Path.Combine(
                paths.UserdataPath, sourceAccountId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var targetRoot = Path.Combine(
                paths.UserdataPath, targetAccountId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!Directory.Exists(sourceRoot))
            {
                return;
            }

            progress?.Report(Loc.T("Cs2Cloud_Progress_CopyingUserdata"));
            var copied = 0;
            foreach (var folderName in new[] { "7", "730", "config" })
            {
                var sourceFolder = Path.Combine(sourceRoot, folderName);
                if (!Directory.Exists(sourceFolder))
                {
                    continue;
                }

                CopyDirectory(sourceFolder, Path.Combine(targetRoot, folderName), ref copied);
            }

            AppLog.Info($"CS2 设置同步：已复制来源账号 userdata 的 7/730/config 目录，共 {copied} 个文件。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"CS2 设置同步：复制来源账号 userdata 目录失败，忽略：{ex.Message}");
        }
    }

    internal void ApplyConfiguredCs2LaunchOptions(
        SteamPaths paths,
        string steamId,
        IProgress<string>? progress = null)
    {
        try
        {
            var settings = AppState.SettingsService.Load();
            if (!settings.Cs2LaunchOptionsEnabled ||
                string.IsNullOrWhiteSpace(settings.Cs2LaunchOptions))
            {
                return;
            }

            progress?.Report(Loc.T("Steam_Progress_ApplyingCs2LaunchOptions"));
            _steamConfigService.ApplyCs2LaunchOptions(
                paths,
                steamId,
                settings.Cs2LaunchOptions);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"写入 CS2 启动项失败，继续上号：{ex.Message}");
        }
    }

    private static void CopyDirectory(string sourceDirectory, string targetDirectory, ref int copied)
    {
        Directory.CreateDirectory(targetDirectory);

        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory))
        {
            var targetFile = Path.Combine(targetDirectory, Path.GetFileName(sourceFile));
            try
            {
                File.Copy(sourceFile, targetFile, overwrite: true);
                copied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"CS2 设置同步：复制文件失败：{sourceFile}，{ex.Message}");
            }
        }

        foreach (var sourceChild in Directory.EnumerateDirectories(sourceDirectory))
        {
            CopyDirectory(sourceChild, Path.Combine(targetDirectory, Path.GetFileName(sourceChild)), ref copied);
        }
    }

    private static bool TryAccountId(string steamId64, out uint accountId)
    {
        accountId = 0;
        if (!ulong.TryParse(steamId64.Trim(), out var id))
        {
            return false;
        }

        accountId = (uint)(id & 0xFFFFFFFF);
        return accountId != 0;
    }

    // 若开启「登录时同步 CS2 设置」，登录后把来源账号的 CS2 配置强推到目标账号的 Steam 云。
    // Steam 刚启动尚未登好，ForcePush 内部会重试等待；放后台执行，不阻塞上号返回，失败只记日志。
    internal void TryPushCs2Cloud(SteamPaths paths, string targetSteamId, IProgress<string>? progress)
    {
        try
        {
            // 直接用全局单例（而非字段捕获）：AppState.LoginService 是 AppState 静态初始化里第一个 new 的，
            // 那时 SettingsService/Cs2CloudService 尚未赋值，字段初始化器会捕获到 null；此处在真正登录时才求值，
            // 静态初始化早已完成。共享单例仍能让 settings.json 读写与设置页保存串行化（实例级锁）。
            var settings = AppState.SettingsService.Load();
            if (!settings.Cs2SyncOnLogin || string.IsNullOrWhiteSpace(settings.Cs2SyncSourceSteamId))
            {
                return;
            }

            var source = settings.Cs2SyncSourceSteamId;
            _ = Task.Run(() => AppState.Cs2CloudService.PushSourceForLogin(paths, source, targetSteamId, progress));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"CS2 云推送调度失败，忽略：{ex.Message}");
        }
    }

    private void CacheLoginAccounts(
        IReadOnlyList<CachedSteamLoginAccount> accounts,
        string nextAccountName,
        string nextSteamId)
    {
        var filtered = accounts
            .Where(account =>
                !string.Equals(account.AccountName, nextAccountName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(account.SteamId, nextSteamId, StringComparison.OrdinalIgnoreCase) &&
                !IsKnownEyaAccount(account))
            .ToList();

        if (filtered.Count == 0)
        {
            return;
        }

        var saved = _loginCacheService.SaveMany(filtered);
        AppLog.Info($"Cached {saved.Count} non-EYA Steam account(s) for restore.");
        StartCachedProfileRefresh(saved);
    }

    private void StartCachedProfileRefresh(IReadOnlyCollection<CachedSteamLoginAccount> accounts)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var updated = await _loginCacheService.RefreshProfilesAsync(accounts);
                AppLog.Info($"Updated cached Steam profile data for {updated} account(s).");
                if (updated > 0)
                {
                    // 通知缓存账号页重载：否则刷新虽已落盘，打开着的页面仍停留在「未同步」旧快照。
                    AppState.NotifyCachedLoginAccountsRefreshed();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"同步缓存账号头像失败：{ex.Message}");
            }
        });
    }

    private bool IsKnownEyaAccount(CachedSteamLoginAccount account)
    {
        try
        {
            if (_loginCacheService.IsEyaLogin(account))
            {
                return true;
            }

            return _accountHistoryService.Load().Any(historyAccount =>
                string.Equals(historyAccount.SteamId, account.SteamId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(historyAccount.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }
}
