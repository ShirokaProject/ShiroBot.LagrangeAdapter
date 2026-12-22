using System.Reflection;
using System.Collections;
using Lagrange.Core;
using Lagrange.Core.Common.Interface;
using ShiroBot.LagrangeAdapter;
using ShiroBot.Model.QQ;
using System.Text.Json.Nodes;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;

namespace ContractChecks;

internal static class NestedForwardChecks
{
    internal static async Task RunAsync()
    {
        await ParityChecks.ForwardPushDefersLookupAsync();
        await NestedPackageRoundTripAsync();
        await DepthLimitPrecedesMediaAccessAsync();
        await SharedAndExistingResourcesAreNotUploadedAgainAsync();
        await RejectedPackageKeepsIdsUnsetAsync();
        await CyclesAndCancellationStopUploadsAsync();
        Console.WriteLine("Nested forward package round trip, single upload, shared references, rejection and cancellation checks passed (offline).");
    }

    private static async Task DepthLimitPrecedesMediaAccessAsync()
    {
        var reference = "root";
        for (int level = 1; level <= 3; level++)
        {
            var (id, depth) = LagrangeMapper.DecodeForwardReference(reference);
            if (depth != level || id != (level == 1 ? "root" : $"root:item:{level}"))
                throw new Exception("Nested reference lost its filename or depth.");
            var segment = LagrangeMapper.ToForwardedSegments(
                [new MultiMsgEntity($"root:item:{level + 1}")], depth).Single();
            if (level < 3) reference = ((QIncomingForward)segment).ForwardId;
            else if (segment is not QIncomingText { Text: "[聊天记录已达嵌套上限]" })
                throw new Exception("Fourth history lookup was exposed to callers.");
        }

        static QOutgoingForward Wrap(QOutgoingSegment child) =>
            new([new QForwardedMessage("123", "fixture", [child])]);
        var hidden = Wrap(new QOutgoingImage("file:///missing/never-open-this-file.png"));
        var outer = Wrap(Wrap(Wrap(Wrap(hidden))));
        var mapped = await LagrangeMapper.ToMultiMsgAsync(outer, _ => Task.FromResult<BotMessage?>(null));
        for (int depth = 0; depth < 3; depth++)
            mapped = (MultiMsgEntity)mapped.Messages.Single().Entities.Single();
        if (mapped.Messages.Single().Entities.Single() is not TextEntity { Text: "[聊天记录已达嵌套上限]" })
            throw new Exception("Fourth nested history was included in the upload.");
    }

    private static MultiMsgEntity Forward(params IMessageEntity[] entities)
    {
        var chain = new MessageChain();
        chain.AddRange(entities);
        return new MultiMsgEntity([BotMessage.CreateCustomGroup(0, 123, "fixture", 1, chain)]);
    }

    private static Task Upload(MultiMsgEntity entity,
        Func<List<BotMessage>, IReadOnlyDictionary<string, List<BotMessage>>, Task<string>> upload,
        CancellationToken token = default) => (Task)typeof(MultiMsgEntity)
        .GetMethod("UploadTreeAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(entity, [upload, token])!;

    private static JsonNode Card(MultiMsgEntity entity)
    {
        var elems = (Array)typeof(IMessageEntity).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(entity, null)!;
        if (elems.Length != 1) throw new Exception("An uploaded nested forward did not encode a card.");
        var elem = elems.GetValue(0)!;
        var lightApp = elem.GetType().GetProperty("LightAppElem")!.GetValue(elem)!;
        var bytes = (ReadOnlyMemory<byte>)lightApp.GetType().GetProperty("BytesData")!.GetValue(lightApp)!;
        return JsonNode.Parse(Lagrange.Core.Utility.Compression.ZCompression.ZDecompress(bytes.Span[1..]))!;
    }

    private static async Task NestedPackageRoundTripAsync()
    {
        using var bot = BotFactory.Create(new Lagrange.Core.Common.BotConfig());
        var logic = Activator.CreateInstance(typeof(BotContext).Assembly.GetType(
            "Lagrange.Core.Internal.Logic.MessagingLogic", true)!, bot)!;
        var build = logic.GetType().GetMethod("BuildFake")!;
        var parse = logic.GetType().GetMethod("ParseForwardItemAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var listType = build.ReturnType.GetGenericArguments()[0];
        var messagesType = typeof(List<>).MakeGenericType(listType);
        var items = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), messagesType))!;
        async Task Pack(string filename, List<BotMessage> messages)
        {
            var list = (IList)Activator.CreateInstance(messagesType)!;
            foreach (var node in messages)
            {
                var task = (Task)build.Invoke(logic, [node])!;
                await task;
                list.Add(task.GetType().GetProperty("Result")!.GetValue(task));
            }
            items.Add(filename, list);
        }
        Task<List<BotMessage>> Read(string filename) => (Task<List<BotMessage>>)parse.Invoke(logic,
            ["fixture", filename, items])!;
        static MultiMsgEntity History(IEnumerable<IMessageEntity> children) => new(children.Select(child =>
            BotMessage.CreateCustomFriend(123, "sender", 456, "recipient", 1, [child])).ToList());

        var leaves = Enumerable.Range(0, 4).Select(i => History([new TextEntity($"content {i}")])).ToArray();
        var original = History(leaves);
        var outer = History([original, new MultiMsgEntity("existing-resource")]);
        var uploads = 0;
        await Upload(outer, async (messages, nested) =>
        {
            uploads++;
            if (messages != outer.Messages || nested.Count != 5)
                throw new Exception("Expected all five descendants in a single root package.");
            await Pack("MultiMsg", messages);
            foreach (var (name, children) in nested) await Pack(name, children);
            return "fixture";
        });
        if (uploads != 1 || outer.ResId != "fixture" || original.ResId != null ||
            (string?)Card(original)["meta"]!["detail"]!["resid"] != "")
            throw new Exception("Only the outer card should have an uploaded resource ID.");

