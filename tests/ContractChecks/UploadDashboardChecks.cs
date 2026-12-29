using System.Reflection;
using System.Text.Json.Nodes;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class UploadDashboardChecks
{
    public static async Task Run()
    {
        var config = new StoredConfigContext("upload-test");
        var adapter = new LagrangeAdapter { Config = config };
        var assembly = typeof(LagrangeAdapter).Assembly;
        if (assembly.GetManifestResourceStream("upload/index.html") is not { Length: > 1000 })
            throw new Exception("Upload page not packaged.");
        var handle = typeof(LagrangeAdapter).GetMethod("HandleUploadPageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Task<JsonNode?> Call(string action, JsonNode? args = null) =>
            (Task<JsonNode?>)handle.Invoke(adapter, [action, args, CancellationToken.None])!;
        const string mode = "image=quic,flash;voice=highway;video=flash,highway;cover=quic";
        var state = await Call("save", new JsonObject { ["mode"] = mode, ["previous"] = "auto" });
        if (state?["file"]?.GetValue<string>() != "highway" || state["image"]?.GetValue<string>() != "quic,flash" || config.Values.Count != 1 ||
            !Equals(config.Values["media_upload_mode"], mode) ||
            adapter.CurrentConfigValue.RequiresNewConnection(new LagrangeAdapterConfig()))
            throw new Exception("Upload priority did not persist independently.");
        try
        {
            await Call("save", new JsonObject { ["mode"] = "auto", ["previous"] = "auto" });
            throw new Exception("Stale edit overwrote upload priority.");
        }
        catch (InvalidOperationException) { }
        try
        {
            await Call("start", new JsonObject { ["kind"] = "user", ["target"] = "12", ["protocols"] = "flash", ["size"] = 64 });
            throw new Exception("Offline benchmark was accepted.");
        }
        catch (InvalidOperationException) { }
        var sample = assembly.GetType("ShiroBot.LagrangeAdapter.UploadSample")!
            .GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (int size in new[] { 64, 1024, 3072, 6144 })
        {
            using var a = (MemoryStream)sample.Invoke(null, [size])!;
            using var b = (MemoryStream)sample.Invoke(null, [size])!;
            if (a.Position != 0 || a.Length != b.Length || Math.Abs(a.Length - size * 1024) > 4096 ||
                a.ToArray().AsSpan().SequenceEqual(b.ToArray()))
                throw new Exception("Benchmark sample size or uniqueness check failed.");
        }
        foreach (string method in new[] { "Voice", "Video" })
        {
            var create = sample.DeclaringType!.GetMethod(method == "Voice" ? method : "CreateSizedAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            async Task<MemoryStream> Make() => method == "Voice"
                ? (MemoryStream)create.Invoke(null, null)!
                : (MemoryStream)await (Task<Stream>)create.Invoke(null, [64, true, CancellationToken.None])!;
            using var a = await Make();
            using var b = await Make();
            var data = a.ToArray();
            if (a.Position != 0 || a.Length != b.Length || data.AsSpan().SequenceEqual(b.ToArray()) ||
                (method == "Video" ? a.Length != 65536 || !data.AsSpan(4).StartsWith("ftyp"u8)
                                   : !data.AsSpan().StartsWith("\u0002#!SILK_V3"u8)))
                throw new Exception($"Invalid {method} sample.");
        }
        var sized = sample.DeclaringType!.GetMethod("CreateSizedAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (bool video in new[] { true, false })
        {
            using var stream = (FileStream)await (Task<Stream>)sized.Invoke(null, [12345, video, CancellationToken.None])!;
            if (stream.Length != 12345 * 1024 || stream.Position != 0 || !stream.CanSeek)
                throw new Exception("Invalid disk-backed sample.");
            stream.Dispose();
            if (File.Exists(stream.Name)) throw new Exception("Temporary upload sample leaked.");
        }
        Console.WriteLine("Upload dashboard packaging, live config, offline guard and unique images passed.");
    }
}
