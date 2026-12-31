# P2PRemote 客户端 mux 信道与功能协议

本文档描述 ARQ 连接上的 mux 信道分配及 4 个功能信道的应用层协议（剪贴板、文件传输、端口映射、输入）。服务端协议（认证/打洞/中继）见 [server/PROTOCOL.md](server/PROTOCOL.md)。

底层 ARQ 提供按信道独立序号、可靠有序、自动分片/重传/去重；应用层消息大小不超过 32 MiB。同一信道上并发发送时，`ArqConnection.SendMessageAsync` 按信道串行化整条消息，避免分片交错。

## 1. 已批准信道表

| 信道 | 名称 | 状态 |
|---|---|---|
| 0 | Control（JSON 控制消息） | 已实现 |
| 1 | Video（H.264 Annex-B / 合成帧） | 已实现 |
| 2 | Input（输入事件） | 已实现（InputChannel / InputController / SendInput 注入） |
| 3 | Clipboard（剪贴板同步） | 已实现 |
| 4 | Terminal / AgentExec | 预留（WPF 占位 TODO） |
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

- 信道 4 终端（`Terminal / AgentExec`）：仅保留编号，待接入。
- 信道 6 音频：保留编号。

## 7. 显示控制扩展（信道 0 display.request / display.result）

在既有 `display.request {requestId, action, ...}` → `display.result {requestId, action, ok, error, display}` 基础上新增动作与字段（旧对端忽略未知 action/字段）。`display` 为被控端 `DisplayState`（含 `width/height/refreshHz/scalePercent/monitorOff/modeTemporary/displayName/captureSource`，缩放回执另带 `scaleSource`）。

### 7.1 `set_scale`：被控端屏幕缩放（Windows 显示 DPI 档位）

- 控制端 → 被控端：`{"type":"display.request","requestId":"n","action":"set_scale","scalePercent":125}`；档位 `100/125/150`（协议支持 100–300，可扩展）。
- 被控端执行：Windows DisplayConfig API 无公开 per-monitor DPI 写入接口（`DISPLAYCONFIG_SCALING` 为显示模式缩放而非 DPI），降级为写 `HKCU\Control Panel\Desktop\WindowMetrics\AppliedDPI` + 广播 `WM_SETTINGCHANGE`；回读用 `shcore GetDpiForMonitor(MDT_EFFECTIVE_DPI)`。
- **已知限制（待实机验证）**：已运行进程与当前桌面会话可能需注销后完全生效；回执 `ok=true` 仅代表注册表写入成功，`display.scalePercent` 为回读实际生效值，回读 ≠ 请求值时控制端如实提示。
- 还原：原值记入内存与恢复日志（`display-restore.json`，崩溃恢复同样还原）；会话结束默认还原，可由被控端配置 `restore_display_scaling`（默认 true）关闭。

### 7.2 `list_monitors` / `set_monitor`：多屏列表与采集目标切换

- `{"action":"list_monitors"}` → `display.result.monitors[]`：`{index, deviceName, friendlyName, isPrimary, active, isCurrentCaptureTarget, width, height, refreshHz, scalePercent}`；`index` 为被控端全局 DXGI 输出序号。
- `{"action":"set_monitor","monitorIndex":1}`：切换 DXGI 采集目标输出（释放 duplication 后按新输出重建，尺寸变化由被控端按帧宽高重建编码器并发新 hello + 关键帧）。
- 限制：仅 DXGI 采集支持切换（GDI 回退/服务模式不支持时 `ok=false` 并说明原因）；Windows 实机多屏切换待验证。

### 7.3 `video.renegotiate` / `video.renegotiate.result`：编码参数重新协商

- 控制端 → 被控端：`{"type":"video.renegotiate","requestId":"n","targetFps":30,"bitrateKbps":8000}`；字段缺省/0 表示保持该项。
- 被控端：码率经编码器 ICodecAPI 即时热重配（回读值为准）；帧率不支持流中修改，加入待重建队列，在下一帧前按新帧率重建编码器生效。成功后请求关键帧。
- 回执：`{"type":"video.renegotiate.result","requestId":"n","ok":true,"appliedFps":30,"appliedBitrateKbps":1500}`；失败 `ok=false` + `error`（保持原参数回退，不伪造成功）。服务/助手模式（编码在助手进程内）暂不支持，回执失败。
- 分辨率档位变更仍走 `set_mode`（临时显示模式，见 §8.2 相关 hello 重发流程）；被控端不支持请求的分辨率时回执失败并列出可用模式（日志）。
- 被控端宿主已合并进统一桌面端 `P2PRemote.App`（`P2PRemote.App.exe host/agent` 提供 CLI 兼容入口，核心仍为 `P2PRemote.Session.Host`）：已整合信道 0/1 视频与控制、信道 2 输入注入、信道 3 剪贴板、信道 5 文件传输、信道 7 端口映射，并负责设备身份/心跳/Punch/LAN 监听与 Off/Ask/Allow 会话准入；`P2PRemote.Client agent` 保留为最小调试入口。
- 被控端/控制端本地剪贴板桥均只处理内存内容；Host 日志只记录状态与计数，不记录按键内容、坐标明细或剪贴板内容。

