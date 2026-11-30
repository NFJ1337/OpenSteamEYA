using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SteamEyaWinUI.Localization;

namespace SteamEyaWinUI.Services;

internal static class FormatHelper
{
    /// <summary>修正令牌头部常见的大小写粘贴错误（EyAi → eyAi）。</summary>
    public static string NormalizeToken(string token)
    {
        return token.Replace(
            "EyAidHlwIjogIkpXVCIsICJhbGciOiAiRWREU0EiIH0",
            "eyAidHlwIjogIkpXVCIsICJhbGciOiAiRWREU0EiIH0",
            StringComparison.Ordinal);
    }

    public static string FormatRemaining(TimeSpan remaining)
    {
        return Loc.Tf("Format_Remaining_Format", Math.Floor(remaining.TotalDays), remaining.Hours, remaining.Minutes);
    }

    public static string FormatDateTime(DateTimeOffset value)
    {
        return value == default
            ? Loc.T("Format_DateTime_Unknown")
            : value.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    }

    public static string FormatCs2PlaytimeText(double? hours)
    {
        if (!hours.HasValue || double.IsNaN(hours.Value) || double.IsInfinity(hours.Value))
        {
            return "-";
        }

        var totalMinutes = Math.Max(
            0,
            (long)Math.Round(hours.Value * 60d, MidpointRounding.AwayFromZero));
        if (totalMinutes < 60)
        {
            return Loc.Tf("Legacy_Cs2Playtime_Minutes_Format", totalMinutes);
        }

        var wholeHours = totalMinutes / 60;
        var remainingMinutes = totalMinutes % 60;
        return remainingMinutes == 0
            ? Loc.Tf("Legacy_Cs2Playtime_Hours_Format", wholeHours)
            : Loc.Tf(
                "Legacy_Cs2Playtime_HoursMinutes_Format",
                wholeHours,
                remainingMinutes);
    }

    /// <summary>优先分达到此等级才能打优先匹配。</summary>
    public const int MinimumPremierLevel = 10;

    public static string FormatDuration(uint seconds)
    {
        var days = seconds / 86400;
        var hours = seconds % 86400 / 3600;
        var minutes = seconds % 3600 / 60;
        var parts = new List<string>();

        if (days > 0)
        {
            parts.Add(Loc.Tf("Format_Duration_Days_Format", days));
        }

        if (hours > 0)
        {
            parts.Add(Loc.Tf("Format_Duration_Hours_Format", hours));
        }

        if (minutes > 0)
        {
            parts.Add(Loc.Tf("Format_Duration_Minutes_Format", minutes));
        }

        return parts.Count > 0 ? string.Join("", parts) : Loc.Tf("Format_Duration_Seconds_Format", seconds);
    }

    // 已知的 GC 冷却原因码映射为可读文案；未知码保留 "原因 N"；
    // reason 为 null（GC 未给原因码）返回空串，由 FormatCooldownText 据此省略原因括号，
    // 保持历史侧"无原因码则不显示原因"的旧观感（而非误导性的"原因 0"）。
    public static string DescribePenaltyReason(uint? reason) => reason switch
    {
        null => "",
        6 => Loc.T("Format_Penalty_CompetitiveCooldown"),
        7 => Loc.T("Format_Penalty_Abandon"),
        22 => "vaclive",
        23 => Loc.T("Format_Penalty_VacNet"),
        _ => Loc.Tf("Format_Penalty_Reason_Format", reason.Value)
    };

    /// <param name="seconds">冷却剩余秒数；null 表示 GC 未下发（未知）。</param>
    /// <param name="unknownText">seconds 为 null 时的文案（两处调用方措辞不同，参数化）。</param>
    public static string FormatCooldownText(uint? seconds, uint? reason, string unknownText)
    {
        if (seconds is null)
        {
            return unknownText;
        }

        // seconds > int.MaxValue 说明它本是“负的剩余秒数”被当无符号读出的天文数字（冷却其实已过期）。
        // 兜底拦下，避免历史里早先存下的坏值仍显示成“49707天…”。
        if (seconds == 0 || seconds > int.MaxValue)
        {
            return Loc.T("Format_Cooldown_None");
        }

        var duration = FormatDuration(seconds.Value);
        var description = DescribePenaltyReason(reason);
        return description.Length > 0 ? Loc.Tf("Format_Cooldown_WithReason_Format", duration, description) : duration;
    }

