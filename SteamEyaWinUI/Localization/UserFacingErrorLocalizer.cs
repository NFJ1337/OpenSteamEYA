using System.Text.RegularExpressions;

namespace SteamEyaWinUI.Localization;

/// <summary>
/// 把底层 .NET、HTTP 和 Steam 服务透出的英文异常转换为当前界面语言。
/// 已本地化且不含英文错误句子的文案保持原样，避免覆盖具体的业务提示。
/// </summary>
internal static partial class UserFacingErrorLocalizer
{
    private static readonly string[] TimeoutMarkers =
    [
        "timed out",
        "timeout",
        "time out"
    ];

    private static readonly string[] NetworkMarkers =
    [
        "ssl",
        "tls",
        "connection",
        "connect",
        "network",
        "remote server",
        "httpclient",
        "sending the request",
        "name or service",
        "socket",
        "proxy",
        "certificate"
    ];

    private static readonly string[] FileAccessMarkers =
    [
        "access is denied",
        "access denied",
        "permission",
        "unauthorizedaccess",
        "cannot find the file",
        "could not find file",
        "being used by another process",
        "sharing violation"
    ];

    private static readonly string[] DataMarkers =
    [
        "json",
        "parse",
        "deserialize",
        "unexpected token",
        "invalid data",
        "end of data"
    ];

    private static readonly string[] StrongEnglishErrorMarkers =
    [
        "unauthorized",
        "forbidden",
        "failed",
        "unable",
        "invalid",
        "denied",
        "rejected",
        "unavailable",
        "expired",
        "timeout",
        "timed out",
        "error",
        "exception",
        "not found",
        "does not exist"
    ];

    public static string Localize(string message)
    {
        var text = message.Trim();
        if (text.Length == 0 ||
            string.Equals(Loc.CurrentCode, "en", StringComparison.OrdinalIgnoreCase) ||
            !LooksLikeUntranslatedEnglish(text))
        {
            return text;
        }

        if (ContainsAny(text, TimeoutMarkers))
        {
            return Loc.T("Login_Error_Localized_Timeout");
        }

        if (ContainsAny(text, NetworkMarkers))
        {
            return Loc.T("Login_Error_Localized_Network");
        }

        if (ContainsAny(text, FileAccessMarkers))
        {
            return Loc.T("Login_Error_Localized_FileAccess");
        }

        if (ContainsAny(text, DataMarkers))
        {
            return Loc.T("Login_Error_Localized_Data");
        }

        return Loc.T("Login_Error_Localized_Generic");
    }

    private static bool LooksLikeUntranslatedEnglish(string text)
    {
        if (!ContainsCjk(text))
        {
            // 当前语言不是英文时，纯英文异常原文一律不直接显示。
            return text.Any(character =>
                character is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
        }

        if (ContainsAny(text, StrongEnglishErrorMarkers))
        {
            return true;
        }

        var matches = EnglishErrorWords().Matches(text);
        if (matches.Count == 0)
        {
            return false;
        }

        // 中英混排时要求至少命中两个错误词，避免把 “Steam”“VDF”等正常专有名词
        // 误判为未本地化文案；明确的错误词在上一分支已经单独处理。
        return matches.Count >= 2;
    }

    private static bool ContainsAny(string text, IReadOnlyList<string> markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsCjk(string text) =>
        text.Any(character => character is >= '\u3400' and <= '\u9FFF');

    [GeneratedRegex(
        @"\b(?:the|a|an|could|cannot|can't|failed|unable|invalid|denied|rejected|unavailable|expired|request|response|connection|server|operation|object|value|file|directory|path|socket|host|network|timeout|timed|error|exception|not\s+found|does\s+not\s+exist)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishErrorWords();
}
