using System.Buffers.Binary;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class IpadLoginChecks
{
    private const string SyntheticGuid = "00112233445566778899aabbccddeeff";
    private const string SyntheticQua = "V1_IPH_SQ_9.3.86_1_APP_A";

    internal static async Task Run(Assembly assembly)
    {
        CheckPresetAndPlatformValidation(assembly);
        CheckFlatAppInfoAndGuidExtraction(assembly);
        await CheckIpadSignProviderContract(assembly);
        await CheckCoreNtLoginAndInfoSync(assembly);
        await CheckIpadTokenRelay();
        await CheckIpadDashboardContract(assembly);
        Console.WriteLine("iPad preset, flat /appinfo + Guid, 4-field sign/energy/attach, NTLogin A1/head/cookie, InfoSync, relay and dashboard checks passed (offline).");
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

    private static void CheckPresetAndPlatformValidation(Assembly assembly)
    {
        var config = new LagrangeAdapterConfig
        {
            AppInfoPreset = "iPad 9.3.86",
            Protocol = "Linux",
            SignServer = "https://sign.example.test/"
        };
        config.Validate();
        var effectiveProtocol = (string)typeof(LagrangeAdapterConfig)
            .GetProperty("EffectiveProtocol", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(config)!;
        if (effectiveProtocol != nameof(Protocols.IPad))
            throw new Exception("iPad preset did not select IPad protocol.");

        var presetNode = GetPreset(assembly, "iPad 9.3.86")
                         ?? throw new Exception("Embedded iPad preset missing.");
        var resolved = ResolveAppInfo(assembly, Protocols.IPad, presetNode);
        ValidatePlatform(assembly, Protocols.IPad, resolved);
        if (resolved.AppId != 16 || resolved.SubAppId != 537401682 || resolved.PtVersion != "9.3.86" ||
            resolved.PackageName != "com.tencent.mqq" || resolved.DeviceModel != "iPad13,16")
            throw new Exception("Embedded iPad preset metadata mismatch.");

        // Missing SignServer must be rejected for IPad.
        try
        {
            new LagrangeAdapterConfig { Protocol = "IPad" }.Validate();
            throw new Exception("IPad without SignServer was accepted.");
        }
        catch (ArgumentException) { }

        // Cross-platform AppInfo mismatch must be rejected.
        try
        {
            ValidatePlatform(assembly, Protocols.IPad, new BotAppInfo { Os = "Android" });
            throw new Exception("IPad accepted Android AppInfo.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }

        var catalogType = assembly.GetType("ShiroBot.LagrangeAdapter.IpadDeviceCatalog")!;
        var derive = catalogType.GetMethod("DeriveDeviceName", BindingFlags.Static | BindingFlags.NonPublic)!;
        if ((string)derive.Invoke(null, ["iPad13,16"])! != "iPad 13,16" ||
            (string)derive.Invoke(null, ["iPad16,3"])! != "iPad 16,3" ||
            (string)derive.Invoke(null, ["unknown"])! != "iPad")
            throw new Exception("iPad device name derivation rule mismatch.");
    }

    private static void CheckFlatAppInfoAndGuidExtraction(Assembly assembly)
    {
        var remoteJson = CreateRemoteAppInfoJson();
        var optionsType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeConnectionOptions")!;
        var extractGuid = optionsType.GetMethod("ExtractRemoteGuid", BindingFlags.Static | BindingFlags.NonPublic)!;
        var guid = (string?)extractGuid.Invoke(null, [remoteJson]);
        if (guid != SyntheticGuid)
            throw new Exception("Flat iPad /appinfo Guid extraction mismatch.");

        var resolved = ResolveAppInfo(assembly, Protocols.IPad, remoteJson);
        ValidatePlatform(assembly, Protocols.IPad, resolved);
        if (resolved.Os != "iPadOS" || resolved.PtVersion != "9.3.86" || resolved.SubAppId != 537401682 ||
            resolved.Qua != SyntheticQua || resolved.DeviceBrand != "Apple" ||
            resolved.DeviceModel != "iPad14,5" || resolved.OsVersion != "18.3.1" ||
            resolved.SdkInfo.SdkVersion != "6.2.2.0803")
            throw new Exception("Flat iPad /appinfo projection mismatch.");

        // Invalid GUID must be rejected.
        var badGuid = (JsonObject)remoteJson.DeepClone();
        badGuid["Guid"] = "not-a-guid";
        try
        {
            extractGuid.Invoke(null, [badGuid]);
            throw new Exception("Invalid Guid was accepted.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
    }

    private static async Task CheckIpadSignProviderContract(Assembly assembly)
    {
        var appInfo = ResolveAppInfo(assembly, Protocols.IPad, CreateRemoteAppInfoJson());

        var providerType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeIpadSignProvider")!;
        var handler = new IpadSignHandler();
        using var signer = (IDisposable)Activator.CreateInstance(
            providerType,
            new LagrangeAdapterConfig
            {
                Protocol = "IPad",
                SignServer = "http://localhost:13123",
                SignToken = "synthetic-ipad-token",
                Uin = "123456"
            },
            CancellationToken.None,
            SyntheticGuid,
            handler)!;
        var provider = (AndroidBotSignProvider)signer;

        var keystore = BotKeystore.CreateEmpty();
        keystore.Guid = Convert.FromHexString(SyntheticGuid);
        keystore.DeviceName = "iPad 13,16";
        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.IPad, SignProvider = provider }, keystore, appInfo);

        if (!provider.IsWhiteListCommand("trpc.login.ecdh.EcdhService.SsoNTLoginPasswordLogin") ||
            !provider.IsWhiteListCommand("wtlogin.login") ||
            !provider.IsWhiteListCommand("MessageSvc.PbSendMsg") ||
            !provider.IsWhiteListCommand("trpc.group.long_msg_interface.MsgService.SsoRecvLongMsg") ||
            provider.IsWhiteListCommand("trpc.group.long_msg_interface.MsgService.SsoSendLongMsg") ||
            provider.IsWhiteListCommand("trpc.msg.msg_svc.MsgService.SsoC2CRecallMsg") ||
            provider.IsWhiteListCommand("not-a-sign-command"))
            throw new Exception("iPad command whitelist policy mismatch.");

        var emptySign = await provider.GetSecSign(123456, "MessageSvc.PbSendMsg", 1000, ReadOnlyMemory<byte>.Empty);
        if (emptySign is not null || handler.Calls != 0)
            throw new Exception("iPad sign provider should return null without calling server on empty body.");

        var sign = await provider.GetSecSign(123456, "trpc.login.ecdh.EcdhService.SsoNTLoginPasswordLogin", 1001, new byte[] { 0xca, 0xfe });
        if (!sign!.SecSign!.SequenceEqual(new byte[] { 0x0a, 0x0b }) ||
            !sign.SecToken!.SequenceEqual(new byte[] { 0x0c }) ||
            !sign.SecExtra!.SequenceEqual(new byte[] { 0x0d }))
            throw new Exception("iPad sign response decoding mismatch.");

        var energy = await provider.GetEnergy(123456, "810_9");
        var attach = await provider.GetDebugXwid(123456, "810_9");
        if (!energy.SequenceEqual(new byte[] { 0xee }) || !attach.SequenceEqual(new byte[] { 0xaa }) || handler.Calls != 3)
            throw new Exception("iPad energy/attach forwarding mismatch.");

        // Mismatched session GUID must be rejected before sending a request.
        keystore.Guid = new byte[16];
        try
        {
            await provider.GetSecSign(123456, "wtlogin.login", 1002, new byte[] { 0x01 });
            throw new Exception("iPad sign provider accepted mismatched GUID.");
        }
        catch (InvalidDataException) { }
    }

    private static async Task CheckCoreNtLoginAndInfoSync(Assembly assembly)
    {
        var core = typeof(BotContext).Assembly;
        var appInfo = ResolveAppInfo(assembly, Protocols.IPad, GetPreset(assembly, "iPad 9.3.86"));
        var keystore = BotKeystore.CreateEmpty();
        keystore.Uin = 123456789;
        keystore.Guid = Convert.FromHexString(SyntheticGuid);
        keystore.DeviceName = "iPad 13,16";
        keystore.WLoginSigs.TgtgtKey = []; // Intentionally empty to confirm auto-init to 16 bytes.

        var sessionKey = SHA256.HashData("synthetic-ipad-session-key"u8)[..16];
        var sessionTicket = "synthetic-session-ticket"u8.ToArray();
        var stateObj = typeof(BotKeystore).GetProperty("State", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(keystore)!;
        stateObj.GetType().GetProperty("KeyExchangeSession")!.SetValue(stateObj, (sessionTicket, sessionKey));

        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.IPad }, keystore, appInfo);

        var protoHelper = core.GetType("Lagrange.Core.Utility.ProtoHelper")!;
        var aesGcm = core.GetType("Lagrange.Core.Utility.Cryptography.AesGcmProvider")!;
        var decryptGcm = aesGcm.GetMethod("Decrypt", BindingFlags.Static | BindingFlags.Public)!.CreateDelegate<TwoSpanBytesDelegate>();
        var encryptGcm = aesGcm.GetMethod("Encrypt", BindingFlags.Static | BindingFlags.Public)!.CreateDelegate<TwoSpanBytesDelegate>();
        var serializeDef = protoHelper.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(m => m.Name == "Serialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
        var deserializeDef = protoHelper.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 &&
                         m.GetParameters()[0].ParameterType == typeof(ReadOnlySpan<byte>));
        var invokeDeserialize = typeof(IpadLoginChecks).GetMethod(nameof(InvokePbDeserialize), BindingFlags.Static | BindingFlags.NonPublic)!;

        ReadOnlyMemory<byte> PbSerialize(Type t, object value) =>
            (ReadOnlyMemory<byte>)serializeDef.MakeGenericMethod(t).Invoke(null, [value])!;

        object PbDeserialize(Type t, byte[] bytes) =>
            invokeDeserialize.MakeGenericMethod(t).Invoke(null, [deserializeDef, bytes])!;

        // 1. Verify PasswordLoginService is subscribed for IPad and matches acidify IpadNTPasswordCodec byte-for-byte.
        var pwdServiceType = core.GetType("Lagrange.Core.Internal.Services.Login.PasswordLoginService")!;
        var pwdService = Activator.CreateInstance(pwdServiceType)!;
        var buildMethod = pwdServiceType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var parseMethod = pwdServiceType.GetMethod("Parse", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pwdReqType = core.GetType("Lagrange.Core.Internal.Events.Login.PasswordLoginEventReq")!;

        const string password = "test-ipad-password";
        var pwdReq = Activator.CreateInstance(pwdReqType, [password, null])!;
        var wire = await (ValueTask<ReadOnlyMemory<byte>>)buildMethod.Invoke(pwdService, [pwdReq, bot])!;
        if (keystore.WLoginSigs.TgtgtKey.Length != 16)
            throw new Exception("iPad NTLogin did not initialize 16-byte TgtgtKey.");

        var forwardType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginForwardRequest")!;
        var forward = PbDeserialize(forwardType, wire.ToArray());
        var fwdTicket = (byte[])forwardType.GetProperty("SessionTicket")!.GetValue(forward)!;
        var fwdType = (uint)forwardType.GetProperty("Type")!.GetValue(forward)!;
        var fwdBuffer = (byte[])forwardType.GetProperty("Buffer")!.GetValue(forward)!;
        var fwdSecBuffer = (byte[]?)forwardType.GetProperty("SecBuffer")!.GetValue(forward);
        if (!fwdTicket.SequenceEqual(sessionTicket) || fwdType != 1 || fwdBuffer.Length == 0 || (fwdSecBuffer is { Length: > 0 }))
            throw new Exception("iPad NTLogin must use standard NTLoginForwardRequest.Buffer.");

        var plainCommon = decryptGcm(fwdBuffer, sessionKey);
        var commonType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginCommon")!;
        var common = PbDeserialize(commonType, plainCommon);
        var head = commonType.GetProperty("Head")!.GetValue(common)!;
        var userInfo = head.GetType().GetProperty("UserInfo")!.GetValue(head)!;
        var clientInfo = head.GetType().GetProperty("ClientInfo")!.GetValue(head)!;
        var headAppInfo = head.GetType().GetProperty("AppInfo")!.GetValue(head)!;

        if ((string)userInfo.GetType().GetProperty("Account")!.GetValue(userInfo)! != "123456789" ||
            (string)clientInfo.GetType().GetProperty("DeviceType")!.GetValue(clientInfo)! != "iPad13,16" ||
            (string)clientInfo.GetType().GetProperty("DeviceName")!.GetValue(clientInfo)! != "iPad 13,16" ||
            Convert.ToInt32(clientInfo.GetType().GetProperty("Platform")!.GetValue(clientInfo)!) != 1 || // PLATFORM_IOS
            !((byte[])clientInfo.GetType().GetProperty("Guid")!.GetValue(clientInfo)!).SequenceEqual(keystore.Guid) ||
            (string)headAppInfo.GetType().GetProperty("Version")!.GetValue(headAppInfo)! != "9.3.86" ||
            (int)headAppInfo.GetType().GetProperty("AppId")!.GetValue(headAppInfo)! != 16 ||
            (string)headAppInfo.GetType().GetProperty("AppName")!.GetValue(headAppInfo)! != "com.tencent.mqq" ||
            (string)headAppInfo.GetType().GetProperty("Qua")!.GetValue(headAppInfo)! != SyntheticQua)
            throw new Exception("iPad NTLoginHead metadata mismatch.");

        var bodyMem = (ReadOnlyMemory<byte>)commonType.GetProperty("Body")!.GetValue(common)!;
        var reqBodyType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginPasswordLoginReqBody")!;
        var reqBody = PbDeserialize(reqBodyType, bodyMem.ToArray());
        var encryptedA1 = (byte[])reqBodyType.GetProperty("A1")!.GetValue(reqBody)!;
        VerifyIpadA1Layout(core, encryptedA1, appId: 16, uin: 123456789, password, keystore.WLoginSigs.TgtgtKey, keystore.Guid);

        // 2. Verify Parse captures cookie + captcha verifyUrl fallback on 140022008.
        var headType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginHead")!;
        var errInfoType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginErrorInfo")!;
        var cookieType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginCookie")!;

        var challengeCommon = Activator.CreateInstance(commonType)!;
        var challengeHead = Activator.CreateInstance(headType)!;
        var challengeErr = Activator.CreateInstance(errInfoType)!;
        errInfoType.GetProperty("ErrCode")!.SetValue(challengeErr, 140022008UL);
        errInfoType.GetProperty("StrJumpUrl")!.SetValue(challengeErr, "https://ti.qq.com/safe/tools/captcha/index.html?sid=test-sid-42");
        var challengeCookie = Activator.CreateInstance(cookieType)!;
        cookieType.GetProperty("CookieContent")!.SetValue(challengeCookie, "nt-cookie-123");
        headType.GetProperty("ErrorInfo")!.SetValue(challengeHead, challengeErr);
        headType.GetProperty("Cookie")!.SetValue(challengeHead, challengeCookie);
        commonType.GetProperty("Head")!.SetValue(challengeCommon, challengeHead);
        commonType.GetProperty("Body")!.SetValue(challengeCommon, ReadOnlyMemory<byte>.Empty);

        var challengeFwd = Activator.CreateInstance(forwardType)!;
        forwardType.GetProperty("SessionTicket")!.SetValue(challengeFwd, sessionTicket);
        forwardType.GetProperty("Buffer")!.SetValue(challengeFwd,
            encryptGcm(PbSerialize(commonType, challengeCommon).Span, sessionKey));
        forwardType.GetProperty("Type")!.SetValue(challengeFwd, 1u);

        var challengeResp = await InvokeValueTaskAsync(parseMethod, pwdService, [PbSerialize(forwardType, challengeFwd), bot]);
        var challengeState = Convert.ToInt32(challengeResp.GetType().GetProperty("State")!.GetValue(challengeResp)!);
        var challengeUrl = (string?)challengeResp.GetType().GetProperty("JumpingUrl")!.GetValue(challengeResp);
        var savedCookie = (string?)stateObj.GetType().GetProperty("Cookie")!.GetValue(stateObj);
        if (challengeState != 140022008 || challengeUrl != "https://ti.qq.com/safe/tools/captcha/index.html?sid=test-sid-42" ||
            savedCookie != "nt-cookie-123")
            throw new Exception("iPad NTLogin captcha challenge or cookie preservation mismatch.");

        // 3. Verify Parse stores Uid + NickName + A1/A2/D2/D2Key on success.
        var rspBodyType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginPasswordLoginRspBody")!;
        var ticketsType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginTickets")!;
        var accountType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginAccoutInfo")!;
        var profileType = core.GetType("Lagrange.Core.Internal.Packets.Login.NTLoginUserProfile")!;

        var tickets = Activator.CreateInstance(ticketsType)!;
        ticketsType.GetProperty("A1")!.SetValue(tickets, new byte[] { 1, 2, 3 });
        ticketsType.GetProperty("A2")!.SetValue(tickets, new byte[] { 4, 5, 6 });
        ticketsType.GetProperty("D2")!.SetValue(tickets, new byte[] { 7, 8, 9 });
        ticketsType.GetProperty("D2Key")!.SetValue(tickets, new byte[16]);

        var userProfile = Activator.CreateInstance(profileType)!;
        profileType.GetProperty("NickName")!.SetValue(userProfile, Encoding.UTF8.GetBytes("iPadBot"));

        var account = Activator.CreateInstance(accountType)!;
        accountType.GetProperty("Uin")!.SetValue(account, 123456789UL);
        accountType.GetProperty("Uid")!.SetValue(account, "u_ipad_verified_uid");
        accountType.GetProperty("UserProfile")!.SetValue(account, userProfile);

        var okBody = Activator.CreateInstance(rspBodyType)!;
        rspBodyType.GetProperty("Tickets")!.SetValue(okBody, tickets);
        rspBodyType.GetProperty("Account")!.SetValue(okBody, account);

        var okCommon = Activator.CreateInstance(commonType)!;
        var okHead = Activator.CreateInstance(headType)!;
        var okErr = Activator.CreateInstance(errInfoType)!;
        errInfoType.GetProperty("ErrCode")!.SetValue(okErr, 0UL);
        headType.GetProperty("ErrorInfo")!.SetValue(okHead, okErr);
        commonType.GetProperty("Head")!.SetValue(okCommon, okHead);
        commonType.GetProperty("Body")!.SetValue(okCommon, PbSerialize(rspBodyType, okBody));

        var okFwd = Activator.CreateInstance(forwardType)!;
        forwardType.GetProperty("SessionTicket")!.SetValue(okFwd, sessionTicket);
        forwardType.GetProperty("Buffer")!.SetValue(okFwd,
            encryptGcm(PbSerialize(commonType, okCommon).Span, sessionKey));
        forwardType.GetProperty("Type")!.SetValue(okFwd, 1u);

        var okResp = await InvokeValueTaskAsync(parseMethod, pwdService, [PbSerialize(forwardType, okFwd), bot]);
        if (Convert.ToInt32(okResp.GetType().GetProperty("State")!.GetValue(okResp)!) != 0 ||
            keystore.Uid != "u_ipad_verified_uid" ||
            keystore.BotInfo?.Name != "iPadBot" ||
            !keystore.WLoginSigs.A2.SequenceEqual(new byte[] { 4, 5, 6 }))
            throw new Exception("iPad NTLogin success did not persist Uid, nickname, and tickets.");

        // 3b. Verify FetchStrangerService UID mode (Reserved=0), blank UID guard, minimal response parsing,
        // CacheContext empty-UID guard, and NTV2RichMedia fallback UID.
        var fetchServiceType = core.GetType("Lagrange.Core.Internal.Services.System.FetchStrangerService")!;
        var fetchService = Activator.CreateInstance(fetchServiceType)!;
        var fetchBuild = fetchServiceType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var fetchParse = fetchServiceType.GetMethod("Parse", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var byUidEventType = core.GetType("Lagrange.Core.Internal.Events.System.FetchStrangerByUidEventReq")!;
        var oidbType = core.GetType("Lagrange.Core.Internal.Packets.Service.Oidb")!;

        var uidReqBytes = await (ValueTask<ReadOnlyMemory<byte>>)fetchBuild.Invoke(
            fetchService, [Activator.CreateInstance(byUidEventType, ["u_ipad_verified_uid"])!, bot])!;
        var uidOidb = PbDeserialize(oidbType, uidReqBytes.ToArray());
        if ((uint)oidbType.GetProperty("Command")!.GetValue(uidOidb)! != 0xfe1u ||
            (uint)oidbType.GetProperty("Service")!.GetValue(uidOidb)! != 2u ||
            (uint)oidbType.GetProperty("Reserved")!.GetValue(uidOidb)! != 0u)
            throw new Exception("FetchStrangerByUid OIDB envelope mismatch.");

        try
        {
            await (ValueTask<ReadOnlyMemory<byte>>)fetchBuild.Invoke(
                fetchService, [Activator.CreateInstance(byUidEventType, [""])!, bot])!;
            throw new Exception("FetchStrangerByUid accepted an empty UID.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is ArgumentException) { }
        catch (ArgumentException) { }

        // Parse a minimal 0xfe1_2 response carrying only nickname (20002) and school (20021).
        var minimalBody = new ProtoWire().Message(1, new ProtoWire()
            .Message(2, new ProtoWire()
                .Message(2, new ProtoWire().UInt(1, 20002).Text(2, "MinimalNick"))
                .Message(2, new ProtoWire().UInt(1, 20021).Text(2, "TestSchool")))
            .UInt(3, 2387356381UL));
        var minimalOidb = new ProtoWire().UInt(1, 0xfe1).UInt(2, 2).UInt(3, 0).Bytes(4, minimalBody.ToArray()).ToArray();
        var parsedStrangerResp = await InvokeValueTaskAsync(fetchParse, fetchService, [(ReadOnlyMemory<byte>)minimalOidb, bot]);
        var parsedStranger = parsedStrangerResp.GetType().GetProperty("Stranger")!.GetValue(parsedStrangerResp)!;
        if ((string)parsedStranger.GetType().GetProperty("Nickname")!.GetValue(parsedStranger)! != "MinimalNick" ||
            (string?)parsedStranger.GetType().GetProperty("School")!.GetValue(parsedStranger) != "TestSchool")
            throw new Exception("FetchStrangerService failed to parse minimal profile response.");

        var cacheContext = typeof(BotContext).GetProperty("CacheContext", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bot)!;
        var resolveUin = cacheContext.GetType().GetMethod("ResolveUin", BindingFlags.Instance | BindingFlags.Public)!;
        if ((long)resolveUin.Invoke(cacheContext, [""])! != 0L)
            throw new Exception("CacheContext.ResolveUin did not short-circuit empty UID.");

        var richMediaType = core.GetType("Lagrange.Core.Internal.Packets.Service.NTV2RichMedia")!;
        var buildDownloadReq = richMediaType.GetMethod("BuildDownloadReq", BindingFlags.Static | BindingFlags.Public)!;
        var downloadExtType = core.GetType("Lagrange.Core.Internal.Packets.Service.DownloadExt")!;
        var msgInfoType = core.GetType("Lagrange.Core.Internal.Packets.Service.MsgInfo")!;
        var msgInfoBodyType = core.GetType("Lagrange.Core.Internal.Packets.Service.MsgInfoBody")!;
        var indexNodeType = core.GetType("Lagrange.Core.Internal.Packets.Service.IndexNode")!;
        var fileInfoType = core.GetType("Lagrange.Core.Internal.Packets.Service.FileInfo")!;
        var fakeMessage = Lagrange.Core.Message.BotMessage.CreateCustomFriend(123456789L, "", 123456789L, "", 0, []);
        var imgEntity = new Lagrange.Core.Message.Entities.ImageEntity();
        var indexNode = Activator.CreateInstance(indexNodeType)!;
        indexNodeType.GetProperty("Info")!.SetValue(indexNode, Activator.CreateInstance(fileInfoType)!);
        var bodyEntry = Activator.CreateInstance(msgInfoBodyType)!;
        msgInfoBodyType.GetProperty("Index")!.SetValue(bodyEntry, indexNode);
        var bodyList = Activator.CreateInstance(typeof(List<>).MakeGenericType(msgInfoBodyType))!;
        bodyList.GetType().GetMethod("Add")!.Invoke(bodyList, [bodyEntry]);
        var msgInfo = Activator.CreateInstance(msgInfoType)!;
        msgInfoType.GetProperty("MsgInfoBody")!.SetValue(msgInfo, bodyList);
        typeof(Lagrange.Core.Message.Entities.RichMediaEntityBase)
            .GetProperty("MsgInfo", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(imgEntity, msgInfo);
        var dlReq = buildDownloadReq.Invoke(null, [fakeMessage, imgEntity, Activator.CreateInstance(downloadExtType)!, keystore.Uid])!;
        var reqHead = dlReq.GetType().GetProperty("ReqHead")!.GetValue(dlReq)!;
        var scene = reqHead.GetType().GetProperty("Scene")!.GetValue(reqHead)!;
        var c2c = scene.GetType().GetProperty("C2C")!.GetValue(scene)!;
        if ((string)c2c.GetType().GetProperty("TargetUid")!.GetValue(c2c)! != "u_ipad_verified_uid")
            throw new Exception("NTV2RichMedia.BuildDownloadReq did not use fallback UID when contact UID is empty.");

        // 4. Verify InfoSyncServiceAndroid builds iPad Apple/iPadOS register metadata with RegisterVendorType=0.
        var infoSyncType = core.GetType("Lagrange.Core.Internal.Services.System.InfoSyncServiceAndroid")!;
        var infoSync = Activator.CreateInstance(infoSyncType)!;
        var syncBuild = infoSyncType.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var syncReqEventType = core.GetType("Lagrange.Core.Internal.Events.System.InfoSyncEventReq")!;
        var syncReqEvent = Activator.CreateInstance(syncReqEventType, [false])!;
        var syncBytes = await (ValueTask<ReadOnlyMemory<byte>>)syncBuild.Invoke(infoSync, [syncReqEvent, bot])!;

        var syncProtoType = core.GetType("Lagrange.Core.Internal.Packets.System.SsoInfoSyncRequest")!;
        var syncProto = PbDeserialize(syncProtoType, syncBytes.ToArray());
        var regInfo = syncProtoType.GetProperty("RegisterInfo")!.GetValue(syncProto)!;
        var devInfo = regInfo.GetType().GetProperty("DeviceInfo")!.GetValue(regInfo)!;
        if ((string)devInfo.GetType().GetProperty("DevName")!.GetValue(devInfo)! != "iPad 13,16" ||
            (string)devInfo.GetType().GetProperty("DevType")!.GetValue(devInfo)! != "iPad13,16" ||
            (string)devInfo.GetType().GetProperty("OsVer")!.GetValue(devInfo)! != "17.7" ||
            (string)devInfo.GetType().GetProperty("Brand")!.GetValue(devInfo)! != "Apple" ||
            (string)devInfo.GetType().GetProperty("VendorOsName")!.GetValue(devInfo)! != "iPadOS" ||
            (uint)regInfo.GetType().GetProperty("RegisterVendorType")!.GetValue(regInfo)! != 0u ||
            (uint)regInfo.GetType().GetProperty("RegType")!.GetValue(regInfo)! != 1u)
            throw new Exception("iPad InfoSync device metadata mismatch.");
    }

    private delegate byte[] TwoSpanBytesDelegate(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key);
    private delegate T SpanDeserializeDelegate<out T>(ReadOnlySpan<byte> data);

    private static object InvokePbDeserialize<T>(MethodInfo openDeserialize, byte[] bytes) =>
        openDeserialize.MakeGenericMethod(typeof(T)).CreateDelegate<SpanDeserializeDelegate<T>>()(bytes)!;

    private static async Task<object> InvokeValueTaskAsync(MethodInfo method, object target, object[] args)
    {
        var valueTask = method.Invoke(target, args)!;
        var task = (Task)valueTask.GetType().GetMethod("AsTask")!.Invoke(valueTask, null)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static void VerifyIpadA1Layout(Assembly core, byte[] encryptedA1, int appId, long uin, string password, byte[] s2Key, byte[] guid)
    {
        var pwdMd5 = MD5.HashData(Encoding.UTF8.GetBytes(password));
        Span<byte> keyInput = stackalloc byte[24];
        pwdMd5.CopyTo(keyInput);
        BinaryPrimitives.WriteInt64BigEndian(keyInput[16..], uin);
        var key = MD5.HashData(keyInput);

        var teaType = core.GetType("Lagrange.Core.Utility.Cryptography.TeaProvider")!;
        var decrypt = teaType.GetMethods(BindingFlags.Static | BindingFlags.Public)
            .Single(m => m.Name == "Decrypt" && m.GetParameters().Length == 2 && m.ReturnType == typeof(byte[]))
            .CreateDelegate<TwoSpanBytesDelegate>();
        var plain = decrypt(encryptedA1, key).AsSpan();

        var offset = 0;
        if (BinaryPrimitives.ReadInt16BigEndian(plain[offset..]) != 4) throw new Exception("iPad A1 version mismatch.");
        offset += 2;
        offset += 4; // random
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 0) throw new Exception("iPad A1 sso_version mismatch.");
        offset += 4;
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != appId) throw new Exception("iPad A1 appId mismatch.");
        offset += 4;
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 8001) throw new Exception("iPad A1 client version mismatch.");
        offset += 4;
        if (BinaryPrimitives.ReadInt64BigEndian(plain[offset..]) != uin) throw new Exception("iPad A1 salt/uin mismatch.");
        offset += 8;
        offset += 4; // timestamp
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 0) throw new Exception("iPad A1 dummy IP mismatch.");
        offset += 4;
        if (plain[offset++] != 1) throw new Exception("iPad A1 marker mismatch.");
        if (!plain.Slice(offset, 16).SequenceEqual(pwdMd5)) throw new Exception("iPad A1 password MD5 mismatch.");
        offset += 16;
        if (!plain.Slice(offset, 16).SequenceEqual(s2Key)) throw new Exception("iPad A1 s2Key/tgtgtKey mismatch.");
        offset += 16;
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 0) throw new Exception("iPad A1 unknown0 mismatch.");
        offset += 4;
        if (plain[offset++] != 1) throw new Exception("iPad A1 guidAvailable mismatch.");
        if (!plain.Slice(offset, 16).SequenceEqual(guid)) throw new Exception("iPad A1 guid mismatch.");
        offset += 16;
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 1) throw new Exception("iPad A1 subAppId mismatch.");
        offset += 4;
        if (BinaryPrimitives.ReadInt32BigEndian(plain[offset..]) != 1) throw new Exception("iPad A1 flag mismatch.");
        offset += 4;
        var accLen = BinaryPrimitives.ReadUInt16BigEndian(plain[offset..]);
        offset += 2;
        var account = Encoding.UTF8.GetString(plain.Slice(offset, accLen));
        if (account != uin.ToString()) throw new Exception("iPad A1 account string mismatch.");
    }

    private static async Task CheckIpadTokenRelay()
    {
        var handler = new IpadRelayHandler();
        await using var relay = new LagrangeTokenRelay(
            new LagrangeAdapterConfig { Protocol = "IPad", SignServer = "http://127.0.0.1:13123" },
            SyntheticQua,
            () => new LagrangeTokenRelay.Identity(true, 123456L, SyntheticGuid),
            (_, _, _) => Task.FromResult((0, new byte[] { 0xde, 0xad })),
            CancellationToken.None,
            handler,
            isIpad: true);

        await handler.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!handler.RegisterOmittedFeatures || !handler.EventsHadUinQuery)
            throw new Exception("iPad token relay register/events contract mismatch.");
    }

    private static async Task CheckIpadDashboardContract(Assembly assembly)
    {
        var appInfo = ResolveAppInfo(assembly, Protocols.IPad, GetPreset(assembly, "iPad 9.3.86"));
        using var bot = BotFactory.Create(new BotConfig { Protocol = Protocols.IPad }, appInfo);
        var adapter = new LagrangeAdapter();
        var adapterType = typeof(LagrangeAdapter);
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        adapterType.GetProperty("CurrentConfigValue")!.SetValue(adapter, new LagrangeAdapterConfig
        {
            Protocol = "IPad",
            SignServer = "https://sign.example.test/"
        });
        var session = adapterType.GetField("_services", flags)!.GetValue(adapter)!;
        session.GetType().GetProperty("ActiveContext")!.SetValue(session, bot);
        adapterType.GetField("_started", flags)!.SetValue(adapter, true);

        var set = adapterType.GetMethod("SetVerification", flags)!;
        var handle = adapterType.GetMethod("HandleLoginPageAsync", flags)!;
        async Task<JsonObject> Call(string action, JsonObject? input = null) =>
            (JsonObject)(await (Task<JsonNode?>)handle.Invoke(adapter, [action, input, CancellationToken.None])!)!;

        var state = await Call("status");
        if (state["protocol"]!.GetValue<string>() != "IPad" ||
            state["qrSupported"]!.GetValue<bool>() ||
            state["passwordlessSmsSupported"]!.GetValue<bool>())
            throw new Exception("iPad dashboard capability flags mismatch.");

        set.Invoke(adapter, [bot, "captcha", "https://ti.qq.com/safe/tools/captcha/index.html?sid=ipad-sid&uin=0", null]);
        var captchaState = await Call("status");
        var id = captchaState["verificationId"]!.GetValue<string>();
        var url = new Uri(captchaState["verificationUrl"]!.GetValue<string>());
        if (url.Host != "ticket-helper.shiroka.org" || !url.Query.Contains("sid=ipad-sid", StringComparison.Ordinal))
            throw new Exception("iPad captcha did not route through external helper URL.");

        // iPad NTLogin captcha requires both ticket and randstr.
        try
        {
            await Call("captcha", new JsonObject { ["ticket"] = "valid-ticket", ["randstr"] = "", ["verificationId"] = id });
            throw new Exception("iPad captcha accepted empty randstr.");
        }
        catch (ArgumentException) { }
        finally
        {
            adapterType.GetMethod("ClearVerification", flags)!.Invoke(adapter, null);
        }
    }

    private static JsonObject CreateRemoteAppInfoJson() => new()
    {
        ["Os"] = "iPadOS",
        ["Kernel"] = "iPadOS",
        ["VendorOs"] = "iPadOS",
        ["Qua"] = SyntheticQua,
        ["CurrentVersion"] = "9.3.86",
        ["PtVersion"] = "9.3.86",
        ["SsoVersion"] = 22,
        ["PackageName"] = "com.tencent.mqq",
        ["ApkSignatureMd5"] = new JsonArray(),
        ["SdkInfo"] = new JsonObject
        {
            ["SdkBuildTime"] = 0,
            ["SdkVersion"] = "6.2.2.0803",
            ["MiscBitMap"] = 217579516,
            ["SubSigMap"] = 0,
            ["MainSigMap"] = 16252734
        },
        ["AppId"] = 16,
        ["SubAppId"] = 537401682,
        ["AppClientVersion"] = 0,
        ["DeviceBrand"] = "Apple",
        ["DeviceModel"] = "iPad14,5",
        ["OsVersion"] = "18.3.1",
        ["Guid"] = SyntheticGuid
    };

    private sealed class IpadSignHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/sign" => VerifySign(body),
                "/energy" => VerifyTwoField(body, "ee"),
                "/attach" => VerifyTwoField(body, "aa"),
                _ => throw new Exception($"Unexpected iPad sign endpoint: {path}")
            };
        }

        private static HttpResponseMessage VerifySign(JsonObject body)
        {
            if (body.Count != 4 || body["uin"]!.GetValue<long>() != 123456 ||
                body["cmd"]!.GetValue<string>() != "trpc.login.ecdh.EcdhService.SsoNTLoginPasswordLogin" ||
                body["buffer"]!.GetValue<string>() != "cafe" || body["seq"]!.GetValue<int>() != 1001)
                throw new Exception("iPad /sign 4-field contract mismatch.");
            return JsonResponse("{\"code\":0,\"data\":{\"sign\":\"0a0b\",\"token\":\"0c\",\"extra\":\"0d\"}}");
        }

        private static HttpResponseMessage VerifyTwoField(JsonObject body, string hex)
        {
            if (body.Count != 2 || body["uin"]!.GetValue<long>() != 123456 || body["cmd"]!.GetValue<string>() != "810_9")
                throw new Exception("iPad /energy or /attach 2-field contract mismatch.");
            return JsonResponse($"{{\"code\":0,\"data\":\"{hex}\"}}");
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class IpadRelayHandler : HttpMessageHandler
    {
        private int _gets;
        public List<string> Trace { get; } = [];
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RegisterOmittedFeatures { get; private set; }
        public bool EventsHadUinQuery { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            lock (Trace) Trace.Add(request.Method + " " + request.RequestUri.PathAndQuery);
            if (path == "/relay/register")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                RegisterOmittedFeatures = !body.ContainsKey("features") && body["uin"]!.GetValue<string>() == "123456" &&
                                          body["guid"]!.GetValue<string>() == SyntheticGuid &&
                                          body["qua"]!.GetValue<string>() == SyntheticQua;
                var lease = new string('a', 64);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"protocol\":\"sse-http-v1\",\"client\":\"{lease}\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (path == "/relay/events")
            {
                EventsHadUinQuery = request.RequestUri.Query.Contains("uin=123456", StringComparison.Ordinal);
                if (Interlocked.Increment(ref _gets) > 1)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                var taskId = new string('b', 32);
                var sse = $"event: task\ndata: {{\"id\":\"{taskId}\",\"command\":\"trpc.o3.ecdh_access.EcdhAccess.SsoEstablishShareKey\",\"body\":\"0102\",\"uin\":\"123456\",\"guid\":\"{SyntheticGuid}\"}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }
            if (path == "/relay/result")
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                if (body["retcode"]!.GetValue<int>() != 0 || body["body"]!.GetValue<string>() != "dead")
                    throw new Exception("iPad relay result payload mismatch.");
                Done.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"code\":0}", Encoding.UTF8, "application/json")
                };
            }
            throw new Exception($"Unexpected iPad relay endpoint: {path}");
        }
    }
}
