using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Events.EventArgs;
using ShiroBot.LagrangeAdapter.Services;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Dashboard;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;

[assembly: ShiroBotPackage("lagrange", ShiroBotPackageKind.Adapter, "0.1.38")]
[assembly: RequiresShiroBotPackage("shirobot.model.qq", MinimumVersion = "1.0.6")]

namespace ShiroBot.LagrangeAdapter;

[BotAdapter("lagrange",
    Name = "Lagrange V2",
    Version = "0.1.38",
    Description = "基于 Lagrange.Core V2 的进程内 QQ 适配器，支持多实例、PC 扫码、Android 密码登录与登录验证。",
    Author = "ShirokaProject",
    GithubRepo = "ShirokaProject/ShiroBot.LagrangeAdapter",
    IsSingleFile = true,
    Protocol = "lagrange-v2")]
public partial class LagrangeAdapter : IBotAdapter, ILifetimeAwareAdapter, IPluginActionProvider, IConfigurableAdapter,
    IConfigurableComponent<LagrangeAdapterConfig>
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _loginCancellation;
    private Task? _loginTask;
    private BotSignProvider? _signProvider;
    private LagrangeMusicCardSigner? _musicCardSigner;
    private LagrangeTokenRelay? _tokenRelay;
    private TaskCompletionSource<string>? _qrReady;
    private Protocols? _detectedProtocol;
    private bool _started;
    private FileStream? _storageLease;
    private readonly SemaphoreSlim _keystoreWrite = new(1, 1);
    private LagrangeSession? _session;
    private readonly LagrangeSession _services = new();
    private readonly LagrangeEventService _eventService = new();

    private IMessageService? _message;
    private IChannelService? _channel;
    private IUserService? _user;

    private LagrangeQqFriendApi? _qqFriendApi;
    private LagrangeQqGroupApi? _qqGroupApi;
    private LagrangeQqFileApi? _qqFileApi;
    private LagrangeQqSystemApi? _qqSystemApi;
    private LagrangeQqMessageApi? _qqMessageApi;

    private volatile LagrangeAdapterConfig _currentConfig = new();
    public LagrangeAdapterConfig CurrentConfigValue
    {
        get => _currentConfig;
        private set => _currentConfig = value;
    }
    public ConfigApplyMode ApplyMode => ConfigApplyMode.Live;

    public async Task<object> InitializeConfigAsync(IConfigContext context,
        CancellationToken cancellationToken = default)
    {
        MsQuicSetup.Initialize(context.ConfigPath);
        var config = LoadAdapterConfig(context);
        await OnConfigLoadedAsync(config, cancellationToken);
        return config;
    }

    private static LagrangeAdapterConfig LoadAdapterConfig(IConfigContext context)
    {
        // Read the old scalar before typed deserialization; do not rewrite unrelated fields.
        var raw = context.Load<Dictionary<string, object>>();
        if (raw.TryGetValue("uin", out var value) && value is long or int or uint or ulong)
        {
            var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
            context.SetValue("uin", text == "0" ? "" : text);
        }

        var config = context.Load<LagrangeAdapterConfig>();
        _ = LagrangeStorage.ReadSession(context);
        _ = LagrangeStorage.ResolveDataDir(context);
        return config;
    }

    public Task OnConfigLoadedAsync(LagrangeAdapterConfig config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        config.Validate(requireSignServer: false);
        CurrentConfigValue = config;
        _eventService.ReportSelfMessage = config.ReportSelfMessage;
        Config.Save(config);
        return Task.CompletedTask;
    }

    public async Task OnConfigChangedAsync(LagrangeAdapterConfig previous, LagrangeAdapterConfig current,
        CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            previous = CurrentConfigValue;
            current.Validate(requireSignServer: false);
            if (!_started || (!current.RequiresNewConnection(previous) &&
                !(current.AutoLogin && !previous.AutoLogin && _services.ActiveContext is null)))
            {
                if (_services.ActiveContext is { } context)
                {
                    context.Config.LogLevel = Enum.Parse<LogLevel>(current.LogLevel, true);
                    context.Config.MediaUploadMode = current.MediaUploadMode;
                    context.Config.AutoReconnect = current.AutoReconnect;
                    context.Config.AutoReLogin = current.AutoReLogin;
                }
                CurrentConfigValue = current;
                _eventService.ReportSelfMessage = current.ReportSelfMessage;
                return;
            }

            if (current.AutoLogin) current.Validate();
            await ClearConnectionAsync(StopTimeout);
            try
            {
                await StartConnectionAsync(current);
            }
            catch
            {
                await ClearConnectionAsync(StopTimeout);
                Config.Save(previous);
                await StartConnectionAsync(previous);
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public IPluginLifetime Lifetime { get; set; } = null!;

    public string Platform => LagrangeMapper.PlatformId;

    public IMessageService Message => _message ??= new LagrangeMessageService(_services);
    public IChannelService Channel => _channel ??= new LagrangeChannelService(_services);
    public IUserService User => _user ??= new LagrangeUserService(_services);
    public IEventService Event => _eventService;
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;

    /// <summary>BotContext 本身也作为扩展暴露,插件可直接使用 Lagrange 原生 API。</summary>
    public TService? GetExtension<TService>() where TService : class =>
        this as TService
        ?? new Action<IPluginDashboard>(RegisterDashboard) as TService
        ?? _qqFriendApi as TService
        ?? _qqGroupApi as TService
        ?? _qqFileApi as TService
        ?? _qqSystemApi as TService
        ?? _qqMessageApi as TService
        ?? _session?.Context as TService;

    public IReadOnlyList<PluginActionDescriptor> Actions { get; } =
    [
        new("quick-login", "快速登录", "使用上次扫码保存的登录凭据恢复会话，不重新生成二维码。"),
        new("qr-login", "扫码登录", "重新生成设备资料并获取二维码，使用手机 QQ 扫描确认。"),
        new("clear-login", "清除登录信息", "退出当前 QQ 账号并清除已保存的登录会话信息。")
    ];

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_started) throw new InvalidOperationException("适配器已经启动。");
            MsQuicSetup.Initialize(Config.ConfigPath);
            var config = LoadAdapterConfig(Config);
            config.Validate(requireSignServer: false);
            Config.Save(config);
            await StartConnectionAsync(config);
            _started = true;
            Lifetime.Defer(() => new ValueTask(StopAsync()));
        }
        catch
        {
            await ClearConnectionAsync();
            _started = false;
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StartConnectionAsync(LagrangeAdapterConfig config)
    {
        CurrentConfigValue = config;
        _detectedProtocol = null;
        _eventService.ReportSelfMessage = config.ReportSelfMessage;
        var needsSignServer = string.IsNullOrWhiteSpace(config.SignServer) &&
            (config.IsAutoProtocol || config.FetchAppInfo ||
             (Enum.TryParse<Protocols>(config.EffectiveProtocol, true, out var pendingProtocol) &&
              pendingProtocol is Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.IPad or Protocols.IPhone or Protocols.Harmony));
        if (!config.AutoLogin)
        {
            _loginStatus = "ready";
            if (needsSignServer)
            {
                _loginError = config.IsAutoProtocol
                    ? "协议版本为「自动获取」时请先填写签名服务地址。"
                    : $"{config.EffectiveProtocol} 协议需要填写与 AppInfo 对应的签名服务地址。";
                Logger.Warning($"Lagrange 实例尚未填写签名服务地址（协议: {(config.IsAutoProtocol ? LagrangeAppInfoPresets.AutoPreset : config.EffectiveProtocol)}），请在「签名服务」填写后再登录。");
            }
            else
            {
                _loginError = null;
                Logger.Info("Lagrange 已准备就绪，请通过 QQ 登录页面登录（签名与会话将在登录时校验）。");
            }
            return;
        }
        config.Validate();
        var ignoredMismatchedSession = await InitializeConnectionAsync(config, false);
        if (ignoredMismatchedSession)
        {
            var resolvedProto = _services.ActiveContext?.Config.Protocol.ToString() ?? config.EffectiveProtocol;
            _loginStatus = "ready";
            _loginError = $"{resolvedProto} 旧会话 GUID 与当前签名设备不一致，已准备新设备，请重新登录。";
        }
        else
        {
            var stopping = _loginCancellation!.Token;
            _loginStatus = "logging_in";
            _loginTask = Lifetime.Run(async _ =>
            {
                try { await LoginAsync(config, false, stopping); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    _loginStatus = "failed";
                    _loginError = DescribeLoginFailure(ex, config);
                    Logger.Error($"自动登录失败: {_loginError}");
                }
            });
        }
    }

    private async Task<bool> InitializeConnectionAsync(LagrangeAdapterConfig config, bool fresh, BotKeystore? previous = null)
    {
        config.Validate();
        var dataDir = LagrangeStorage.ResolveDataDir(Config);
        var hasConfiguredProtocol = Enum.TryParse<Protocols>(config.EffectiveProtocol, true, out var configuredProtocol) &&
            BotAppInfo.ProtocolToAppInfo.ContainsKey(configuredProtocol);
        if (!config.IsAutoProtocol && !hasConfiguredProtocol)
            throw new ArgumentException($"未知 Lagrange 协议: {config.EffectiveProtocol}");
        _loginCancellation = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Stopping);
        JsonObject? appInfo;
        var fetchRemote = config.FetchAppInfo || config.IsAutoProtocol;
        if (fetchRemote)
        {
            using var client = new LagrangeSignClient(config, _loginCancellation.Token);
            client.ConfigureTrafficLog(LogSignTrafficMessage, () => CurrentConfigValue.LogSignTraffic);
            var endpoint = (config.IsAutoProtocol ||
                configuredProtocol is Protocols.IPad or Protocols.IPhone or Protocols.Harmony or Protocols.MacOs or Protocols.Linux) &&
                config.AccountUin > 0
                ? $"appinfo?uin={config.AccountUin}"
                : "appinfo";
            appInfo = await client.RequestAsync(endpoint);
        }
        else
        {
            appInfo = LagrangeAppInfoPresets.Get(config.AppInfoPreset);
            if (appInfo is null)
            {
                appInfo = string.IsNullOrWhiteSpace(config.AppInfo)
                    ? null
                    : JsonNode.Parse(config.AppInfo) as JsonObject ?? throw new InvalidDataException("AppInfo 必须是 JSON 对象。");
                if (!string.IsNullOrWhiteSpace(config.AppInfoPath))
                {
                    if (appInfo is not null) throw new ArgumentException("AppInfo 与 AppInfoPath 只能设置一个。");
                    appInfo = JsonNode.Parse(File.ReadAllText(ResolveConfigPath(config.AppInfoPath))) as JsonObject
                              ?? throw new InvalidDataException("AppInfo 文件必须是 JSON 对象。");
                }
            }
        }
        var protocol = config.IsAutoProtocol
            ? LagrangeConnectionOptions.InferProtocol(appInfo, config.SignServer, hasConfiguredProtocol ? configuredProtocol : null)
            : configuredProtocol;
        _detectedProtocol = config.IsAutoProtocol ? protocol : null;
        if (protocol == Protocols.AndroidWatch)
            throw new ArgumentException("当前 Lagrange 内核未实现 AndroidWatch 登录，请选择其他协议。");
        // 上游 V2 无 NTLoginType 字段，静默兼容忽略。
        var remoteGuid = protocol is Protocols.IPad or Protocols.IPhone or Protocols.Harmony or Protocols.MacOs
            ? LagrangeConnectionOptions.ExtractRemoteGuid(appInfo)
            : null;
        var resolved = LagrangeConnectionOptions.ResolveAppInfo(protocol, appInfo);
        LagrangeConnectionOptions.ValidatePlatform(protocol, resolved);
        if (config.IsAutoProtocol)
            Logger.Info($"已从签名服务自动识别协议: {protocol} ({resolved.CurrentVersion})");
        if (!string.IsNullOrWhiteSpace(config.SignServer))
        {
            _signProvider = protocol switch
            {
                Protocols.IPad or Protocols.IPhone => new LagrangeIpadSignProvider(config, _loginCancellation.Token, remoteGuid),
                Protocols.Harmony => new LagrangeHarmonySignProvider(config, _loginCancellation.Token, remoteGuid),
                Protocols.AndroidPhone or Protocols.AndroidPad => new LagrangeAndroidSignProvider(config, _loginCancellation.Token),
                _ => new LagrangeSignProvider(config, _loginCancellation.Token, handler: null, expectedGuid: remoteGuid)
            };
            if (_signProvider is ISignTrafficLoggable loggable)
                loggable.ConfigureTrafficLog(LogSignTrafficMessage, () => CurrentConfigValue.LogSignTraffic);
        }
        var botConfig = config.CreateBotConfig(protocol);
        botConfig.SignProvider = _signProvider;
        Directory.CreateDirectory(dataDir);
        _storageLease = LagrangeStorage.Acquire(dataDir);
        try
        {
        var saved = LagrangeStorage.ReadSession(Config);
        var keystore = fresh
            ? LagrangeConnectionOptions.CreateFreshKeystore(previous ?? saved)
            : saved ?? BotKeystore.CreateEmpty();
        var ignoredMismatchedSession = false;
        if (protocol is Protocols.IPad or Protocols.IPhone)
        {
            var label = protocol == Protocols.IPhone ? "iPhone" : "iPad";
            keystore.AndroidId = "";
            keystore.Qimei = "";
            if (remoteGuid is not null)
            {
                var profileGuid = Convert.FromHexString(remoteGuid);
                if (!fresh && LagrangeConnectionOptions.HasSession(keystore) && !keystore.Guid.SequenceEqual(profileGuid))
                {
                    Logger.Warning($"{label} 旧会话 GUID 与当前签名设备不一致，已忽略旧会话（原会话文件在重新登录前保持不变），请在登录页面重新登录。");
                    keystore = LagrangeConnectionOptions.CreateFreshKeystore(keystore);
                    keystore.AndroidId = "";
                    keystore.Qimei = "";
                    ignoredMismatchedSession = true;
                }
                keystore.Guid = profileGuid;
            }
            var configuredName = string.IsNullOrWhiteSpace(config.DeviceName) ? null : config.DeviceName.Trim();
            if (configuredName is not null)
            {
                keystore.DeviceName = configuredName;
            }
            else if (fresh || ignoredMismatchedSession || string.IsNullOrWhiteSpace(keystore.DeviceName) || keystore.DeviceName.StartsWith("Shiro-", StringComparison.Ordinal))
            {
                keystore.DeviceName = IpadDeviceCatalog.DeriveAppleDeviceName(protocol, resolved.DeviceModel);
            }
        }
        else if (protocol == Protocols.Harmony)
        {
            if (remoteGuid is not null)
            {
                var profileGuid = Convert.FromHexString(remoteGuid);
                if (!fresh && LagrangeConnectionOptions.HasSession(keystore) && !keystore.Guid.SequenceEqual(profileGuid))
                {
                    Logger.Warning("Harmony 旧会话 GUID 与当前签名设备不一致，已忽略旧会话（原会话文件在重新登录前保持不变），请在登录页面重新登录。");
                    keystore = LagrangeConnectionOptions.CreateFreshKeystore(keystore);
                    ignoredMismatchedSession = true;
                }
                keystore.Guid = profileGuid;
            }
            var configuredName = string.IsNullOrWhiteSpace(config.DeviceName) ? null : config.DeviceName.Trim();
            if (configuredName is not null)
            {
                keystore.DeviceName = configuredName;
            }
            else if (fresh || ignoredMismatchedSession || string.IsNullOrWhiteSpace(keystore.DeviceName) || keystore.DeviceName.StartsWith("Shiro-", StringComparison.Ordinal))
            {
                keystore.DeviceName = HarmonyDeviceCatalog.DeriveDeviceName(resolved.DeviceModel);
            }
        }
        else if (protocol == Protocols.MacOs && remoteGuid is not null)
        {
            var profileGuid = Convert.FromHexString(remoteGuid);
            if (!fresh && LagrangeConnectionOptions.HasSession(keystore) && !keystore.Guid.SequenceEqual(profileGuid))
            {
                Logger.Warning("Mac 旧会话 GUID 与当前签名设备不一致，已忽略旧会话（原会话文件在重新登录前保持不变），请在登录页面重新登录。");
                keystore = LagrangeConnectionOptions.CreateFreshKeystore(keystore);
                ignoredMismatchedSession = true;
            }
            LagrangeConnectionOptions.ApplyMacDevice(keystore, appInfo, config.DeviceName);
        }
        else if (protocol == Protocols.Linux && LagrangeConnectionOptions.ExtractRemoteGuid(appInfo) is { } linuxRemoteGuid)
        {
            if (fresh || !LagrangeConnectionOptions.HasSession(keystore))
                keystore.Guid = Convert.FromHexString(linuxRemoteGuid);
            var remoteName = appInfo?.FirstOrDefault(x => x.Key.Equals("DeviceName", StringComparison.OrdinalIgnoreCase)).Value;
            var remoteNameText = remoteName is JsonValue field && field.TryGetValue<string>(out var text) ? text : null;
            if (!string.IsNullOrWhiteSpace(config.DeviceName))
                keystore.DeviceName = config.DeviceName.Trim();
            else if ((fresh || !LagrangeConnectionOptions.HasSession(keystore)) && !string.IsNullOrWhiteSpace(remoteNameText))
                keystore.DeviceName = remoteNameText;
            else if (!fresh)
                keystore.DeviceName = LagrangeConnectionOptions.ResolveDeviceName(keystore.DeviceName);
        }
        else if (!fresh)
        {
            keystore.DeviceName = string.IsNullOrWhiteSpace(config.DeviceName)
                ? LagrangeConnectionOptions.ResolveDeviceName(keystore.DeviceName)
                : config.DeviceName.Trim();
        }

        var context = BotFactory.Create(botConfig, keystore, resolved);
        _musicCardSigner = string.IsNullOrWhiteSpace(config.MusicSignServer)
            ? null
            : new LagrangeMusicCardSigner(config, _loginCancellation.Token);
        _musicCardSigner?.ConfigureTrafficLog(LogSignTrafficMessage, () => CurrentConfigValue.LogSignTraffic);
        _services.ActiveContext = context;
        _services.MusicCardSigner = _musicCardSigner;
        _session = _services;
        _channel = new LagrangeChannelService(_session);
        _user = new LagrangeUserService(_session);
        _qqFriendApi = new LagrangeQqFriendApi(_session);
        _qqGroupApi = new LagrangeQqGroupApi(_session);
        var flash = new LagrangeFlashTransfers(context, Path.Combine(dataDir, "flash-downloads"),
            _eventService.PublishAsync, _loginCancellation.Token);
        _qqFileApi = new LagrangeQqFileApi(_session, flash);
        _qqSystemApi = new LagrangeQqSystemApi(_session);
        _qqMessageApi = new LagrangeQqMessageApi(_session, _qqFileApi);
        _message = new LagrangeMessageService(_session, _qqMessageApi);

        if (config.TokenRelayEnabled && (protocol is Protocols.MacOs or Protocols.Linux or Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.IPad or Protocols.IPhone or Protocols.Harmony) && Uri.TryCreate(config.SignServer, UriKind.Absolute, out var relayAddress) &&
            (relayAddress.Scheme == "https" || relayAddress.Scheme == "http" && relayAddress.IsLoopback))
        {
            _tokenRelay = new LagrangeTokenRelay(config, resolved.Qua,
                () => new(context.IsOnline, context.BotUin, Convert.ToHexString(context.Keystore.Guid).ToLowerInvariant()),
                async (command, body, cancellation) => {
                    var result = await context.SendPacket(new Lagrange.Core.Common.Entity.BotSsoPacket(command, body)).AsTask().WaitAsync(cancellation);
                    return (result.RetCode, result.Data.ToArray());
                }, _loginCancellation.Token, isIpad: protocol is Protocols.IPad or Protocols.IPhone, isMac: protocol == Protocols.MacOs, isLinux: protocol == Protocols.Linux);
        }
        RegisterLifecycleEvents(context, dataDir, config);
        _eventService.ReportSelfMessage = config.ReportSelfMessage;
        _eventService.Attach(_session);
        return ignoredMismatchedSession;
        }
        catch
        {
            await ClearConnectionAsync();
            throw;
        }
    }

    private async Task LoginAsync(LagrangeAdapterConfig config, bool qr, CancellationToken token)
    {
        var context = _services.Context;
        LagrangeConnectionOptions.ValidatePlatform(context.Config.Protocol, context.AppInfo);
        _loginStatus = qr ? "waiting_scan" : "logging_in";
        Logger.Info($"Lagrange 开始登录(协议: {context.Config.Protocol})...");
        RecordLoginLog("INF", $"Lagrange 开始登录(协议: {context.Config.Protocol})...");
        if (context.Config.Protocol == Protocols.MacOs && config.TokenRelayEnabled && config.AccountUin > 0 && _tokenRelay is not null)
        {
            try
            {
                await ConnectSocketForMacBootstrapAsync(context, token);
                var guid = Convert.ToHexString(context.Keystore.Guid).ToLowerInvariant();
                var outcome = await context.RunMessageOperationAsync(() => _tokenRelay.BootstrapMacTokenAsync(
                    config.AccountUin,
                    guid,
                    async (cmd, body, ct) =>
                    {
                        var origUin = context.Keystore.Uin;
                        if (origUin == 0) context.Keystore.Uin = config.AccountUin;
                        try
                        {
                            Logger.Info($"[MacBootstrap] 发送无签预登录 {cmd} ({body.Length}B)...");
                            var res = await context.SendPacket(
                                new Lagrange.Core.Common.Entity.BotSsoPacket(cmd, body),
                                Lagrange.Core.Common.Entity.RequestType.D2Auth,
                                Lagrange.Core.Common.Entity.EncryptType.EncryptEmpty).AsTask().WaitAsync(ct);
                            return (res.RetCode, res.Data.ToArray());
                        }
                        finally { context.Keystore.Uin = origUin; }
                    },
                    token), token);
                Logger.Info($"[MacBootstrap] 结果: {outcome}");
                if (outcome.StartsWith("send_failed:", StringComparison.Ordinal) ||
                    outcome.Contains("ok=False", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Mac 无签冷启动失败: {outcome}");
            }
            catch (InvalidOperationException) { throw; }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Warning($"[MacBootstrap] 失败: {ex.GetType().Name}: {ex.Message}");
                throw new InvalidOperationException($"Mac 无签冷启动异常: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
        var success = qr || string.IsNullOrWhiteSpace(config.RuntimePassword) || config.AccountUin == 0
            ? await context.Login(token)
            : await context.Login(config.AccountUin, config.RuntimePassword, token);
        if (!success) throw new InvalidOperationException(_loginError ?? "Lagrange 登录失败，请查看协议日志。");
        await EnsureBotInfoAsync(context, token);
        await PersistSessionAsync(context, LagrangeStorage.ResolveDataDir(Config));
        _loginStatus = "online";
        Logger.Success($"Lagrange 登录成功 - {context.BotInfo?.Name} ({context.BotUin})");
    }

    private void LogSignTrafficMessage(string message)
    {
        Logger.Info(message);
        RecordLoginLog("INF", message);
    }

    private async Task EnsureBotInfoAsync(BotContext context, CancellationToken token)
    {
        if (context.BotUin == 0) return;
        var needName = string.IsNullOrWhiteSpace(context.BotInfo?.Name);
        var needUid = string.IsNullOrWhiteSpace(context.Keystore.Uid);
        if (!needName && !needUid) return;

        if (needName && !needUid)
        {
            try
            {
                var info = await context.FetchStrangerByUid(context.Keystore.Uid).WaitAsync(TimeSpan.FromSeconds(5), token);
                if (!string.IsNullOrWhiteSpace(info.Nickname))
                {
                    context.Keystore.BotInfo = new BotInfo((byte)Math.Clamp(info.Age, 0, byte.MaxValue),
                        (byte)info.Gender, info.Nickname);
                    return;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Warning($"按 UID 获取当前账号昵称失败: {ex.Message}");
            }
        }

        if (needUid)
        {
            try
            {
                var groups = await context.FetchGroups().WaitAsync(TimeSpan.FromSeconds(5), token);
                if (groups.Count > 0)
                {
                    var members = await context.FetchMembers(groups[0].GroupUin).WaitAsync(TimeSpan.FromSeconds(5), token);
                    var selfMember = members.FirstOrDefault(member => member.Uin == context.BotUin);
                    if (selfMember is not null)
                    {
                        if (!string.IsNullOrEmpty(selfMember.Uid))
                            context.Keystore.Uid = selfMember.Uid;
                        if (needName && !string.IsNullOrWhiteSpace(selfMember.Nickname))
                        {
                            context.Keystore.BotInfo = new BotInfo(
                                context.Keystore.BotInfo?.Age ?? 0,
                                context.Keystore.BotInfo?.Gender ?? 0,
                                selfMember.Nickname);
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logger.Warning($"从群成员列表补齐当前账号身份信息失败: {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(context.BotInfo?.Name)) return;

        try
        {
            var info = !string.IsNullOrWhiteSpace(context.Keystore.Uid)
                ? await context.FetchStrangerByUid(context.Keystore.Uid).WaitAsync(TimeSpan.FromSeconds(5), token)
                : await context.FetchStranger(context.BotUin).WaitAsync(TimeSpan.FromSeconds(5), token);
            if (!string.IsNullOrWhiteSpace(info.Nickname))
                context.Keystore.BotInfo = new BotInfo((byte)Math.Clamp(info.Age, 0, byte.MaxValue),
                    (byte)info.Gender, info.Nickname);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Logger.Warning($"获取当前账号昵称失败: {ex.Message}");
        }
    }

    private static async Task ConnectSocketForMacBootstrapAsync(BotContext context, CancellationToken token)
    {
        var prop = typeof(BotContext).GetProperty("SocketContext",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var socket = prop?.GetValue(context) ?? throw new InvalidOperationException("Cannot access SocketContext.");
        var connected = (bool)(socket.GetType().GetProperty("Connected")?.GetValue(socket) ?? false);
        if (connected) return;
        var connectTask = (Task)(socket.GetType().GetMethod("Connect")?.Invoke(socket, null)
            ?? throw new InvalidOperationException("Cannot invoke SocketContext.Connect."));
        await connectTask.WaitAsync(token);
    }

    public async Task<PluginActionResult> ExecuteActionAsync(string actionId,
        CancellationToken cancellationToken = default)
    {
        if (actionId == "quick-login") return await QuickLoginAsync(cancellationToken);
        if (actionId == "clear-login") return await ClearLoginAsync(cancellationToken);
        if (actionId != "qr-login") return new PluginActionResult(false, $"未知 Action: {actionId}");
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (!_started) return new PluginActionResult(false, "请先启动适配器。");
            var config = LoadAdapterConfig(Config);
            if (!config.IsAutoProtocol &&
                (config.EffectiveProtocol.StartsWith("Android", StringComparison.OrdinalIgnoreCase) ||
                 config.EffectiveProtocol.Equals("IPad", StringComparison.OrdinalIgnoreCase) ||
                 config.EffectiveProtocol.Equals("IPhone", StringComparison.OrdinalIgnoreCase) ||
                 config.EffectiveProtocol.Equals("Harmony", StringComparison.OrdinalIgnoreCase)))
                return new PluginActionResult(false, "当前 Lagrange 内核未实现 Android / iPad / iPhone / Harmony 扫码登录，请在 QQ 登录页使用账号密码。");
            var previous = _services.ActiveContext?.Keystore;
            await ClearConnectionAsync();
            await InitializeConnectionAsync(config, true, previous); // Regenerate the device and bypass saved tickets.
            var resolvedProtocol = _services.Context.Config.Protocol;
            if (resolvedProtocol is Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.IPad or Protocols.IPhone or Protocols.Harmony)
            {
                await ClearConnectionAsync();
                return new PluginActionResult(false, $"当前签名服务协议为 {resolvedProtocol}，不支持扫码登录，请在 QQ 登录页使用账号密码。");
            }
            _qrReady = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var qrReady = _qrReady;
            var stopping = _loginCancellation!.Token;

            async Task Run(CancellationToken unused)
            {
                try
                {
                    await LoginAsync(config, true, stopping);
                }
                catch (OperationCanceledException)
                {
                    qrReady.TrySetCanceled(stopping);
                }
                catch (Exception ex)
                {
                    _loginStatus = "failed";
                    _loginError = DescribeLoginFailure(ex, config);
                    _qrImage = null;
                    qrReady.TrySetException(ex);
                    Logger.Error($"Lagrange 登录失败: {_loginError}");
                }
            }

            _loginTask = Lifetime.Run(Run);
            try
            {
                var path = await qrReady.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                return new PluginActionResult(true, "二维码已生成，请使用手机 QQ 扫码。") { Details = path, Title = "扫码登录" };
            }
            catch (TimeoutException)
            {
                return new PluginActionResult(true, "正在获取二维码，请查看日志中的二维码路径。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = _loginError ?? ex.GetBaseException().Message;
            await ClearConnectionAsync();
            _loginStatus = "failed";
            _loginError = error;
            return new PluginActionResult(false, $"扫码登录失败: {error}");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<PluginActionResult> ClearLoginAsync(CancellationToken token)
    {
        await _lifecycle.WaitAsync(token);
        try
        {
            if (Config is null) return new PluginActionResult(false, "适配器配置尚未初始化。");
            var wasOnline = _services.ActiveContext?.IsOnline == true;
            if (_services.ActiveContext is { IsOnline: true } active)
            {
                try
                {
                    await active.Logout().WaitAsync(StopTimeout, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger?.Warning($"退出当前 QQ 账号失败，将继续清除本地登录信息: {ex.Message}");
                }
            }

            await ClearConnectionAsync(StopTimeout);

            var dataDir = LagrangeStorage.ResolveDataDir(Config);
            await _keystoreWrite.WaitAsync(token);
            try
            {
                LagrangeStorage.ClearSession(Config);
                var qrPath = Path.Combine(dataDir, "qrcode.png");
                if (File.Exists(qrPath))
                {
                    try { File.Delete(qrPath); }
                    catch (IOException ex) { Logger?.Warning($"删除二维码缓存失败: {ex.Message}"); }
                }
                _qrImage = null;
                _loginError = null;
                _detectedProtocol = null;
                ClearVerification();
                _loginStatus = "ready";
            }
            finally
            {
                _keystoreWrite.Release();
            }

            var message = wasOnline ? "已退出当前账号并清除保存的登录信息。" : "已清除保存的登录信息。";
            Logger?.Info(message);
            RecordLoginLog("INF", message);
            return new PluginActionResult(true, message);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<PluginActionResult> QuickLoginAsync(CancellationToken token)
    {
        await _lifecycle.WaitAsync(token);
        try
        {
            if (!_started) return new PluginActionResult(false, "请先启动适配器。");
            if (_services.ActiveContext?.IsOnline == true) return new PluginActionResult(true, "当前已经登录。");
            var config = LoadAdapterConfig(Config);
            var saved = LagrangeStorage.ReadSession(Config);
            if (saved is null || !LagrangeConnectionOptions.HasSession(saved))
                return new PluginActionResult(false, "保存的凭据不包含有效会话，请重新扫码登录。");
            if (config.AccountUin != 0 && config.AccountUin != saved.Uin)
                return new PluginActionResult(false, "配置账号与保存的登录账号不一致，请切换账号或重新扫码。");
            await ClearConnectionAsync();
            if (await InitializeConnectionAsync(config, false))
                return new PluginActionResult(false, "保存的会话 GUID 与当前签名设备不一致，请在登录页重新登录。");
            var context = _services.Context;
            LagrangeConnectionOptions.ValidatePlatform(context.Config.Protocol, context.AppInfo);
            _loginStatus = "logging_in";
            var resume = Resume();
            _loginTask = resume;
            await resume.WaitAsync(token);
            return new PluginActionResult(true, $"快速登录成功：{context.BotInfo?.Name} ({context.BotUin})");

            async Task<bool> Resume()
            {
                var success = await context.LoginWithSession(_loginCancellation!.Token);
                if (!success) throw new InvalidOperationException("上次登录凭据已失效，请重新扫码登录。");
                await EnsureBotInfoAsync(context, _loginCancellation!.Token);
                await PersistSessionAsync(context, LagrangeStorage.ResolveDataDir(Config));
                _loginStatus = "online";
                Logger.Success($"快速登录成功 - {context.BotInfo?.Name} ({context.BotUin})");
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var config = CurrentConfigValue;
            var error = DescribeLoginFailure(ex, config);
            await ClearConnectionAsync();
            _loginStatus = "failed";
            _loginError = error;
            return new PluginActionResult(false, $"快速登录失败：{error}");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    public async Task StopAsync()
    {
        try
        {
            if (_loginCancellation is { } cancellation) await cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
        }

        if (!await _lifecycle.WaitAsync(StopTimeout))
        {
            Logger.Warning($"等待适配器生命周期锁超时（{StopTimeout.TotalSeconds:0}s），跳过阻塞清理以便宿主继续退出。");
            _started = false;
            return;
        }
        try
        {
            _started = false;
            await ClearConnectionAsync(StopTimeout);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task ClearConnectionAsync(TimeSpan? loginWaitTimeout = null)
    {
        if (_loginCancellation is { } cancellation) await cancellation.CancelAsync();
        if (_loginTask is not null)
        {
            try
            {
                if (loginWaitTimeout is { } timeout)
                    await _loginTask.WaitAsync(timeout);
                else
                    await _loginTask;
            }
            catch (TimeoutException)
            {
                Logger.Warning($"等待登录任务结束超时（{loginWaitTimeout?.TotalSeconds:0}s），继续清理连接。");
            }
            catch (Exception ex)
            {
                Logger.Warning($"登录任务结束: {ex.Message}");
            }
        }

        _loginTask = null;
        // Retire the context before clearing state so queued events cannot repopulate it.
        var context = _services.ActiveContext;
        _services.ActiveContext = null;
        if (_tokenRelay is { } relay)
        {
            _tokenRelay = null;
            try { await relay.DisposeAsync(); }
            catch (Exception ex) { Logger?.Warning($"释放签名配置 relay 失败: {ex.Message}"); }
        }
        _session = null;
        _eventService.Detach();
        await _keystoreWrite.WaitAsync();
        try
        {
            _qrReady = null;
            _qrImage = null;
            _loginError = null;
            ClearVerification();
            _loginStatus = "ready";
            if (_storageLease is { } lease)
            {
                _storageLease = null;
                await lease.DisposeAsync();
            }
        }
        finally
        {
            _keystoreWrite.Release();
        }

        _services.Clear();
        _services.MusicCardSigner = null;
        _qqFriendApi = null;
        _qqGroupApi = null;
        _qqFileApi = null;
        _qqSystemApi = null;
        _qqMessageApi = null;
        if (context is not null)
        {
            try { await context.DisposeAsync(); }
            catch (Exception ex) { Logger?.Warning($"释放 BotContext 失败: {ex.Message}"); }
        }
        (_signProvider as IDisposable)?.Dispose();
        _signProvider = null;
        _musicCardSigner?.Dispose();
        _musicCardSigner = null;
        _loginCancellation?.Dispose();
        _loginCancellation = null;
    }

    private string ResolveConfigPath(string path) =>
        Path.GetFullPath(path, Path.GetDirectoryName(Path.GetFullPath(Config.ConfigPath))!);

    private void RegisterLifecycleEvents(BotContext context, string dataDir, LagrangeAdapterConfig config)
    {
        context.EventInvoker.RegisterEvent<BotLoginEvent>((_, e) =>
        {
            if (!ReferenceEquals(_services.ActiveContext, context) || e.Success) return;
            _loginError = LagrangeSecrets.Redact($"登录失败 {e.State}: {e.Error?.Tag} {e.Error?.Message}", config);
            RecordLoginLog("ERR", _loginError);
            _qrImage = null;
        });
        context.EventInvoker.RegisterEvent<BotLogEvent>((_, e) =>
        {
            if (e.Level < context.Config.LogLevel) return;
            var detail = LagrangeSecrets.Redact(e.Exception is null ? e.Message : $"{e.Message}\n{e.Exception}", config);
            var text = $"[Lagrange][{e.Tag}] {detail}";
            switch (e.Level)
            {
                case LogLevel.Critical:
                case LogLevel.Error:
                    Logger.Error(text);
                    RecordLoginLog("ERR", text);
                    break;
                case LogLevel.Warning:
                    Logger.Warning(text);
                    RecordLoginLog("WRN", text);
                    break;
                case LogLevel.Information:
                    Logger.Info(text);
                    RecordLoginLog("INF", text);
                    break;
                case LogLevel.Trace:
                case LogLevel.Debug:
                default:
                    Logger.Log(text);
                    RecordLoginLog("DBG", text);
                    break;
            }
        });

        context.EventInvoker.RegisterEvent<BotQrCodeEvent>(async (_, e) =>
        {
            await _keystoreWrite.WaitAsync();
            try
            {
                if (!ReferenceEquals(_services.ActiveContext, context) || context.IsOnline) return;
                var pngPath = Path.Combine(dataDir, "qrcode.png");
                await File.WriteAllBytesAsync(pngPath, e.Image);
                _qrImage = [.. e.Image];
                _loginError = null;
                _loginStatus = "waiting_scan";
                _qrReady?.TrySetResult(pngPath);
                if (CurrentConfigValue.ConsoleQrCode)
                {
                    try
                    {
                        Logger.Info("请使用手机 QQ 扫描下方二维码：\n" + LagrangeConsoleQrCode.Render(e.Url));
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"控制台二维码输出失败: {ex.Message}，请使用 PNG 或登录页面。");
                    }
                }

                Logger.Warning($"请扫码登录 QQ。二维码已保存: {pngPath}");
                Logger.Warning($"或使用链接生成二维码: {e.Url}");
            }
            finally
            {
                _keystoreWrite.Release();
            }
        });

        context.EventInvoker.RegisterEvent<BotQrCodeQueryEvent>((_, e) =>
        {
            if (!ReferenceEquals(_services.ActiveContext, context)) return;
            switch (e.State)
            {
                case BotQrCodeQueryEvent.TransEmpState.Confirmed:
                    _loginStatus = "logging_in";
                    break;
                case BotQrCodeQueryEvent.TransEmpState.WaitingForScan:
                    _loginStatus = "waiting_scan";
                    break;
                case BotQrCodeQueryEvent.TransEmpState.Canceled:
                case BotQrCodeQueryEvent.TransEmpState.Invalid:
                    _loginStatus = "failed";
                    _qrImage = null;
                    _loginError = "二维码已取消或失效，请重新获取二维码。";
                    break;
                default:
                    break;
                case BotQrCodeQueryEvent.TransEmpState.WaitingForConfirm:
                    _loginStatus = "waiting_confirm";
                    Logger.Info("二维码已扫描,等待手机确认...");
                    break;
                case BotQrCodeQueryEvent.TransEmpState.CodeExpired:
                    _loginStatus = "expired";
                    _qrImage = null;
                    _loginError = "二维码已过期，请重新获取二维码。";
                    Logger.Warning("二维码已过期,请重新执行扫码登录 Action。");
                    break;
            }
        });

        context.EventInvoker.RegisterEvent<BotCaptchaEvent>((_, e) =>
        {
            SetVerification(context, "captcha", e.CaptchaUrl);
            Logger.Warning("登录需要滑块验证，请在登录页面查看验证地址并提交结果。");
        });
        context.EventInvoker.RegisterEvent<BotSMSEvent>((_, e) =>
        {
            SetVerification(context, "sms", e.Url, e.Phone);
            Logger.Warning("登录需要短信验证，请在登录页面提交验证码。");
        });

        context.EventInvoker.RegisterEvent<BotNewDeviceVerifyEvent>((_, e) =>
        {
            SetVerification(context, "device", e.Url);
            Logger.Warning("登录需要新设备验证，请在登录页面查看验证地址。");
        });
        context.EventInvoker.RegisterEvent<BotOfflineEvent>((_, _) =>
        {
            if (!ReferenceEquals(_services.ActiveContext, context)) return;
            ClearVerification();
            _loginStatus = "offline";
            _qrImage = null;
        });

        context.EventInvoker.RegisterEvent<BotRefreshKeystoreEvent>(async (_, e) =>
        {
            await _keystoreWrite.WaitAsync();
            try
            {
                if (!ReferenceEquals(_services.ActiveContext, context)) return;
                LagrangeStorage.SaveSession(Config, e.Keystore);
            }
            finally
            {
                _keystoreWrite.Release();
            }
        });

        context.EventInvoker.RegisterEvent<BotOnlineEvent>(async (_, e) =>
        {
            await PersistSessionAsync(context, dataDir);
            if (!ReferenceEquals(_services.ActiveContext, context)) return;
            _loginStatus = "online";
            _loginError = null;
            Logger.Success($"Lagrange 已上线({e.Reason})。");
        });
    }

    private async Task PersistSessionAsync(BotContext context, string dataDir)
    {
        await _keystoreWrite.WaitAsync();
        try
        {
            if (!ReferenceEquals(_services.ActiveContext, context)) return;
            LagrangeStorage.SaveSession(Config, context.Keystore);
            _qrImage = null;
            ClearVerification();
            var qrFile = Path.Combine(dataDir, "qrcode.png");
            try
            {
                File.Delete(qrFile);
            }
            catch (IOException)
            {
                Logger.Warning("登录已成功，但二维码文件删除失败，请检查文件占用。");
            }
            catch (UnauthorizedAccessException)
            {
                Logger.Warning("登录已成功，但无权删除二维码文件。");
            }
        }
        finally
        {
            _keystoreWrite.Release();
        }
    }
}

[ConfigModel]
public sealed class LagrangeAdapterConfig
{
    private const uint HighwayChunkSize = 1024 * 1024;

    /// <summary>启动后自动恢复会话或登录；false 时由 Action 触发扫码。</summary>
    [ConfigField("启动后恢复会话或登录；关闭时通过登录页面手动扫码或输入账号密码。", Label = "自动登录", Group = "login", GroupLabel = "登录",
        GroupOrder = 10, Order = 10)]
    public bool AutoLogin { get; set; } = false;

    [ConfigField("选择「自动获取」会自动从签名服务 /appinfo 拉取版本并识别平台；选择内置版本会自动设置平台和 AppInfo；自定义时使用下面的平台、内联/文件或远端 AppInfo。", Label = "协议版本", Group = "protocol", GroupLabel = "协议与 AppInfo", GroupOrder = 20, Order = 5, Type = "select",
        Options = ["自动获取", "Mac 7.0.3-54395", "Mac 7.0.5-55173", "Mac 7.0.6-55723", "Linux 3.2.36-55173", "Linux 3.2.36-55723", "AndroidPad 9.3.80-16750", "iPad 9.3.86", "iPad 9.5.0", "iPhone 9.5.0", "Harmony 9.2.71", "自定义"])]
    public string AppInfoPreset { get; set; } = "自动获取";

    internal bool IsAutoProtocol => AppInfoPreset == LagrangeAppInfoPresets.AutoPreset;

    internal string EffectiveProtocol => LagrangeAppInfoPresets.Protocol(AppInfoPreset) ?? Protocol;

    /// <summary>覆盖当前协议内置 AppInfo 的字段，可只提供需要修改的字段。</summary>
    [ConfigField("JSON 格式的局部覆盖值；与 AppInfo 文件路径二选一。留空使用平台默认值。", Label = "内联 AppInfo", Group = "protocol",
        GroupLabel = "协议与 AppInfo", GroupOrder = 20, Order = 20, Type = "textarea",
        Placeholder = "{\"CurrentVersion\":\"...\"}")]
    public string? AppInfo { get; set; } = "";

    /// <summary>AppInfo JSON 文件路径，相对于适配器配置目录。与 AppInfo 互斥。</summary>
    [ConfigField("相对适配器配置目录解析，例如 appinfo.example.json。JSON 可只填写需要覆盖的字段。", Label = "AppInfo 文件路径", Group = "protocol",
        GroupLabel = "协议与 AppInfo", GroupOrder = 20, Order = 30, Placeholder = "appinfo.example.json")]
    public string? AppInfoPath { get; set; } = "";

    /// <summary>签名基础地址；根据 PC / Android / iPad / Harmony 协议自动选择对应接口。</summary>
    [ConfigField("PC 追加 /api/sign/sec-sign；Android 追加 /sign、/energy、/get_tlv553；iPad 追加 /sign、/energy、/attach；Harmony 默认仅调用 /sign。路径 Token 地址可直接填写，SignToken 留空。", Label = "签名服务地址", Group = "sign", GroupLabel = "签名服务",
        GroupOrder = 30, Order = 20, Placeholder = "http://127.0.0.1:8080")]
    public string? SignServer { get; set; } = "";

    [ConfigField("从同一签名地址的 /appinfo 获取版本资料；与内联 AppInfo、AppInfo 文件互斥。", Label = "获取签名服务 AppInfo", Group = "protocol",
        GroupLabel = "协议与 AppInfo", GroupOrder = 20, Order = 15)]
    public bool FetchAppInfo { get; set; } = false;

    /// <summary>签名请求的 Bearer Token，留空不发送 Authorization。</summary>
    [ConfigField("以 Authorization: Bearer 发送。需要同时填写签名服务地址。", Label = "签名服务 Token", Group = "sign", GroupLabel = "签名服务",
        GroupOrder = 30, Order = 30, Type = "password")]
    public string SignToken { get; set; } = "";

    /// <summary>签名服务 HTTP(S) 代理地址，留空使用系统代理设置。</summary>
    [ConfigField("签名请求使用的 HTTP(S) 代理；留空使用系统代理设置。", Label = "签名服务代理", Group = "sign", GroupLabel = "签名服务",
        GroupOrder = 30, Order = 40, Placeholder = "http://127.0.0.1:7890")]
    public string SignProxyUrl { get; set; } = "";

    [ConfigField("自定义签名服务的请求超时，单位秒。", Label = "签名请求超时", Group = "sign", GroupLabel = "签名服务", GroupOrder = 30,
        Order = 50, Min = 1, Max = 600)]
    public int SignTimeoutSeconds { get; set; } = 30;

    /// <summary>开启后输出每次签名请求的接口、请求体、状态码、耗时与返回体（自动隐藏 Token 与密码）。</summary>
    [ConfigField("开启后输出每次签名服务的请求与返回内容（自动隐藏 Token 与密码），排查签名问题时开启。", Label = "打印签名请求日志", Group = "sign",
        GroupLabel = "签名服务", GroupOrder = 30, Order = 55)]
    public bool LogSignTraffic { get; set; } = false;

    /// <summary>音卡签名服务地址；发送未签名的 QQ 音乐卡片时自动调用签名。</summary>
    [ConfigField("发送未签名的音乐卡片时自动调用此地址签卡（例如 SignAuther 的 /music/sign 或 /music/<Token>）；留空则原样发送。", Label = "音卡签名地址", Group = "sign", GroupLabel = "签名服务",
        GroupOrder = 30, Order = 60, Placeholder = "http://127.0.0.1:18103/music/sign")]
    public string? MusicSignServer { get; set; } = "";

    /// <summary>音卡签名服务的 Bearer Token；若与签名服务同源且留空则自动复用 SignToken。</summary>
    [ConfigField("以 Authorization: Bearer 发送；若与签名服务同源且留空则自动复用签名服务 Token。路径 Token 地址请留空。", Label = "音卡签名 Token", Group = "sign", GroupLabel = "签名服务",
        GroupOrder = 30, Order = 70, Type = "password")]
    public string MusicSignToken { get; set; } = "";

    [ConfigField("连接中断后由上游协议库自动重新连接。", Label = "断线自动重连", Group = "network", GroupLabel = "连接与日志", GroupOrder = 40,
        Order = 20)]
    public bool AutoReconnect { get; set; } = true;

    [ConfigField("在会话到期前自动刷新登录票据。", Label = "自动刷新登录凭据", Group = "network", GroupLabel = "连接与日志", GroupOrder = 40,
        Order = 10)]
    public bool AutoReLogin { get; set; } = true;

    [ConfigField("仅在当前网络支持 IPv6 时开启。", Label = "使用 IPv6", Group = "network", GroupLabel = "连接与日志", GroupOrder = 40,
        Order = 30)]
    public bool UseIpv6Network { get; set; } = false;

    [ConfigField("查询较优的腾讯接入服务器；关闭时使用上游内置地址。", Label = "自动选择服务器", Group = "network", GroupLabel = "连接与日志",
        GroupOrder = 40, Order = 40)]
    public bool GetOptimumServer { get; set; } = true;

    [ConfigField("低于所选等级的协议日志不输出；排查问题时可选择 Debug 或 Trace。", Label = "协议日志等级", Group = "network", GroupLabel = "连接与日志",
        GroupOrder = 40, Order = 50, Type = "select",
        Options = ["Trace", "Debug", "Information", "Warning", "Error", "Critical"])]
    public string LogLevel { get; set; } = "Information";

    /// <summary>是否向宿主上报机器人自身发送的消息事件；默认关闭，避免插件重复响应自身消息。</summary>
    [ConfigField("开启后向宿主上报机器人自身发送的消息事件；默认关闭，避免插件重复响应自身消息。", Label = "上报自身消息", Group = "event",
        GroupLabel = "消息与事件", GroupOrder = 45, Order = 10)]
    public bool ReportSelfMessage { get; set; } = false;

    [ConfigField("媒体上传并发数；上传不稳定时可改为 1。", Label = "上传并发数", Group = "upload", GroupLabel = "媒体上传", GroupOrder = 50,
        Order = 20, Min = 1)]
    public uint HighwayConcurrent { get; set; } = 4;

    [ConfigField("可在扩展页「上传链路」排序并测速，可用 auto、highway、http512、parallel、tcp、flash、quic。", Label = "上传方式", Group = "upload", Order = 30)]
    public string MediaUploadMode { get; set; } = "auto";

    internal long AccountUin
    {
        get
        {
            var value = Uin.Trim();
            if (value.Length == 0) return 0;
            if (value.Length > 19 || value.Any(c => !char.IsAsciiDigit(c)) || !long.TryParse(value, out var uin))
                throw new ArgumentException("QQ 账号只能填写有效的数字账号。");
            return uin;
        }
    }

    public void Validate() => Validate(requireSignServer: true);

    internal void Validate(bool requireSignServer)
    {
        _ = AccountUin;
        if (DeviceName.Length > 64 || DeviceName.Any(char.IsControl))
            throw new ArgumentException("设备名称最多 64 个字符，不能包含控制字符。");
        if (!IsAutoProtocol &&
            (!Enum.TryParse<Protocols>(EffectiveProtocol, true, out var protocol) ||
             !BotAppInfo.ProtocolToAppInfo.ContainsKey(protocol)))
            throw new ArgumentException($"未知协议: {Protocol}");
        if (!Enum.TryParse<LogLevel>(LogLevel, true, out var level) || !Enum.IsDefined(level))
            throw new ArgumentException($"未知日志等级: {LogLevel}");
        if (SignTimeoutSeconds is <= 0 or > 600) throw new ArgumentOutOfRangeException(nameof(SignTimeoutSeconds));
        _ = MediaUploadRoutes.Parse(MediaUploadMode);
        if (HighwayConcurrent == 0) throw new ArgumentOutOfRangeException(nameof(HighwayConcurrent));
        if (!IsAutoProtocol)
        {
            var resolvedProto = Enum.Parse<Protocols>(EffectiveProtocol, true);
            if (resolvedProto == Protocols.AndroidWatch)
                throw new ArgumentException("当前 Lagrange 内核未实现 AndroidWatch 登录，请选择 AndroidPhone 或 AndroidPad。");
            if (requireSignServer && resolvedProto is Protocols.AndroidPhone or Protocols.AndroidPad or Protocols.IPad or Protocols.IPhone or Protocols.Harmony && string.IsNullOrWhiteSpace(SignServer))
                throw new ArgumentException($"{resolvedProto} 协议需要填写与 AppInfo 对应的签名服务地址。");
        }
        else
        {
            if (requireSignServer && string.IsNullOrWhiteSpace(SignServer))
                throw new ArgumentException("协议版本为「自动获取」时必须填写签名服务地址。");
            if (!string.IsNullOrWhiteSpace(AppInfo) || !string.IsNullOrWhiteSpace(AppInfoPath))
                throw new ArgumentException("协议版本为「自动获取」时不能同时指定内联 AppInfo 或 AppInfo 文件路径。");
        }
        if (FetchAppInfo && ((requireSignServer && string.IsNullOrWhiteSpace(SignServer)) || !string.IsNullOrWhiteSpace(AppInfo) || !string.IsNullOrWhiteSpace(AppInfoPath)))
            throw new ArgumentException("FetchAppInfo 需要 SignServer，且不能同时指定 AppInfo 或 AppInfoPath。");
        if (AppInfoPreset == "自定义" && !string.IsNullOrWhiteSpace(AppInfo) && !string.IsNullOrWhiteSpace(AppInfoPath))
            throw new ArgumentException("AppInfo 与 AppInfoPath 只能设置一个。");
        foreach (var address in new[] { SignServer, SignProxyUrl, MusicSignServer }.Where(x => !string.IsNullOrWhiteSpace(x)))
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                throw new ArgumentException("签名服务和代理必须为完整 HTTP(S) 地址。");
        if (!string.IsNullOrWhiteSpace(SignToken) && Uri.TryCreate(SignServer, UriKind.Absolute, out var signUri) &&
            signUri.Segments.Any(x => Uri.UnescapeDataString(x).StartsWith("ss_", StringComparison.Ordinal)))
            throw new ArgumentException("路径 Token 和 SignToken 不能同时设置。");
        if (!string.IsNullOrWhiteSpace(MusicSignToken) && Uri.TryCreate(MusicSignServer, UriKind.Absolute, out var musicUri) &&
            musicUri.Segments.Any(x => Uri.UnescapeDataString(x).StartsWith("ss_", StringComparison.Ordinal)))
            throw new ArgumentException("音卡路径 Token 和 MusicSignToken 不能同时设置。");
        if (string.IsNullOrWhiteSpace(MusicSignServer) && !string.IsNullOrWhiteSpace(MusicSignToken))
            throw new ArgumentException("设置音卡签名 Token 前，请先填写音卡签名地址。");
        if (requireSignServer && string.IsNullOrWhiteSpace(SignServer) &&
            (!string.IsNullOrWhiteSpace(SignToken) || !string.IsNullOrWhiteSpace(SignProxyUrl)))
            throw new ArgumentException("设置签名 Token 或代理前，请先填写 SignServer。");
    }

    internal bool RequiresNewConnection(LagrangeAdapterConfig old) =>
        AccountUin != old.AccountUin || DeviceName != old.DeviceName ||
        EffectiveProtocol != old.EffectiveProtocol || AppInfoPreset != old.AppInfoPreset ||
        AppInfo != old.AppInfo || AppInfoPath != old.AppInfoPath || FetchAppInfo != old.FetchAppInfo ||
        SignServer != old.SignServer || SignToken != old.SignToken || SignProxyUrl != old.SignProxyUrl ||
        SignTimeoutSeconds != old.SignTimeoutSeconds || TokenRelayEnabled != old.TokenRelayEnabled ||
        MusicSignServer != old.MusicSignServer || MusicSignToken != old.MusicSignToken ||
        UseIpv6Network != old.UseIpv6Network || GetOptimumServer != old.GetOptimumServer ||
        HighwayConcurrent != old.HighwayConcurrent;

    internal BotConfig CreateBotConfig(Protocols protocol) => new()
    {
        Protocol = protocol,
        AutoReconnect = AutoReconnect,
        AutoReLogin = AutoReLogin,
        UseIPv6Network = UseIpv6Network,
        GetOptimumServer = GetOptimumServer,
        LogLevel = Enum.Parse<LogLevel>(LogLevel, true),
        MediaUploadMode = MediaUploadMode,
        HighwayChunkSize = HighwayChunkSize,
        HighwayConcurrent = HighwayConcurrent
    };

    /// <summary>默认预填的 QQ 账号；密码仅在 QQ 登录页输入，不写入配置。</summary>
    [ConfigField("默认预填的 QQ 号与会话账号检查；密码仅在 QQ 登录页输入，不写入配置。", Label = "QQ 账号", Group = "login", GroupLabel = "登录", GroupOrder = 10,
        Order = 20, Type = "string", Placeholder = "请输入 QQ 账号")]
    public string Uin { get; set; } = "";

    [ConfigField("获取登录二维码时，在宿主控制台输出可扫描的字符二维码；页面和 PNG 文件仍正常提供。终端需使用等宽字体并有足够宽度。", Label = "控制台显示二维码", Group = "login",
        GroupLabel = "登录", GroupOrder = 10, Order = 36)]
    public bool ConsoleQrCode { get; set; } = true;

    [ConfigField("启动和恢复会话时使用；留空自动生成 Shiro- 加随机 4–8 位数字。重新扫码或手动登录会生成全新随机设备名称和设备资料。", Label = "设备名称", Group = "login",
        GroupLabel = "登录", GroupOrder = 10, Order = 35, Placeholder = "Shiro-123456")]
    public string DeviceName { get; set; } = "";

    [ConfigField("默认开启；Mac、Android、iPad、Harmony 协议使用现有签名地址和 Token，主动连接 SSE 并回传签名配置任务结果。无需公网端口；不支持的服务保持普通签名。", Label = "签名配置 relay", Group = "protocol", Order = 60)]
    public bool TokenRelayEnabled { get; set; } = true;

    /// <summary>仅本次登录在内存中使用的密码，不写入配置文件，也不暴露在配置页面。</summary>
    internal string? RuntimePassword { get; set; }

    /// <summary>协议: Linux / Windows / MacOs / AndroidPhone / AndroidPad / AndroidWatch / IPad / IPhone / Harmony。默认 Linux。</summary>
    [ConfigField("选择与签名服务和 AppInfo 对应的平台。", Label = "客户端平台", Group = "protocol", GroupLabel = "协议与 AppInfo",
        GroupOrder = 20, Order = 10, Type = "select",
        Options = ["Linux", "Windows", "MacOs", "AndroidPhone", "AndroidPad", "IPad", "IPhone", "Harmony"])]
    public string Protocol { get; set; } = "Linux";
}
