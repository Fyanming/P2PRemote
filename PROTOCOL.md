# P2PRemote 客户端 mux 信道与功能协议

本文档描述 ARQ 连接上的 mux 信道分配及功能信道的应用层协议（剪贴板、文件传输、端口映射、输入，以及 Agent 操作信道 4）。服务端协议（认证/打洞/中继）见 [server/PROTOCOL.md](server/PROTOCOL.md)。

底层 ARQ 提供按信道独立序号、可靠有序、自动分片/重传/去重；应用层消息大小不超过 32 MiB。同一信道上并发发送时，`ArqConnection.SendMessageAsync` 按信道串行化整条消息，避免分片交错。

## 1. 已批准信道表

| 信道 | 名称 | 状态 |
|---|---|---|
| 0 | Control（JSON 控制消息） | 已实现 |
| 1 | Video（H.264 Annex-B / 合成帧） | 已实现 |
| 2 | Input（输入事件） | 已实现（InputChannel / InputController / SendInput 注入） |
| 3 | Clipboard（剪贴板同步） | 已实现 |
| 4 | Terminal / AgentExec | 已实现（Host `Channel4Server` + 控制端 `AgentExecClient`；Agent-only 与视频生命周期解耦） |
| 5 | FileTransfer（文件传输） | 已实现 |
| 6 | Audio | 保留 |
| 7 | PortMapping（端口映射） | 已实现 |

代码以 `P2PRemote.Transport.MuxChannelIds` 为准。

## 2. 剪贴板协议（信道 3）

实现：`P2PRemote.Session.Clipboard`（`ClipboardSession`、`ClipboardWire`、`ClipboardDeduplicator`、`ClipboardSensitiveDetector`）。

### 2.1 帧格式

所有帧 21 字节公共头：

```
magic(2)="CL" | version(1)=1 | type(1) | flags(1) | clipboardId(16, Guid bytes)
```

`flags bit0 = sensitive`（仅 Offer 有效）。随后负载：

| type | 名称 | 负载 |
|---|---|---|
| 1 | Offer | `sourceLen(u16 LE) + sourceDeviceId(UTF8) + kind(u8:1文本/2PNG) + totalLength(i32) + chunkSize(i32) + chunkCount(i32) + sha256(32) + width(i32) + height(i32)` |
| 2 | Chunk | `chunkIndex(i32) + data(1..65536)` |
| 3 | Ack | `status(u8:0接受/1重复/2拒绝) + reasonLen(u16 LE) + reason(UTF8)` |
| 4 | Complete | `status(u8:0校验通过/1哈希不符/2超时)` |
| 5 | Cancel | 无 |

### 2.2 流程与限制

1. 发送方发 Offer；接收方校验结构/大小/像素限制与策略，回 Ack。
2. 接受后发送方按 64 KiB（固定 `chunkSize=65536`）顺序发 Chunk（最后一片可更短）；接收方可接收乱序分片。
3. 收齐后校验总长度与 SHA-256，回 Complete；哈希不符回 `1` 且不投递。
4. 限制：文本 ≤ 1 MiB；PNG ≤ 8 MiB、≤ 16,000,000 像素、单边 ≤ 8192；最多 2 个并发重组；重组 10 秒无活动超时清理并回 `Complete(2)`。
5. 去重：`clipboardId + SHA-256 + sourceDeviceId`，LRU 256 条、10 分钟过期；重复 Offer 回 `Ack(1)`。
6. 主机策略 `Off/Ask/Allow`：默认同账号 `Allow`、跨账号 `Ask`；`Ask` 无确认回调时拒绝（`approval_required`）。
7. 敏感内容：自动发送默认跳过（`SkippedSensitive`）；显式手动发送或设置页开关允许；仅在内存处理，不落盘、不记录内容日志。

## 3. 文件传输协议（信道 5）

实现：`P2PRemote.Session.FileTransfer`（`FileTransferHost`、`FileTransferClient`、`FileTransferWire`、`FileTransferPathSafety`）。

### 3.1 帧格式

| 帧 | 头部 | 负载 |
|---|---|---|
| Control | `0x01` + UTF-8 JSON | 字段：`type, requestId, transferId, path, offset, size, overwrite, resume, sha256, error, errorCode, entries, bytes`（snake/camel 与 DTO 一致：实际 JSON 字段为 camelCase，如 `requestId`、`transferId`） |
| Data | `0x02 + transferId(i32 LE) + offset(i64 LE)` | 文件数据 1..64 KiB（`FileTransferLimits.ChunkSize`） |

