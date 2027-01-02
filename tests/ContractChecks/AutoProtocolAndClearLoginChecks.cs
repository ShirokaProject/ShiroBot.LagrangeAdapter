using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Dashboard;
using ShiroBot.SDK.Plugin;

namespace ContractChecks;

internal static class AutoProtocolAndClearLoginChecks
{
    public static async Task RunAsync()
    {
        CheckPresetAndValidation();
        CheckProtocolInference();
        await CheckAutoProtocolFetchAsync();
        await CheckClearLoginActionAndDashboardAsync();
        Console.WriteLine("Auto protocol detection, Mac 7.0.6-55723 preset and clear-login checks passed.");
    }

    private static void CheckPresetAndValidation()
    {
        var defaults = new LagrangeAdapterConfig();
        if (defaults.AppInfoPreset != LagrangeAppInfoPresets.AutoPreset || !defaults.IsAutoProtocol)
            throw new Exception("New LagrangeAdapterConfig must default AppInfoPreset to 自动获取.");
        if (LagrangeAppInfoPresets.Protocol(LagrangeAppInfoPresets.AutoPreset) is not null)
            throw new Exception("Auto preset must not hardcode a static protocol.");
        if (LagrangeAppInfoPresets.Get(LagrangeAppInfoPresets.AutoPreset) is not null)
            throw new Exception("Auto preset must not return an embedded AppInfo.");

        var presetAttr = typeof(LagrangeAdapterConfig).GetProperty(nameof(LagrangeAdapterConfig.AppInfoPreset))!
            .GetCustomAttribute<ConfigFieldAttribute>()!;
        if (presetAttr.Options is null || !presetAttr.Options.Contains("自动获取") || !presetAttr.Options.Contains("Mac 7.0.6-55723"))
            throw new Exception("AppInfoPreset options must include 自动获取 and Mac 7.0.6-55723.");

        // Auto preset requires SignServer when validating for login/connection.
        try
        {
            new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "" }.Validate();
            throw new Exception("Auto preset without SignServer must fail validation.");
        }
        catch (ArgumentException)
        {
        }

