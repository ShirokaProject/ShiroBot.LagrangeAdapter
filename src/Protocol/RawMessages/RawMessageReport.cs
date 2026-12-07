using System.Text;
using System.Text.Json;
using ShiroBot.Model.QQ;

namespace ShiroBot.LagrangeAdapter;

internal static class RawMessageReport
{
    internal static string Format(QMessageScene scene, string peerId, string messageId, ReadOnlyMemory<byte> payload)
    {
        var text = new StringBuilder();
        text.AppendLine($"== QQ 原始 Protobuf 消息 {messageId} ==");
        text.AppendLine($"Scene: {scene}; Peer: {peerId}; Bytes: {payload.Length}");
        try { WriteMessage(text, RawProtoDecoder.Decode(payload), 0); }
        catch (InvalidDataException ex) { text.AppendLine($"字段解码失败：{ex.Message}"); }
        text.AppendLine("-- 原始 Msg / Base64 --");
        text.Append(Convert.ToBase64String(payload.Span));
        return text.ToString();
    }

    private static void WriteMessage(StringBuilder text, RawProtoMessage message, int depth)
    {
        text.Append(message.TypeName).AppendLine(" {");
        foreach (var field in message.Fields)
        {
            text.Append(' ', (depth + 1) * 2);
            text.Append(field.Number).Append(' ').Append(field.Name ?? "unknown");
            text.Append(" (").Append(field.TypeName ?? field.WireType.ToString()).Append("): ");
            if (field.Message is { } child)
                WriteMessage(text, child, depth + 1);
            else if (field.Value is { } value)
                text.AppendLine(value);
            else
            {
                if (field.Text is { } readable) text.Append(JsonSerializer.Serialize(readable)).Append(' ');
                text.Append("hex:").AppendLine(Convert.ToHexString(field.Data.Span));
            }
        }
        text.Append(' ', depth * 2).AppendLine("}");
    }
}