### 3.2 控制消息

客户端 → 被控端：

- `list {requestId, path}`：列目录（相对根目录的 `/` 路径，空串为根）。
- `mkdir {requestId, path}`：创建目录（上级需存在）。
- `download_open {requestId, path, offset}`：请求下载/断点续传。
- `upload_open {requestId, path, size, overwrite, resume}`：请求上传；被控端返回实际续传偏移。
- `upload_commit {transferId, sha256}`：完成上传并校验整文件哈希。
- `ack {transferId, bytes}`：下载方向收端累计确认绝对偏移（流控窗口）。
- `cancel {transferId}`：显式取消（被控端删除上传 `.p2premote-part`）。

被控端 → 客户端：

- `list_result {requestId, path, entries[{name,isDir,size,modified}], error, errorCode}`
- `mkdir_result {requestId, path, error, errorCode}`
- `download_opened {requestId, transferId, path, size, offset, error, errorCode}`
- `download_end {transferId, sha256, error, errorCode}`
- `upload_opened {requestId, transferId, offset, error, errorCode}`（目标已存在且未确认覆盖返回 `errorCode="exists"`）
- `upload_result {transferId, ok/error, errorCode}`（提交结果）
- `ack {transferId, bytes}`：上传方向被控端累计确认绝对偏移。

### 3.3 传输与安全

- 64 KiB 分片 + 2 MiB 发送窗口（收端每 ≥1 MiB 回 ack）；ARQ 负责丢包重传；整文件 SHA-256 校验。
- 断点：客户端本地/被控端目标旁使用 `<文件名>.p2premote-part`；下载按本地 part 长度请求偏移，上传由被控端返回已有 part 长度；显式取消删除 part，连接断开保留 part。
- 覆盖确认：目标存在且 `overwrite=false` 返回 `exists`，不写入/覆盖。
- 路径安全：拒绝绝对路径、盘符/UNC/ADS、`..`/`.`、非法字符、过深路径；逐段检查符号链接/重解析点；最终路径必须位于 `RootDirectory` 内；列表跳过符号链接。
- 限额/权限：`FileTransferHostOptions` 的 `Enabled / AllowUpload / AllowDownload / AllowMkdir / MaxFileSizeBytes(4GiB) / MaxListingEntries(10000) / MaxConcurrentTransfers(4) / MaxPathDepth(32)`。
- 错误码示例：`disabled, no_root, root_missing, absolute_path, path_traversal, path_escape, symlink_not_allowed, invalid_path, invalid_segment, segment_too_long, path_too_deep, not_found, not_directory, is_directory, too_large, too_many_entries, busy, invalid_offset, invalid_size, parent_not_found, exists, hash_mismatch, incomplete, io_error, protocol_error, timeout`。

## 4. 端口映射协议（信道 7）

实现：`P2PRemote.Session.PortMapping`（`PortMappingClient`、`PortMappingHost`、`PortMappingWire`、`TunnelStream`）。

### 4.1 帧格式

| 帧 | 头部 | 负载 |
|---|---|---|
| Control | `0x01` + UTF-8 JSON | `type, requestId, mappingId, targetHost, targetPort, enabled, nonLoopbackAuthorized, streamId, credit, reason, ok, error, errorCode` |
| Data | `0x02 + streamId(i32 LE) + length(i32 LE)` | TCP 数据 1..16 KiB（`PortMappingLimits.MaxChunkBytes`） |

### 4.2 控制消息

- `map_register {requestId, mappingId, targetHost, targetPort, enabled, nonLoopbackAuthorized}` → `map_result {requestId, mappingId, ok, error, errorCode}`
- `map_update {mappingId, enabled}`（停用时两端关闭该映射活动流）
- `map_unregister {mappingId}`
- `stream_open {mappingId, streamId}` → `stream_open_result {streamId, ok, error, errorCode}`
- `stream_data`（Data 帧）
- `stream_window {streamId, credit}`（接收方写入本地 TCP 后归还窗口额度）
- `stream_close {streamId, reason}`（`eof` 半关闭或 `error/...` 直接关闭）

