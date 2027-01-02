using System.Reflection;
using ContractChecks;
using ShiroBot.LagrangeAdapter;

if (args is ["--mac-backend"])
{
    await MacBackendChecks.RunAsync();
    return;
}
if (args is ["--auto-protocol"])
{
    await AutoProtocolAndClearLoginChecks.RunAsync();
    return;
}
if (args is ["--mac-backend-live", var macConfig, var macOutput])
{
    await MacBackendChecks.LiveAsync(macConfig, macOutput);
    return;
}

if (args is ["--video-media"])
{
    await VideoMediaChecks.Run();
    return;
}

if (args is ["--qr-login"])
{
    await QrLoginChecks.Run();
    return;
}

if (args is ["--raw-message"])
{
    await RawMessageChecks.RunAsync();
    return;
}

if (args is ["--nested-forwards"])
{
    await NestedForwardChecks.RunAsync();
    return;
}

if (args is ["--sign-diagnostics"])
{
    await SignDiagnosticsChecks.RunAsync();
    return;
}

if (args is ["--ipad-login"])
{
    await IpadLoginChecks.Run(typeof(LagrangeAdapter).Assembly);
    return;
}

if (args is ["--harmony-login"])
{
    await HarmonyLoginChecks.Run(typeof(LagrangeAdapter).Assembly);
    return;
}

if (args is ["--web-cookies"])
{
    await WebTicketChecks.Run();
    await MusicCookieChecks.Run();
    return;
}

