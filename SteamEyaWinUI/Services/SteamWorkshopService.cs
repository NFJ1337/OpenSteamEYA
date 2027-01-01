using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using SteamEyaWinUI.Localization;

namespace SteamEyaWinUI.Services;

internal sealed partial class SteamWorkshopService
{
    // 要清理创意工坊订阅的游戏：730 = CS2，431960 = Wallpaper Engine。
    private static readonly uint[] AppIds = [730, 431960];

    // 取消订阅改为并发 HTTP（steamcommunity 的 unsubscribe 端点），比逐个走 CM 协议快很多。
    // 限并发数，既快又不至于把 steamcommunity 打到限流。
    private const int MaxConcurrentUnsubscribes = 5;

    /// <summary>批量兜底成功时返回该值：订阅数量未知，界面改用不含计数的成功提示。</summary>
    internal const int BulkFallbackClearedResult = -1;

    private readonly JwtTokenService _jwtTokenService = new();

    // 关闭自动重定向：steamLoginSecure（含 access token）是手动加在 Cookie 头上的，
    // .NET 自动跳转只剥 Authorization 不剥手动 Cookie 头，3xx 指向任意域名时 token 会原样外泄。
    // 改为手动跟随，只允许 steamcommunity.com 内部的 https 跳转（见 SendFollowingRedirectsAsync）。
    private static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static HttpClient CurrentHttpClient
    {
        get
        {
            var transport = ManualQueryProxyService.ActiveBlackLoginTransport;
            return transport?.WebProxy is null ? HttpClient : transport.HttpClient;
        }
    }

    private static IWebProxy? CurrentWebProxy =>
        ManualQueryProxyService.ActiveBlackLoginTransport?.WebProxy;

    private const int MaxRedirects = 3;

    public async Task<int> ClearSubscriptionsAsync(
        string eyaToken,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(Loc.T("Workshop_Progress_ValidatingToken"));
        var token = _jwtTokenService.Validate(eyaToken);
        return await ClearSubscriptionsWithRefreshTokenAsync(eyaToken, token.SteamId, progress, cancellationToken);
    }

    /// <summary>
    /// 用 refresh token 清订阅。不要求是 EYA 的 JWT——账号+密码登录换到的 refresh token 同样可用
    /// （账号管理页「登录」之后顺手清创意工坊走这条，不必依赖账号里存的令牌是否还有效）。
    /// </summary>
    public async Task<int> ClearSubscriptionsWithRefreshTokenAsync(
        string refreshToken,
        string steamId,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var cmClient = new SteamCmClient(CurrentHttpClient, CurrentWebProxy);

        progress?.Report(Loc.T("Workshop_Progress_Connecting"));
        await cmClient.ConnectAndLogOnAsync(refreshToken, steamId, cancellationToken);

        progress?.Report(Loc.Tf("Workshop_Progress_LoggedIn_Format", steamId));
        progress?.Report(Loc.T("Workshop_Progress_GettingWebSession"));
        var session = await SteamWebSession.BuildAsync(cmClient, refreshToken, steamId, cancellationToken);

        progress?.Report(Loc.T("Workshop_Progress_GettingSubscriptions"));
        var items = new List<(uint AppId, string Id, string Title)>();
        var failedAppIds = new HashSet<uint>();
        foreach (var appId in AppIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (ids, titles) = await EnumerateSubscriptionsAsync(
                    appId, steamId, session.CookieHeader, cancellationToken);
                foreach (var id in ids)
                {
                    items.Add((appId, id, titles.GetValueOrDefault(id, "")));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failedAppIds.Add(appId);
                AppLog.Warn($"创意工坊订阅枚举失败（AppID {appId}），将尝试批量兜底：{ex.Message}");
            }
        }

        if (items.Count == 0 && failedAppIds.Count == 0)
        {
            progress?.Report(Loc.T("Workshop_Progress_NoSubscriptions"));
            return 0;
        }

        if (items.Count > 0)
        {
            progress?.Report(Loc.Tf("Workshop_Progress_FoundSubscriptions_Format", items.Count));
        }

        var unsubscribed = 0;
        var processed = 0;
        var failedItemAppIds = new ConcurrentDictionary<uint, byte>();
        using var throttle = new SemaphoreSlim(MaxConcurrentUnsubscribes);

        async Task UnsubscribeOneAsync(uint appId, string id, string title)
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (ok, status) = await UnsubscribeViaWebAsync(
                    appId, id, session.CookieHeader, session.SessionId, cancellationToken);
                var current = Interlocked.Increment(ref processed);

                if (ok)
                {
                    Interlocked.Increment(ref unsubscribed);
                    progress?.Report(Loc.Tf("Workshop_Progress_ItemUnsubscribed_Format",
                        current, items.Count, id, title));
                }
                else
                {
                    failedItemAppIds.TryAdd(appId, 0);
                    progress?.Report(Loc.Tf("Workshop_Progress_ItemFailed_Format",
                        current, items.Count, id, title, status));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var current = Interlocked.Increment(ref processed);
                failedItemAppIds.TryAdd(appId, 0);
                AppLog.Warn($"创意工坊单项退订失败（AppID {appId}，项目 {id}）：{ex.Message}");
                progress?.Report(Loc.Tf(
                    "Workshop_Progress_ItemException_Format",
                    current,
                    items.Count,
                    id,
                    title,
                    ex.GetBaseException().Message));
            }
            finally
            {
                throttle.Release();
            }
        }

