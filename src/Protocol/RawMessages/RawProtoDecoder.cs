using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ShiroBot.LagrangeAdapter;

internal static class RawProtoDecoder
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Lazy<Dictionary<string, Dictionary<int, string[]>>> Schema = new(LoadSchema);

    internal static RawProtoMessage Decode(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length > MaxBytes) throw new InvalidDataException("QQ Proto 消息超过 16 MiB。");
        var remaining = 100000;
        try { return ReadMessage(payload.ToArray(), "Msg", 0, ref remaining); }
        catch (DecodeLimitException ex) { throw new InvalidDataException(ex.Message, ex); }
    }

    private static RawProtoMessage ReadMessage(ReadOnlyMemory<byte> payload, string type, int depth, ref int remaining)
    {
        var offset = 0;
        return ReadFields(payload, type, depth, ref remaining, ref offset, null, out _);
    }

    private static RawProtoMessage ReadFields(ReadOnlyMemory<byte> payload, string? type, int depth, ref int remaining,
        ref int offset, int? groupNumber, out int end)
    {
        if (depth >= 64) throw new DecodeLimitException("QQ Proto 消息嵌套超过 64 层。");
        var schema = type is null ? null : Schema.Value.GetValueOrDefault(type);
        var fields = new List<RawProtoField>();
        while (offset < payload.Length)
        {
            if (--remaining < 0) throw new DecodeLimitException("QQ Proto 消息字段超过 100000 个。");
            var tagStart = offset;
            var tag = ReadVarint(payload.Span, ref offset);
            var number = tag >> 3;
            if (number is 0 or > 536870911) throw new InvalidDataException("无效的 Protobuf 字段号。");
            var wire = (RawProtoWireType)(tag & 7);
            if (wire == RawProtoWireType.EndGroup)
            {
                if (groupNumber != (int)number) throw new InvalidDataException("Protobuf group 结束字段不匹配。");
                end = tagStart;
                return new RawProtoMessage("protobuf.group", fields.AsReadOnly());
            }
            var definition = schema?.GetValueOrDefault((int)number);
            var fieldType = definition?[1];
            var start = offset;
            string? value = null;
            string? text = null;
            RawProtoMessage? child = null;
            ReadOnlyMemory<byte> data;
            switch (wire)
            {
                case RawProtoWireType.Varint:
                    var integer = ReadVarint(payload.Span, ref offset);
                    value = fieldType switch
                    {
                        "bool" => integer == 0 ? "false" : "true",
                        "int32" => unchecked((int)integer).ToString(CultureInfo.InvariantCulture),
                        "sint32" => unchecked((int)((integer >> 1) ^ (0UL - (integer & 1)))).ToString(CultureInfo.InvariantCulture),
                        _ => integer.ToString(CultureInfo.InvariantCulture)
                    };
                    data = payload[start..offset];
                    break;
                case RawProtoWireType.Fixed32:
                    Require(payload.Length, offset, 4);
                    data = payload.Slice(offset, 4);
                    offset += 4;
                    value = BinaryPrimitives.ReadUInt32LittleEndian(data.Span).ToString(CultureInfo.InvariantCulture);
                    break;
                case RawProtoWireType.Fixed64:
                    Require(payload.Length, offset, 8);
                    data = payload.Slice(offset, 8);
                    offset += 8;
                    value = fieldType == "double"
                        ? BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(data.Span)).ToString("R", CultureInfo.InvariantCulture)
                        : BinaryPrimitives.ReadUInt64LittleEndian(data.Span).ToString(CultureInfo.InvariantCulture);
                    break;
                case RawProtoWireType.LengthDelimited:
                    var length = ReadVarint(payload.Span, ref offset);
                    if (length > (ulong)(payload.Length - offset)) throw new InvalidDataException("Protobuf 长度超出消息边界。");
                    data = payload.Slice(offset, (int)length);
                    offset += (int)length;
                    if (fieldType is not null && Schema.Value.ContainsKey(fieldType))
                    {
                        // Schema revisions can change a nested message into opaque bytes.
                        try { child = ReadMessage(data, fieldType, depth + 1, ref remaining); }
                        catch (InvalidDataException) { text = TryText(data.Span); }
                    }
                    else
                        text = TryText(data.Span);
                    break;
                case RawProtoWireType.StartGroup:
                    child = ReadFields(payload, null, depth + 1, ref remaining, ref offset, (int)number, out var groupEnd);
                    data = payload[start..groupEnd];
                    break;
                default:
                    throw new InvalidDataException($"不支持的 Protobuf 线类型 {(int)wire}。");
            }

            fields.Add(new RawProtoField((int)number, definition?[0], fieldType, wire, value, text, data, child));
        }

        if (groupNumber is not null) throw new InvalidDataException("Protobuf group 未结束。");
        end = offset;

        // CommonElem.pb_elem is bytes on the wire, with a schema selected by service_type.
        if (type == "CommonElem")
        {
            var service = fields.LastOrDefault(f => f.Number == 1)?.Value;
            var embeddedType = service switch
            {
                "33" => "CommonElemSvc33", "37" => "CommonElemSvc37", "38" => "CommonElemSvc38",
                "45" => "CommonElemSvc45", "46" => "CommonElemSvc46", "48" => "MsgInfo",
                "500" => "CommonElemSvc500", _ => null
            };
            if (embeddedType is not null)
                for (var index = 0; index < fields.Count; index++)
                {
                    var field = fields[index];
                    if (field.Number != 2 || field.WireType != RawProtoWireType.LengthDelimited) continue;
                    // A schema revision must never prevent access to the original bytes.
                    try
                    {
                        var embedded = ReadMessage(field.Data, embeddedType, depth + 1, ref remaining);
                        fields[index] = new RawProtoField(field.Number, field.Name, field.TypeName, field.WireType,
                            field.Value, field.Text, field.Data, embedded);
                    }
                    catch (InvalidDataException) { }
                }
        }

        return new RawProtoMessage("trpc.msg.olpush." + type, fields.AsReadOnly());
    }

    private sealed class DecodeLimitException(string message) : Exception(message);

    private static string? TryText(ReadOnlySpan<byte> data)
    {
        try
        {
            var text = Utf8.GetString(data);
            return text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        for (var index = 0; index < 10; index++)
        {
            Require(data.Length, offset, 1);
            var next = data[offset++];
            if (index == 9 && next > 1) throw new InvalidDataException("Protobuf varint 溢出。");
            result |= (ulong)(next & 127) << (index * 7);
            if (next < 128) return result;
        }
        throw new InvalidDataException("Protobuf varint 溢出。");
    }

    private static void Require(int length, int offset, int count)
    {
        if (count > length - offset) throw new InvalidDataException("Protobuf 消息被截断。");
    }

    private static Dictionary<string, Dictionary<int, string[]>> LoadSchema()
    {
        using var stream = typeof(RawProtoDecoder).Assembly.GetManifestResourceStream("qq-nt-message-schema.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, string[]>>>(stream)!;
    }
}
