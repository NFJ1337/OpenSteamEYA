using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SteamEyaWinUI.Models;

namespace SteamEyaWinUI.Services;

/// <summary>
/// 应用级设置（语言、主题）的持久化。存于当前数据目录的 settings.json，与账号历史同目录。
/// 读写以同步小文件为主，调用方不多（启动读一次、设置页改动时写），故用简单锁而非账号历史那套文件门。
/// </summary>
internal sealed class SettingsService
{
    private const string SettingsFileName = "settings.json";

    private readonly object _gate = new();

    /// <summary>当前数据根目录，供“打开/移动数据目录”使用。</summary>
    public string AppFolderPath => AppPaths.DataRoot;

    private static string SettingsFilePath => Path.Combine(AppPaths.DataRoot, SettingsFileName);

    /// <summary>「个性化」头像的固定落盘路径（裁剪后的 512² JPEG）。</summary>
    public string PersonalizationAvatarPath => Path.Combine(AppFolderPath, "personalization", "avatar.jpg");

    /// <summary>自动背景图高清缓存目录：保持约 10 张，使用一张后补充一张。</summary>
    public string AutoBackgroundCacheFolderPath =>
        Path.Combine(AppFolderPath, "personalization", "auto-background-cache");

    private static readonly HashSet<string> AllowedCustomIntroVideoExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv" };