        if (items.Count > 0)
        {
            await Task.WhenAll(items.Select(item => UnsubscribeOneAsync(item.AppId, item.Id, item.Title)));
            progress?.Report(Loc.Tf("Workshop_Progress_Done_Format", unsubscribed, items.Count - unsubscribed));
        }

        var fallbackAppIds = failedAppIds
            .Concat(failedItemAppIds.Keys)
            .Distinct()
            .Order()
            .ToArray();
        if (fallbackAppIds.Length > 0)
        {
            progress?.Report(Loc.Tf("Workshop_Progress_BulkFallback_Format", fallbackAppIds.Length));
            var fallbackFailures = new List<uint>();
            foreach (var appId in fallbackAppIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var (ok, status) = await UnsubscribeAllViaWebAsync(
                        appId,
                        session.CookieHeader,
                        session.SessionId,
                        cancellationToken);
                    if (!ok)
                    {
                        fallbackFailures.Add(appId);
                        AppLog.Warn($"创意工坊批量兜底失败（AppID {appId}）：HTTP {status}");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fallbackFailures.Add(appId);
                    AppLog.Warn($"创意工坊批量兜底异常（AppID {appId}）：{ex.Message}");
                }
            }

            if (fallbackFailures.Count > 0)
            {
                throw new InvalidOperationException(Loc.Tf(
                    "Workshop_Error_BulkFallbackFailed_Format",
                    string.Join(", ", fallbackFailures)));
            }

            progress?.Report(Loc.Tf(
                "Workshop_Progress_BulkFallbackDone_Format",
                fallbackAppIds.Length));
            return BulkFallbackClearedResult;
        }

