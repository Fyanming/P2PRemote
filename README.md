# P2PRemote
P2PRemote —— P2P 直连优先的远程控制软件，内核基于 RustDesk 改造。

本仓库当前包含重新实现的 **.NET 10 客户端核心**（自包含部署），覆盖 M1 传输内核、M2 视频管线、M2c 视频帧经 mux 信道 1 的端到端回环、信道 2 输入注入，以及统一桌面端 **P2PRemote.App**：同一程序同时具备**控制端与被控端 Host**（设备身份/登录与 host.json 同步、Punch 注册与心跳、LAN/Punch/Relay 接受、Off/Ask/Allow 准入与确认弹窗、视频+输入+剪贴板+文件+端口映射整合、单一托盘与主窗口、App 单实例与 host.json 占用锁），并保留 `P2PRemote.App.exe host/agent` 与 `P2PRemote.Client agent/host-setup` CLI 兼容入口。

> 验证状态：跨平台部分（ARQ 传输、mux、帧协议、Annex-B、合成视频回环）已在 Linux 与 Windows 实机（SelfTest 全部通过）运行验证；**Windows 媒体管线（DXGI 抓屏、D3D11 BGRA↔NV12、MFT 编解码、D3D11 渲染窗口）已于 2026-12-26 在中继服务器 8.163.29.60（Windows 11 26200 / Intel HD Graphics 6000）的交互桌面会话中完成实机回环验证**；该服务器上 Intel QSV 硬编 MFT 运行失败并触发自动回退软件编码、无硬件 H.264 解码 MFT。**2026-12-26 另在 GPU 验证机（8.163.29.60:32322，Ryzen 7 8845H + Radeon 780M，Windows 11 26300）交互桌面完成硬件编码（AMDh264Encoder，DXGI 表面零拷贝输入）+ D3D11 DXVA 硬件解码（Microsoft H264 Video Decoder MFT 绑定 D3D11 Device Manager，输出 DXGI 表面）的 2560x1600@60 全链路回环：10s 无窗口 59.4 fps / 窗口 58.1 fps、解码均值 4.5 ms、渲染均值 1.65 ms、解码错误 0**；该机虚拟显示器最高仅 2560x1600，**3840x2160@60 模式无法设置，4K60 全链路未验证（不写成通过）**。详见 4.4 / 4.5 / 4.7。

---

## 1. 模块划分

```
P2PRemote.sln
├── src/
│   ├── P2PRemote.Transport/        M1：ARQ 可靠 UDP + mux 信道（net10.0，跨平台）
│   │   ├── ArqConnection.cs        握手、每信道独立序号、滑动窗口、ACK/SACK/NACK、RTO、cwnd/pacing、分片/重组、心跳
│   │   ├── PacketHeader.cs         32 字节包头 + CRC32C 编解码
│   │   ├── Crc32C.cs               CRC32C (Castagnoli) 软件实现
│   │   ├── UdpDatagramLink.cs      直连 UDP 数据报链路（Windows 关闭 SIO_UDP_CONNRESET）
│   │   ├── IDatagramLink.cs        链路抽象（直连 / 中继 / 测试丢包装饰器共用）
│   │   ├── MuxChannel.cs           信道视图：SendAsync / ReceiveAsync / TryReceive
│   │   └── TransportConstants.cs   包头布局、MTU、mux 信道编号（Control=0, Video=1, Input=2, ...）
│   ├── P2PRemote.Video/            视频抽象、帧协议、码流工具、合成编解码（net10.0，跨平台）
│   │   ├── VideoTypes.cs           RawVideoFrame / EncodedVideoFrame / DecodedVideoFrame / VideoPipelineOptions
│   │   ├── VideoInterfaces.cs      IVideoCapture / IVideoEncoder / IVideoDecoder / IVideoRenderer / NullVideoRenderer
│   │   ├── VideoFrameProtocol.cs   mux 信道 1 上的帧消息格式（28 字节头 + 负载）
│   │   ├── AnnexB.cs               AVCC→Annex-B、SPS/PPS 补齐、IDR 检测
│   │   └── Synthetic/SyntheticCodec.cs  确定性 NV12 图案 + CRC 合成编解码（无 GPU 环境验证整条链路）
│   ├── P2PRemote.Session/          会话、控制信道、视频信道、登录/打洞/中继协调（net10.0）
│   │   ├── VideoFrameChannel.cs    编码帧 ↔ mux 信道 1 完整消息
│   │   ├── ControlChannel.cs       mux 信道 0 的 JSON 控制消息（hello/start_video/request_keyframe/bye/input）
│   │   ├── RemoteSessionHost.cs    被控端：采集→编码→信道 1，处理 start_video / 关键帧请求
│   │   ├── RemoteSessionController.cs 控制端：信道 1→解码→渲染，解码失败请求关键帧
│   │   ├── ConnectionNegotiator.cs 打洞优先、失败自动回退中继；跨账号自动取票（失败重取一次）再建 ARQ
│   │   ├── Punch/PunchClient.cs    打洞协调客户端（UDP 3478，共享 ARQ 同一 socket；connect 支持 ticket）
│   │   ├── Relay/RelayDatagramLink.cs 中继封装链路（UDP 63187）
│   │   ├── Auth/AuthClient.cs      注册/登录/设备申领/设备列表/设备密码/授权票据（TCP 10163）
│   │   ├── Input/                  信道 2 输入：InputEvent（20B 协议/校验）、InputChannel、InputSender（移动合并限速）、InputController（控制/暂停闸门与按键释放）、InputHostSession（被控端接收/暂停/限额/不记内容）、IInputInjector
│   │   ├── Clipboard/              信道 3：文本/PNG 同步、64KiB 分片、2 并发重组、10s 超时、去重 LRU、Off/Ask/Allow、敏感内容保护
│   │   ├── FileTransfer/           信道 5：目录浏览/mkdir、上传下载、64KiB 分片、断点续传、取消、覆盖确认、路径安全/权限/限额
│   │   ├── PortMapping/            信道 7：本地 TCP 监听→隧道→目标 TCP，多映射管理、16/16/64 限额、16KiB 分片/256KiB 窗口、非回环授权白名单
│   │   ├── Host/                   被控端 Host 核心：HostConfig/HostConfigStore/HostProvisioner、HostAgent（注册/心跳/LAN+Punch 接受/Off-Ask-Allow 准入/状态）、HostSessionRunner（视频+输入+剪贴板+文件+端口映射整合）、RemoteSessionProbe（控制端 E2E 探针）
│   │   └── ServerEndpoints.cs      服务端地址配置
│   ├── P2PRemote.Media.Windows/    M2 Windows 媒体实现（net10.0-windows，Vortice 3.9.0）
│   │   ├── DxgiDesktopCapture.cs   DXGI Desktop Duplication 抓屏（全适配器输出选择、ACCESS_LOST 重建、可选重复上一帧）
│   │   ├── DxgiOutputEnumerator.cs 枚举所有 DXGI 适配器输出（虚拟显示器/多显卡环境选择输出所属适配器）
│   │   ├── D3D11VideoResources.cs  共享 D3D11 设备/VideoDevice/VideoContext/DeviceManager、NV12 读写与 staging
│   │   ├── VideoProcessorConverter.cs GPU BGRA→NV12（编码前）与 NV12→BGRA（渲染）D3D11 VideoProcessor Blt
│   │   ├── MftTransformSession.cs  MFT 激活、异步事件专用线程（阻塞 GetEvent）、事件计数缓存、ProcessOutput 封装
│   │   ├── MftEnumerator.cs        MFTEnumEx 枚举与 HW/Async/FriendlyName 识别
│   │   ├── MftH264Encoder.cs       H.264 编码：硬件 MFT（DXGI 表面输入）优先，初始化/运行失败自动回退软件 MFT
│   │   ├── MftH264Decoder.cs       H.264 解码：硬件 MFT（D3D11 Device Manager）优先，失败自动回退软件 MFT
│   │   ├── D3D11VideoRenderer.cs   NV12 上传 → VideoProcessor 转 BGRA → SwapChain Present
│   │   ├── Win32Window.cs          本机回环预览用最小 Win32 窗口
│   │   ├── MftProbe.cs             Windows 能力探测输出（会话/硬件与软件 MFT/DXGI 输出）
│   │   ├── VideoProcessorSelfTest.cs 诊断命令 vp-test：BGRA↔NV12 转换与 NV12 读写自检
│   │   ├── SendInputInjector.cs    Win32 SendInput 注入器（仅交互桌面 Session，非 Session 0；鼠标归一化/多屏、键盘扫描码/虚拟键）
│   │   ├── InputInjectorSelfTest.cs 诊断命令 input-selftest：真实注入键盘/修饰键/退格、点击/拖拽/滚轮并回读验证
│   │   ├── WindowsHostMedia.cs     WindowsHostMediaFactory（DXGI 抓屏→MFT 编码→显示控制→SendInput→剪贴板桥）+ WindowsClipboardBridge（P/Invoke 文本/PNG 剪贴板，仅内存）
│   │   └── MediaFoundationRuntime.cs MFStartup/Shutdown 与常量（含解码器 PROVIDES_SAMPLES=0x1000）
│   ├── P2PRemote.Client/           Windows 命令行工具（net10.0-windows，win-x64 自包含）
│   │   └── Program.cs              probe / capture-test / vp-test / loopback / display-test / input-selftest / input-host / input-client / agent（最小调试入口）/ host-setup / guest-e2e
│   └── P2PRemote.App/              WPF 统一桌面端（控制端 + 被控端 Host 合并；单文件 win-x64 自包含发布目标）
│       ├── Program.cs / Host/AppStartupOptions.cs  App 入口：GUI / `host` / `agent`（无头）/ 旧 Host 参数兼容
│       ├── Host/HostViewModel.cs   被控端：设备码/连接密码/在线与会话状态/Off-Ask-Allow/文件根/剪贴板/LAN/输入/日志；与 App 设置双向同步
│       ├── Host/HostHeadlessRunner.cs  无头运行（计划任务/联调；日志文件、Ask 自动应答、回显/剪贴板/记录输入测试钩子）
│       ├── Host/HostInstanceLock.cs    App 单实例与 host.json 占用锁（沿用 `P2PRemote.Host.*` 锁名，防与旧 Host 双开）
│       ├── Host/ApprovalWindow.xaml(.cs)  Ask 策略入站确认与剪贴板确认弹窗（倒计时自动拒绝）
│       ├── Services/TrayService.cs  统一托盘（显示主界面/被控端状态/断开当前被控会话/退出）+ 会话气泡
│       ├── Services/AuthService.cs / SessionStore.cs  登录/设备身份与 host.json 设备身份复用、连接密码状态同步
│       ├── ViewModels/RemoteViewModel.cs   真实连接、视频、输入闸门/暂停、剪贴板同步、文件传输面板、端口映射面板
│       ├── Services/ClipboardSyncService.cs 本机剪贴板↔ClipboardSession 桥接（不落盘/不记内容日志）
│       └── Views/RemoteWindow.xaml / SettingsView.xaml / HostView.xaml  远控 Popup、设置页与「本机被控」页
└── tests/
    ├── P2PRemote.SelfTest/         跨平台自测控制台（net10.0）
    │   └── Program.cs              M1/协议/中继/丢包/合成 M2c 回环测试
    └── P2PRemote.ProtocolIT/       服务端协议联调工具（Auth/Punch/Relay，net10.0）
        ├── Program.cs              mock-server / auth / punch-check / cross-account / host / guest 命令
        └── MockServers.cs          与线上 Node.js 服务端行为一致的本地协议桩（含设备密码/授权票据/锁定限速）
```

### 视频管线

```
被控端（Host）
  DXGI Desktop Duplication（BGRA 纹理）
    → D3D11 VideoProcessor：GPU BGRA → NV12
    → MFT H.264 编码（HW 优先：DXGI NV12 表面输入；失败自动回退 SW：NV12 系统内存输入）
    → Annex-B 规范化（AVCC 转换 + 关键帧 SPS/PPS 补齐）
    → VideoFrameProtocol（28B 帧头）→ mux 信道 1 → ARQ 分片/可靠 UDP（1200B MTU）
                                            │
控制端（Controller）                          ▼
  mux 信道 1 → 组装完整帧 → 解析帧头 → MFT H.264 解码（HW 优先，失败回退 SW）
    → 解码输出回读为紧凑 NV12 → D3D11 渲染器（NV12 上传 → VideoProcessor → SwapChain Present）
```

### mux 信道编号

已批准信道表（`MuxChannelIds` 已对齐，旧编号 4=文件/5=终端已修正）：

| 信道 | 用途 | 本阶段状态 |
|---|---|---|
| 0 | 控制（JSON：hello / start_video / request_keyframe / bye） | 已实现并参与回环 |
| 1 | 视频帧（H.264 Annex-B / 合成） | 已实现，M2c 回环验证 |
| 2 | 输入事件 | 已实现（`InputChannel`/`InputController`/`InputHostSession` + Windows `SendInputInjector`），WPF 远控接线 |
| 3 | 剪贴板同步（文本/PNG，64KiB 分片） | 已实现（`ClipboardSession`），WPF 远控接线 |
| 4 | 终端（Terminal / AgentExec） | 预留编号，客户端待接入（WPF 占位 TODO） |
| 5 | 文件传输（上传/下载/浏览/断点） | 已实现（`FileTransferHost/Client`），WPF 远控接线 |
| 6 | 音频 | 保留编号 |
| 7 | 端口映射（TCP 隧穿） | 已实现（`PortMappingHost/Client`），WPF 远控接线 |