    // 自定义背景可选类型：图片（含 GIF）+ 视频（由主窗口用 MediaPlayerElement 静音循环播放）。
    private static readonly HashSet<string> AllowedCustomBackgroundExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp",
            ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mkv"
        };

    public AppSettings Load()
    {
        lock (_gate)
        {
            var hasPersistedSettings = File.Exists(SettingsFilePath);
            try
            {
                if (hasPersistedSettings)
                {
                    var json = File.ReadAllText(SettingsFilePath);
                    var settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                    if (settings is not null)
                    {
                        // JSON 里显式的 "groups": null 会覆盖属性初始值，消费方（LoadGroups 等）直接 .Groups 会 NRE。
                        settings.Groups ??= [];
                        // 同理防护导航页隐藏列表：显式 "hiddenNavPages": null 会让导航栏直接 NRE。
                        settings.HiddenNavPages ??= [];
                        // 首次从旧版本升级时，为账号管理复制一份独立分组定义；之后两边互不影响。
                        settings.WhiteAccountGroups ??= CloneGroups(settings.Groups);
                        settings.AutoBackgroundImageApiPaths ??= [];
                        settings.ManualQueryProxyAddresses ??= [];
                        if (settings.AutoBackgroundImageApiPaths.Count == 0 &&
                            AlcyBackgroundService.TryNormalizeApiPath(
                                settings.AutoBackgroundImageApiPath,
                                out var legacyAutoBackgroundPath))
                        {
                            settings.AutoBackgroundImageApiPaths.Add(legacyAutoBackgroundPath);
                        }
                        // 同理防护配装预设：显式 null 会让配装页导航、一键配装直接 NRE。
                        settings.Loadout ??= CsLoadoutPreset.Default();
                        settings.Loadout.T ??= new Dictionary<uint, uint>();
                        settings.Loadout.Ct ??= new Dictionary<uint, uint>();
                        return settings;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("读取应用设置失败，按默认设置处理。", ex);
            }

            return new AppSettings
            {
                WhiteAccountGroups = [],
                AutoBackgroundImageApiPaths = [],
                // 仅全新数据目录视为首次安装；已有 settings.json 的升级用户保持 true，不再补弹。
                HasShownInitialReleaseNotes = hasPersistedSettings
            };
        }
    }

    /// <summary>解析可用的自定义背景图片路径；文件缺失或设置被篡改时返回 null。</summary>
    public string? GetCustomBackgroundImagePath(AppSettings settings)
    {
        var storedName = settings.CustomBackgroundImageFileName;
        if (string.IsNullOrWhiteSpace(storedName))
        {
            return null;
        }

        var fileName = Path.GetFileName(storedName);
        if (!string.Equals(fileName, storedName, StringComparison.Ordinal) ||
            !AllowedCustomBackgroundExtensions.Contains(Path.GetExtension(fileName)))
        {
            return null;
        }

        var path = Path.Combine(AppFolderPath, "personalization", fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>把选择器返回的图片复制到数据目录，返回持久化的唯一文件名。</summary>
    public string ImportCustomBackgroundImage(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The selected background image does not exist.", sourcePath);
        }

        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!AllowedCustomBackgroundExtensions.Contains(extension))
        {
            throw new InvalidDataException($"Unsupported background image type: {extension}");
        }

        var folder = Path.Combine(AppFolderPath, "personalization");
        Directory.CreateDirectory(folder);
        var fileName = "custom-background-" + Guid.NewGuid().ToString("N") + extension;
        var destinationPath = Path.Combine(folder, fileName);
        var tempPath = destinationPath + "." + Path.GetRandomFileName() + ".tmp";

        try
        {
            File.Copy(sourcePath, tempPath, overwrite: true);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // 清理临时文件失败不影响已复制背景的可用性。
            }
        }

        return fileName;
    }

    /// <summary>删除除当前背景外的旧图片；文件被动画解码器占用时留待下次清理。</summary>
    public void DeleteOtherCustomBackgroundImages(string? keepFileName)
    {
        var folder = Path.Combine(AppFolderPath, "personalization");
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "custom-background-*"))
        {
            if (!string.IsNullOrWhiteSpace(keepFileName) &&
                string.Equals(Path.GetFileName(path), Path.GetFileName(keepFileName), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDeleteBackgroundFile(path);
        }
    }

    /// <summary>删除所有已保存的自定义背景图片。</summary>
    public void DeleteCustomBackgroundImages()
    {
        var folder = Path.Combine(AppFolderPath, "personalization");
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "custom-background-*"))
        {
            TryDeleteBackgroundFile(path);
        }
    }

    private static void TryDeleteBackgroundFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"删除背景图片失败：{ex.Message}");
        }
    }

    /// <summary>解析可用的自定义入场动画路径；未设置或文件缺失时返回 null。</summary>
    public string? GetCustomIntroVideoPath(AppSettings settings)
    {
        var storedName = settings.CustomIntroVideoFileName;
        if (string.IsNullOrWhiteSpace(storedName))
        {
            return null;
        }

        var fileName = Path.GetFileName(storedName);
        if (!string.Equals(fileName, storedName, StringComparison.Ordinal) ||
            !AllowedCustomIntroVideoExtensions.Contains(Path.GetExtension(fileName)))
        {
            return null;
        }

        var path = Path.Combine(AppFolderPath, "personalization", fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>把用户选择的本地视频复制到数据目录，返回持久化文件名。</summary>
    public string ImportCustomIntroVideo(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The selected intro video does not exist.", sourcePath);
        }

        var extension = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (!AllowedCustomIntroVideoExtensions.Contains(extension))
        {
            throw new InvalidDataException($"Unsupported intro video type: {extension}");
        }

        var folder = Path.Combine(AppFolderPath, "personalization");
        Directory.CreateDirectory(folder);
        var fileName = "custom-intro-video-" + Guid.NewGuid().ToString("N") + extension;
        var destinationPath = Path.Combine(folder, fileName);
        var tempPath = destinationPath + "." + Path.GetRandomFileName() + ".tmp";

        try
        {
            File.Copy(sourcePath, tempPath, overwrite: true);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // 清理临时文件失败不影响已复制视频的可用性。
            }
        }

        return fileName;
    }

    /// <summary>删除除当前视频外的旧自定义入场动画。</summary>
    public void DeleteOtherCustomIntroVideos(string? keepFileName)
    {
        var folder = Path.Combine(AppFolderPath, "personalization");
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "custom-intro-video-*"))
        {
            if (!string.IsNullOrWhiteSpace(keepFileName) &&
                string.Equals(Path.GetFileName(path), Path.GetFileName(keepFileName), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            TryDeleteCustomIntroVideo(path);
        }
    }

    /// <summary>删除全部自定义入场动画。</summary>
    public void DeleteCustomIntroVideos()
    {
        var folder = Path.Combine(AppFolderPath, "personalization");
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(folder, "custom-intro-video-*"))
        {
            TryDeleteCustomIntroVideo(path);
        }
    }

    private static void TryDeleteCustomIntroVideo(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"删除自定义入场动画失败：{ex.Message}");
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            // 先写临时文件再原子替换，避免写入中断留下半截 settings.json。
            var tempPath = SettingsFilePath + "." + Path.GetRandomFileName() + ".tmp";
            try
            {
                Directory.CreateDirectory(AppFolderPath);
                var json = JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);

                File.WriteAllText(tempPath, json);
                if (File.Exists(SettingsFilePath))
                {
                    File.Replace(tempPath, SettingsFilePath, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, SettingsFilePath);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("保存应用设置失败。", ex);
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // 清理残留临时文件失败无需上报。
                }
            }
        }
    }

    private static List<AccountGroup> CloneGroups(IEnumerable<AccountGroup> groups) =>
        groups.Select(group => new AccountGroup
        {
            Id = group.Id,
            Name = group.Name,
            Order = group.Order
        }).ToList();
}

