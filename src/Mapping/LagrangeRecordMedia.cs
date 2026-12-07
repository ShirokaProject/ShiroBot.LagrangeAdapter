using Lagrange.Core.Message.Entities;
using ManagedCodecs.Containers;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeRecordMedia
{
    internal static RecordEntity Create(Stream source, CancellationToken cancellationToken)
    {
        try
        {
            var duration = ReadMp3Duration(source, cancellationToken);
            source.Position = 0;
            return new RecordEntity(source, disposeOnCompletion: true) { RecordLength = duration };
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static uint ReadMp3Duration(Stream source, CancellationToken cancellationToken)
    {
        Span<byte> header = stackalloc byte[10];
        if (source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length)
            return 0;

        var offset = 0L;
        if (header.StartsWith("ID3"u8))
        {
            var size = 0;
            foreach (var value in header[6..])
            {
                if (value >= 128) return 0;
                size = (size << 7) | value;
            }

            var footerSize = header[3] == 4 && (header[5] & 0x10) != 0 ? 10 : 0;
            offset = header.Length + size + footerSize;
        }

        var end = source.Length;
        long samples = 0;
        var sampleRate = 0;
        var frameHeader = header[..MpegAudioHeader.Size];
        while (offset <= end - frameHeader.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            source.Position = offset;
            source.ReadExactly(frameHeader);
            if (!MpegAudioHeader.TryParse(frameHeader, out var frame) || frame.FrameLength > end - offset)
                break;
            if (sampleRate != 0 && frame.SampleRate != sampleRate)
                break;

            sampleRate = frame.SampleRate;
            samples += frame.SamplesPerFrame;
            offset += frame.FrameLength;
        }

        return samples == 0 ? 0 : Math.Max(1, (uint)Math.Round((double)samples / sampleRate));
    }
}
