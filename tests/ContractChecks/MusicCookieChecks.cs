using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class MusicCookieChecks
{
    internal static async Task Run()
    {
        long account = 12345;
        var fetches = 0;
        using var handler = new MusicHandler(() => account);
        using var client = new HttpClient(handler);
        var tickets = new LagrangeMusicCookies(() => account, _ =>
        {
            fetches++;
            return Task.FromResult("session-key");
        }, client);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => tickets.GetCookiesAsync(default)));
        if (results.Any(c => !c.Contains("qqmusic_key=music-session") || !c.Contains("qm_keyst=music-session") ||
                             !c.Contains("uin=12345") || c.Contains("graph-session")) || fetches != 1 || handler.Logins != 1)
            throw new Exception("Concurrent music Cookie requests did not reuse one correctly scoped session.");
        account = 54321;
        var next = await tickets.GetCookiesAsync(default);
        if (!next.Contains("uin=54321") || fetches != 2 || handler.Logins != 2)
            throw new Exception("Music Cookie cache crossed account identity.");
        handler.WrongAccount = true;
        account = 99999;
        await Rejected(() => tickets.GetCookiesAsync(default));
        handler.WrongAccount = false;
        await tickets.GetCookiesAsync(default);
        if (handler.Logins != 4) throw new Exception("A rejected music login was cached.");

        foreach (var address in new[]
                 {
                     "https://outside.example/portal/wx_redirect.html?login_type=1&state=s&code=c",
                     "https://y.qq.com/portal/wx_redirect.html?login_type=1&state=wrong&code=c",
                     "https://y.qq.com/portal/wx_redirect.html?login_type=1&state=s&code=c&code=d"
                 })
            await Rejected(() => Task.FromResult(LagrangeMusicCookies.ReadCode(address, "s")));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try { await tickets.GetCookiesAsync(canceled.Token); throw new Exception("Canceled music request returned a cached credential."); }
        catch (OperationCanceledException) { }
        using var rejectedClient = new HttpClient(new RejectHandler());
        var failed = new LagrangeMusicCookies(() => 12345, _ => Task.FromResult("unused"), rejectedClient);
        await Rejected(() => failed.GetCookiesAsync(default));
        using var bot = BotFactory.Create(new BotConfig());
        bot.Keystore.Uin = 12345;
        using var routeClient = new HttpClient(new MusicHandler(() => 12345));
        var routed = new LagrangeWebTickets(bot, routeClient, _ => Task.FromResult("session-key"),
            (_, _) => throw new Exception("Music login must not fall back to domain PSKey."));
        if (!(await routed.GetCookiesAsync("Y.QQ.COM.", default)).Contains("qqmusic_key=music-session"))
            throw new Exception("Adapter GetCookiesAsync did not route the music domain through OAuth.");
        Console.WriteLine("QQMusic OAuth exchange, minimum scopes, account isolation, cache, cancellation and callback checks passed (offline).");
    }

    private static async Task Rejected(Func<Task<string>> call)
    {
        try { await call(); }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { return; }
        throw new Exception("Expected invalid music login to fail without returning credentials.");
    }

    private sealed class RejectHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Reply("{\"code\":1,\"data\":{}}"));
    }

    private sealed class MusicHandler(Func<long> account) : HttpMessageHandler
    {
        internal int Logins;
        internal bool WrongAccount;
        private string? _state;
        private string? _uuid;
        private int _step;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
            var path = request.RequestUri!.AbsolutePath;
            if (path != "/cgi-bin/musicu.fcg")
            {
                if (request.RequestUri.Host != "graph.qq.com") throw new Exception("Unexpected OAuth host.");
                var uuid = request.Headers.GetValues("x-connect-uuid").Single();
                if (path.EndsWith("qrcode/create")) { _uuid = uuid; _step = 0; }
                if (uuid != _uuid) throw new Exception("Flow UUID changed mid login.");
            }
            switch (path)
            {
                case "/connect/api/v1/qrcode/create":
                    _state = body["state"]!.GetValue<string>();
                    if (body["scope"]!.GetValue<string>() != "get_user_info") throw new Exception("Optional friends scope requested.");
                    _step++;
                    return Reply("{\"code\":0,\"__context__\":\"flow1\",\"data\":{}}", "graph-session=private; Domain=.graph.qq.com; Path=/");
                case "/connect/api/v1/quick/login":
                    if (_step++ != 1 || body["__context__"]!.GetValue<string>() != "flow1" ||
                        body["key_index"]!.GetValue<int>() != 19 || body["client_key"]!.GetValue<string>() != "session-key" ||
                        body["uin"]!.GetValue<long>() != account()) throw new Exception("Wrong quick-login credentials or flow.");
                    return Reply("{\"code\":0,\"__context__\":\"flow2\",\"data\":{\"status\":\"QUICK_LOGIN_STATUS_SUCCESS\"}}");
                case "/connect/api/v1/app/scope":
                    if (_step++ != 2 || body["__context__"]!.GetValue<string>() != "flow2") throw new Exception("Scope request lost context.");
                    return Reply("""{"code":0,"data":{"apiAuthGroups":[{"authFlag":1,"authGroupId":1010,"scopeDetail":[{"scope":"get_user_info"}]},{"authFlag":2,"authGroupId":1030,"scopeDetail":[{"scope":"get_app_friends"}]}]}}""");
                case "/connect/api/v1/app/authorize":
                    if (_step++ != 3 || body["scopes"]!.ToJsonString() != "[\"get_user_info\"]" ||
                        body["auth_groups"]!.ToJsonString() != "[1010]") throw new Exception("Optional authorization was granted.");
                    return Reply(new JsonObject { ["code"] = 0, ["data"] = new JsonObject
                    {
                        ["redirectUri"] = "https://y.qq.com/portal/wx_redirect.html?login_type=1&state=" + _state + "&code=one-time-code"
                    }}.ToJsonString());
                case "/cgi-bin/musicu.fcg":
                    if (_step++ != 4 || request.RequestUri.Host != "u.y.qq.com" ||
                        body["req"]?["module"]?.GetValue<string>() != "QQConnectLogin.LoginServer" ||
                        body["req"]?["param"]?["code"]?.GetValue<string>() != "one-time-code" ||
                        (request.Headers.TryGetValues("Cookie", out var cs) && cs.Any(c => c.Contains("graph-session"))))
                        throw new Exception("Music code exchange or credential scoping is wrong.");
                    Logins++;
                    return Reply("{\"code\":0,\"req\":{\"code\":0,\"data\":{\"keyExpiresIn\":3600}}}",
                        $"uin={(WrongAccount ? 10000 : account())}; Domain=.qq.com; Path=/; Secure",
                        "qqmusic_key=music-session; Domain=.qq.com; Path=/; Secure",
                        "qm_keyst=music-session; Domain=.qq.com; Path=/; Secure");
                default: throw new Exception("Unexpected music HTTP endpoint.");
            }
        }
    }

    private static HttpResponseMessage Reply(string json, params string[] cookies)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        response.Headers.TryAddWithoutValidation("Set-Cookie", cookies);
        return response;
    }
}
