using System.Diagnostics;
using System.Net;
using System.Text;

namespace SteamEyaWinUI.Services;

internal sealed record ManualProxyEndpoint(
    string DisplayName,
    Uri Address,
    string? UserName,
    string? Password)
{
    public IWebProxy CreateWebProxy()
    {
        var proxy = new WebProxy(Address)
        {
            BypassProxyOnLocal = false
        };
        if (!string.IsNullOrWhiteSpace(UserName))
        {
            proxy.Credentials = new NetworkCredential(UserName, Password ?? string.Empty);
        }

        return proxy;
    }
}

internal sealed record ManualProxyParseResult(
    IReadOnlyList<ManualProxyEndpoint> Endpoints,
    int InvalidCount);

internal sealed record ManualProxyTestFailure(string DisplayName, string Error);

internal sealed record ManualProxyTestSummary(
    int ConfiguredCount,
    int ValidCount,
    double AverageLatencyMilliseconds,
    IReadOnlyList<ManualProxyTestFailure> Failures);

/// <summary>一次账号查询专用的 HTTP/CM 代理上下文；未启用时沿用系统代理。</summary>
internal sealed partial class ManualQueryProxyTransport : IDisposable
{
    private readonly bool _ownsHttpClient;

    public ManualQueryProxyTransport(
        HttpClient httpClient,
        IWebProxy? webProxy,
        string? displayName,
        bool ownsHttpClient)
    {
        HttpClient = httpClient;
        WebProxy = webProxy;
        DisplayName = displayName;
        _ownsHttpClient = ownsHttpClient;
    }

    public HttpClient HttpClient { get; }

    public IWebProxy? WebProxy { get; }

    public string? DisplayName { get; }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            HttpClient.Dispose();
        }
    }
}

/// <summary>
/// 「选项配置 → 代理设置」的解析、轮换和连通性检测。
/// 账号查询与黑号登录共用这里的代理选择规则；两边的轮换计数彼此独立。
/// </summary>
internal static partial class ManualQueryProxyService
{
    private const int TestTimeoutSeconds = 8;
    private const int TestConcurrency = 8;
    private const string TestUrl =
        "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v0001/?format=json&cellid=0&cmtype=websockets";

    private static readonly HashSet<string> AllowedSchemes =
        new(StringComparer.OrdinalIgnoreCase) { "http", "https", "socks4", "socks4a", "socks5" };

    private static readonly object StateGate = new();
    private static readonly object WarningGate = new();
    private static readonly HttpClient SystemHttpClient = CreateHttpClient(proxy: null);
    private static readonly RotationState AccountQueryRotation = new();
    private static readonly RotationState BlackLoginRotation = new();
    private static readonly AsyncLocal<ManualQueryProxyTransport?> BlackLoginTransport = new();
    private static string? _lastWarningSignature;

    public static ManualQueryProxyTransport CreateTransportForAccountQuery()
    {
        var settings = AppState.SettingsService.Load();
        var endpoint = SelectEndpointForOperation(settings, AccountQueryRotation, "账号查询");
        IWebProxy? proxy = endpoint?.CreateWebProxy();
        var client = proxy is null ? SystemHttpClient : CreateHttpClient(proxy);
        return new ManualQueryProxyTransport(
            client,
            proxy,
            endpoint?.DisplayName,
            ownsHttpClient: proxy is not null);
    }

    /// <summary>手动代理连接失败时用于重试的 Windows 系统代理上下文。</summary>
    public static ManualQueryProxyTransport CreateSystemProxyTransportForRecovery() =>
        new(SystemHttpClient, null, "系统代理", ownsHttpClient: false);

    /// <summary>
    /// 黑号登录的一次用户操作共用一个代理上下文；手动代理未启用或无效时沿用系统代理，
    /// 因此 Clash 已接管系统代理/TUN 时会自然走 Clash。并发/嵌套调用复用最外层选择。
    /// </summary>
    public static IDisposable BeginBlackLoginScope()
    {
        if (BlackLoginTransport.Value is not null)
        {
            return NoopDisposable.Instance;
        }

        var transport = CreateTransportForBlackLogin();
        BlackLoginTransport.Value = transport;
        return new BlackLoginScope(transport);
    }

    public static ManualQueryProxyTransport? ActiveBlackLoginTransport =>
        BlackLoginTransport.Value;

