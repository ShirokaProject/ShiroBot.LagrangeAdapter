using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Message.Entities;

namespace ShiroBot.LagrangeAdapter;

public partial class LagrangeAdapter
{
    private readonly Lock _uploadGate = new();
    private CancellationTokenSource? _uploadTest;
    private JsonObject? _lastUploadRun;

    private JsonObject UploadPageState()
    {
        var config = CurrentConfigValue.MediaUploadMode;
        var routes = MediaUploadRoutes.Parse(config);
        var setup = MsQuicSetup.Describe(Config.ConfigPath);
        var context = _services.ActiveContext;
        lock (_uploadGate)
            return new JsonObject
            {
                ["quicSetup"] = setup,
                ["quicSupported"] = !setup["disabled"]!.GetValue<bool>() && MediaUploadRoutes.QuicSupported,
                ["online"] = context?.IsOnline == true, ["account"] = context?.BotUin.ToString(),
                ["mode"] = config, ["image"] = routes.Image, ["voice"] = routes.Voice,
                ["video"] = routes.Video, ["cover"] = routes.Cover, ["file"] = routes.File,
                ["running"] = _uploadTest != null, ["run"] = _lastUploadRun?.DeepClone()
            };
    }

    private async Task<JsonNode?> HandleUploadPageAsync(string action, JsonNode? args, CancellationToken token)
    {
        if (action == "downloadMsQuic")
        {
            await MsQuicSetup.DownloadAsync(Config.ConfigPath, token);
            return UploadPageState();
        }
        if (action == "status") return UploadPageState();
        if (action == "stop")
        {
            lock (_uploadGate) _uploadTest?.Cancel();
            return UploadPageState();
        }

        await _lifecycle.WaitAsync(token);
        try
        {
            if (action == "save")
            {
                string mode = args?["mode"]?.GetValue<string>() ?? "";
                if (mode.Length > 320) throw new ArgumentException("上传顺序过长。");
                _ = MediaUploadRoutes.Parse(mode);
                if (args?["previous"]?.GetValue<string>() != CurrentConfigValue.MediaUploadMode)
                    throw new InvalidOperationException("配置已变化，请刷新页面。");
                Config.SetValue("media_upload_mode", mode);
                CurrentConfigValue.MediaUploadMode = mode;
                if (_services.ActiveContext is { } bot) bot.Config.MediaUploadMode = mode;
                return UploadPageState();
            }
            if (action != "start") throw new ArgumentException("未知操作。");
            if (_services.ActiveContext is not { IsOnline: true } context || _loginCancellation == null)
                throw new InvalidOperationException("请先登录 QQ。");

            var kind = args?["kind"]?.GetValue<string>();
            var number = args?["target"]?.GetValue<string>();
            var size = args?["size"]?.GetValue<int>() ?? 0;
            var order = args?["protocols"]?.GetValue<string>() ?? "";
            if (kind is not ("group" or "user") || number is not { Length: >= 1 and <= 19 } ||
                !number.All(char.IsAsciiDigit) || !long.TryParse(number, out long target) || target <= 0)
                throw new ArgumentException("请输入有效的群号或 QQ 号。");
            var sample = args?["sample"]?.GetValue<string>() ?? "image";
            if (sample is not ("file" or "image" or "voice" or "video" or "cover")) throw new ArgumentException("无效的测速类型。");
            var testMode = args?["testMode"]?.GetValue<string>() ?? "cold";
            int rounds = testMode switch
            {
                "cold" or "warm" => 1, "repeat3" => 3, "repeat5" => 5,
                _ => throw new ArgumentException("无效的测速模式。")
            };
            var protocols = order.Split(',');
            bool largeAllowed = sample is "video" or "file";
            if ((largeAllowed ? size is < 64 or > 1048576 : size is not (64 or 1024 or 3072 or 6144)) ||
                protocols.Length > 6 ||
                (sample == "file" && !protocols.All(MediaUploadRoutes.IsHighway)) ||
                !protocols.All(MediaUploadRoutes.IsProtocol) || protocols.Distinct().Count() != protocols.Length)
                throw new ArgumentException("无效的测速设置。");

            var rows = new JsonArray();
            foreach (var protocol in protocols) rows.Add(new JsonObject { ["protocol"] = protocol, ["status"] = "等待" });
            CancellationTokenSource stop;
            lock (_uploadGate)
            {
                if (_uploadTest != null) throw new InvalidOperationException("本实例已有测速任务。");
                _uploadTest = stop = CancellationTokenSource.CreateLinkedTokenSource(_loginCancellation.Token);
                _lastUploadRun = new JsonObject { ["kind"] = kind, ["target"] = number, ["size"] = size,
                    ["testMode"] = testMode, ["sample"] = sample, ["time"] = DateTime.Now.ToString("HH:mm:ss"), ["rows"] = rows };
            }
            _ = RunUploadTestAsync(context, kind == "group", target, size, sample, rounds, testMode == "warm", rows, stop);
            return UploadPageState();
        }
        finally { _lifecycle.Release(); }
    }

