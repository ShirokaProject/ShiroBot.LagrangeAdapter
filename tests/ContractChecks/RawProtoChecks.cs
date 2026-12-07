using System.Text;
using ShiroBot.LagrangeAdapter;
using ShiroBot.Model.QQ;

namespace ContractChecks;

internal static class RawProtoChecks
{
    public static void Run()
    {
        NamedFieldsAndUnknownWireValuesRemainExact();
        CommonElemDecodesUsingServiceType();
        SchemaMismatchKeepsOriginalBytes();
        UnknownGroupsKeepFieldsAndBytes();
        RejectMalformedAndExcessiveInput();
        DebugTextKeepsOriginalBytesWhenDecodingFails();
        Console.WriteLine("QQ raw Proto named/repeated/unknown fields, 64-bit precision, binary, nested media and malformed-input checks passed.");
    }

    private static void NamedFieldsAndUnknownWireValuesRemainExact()
    {
        var text = Message(Field(1, Encoding.UTF8.GetBytes("你好🎵")), Field(11, new byte[] { 0xff, 0, 0x80 }));
        var elem = Field(1, text);
        var body = Field(1, Message(Field(1, VarintField(1, 1)), Field(2, elem), Field(2, elem)));
        var data = Message(Field(1, Message(VarintField(1, 123), Field(2, "uid"u8.ToArray()))),
            Field(2, Message(VarintField(1, 82), VarintField(5, ulong.MaxValue))), Field(3, body),
            VarintField(999, 7), VarintField(999, 8), Field(1000, new byte[] { 0xff, 0, 0x80 }),
            new byte[] { 0xcd, 0x3e, 0x78, 0x56, 0x34, 0x12 },
            new byte[] { 0xd1, 0x3e, 1, 2, 3, 4, 5, 6, 7, 8 });
        var root = RawProtoDecoder.Decode(data);
        data[2] = 0;
        var header = root.Fields.Single(f => f.Number == 2).Message!;
        var rich = root.Fields.Single(f => f.Number == 3).Message!.Fields.Single().Message!;
        var elements = rich.Fields.Where(f => f.Name == "elems").ToArray();
        var content = elements[0].Message!.Fields.Single().Message!;
        if (root.Fields.First().Data.Span[0] != 8 ||
            root.TypeName != "trpc.msg.olpush.Msg" || header.Fields.Single(f => f.Name == "seq").Value != "18446744073709551615" ||
            elements.Length != 2 || content.Fields.Single(f => f.Name == "str").Text != "你好🎵" ||
            content.Fields.Single(f => f.Name == "buf").Text is not null ||
            !content.Fields.Single(f => f.Name == "buf").Data.Span.SequenceEqual(new byte[] { 0xff, 0, 0x80 }) ||
            rich.Fields.Single(f => f.Name == "attr").Message!.Fields.Single().Value != "-1" ||
            !root.Fields.Where(f => f.Number == 999).Select(f => f.Value).SequenceEqual(["7", "8"]) ||
            root.Fields.Single(f => f.Number == 999 && f.Value == "7").Name is not null ||
            root.Fields.Single(f => f.Number == 1000).Message is not null ||
            root.Fields.Single(f => f.Number == 1001).Value != "305419896" ||
            root.Fields.Single(f => f.Number == 1002).Value != "578437695752307201")
            throw new Exception("Raw Proto field names, values, repeated order, unknown data or owned buffer changed.");
    }

    private static void CommonElemDecodesUsingServiceType()
    {
        var media = Field(1, Field(1, Field(2, "image-resource"u8.ToArray())));
        var common = Message(VarintField(1, 48), Field(2, media), VarintField(3, 20));
        var root = RawProtoDecoder.Decode(Field(3, Field(1, Field(2, Field(53, common)))));
        var decoded = root.Fields.Single().Message!.Fields.Single().Message!.Fields.Single().Message!
            .Fields.Single().Message!.Fields.Single(f => f.Number == 2);
        if (decoded.Message?.TypeName != "trpc.msg.olpush.MsgInfo" ||
            decoded.Message.Fields.Single().Message!.Fields.Single().Message!.Fields.Single().Text != "image-resource" ||
            !decoded.Data.Span.SequenceEqual(media))
            throw new Exception("CommonElem lost its media schema or original pb_elem bytes.");
    }

