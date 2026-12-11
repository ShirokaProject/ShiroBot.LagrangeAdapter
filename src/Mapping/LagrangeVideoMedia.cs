using System.Numerics;
using ManagedCodecs;
using ManagedCodecs.Containers;
using ManagedCodecs.H264;
using ManagedCodecs.Mjpeg;
using ManagedCodecs.Thumbnails;
using SkiaSharp;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeVideoMedia
{
    private const int CoverSize = 320;
    private const long MaxFramePixels = 16_777_216;
    private static readonly SemaphoreSlim PreparationSlot = new(1, 1);

    internal static async Task<(Vector2 Size, uint Duration, Stream? Thumbnail)> PrepareAsync(
        Stream source, bool generateThumbnail, CancellationToken cancellationToken)
    {
        await PreparationSlot.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var demuxer = Demuxer.Open(source, leaveOpen: true);
            if (demuxer.Video is not { } video) return default;

            var (width, height) = FrameSize(video);
            var (displayWidth, displayHeight) = VideoProbe.DisplaySize(width, height, video.SampleAspectRatio, video.Rotation);
            var duration = video.Codec is CodecIds.H264 or CodecIds.Mjpeg
                ? VideoProbe.Duration(demuxer, cancellationToken).TotalSeconds
                : 0;
            if (duration <= 0) duration = video.Duration * video.TimeBase.ToDouble();
            var thumbnail = generateThumbnail && displayWidth > 0 && displayHeight > 0
                ? await TryCreateThumbnailAsync(demuxer, video, width, height, cancellationToken).ConfigureAwait(false)
                : null;
            return (new Vector2(displayWidth, displayHeight), DurationSeconds(duration), thumbnail);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or OverflowException)
        {
            var (size, duration) = LagrangeFlvMetadata.TryProbe(source, cancellationToken);
            return (size, duration, null);
        }
        finally
        {
            try
            {
                source.Position = 0;
            }
            finally
            {
                PreparationSlot.Release();
            }
        }
    }

    private static uint DurationSeconds(double seconds) =>
        double.IsFinite(seconds) && seconds > 0 ? (uint)Math.Min(uint.MaxValue, Math.Ceiling(seconds)) : 0;

    internal static Stream NormalizeThumbnail(Stream thumbnail, Vector2 videoSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (videoSize.X <= 0 || videoSize.Y <= 0) return thumbnail;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            thumbnail.Position = 0;
            // Skia is shared by the host; video decoding continues to use the managed decoders.
            using var input = new SKManagedStream(thumbnail, disposeManagedStream: false);
            using var codec = SKCodec.Create(input)
                ?? throw new InvalidDataException("无法读取视频封面图片。");
            CheckFrameSize(codec.Info.Width, codec.Info.Height);
            var origin = codec.EncodedOrigin;
            var turned = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            var (sourceWidth, sourceHeight) = turned
                ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
            var (width, height) = ThumbnailSize(videoSize);
            var aspect = (double)videoSize.X / videoSize.Y;
            // Keep an already matching cover byte-for-byte, allowing one pixel of thumbnail rounding.
            if (origin == SKEncodedOrigin.TopLeft && Math.Abs(sourceWidth - sourceHeight * aspect) <= Math.Max(1, aspect))
                return thumbnail;

            using var bitmap = SKBitmap.Decode(codec) ?? throw new InvalidDataException("视频封面图片解码失败。");
            cancellationToken.ThrowIfCancellationRequested();
            using var output = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(output);
            canvas.Clear(SKColors.Black);
            // Center crop to the video's display aspect ratio, keeping pixels undistorted and filling the card.
            var cropWidth = Math.Min(sourceWidth, sourceHeight * aspect);
            var cropHeight = Math.Min(sourceHeight, sourceWidth / aspect);
            canvas.Scale((float)(width / cropWidth), (float)(height / cropHeight));
            canvas.Translate((float)(-(sourceWidth - cropWidth) / 2), (float)(-(sourceHeight - cropHeight) / 2));
            OrientThumbnail(canvas, origin, bitmap.Width, bitmap.Height);
            using var sourceImage = SKImage.FromBitmap(bitmap);
            canvas.DrawImage(sourceImage, 0, 0, new SKSamplingOptions(SKFilterMode.Linear));
            using var image = SKImage.FromBitmap(output);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85)
                ?? throw new InvalidDataException("视频封面图片编码失败。");
            return new MemoryStream(encoded.ToArray(), writable: false);
        }
        finally
        {
            thumbnail.Position = 0;
        }
    }

    internal static Stream CreateFallbackThumbnail(Vector2 videoSize)
    {
        var (width, height) = ThumbnailSize(videoSize);
        var jpeg = new MemoryStream();
        // A fixed portrait placeholder would give landscape videos the wrong card geometry.
        Jpeg.Write(jpeg, new byte[width * height * 4], width, height, quality: 85);
        jpeg.Position = 0;
        return jpeg;
    }

    private static (int Width, int Height) ThumbnailSize(Vector2 videoSize)
    {
        if (videoSize.X <= 0 || videoSize.Y <= 0) return (CoverSize, CoverSize);
        var scale = Math.Min(1, CoverSize / Math.Max((double)videoSize.X, videoSize.Y));
        return (Math.Max(1, (int)Math.Round(videoSize.X * scale)), Math.Max(1, (int)Math.Round(videoSize.Y * scale)));
    }

    private static void OrientThumbnail(SKCanvas canvas, SKEncodedOrigin origin, int width, int height)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(width, 0); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(width, height); canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, height); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(height, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(height, width); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, width); canvas.RotateDegrees(270); break;
        }
    }

    private static async Task<Stream?> TryCreateThumbnailAsync(IDemuxer demuxer, VideoStreamInfo video,
        int width, int height, CancellationToken cancellationToken)
    {
        if (video.Codec is not (CodecIds.H264 or CodecIds.Mjpeg or CodecIds.Hevc)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        H264Decoder? h264 = null;
        try
        {
            CheckFrameSize(width, height);
            IVideoDecoder decoder = video.Codec switch
            {
                CodecIds.H264 => h264 = new H264Decoder(video) { ConcealErrors = true, BorrowFrames = true },
                CodecIds.Hevc => new LagrangeHevcKeyFrameDecoder(video, MaxFramePixels, timeout.Token),
                _ => new MjpegDecoder(video)
            };
            byte[]? damagedCover = null;
            bool firstVideoPacket = true;

            var packets = demuxer is Mp4Demuxer mp4Video
                ? mp4Video.ReadBorrowedVideoPacketsAsync(timeout.Token)
                : demuxer.ReadPacketsAsync(timeout.Token);
            await foreach (var packet in packets.ConfigureAwait(false))
            {
                if (packet.StreamIndex != video.StreamIndex || (packet.Discard && video.Codec == CodecIds.Mjpeg)) continue;
                if (video.Codec == CodecIds.Mjpeg && MjpegDecoder.ImageSize(packet.Data.Span) is { } image)
                    CheckFrameSize(image.Width, image.Height);

                IReadOnlyList<VideoFrame> frames;
                try
                {
                    frames = decoder.Decode(packet);
                }
                catch (InvalidDataException) when (video.Codec != CodecIds.H264)
                {
                    continue;
                }

                if (firstVideoPacket && frames.Count == 0 && h264 is not null &&
                    packet is { IsKeyframe: true, Discard: false } && demuxer is Mp4Demuxer mp4 &&
                    IsFirstPresentedSample(mp4, packet, timeout.Token) && h264.TakeQueuedCoverFrame(packet.Pts) is { } firstFrame)
                {
                    frames = [firstFrame];
                }
                firstVideoPacket = false;

                var cover = RenderFirstFrame(frames, video, ref damagedCover, timeout.Token);
                if (cover is not null) return new MemoryStream(cover, writable: false);
            }

            var finalCover = RenderFirstFrame(decoder.Flush(), video, ref damagedCover, timeout.Token) ?? damagedCover;
            return finalCover is null ? null : new MemoryStream(finalCover, writable: false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException
            or OverflowException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            // The H.264 pictures and decoding state are native memory: give it back now, not at some later GC.
            if (h264 is not null)
            {
                h264.Dispose();
                NativeBuffers.TrimAllocator();
            }
        }
    }

    private static bool IsFirstPresentedSample(Mp4Demuxer demuxer, Packet candidate, CancellationToken cancellationToken)
    {
        // MP4 has presentation timestamps for each sample without reading compressed frames.
        // Leave reordering to the decoder for edits, ties, and leading pictures.
        foreach (var sample in demuxer.ReadPacketInfo())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sample.StreamIndex == candidate.StreamIndex && sample.Sequence != candidate.Sequence &&
                !sample.Discard && sample.Pts <= candidate.Pts)
                return false;
        }
        return true;
    }

    private static (int Width, int Height) FrameSize(VideoStreamInfo video) =>
        video.Codec == CodecIds.H264 && H264Decoder.FrameSize(video) is { } size ? size : (video.Width, video.Height);

    private static void CheckFrameSize(int width, int height)
    {
        if ((long)width * height > MaxFramePixels)
            throw new NotSupportedException($"Video frame {width}x{height} exceeds the cover decoder's pixel limit.");
    }

    private static byte[]? RenderFirstFrame(IReadOnlyList<VideoFrame> frames, VideoStreamInfo video,
        ref byte[]? damagedCover, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var frame in frames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!frame.IsDamaged) return RenderCover(frame, video);
                damagedCover ??= RenderCover(frame, video);
            }

            return null;
        }
        finally
        {
            foreach (var frame in frames) frame.Dispose();
        }
    }

    private static byte[] RenderCover(VideoFrame frame, VideoStreamInfo video)
    {
        CheckFrameSize(frame.Width, frame.Height);
        var aspect = frame.SampleAspectRatio is { Numerator: > 0, Denominator: > 0 } ratio ? ratio : video.SampleAspectRatio;
        var (displayWidth, displayHeight) = VideoProbe.DisplaySize(frame.Width, frame.Height, aspect, video.Rotation);
        var (frameWidth, frameHeight) = video.Rotation is 90 or 270 ? (frame.Height, frame.Width) : (frame.Width, frame.Height);
        var scale = Math.Min((double)Math.Min(CoverSize, frameWidth) / displayWidth,
            (double)Math.Min(CoverSize, frameHeight) / displayHeight);
        var width = Math.Clamp((int)Math.Round(displayWidth * scale), 1, Math.Min(CoverSize, frameWidth));
        var height = Math.Clamp((int)Math.Round(displayHeight * scale), 1, Math.Min(CoverSize, frameHeight));
        var converter = RgbaConverter.For(frame, video.Codec, null, null);
        var pixels = RgbaImage.Render(frame, width, height, video.Rotation, converter);
        using var jpeg = new MemoryStream();
        Jpeg.Write(jpeg, pixels, width, height, quality: 85);
        return jpeg.ToArray();
    }
}
