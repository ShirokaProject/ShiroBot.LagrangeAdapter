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
        await HistoryBypassesSegmentAndMediaConversion();
        await InvalidRequestsAndCancellationAreRejected();
        Console.WriteLine("Raw message push/history bytes, unknown fields, cache snapshots, session/peer isolation, direct history fetch and cancellation checks passed (offline).");
    }

    private static byte[] Fixture(bool group, ulong sequence = 42, ulong marker = 7, bool media = false)
    {
        var routing = new ProtoWire().UInt(1, 123).Text(2, "sender").UInt(5, 999).Text(6, "self");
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
                .UInt(5, sequence).UInt(6, 1796649786).UInt(11, sequence))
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
            var signer = new ReplySigner(command, reply);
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
            if (missing is not null || signer.Calls != 2) throw new Exception("Raw history returned a different message sequence.");
        }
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

    private sealed class ReplySigner(string expectedCommand, byte[] reply) : BotSignProvider
    {
        internal int Calls { get; private set; }
        public override bool IsWhiteListCommand(string cmd) => true;
        public override Task<SsoSecureInfo?> GetSecSign(long uin, string cmd, int seq, ReadOnlyMemory<byte> body)
        {
            if (cmd != expectedCommand) throw new Exception("Raw history unexpectedly requested media or contact metadata: " + cmd);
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