    /// <summary>秒级倒计时文案（天/时/分/秒），供实时递减的冷却倒计时使用；语义同 FormatCooldownText。</summary>
    public static string FormatCooldownCountdownText(uint? seconds, uint? reason, string unknownText)
    {
        if (seconds is null)
        {
            return unknownText;
        }

        if (seconds == 0 || seconds > int.MaxValue)
        {
            return Loc.T("Format_Cooldown_None");
        }

        var countdown = FormatCountdown(seconds.Value);
        var description = DescribePenaltyReason(reason);
        return description.Length > 0 ? Loc.Tf("Format_Cooldown_WithReason_Format", countdown, description) : countdown;
    }

    /// <summary>账号管理“冷却时间”列专用：与实时倒计时相同，但省略末尾的秒。</summary>
    public static string FormatCooldownCountdownTextWithoutSeconds(uint? seconds, uint? reason, string unknownText)
    {
        if (seconds is null)
        {
            return unknownText;
        }

        if (seconds == 0 || seconds > int.MaxValue)
        {
            return Loc.T("Format_Cooldown_None");
        }

        var countdown = FormatCountdownWithoutSeconds(seconds.Value);
        var description = DescribePenaltyReason(reason);
        return description.Length > 0
            ? Loc.Tf("Format_Cooldown_WithReason_Format", countdown, description)
            : countdown;
    }

    /// <summary>把秒数渲染成带秒的倒计时串（省略前导为零的高位单位，始终显示秒）。</summary>
    public static string FormatCountdown(uint seconds)
    {
        var days = seconds / 86400;
        var hours = seconds % 86400 / 3600;
        var minutes = seconds % 3600 / 60;
        var secs = seconds % 60;

        if (days > 0)
        {
            return Loc.Tf("Format_Countdown_DHMS_Format", days, hours, minutes, secs);
        }

        if (hours > 0)
        {
            return Loc.Tf("Format_Countdown_HMS_Format", hours, minutes, secs);
        }

        return minutes > 0
            ? Loc.Tf("Format_Countdown_MS_Format", minutes, secs)
            : Loc.Tf("Format_Countdown_S_Format", secs);
    }

    private static string FormatCountdownWithoutSeconds(uint seconds)
    {
        var days = seconds / 86400;
        var hours = seconds % 86400 / 3600;
        var minutes = seconds % 3600 / 60;

        if (days > 0)
        {
            return Loc.Tf("Format_Countdown_DHM_Format", days, hours, minutes);
        }

        if (hours > 0)
        {
            return Loc.Tf("Format_Countdown_HM_Format", hours, minutes);
        }

        return minutes > 0
            ? Loc.Tf("Format_Countdown_M_Format", minutes)
            : Loc.T("Format_Countdown_LessThanMinute");
    }

    /// <param name="vacBanned">GC VAC 标记：null 未知 / 0 无 / 其他 有标记。</param>
    /// <param name="unknownText">vacBanned 为 null 时的文案。</param>
    public static string FormatGcVacText(int? vacBanned, string unknownText) => vacBanned switch
    {
        null => unknownText,
        0 => Loc.T("Format_GcVac_None"),
        _ => Loc.T("Format_GcVac_Flagged")
    };

    public static string FormatCooldownStatusText(
        uint? seconds,
        uint? reason,
        int? vacBanned,
        string cooldownUnknownText,
        string vacUnknownText) =>
        Loc.Tf(
            "Format_CooldownStatus_Format",
            FormatCooldownText(seconds, reason, cooldownUnknownText),
            FormatGcVacText(vacBanned, vacUnknownText));

    /// <param name="level">CS 玩家等级；null 时返回 <paramref name="unknownText"/>。</param>
    public static string FormatPlayerLevelText(int? level, string unknownText)
    {
        if (!level.HasValue)
        {
            return unknownText;
        }

        var status = level.Value >= MinimumPremierLevel
            ? Loc.T("Format_PlayerLevel_Eligible")
            : Loc.Tf("Format_PlayerLevel_Below_Format", MinimumPremierLevel);

        return Loc.Tf("Format_PlayerLevel_Format", level.Value, status);
    }