internal static class CloseButtonBehaviors
{
    public const string Ask = "Ask";
    public const string HideToTray = "HideToTray";
    public const string Exit = "Exit";

    public static string Normalize(string? value) => value switch
    {
        HideToTray => HideToTray,
        Exit => Exit,
        _ => Ask
    };
}

internal sealed class AppSettings
{
    /// <summary>界面语言代码：zh-Hans / en / zh-Hant。null 表示尚未选择（首次启动按系统语言推断）。</summary>
    public string? Language { get; set; }

    /// <summary>主题：Default（跟随系统）/ Light / FixedDark（固定深色）/ Dark（自定义）；首次启动跟随系统。</summary>
    public string Theme { get; set; } = "Default";

    /// <summary>表格行分隔线自定义颜色，格式 #AARRGGBB 或 #RRGGBB；null 表示跟随主题。</summary>
    public string? TableSeparatorColor { get; set; }

    /// <summary>是否显示账号表格的行分隔线。默认关闭。</summary>
    public bool ShowTableSeparators { get; set; }

    /// <summary>账号管理页与账号查询页共用的表格排序字段：default / account / name / status。</summary>
    public string AccountTableSortField { get; set; } = AccountTableSortFields.Default;

    /// <summary>账号表格排序方向：ascending / descending。</summary>
    public string AccountTableSortDirection { get; set; } = AccountTableSortDirections.Ascending;

    /// <summary>账号表格二级排序字段：default（不启用）/ playtime（游戏时间）。</summary>
    public string AccountTableSecondarySortField { get; set; } =
        AccountTableSecondarySortFields.Default;

    /// <summary>自定义界面主题色，格式 #RRGGBB；null 表示跟随系统强调色。</summary>
    public string? UiColor { get; set; }

    /// <summary>是否每秒自动旋转界面主题色。</summary>
    public bool UiColorAnimated { get; set; }

    /// <summary>自定义背景默认不透明度。</summary>
    public const double DefaultCustomBackgroundOpacity = 0.3;

    /// <summary>入场动画是否默认启用。</summary>
    public const bool DefaultIntroVideoEnabled = true;

    /// <summary>数据目录 personalization 文件夹内的自定义入场动画文件名；null 表示使用内置动画。</summary>
    public string? CustomIntroVideoFileName { get; set; }

    /// <summary>自定义入场动画的原始文件名，仅用于设置页展示。</summary>
    public string? CustomIntroVideoDisplayName { get; set; }

    /// <summary>是否在下次启动时播放入场动画。</summary>
    public bool IntroVideoEnabled { get; set; } = DefaultIntroVideoEnabled;

    /// <summary>是否启用用户自定义图片背景。</summary>
    public bool CustomBackgroundEnabled { get; set; }

    /// <summary>数据目录 personalization 文件夹内的自定义背景图片文件名。</summary>
    public string? CustomBackgroundImageFileName { get; set; }

    /// <summary>是否启用 t.alcy.cc 自动背景图；与本地自定义背景互斥。</summary>
    public bool AutoBackgroundEnabled { get; set; }

    /// <summary>t.alcy.cc 自动背景图类型路径，例如 /ycy 或 /pc。</summary>
    public string? AutoBackgroundImageApiPath { get; set; }