    private async Task RunUploadTestAsync(BotContext context, bool group, long target, int size, string sample,
        int rounds, bool warm, JsonArray rows, CancellationTokenSource stop)
    {
        await Task.Yield();
        try
        {
            foreach (var item in rows)
            {
                var row = item!.AsObject();
                string protocol;
                lock (_uploadGate)
                {
                    if (stop.IsCancellationRequested) break;
                    protocol = row["protocol"]!.GetValue<string>();
                    row["status"] = "测速中";
                }
                var attempts = new JsonArray();
                lock (_uploadGate) row["attempts"] = attempts;
                for (int index = 1; index <= rounds; index++)
                {
                    lock (_uploadGate) row["status"] = rounds == 1 ? "测速中" : $"测速中 {index}/{rounds}";
                    var result = new JsonObject();
                    await MeasureAsync(result, protocol);
                    lock (_uploadGate)
                    {
                        attempts.Add(result);
                        row["status"] = result["status"]?.DeepClone();
                        if (result["status"]!.GetValue<string>() is not ("成功" or "秒传")) break;
                    }
                    if (stop.IsCancellationRequested) break;
                }
            }

            async Task MeasureAsync(JsonObject row, string protocol)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(60 + size / 256));
                var watch = new Stopwatch();
                UploadMeasurement? measurement = null;
                RichMediaEntityBase? media = null;
                FileUploadProbe? probe = null;
                TimeSpan? Duration() => sample == "cover" ? (media as VideoEntity)?.CoverDuration :
                    media?.UploadDuration ?? probe?.Duration;
                try
                {
                    if (protocol == "quic" && !MediaUploadRoutes.QuicSupported)
                        throw new PlatformNotSupportedException();
                    using var stream = sample switch
                    {
                        "video" or "file" => await UploadSample.CreateSizedAsync(size, sample == "video", deadline.Token),
                        "voice" => UploadSample.Voice(),
                        _ => UploadSample.Create(size)
                    };
                    using var companion = sample switch
                    {
                        "video" => UploadSample.Create(64),
                        "cover" => await UploadSample.CreateSizedAsync(64, true, deadline.Token),
                        _ => null
                    };
                    row["bytes"] = stream.Length;
                    deadline.Token.ThrowIfCancellationRequested();
                    using var scope = measurement = new UploadMeasurement(stream, warm);
                    watch.Start();
                    if (sample == "file")
                    {
                        probe = new FileUploadProbe(protocol);
                        var name = $"upload-{protocol}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.bin";
                        var id = await context.RunMessageOperationAsync(
                            () => probe.SendAsync(context, group, target, stream, name), deadline.Token);
                        if (string.IsNullOrEmpty(id)) throw new IOException("Missing file ID.");
                    }
                    else
                    {
                        media = sample switch
                        {
                            "voice" => new RecordEntity(stream) { UploadProtocol = protocol },
                            "video" => new VideoEntity(stream, companion) { UploadProtocol = protocol, CoverProtocol = "highway" },
                            "cover" => new VideoEntity(companion!, stream) { UploadProtocol = "highway", CoverProtocol = protocol },
                            _ => new ImageEntity(stream, $"[上传测速 · {protocol}]") { UploadProtocol = protocol }
                        };
                        await context.RunMessageOperationAsync(() => group
                            ? context.SendGroupMessage(target, [media])
                            : context.SendFriendMessage(target, [media]), deadline.Token);
                    }
                    row["status"] = Duration().HasValue ? "成功" : "秒传";
                }
                catch (Exception ex)
                {
                    var reason = stop.IsCancellationRequested ? "已停止" :
                        deadline.IsCancellationRequested ? "超时" :
                        Duration() != null ? "上传成功，发送失败" :
                        ex.GetBaseException() is PlatformNotSupportedException ? "MsQuic 不可用" : "失败";
                    lock (_uploadGate)
                    {
                        row["status"] = reason;
                        row["error"] = ex.GetBaseException().GetType().Name;
                    }
                }
                finally
                {
                    lock (_uploadGate)
                    {
                        if (Duration() is { } elapsed)
                        {
                            row["uploadMs"] = elapsed.TotalMilliseconds;
                            row["transferMs"] = measurement?.TransferMs;
                            row["prepareMs"] = measurement?.PrepareMs;
                            row["warmupMs"] = measurement?.WarmupMs;
                        }
                        row["totalMs"] = watch.ElapsedMilliseconds;
                    }
                }
            }
        }
        finally
        {
            lock (_uploadGate)
            {
                foreach (var row in rows)
                    if (row!["status"]!.GetValue<string>() == "等待") row["status"] = "已停止";
                _uploadTest = null;
            }
            stop.Dispose();
        }
    }
}