        return unsubscribed;
    }

    // 通过 steamcommunity 的 unsubscribe 端点取消单个订阅。POST 体里的 sessionid 必须与 cookie 里的一致。
    // 句柄关闭了自动跳转：会话失效会被导向 3xx，IsSuccessStatusCode(2xx) 自然判为失败，不会误报成功。
    private static async Task<(bool Ok, int Status)> UnsubscribeViaWebAsync(
        uint appId,
        string fileId,
        string cookieHeader,
        string sessionId,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "https://steamcommunity.com/sharedfiles/unsubscribe");
        request.Headers.Add("Cookie", cookieHeader);
        request.Headers.Add("User-Agent", "Mozilla/5.0");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["appid"] = appId.ToString(),
            ["id"] = fileId,
            ["sessionid"] = sessionId
        });

        using var response = await CurrentHttpClient.SendAsync(request, cancellationToken);
        return (response.IsSuccessStatusCode, (int)response.StatusCode);
    }

    /// <summary>
    /// 与奶味上号器相同的批量兜底：按 AppID 一次性清空该账号在该游戏下的全部创意工坊订阅。
    /// 仅在逐项枚举或退订失败时调用。
    /// </summary>
    private static async Task<(bool Ok, int Status)> UnsubscribeAllViaWebAsync(
        uint appId,
        string cookieHeader,
        string sessionId,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "https://steamcommunity.com/sharedfiles/unsubscribeall");
        request.Headers.Add("Cookie", cookieHeader);
        request.Headers.Add("User-Agent", "Mozilla/5.0");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["appid"] = appId.ToString(),
            ["sessionid"] = sessionId
        });

        using var response = await CurrentHttpClient.SendAsync(request, cancellationToken);
        return (response.IsSuccessStatusCode, (int)response.StatusCode);
    }

    private static async Task<(List<string> ids, Dictionary<string, string> titles)> EnumerateSubscriptionsAsync(
        uint appId,
        string steamId,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var titles = new Dictionary<string, string>();
        var page = 1;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var url = $"https://steamcommunity.com/profiles/{steamId}/myworkshopfiles/"
                + $"?appid={appId}&browsefilter=mysubscriptions&numperpage=30&p={page}&l=english";

            using var response = await SendFollowingRedirectsAsync(
                HttpMethod.Get,
                new Uri(url),
                cookieHeader,
                cancellationToken);

            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(cancellationToken);

            foreach (Match match in SubscriptionIdRegex().Matches(html))
            {
                var id = match.Groups[1].Value;
                if (!ids.Contains(id))
                {
                    ids.Add(id);
                }
            }

            foreach (Match match in SubscriptionTitleRegex().Matches(html))
            {
                titles[match.Groups[1].Value] = WebUtility.HtmlDecode(match.Groups[2].Value.Trim());
            }

            var totalMatch = TotalEntriesRegex().Match(html);
            var total = totalMatch.Success
                ? int.Parse(totalMatch.Groups[1].Value.Replace(",", "", StringComparison.Ordinal))
                : ids.Count;

            if (ids.Count >= total || !html.Contains("workshopItemPreviewHolder", StringComparison.Ordinal))
            {
                break;
            }

            page++;
            await Task.Delay(400, cancellationToken);
        }

        return (ids, titles);
    }

    /// <summary>
    /// 发送请求并手动跟随重定向。仅跟随指向 steamcommunity.com（或其子域）的 https 跳转，
    /// 跟随时保留 Cookie 头；任何其他跳转目标都按会话失效处理，避免 access token 外泄到外部域名。
    /// 设置了个性化 URL 的账号枚举创意工坊时会从 /profiles/{id}/... 302 到 /id/{vanity}/...，属合法跳转。
    /// </summary>
    private static async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        HttpMethod method,
        Uri requestUri,
        string cookieHeader,
        CancellationToken cancellationToken)
    {
        var current = requestUri;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(method, current);
            request.Headers.Add("Cookie", cookieHeader);
            request.Headers.Add("User-Agent", "Mozilla/5.0");

            var response = await CurrentHttpClient.SendAsync(request, cancellationToken);

            if (response.StatusCode is not (>= HttpStatusCode.Ambiguous and < HttpStatusCode.BadRequest))
            {
                return response;
            }

            // 3xx：自行决定是否跟随，决定前先把这一跳的响应释放掉。
            var location = response.Headers.Location;
            response.Dispose();

            if (location is null)
            {
                throw new InvalidOperationException(Loc.T("Workshop_Error_RedirectNoLocation"));
            }

            // Location 可能是相对地址（如 /id/{vanity}/...），基于当前 Uri 解析为绝对地址。
            var target = new Uri(current, location);

            if (hop >= MaxRedirects)
            {
                throw new InvalidOperationException(Loc.T("Workshop_Error_TooManyRedirects"));
            }

            if (!IsTrustedSteamCommunityUri(target))
            {
                // 跳出 steamcommunity.com 通常意味着 access token 不被接受、被导向登录页等。
                throw new InvalidOperationException(Loc.T("Workshop_Error_RedirectedExternal"));
            }

            current = target;
        }
    }

    /// <summary>判断目标是否为可安全携带 Cookie 跟随的 https + steamcommunity.com（或其子域）地址。</summary>
    private static bool IsTrustedSteamCommunityUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return string.Equals(host, "steamcommunity.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"filedetails/\?id=(\d+)""[^>]*><div class=""workshopItemPreviewHolder", RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionIdRegex();

    [GeneratedRegex(@"filedetails/\?id=(\d+)""[^>]*><div class=""workshopItemTitle"">([^<]*)<", RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionTitleRegex();

    [GeneratedRegex(@"of ([\d,]+) entries", RegexOptions.CultureInvariant)]
    private static partial Regex TotalEntriesRegex();
}
