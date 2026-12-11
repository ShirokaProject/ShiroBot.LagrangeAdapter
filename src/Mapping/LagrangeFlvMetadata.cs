using System.Buffers.Binary;
using System.Numerics;
using ManagedCodecs.H264;
using ManagedCodecs.Thumbnails;

namespace ShiroBot.LagrangeAdapter;

/// <summary>Metadata-only fallback for FLV files, including files named .mp4; does not decode or rewrite video.</summary>
internal static class LagrangeFlvMetadata
{
    private const int MaxScanBytes = 4 * 1024 * 1024;
    private const int MaxTags = 256;
    private const int MaxMetadataBytes = 256 * 1024;
    private const int MaxAvcConfigurationBytes = 64 * 1024;
    private const int MaxDimension = 65_535;

    // The caller owns the stream and rewinds it for upload, even when this probe fails or is cancelled.
    internal static (Vector2 Size, uint Duration) TryProbe(Stream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!source.CanSeek) return default;
        try
        {
            source.Position = 0;
            Span<byte> header = stackalloc byte[11];
            if (source.ReadAtLeast(header[..9], 9, throwOnEndOfStream: false) != 9 ||
                !header[..3].SequenceEqual("FLV"u8) || header[3] != 1 || (header[4] & ~5) != 0)
                return default;

            long limit = Math.Min(source.Length, MaxScanBytes);
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(header[5..9]);
            if (offset < 9 || offset > limit - 4) return default;
            source.Position = offset;
            source.ReadExactly(header[..4]);
            if (BinaryPrimitives.ReadUInt32BigEndian(header[..4]) != 0) return default;

            var metadata = new Metadata();
            Span<byte> previousSize = stackalloc byte[4];
            Span<byte> videoHeader = stackalloc byte[5];
            for (var tag = 0; tag < MaxTags && source.Position <= limit - 15; tag++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                source.ReadExactly(header);
                int length = (header[1] << 16) | (header[2] << 8) | header[3];
                long payload = source.Position, end = payload + length;
                if (end > limit - 4 || !header[8..11].SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0])) break;

                // Validate the complete tag before trusting its metadata; never read a partial/truncated payload.
                source.Position = end;
                source.ReadExactly(previousSize);
                if (BinaryPrimitives.ReadUInt32BigEndian(previousSize) != length + 11) break;
                source.Position = payload;
                try
                {
                    if (header[0] == 18 && length <= MaxMetadataBytes)
                    {
                        var data = new byte[length];
                        source.ReadExactly(data);
                        var reader = new AmfReader(data);
                        metadata = reader.ReadMetadata();
                    }
                    else if (header[0] == 9 && length >= 12 && length - 5 <= MaxAvcConfigurationBytes)
                    {
                        source.ReadExactly(videoHeader);
                        if ((videoHeader[0] & 15) == 7 && videoHeader[1] == 0)
                        {
                            var data = new byte[length - 5];
                            source.ReadExactly(data);
                            foreach (var parameterSet in AvcConfiguration.Parse(data).Sps)
                            {
                                var nal = NalUnit.Parse(parameterSet);
                                if (nal.Type != NalUnitType.Sps) continue;
                                var sps = SequenceParameterSet.Parse(nal.CreateReader());
                                var (width, height) = VideoProbe.DisplaySize(sps.Width, sps.Height, sps.Signal.AspectRatio, 0);
                                metadata.Width = Dimension(width);
                                metadata.Height = Dimension(height);
                                break;
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or OverflowException)
                {
                    // A malformed script tag must not prevent reading a later AVC sequence header.
                }

                if (metadata.Width > 0 && metadata.Height > 0)
                    return (new Vector2(metadata.Width, metadata.Height), metadata.Duration);
                source.Position = end + 4;
            }
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or OverflowException)
        {
            // Unknown/truncated files retain the existing fallback behavior, not a failed send.
        }
        return default;
    }

    private static int Dimension(double value) =>
        double.IsFinite(value) && value >= 1 && value <= MaxDimension ? (int)Math.Round(value) : 0;

    private struct Metadata
    {
        internal int Width;
        internal int Height;
        internal uint Duration;
    }

    // FLV's onMetaData uses AMF0. Bound nesting, value count and payload size independently of the input's counts.
    private ref struct AmfReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _remaining = data;
        private int _valuesRemaining = 4096;

        internal Metadata ReadMetadata()
        {
            var name = EventName();
            if (name.SequenceEqual("@setDataFrame"u8)) name = EventName();
            if (!name.SequenceEqual("onMetaData"u8)) return default;
            var type = Take(1)[0];
            if (type == 8) Take(4); // ECMA array's count is advisory; the object-end marker terminates it.
            else if (type != 3) throw new InvalidDataException("FLV metadata is not an AMF object.");
            var metadata = new Metadata();
            Properties(0, capture: true, ref metadata);
            return metadata;
        }

        private ReadOnlySpan<byte> EventName()
        {
            if (Take(1)[0] != 2) throw new InvalidDataException("FLV script event is not an AMF string.");
            return String();
        }

        private void Properties(int depth, bool capture, ref Metadata metadata)
        {
            if (depth > 16) throw new InvalidDataException("FLV metadata nesting limit exceeded.");
            while (true)
            {
                var name = String();
                var type = Take(1)[0];
                if (name.IsEmpty && type == 9) return;
                if (capture && type == 0)
                {
                    CountValue();
                    double value = BinaryPrimitives.ReadDoubleBigEndian(Take(8));
                    if (name.SequenceEqual("width"u8)) metadata.Width = Dimension(value);
                    else if (name.SequenceEqual("height"u8)) metadata.Height = Dimension(value);
                    else if (name.SequenceEqual("duration"u8) && double.IsFinite(value) && value > 0)
                        metadata.Duration = (uint)Math.Min(uint.MaxValue, Math.Ceiling(value));
                }
                else Skip(type, depth + 1, ref metadata);
            }
        }

        private void Skip(byte type, int depth, ref Metadata metadata)
        {
            CountValue();
            if (depth > 16) throw new InvalidDataException("FLV metadata nesting limit exceeded.");
            switch (type)
            {
                case 0: Take(8); break; // Number
                case 1: Take(1); break; // Boolean
                case 2: String(); break;
                case 3: Properties(depth, capture: false, ref metadata); break;
                case 5 or 6: break; // Null / undefined
                case 7: Take(2); break; // Reference
                case 8: Take(4); Properties(depth, capture: false, ref metadata); break;
                case 10:
                    uint count = BinaryPrimitives.ReadUInt32BigEndian(Take(4));
                    if (count > _valuesRemaining) throw new InvalidDataException("FLV metadata array limit exceeded.");
                    for (uint i = 0; i < count; i++) Skip(Take(1)[0], depth + 1, ref metadata);
                    break;
                case 11: Take(10); break; // Date and time zone
                case 12 or 15: Take(checked((int)BinaryPrimitives.ReadUInt32BigEndian(Take(4)))); break;
                case 16: String(); Properties(depth, capture: false, ref metadata); break;
                default: throw new InvalidDataException("Unsupported AMF metadata value.");
            }
        }

        private void CountValue()
        {
            if (--_valuesRemaining < 0) throw new InvalidDataException("FLV metadata value limit exceeded.");
        }

        private ReadOnlySpan<byte> String() => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > _remaining.Length) throw new InvalidDataException("Truncated FLV metadata.");
            var value = _remaining[..count];
            _remaining = _remaining[count..];
            return value;
        }
    }
}