三个功能信道的线格式、错误码与限额详见仓库根 [PROTOCOL.md](PROTOCOL.md)。

---

## 2. 关键设计

### 2.1 M1 ARQ 可靠 UDP（`P2PRemote.Transport`）

- **包头 32 字节**：`magic(2) ver(1) type(1) flags(1) channel(1) payloadLen(2) sessionId(4) seq(4) ack(4) ackBits(8) crc32c(4)`，MTU 1200B（单分片负载 1168B），CRC32C 覆盖包头前 28 字节 + 负载。
- **每信道独立序号与重组**：`(channel, seq)` 独立滑动窗口，信道 1 视频丢包重传不会阻塞信道 0 控制 / 信道 2 输入。
- **可靠性**：接收端对每个 Data 包立即回累计 ACK（`Ack` = 连续收到的最大序号，`AckBits` 为后续 64 个乱序命中位图）；检测到空洞立即 NACK；发送端支持 NACK 立即重传、RTO 超时重传（RFC6298 平滑 RTT，指数退避）、3 次缺失报告快速重传。
- **拥塞与流控**：连接级 cwnd（慢启动 + AIMD，初始 64、上限 2048 包）、令牌桶 pacing（单次唤醒最多 512 包 / 突发 64 包）；每信道未确认分片上限 2048，`SendMessageAsync` 在窗口满时异步等待 ACK 释放（背压）。
- **消息分片/重组**：单条消息最大 32MB，按 1168B 分片，`First/LastFragment` 标志；接收端乱序缓存上限 4096 包，消息完整后写入信道队列。
- **握手/保活**：主动端发 `Connect`（随机 sessionId）每 50ms 重试，被动端回 `ConnectAck` 并从来源地址学习对端（或使用预配置地址）；每 5s Ping/Pong，30s 空闲超时报错；`Close` 优雅关闭。
- **链路抽象**：`IDatagramLink` 统一直连 UDP、中继封装、测试丢包装饰器；中继回退时 ARQ 语义完全不变。

### 2.2 M2 视频管线与踩坑规避

| 档案踩坑 | 落实位置 |
|---|---|
| 编码器必须先设置输出类型再设置输入类型 | `MftH264Encoder.ConfigureOutputType` → `ConfigureInputType`（先输出后输入，注释标明） |
| 异步 MFT 事件必须用专用后台线程阻塞接收，NO_WAIT 会死锁 | `MftTransformSession.EventThreadMain`：专用后台线程调用 `GetEvent(0)` 阻塞等待；退出通过 `ShutdownObject` 唤醒 |
| 解码器 PROVIDES_SAMPLES 常量是 0x1000（非 0x1） | `MftConstants.DecoderProvidesSamplesMessage = 0x1000`，在 `MftH264Decoder.Initialize` 设置类型后发送（失败仅记录日志） |
| MFT 事件计数缓存，避免 NeedInput 被丢弃；ProcessOutput 时 pSample 传 NULL | `MftTransformSession` 用 `Interlocked` 缓存 `_needInputCount` / `_haveOutputCount`；对提供样本的 MFT（`OutputStreamProvidesSamples` 或异步 MFT）`OutputDataBuffer.Sample = null` |
| 输出 Annex-B 码流 | `AnnexB.ToAnnexB`（兼容 AVCC 4 字节长度前缀）→ `AnnexB.Normalize`（关键帧缺少 SPS/PPS 时前置 `MF_MT_MPEG_SEQUENCE_HEADER`） |

其它实现要点：

- **抓屏**：`IDXGIOutput1::DuplicateOutput`，每帧复制到自有 BGRA 纹理；处理 `DXGI_ERROR_WAIT_TIMEOUT`（返回 null，可配置重复上一帧供静态桌面回环）与 `DXGI_ERROR_ACCESS_LOST`（锁屏/全屏/分辨率切换后重建 duplication）。
- **GPU BGRA→NV12**：`ID3D11VideoContext::VideoProcessorBlt` 把 BGRA 纹理直接转到 NV12 纹理；硬件编码时 NV12 纹理通过 `MFCreateDXGISurfaceBuffer` 零拷贝送 MFT；软件编码时经 staging 回读为系统内存 NV12。
- **硬编优先/软编回退**：`MftH264Encoder` 先枚举 `MFT_ENUM_FLAG_HARDWARE` 的 H.264 编码器（NV12→H264）；构造阶段或首帧运行阶段任一失败都会记录原因、释放硬件实例并自动创建软件编码器重试当前帧；`IsHardware` / `FallbackReason` 通过控制信道 `hello` 上报。
- **解码**：同样硬件优先（附带 `MFT_MESSAGE_SET_D3D_MANAGER`，在设置媒体类型之前发送），失败自动回退软件 MFT；硬件 DXGI 输出表面经 `CopySubresourceRegion` 回读到 staging 并裁剪到显示分辨率。
- **渲染**：解码输出统一为紧凑 NV12（系统内存），渲染器 staging 上传 → VideoProcessor NV12→BGRA → SwapChain 呈现；解码输出样本与解码器 COM 生命周期解耦。
- **COM 包装所有权**：自备输出样本时抑制 Vortice 对同一 COM 指针的重复包装对象终结释放，避免双重 `Release`。

### 2.3 M2c：mux 信道 1 视频帧

- 帧消息 28 字节头：`magic("VF") ver codec flags headerSize width height sequence ptsUs payloadLen reserved`，一条消息一帧，大帧由 ARQ 层按 MTU 分片可靠传输。
- `RemoteSessionHost`：发送 `hello` → 等 `start_video` → 循环采集/编码/`VideoFrameChannel.SendAsync`；收到 `request_keyframe` 调用编码器请求关键帧。
- `RemoteSessionController`：发 `start_video` → 收 `hello` → 循环收帧/解码/渲染；解码异常时限流发送 `request_keyframe` 并继续。
- 跨平台自测用 `SyntheticVideoSource/Encoder/Decoder` 走同一套 `RemoteSessionHost + RemoteSessionController + VideoFrameChannel + ArqConnection`，并加入丢包/乱序/重复装饰链路验证。

### 2.4 剪贴板同步（`P2PRemote.Session.Clipboard`，mux 信道 3）

- **内容与限制**：双向文本（UTF-8，≤ 1 MiB）与 PNG（≤ 8 MiB、≤ 1600 万像素、单边 ≤ 8192，校验 PNG 签名与 IHDR 宽高）。
- **分片/重组**：64 KiB 分片（Offer → Ack → Chunk… → Complete 握手），接收端最多 2 个并发重组，10 秒（自最近分片活动）超时清理并回 `Complete(timeout)`。
- **去重**：`clipboardId + SHA-256 + sourceDeviceId` 三元组，LRU 256 条、10 分钟过期（`ClipboardDeduplicator`）；重复 Offer 回 `Ack(duplicate)` 不重组。
- **主机策略**：`ClipboardHostPolicy Off / Ask / Allow`，默认同账号 `Allow`、跨账号 `Ask`；`Ask` 需要外接确认回调（WPF 用本机确认弹窗），未提供回调时拒绝，绝不自动冒充确认。
- **敏感内容**：`ClipboardSensitiveDetector` 识别口令赋值、私钥块、JWT、Luhn 校验通过的银行卡号，并支持调用方显式标记（WPF 读取 Windows 剪贴板 `ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory=0`）；`SendAsync(automatic:true)` 默认跳过敏感内容（`SkippedSensitive`），显式手动发送与设置页开关可放行。
- **隐私**：仅在内存处理，不落盘；模块内不记录剪贴板内容日志，回调异常静默处理，状态提示仅显示类型/大小。

### 2.5 文件传输（`P2PRemote.Session.FileTransfer`，mux 信道 5）

- **能力**：双向目录浏览（含隐藏符号链接过滤）、创建目录、文件/目录上传下载；上传/下载进度回调、取消（显式取消删除 `.p2premote-part`；连接断开保留 part 供断点续传）、断点续传（按 part 长度/被控端已有偏移续传）、覆盖确认（已存在且未 `overwrite` 返回 `exists`，不覆盖）。
- **可靠性与窗口**：ARQ 保证分片重传；应用层 64 KiB 分片 + 2 MiB 发送窗口（收端按 ≥1 MiB 回 `ack` 累计字节），整文件 SHA-256 校验（下载完成后落盘、上传 commit 时校验）。
- **路径安全**：`FileTransferPathSafety` 拒绝绝对路径、盘符/UNC/ADS（`:`）、`..`/`.` 段、非法字符、过长/过深路径；逐段检查符号链接/重解析点并做根目录前缀校验，防目录穿越与符号链接逃逸；列表跳过符号链接项。
- **权限与限额**：`FileTransferHostOptions`：`Enabled`、`RootDirectory`、`AllowUpload/AllowDownload/AllowMkdir`、`MaxFileSizeBytes`（默认 4 GiB）、`MaxListingEntries`（默认 10000）、`MaxConcurrentTransfers`（默认 4）、`MaxPathDepth`（默认 32）。

### 2.6 端口映射（`P2PRemote.Session.PortMapping`，mux 信道 7）

- **链路**：控制端本地 `TcpListener` 接受连接 → 分配 streamId → `stream_open` → 被控端校验映射并连接目标 TCP（默认 5 秒超时）→ 双向数据隧穿（`stream_data` 16 KiB 分片、`stream_window` 256 KiB 流窗口、EOF 半关闭 / 错误关闭）。
- **管理**：多映射新增/启用/停用/删除/状态（监听/停用/错误、绑定端口、活动流/累计流、上下行字节）；停用/删除会关闭监听与活动流并通知被控端。
- **限额**：16 映射/会话、16 流/映射、64 流/会话、16 KiB 分片、256 KiB 流窗口、目标连接超时 5 秒；两端均校验并在超限时拒绝新映射/流。
- **安全**：默认两端 127.0.0.1；非回环监听需 `PortMappingClientOptions.AllowNonLoopbackListen + AllowedListenHosts + 映射显式授权`；非回环目标需 `PortMappingHostOptions.AllowNonLoopbackTargets + AllowedTargetHosts + 显式授权`，任一缺失即拒绝（不同错误码区分）。

### 2.7 输入注入（`P2PRemote.Session.Input` + `P2PRemote.Media.Windows.SendInputInjector`，mux 信道 2）

- **协议**：每条消息严格 20 字节 `type/button/flags/reserved/x/y/wheel/key`；坐标为归一化绝对坐标 [0,65535]，`VirtualDesktop` 标志覆盖多显示器虚拟桌面；`key` 低 16 位扫描码、高 16 位虚拟键码；非法长度/类型/字段一律丢弃计数，不中断会话（详见 [PROTOCOL.md](PROTOCOL.md) 第 5 节）。
- **控制端**：`InputController` 负责控制/观看/暂停闸门、按下键鼠状态跟踪、焦点丢失/切换模式/暂停/断开自动释放全部按下键鼠、`AllowShortcuts` 开关；`InputSender` 将连续 `MouseMove` 合并为最新位置并按约 8ms 限速，非移动事件先刷出待发移动保证顺序。
- **WPF 远控**：在原生视频子窗口上子类化 WndProc 捕获鼠标（左/右/中/X1/X2、滚轮、拖拽 capture）与键盘（VK+扫描码+扩展位），按子窗口客户区映射到归一化坐标；顶栏显示输入状态（控制中/仅观看/已暂停/未连接）、暂停/恢复控制按钮，外设菜单提供发送快捷键开关与快捷键说明弹窗；窗口失活/子窗口失焦/切仅观看/暂停时释放输入；本地保留 Ctrl+Alt+F 全屏。
- **被控端**：`InputHostSession` 接收信道 2、边界校验、暂停/权限开关、每秒限额；日志只记状态与计数，不记按键内容/坐标。`SendInputInjector` 仅交互桌面会话可用（非 Session 0，检查用户交互、窗口站可见与 `OpenInputDesktop`），鼠标按虚拟桌面绝对坐标注入，键盘优先扫描码（扩展键带 `EXTENDEDKEY`）否则虚拟键码；按钮/滚轮前先定位光标。
- **Host 入口（最小）**：`P2PRemote.Client agent`（`--agent`/`--service` 等价）保留为调试入口，承载视频 + 输入注入，支持 `--no-video`/`--no-input`/`--direct-port`/`--once`；完整常驻 Host 已合并进 `P2PRemote.App`。

### 2.8 被控端 Host（已合并进 `P2PRemote.App`，核心 `P2PRemote.Session.Host`）