    /// <summary>
    /// 仅当前黑号登录作用域选中了手动代理时创建专用客户端；返回 null 表示继续使用调用方
    /// 原本的 HttpClient（其默认行为就是使用 Windows 系统代理）。
    /// </summary>
    public static HttpClient? TryCreateBlackLoginHttpClient(
        TimeSpan timeout,
        bool useCookies = false,
        bool allowAutoRedirect = false)
    {
        var proxy = BlackLoginTransport.Value?.WebProxy;
        return proxy is null
            ? null
            : CreateHttpClient(
                proxy,
                timeout,
                useCookies,
                allowAutoRedirect);
    }

    private static ManualQueryProxyTransport CreateTransportForBlackLogin()
    {
        var settings = AppState.SettingsService.Load();
        var endpoint = SelectEndpointForOperation(settings, BlackLoginRotation, "黑号登录");
        IWebProxy? proxy = endpoint?.CreateWebProxy();
        var client = proxy is null ? SystemHttpClient : CreateHttpClient(proxy);
        return new ManualQueryProxyTransport(
            client,
            proxy,
            endpoint?.DisplayName,
            ownsHttpClient: proxy is not null);
    }

    public static ManualProxyParseResult Parse(IEnumerable<string>? values)
    {
        var endpoints = new List<ManualProxyEndpoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalidCount = 0;

        foreach (var line in EnumerateLines(values ?? Array.Empty<string>()))
        {
            if (!TryParseLine(line, out var endpoint))
            {
                invalidCount++;
                continue;
            }

            var identity =
                $"{endpoint.Address.AbsoluteUri}\n{endpoint.UserName}\n{endpoint.Password}";
            if (seen.Add(identity))
            {
                endpoints.Add(endpoint);
            }
        }

        return new ManualProxyParseResult(endpoints, invalidCount);
    }

    public static IReadOnlyList<string> NormalizeLinesForStorage(string? text) =>
        EnumerateLines(text is null ? Array.Empty<string>() : new[] { text }).ToList();

    public static string FormatLines(IEnumerable<string>? values) =>
        string.Join(Environment.NewLine, NormalizeLinesForStorage(
            string.Join(Environment.NewLine, values ?? Array.Empty<string>())));

    public static async Task<ManualProxyTestSummary> TestProxiesAsync(
        string? text,
        CancellationToken cancellationToken)
    {
        var parsed = Parse(text is null ? Array.Empty<string>() : new[] { text });
        if (parsed.Endpoints.Count == 0)
        {
            return new ManualProxyTestSummary(
                parsed.InvalidCount,
                0,
                0,
                []);
        }

        using var gate = new SemaphoreSlim(TestConcurrency, TestConcurrency);
        var tasks = parsed.Endpoints
            .Select(endpoint => TestEndpointAsync(endpoint, gate, cancellationToken))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        var valid = results.Where(result => result.Success).ToArray();
        var failures = results
            .Where(result => !result.Success)
            .Select(result => new ManualProxyTestFailure(
                result.Endpoint.DisplayName,
                result.Error ?? "unknown"))
            .ToArray();

        return new ManualProxyTestSummary(
            parsed.Endpoints.Count + parsed.InvalidCount,
            valid.Length,
            valid.Length == 0 ? 0 : valid.Average(result => result.ElapsedMilliseconds),
            failures);
    }

    private static ManualProxyEndpoint? SelectEndpointForOperation(
        AppSettings settings,
        RotationState state,
        string operationName)
    {
        if (!settings.ManualQueryProxyEnabled)
        {
            lock (StateGate)
            {
                state.Signature = string.Empty;
                state.CurrentIndex = 0;
                state.QueriesOnCurrentProxy = 0;
            }

            return null;
        }

        var parsed = Parse(settings.ManualQueryProxyAddresses);
        if (parsed.Endpoints.Count == 0)
        {
            WarnOnce(
                $"{operationName}|{settings.ManualQueryProxyRotationCount}|{string.Join('\n', settings.ManualQueryProxyAddresses ?? [])}",
                $"手动代理已启用，但代理地址为空或格式无效；本次{operationName}回退到系统代理。");
            return null;
        }

        var interval = Math.Max(1, settings.ManualQueryProxyRotationCount);
        var signature = BuildStateSignature(parsed.Endpoints, interval);

        lock (StateGate)
        {
            if (!string.Equals(state.Signature, signature, StringComparison.Ordinal))
            {
                state.Signature = signature;
                state.CurrentIndex = 0;
                state.QueriesOnCurrentProxy = 0;
            }

            if (state.QueriesOnCurrentProxy >= interval)
            {
                state.CurrentIndex = (state.CurrentIndex + 1) % parsed.Endpoints.Count;
                state.QueriesOnCurrentProxy = 0;
            }

            var endpoint = parsed.Endpoints[state.CurrentIndex];
            state.QueriesOnCurrentProxy++;
            return endpoint;
        }
    }

