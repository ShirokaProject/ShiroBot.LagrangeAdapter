using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Text;
using Lagrange.Core;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using ManagedCodecs.Containers;
using ShiroBot.LagrangeAdapter;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Models;
using SkiaSharp;

namespace ContractChecks;

internal static class VideoMediaChecks
{
    private static readonly MethodInfo BuildFileInfo = typeof(BotContext).Assembly
        .GetType("Lagrange.Core.Internal.Packets.Service.NTV2RichMedia", throwOnError: true)!
        .GetMethod("BuildFileInfo", BindingFlags.Static | BindingFlags.NonPublic)!;

    internal static async Task Run()
    {
        static Task<BotMessage?> ResolveQuoted(string _) => Task.FromResult<BotMessage?>(null);

        var redUri = FixtureUri("video-red.mp4");
        var blueUri = FixtureUri("video-blue.mp4");
        var red = await LagrangeMapper.ToChainAsync([new VideoSegment(redUri)], ResolveQuoted);
        var blue = new MessageChain();
        await LagrangeMapper.AppendQqSegmentAsync(blue, new QOutgoingVideo(blueUri), ResolveQuoted);
        var redCover = await CheckVideoAsync((VideoEntity)red.Single());
        var blueCover = await CheckVideoAsync((VideoEntity)blue.Single());

        if (redCover.AsSpan().SequenceEqual(blueCover))
            throw new Exception("Distinct videos should generate distinct covers.");

        var redAgain = await LagrangeMapper.ToChainAsync([new VideoSegment(redUri)], ResolveQuoted);
        var redAgainCover = await CheckVideoAsync((VideoEntity)redAgain.Single());
        if (!redCover.AsSpan().SequenceEqual(redAgainCover))
            throw new Exception("A reused H.264 picture changed the cover after decoding a different video.");

        var supplied = new MessageChain();
        await LagrangeMapper.AppendQqSegmentAsync(supplied, new QOutgoingVideo(blueUri)
        {
            ThumbUri = "base64://" + Convert.ToBase64String(redCover)
        }, ResolveQuoted);
        var suppliedCover = await CheckVideoAsync((VideoEntity)supplied.Single());
        if (!redCover.AsSpan().SequenceEqual(suppliedCover))
            throw new Exception("The caller's cover was not retained.");

        var hevc = new MessageChain();
        await LagrangeMapper.AppendQqSegmentAsync(hevc, new QOutgoingVideo(FixtureUri("video-hevc.mp4")), ResolveQuoted);
        await CheckVideoAsync((VideoEntity)hevc.Single(), width: 64, height: 64);

        await Cover_MismatchedAspect_CropsWithoutDistortionAsync();
        Cover_ExifRotation_IsApplied();
        Cover_Fallback_MatchesVideoAspect();
        await Cover_UnsupportedCodec_UploadsMatchingFallbackAsync();
        await FlvMetadata_PreservesDimensionsAndMatchingFallbackAsync();
        await FlvMetadata_UsesAvcHeaderWithoutDimensionsAsync();
        await FlvMetadata_NormalizesSuppliedCoverAsync();
        await FlvMetadata_RejectsMalformedAndTruncatedInputsAsync();
        await FlvMetadata_BoundsScanningAndHonorsCancellationAsync();
        await CheckBorrowedMp4SamplesAsync();
        await CheckBase64SpoolingAsync();
        CheckRecentMessageCache();
        CheckSilkDurationFromStream();
        await CheckMp3RecordUploadAsync();
        Console.WriteLine("Managed video metadata, QQ upload fields, generated H.264/HEVC covers and supplied cover checks passed.");
    }