### 4.3 限额与安全

- 16 映射/会话、16 流/映射、64 流/会话、16 KiB 分片、256 KiB 流窗口、目标连接超时 5000 ms（`PortMappingLimits`）。
- 两端默认 `127.0.0.1`；非回环监听需 `PortMappingClientOptions.AllowNonLoopbackListen + AllowedListenHosts` 且映射 `ExplicitNonLoopbackAuthorization=true`；非回环目标需 `PortMappingHostOptions.AllowNonLoopbackTargets + AllowedTargetHosts` 且映射显式授权；否则拒绝（`non_loopback_not_authorized / non_loopback_disabled / listen_not_whitelisted / target_not_whitelisted`）。
- 流打开失败码：`mapping_not_found, mapping_disabled, stream_limit, session_stream_limit, mapping_stream_limit, protocol_error, connect_timeout, connect_failed`。
- EOF 使用半关闭传播，错误/停用/删除主动发 `stream_close`；发送窗口由对端消费额度驱动，目标写阻塞会反压到本地 TCP 读取。

## 5. 输入协议（信道 2）

实现：`P2PRemote.Session.Input`（`InputEvent`、`InputChannel`、`InputSender`、`InputController`、`InputHostSession`、`IInputInjector`）与 `P2PRemote.Media.Windows.SendInputInjector`。

### 5.1 消息格式

每条消息严格 **20 字节**（无额外头，ARQ 负责可靠有序分片/重组）：

```
type(1) | button(1) | flags(1) | reserved(1) | x(int32 LE) | y(int32 LE) | wheel(int32 LE) | key(uint32 LE)
```

| 字段 | 说明 |
|---|---|
| type | 1=MouseMove、2=MouseButton、3=MouseWheel、4=KeyDown、5=KeyUp |
| button | MouseButton 事件：1=左、2=右、3=中、4=X1、5=X2 |
| flags | bit0=ButtonDown（MouseButton 按下，清零为抬起）、bit1=VirtualDesktop（坐标覆盖整个虚拟桌面，多显示器）、bit2=ExtendedKey（扩展扫描码）；其余位拒绝 |
| x/y | 归一化绝对坐标 [0, 65535]；flags 含 VirtualDesktop 时覆盖虚拟桌面（多显示器），否则覆盖主屏，对应 Win32 `MOUSEEVENTF_ABSOLUTE` / `MOUSEEVENTF_VIRTUALDESK` |
| wheel | 滚轮增量（非 0，绝对值 ≤ 12000，单位同 `WHEEL_DELTA=120`） |
| key | 低 16 位扫描码、高 16 位虚拟键码（两者至少一个非 0）；`InputEvent.PackKey(scan, vk)` |

### 5.2 边界校验与传输行为

- 接收端要求消息长度恰为 20 字节且字段合法；长度/类型/按键/坐标/滚轮/标志位非法一律按 `InvalidDataException` 丢弃并计数，不中断会话。
- 控制端 `InputSender`：非阻塞投递、单后台发送循环；连续 `MouseMove` 合并为最新位置并按约 8ms（125Hz）限速；按键/按键抬起/滚轮/鼠标按键会先刷出待发移动以保持顺序；极端背压（队列 512）丢最旧事件并计数。
- 控制端 `InputController` 闸门：仅「控制模式 + 已连接 + 未暂停」发送事件；切到仅观看、暂停控制、焦点丢失、断开时自动释放所有已按下的键与鼠标键（发送对应 KeyUp/MouseButton up）。`AllowShortcuts` 关闭时不转发 Ctrl/Alt/Win 修饰键及其组合，Shift 与普通字符仍可输入。
- 被控端 `InputHostSession`：支持权限开关（`Enabled`）、暂停（`Paused`）、每秒事件上限（默认 4000）；日志只记录状态与计数，不记录按键内容或坐标明细。

### 5.3 被控端注入（Windows）

