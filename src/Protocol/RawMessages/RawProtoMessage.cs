namespace ShiroBot.LagrangeAdapter;

// Internal representation used only to render the adapter's protocol debug text.
internal sealed record RawProtoMessage(string TypeName, IReadOnlyList<RawProtoField> Fields);

internal sealed record RawProtoField(int Number, string? Name, string? TypeName, RawProtoWireType WireType,
    string? Value, string? Text, ReadOnlyMemory<byte> Data, RawProtoMessage? Message);

internal enum RawProtoWireType
{
    Varint = 0,
    Fixed64 = 1,
    LengthDelimited = 2,
    StartGroup = 3,
    EndGroup = 4,
    Fixed32 = 5
}