    /// <summary>t.alcy.cc 自动背景图类型路径列表；启动时从中随机选择一种。</summary>
    public List<string>? AutoBackgroundImageApiPaths { get; set; } = [];

    /// <summary>是否已经显示过自动背景图需要良好网络的提示。</summary>
    public bool AutoBackgroundNetworkNoticeShown { get; set; }

    /// <summary>自定义背景不透明度，范围 0.1～0.9。</summary>
    public double CustomBackgroundOpacity { get; set; } = DefaultCustomBackgroundOpacity;
    /// <summary>主窗口逻辑宽度（DIP）；null 表示使用默认宽度。</summary>
    public int? WindowWidth { get; set; }
    /// <summary>主窗口逻辑高度（DIP）；null 表示使用默认高度。</summary>
    public int? WindowHeight { get; set; }
    /// <summary>是否记住主窗口上次关闭时的屏幕位置。</summary>
    public bool RememberWindowPosition { get; set; }

    /// <summary>
    /// 点击主窗口关闭按钮时的行为：Ask（每次询问）/ HideToTray（隐藏到托盘）/ Exit（退出主程序）。
    /// </summary>
    public string CloseButtonBehavior { get; set; } = CloseButtonBehaviors.Ask;

    /// <summary>
    /// 不在左侧导航栏里显示的页面标签（对应 MainWindow 各导航项的 Tag，如 legacyAccounts）。
    /// 在设置页勾选后立即生效并写盘，下次启动同样不显示这些页面，启动页也跳过它们。空列表 = 全部显示。
    /// </summary>
    public List<string>? HiddenNavPages { get; set; }
    /// <summary>记住的主窗口屏幕 X 坐标（物理像素）。</summary>
    public int? WindowX { get; set; }
    /// <summary>记住的主窗口屏幕 Y 坐标（物理像素）。</summary>
    public int? WindowY { get; set; }

    /// <summary>
    /// 已解析并持久化的 Steam 安装目录（含 steam.exe 的根目录）。首次启动自动检测后写入，之后直接复用，
    /// 不必每次上号重新检测。null/空表示尚未解析；失效（目录里找不到 steam.exe）时会重新自动检测，
    /// 仍找不到则弹框让用户手动选择。详见 <see cref="SteamPathCoordinator"/>。
    /// </summary>
    public string? SteamInstallPath { get; set; }

    /// <summary>唯一的 CS2 配装预设，供装备页面编辑与登录页一键装配。新用户用项目内置默认配装。</summary>
    public CsLoadoutPreset Loadout { get; set; } = CsLoadoutPreset.Default();

    /// <summary>「个性化」面板里设置的昵称，供登录页一键把账号资料设为该值。null/空表示不改昵称。</summary>
    public string? PersonaName { get; set; }

    /// <summary>「个性化」面板里设置的真实姓名（资料页 real_name 字段）。null/空表示不改。</summary>
    public string? ProfileRealName { get; set; }

    /// <summary>「个性化」面板里设置的概要（资料页 summary 字段，可多行）。null/空表示不改。</summary>
    public string? ProfileSummary { get; set; }

    /// <summary>是否在「一键个性化」完成后清空账号的曾用名记录。</summary>
    public bool ClearAliasHistoryOnPersonalize { get; set; }

    /// <summary>用户自定义账号分组定义（名称/排序）。成员关系存于各账号的 GroupIds，此处只存定义。</summary>
    public List<AccountGroup> Groups { get; set; } = [];

    /// <summary>新版账号管理页面独立使用的分组定义，与历史账号页面的 Groups 完全分开。</summary>
    public List<AccountGroup>? WhiteAccountGroups { get; set; }

    /// <summary>
    /// 账号管理页面上次选择的分组筛选：null=全部分组，特殊值=未分组，其他值为分组 ID。
    /// 与账号查询页面的筛选相互独立。
    /// </summary>
    public string? LegacyAccountManagementGroupFilterId { get; set; }

    /// <summary>是否在登录时把「来源账号」的 CS2 本地设置复制到要登录的账号。</summary>
    public bool Cs2SyncOnLogin { get; set; }