- **统一进程形态**：`P2PRemote.App`（WinExe，WPF，win-x64 自包含/可单文件发布）同时是控制端与被控端，运行在登录用户的交互会话（Session 1+）。App 启动后读取 `host.json` 设备身份，未登录控制端账号时也可直接注册 Punch/心跳并接受远控；登录/恢复账号后自动把设备身份同步进 `host.json` 并自动启动/续跑监听。由于 DXGI Desktop Duplication 只能在交互桌面会话工作，仍采用“登录自启 + 托盘常驻”而非 Session 0 Windows 服务；`scripts/windows/install-host-autostart.ps1` 默认指向 `P2PRemote.App.exe host --config ...`（`-Remove` 可卸载）。
- **身份、登录与设置合并**：设备身份/连接密码/准入策略/文件根目录/剪贴板/LAN/输入等以 `%LocalAppData%\P2PRemote\host.json`（`HostConfigStore` 原子读写）为准；App 的 `settings.json` 共享显示之外的被控相关字段（文件传输/剪贴板策略与敏感开关/端口映射非回环与白名单/LAN 模式与准入/远控前确认）与 `host.json` 双向同步。App 登录同账号时优先复用 `host.json` 已绑定设备码（避免同机生成两个设备），设备页与「本机被控」页修改连接密码统一调用 Auth `/api/device/password` 并同步本地。常驻运行仅用设备凭证，不保存账号密码；LAN Ed25519 身份与信任文件共享 `lan_identity.json`。
- **单一主窗口与托盘**：侧栏「本机被控」页与顶栏状态胶囊展示设备码、连接密码（显示/隐藏/复制/修改）、在线/会话中/已关闭/被占用状态、当前/最近会话、准入策略 Off/Ask/Allow、文件根目录/剪贴板/LAN/输入设置、运行日志；托盘与主窗口一套（显示主界面/被控状态/断开当前被控会话/退出），关闭主窗口最小化到托盘且被控端保持在线；Ask 策略/剪贴板确认弹窗保留（10/15 秒倒计时自动拒绝）。
- **单实例与冲突保护**：GUI App 使用按 host.json+数据目录命名的实例互斥锁，第二实例唤醒已有主窗口后退出；被控端监听另持 `host.json` 占用锁（沿用旧 `P2PRemote.Host.<hash>` 锁名），GUI/无头 `host`/`agent` 与仍可能存在的旧 `P2PRemote.Host.exe` 不会对同一配置重复监听（冲突时在「本机被控」页/日志提示且控制端仍可用）。
- **准入策略**：`off` 停止监听不接受连接；`ask`（默认，不静默后台）每次入站会话在本机弹窗确认（10 秒倒计时自动拒绝，无确认界面一律拒绝）；`allow` 自动接受已授权会话。同账号免密由 Punch `same_owner` / LAN token 校验保证；跨账号必须凭服务端一次性票据（WAN Punch）或设备码+密码（LAN Auth `/api/device/authorize`）通过后才进入策略判断；拒绝时向控制端发送控制信道 `error` 并断开。
- **会话整合**：`HostSessionRunner` 在同一 ARQ 连接上并行运行视频/控制（信道 0/1，`RemoteSessionHost`，DXGI 抓屏 + MFT 硬编优先/软编回退、关键帧、临时分辨率/关闭显示器/虚拟屏检测、分辨率变化重建编码器）、输入（信道 2，`InputHostSession` → `SendInputInjector`，权限/暂停/速率限制/仅计数日志）、剪贴板（信道 3，`ClipboardSession` + `WindowsClipboardBridge`，文本/PNG，Off/Ask/Allow，敏感跳过；`ClipboardAllowSensitive` 已接入 `ClipboardSessionOptions.AllowSensitiveAutoSend`）、文件传输（信道 5，`FileTransferHost`，根目录限制/路径安全/断点/哈希）、端口映射（信道 7，`PortMappingHost`，默认回环、非回环白名单）；信道 4 终端尚未实现（保留编号并在日志标注）。
- **CLI 兼容**：`P2PRemote.App.exe host [--headless] ...` 等价旧 `P2PRemote.Host.exe` 参数（`--config/--minimized/--headless/--log-file/--policy/--ask-answer/--seconds/--record-input/--test-echo-port/--test-clipboard-text/--smoke-test`）；`P2PRemote.App.exe agent ...` 为无头被控端别名（等价 `host --headless`）；不写子命令直接传旧 Host 参数同样兼容。`P2PRemote.Client agent` / `host-setup` / `guest-e2e` 保持不变。
- **LAN 监听与 Punch 解耦**：`ConnectionNegotiator.AcceptAsync` 支持常驻等待（长超时），Punch 注册失败时继续等待 LAN 直连 15 秒再重试，避免离线局域网或仅回环测试时 LAN 监听被立即中断。
- **限制**：新建/激活 IddCx 虚拟屏仍为阻塞点；终端信道 4 未实现；被控端在 Session 0 无 DXGI 输出（`host --headless` 仅适用于交互会话或合成测试）；软件编码在 2 核服务器上 2560x1600 仅约 2~5 fps，公网中继大帧吞吐待优化。

---

## 3. 服务端协议对接（已按线上真实行为校准并完成联调）

服务端源码未入库。本次通过 SSH 读取线上实际运行的服务端源码（8.163.29.60 的 `C:\p2p-relay\auth-server.js`、`relay-server.js`，47.114.87.165 的 `C:\p2p-punch\punch-server.js`）并直接请求公网端点校验，发现早期基于档案推断的客户端协议与实际行为存在多处出入，已全部按真实行为修正。

### 3.1 差异清单（早期假设 → 线上真实行为）

| 项目 | 早期假设/档案 | 线上真实行为 |
|---|---|---|
| 认证服务传输 | 原始 TCP 10163 上一行一个 JSON 请求/响应 | HTTP JSON API，公网 TCP 10163（frp 映射到内网 8080） |
| 认证接口 | `type: register/login/devices/claim_device` | `POST /api/register`、`POST /api/login`、`POST /api/device`（创建并绑定新设备）、`GET /api/device`（设备列表）、`POST /api/device/verify`、`POST /api/verify` |
| 认证字段 | `username/password/deviceName`，token 放 JSON body | `username/password`；登录后 token 放 `Authorization: Bearer <token>`；无 `deviceName` |
| 设备申领 | `claim_device(token, deviceId, name)`，设备带 `name/online/platform/lastSeen` | 服务端生成 9 位 `device_id` + 48 位 hex `device_secret`；`device_secret` 仅创建时返回一次；无设备名/在线信息；无认领已有设备接口；登录/列表仅返回 `{device_id, created}` |
| 设备凭证用途 | 打洞用账号 token | 打洞只校验 `device_id + device_secret`（PunchServer 回调 Auth `/api/device/verify`）；token 不用于打洞/中继 |
| 打洞消息字段 | `deviceId/token/targetDeviceId/sessionId`，snake/camel 混用 | 全部 snake_case：`device_id/device_secret/dst_id` 等；`register` 传 `device_id/device_secret`，`heartbeat` 只传 `device_id`，连接请求是 `type:"connect", device_id, dst_id` |
| 打洞注册响应 | `{type:"registered", observed:"ip:port"[, relay:{host,port}]}` | `{type:"registered", your_ip, your_port}`；不附带 relay |
| 打洞连接指令 | 客户端指定 `sessionId`；`type:"punch"/"peer"` 返回对端 `address`；单独 `type:"relay"` 兜底 | 服务端生成 32 位 hex `session`；发起方收 `type:"punch"`、被控方收 `type:"incoming"`，字段均为 `session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator`；无单独 relay 兜底消息，中继地址随指令下发，由客户端探测/直连失败后自行回退；错误为 `type:"error", error` |
| 打洞心跳 | 10s，响应被忽略 | 服务端 30s 无心跳判定离线；`heartbeat_ack` 含 `online_devices`，未知设备时带 `need_register:true`（客户端自动重注册） |
| 打洞探测 | `PPRB + 8 字节标签` | 服务端不参与探测，该格式仅为客户端间约定；保留并补齐超时退出与双向/非对称回退 |
| 中继帧格式 | 20 字节头 `"RL"+ver+type+16 字节二进制 sessionId`，收发都带头 | 首字节区分类型：`0x01+JSON {session,device}` 注册/保活 → `0x03+JSON {ok,ready,initiator}`；`0x02 + u16 BE session 长度 + session UTF-8 + payload` 发数据；服务端转发给对端的是**原始 payload（无任何头）**；两侧均登记（ready=2）后才转发 |
| 中继 session | 本地 `sessionId` 哈希成 Guid | 使用打洞服务下发的 session 字符串（32 位 hex），两侧一致；服务端按登记顺序分 a/b 侧，空闲 120s 清理，靠重新 `0x01` 注册保活 |
| 端口/ftp 映射 | 仅知公网端口 | 公网端口与档案一致：Auth TCP 10163、Punch UDP 3478、Relay UDP 63187；实际内网为 Auth 8080、Relay 3479，经 frp 映射（Punch 直连 3478） |

### 3.2 客户端校准实现

- `AuthClient`（`Auth/AuthClient.cs`）：`HttpClient` 实现 HTTP JSON API，Bearer token 放请求头；`CreateDeviceAsync(token)` 替代原 `ClaimDeviceAsync`；`DeviceInfo` 仅保留 `device_id/created`。
  - 新增 `SetDevicePasswordAsync(deviceId, deviceSecret, password)`（`POST /api/device/password`：设备凭证认证、6–128 位、返回首次设置/覆盖 `Updated`，400/401 原样返回）。
  - 新增 `AuthorizeAsync(deviceId, password, requesterDeviceId?)`（`POST /api/device/authorize`：返回 64 位 hex `Ticket`、`ExpiresInSeconds`、`HttpStatus`、`RetryAfterSeconds`；429 时 `RetryAfterSeconds` 优先取 JSON `retry_after`，缺失则解析 `Retry-After` 响应头）。
- `PunchClient`（`Punch/PunchClient.cs`）：按真实字段/流程实现注册、心跳（含 `need_register` 自动重注册）、`connect`→`punch/incoming` 解析、服务端 session 传递、`type:error` 异常上报；修复探测超时死循环（原先 `Task.WhenAny` 未检查取消导致不可达对端时永不回退）。
  - `RequestPunchAsync` 新增 `ticket` 重载：非空时随 `connect` 携带，用于跨账号授权；同账号不传 `ticket` 保持免密。
  - `type:error` 统一抛出 `PunchException`（继承 `InvalidOperationException`），`ServerError` 保留服务端原始错误文本，便于区分“跨账号需要票据 / 票据无效 / 授权服务不可用”等场景。
- `RelayDatagramLink`（`Relay/RelayDatagramLink.cs`）：按 `0x01/0x02/0x03` 帧协议实现；提供 `WaitReadyAsync` 等待 ready=2；按 10s 重新注册保活；转发 payload 不带额外头。
- `ConnectionNegotiator`：
  - 使用服务端生成的 session，不再本地计算 sessionId；
  - 打洞探测成功后仍需在 3s 内完成直连 ARQ 握手，否则回退中继（解决跨网络实测中出现的“单向可达导致一侧直连、一侧中继”死锁）；
  - 回退中继时改用独立的新 UDP socket，避免对端仍在重试的直连 ARQ 包打到旧 socket 上被中继链路误当 payload 接收；
  - 跨账号授权：`ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword, ct)` 先调用 Auth `AuthorizeAsync`（`requester_device_id` 绑定本机设备）取票，再在 `connect` 携带 `ticket`；票据被 Punch 拒绝（过期/无效/重放）时自动重新取票并重试一次；不传密码的既有重载保持同账号免密路径不变；
  - 明确错误：`ConnectionAuthorizationException` 携带 `Failure`（`PasswordRequired / InvalidCredentials / RateLimited / Rejected / AuthUnavailable`）、`HttpStatus`、`RetryAfterSeconds` 与服务端原始错误 `ServerError`，供后续 UI 展示密码输入/重试倒计时提示。

### 3.3 跨账号“设备码 + 密码”客户端对接（2026-12-26 新增）

服务端协议以 `server/PROTOCOL.md` 第 2.2 / 3.3 节为准，客户端对接链路如下：

| 环节 | 客户端调用 | 说明 |
|---|---|---|
| 被控端设置/更新连接密码 | `AuthClient.SetDevicePasswordAsync(deviceId, deviceSecret, password)` | 设备凭证放 JSON body；密码 6–128 位；更新成功后服务端撤销该设备存量票据；`Updated` 区分首次/覆盖 |
| 控制端取票 | `AuthClient.AuthorizeAsync(targetDeviceId, password, myDeviceId)` | 建议传 `requester_device_id`（9 位本机设备码）绑定发起设备；返回 `Ticket`/`ExpiresInSeconds`；401 表示设备码或密码错误；429 读取 `RetryAfterSeconds` |
| Punch 发起连接 | `PunchClient.RequestPunchAsync(targetId, timeout, ticket, ct)` | 跨账号携带 64 位 hex `ticket`；同账号传 `null` 免密；服务端返回无票据/票据无效/授权服务不可用时抛 `PunchException` |
| 一键建连 | `ConnectionNegotiator.ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword, ct)` | 自动取票并在 `connect` 携带 `ticket`；票据被拒/过期自动重取重试一次；无密码重载保持同账号免密；授权失败抛 `ConnectionAuthorizationException` |
| 被控端接收 | `ConnectionNegotiator.AcceptAsync(deviceId, deviceSecret, ct)` | 无需改动：Punch 在票据校验通过后才下发 `incoming`，`same_owner` 字段继续透传 |

示例（UI 接线时使用）：

```csharp
// 被控端：设置/更新连接密码（6–128 位）
var setResult = await auth.SetDevicePasswordAsync(deviceId, deviceSecret, newPassword);
if (!setResult.Ok) { /* 显示 setResult.Error，400 长度/参数错误，401 设备凭证无效 */ }

// 控制端：同账号免密（不传密码）
var sameAccountConn = await negotiator.ConnectAsync(myDeviceId, myDeviceSecret, targetDeviceId, ct);

// 控制端：跨账号设备码 + 密码（自动 authorize 取票、携带 ticket、票据被拒自动重取重试一次）
try
{
    var conn = await negotiator.ConnectAsync(myDeviceId, myDeviceSecret, targetDeviceId, password, ct);
}
catch (ConnectionAuthorizationException ex) when (ex.Failure == ConnectionAuthorizationFailure.RateLimited)
{
    // ex.RetryAfterSeconds 秒后可重试；ex.Message 已包含服务端错误与等待提示
}
catch (ConnectionAuthorizationException ex)
{
    // InvalidCredentials=密码错误；PasswordRequired=未提供密码；Rejected=票据被拒；AuthUnavailable=授权服务不可用
}
```

