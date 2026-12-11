using System.Reflection;
using System.Text.Json.Nodes;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Events.EventArgs;
using ShiroBot.LagrangeAdapter;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Plugin;

namespace ContractChecks;

internal static class QrLoginChecks
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Type Response = typeof(BotContext).Assembly.GetType("Lagrange.Core.Internal.Events.Login.TransEmp12EventResp")!;
    private static readonly MethodInfo Flow = typeof(BotContext).Assembly.GetType("Lagrange.Core.Internal.Logic.QrLoginFlow")!.GetMethod("Run")!;

    internal static async Task Run()
    {
        await FreshLogin_ReplacesDeviceAndClearsTickets();
        ResetQrLogin_DropsExpiredSessionAndHandshake();
        await Poll_SlowQueries_ExchangesTicketsOnce();
        await Poll_CanceledQuery_IgnoresLateConfirmation();
        await Poll_TerminalStates_StopWithoutExchange();
        await Poll_QueryFailure_Propagates();
        await Connect_DisposedContext_RejectsConnection();
        await Poll_DisposedContext_CancelsWithoutSending();
        Console.WriteLine("QR relogin device identity, expired tickets, serialized polling, cancellation, failure details and retired connection checks passed (offline).");
    }

    private static async Task FreshLogin_ReplacesDeviceAndClearsTickets()
    {
        var root = Path.Combine(Path.GetTempPath(), "lagrange-qr-relogin-" + Guid.NewGuid().ToString("N"));
        var config = new LagrangeAdapterConfig
        {
            KeystorePath = Path.Combine(root, "keystore.json"), ConsoleQrCode = false, DeviceName = "Configured-Old-Device"
        };
        var store = new StoredConfigContext(Path.Combine(root, "config.toml"));
        var saved = SavedKeystore();
        LagrangeStorage.SaveSession(store, saved);
        var adapter = new LagrangeAdapter
        {
            Config = store,
            Lifetime = DispatchProxy.Create<IPluginLifetime, AndroidLoginChecks.HeldLifetime>(),
            Logger = DispatchProxy.Create<IConsoleLogger, AndroidLoginChecks.NullLogger>()
        };
        var initialize = typeof(LagrangeAdapter).GetMethod("InitializeConnectionAsync", Instance)!;
        try
        {
            await (Task)initialize.Invoke(adapter, [config, false, null])!;
            var previousContext = adapter.GetExtension<BotContext>()!;
            var previous = previousContext.Keystore;
            if (!previous.Guid.SequenceEqual(saved.Guid) || previous.WLoginSigs.D2[0] != 2 || previous.DeviceName != config.DeviceName)
                throw new Exception("Session restore lost its existing credentials or configured device name.");
            await Post(previousContext, new BotOfflineEvent(BotOfflineEvent.Reasons.Disconnected, null));
            if (State(adapter)["status"]!.GetValue<string>() != "offline")
                throw new Exception("Disconnect did not expose the offline state before relogin.");
            await adapter.StopAsync();
            await (Task)initialize.Invoke(adapter, [config, true, previous])!;
            var context = adapter.GetExtension<BotContext>()!;
            CheckFresh(context.Keystore, previous);
            if (context.Keystore.Guid.SequenceEqual(saved.Guid))
                throw new Exception("Fresh login reused the stored device identity.");
            if (previous.WLoginSigs.D2[0] != 2 || previous.Uin != 123456789)
                throw new Exception("Starting a fresh login mutated the previous/saved session.");

            // The awaited failure event must be visible before Login(false) is handled.
            typeof(LagrangeAdapter).GetField("_qrImage", Instance)!.SetValue(adapter, new byte[] { 1 });
            await Post(context, new BotLoginEvent(9, ("登录失败", "服务连接中，请稍后再试。(0x9)")));
            var state = State(adapter);
            if (state["qr"] is not null || !state["error"]!.GetValue<string>().Contains("0x9"))
                throw new Exception("QR exchange failure lost the server reason or retained a failed QR.");

            await adapter.StopAsync();
            // Loading stored credentials again must still produce a new device for a full login.
            await (Task)initialize.Invoke(adapter, [config, true, null])!;
            var second = adapter.GetExtension<BotContext>()!.Keystore;
            CheckFresh(second, saved);
            if (second.Guid.SequenceEqual(context.Keystore.Guid))
                throw new Exception("Full login reused the device from the previous attempt.");
            await adapter.StopAsync();
            // Repeated QR generation must also replace the previous attempt, including its name.
            await (Task)initialize.Invoke(adapter, [config, true, second])!;
            CheckFresh(adapter.GetExtension<BotContext>()!.Keystore, second);
        }
        finally
        {
            await adapter.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        static void CheckFresh(BotKeystore fresh, BotKeystore previous)
        {
            if (fresh.Guid.Length != 16 || fresh.Guid.SequenceEqual(previous.Guid) ||
                fresh.AndroidId.Length != 16 || fresh.AndroidId == previous.AndroidId || fresh.Qimei.Length != 0 ||
                fresh.DeviceName == previous.DeviceName ||
                !System.Text.RegularExpressions.Regex.IsMatch(fresh.DeviceName, "^Shiro-[0-9]{4,8}$"))
                throw new Exception("Re-scanning reused device information or generated an invalid device.");
            if (fresh.Uin != 0 || fresh.Uid.Length != 0 || fresh.BotInfo is not null ||
                fresh.WLoginSigs.A1.Length != 0 || fresh.WLoginSigs.A2.Length != 0 || fresh.WLoginSigs.D2.Length != 0 ||
                fresh.WLoginSigs.NoPicSig.Length != 0 || fresh.WLoginSigs.SKey.Length != 0 || fresh.WLoginSigs.PsKey.Count != 0)
                throw new Exception("Fresh login retained account identity or expired credentials.");
            if (ReferenceEquals(fresh.WLoginSigs, previous.WLoginSigs) || fresh.WLoginSigs.RandomKey.Length != 16 ||
                fresh.WLoginSigs.RandomKey.SequenceEqual(previous.WLoginSigs.RandomKey))
                throw new Exception("Fresh login reused the login keys.");
            foreach (var name in new[] { "Prime256V1", "Secp192K1", "State" })
                if (ReferenceEquals(typeof(BotKeystore).GetProperty(name, Instance)!.GetValue(fresh),
                        typeof(BotKeystore).GetProperty(name, Instance)!.GetValue(previous)))
                    throw new Exception("Fresh login reused handshake state or ECDH keys: " + name);
        }
    }

    private static void ResetQrLogin_DropsExpiredSessionAndHandshake()
    {
        var saved = SavedKeystore();
        var guid = saved.Guid.ToArray();
        using var bot = BotFactory.Create(new BotConfig(), saved);
        var eventContext = typeof(BotContext).GetProperty("EventContext", Instance)!.GetValue(bot)!;
        var logicType = typeof(BotContext).Assembly.GetType("Lagrange.Core.Internal.Logic.WtExchangeLogic")!;
        var logic = eventContext.GetType().GetMethod("GetLogic")!.MakeGenericMethod(logicType).Invoke(eventContext, null)!;
        var state = typeof(BotKeystore).GetProperty("State", Instance)!.GetValue(saved)!;
        state.GetType().GetProperty("QrSig")!.SetValue(state, new byte[] { 10 });
        state.GetType().GetProperty("KeyExchangeSession")!.SetValue(state, (new byte[] { 11 }, new byte[] { 12 }));
        state.GetType().GetProperty("Cookie")!.SetValue(state, "expired-cookie");

        logicType.GetMethod("ResetQrCodeLogin", Instance)!.Invoke(logic, null);

        if (saved.Uin != 0 || saved.Uid.Length != 0 || saved.WLoginSigs.A1.Length != 0 || saved.WLoginSigs.D2.Length != 0 ||
            saved.WLoginSigs.A2.Length != 0 || saved.WLoginSigs.SKey.Length != 0 || saved.WLoginSigs.PsKey.Count != 0 ||
            state.GetType().GetProperty("QrSig")!.GetValue(state) is not null ||
            state.GetType().GetProperty("KeyExchangeSession")!.GetValue(state) is not null ||
            state.GetType().GetProperty("Cookie")!.GetValue(state) is not null)
            throw new Exception("QR fallback retained expired session or handshake data.");
        if (!saved.Guid.SequenceEqual(guid) || saved.DeviceName != "Shiro-123456")
            throw new Exception("QR fallback reset the device along with the expired credentials.");
    }

    private static async Task Poll_SlowQueries_ExchangesTicketsOnce()
    {
        var queries = 0;
        var exchanges = 0;
        var states = new List<int>();
        var replies = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var entered = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var exchangeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchanged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = RunFlow(() =>
        {
            var index = queries++;
            if (index >= replies.Length) throw new Exception("QR was queried after confirmation.");
            entered[index].SetResult();
            return replies[index].Task;
        }, _ =>
        {
            exchanges++;
            exchangeEntered.SetResult();
            return exchanged.Task;
        }, state => { states.Add(state); return Task.CompletedTask; });

        for (var index = 0; index < replies.Length; index++)
        {
            await entered[index].Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (queries != index + 1 || states.Count != index || exchanges != 0)
                throw new Exception("A QR query overlapped the previous query.");
            replies[index].SetResult(Reply(new byte[] { 48, 53, 0 }[index]));
        }
        await exchangeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (login.IsCompleted || queries != 3 || exchanges != 1 || !states.SequenceEqual(new[] { 48, 53, 0 }))
            throw new Exception("QR tickets were exchanged out of order or more than once.");
        exchanged.SetResult(true);
        if (!await login.WaitAsync(TimeSpan.FromSeconds(3))) throw new Exception("Confirmed login did not complete.");
    }

    private static async Task Poll_CanceledQuery_IgnoresLateConfirmation()
    {
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queries = 0;
        var exchanges = 0;
        var notifications = 0;
        var login = RunFlow(() => { queries++; return pending.Task; }, _ => { exchanges++; return Task.FromResult(true); },
            _ => { notifications++; return Task.CompletedTask; }, cancellation.Token);
        cancellation.Cancel();
        try { await login.WaitAsync(TimeSpan.FromSeconds(3)); throw new Exception("Canceled QR login did not stop."); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        pending.SetResult(Reply(0));
        await Task.Yield();
        if (queries != 1 || exchanges != 0 || notifications != 0)
            throw new Exception("A canceled QR query exchanged late credentials or published stale state.");

        using var duringNotification = new CancellationTokenSource();
        try
        {
            await RunFlow(() => Task.FromResult(Reply(0)), _ => { exchanges++; return Task.FromResult(true); },
                _ => { duringNotification.Cancel(); return Task.CompletedTask; }, duringNotification.Token);
            throw new Exception("Cancellation before ticket exchange was ignored.");
        }
        catch (OperationCanceledException) when (duringNotification.IsCancellationRequested) { }
        if (exchanges != 0) throw new Exception("Canceled confirmation still exchanged credentials.");
    }

    private static async Task Poll_TerminalStates_StopWithoutExchange()
    {
        foreach (var code in new byte[] { 17, 54, 144, 0 })
        {
            var queries = 0;
            var exchanges = 0;
            var states = new List<int>();
            var success = await RunFlow(() => { queries++; return Task.FromResult(Reply(code)); },
                _ => { exchanges++; return Task.FromResult(false); }, state => { states.Add(state); return Task.CompletedTask; });
            if (success || queries != 1 || exchanges != (code == 0 ? 1 : 0) || !states.SequenceEqual(new[] { (int)code }))
                throw new Exception("Rejected/expired QR login kept polling or retried a ticket exchange.");
        }
    }

    private static async Task Poll_QueryFailure_Propagates()
    {
        var exchanges = 0;
        try
        {
            await RunFlow(() => Task.FromException<object>(new IOException("synthetic disconnect")),
                _ => { exchanges++; return Task.FromResult(true); }, _ => Task.CompletedTask);
            throw new Exception("Disconnected QR query reported success.");
        }
        catch (IOException ex) when (ex.Message == "synthetic disconnect") { }
        if (exchanges != 0) throw new Exception("Failed query exchanged QR credentials.");
    }

    private static async Task Connect_DisposedContext_RejectsConnection()
    {
        var bot = BotFactory.Create(new BotConfig());
        var socket = typeof(BotContext).GetProperty("SocketContext", Instance)!.GetValue(bot)!;
        await bot.DisposeAsync();
        try
        {
            await (Task<bool>)socket.GetType().GetMethod("Connect")!.Invoke(socket, null)!;
            throw new Exception("Retired bot context could reopen its connection.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task Poll_DisposedContext_CancelsWithoutSending()
    {
        var bot = BotFactory.Create(new BotConfig());
        var eventContext = typeof(BotContext).GetProperty("EventContext", Instance)!.GetValue(bot)!;
        var logicType = typeof(BotContext).Assembly.GetType("Lagrange.Core.Internal.Logic.WtExchangeLogic")!;
        var logic = eventContext.GetType().GetMethod("GetLogic")!.MakeGenericMethod(logicType).Invoke(eventContext, null)!;
        await bot.DisposeAsync();
        try
        {
            await (Task<bool>)logicType.GetMethod("QueryQrCodeLogin", Instance)!.Invoke(logic, [false])!;
            throw new Exception("Disposed QR flow continued without an external cancellation token.");
        }
        catch (OperationCanceledException) { }
    }

    private static BotKeystore SavedKeystore()
    {
        var saved = BotKeystore.CreateEmpty();
        saved.Uin = 123456789;
        saved.Uid = "expired-uid";
        saved.DeviceName = "Shiro-123456";
        saved.Qimei = "synthetic-qimei";
        saved.WLoginSigs.A1 = [1];
        saved.WLoginSigs.D2 = [2];
        saved.WLoginSigs.A2 = [3];
        saved.WLoginSigs.SKey = [4];
        saved.WLoginSigs.NoPicSig = [5];
        saved.WLoginSigs.PsKey["qun.qq.com"] = "expired-pskey";
        return saved;
    }

    private static JsonObject State(LagrangeAdapter adapter) =>
        (JsonObject)typeof(LagrangeAdapter).GetMethod("LoginPageState", Instance)!.Invoke(adapter, null)!;

    private static Task Post<T>(BotContext context, T ev) where T : Lagrange.Core.Events.EventBase =>
        (Task)context.EventInvoker.GetType().GetMethod("PostEventAsync", Instance)!.MakeGenericMethod(typeof(T))
            .Invoke(context.EventInvoker, [ev])!;

    private static object Reply(byte state) => Activator.CreateInstance(Response,
        [state, 123456789L, state == 0 ? (new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }) : null])!;

    private static Task<bool> RunFlow(Func<Task<object>> query, Func<object, Task<bool>> confirm,
        Func<int, Task> onState, CancellationToken token = default) =>
        (Task<bool>)typeof(QrLoginChecks).GetMethod(nameof(RunTyped), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(Response, Response.GetProperty("State")!.PropertyType)
            .Invoke(null, [query, confirm, onState, token])!;

    private static Task<bool> RunTyped<TResponse, TState>(Func<Task<object>> query, Func<object, Task<bool>> confirm,
        Func<int, Task> onState, CancellationToken token) where TResponse : class where TState : struct, Enum =>
        (Task<bool>)Flow.Invoke(null,
        [
            (Func<Task<TResponse>>)(async () => (TResponse)await query()),
            (Func<TResponse, Task<bool>>)(response => confirm(response)),
            (Func<TState, Task>)(state => onState(Convert.ToInt32(state))), token, TimeSpan.Zero
        ])!;
}