    private static async Task Cover_MismatchedAspect_CropsWithoutDistortionAsync()
    {
        var original = Convert.FromBase64String(FixtureUri("video-red.mp4")["base64://".Length..]);
        foreach (var portrait in new[] { false, true })
        {
            var videoBytes = original.ToArray();
            if (portrait)
            {
                // Turn the fixture through the MP4 display matrix, keeping the encoded frames unchanged.
                var tkhd = videoBytes.AsSpan().IndexOf("tkhd"u8) + 4;
                if (tkhd < 4 || videoBytes[tkhd] != 0) throw new Exception("Fixture has no version-0 track header.");
                var matrix = videoBytes.AsSpan(tkhd + 40, 36);
                matrix.Clear();
                BinaryPrimitives.WriteInt32BigEndian(matrix[4..], 0x10000);
                BinaryPrimitives.WriteInt32BigEndian(matrix[12..], -0x10000);
                BinaryPrimitives.WriteInt32BigEndian(matrix[32..], 0x40000000);
            }

            uint width = portrait ? 32u : 48u, height = portrait ? 48u : 32u;
            var uri = "base64://" + Convert.ToBase64String(videoBytes);
            var generated = await LagrangeMapper.CreateVideoAsync(uri, null, CancellationToken.None, null);
            await CheckVideoAsync(generated, width, height);

            foreach (var format in new[] { SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png })
            {
                // The supplied cover has the opposite orientation. Its central square must stay square.
                using var poster = new SKBitmap(portrait ? 160 : 80, portrait ? 80 : 160);
                using (var canvas = new SKCanvas(poster))
                using (var paint = new SKPaint { Color = SKColors.Lime })
                {
                    canvas.Clear(SKColors.Blue);
                    canvas.DrawRect(poster.Width / 2f - 10, poster.Height / 2f - 10, 20, 20, paint);
                }
                using var image = SKImage.FromBitmap(poster);
                using var data = image.Encode(format, 100);
                var resources = new List<Stream>();
                try
                {
                    var video = await LagrangeMapper.CreateVideoAsync(uri, "base64://" + Convert.ToBase64String(data.ToArray()),
                        CancellationToken.None, resources);
                    var file = resources[0];
                    using var uploaded = new MemoryStream();
                    await file.CopyToAsync(uploaded);
                    file.Position = 0;
                    if (!uploaded.ToArray().AsSpan().SequenceEqual(videoBytes))
                        throw new Exception("Normalizing the poster changed the video bytes.");
                    var cover = await CheckVideoAsync(video, width, height);
                    using var pixels = SKBitmap.Decode(cover);
                    int left = pixels.Width, right = -1, top = pixels.Height, bottom = -1;
                    for (var y = 0; y < pixels.Height; y++)
                    for (var x = 0; x < pixels.Width; x++)
                    {
                        var color = pixels.GetPixel(x, y);
                        if (color.Green > 150 && color.Red < 80 && color.Blue < 80)
                        { left = Math.Min(left, x); right = Math.Max(right, x); top = Math.Min(top, y); bottom = Math.Max(bottom, y); }
                    }
                    if (right - left < 8 || bottom - top < 8 || Math.Abs((right - left) - (bottom - top)) > 2 ||
                        pixels.GetPixel(1, 1).Blue < 150)
                        throw new Exception("A mismatched video cover was stretched, lost its center or acquired empty borders.");
                }
                finally
                {
                    foreach (var resource in resources) await resource.DisposeAsync();
                }
            }
        }
        Console.WriteLine("Landscape/rotated portrait video and JPEG/PNG poster aspect, center crop, pixel geometry and unchanged video bytes passed.");
    }

