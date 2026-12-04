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

## 网站 Cookie

适配器的 `IQSystemApi.GetCookiesAsync(domain)` 负责协议取票和网站换票，调用方无需处理
clientKey 或启动浏览器。OneBot 插件现有的 `get_cookies` / `get_credentials` 会调用同一实现。

- `connect.qq.com` / `cgi.connect.qq.com`：返回图床上传所需 Cookie；两个域名使用
  `connect.qq.com` 的凭据。iPad AppInfo 使用已验证的 legacy `0x102a` 域名取票协议。
- `y.qq.com`：通过当前 Lagrange 会话的 `FetchClientKey()`，完成 QQ 互联登录、必要权限授权，
  再请求 `QQConnectLogin.LoginServer.QQLogin`，返回包含 `qqmusic_key` / `qm_keyst` 的 Cookie。
  不请求可选好友权限；Cookie 只在当前适配器会话内存中缓存，按到期时间提前更新，账号变化后重新换票。

OneBot 示例：`POST /get_cookies`，请求体 `{"domain":"y.qq.com"}`，响应为 `data.cookies`。
应沿用 OneBot 实例的访问令牌。需要有效 QQ 协议登录；如果腾讯要求扫码或验证，接口返回失败，
不会伪造音乐会话。QQ 音乐换票已通过 PC 会话实测；iPad 音乐换票仍取决于该会话能否成功获取 clientKey。

## 编译与许可证
本项目通过 Git 子模块固定 [ShirokaProject/Lagrange.Core](https://github.com/ShirokaProject/Lagrange.Core/tree/net11-async2) 的内核版本。首次检出后运行 `git submodule update --init --recursive`。

版权均归 LagrangeDev 所有，如存在侵权或不当之处，请联系删除。

许可证为 **GPL-3.0-or-later**，见 [LICENSE](LICENSE)，保留上游来源和作者信息。
