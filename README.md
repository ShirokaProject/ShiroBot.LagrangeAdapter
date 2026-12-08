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

## 原始 Protobuf 消息

通过 QQ Model 的 `IQRawMessageApi.GetRawMessageAsync(scene, peerId, messageId)` 获取调试字符串，
要求 ShiroBot／SDK 1.0.6。Lagrange 内部按 NtProto schema 格式化 `trpc.msg.olpush.Msg` 字段，附完整原文 Base64；
字段解码失败时仍保留 Base64。Model 不包含 Proto 类型或 schema，插件直接展示文本即可。
最近 4096 条接收消息按适配器实例缓存；缓存未命中时直接查询群聊或私聊历史，不下载媒体。
临时会话只支持已缓存消息。配套 RawMsg 0.2.2 的 `#rawmsg` 可查看当前或引用消息的字段树和完整 Base64。

## 编译与许可证
本项目通过 Git 子模块固定 [ShirokaProject/Lagrange.Core](https://github.com/ShirokaProject/Lagrange.Core/tree/net11-async2) 的内核版本。首次检出后运行 `git submodule update --init --recursive`。

版权均归 LagrangeDev 所有，如存在侵权或不当之处，请联系删除。

许可证为 **GPL-3.0-or-later**，见 [LICENSE](LICENSE)，保留上游来源和作者信息。
