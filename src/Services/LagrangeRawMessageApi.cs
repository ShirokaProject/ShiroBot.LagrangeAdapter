using System.Globalization;
using Lagrange.Core.Common.Interface;
using ShiroBot.Model.QQ;

namespace ShiroBot.LagrangeAdapter.Services;

internal sealed partial class LagrangeQqMessageApi : IQRawMessageApi
{
    public async Task<string?> GetRawMessageAsync(QMessageScene scene, string peerId, string messageId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (scene is not (QMessageScene.Friend or QMessageScene.Group or QMessageScene.Temp))
            throw new ArgumentOutOfRangeException(nameof(scene));
        var peer = LagrangeMapper.ParseId(peerId, nameof(peerId));
        if (!ulong.TryParse(messageId, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
            throw new ArgumentException("消息 ID 必须是序号。", nameof(messageId));
        var context = session.Context;
        var cached = session.FindMessage(sequence, peer, scene == QMessageScene.Group);
        if (cached is not null && cached.Type == (scene switch
            {
                QMessageScene.Group => Lagrange.Core.Message.MessageType.Group,
                QMessageScene.Temp => Lagrange.Core.Message.MessageType.Temp,
                _ => Lagrange.Core.Message.MessageType.Private
            }) && !cached.RawData.IsEmpty)
            return RawMessageReport.Format(scene, peerId, messageId, cached.RawData);

        if (scene == QMessageScene.Temp)
            throw new NotSupportedException("临时会话仅支持读取当前会话已缓存的原始消息。");
        var payload = await context.RunMessageOperationAsync(
            () => context.GetRawMessage(peer, sequence, scene == QMessageScene.Group), cancellationToken).ConfigureAwait(false);
        return payload is { } raw ? RawMessageReport.Format(scene, peerId, messageId, raw) : null;
    }
}