        static string Id(BotMessage message) =>
            ((QIncomingForward)LagrangeMapper.ToQqSegments(message.Entities).Single()).ForwardId;
        var root = await Read("MultiMsg");
        if (Id(root[1]) != "existing-resource" || !Id(root[0]).StartsWith("fixture:"))
            throw new Exception("An existing resource or the outer package ID was lost.");
        var originalName = Id(root[0]).Split(':', 2)[1];
        // QQ can deliver nested cards as service 35 XML, without a separate resource ID.
        var row = ((IList)items[originalName]!)[0]!;
        object Property(object obj, string name) => obj.GetType().GetProperty(name)!.GetValue(obj)!;
        object body = Property(row, "MessageBody");
        var elem = ((IList)Property(Property(body, "RichText"), "Elems"))[0]!;
        var rich = Activator.CreateInstance(elem.GetType().GetProperty("RichMsg")!.PropertyType)!;
        var filename = (string)Card(leaves[0])["meta"]!["detail"]!["uniseq"]!;
        var xml = $"<msg serviceID='35' m_fileName='{filename}' m_resid=''><item><title>History</title><title>Preview</title></item></msg>";
        using var buffer = new MemoryStream();
        buffer.WriteByte(1);
        using (var zip = new System.IO.Compression.ZLibStream(buffer, System.IO.Compression.CompressionLevel.Fastest, true))
            zip.Write(System.Text.Encoding.UTF8.GetBytes(xml));
        rich.GetType().GetProperty("ServiceId")!.SetValue(rich, 35u);
        rich.GetType().GetProperty("BytesTemplate1")!.SetValue(rich, (ReadOnlyMemory<byte>)buffer.ToArray());
        elem.GetType().GetProperty("LightAppElem")!.SetValue(elem, null);
        elem.GetType().GetProperty("RichMsg")!.SetValue(elem, rich);
        var inner = await Read(originalName);
        if (LagrangeMapper.ToQqSegments(inner[0].Entities).Single() is not QIncomingForward { Title: "History", Preview: ["Preview"] })
            throw new Exception("XML forward metadata was lost.");
        if (inner.Count != 4) throw new Exception("Missing nested history rows.");
        for (var i = 0; i < 4; i++)
        {
            var expectedName = (string)Card(leaves[i])["meta"]!["detail"]!["uniseq"]!;
            if (Id(inner[i]) != $"fixture:{expectedName}")
                throw new Exception("Nested records must resolve against the real root, not a composite parent.");
            var leaf = await Read(expectedName);
            if (leaf.Single().Entities.Single() is not TextEntity text || text.Text != $"content {i}")
                throw new Exception("Nested history content did not survive the package round trip.");
        }
    }

    private static async Task SharedAndExistingResourcesAreNotUploadedAgainAsync()
    {
        var shared = Forward(new TextEntity("shared"));
        var existing = new MultiMsgEntity("existing-resource");
        var outer = Forward(shared, existing, shared);
        var uploads = new List<List<BotMessage>>();
        Task<string> Send(List<BotMessage> messages, IReadOnlyDictionary<string, List<BotMessage>> nested)
        {
            if (ReferenceEquals(messages, outer.Messages) &&
                (nested.Count != 1 || !nested.Values.Any(childMessages => ReferenceEquals(childMessages, shared.Messages))))
                throw new Exception("A parent payload omitted a shared child record or duplicated its nested filename.");
            uploads.Add(messages);
            return Task.FromResult($"fixture-resource-{uploads.Count}");
        }
        await Upload(outer, Send);
        await Upload(outer, Send);
        if (uploads.Count != 1 || !ReferenceEquals(uploads[0], outer.Messages) ||
            existing.ResId != "existing-resource" || shared.ResId != null || outer.ResId != "fixture-resource-1")
            throw new Exception("Shared or previously uploaded forwards were uploaded again or lost their resource ID.");
    }

    private static async Task RejectedPackageKeepsIdsUnsetAsync()
    {
        foreach (var result in new[] { "", " ", "throw" })
        {
            var child = Forward(new TextEntity("child"));
            var outer = Forward(child);
            var uploads = 0;
            var failure = new IOException("fixture upload failure");
            try
            {
                await Upload(outer, (_, _) =>
                {
                    uploads++;
                    return result == "throw" ? Task.FromException<string>(failure) : Task.FromResult(result);
                });
                throw new Exception("A failed package upload was reported as successful.");
            }
            catch (OperationException) when (result != "throw") { }
            catch (IOException exception) when (ReferenceEquals(exception, failure)) { }
            if (uploads != 1 || child.ResId is not null || outer.ResId is not null)
                throw new Exception("A rejected package assigned a resource ID or retried unexpectedly.");
        }
    }

    private static async Task CyclesAndCancellationStopUploadsAsync()
    {
        var cycle = Forward();
        cycle.Messages[0].Entities.Add(cycle);
        var uploads = 0;
        Task<string> Send(List<BotMessage> messages, IReadOnlyDictionary<string, List<BotMessage>> nested)
        {
            uploads++;
            return Task.FromResult("should-not-upload");
        }
        try
        {
            await Upload(cycle, Send);
            throw new Exception("Circular forwarded messages were accepted.");
        }
        catch (InvalidOperationException) { }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await Upload(Forward(new TextEntity("cancelled")), Send, cancellation.Token);
            throw new Exception("Cancelled upload was accepted.");
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == cancellation.Token) { }
        if (uploads != 0) throw new Exception("An invalid or cancelled nested forward performed an upload.");
    }
}