    private static void Cover_ExifRotation_IsApplied()
    {
        using var poster = new SKBitmap(80, 40);
        using (var canvas = new SKCanvas(poster))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.Clear(SKColors.Red);
            canvas.DrawRect(40, 0, 40, 40, paint);
        }
        using var image = SKImage.FromBitmap(poster);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 100);
        var jpeg = data.ToArray();
        // EXIF orientation 6 (90 degrees clockwise), little-endian TIFF with one IFD entry.
        byte[] exif = [0xff, 0xe1, 0, 34, 69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0,
            1, 0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0];
        using var source = new MemoryStream([.. jpeg.AsSpan(0, 2), .. exif, .. jpeg.AsSpan(2)]);
        using var normalized = LagrangeVideoMedia.NormalizeThumbnail(source, new Vector2(40, 80), CancellationToken.None);
        using var pixels = SKBitmap.Decode(normalized);
        if (pixels.Width != 40 || pixels.Height != 80 || pixels.GetPixel(20, 10).Red < 200 ||
            pixels.GetPixel(20, 70).Blue < 200 || source.Position != 0)
            throw new Exception("EXIF orientation was lost or applied after the poster was cropped.");
    }

    private static void Cover_Fallback_MatchesVideoAspect()
    {
        foreach (var (size, width, height) in new[]
                 { (new Vector2(1920, 1080), 320u, 180u), (new Vector2(1080, 1920), 180u, 320u), (Vector2.Zero, 320u, 320u) })
        {
            using var cover = LagrangeVideoMedia.CreateFallbackThumbnail(size);
            CheckFileInfo(new ImageEntity(cover), width, height, 0);
            if (cover.Position != 0) throw new Exception("Fallback cover was not rewound for upload.");
        }
    }

    private static async Task Cover_UnsupportedCodec_UploadsMatchingFallbackAsync()
    {
        var bytes = Convert.FromBase64String(FixtureUri("video-red.mp4")["base64://".Length..]);
        // Simulate a recognized container whose video codec has no cover decoder.
        var entry = bytes.AsSpan().LastIndexOf("avc1"u8);
        if (entry < 0) throw new Exception("Fixture has no AVC sample entry.");
        "mp4v"u8.CopyTo(bytes.AsSpan(entry, 4));
        var video = await LagrangeMapper.CreateVideoAsync("base64://" + Convert.ToBase64String(bytes), null,
            CancellationToken.None, null);
        await CheckVideoAsync(video);
    }

    private static async Task FlvMetadata_PreservesDimensionsAndMatchingFallbackAsync()
    {
        foreach (var (width, height, coverWidth, coverHeight) in new[]
                 { (852, 480, 320u, 180u), (480, 852, 180u, 320u) })
        foreach (bool wrapped in new[] { false, true })
        {
            var bytes = Flv((18, FlvScript(width, height, 15.088, wrapped)));
            var resources = new List<Stream>();
            try
            {
                var video = await LagrangeMapper.CreateVideoAsync("base64://" + Convert.ToBase64String(bytes), null,
                    CancellationToken.None, resources);
                if (video.VideoSize != new Vector2(width, height) || video.VideoLength != 16)
                    throw new Exception("FLV metadata must preserve video dimensions and round duration up to whole seconds.");
                CheckFileInfo(video, (uint)width, (uint)height, 16);
                var file = resources[0];
                var cover = resources[1];
                if (file.Position != 0 || cover.Position != 0)
                    throw new Exception("FLV metadata probing did not rewind the upload streams.");
                CheckFileInfo(new ImageEntity(cover), coverWidth, coverHeight, 0);
                using var pixels = SKBitmap.Decode(cover);
                if (pixels.Width != coverWidth || pixels.Height != coverHeight ||
                    pixels.Pixels.Any(pixel => pixel.Red != 0 || pixel.Green != 0 || pixel.Blue != 0))
                    throw new Exception("Metadata-only FLV must use an undistorted black fallback, not pretend to decode a frame.");
                using var uploaded = new MemoryStream();
                await file.CopyToAsync(uploaded);
                if (!uploaded.ToArray().AsSpan().SequenceEqual(bytes))
                    throw new Exception("FLV metadata probing changed video upload bytes.");
            }
            finally
            {
                foreach (var resource in resources) await resource.DisposeAsync();
            }
        }
        Console.WriteLine("FLV landscape/portrait metadata, QQ upload fields, proportional fallback and unchanged source bytes passed.");
    }

    private static async Task FlvMetadata_UsesAvcHeaderWithoutDimensionsAsync()
    {
        using var fixture = typeof(VideoMediaChecks).Assembly.GetManifestResourceStream("ContractChecks.Fixtures.video-red.mp4")!;
        using var demuxer = new Mp4Demuxer(fixture, leaveOpen: true);
        byte[] avc = [0x17, 0, 0, 0, 0, .. demuxer.Video!.CodecPrivate.Span];
        foreach (var tags in new (byte, byte[])[][]
                 {
                     [(9, avc)],
                     [(18, FlvScript(null, null, 1.2)), (9, avc)],
                     [(18, [2, 0, 10, 111]), (9, new byte[12]), (9, avc)]
                 })
        {
            using var source = new MemoryStream(Flv(tags));
            source.Position = 3;
            var result = await LagrangeVideoMedia.PrepareAsync(source, generateThumbnail: false, CancellationToken.None);
            uint expectedDuration = tags.Length == 2 ? 2u : 0;
            if (result.Size != new Vector2(48, 32) || result.Duration != expectedDuration ||
                result.Thumbnail is not null || source.Position != 0)
                throw new Exception("FLV must recover cropped H.264 SPS dimensions without decoding, retain known duration and rewind.");
        }
        Console.WriteLine("FLV H.264 SPS fallback without dimensions/metadata and recovery after a malformed script tag passed.");
    }

    private static async Task FlvMetadata_NormalizesSuppliedCoverAsync()
    {
        var bytes = Flv((18, FlvScript(852, 480, 15.088)));
        using var poster = new SKBitmap(100, 200);
        using (var canvas = new SKCanvas(poster)) canvas.Clear(SKColors.Red);
        using var image = SKImage.FromBitmap(poster);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var resources = new List<Stream>();
        try
        {
            var video = await LagrangeMapper.CreateVideoAsync("base64://" + Convert.ToBase64String(bytes),
                "base64://" + Convert.ToBase64String(png.ToArray()), CancellationToken.None, resources);
            CheckFileInfo(video, 852, 480, 16);
            using var pixels = SKBitmap.Decode(resources[1]);
            if (pixels.Width != 320 || pixels.Height != 180 || pixels.GetPixel(160, 90).Red < 200)
                throw new Exception("The supplied FLV cover must be retained and normalized using the independently probed dimensions.");
        }
        finally
        {
            foreach (var resource in resources) await resource.DisposeAsync();
        }
    }

    private static async Task FlvMetadata_RejectsMalformedAndTruncatedInputsAsync()
    {
        var valid = Flv((18, FlvScript(852, 480, 15.088)));
        var badVersion = valid.ToArray(); badVersion[3] = 2;
        var badOffset = valid.ToArray(); BinaryPrimitives.WriteUInt32BigEndian(badOffset.AsSpan(5), uint.MaxValue);
        var badPreviousSize = valid.ToArray(); badPreviousSize[^1] ^= 1;
        var invalid = new List<byte[]> { Array.Empty<byte>(), "not a video"u8.ToArray(), badVersion, badOffset, badPreviousSize };
        invalid.AddRange(Enumerable.Range(1, valid.Length - 1).Select(length => valid[..length]));
        foreach (var dimensions in new[] { (double.NaN, 480d), (852d, double.PositiveInfinity), (-852d, 480d), (1e9, 480d), (852d, 0d) })
            invalid.Add(Flv((18, FlvScript(dimensions.Item1, dimensions.Item2, double.NaN))));
        foreach (var bytes in invalid)
        {
            using var source = new MemoryStream(bytes);
            var result = await LagrangeVideoMedia.PrepareAsync(source, generateThumbnail: true, CancellationToken.None);
            if (result.Size != Vector2.Zero || result.Duration != 0 || result.Thumbnail is not null || source.Position != 0)
                throw new Exception("Malformed/truncated FLV must not invent metadata, return a thumbnail or leave the source consumed.");
        }
        foreach (double duration in new[] { double.NaN, double.PositiveInfinity, -1 })
        {
            using var source = new MemoryStream(Flv((18, FlvScript(852, 480, duration))));
            var result = await LagrangeVideoMedia.PrepareAsync(source, generateThumbnail: false, CancellationToken.None);
            if (result.Size != new Vector2(852, 480) || result.Duration != 0 || source.Position != 0)
                throw new Exception("An invalid FLV duration must not discard otherwise valid dimensions.");
        }
        Console.WriteLine("FLV truncated prefixes, invalid headers/tag lengths/numeric metadata and safe stream rewind passed.");
    }

    private static async Task FlvMetadata_BoundsScanningAndHonorsCancellationAsync()
    {
        var script = FlvScript(852, 480, 15.088);
        var tags = Enumerable.Repeat(((byte)8, Array.Empty<byte>()), 256).Append(((byte)18, script)).ToArray();
        using (var source = new MemoryStream(Flv(tags)))
        {
            var result = await LagrangeVideoMedia.PrepareAsync(source, generateThumbnail: false, CancellationToken.None);
            if (result.Size != Vector2.Zero || source.Position != 0)
                throw new Exception("FLV probing must stop at its tag-count limit and rewind the source.");
        }
        using (var source = new MemoryStream(Flv((8, new byte[4 * 1024 * 1024]), (18, script))))
        {
            var result = await LagrangeVideoMedia.PrepareAsync(source, generateThumbnail: false, CancellationToken.None);
            if (result.Size != Vector2.Zero || source.Position != 0)
                throw new Exception("FLV probing must not scan metadata beyond its byte limit.");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var input = new MemoryStream(Flv((18, script)));
        bool threw = false;
        try { await LagrangeVideoMedia.PrepareAsync(input, generateThumbnail: false, cancelled.Token); }
        catch (OperationCanceledException) { threw = true; }
        if (!threw || input.Position != 0) throw new Exception("FLV probing must honor caller cancellation.");
        var recovered = await LagrangeVideoMedia.PrepareAsync(input, generateThumbnail: false, CancellationToken.None);
        if (recovered.Size != new Vector2(852, 480))
            throw new Exception("A cancelled preparation must not consume the preparation semaphore.");
    }

    private static byte[] Flv(params (byte Type, byte[] Payload)[] tags)
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 70, 76, 86, 1, 5, 0, 0, 0, 9, 0, 0, 0, 0 });
        foreach (var (type, payload) in tags)
        {
            byte[] header = new byte[11];
            header[0] = type;
            header[1] = (byte)(payload.Length >> 16);
            header[2] = (byte)(payload.Length >> 8);
            header[3] = (byte)payload.Length;
            stream.Write(header);
            stream.Write(payload);
            byte[] previous = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(previous, (uint)(payload.Length + 11));
            stream.Write(previous);
        }
        return stream.ToArray();
    }

    private static byte[] FlvScript(double? width, double? height, double duration, bool wrapped = false)
    {
        using var stream = new MemoryStream();
        void Text(string text, bool marker = false)
        {
            if (marker) stream.WriteByte(2);
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.WriteByte((byte)(bytes.Length >> 8)); stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
        void Number(string name, double value)
        {
            Text(name); stream.WriteByte(0);
            byte[] bytes = new byte[8]; BinaryPrimitives.WriteDoubleBigEndian(bytes, value); stream.Write(bytes);
        }
        if (wrapped) Text("@setDataFrame", marker: true);
        Text("onMetaData", marker: true);
        stream.WriteByte(wrapped ? (byte)3 : (byte)8);
        if (!wrapped) stream.Write(new byte[4]); // Intentionally advisory count, not a bound for parsing.
        Text("encoder"); Text("contract fixture", marker: true);
        Text("nested"); stream.WriteByte(3); Number("width", 123); stream.Write(new byte[] { 0, 0, 9 });
        if (width.HasValue) Number("width", width.Value);
        if (height.HasValue) Number("height", height.Value);
        Number("duration", duration);
        stream.Write(new byte[] { 0, 0, 9 });
        return stream.ToArray();
    }

    private static async Task CheckBorrowedMp4SamplesAsync()
    {
        using var source = typeof(VideoMediaChecks).Assembly.GetManifestResourceStream(
            "ContractChecks.Fixtures.video-red.mp4")!;
        using var demuxer = new Mp4Demuxer(source, leaveOpen: true);
        var expected = demuxer.ReadPackets().Where(packet => packet.StreamIndex == demuxer.Video!.StreamIndex).ToArray();
        int index = 0;
        await foreach (var sample in demuxer.ReadBorrowedVideoPacketsAsync(CancellationToken.None))
        {
            if (index >= expected.Length)
                throw new Exception("The borrowed MP4 path yielded an extra video sample.");
            var original = expected[index++];
            if (sample with { Data = default } != original with { Data = default } ||
                !sample.Data.Span.SequenceEqual(original.Data.Span))
                throw new Exception("Borrowing MP4 payloads changed sample bytes or presentation timing.");
        }
        if (index != expected.Length || index == 0)
            throw new Exception("The borrowed MP4 path dropped video samples.");
    }

    private static async Task CheckBase64SpoolingAsync()
    {
        const string scheme = "base64://";
        var data = new byte[24 * 1024 + 1];
        new Random(58).NextBytes(data);
        var encoded = Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks);
        string temporaryPath;
        await using (var resource = await LagrangeMapper.OpenResourceAsync(scheme + encoded))
        {
            if (resource is not FileStream file || !file.CanSeek || file.Position != 0 || file.Length != data.Length)
                throw new Exception("Base64 media must be spooled to a seekable, rewound temporary file.");
            temporaryPath = file.Name;
            var decoded = new byte[data.Length];
            await file.ReadExactlyAsync(decoded);
            if (!decoded.AsSpan().SequenceEqual(data))
                throw new Exception("Base64 spooling changed decoded bytes across block or whitespace boundaries.");
        }
        if (File.Exists(temporaryPath))
            throw new Exception("Disposing a Base64 resource did not delete the spool file.");

        var blockWithPadding = Convert.ToBase64String(new byte[12 * 1024 - 1]);
        try
        {
            await using var invalid = await LagrangeMapper.OpenResourceAsync(scheme + blockWithPadding + "YQ==");
            throw new Exception("Base64 data was accepted after a padded block.");
        }
        catch (FormatException)
        {
        }
    }

    private static void CheckRecentMessageCache()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var sourceProperty = typeof(RichMediaEntityBase).GetProperty("Stream", flags)!;
        var thumbnailProperty = typeof(VideoEntity).GetProperty("ThumbnailStream", flags)!;
        using var media = new MemoryStream(new byte[1024]);
        using var cover = new MemoryStream(new byte[512]);
        var image = new ImageEntity(media, "fixture");
        var video = new VideoEntity(media, cover) { IsBubble = true, VideoLength = 2 };
        var node = BotMessage.CreateCustomGroup(123, 1, "source", 1, [image]);
        var forward = new MultiMsgEntity([node]);
        typeof(MultiMsgEntity).GetProperty("ResId")!.SetValue(forward, "fixture-forward");
        var message = BotMessage.CreateCustomGroup(123, 1, "source", 1, [image, video, forward]);
        message.Sequence = 23;
        var session = new LagrangeSession();
        session.CacheMessage(message);
        var retained = session.FindMessage(23, 123, true)!;
        if (retained.ClientSequence != message.ClientSequence ||
            retained.Entities[0] is not ImageEntity { Summary: "fixture" } cachedImage ||
            retained.Entities[1] is not VideoEntity { IsBubble: true, VideoLength: 2 } cachedVideo ||
            retained.Entities[2] is not MultiMsgEntity { ResId: "fixture-forward", Messages.Count: 0 } cachedForward ||
            sourceProperty.GetValue(cachedImage) is not null || sourceProperty.GetValue(cachedVideo) is not null ||
            thumbnailProperty.GetValue(cachedVideo) is not null)
            throw new Exception("The recent-message cache retained input media or lost forwarding metadata.");

        var build = typeof(IMessageEntity).GetMethod("Build", flags)!;
        if (((Array)build.Invoke(cachedForward, null)!).Length != 1 ||
            sourceProperty.GetValue(image) is null || thumbnailProperty.GetValue(video) is null ||
            forward.Messages.Count != 1 || !media.CanRead || !cover.CanRead)
            throw new Exception("Making a cache snapshot changed the original message or lost its forwarding card.");

        Parallel.For(1, 4099, index =>
        {
            var item = BotMessage.CreateCustomGroup(321, 1, "source", 1, []);
            item.Sequence = (ulong)index;
            session.CacheMessage(item);
        });
        if (Enumerable.Range(1, 4098).Count(index => session.FindMessage((ulong)index, 321, true) is not null) != 4096 ||
            session.FindMessage(23, 123, true) is not null)
            throw new Exception("Concurrent caching exceeded the recent-message limit or failed to evict the oldest entry.");
    }

    private static void CheckSilkDurationFromStream()
    {
        foreach (bool tencent in new[] { false, true })
        {
            using var stream = new MemoryStream();
            if (tencent) stream.WriteByte(2);
            stream.Write("#!SILK_V3"u8);
            for (var frame = 0; frame < 60; frame++)
                stream.Write(new byte[] { 2, 0, 17, 19 });
            if (!tencent) stream.Write(new byte[] { 255, 255 });
            stream.Position = 0;
            CheckFileInfo(new RecordEntity(stream), 0, 0, 1);
            if (stream.Position != 0) throw new Exception("SILK duration probing did not rewind the audio source.");
        }
    }

    private static async Task CheckMp3RecordUploadAsync()
    {
        static Task<BotMessage?> ResolveQuoted(string _) => Task.FromResult<BotMessage?>(null);
        var tagged = new byte[10 + 256 + 77 * 417];
        "ID3"u8.CopyTo(tagged);
        tagged[3] = 3;
        tagged[8] = 2;
        for (var offset = 266; offset < tagged.Length; offset += 417)
            new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(tagged, offset);
        var untagged = new byte[38 * 417];
        for (var offset = 0; offset < untagged.Length; offset += 417)
            new byte[] { 0xff, 0xe3, 0x80, 0xc0 }.CopyTo(untagged, offset);

        var generic = await LagrangeMapper.ToChainAsync(
            [new AudioSegment("base64://" + Convert.ToBase64String(tagged))], ResolveQuoted);
        await CheckAsync((RecordEntity)generic.Single(), tagged);
        var qq = new MessageChain();
        await LagrangeMapper.AppendQqSegmentAsync(
            qq, new QOutgoingRecord("base64://" + Convert.ToBase64String(untagged)), ResolveQuoted);
        await CheckAsync((RecordEntity)qq.Single(), untagged);

        static async Task CheckAsync(RecordEntity record, byte[] expected)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            await using var source = ((Lazy<Stream>)typeof(RichMediaEntityBase).GetProperty("Stream", flags)!.GetValue(record)!).Value;
            var info = BuildFileInfo.Invoke(null, [record])!;
            var type = info.GetType().GetProperty("Type")!.GetValue(info)!;
            if (record.RecordLength != 2 || source.Position != 0 ||
                info.GetType().GetProperty("Time")!.GetValue(info) is not 2U ||
                info.GetType().GetProperty("FileName")!.GetValue(info) is not string name || !name.EndsWith(".amr") ||
                type.GetType().GetProperty("VoiceFormat")!.GetValue(type) is not 1U)
                throw new Exception("Raw MP3 must use the QQ voice wrapper and a duration derived from its frames.");

            using var uploaded = new MemoryStream();
            await source.CopyToAsync(uploaded);
            if (!uploaded.ToArray().AsSpan().SequenceEqual(expected))
                throw new Exception("MP3 preparation changed the bytes used for upload.");
        }
    }

    private static string FixtureUri(string name)
    {
        using var fixture = typeof(VideoMediaChecks).Assembly.GetManifestResourceStream($"ContractChecks.Fixtures.{name}")!;
        using var bytes = new MemoryStream();
        fixture.CopyTo(bytes);
        return "base64://" + Convert.ToBase64String(bytes.ToArray());
    }

    private static async Task<byte[]> CheckVideoAsync(VideoEntity video, uint width = 48, uint height = 32)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var file = ((Lazy<Stream>)typeof(VideoEntity).GetProperty("Stream", flags)!.GetValue(video)!).Value;
        using var cover = ((Lazy<Stream>)typeof(VideoEntity).GetProperty("ThumbnailStream", flags)!.GetValue(video)!).Value;
        if (file.Position != 0)
            throw new Exception("The video stream must be rewound for upload.");

        CheckFileInfo(video, width, height, 2);
        CheckFileInfo(new ImageEntity(cover), width, height, 0);
        using var jpeg = new MemoryStream();
        await cover.CopyToAsync(jpeg);
        var bytes = jpeg.ToArray();
        if (!bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8 }))
            throw new Exception("The cover is not a JPEG.");
        return bytes;
    }

    private static void CheckFileInfo(RichMediaEntityBase entity, uint width, uint height, uint duration)
    {
        var info = BuildFileInfo.Invoke(null, [entity])!;
        uint Field(string name) => (uint)info.GetType().GetProperty(name)!.GetValue(info)!;
        if (Field("Width") != width || Field("Height") != height || Field("Time") != duration)
            throw new Exception($"Unexpected QQ upload dimensions {Field("Width")}x{Field("Height")} and duration {Field("Time")}.");
    }
}