        // Startup validation with requireSignServer=false must allow configuring SignServer later.
        new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "" }.Validate(requireSignServer: false);

        // Valid with SignServer, both with FetchAppInfo false and true.
        new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "https://sign.example.test/mac", FetchAppInfo = false }.Validate();
        new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "https://sign.example.test/mac", FetchAppInfo = true }.Validate();

        // Conflicts with inline AppInfo or AppInfoPath.
        foreach (var bad in new[]
                 {
                     new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "https://sign.example.test/", AppInfo = "{}" },
                     new LagrangeAdapterConfig { AppInfoPreset = "自动获取", SignServer = "https://sign.example.test/", AppInfoPath = "appinfo.json" }
                 })
        {
            try
            {
                bad.Validate();
                throw new Exception("Auto preset with local AppInfo override must fail validation.");
            }
            catch (ArgumentException)
            {
            }
        }
    }

    private static void CheckProtocolInference()
    {
        foreach (var (url, expected) in new (string?, Protocols?)[]
                 {
                     ("https://sign.example.test/mac/tok", Protocols.MacOs),
                     ("https://sign.example.test/macos/tok", Protocols.MacOs),
                     ("https://sign.example.test/linux/tok", Protocols.Linux),
                     ("https://sign.example.test/windows/tok", Protocols.Windows),
                     ("https://sign.example.test/ipad/tok", Protocols.IPad),
                     ("https://sign.example.test/iphone/tok", Protocols.IPhone),
                     ("https://sign.example.test/harmony/tok", Protocols.Harmony),
                     ("https://sign.example.test/android-pad/tok", Protocols.AndroidPad),
                     ("https://sign.example.test/android-phone/tok", Protocols.AndroidPhone),
                     ("https://sign.example.test/tok", null),
                     ("", null)
                 })
        {
            var actual = LagrangeConnectionOptions.TryInferProtocolFromSignServer(url);
            if (actual != expected)
                throw new Exception($"SignServer URL inference mismatch for '{url}': expected {expected}, got {actual}.");
        }

        void AssertInfer(string? json, string? url, Protocols? fallback, Protocols expected)
        {
            var obj = json is null ? null : JsonNode.Parse(json)!.AsObject();
            var actual = LagrangeConnectionOptions.InferProtocol(obj, url, fallback);
            if (actual != expected)
                throw new Exception($"InferProtocol mismatch: expected {expected}, got {actual} for json={json} url={url}.");
        }

        AssertInfer("{\"Os\":\"Mac\",\"VendorOs\":\"macos\"}", "https://sign.example.test/tok", null, Protocols.MacOs);
        AssertInfer("{\"Os\":\"Linux\"}", "https://sign.example.test/tok", null, Protocols.Linux);
        AssertInfer("{\"Os\":\"Windows\"}", "https://sign.example.test/tok", null, Protocols.Windows);
        AssertInfer("{\"Os\":\"iPadOS\",\"DeviceModel\":\"iPad13,16\"}", "https://sign.example.test/tok", null, Protocols.IPad);
        AssertInfer("{\"Os\":\"iOS\",\"DeviceModel\":\"iPad13,16\"}", "https://sign.example.test/tok", null, Protocols.IPad);
        AssertInfer("{\"Os\":\"iOS\",\"DeviceModel\":\"iPhone16,1\"}", "https://sign.example.test/tok", null, Protocols.IPhone);
        AssertInfer("{\"Os\":\"iOS\"}", "https://sign.example.test/ipad/tok", null, Protocols.IPad);
        AssertInfer("{\"Os\":\"Harmony\"}", "https://sign.example.test/tok", null, Protocols.Harmony);
        AssertInfer("{\"Os\":\"ANDROID\",\"Qua\":\"V1_AND_SQ_9.3.80_16750_YYB_D\"}", "https://sign.example.test/android-phone/tok", null, Protocols.AndroidPhone);
        AssertInfer("{\"Os\":\"ANDROID\",\"Qua\":\"V1_AND_SQ_9.3.80_16750_YYB_D\"}", "https://sign.example.test/android-pad/tok", null, Protocols.AndroidPad);
        AssertInfer("{\"Os\":\"ANDROID\",\"DeviceModel\":\"Xiaomi Pad 6\"}", "https://sign.example.test/tok", null, Protocols.AndroidPad);
        AssertInfer("{\"Os\":\"ANDROID\"}", "https://sign.example.test/tok", Protocols.AndroidPhone, Protocols.AndroidPhone);
        AssertInfer("{\"Os\":\"ANDROID\"}", "https://sign.example.test/tok", null, Protocols.AndroidPad);
        AssertInfer("{}", "https://sign.example.test/mac/tok", null, Protocols.MacOs);
        AssertInfer("{}", "https://sign.example.test/tok", Protocols.Linux, Protocols.Linux);

        try
        {
            LagrangeConnectionOptions.InferProtocol(new JsonObject(), "https://sign.example.test/tok", null);
            throw new Exception("Unidentifiable AppInfo without URL hint or fallback must throw.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static async Task CheckAutoProtocolFetchAsync()
    {
        var macAppInfoJson = JsonNode.Parse(LagrangeAppInfoPresets.Get("Mac 7.0.6-55723")!.ToJsonString())!.ToJsonString();
        var ipadAppInfoJson = JsonNode.Parse(LagrangeAppInfoPresets.Get("iPad 9.5.0")!.ToJsonString())!.ToJsonString();

        var root = Path.Combine(Path.GetTempPath(), "lagrange-auto-proto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var lastPath = "";
            using var server = new LoopbackAppInfoServer(reqPath =>
            {
                lastPath = reqPath;
                return reqPath.StartsWith("/ipad/", StringComparison.Ordinal) ? ipadAppInfoJson : macAppInfoJson;
            });

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var initMethod = typeof(LagrangeAdapter).GetMethod("InitializeConnectionAsync", flags)!;
            var clearMethod = typeof(LagrangeAdapter).GetMethod("ClearConnectionAsync", flags)!;
            var stateMethod = typeof(LagrangeAdapter).GetMethod("LoginPageState", flags)!;
            var servicesField = typeof(LagrangeAdapter).GetField("_services", flags)!;
            var currentConfigProp = typeof(LagrangeAdapter).GetProperty(nameof(LagrangeAdapter.CurrentConfigValue),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            var adapter = new LagrangeAdapter
            {
                Config = new StoredConfigContext(Path.Combine(root, "config.toml")),
                Lifetime = DispatchProxy.Create<IPluginLifetime, AndroidLoginChecks.HeldLifetime>(),
                Logger = DispatchProxy.Create<IConsoleLogger, AndroidLoginChecks.NullLogger>()
            };
            try
            {
                // 1. Auto-detect Mac from generic URL without platform segment, passing uin query param.
                var macCfg = new LagrangeAdapterConfig
                {
                    AppInfoPreset = "自动获取",
                    Protocol = "Linux", // deliberately different to prove auto overrides it
                    SignServer = $"{server.BaseUrl}/generic",
                    Uin = "123456"
                };
                currentConfigProp.SetValue(adapter, macCfg);
                await (Task<bool>)initMethod.Invoke(adapter, [macCfg, false, null])!;
                var services = (LagrangeSession)servicesField.GetValue(adapter)!;
                if (services.ActiveContext is null || services.ActiveContext.Config.Protocol != Protocols.MacOs)
                    throw new Exception($"Expected auto-detected MacOs, got {services.ActiveContext?.Config.Protocol}.");
                if (services.ActiveContext.AppInfo.CurrentVersion != "7.0.6-55723")
                    throw new Exception($"Expected 7.0.6-55723, got {services.ActiveContext.AppInfo.CurrentVersion}.");
                if (lastPath != "/generic/appinfo?uin=123456")
                    throw new Exception($"Expected /generic/appinfo?uin=123456, got {lastPath}.");
                var macState = (JsonObject)stateMethod.Invoke(adapter, null)!;
                if (macState["protocol"]?.GetValue<string>() != "MacOs" || macState["qrSupported"]?.GetValue<bool>() != true)
                    throw new Exception($"Unexpected Mac LoginPageState: {macState.ToJsonString()}");

                await (Task)clearMethod.Invoke(adapter, [null])!;

                // 2. Auto-detect iPad and ensure qrSupported becomes false.
                var ipadCfg = new LagrangeAdapterConfig
                {
                    AppInfoPreset = "自动获取",
                    Protocol = "Linux",
                    SignServer = $"{server.BaseUrl}/ipad"
                };
                currentConfigProp.SetValue(adapter, ipadCfg);
                await (Task<bool>)initMethod.Invoke(adapter, [ipadCfg, false, null])!;
                if (services.ActiveContext is null || services.ActiveContext.Config.Protocol != Protocols.IPad)
                    throw new Exception($"Expected auto-detected IPad, got {services.ActiveContext?.Config.Protocol}.");
                if (lastPath != "/ipad/appinfo")
                    throw new Exception($"Expected /ipad/appinfo without uin, got {lastPath}.");
                var ipadState = (JsonObject)stateMethod.Invoke(adapter, null)!;
                if (ipadState["protocol"]?.GetValue<string>() != "IPad" || ipadState["qrSupported"]?.GetValue<bool>() != false)
                    throw new Exception($"Unexpected iPad LoginPageState: {ipadState.ToJsonString()}");

                await (Task)clearMethod.Invoke(adapter, [null])!;
            }
            finally
            {
                await adapter.StopAsync();
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static async Task CheckClearLoginActionAndDashboardAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "lagrange-clear-login-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cfg = new StoredConfigContext(Path.Combine(root, "config.toml")) { InstanceId = "clear-test" };
            var adapter = new LagrangeAdapter
            {
                Config = cfg,
                Lifetime = DispatchProxy.Create<IPluginLifetime, AndroidLoginChecks.HeldLifetime>(),
                Logger = DispatchProxy.Create<IConsoleLogger, AndroidLoginChecks.NullLogger>()
            };

            if (adapter.Actions.All(a => a.Id != "clear-login"))
                throw new Exception("LagrangeAdapter.Actions must expose clear-login.");

            // Verify dashboard page registers confirmation for clear-login.
            var dashboard = new RecordingDashboard();
            adapter.GetExtension<Action<IPluginDashboard>>()!(dashboard);
            if (!dashboard.Pages.TryGetValue("login", out var loginPage) ||
                loginPage.Confirmations is null || !loginPage.Confirmations.ContainsKey("clear-login"))
                throw new Exception("Login dashboard page must register confirmation for clear-login.");

            // Seed saved session, active bot context, QR file/image, and error state.
            var keystore = BotKeystore.CreateEmpty();
            keystore.Uin = 987654321;
            keystore.WLoginSigs.A2 = [1, 2, 3];
            keystore.WLoginSigs.D2 = [4, 5, 6];
            LagrangeStorage.SaveSession(cfg, keystore);

            var dataDir = LagrangeStorage.ResolveDataDir(cfg);
            Directory.CreateDirectory(dataDir);
            var qrPath = Path.Combine(dataDir, "qrcode.png");
            await File.WriteAllBytesAsync(qrPath, [0x89, 0x50, 0x4E, 0x47]);

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var services = (LagrangeSession)typeof(LagrangeAdapter).GetField("_services", flags)!.GetValue(adapter)!;
            var stateMethod = typeof(LagrangeAdapter).GetMethod("LoginPageState", flags)!;

            var bot = BotFactory.Create(new BotConfig(), keystore);
            services.ActiveContext = bot;
            typeof(LagrangeAdapter).GetField("_qrImage", flags)!.SetValue(adapter, new byte[] { 1, 2, 3 });
            typeof(LagrangeAdapter).GetField("_loginError", flags)!.SetValue(adapter, "some old error");
            typeof(LagrangeAdapter).GetField("_loginStatus", flags)!.SetValue(adapter, "failed");

            var before = (JsonObject)stateMethod.Invoke(adapter, null)!;
            if (before["hasSession"]?.GetValue<bool>() != true)
                throw new Exception("Expected hasSession=true before clear-login.");

            var result = await adapter.ExecuteActionAsync("clear-login");
            if (!result.Ok)
                throw new Exception($"clear-login failed: {result.Message}");

            if (LagrangeStorage.ReadSession(cfg) is not null)
                throw new Exception("clear-login did not clear session_store.");
            if (File.Exists(qrPath))
                throw new Exception("clear-login did not delete qrcode.png.");
            if (services.ActiveContext is not null)
                throw new Exception("clear-login did not clear ActiveContext.");
            if (typeof(LagrangeAdapter).GetField("_qrImage", flags)!.GetValue(adapter) is not null)
                throw new Exception("clear-login did not clear _qrImage.");
            if (typeof(LagrangeAdapter).GetField("_loginError", flags)!.GetValue(adapter) is not null)
                throw new Exception("clear-login did not clear _loginError.");

            var after = (JsonObject)stateMethod.Invoke(adapter, null)!;
            if (after["hasSession"]?.GetValue<bool>() != false || after["status"]?.GetValue<string>() != "ready")
                throw new Exception($"Unexpected LoginPageState after clear-login: {after.ToJsonString()}");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class RecordingDashboard : IPluginDashboard
    {
        private sealed class Noop : IDisposable { public void Dispose() { } }
        public Dictionary<string, DashboardWebPage> Pages { get; } = new(StringComparer.Ordinal);
        public IDisposable AddPage(string id, string title, Func<DashboardContext, CancellationToken, Task<UiNode>> render,
            string? icon = null, string? description = null, int order = 0,
            Func<string, CancellationToken, Task<DashboardFile?>>? assetHandler = null) => new Noop();
        public IDisposable AddWebPage(string route, string title, DashboardWebPage page)
        {
            Pages[route] = page;
            return new Noop();
        }
    }

    private sealed class LoopbackAppInfoServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly Func<string, string> _respond;

        public string BaseUrl { get; }

        public LoopbackAppInfoServer(Func<string, string> respond)
        {
            _respond = respond;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(requestLine)) return;
                var parts = requestLine.Split(' ');
                var path = parts.Length > 1 ? parts[1] : "/";
                while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                var body = Encoding.UTF8.GetBytes(_respond(path));
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                await stream.WriteAsync(body);
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
        }
    }
}