---

## 4. 构建与验证

### 4.1 环境

- .NET 10 SDK（本仓库在 Linux 上用 10.0.100 验证；Windows 上需 .NET 10 SDK 或直接使用发布产物）。
- Windows 媒体工程通过 `EnableWindowsTargeting=true` 允许在 Linux 交叉编译；Vortice 3.9.0 提供 net10.0 目标，NuGet 还原需要网络。

```bash
dotnet build P2PRemote.sln -c Release
```

> 仓库使用 sha256 object format，SDK 自带 Git 任务不支持该扩展，`Directory.Build.props` 已设置 `EnableSourceControlManagerQueries=false` 等属性绕过构建失败（不影响源码版本信息以外的功能）。

### 4.2 Linux / 跨平台自测（已在当前环境实际运行通过）

```bash
dotnet run --project tests/P2PRemote.SelfTest -c Release
# 快速模式：dotnet run --project tests/P2PRemote.SelfTest -- --quick
```

覆盖内容：

1. CRC32C 已知向量、Packet 编解码/CRC 拒绝损坏/截断/超长分片；
2. Annex-B AVCC 转换、IDR 检测、关键帧 SPS/PPS 补齐；
3. 视频帧协议序列化与截断拒绝；
4. ARQ 握手、多信道并发有序传输（含 60KB~100KB 大消息）；
5. 8% 丢包 + 3% 重复 + 5% 乱序下 200 条消息（最大 45KB）+ 并发信道 1 消息可靠传输（校验重传计数 > 0、无重复/丢失/错序、无无效包）；
6. 3MB 单消息（> 每信道窗口 2048 分片）背压与重组；
7. `RelayDatagramLink` + 本地假中继服务承载 ARQ；
8. 合成视频管线回环（无丢包 20 帧 / 3% 丢包 + 乱序 + 重复 25 帧）：`RemoteSessionHost → 信道 1 → RemoteSessionController`，逐帧校验 NV12 像素与帧头，断言解码错误 0、帧序完整；
9. mux 信道表（0..7）与同信道并发消息原子性（验证发送门串行化）；
10. 剪贴板校验/去重/敏感识别（文本 1MiB、PNG 8MiB/1600 万像素/单边 8192、LRU 256/10 分钟、敏感模式）；
11. 剪贴板会话（双向文本/PNG、64KiB 分片、乱序重组、2 并发 + 第 3 个 busy、超时清理、三元组去重、Off/Ask/Allow、敏感自动跳过）；
12. 文件传输端到端（浏览、目录、下载/上传、>2MiB 窗口、断点续传、覆盖确认、取消清理、目录递归传输、符号链接逃逸/目录穿越/绝对路径拒绝、原始协议路径校验）；
13. 文件传输权限与限额（大小上限、目录项上限、上传/下载/创建目录开关、整体禁用、路径安全单测）；
14. 端口映射端到端（多映射、600KB 回环跨 256KiB 窗口、启用/停用/删除、目标连接失败、16 流/映射与 64 流/会话上限、16 映射上限、非回环授权/白名单、协议 16KiB 分片校验）；
15. 输入事件协议序列化/反序列化与边界校验（20 字节定长、长度/类型/按键/坐标/滚轮/键盘空值/未知标志拒绝）；
16. 信道 2 端到端收发与非法消息边界（19/21 字节/非法类型丢弃后合法事件仍正常）；
17. 输入发送队列移动合并限速与顺序（100 次移动合并、最终位置保留、按键在移动之后）；
18. 输入控制端闸门/暂停释放/快捷键开关（仅观看/暂停丢弃、自动释放按下的键鼠、Ctrl 组合键开关）；
19. 输入被控端注入会话（注入计数、非法消息计数、暂停/权限关闭/注入器不可用忽略、日志不含按键/坐标内容）；
20. Ed25519 RFC 8032 签名/验签；
21. LAN 发现/TOFU/密码准入/直连（单机回环 47820）、被拒/忙/公钥不一致/策略 Off 不回退、发现缓存 10 分钟；
22. 控制信道显示控制请求/回执/临时模式恢复。

当前环境实测结果：全部 26 项 PASS（合并并行 LAN/显示控制 4 项与输入 5 项；详见最后一次运行输出）。

### 4.2.1 服务端协议联调工具（`tests/P2PRemote.ProtocolIT`）

本地 Linux 协议级双进程联调（先启动与线上行为一致的协议桩，再分别启动 host/guest 两个进程，交换 20KB ARQ 消息并校验摘要）：

```bash
# 1) 本地协议桩（可选 --direct-fail 双方探测不可达；--asymmetric-probe 仅发起方探测不可达）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- mock-server

# 2) Auth 全流程（注册/重复注册/错误密码/登录/申请设备/设备列表/
#    设置更新设备密码/authorize 取票）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- auth --auth 127.0.0.1:<port>

# 3) 打洞注册/心跳/离线目标错误
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- punch-check \
  --punch 127.0.0.1:<port> --relay 127.0.0.1:<port> --device-id <id> --device-secret <secret>

# 4) 跨账号“设备码+密码”全流程（不传端点自动起进程内本地桩，含票据过期重取重试与来源限速；
#    传 --auth/--punch/--relay 则跑公网/远端端点）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account \
  --auth <authHost:port> --punch <punchHost:port> --relay <relayHost:port> --timeout 120

# 5) 双进程连接（host 为被控方/接收入口，guest 为发起方；guest 加 --password 走跨账号取票）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- host \
  --punch 127.0.0.1:<port> --relay 127.0.0.1:<port> --device-id <hostId> --device-secret <hostSecret> [--relay-only]
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- guest \
  --punch 127.0.0.1:<port> --relay 127.0.0.1:<port> --device-id <guestId> --device-secret <guestSecret> \
  --target <hostId> [--auth <authHost:port>] [--password <连接密码>] [--relay-only]
```

本地验证覆盖：Auth 17 项、Punch 注册/错误凭证/离线目标/心跳 4 项、cross-account 27 项（Auth 设备密码设置/覆盖、authorize 取票与旧密码拒绝、5 次失败锁定 429 与锁定中正确密码仍 429、来源限速 429 Retry-After、Punch 跨账号无票/错票/改密撤销/发起设备绑定不匹配不消耗票据/有效票据下发 punch+incoming/重放拒绝、同账号免密、ConnectionNegotiator 错误分类与票据过期自动重取重试端到端）、打洞直连双进程、强制中继双进程、双方探测失败回退中继、非对称探测（一侧探测成功但直连握手超时）回退中继，结果见 4.6。

### 4.3 Windows 本机验证步骤（需在 Windows 交互桌面会话中执行）

> **必须在已登录的交互式桌面会话（console / 物理或虚拟显示器）中运行**。通过 SSH、Windows 服务或 Session 0 启动时没有桌面输出，DXGI 输出枚举为空（`capture-test` / `loopback` 会报「未找到任何 DXGI 输出」，旧版本表现为 `HRESULT 0x887A0022`），这是 Windows 平台限制而非程序错误。

```powershell
# 1) 探测硬件能力：进程 SessionId、HW/SW H.264 编解码 MFT、DXGI 适配器与输出
#    --types 额外逐个激活硬件 MFT 列出可用输入/输出类型、注册类型与属性，并枚举 D3D11 硬件解码 profile
dotnet run --project src\P2PRemote.Client -c Release -- probe
dotnet run --project src\P2PRemote.Client -c Release -- probe --types

# 2) 诊断 D3D11 VideoProcessor BGRA↔NV12 转换与 NV12 读写路径
dotnet run --project src\P2PRemote.Client -c Release -- vp-test

# 3) 仅验证 DXGI Desktop Duplication 抓屏（打印第 1/2/30 帧 BGRA 像素统计）
dotnet run --project src\P2PRemote.Client -c Release -- capture-test --frames 60 --seconds 6

# 4) M2c 无窗口回环校验（推荐先跑，自动化友好；桌面静止时会重复上一帧并与目标 fps 节流）
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --seconds 10

# 5) M2c 窗口预览回环：弹出预览窗口，显示的是经 UDP 回环+解码后的桌面画面
dotnet run --project src\P2PRemote.Client -c Release -- loopback --seconds 15

# 6) 验证软件路径 / 单独隔离硬编或硬解
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --software-only --seconds 10
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --software-encode --seconds 10
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --software-decode --seconds 10

# 7) 自包含发布（win-x64，内含 .NET 运行时，无需目标机安装 SDK）
dotnet publish src\P2PRemote.Client\P2PRemote.Client.csproj -c Release -r win-x64 --self-contained true -o publish\win-x64
publish\win-x64\P2PRemote.Client.exe probe
publish\win-x64\P2PRemote.Client.exe loopback --no-window --seconds 10

# 7b) 统一客户端（控制端+被控端）单文件自包含发布（win-x64；仅生成一个 P2PRemote.App.exe）
dotnet publish src\P2PRemote.App\P2PRemote.App.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -p:DebugType=None -p:DebugSymbols=false -o publish\app-win-x64
publish\app-win-x64\P2PRemote.App.exe --smoke-test C:\tmp\app-smoke.log
publish\app-win-x64\P2PRemote.App.exe host --config %LOCALAPPDATA%\P2PRemote\host.json

# 8) Windows 上运行跨平台自测
dotnet run --project tests\P2PRemote.SelfTest -c Release

# 9) 输入注入短测（交互桌面 Session；Session 0 下验证拒绝注入）
P2PRemote.Client.exe input-selftest

# 10) 信道 2 端到端输入短测（被控端交互会话运行 input-host，控制端运行 input-client；默认仅绑定回环）
P2PRemote.Client.exe input-host --port 47830 --seconds 20
P2PRemote.Client.exe input-client --port 47830 --text "p2p" --click

# 11) 最小 Host Agent 入口（Punch/中继接收连接；--no-video 仅输入注入短测；--direct-port 本地直连）
P2PRemote.Client.exe agent --device-id <id> --device-secret <secret>
P2PRemote.Client.exe agent --direct-port 47830 --no-video --once --seconds 20

# 12) 完整被控端 Host：首次绑定设备身份（登录/注册账号 → 创建设备 → 同步连接密码）
P2PRemote.Client.exe host-setup --config %LOCALAPPDATA%\P2PRemote\host.json --user <账号> --password <账号密码> --register

# 13) 启动统一 App / 被控端（托盘 UI 默认即启动被控端；CLI `host`/`agent` 兼容旧 Host 参数）
P2PRemote.App.exe
P2PRemote.App.exe --config %LOCALAPPDATA%\P2PRemote\host.json --minimized
P2PRemote.App.exe host --config %LOCALAPPDATA%\P2PRemote\host.json
P2PRemote.App.exe host --headless --config C:\tmp\host.json --policy allow --log-file C:\tmp\host.log --record-input --test-echo-port 47991 --test-clipboard-text "host-clip"
P2PRemote.App.exe agent --headless --config C:\tmp\host.json --log-file C:\tmp\host.log
powershell -ExecutionPolicy Bypass -File scripts\windows\install-host-autostart.ps1 -ExePath <P2PRemote.App.exe> -ConfigPath <host.json>

# 14) 控制端端到端校验（CLI，可用 --password 走跨账号票据；--lan/--lan-peer 走 LAN）
P2PRemote.Client.exe guest-e2e --config <guest.json> --target <9位设备码> [--password <连接密码>] --echo-port 47991 --expect-clipboard "host-clip" --seconds 3
P2PRemote.Client.exe guest-e2e --config <guest.json> --target <9位设备码> --password <连接密码> --lan --lan-bind 127.0.0.1 --lan-peer 127.0.0.2:47820 --lan-loopback
```

`loopback` 通过标准（退出码 0）：渲染帧数 > 0、解码错误 = 0、解码帧数 = 渲染帧数且收到帧数 - 解码帧数 ≤ 4（解码流水线延迟）。输出会打印：

- 编码器 MFT 名称、是否硬件、回退原因；抓屏/输出分辨率；采集/编码帧数、码率与 fps；
- 解码器 MFT 名称、是否硬件、后端（`硬件 MFT` / `D3D11 DXVA` / `软件 MFT`）、回退原因；收帧/解码/渲染帧数、关键帧数、平均解码/渲染耗时；
- ARQ 统计（发送/重传/无效包、RTT、cwnd、消息数）。

解码器硬件优先分两级：先枚举独立硬件解码 MFT（`MFT_ENUM_FLAG_HARDWARE`）；若系统未注册（如本机 AMD 驱动），则把 D3D11 Device Manager 绑定到系统 H.264 解码 MFT，首帧输出 `IMFDXGIBuffer`/DXGI NV12 表面即判定 `D3D11 DXVA` 硬解生效；初始化/运行失败自动回退纯软件 MFT。`--software-encode` / `--software-decode` 可单独强制一侧走软件路径用于隔离测试。