// Uncompressed PNG gives equal byte counts across protocols. Fresh dither prevents QQ deduplication.
internal static class UploadSample
{
    private static Stream Resource(string name) =>
        typeof(UploadSample).Assembly.GetManifestResourceStream("upload/sample." + name)
        ?? throw new InvalidDataException(name);

    // Independent half-second Tencent SILK segments of low-level noise.
    internal static MemoryStream Voice()
    {
        using var reader = new BinaryReader(Resource("silkparts"));
        var parts = new byte[12][];
        for (int i = 0; i < parts.Length; i++) parts[i] = reader.ReadBytes(reader.ReadInt32());
        Random.Shared.Shuffle(parts);
        var output = new MemoryStream();
        output.WriteByte(2);
        output.Write("#!SILK_V3"u8);
        foreach (var part in parts) output.Write(part);
        output.Position = 0;
        return output;
    }

    internal static async Task<Stream> CreateSizedAsync(int kib, bool video, CancellationToken token)
    {
        if (kib is < 64 or > 1048576) throw new ArgumentOutOfRangeException(nameof(kib));
        int length = kib * 1024;
        Stream output = kib <= 6144 ? new MemoryStream(length) :
            new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            if (video)
            {
                using var input = Resource("mp4");
                await input.CopyToAsync(output, token);
                // ISO BMFF free space leaves the media offsets intact.
                byte[] box = new byte[8];
                BinaryPrimitives.WriteInt32BigEndian(box, length - (int)output.Position);
                "free"u8.CopyTo(box.AsSpan(4));
                await output.WriteAsync(box, token);
            }
            byte[] buffer = new byte[65536];
            while (output.Position < length)
            {
                token.ThrowIfCancellationRequested();
                Random.Shared.NextBytes(buffer);
                int count = Math.Min(buffer.Length, length - (int)output.Position);
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
            output.Position = 0;
            return output;
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }

    internal static MemoryStream Create(int kib)
    {
        var (width, height) = kib switch
        {
            64 => (192, 114), 1024 => (768, 455), 3072 => (1280, 819), 6144 => (2048, 1024),
            _ => throw new ArgumentOutOfRangeException(nameof(kib))
        };
        var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        byte[] header = [0, 0, 0, 0, 0, 0, 0, 0, 8, 2, 0, 0, 0];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        Chunk(png, "IHDR"u8, header);
        using var pixels = new MemoryStream();
        using (var z = new ZLibStream(pixels, CompressionLevel.NoCompression, true))
        {
            var line = new byte[1 + width * 3];
            for (int y = 0; y < height; y++)
            {
                Random.Shared.NextBytes(line);
                line[0] = 0;
                for (int x = 0; x < width; x++)
                {
                    int i = 1 + x * 3;
                    var glow = Math.Max(0, 1 - Math.Abs(y / (double)height - .5 - .18 * Math.Sin(x * 6d / width)) * 2);
                    line[i] = (byte)(22 + glow * 45 + line[i] % 9);
                    line[i + 1] = (byte)(54 + glow * 132 + line[i + 1] % 9);
                    line[i + 2] = (byte)(90 + x * 90 / width + line[i + 2] % 9);
                }
                z.Write(line);
            }
        }
        Chunk(png, "IDAT"u8, pixels.GetBuffer().AsSpan(0, (int)pixels.Length));
        Chunk(png, "IEND"u8, []);
        png.Position = 0;
        return png;
    }

    private static void Chunk(MemoryStream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(field, data.Length);
        output.Write(field);
        int start = (int)output.Position;
        output.Write(type);
        output.Write(data);
        uint crc = uint.MaxValue;
        foreach (var b in output.GetBuffer().AsSpan(start, data.Length + 4))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        BinaryPrimitives.WriteUInt32BigEndian(field, ~crc);
        output.Write(field);
    }
}