    private static void RejectMalformedAndExcessiveInput()
    {
        foreach (var invalid in new byte[][]
        {
            [0], [0x80], [0x0a, 0x7f, 1], [0x0d, 1], [0x09, 1],
            [0x08, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 2],
            [0xff, 0xff, 0xff, 0xff, 0xff, 1], [0x0b], [0x0c], [0x0b, 0x14],
            new byte[16 * 1024 * 1024 + 1]
        })
        {
            try { RawProtoDecoder.Decode(invalid); throw new Exception("Malformed raw Proto was accepted."); }
            catch (InvalidDataException) { }
        }

        var tooMany = Enumerable.Repeat(new byte[] { 0xf8, 0x07, 1 }, 100001).SelectMany(x => x).ToArray();
        try { RawProtoDecoder.Decode(tooMany); throw new Exception("Field budget was ignored."); }
        catch (InvalidDataException) { }
        var elem = Array.Empty<byte>();
        for (var i = 0; i < 40; i++) elem = Field(45, Field(5, elem));
        try { RawProtoDecoder.Decode(Field(3, Field(1, Field(2, elem)))); throw new Exception("Depth budget was ignored."); }
        catch (InvalidDataException) { }
        var common = Message(VarintField(1, 48), Field(2, tooMany));
        try { RawProtoDecoder.Decode(Field(3, Field(1, Field(2, Field(53, common))))); throw new Exception("Embedded field budget was ignored."); }
        catch (InvalidDataException) { }
    }

    private static void SchemaMismatchKeepsOriginalBytes()
    {
        var data = Message(Field(1, new byte[] { 0xff, 0x80 }), VarintField(999, 42));
        var root = RawProtoDecoder.Decode(data);
        var field = root.Fields.First();
        if (field.Name != "routing_head" || field.Message is not null ||
            !field.Data.Span.SequenceEqual(new byte[] { 0xff, 0x80 }) || root.Fields.Last().Value != "42")
            throw new Exception("Schema mismatch prevented raw access or discarded later fields.");

        var common = Message(VarintField(1, 48), Field(2, new byte[] { 0xff, 0x80 }));
        var mediaRoot = RawProtoDecoder.Decode(Field(3, Field(1, Field(2, Field(53, common)))));
        var embedded = mediaRoot.Fields.Single().Message!.Fields.Single().Message!.Fields.Single().Message!
            .Fields.Single().Message!.Fields.Single(f => f.Number == 2);
        if (embedded.Message is not null || !embedded.Data.Span.SequenceEqual(new byte[] { 0xff, 0x80 }))
            throw new Exception("Service-specific schema mismatch discarded original bytes.");
    }

    private static void UnknownGroupsKeepFieldsAndBytes()
    {
        var contents = Message(VarintField(1, 123), new byte[] { 0x13, 0x18, 7, 0x14 });
        var data = Message(Varint((999UL << 3) | 3), contents, Varint((999UL << 3) | 4), VarintField(1000, 9));
        var root = RawProtoDecoder.Decode(data);
        var group = root.Fields.First();
        if (group.Number != 999 || group.Name is not null ||
            group.WireType != RawProtoWireType.StartGroup || !group.Data.Span.SequenceEqual(contents) ||
            group.Message?.Fields.First().Value != "123" ||
            group.Message.Fields.Last().Message?.Fields.Single().Value != "7" || root.Fields.Last().Value != "9")
            throw new Exception("Unknown Protobuf group lost fields, bytes or following fields.");
    }

    private static void DebugTextKeepsOriginalBytesWhenDecodingFails()
    {
        foreach (var data in new byte[][] { [0xff, 0x80], Field(1, new byte[] { 0xff, 0x80 }) })
        {
            var text = RawMessageReport.Format(QMessageScene.Group, "100", "42", data);
            if (!text.Contains("消息 42", StringComparison.Ordinal) ||
                !text.Contains("Scene: Group; Peer: 100", StringComparison.Ordinal) ||
                !text.EndsWith(Convert.ToBase64String(data), StringComparison.Ordinal))
                throw new Exception("Protocol debug text lost identity or original bytes after decode failure.");
            if (data[0] == 0xff && !text.Contains("字段解码失败", StringComparison.Ordinal))
                throw new Exception("Malformed protocol data did not include a decode diagnostic.");
        }
    }

    internal static byte[] Message(params byte[][] fields) => fields.SelectMany(x => x).ToArray();
    internal static byte[] Field(int number, byte[] data) => Message(Varint((ulong)number << 3 | 2), Varint((ulong)data.Length), data);
    internal static byte[] VarintField(int number, ulong value) => Message(Varint((ulong)number << 3), Varint(value));
    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do { var next = (byte)(value & 127); value >>= 7; bytes.Add((byte)(next | (value == 0 ? 0 : 128))); } while (value != 0);
        return bytes.ToArray();
    }
}