`probe`/`capture-test`/`loopback` 启动时会设置 Per-Monitor V2 DPI 感知（避免 150% 缩放下 DXGI 输出被虚拟化为逻辑分辨率）。实测 AMD Radeon 780M 驱动在 `DuplicateOutput` 后首次 `AcquireNextFrame` 会返回空/黑表面（`capture-test` 第 1 帧回读 `Y mean=0`，第 2 帧起正常）；真实回环中抓屏在编码器初始化后开始，首帧编码画面正常。

若 `probe` 未列出硬件编码器，`loopback` 日志应出现 `[encoder] 硬件编码器不可用... 自动回退软件编码`，且 `hello` 中 `hardware=False`、`fallback=原因`——这也是硬件不可用时自动回退路径的验证方式。若硬件编码器初始化成功但首帧运行失败，则会出现 `硬件编码运行失败... 运行时回退软件编码`。

### 4.4 验证矩阵（编译 + 实机，如实标注）

| 项目 | Linux 编译/发布 | Linux 实际运行 | Windows 实机（8.163.29.60） |
|---|---|---|---|
| P2PRemote.Transport（ARQ/mux/UDP/中继封装） | ✅ | ✅ SelfTest 全部通过 | ✅ SelfTest 全部通过（Windows 10.0.26200 / .NET 10.0.14） |
| P2PRemote.Video（帧协议/AnnexB/合成编解码） | ✅ | ✅ SelfTest 全部通过 | ✅ SelfTest 全部通过 |
| P2PRemote.Session（Host/Controller/控制/视频信道） | ✅ | ✅ 合成管线回环通过 | ✅ 真实桌面回环通过（见 4.5） |
| P2PRemote.Session（Auth/Punch/Relay 服务端对接） | ✅ | ✅ ProtocolIT 本地协议桩+双进程全部通过 | ✅ 公网端点 Auth/Punch/Relay 联调通过（含跨账号密码授权端到端，见 4.6） |
| P2PRemote.ProtocolIT（协议联调工具） | ✅ | ✅ 本地协议桩+双进程全部通过（含 cross-account 27 项） | ✅ 在 Windows 服务器完成公网跨账号端到端联调（26 项全过，见 4.6） |
| 剪贴板 / 文件传输 / 端口映射（Session 核心） | ✅ | ✅ SelfTest 6 项新增全部通过（见 4.2） | ✅ 8.163.29.60:22266 交互桌面功能验证（见 4.8） |
| 输入注入（信道 2：协议/信道/闸门/主机 + SendInput） | ✅ 0 警告 | ✅ SelfTest 5 项新增全部通过（合并后 26 项）；ProtocolIT cross-account 27/27 | ✅ 8.163.29.60:22266 Session 1：input-selftest 全 PASS、input-host/client 45/45 与 7/7 注入、记事本输入与鼠标脚本（见 4.10） |
| WPF 远控面板与设置页接线 | ✅ 交叉编译 0 警告 | ❌ 无法运行 | ✅ 冒烟 + 交互桌面（见 4.8） |
| DXGI Desktop Duplication 抓屏 | ✅ 编译通过 | ❌ 无法运行 | ✅ Intel 机 Session 1：2560x1600，60 帧/1664ms ≈ 36 fps；✅ GPU 机 Session 8：2560x1600@60，无节流 60 帧/216~449ms（133~277 fps），首帧为空帧、第 2 帧起正常（见 4.7）；Session 0 无输出（不可用） |
| D3D11 VideoProcessor BGRA→NV12 / NV12→BGRA | ✅ 编译通过 | ❌ | ✅ `vp-test` 合成图校验通过；Intel 机真实桌面首帧 NV12 亮度均值 43.3；GPU 机 vp-test 通过（见 4.7） |
| MFT H.264 硬件编码 + 软件回退 | ✅ 编译通过 | ❌ | Intel 机：⚠️ QSV MFT 运行时报 `E_UNEXPECTED` → **自动回退软件成功**；GPU 机：✅ **`AMDh264Encoder` 硬编成功（DXGI 表面零拷贝输入，无回退）**，见 4.7 |
| MFT H.264 硬件解码 + 软件回退 | ✅ 编译通过 | ❌ | Intel 机：⚠️ 无硬件 H.264 解码 MFT → **自动回退软件成功**；GPU 机：✅ 无独立硬解 MFT，改用 **`Microsoft H264 Video Decoder MFT` + D3D11 Device Manager（DXVA）输出 DXGI NV12 表面，硬解生效**，软件-only 回退通过，见 4.7 |
| D3D11 SwapChain 渲染 + Win32 窗口 | ✅ 编译通过 | ❌ | ✅ Intel 机预览窗口可见并显示回环画面；✅ GPU 机窗口回环 10s：58.1 fps、渲染均值 1.65 ms、0 错误，见 4.7 |
| win-x64 自包含发布 | ✅ `dotnet publish` 成功（约 80MB，含 `P2PRemote.Client.exe`） | ❌ | ✅ 服务器上以 .NET SDK 10.0.403 构建并运行；未单独在服务器上运行 Linux 发布的产物 |

### 4.5 Windows 实机验证记录（2026-12-26，中继服务器 8.163.29.60）

环境：Windows NT 10.0.26200（Windows 11），Intel Core i5-5350U（2 核 4 线程，8GB），Intel HD Graphics 6000（驱动 20.19.15.5171），.NET SDK 10.0.403 / 运行时 10.0.14。桌面显示为 Intel 适配器 Output[0] `\\.\DISPLAY4` 2560x1600 @ (0,0)（GameViewer/RustDesk 虚拟显示驱动）。

**SSH 会话限制**：通过 SSH 登录后的进程位于 **Session 0（services，非交互）**，`probe` 显示 DXGI 输出为空，`capture-test`/`loopback` 报「未找到 DXGI 输出」（旧版本为 `HRESULT 0x887A0022`）。本次验证通过临时 SYSTEM 计划任务将测试进程启动到服务器已登录的交互桌面 **Session 1**（用户 laofei，证明进程内 `SessionId=1`）中执行；验证结束后已删除临时计划任务与测试目录。

实测结果：

| 步骤 | 命令（Session 1） | 结果 |
|---|---|---|
| probe | `probe` | 进程 `SessionId=1`；HW 编码器：`Intel® Quick Sync Video H.264 Encoder MFT`（HW Async）；SW 编码器：`H264 Encoder MFT`；HW H.264 解码器：无（仅有 Intel HW MJPEG/VP8）；SW 解码器：`Microsoft H264 Video Decoder MFT`；DXGI：`Adapter[0] Intel(R) HD Graphics 6000 / Output[0] \\.\DISPLAY4 2560x1600 attached=True`；D3D11 `Level_11_1`，DeviceManager 可用 |
| vp-test | `vp-test` | BGRA 源图亮度 mean=119.8；BGRA→NV12 mean=121.6（min 20 / max 223）；NV12→BGRA mean=118.8；NV12 上传/回读自检通过 |
| capture-test | `capture-test --frames 60 --seconds 6` | exit 0；2560x1600，60 帧 / 1664 ms ≈ **36.0 fps**；首帧 BGRA 回读 `Y mean=31.8 min=10 max=255`（与桌面截图一致，非空帧） |
| loopback（无窗口） | `loopback --no-window --seconds 10` | exit 0；收帧/解码/渲染 = 103/103/103，解码错误 0；**10.1 fps**，1.88 Mbps；解码均值 52.56 ms；编码器：Intel QSV 失败（DXGI 表面输入与系统内存输入均 `E_UNEXPECTED`）→ 回退软件 `H264 Encoder MFT`；解码器：无 HW MFT → 回退软件 `Microsoft H264 Video Decoder MFT`；ARQ 回环 retrans=0、invalid=0 |
| loopback（窗口） | `loopback --seconds 15` | exit 0；收帧/解码/渲染 = 237/237/237，解码错误 0；**15.6 fps**，4.83 Mbps；解码均值 53.14 ms、渲染均值 5.78 ms；ARQ retrans=1504（本机高码率突发下重传，全部恢复，invalid=0）；预览窗口 `P2PRemoteRenderWindow` 可见、尺寸 1296x839、标题「P2PRemote 回环预览 2560x1600@60」，将其置前后截图确认窗口内显示了经 UDP 回环解码的桌面画面（同桌面回环产生递归镜像属预期） |
| SelfTest | `dotnet run --project tests\P2PRemote.SelfTest -c Release` | 10 项全部 PASS（Windows 10.0.26200，.NET 10.0.14） |

结论与边界：

- **已验证**：交互桌面下 DXGI Desktop Duplication 可用（2560x1600，36 fps 抓屏）；GPU BGRA→NV12 与 NV12→BGRA 转换正确；真实桌面帧经 H.264 软编 → ARQ 信道 1 → H.264 软解 → D3D11 渲染窗口完整闭环，无解码错误；MFT 硬件编码/解码初始化或运行失败时自动回退软件路径工作正常；Win32 预览窗口可见并呈现实时回环画面。
- **未验证 / 受限**：该服务器 2 核 CPU + 旧版 Intel HD 6000 驱动下 2560x1600 软件编解码仅约 **10~16 fps**（4K60 与硬编吞吐未验证）；Intel QSV 硬编 MFT 虽被枚举但运行时 `E_UNEXPECTED`，硬件 H.264 解码 MFT 不存在，因此**硬件编解码成功路径需在具备可用硬件 MFT 的 Windows 机器上复验**；SSH/服务（Session 0）无法访问 DXGI，部署为服务形态时需额外处理交互会话/驱动支持。

### 4.6 服务端协议联调记录（2026-12-26）

联调环境与限制：当前 Linux 沙箱出站 TCP 仅能经本地 HTTP CONNECT 代理访问、出站 UDP 被阻断，因此 Auth 在 Linux 侧经代理验证；Punch/Relay 在 Windows 服务器上直接访问公网端点验证（中继服务器 8.163.29.60，打洞服务器 47.114.87.165；测试临时文件已清理，测试账号/设备为本次通过 Auth API 创建的测试数据）。本地双进程使用 `ProtocolIT mock-server` 协议桩。所有消息与真实服务端源码/响应逐项核对，DXGI/编解码不在本次范围。

| 联调项 | 端点/环境 | 结果 | 证据/备注 |
|---|---|---|---|
| Auth 注册/重复注册/错误密码/登录 token/申请设备×2/设备列表/隐私鉴权 | Linux 代理 → 8.163.29.60:10163 | ✅ 10/10 通过 | `AUTH_RESULT PASS` |
| Auth 同一套用例 | 中继服务器直连 → 8.163.29.60:10163 | ✅ 10/10 通过 | `AUTH_RESULT PASS` |
| Auth 同一套用例 | 打洞服务器直连 → 8.163.29.60:10163 | ✅ 10/10 通过 | `AUTH_RESULT PASS` |
| Punch 错误凭证被拒 / 注册返回 NAT 映射 / 离线目标报错 / 心跳 `heartbeat_ack` | 中继服务器 → 47.114.87.165:3478 | ✅ 通过 | 观察到公网映射 `39.186.45.20:7504`（本地端口 61891，确认经过 NAT），`online_devices=1` |
| Punch 注册→connect→punch/incoming→PPRB 探测→直连 ARQ 收发 20KB（同机同 NAT 双进程） | 中继服务器 → 公网 Punch | ✅ 通过 | `path=direct`，公网端点 `39.186.45.20:7530/7536` |
| 强制中继双进程（服务端生成 session + 真实中继 UDP 63187，同机经 frp 回环） | 中继服务器（同一主机双进程） | ⚠️ 不稳定：6 次 4 通过 2 失败 | 失败现象：host 等待载荷超时（OperationCanceledException）/ guest 连接被关闭；重试即通过。初步判断：同机双进程经 frp UDP 回环/同源 NAT 映射的瞬时问题（跨网络同项 6/6 稳定通过），未定位到客户端协议字段问题，未完全根因定位 |
| 跨网络自动路径（host 在中继服务器 NAT 39.186.45.20 ↔ guest 在打洞服务器 47.114.87.165） | 公网 Punch + 探测 + ARQ / 自动回退中继 | ✅ 通过 | 修复非对称回退后连续 8 次全部通过：5 次 `path=direct`（跨公网直连 ARQ 20KB 校验通过），3 次 `path=relay`（探测/直连失败自动回退中继并完成 ARQ） |
| 跨网络强制中继（同上两机，session 由真实 Punch 下发，经 8.163.29.60:63187） | 公网 Punch + Relay | ✅ 6/6 通过 | 连续 6 次 `path=relay`，中继注册 ready=2、双向 ARQ 20KB 校验通过 |
| 本地协议桩 Auth / Punch-check / 直连 / 强制中继 / 双方探测失败回退 / 非对称探测回退 | Linux 本地协议桩 + 双进程 | ✅ 全部通过 | 非对称场景：host 探测失败回退中继，guest 探测成功但 3s 直连握手超时后改新 socket 登记中继，两侧汇合成功 |
| 跨平台 SelfTest（含按真实协议重写的假中继） | Linux | ✅ 10/10 通过 | 中继测试断言注册端点数=2、转发包数>0 |
| **新增** Auth 扩展接口（设备密码设置/覆盖、authorize 取票、错误码） | Linux 代理 → 8.163.29.60:10163 | ✅ 17/17 通过 | `AUTH_RESULT PASS`（含 POST /api/device/password 首次/覆盖、旧密码 authorize 401、requester_device_id 格式 400、64 位 hex 票据 expires_in=120） |
| **新增** 本地 cross-account 全流程（含票据过期重取重试、来源限速、失败锁定） | Linux 进程内本地协议桩 | ✅ 27/27 通过 | `CROSS_ACCOUNT_RESULT PASS`；票据过期钩子触发 `重新取票重试` 后端到端直连 ARQ 20KB 校验通过 |
| **新增** 公网跨账号端到端：authorize → Punch connect 携带 ticket → Auth `/api/ticket/verify` → punch/incoming → ARQ | Windows 中继服务器 8.163.29.60 → Auth 8.163.29.60:10163 / Punch 47.114.87.165:3478 / Relay 8.163.29.60:63187 | ✅ 26/26 通过 | `CROSS_ACCOUNT_RESULT PASS`；Auth 设置/覆盖密码、旧密码/错密码 401、5 次失败锁定 429（`retry_after=300`）、Punch 无票/错票/改密撤销/发起设备不匹配/重放拒绝、有效票据下发 `punch`+`incoming`（`session_match=True same_owner=False`）、同账号免密、ConnectionNegotiator 跨账号直连 ARQ 20KB 校验通过（观察到公网映射 `39.186.45.20:7547/7548`，`path=direct`） |

