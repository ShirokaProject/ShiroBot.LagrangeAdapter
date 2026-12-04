using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace ShiroBot.LagrangeAdapter;

// QQMusic needs an OAuth code exchange; a y.qq.com PSKey is not a music session.
internal sealed class LagrangeMusicCookies(Func<long> account, Func<CancellationToken, Task<string>> fetchClientKey,
    HttpClient? client = null)
{
    private const string Callback = "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https%3A%2F%2Fy.qq.com%2F";
    private static readonly Uri MusicEndpoint = new("https://u.y.qq.com/cgi-bin/musicu.fcg");
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _refresh = new(1);
    private (long Uin, string Cookies, DateTimeOffset Expires) _cached;

    internal async Task<string> GetCookiesAsync(CancellationToken token)
    {
        await _refresh.WaitAsync(token);
        try
        {
            var uin = account();
            if (uin <= 0) throw new InvalidOperationException("QQ 音乐换票需要已登录的 QQ 会话。");
            if (_cached.Uin == uin && _cached.Expires > DateTimeOffset.UtcNow) return _cached.Cookies;
            _cached = default;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var result = await LoginAsync(uin, deadline.Token);
            if (account() != uin) throw new InvalidOperationException("QQ 账号已变化，请重新获取音乐 Cookie。");
            _cached = (uin, result.Cookies, result.Expires);
            return result.Cookies;
        }
        finally { _refresh.Release(); }
    }

    private async Task<(string Cookies, DateTimeOffset Expires)> LoginAsync(long uin, CancellationToken token)
    {
        var cookies = new CookieContainer();
        var uuid = Guid.NewGuid().ToString();
        var state = Guid.NewGuid().ToString("N");
        string? flow = null;
        JsonObject Config() => new()
        {
            ["appid"] = 100497308, ["redirect_uri"] = Callback, ["scope"] = "get_user_info",
            ["response_type"] = "code", ["state"] = state
        };

        async Task<JsonObject> Graph(string path, JsonObject body)
        {
            if (flow is not null) body["__context__"] = flow;
            var uri = new Uri("https://graph.qq.com/connect/api/v1/" + path);
            var result = await PostAsync(uri, body, cookies, uuid, token);
            RequireSuccess(result, "QQ 互联 " + path);
            if (result["__context__"]?.GetValue<string>() is { Length: > 0 } next) flow = next;
            return result["data"] as JsonObject ?? throw new InvalidDataException("QQ 互联响应缺少 data。");
        }

        // Bootstrap the same short-lived flow context as the current website.
        await Graph("qrcode/create", Config());
        var key = await fetchClientKey(token);
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("QQ 未返回 clientKey。");
        var login = Config();
        login["uin"] = uin;
        login["key_index"] = 19;
        login["client_key"] = key;
        var loggedIn = await Graph("quick/login", login);
        if (loggedIn["status"]?.GetValue<string>() != "QUICK_LOGIN_STATUS_SUCCESS")
            throw new InvalidOperationException("QQ 互联快捷登录未成功，可能需要扫码或验证。");

        var info = await Graph("app/scope", new());
        if (info["apiAuthGroups"] is not JsonArray groups)
            throw new InvalidDataException("QQ 互联响应缺少授权范围。");
        HashSet<string> scopes = new(StringComparer.Ordinal);
        List<int> requiredGroups = [];
        foreach (var group in groups.OfType<JsonObject>())
        {
            if (group["authFlag"]?.GetValue<int>() != 1) continue;
            if (group["authGroupId"]?.GetValue<int>() is not > 0) continue;
            requiredGroups.Add(group["authGroupId"]!.GetValue<int>());
            if (group["scopeDetail"] is JsonArray details)
                foreach (var detail in details.OfType<JsonObject>())
                    if (detail["scope"]?.GetValue<string>() is { Length: > 0 } scope) scopes.Add(scope);
        }
        if (scopes.Count == 0 || requiredGroups.Count == 0)
            throw new InvalidDataException("QQ 互联未返回必需授权范围。");
        var authorized = await Graph("app/authorize", new()
        {
            ["scopes"] = new JsonArray(scopes.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["auth_groups"] = new JsonArray(requiredGroups.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray())
        });
        var code = ReadCode(authorized["redirectUri"]?.GetValue<string>(), state);
        cookies.Add(new Cookie("login_type", "1", "/", ".qq.com") { Secure = true });
        var response = await PostAsync(MusicEndpoint, new()
        {
            ["comm"] = new JsonObject { ["g_tk"] = MusicCsrf(cookies), ["platform"] = "yqq", ["ct"] = 24, ["cv"] = 0 },
            ["req"] = new JsonObject
            {
                ["module"] = "QQConnectLogin.LoginServer", ["method"] = "QQLogin",
                ["param"] = new JsonObject { ["code"] = code }
            }
        }, cookies, null, token);
        RequireSuccess(response, "QQ 音乐换票");
        var req = response["req"] as JsonObject ?? throw new InvalidDataException("QQ 音乐响应缺少 req。");
        RequireSuccess(req, "QQ 音乐登录");
        var musicCookies = cookies.GetCookies(new Uri("https://y.qq.com/"));
        if (musicCookies["uin"]?.Value != uin.ToString(CultureInfo.InvariantCulture) ||
            string.IsNullOrEmpty(musicCookies["qqmusic_key"]?.Value) || string.IsNullOrEmpty(musicCookies["qm_keyst"]?.Value))
            throw new InvalidDataException("QQ 音乐未返回当前账号的完整 Cookie。");

        // Keep credentials in this BotContext only. Refresh conservatively before expiry.
        var expires = DateTimeOffset.UtcNow.AddHours(6);
        if (req["data"]?["keyExpiresIn"]?.GetValue<long>() is > 0 and var seconds)
            expires = Min(expires, DateTimeOffset.UtcNow.AddSeconds(Math.Min(seconds, 21600)));
        foreach (var cookie in musicCookies.Cast<Cookie>().Where(c => c.Name is "qqmusic_key" or "qm_keyst"))
            if (cookie.Expires != DateTime.MinValue) expires = Min(expires, new DateTimeOffset(cookie.Expires.ToUniversalTime()));
        return (cookies.GetCookieHeader(new Uri("https://y.qq.com/")), expires.AddMinutes(-2));
    }

    private async Task<JsonObject> PostAsync(Uri uri, JsonObject body, CookieContainer cookies, string? uuid, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8,
            uuid is null ? "application/x-www-form-urlencoded" : "application/json");
        request.Headers.Referrer = new Uri(uuid is null ? "https://y.qq.com/portal/wx_redirect.html" : "https://graph.qq.com/connect/");
        request.Headers.TryAddWithoutValidation("Origin", uuid is null ? "https://y.qq.com" : "https://graph.qq.com");
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        if (uuid is not null)
        {
            request.Headers.Add("x-connect-uuid", uuid);
            request.Headers.Add("x-connect-locale", "2052");
        }
        var header = cookies.GetCookieHeader(uri);
        if (header.Length > 0) request.Headers.Add("Cookie", header);
        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"QQ 网站换票失败（HTTP {(int)response.StatusCode}）。");
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                try { cookies.SetCookies(uri, value); }
                catch (CookieException) { }
            }
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(token)) as JsonObject
            ?? throw new InvalidDataException("QQ 网站换票返回格式无效。");
    }

    private static void RequireSuccess(JsonObject response, string stage)
    {
        if (response["code"]?.GetValue<int>() != 0)
            throw new InvalidOperationException(stage + "失败，未取得有效网站会话。");
    }

    private static uint MusicCsrf(CookieContainer jar)
    {
        var cookies = jar.GetCookies(new Uri("https://y.qq.com/"));
        uint hash = 5381;
        foreach (var name in new[] { "qqmusic_key", "p_skey", "skey", "p_lskey", "lskey" })
        {
            if (cookies[name]?.Value is not { Length: > 0 } key) continue;
            foreach (var value in key) hash = unchecked(hash + (hash << 5) + value);
            break;
        }
        return hash & 0x7fffffff;
    }

    internal static string ReadCode(string? address, string state)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "y.qq.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/portal/wx_redirect.html")
            throw new InvalidDataException("QQ 互联回调地址无效。");
        var query = uri.Query.TrimStart('?').Split('&').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
            .ToLookup(x => Uri.UnescapeDataString(x[0]), x => Uri.UnescapeDataString(x[1].Replace("+", " ")));
        if (query["state"].Count() != 1 || query["state"].Single() != state || query["code"].Count() != 1 ||
            query["code"].Single().Length == 0 || query["login_type"].SingleOrDefault() != "1")
            throw new InvalidDataException("QQ 互联回调缺少匹配的 state 或授权 code。");
        return query["code"].Single();
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