- `SendInputInjector` 仅允许在交互式桌面会话使用：进程不在 Session 0、`Environment.UserInteractive`、窗口站可见且可打开输入桌面（`OpenInputDesktop`）；否则 `IsAvailable=false` 并拒绝注入。
- 鼠标：绝对坐标 + `MOUSEEVENTF_MOVE|ABSOLUTE`（按标志追加 `VIRTUALDESK`）；按键/滚轮前如光标不在事件坐标先移动到该位置；左/右/中/X1/X2 与滚轮分别映射对应 `MOUSEEVENTF_*`。
- 键盘：有扫描码时用 `KEYEVENTF_SCANCODE`（扩展键追加 `KEYEVENTF_EXTENDEDKEY`），无扫描码时用虚拟键码；KeyUp 追加 `KEYEVENTF_KEYUP`。真实被控端按当前输入法（IME）处理按键（与物理键盘一致）。
- 权限校验失败、系统拒绝或 `SendInput` 返回失败时返回错误（仅含 Win32 错误码/消息），由主机计数并限频记录。
- 控制端 WPF 在原生视频子窗口上捕获鼠标/键盘/滚轮并映射为归一化坐标；控制/观看切换、暂停控制、焦点丢失释放与快捷键说明已接线。

## 6. 预留/未实现

- 信道 4（`Terminal / AgentExec`）协议消息（`agent_hello`/`exec_request`/`exec_output`/`exec_exit`/`exec_cancel`/`exec_waiting_confirm`/`exec_admin_request`/`job_status`/`agent_error` 等）见 Agent 操作设计与 `README.md` §6；已由 `Channel4Server` / `AgentExecClient` 实现并接入 WPF Host 与生产 CLI。
- 信道 6 音频：保留编号。
- 剪贴板/文件传输/端口映射的被控端宿主（Agent）不在 WPF 控制端内；WPF 控制端已接线三功能面板与设置策略。
- Agent-only 会话（仅打开信道 4、不发 `start_video`）不依赖视频；视频 `start_video` 15s 超时或视频异常只结束视频任务，不取消信道 4/不杀作业（会话由连接断开/用户停止驱动）。


## 7. 控制信道 0：视频路径策略与中继自适应（2026-12-26）

信道 0 仍为 UTF-8 JSON 控制消息，新增字段均可选、向后兼容。实现：`P2PRemote.Session.VideoStreamPolicy`、
`RelayAdaptiveBitrateController`、`RemoteSessionHost`、`RemoteSessionController`、`App/ViewModels/RemoteViewModel`。

### 7.1 消息字段

| 消息 | 新增/相关字段 | 语义 |
|---|---|---|
| `start_video`（控制端→被控端） | `path`: `relay`/`direct`/`lan`；`width`,`height`,`fps`（请求目标） | 控制端告知协商路径与期望分辨率/帧率；被控端以自身协商路径为准。请求 `width/height/fps` 参与目标计算（在路径上限内按请求盒等比适配源）；路径缺失/`unknown` 时 **fail-closed 按 relay 保守上限**（不按直连 4K） |
| `hello`（被控端→控制端） | `path`,`width`,`height`,`fps`,`bitrateKbps`,`degraded`,`message`,`maxWidth`,`maxHeight`,`maxFps` | `width/height/fps` 为应用路径策略后的**实际输出**（含请求分辨率）；`degraded=true` 表示已显式降级；`message` 为可读降级/策略提示 |
| `video.policy`（被控端→控制端，新增类型） | 同上（`path`,`width`,`height`,`fps`,`bitrateKbps`,`degraded`,`message`,`reason`,`maxWidth`,`maxHeight`,`maxFps`） | 路径策略生效、请求分辨率/帧率变更或自适应调整后下发；控制端更新路径/实际分辨率/目标码率/降级提示；编码器按策略重建失败时回滚/标记 `degraded=true` 并以 `reason=encoder_rebuild_failed` 显式下发，不假报新参数 |
| `video.params`（控制端→被控端，新增类型） | `fps`（可选） | 会话中动态调整目标帧率；被控端按路径上限裁剪（超限显式降级），重建策略编码器成功后才生效并回 `video.policy(fps=...)`，重建失败回滚旧策略并回 `video.policy(reason=encoder_rebuild_failed)` |
| `display.result`（被控端→控制端） | `degraded`,`message` | 显示模式请求超过当前路径上限（或路径 `unknown` 按 relay fail-closed）时，被控端按上限等比降级并回执显式提示（如中继请求 3840×2160@60 → 2560×1440@60） |

### 7.2 路径策略（D 中继策略）