**联调中发现并修复的客户端问题**：

1. 探测超时死循环：`ProbeAsync` 的 `Task.WhenAny` 在取消后未检查取消状态，对端不可达时循环空转、永不回退中继（本地 direct-fail 场景复现）。
2. 非对称可达死锁：跨网络实测出现 host 探测失败、guest 探测成功；旧逻辑一侧直连、一侧中继导致双方各自超时。现改为探测成功后仍需 3s 内完成直连 ARQ 握手，否则回退中继；并在回退中继时改用新 UDP socket，避免对端重试的直连 ARQ 包混入中继链路被当作原始 payload。

**未验证项（不写成通过）**：

- 公网“打洞失败自动回退中继”仅在跨网络 8 次自动路径中由 3 次自然回退触发（且本地 mock 非对称/不可达场景覆盖），未覆盖对称型 NAT/运营商 CGNAT/移动网络等更多 NAT 类型；
- Punch 心跳 `need_register` 触发的自动重注册逻辑已实现，但未在公网通过重启打洞服务或等待 30s 超时实测；
- 长时保活（超过 11.5s 心跳周期、中继 120s 空闲清理）与多会话并发未实测；
- 跨账号“设备码+密码”协议层已实现并公网验证；**未实测项**：公网上等待真实 120 秒票据自然过期（过期重取路径由本地协议桩钩子模拟验证）、真实对称型 NAT/CGNAT 下的跨账号打洞/中继、以及 UI 侧密码设置与取票提示接线（另行安排）；
- 4K60 视频流经公网 Punch/Relay 的带宽、时延与稳定性不在本次范围（仅用 20KB ARQ 消息验证链路连通与可靠性）。

### 4.7 GPU 机硬编硬解与 2560x1600@60 实测记录（2026-12-26，8.163.29.60:32322）

环境：Windows 11 家庭版 10.0.26300，AMD Ryzen 7 8845H + Radeon 780M（驱动 32.0.32031.5009），GameViewer Virtual Display Adapter；.NET SDK 10.0.405 / 运行时 10.0.16。桌面 `\\.\DISPLAY11` 当前 2560x1600@120（缩放 150%），交互会话为 **Session 8（用户 LaoFei）**；SSH 登录在 Session 0（无 DXGI），本次用临时计划任务（Interactive/LaoFei）把进程启动到 Session 8 执行，测完已删除任务与临时目录；未重启、未改永久显示设置。

**probe（`probe --types`，Session 8）**：

- 硬件编码 MFT：`AMDh264Encoder`（HW Async，NV12→H264，枚举到 2 条）；软件编码 MFT：`H264 Encoder MFT`。
- 硬件解码 MFT（H264→NV12）：**无**。全部硬件解码器仅有 `AMD MFT MJPEG Decoder`（MJPEG）与 `AMD D3D11 Hardware MFT Playback Decoder`（注册输入为 MPEG-4 Part 2：MP4S/M4S2/MP4V/DIVX/XVID，激活返回 `REGDB_E_CLASSNOTREG 0x80040154`）；软件解码 MFT：`Microsoft H264 Video Decoder MFT`。
- D3D11：`Level_11_1`，DeviceManager 可用；`ID3D11VideoDevice` 枚举到 20 个解码 profile，其中含 **`H264_VLD_NOFGT`（NV12 支持）**。
- 实际选用（不只看枚举）：编码器 `AMDh264Encoder`（硬件=True，回退=无，DXGI 表面输入零拷贝）；解码器由 `Microsoft H264 Video Decoder MFT` 绑定 D3D11 Device Manager 后输出 **2560x1600 NV12 DXGI 纹理数组（array=9）**，判定为 **D3D11 DXVA 硬件解码生效**。

**实测结果**：

| 步骤 | 命令（Session 8） | 结果 |
|---|---|---|
| vp-test | `vp-test` | 通过；BGRA/NV12 往返与 VideoProcessor 转换均值正常 |
| capture-test | `capture-test --frames 60 --seconds 6` | exit 0；2560x1600@60，60 帧 / 216~449 ms（无节流 ≈133~277 fps）；第 1 帧 BGRA 回读 `Y mean=0.0`（AMD 驱动 DuplicateOutput 后首帧空表面），第 2 帧 `Y mean=93.1 min=0 max=255`、第 30 帧 `91.3`（正常桌面画面） |
| loopback 硬编+硬解（无窗口 10s） | `loopback --no-window --seconds 10 --fps 60` | exit 0；收/解/渲 = **598/597/597**，解码错误 **0**；**59.4 fps**，**39.68 Mbps**，解码均值 **4.49 ms**，渲染均值 0.00 ms；编码器 `AMDh264Encoder`（硬件=True，回退=无），解码器 `Microsoft H264 Video Decoder MFT [D3D11 DXVA]`（硬件=True，后端 D3D11 DXVA，回退=无）；ARQ retrans=0、invalid=0 |
| loopback 硬编+硬解（窗口 10s） | `loopback --seconds 10 --fps 60` | exit 0；收/解/渲 = **584/583/583**，解码错误 **0**；**58.1 fps**，**38.83 Mbps**，解码均值 **4.81 ms**，渲染均值 **1.65 ms**；编码/解码同上 |
| loopback 仅硬编（软解 12s） | `loopback --no-window --seconds 12 --fps 60 --software-decode` | exit 0；61.2 fps，40.85 Mbps，解码均值 9.73 ms；编码器 `AMDh264Encoder`（硬件=True），解码器软件 `Microsoft H264 Video Decoder MFT` |
| loopback 仅硬解（软编 12s） | `loopback --no-window --seconds 12 --fps 60 --software-encode` | exit 0；101.1 fps（该次为节流前版本），11.06 Mbps，解码均值 7.89 ms；编码器软件 `H264 Encoder MFT`，解码器 `[D3D11 DXVA]`（硬件=True） |
| loopback 全软件（10s） | `loopback --no-window --seconds 10 --fps 60 --software-only` | exit 0；49.1 fps，5.03 Mbps，解码均值 9.91 ms；编码器 `H264 Encoder MFT`（硬件=False），解码器软件 `Microsoft H264 Video Decoder MFT` |
| 码率参数验证（6s，目标 5 Mbps） | `loopback --no-window --seconds 6 --fps 60 --bitrate 5000000` | exit 0；实测 8.49 Mbps（目标 20 Mbps 时实测 39.68 Mbps）。`AMDh264Encoder` 接受 `ICodecAPI` MeanBitRate/GOP 与输出类型 AvgBitrate，但 RateControlMode `IsModifiable` 返回 `E_NOTIMPL`、`SetValue` 返回 `0x80040314`，实际码率约为目标的 1.7~2 倍（与桌面内容相关） |
| GPU 引擎利用率采样 | 12s 无窗口回环期间用 `Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine` 每 400ms 采样 | GPU `Video` 引擎均值 **33.4%**（峰值 40%）、`Compute` 40.4%、`3D` 5.1%、`Copy` 1.5%；进程 CPU 约 1.56%（16 逻辑核）；佐证硬编/硬解在 GPU VCN 上执行（该采样运行因 WMI 开销为 47.2 fps，非性能基准） |
| SelfTest | `dotnet run --project tests\P2PRemote.SelfTest -c Release` | 10 项通过（首次运行 1 项 ARQ 丢包/乱序/重复测试超时，重跑全部通过；本次未改动 Transport） |

**4K60 尝试与限制**：`\\.\DISPLAY11`（GameViewer Virtual Display Adapter）枚举到 65 个模式，最高 **2560x1600**（48/60/75/100/120 Hz），**没有 3840x2160**；`ChangeDisplaySettingsEx(CDS_TEST)` 测试 3840x2160@60 / @30 均返回 `-2`（`DISP_CHANGE_BADMODE`）。未修改任何永久显示设置。因此 **4K60 全链路（采集-编码-传输-解码-渲染）在本机无法验证，不写成通过**；本机验证上限为 2560x1600@60（上表 59.4 fps 无窗口 / 58.1 fps 窗口）。

**本次发现并修复的客户端问题（见对应源码）**：

1. **`MF_MT_FRAME_SIZE` 宽高写反**（`MftH264Encoder.cs` / `MftH264Decoder.cs`）：原代码把高 32 位当高度，导致 2560x1600 被声明为 1600x2560；AMD 编码器 DXGI 表面输入因尺寸不匹配 `E_FAIL`、解码器输出 1600x2560 转置表面并触发驱动崩溃。修正为高 32 位宽、低 32 位高后，编码器 DXGI 零拷贝输入成功、解码输出 2560x1600。
2. **AMD 无独立 H.264 硬解 MFT 时的 D3D11 DXVA 硬解路径**（`MftH264Decoder.cs`）：两级硬解选择（独立 HW MFT → 系统解码 MFT + D3D11 Device Manager，以 DXGI 表面输出判定硬解生效）+ 运行失败自动回退软件；`Backend` 输出实际后端。
3. **DXGI 解码表面回读句柄生命周期**（`MftH264Decoder.cs`）：缓存/正确持有 `IMFDXGIBuffer::GetResource` 返回的纹理包装，修复运行数秒后 `amdxx64.dll` `0xC0000005`（偏移 `0x12478b`）访问冲突。
4. **异步硬编输入样本生命周期**（`MftH264Encoder.cs`）：`ProcessInput` 后把输入样本保留到本次输出完成（`WaitForHaveOutput` + `DrainOutputs`）再释放，避免异步硬件 MFT 读取已释放的 DXGI 表面。
5. **帧率节流与 60fps 复现**（`RemoteSessionHost.cs`、`Program.cs`）：按目标 fps 节流（1ms 短等待 + 末尾自旋），避免 120Hz 桌面下无限超频到 90~100fps 拖垮链路；回环重复帧 `AcquireTimeoutMs=2ms`，桌面静止时也能稳定 60fps。
6. **DPI 感知**（`DpiAwareness.cs`、`Program.cs`、`MftProbe.cs`、`DxgiDesktopCapture.cs`）：启动时设置 Per-Monitor V2；修复 150% 缩放下 DXGI 输出被报告为 1707x1067 的问题。
7. **ICodecAPI 封装**（`CodecApi.cs`、`MftH264Encoder.cs`）：支持 MeanBitRate / GOP / ForceKeyFrame / RateControlMode 查询设置；AMD 驱动 RateControlMode 不可修改的问题已如实记录。
8. **诊断增强**（`MftProbe.cs`）：`probe --types` 打印 MFT 激活后的可用输入/输出类型、注册类型、D3D11 解码 profile；`capture-test` 打印第 1/2/30 帧回读，确认 AMD 首帧空表面特性。

**已验证通过 / 未验证或受限（如实区分）**：

- **已验证通过**：`AMDh264Encoder` 硬编（DXGI 表面零拷贝输入、无回退）；`Microsoft H264 Video Decoder MFT` + D3D11 Device Manager 的 DXVA 硬解（输出 DXGI NV12 表面、无回退）；2560x1600@60 无窗口 59.4 fps / 窗口 58.1 fps 闭环 10s，解码错误 0；GPU Video/Compute 引擎有实际负载；软件-only 路径通过；Linux 与 Windows SelfTest 通过。
- **未验证 / 受限**：4K60 全链路（显示模式不支持，未测）；长时间稳定性（仅 10~12s 多次运行，未做分钟/小时级）；真实网络下的 2560x1600@60/4K 带宽与中继表现；AMD 硬件编码精确码率控制（实际约为目标 1.7~2 倍）；硬解表面到渲染的零拷贝（当前解码器仍回读 CPU NV12 再上传渲染，解码均值 4.5ms 含回读）；`CODECAPI_AVEncVideoForceKeyFrame` 已接线但未单独触发验证；硬件编解码初始化/运行失败自动回退在本机未自然触发（软件-only 与旧 Intel 机回退路径覆盖）。

### 4.8 剪贴板 / 文件传输 / 端口映射功能验证记录（2026-12-26，8.163.29.60:22266）

环境：Windows 联调机 `8.163.29.60:22266`（Windows 10.0.26200，.NET SDK 10.0.405/运行时 10.0.14），交互桌面会话为 **Session 1（用户 laofei）**；通过 SSH 经 127.0.0.1:18080 HTTP CONNECT 执行命令，用临时计划任务（`laofei`/Interactive）在 Session 1 内运行验证，验证结束后已注销临时任务并删除 `C:\tmp\p2p-feat` 与临时打包文件；未重启机器、未修改任何服务进程/Auth/Relay/frp/看门狗/防火墙/永久显示设置。该机硬件编码不可用，本次仅做功能验证（不涉及 DXGI/MFT 硬编硬解与 4K60）。