if (args is ["--audit-models", var modelPath])
{
    var types = typeof(ShiroBot.Model.QQ.QGroup).Assembly.GetTypes().Where(t =>
        t.Name.StartsWith("QPeer") || t.Name.StartsWith("QGroup") || t.Name.StartsWith("QFriend") || t.Name == "QEventKinds" || t.Name == "QMutedMember").ToList();
    types.Add(typeof(ShiroBot.SDK.Models.EmojiSegment));
    types.Add(typeof(ShiroBot.SDK.Models.FileSegment));
    File.WriteAllText(modelPath, System.Text.Json.JsonSerializer.Serialize(types.Select(t => new { name = t.FullName,
        properties = t.GetProperties().Select(p => new { name = p.Name, type = p.PropertyType.ToString() }), fields=t.GetFields().Select(f=> new {name=f.Name,value=f.IsLiteral?f.GetRawConstantValue()?.ToString():null}),
        constructors = t.GetConstructors().Select(c => c.ToString()), methods = t.GetMethods().Where(m => !m.IsSpecialName).Select(m => m.ToString()) }),
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); return;
}

if (args is ["--audit-capabilities", var auditPath])
{
    var rows = new List<object>();
    foreach (var implementation in typeof(LagrangeAdapter).Assembly.GetTypes().Where(t =>
                 t.Namespace == "ShiroBot.LagrangeAdapter.Services" && !t.IsAbstract))
    foreach (var contract in implementation.GetInterfaces().Where(t => t.Namespace == "ShiroBot.Model.QQ"))
    {
        var map = implementation.GetInterfaceMap(contract);
        for (var i = 0; i < map.InterfaceMethods.Length; i++)
        {
            var method = map.InterfaceMethods[i];
            rows.Add(new { contract = contract.Name, implementation = implementation.Name, method = method.Name,
                returns = method.ReturnType.ToString(), parameters = method.GetParameters().Select(p =>
                    new { name = p.Name, type = p.ParameterType.ToString(), optional = p.IsOptional }),
                inheritedDefault = map.TargetMethods[i].DeclaringType?.IsInterface == true });
        }
    }
    File.WriteAllText(auditPath, System.Text.Json.JsonSerializer.Serialize(rows,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

if (args is ["--export-appinfo", var output])
{
    File.WriteAllText(output, System.Text.Json.JsonSerializer.Serialize(
        Lagrange.Core.Common.BotAppInfo.ProtocolToAppInfo[Lagrange.Core.Common.Protocols.Linux],
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

foreach (var (preset, protocol, qua, appId, subId) in new[] {
    ("Mac 7.0.3-54395", Lagrange.Core.Common.Protocols.MacOs, "V1_MAC_NQ_7.0.3_54395_GW_B", 1600001602L, 537403747L),
    ("Mac 7.0.5-55173", Lagrange.Core.Common.Protocols.MacOs, "V1_MAC_NQ_7.0.5_55173_GW_B", 1600001602L, 537404830L),
    ("Mac 7.0.6-55723", Lagrange.Core.Common.Protocols.MacOs, "V1_MAC_NQ_7.0.6_55723_GW_B", 1600001602L, 537410832L),
    ("Linux 3.2.36-55173", Lagrange.Core.Common.Protocols.Linux, "V1_LNX_NQ_3.2.36_55173_GW_B", 1600001615L, 537404088L),
    ("Linux 3.2.36-55723", Lagrange.Core.Common.Protocols.Linux, "V1_LNX_NQ_3.2.36_55723_GW_B", 1600001615L, 537410844L),
    ("AndroidPad 9.3.80-16750", Lagrange.Core.Common.Protocols.AndroidPad, "V1_AND_SQ_9.3.80_16750_YYB_D", 16L, 537400153L),
    ("iPad 9.3.86", Lagrange.Core.Common.Protocols.IPad, "V1_IPH_SQ_9.3.86_1_APP_A", 16L, 537401682L),
    ("iPad 9.5.0", Lagrange.Core.Common.Protocols.IPad, "V1_IPH_SQ_9.5.0_1_APP_A", 16L, 537412130L),
    ("iPhone 9.5.0", Lagrange.Core.Common.Protocols.IPhone, "V1_IPH_SQ_9.5.0_1_APP_A", 16L, 537412119L),
    ("Harmony 9.2.71", Lagrange.Core.Common.Protocols.Harmony, "", 16L, 537390531L)
})
{
    var config = new LagrangeAdapterConfig { AppInfoPreset = preset, Protocol = "Linux", SignServer = "https://sign.example.test/" };
    config.Validate();
    if (config.EffectiveProtocol != protocol.ToString()) throw new Exception("Preset did not select platform.");
    var info = LagrangeConnectionOptions.ResolveAppInfo(protocol, LagrangeAppInfoPresets.Get(preset));
    LagrangeConnectionOptions.ValidatePlatform(protocol, info);
    if (info.Qua != qua || info.AppId != appId || info.SubAppId != subId) throw new Exception("Embedded preset identity mismatch.");
    var modified = LagrangeAppInfoPresets.Get(preset)!; modified["Qua"] = "modified";
    if (LagrangeAppInfoPresets.Get(preset)!["Qua"]!.GetValue<string>() != qua) throw new Exception("Preset shared mutable state.");
}
Console.WriteLine("Embedded Mac/Android preset versions, platform, AppIDs and isolation checks passed.");

var assembly = typeof(LagrangeAdapter).Assembly;
await AutoProtocolAndClearLoginChecks.RunAsync();
await MacBackendChecks.RunAsync();
await ParityChecks.Run();
await QqModelChecks.Run();
await RawMessageChecks.RunAsync();
await TokenRelayChecks.Run();
await UploadDashboardChecks.Run();
await HighwayUploadChecks.Run();
await VideoMediaChecks.Run();
await WebTicketChecks.Run();
await MusicCookieChecks.Run();
await MusicCardSignChecks.Run();
var adapterMetadata = typeof(LagrangeAdapter).GetCustomAttribute<ShiroBot.SDK.Core.BotAdapterAttribute>()!;
var releaseVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
if (adapterMetadata.Id != "lagrange" || string.IsNullOrWhiteSpace(releaseVersion) || adapterMetadata.Version != releaseVersion ||
    adapterMetadata.Author != "ShirokaProject" ||
    adapterMetadata.GithubRepo != "ShirokaProject/ShiroBot.LagrangeAdapter" ||
    adapterMetadata.Protocol != "lagrange-v2" || !adapterMetadata.IsSingleFile)
    throw new Exception("Release adapter metadata is incomplete or inconsistent.");
List<string> failures = [..
    from type in assembly.GetTypes()
    where type.Namespace == "ShiroBot.LagrangeAdapter.Services"
    let methods = type.GetInterfaces().SelectMany(i => i.GetMethods()).ToArray()
    from method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
    where !method.IsSpecialName && method.Name.EndsWith("Async")
    where !methods.Any(m => m.Name == method.Name && m.ReturnType == method.ReturnType &&
                            m.GetParameters().Select(p => p.ParameterType)
                                .SequenceEqual(method.GetParameters().Select(p => p.ParameterType)))
    select $"{type.Name}.{method}"];
if (failures.Count > 0) throw new Exception("Methods do not implement SDK contracts:\n" + string.Join("\n", failures));
Console.WriteLine("All service methods match SDK contracts.");

var adapter = new LagrangeAdapter();
if (adapter.Message is null || adapter.Channel is null || adapter.User is null || adapter.Event is null)
    throw new Exception("Services must be available before startup.");
await adapter.StopAsync();
await adapter.StopAsync();
using var cancellation = new CancellationTokenSource();
cancellation.Cancel();
var canceledToken = cancellation.Token;
try
{
    await adapter.User.GetSelfAsync(canceledToken);
    throw new Exception("Canceled calls must stop before accessing the connection.");
}
catch (OperationCanceledException)
{
}

var sessionType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeSession")!;
var session = new LagrangeSession();
var cache = sessionType.GetMethod("CacheMessage")!;
var find = sessionType.GetMethod("FindMessage")!;
var first = Lagrange.Core.Message.BotMessage.CreateCustomGroup(100, 1, "one", DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    []);
var second =
    Lagrange.Core.Message.BotMessage.CreateCustomGroup(200, 2, "two", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
first.Sequence = second.Sequence = 42;
cache.Invoke(session, [first]);
cache.Invoke(session, [second]);
if (!ReferenceEquals(find.Invoke(session, [42UL, 100L, true]), first) ||
    !ReferenceEquals(find.Invoke(session, [42UL, 200L, true]), second))
    throw new Exception("Message sequences from different groups must not collide.");
var mapped = LagrangeMapper.ToMessageEvent(first, "123");
if (mapped.SelfId != "123" || mapped.Channel.Id != "100" || mapped.MessageId != "42")
    throw new Exception("Message identity mapping is incorrect.");
Console.WriteLine("Lifecycle, cancellation, message cache isolation and mapping checks passed.");

var eventServiceType = assembly.GetType("ShiroBot.LagrangeAdapter.Services.LagrangeEventService")!;
var events = (ShiroBot.SDK.Adapter.IEventService)Activator.CreateInstance(eventServiceType, nonPublic: true)!;
var received = 0;
events.EventReceived += async _ =>
{
    await Task.Delay(10);
    Interlocked.Increment(ref received);
};
events.EventReceived += _ =>
{
    Interlocked.Increment(ref received);
    return Task.CompletedTask;
};
await (Task)eventServiceType.GetMethod("PublishAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
    .Invoke(events, [mapped])!;
if (received != 2) throw new Exception("All asynchronous event subscribers must be awaited.");

// Self-message reporting toggle: default false suppresses self MessageEvent while still caching and notifying MessagePushed.
var selfConfig = new LagrangeAdapterConfig();
if (selfConfig.ReportSelfMessage)
    throw new Exception("ReportSelfMessage must default to false.");
var reportSelfProp = typeof(LagrangeAdapterConfig).GetProperty(nameof(LagrangeAdapterConfig.ReportSelfMessage))!;
if (reportSelfProp.GetCustomAttribute<ShiroBot.SDK.Config.ConfigFieldAttribute>()?.Label != "上报自身消息")
    throw new Exception("ReportSelfMessage dashboard label mismatch.");
using (var liveBot = Lagrange.Core.Common.Interface.BotFactory.Create(new Lagrange.Core.Common.BotConfig()))
{
    var live = new LagrangeAdapter { Config = new StoredConfigContext("unused.toml") };
    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
    var liveSession = (LagrangeSession)typeof(LagrangeAdapter).GetField("_services", fields)!.GetValue(live)!;
    liveSession.ActiveContext = liveBot;
    typeof(LagrangeAdapter).GetField("_started", fields)!.SetValue(live, true);
    ShiroBot.SDK.Config.IConfigurableAdapter configurable = live;
    var updated = new LagrangeAdapterConfig
    {
        LogLevel = "Debug", LogSignTraffic = true, ReportSelfMessage = true,
        ConsoleQrCode = false, AutoReconnect = false, AutoReLogin = false, AutoLogin = true
    };
    await configurable.ApplyConfigAsync(updated);
    if (configurable.ApplyMode != ShiroBot.SDK.Config.ConfigApplyMode.Live ||
        liveSession.ActiveContext != liveBot || liveBot.Config.LogLevel.ToString() != "Debug" ||
        liveBot.Config.AutoReconnect || liveBot.Config.AutoReLogin || live.CurrentConfigValue != updated ||
        !((ShiroBot.LagrangeAdapter.Services.LagrangeEventService)live.Event).ReportSelfMessage)
        throw new Exception("Live settings must update the running session in place.");
    await configurable.ApplyConfigAsync(selfConfig);
    if (liveSession.ActiveContext != liveBot || !liveBot.Config.AutoReconnect ||
        ((ShiroBot.LagrangeAdapter.Services.LagrangeEventService)live.Event).ReportSelfMessage)
        throw new Exception("Reverting live settings must preserve the session.");
    if (!new LagrangeAdapterConfig { SignToken = "changed" }.RequiresNewConnection(selfConfig) ||
        !new LagrangeAdapterConfig { HighwayConcurrent = 8 }.RequiresNewConnection(selfConfig) ||
        !new LagrangeAdapterConfig { Uin = "12345" }.RequiresNewConnection(selfConfig))
        throw new Exception("Connection settings must trigger a rebuild.");
}
var selfBotKeystore = Lagrange.Core.Common.BotKeystore.CreateEmpty();
selfBotKeystore.Uin = 10001;
using (var selfBot = Lagrange.Core.Common.Interface.BotFactory.Create(new Lagrange.Core.Common.BotConfig(), selfBotKeystore))
{
    var selfSession = new LagrangeSession { ActiveContext = selfBot };
    var pushedCount = 0;
    selfSession.MessagePushed += _ => pushedCount++;
    var selfEvents = (ShiroBot.SDK.Adapter.IEventService)Activator.CreateInstance(eventServiceType, nonPublic: true)!;
    eventServiceType.GetMethod("Attach")!.Invoke(selfEvents, [selfSession]);
    var publishedEvents = new List<ShiroBot.SDK.Models.BotEvent>();
    selfEvents.EventReceived += ev => { publishedEvents.Add(ev); return Task.CompletedTask; };
    var onMessage = eventServiceType.GetMethod("OnMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    var reportSelfSetter = eventServiceType.GetProperty("ReportSelfMessage", BindingFlags.NonPublic | BindingFlags.Instance)!;

    var selfGroupMsg = Lagrange.Core.Message.BotMessage.CreateCustomGroup(500, 10001, "bot", 1700000000, []);
    selfGroupMsg.Sequence = 101;
    var otherGroupMsg = Lagrange.Core.Message.BotMessage.CreateCustomGroup(500, 20002, "user", 1700000001, []);
    otherGroupMsg.Sequence = 102;
    var selfFriendMsg = Lagrange.Core.Message.BotMessage.CreateCustomFriend(10001, "bot", 20002, "user", 1700000002, []);
    selfFriendMsg.Sequence = 103;
    var otherFriendMsg = Lagrange.Core.Message.BotMessage.CreateCustomFriend(20002, "user", 10001, "bot", 1700000003, []);
    otherFriendMsg.Sequence = 104;

    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(selfGroupMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(selfFriendMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(otherGroupMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(otherFriendMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    if (pushedCount != 4 || selfSession.FindMessage(101, 500, true) is null || selfSession.FindMessage(103, 20002, false) is null)
        throw new Exception("Suppressed self messages must still be cached and trigger MessagePushed.");
    if (publishedEvents.Count != 2 || publishedEvents.OfType<ShiroBot.SDK.Models.MessageEvent>().Any(x => x.Sender.Id == "10001"))
        throw new Exception("Self messages must not be published when ReportSelfMessage is false.");

    reportSelfSetter.SetValue(selfEvents, true);
    publishedEvents.Clear();
    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(selfGroupMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    await (Task)onMessage.Invoke(selfEvents, [new Lagrange.Core.Events.EventArgs.BotMessageEvent(selfFriendMsg, ReadOnlyMemory<byte>.Empty), selfSession])!;
    if (publishedEvents.Count != 2 || publishedEvents.OfType<ShiroBot.SDK.Models.MessageEvent>().Count(x => x.Sender.Id == "10001") != 2)
        throw new Exception("Self messages must be published when ReportSelfMessage is true.");
}
Console.WriteLine("Event subscriber dispatch and self-message reporting toggle checks passed.");

var optionsType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeConnectionOptions")!;
var resolve = optionsType.GetMethod("ResolveAppInfo", BindingFlags.Static | BindingFlags.NonPublic)!;
var patch = System.Text.Json.Nodes.JsonNode.Parse(
    "{\"CurrentVersion\":\"custom\",\"SdkInfo\":{\"SdkVersion\":\"custom-sdk\"}}")!.AsObject();
var appInfo = (Lagrange.Core.Common.BotAppInfo)resolve.Invoke(null, [Lagrange.Core.Common.Protocols.Linux, patch])!;
if (appInfo.CurrentVersion != "custom" || appInfo.SdkInfo.SdkVersion != "custom-sdk" || appInfo.AppId == 0)
    throw new Exception("AppInfo overrides must retain protocol defaults.");
if (Lagrange.Core.Common.BotAppInfo.ProtocolToAppInfo[Lagrange.Core.Common.Protocols.Linux].CurrentVersion == "custom")
    throw new Exception("AppInfo overrides must not mutate shared defaults.");
var signType = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeSignProvider")!;
var stopped = await ((ShiroBot.SDK.Plugin.IPluginActionProvider)adapter).ExecuteActionAsync("qr-login");
if (stopped.Ok) throw new Exception("QR login must reject stopped adapters.");
Console.WriteLine("Custom AppInfo, signing API and login action checks passed.");

// Exercise newly implemented SDK dispatch with cancellation before connection access.
var groups = new ShiroBot.LagrangeAdapter.Services.LagrangeQqGroupApi(session);
using var offlineBot = Lagrange.Core.Common.Interface.BotFactory.Create(new Lagrange.Core.Common.BotConfig());
var flash = new ShiroBot.LagrangeAdapter.Services.LagrangeFlashTransfers(offlineBot, Path.GetTempPath(),
    _ => Task.CompletedTask, CancellationToken.None);
var files = new ShiroBot.LagrangeAdapter.Services.LagrangeQqFileApi(session, flash);
var nativeMessages = new ShiroBot.LagrangeAdapter.Services.LagrangeQqMessageApi(session, files);
foreach (var call in new[]
         {
             () => groups.MuteMemberAsync("100", "1", TimeSpan.Zero, canceledToken),
             () => groups.KickMemberAsync("100", "1", cancellationToken: canceledToken),
             () => groups.SetWholeMuteAsync("100", true, canceledToken),
             () => groups.GetJoinRequestsAsync("100", cancellationToken: canceledToken),
             () => groups.SetEssenceMessageAsync("100", "42", cancellationToken: canceledToken),
             () => groups.SetMemberMutesAsync("100", [], canceledToken),
             () => files.GetGroupFilesAsync("100", cancellationToken: canceledToken),
             () => files.CreateGroupFolderAsync("100", "folder", canceledToken),
             () => files.RenameGroupFolderAsync("100", "folder", "new", canceledToken),
             () => files.DeleteGroupFolderAsync("100", "folder", canceledToken),
             () => nativeMessages.SendMessageDetailedAsync(ShiroBot.Model.QQ.QMessageScene.Group, "100", [],
                 canceledToken),
             () => nativeMessages.GetForwardedMessagesAsync("forward", canceledToken),
             () => nativeMessages.ForwardSingleMessageAsync(ShiroBot.Model.QQ.QMessageScene.Group, "100", "42",
                 ShiroBot.Model.QQ.QMessageScene.Friend, "200", canceledToken),
             () => files.ForwardGroupFileToFriendAsync("100", "file", "200", cancellationToken: canceledToken),
             () => files.DownloadFlashFilesAsync("fileset", canceledToken)
         })
{
    try
    {
        await call();
        throw new Exception("SDK method ignored cancellation.");
    }
    catch (OperationCanceledException)
    {
    }
}

var operations = assembly.GetType("ShiroBot.LagrangeAdapter.Services.LagrangeOperations")!;
var muteSeconds = operations.GetMethod("MuteSeconds", BindingFlags.NonPublic | BindingFlags.Static)!;
if ((uint)muteSeconds.Invoke(null, [TimeSpan.FromMilliseconds(100)])! != 1)
    throw new Exception("Mute duration must not truncate to unmute.");
try
{
    muteSeconds.Invoke(null, [TimeSpan.FromSeconds(-1)]);
    throw new Exception("Negative mute duration accepted.");
}
catch (TargetInvocationException ex) when (ex.InnerException is ArgumentOutOfRangeException)
{
}

var requireSuccess = operations.GetMethod("RequireSuccessAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
try
{
    await (Task)requireSuccess.Invoke(null, [Task.FromResult(false), "test", CancellationToken.None])!;
    throw new Exception("Protocol false was reported as success.");
}
catch (InvalidOperationException)
{
}

first.Time = 1700000000;
if (LagrangeMapper.ToMessageEvent(first).Timestamp != DateTimeOffset.FromUnixTimeSeconds(1700000000))
    throw new Exception("Current upstream Unix timestamp conversion is incorrect.");
Console.WriteLine("New upstream SDK dispatch, protocol failure, mute validation and Unix time checks passed.");

var nativeFile = (Lagrange.Core.Common.Entity.BotFileEntry)Activator.CreateInstance(
    typeof(Lagrange.Core.Common.Entity.BotFileEntry), BindingFlags.Instance | BindingFlags.NonPublic, null,
    ["file-id", "file.txt", "/", 123UL, 0L, 1700000001L, 456L, 1700000000L, 7U], null)!;
var mappedFile = LagrangeMapper.ToQq(nativeFile, "100");
if (mappedFile.FileSize != 123 || mappedFile.UploaderId != "456" || mappedFile.ExpireTime is not null ||
    mappedFile.UploadedTime != DateTimeOffset.FromUnixTimeSeconds(1700000000) || mappedFile.DownloadedTimes != 7)
    throw new Exception("Group file metadata mapping is incorrect.");
var notification = new Lagrange.Core.Common.Entity.BotGroupInviteNotification(100, 42, 456, "uid",
    Lagrange.Core.Common.Entity.BotGroupNotificationState.Wait, null, null, 789, "inviter", true);
var mappedRequest = (ShiroBot.Model.QQ.QGroupJoinRequest)typeof(LagrangeMapper)
    .GetMethod("ToJoinRequest", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [notification])!;
if (mappedRequest.RequestId != "42" || !mappedRequest.IsInvited || !mappedRequest.IsFiltered ||
    mappedRequest.InviterId != "789" || mappedRequest.UserId != "456")
    throw new Exception("Group request approval credentials were not preserved.");
Console.WriteLine("File metadata and group request credential mapping checks passed.");

foreach (var invalid in new[]
         {
             new LagrangeAdapterConfig { HighwayConcurrent = 0 },
             new LagrangeAdapterConfig { MediaUploadMode = "invalid" },
             new LagrangeAdapterConfig { SignToken = "without-server" },
             new LagrangeAdapterConfig { AppInfo = "{}", AppInfoPath = "other.json" }
         })
{
    try
    {
        invalid.Validate();
        throw new Exception("Invalid connection options accepted.");
    }
    catch (ArgumentException)
    {
    }
}

var networkOptions = new LagrangeAdapterConfig
{
    AutoReconnect = false, AutoReLogin = false, UseIpv6Network = true, GetOptimumServer = false,
    LogLevel = "Debug", HighwayConcurrent = 2, MediaUploadMode = "quic"
};
var nativeConfig = (Lagrange.Core.Common.BotConfig)typeof(LagrangeAdapterConfig)
    .GetMethod("CreateBotConfig", BindingFlags.NonPublic | BindingFlags.Instance)!
    .Invoke(networkOptions, [Lagrange.Core.Common.Protocols.Linux])!;
if (nativeConfig.AutoReconnect || nativeConfig.AutoReLogin || !nativeConfig.UseIPv6Network ||
    nativeConfig.GetOptimumServer ||
    nativeConfig.HighwayChunkSize != 1048576 || nativeConfig.HighwayConcurrent != 2 || nativeConfig.MediaUploadMode != "quic" ||
    nativeConfig.LogLevel.ToString() != "Debug")
    throw new Exception("Connection options were not propagated.");
Console.WriteLine("Connection option propagation and config validation checks passed.");

var configKeys = typeof(LagrangeAdapterConfig).GetProperties().Select(x =>
    System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(x.Name)).ToHashSet();
foreach (var requiredKey in new[]
         {
             "sign_server", "sign_token", "sign_proxy_url", "sign_timeout_seconds", "app_info_path", "use_ipv6_network",
             "auto_re_login", "report_self_message"
         })
    if (!configKeys.Contains(requiredKey))
        throw new Exception($"Configuration key was renamed unexpectedly: {requiredKey}");
if (configKeys.Contains("highway_chunk_size") || configKeys.Contains("captcha_helper_url"))
    throw new Exception("Fixed adapter settings must not be exposed as config keys.");
if (!adapter.GetType().GetInterfaces().Contains(typeof(ShiroBot.SDK.Config.IConfigurableAdapter)) ||
    !adapter.GetType().GetInterfaces()
        .Contains(typeof(ShiroBot.SDK.Config.IConfigurableComponent<LagrangeAdapterConfig>)))
    throw new Exception("Adapter must expose the typed config schema.");
Console.WriteLine("Host configuration key and typed schema checks passed.");

foreach (var property in typeof(LagrangeAdapterConfig).GetProperties())
{
    var field = property.GetCustomAttribute<ShiroBot.SDK.Config.ConfigFieldAttribute>();
    if (field is null || string.IsNullOrWhiteSpace(field.Label) || string.IsNullOrWhiteSpace(field.Description) ||
        string.IsNullOrWhiteSpace(field.Group))
        throw new Exception($"Missing dashboard config annotation: {property.Name}");
}

var registerPage = adapter.GetExtension<Action<ShiroBot.SDK.Dashboard.IPluginDashboard>>();
if (registerPage is null) throw new Exception("Adapter must expose a Dashboard registration callback.");
Console.WriteLine("Chinese config annotations and adapter dashboard registration checks passed.");

if (typeof(LagrangeAdapterConfig).GetProperty("Uin")!.PropertyType != typeof(string) ||
    typeof(LagrangeAdapterConfig).GetProperty("Uin")!.GetCustomAttribute<ShiroBot.SDK.Config.ConfigFieldAttribute>()!
        .Type != "string")
    throw new Exception("QQ account must use a text input, not a numeric stepper.");
try
{
    new LagrangeAdapterConfig { Uin = "123abc" }.Validate();
    throw new Exception("Malformed QQ account accepted.");
}
catch (ArgumentException)
{
}

Console.WriteLine("QQ account text input and validation checks passed.");

var legacyApp = (Lagrange.Core.Common.BotAppInfo)resolve.Invoke(null,
[
    Lagrange.Core.Common.Protocols.Linux,
    System.Text.Json.Nodes.JsonNode.Parse(
            "{\"MiscBitmap\":123,\"WtLoginSdk\":\"legacy-sdk\",\"MainSigMap\":1,\"SubSigMap\":2,\"NTLoginType\":1}")!
        .AsObject()
])!;
if (legacyApp.SdkInfo.MiscBitMap != 123 || legacyApp.SdkInfo.SdkVersion != "legacy-sdk")
    throw new Exception("Legacy flat AppInfo fields were not moved into SdkInfo.");
Console.WriteLine("Legacy AppInfo compatibility checks passed.");

var rejectedSigner = (IDisposable)Activator.CreateInstance(signType,
    new LagrangeAdapterConfig { SignServer = "http://localhost/sign", SignToken = "secret-test" },
    CancellationToken.None, new RejectSignHandler())!;
using (rejectedSigner)
{
    var rejectedProvider = (Lagrange.Core.Common.BotSignProvider)rejectedSigner;
    using var rejectedBot = Lagrange.Core.Common.Interface.BotFactory.Create(new Lagrange.Core.Common.BotConfig
        { SignProvider = rejectedProvider });
    try
    {
        await rejectedProvider.GetSecSign(1, "wtlogin.login", 1, new byte[] { 1 });
        throw new Exception("Signing rejection was accepted.");
    }
    catch (HttpRequestException ex)
    {
        if (!ex.Message.Contains("HTTP 400") || !ex.Message.Contains("签名参数无效") || ex.Message.Contains("secret-test"))
            throw new Exception("Signing errors must be readable and redact tokens.");
    }
}

Console.WriteLine("Signing failure reporting and token redaction checks passed.");
await SignDiagnosticsChecks.RunAsync();

foreach (var (protocol, expected) in new[]
         {
             (Lagrange.Core.Common.Protocols.Linux, "LNX"), (Lagrange.Core.Common.Protocols.MacOs, "MAC"),
             (Lagrange.Core.Common.Protocols.Windows, "WIN")
         })
{
    var handlerY = new YogurtSignHandler($"V1_{expected}_NQ_7.0.3_54395_GW_B");
    using var signerY = (IDisposable)Activator.CreateInstance(signType,
        new LagrangeAdapterConfig { SignServer = "http://localhost", SignToken = "test", Uin = "123" },
        CancellationToken.None, handlerY)!;
    var providerY = (Lagrange.Core.Common.BotSignProvider)signerY;
    using var botY = Lagrange.Core.Common.Interface.BotFactory.Create(
        new Lagrange.Core.Common.BotConfig { Protocol = protocol, SignProvider = providerY },
        new Lagrange.Core.Common.BotAppInfo { CurrentVersion = "7.0.3-54395" });
    var resultY = await providerY.GetSecSign(999, "wtlogin.login", 100, new byte[] { 0xab });
    if (!handlerY.Checked || resultY!.SecSign!.Length != 0)
        throw new Exception("Yogurt endpoint, configured UIN, QUA or empty HEX contract mismatch.");
}

Console.WriteLine("Lagrange V2 PC signing endpoint, numeric account, three platform QUA and empty HEX checks passed.");

var resolveDevice = optionsType.GetMethod("ResolveDeviceName", BindingFlags.Static | BindingFlags.NonPublic)!;
for (var n = 0; n < 100; n++)
{
    var name = (string)resolveDevice.Invoke(null, ["Lagrange-ABCDEF"])!;
    if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^Shiro-[0-9]{4,8}$",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking))
        throw new Exception("Invalid automatic device name.");
    if ((string)resolveDevice.Invoke(null, [name])! != name)
        throw new Exception("Automatic device name was not retained.");
}

Console.WriteLine("Default device name format and stability checks passed.");

var renderQr = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeConsoleQrCode")!
    .GetMethod("Render", BindingFlags.Static | BindingFlags.NonPublic)!;
const string qrUrl = "https://example.com/qq-login?token=test";
var qrText = (string)renderQr.Invoke(null, [qrUrl])!;
var qrReference = Net.Codecrete.QrCodeGenerator.QrCode.EncodeText(qrUrl, Net.Codecrete.QrCodeGenerator.QrCode.Ecc.Low);
var qrRows = qrText.Replace("\r", "").TrimEnd('\n').Split('\n');
if (!new LagrangeAdapterConfig().ConsoleQrCode || qrRows.Any(row => row.Length != qrReference.Size + 8))
    throw new Exception("Console QR default or quiet zone width is incorrect.");
for (var row = 0; row < qrRows.Length; row++)
for (var column = 0; column < qrRows[row].Length; column++)
{
    var glyph = qrRows[row][column];
    var top = glyph is '█' or '▀';
    var bottom = glyph is '█' or '▄';
    if (top != qrReference.GetModule(column - 4, row * 2 - 4) ||
        bottom != qrReference.GetModule(column - 4, row * 2 - 3))
        throw new Exception("Console QR render changed the encoded login URL.");
}

Console.WriteLine("Console QR module fidelity, quiet zone and default checks passed.");

if (adapter.Actions.All(x => x.Id != "quick-login")) throw new Exception("Quick login action missing.");
if ((await adapter.ExecuteActionAsync("quick-login")).Ok) throw new Exception("Stopped adapter accepted quick login.");
var sessionCheck = optionsType.GetMethod("HasSession", BindingFlags.Static | BindingFlags.NonPublic)!;
var savedSession = new Lagrange.Core.Common.BotKeystore { Uin = 123 };
if ((bool)sessionCheck.Invoke(null, [savedSession])!) throw new Exception("Empty tickets accepted.");
savedSession.WLoginSigs.A2 = [1];
savedSession.WLoginSigs.D2 = [2];
if (!(bool)sessionCheck.Invoke(null, [savedSession])!) throw new Exception("Saved session rejected.");
var storage = assembly.GetType("ShiroBot.LagrangeAdapter.LagrangeStorage")!;
var rootStorage = Path.Combine(Path.GetTempPath(), "lagrange-storage-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(rootStorage);
try
{
    var configPath = Path.Combine(rootStorage, "config.toml");
    var configA = new StoredConfigContext(configPath) { InstanceId = "qq-a" };
    var configB = new StoredConfigContext(configPath) { InstanceId = "qq-b" };
    var hostConfigA = new PrivateInstanceConfigContext(configPath, "111");
    var hostConfigB = new PrivateInstanceConfigContext(configPath, "mml");
    var reservedIdConfig = new PrivateInstanceConfigContext(configPath, "CON");
    var trailingDotConfig = new PrivateInstanceConfigContext(configPath, "qq-a.");
    var resolveDataDir = storage.GetMethod("ResolveDataDir", BindingFlags.NonPublic | BindingFlags.Static)!;
    var firstDir = (string)resolveDataDir.Invoke(null, [configA])!;
    var secondDir = (string)resolveDataDir.Invoke(null, [configB])!;
    var hostDirA = (string)resolveDataDir.Invoke(null, [hostConfigA])!;
    var hostDirB = (string)resolveDataDir.Invoke(null, [hostConfigB])!;
    var reservedDir = (string)resolveDataDir.Invoke(null, [reservedIdConfig])!;
    var trailingDotDir = (string)resolveDataDir.Invoke(null, [trailingDotConfig])!;
    var expectedRoot = Path.Combine(rootStorage, "data");
    if (firstDir != Path.Combine(expectedRoot, "qq-a") || secondDir != Path.Combine(expectedRoot, "qq-b") ||
        hostDirA != Path.Combine(expectedRoot, "111") || hostDirB != Path.Combine(expectedRoot, "mml"))
        throw new Exception("Instances sharing config.toml must resolve the data directory from their instance ID.");
    if (reservedDir == Path.Combine(expectedRoot, "CON") || trailingDotDir == Path.Combine(expectedRoot, "qq-a.") ||
        !reservedIdConfig.Values.ContainsKey("data_directory") || !trailingDotConfig.Values.ContainsKey("data_directory"))
        throw new Exception("Unsafe Windows directory instance IDs must fall back to isolated generated data_directory.");
    if ((string)resolveDataDir.Invoke(null, [configA])! != firstDir)
        throw new Exception("Instance data directory changed between resolutions.");
    var legacyConfigA = new StoredConfigContext(configPath);
    var legacyConfigB = new StoredConfigContext(configPath);
    var legacyDirA = (string)resolveDataDir.Invoke(null, [legacyConfigA])!;
    var legacyDirB = (string)resolveDataDir.Invoke(null, [legacyConfigB])!;
    if (legacyDirA == legacyDirB || Path.GetDirectoryName(legacyDirA) != expectedRoot ||
        !legacyConfigA.Values.ContainsKey("data_directory") || !legacyConfigB.Values.ContainsKey("data_directory"))
        throw new Exception("Instance data directory fallback must stay isolated and persist in its config table.");
    var acquire = storage.GetMethod("Acquire", BindingFlags.NonPublic | BindingFlags.Static)!;
    using ((IDisposable)acquire.Invoke(null, [firstDir])!)
    using ((IDisposable)acquire.Invoke(null, [secondDir])!)
    using ((IDisposable)acquire.Invoke(null, [hostDirA])!)
    using ((IDisposable)acquire.Invoke(null, [hostDirB])!)
    {
        try
        {
            using var duplicate = (IDisposable)acquire.Invoke(null, [firstDir + Path.DirectorySeparatorChar])!;
            throw new Exception("Duplicate instance directory was accepted.");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException)
        {
        }

        var readSession = storage.GetMethod("ReadSession", BindingFlags.NonPublic | BindingFlags.Static)!;
        if (readSession.Invoke(null, [configA]) is not null)
            throw new Exception("Missing session_store must return null without legacy import.");
        var saveSession = storage.GetMethod("SaveSession", BindingFlags.NonPublic | BindingFlags.Static)!;
        saveSession.Invoke(null, [configA, savedSession]);
        var restored = (Lagrange.Core.Common.BotKeystore)readSession.Invoke(null, [configA])!;
        if (restored.Uin != 123 || restored.WLoginSigs.A2[0] != 1 || configB.Values.ContainsKey("session_store"))
            throw new Exception("Inline session storage crossed instance boundaries or lost tickets.");
        if (File.Exists(Path.Combine(firstDir, "keystore.json")))
            throw new Exception("Inline session unexpectedly created a keystore JSON file.");
    }

    using var reopened = (IDisposable)acquire.Invoke(null, [firstDir])!;
}
finally
{
    Directory.Delete(rootStorage, true);
}

Console.WriteLine("Quick login tickets, per-instance storage, inline config save and exclusive path checks passed.");

var qrCleanupRoot = Path.Combine(Path.GetTempPath(), "lagrange-qr-cleanup-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(qrCleanupRoot);
try
{
    using var cleanupBot = Lagrange.Core.Common.Interface.BotFactory.Create(new Lagrange.Core.Common.BotConfig());
    var cleanupAdapter = new LagrangeAdapter
        { Config = new StoredConfigContext(Path.Combine(qrCleanupRoot, "config.toml")) };
    var services =
        typeof(LagrangeAdapter).GetField("_services", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(
            cleanupAdapter)!;
    sessionType.GetProperty("ActiveContext")!.SetValue(services, cleanupBot);
    typeof(LagrangeAdapter).GetField("_qrImage", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
        cleanupAdapter, new byte[] { 1 });
    var png = Path.Combine(qrCleanupRoot, "qrcode.png");
    await File.WriteAllBytesAsync(png, [1]);
    await (Task)typeof(LagrangeAdapter).GetMethod("PersistSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)
        !
        .Invoke(cleanupAdapter, [cleanupBot, qrCleanupRoot])!;
    if (File.Exists(png) ||
        typeof(LagrangeAdapter).GetField("_qrImage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(
            cleanupAdapter) is not null ||
        !((StoredConfigContext)cleanupAdapter.Config).Values.ContainsKey("session_store"))
        throw new Exception("Successful login did not save inline session or clear its QR.");
}
finally
{
    Directory.Delete(qrCleanupRoot, true);
}

Console.WriteLine("Login completion inline persistence and QR file/memory cleanup checks passed.");

await QrLoginChecks.Run();
await AndroidLoginChecks.Run(assembly);
await IpadLoginChecks.Run(assembly);
await HarmonyLoginChecks.Run(assembly);
await SmsLoginChecks.Run();
UnloadChecks.Run(typeof(LagrangeAdapter).Assembly.Location);

internal sealed class RejectSignHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"message\":\"签名参数无效 secret-test\"}", System.Text.Encoding.UTF8,
                "application/json")
        });
}

internal sealed class YogurtSignHandler(string expectedQua) : HttpMessageHandler
{
    public bool Checked { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
        Checked = request.RequestUri!.AbsolutePath == "/api/sign/sec-sign" &&
                  request.Headers.Authorization?.ToString() == "Bearer test" &&
                  data["uin"]!.GetValue<long>() == 123 && data["command"]!.GetValue<string>() == "wtlogin.login" &&
                  data["seq"]!.GetValue<int>() == 100 && data["body"]!.GetValue<string>() == "ab" &&
                  data["qua"]!.GetValue<string>() == expectedQua;
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"code\":0,\"value\":{\"sec_sign\":\"\",\"sec_token\":\"\",\"sec_extra\":\"\"}}",
                System.Text.Encoding.UTF8, "application/json")
        };
    }
}

internal sealed class PrivateInstanceConfigContext(string path, string? instanceId) : ShiroBot.SDK.Config.IConfigContext
{
    private readonly string? _instanceId = instanceId;
    public Dictionary<string, object> Values { get; } = new();
    public string ConfigPath => path;
    public T Load<T>() where T : class, new() => Values as T ?? new T();
    public void Save<T>(T value) where T : class { }
    public void SetValue(string keyPath, object? value) => Values[keyPath] = value!;
    public IDisposable Watch<T>(Action<T> changed, int debounceMs = 500) where T : class, new() =>
        throw new NotSupportedException($"Config watching is unavailable for {ConfigPath}.");
}

internal sealed class StoredConfigContext(string path) : ShiroBot.SDK.Config.IConfigContext
{
    public Dictionary<string, object> Values { get; } = new();
    public string? InstanceId { get; init; }
    public string ConfigPath => path;
    public T Load<T>() where T : class, new() => Values as T ?? new T();

    public void Save<T>(T value) where T : class =>
        throw new Exception("Session persistence must update only its own field.");

    public void SetValue(string keyPath, object? value) => Values[keyPath] = value!;

    public IDisposable Watch<T>(Action<T> changed, int debounceMs = 500) where T : class, new() =>
        throw new NotSupportedException($"Config watching is unavailable for {ConfigPath}.");
}
