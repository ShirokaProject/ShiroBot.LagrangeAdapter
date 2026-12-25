using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class MacBackendChecks
{
    internal static async Task RunAsync()
    {
        const string guid = "0123456789abcdef0123456789abcdef";
        var app = new JsonObject { ["Guid"] = guid, ["DeviceName"] = "MacBook-Pro-321" };
        var key = BotKeystore.CreateEmpty();
        LagrangeConnectionOptions.ApplyMacDevice(key, app, null);
        Check(Convert.ToHexString(key.Guid).ToLowerInvariant() == guid && key.DeviceName == "MacBook-Pro-321", "MacDeviceProfileSetsGuidAndName");
        var preset = LagrangeAppInfoPresets.Get("Mac 7.0.5-55173")!;
        var presetInfo = LagrangeConnectionOptions.ResolveAppInfo(Protocols.MacOs, preset);
        LagrangeConnectionOptions.ValidatePlatform(Protocols.MacOs, presetInfo);
        Check(presetInfo.CurrentVersion == "7.0.5-55173" && presetInfo.PtVersion == "2.0.0" && presetInfo.SsoVersion == 5 &&
              presetInfo.AppId == 1600001602 && presetInfo.SubAppId == 537404830 && presetInfo.AppClientVersion == 13172 &&
              presetInfo.Qua == "V1_MAC_NQ_7.0.5_55173_GW_B" &&
              presetInfo.SdkInfo is { SdkVersion: "nt.wtlogin.0.0.1", MiscBitMap: 32764, MainSigMap: (Sig)169742560, SubSigMap: 0 },
              "Mac705PresetMatchesLoadedAppInfo");
        key.Uin = 123456;
        key.WLoginSigs.A2 = [1]; key.WLoginSigs.D2 = [2];
        var previous = key.Guid.ToArray();
        var wrong = app.DeepClone().AsObject(); wrong["Guid"] = new string('a', 32);
        try { LagrangeConnectionOptions.ApplyMacDevice(key, wrong, null); throw new Exception("mismatched session accepted"); }
        catch (InvalidDataException) { }
        Check(key.Guid.SequenceEqual(previous) && key.WLoginSigs.A2.SequenceEqual(new byte[] { 1 }), "MacDeviceMismatchPreservesExistingSession");
        foreach (var (signUrl, expectedPath) in new[] {
                     ("http://localhost", "/api/sign/sec-sign"),
                     ("http://localhost/mac/7.0.5-55173", "/mac/7.0.5-55173/api/sign/sec-sign")
                 })
        {
            using var handler = new SignHandler(guid, expectedPath);
            var options = new LagrangeAdapterConfig { Protocol = "MacOs", Uin = "123456", SignServer = signUrl, SignToken = "synthetic-mac-token" };
            using var provider = new LagrangeSignProvider(options, CancellationToken.None, handler, guid);
            var info = LagrangeConnectionOptions.ResolveAppInfo(Protocols.MacOs, new JsonObject { ["CurrentVersion"] = "7.0.5-55173" });
            using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.MacOs, SignProvider = provider }, key, info);
            var signed = await provider.GetSecSign(123456, "wtlogin.trans_emp", 12345, new byte[] { 0xca, 0xfe });
            Check(signed!.SecSign!.SequenceEqual(new byte[] { 10, 11 }) && signed.SecToken!.SequenceEqual(new byte[] { 12 }) && signed.SecExtra!.SequenceEqual(new byte[] { 13 }) && handler.Calls == 1, "MacProviderUsesYogurtSecSignEndpoint");
            var establish = await provider.GetSecSign(123456, "trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish", 12346, new byte[] { 0xde, 0xad });
            Check(establish is null && handler.Calls == 2, "MacProviderAllowsZeroTokenBootstrapForEstablish");
            try { await provider.GetSecSign(123456, "MessageSvc.PbSendMsg", 12347, new byte[] { 0x01 }); throw new Exception("503 swallowed for non-establish"); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable) { }
            Check(handler.Calls == 3, "MacProviderPropagates503ForNonEstablishCommands");
            key.Guid = new byte[16];
            try { await provider.GetSecSign(123456, "wtlogin.trans_emp", 12348, new byte[] { 1 }); throw new Exception("wrong GUID accepted"); }
            catch (InvalidDataException) { }
            Check(handler.Calls == 3, "MacProviderRejectsWrongGuidBeforeHttp");
            key.Guid = previous;
            try { await provider.GetSecSign(654321, "wtlogin.trans_emp", 12349, new byte[] { 1 }); throw new Exception("wrong account accepted"); }
            catch (InvalidDataException) { }
            Check(handler.Calls == 3, "MacProviderRejectsWrongAccountBeforeHttp");
        }
        Console.WriteLine("Mac device/session preservation, Yogurt sec-sign route, zero-token establish bootstrap and rejected identity checks passed.");

        var relayDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var relayHandler = new MacRelayHandler(guid, relayDone);
        var relayOpts = new LagrangeAdapterConfig { Protocol = "MacOs", Uin = "123456", SignServer = "http://localhost/mac/7.0.5-55173", SignToken = "synthetic-mac-token" };
        using var relayCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var relay = new LagrangeTokenRelay(relayOpts, "V1_MAC_NQ_7.0.5_55173_GW_B",
            () => new(true, 123456, guid),
            (cmd, body, _) => {
                Check(cmd == "trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish" && body.SequenceEqual(new byte[] { 0xde, 0xad }), "MacRelayDispatchesO3Command");
                return Task.FromResult((0, new byte[] { 0xbe, 0xef }));
            }, relayCts.Token, relayHandler, isMac: true);
        await relayDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await relay.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check(relayHandler.SawRegister && relayHandler.SawEvents && relayHandler.SawResult, "MacRelayFullLoopPassed");

        using var bootHandler = new MacBootstrapHandler(guid);
        using var bootCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var bootRelay = new LagrangeTokenRelay(relayOpts, "V1_MAC_NQ_7.0.5_55173_GW_B",
            () => new(false, 123456, guid),
            (_, _, _) => Task.FromResult((0, Array.Empty<byte>())),
            bootCts.Token, bootHandler, isMac: true);
        var bootOk = await bootRelay.BootstrapMacTokenAsync(123456, guid,
            (cmd, body, _) =>
            {
                Check(cmd == "trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey" && body.SequenceEqual(new byte[] { 0xde, 0xad }), "MacBootstrapUsesEstablishCommand");
                return Task.FromResult((0, new byte[] { 0xbe, 0xef }));
            }, bootCts.Token);
        Check(bootOk.Contains("ok=True", StringComparison.Ordinal) && bootHandler.SawBootstrapQuery && bootHandler.ResultCount == 1, "MacBootstrapSuccessContract");
        var bootFail = await bootRelay.BootstrapMacTokenAsync(123456, guid,
            (_, _, _) => Task.FromException<(int, byte[])>(new InvalidOperationException("sso rejected")),
            bootCts.Token);
        Check(bootFail.StartsWith("send_failed:trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey:", StringComparison.Ordinal) &&
              bootHandler.ResultCount == 2 && bootHandler.LastRetcode == -1, "MacBootstrapSendFailedClearsServerPending");
        Console.WriteLine("Mac token relay register/events/result and bootstrap contract check passed.");
    }

    private sealed class MacBootstrapHandler(string guid) : HttpMessageHandler
    {
        internal bool SawBootstrapQuery;
        internal int ResultCount;
        internal int LastRetcode;
        private readonly string _lease = new('c', 64);
        private readonly string _taskId = new('d', 32);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/mac/7.0.5-55173/relay/register")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"code\":0,\"client\":\"{_lease}\"}}") };
            if (path == "/mac/7.0.5-55173/relay/events")
            {
                if (request.RequestUri.Query.Contains("bootstrap=1", StringComparison.Ordinal)) SawBootstrapQuery = true;
                var sse = $"event: task\ndata: {{\"id\":\"{_taskId}\",\"command\":\"trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey\",\"body\":\"dead\",\"uin\":\"123456\",\"guid\":\"{guid}\"}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream") };
            }
            if (path == "/mac/7.0.5-55173/relay/result")
            {
                var res = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                ResultCount++;
                LastRetcode = res["retcode"]!.GetValue<int>();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"ok\":true}") };
            }
            throw new Exception("Unexpected Mac bootstrap path: " + path);
        }
    }

    private sealed class MacRelayHandler(string guid, TaskCompletionSource<bool> done) : HttpMessageHandler
    {
        internal bool SawRegister, SawEvents, SawResult;
        private readonly string _lease = new('a', 64);
        private readonly string _taskId = new('b', 32);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Check(request.Headers.Authorization?.Parameter == "synthetic-mac-token", "MacRelayAuthPreserved");
            if (path == "/mac/7.0.5-55173/relay/register")
            {
                var req = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                Check(req["uin"]!.GetValue<string>() == "123456" && req["guid"]!.GetValue<string>() == guid && req["qua"]!.GetValue<string>() == "V1_MAC_NQ_7.0.5_55173_GW_B", "MacRelayRegisterBody");
                SawRegister = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"code\":0,\"client\":\"{_lease}\"}}") };
            }
            if (path == "/mac/7.0.5-55173/relay/events")
            {
                Check(request.RequestUri.Query.Contains($"client={_lease}", StringComparison.Ordinal) && request.RequestUri.Query.Contains("uin=123456", StringComparison.Ordinal), "MacRelayEventsQuery");
                SawEvents = true;
                var sse = $"event: task\ndata: {{\"id\":\"{_taskId}\",\"command\":\"trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish\",\"body\":\"dead\",\"uin\":\"123456\",\"guid\":\"{guid}\"}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, System.Text.Encoding.UTF8, "text/event-stream") };
            }
            if (path == "/mac/7.0.5-55173/relay/result")
            {
                var res = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                Check(res["client"]!.GetValue<string>() == _lease && res["id"]!.GetValue<string>() == _taskId && res["retcode"]!.GetValue<int>() == 0 && res["body"]!.GetValue<string>() == "beef", "MacRelayResultBody");
                SawResult = true;
                done.TrySetResult(true);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"ok\":true}") };
            }
            throw new Exception("Unexpected Mac relay path: " + path);
        }
    }

    internal static async Task LiveAsync(string configPath, string output)
    {
        var config = JsonNode.Parse(await File.ReadAllTextAsync(configPath))!.AsObject();
        var uin = config["uin"]!.GetValue<long>();
        var options = new LagrangeAdapterConfig { Protocol = "MacOs", Uin = uin.ToString(), SignServer = config["origin"]!.GetValue<string>(), SignToken = config["token"]!.GetValue<string>(), FetchAppInfo = true };
        using var client = new LagrangeSignClient(options, CancellationToken.None);
        var remote = await client.RequestAsync($"appinfo?uin={uin}");
        var info = LagrangeConnectionOptions.ResolveAppInfo(Protocols.MacOs, remote);
        LagrangeConnectionOptions.ValidatePlatform(Protocols.MacOs, info);
        Check(info.CurrentVersion == "7.0.5-55173" && info.SubAppId == 537404830 && info.DeviceModel == config["model"]!.GetValue<string>(), "ShiroFetchesCurrentMacAppInfoAndProfile");
        var key = BotKeystore.CreateEmpty();
        LagrangeConnectionOptions.ApplyMacDevice(key, remote, null);
        Check(Convert.ToHexString(key.Guid).ToLowerInvariant() == config["guid"]!.GetValue<string>(), "ShiroUsesPersistedMacGuid");
        var sessionJson = JsonSerializer.Serialize(key, LagrangeConnectionOptions.SessionJson);
        var reloaded = JsonSerializer.Deserialize<BotKeystore>(sessionJson, LagrangeConnectionOptions.SessionJson)!;
        Check(reloaded.Guid.SequenceEqual(key.Guid) && reloaded.DeviceName == key.DeviceName, "ShiroSessionRoundTripPreservesMacIdentity");
        using var provider = new LagrangeSignProvider(options, CancellationToken.None, handler: null, expectedGuid: LagrangeConnectionOptions.ExtractRemoteGuid(remote));
        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.MacOs, SignProvider = provider }, reloaded, info);
        var rows = new List<object>();
        foreach (var (cmd, length, seq) in new[] { ("wtlogin.trans_emp", 96, 5010001), ("OidbSvcTrpcTcp.0x102a_1", 28, 5010002) })
        {
            var signed = await provider.GetSecSign(uin, cmd, seq, Convert.FromHexString("00112233445566778899aabbccddeeff"));
            Check(signed?.SecSign?.Length == length && signed.SecToken?.Length == 12 && signed.SecExtra?.Length > 0, "ShiroSignsLongAndShortViaRealMacBackend");
            rows.Add(new { command = cmd, signatureBytes = signed!.SecSign!.Length, signatureSha256 = Convert.ToHexString(SHA256.HashData(signed.SecSign)).ToLowerInvariant() });
        }
        var receipt = new { matched = true, checks = new[] { "ShiroFetchesCurrentMacAppInfoAndProfile", "ShiroUsesPersistedMacGuid", "ShiroSessionRoundTripPreservesMacIdentity", "ShiroSignsLongAndShortViaRealMacBackend" }, signatures = rows, qqBusinessPacketSent = false };
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var file = new FileStream(output, fileOptions);
        await JsonSerializer.SerializeAsync(file, receipt);
        Console.WriteLine("Shiro real backend AppInfo, device, long/short signature and session round-trip passed.");
    }

    private static void Check(bool condition, string name) { if (!condition) throw new Exception(name); }

    private sealed class SignHandler(string guid, string expectedPath) : HttpMessageHandler
    {
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var value = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            Check(request.RequestUri!.AbsolutePath == expectedPath && request.Headers.Authorization?.Parameter == "synthetic-mac-token", "MacBackendPathAndAuthPreserved");
            var cmd = value["command"]!.GetValue<string>();
            Check(value["uin"]!.GetValue<long>() == 123456 && value["guid"]!.GetValue<string>() == guid && value["qua"]!.GetValue<string>() == "V1_MAC_NQ_7.0.5_55173_GW_B", "MacSignIdentityAndVersionForwarded");
            if (cmd is "trpc.o3.ecdh_access.EcdhAccess.SsoSecureA2Establish" or "MessageSvc.PbSendMsg")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"code\":503,\"message\":\"token required\"}") };
            Check(value["seq"]!.GetValue<int>() == 12345 && value["body"]!.GetValue<string>() == "cafe" && cmd == "wtlogin.trans_emp", "MacSignCommandAndBodyForwarded");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":0,\"message\":\"\",\"value\":{\"sec_sign\":\"0a0b\",\"sec_token\":\"0c\",\"sec_extra\":\"0d\"}}") };
        }
    }
}
