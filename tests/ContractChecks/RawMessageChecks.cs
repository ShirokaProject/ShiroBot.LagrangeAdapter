using System.Reflection;
using Lagrange.Core;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Common.Interface;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Services;
using ShiroBot.LagrangeAdapter;
using ShiroBot.LagrangeAdapter.Services;
using ShiroBot.Model.QQ;

namespace ContractChecks;

internal static class RawMessageChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static async Task RunAsync()
    {
        RawProtoChecks.Run();
        await PushAndHistoryRetainExactBytes();
        await CachedRawMessagesStayInTheirSession();
        await PrivateQuoteClientSequenceUsesCache();
        await PrivateEmptyHistoryFallsBackToRoaming();
        await PrivateHistoryPrefersServerSequence();
        await PrivateRoamingSearchIsBoundedAndCancelable();
        await HistoryBypassesSegmentAndMediaConversion();
        await InvalidRequestsAndCancellationAreRejected();
        Console.WriteLine("Raw message exact bytes, private quote client/server sequences, empty-history roaming fallback, peer isolation, pagination bounds and cancellation checks passed (offline).");
    }

    private static byte[] Fixture(bool group, ulong sequence = 42, ulong marker = 7, bool media = false,
        ulong? clientSequence = null, ulong sender = 123, ulong receiver = 999)
    {
        var routing = new ProtoWire().UInt(1, sender).Text(2, "sender").UInt(5, receiver).Text(6, "self");
        if (group) routing.Message(8, new ProtoWire().UInt(1, 100).Text(7, "fixture group"));
        var richText = new ProtoWire().Message(2, new ProtoWire().Message(1, new ProtoWire().Text(1, "#rawmsg")));
        if (media)
        {
            var file = new ProtoWire().UInt(6, 64).UInt(7, 48);
            var info = new ProtoWire().Message(1, new ProtoWire().Message(1, new ProtoWire()
                .Message(1, file).Text(2, "fixture-image")));
            richText.Message(2, new ProtoWire().Message(53, new ProtoWire().UInt(1, 48).Message(2, info).UInt(3, group ? 20UL : 10UL)));
        }
        return new ProtoWire().Message(1, routing).Message(2, new ProtoWire().UInt(1, group ? 82UL : 166UL)
                .UInt(5, sequence).UInt(6, 1796649786).UInt(11, clientSequence ?? sequence))
            .Message(3, new ProtoWire().Message(1, richText)).UInt(999, marker).UInt(999, marker + 1).ToArray();
    }

    private static IService Service(string name) => (IService)Activator.CreateInstance(typeof(BotContext).Assembly
        .GetType("Lagrange.Core.Internal.Services.Message." + name, true)!)!;

    private static async Task<BotMessage> ParsePush(BotContext bot, byte[] raw)
    {
        var push = await Service("PushMessageService").Parse(new ProtoWire().Bytes(1, raw).ToArray(), bot);
        var message = push.GetType().GetProperty("MsgPush")!.GetValue(push)!;
        var common = message.GetType().GetProperty("CommonMessage")!.GetValue(message)!;
        var packer = Activator.CreateInstance(typeof(BotContext).Assembly.GetType("Lagrange.Core.Message.MessagePacker", true)!, bot)!;
        return await ((Task<BotMessage>)packer.GetType().GetMethod("ParsePushAsync", Members)!.Invoke(packer, [common])!)
            .WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task PushAndHistoryRetainExactBytes()
    {
        using var bot = BotFactory.Create(new BotConfig());
        var raw = Fixture(false);
        var parsed = await ParsePush(bot, raw);
        if (!parsed.RawData.Span.SequenceEqual(raw)) throw new Exception("Push parser discarded original Msg bytes.");
        using var image = new MemoryStream([1, 2, 3]);
        parsed.Entities.Add(new ImageEntity(image));
        var snapshot = parsed.CreateCacheSnapshot();
        if (ReferenceEquals(parsed, snapshot) || !snapshot.RawData.Span.SequenceEqual(raw))
            throw new Exception("Media cache snapshot dropped raw Proto data.");
        var roam = await Service("GetRoamMessageService").Parse(new ProtoWire().Bytes(7, raw).ToArray(), bot);
        var chains = (System.Collections.IList)roam.GetType().GetProperty("Chains")!.GetValue(roam)!;
        var captured = (ReadOnlyMemory<byte>)chains[0]!.GetType().GetProperty("RawData")!.GetValue(chains[0])!;
        if (!captured.Span.SequenceEqual(raw)) throw new Exception("Roam history discarded raw Msg data.");
    }

    private static async Task CachedRawMessagesStayInTheirSession()
    {
        using var bot = BotFactory.Create(new BotConfig());
        bot.Keystore.Uin = 999;
        var first = new LagrangeSession { ActiveContext = bot };
        var second = new LagrangeSession { ActiveContext = bot };
        var one = Fixture(false, marker: 11);
        var two = Fixture(false, marker: 21);
        first.CacheMessage(await ParsePush(bot, one));
        second.CacheMessage(await ParsePush(bot, two));
        IQRawMessageApi firstApi = new LagrangeQqMessageApi(first, null!);
        IQRawMessageApi secondApi = new LagrangeQqMessageApi(second, null!);
        var a = await firstApi.GetRawMessageAsync(QMessageScene.Friend, "123", "42");
        var b = await secondApi.GetRawMessageAsync(QMessageScene.Friend, "123", "42");
        if (a is null || b is null || !a.EndsWith(Convert.ToBase64String(one), StringComparison.Ordinal) ||
            !b.EndsWith(Convert.ToBase64String(two), StringComparison.Ordinal) ||
            !a.Contains("999 unknown (Varint): 11", StringComparison.Ordinal) ||
            !a.Contains("999 unknown (Varint): 12", StringComparison.Ordinal))
            throw new Exception("Raw message cache crossed sessions or discarded unknown fields.");
        var groupMessage = BotMessage.CreateCustomGroup(100, 123, "sender", 1796649786, []);
        typeof(BotMessage).GetProperty(nameof(BotMessage.RawData))!.SetValue(groupMessage, (ReadOnlyMemory<byte>)Fixture(true));
        groupMessage.Sequence = 42;
        first.CacheMessage(groupMessage);
        var group = await firstApi.GetRawMessageAsync(QMessageScene.Group, "100", "42");
        var friend = await firstApi.GetRawMessageAsync(QMessageScene.Friend, "123", "42");
        if (group is null || !group.Contains("Scene: Group; Peer: 100", StringComparison.Ordinal) ||
            friend is null || !friend.EndsWith(Convert.ToBase64String(one), StringComparison.Ordinal))
            throw new Exception("Raw message identity collided between peers or scenes.");
        var adapter = new LagrangeAdapter();
        typeof(LagrangeAdapter).GetField("_qqMessageApi", Members)!.SetValue(adapter, firstApi);
        if (!ReferenceEquals(adapter.GetExtension<IQRawMessageApi>(), firstApi))
            throw new Exception("Adapter does not expose IQRawMessageApi.");
        first.Clear();
        if (first.FindMessage(42, 123, false) is not null) throw new Exception("Session clear retained raw message data.");
    }

    private static async Task HistoryBypassesSegmentAndMediaConversion()
    {
        foreach (var group in new[] { true, false })
        {
            var raw = Fixture(group, media: true);
            var reply = group
                ? new ProtoWire().Message(3, new ProtoWire().Bytes(6, raw)).ToArray()
                : new ProtoWire().Bytes(7, raw).ToArray();
            var command = "trpc.msg.register_proxy.RegisterProxy." + (group ? "SsoGetGroupMsg" : "SsoGetC2cMsg");
            var signer = new ReplySigner((cmd, _) => cmd == command ? reply :
                !group && cmd == "trpc.msg.register_proxy.RegisterProxy.SsoGetRoamMsg" ? new ProtoWire().UInt(4, 1).ToArray() :
                throw new Exception("Raw history unexpectedly fetched metadata/media: " + cmd));
            using var bot = BotFactory.Create(new BotConfig { SignProvider = signer });
            bot.Keystore.Uin = 999;
            var cache = typeof(BotContext).GetProperty("CacheContext", Members)!.GetValue(bot)!;
            cache.GetType().GetMethod("RememberPrivateMessageUid")!.Invoke(cache, [123L, "sender"]);
            var session = new LagrangeSession { ActiveContext = bot };
            IQRawMessageApi api = new LagrangeQqMessageApi(session, null!);
            var result = await api.GetRawMessageAsync(group ? QMessageScene.Group : QMessageScene.Friend,
                group ? "100" : "123", "42").WaitAsync(TimeSpan.FromSeconds(5));
            if (result is null || !result.EndsWith(Convert.ToBase64String(raw), StringComparison.Ordinal) || signer.Calls != 1)
                throw new Exception("Raw history fetched media, changed bytes or lost the requested message.");
            var missing = await api.GetRawMessageAsync(group ? QMessageScene.Group : QMessageScene.Friend,
                group ? "100" : "123", "99").WaitAsync(TimeSpan.FromSeconds(5));
            if (missing is not null || signer.Calls != (group ? 2 : 3)) throw new Exception("Raw history returned a different message sequence.");
        }
    }

    private static async Task PrivateQuoteClientSequenceUsesCache()
    {
        using var bot = BotFactory.Create(new BotConfig());
        bot.Keystore.Uin = 999;
        var session = new LagrangeSession { ActiveContext = bot };
        var raw = Fixture(false, sequence: 90042, clientSequence: 4949);
        session.CacheMessage(await ParsePush(bot, raw));
        IQRawMessageApi api = new LagrangeQqMessageApi(session, null!);
        if (session.FindMessage(4949, 123, false) is not { Sequence: 90042 } ||
            session.FindMessage(4949, 124, false) is not null || session.FindMessage(4949, 123, true) is not null)
            throw new Exception("Private reply client sequence missed its cached server sequence or crossed peers/scenes.");
        var report = await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4949");
        if (report is null || !report.EndsWith(Convert.ToBase64String(raw), StringComparison.Ordinal))
            throw new Exception("Private client-sequence lookup lost original raw bytes.");
        var model = await ((IQMessageApi)api).GetMessageAsync(QMessageScene.Friend, "123", "4949");
        if (model is not QFriendMessage { MessageId: "90042", PeerId: "123" })
            throw new Exception("Private raw and QQ model APIs resolved different cached messages.");
        session.CacheMessage(await ParsePush(bot, Fixture(false, sequence: 4949, clientSequence: 4000)));
        if (session.FindMessage(4949, 123, false) is not { Sequence: 4949 })
            throw new Exception("Private cache preferred a client sequence alias over a server message ID.");
        var outgoing = Fixture(false, sequence: 90043, clientSequence: 4950, sender: 999, receiver: 123);
        session.CacheMessage(await ParsePush(bot, outgoing));
        var sentReport = await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4950");
        if (sentReport is null || !sentReport.EndsWith(Convert.ToBase64String(outgoing), StringComparison.Ordinal))
            throw new Exception("Private quote of a sent message used the bot as the conversation peer.");
        session.CacheMessage(await ParsePush(bot, Fixture(false, sequence: 90044, clientSequence: 4950)));
        if (session.FindMessage(4950, 123, false) is not null)
            throw new Exception("Ambiguous private client sequences selected an arbitrary message.");
        for (ulong index = 1; index <= 4096; index++)
        {
            var groupMessage = BotMessage.CreateCustomGroup(100, 123, "sender", 1, []);
            groupMessage.Sequence = index;
            session.CacheMessage(groupMessage);
        }
        if (session.FindMessage(4949, 123, false) is not null)
            throw new Exception("Evicted private message remained accessible by its client sequence.");
        session.Clear();
        if (session.FindMessage(4949, 123, false) is not null) throw new Exception("Cleared cache retained a client sequence alias.");
    }

    private static async Task PrivateRoamingSearchIsBoundedAndCancelable()
    {
        foreach (var scenario in new[] { "repeat", "limit", "cancel" })
        {
            using var cancellation = new CancellationTokenSource();
            var calls = 0;
            var signer = new ReplySigner((cmd, _) =>
            {
                if (cmd.EndsWith("SsoGetC2cMsg", StringComparison.Ordinal)) return [];
                if (!cmd.EndsWith("SsoGetRoamMsg", StringComparison.Ordinal)) throw new Exception("Unexpected fallback command: " + cmd);
                calls++;
                if (calls > 10) throw new Exception("Private lookup exceeded its history search budget.");
                if (scenario == "cancel") cancellation.Cancel();
                return new ProtoWire().UInt(4, 0).UInt(5, 1796649786).UInt(6, scenario == "limit" ? (ulong)calls : 77)
                    .Bytes(7, Fixture(false, sequence: 90041, clientSequence: 4948)).ToArray();
            });
            using var bot = BotFactory.Create(new BotConfig { SignProvider = signer });
            bot.Keystore.Uin = 999;
            var cache = typeof(BotContext).GetProperty("CacheContext", Members)!.GetValue(bot)!;
            cache.GetType().GetMethod("RememberPrivateMessageUid")!.Invoke(cache, [123L, "sender"]);
            IQRawMessageApi api = new LagrangeQqMessageApi(new LagrangeSession { ActiveContext = bot }, null!);
            try
            {
                var result = await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4949", cancellation.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (scenario == "cancel" || result is not null) throw new Exception("Private lookup ignored cancellation or returned another message.");
            }
            catch (OperationCanceledException) when (scenario == "cancel" && cancellation.IsCancellationRequested) { }
            if (calls != (scenario == "repeat" ? 2 : scenario == "limit" ? 10 : 1))
                throw new Exception("Private lookup failed to stop at repeated cursor, page budget or cancellation.");
        }
    }

    private static async Task PrivateEmptyHistoryFallsBackToRoaming()
    {
        const string c2c = "trpc.msg.register_proxy.RegisterProxy.SsoGetC2cMsg";
        const string roam = "trpc.msg.register_proxy.RegisterProxy.SsoGetRoamMsg";
        foreach (var scenario in new[] { "empty-error", "empty-success", "unrelated", "ambiguous", "missing", "denied" })
        {
            var target = Fixture(false, sequence: 90042, clientSequence: 4949, media: scenario == "empty-success");
            var calls = new List<string>();
            var signer = new ReplySigner((cmd, body) =>
            {
                calls.Add(cmd);
                if (cmd == c2c)
                    return scenario == "denied" ? new ProtoWire().UInt(1, 17).Text(2, "denied").ToArray()
                        : scenario == "empty-error" ? new ProtoWire().UInt(1, 100000301).Text(2, "msgstorage rsp msgs size is empty").ToArray()
                        : scenario == "ambiguous" ? new ProtoWire().Bytes(7, target)
                            .Bytes(7, Fixture(false, sequence: 90043, clientSequence: 4949)).ToArray()
                        : scenario == "unrelated" ? new ProtoWire().Bytes(7, Fixture(false, sequence: 90041, clientSequence: 4948)).ToArray() : [];
                if (cmd != roam) throw new Exception("Private lookup fetched unexpected metadata/media: " + cmd);
                var request = ProtoWire.Parse(body.Span);
                if (ProtoWire.Number(request, 4) != 30 || ProtoWire.Number(request, 5) != 1 || ProtoWire.String(request, 1) != "sender")
                    throw new Exception("Private fallback did not query the correct peer's older roaming messages.");
                // First page has a matching sequence in another conversation; it must not be selected.
                if (ProtoWire.Number(request, 3) == 0)
                    return new ProtoWire().UInt(4, 0).UInt(5, 1796649786).UInt(6, 77)
                        .Bytes(7, Fixture(false, sequence: 90042, clientSequence: 4949, sender: 124)).ToArray();
                if (ProtoWire.Number(request, 2) != 1796649786 || ProtoWire.Number(request, 3) != 77)
                    throw new Exception("Private roaming pagination lost the server timestamp/random cursor.");
                return new ProtoWire().UInt(4, 1).Bytes(7, scenario == "missing"
                    ? Fixture(false, sequence: 90041, clientSequence: 4948) : target).ToArray();
            });
            using var bot = BotFactory.Create(new BotConfig { SignProvider = signer });
            bot.Keystore.Uin = 999;
            var cache = typeof(BotContext).GetProperty("CacheContext", Members)!.GetValue(bot)!;
            cache.GetType().GetMethod("RememberPrivateMessageUid")!.Invoke(cache, [123L, "sender"]);
            IQRawMessageApi api = new LagrangeQqMessageApi(new LagrangeSession { ActiveContext = bot }, null!);
            if (scenario == "denied")
            {
                try { await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4949"); throw new Exception("Non-empty-history error was swallowed."); }
                catch (Lagrange.Core.Exceptions.OperationException ex) when (ex.Result == 17) { }
                if (!calls.SequenceEqual([c2c])) throw new Exception("Unrelated QQ error triggered roaming retries.");
                continue;
            }
            var result = await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4949").WaitAsync(TimeSpan.FromSeconds(5));
            if (!calls.SequenceEqual([c2c, roam, roam]) || (scenario == "missing" ? result is not null :
                    result is null || !result.EndsWith(Convert.ToBase64String(target), StringComparison.Ordinal)))
                throw new Exception("Private fallback returned the wrong message, downloaded media or lost original raw data: " + scenario);
            if (scenario == "empty-error")
            {
                calls.Clear();
                var model = await ((IQMessageApi)api).GetMessageAsync(QMessageScene.Friend, "123", "4949").WaitAsync(TimeSpan.FromSeconds(5));
                if (model is not QFriendMessage { MessageId: "90042", PeerId: "123" } || !calls.SequenceEqual([c2c, roam, roam]))
                    throw new Exception("Private QQ model lookup did not share the raw lookup's roaming fallback.");
                calls.Clear();
                var service = new LagrangeMessageService(new LagrangeSession { ActiveContext = bot });
                var generic = await service.GetMessageAsync(new ShiroBot.SDK.Models.Channel("123", ShiroBot.SDK.Models.ChannelType.Direct), "4949")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                if (generic is not { MessageId: "90042", Channel.Id: "123" } || !calls.SequenceEqual([c2c, roam, roam]))
                    throw new Exception("Generic private message lookup did not share the raw and QQ model APIs' fallback.");
            }
        }
    }

    private static async Task PrivateHistoryPrefersServerSequence()
    {
        var alias = Fixture(false, sequence: 90042, clientSequence: 4949);
        var exact = Fixture(false, sequence: 4949, clientSequence: 4000);
        var signer = new ReplySigner("trpc.msg.register_proxy.RegisterProxy.SsoGetC2cMsg",
            new ProtoWire().Bytes(7, alias).Bytes(7, exact).ToArray());
        using var bot = BotFactory.Create(new BotConfig { SignProvider = signer });
        bot.Keystore.Uin = 999;
        var cache = typeof(BotContext).GetProperty("CacheContext", Members)!.GetValue(bot)!;
        cache.GetType().GetMethod("RememberPrivateMessageUid")!.Invoke(cache, [123L, "sender"]);
        IQRawMessageApi api = new LagrangeQqMessageApi(new LagrangeSession { ActiveContext = bot }, null!);
        var report = await api.GetRawMessageAsync(QMessageScene.Friend, "123", "4949").WaitAsync(TimeSpan.FromSeconds(5));
        if (report is null || !report.EndsWith(Convert.ToBase64String(exact), StringComparison.Ordinal) || signer.Calls != 1)
            throw new Exception("Private history preferred a client sequence alias over a server message ID.");
    }

    private static async Task InvalidRequestsAndCancellationAreRejected()
    {
        IQRawMessageApi api = new LagrangeQqMessageApi(new LagrangeSession(), null!);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try { await api.GetRawMessageAsync(QMessageScene.Group, "100", "42", cancellation.Token); throw new Exception("Cancellation ignored."); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { }
        try { await api.GetRawMessageAsync(QMessageScene.Group, "100", "bad"); throw new Exception("Invalid message ID accepted."); }
        catch (ArgumentException ex) when (ex.ParamName == "messageId") { }
        using var bot = BotFactory.Create(new BotConfig());
        api = new LagrangeQqMessageApi(new LagrangeSession { ActiveContext = bot }, null!);
        try { await api.GetRawMessageAsync(QMessageScene.Temp, "123", "42"); throw new Exception("Uncached temp scene queried friend history."); }
        catch (NotSupportedException) { }
    }

    private sealed class ReplySigner(Func<string, ReadOnlyMemory<byte>, byte[]> respond) : BotSignProvider
    {
        internal ReplySigner(string expectedCommand, byte[] reply) : this((cmd, _) => cmd == expectedCommand ? reply
            : throw new Exception("Raw history unexpectedly requested media or contact metadata: " + cmd)) { }
        internal int Calls { get; private set; }
        public override bool IsWhiteListCommand(string cmd) => true;
        public override Task<SsoSecureInfo?> GetSecSign(long uin, string cmd, int seq, ReadOnlyMemory<byte> body)
        {
            var reply = respond(cmd, body);
            Calls++;
            var context = typeof(BotContext).GetProperty("PacketContext", Members)!.GetValue(Context)!;
            var pending = context.GetType().GetField("_pendingTasks", Members)!.GetValue(context)!;
            var remove = pending.GetType().GetMethods().Single(m => m.Name == "TryRemove" && m.GetParameters().Length == 2);
            object?[] arguments = [seq, null];
            if (!(bool)remove.Invoke(pending, arguments)!) throw new Exception("No pending raw-history request.");
            using var request = (IDisposable)arguments[1]!;
            var source = request.GetType().GetField("Source", Members)!.GetValue(request)!;
            source.GetType().GetMethod("SetResult")!.Invoke(source, [new BotSsoPacket(cmd, reply)]);
            throw new OperationCanceledException("Fixture replied before socket transport.");
        }
    }
}
