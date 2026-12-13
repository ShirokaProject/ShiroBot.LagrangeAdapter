using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class HarmonyLoginChecks
{
    private const string SyntheticGuid = "00112233445566778899aabbccddeeff";

    internal static async Task Run(Assembly assembly)
    {
        CheckPresetAndDeviceCatalog(assembly);
        await CheckSignProviderContract(assembly);
        await CheckTlvOmissionAndHarmonyDeviceReport(assembly);
        await CheckHarmonyInfoSync(assembly);
        await CheckHarmonyDashboardContract(assembly);
        Console.WriteLine("Harmony 9.2.71 preset, O3-only sign/omitted TLV 0x544/0x553, Huawei device TLVs, InfoSync and dashboard checks passed (offline).");
    }

    private static BotAppInfo ResolveAppInfo(Assembly assembly, Protocols protocol, JsonObject? overrides)
    {
        var optionsType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeConnectionOptions")!;
        return (BotAppInfo)optionsType.GetMethod("ResolveAppInfo", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [protocol, overrides])!;
    }

    private static void ValidatePlatform(Assembly assembly, Protocols protocol, BotAppInfo info)
    {
        var optionsType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeConnectionOptions")!;
        optionsType.GetMethod("ValidatePlatform", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [protocol, info]);
    }

    private static JsonObject? GetPreset(Assembly assembly, string preset)
    {
        var presetsType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeAppInfoPresets")!;
        return (JsonObject?)presetsType.GetMethod("Get", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [preset]);
    }

    private static void CheckPresetAndDeviceCatalog(Assembly assembly)
    {
        var config = new LagrangeAdapterConfig
        {
            AppInfoPreset = "Harmony 9.2.71",
            Protocol = "Linux",
            SignServer = "http://127.0.0.1:8080"
        };
        config.Validate();
        var effectiveProtocol = (string)typeof(LagrangeAdapterConfig)
            .GetProperty("EffectiveProtocol", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(config)!;
        if (effectiveProtocol != nameof(Protocols.Harmony) ||
            typeof(LagrangeAdapterConfig).GetProperty("HarmonyO3Only") is not null)
            throw new Exception("Harmony preset did not select Harmony protocol or still exposed HarmonyO3Only.");

        var presetNode = GetPreset(assembly, "Harmony 9.2.71")
                         ?? throw new Exception("Embedded Harmony 9.2.71 preset missing.");
        var resolved = ResolveAppInfo(assembly, Protocols.Harmony, presetNode);
        ValidatePlatform(assembly, Protocols.Harmony, resolved);
        if (resolved.AppId != 16 || resolved.SubAppId != 537390531 || resolved.PtVersion != "9.2.71" ||
            resolved.Os != "Harmony" || resolved.VendorOs != "HarmonyOS" || resolved.Qua != "" ||
            resolved.PackageName != "com.tencent.mqq" || resolved.ApkSignatureMd5.Length != 0 ||
            resolved.DeviceBrand != "HUAWEI" || resolved.DeviceModel != "ALN-AL00" ||
            resolved.OsVersion != "5.0.0" || resolved.OsBuild != "5.0.0.123")
            throw new Exception("Embedded Harmony 9.2.71 preset metadata mismatch.");

        try
        {
            new LagrangeAdapterConfig { Protocol = "Harmony" }.Validate();
            throw new Exception("Harmony without SignServer was accepted.");
        }
        catch (ArgumentException) { }

        try
        {
            ValidatePlatform(assembly, Protocols.Harmony, new BotAppInfo { Os = "Android" });
            throw new Exception("Harmony accepted Android AppInfo.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        if (HarmonyDeviceCatalog.DeriveDeviceName("ALN-AL00") != "HUAWEI Mate 60 Pro" ||
            HarmonyDeviceCatalog.DeriveDeviceName("PLR-AL00") != "HUAWEI Mate 70 Pro" ||
            HarmonyDeviceCatalog.DeriveDeviceName("PCE-W29") != "HUAWEI MatePad Pro 13.2")
            throw new Exception("Harmony device name mapping mismatch.");
    }

    private static async Task CheckSignProviderContract(Assembly assembly)
    {
        var appInfo = ResolveAppInfo(assembly, Protocols.Harmony, GetPreset(assembly, "Harmony 9.2.71"));

        // 1. O3-only mode (default): /sign works with empty Qua, empty gated sign returns null,
        // and GetEnergy/GetDebugXwid return empty arrays with zero HTTP calls.
        var o3Handler = new HarmonySignHandler();
        using (var signer = new LagrangeHarmonySignProvider(
                   new LagrangeAdapterConfig { Protocol = "Harmony", SignServer = "http://127.0.0.1:8080", Uin = "123456" },
                   CancellationToken.None, o3Only: true, o3Handler))
        {
            using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony, SignProvider = signer }, appInfo);
            var signed = await signer.GetSecSign(123456, "wtlogin.login", 1, new byte[] { 0x41, 0x42, 0x43, 0x44 });
            if (signed is null || !signed.SecSign!.SequenceEqual(new byte[] { 0x11, 0x22 }) ||
                signed.SecToken!.Length != 0 || signed.SecExtra!.Length != 0)
                throw new Exception("Harmony O3 /sign decoding mismatch.");

            var gated = await signer.GetSecSign(123456, "MessageSvc.PbGetMsg", 2, new byte[] { 0x41 });
            if (gated is not null)
                throw new Exception("Harmony empty gated signature should return null.");

            var energy = await signer.GetEnergy(123456, "810_9");
            var attach = await signer.GetDebugXwid(123456, "810_9");
            if (energy.Length != 0 || attach.Length != 0 || o3Handler.EnergyCalls != 0 || o3Handler.AttachCalls != 0)
                throw new Exception("Harmony O3-only mode must omit /energy and /get_tlv553 calls.");
        }

        // 2. Non-O3-only mode forwards /energy and /get_tlv553 normally.
        var fullHandler = new HarmonySignHandler();
        using (var signer = new LagrangeHarmonySignProvider(
                   new LagrangeAdapterConfig { Protocol = "Harmony", SignServer = "http://127.0.0.1:8080", Uin = "123456" },
                   CancellationToken.None, o3Only: false, fullHandler))
        {
            using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony, SignProvider = signer }, appInfo);
            var energy = await signer.GetEnergy(123456, "810_9");
            var attach = await signer.GetDebugXwid(123456, "810_9");
            if (!energy.SequenceEqual(new byte[] { 0xee }) || !attach.SequenceEqual(new byte[] { 0xaa }) ||
                fullHandler.EnergyCalls != 1 || fullHandler.AttachCalls != 1)
                throw new Exception("Harmony non-O3-only energy/tlv553 forwarding mismatch.");
        }
    }

    private static async Task CheckTlvOmissionAndHarmonyDeviceReport(Assembly assembly)
    {
        var core = typeof(BotContext).Assembly;
        var appInfo = ResolveAppInfo(assembly, Protocols.Harmony, GetPreset(assembly, "Harmony 9.2.71"));
        var keystore = BotKeystore.CreateEmpty();
        keystore.Uin = 123456;
        keystore.Guid = Convert.FromHexString(SyntheticGuid);
        keystore.DeviceName = "HUAWEI Mate 60 Pro";
        keystore.WLoginSigs.TgtgtKey = new byte[16];
        for (var i = 0; i < 16; i++) keystore.WLoginSigs.TgtgtKey[i] = (byte)(i + 1);

        var handler = new HarmonySignHandler();
        using var signer = new LagrangeHarmonySignProvider(
            new LagrangeAdapterConfig { Protocol = "Harmony", SignServer = "http://127.0.0.1:8080", Uin = "123456" },
            CancellationToken.None, o3Only: true, handler);
        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony, SignProvider = signer }, keystore, appInfo);

        var wtType = core.GetType("Lagrange.Core.Internal.Packets.Login.WtLogin")!;
        var shareKeyField = wtType.GetField("_shareKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var build09 = wtType.GetMethod("BuildOicq09Android", BindingFlags.Instance | BindingFlags.Public)!;
        var teaType = core.GetType("Lagrange.Core.Utility.Cryptography.TeaProvider")!;
        var teaDecrypt = teaType.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(m => m.Name == "Decrypt" && m.GetParameters().Length == 2)
            .CreateDelegate<TeaDecryptDelegate>();

        // Mirrors VerifyHarmony.java: O3-only BuildOicq09Android makes 0 energy/attach HTTP calls,
        // omits TLV 0x544 and 0x553 rather than writing empty placeholders, and embeds Huawei HarmonyOS metadata in TLV 0x144.
        var wt = Activator.CreateInstance(wtType, [bot])!;
        var packet = await (Task<ReadOnlyMemory<byte>>)build09.Invoke(wt, ["test-password", null])!;
        if (packet.Length == 0 || handler.EnergyCalls != 0 || handler.AttachCalls != 0)
            throw new Exception("Harmony BuildOicq09Android failed or called energy/attach in O3-only mode.");

        var shareKey = (byte[])shareKeyField.GetValue(wt)!;
        var o3Tlvs = ParseTlvMap(DecryptOicq09Payload(packet.Span, shareKey, teaDecrypt), prefixedCommand: true);
        if (o3Tlvs.ContainsKey(0x544) || o3Tlvs.ContainsKey(0x553))
            throw new Exception("Harmony O3-only must omit TLV 0x544 and 0x553 rather than writing empty placeholders.");
        if (!o3Tlvs.TryGetValue(0x144, out var enc144))
            throw new Exception("Harmony BuildOicq09Android missing TLV 0x144.");

        var inner144Bytes = teaDecrypt(enc144, keystore.WLoginSigs.TgtgtKey);
        var inner144 = ParseTlvMap(inner144Bytes, prefixedCommand: false);
        if (!inner144.ContainsKey(0x124) || !inner144.ContainsKey(0x128) || !inner144.ContainsKey(0x52D) || !inner144.ContainsKey(0x16E))
            throw new Exception("Harmony TLV 0x144 missing expected device report TLVs.");

        var ascii = Encoding.UTF8.GetString(inner144Bytes);
        if (!ascii.Contains("harmony", StringComparison.Ordinal) ||
            !ascii.Contains("5.0.0", StringComparison.Ordinal) ||
            !ascii.Contains("ALN-AL00", StringComparison.Ordinal) ||
            !ascii.Contains("HUAWEI", StringComparison.Ordinal) ||
            !ascii.Contains("5.10.198-ohos", StringComparison.Ordinal) ||
            !ascii.Contains("HUAWEI Mate 60 Pro", StringComparison.Ordinal) ||
            ascii.Contains("alioth", StringComparison.Ordinal) ||
            ascii.Contains("Redmi", StringComparison.Ordinal))
            throw new Exception("Harmony device TLVs still contained Android/Redmi placeholders or missed Huawei metadata.");

        // Non-O3-only mode with non-empty energy/attach must still emit normal TLV 0x544 and 0x553.
        var fullHandler = new HarmonySignHandler();
        using var fullSigner = new LagrangeHarmonySignProvider(
            new LagrangeAdapterConfig { Protocol = "Harmony", SignServer = "http://127.0.0.1:8080", Uin = "123456" },
            CancellationToken.None, o3Only: false, fullHandler);
        using var fullBot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony, SignProvider = fullSigner }, keystore, appInfo);
        var fullWt = Activator.CreateInstance(wtType, [fullBot])!;
        var fullPacket = await (Task<ReadOnlyMemory<byte>>)build09.Invoke(fullWt, ["test-password", null])!;
        var fullShareKey = (byte[])shareKeyField.GetValue(fullWt)!;
        var fullTlvs = ParseTlvMap(DecryptOicq09Payload(fullPacket.Span, fullShareKey, teaDecrypt), prefixedCommand: true);
        if (fullHandler.EnergyCalls != 1 || fullHandler.AttachCalls != 1 ||
            !fullTlvs.TryGetValue(0x544, out var tlv544) || !tlv544.SequenceEqual(new byte[] { 0xee }) ||
            !fullTlvs.TryGetValue(0x553, out var tlv553) || !tlv553.SequenceEqual(new byte[] { 0xaa }))
            throw new Exception("Harmony non-O3-only TLV 0x544/0x553 emission mismatch.");
    }

    private delegate byte[] TeaDecryptDelegate(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key);

    private static byte[] DecryptOicq09Payload(ReadOnlySpan<byte> packet, byte[] shareKey, TeaDecryptDelegate teaDecrypt)
    {
        if (packet.Length < 52 || packet[0] != 0x02 || packet[^1] != 0x03)
            throw new Exception("Unexpected OICQ packet framing.");
        var pubKeyLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(48, 2));
        var cipherStart = 50 + pubKeyLen;
        return teaDecrypt(packet[cipherStart..^1], shareKey);
    }

    private static Dictionary<ushort, byte[]> ParseTlvMap(ReadOnlySpan<byte> data, bool prefixedCommand)
    {
        var offset = prefixedCommand ? 2 : 0;
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        var result = new Dictionary<ushort, byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            var tag = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            var len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            offset += 4;
            result[tag] = data.Slice(offset, len).ToArray();
            offset += len;
        }
        return result;
    }

    private static async Task CheckHarmonyInfoSync(Assembly assembly)
    {
        var core = typeof(BotContext).Assembly;
        var appInfo = ResolveAppInfo(assembly, Protocols.Harmony, GetPreset(assembly, "Harmony 9.2.71"));
        var keystore = BotKeystore.CreateEmpty();
        keystore.Uin = 123456;
        keystore.Guid = Convert.FromHexString(SyntheticGuid);
        keystore.DeviceName = "HUAWEI Mate 60 Pro";

        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony }, keystore, appInfo);

        var infoSyncType = core.GetType("Lagrange.Core.Internal.Services.System.InfoSyncServiceAndroid")!;
        var infoSync = Activator.CreateInstance(infoSyncType)!;
        var syncBuild = infoSyncType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var syncReqEventType = core.GetType("Lagrange.Core.Internal.Events.System.InfoSyncEventReq")!;
        var syncReqEvent = Activator.CreateInstance(syncReqEventType, [false])!;
        var syncBytes = await (ValueTask<ReadOnlyMemory<byte>>)syncBuild.Invoke(infoSync, [syncReqEvent, bot])!;

        var protoHelper = core.GetType("Lagrange.Core.Utility.ProtoHelper")!;
        var deserializeDef = protoHelper.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 &&
                         m.GetParameters()[0].ParameterType == typeof(ReadOnlySpan<byte>));
        var syncProtoType = core.GetType("Lagrange.Core.Internal.Packets.System.SsoInfoSyncRequest")!;
        var syncProto = typeof(HarmonyLoginChecks).GetMethod(nameof(InvokePbDeserialize), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(syncProtoType).Invoke(null, [deserializeDef, syncBytes.ToArray()])!;

        var regInfo = syncProtoType.GetProperty("RegisterInfo")!.GetValue(syncProto)!;
        var devInfo = regInfo.GetType().GetProperty("DeviceInfo")!.GetValue(regInfo)!;
        if ((string)devInfo.GetType().GetProperty("DevName")!.GetValue(devInfo)! != "HUAWEI Mate 60 Pro" ||
            (string)devInfo.GetType().GetProperty("DevType")!.GetValue(devInfo)! != "ALN-AL00" ||
            (string)devInfo.GetType().GetProperty("OsVer")!.GetValue(devInfo)! != "5.0.0" ||
            (string)devInfo.GetType().GetProperty("Brand")!.GetValue(devInfo)! != "HUAWEI" ||
            (string)devInfo.GetType().GetProperty("VendorOsName")!.GetValue(devInfo)! != "HarmonyOS" ||
            (uint)regInfo.GetType().GetProperty("RegType")!.GetValue(regInfo)! != 1u)
            throw new Exception("Harmony InfoSync device metadata mismatch.");
    }

    private delegate T SpanDeserializeDelegate<out T>(ReadOnlySpan<byte> data);

    private static object InvokePbDeserialize<T>(MethodInfo openDeserialize, byte[] bytes) =>
        openDeserialize.MakeGenericMethod(typeof(T)).CreateDelegate<SpanDeserializeDelegate<T>>()(bytes)!;

    private static async Task CheckHarmonyDashboardContract(Assembly assembly)
    {
        var appInfo = ResolveAppInfo(assembly, Protocols.Harmony, GetPreset(assembly, "Harmony 9.2.71"));
        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.Harmony }, appInfo);
        var adapter = new LagrangeAdapter();
        var adapterType = typeof(LagrangeAdapter);
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        adapterType.GetProperty("CurrentConfigValue")!.SetValue(adapter, new LagrangeAdapterConfig
        {
            Protocol = "Harmony",
            SignServer = "http://127.0.0.1:8080"
        });
        var session = adapterType.GetField("_services", flags)!.GetValue(adapter)!;
        session.GetType().GetProperty("ActiveContext")!.SetValue(session, bot);
        adapterType.GetField("_started", flags)!.SetValue(adapter, true);

        var set = adapterType.GetMethod("SetVerification", flags)!;
        var handle = adapterType.GetMethod("HandleLoginPageAsync", flags)!;
        async Task<JsonObject> Call(string action, JsonObject? input = null) =>
            (JsonObject)(await (Task<JsonNode?>)handle.Invoke(adapter, [action, input, CancellationToken.None])!)!;

        var state = await Call("status");
        if (state["protocol"]!.GetValue<string>() != "Harmony" ||
            state["qrSupported"]!.GetValue<bool>() ||
            state["passwordlessSmsSupported"]!.GetValue<bool>())
            throw new Exception("Harmony dashboard capability flags mismatch.");

        set.Invoke(adapter, [bot, "captcha", "https://ti.qq.com/safe/tools/captcha/index.html?sid=hm-sid&uin=0", null]);
        try
        {
            var captchaState = await Call("status");
            var url = new Uri(captchaState["verificationUrl"]!.GetValue<string>());
            if (!captchaState["localCaptchaSolver"]!.GetValue<bool>() || !url.IsLoopback ||
                !url.AbsolutePath.StartsWith("/captcha/", StringComparison.Ordinal))
                throw new Exception("Harmony captcha did not launch adapter-hosted local solver.");
            using var http = new HttpClient();
            var html = await http.GetStringAsync(url);
            if (!html.Contains("\"sid\":\"hm-sid\"", StringComparison.Ordinal))
                throw new Exception("Harmony local captcha solver page missing sid.");
        }
        finally
        {
            adapterType.GetMethod("ClearVerification", flags)!.Invoke(adapter, null);
        }
    }

    private sealed class HarmonySignHandler : HttpMessageHandler
    {
        public int SignCalls { get; private set; }
        public int EnergyCalls { get; private set; }
        public int AttachCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            return request.RequestUri!.AbsolutePath switch
            {
                "/sign" => HandleSign(body),
                "/energy" => HandleEnergy(),
                "/get_tlv553" => HandleAttach(),
                _ => throw new Exception($"Unexpected Harmony endpoint: {request.RequestUri.AbsolutePath}")
            };
        }

        private HttpResponseMessage HandleSign(JsonObject body)
        {
            SignCalls++;
            if (body["version"]!.GetValue<string>() != "9.2.71")
                throw new Exception("Harmony /sign version mismatch.");
            var cmd = body["cmd"]!.GetValue<string>();
            var hex = cmd == "wtlogin.login" ? "1122" : "";
            return JsonResponse($"{{\"code\":0,\"msg\":\"success\",\"data\":{{\"sign\":\"{hex}\",\"token\":\"\",\"extra\":\"\"}}}}");
        }

        private HttpResponseMessage HandleEnergy()
        {
            EnergyCalls++;
            return JsonResponse("{\"code\":0,\"data\":\"ee\"}");
        }

        private HttpResponseMessage HandleAttach()
        {
            AttachCalls++;
            return JsonResponse("{\"code\":0,\"data\":\"aa\"}");
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
