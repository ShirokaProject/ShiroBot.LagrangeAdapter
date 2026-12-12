using System.Text.Json.Nodes;
using Lagrange.Core.Common;

namespace ShiroBot.LagrangeAdapter;

internal static class HarmonyDeviceCatalog
{
    private static readonly Dictionary<string, string> ModelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BRA-AL00"] = "HUAWEI Mate 60",
        ["ALN-AL00"] = "HUAWEI Mate 60 Pro",
        ["ALN-AL10"] = "HUAWEI Mate 60 Pro+",
        ["ADY-AL00"] = "HUAWEI Pura 70",
        ["HBN-AL00"] = "HUAWEI Pura 70 Pro",
        ["HBP-AL00"] = "HUAWEI Pura 70 Ultra",
        ["CFS-AL00"] = "HUAWEI Mate 70",
        ["PLR-AL00"] = "HUAWEI Mate 70 Pro",
        ["PLA-AL10"] = "HUAWEI Mate 70 Pro+",
        ["ALT-AL10"] = "HUAWEI Mate X5",
        ["ICL-AL10"] = "HUAWEI Mate X6",
        ["PCE-W29"] = "HUAWEI MatePad Pro 13.2"
    };

    internal static string DeriveDeviceName(string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) && ModelNames.TryGetValue(modelId.Trim(), out var name)
            ? name
            : !string.IsNullOrWhiteSpace(modelId)
                ? modelId.Trim()
                : "HUAWEI Mate 60 Pro";
}

/// <summary>
/// HarmonyOS 9.2.71 O3 signing provider matching Downloads/hm server.py + PatchHarmony.java.
/// In O3-only mode (default), energy and TLV553 return empty arrays so Lagrange.Core omits
/// TLV 0x544 and 0x553 instead of calling unsupported 501 endpoints or sending empty placeholders.
/// </summary>
internal sealed class LagrangeHarmonySignProvider : AndroidBotSignProvider, IDisposable
{
    private readonly LagrangeSignClient _client;
    private readonly LagrangeAdapterConfig _options;
    private readonly bool _o3Only;

    public LagrangeHarmonySignProvider(
        LagrangeAdapterConfig options,
        CancellationToken stopping,
        bool o3Only = true,
        HttpMessageHandler? handler = null)
    {
        _options = options;
        _o3Only = o3Only;
        _client = new LagrangeSignClient(options, stopping, handler);
    }

    public override bool IsWhiteListCommand(string cmd) => LagrangeSignProvider.IsSigningCommand(cmd) || cmd is
        "GDCTrpcProxy.down" or "GDCTrpcProxy.service" or "OidbSvcTrpcTcp.0x758_1" or
        "OidbSvcTrpcTcp.0x7c2_5" or "OidbSvcTrpcTcp.0x88d_0" or "OidbSvcTrpcTcp.0x8a1_7";

    private JsonObject Identity(long uin)
    {
        var info = Context.AppInfo;
        LagrangeConnectionOptions.ValidatePlatform(Context.Config.Protocol, info);
        if (string.IsNullOrWhiteSpace(info.PtVersion))
            throw new InvalidDataException("Harmony AppInfo 必须包含 PtVersion。");
        return new JsonObject
        {
            ["uin"] = uin > 0 ? uin : Context.BotUin > 0 ? Context.BotUin : _options.AccountUin,
            ["guid"] = Convert.ToHexString(Context.Keystore.Guid).ToLowerInvariant(),
            ["version"] = info.PtVersion,
            ["qua"] = info.Qua ?? ""
        };
    }

    public override async Task<SsoSecureInfo?> GetSecSign(long uin, string cmd, int seq, ReadOnlyMemory<byte> body)
    {
        var payload = Identity(uin);
        payload["cmd"] = cmd;
        payload["seq"] = seq;
        payload["buffer"] = Convert.ToHexString(body.Span).ToLowerInvariant();
        var root = await _client.RequestWithCancellationAsync("sign", payload, Context.MessageOperationCancellation);
        var value = root["data"] as JsonObject ?? root["value"] as JsonObject
                    ?? throw new InvalidDataException("Harmony 签名响应缺少 data 对象。");
        var sign = LagrangeSignClient.Hex(value["sign"], "sign", allowEmpty: true);
        if (sign.Length == 0) return null;
        return new SsoSecureInfo
        {
            SecSign = sign,
            SecToken = LagrangeSignClient.Hex(value["token"], "token"),
            SecExtra = LagrangeSignClient.Hex(value["extra"], "extra")
        };
    }

    public override async Task<byte[]> GetEnergy(long uin, string data)
    {
        if (_o3Only) return [];
        var payload = Identity(uin);
        var sdk = Context.AppInfo.SdkInfo?.SdkVersion;
        if (string.IsNullOrWhiteSpace(sdk))
            throw new InvalidDataException("Harmony AppInfo 缺少 SdkInfo.SdkVersion。");
        payload["data"] = data;
        payload["ver"] = sdk;
        var root = await _client.RequestAsync("energy", payload);
        return LagrangeSignClient.Hex(root["data"], "data", false);
    }

    public override async Task<byte[]> GetDebugXwid(long uin, string data)
    {
        if (_o3Only) return [];
        var payload = Identity(uin);
        payload["data"] = data;
        var root = await _client.RequestAsync("get_tlv553", payload);
        return LagrangeSignClient.Hex(root["data"], "data", false);
    }

    public void Dispose() => _client.Dispose();
}