    private static void WarnOnce(string signature, string message)
    {
        lock (WarningGate)
        {
            if (string.Equals(_lastWarningSignature, signature, StringComparison.Ordinal))
            {
                return;
            }

            _lastWarningSignature = signature;
        }

        AppLog.Warn(message);
    }

    private static string BuildStateSignature(
        IReadOnlyList<ManualProxyEndpoint> endpoints,
        int interval)
    {
        var builder = new StringBuilder(interval.ToString());
        foreach (var endpoint in endpoints)
        {
            builder
                .Append('\n')
                .Append(endpoint.Address.AbsoluteUri)
                .Append('|')
                .Append(endpoint.UserName)
                .Append('|')
                .Append(endpoint.Password);
        }

        return builder.ToString();
    }

    private static IEnumerable<string> EnumerateLines(IEnumerable<string> values)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var rawLine in value.Replace("\r\n", "\n", StringComparison.Ordinal)
                         .Replace('\r', '\n')
                         .Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 ||
                    line.StartsWith('#') ||
                    line.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return line;
            }
        }
    }

    private static bool TryParseLine(string line, out ManualProxyEndpoint endpoint)
    {
        endpoint = null!;
        var candidate = line.Trim();
        if (candidate.Contains(';'))
        {
            // 分号列表通常是系统代理的“绕过地址”，不是可连接的代理服务器。
            return false;
        }

        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = $"http://{candidate}";
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var address) ||
            !AllowedSchemes.Contains(address.Scheme) ||
            string.IsNullOrWhiteSpace(address.Host) ||
            address.Host.Contains('*') ||
            address.Port is < 1 or > 65535 ||
            !string.IsNullOrEmpty(address.Query) ||
            !string.IsNullOrEmpty(address.Fragment) ||
            (!string.IsNullOrEmpty(address.AbsolutePath) &&
             !string.Equals(address.AbsolutePath, "/", StringComparison.Ordinal)))
        {
            return false;
        }

        string? userName = null;
        string? password = null;
        if (!string.IsNullOrWhiteSpace(address.UserInfo))
        {
            var parts = address.UserInfo.Split(':', 2);
            userName = Uri.UnescapeDataString(parts[0]);
            password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        var displayName = string.Equals(address.Scheme, "http", StringComparison.OrdinalIgnoreCase)
            ? $"{address.Host}:{address.Port}"
            : $"{address.Scheme}://{address.Host}:{address.Port}";
        endpoint = new ManualProxyEndpoint(displayName, address, userName, password);
        return true;
    }

    private static HttpClient CreateHttpClient(
        IWebProxy? proxy,
        TimeSpan? timeout = null,
        bool useCookies = false,
        bool allowAutoRedirect = false)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = useCookies,
            AllowAutoRedirect = allowAutoRedirect,
            UseProxy = true
        };
        if (proxy is not null)
        {
            handler.Proxy = proxy;
        }

        return new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30)
        };
    }

    private static async Task<ProxyTestResult> TestEndpointAsync(
        ManualProxyEndpoint endpoint,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            using var client = CreateHttpClient(endpoint.CreateWebProxy());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(TestTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, TestUrl);
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/123 Safari/537.36");

            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            watch.Stop();

            return response.IsSuccessStatusCode
                ? new ProxyTestResult(endpoint, true, watch.Elapsed.TotalMilliseconds, null)
                : new ProxyTestResult(
                    endpoint,
                    false,
                    0,
                    $"HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProxyTestResult(endpoint, false, 0, "timeout");
        }
        catch (Exception ex)
        {
            return new ProxyTestResult(
                endpoint,
                false,
                0,
                ex.GetBaseException().Message);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed record ProxyTestResult(
        ManualProxyEndpoint Endpoint,
        bool Success,
        double ElapsedMilliseconds,
        string? Error);

    private sealed class RotationState
    {
        public string Signature { get; set; } = string.Empty;

        public int CurrentIndex { get; set; }

        public int QueriesOnCurrentProxy { get; set; }
    }

    private sealed partial class BlackLoginScope : IDisposable
    {
        private readonly ManualQueryProxyTransport _transport;
        private bool _disposed;

        public BlackLoginScope(ManualQueryProxyTransport transport) => _transport = transport;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (ReferenceEquals(BlackLoginTransport.Value, _transport))
            {
                BlackLoginTransport.Value = null;
            }

            _transport.Dispose();
        }
    }

    private sealed partial class NoopDisposable : IDisposable
    {
        public static NoopDisposable Instance { get; } = new();

        public void Dispose()
        {
        }
    }
}
