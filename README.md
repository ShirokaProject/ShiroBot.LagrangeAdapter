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

## 编译与许可证
本项目通过 Git 子模块固定 [ShirokaProject/Lagrange.Core](https://github.com/ShirokaProject/Lagrange.Core/tree/net11-async2) 的内核版本。首次检出后运行 `git submodule update --init --recursive`。

版权均归 LagrangeDev 所有，如存在侵权或不当之处，请联系删除。

许可证为 **GPL-3.0-or-later**，见 [LICENSE](LICENSE)，保留上游来源和作者信息。

## 上传链路

在 Dashboard 的「扩展 → 上传链路」中选择图片、语音、视频、视频封面或普通文件，勾选所需的链路并用上下箭头排序。每种媒体至少保留一条。保存后只更新当前实例的 `media_upload_mode`，后续上传立即生效。

| 候选 | 配置值 | 行为 | 适用范围 |
| --- | --- | --- | --- |
| Highway HTTP | `highway` | 每片 1 MiB，顺序发送 | 富媒体和普通文件 |
| HTTP 512 KiB | `http512` | 每片 512 KiB，顺序发送 | 富媒体和普通文件 |
| HTTP 并发 | `parallel` | 首尾片独立发送，中间片并发，按服务端返回的缺失区间补传 | 富媒体和普通文件 |
| Highway TCP | `tcp` | 连接复用、心跳检查、滑动窗口发送和断线续传 | 富媒体和普通文件 |
| 闪传 | `flash` | HTTP 分片上传 | 富媒体 |
| QUIC | `quic` | MsQuic HTTP/3 | 富媒体 |

`highway_concurrent` 控制每个实例同时上传的 Highway 文件数，也决定 TCP 和并发 HTTP 的单文件窗口，窗口最多 10 片。设为 1 可关闭同一文件内的并发。源流需要已知长度且支持回读。上传前顺序预扫一次计算哈希，再按偏移读取分片。网络资源需要先下载为可回读的流。

### 测速

选择用户或群，填写接收号码，选择图片、语音、视频、视频封面或普通文件。选择一条链路单测，或用「全部对比」顺序测试当前样本支持的所有链路。每条链路生成同类等大小、内容不同的样本，普通文件模式会按文件提交并保留在目标群文件列表中。确认后才会发送。停止测速不会撤回已提交的消息。

语音使用约 6 秒的低音量 SILK 噪声。视频为 2 秒 MP4，通过 free 区块填充。视频与 PNG 封面一起发送，配套部分固定走 Highway，仅所选部分计入上传耗时和吞吐量。

图片和封面可选约 64 KiB、1 MiB、3 MiB 或 6 MiB。视频和普通文件还支持更大档位及自定义 0.0625 至 1024 MiB，按 KiB 取整。普通文件为随机内容的 .bin 文件。大于 6 MiB 时逐块写入临时文件，单条链路结束即删除。QQ 实际可接受的大小取决于目标和账号。建议用 6 MiB 测试中间片并发。测速不触发备用链路。冷连接模式使用独立连接池。预热模式先对同一源发送 HEAD 或 TCP 回声，服务端可能关闭连接。连续模式每条链路独立冷启动 3 或 5 次，遇到失败停止该链路。每轮都会实际发送消息。

首包准备包含初次建连、排队和封包，不含单列的预热。传输速度从首次向传输流写入正文算到上传确认，包括后续重连、并发建连和重试。综合速度按整个上传阶段计算，含预热。总耗时还包括预扫、协商和提交。连续模式显示成功传输的算术平均值及传输速度中位数，秒传和失败不计入速度。

### 配置示例

```toml
highway_concurrent = 4
media_upload_mode = "image=tcp,parallel,highway;voice=highway,flash;video=quic,tcp,flash;cover=http512,highway;file=parallel,tcp,highway"
```

业务上传失败时从头切换到下一条链路，取消或消息提交失败不切换。旧版四项配置省略 `file` 时，普通文件继续使用串行 Highway HTTP。仅填 `tcp`、`parallel` 或 `http512` 时，该链路应用于所有类型。保留旧版单值行为。

| 值 | 图片 | 语音 | 视频 | 封面 | 普通文件 |
| --- | --- | --- | --- | --- | --- |
| `auto`（默认） | macOS 或无动态编译时走闪传，其余走 Highway HTTP | Highway HTTP | 闪传 | Highway HTTP | Highway HTTP |
| `highway` | Highway HTTP | Highway HTTP | 闪传 | Highway HTTP | Highway HTTP |
| `flash` | 闪传 | 闪传 | 闪传 | Highway HTTP | Highway HTTP |
| `quic` | QUIC | QUIC | QUIC | QUIC | Highway HTTP |

### MsQuic 运行环境

`quic` 通过 .NET HttpClient 在宿主进程中使用 MsQuic。每个 QQ 会话复用自己的连接池，按服务端协商的分片大小顺序发送。需要系统支持 MsQuic 2、TLS 1.3 和 UDP 443。QUIC 请求强制使用 HTTP/3。该协议失败后仅按配置尝试下一条链路。普通文件不使用这条富媒体通道。

上传链路页根据宿主进程的系统和架构显示排查步骤。Windows 11 和 Windows Server 2022 及更新系统通常使用 .NET 自带的 MsQuic。

优先使用系统包管理器维护 MsQuic。macOS 推荐 `brew install libmsquic`，Linux 推荐在运行 ShiroBot 的系统或容器内配置对应发行版的软件源后安装 `libmsquic`。

仅在无法使用包管理器时，展开「无法使用包管理器？备用安装（不推荐）」。确认后下载与进程架构匹配的库，校验 SHA-256，写入适配器 config.toml 同目录。不会覆盖同名文件。原生库独立分发，不包含在 Adapter 内。使用备用安装时需自行维护安全更新。

- macOS 12+ Intel 和 Apple Silicon 使用[独立 Release](https://github.com/ShirokaProject/ShiroBot.LagrangeAdapter/releases/tag/msquic-macos-2.6.5) 中的 `libmsquic.dylib`，静态链接 OpenSSL 3.5.9，未经过 Apple 公证。
- Debian 12+、Ubuntu 24.04+ 的 x64、ARM64 进程需具备 /usr/bin/dpkg-deb。备用下载使用微软 Debian 12 软件源的 MsQuic 2.6.5，校验安装包和库文件，保存为 `libmsquic.so.2`。需系统提供 OpenSSL 3 和 libnuma1。

下载后请完整重启 ShiroBot。系统库优先，适配器仅在系统查找失败时尝试已校验的本地库。若宿主在适配器之前检测 QUIC，请优先按系统方式安装。

macOS 使用 Homebrew 安装依赖后，在宿主启动前设置动态库路径和 HTTP/3 开关。已运行的宿主可能缓存了不可用状态，需要重启。以下命令在 ShiroBot 目录下执行。

```sh
brew install libmsquic
export DYLD_LIBRARY_PATH="$(brew --prefix libmsquic)/lib${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
export DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP3SUPPORT=1
./ShiroBot
```

已安装运行库时，也可以在仓库根目录运行 `./scripts/start-macos-quic.sh /opt/shirobot` 启动宿主。先结束原有进程，避免启动两个实例。
