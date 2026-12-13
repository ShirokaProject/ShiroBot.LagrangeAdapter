using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class MusicCardSignChecks
{
    private const string SignedCardJson =
        """{"app":"com.tencent.structmsg","view":"music","prompt":"[分享]晴天","config":{"ctime":1790000000,"token":"signed_tok_987654"},"meta":{"music":{"appid":100497308,"title":"晴天","desc":"周杰伦","jumpUrl":"https://y.qq.com/n/ryqq/songDetail/1","musicUrl":"https://cdn.example.test/1.mp3","preview":"https://cdn.example.test/1.jpg"}}}""";

    private const string UnsignedQqMusicJson =
        """{"app":"com.tencent.structmsg","view":"music","prompt":"[分享]晴天","meta":{"music":{"appid":100497308,"title":"晴天","desc":"周杰伦","jumpUrl":"https://y.qq.com/n/ryqq/songDetail/1","musicUrl":"https://cdn.example.test/1.mp3","preview":"https://cdn.example.test/1.jpg","tag":"QQ音乐"}}}""";

    private const string UnsignedNeteaseJson =
        """{"app":"com.tencent.structmsg","view":"music","meta":{"music":{"title":"夜曲","desc":"周杰伦","jumpUrl":"https://music.163.com/song?id=123","musicUrl":"https://cdn.example.test/2.mp3"}}}""";

    private const string NonMusicLightAppJson =
        """{"app":"com.tencent.miniapp_01","view":"view_8C8E89B49BE609866298ADDFF2DBABA4","meta":{"detail_1":{"title":"Bilibili","qqdocurl":"https://b23.tv/abc"}}}""";

    internal static async Task Run()
    {
        // 1. Config validation
        try
        {
            new LagrangeAdapterConfig { MusicSignToken = "orphan-token" }.Validate(requireSignServer: false);
            throw new Exception("Orphan MusicSignToken was accepted.");
        }
        catch (ArgumentException) { }

        try
        {
            new LagrangeAdapterConfig
            {
                MusicSignServer = "http://127.0.0.1:18103/music/ss_path_tok",
                MusicSignToken = "duplicate-bearer"
            }.Validate(requireSignServer: false);
            throw new Exception("Duplicate path token + MusicSignToken was accepted.");
        }
        catch (ArgumentException) { }

        // 2. Token resolution: explicit, same-origin reuse, cross-origin isolation, path token
        var sameOrigin = new LagrangeAdapterConfig
        {
            SignServer = "http://127.0.0.1:18103/ipad/9.3.86",
            SignToken = "shared-sign-token",
            MusicSignServer = "http://127.0.0.1:18103/music/sign"
        };
        if (LagrangeMusicCardSigner.ResolveBearerToken(sameOrigin, new Uri(sameOrigin.MusicSignServer!)) != "shared-sign-token")
            throw new Exception("Same-origin MusicSignServer did not reuse SignToken.");

        var crossOrigin = new LagrangeAdapterConfig
        {
            SignServer = "http://127.0.0.1:18103/ipad/9.3.86",
            SignToken = "shared-sign-token",
            MusicSignServer = "https://other.example.test/music/sign"
        };
        if (LagrangeMusicCardSigner.ResolveBearerToken(crossOrigin, new Uri(crossOrigin.MusicSignServer!)) is not null)
            throw new Exception("Cross-origin MusicSignServer leaked SignToken.");

        // 3. Auto-sign unsigned music cards (QQ Music + NetEase + nested forward) and skip already-signed & non-music cards
        var handler = new StubHandler();
        using (var signer = new LagrangeMusicCardSigner(sameOrigin, CancellationToken.None, handler))
        {
            var chain = new MessageChain
            {
                new TextEntity("hello"),
                new LightAppEntity(SignedCardJson),
                new LightAppEntity(NonMusicLightAppJson),
                new LightAppEntity(UnsignedQqMusicJson)
            };
            var forwardedChain = new MessageChain { new LightAppEntity(UnsignedNeteaseJson) };
            chain.Add(new MultiMsgEntity([BotMessage.CreateCustomGroup(0, 12345, "tester", 1790000000, forwardedChain)]));

            await signer.SignUnsignedCardsAsync(chain, CancellationToken.None);

            if (handler.Requests.Count != 2)
                throw new Exception($"Expected exactly 2 music card sign calls, got {handler.Requests.Count}.");
            if (handler.AuthHeaders[0] != "Bearer shared-sign-token")
                throw new Exception("Expected shared Bearer token on same-origin music sign request.");

            var req1 = handler.Requests[0];
            if (req1["_platform"]!["appid"]!.GetValue<long>() != 100497308L ||
                req1["_platform"]!["appname"]!.GetValue<string>() != "com.tencent.qqmusic" ||
                req1["title"]!.GetValue<string>() != "晴天" ||
                req1["singer"]!.GetValue<string>() != "周杰伦")
                throw new Exception("QQ Music card normalization mismatch.");

            var req2 = handler.Requests[1];
            if (req2["_platform"]!["appid"]!.GetValue<long>() != 100495085L ||
                req2["_platform"]!["appname"]!.GetValue<string>() != "com.netease.cloudmusic" ||
                req2["prompt"]!.GetValue<string>() != "[分享]夜曲")
                throw new Exception("NetEase Music card normalization mismatch.");

            if (((LightAppEntity)chain[1]).Payload != SignedCardJson)
                throw new Exception("Already-signed card was modified.");
            if (((LightAppEntity)chain[2]).Payload != NonMusicLightAppJson)
                throw new Exception("Non-music LightApp was modified.");
            if (((LightAppEntity)chain[3]).Payload != SignedCardJson)
                throw new Exception("Unsigned QQ music card was not replaced with signed response.");
            if (((LightAppEntity)((MultiMsgEntity)chain[4]).Messages[0].Entities[0]).Payload != SignedCardJson)
                throw new Exception("Unsigned music card inside MultiMsgEntity was not signed.");
        }

        // 4. Reject unsigned response and redact secrets in error output
        var secretCfg = new LagrangeAdapterConfig
        {
            MusicSignServer = "http://127.0.0.1:18103/music/ss_secret_music_path"
        };
        using (var failingSigner = new LagrangeMusicCardSigner(secretCfg, CancellationToken.None,
                   new ErrorHandler(HttpStatusCode.Forbidden, "{\"message\":\"ss_secret_music_path rejected\"}")))
        {
            try
            {
                await failingSigner.SignIfUnsignedMusicCardAsync(UnsignedQqMusicJson, CancellationToken.None);
                throw new Exception("HTTP 403 from music sign server was accepted.");
            }
            catch (HttpRequestException ex)
            {
                if (!ex.Message.Contains("HTTP 403") || ex.Message.Contains("ss_secret_music_path"))
                    throw new Exception("Music sign server error leaked path token.");
            }
        }

        using (var unsignedReplySigner = new LagrangeMusicCardSigner(sameOrigin, CancellationToken.None,
                   new ErrorHandler(HttpStatusCode.OK, UnsignedQqMusicJson)))
        {
            try
            {
                await unsignedReplySigner.SignIfUnsignedMusicCardAsync(UnsignedQqMusicJson, CancellationToken.None);
                throw new Exception("Response missing config.token was accepted.");
            }
            catch (InvalidDataException) { }
        }

        Console.WriteLine("Music card auto-signing, platform detection, signed-card passthrough, forward nesting and secret redaction checks passed (offline).");
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<JsonObject> Requests { get; } = [];
        public List<string?> AuthHeaders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AuthHeaders.Add(request.Headers.Authorization?.ToString());
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add(JsonNode.Parse(body)!.AsObject());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(SignedCardJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ErrorHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
