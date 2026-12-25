using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ShiroBot.LagrangeAdapter;

/// <summary>Outbound-only SSE tasks + HTTPS replies, authenticated with the existing sign token.</summary>
internal sealed class LagrangeTokenRelay : IAsyncDisposable
{
    internal record Identity(bool Online, long Uin, string Guid);
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _qua;
    private readonly bool _isIpad;
    private readonly bool _isMac;
    private readonly bool _isLinux;
    private readonly Func<Identity> _identity;
    private readonly Func<string, byte[], CancellationToken, Task<(int Code, byte[] Body)>> _send;
    private readonly CancellationTokenSource _stopping;
    private readonly Task _loop;
    private readonly HashSet<string> _seen = [];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal LagrangeTokenRelay(LagrangeAdapterConfig config, string qua, Func<Identity> identity,
        Func<string, byte[], CancellationToken, Task<(int, byte[])>> send, CancellationToken stopping,
        HttpMessageHandler? handler = null, bool isIpad = false, bool isMac = false, bool isLinux = false)
    {
        _base = new Uri(config.SignServer!.TrimEnd('/') + "/");
        if (_base.Scheme != "https" && !(_base.Scheme == "http" && _base.IsLoopback))
            throw new ArgumentException("Relay requires HTTPS; HTTP is allowed only for loopback tests.");
        _qua = qua; _isIpad = isIpad; _isMac = isMac; _isLinux = isLinux; _identity = identity; _send = send;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _http = new HttpClient(handler ?? new HttpClientHandler {
            AllowAutoRedirect = false, UseProxy = true,
            Proxy = string.IsNullOrWhiteSpace(config.SignProxyUrl) ? null : new WebProxy(config.SignProxyUrl)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrWhiteSpace(config.SignToken))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.SignToken);
        _loop = Run();
    }
    private async Task<JsonElement> Post(string endpoint, object payload, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await _http.PostAsJsonAsync(new Uri(_base, endpoint), payload, Json, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        // Bound even a misconfigured signing endpoint's reply.
        using var memory = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (memory.Length + read > 4096) throw new InvalidDataException("Relay response too large.");
            memory.Write(buffer, 0, read);
        }
        return JsonSerializer.Deserialize<JsonElement>(memory.ToArray(), Json);
    }
    private async Task Run()
    {
        string? client = null;
        Identity? registered = null;
        var failures = 0;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var identity = _identity();
                if (!identity.Online || identity.Uin <= 0 || identity.Guid.Length != 32)
                { client = null; await Task.Delay(1000, _stopping.Token); continue; }
                try
                {
                    if (client is null || registered != identity)
                    {
                        var uinText = identity.Uin.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        object registerPayload = _isIpad || _isMac || _isLinux
                            ? new { uin = uinText, guid = identity.Guid, qua = _qua }
                            : new
                            {
                                uin = uinText,
                                guid = identity.Guid,
                                qua = _qua,
                                // Verified local facts only; unknown hardware/detector fields are omitted.
                                features = new[]
                                {
                                    new { id = 1, value = identity.Guid },
                                    new { id = 4, value = RuntimeInformation.OSArchitecture.ToString() },
                                    new { id = 6, value = RuntimeInformation.OSDescription }
                                }
                            };
                        var result = await Post("relay/register", registerPayload, _stopping.Token);
                        client = result.GetProperty("client").GetString();
                        if (client is null || client.Length != 64 || client.Any(c => !Uri.IsHexDigit(c)))
                            throw new InvalidDataException("Invalid relay lease.");
                        registered = identity;
                    }
                    using var session = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                    session.CancelAfter(TimeSpan.FromSeconds(40));
                    var eventsPath = _isIpad || _isMac || _isLinux
                        ? $"relay/events?client={client}&uin={identity.Uin.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                        : "relay/events?client=" + client;
                    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, eventsPath));
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, session.Token);
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                        throw new InvalidDataException("Signing endpoint does not support relay SSE.");
                    await using var stream = await response.Content.ReadAsStreamAsync(session.Token);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var data = new StringBuilder();
                    var type = "";
                    var receivedTask = false;
                    while (await reader.ReadLineAsync(session.Token) is { } line)
                    {
                        if (_identity() != identity) break;
                        if (line.Length > 40000 || data.Length + line.Length > 40000)
                            throw new InvalidDataException("Relay event too large.");
                        if (line.Length == 0)
                        {
                            if (type == "task" && data.Length > 0)
                            {
                                receivedTask = true;
                                await Handle(data.ToString(), client, identity, session.Token);
                            }
                            data.Clear(); type = "";
                        }
                        else if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].Trim();
                        else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line[5..].TrimStart());
                    }
                    failures = 0;
                    if ((_isMac || _isLinux) && !receivedTask)
                        await Task.Delay(TimeSpan.FromSeconds(15), _stopping.Token);
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // Includes expected 404/422 on older/unsupported sign servers. Never log credential URLs.
                    client = null;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(failures++, 4))), _stopping.Token);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }
    /// <summary>One-shot pre-login bootstrap for Mac accounts that do not yet have a stored token.</summary>
    internal async Task<string> BootstrapMacTokenAsync(
        long uin,
        string guid,
        Func<string, byte[], CancellationToken, Task<(int Code, byte[] Body)>> preLoginSend,
        CancellationToken cancellation)
    {
        if (!_isMac || uin <= 0 || guid.Length != 32) return "skipped";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, cancellation);
        linked.CancelAfter(TimeSpan.FromSeconds(25));
        var uinText = uin.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var reg = await Post("relay/register", new { uin = uinText, guid, qua = _qua }, linked.Token);
        var client = reg.GetProperty("client").GetString();
        if (client is null || client.Length != 64 || client.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Invalid Mac bootstrap relay lease.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, $"relay/events?client={client}&uin={uinText}&bootstrap=1"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new InvalidDataException("Signing endpoint does not support relay SSE.");
        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        var type = "";
        while (await reader.ReadLineAsync(linked.Token) is { } line)
        {
            if (line.Length > 40000 || data.Length + line.Length > 40000)
                throw new InvalidDataException("Relay event too large.");
            if (line.Length == 0)
            {
                if (type == "task" && data.Length > 0)
                {
                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetBytes(data.ToString()));
                    var packet = doc.RootElement;
                    var id = packet.GetProperty("id").GetString()!;
                    var command = packet.GetProperty("command").GetString()!;
                    var bodyHex = packet.GetProperty("body").GetString()!;
                    var allowed = command is "trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey" or "trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish";
                    if (id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c)) ||
                        !allowed ||
                        bodyHex.Length is 0 or > 32768 || bodyHex.Length % 2 != 0)
                        throw new InvalidDataException("Invalid Mac bootstrap relay task.");
                    int retcode;
                    byte[] replyBytes;
                    try { (retcode, replyBytes) = await preLoginSend(command, Convert.FromHexString(bodyHex), linked.Token); }
                    catch (Exception ex) when (!linked.IsCancellationRequested)
                    {
                        try
                        {
                            await Post("relay/result", new
                            {
                                client, id, retcode = -1,
                                body = "",
                                uin = uinText, guid
                            }, linked.Token);
                        }
                        catch
                        {
                            // Best-effort clear of server pending task; preserve original SSO error.
                        }
                        return $"send_failed:{command}:{ex.GetType().Name}:{ex.Message}";
                    }
                    var reply = await Post("relay/result", new
                    {
                        client, id, retcode,
                        body = Convert.ToHexString(replyBytes).ToLowerInvariant(),
                        uin = uinText, guid
                    }, linked.Token);
                    var ok = reply.TryGetProperty("ok", out var okNode) && okNode.ValueKind == JsonValueKind.True;
                    var err = reply.TryGetProperty("errorCode", out var errNode) && errNode.ValueKind == JsonValueKind.String
                        ? errNode.GetString() : null;
                    return $"task_sent cmd={command} retcode={retcode} replyBytes={replyBytes.Length} ok={ok} error={err ?? "none"}";
                }
                data.Clear();
                type = "";
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line[5..].TrimStart());
            else if (line.StartsWith(":", StringComparison.Ordinal)) return "already_ready";
        }
        return "no_task";
    }

    private async Task Handle(string data, string client, Identity identity, CancellationToken cancellation)
    {
        using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(data));
        var packet = document.RootElement;
        var id = packet.GetProperty("id").GetString()!;
        var command = packet.GetProperty("command").GetString()!;
        var body = packet.GetProperty("body").GetString()!;
        var uin = packet.GetProperty("uin").GetString()!;
        var guid = packet.GetProperty("guid").GetString()!;
        var allowed = _isMac
            ? command is "trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey" or "trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish"
            : command is "trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey" or "trpc.o3.ecdh_access.EcdhAccess.SsoSecureAccess";
        if (id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c)) ||
            !allowed ||
            uin != identity.Uin.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            !guid.Equals(identity.Guid, StringComparison.OrdinalIgnoreCase) ||
            body.Length is 0 or > 32768 || body.Length % 2 != 0 || body.Any(c => !Uri.IsHexDigit(c)) || _identity() != identity)
            throw new InvalidDataException("Relay task scope invalid.");
        if (!_seen.Add(id)) return;
        if (_seen.Count > 128) _seen.Remove(_seen.First());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        int retcode; byte[] bytes;
        try { (retcode, bytes) = await _send(command, Convert.FromHexString(body), timeout.Token); }
        catch (Exception) when (!cancellation.IsCancellationRequested) { retcode = -1; bytes = []; }
        if (_identity() != identity) return;
        if (bytes.Length > 32768) { retcode = -1; bytes = []; }
        await Post("relay/result", new { client, id, retcode, body = Convert.ToHexString(bytes).ToLowerInvariant(), uin, guid = identity.Guid }, cancellation);
    }
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _http.Dispose();
        await _loop;
        _stopping.Dispose();
    }
}