## 8. 控制信道（信道 0）扩展：开机自启 / 无登录桌面状态 / Ctrl+Alt+Del

基础协议版本保持 `1`；新扩展均为可选 JSON 字段/消息，旧客户端/旧 Host 遵循未知字段忽略策略。**服务端（Auth/Punch/Relay）无需改动。**

### 8.1 `client_hello`（控制端 → 被控端，可选前置）

```json
{"type":"client_hello","protocolVersion":2,"capabilities":["desktop_state","sas","waiting_desktop"]}
```

新控制端在 `start_video` 之前发送；旧 Host 默认忽略未知类型，后续 `start_video` 照常工作。

### 8.2 `desktop_state`（被控端 → 控制端）

```json
{
  "type":"desktop_state",
  "desktopState":{
    "state":"waiting_for_login",
    "reason":"no_active_console_session",
    "desktopKind":"none",
    "desktopName":null,
    "secureDesktop":false,
    "captureSource":"none",
    "helperGeneration":0,
    "inputAvailable":false,
    "clipboardAvailable":false,
    "retryAfterMs":1000
  },
  "capabilities":["desktop_state","sas"]
}
```

| state | 触发 | 帧 |
|---|---|---|
| `waiting_for_login` | 服务在线但无有效控制台会话/助手尚未启动 | 否 |
| `no_desktop` | 助手 DXGI/GDI 双路径失败或无可用输入桌面 | 否 |
| `helper_unavailable` | 助手崩溃/重启冷却/版本不匹配 | 否 |
| `switching` | 输入桌面切换（Default↔Winlogon/UAC）或控制台会话切换中 | 否（丢弃旧世代帧） |
| `active` | 助手就绪、真实桌面可捕获（锁屏/登录界面为 `desktopKind=winlogon, secureDesktop=true`） | 是 |
| `degraded`（可选） | 抓屏可用但输入/剪贴板受限 | 是 |

- 新控制端：等待态不触发 8s/15s 首帧超时，保持连接；桌面恢复后自动收到 `hello` + 关键帧进入正常远控。
- 旧控制端（不发送 `client_hello`）：无桌面时收到 `{"type":"error","code":"desktop_unavailable","message":"等待用户登录 / 无可用桌面","retryable":true}` 后断开，不显示黑屏。
- 流媒体中切换：服务发送 `desktop_state=switching`，暂停发送旧帧；恢复后发送新 `hello`（新编码器/分辨率/助手世代）与关键帧。

### 8.3 `hello` 扩展

保留原字段（`protocolVersion/role/width/height/fps/codec/hardware/encoder/reason/display`），追加可选：

```json
{
  "desktopState":{"state":"active","desktopKind":"default","secureDesktop":false,"captureSource":"dxgi","helperGeneration":3},
  "capabilities":["desktop_state","sas","dxgi","gdi"]
}
```

仅当助手就绪、真实桌面可用时发送；分辨率/编码器变化或桌面/助手重启后发送新的 `hello`。

### 8.4 `input.sas` / `input.sas.result`（Ctrl+Alt+Del）

- 控制端 → 服务：`{"type":"input.sas","requestId":"17"}`。
- 服务校验（会话已建立、控制模式、输入未禁用、限频 1 次/秒且 10 次/分钟）后仅在 Session 0 LocalSystem 服务调用 `sas.dll!SendSAS(false)`；
- 回执：`{"type":"input.sas.result","requestId":"17","ok":true}` 或 `{"type":"input.sas.result","requestId":"17","ok":false,"error":"..."}`。
- 仅当 `hello.capabilities` / `desktop_state.capabilities` 含 `sas` 时控制端启用按钮；本地兼容模式（未启用开机自启服务）不声明 `sas`、不伪造成功。

### 8.5 错误扩展与能力位

- `error` 增加可选 `code` / `retryable`（如 `desktop_unavailable`、`approval_unavailable`、`policy_off`、`sas_failed`）。
- 能力字符串：`desktop_state`、`sas`、`dxgi`、`gdi`、`waiting_desktop`；未知字符串忽略。

### 8.6 服务 ↔ 桌面助手本地 IPC（非网络协议）

Windows 服务与桌面助手之间的命名管道 `\\.\pipe\P2PRemote.Helper.<instanceHash>.<generation>`（仅 SYSTEM 可访问、`PIPE_REJECT_REMOTE_CLIENTS`、单实例）使用 36 字节小端帧头 + 负载（最大 16 MiB）：`magic="PPHI"(4) | version(2)=1 | type(2) | flags(2) | reserved(2)=0 | generation(4) | requestId(8) | sequence(8) | payloadLength(4)`。消息类型包含 `helper_hello/service_hello_ack/heartbeat/desktop_state/session_config/video_start/video_ready/video_stop/video_frame/video_keyframe/video_credit/input_event/input_release/display_request/display_result/clipboard_offer/clipboard_apply/clipboard_ack/status_snapshot/shutdown/error`；纯协议实现位于 `src/P2PRemote.Session/Host/HelperPipeProtocol.cs`，不传输设备密钥/密码/token/票据。