| 项目 | 命令/方式 | 结果 |
|---|---|---|
| Linux 完整构建（不含 WPF 的运行时 RID 限制；App 单独 `-r win-x64`） | `dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64`；各 net10.0 工程/测试 | ✅ 0 警告 0 错误 |
| Windows 完整解决方案构建 | `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误 |
| Linux SelfTest | `dotnet run --project tests/P2PRemote.SelfTest -c Release` | ✅ 16/16 PASS（新增 6 项 + 原 10 项；ARQ 丢包测试偶发一次 30s 超时，连续复跑 3 次均通过，未改动 Transport 语义，仅增加同信道发送串行化） |
| Linux ProtocolIT | `ProtocolIT cross-account`（进程内本地桩） | ✅ 27/27 PASS（`CROSS_ACCOUNT_RESULT PASS`） |
| Windows SelfTest | Session 0 与交互 Session 1（`laofei`）各跑一遍 | ✅ 16/16 PASS（`全部自测通过`；交互会话单独日志 `SELFTEST_EXIT=0`） |
| Windows ProtocolIT | `ProtocolIT cross-account` | ✅ 27/27 PASS（`CROSS_ACCOUNT_RESULT PASS`） |
| WPF 运行时冒烟（交互 Session 1） | `P2PRemote.App.exe --smoke-test C:\tmp\p2p-feat\smoke.log` | ✅ `SMOKE PASS`（LoginView/ShellView/DevicesView/Settings 4 Tab/ConnectDialog/RemoteWindow；`SMOKE_EXIT=0`） |
| WPF 正常启动存活（交互 Session 1） | 启动 App 6 秒检查进程存活后结束 | ✅ `NORMAL_ALIVE=True` |
| 现场清理 | 注销 `P2PFeatVerify`，删除临时目录/压缩包，检查残留任务 | ✅ 临时任务/目录/文件均不存在；原 `P2P-AuthServer`/`P2P-RelayServer`/`P2P-FrpWatchdog` 保持不变 |

**未验证/受限（不写成通过）**：

- WPF 端仅作为控制端接线，未内置被控端 Agent；真实“控制端 WPF ↔ 被控端 Host Agent”端到端（含文件面板选择真实文件、系统剪贴板跨端回放、端口映射面板点击转发）未在两台真机间联调，核心链路已由 SelfTest 的 Host/Client 双端在 Windows/Linux 实测；
- 非回环监听/目标的白名单授权与端口映射 TCP 高并发（超过限额压力）仅做逻辑/限额用例验证，未跨公网真实目标实测；
- 剪贴板 Windows 敏感标记读取与 WPF 图片剪贴板应用尚未在交互桌面做人工视觉/剪贴板回放验收（仅通过核心会话与冒烟覆盖）；端口映射与文件传输在真实公网/高延迟丢包下的吞吐与断线续传未做专项长稳测试。

### 4.9 局域网直连与显示控制（2026-12-26）

详细记录与文件清单见 [WORK_SUMMARY_LAN_DISPLAY.md](WORK_SUMMARY_LAN_DISPLAY.md)。

- **LAN Direct**：`UnifiedUdpTransport` 单 UDP socket 统一 Punch 注册/心跳/探测、LAN 发现（UDP 47820 广播 + 组播 239.255.42.99 TTL=1）、直连 ARQ 与中继数据；`lan.query/lan.reply/lan.connect/lan.accept/lan.reject`，发现窗口 800ms、建链 1200ms、缓存 10 分钟；选路 **LAN Direct > WAN Direct > Relay**，被拒/忙/公钥不一致不回退。Ed25519 公钥 TOFU/服务端值校验后再发 token/密码；准入 Off / SameAccountOnly / SameAccountAndDeviceCode；专用网络默认开、公用网络默认关；`scripts/windows/install-lan-firewall.ps1` 仅专用网络放行 UDP 47820。
- **显示控制**：控制信道 `display.request/display.result` 回执；被控端临时分辨率（`CDS_FULLSCREEN`，不写注册表，会话结束自动恢复）、`SC_MONITORPOWER` 关闭/点亮显示器（会话结束自动点亮）、虚拟显示适配器/活动输出检测（服务器活动输出为 GameViewer 虚拟显示；新建/激活 IddCx 虚拟屏为明确阻塞点，未伪称完成）、GDI 桌面抓屏回退；缩放按设计基线在控制端本机即时生效。
- **验证**：Linux SelfTest（合并并行剪贴板/文件传输/端口映射后 26 项，含输入 5 项）全过、ProtocolIT cross-account 27 项全过、单 socket 中继回退双进程 PASS、双进程 LAN（密码 / 同账号 token）`path=lan` PASS；Windows 服务器（8.163.29.60:22266）完整解决方案 0 警告 0 错误、SelfTest（合并后）全过、`display-test`（DXGI 与 GDI）PASS（2560x1600@144 ↔ 1920x1080@60 临时切换/恢复，关闭显示器后捕获重建并继续出帧）、App `--smoke-test` PASS。双机 LAN 因两台机器均为 Public 网络配置且禁止改防火墙，未实测；详见总结。

### 4.10 输入注入验证记录（2026-12-26，8.163.29.60:22266）

环境：Windows 10.0.26200，交互桌面 Session 1（用户 laofei，显示 2560x1600，中文输入法 zh-CN）；SSH 经 127.0.0.1:18080 HTTP CONNECT；测试通过临时计划任务（laofei/Interactive，`-WindowStyle Hidden`）在 Session 1 运行，控制端与构建在 Session 0/本地执行；测完已注销临时任务并删除临时目录。未重启、未修改 Auth/Relay/frp/看门狗/永久显示设置；测试程序默认仅绑定 127.0.0.1 避免触发防火墙弹窗（一次历史弹窗已选择「取消」关闭，未添加放行规则，测试产生的临时路径 Block 规则已清理）。

| 项目 | 命令/方式 | 结果 |
|---|---|---|
| Linux 完整构建 + Windows 解决方案构建 | `dotnet build P2PRemote.sln -c Release`（Windows） | ✅ 0 警告 0 错误 |
| Linux / Windows SelfTest | `P2PRemote.SelfTest`（Session 0 与 Session 1） | ✅ 合并后 26/26 PASS（含输入 5 项） |
| Windows ProtocolIT | `ProtocolIT cross-account` | ✅ 27/27 PASS（`CROSS_ACCOUNT_RESULT PASS`） |
| 注入器短测（交互桌面） | `P2PRemote.Client.exe input-selftest`（Session 1） | ✅ `INPUT_SELFTEST PASS`：Session 1 可用；`p2p` 输入、Ctrl+A 组合键状态、Shift+P 大写、退格、鼠标点击/拖拽/滚轮全部 PASS（测试控件禁用 IME 关联以验证字面输入） |
| 注入器拒绝（非交互） | `input-selftest` 于 Session 0 | ✅ `non-interactive-refused`（`IsAvailable=false`，拒绝注入） |
| 信道 2 端到端文本 | Session 1 `input-host --port 47831` + `input-client --click --text "p2p remote input 2026"` | ✅ 控制端 posted/sent=45，主机 received=45 injected=45 ignored=0 malformed=0 errors=0；记事本 `notepad_test.txt` 文本长度变化（中文 IME 影响部分字母，事件确实注入目标窗口） |
| 信道 2 端到端鼠标 | Session 1 `input-host --port 47832` + `input-client --mouse` | ✅ 控制端 posted=45 sent=7（合并 38），主机 received=7 injected=7 errors=0；光标位置与点击/拖拽/滚轮脚本执行完成 |
| WPF 运行时冒烟 | `P2PRemote.App.exe --smoke-test`（Session 1） | ✅ `SMOKE PASS`（含输入暂停/快捷键说明命令调用） |

**未验证/受限（不写成通过）**：
- WPF 远控窗口的键鼠捕获/坐标映射未做双机真实远控视觉验收（本任务按收窄范围仅验证注入器与信道 2 端到端；WPF 已接线并通过冒烟与编译）；
- 被控端中文 IME 激活时，注入字母会进入输入法组合（与物理键盘一致）；测试控件禁用 IME 验证了字面字符与修饰键；未做输入法候选/中文上屏专项验证；
- 完整常驻 Host Agent、多信道宿主整合、双机端到端与 4K 下输入延迟未验证（另行安排）。

### 4.11 Host Agent 与双机端到端验证记录（2026-12-26，历史记录：当时 Host 为独立工程，现已合并进 `P2PRemote.App`，入口为 `P2PRemote.App.exe host/agent`）

| 项目 | 环境/方式 | 结果 |
|---|---|---|
| Linux 构建 | `dotnet build`（Host win-x64 / Client / SelfTest / ProtocolIT） | ✅ 0 警告 0 错误 |
| Windows 完整解决方案构建 | 8.163.29.60:22266 `.NET SDK 10.0.403` `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误 |
| SelfTest | Linux + Windows Session 0：`P2PRemote.SelfTest --quick` | ✅ 28/28 PASS（含 Host 配置/策略、Host 会话整合端到端：视频/剪贴板/文件/端口映射/输入/显示） |
| ProtocolIT agent-e2e | Linux + Windows：本地协议桩 + HostAgent 全链路 | ✅ 18 项 PASS：同账号免密直连、跨账号票据（中继路径）、错误密码拒绝、Ask 拒绝/接受、Off 停监听、LAN 同账号 token、视频/剪贴板/文件/端口映射/输入/显示 |
| ProtocolIT cross-account | Linux：回归 | ✅ 27/27 PASS（不退化） |
| WPF / Host UI 冒烟 | 8.163.29.60:22266 Session 1（laofei）`P2PRemote.App.exe --smoke-test`、`P2PRemote.Host.exe --smoke-test` | ✅ `SMOKE PASS`、`HOST_SMOKE PASS` |
| 双机同账号真实 E2E | Host：22266 Session 1（laofei，真实 DXGI 2560x1600 + MFT/QSV 失败回退软件编码 + Windows 剪贴板桥 + 记录型输入注入）；控制端：32322 Session 0 后台无窗口 `guest-e2e`（MFT H.264 D3D11 DXVA 硬解） | ✅ `GUEST_E2E_RESULT PASS path=direct`：解码 50 帧 0 错误（fps≈6.9，2 核软编限制）、剪贴板双向、文件 128KiB 上传下载一致、端口映射回显一致、输入 6 条收到/注入 6、显示 get_state 正常 |
| 跨账号真实 E2E（LAN 回环） | Host：22266 Session 1（LAN 127.0.0.2:47820，`access=allow`、`clipboard=allow`）；控制端：22266 Session 0 `guest-e2e --password HostPass#2026 --lan --lan-bind 127.0.0.1 --lan-peer 127.0.0.2:47820 --lan-loopback` | ✅ `GUEST_E2E_RESULT PASS path=lan same_owner=False auth=password`：Auth 密码授权通过，解码 47 帧 0 错误、剪贴板双向、文件上传下载一致、端口映射回显、输入 6 条、显示 get_state 正常 |
| 跨账号公网票据 | 32322 `guest-e2e --password` 经公网 Punch/Relay | ⚠️ 取票成功、`same_owner=False auth=ticket`、ARQ/hello 建立；但两机同处同一 NAT 时直连握手超时回退中继，2560x1600 大帧在中继路径 15s 内未收到首帧（记录为限制，未写成通过） |
| SendInput 注入器接入 | 22266 Session 1 Host 默认模式（不发送输入事件） | ✅ 日志 `输入注入: Win32 SendInput 可用=True`、`输入注入就绪: Win32 SendInput`（真实注入行为由 4.10 的 `input-selftest` 验证；本次为避免干扰用户桌面仅用记录型注入器验证信道 2 计数） |
| 清理 | 两台 Windows 机器 | ✅ 已注销临时计划任务 `P2PHost*`/`P2PGuest*`、结束测试进程、删除 `C:\tmp\p2p-host-*`；未重启、未改动 Auth/Relay/frp/看门狗/防火墙/永久显示设置 |

### 4.12 Host 合并进 `P2PRemote.App` 与单文件发布参数验证记录（2026-12-27）

