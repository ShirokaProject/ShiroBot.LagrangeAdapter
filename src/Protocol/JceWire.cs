using System.Buffers.Binary;
using System.Text;

namespace ShiroBot.LagrangeAdapter;

// Bounded JCE/WUP codec for the mobile VisitorSvc profile-like contract.
internal sealed class JceWire
{
    private readonly MemoryStream _output = new();

    internal JceWire Int(int tag, long value)
    {
        if (value == 0) { Head(tag, 12); return this; }
        Span<byte> bytes = stackalloc byte[8];
        int length;
        if (value is >= sbyte.MinValue and <= sbyte.MaxValue)
        {
            Head(tag, 0); bytes[0] = unchecked((byte)value); length = 1;
        }
        else if (value is >= short.MinValue and <= short.MaxValue)
        {
            Head(tag, 1); BinaryPrimitives.WriteInt16BigEndian(bytes, (short)value); length = 2;
        }
        else if (value is >= int.MinValue and <= int.MaxValue)
        {
            Head(tag, 2); BinaryPrimitives.WriteInt32BigEndian(bytes, (int)value); length = 4;
        }
        else
        {
            Head(tag, 3); BinaryPrimitives.WriteInt64BigEndian(bytes, value); length = 8;
        }
        _output.Write(bytes[..length]);
        return this;
    }

    internal JceWire Text(int tag, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Head(tag, bytes.Length <= byte.MaxValue ? 6 : 7);
        if (bytes.Length <= byte.MaxValue) _output.WriteByte((byte)bytes.Length);
        else
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            _output.Write(length);
        }
        _output.Write(bytes);
        return this;
    }

    internal JceWire Bytes(int tag, ReadOnlySpan<byte> value)
    {
        Head(tag, 13); Head(0, 0); Int(0, value.Length); _output.Write(value);
        return this;
    }

    internal JceWire Struct(int tag, JceWire value)
    {
        Head(tag, 10); _output.Write(value.ToArray()); Head(0, 11);
        return this;
    }

    internal JceWire Map(int tag, string key, byte[] value)
    {
        Head(tag, 8); Int(0, 1); Text(0, key); Bytes(1, value);
        return this;
    }

    internal JceWire EmptyMap(int tag) { Head(tag, 8); Int(0, 0); return this; }
    internal byte[] ToArray() => _output.ToArray();

    private void Head(int tag, int type)
    {
        if (tag is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(tag));
        _output.WriteByte((byte)((Math.Min(tag, 15) << 4) | type));
        if (tag >= 15) _output.WriteByte((byte)tag);
    }

    internal static Dictionary<int, object> Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > 1024 * 1024) throw new InvalidDataException("Invalid JCE response size.");
        var reader = new Reader(data);
        return reader.Fields(nested: false, depth: 0);
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;
        private int _budget = 65536;

        private ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > _data.Length - _offset)
                throw new InvalidDataException("Truncated JCE response.");
            var value = _data.Slice(_offset, length); _offset += length;
            return value;
        }

        private (int Tag, int Type) Head()
        {
            if (--_budget < 0) throw new InvalidDataException("Too many JCE fields.");
            var head = Take(1)[0];
            return (head >> 4 == 15 ? Take(1)[0] : head >> 4, head & 15);
        }

        internal Dictionary<int, object> Fields(bool nested, int depth)
        {
            Dictionary<int, object> fields = [];
            while (_offset < _data.Length)
            {
                var (tag, type) = Head();
                if (type == 11)
                {
                    if (nested && tag == 0) return fields;
                    throw new InvalidDataException("Unexpected JCE struct end.");
                }
                if (!fields.TryAdd(tag, Value(type, depth)))
                    throw new InvalidDataException("Duplicate JCE field.");
            }
            if (nested) throw new InvalidDataException("Unterminated JCE struct.");
            return fields;
        }

        private int Count()
        {
            var (tag, type) = Head();
            if (tag != 0 || type is not (0 or 1 or 2 or 3 or 12) ||
                Value(type, 0) is not long length || length < 0 || length > _data.Length - _offset)
                throw new InvalidDataException("Invalid JCE length.");
            return (int)length;
        }

        private object Value(int type, int depth)
        {
            if (depth > 32) throw new InvalidDataException("JCE nesting exceeds limit.");
            switch (type)
            {
                case 0: return (long)unchecked((sbyte)Take(1)[0]);
                case 1: return (long)BinaryPrimitives.ReadInt16BigEndian(Take(2));
                case 2: return (long)BinaryPrimitives.ReadInt32BigEndian(Take(4));
                case 3: return BinaryPrimitives.ReadInt64BigEndian(Take(8));
                case 4: return BinaryPrimitives.ReadSingleBigEndian(Take(4));
                case 5: return BinaryPrimitives.ReadDoubleBigEndian(Take(8));
                case 6: return Encoding.UTF8.GetString(Take(Take(1)[0]));
                case 7: return Encoding.UTF8.GetString(Take(BinaryPrimitives.ReadInt32BigEndian(Take(4))));
                case 8:
                {
                    int count = Count();
                    if (count > _budget / 2) throw new InvalidDataException("Too many JCE map entries.");
                    Dictionary<object, object> map = [];
                    for (int i = 0; i < count; i++)
                    {
                        var (keyTag, keyType) = Head();
                        var key = Value(keyType, depth + 1);
                        var (valueTag, valueType) = Head();
                        var value = Value(valueType, depth + 1);
                        if (keyTag != 0 || valueTag != 1 || !map.TryAdd(key, value))
                            throw new InvalidDataException("Invalid JCE map entry.");
                    }
                    return map;
                }
                case 9:
                {
                    int count = Count();
                    if (count > _budget) throw new InvalidDataException("Too many JCE list entries.");
                    List<object> list = [];
                    for (int i = 0; i < count; i++)
                    {
                        var (tag, itemType) = Head();
                        if (tag != 0) throw new InvalidDataException("Invalid JCE list entry.");
                        list.Add(Value(itemType, depth + 1));
                    }
                    return list;
                }
                case 10: return Fields(nested: true, depth + 1);
                case 12: return 0L;
                case 13:
                    if (Head() != (0, 0)) throw new InvalidDataException("Invalid JCE byte array.");
                    return Take(Count()).ToArray();
                default: throw new InvalidDataException("Unsupported JCE field type.");
            }
        }
    }
}
