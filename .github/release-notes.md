Lagrange.Core V2 进程内 QQ 适配器，适用于 .NET 11 / ShiroBot SDK 1.0.6。

- 支持扫码、账号密码和保存会话快速登录，二维码可输出到控制台。
- 支持自定义 AppInfo、设备名称、PC 签名及 AndroidPhone / AndroidPad 的三接口签名服务；可从签名服务获取 AppInfo。
- 登录页支持滑块结果、短信二次验证和设备验证链接。独立免密码短信登录为实验入口，尚未完成真实登录验证；Android 扫码不支持。验证流程需要签名服务支持对应模块。
- 多实例会话分别保存到 config.toml 对应实例的 session_store；登录后删除二维码 PNG。
- 已接入上游现有消息、群管理、文件、事件等能力，具体范围见 docs/CAPABILITIES.md。

下载 ShiroBot.LagrangeAdapter.zip，解压后将 ShiroBot.LagrangeAdapter.dll 安装到宿主。配置与 AppInfo 示例见仓库 docs/examples/。

自定义登录页面和适配器 Action 需要支持相应入口的宿主 / Dashboard；仓库 docs/integration/ 提供接入补丁。控制台自动登录不依赖自定义页面。完整程序集回收仍可能要求重启宿主。

运行库使用 .NET 11 Runtime Async V2；许可证 GPL-3.0-or-later。构建与离线回归检查通过，在线能力受账号权限、登录状态和签名服务影响。

本版修复宿主沙箱中登录、短信和滑块按钮无法提交的问题，并支持输入框回车。Android 验证仅需 Ticket，也可直接粘贴结果 JSON；默认使用 https://ticket-helper.shiroka.org/，无需本机 helper 服务。Android 与 Mac 的设备配置 relay 使用现有签名地址的 SSE/HTTP 通道。

## v0.1.34

- 新增 Linux 3.2.36-55723、iPad 9.5.0 和 iPhone 9.5.0 内置 AppInfo 预设，支持在配置页选择 iPhone 协议。

## v0.1.33

- 新增 `Linux 3.2.36-55173` 内置 AppInfo 预设与自动 O3 Token Relay：登录阶段不阻塞，支持无 token 直连（兼容 Yogurt/Milky 等第三方签名服），上线后在签名服支持 Relay 时自动通过 `SsoEstablishShareKey` / `SsoSecureAccess` 获取并续期 O3 `device_token`。
- 修复陌生人/UID 查询偶发触发 OIDB 316（`one of uid/openid is invaild`）的问题，并新增可选的签名请求/响应日志开关（`log_sign_traffic`）。

## v0.1.32

- 修复 PC/Mac/iPad 密码登录触发「新设备验证（`LOGIN_ERROR_NEW_DEVICE`）」时无限重试、验证链接不断跳转并触发 `150022040` 频繁操作风控的问题：修正 `Lagrange.Core` 中 `StrNtSuccToken` 判空取反错误，改用可取消的单并发异步轮询 `NewDeviceVerifyFlow`，验证失败或返回非 `OK` 时立即终止而不再重复拉取新链接。
- 改进 Mac `7.0.5-55173` 无签冷启动 `BootstrapMacTokenAsync`：向 `relay/events` 附加 `bootstrap=1` 参数避免服务端误发需要 A2/D2 的 `SsoSecureA2Establish`，且在预登录发送失败时尽力回报 `relay/result` 以清除服务端缓存的待处理任务。

## v0.1.31

- 修复多实例共用 `config.toml` 时数据目录冲突导致的「实例数据目录已被其他实例使用，请勿同时启动同一实例」报错：各实例按实例 ID 隔离到 `data/<实例ID>/`（不安全目录名或隐式单实例自动回退至独立的 `data/<GUID>/`），并规范化排他锁路径、加固异常/取消及清理阶段的文件锁释放。
- 新增「上报自身消息」配置开关（`report_self_message`，默认关闭）：关闭时不向宿主上报机器人自身发送的消息事件，同时保留消息缓存与推送监听以保证回复、撤回与转发功能正常。

## v0.1.30

- 修复移动端（iPad / Android / Harmony）点赞陌生人失败：按好友/陌生人区分 `source`（`1`/`5`）及 `mac` 尾字节（`0x31`/`0x35`），与 `icqq` 协议保持一致。
- 修复 `StopAsync` 和 `ClearConnectionAsync` 无限等待导致宿主重启卡死的问题，增加 5 秒超时保护。
- 登录/快速登录后若 `BotInfo.Name` 为空，自动通过 `FetchStranger(BotUin)` 补齐自身昵称并写入会话。
- QQ 登录页新增「最近日志」面板（保留最近 40 条脱敏协议日志），方便直接查看登录失败原因。
- 静默忽略旧版 AppInfo 中上游 V2 不再存在的 `NTLoginType` 字段警告。

