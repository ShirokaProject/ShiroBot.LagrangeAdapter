# ShiroBot LagrangeAdapter

基于 LagrangeV2 的进程内 QQ 适配器。

## 在适配器内触发扫码

登录、二维码获取和会话保存都由适配器完成，不需要额外插件。适配器直接复用 SDK 的 `IPluginActionProvider` 契约。

启用支持适配器 Action 的宿主后：

1. 将 `AutoLogin` 设为 `false`，启动适配器实例。
2. 在 Dashboard 的适配器实例配置窗口打开“QQ 登录”，点击“获取二维码”，或在宿主控制台执行：

```text
adapter actions <实例 ID>
adapter action <实例 ID> qr-login
```

掉线后重新扫码或手动登录会重新生成设备名称、GUID 和 AndroidId，清空旧 Qimei、账号状态与登录票据，使用全新的协议上下文。每次重新获取二维码都会生成新的设备资料，登录成功后保存新会话。

## 原始 Protobuf 消息

通过 QQ Model 的 `IQRawMessageApi.GetRawMessageAsync(scene, peerId, messageId)` 获取调试字符串，
要求 ShiroBot／SDK 1.0.6。Lagrange 内部按 NtProto schema 格式化 `trpc.msg.olpush.Msg` 字段，附完整原文 Base64；
字段解码失败时仍保留 Base64。Model 不包含 Proto 类型或 schema，插件直接展示文本即可。
最近 4096 条接收消息按适配器实例缓存；缓存未命中时直接查询群聊或私聊历史，不下载媒体。
私聊引用同时支持服务端序号和客户端序号；精确查询返回空记录（包括 `100000301`）或未找到目标时，
按服务端游标翻页查找最近最多 300 条漫游记录，仅返回当前私聊中序号匹配的消息，其他协议错误照常抛出。
临时会话只支持已缓存消息。配套 RawMsg 0.2.3 的 `#rawmsg` 可查看当前或引用消息的字段树和完整 Base64。

## 视频封面

发送视频时按视频的显示比例处理封面，包含旋转信息。外部封面比例不一致时居中裁切，比例一致时保留原图；无法截帧时生成相同比例的备用封面。处理封面不会改写视频文件。

FLV 文件（包括后缀误标为 `.mp4` 的文件）支持独立探测宽高：优先读取 `onMetaData`，缺失时尝试 H.264 SPS；能读取到的元数据时长也会保留。此路径不依赖 FFmpeg，但暂不支持 FLV 截帧，未指定外部封面时仍使用匹配视频比例的黑色备用封面。

## 编译与许可证
本项目通过 Git 子模块固定 [ShirokaProject/Lagrange.Core](https://github.com/ShirokaProject/Lagrange.Core/tree/net11-async2) 的内核版本。首次检出后运行 `git submodule update --init --recursive`。

版权均归 LagrangeDev 所有，如存在侵权或不当之处，请联系删除。

许可证为 **GPL-3.0-or-later**，见 [LICENSE](LICENSE)，保留上游来源和作者信息。