    public static string FormatFileSize(long? bytes)
    {
        if (!bytes.HasValue)
        {
            return Loc.T("Format_FileSize_Unknown");
        }

        return bytes.Value >= 1024 * 1024
            ? $"{bytes.Value / 1024d / 1024d:F2} MB"
            : $"{bytes.Value / 1024d:F0} KB";
    }

    public static Brush GetStatusBrush(InfoBarSeverity severity)
    {
        var resourceKey = severity switch
        {
            InfoBarSeverity.Success => "SystemFillColorSuccessBrush",
            InfoBarSeverity.Error => "SystemFillColorCriticalBrush",
            _ => "TextFillColorSecondaryBrush"
        };

        // 主题设在窗口根元素上（MainWindow.ApplyTheme），Application.Resources 直查永远拿到启动时的
        // 浅色变体，深色模式下状态文字会黑字压深底；故按根元素 ActualTheme 到合并字典的主题字典里取。
        if (TryFindThemeBrush(resourceKey) is { } themedBrush)
        {
            return themedBrush;
        }

        if (Application.Current.Resources.TryGetValue(resourceKey, out var resource) &&
            resource is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    /// <summary>
    /// 警示色画刷（Caution 主题色）。<see cref="GetStatusBrush"/> 的 Informational 档是次要文本色，
    /// 拿来当强调色会与正文同色，故单个核验模块的「需要注意」档单独走这里。
    /// </summary>
    public static Brush GetWarningBrush()
    {
        if (TryFindThemeBrush("SystemFillColorCautionBrush") is { } themedBrush)
        {
            return themedBrush;
        }

        if (Application.Current.Resources.TryGetValue("SystemFillColorCautionBrush", out var resource) &&
            resource is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Orange);
    }
    /// <summary>
    /// 主题感知的正文前景色。核验模块的值文本始终显式设置 Foreground（按状态换色），
    /// 「正常值」这一档需要与页面默认正文同色，故这里单独取 TextFillColorPrimaryBrush。
    /// </summary>
    public static Brush GetPrimaryTextBrush()
    {
        if (Application.Current.Resources.TryGetValue("AuroraTextBodyBrush", out var appResource) &&
            appResource is Brush appBrush)
        {
            return appBrush;
        }

        if (TryFindThemeBrush("TextFillColorPrimaryBrush") is { } themedBrush)
        {
            return themedBrush;
        }

        if (Application.Current.Resources.TryGetValue("TextFillColorPrimaryBrush", out var resource) &&
            resource is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Microsoft.UI.Colors.Black);
    }
    /// <summary>主题感知的弱化正文色（AuroraTextMutedBrush）：状态列里「已验号/验号失败」这些档沿用页面原来的颜色。</summary>
    public static Brush GetMutedTextBrush()
    {
        if (TryFindThemeBrush("AuroraTextMutedBrush") is { } themedBrush)
        {
            return themedBrush;
        }

        if (Application.Current.Resources.TryGetValue("AuroraTextMutedBrush", out var resource) &&
            resource is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x63, 0x66, 0xF1));
    }
    /// <summary>按当前实际主题在 XamlControlsResources 的主题字典中查找画刷；找不到返回 null。</summary>
    private static Brush? TryFindThemeBrush(string key)
    {
        var dark = App.ActualTheme == ElementTheme.Dark;
        foreach (var merged in Application.Current.Resources.MergedDictionaries)
        {
            // WinUI 的主题字典键为 Default(=Light)/Light/Dark，浅色两个键都试一下。
            var themeKeys = dark ? new[] { "Dark" } : new[] { "Light", "Default" };
            foreach (var themeKey in themeKeys)
            {
                if (merged.ThemeDictionaries.TryGetValue(themeKey, out var dictObj) &&
                    dictObj is ResourceDictionary themeDict &&
                    themeDict.TryGetValue(key, out var value) &&
                    value is Brush brush)
                {
                    return brush;
                }
            }
        }

        return null;
    }
}