## v0.1.29

- 修复嵌套聊天记录无法展开的问题，按文件名读取同一转发包中的子记录，保留标题和预览。
- 收到卡片时按需读取内容，发送时将各层记录合并提交。外层卡片内最多展开三层，超出后不再读取或上传其中的媒体。
- 支持从旧版群图片的 CustomFace 消息段读取图片地址。

## v0.1.28

- 新增 Mac `7.0.5-55173` AppInfo 预设与完整签名/Token Relay 支持：统一走 `$BASE/api/sign/sec-sign`（Yogurt PC 规范）与 `$BASE/relay/{register,events,result}`，支持零 token 登录前无签冷启动 `SsoEstablishShareKey` 与在线 `SsoSecureA2Establish` 自动续期（已实测通过扫码上线并获取 48h 有效 token）。
- 彻底移除废弃配置项 `keystore_path` 及旧版 `keystore.json` 自动迁移逻辑，统一使用实例配置 `session_store` 持久化会话，二维码临时图与闪传目录直接使用实例配置目录。
- 修复 iPad 获取 Cookie / CSRF Token 时误用 PC `0x102a/1` ClientKey 接口导致的 `319: rule type not match appid`：移动端改用原生 `0x9a2/12`（携带当前 AppId、SubAppId 和设备 GUID，按十六进制编码二进制 ClientKey），iPad 域名 Cookie 使用原生 p_skey 与 CSRF 共用的 SKey；音乐取票同步使用对应平台的 ClientKey。
- 修复已有旧会话在切换 iPad / Harmony 协议或更换签名服务导致 GUID 不一致时直接阻塞实例启动的问题：现自动忽略不匹配的旧会话并按当前签名设备 GUID 初始化空会话进入待登录状态（原会话文件在重新登录成功前保持不变），可直接打开登录页重新登录。
- `send_like` 按登录平台选择接口：Linux / macOS / Windows 使用 PC OIDB 路径，Android / Android Pad / Android Watch / iPad（iOS）/ Harmony 使用移动端 `VisitorSvc.ReqFavorite`，并检查业务回包，修正移动端调用 PC 接口返回 `319: rule type not match appid` 的问题。

## v0.1.27

- 修复 iPad 9.3.86 合并转发（`SsoSendLongMsg`）、私聊撤回、已读上报等未在 iPad SDK 白名单内的命令被错误发往签名服务导致失败的问题：`LagrangeIpadSignProvider` 切换为对齐 iPad 9.3.86 原生 574 条签名命令表，且空 body 直接返回 `null`。

## v0.1.26

- 滑块验证恢复使用外部辅助链接（`https://ticket-helper.shiroka.org/`），移除适配器本机回环滑块服务。
- 登录页滑块验证保持单一 JSON 结果输入框（粘贴结果 JSON 提交即可，不再拆分 Ticket/Randstr 输入框）。

## v0.1.25

- 新增 iPad 9.3.86 与 Harmony 9.2.71（O3-only）协议支持、内置 AppInfo 预设与统一扁平 `/appinfo` + 远端 `Guid` 对齐。
- 登录验证改为适配器内建本机滑块页（不再依赖外网 ticket-helper），支持直接粘贴验证 JSON，且密码仅在登录页输入、不写入配置。
- 新增音卡签名地址配置（`music_sign_server` / `music_sign_token`），发送未签名 QQ 音乐卡片时自动签名。

## v0.1.24

- QQ 服务器选择时，单次 Ping 探测超时从 1 秒延长到 60 秒。连接关闭时会取消正在进行的探测。

## v0.1.23

- 修复带 QQ 网页预览的链接消息正文为空的问题，适配器会正常收到原始 URL。

## v0.1.22

- 重新扫码或手动登录时生成全新设备资料和协议上下文；串行化二维码轮询，并避免旧连接在取消后继续工作。
- 修正视频封面比例、旋转和裁切；FLV 即使无法截帧，也会探测可用的尺寸和时长并生成匹配比例的备用封面，不改写视频文件。
- 合并 Lagrange.Core 上游至 `5cb9e8eb`：修复嵌套转发、好友分页分组和 @全体成员发送异常，保留本地媒体预处理与缺失字段容错。