| 项目 | 环境/方式 | 结果 |
|---|---|---|
| Linux 构建 | App `-r win-x64`、Client `-r win-x64`、AppTests `-r win-x64`、SelfTest、ProtocolIT | ✅ 全部 0 警告 0 错误 |
| Linux SelfTest | `dotnet run --project tests/P2PRemote.SelfTest -c Release` | ✅ 28/28 PASS（含 Host 配置/策略、Host 会话整合端到端） |
| Linux ProtocolIT | `cross-account` + `agent-e2e`（本地协议桩） | ✅ `CROSS_ACCOUNT_RESULT PASS`（27/27）、`AGENT_E2E_RESULT PASS`（18 项） |
| 单文件自包含发布 | Linux 交叉 `dotnet publish src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/app-win-x64` | ✅ 产出单一 `P2PRemote.App.exe`（约 75 MB，另附 pdb）；Windows 联调使用 `dotnet build` 输出，未单独运行该单文件产物 |
| Windows 构建 | 22266 `.NET SDK 10.0.403`、32322 `.NET SDK 10.0.405`：`dotnet build P2PRemote.sln -c Release` + AppTests `-r win-x64` | ✅ 两台均 0 警告 0 错误 |
| Windows SelfTest / ProtocolIT | 22266 Session 0 | ✅ SelfTest 全过；`cross-account` PASS；`agent-e2e` PASS |
| Windows WPF 冒烟 | 22266 Session 1（laofei）：`P2PRemote.App.exe --smoke-test`、`P2PRemote.App.exe host --smoke-test`、`P2PRemote.AppTests.exe` | ✅ `SMOKE PASS`（exit 0）、`HOST_SMOKE PASS` + `SMOKE PASS`（exit 0）、`APP_TESTS PASS`（11/11，含 HostView/ApprovalWindow/共享设置同步断言） |
| GUI 自动被控与单实例 | 22266 Session 1：`P2PRemote.App.exe --config <host.json> --log-file <log> --minimized`（host.json 已绑定设备、无 App 登录）；随后同会话启动第二个 App | ✅ 启动即完成设备校验、`开始监听：设备=296851167 策略=allow`、`注册成功 observed=39.186.45.20:7601`；第二实例 exit 0 且仅保留 1 个 P2PRemote.App 进程；同期旧无头实例仍占锁时新无头实例检测到 `host.json` 占用并退出 2（未双开监听） |
| 双机同账号真实 E2E | 被控端：22266 Session 1 运行合并后 `P2PRemote.App.exe host --headless`（真实 DXGI 抓屏；Intel QSV 运行失败自动回退软件 H.264；`--record-input`、`--test-echo-port 47991`、`--test-clipboard-text "merge-clip"`，fps=10/4Mbps）；控制端：32322 Session 0 `P2PRemote.Client.exe guest-e2e`（MFT H.264 D3D11 DXVA 硬解） | ✅ `GUEST_E2E_RESULT PASS path=relay`：解码 59 帧 0 错误（fps≈7.6）、剪贴板双向（`match=True`）、文件 128KiB 上传下载一致、端口映射回显 41/41、输入 6 条收到/注入 6、显示 get_state 正常（另一次 `path=direct` 会话解出 86 帧 0 错误、显示/输入/剪贴板上行正常；同 NAT 下直连握手偶发成功后回退中继） |
| 双机跨账号“设备码+密码”真实 E2E | 同上被控端；控制端 32322 另一账号设备 `guest-e2e --password`（Auth `/api/device/authorize` 取票 → Punch 携带 ticket → 票据校验） | ✅ `GUEST_E2E_RESULT PASS path=relay same_owner=False auth=ticket`：`已获取连接授权票据 expires_in=120s`，解码 60 帧 0 错误、剪贴板双向、文件往返一致、端口映射回显、输入 6 条、显示正常 |
| 清理 | 22266 / 32322 | ✅ 已注销 `P2PMerge*` 计划任务、结束测试进程、删除 `C:\tmp\p2p-merge*` 与临时 AppData 文件；未改 Auth/Relay/Punch/frp/看门狗/防火墙/永久显示设置，未动服务端 |

> 说明：双机两机处于同一 NAT，Punch 探测成功后直连 ARQ 握手有时 3 秒内无法完成（同机跨网络测试的既有现象），自动回退中继后全功能通过；未把单文件产物在 Windows 上的独立运行列为已验证。

## 5. 已知限制 / 后续阶段

- **已实现（本轮）**：被控端 **Host 已合并进 `P2PRemote.App`**，同一程序同时为控制端与被控端：启动即同步/使用设备身份、Punch 注册与 10s 心跳、可接受远控；单一主窗口与托盘（「本机被控」页 + 顶栏状态 + Ask/剪贴板确认弹窗）；设备码/连接密码/准入策略 Off-Ask-Allow/文件根目录/剪贴板/LAN/输入/端口映射设置合并并与 `settings.json` 双向同步；App 单实例与 `host.json` 占用锁防双开冲突；`P2PRemote.App.exe host/agent` 兼容旧 Host CLI，`P2PRemote.Client agent/host-setup/guest-e2e` 保留；单文件自包含 win-x64 发布参数见 4.3 步骤 7b。此前已实现输入注入（2）、剪贴板（3）、文件传输（5）、端口映射（7）、LAN 直连与显示控制（4.9）及 WPF 接线。
- **未包含**：远程命令行（信道 4 占位 TODO，Host 会话已保留编号并标注未实现）、音频（信道 6 保留）、新建/激活 IddCx 虚拟屏、4K60 专项性能调优与实测；WPF 远控窗口与 Host 的交互式真实视觉/键鼠人工验收未做（控制端端到端由 CLI `guest-e2e` 验证，WPF 已通过冒烟与编译）；公网中继路径 2560x1600 大帧首帧超时未根因（LAN/直连路径已通过）。`MuxChannelIds` 已为这些功能预留信道与协议位置。跨账号“设备码+密码”的服务端协议与客户端 ProtocolIT 已对接完成（见 3.3 / 4.6），UI 上的密码设置与取票提示待 UI 任务另行接线。
- **输入注入限制**：键盘事件仅传 VK/扫描码（不传 Unicode 文本），受被控端当前输入法与系统热键影响（Ctrl+Alt+Del 无法注入，Alt+Tab/Win 等可能被本机拦截）；注入器仅在交互桌面 Session 可用，Session 0/锁屏输入桌面不可用时拒绝；WPF 输入捕获在原生视频子窗口上，需先点击画面聚焦，焦点丢失/切换模式/暂停时自动释放；鼠标移动合并限速约 125Hz（可配置）；`MouseModeIndex`（本地/远程/触控）仍为占位 TODO。
- **剪贴板限制**：WPF 端采用 600ms 轮询（文本/PNG），非事件驱动；敏感内容识别为启发式（口令赋值/私钥/JWT/银行卡 + Windows 敏感标记），不能覆盖所有业务敏感格式；PNG 经 WPF 解码→再编码可能改变字节，本地图片回环靠一次性忽略标记避免回声，跨端图片内容语义以像素为准。剪贴板内容不落盘、不记日志；主机 `Ask` 弹窗未配置回调时拒绝。
- **文件传输限制**：`.p2premote-part` 临时文件在显式取消时删除，连接异常断开时保留供断点续传；断点仅按长度续传，若源文件变化则由最终 SHA-256 校验拒绝并清理 part；默认单文件 4 GiB、并发 4、目录项 10000；目录上传/下载为客户端递归逐文件实现（无单独打包协议）；WPF 仅提供基础浏览/下载/上传/取消/覆盖确认面板，暂无拖拽与多选队列并发控制。
- **端口映射限制**：默认仅回环；非回环需客户端白名单+显式授权且被控端允许并在目标白名单内；WPF 面板本地监听固定为 127.0.0.1（非回环监听仅核心 API 支持，设置页白名单用于目标/未来监听配置）；活跃流为每流 256KiB 窗口，目标写入阻塞会经窗口反压到对端 TCP；当前无 UDP 映射。
- **4K60 / 硬件编解码**：GPU 验证机（AMD Radeon 780M）已验证 **2560x1600@60 硬编（AMDh264Encoder）+ DXVA 硬解（Microsoft H264 Video Decoder MFT + D3D11 Device Manager）** 闭环（见 4.7）；但该机虚拟显示器最高 2560x1600，**4K60 全链路仍未验证**（硬件编码器/解码 profile 能力未以 4K 桌面实测）。AMD 驱动未注册独立 H.264 硬件解码 MFT，硬解依赖系统解码 MFT 的 D3D11 DXVA 路径；`AMDh264Encoder` 的 `CODECAPI_AVEncCommonRateControlMode` 不可修改且实际码率约为目标 1.7~2 倍（例如目标 20 Mbps 实测约 39.7 Mbps），长时间高负载稳定性仅做 10~12s 级验证。
- **解码输出路径**：硬件解码（DXVA）表面目前在解码器内回读为系统内存 NV12 再上传渲染，逻辑简单但多一次 GPU↔CPU 往返（2560x1600 实测解码均值约 4.5 ms，含回读）；4K60 前建议改为 D3D11 纹理零拷贝直渲（共享纹理或同设备渲染）。
- **关键帧强制**：已接入 `ICodecAPI::SetValue(CODECAPI_AVEncVideoForceKeyFrame)`（支持时可靠触发 IDR），并保留样本属性 `MFSampleExtension_VideoEncodePictureType=IDR` 作为兜底；本机硬编场景的单独强制关键帧尚未专项验证，默认 GOP 为 2s。
- **抓屏细节**：全帧抓取 + 全帧转换，未利用 dirty rects/move rects 优化；未合成硬件鼠标指针（Desktop Duplication 帧默认不含指针，后续需读取 pointer shape 绘制）；已按所有 DXGI 适配器枚举输出并在拥有目标输出的适配器上创建设备（适配虚拟显示器/多显卡）；**DXGI Desktop Duplication 要求交互式桌面会话**，SSH/服务 Session 0 下枚举不到输出。
- **中继/打洞/认证**：已按线上真实协议完成联调（HTTP 认证 API、Punch `connect`/`punch`/`incoming` 与服务端 session、Relay `0x01/0x02/0x03` 帧协议、跨账号设备密码与一次性授权票据），但仍受限于测试覆盖：更多 NAT 类型、长时心跳/中继空闲清理、多会话并发与真实 4K 视频流经中继的吞吐未验证；同机经 frp 回环的双进程中继测试存在偶发失败（跨网络稳定），需后续复测定位。认证服务端已提供设备连接密码（scrypt 加盐哈希）/authorize 取票/票据校验接口，客户端协议层已对接并验证；UI 侧密码设置与取票提示待另行接线。
- **传输层**：视频信道按要求采用可靠有序传输（ARQ 信道 1）；弱网高丢包下可能出现队头阻塞影响实时性，后续可增加不可靠/部分可靠模式或帧级丢弃策略（当前由发送端背压自然降帧）。
- **测试**：跨平台自测为控制台断言程序（无 xUnit 依赖），覆盖点见 4.2，已在 Linux 与 Windows 通过；Windows 媒体链路目前用 `probe` / `vp-test` / `capture-test` / `loopback` 做实测验证，尚未固化为自动化断言测试。

---

## 开机自启（SCM LocalSystem 服务 + 控制台 SYSTEM 助手）

架构文档见 [docs/specs/autostart-architecture.md](docs/specs/autostart-architecture.md)（设计提交 `afa82a0`）。

- **单程序多角色**：`P2PRemote.App.exe` 仍是唯一发布产物：默认 WPF GUI；`--service` 由 SCM 启动（Session 0 LocalSystem）；`--desktop-helper` 由服务复制 SYSTEM 令牌并 `SetTokenInformation(TokenSessionId)` 到活动控制台会话后经 `CreateProcessAsUserW` 在 `WinSta0\Default` 启动；`--autostart-install/uninstall/status` 为 UAC 提权 Broker/查询入口。
- **职责边界**：Session 0 服务承载 Punch 注册/心跳、LAN 发现/监听、Relay、ARQ、鉴权准入、文件传输与端口映射、会话监控、助手生命周期与 `SendSAS(false)`；助手只做桌面抓屏/编码（DXGI Desktop Duplication 优先，失败回退 GDI）、输入注入、剪贴板与显示控制，不接触网络、不读 `host.json`、不接触设备密钥/密码/token/票据。服务与助手仅通过仅 SYSTEM 可访问且校验 PID/令牌/会话/世代的命名管道通信。
- **无登录在线与桌面跟随**：助手专用抓屏线程 `OpenInputDesktop + SetThreadDesktop` 跟随 Default ↔ Winlogon/UAC，桌面切换或 ACCESS_LOST 时释放并重建 duplication 与编码器，清空旧帧，双路径失败进入 `no_desktop`（不输出黑帧/旧桌面帧）。锁屏/解锁/登录/注销不重启助手；控制台会话 ID 变化时服务暂停媒体、恢复输入/显示、Job 终止旧助手并在新会话重启，ARQ 网络端点保持不断。
- **设置页开关**：设置 → 远控与安全 → 启动与后台。开启经同 exe 的 UAC Broker 注册 `P2PRemoteAutostart`（AutoStart、LocalSystem、失败重启 5s/15s/30s），关闭则停止并删除服务；旧 `P2PRemote-HostAgent` AtLogOn 计划任务在安装/卸载时清理。开关状态只用 `QueryServiceStatusEx/QueryServiceConfigW` + 控制管道 `status.get` 真实回读；UAC 取消/失败保持真实状态并提示，不乐观更新。
- **服务运行时 GUI 行为**：检测到服务已安装且运行 → ServiceBacked 模式，GUI 不启动本地 HostAgent、不申请 UDP 47820/Punch 端点，仅作为控制端/设置/状态前端；配置修改写入 `host.json` 并通知服务热更新。服务已安装但停止时不自动回退本地 Host（避免双监听），提示修复/重启。服务未安装时保留原有单进程双角色，并改用跨会话 `Global\P2PRemote.Host.*` 锁。
- **构建/验证环境边界**：Linux 沙箱只能交叉编译 Windows 工程（`dotnet build src/P2PRemote.App/P2PRemote.App.csproj -p:RuntimeIdentifier=win-x64`）并运行跨平台 SelfTest；真实 SCM 安装/启动/删除、`SetTokenInformation/CreateProcessAsUserW`、DXGI/GDI 抓屏、锁屏/登录界面/快速用户切换、`SendSAS` 与 WPF 视觉验收必须在真实 Windows 交互桌面/管理员环境验证，本仓库不把这些项写成已实测通过。