| 路径 | 分辨率/帧率上限 | 码率 | 降级提示 |
|---|---|---|---|
| Relay（`relay`，低带宽档） | 绝对上限 **2560×1600@60**；低带宽初始档 **1280×720@15**（请求盒/源等比 fit 且偶数尺寸） | 初始 **100 kbps**，自适应范围 **64–800 kbps** | `degraded=true` + `message` 明确写明低带宽初始档、请求/源尺寸与降级结果（非静默） |
| WAN Direct / LAN Direct | **3840×2160@60**（≤2.5K 分辨率允许最高 120fps） | 使用 Host 配置码率（默认 20 Mbps，不做中继自适应） | 直连 4K60 不降级、无提示（按控制端请求分辨率输出时不视为降级，但给出提示） |
| 未知/缺失（`unknown`） | **按 Relay 低带宽保守策略 fail-closed**（初始 ≤1280×720@15，上限 2560×1600@60） | 初始 100 kbps / 自适应 64–800 kbps | `degraded=true`、`message` 含「链路路径未知，按中继保守策略 fail-closed」与低带宽档提示 |

- 被控端在收到 `start_video` 后、发送 `hello` 与首帧前应用策略：Relay 时重建编码器（低带宽初始档目标尺寸/帧率/100kbps，
  输入源尺寸通过 D3D11 VideoProcessor 缩放；软件路径同样以目标尺寸编码），并请求关键帧；
- 首帧等待（控制端）：慢网 8s 提示、超时阈值 30s（覆盖 ~100 kbps 下 200KB 首帧约 16.3s）；等待期间每 6s 自动重试 `request_keyframe` 并更新等待详情/低带宽降级提示；超时不单方面断开，可继续等待或重试；
- 控制端分辨率选择超过 Relay 上限时，先提示再请求，被控端返回 `display.result(degraded=true,message=...)` 明示降级；
- WPF：顶部路径（LAN Direct/WAN Direct/Relay）、实际分辨率 chip、实际接收码率 chip、网络胶囊（路径/延迟/实际 fps/实际码率）、
  Relay/降级提示条（`LinkPolicyNoticeText`）持续显示；4K 请求降级时以警告 toast + 提示条显示原因。
- E2E 身份前置（NEW-R5-01）：WAN 连接前，控制端（App `AuthService`/CLI）与被控端（HostAgent/AgentHostRunner）都必须持有本机 `DeviceIdentity`
  并已通过 Auth `/api/device/identity` 登记公钥；`ConnectionNegotiator` 构造必须传入该身份（Punch 响应据此签发/校验 `e2e=true` 的 offer 与 PPE1）。
  未登记或未传身份时 Punch 下发 `e2e:false`，`RequireE2E=true` 以 `PEER_E2E_UNAVAILABLE` fail-closed 拒绝（WPF Host 与 App WPF 远控均如此）。

### 7.3 中继自适应码率/画质（Host 发送侧，1s 采样）

输入：实测发送背压（`SendAsync` 耗时）、ARQ 重传率（`ΔRetransmits/ΔPacketsSent`）、RTT、`InFlight/Cwnd`、实际发送码率。

| 判定 | 阈值 | 动作 |
|---|---|---|
| 拥塞 | 重传率 > 5% 或 RTT > 400ms 或平均发送背压 > 250ms 或单帧 > 800ms 或 InFlight ≥ 0.9×Cwnd | 1.5s 冷却后先降码率：`×0.7`（初始 100 → 70 → 64，最低 64 kbps） |
| 极限拥塞（码率已 64k） | 同上 | 降帧率：60→30→15→10→5fps（低带宽初始 15 起为 15→10→5） |
| 极限拥塞（码率 64k + 最低帧率） | 同上 | 降分辨率缩放：100%→75%→50%→25%（低带宽基准 1280×720，25% 即 320×180，仍 ≤2560×1600） |
| 健康 | RTT < 200ms 且重传率 < 1% 且平均背压 < 100ms（单帧 < 300ms） | 连续 5s 后每 5s 上探 +50kbps，最高 800kbps；分辨率/帧率不自动上探 |
| 中间态 | 不满足健康也不满足拥塞 | 重置稳定计数，不调整 |

每次变更输出 `[adaptive] ...` 日志（含原因/旧值→新值），重建策略编码器并下发 `video.policy`（`degraded` 与低带宽档 `message` 同步更新）。
