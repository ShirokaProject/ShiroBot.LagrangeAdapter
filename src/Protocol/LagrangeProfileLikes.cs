using System.Buffers.Binary;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeProfileLikes
{
    private static int _requestId;

    // Mobile QQ exposes QQService.ReqFavorite/RespFavorite through VisitorSvc.
    // The desktop OidbSvcTrpcTcp.0x7e5_104 route rejects mobile appids with 319.
    internal static byte[] Build(long self, long target, int count, bool isFriend = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(self);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target);
        if (count is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(count));
        int requestId = Interlocked.Increment(ref _requestId) & int.MaxValue;
        // 与 icqq 一致：好友 source=1（mac 末尾 0x31），陌生人 source=5（mac 末尾 0x35）。
        int source = isFriend ? 1 : 5;
        byte sourceAscii = isFriend ? (byte)0x31 : (byte)0x35;
        var head = new JceWire().Int(0, self).Int(1, 1).Int(2, requestId).Int(3, 1).Int(4, 0)
            .Bytes(5, [0x0c, 0x18, 0x00, 0x01, 0x06, 0x01, 0x31, 0x16, 0x01, sourceAscii]);
        var request = new JceWire().Struct(0, head).Int(1, target).Int(2, 0).Int(3, source).Int(4, count);
        var buffer = new JceWire().Map(0, "ReqFavorite", new JceWire().Struct(0, request).ToArray());
        return new JceWire().Int(1, 3).Int(2, 0).Int(3, 0).Int(4, requestId)
            .Text(5, "VisitorSvc").Text(6, "ReqFavorite").Bytes(7, buffer.ToArray())
            .Int(8, 0).EmptyMap(9).EmptyMap(10).ToArray();
    }

    internal static void RequireSuccess(ReadOnlySpan<byte> data)
    {
        // SSO normally strips framing; some WUP responses retain their length prefix.
        if (data.Length >= 4 && BinaryPrimitives.ReadInt32BigEndian(data) == data.Length)
            data = data[4..];
        var packet = JceWire.Parse(data);
        if (packet.GetValueOrDefault(1) is not long version || version is not (2 or 3) ||
            packet.GetValueOrDefault(7) is not byte[] buffer ||
            JceWire.Parse(buffer).GetValueOrDefault(0) is not Dictionary<object, object> entries ||
            !entries.TryGetValue("RespFavorite", out var response))
            throw new InvalidDataException("VisitorSvc response has no RespFavorite payload.");

        // WUP v2 includes a type-name map; v3 stores the bytes directly.
        if (response is Dictionary<object, object> types)
            response = types.GetValueOrDefault("QQService.RespFavorite");
        if (response is not byte[] body ||
            JceWire.Parse(body).GetValueOrDefault(0) is not Dictionary<int, object> favorite ||
            favorite.GetValueOrDefault(0) is not Dictionary<int, object> head ||
            head.GetValueOrDefault(3) is not long code)
            throw new InvalidDataException("VisitorSvc response has no result code.");
        if (code != 0)
            throw new InvalidOperationException($"VisitorSvc.ReqFavorite: {code} {head.GetValueOrDefault(4) as string}");
    }
}