    /// <summary>登录成功后是否自动清除 CS2 创意工坊订阅（黑号卡密登录页流程）。</summary>
    public bool Cs2ClearWorkshopOnLogin { get; set; }

    /// <summary>登录成功后是否自动执行当前页面的一键装配流程。</summary>
    public bool Cs2ApplyLoadoutOnLogin { get; set; }

    /// <summary>登录成功后是否自动执行当前页面的一键个性化流程。</summary>
    public bool Cs2PersonalizeOnLogin { get; set; }

    /// <summary>上号前是否把 CS2 启动项写入目标账号的 userdata localconfig.vdf。</summary>
    public bool Cs2LaunchOptionsEnabled { get; set; }

    /// <summary>上号时套用的 CS2 启动参数。</summary>
    public string Cs2LaunchOptions { get; set; } = "-novid -high +fps_max 0";

    /// <summary>CS2 设置同步的「来源账号」SteamID64；空表示未选择。详见 <see cref="Cs2CloudService"/>。</summary>
    public string? Cs2SyncSourceSteamId { get; set; }

    /// <summary>更新检查使用的 GitHub 站点代码（direct / gh-proxy.org / v4.gh-proxy.org / v6.gh-proxy.org / cdn.gh-proxy.org），与 GitHubUpdateService.ProxySites 保持一致；未知值回退 direct。</summary>
    public string UpdateProxySite { get; set; } = "direct";

    /// <summary>Clash 外部控制器地址，例如 http://127.0.0.1:9097 或 https://host/api。</summary>
    public string? ClashApiUrl { get; set; }

    /// <summary>Clash 外部控制器密钥；空字符串表示该控制器未设置密钥。</summary>
    public string? ClashApiSecret { get; set; }

    /// <summary>上次选择的 Clash 代理组名称。</summary>
    public string? ClashProxyGroup { get; set; }

    /// <summary>账号查询时是否自动轮换 Clash 代理节点。</summary>
    public bool ClashAutoRotateEnabled { get; set; }

    /// <summary>每完成多少次账号查询后切换到 Clash 代理组中的下一个节点。</summary>
    public int ClashRotationCount { get; set; } = 10;

    /// <summary>账号查询与黑号登录是否使用「代理设置」里手动填写的代理，与 Clash 节点轮换相互独立。</summary>
    public bool ManualQueryProxyEnabled { get; set; }

    /// <summary>账号查询与黑号登录共用的手动代理地址列表；每项可包含一行或多行，host:port 默认按 HTTP 代理解析。</summary>
    public List<string>? ManualQueryProxyAddresses { get; set; } = [];

    /// <summary>账号查询与黑号登录各自累计多少次操作后切换到下一个手动代理。</summary>
    public int ManualQueryProxyRotationCount { get; set; } = 10;

    /// <summary>「账号查询」页的并发线程数；只要求至少为 1，不设置上限。</summary>
    public int AccountQueryThreadCount { get; set; } = 2;

    /// <summary>账号管理页「账号查询」标签最近一次完成整轮查询的本地时间。</summary>
    public DateTimeOffset? AccountQueryLastRunAt { get; set; }

    /// <summary>账号管理/查询页最近一次通过右键「登录」启动的账号快照。</summary>
    public string? LastLegacyLoginAccountIndex { get; set; }

    public string? LastLegacyLoginAccountName { get; set; }

    public string? LastLegacyLoginAccountPersonaName { get; set; }

    /// <summary>最近一次「每日数据备份」的日期（本地 yyyy-MM-dd）：同一天只备份一次。</summary>
    public string? LastDailyBackupDate { get; set; }

    /// <summary>
    /// 首次安装后是否已经展示过 GitHub Releases 最新更新日志。
    /// 默认 true，让缺少此字段的既有用户升级时不补弹；全新数据目录会在首次读取时显式设为 false。
    /// </summary>
    public bool HasShownInitialReleaseNotes { get; set; } = true;
}

// 与账号历史一致用 source generator：JsonSerializerDefaults.Web（camelCase、大小写不敏感），AOT 下可读写。
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(CsLoadoutPreset))]
[JsonSerializable(typeof(AccountGroup))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext;

