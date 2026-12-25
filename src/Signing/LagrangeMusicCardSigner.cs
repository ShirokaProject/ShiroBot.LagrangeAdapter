using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;

namespace ShiroBot.LagrangeAdapter;

/// <summary>
/// Signs unsigned QQ music LightApp cards via the configured music-card signing endpoint
/// (such as SignAuther's `/music/sign` or `/music/ss_...` gateway) before sending.
/// Already-signed cards (containing a non-empty `config.token`) and non-music LightApps
/// pass through unchanged.
/// </summary>
internal sealed class LagrangeMusicCardSigner : IDisposable, ISignTrafficLoggable
{
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly LagrangeAdapterConfig _options;
    private readonly CancellationToken _stopping;
    private Action<string>? _trafficLog;
    private Func<bool>? _isTrafficLogEnabled;
    private long _requestCounter;

    internal LagrangeMusicCardSigner(
        LagrangeAdapterConfig options,
        CancellationToken stopping,
        HttpMessageHandler? handler = null)
    {
        options.Validate(requireSignServer: false);
        if (string.IsNullOrWhiteSpace(options.MusicSignServer))
            throw new ArgumentException("MusicSignServer 不能为空。");
        _options = options;
        _stopping = stopping;
        _endpoint = new Uri(options.MusicSignServer.Trim());
        handler ??= new HttpClientHandler
        {
            AllowAutoRedirect = false,
            Proxy = string.IsNullOrWhiteSpace(options.SignProxyUrl) ? null : new WebProxy(options.SignProxyUrl),
            UseProxy = true
        };
        _client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(options.SignTimeoutSeconds, 35)),
            MaxResponseContentBufferSize = 256 * 1024
        };
        var token = ResolveBearerToken(options, _endpoint);
        if (!string.IsNullOrEmpty(token))
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    internal static string? ResolveBearerToken(LagrangeAdapterConfig options, Uri musicEndpoint)
    {
        if (!string.IsNullOrWhiteSpace(options.MusicSignToken))
            return options.MusicSignToken.Trim();
        if (HasPathToken(musicEndpoint))
            return null;
        // Reuse SignToken automatically only when MusicSignServer points to the exact same origin
        // as SignServer (e.g. both pointing at SignAuther), avoiding cross-origin token leakage.
        if (!string.IsNullOrWhiteSpace(options.SignToken) &&
            Uri.TryCreate(options.SignServer, UriKind.Absolute, out var signUri) &&
            string.Equals(signUri.Scheme, musicEndpoint.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(signUri.Host, musicEndpoint.Host, StringComparison.OrdinalIgnoreCase) &&
            signUri.Port == musicEndpoint.Port)
        {
            return options.SignToken.Trim();
        }
        return null;
    }

    internal static bool HasPathToken(Uri uri) =>
        uri.Segments.Any(x => Uri.UnescapeDataString(x).Trim('/').StartsWith("ss_", StringComparison.Ordinal));

    /// <summary>
    /// Walks the outgoing message chain (and any nested forward messages) and replaces
    /// unsigned music LightApp payloads with signed cards from the music sign service.
    /// </summary>
    internal async Task SignUnsignedCardsAsync(MessageChain chain, CancellationToken cancellationToken)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (chain[i])
            {
                case LightAppEntity lightApp:
                {
                    var signed = await SignIfUnsignedMusicCardAsync(lightApp.Payload, cancellationToken).ConfigureAwait(false);
                    if (!ReferenceEquals(signed, lightApp.Payload))
                        chain[i] = new LightAppEntity(signed);
                    break;
                }
                case MultiMsgEntity multi:
                {
                    foreach (var forwarded in multi.Messages)
                        await SignUnsignedCardsAsync(forwarded.Entities, cancellationToken).ConfigureAwait(false);
                    break;
                }
            }
        }
    }

    internal async Task<string> SignIfUnsignedMusicCardAsync(string payload, CancellationToken cancellationToken)
    {
        if (!TryBuildSignRequest(payload, out var signRequest))
            return payload;
        return await RequestSignedCardAsync(signRequest!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns true and produces a normalized music-card signing request when `payload`
    /// is an unsigned QQ music card (either standard `com.tencent.structmsg` with `meta.music`
    /// and no `config.token`, or a direct `_platform` music sign request JSON).
    /// Returns false for already-signed cards or unrelated LightApps.
    /// </summary>
    internal static bool TryBuildSignRequest(string payload, out JsonObject? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(payload)) return false;
        JsonObject? root;
        try { root = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { return false; }
        if (root is null) return false;

        // Already signed card: preserve verbatim.
        if (root["config"] is JsonObject cfg &&
            cfg["token"] is JsonValue tokVal &&
            tokVal.TryGetValue<string>(out var tok) &&
            !string.IsNullOrWhiteSpace(tok))
        {
            return false;
        }

        // Case 1: Direct unsigned music sign request payload (`_platform` + `title` + `url` + `audio`).
        if (root["_platform"] is JsonObject directPlatform)
        {
            var title = GetString(root, "title");
            var url = GetString(root, "url");
            var audio = GetString(root, "audio");
            if (string.IsNullOrWhiteSpace(title) || !IsHttpUrl(url) || !IsHttpUrl(audio))
                return false;
            var clone = (JsonObject)root.DeepClone();
            if (string.IsNullOrWhiteSpace(GetString(clone, "prompt")))
                clone["prompt"] = "[分享]" + title;
            if (clone["singer"] is null) clone["singer"] = "";
            if (clone["image"] is null) clone["image"] = "";
            _ = directPlatform;
            request = clone;
            return true;
        }

        // Case 2: Standard QQ LightApp unsigned music card (`meta.music`).
        if (root["meta"] is not JsonObject meta || meta["music"] is not JsonObject music)
            return false;

        var cardTitle = GetString(music, "title");
        var cardUrl = GetString(music, "jumpUrl") ?? GetString(music, "url");
        var cardAudio = GetString(music, "musicUrl") ?? GetString(music, "audio");
        if (string.IsNullOrWhiteSpace(cardTitle) || !IsHttpUrl(cardUrl) || !IsHttpUrl(cardAudio))
            return false;

        var singer = GetString(music, "desc") ?? GetString(music, "singer") ?? "";
        var image = GetString(music, "preview") ?? GetString(music, "image") ?? "";
        if (!string.IsNullOrEmpty(image) && !IsHttpUrl(image))
            image = "";
        var prompt = GetString(root, "prompt");
        if (string.IsNullOrWhiteSpace(prompt))
            prompt = "[分享]" + cardTitle;

        var appid = GetLong(music, "appid");
        var tag = GetString(music, "tag") ?? "";
        var platform = ResolvePlatform(appid, tag, cardUrl!);

        request = new JsonObject
        {
            ["_platform"] = platform,
            ["title"] = cardTitle,
            ["singer"] = singer,
            ["url"] = cardUrl,
            ["audio"] = cardAudio,
            ["image"] = image,
            ["prompt"] = prompt
        };
        return true;
    }

    private static JsonObject ResolvePlatform(long? appid, string tag, string jumpUrl)
    {
        if (appid is 100495085 || tag.Contains("网易", StringComparison.Ordinal) ||
            jumpUrl.Contains("music.163.com", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["appid"] = 100495085L,
                ["appname"] = "com.netease.cloudmusic",
                ["appsign"] = "da6b069da1e2982db3e386233f68d76d"
            };
        }
        if (appid is 205141 || tag.Contains("酷狗", StringComparison.Ordinal) ||
            jumpUrl.Contains("kugou.com", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["appid"] = 205141L,
                ["appname"] = "com.kugou.android",
                ["appsign"] = "fe4a24d80fcf253a00676a808f62c2c6"
            };
        }
        if (appid is 100243533 || tag.Contains("酷我", StringComparison.Ordinal) ||
            jumpUrl.Contains("kuwo.cn", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["appid"] = 100243533L,
                ["appname"] = "cn.kuwo.player",
                ["appsign"] = "bf9ff4ffb4c558a34ee3fd52c223ebf5"
            };
        }
        if (appid is 1101053067 || tag.Contains("咪咕", StringComparison.Ordinal) ||
            jumpUrl.Contains("migu.cn", StringComparison.OrdinalIgnoreCase))
        {
            return new JsonObject
            {
                ["appid"] = 1101053067L,
                ["appname"] = "cmccwm.mobilemusic",
                ["appsign"] = "6cdc72a439cef99a3418d2a78aa28c73"
            };
        }
        var resolvedAppId = appid is > 0 and <= uint.MaxValue ? appid.Value : 100497308L;
        return new JsonObject
        {
            ["appid"] = resolvedAppId,
            ["appname"] = "com.tencent.qqmusic",
            ["appsign"] = "cbd27cd7c861227d013a25b2d10f0799"
        };
    }

    private async Task<string> RequestSignedCardAsync(JsonObject payload, CancellationToken cancellationToken)
    {
        using var linked = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_stopping, cancellationToken)
            : null;
        var token = linked?.Token ?? _stopping;
        var logTraffic = _trafficLog is not null && (_isTrafficLogEnabled?.Invoke() ?? _options.LogSignTraffic);
        var seqId = logTraffic ? Interlocked.Increment(ref _requestCounter) : 0;
        var started = logTraffic ? Stopwatch.GetTimestamp() : 0;
        var responseLogged = false;
        var payloadJson = payload.ToJsonString();
        if (logTraffic)
            EmitTrafficLog($"[MusicSign][#{seqId}] --> POST music body={payloadJson}");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (logTraffic)
            {
                responseLogged = true;
                var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                EmitTrafficLog($"[MusicSign][#{seqId}] <-- POST music HTTP {(int)response.StatusCode} ({elapsedMs:F0}ms) body={body}");
            }
            JsonObject? root;
            try { root = JsonNode.Parse(body) as JsonObject; }
            catch (JsonException)
            {
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"音卡签名服务 HTTP {(int)response.StatusCode}: 非 JSON 响应。", null, response.StatusCode);
                throw new InvalidDataException("音卡签名服务返回非 JSON 响应。");
            }

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"音卡签名服务 HTTP {(int)response.StatusCode}: {Detail(root)}", null, response.StatusCode);
            if (root is null)
                throw new InvalidDataException("音卡签名服务返回空响应。");
            if (root["config"] is not JsonObject cfg ||
                cfg["token"] is not JsonValue tokVal ||
                !tokVal.TryGetValue<string>(out var signedToken) ||
                string.IsNullOrWhiteSpace(signedToken))
            {
                throw new InvalidDataException($"音卡签名服务未返回带有效 config.token 的卡片: {Detail(root)}");
            }
            return body;
        }
        catch (HttpRequestException ex)
        {
            if (logTraffic && !responseLogged)
            {
                var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                EmitTrafficLog($"[MusicSign][#{seqId}] <-- POST music ERROR ({elapsedMs:F0}ms) {ex.HttpRequestError}: {ex.Message}");
            }
            var details = new List<string> { $"音卡签名请求失败 ({ex.HttpRequestError}): {ex.Message}" };
            for (var cause = ex.InnerException; cause is not null; cause = cause.InnerException)
                details.Add($"{cause.GetType().Name}: {cause.Message}");
            throw new HttpRequestException(
                ex.HttpRequestError,
                LagrangeSecrets.Redact(string.Join(" --> ", details), _options),
                inner: null,
                ex.StatusCode);
        }
        catch (Exception ex) when (logTraffic && !responseLogged)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            EmitTrafficLog($"[MusicSign][#{seqId}] <-- POST music ERROR ({elapsedMs:F0}ms) {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    public void ConfigureTrafficLog(Action<string>? log, Func<bool>? isEnabled = null)
    {
        _trafficLog = log;
        _isTrafficLogEnabled = isEnabled;
    }

    private void EmitTrafficLog(string message) =>
        _trafficLog?.Invoke(LagrangeSecrets.Redact(message, _options));

    private string Detail(JsonObject? root)
    {
        var node = root?["msg"] ?? root?["message"] ?? root?["error"] ?? root?["detail"];
        var text = node is JsonValue value && value.TryGetValue<string>(out var message)
            ? message : "服务未提供错误说明";
        text = LagrangeSecrets.Redact(text, _options);
        return text.Length > 1024 ? text[..1024] : text;
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? GetLong(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var n)) return n;
        if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        return null;
    }

    private static bool IsHttpUrl(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        !string.IsNullOrEmpty(uri.Host) &&
        uri.UserInfo.Length == 0;

    public void Dispose() => _client.Dispose();
}
