using Lagrange.Core.Common.Entity;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Events.EventArgs;
using ShiroBot.Model.QQ;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using Sdk = ShiroBot.SDK.Models;
using LgrEvents = Lagrange.Core.Events.EventArgs;

namespace ShiroBot.LagrangeAdapter.Services;

/// <summary>Lagrange 事件流 → 核心 BotEvent。</summary>
internal sealed class LagrangeEventService : IEventService
{
    private LagrangeSession? _session;
    private volatile bool _reportSelfMessage;

    internal bool ReportSelfMessage
    {
        get => _reportSelfMessage;
        set => _reportSelfMessage = value;
    }

    public event Func<BotEvent, Task>? EventReceived;

    public void Detach() => _session = null;

    public void Attach(LagrangeSession session)
    {
        _session = session;
        var invoker = session.Context.EventInvoker;
        var context = session.Context;
        invoker.RegisterEvent<BotExtendedNoticeEvent>(async (_, e) =>
        {
            if (!ReferenceEquals(_session?.ActiveContext, context)) return;
            // Wrapped 0x2DC notices are binary envelopes, not bare protobuf.
            var mapped = await LagrangeNoticeMapper.Map(e, context.BotUin.ToString(), async uid =>
                (await Lagrange.Core.Common.Interface.OperationExt.FetchStrangerByUid(context, uid)).Uin.ToString());
            if (mapped is not null) await PublishAsync(mapped);
        });

        // 注意:Lagrange 断言 handler 不能是静态方法,这里全部用实例 lambda 委托
        invoker.RegisterEvent<BotMessageEvent>(async (_, e) =>
        {
            if (ReferenceEquals(_session, session)) await OnMessageAsync(e, session);
        });
        invoker.RegisterEvent<BotGroupRecallEvent>(async (_, e) => await PublishAsync(new MessageDeletedEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Raw = e,
            MessageId = e.Sequence.ToString(),
            Channel = GroupChannel(e.GroupUin),
            SenderId = e.AuthorUin.ToString(),
            OperatorId = e.OperatorUin.ToString()
        }));
        invoker.RegisterEvent<BotFriendRecallEvent>(async (_, e) => await PublishAsync(new MessageDeletedEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Raw = e,
            MessageId = e.Sequence.ToString(),
            Channel = Channel.Direct(e.PeerUin.ToString()),
            SenderId = e.AuthorUin.ToString()
        }));
        invoker.RegisterEvent<BotGroupMemberIncreaseEvent>(async (_, e) => await PublishAsync(new MemberJoinedEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Raw = e,
            Channel = GroupChannel(e.GroupUin),
            UserId = e.MemberUin.ToString(),
            OperatorId = e.OperatorUin != 0 ? e.OperatorUin.ToString()
                : e.InvitorUin != 0 ? e.InvitorUin.ToString() : null
        }));
        invoker.RegisterEvent<BotGroupMemberDecreaseEvent>(async (_, e) => await PublishAsync(new MemberLeftEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Raw = e,
            Channel = GroupChannel(e.GroupUin),
            UserId = e.UserUin.ToString(),
            OperatorId = e.OperatorUin?.ToString()
        }));
        invoker.RegisterEvent<BotFriendRequestEvent>(async (_, e) =>
            await PublishAsync(new FriendRequestEvent
            {
                Platform = LagrangeMapper.PlatformId,
                SelfId = _session?.ActiveContext?.BotUin.ToString(),
                Raw = e,
                UserId = e.InitiatorUin.ToString(),
                Comment = e.Message,
                Token = e.InitiatorUid
            }));
        invoker.RegisterEvent<BotGroupJoinNotificationEvent>(async (_, e) =>
        {
            var notification = e.Notification;
            await PublishAsync(new PlatformEvent
            {
                Platform = LagrangeMapper.PlatformId,
                SelfId = _session?.ActiveContext?.BotUin.ToString(),
                Kind = QEventKinds.GroupJoinRequest,
                Channel = GroupChannel(notification.GroupUin),
                Raw = new QGroupJoinRequest
                {
                    Time = DateTimeOffset.Now,
                    SelfId = SelfUin().ToString(),
                    GroupId = notification.GroupUin.ToString(),
                    RequestId = ((long)notification.Sequence).ToString(),
                    UserId = notification.TargetUin.ToString(),
                    Comment = notification.Comment,
                    IsFiltered = notification.IsFiltered
                }
            });
        });
        invoker.RegisterEvent<BotGroupInviteNotificationEvent>(async (_, e) =>
        {
            var notification = e.Notification;
            await PublishAsync(new PlatformEvent
            {
                Platform = LagrangeMapper.PlatformId,
                SelfId = _session?.ActiveContext?.BotUin.ToString(),
                Kind = QEventKinds.GroupJoinRequest,
                Channel = GroupChannel(notification.GroupUin),
                Raw = new QGroupJoinRequest
                {
                    Time = DateTimeOffset.Now,
                    SelfId = SelfUin().ToString(),
                    GroupId = notification.GroupUin.ToString(),
                    RequestId = ((long)notification.Sequence).ToString(),
                    InviterId = notification.InviterUin.ToString(),
                    IsInvited = true,
                    UserId = notification.TargetUin.ToString()
                }
            });
        });
        invoker.RegisterEvent<BotGroupNudgeEvent>(async (_, e) => await PublishAsync(new PlatformEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Kind = QEventKinds.GroupNudge,
            Channel = GroupChannel(e.GroupUin),
            Raw = new QGroupNudge
            {
                Time = DateTimeOffset.Now,
                SelfId = SelfUin().ToString(),
                GroupId = e.GroupUin.ToString(),
                SenderId = e.OperatorUin.ToString(),
                ReceiverId = e.TargetUin.ToString(),
                DisplayAction = e.Action,
                DisplaySuffix = e.Suffix
            }
        }));
        invoker.RegisterEvent<BotGroupReactionEvent>(async (_, e) => await PublishAsync(new PlatformEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Kind = QEventKinds.GroupMessageReaction,
            Channel = GroupChannel(e.TargetGroupUin),
            Raw = new QGroupMessageReaction
            {
                Time = DateTimeOffset.Now,
                SelfId = SelfUin().ToString(),
                GroupId = e.TargetGroupUin.ToString(),
                UserId = e.OperatorUin.ToString(),
                MessageId = ((long)e.TargetSequence).ToString(),
                FaceId = e.Code,
                IsAdd = e.IsAdd
            }
        }));
        invoker.RegisterEvent<LgrEvents.BotOfflineEvent>(async (_, e) => await PublishAsync(new Sdk.BotOfflineEvent
        {
            Platform = LagrangeMapper.PlatformId,
            SelfId = _session?.ActiveContext?.BotUin.ToString(),
            Raw = e,
            Reason = $"{e.Reason}: {e.Tips?.Message}"
        }));
    }

    internal static PlatformEvent PrivateFileNotice(Lagrange.Core.Message.BotMessage message, PrivateFileEntity file, string self)
    {
        var isSelf = message.Contact.Uin.ToString() == self;
        var peer = (isSelf ? message.Receiver.Uin : message.Contact.Uin).ToString();
        return new PlatformEvent { Platform = LagrangeMapper.PlatformId, SelfId = self,
            Kind = QEventKinds.FriendFileUpload, Channel = Channel.Direct(peer),
            Raw = new QFriendFileUpload { UserId = peer, FileId = file.FileId,
                FileName = file.FileName, FileSize = file.FileSize, FileHash = file.FileHash,
                IsSelf = isSelf, SelfId = self, Time = DateTimeOffset.FromUnixTimeSeconds(message.Time) } };
    }

    private async Task OnMessageAsync(BotMessageEvent e, LagrangeSession session)
    {
        session.CachePushedMessage(e.Message);
        var active = _session?.ActiveContext;
        var selfUin = active?.BotUin ?? 0;
        var selfId = active?.BotUin.ToString();
        if (_reportSelfMessage || selfUin == 0 || e.Message.Contact.Uin != selfUin)
            await PublishAsync(LagrangeMapper.ToMessageEvent(e.Message, selfId))
                .ConfigureAwait(false);
        foreach (var file in e.Message.Entities.OfType<PrivateFileEntity>())
            await PublishAsync(PrivateFileNotice(e.Message, file, SelfUin().ToString()));
        if (e.Message.Contact is BotGroupMember member)
        {
            foreach (var file in e.Message.Entities.OfType<GroupFileEntity>())
                await PublishAsync(new PlatformEvent
                {
                    Platform = LagrangeMapper.PlatformId,
                    SelfId = selfId,
                    Kind = QEventKinds.GroupFileUpload,
                    Channel = GroupChannel(member.Group.GroupUin),
                    Raw = new QGroupFileUpload
                    {
                        SelfId = selfId,
                        Time = DateTimeOffset.FromUnixTimeSeconds(e.Message.Time),
                        GroupId = member.Group.GroupUin.ToString(),
                        UserId = member.Uin.ToString(),
                        FileId = file.FileId,
                        FileName = file.FileName,
                        FileSize = file.FileSize
                    }
                }).ConfigureAwait(false);
        }
    }

    internal async Task PublishAsync(BotEvent botEvent)
    {
        if (EventReceived is { } handler)
        {
            foreach (var subscriber in handler.GetInvocationList().Cast<Func<BotEvent, Task>>())
                await subscriber(botEvent).ConfigureAwait(false);
        }
    }

    private long SelfUin() => _session?.Context.BotUin ?? 0;

    private static Channel GroupChannel(long groupUin) =>
        new(groupUin.ToString(), ChannelType.Group) { GuildId = groupUin.ToString() };
}
