using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lagrange.Core.Common;

namespace ShiroBot.LagrangeAdapter;

internal static class IpadDeviceCatalog
{
    internal static string DeriveDeviceName(string? model) =>
        model is not null && Regex.IsMatch(model, "^iPad[0-9]+,[0-9]+$", RegexOptions.NonBacktracking)
            ? "iPad " + model["iPad".Length..]
            : "iPad";
}

/// <summary>iPad /sign (4-field), /energy (2-field) and /attach (2-field) signing provider.</summary>
internal sealed class LagrangeIpadSignProvider : AndroidBotSignProvider, IDisposable
{
    private readonly LagrangeSignClient _client;
    private readonly LagrangeAdapterConfig _options;
    private readonly string? _expectedGuid;

    public LagrangeIpadSignProvider(
        LagrangeAdapterConfig options,
        CancellationToken stopping,
        string? expectedGuid = null,
        HttpMessageHandler? handler = null)
    {
        _options = options;
        _expectedGuid = expectedGuid;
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
        if (_expectedGuid is not null && !guid.Equals(_expectedGuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("iPad 会话身份与签名设备不一致。");
        return uin > 0 ? uin : Context.BotUin > 0 ? Context.BotUin : _options.AccountUin;
    }

    public override async Task<SsoSecureInfo?> GetSecSign(long uin, string cmd, int seq, ReadOnlyMemory<byte> body)
    {
        var effectiveUin = ResolveAndVerifyIdentity(uin);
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
