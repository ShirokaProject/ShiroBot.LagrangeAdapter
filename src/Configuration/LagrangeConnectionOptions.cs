using System.Text.Json;
using System.Text.Json.Nodes;
using Lagrange.Core.Common;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeConnectionOptions
{
    // Equivalent options otherwise share a framework metadata cache across collectible loads.
    // A resolver owned by this assembly keeps another running instance from pinning our types.
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new LagrangeJsonContext()
    };

    internal static readonly JsonSerializerOptions SessionJson = new()
    {
        TypeInfoResolver = new LagrangeJsonContext()
    };

    internal static string? ExtractRemoteGuid(JsonObject? overrides)
    {
        if (overrides is null) return null;
        var guidKey = overrides.Select(x => x.Key)
            .FirstOrDefault(x => x.Equals("Guid", StringComparison.OrdinalIgnoreCase));
        if (guidKey is null || overrides[guidKey] is null) return null;
        if (overrides[guidKey] is not JsonValue value || !value.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw))
            throw new InvalidDataException("AppInfo.Guid 无效。");
        var guid = raw.Trim().ToLowerInvariant();
        if (guid.Length != 32 || guid.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
            throw new InvalidDataException("AppInfo.Guid 必须是 32 位十六进制字符串。");
        return guid;
    }

    internal static BotAppInfo ResolveAppInfo(Protocols protocol, JsonObject? overrides)
    {
        if (!BotAppInfo.ProtocolToAppInfo.TryGetValue(protocol, out var defaults))
            throw new ArgumentException($"不支持的协议: {protocol}");
        var node = JsonSerializer.SerializeToNode(defaults, Json)!.AsObject();
        if (overrides is null)
            return node.Deserialize<BotAppInfo>(Json) ?? throw new InvalidDataException("AppInfo 不能为空。");
        {
            var modern = new JsonObject();
            foreach (var (key, value) in overrides)
            {
                var sdkKey = key.ToLowerInvariant() switch
                {
                    "miscbitmap" => "MiscBitMap", "mainsigmap" => "MainSigMap", "subsigmap" => "SubSigMap",
                    "wtloginsdk" or "sdkversion" => "SdkVersion", "sdkbuildtime" => "SdkBuildTime", _ => null
                };
                if (sdkKey is not null)
                    Merge(node["SdkInfo"]!.AsObject(), new JsonObject { [sdkKey] = value?.DeepClone() });
                else if (!key.Equals("NTLoginType", StringComparison.OrdinalIgnoreCase) &&
                         !key.Equals("Guid", StringComparison.OrdinalIgnoreCase) &&
                         !key.Equals("DeviceName", StringComparison.OrdinalIgnoreCase))
                    modern[key] = value?.DeepClone();
            }

            // Kotlin serializes ByteArray as signed JSON numbers; .NET expects base64.
            var signatureKey = modern.Select(x => x.Key).FirstOrDefault(x =>
                x.Equals("ApkSignatureMd5", StringComparison.OrdinalIgnoreCase));
            if (signatureKey is not null && modern[signatureKey] is JsonArray signature)
            {
                if (signature.Count != 16 && !(protocol is Protocols.IPad or Protocols.IPhone or Protocols.Harmony && signature.Count == 0))
                    throw new InvalidDataException("AppInfo.ApkSignatureMd5 必须为 16 字节。");
                var bytes = new byte[signature.Count];
                for (var i = 0; i < bytes.Length; i++)
                {
                    if (signature[i] is not JsonValue element || !element.TryGetValue<int>(out var number) ||
                        number is < -128 or > 255)
                        throw new InvalidDataException("AppInfo.ApkSignatureMd5 包含无效字节。");
                    bytes[i] = unchecked((byte)number);
                }
                modern[signatureKey] = Convert.ToBase64String(bytes);
            }
            Merge(node, modern);
        }
        var info = node.Deserialize<BotAppInfo>(Json) ?? throw new InvalidDataException("AppInfo 不能为空。");
        ValidateAndroidLogin(protocol, info);
        return info;
    }

    private static void ValidateAndroidLogin(Protocols protocol, BotAppInfo info)
    {
        if (protocol is not (Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.Harmony)) return;
        if (info.WtLoginSsoProtocol is not (10 or 12))
            throw new InvalidDataException("AppInfo.WtLoginSsoProtocol 仅支持 10 或 12。");
        if (info.WtLoginPublicKey is not { } key) return;
        try
        {
            var bytes = Convert.FromHexString(key);
            if (bytes.Length != 65 || bytes[0] != 4 || info.WtLoginKeyVersion == 0)
                throw new FormatException();
            using var ec = System.Security.Cryptography.ECDiffieHellman.Create();
            ec.ImportParameters(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint { X = bytes[1..33], Y = bytes[33..65] }
            });
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("AppInfo.WtLoginPublicKey 必须是有效的 P-256 公钥，且 KeyVersion 不能为 0。", ex);
        }
    }

    internal static Protocols? TryInferProtocolFromSignServer(string? signServer)
    {
        if (string.IsNullOrWhiteSpace(signServer) || !Uri.TryCreate(signServer, UriKind.Absolute, out var uri))
            return null;
        foreach (var rawSegment in uri.Segments)
        {
            var seg = Uri.UnescapeDataString(rawSegment).Trim('/').ToLowerInvariant();
            if (seg.Length == 0) continue;
            if (seg is "mac" or "macos") return Protocols.MacOs;
            if (seg is "linux") return Protocols.Linux;
            if (seg is "windows" or "win") return Protocols.Windows;
            if (seg is "ipad" or "ipados") return Protocols.IPad;
            if (seg is "iphone" or "ios") return Protocols.IPhone;
            if (seg is "harmony" or "harmonyos" or "ohos") return Protocols.Harmony;
            if (seg is "android-pad" or "androidpad" or "apad") return Protocols.AndroidPad;
            if (seg is "android-phone" or "androidphone") return Protocols.AndroidPhone;
        }
        return null;
    }

    internal static Protocols InferProtocol(JsonObject? appInfo, string? signServer, Protocols? fallback = null)
    {
        var os = ReadString(appInfo, "Os")?.Trim().ToLowerInvariant();
        var vendorOs = ReadString(appInfo, "VendorOs")?.Trim().ToLowerInvariant();
        var deviceModel = ReadString(appInfo, "DeviceModel")?.Trim();
        var qua = ReadString(appInfo, "Qua")?.Trim();
        var urlHint = TryInferProtocolFromSignServer(signServer);
        var effectiveOs = !string.IsNullOrEmpty(os) ? os : vendorOs;

        switch (effectiveOs)
        {
            case "mac" or "macos" or "osx":
                return Protocols.MacOs;
            case "linux":
                return Protocols.Linux;
            case "windows" or "win":
                return Protocols.Windows;
            case "ipad" or "ipados":
                return Protocols.IPad;
            case "ios" or "iphone":
                if (deviceModel?.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) == true || urlHint == Protocols.IPad)
                    return Protocols.IPad;
                return Protocols.IPhone;
            case "harmony" or "harmonyos" or "openharmony" or "ohos":
                return Protocols.Harmony;
            case "android":
                if (urlHint is Protocols.AndroidPad or Protocols.AndroidPhone)
                    return urlHint.Value;
                if (qua?.Contains("_HD_", StringComparison.OrdinalIgnoreCase) == true ||
                    deviceModel?.Contains("Pad", StringComparison.OrdinalIgnoreCase) == true ||
                    deviceModel?.Contains("Tab", StringComparison.OrdinalIgnoreCase) == true)
                    return Protocols.AndroidPad;
                if (fallback is Protocols.AndroidPhone or Protocols.AndroidPad)
                    return fallback.Value;
                return Protocols.AndroidPad;
        }

        if (urlHint is { } hinted) return hinted;
        if (fallback is { } fb && fb != Protocols.None && fb != Protocols.AndroidWatch) return fb;
        throw new InvalidDataException($"无法从远端 AppInfo 识别客户端平台（Os={ReadString(appInfo, "Os") ?? "空"}）。");

        static string? ReadString(JsonObject? obj, string name)
        {
            if (obj is null) return null;
            var key = obj.Select(x => x.Key).FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
            return key is not null && obj[key] is JsonValue val && val.TryGetValue<string>(out var s) ? s : null;
        }
    }

    internal static void ValidatePlatform(Protocols protocol, BotAppInfo info)
    {
        var os = (info.Os ?? "").ToLowerInvariant();
        var mismatch = protocol switch
        {
            Protocols.Linux => os != "linux",
            Protocols.MacOs => os is not ("mac" or "macos" or "osx"),
            Protocols.Windows => os is not ("windows" or "win"),
            Protocols.AndroidPhone or Protocols.AndroidPad => os != "android",
            Protocols.IPad => os is not ("ipados" or "ipad" or "ios"),
            Protocols.IPhone => os is not ("ios" or "iphone"),
            Protocols.Harmony => os is not ("harmony" or "harmonyos" or "ohos"),
            _ => false
        };
        if (mismatch)
            throw new ArgumentException($"客户端平台 {protocol} 与 AppInfo.Os={info.Os} 不一致，请使用同一平台的 AppInfo 和签名服务。");
    }

    internal static string ResolveDeviceName(string? previous)
    {
        if (previous is not null && System.Text.RegularExpressions.Regex.IsMatch(previous, "^Shiro-[0-9]{4,8}$",
                System.Text.RegularExpressions.RegexOptions.NonBacktracking))
            return previous;
        var digits = System.Security.Cryptography.RandomNumberGenerator.GetInt32(4, 9);
        var minimum = (int)Math.Pow(10, digits - 1);
        var number = System.Security.Cryptography.RandomNumberGenerator.GetInt32(minimum, minimum * 10);
        return "Shiro-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static bool HasSession(BotKeystore keystore) =>
        keystore is { Uin: > 0, WLoginSigs: { A2.Length: > 0, D2.Length: > 0 } };

    internal static void ApplyMacDevice(BotKeystore keystore, JsonObject? appInfo, string? configuredName)
    {
        var guid = ExtractRemoteGuid(appInfo);
        if (guid is null) return;
        var bytes = Convert.FromHexString(guid);
        if (HasSession(keystore) && !keystore.Guid.SequenceEqual(bytes))
            throw new InvalidDataException("Mac 旧会话 GUID 与签名设备不一致；请使用对应设备的会话，原会话保留。");
        keystore.Guid = bytes;
        var name = appInfo?.FirstOrDefault(x => x.Key.Equals("DeviceName", StringComparison.OrdinalIgnoreCase)).Value;
        var remoteName = name is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
        if (!string.IsNullOrWhiteSpace(configuredName)) keystore.DeviceName = configuredName.Trim();
        else if (!string.IsNullOrWhiteSpace(remoteName)) keystore.DeviceName = remoteName;
    }

    internal static BotKeystore CreateFreshKeystore(BotKeystore? previous)
    {
        var keystore = BotKeystore.CreateEmpty();
        // A full login uses a new device and handshake; no saved identity or tickets are copied.
        do { keystore.DeviceName = ResolveDeviceName(null); }
        while (keystore.DeviceName == previous?.DeviceName);
        keystore.WLoginSigs.Clear();
        return keystore;
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            var actual = target.Select(x => x.Key)
                             .FirstOrDefault(x => x.Equals(key, StringComparison.OrdinalIgnoreCase))
                         ?? throw new InvalidDataException($"未知 AppInfo 字段: {key}");
            if (value is null) throw new InvalidDataException($"AppInfo.{key} 不能为空。");
            if (target[actual] is JsonObject child && value is JsonObject patch) Merge(child, patch);
            else target[actual] = value.DeepClone();
        }
    }
}
