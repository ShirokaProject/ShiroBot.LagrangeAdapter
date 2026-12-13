using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lagrange.Core.Common;

namespace ShiroBot.LagrangeAdapter;

/// <summary>Device and SDK metadata parsed from an iPad signing server's native /appinfo snapshot.</summary>
internal sealed record IpadProfileSnapshot(
    string Version,
    int SubAppId,
    string Guid,
    string Qua,
    string OsVersion,
    string Model,
    string SdkVersion,
    int SsoVersion,
    int ClientVersion,
    int PublicNumber,
    int ClientType,
    Dictionary<string, string> ReportTlvs)
{
    internal string ModelDeviceName => DeriveDeviceName(Model);

    internal static string DeriveDeviceName(string? model) =>
        model is not null && Regex.IsMatch(model, "^iPad[0-9]+,[0-9]+$", RegexOptions.NonBacktracking)
            ? "iPad " + model["iPad".Length..]
            : "iPad";

    internal bool IsDeviceNameAllowed(string? name) =>
        name is not null && (name == "iPad" || name == ModelDeviceName);

    internal static bool IsNativeSnapshot(JsonObject? root) =>
        root is not null &&
        root["platform"] is JsonValue platform &&
        platform.TryGetValue<string>(out var value) &&
        value.Equals("iPad", StringComparison.OrdinalIgnoreCase) &&
        root["native"] is JsonObject &&
        root["sdk"] is JsonObject;

    internal static IpadProfileSnapshot ParseNativeSnapshot(JsonObject root, long uin = 0, string? expectedVersion = null)
    {
        static string RequiredString(JsonObject obj, string key) =>
            obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
                ? s
                : throw new InvalidDataException($"iPad AppInfo 缺少字段 {key}。");

        static int RequiredInt(JsonObject obj, string key)
        {
            if (obj[key] is not JsonValue v)
                throw new InvalidDataException($"iPad AppInfo 缺少整数字段 {key}。");
            if (v.TryGetValue<int>(out var n)) return n;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                return n;
            throw new InvalidDataException($"iPad AppInfo 字段 {key} 不是有效整数。");
        }

        var platform = RequiredString(root, "platform");
        if (!platform.Equals("iPad", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("签名设备不是 iPad。");

        var native = root["native"] as JsonObject ?? throw new InvalidDataException("iPad AppInfo 缺少 native 对象。");
        var sdk = root["sdk"] as JsonObject ?? throw new InvalidDataException("iPad AppInfo 缺少 sdk 对象。");
        var wt = sdk["wloginPlatform"] as JsonObject ?? throw new InvalidDataException("iPad AppInfo 缺少 sdk.wloginPlatform 对象。");

        var version = RequiredString(root, "version");
        if (!string.IsNullOrWhiteSpace(expectedVersion) && !string.Equals(version, expectedVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"签名设备 QQ 版本 ({version}) 与配置 ({expectedVersion}) 不一致。");

        if (uin > 0)
        {
            var accountMode = root["accountMode"] is JsonValue modeVal && modeVal.TryGetValue<string>(out var modeStr) ? modeStr : "";
            var rootUin = root["uin"] is JsonValue uinVal && uinVal.TryGetValue<string>(out var uinStr) ? uinStr : "";
            var allowed = sdk["allowedUins"] is JsonArray arr
                ? arr.Select(x => x is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal)
                : [];
            var uinText = uin.ToString(CultureInfo.InvariantCulture);
            var restrictedByFixed = accountMode.Equals("fixed", StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrEmpty(rootUin) && rootUin != "0" && rootUin != uinText;
            var restrictedByAllowlist = allowed.Count > 0 && !allowed.Contains(uinText);
            if (restrictedByFixed || restrictedByAllowlist)
                throw new InvalidDataException("测试账号未加入本地 iPad 签名允许列表。");
        }

        var guid = RequiredString(sdk, "guid").ToLowerInvariant();
        if (guid.Length != 32 || guid.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
            throw new InvalidDataException("iPad GUID 无效。");

        var encoded = sdk["wloginEncoded"] as JsonObject ?? throw new InvalidDataException("iPad AppInfo 缺少 sdk.wloginEncoded 对象。");
        var reports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, node) in encoded)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var hex))
                reports[key] = hex;
        }
        if (!reports.TryGetValue("124", out var tlv124) || tlv124.Length == 0 ||
            !reports.TryGetValue("128", out var tlv128) || tlv128.Length == 0)
            throw new InvalidDataException("缺少原生 iPad 设备 TLV (124/128)。");
        if (!tlv128.Contains(guid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("WTLogin TLV 128 与签名 SDK 的 GUID 不一致。");

        return new IpadProfileSnapshot(
            Version: version,
            SubAppId: RequiredInt(native, "appid"),
            Guid: guid,
            Qua: RequiredString(sdk, "qua"),
            OsVersion: RequiredString(native, "platVer"),
            Model: RequiredString(wt, "devType"),
            SdkVersion: RequiredString(wt, "wtloginIosSdkVer"),
            SsoVersion: RequiredInt(wt, "wtloginBigVer"),
            ClientVersion: RequiredInt(wt, "dwMyVer"),
            PublicNumber: RequiredInt(wt, "dwMyPubNo"),
            ClientType: RequiredInt(wt, "dwMyClientType"),
            ReportTlvs: reports);
    }

    internal BotAppInfo ToBotAppInfo() => new()
    {
        Os = "iPadOS",
        Kernel = "iPadOS",
        VendorOs = "iPadOS",
        Qua = Qua,
        CurrentVersion = Version,
        PtVersion = Version,
        SsoVersion = SsoVersion,
        PackageName = "com.tencent.mqq",
        ApkSignatureMd5 = [],
        SdkInfo = new WtLoginSdkInfo
        {
            SdkBuildTime = 0,
            SdkVersion = SdkVersion,
            MiscBitMap = 0x0cf7fffc,
            SubSigMap = 0,
            MainSigMap = (Sig)0x00f7ff3e
        },
        AppId = 16,
        SubAppId = SubAppId,
        AppClientVersion = unchecked((ushort)PublicNumber),
        DeviceModel = Model,
        OsVersion = OsVersion,
        WtLoginClientVersion = ClientVersion,
        WtLoginClientType = ClientType,
        ReportTlvs = new Dictionary<string, string>(ReportTlvs, StringComparer.OrdinalIgnoreCase)
    };
}

/// <summary>iPad /sign (4-field), /energy (2-field) and /attach (2-field) signing provider matching acidify-ipad.</summary>
internal sealed class LagrangeIpadSignProvider : AndroidBotSignProvider, IDisposable
{
    private readonly LagrangeSignClient _client;
    private readonly LagrangeAdapterConfig _options;
    private readonly IpadProfileSnapshot? _profile;

    public LagrangeIpadSignProvider(
        LagrangeAdapterConfig options,
        CancellationToken stopping,
        IpadProfileSnapshot? profile = null,
        HttpMessageHandler? handler = null)
    {
        _options = options;
        _profile = profile;
        _client = new LagrangeSignClient(options, stopping, handler);
    }

    public override bool IsWhiteListCommand(string cmd) => LagrangeSignProvider.IsSigningCommand(cmd) || cmd is
        "trpc.login.ecdh.EcdhService.SsoNTLoginPasswordLogin" or
        "GDCTrpcProxy.down" or "GDCTrpcProxy.service" or "OidbSvcTrpcTcp.0x758_1" or
        "OidbSvcTrpcTcp.0x7c2_5" or "OidbSvcTrpcTcp.0x88d_0" or "OidbSvcTrpcTcp.0x8a1_7";

    private long ResolveAndVerifyIdentity(long uin)
    {
        var info = Context.AppInfo;
        LagrangeConnectionOptions.ValidatePlatform(Context.Config.Protocol, info);
        if (string.IsNullOrWhiteSpace(info.Qua) || string.IsNullOrWhiteSpace(info.PtVersion))
            throw new InvalidDataException("iPad AppInfo 必须包含匹配版本的 Qua 和 PtVersion。");
        var guid = Convert.ToHexString(Context.Keystore.Guid).ToLowerInvariant();
        if (_profile is not null &&
            (!guid.Equals(_profile.Guid, StringComparison.OrdinalIgnoreCase) ||
             info.PtVersion != _profile.Version ||
             info.Qua != _profile.Qua))
            throw new InvalidDataException("iPad 会话身份与签名设备不一致。");
        return uin > 0 ? uin : Context.BotUin > 0 ? Context.BotUin : _options.AccountUin;
    }

    public override async Task<SsoSecureInfo?> GetSecSign(long uin, string cmd, int seq, ReadOnlyMemory<byte> body)
    {
        var effectiveUin = ResolveAndVerifyIdentity(uin);
        // Matches acidify-ipad IpadUrlSignProvider / zig-offline 4-field /sign contract.
        var payload = new JsonObject
        {
            ["uin"] = effectiveUin,
            ["cmd"] = cmd,
            ["buffer"] = Convert.ToHexString(body.Span).ToLowerInvariant(),
            ["seq"] = seq
        };
        var root = await _client.RequestWithCancellationAsync("sign", payload, Context.MessageOperationCancellation);
        var value = root["data"] as JsonObject ?? throw new InvalidDataException("iPad 签名响应缺少 data 对象。");
        return new SsoSecureInfo
        {
            SecSign = LagrangeSignClient.Hex(value["sign"], "sign", false),
            SecToken = LagrangeSignClient.Hex(value["token"], "token"),
            SecExtra = LagrangeSignClient.Hex(value["extra"], "extra")
        };
    }

    public override async Task<byte[]> GetEnergy(long uin, string data)
    {
        var effectiveUin = ResolveAndVerifyIdentity(uin);
        var sdk = Context.AppInfo.SdkInfo?.SdkVersion;
        if (string.IsNullOrWhiteSpace(sdk))
            throw new InvalidDataException("iPad AppInfo 缺少 SdkInfo.SdkVersion。");
        if (_profile is not null && sdk != _profile.SdkVersion)
            throw new InvalidDataException("iPad SDK 版本与签名设备不一致。");
        var payload = new JsonObject
        {
            ["uin"] = effectiveUin,
            ["cmd"] = data
        };
        var root = await _client.RequestAsync("energy", payload);
        return LagrangeSignClient.Hex(root["data"], "data", false);
    }

    public override async Task<byte[]> GetDebugXwid(long uin, string data)
    {
        var effectiveUin = ResolveAndVerifyIdentity(uin);
        var payload = new JsonObject
        {
            ["uin"] = effectiveUin,
            ["cmd"] = data
        };
        var root = await _client.RequestAsync("attach", payload);
        return LagrangeSignClient.Hex(root["data"], "data");
    }

    public void Dispose() => _client.Dispose();
}
