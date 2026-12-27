# P2PRemote
P2PRemote —— P2P 直连优先的远程控制软件，内核基于 RustDesk 改造。

本仓库当前包含重新实现的 **.NET 10 客户端核心**（自包含部署），覆盖 M1 传输内核、M2 视频管线、M2c 视频帧经 mux 信道 1 的端到端回环，以及信道 2 输入注入（控制端捕获/坐标映射/闸门、被控端 Windows SendInput 注入与最小 Host 入口）。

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
│   ├── P2PRemote.Crypto/           PPE1 端到端认证与设备身份（net10.0，纯托管零第三方依赖）
│   │   ├── Ed25519.cs / X25519.cs  RFC 8032 / RFC 7748（BigInteger，握手/身份签名用）
│   │   ├── DeviceIdentity.cs       Ed25519 设备身份、指纹、签验
│   │   ├── Protectors.cs           DPAPI CurrentUser（P/Invoke）+ 密钥存取（%LocalAppData%\P2PRemote\keys）
│   │   ├── PunchIdentity.cs        Punch server_sig 规范化串与验签（§9.2.4）
│   │   └── Ppe1.cs                 PPE1 握手、帧编解码、HKDF+AES-256-GCM、重放窗口、EncryptedDatagramLink
│   ├── P2PRemote.Session/          会话、控制信道、视频信道、登录/打洞/中继协调、信道 4（net10.0）
│   │   ├── VideoFrameChannel.cs    编码帧 ↔ mux 信道 1 完整消息
│   │   ├── ControlChannel.cs       mux 信道 0 的 JSON 控制消息（hello/start_video/request_keyframe/bye/input）
│   │   ├── RemoteSessionHost.cs    被控端：采集→编码→信道 1，处理 start_video / 关键帧请求
│   │   ├── RemoteSessionController.cs 控制端：信道 1→解码→渲染，解码失败请求关键帧
│   │   ├── ConnectionNegotiator.cs 打洞优先、失败自动回退中继；PPE1 握手（直连/中继各一次）后 ARQ；跨账号取票
│   │   ├── Punch/PunchClient.cs    打洞协调（UDP 3478；register 带版本/caps；校验 e2e/server_sig；legacy 拒绝）
│   │   ├── Relay/RelayDatagramLink.cs 中继封装链路（UDP 63187）
│   │   ├── Auth/AuthClient.cs      登录/设备/密码/票据 + HTTPS 证书指纹固定、/api/meta、/api/device/identity、426
│   │   ├── Auth/DeviceIdentityRegistrar.cs 设备公钥登记（幂等/指数退避/426 停止，登记前 fail-closed）
│   │   ├── Channel4/Channel4Protocol.cs 信道 4（Terminal/AgentExec）JSON 消息与编解码（pty_* 预留）
│   │   ├── Channel4/AgentExecClient.cs  控制端信道 4 作业客户端（MuxChannel4 适配）
│   │   ├── Input/                  信道 2 输入：InputEvent（20B 协议/校验）、InputChannel、InputSender（移动合并限速）、InputController（控制/暂停闸门与按键释放）、InputHostSession（被控端接收/暂停/限额/不记内容）、IInputInjector
│   │   ├── Clipboard/              信道 3：文本/PNG 同步、64KiB 分片、2 并发重组、10s 超时、去重 LRU、Off/Ask/Allow、敏感内容保护
│   │   ├── FileTransfer/           信道 5：目录浏览/mkdir、上传下载、64KiB 分片、断点续传、取消、覆盖确认、路径安全/权限/限额
│   │   ├── PortMapping/            信道 7：本地 TCP 监听→隧道→目标 TCP，多映射管理、16/16/64 限额、16KiB 分片/256KiB 窗口、非回环授权白名单
│   │   └── ServerEndpoints.cs      服务端地址/HTTPS 指纹/Punch 签名公钥/E2E 配置
│   ├── P2PRemote.Host/             被控端（Windows 语义，net10.0，Linux 可注入测试 shell 验证逻辑）
│   │   ├── Channel4Server.cs       agent_hello / exec_* 作业状态机 / 逐条确认 / 取消超时 / 断线清理 / 历史
│   │   ├── ExecPolicyEngine.cs     危险/管理员命令规则、并发与超时/输出上限策略（权威判定）
│   │   ├── CommandExecutor.cs      SystemProcessExecutor（PowerShell/cmd；进程树终止；流式输出；默认非提权）
│   │   ├── HostConfirmPrompt.cs    本机逐条确认接口 + 控制台/脚本化实现（危险/管理员两步二次确认；单读线程防取消吞输入；WPF 弹窗后续）
│   │   ├── HostAuditLog.cs         本机 JSONL 审计（脱敏/命令 SHA-256/不存输出全文/90 天清理/Windows 目录 ACL）
│   │   ├── HostVisibility.cs       常驻可见指示器抽象 + 控制台实现 + 一键停止令牌
│   │   ├── AgentHostRunner.cs      生产 Host runner：指纹/身份登记 → 真实 Punch+PPE1 入连 → Channel4Server（注入 offer.SameOwner/E2e、HostJobHistory.Shared）
│   │   └── HostSettings.cs / HostJobHistory.cs
│   ├── P2PRemote.Agent/            控制端本机 Agent API（net10.0）
│   │   ├── AgentApiServer.cs       127.0.0.1 HTTP REST + WebSocket /v1/events（Bearer token/Host 校验/限流）
│   │   ├── AgentSessionPool.cs     会话池/同账号校验/串行作业队列/断线重连对账/管理员请求/策略缓存
│   │   ├── AgentTransport.cs       IAgentTransport + NegotiatorAgentTransport（强制 E2E/同账号/身份登记 fail-closed）
│   │   ├── JobStore.cs             作业状态/输出缓冲（afterSeq 补拉/淘汰 410）
│   │   ├── AgentTokenStore.cs      token 生成/轮换/DPAPI 保护/常量时间比较
│   │   ├── ControllerAuditSink.cs  控制端 JSONL 审计与查询（过滤/分页/脱敏/90 天）
│   │   ├── AgentControllerRunner.cs 生产控制端启动编排：Auth 设备目录 + 身份登记 + NegotiatorAgentTransport + SessionPool + AgentApiServer + DPAPI token
│   │   └── AgentSettings.cs / WebSocketProtocol.cs
│   ├── P2PRemote.AgentCli/         生产 CLI（net10.0）：host（被控端 runner）/ controller（控制端编排）/ run（模拟 Harness）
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
│   │   └── MediaFoundationRuntime.cs MFStartup/Shutdown 与常量（含解码器 PROVIDES_SAMPLES=0x1000）
│   ├── P2PRemote.Client/           Windows 可执行程序（net10.0-windows，win-x64 自包含）
│   │   └── Program.cs              probe / capture-test / vp-test / loopback / input-selftest / input-host / input-client / agent（--agent/--service 最小 Host 入口）
│   └── P2PRemote.App/              WPF 桌面端（登录/设备/远控/设置；远控工具栏已接线输入注入/文件传输/剪贴板/端口映射）
│       ├── ViewModels/RemoteViewModel.cs   真实连接、视频、输入闸门/暂停、剪贴板同步、文件传输面板、端口映射面板
│       ├── Services/ClipboardSyncService.cs 本机剪贴板↔ClipboardSession 桥接（不落盘/不记内容日志）
│       └── Views/RemoteWindow.xaml / SettingsView.xaml  远控 Popup 面板与设置页策略接线
└── tests/
    ├── P2PRemote.SelfTest/         跨平台自测控制台（net10.0）
    │   ├── Program.cs              M1/协议/中继/丢包/合成 M2c 回环测试
    │   └── CryptoPpe1Tests.cs      信道表冻结 / Ed25519+X25519 向量 / 身份密钥 / PPE1 防篡改防重放
    ├── P2PRemote.ProtocolIT/       服务端协议联调工具（Auth/Punch/Relay/PPE1，net10.0）
    │   ├── Program.cs              mock-server / auth / punch-check / cross-account / e2e / host / guest 命令
    │   ├── E2eContractTests.cs     HTTPS 指纹/meta/identity/426/Punch 验签与故障注入/PPE1/夹具比对
    │   └── MockServers.cs          协议桩（含设备密码/票据/锁定限速/自签 HTTPS/Punch Ed25519 签名与故障注入）
    └── P2PRemote.AgentIT/          Agent 操作客户端集成测试 + 模拟 Harness（net10.0）
        ├── Program.cs              selftest + serve-demo
        ├── TestEnv.cs              回环 ARQ Host 传输注入、HTTP/WS 测试客户端
        ├── DefectRegressionTests.cs DEF-01~23 + NEW-01~05 回归（两步确认/单读线程/前缀缩写/脱敏/WS 轮换与限流/审计关联）
        ├── FullChainTests.cs       生产全链路 E2E（Harness→API→Punch+PPE1→信道4→Host 确认/执行→双端审计；直连+强制中继）
        └── HarnessCli.cs           仅通过本机 HTTP/WS API 驱动 P2PRemote 的模拟 Harness CLI
tests/contracts/                   契约夹具（punch_offer_fixture.json / api_contracts.json / verify-contracts.mjs）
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
| 4 | **Terminal / AgentExec**（远程终端与 Agent 操作共用） | 冻结（D4/D12）；MVP 实现 `exec_*` 作业消息，`pty_*` 预留 |
| 5 | 文件传输（上传/下载/浏览/断点） | 已实现（`FileTransferHost/Client`），WPF 远控接线 |
| 6 | 音频 | 保留编号 |
| 7 | 端口映射（TCP 隧穿） | 已实现（`PortMappingHost/Client`），WPF 远控接线 |

> 信道编号已按 `AGENT_OPERATION_ARCH.md` §5.1 / D12 冻结：`3 剪贴板 / 4 Terminal-AgentExec / 5 文件传输 / 6 音频 / 7 端口映射`，以 `TransportConstants.MuxChannelIds` 为唯一来源；信道 4 消息定义见 `src/P2PRemote.Session/Channel4/Channel4Protocol.cs`；三个功能信道的线格式、错误码与限额详见仓库根 [PROTOCOL.md](PROTOCOL.md)。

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
- **Host 入口（最小）**：`P2PRemote.Client agent`（`--agent`/`--service` 等价）承载视频 + 输入注入，支持 `--no-video`/`--no-input`/`--direct-port`/`--once`；完整常驻 Host Agent 与多信道宿主整合另行安排。

---

### 2.8 中继视频策略与自适应码率（2026-12-26 R3）

实现：`P2PRemote.Session.VideoStreamPolicy`、`RelayAdaptiveBitrateController`，接入 `RemoteSessionHost` / `RemoteSessionController` / `HostAgent`（`PolicyEncoderFactory`）/ `MftH264Encoder`（`SourceWidth/SourceHeight` 经 D3D11 VideoProcessor 缩放）/ `RemoteViewModel` / `RemoteWindow`；协议字段见根 [PROTOCOL.md](PROTOCOL.md) §7。

| 路径 | 分辨率/帧率上限 | 初始码率 / 自适应 | 降级行为 |
|---|---|---|---|
| Relay（中继低带宽档） | 绝对上限 **2560×1600@60**；低带宽初始档 **1280×720@15** | 初始 **100 kbps**；自适应 **64–800 kbps**，1s 采样 | 按实测中继约 100 kbps 保守起步，源/请求超过低带宽档或上限时显式降级（`degraded=true` + 可读 `message` 含低带宽档/降级原因）；`hello`/`video.policy`/`display.result` 同步提示 |
| WAN/LAN Direct | **3840×2160@60**（≤2.5K 可 120fps） | 使用 Host 配置码率（默认 20 Mbps），不做中继自适应 | 直连 4K60 保持不降级、无提示 |

- **自适应阈值**：拥塞 = 重传率 >5% 或 RTT >400ms 或平均发送背压 >250ms 或单帧 >800ms 或 InFlight ≥0.9×Cwnd；1.5s 冷却后先降码率 `×0.7`（100→70→64，最低 64 kbps）→ 码率到底降帧率 15→10→5（完整阶梯 60→30→15→10→5）→ 仍拥塞降分辨率缩放 100%→75%→50%→25%（低带宽基准 1280×720，25% 即 320×180）；健康 = RTT<200ms 且重传率<1% 且平均背压<100ms，连续 5s 后每 5s 上探 +50kbps 至 800kbps（分辨率/帧率不自动上探）。每次决策输出 `[adaptive] ...` 日志并重建编码器/下发 `video.policy`（含低带宽档降级提示）。
- **4K 降级提示**：Relay 下控制端选 4K 时先警告 toast；被控端回执降级后的实际模式并附原因（如 `3840×2160@60 → 2560×1440@60`）；顶部栏与网络胶囊显示路径、实际分辨率、实际接收码率，Relay/降级提示条持续显示。
- **首帧超时定位与缓解**：真实公网强制中继复测显示单条 200KB 载荷经 Relay+PPE1+ARQ 耗时 **16.3s（约 98 kbps）**（早期记录 24.37s/66 kbps；Relay 日志 session `ready=2`，无错误，见 §8.5）；旧默认 20Mbps/500kbps 起始与最低 200kbps 均高于实测带宽，且 2560×1600 关键帧叠加 15s 首帧等待会“大帧首帧超时”。BLK-03 缓解：① 中继低带宽档初始 **100 kbps**、最低 **64 kbps**、初始 **1280×720@15**（上限仍 2560×1600@60），首个 IDR 体积大幅减小；② 自适应新增更低档：帧率 15→10→5、缩放 100→75→50→25%（1280×720 基准最低 320×180）；③ 策略在 `start_video` 后、`hello` 与首帧前生效并请求关键帧；④ 首帧等待状态机慢网 8s、超时阈值 **30s**（覆盖 ~100kbps 下 200KB 首帧 ~16.3s），等待期间每 6s 自动重试请求关键帧并更新详情/中继低带宽降级提示，超时不单方面断开（可继续等待/重试）。测试：SelfTest 新增中继低带宽档与首帧重试关键帧回归，ProtocolIT `live` 强制中继 200KB 大帧通过。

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

## 5. 已知限制 / 后续阶段

- **已实现（本轮）**：输入注入（信道 2）端到端：20 字节协议与边界校验、控制端捕获/坐标映射/移动合并限速/控制-观看-暂停闸门与焦点释放、Windows `SendInputInjector`（仅交互桌面会话）与 `InputHostSession`、WPF 顶栏输入状态/暂停控制/快捷键说明/外设开关接线；最小 Host 入口 `P2PRemote.Client agent`（`--agent`/`--service` 等价）。此前已实现剪贴板（3）、文件传输（5）、端口映射（7）、LAN 直连与显示控制（4.9）及 WPF 接线。
- **未包含**：完整常驻 Host Agent、多信道宿主整合（剪贴板/文件/端口映射 Host 与 Agent 合一）、双机真实端到端联调；远程命令行（信道 4 占位 TODO）、音频（信道 6 保留）、新建/激活 IddCx 虚拟屏、4K60 专项性能调优与实测。`MuxChannelIds` 已为这些功能预留信道与协议位置。跨账号“设备码+密码”的服务端协议与客户端 ProtocolIT 已对接完成（见 3.3 / 4.6），UI 上的密码设置与取票提示待 UI 任务另行接线。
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

## 6. Agent 操作客户端（最小垂直切片，2026-12-26）

按 `/home/trae/p2premote-agent-operation/AGENT_OPERATION_ARCH.md`（v2）实现**客户端**最小垂直切片；**未改服务端**，服务端扩展按 §9 契约用 mock/契约测试先行验证。不内置模型、不做 WPF UI、无跨账号 Agent、无无人值守。

### 6.1 已落地内容

| 范围 | 实现位置 | 说明 |
|---|---|---|
| 信道表冻结（D4/D12） | `TransportConstants.MuxChannelIds`、README、`server/PROTOCOL.md` | `3 剪贴板 / 4 Terminal-AgentExec / 5 文件传输 / 6 音频 / 7 端口映射`（`AgentExec=Terminal=4`，`PortMapping=7`） |
| E2E 与对端认证（PPE1） | `src/P2PRemote.Crypto/`、`AuthClient`、`PunchClient`、`ConnectionNegotiator`、`DeviceIdentityRegistrar` | Ed25519 设备身份（DPAPI 存取）、X25519 临时密钥、HKDF-SHA256 + AES-256-GCM、128 位重放窗口；Auth HTTPS 自签证书 SHA-256 指纹固定（**默认内置线上指纹 `08a92066…c392c9c`**；不匹配 `AUTH_TLS_PIN_MISMATCH`，**不回退 HTTP**）、`/api/meta`、`/api/device/identity` 登记/查询、请求头 `X-P2P-Client-Version: 0.3.0` / `X-P2P-Client-Protocol: 2` 与 426 处理；Punch `register` 带 `client_version/caps`，`punch/incoming` 校验 `server_sig/peer_device_id/peer_identity/expires/session/initiator`（按 §9.2.4 规范化串，**默认内置线上 `sig_key_id=k1` 公钥 `X4iVGYl6…ZxTxQ`**），伪造/篡改/过期/未知 `sig_key_id` → `PEER_AUTH_FAILED`，`e2e:false` → `PEER_E2E_UNAVAILABLE`（新↔新加密；新↔旧 fail-closed）；直连/中继均先 PPE1 后 ARQ，直连失败/超时回退中继重试一次。 |
| 本机接口 | `src/P2PRemote.Agent/AgentApiServer.cs` 等 | `127.0.0.1:47821` HTTP + WebSocket `/v1/events`；仅回环绑定、`Host` 头校验、无 CORS 通配；Bearer token（32 字节 hex、DPAPI 保护、可轮换、常量时间比较、禁止 query）；`GET /v1/health`、`/v1/devices`、`/v1/sessions`（POST/GET/GET id/DELETE）、`/v1/sessions/{id}/exec`、`/v1/jobs/{id}`、`/v1/jobs/{id}/cancel`、`/v1/jobs/{id}/output?afterSeq=`、`/v1/audit`、`/v1/settings`（GET/PATCH 仅允许字段）、`/v1/devices/{deviceId}/policy`、`/v1/sessions/{id}/admin-request`；WS 头鉴权或首帧 `auth`（5s 超时 4001）、`subscribe`、`ping/pong`、慢消费缓冲上限断开（1013）、`job.*`/`session.*` 事件；限流 120 req/min；错误码按 §4.5。 |
| 信道 4 | `src/P2PRemote.Session/Channel4/` | `agent_hello / exec_request / exec_waiting_confirm / exec_accepted / exec_output / exec_exit / exec_denied / exec_cancel / job_status_query / job_status / admin_mode_request / admin_mode_result / agent_error`；`pty_*` 仅预留常量；单消息 ≤64KiB、输出块 ≤32KiB、UTF-8/base64 编码字段。 |
| 被控端执行器 | `src/P2PRemote.Host/` | 逐条本机确认（默认拒绝、超时拒绝、关闭/EOF 拒绝；**危险/管理员命令两步二次确认**：第一步 y 进入二次确认，第二步须输入确认词 `CONFIRM`，支持 `b` 返回上一步且倒计时不重置，对齐 UI 设计 K4；单读线程保证取消/超时后遗留读取不吞下一次确认）、危险命令规则（含 PowerShell `-EncodedCommand` 全部合法前缀缩写；破坏性/递归强删/下载执行/凭据读取 → `dangerous`；服务/注册表/账户/关机等 → `admin`）、默认非提权、管理员需 `HostSettings.AdminAllowed=true` **且**当前会话 `admin_mode` 已由本机确认开启（会话结束失效）、仍逐条确认；并发上限/超时/输出上限由 Host 裁剪；取消先优雅（Ctrl+C/SIGINT，宽限 3s 默认）后强杀进程树；断线终止运行作业并杀进程树；`job_status_query`/幂等键去重（同 jobId/idempotencyKey 重发既有回执不重复执行）；常驻可见指示器抽象 + 控制台实现 + 一键停止令牌（WPF 后续）；本机 JSONL 审计（`%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl`，命令脱敏 + SHA-256，默认不存输出全文，90 天清理）。 |
| 控制端会话/作业 | `AgentSessionPool` / `JobStore` / `ControllerAuditSink` | 每设备 1 会话（同设备复用）、仅同账号（Auth 设备列表校验，非本账号 `CROSS_ACCOUNT_NOT_ALLOWED`）、本地允许设备（空=不允许任何设备）、按会话串行队列、断线重连（1s/2s/4s/8s 退避，新建 PPE1 握手）后 `job_status_query` 对账：终态补回执、`running` 只允许取消、`unknown` 标记「结果未知，人工核查」且不自动重跑、绝不重发 `exec_request`（at-most-once）；本机控制端审计 `%LocalAppData%\P2PRemote\audit\agent-controller-YYYYMM.jsonl`（`/v1/audit` 过滤/分页/脱敏/90 天）。 |
| 生产启动编排 / 全链路 | `src/P2PRemote.Host/AgentHostRunner.cs`、`src/P2PRemote.Agent/AgentControllerRunner.cs`、`src/P2PRemote.AgentCli/`、`tests/P2PRemote.AgentIT/FullChainTests.cs` | **已接线**：Host runner（身份登记 → Punch/PPE1 → Channel4Server，注入 offer.SameOwner/E2e 与 `HostJobHistory.Shared`）+ 控制端 runner（Auth 设备目录 + 身份登记 + NegotiatorAgentTransport + SessionPool + AgentApiServer + DPAPI token）+ 生产 CLI（`host`/`controller`/`run`）；全链路 E2E 使用生产代码在真实 Punch+PPE1 加密会话上串通 Harness→API→信道4→Host 确认（含危险命令两步二次确认）→执行→输出→双端审计。 |
| 模拟 Harness / 测试 | `tests/P2PRemote.AgentIT/`、`tests/P2PRemote.SelfTest/CryptoPpe1Tests.cs`、`tests/P2PRemote.ProtocolIT/E2eContractTests.cs`、`tests/contracts/` | 见 6.2 命令与结果。 |

### 6.2 运行与验证命令

```bash
# 1) 跨平台自测（含信道冻结、Ed25519/X25519 向量、身份密钥、PPE1 防篡改/重放/冒充拒绝）
dotnet run --project tests/P2PRemote.SelfTest -c Release

# 2) mock/契约测试（Auth 自签 HTTPS 指纹固定与不回退、/api/meta、identity 登记/幂等/轮换/426、
#    Punch 签名与篡改/过期/未知 key/签名不可用/legacy fail-closed、PPE1 直连+强制中继、夹具逐字节比对）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- e2e

# 3) 既有跨账号/票据与 Auth 回归（本地 mock）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account

# 4) Agent 操作客户端集成测试（195 项，含 R3 缺陷回归）：本机 API 鉴权/WS、会话与执行全链路、
#    逐条确认（危险/管理员两步二次确认）/拒绝/超时、危险与管理员策略、取消/超时/截断、串行队列、幂等、
#    审计脱敏与查询、设置只读限制、输出淘汰 410、慢消费断开、重连对账、信道 4 直连、Harness CLI、
#    DEF-01~23 + NEW-01~05 回归、生产全链路 E2E（Harness→API→Punch+PPE1→信道4→Host 确认→输出→审计，直连+强制中继）
dotnet run --project tests/P2PRemote.AgentIT -c Release

# 5) 契约夹具脚本（Node 标准库，无依赖）
node tests/contracts/verify-contracts.mjs

# 6) 真实环境联调（默认使用内置线上端点/证书指纹/Punch k1 公钥；--auth-only 仅跑 TCP Auth，适合无 UDP 环境）
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- live --auth-only
dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- live --timeout 180

# 7) Windows 实机验证（真实 PowerShell/cmd 执行器、DPAPI、逐条确认、可见性、审计、Harness；仅 Windows 可跑）
dotnet run --project tests/P2PRemote.AgentIT -c Release -- winsmoke

# 8) 手动演示（回环 Host，仅用于快速 UI/CLI 演示；真实加密链路请使用下方生产 CLI）
dotnet run --project tests/P2PRemote.AgentIT -c Release -- serve-demo --port 47821
dotnet run --project tests/P2PRemote.AgentIT -c Release -- harness \
  --url http://127.0.0.1:47821 --token <token> --device 222222222 --command "echo hello"

# 9) 生产 CLI（真实 Auth/Punch/PPE1 全链路，两实例 + Harness；默认内置线上 Auth 指纹与 Punch k1 公钥）
#    构建在 Linux 完成并 publish/copy 到目标机，勿在同时承载 Auth/Relay 的服务器上编译或跑重负载测试：
#      dotnet publish src/P2PRemote.AgentCli -c Release -r win-x64 --self-contained false -o out/agentcli
#    被控端实例（设备 B，本机逐条确认；危险/管理员命令需两步输入 y 然后 CONFIRM）：
#      P2PRemote.AgentCli.exe host --device <hostDeviceId> --secret <hostSecret>
#        [--identity <keyPath>] [--audit-dir <dir>] [--confirm-timeout-sec 60] [--admin-allowed]
#    控制端实例（设备 A，同账号；允许操作 B；--user/--password 登录 Auth 或 --account-token）：
#      P2PRemote.AgentCli.exe controller --device <controllerDeviceId> --secret <controllerSecret> \
#        --allowed <hostDeviceId> --user <账号> --password <密码> [--port 47821] [--allow-admin-request]
#      → 打印 AGENT_API_READY url=http://127.0.0.1:47821 token=<64位hex>
#    Harness（第三终端，仅通过本机 HTTP API 驱动）：
#      P2PRemote.AgentCli.exe run --url http://127.0.0.1:47821 --token <token> \
#        --device <hostDeviceId> --command "Write-Output hello" [--shell powershell] [--timeout-ms 60000]
#    也可用模拟 Harness：AgentIT harness --url ... --token ... --device ... --command "..."
#    远程 CLI 覆盖服务端地址：--auth host:port --punch host:port --relay host:port
```

Linux 实测结果（2026-12-27 NEW-R5-01 修复后；含此前 R3/BLK 修复）：解决方案（含 WPF App/Host 交叉编译）Release 构建 0 警告 0 错误；SelfTest 41/41 PASS（含中继低带宽档/首帧重试/2.5K60 上限/4K 降级/直连 4K60/请求分辨率生效/unknown fail-closed/自适应策略与协议）；ProtocolIT `e2e` 33/33 PASS；`cross-account` 28/28 PASS；`agent-e2e` 22/22 PASS（RequireE2E=true，真实身份登记 + WAN 直连/强制中继 offer e2e=true）；`AgentIT` 203/203 PASS（含 DEF/NEW 回归、HarnessGate 5 项、AuditChain 7 项、生产全链路 E2E 直连+强制中继及 P1-02 并发接入、R3 缺陷回归 19 项、真实 CLI controller 子进程审批 prompt/auto/deny 3 项、NEW-R5-01 WPF Host/App WAN 身份与 e2e:true 回归 5 项）；Node 契约脚本 36/36 PASS。

Windows 验证（`8.163.29.60:22266`，仅拷贝 Linux 构建产物运行，不编译；GPU 机 `:32322` 当前不可达）：`App --smoke-test` SMOKE PASS、`Host --smoke-test` HOST_SMOKE PASS、`AgentIT winsmoke` **31/31 PASS**（含 P0-03 管理员会话普通命令仍受限/关闭 AdminAllowed 撤销、P0-05 不二次执行/工作目录不存在仅失败一次、BLK-01 真实 AgentCli 子进程审批 `windows-blk01-cli-approval-auto/prompt/deny` 3 项、NEW-R5-01 WPF Host/App WAN 直连+强制中继 e2e:true 5 项）；`ProtocolIT live` 真实公网 29/29 PASS（强制中继 200KB 大帧 24,370ms）；生产 CLI 真实公网全链路两实例（含 HARNESS_APPROVAL_REQUIRED 首次授权 + 两步确认 + `verify-audit` 双端 PASS）通过。早期 GPU 机记录：生产 CLI 真实公网全链路两实例（`AgentCli host` + `AgentCli controller` + `AgentCli run`，Auth `8.163.29.60:10163` / Punch `47.114.87.165:3478`，同账号）通过：`PPE1 握手成功（直连）`（双端）、Host/Controller 两实例、危险命令（因命令含 `' + '` 命中危险规则）**两步确认**（需 `y` + `CONFIRM`）→ 执行成功 `HARNESS_RESULT PASS state=exited exitCode=0`、输出 `full-chain-real-ok`、Host 审计含逻辑 `sessionId`/`scope=logical`/`exec_finished`、双端审计无口令/无输出全文；测试后已清理 Windows 临时目录与进程。

真实环境与 Windows 实机实测结果（2026-12-26，服务端 `feat/e2e-server` 0df26ea/00e8af3 已部署）：

| 验证项 | 环境 | 结果 | 备注 |
|---|---|---|---|
| Auth HTTPS 指纹固定 / `/api/meta` / HTTP 双栈 | Linux 沙箱（经 HTTP CONNECT 代理）与 Windows GPU 机（`8.163.29.60:32322`，Windows NT 10.0.26300，.NET SDK 10.0.405） | ✅ 16/16 PASS | 指纹 `08a92066…c392c9c` 匹配；错误/缺失指纹 → `AUTH_TLS_PIN_MISMATCH` 不回退 HTTP；同端口 HTTP 双栈 `/api/meta`/`login`/`/api/device` 仍可用；`e2e_min_client_version=0.3.0` |
| 设备身份登记 / 幂等 / 轮换 / 查询 / 400 / 401 | 同上 | ✅ PASS | 首次/幂等 `updated:false`、轮换 `updated:true` 且 GET 查询一致、错误公钥 400、错误密钥 401 |
| Punch `register`（版本/caps）/ `connect` 签名下发校验 | Windows GPU 机直连公网 UDP（公网映射 `39.186.45.20:*`） | ✅ PASS | 同账号 `punch`/`incoming` 双端 `e2e:true`、`peer_identity` 与登记公钥一致、`sig_key_id=k1` 验签通过；跨账号签发 `same_owner:false` 且双端 `e2e:true` |
| 新 ↔ 旧 fail-closed | Windows GPU 机 | ✅ PASS | 未登记身份公钥的旧设备 → Punch 下发 `e2e:false` → 客户端 `PEER_E2E_UNAVAILABLE` 中止 |
| 跨账号票据回归 | Windows GPU 机 | ✅ PASS | 无票/错票/重放拒绝文本一致；authorize（120s）、错密码 401、票据绑定发起设备、有效票据下发签名 offer 全部通过 |
| PPE1 直连（同账号 + 跨账号） | Windows GPU 机（同机双进程经公网映射） | ✅ PASS | 双方 `PPE1 握手成功（直连）` + ARQ 白名单 20KB 校验；跨账号自动取票 + PPE1 + ARQ 通过 |
| PPE1 强制中继（真实 Relay 63187） | Windows GPU 机 | ✅ 通过（2 次连续全绿；另 1 次运行中继数据阶段 20s 超时，见剩余风险） | 双方 `PPE1 握手成功（中继）` + 20KB 校验；中继只透传 PPE1 密文帧 |
| 真实环境 `ProtocolIT live` 总计 | Windows GPU 机 | ✅ 29/29 PASS（连续 2 次；首次运行 27/29，2 项中继数据超时） | 期间 Auth 公网端点出现一次约 10~15s 瞬时不可达后自行恢复（非客户端问题） |
| Windows 实机 PowerShell/cmd 执行、DPAPI、确认、审计、Harness | Windows GPU 机 SSH（用户 `root`，Session 0） | ✅ `AgentIT winsmoke` 16/16 PASS | 真实 `powershell.exe`/`cmd.exe`：stdout/stderr 流式回传、退出码 0/7、确认拒绝 `USER_REJECTED`、管理员策略 `ADMIN_REQUIRED`、取消进程树无残留（`leftover=0`）、超时 520ms、输出截断 1024B；DPAPI CurrentUser 保护设备身份与 API token（重载/轮换/清除、文件无明文）；控制台确认默认拒绝（n/空/EOF 拒绝，y 允许）；审计字段完整/口令脱敏/不存输出全文/90 天清理；可见性常驻与清除；Harness CLI PowerShell 端到端通过 |

### 6.3 契约歧义澄清（实现约定）与未验证项

架构文档未逐字节规定、实现中采用的约定（如与服务端/后续 UI 不一致需对齐）：

- **PPE1 Data 帧 counter 位置**：文档规定 `nonce = dirByte|counter(8 BE)|0x000000`、`AAD = 9 字节帧头`、滑动重放窗口，但未说明 counter 传输位置；本实现将 `counter(8 BE)` 明文置于 Data 负载最前（随后密文+16 字节 tag），以支持 UDP 乱序与 128 位重放窗口；握手帧为 JSON（`ClientHello {sessionTag,initiatorId,ephX25519_pub,nonce,suites}`、`ServerHello {responderId,ephX25519_pub,nonce,identityPub,sig,suite}`、`ClientAuth {identityPub,sig}`）；transcript 中身份/临时公钥/nonce 取 base64url 字符串原文，签名覆盖 `SHA256(transcript)`；HKDF `salt=SHA256(UTF8(session))`、`info=UTF8("PPE1|v1|")||transcriptHash`、OKM 前 32 字节 c2s、后 32 字节 s2c；ClientAuth 无确认帧，initiator 连发 3 次后进入加密数据面。
- **`POST /v1/sessions/{id}/exec` 初始 state**：取 `queued`（文档允许 `queued|pending_confirm|waiting_confirm`）；随后以 Host `exec_waiting_confirm` 回执转 `waiting_confirm`。
- **重连后状态未知**：`job.state` 使用 `unknown`（文档 §5.5 语义）并附 `error {code:"JOB_STATUS_UNKNOWN"}`，不自动重跑。
- **WS 首帧鉴权成功**：服务端额外回 `{"type":"auth_ok"}`（文档未规定确认帧，属追加消息，Harness 可忽略）。
- **`PATCH /v1/settings` 只读/未知字段**：出现即 `400 VALIDATION_ERROR`（不静默忽略）；`allowAdminRequest` 仅设置页/进程内可改。
- **版本/配置默认值**：`P2PClientInfo.ClientVersion = "0.3.0"`、`Protocol = 2`；`ServerEndpoints` 默认已内置线上配置：`AuthUseTls=true`、`AuthCertSha256Pins=[08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c]`、`PunchSigningPublicKeys={"k1":"X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ"}`、`RequireE2E=true`（指纹不匹配/未配置公钥时 fail-closed）；本地 mock 测试显式覆盖指纹/公钥；旧服务端调试需显式 `AuthUseTls=false` / `RequireE2E=false`（`ProtocolIT` 的 `--legacy`、`--punch-pubkey`、`--auth-pin` 选项）。
- **管理员命令分类**：协议 `exec_request` 无 `admin` 字段；Host 以命令文本规则判定管理员级（服务/注册表/账户权限/网络/电源等），`exec_waiting_confirm.riskLevel="admin"`；`adminAllowed=false` 或会话未开启 `admin_mode` 时直接 `exec_denied(ADMIN_REQUIRED)`。执行器不做 UAC 自动提权（默认继承 Host 进程令牌，属非提权；管理员模式仅做策略门控）。
- **Host 确认/可见性 UI**：WPF Agent 操作界面未实现（设计稿 `design/AGENT_OPERATION_UI.md` 已有，本阶段不做 WPF UI）；当前提供控制台 `ConsoleHostConfirmPrompt`（危险/管理员两步二次确认、确认词 `CONFIRM`、`b` 返回上一步、倒计时不重置）与 `ConsoleHostVisibility` 及可注入接口。

**未验证项与剩余风险（不写成通过）**：

- **Windows 交互桌面/WPF 未验证**：Windows 实机验证在 SSH 用户 `root`、Session 0 下完成（PowerShell/cmd 执行、进程树终止、DPAPI CurrentUser、控制台确认语义、审计均通过）；未在交互桌面会话（用户 LaoFei，Session 8）验证 WPF 确认弹窗/托盘悬浮条/一键停止按钮，DPAPI 密钥落在 `root` 用户配置而非 LaoFei 配置；Ctrl+Break 优雅停止为 best-effort，实际取消路径以宽限后强杀进程树验证（`leftover=0`）。
- **中继回环偶发超时**：Windows GPU 机（同时是 Relay 宿主机）经公网中转的 3 次 `live` 运行中 1 次出现 PPE1 握手成功后中继数据阶段 20s 超时（2 个中继用例同时失败），其余 2 次 29/29 全绿；与团队档案记录的「同机 frp 回环强制中继偶发超时」现象一致，未根因（跨网络中继待复测）。另观察到 Auth 公网端点一次约 10~15s 瞬时不可达后自恢复。
- **非 ASCII 输出编码**：Windows 实机只用 ASCII 验证了 PowerShell/cmd 的 stdout/stderr 流式回传与 UTF-8 解码；中文/非 UTF-8（GBK/UTF-16）控制台输出可能出现替换字符，需后续按编码探测或 base64 回传处理。
- **客户端启动编排与 WPF Agent 操作 UI 已接线（2026-12-26 R3 补齐）**：`AgentHostRunner`/`AgentControllerRunner`/`P2PRemote.AgentCli` 已接入 `/api/meta` 检查、identity 登记退避（426/TLS 指纹 fail-closed）、真实 Punch+PPE1 会话、Host `Channel4Server`（`offer.SameOwner/E2e` + `HostJobHistory.Shared`）与 DPAPI token/设备身份；控制端 WPF 已实现设置页 **Agent 接入** Tab、侧栏 **Agent 会话 / 审计记录** 页、设置页视图（详见 §8）；Host WPF 已实现 **Agent 操作** 设置窗口、普通/危险两步/管理员确认弹窗、常驻悬浮指示条 + 托盘菜单、Host 审计查看器，并经 `HostSessionRunner.Channel4Handler` 接入信道 4；不提供 AI 面板/内置模型（D1）。
- **`HARNESS_APPROVAL_REQUIRED` 首次接入门控已实现（2026-12-26 R3）**：见 §8.2；`AgentHarnessGate` 按进程指纹（可执行路径+启动时间+PID+Token 指纹，不存 Token 明文）检查本地授权记录，未授权 HTTP/WS 均返回 `403 HARNESS_APPROVAL_REQUIRED`（Harness 侧客户端已实现自动重试），本机 WPF 弹窗/Host CLI 控制台确认设备范围（全局允许 ∩ Harness 范围）；Token 轮换清空全部 Harness 授权并踢出既有 WS；拒绝/授权/清空均审计。
- **DEF-05（2026-12-26 R3 已修复，R3 缺陷报告后进一步收紧）**：见 §8.3/§8.6；普通命令始终使用完整 UAC 过滤受限令牌（Administrators 仅拒绝组 + 移除特权），管理员模式**按命令判定**（仅 `riskLevel=admin` 且已开启管理员模式/AdminAllowed/HostElevated 时使用 Host 令牌）；启动模式改为一次性探针判定（`restricted-nowindow` / Session 0 `restricted-inherit` / 交互会话 fail-closed），真实命令**最多执行一次**（不再按退出码重试）；关闭 `AdminAllowed` 立即清除会话管理员模式并下发 `admin_mode_result(disabled, reason=policy_changed)`；标准用户 Host 管理员请求拒绝 `host_not_elevated`；Windows winsmoke 31/31。
- **真实全链路覆盖范围**：真实公网两实例已验证同账号直连（PPE1+ARQ）与两步确认/执行/审计；强制中继全链路与跨网络弱网/长稳仅在进程内协议桩（MockPunch directFail 强制 Relay + MockRelay）验证，真实公网强制中继全链路待复测（既有 ProtocolIT live 中继测试偶发超时记录仍在）。
- **长时/并发压测**：断线重连仅验证终态/unknown 两种对账与 1~2 次退避；多会话并发上限、长时间运行、大输出与 WS 慢消费仅在单测级验证；PPE1 在真实弱网丢包/限速链路上的握手重传（ClientAuth 仅 3 次连发，无独立确认帧）未验证。
- **测试数据**：真实联调在线上创建了 `live_host_*` / `live_guest_*` 测试账号与对应设备（无删除接口），需按既有测试数据清理流程处理。


---

## 7. 缺陷报告修复状态（AGENT_OPERATION_DEFECT_REPORT）

按报告客户端归属修复并补回归测试（服务端归属 DEF-11、DEF-22、DEF-23 服务端部分未改）：

| ID | 状态 | 修复要点 / 降级说明 |
|---|---|---|
| DEF-01 | ✅ 已修复 | `Channel4Server` 构造显式传入 Punch 校验后的 `sameOwner/e2e`；跨账号或非 E2E 会话直接拒绝（`AgentError`+所有 `exec_request`→`ExecDenied(CROSS_ACCOUNT_NOT_ALLOWED/PEER_E2E_UNAVAILABLE)`）并写 `session_open(accepted=false)`/`exec_denied` 审计；`ConnectionNegotiator.AcceptWithOfferAsync` 返回已验证 offer；API 403/502 |
| DEF-02 | ✅ 已修复 | Host 有状态 UTF-8 流式编码（跨块拼多字节字符、截断不产生 U+FFFD），非 UTF-8/二进制分块 `base64`；PowerShell 使用 `-EncodedCommand`+UTF-8 前缀、cmd 使用 `chcp 65001` UTF-8 批处理文件；Controller `JobStore` 按 encoding 计长/截断；Harness 解码 base64；Linux 二进制/30KB 中文/截断边界 + Windows 中文/二进制回归通过 |
| DEF-03 | ✅ 已修复 | 作业注册即创建 `JobCts`（链接会话取消），确认/执行 CTS 均链接它；等待确认取消 3ms 中断；accepted 后取消/进程启动前再次检查取消（工厂前后+原生启动前）不启动进程；Linux/Windows 取消回归通过 |
| DEF-04 | ✅ 已修复（含 NEW-04 残余） | 新增 `SensitiveDataRedactor` 统一脱敏（Authorization/Bearer/Basic/Digest、key=value、开关、环境变量、ConvertTo-SecureString、空格形式；`idempotencyKey` 不误掩码），Host/Controller 共用；NEW-04 补齐 `-u user:pass`（保留 user 掩码 pass）、紧贴 `-p<secret>`（区分大小写避免误伤 `-path/-Process`）、`Authorization: Digest` 参数整体掩码；回归覆盖 16 类样本 + `-path/-Process` 反例 |
| DEF-05 | ✅ 已修复（2026-12-26 R3） | 去掉弱令牌回退；普通命令始终使用完整 UAC 过滤受限令牌（Administrators deny-only + 特权移除），Session 0 下 `CREATE_NO_WINDOW` 0xC0000142 时以继承父会话/无新控制台方式重试同一完整令牌；winsmoke 实测 Session 0：`hostElevated=True restricted=True privilegesStripped=True roleAdminFirst=False roleAdminFallback=False`；管理员能力仅由 TokenElevation 决定（不以 Administrators 组可见授予），需本机 AdminAllowed + 会话级确认 + 每条管理员命令逐条确认+二次确认；标准用户/非提权 Host 管理员请求拒绝 `host_not_elevated`（AgentIT `def05-standard-user-admin-not-granted` PASS）。**限制**：交互桌面（Session 8）实机复验因 GPU 机 32322 不可达未完成（仅 Session 0 winsmoke + 标准用户模拟测试） |
| DEF-06 | ✅ 已修复（含 NEW-02） | 规则扩展覆盖 Remove-Item/ri/rm/del/rd/rmdir 同义与 `-r -fo` 变体、format/diskpart/vssadmin、IEX/iwr/下载执行、字符串拼接、`.ps1`/`-File`、Stop-Process/taskkill、注册表 HKLM/HKCR/HKU、服务/账户/ACL/计划任务/提权、编码命令解码（UTF-16LE/UTF-8）参与判定；NEW-02 覆盖 PowerShell `-EncodedCommand` 全部合法唯一前缀缩写（`-e/-ec/-en/-enc/-enco/-encod/-encode/-encoded/-encodedc/.../-encodedcommand`，含 `=`/`:` 形式）并参与解码与危险/管理员分级；回归 22 条 + 前缀缩写 9 组 |
| DEF-07 | ✅ 已修复 | 直连 `EncryptedDatagramLink(ownsInner:true)`；Dispose 释放底层 UDP 并清零会话密钥；所有权释放回归通过 |
| DEF-08 | ✅ 已修复 | 信道 4 `exec_request/job_status_query` 携带控制器逻辑 `sessionId`；`HostJobHistory` 幂等键按 `(sessionId,idempotencyKey)` 作用域，跨会话同键独立执行，同会话重放重写 `jobId`；Controller 忽略未知 jobId 消息并审计 |
| DEF-09 | ✅ 已修复 | `Channel4Server` 必需 `HostJobHistory` 注入（无默认 new），提供 `HostJobHistory.Shared` 进程级单例；共享历史重连对账回归通过 |
| DEF-10 | ✅ 已修复 | 帧 `flags!=0` 拒绝、X25519 全零共享密钥拒绝、Responder 首帧后拒绝更换 eph/nonce（幂等重发缓存 ServerHello）、连续 8 次解密失败关闭链路、重放丢弃上限、ClientAuth 后台补发、UDP 来源地址过滤（`FilterByRemoteEndPoint`）；SelfTest 回归通过 |
| DEF-12 | ✅ 已修复 | Host 对 Agent 关闭/策略/管理员/跨账号拒绝均写 `exec_requested`（脱敏命令+`commandSha256`）与 `exec_denied`；回归校验 |
| DEF-13 | ✅ 已修复 | Host/Controller 审计按文件静态互斥 + 写入重试 + WriteThrough，失败计数/告警不抛业务；20×20 并发写入 400 行全部合法 JSON 回归通过 |
| DEF-14 | ✅ 已修复 | 确认提示展示完整命令/args/cwd/reason（仅控制字符转义，不脱敏）；可见性与 `exec_waiting_confirm.summary` 同样转义；回归通过 |
| DEF-15 | ✅ 已修复 | 共用 `CommandTextBuilder`：PowerShell 单引号转义（`'`→`''`）且命令经 `-EncodedCommand`；cmd 参数 `"`→`""`、`%`→`%%` 且脚本经 UTF-8 `.cmd` 批处理执行；回归通过 |
| DEF-16 | ✅ 已修复 | 连接建立先创建并赋值 `ExecClient` 再置 `connected`，`Close` 与 `Connect` 竞态保持 `closed`；`DispatchNext` 在 `ExecClient` 为空时不出队丢作业；关闭中连接回归通过 |
| DEF-17 | ✅ 已修复（含 NEW-03） | 拒绝带 `Origin` 请求（403）、`Transfer-Encoding`（400）、非 JSON `Content-Type`、请求体 >64KiB；15s 读取超时；WS 连接上限（默认 32，超限 429）、单帧/续帧 64KiB、慢消费断开；安全响应头；token 轮换/清除审计（不记值）；NEW-03：`RotateToken()` 立即关闭并踢出既有 WS（4001，旧订阅不再收到事件），WS 头鉴权升级按 token 纳入限流、首帧鉴权握手按来源 IP 限流且认证后按 token 限流；回归通过 |
| DEF-18 | ✅ 已修复 | Windows 原生启动器 + Job Object（KILL_ON_JOB_CLOSE）终止整棵进程树（含 Start-Process 子进程）+ `CREATE_NEW_PROCESS_GROUP` + 检查 `GenerateConsoleCtrlEvent` 返回值；Linux 优雅取消失败后按 `/proc` 后代 PID 清理；`cleanupFailed` 写审计；Linux/Windows 子进程树回归通过 |
| DEF-19 | ✅ 已修复 | `waitMs` 上限 60s、`idempotencyKey` ≤256、args 数与长度、主题/路径上限、历史容量 512、JobStore 最多 2048 作业、已关闭会话 prune、限流桶过期清理；回归通过 |
| DEF-20 | ✅ 已修复（R3 已补哈希链） | Controller 审计补 `commandSha256/args/confirmId` 且 `idempotencyKey` 不误脱敏；Host 作业级事件使用控制器 `sessionId`（与 API 一致）；重连/对账/token 轮换审计补齐；Host 首个携带控制器逻辑 `sessionId` 的 `exec_request` 触发补写逻辑 `session_open`（`scope=logical` + `connectionSessionId`）并在关闭时同时写逻辑/连接两 scope `session_close`，与控制器 `ses_*` 对齐；Windows 审计目录通过 `icacls` 设置 ACL（关闭继承：仅 SYSTEM/Administrators/当前用户完全控制，**移除 Users**）；配置目录不可写时回退到 `%LocalAppData%\P2PRemote\audit` 并在 UI 显示 `AuditStatusText`；审计哈希链：见 §8.4/§8.6（严格 fail-closed、空目录/缺 checkpoint/截尾/删 checkpoint/前缀删除均 FAIL、并发锁与崩溃恢复） |
| DEF-21 | ✅ 已修复 | 审计启动时及每日写入自动清理 90 天前文件（可注入 TimeProvider）；单文件超 64MiB（可配）按唯一文件名轮转；回归通过 |
| UI `HARNESS_APPROVAL_REQUIRED` | ✅ 已实现（见 §8.2/§8.6） | Token 校验后按进程指纹（可执行文件路径 + 启动时间/PID + Token 指纹，不含 Token 明文）检查本地授权记录，未授权 HTTP/WS 返回 `403/403+4003 HARNESS_APPROVAL_REQUIRED`；WPF `HarnessApprovalWindow`（60s 超时自动拒绝、默认空选设备范围、默认焦点拒绝）与 CLI 串行确认；审批事件异步派发不阻塞请求；拒绝后 5s 冷却可重新弹窗；Unknown 进程直接拒绝 `HARNESS_PROCESS_UNRESOLVED`；旧弹窗批准旧 Token 写入 `approval_expired` |
| NEW-01 | ✅ 已修复 | `ConsoleHostConfirmPrompt` 改为单后台读线程按需读取（仅在有等待者时调用 `ReadLine`），取消/超时后遗留读取结果投递给当前最新等待者或丢弃；回归 `new01-cancel-no-stale-readline-swallow`（取消 A 后旧行丢弃，B 单次 `y` 立即允许） |
| NEW-02 | ✅ 已修复 | 见 DEF-06（`-encoded/-enco/-encod/-encode` 等前缀缩写不再绕过危险/管理员分类与 `ADMIN_REQUIRED` 门控） |
| NEW-03 | ✅ 已修复 | 见 DEF-17（token 轮换踢出既有 WS、WS 升级/首帧接入限流）；回归 `new03-rotation-kicks-existing-ws`（4001 + 无事件）、`new03-ws-upgrade-rate-limited`（429） |
| NEW-04 | ✅ 已修复 | 见 DEF-04（`-u user:pass`、`-p<secret>`、Digest）；回归 `new04-redaction-attached-and-digest` |
| NEW-05 | ✅ 已修复 | 危险/管理员命令两步二次确认（对齐 K4）：步骤 ①/② 阅读风险 → 步骤 ②/② 输入确认词 `CONFIRM`；`b` 返回上一步；默认拒绝/EOF 拒绝；倒计时不重置（同一 CTS）；普通命令保持单步 y/yes，管理员模式请求保持单步；回归 `new05-dangerous-two-step-confirm`、`new05-two-step-timeout-keeps-countdown`；Windows 真实公网全链路中危险命令（`' + '` 拼接命中危险规则）实测需 `y` + `CONFIRM` 才执行 |
| NEW-06 | ✅ 已修复 | `RunAttemptAsync` 启动前取消检查/工作目录校验移到创建临时 `.cmd` 之前，取消早退不再残留 `%TEMP%\p2prm-cmd-*.cmd` |
| DEF-11/22、DEF-23 服务端部分 | ⏭ 未改（按分工） | 服务端归属，已另派服务器构建师 |
| 分支集成 | ✅ 已完成 | `feat/agent-operation-client` 合并 `origin/main`（`2f7d1f8`，含 `f285d1c` WPF App、剪贴板/文件传输/端口映射、LAN 直连/显示控制、输入注入）；解决 `P2PRemote.sln`/`README.md`/`server/PROTOCOL.md`/`AuthClient.cs`/`ConnectionNegotiator.cs`（LAN 单 socket + PPE1/WAN 融合，`UnifiedUdpTransport` 路由 PPE1 帧）/`TransportConstants.cs`/`ProtocolIT Program.cs` 冲突；`P2PRemote.App.csproj` 增加非 Windows 构建显式 `RuntimeIdentifier=win-x64` 以支持 Linux 交叉编译；`dotnet build P2PRemote.sln -c Release` 0 警告 0 错误；WPF UI 未新增 Agent 页面（本次不实现 UI），现有 WPF 构建不回归 |


## 8. R3 发布缺口修复记录（2026-12-26）

### 8.1 分支与 WPF Agent 操作 UI

- 合并 `origin/main`（Host WPF/首帧等待/连接进度）到 `feat/agent-operation-client`；`P2PRemote.Host` 多目标 `net10.0`（库，供 AgentIT/SelfTest/AgentCli）+ `net10.0-windows`（WPF Host App）；解决方案 Release 构建 0 警告 0 错误。
- 控制端：设置页新增 **Agent 接入** Tab（总开关、Token 显示/复制/轮换、允许设备、Harness 授权撤销、管理员请求开关、426 版本门控、安全边界/接入信息/最近事件）；侧栏新增 **Agent 会话**（会话列表、等待确认倒计时、流式输出/取消、最近作业、API 状态）与 **审计记录**（搜索/分类/详情/导出/打开目录）；新增 `HarnessApprovalWindow`、`ConfirmDialogWindow`。
- 被控端：新增 **Agent 操作设置窗口**（总开关/管理员开关二次确认、确认超时、权限状态、审计入口）、`AgentConfirmWindow`（普通单步/危险与管理员两步二次确认，勾选核对项才可用红色确认按钮，`b` 返回上一步不重置倒计时，Esc/关闭/超时拒绝）、`AgentIndicatorWindow`（顶置悬浮指示条+一键停止，不隐藏）、托盘菜单（Agent 设置/审计/立即停止并断开）、`HostAuditWindow`；`HostSessionRunner` 新增 `IHostChannel4Handler` 在真实入连上并行运行 `Channel4Server`（传入已验证 sameOwner/e2e）。
- Windows Server（8.163.29.60 Session 0）：`P2PRemote.App.exe --smoke-test` → `SMOKE PASS`（含 AgentSettingsView/AgentSessionsView/AgentAuditView/HarnessApprovalWindow/ConfirmDialogWindow 等）；`P2PRemote.Host.exe --smoke-test` → `HOST_SMOKE PASS`（含 AgentHostSettingsWindow/HostAuditWindow/AgentConfirmWindow 两步/管理员请求/AgentIndicatorWindow）。
- **未完成/受阻**：GPU 验证机 `8.163.29.60:32322` 当前 TCP 可连但 SSH 服务立即关闭（连接建立后无 banner），无法进入交互 Session 8；另在服务器交互 Session 1 通过 PsExec 启动 Host 窗口并截图仅得空白画面（未取得有效交互桌面渲染证据，进程/临时文件已清理）。因此 Session 8 真实视觉/交互验收未执行（仅 Session 0 WPF 运行时冒烟 PASS），列为残留项。

### 8.2 HARNESS_APPROVAL_REQUIRED 首次接入门控

- 新增 `AgentHarnessGate` / `AgentHarnessAuthStore` / `SystemHarnessProcessResolver`（Windows `GetExtendedTcpTable` 取回环连接客户端 PID + 可执行路径 + 启动时间；Linux `/proc` 回退；失败降级 unknown）。
- 进程指纹 = SHA-256(可执行路径 | 启动时间UTC | PID | Token 指纹)；Token 指纹 = SHA-256(token) 前 16 hex，展示只露后 4 位，不存 Token 明文。
- 未授权 HTTP 返回 `403 {"code":"HARNESS_APPROVAL_REQUIRED",...}` 并触发本机确认（WPF `HarnessApprovalWindow` / CLI 控制台 prompt / `--harness-approval auto|deny|off`）；WS 头鉴权同样 403、首帧鉴权返回 error+关闭 4003；Harness 侧 `ProtocolIT/HarnessCli` 与 `AgentCli run` 自动重试等待授权。
- 设备范围 = 全局 `allowedDeviceIds` ∩ 该 Harness 勾选范围，空 = 拒绝；会话创建/exec/管理员请求均校验 `DEVICE_NOT_ALLOWED`；同一指纹进程不重复弹窗；Token 轮换清空全部 Harness 授权（K6）并踢出 WS，审计 `harness_approval_required/approved/denied/revoked` 与 `harness_authorizations_cleared`。
- 回归：`HarnessGateTests` 5 项 + FullChainTests 每场景新增 `harness-approval-flow/audit` 断言全部 PASS（AgentIT 175/175）；Windows 真实公网全链路（AgentCli）实测：首个 health 返回 403 → controller 控制台 `HARNESS_APPROVAL_REQUIRED` 进程=AgentCli.exe tokenFp=…c018 提示输入 y → 允许后 Harness 重试成功，Controller 审计含 `harness_approval_required/approved`，`verify-audit` 双端 PASS（Host 9 条/Controller 37 条）。

### 8.3 DEF-05（最小权限/管理员门控）

- `WindowsNativeLauncher` 去掉弱令牌回退：普通命令在提权 Host 上始终使用完整 UAC 过滤受限令牌（Administrators deny-only + 移除特权）；`CREATE_NO_WINDOW` 在 Session 0 下 0xC0000142 时改为 `inheritParentConsole` 重试同一完整过滤令牌；探针确认 `flags=NPG` 可正常执行 PowerShell/cmd 且 `roleAdmin=False`。
- `HostElevated` = `HostSettings.ElevatedOverride ?? HostPrivilege.IsElevated()`（TokenElevation，非 Administrators 组可见）；管理员请求在非提权/标准用户 Host 上直接拒绝（`admin_mode_result` 审计 `reason=host_not_elevated`），管理员命令返回 `ADMIN_REQUIRED`；管理员能力仍需本机 `AdminAllowed` + 会话级本机确认 + 每条管理员命令逐条确认+二次确认。
- 回归：Windows `winsmoke` `windows-privilege-downgrade-normal-command` PASS（`roleAdminFirst=False roleAdminFallback=False`）；AgentIT `def05-standard-user-admin-not-granted` PASS。二进制输出测试改为 `WriteByte` 避免服务器 Defender AMSI 误杀 `[byte[]]` 编码脚本（环境策略，非产品逻辑）。

### 8.4 审计 HMAC-SHA256 哈希链

- 新增 `P2PRemote.Session.Security.AuditChain`：每条记录 `seq`（从 1 递增）、`prevHash`（首条 64 个 0）、`alg="HMAC-SHA256"`、`hash=HMAC-SHA256(key, prevHash + "\n" + 规范化 JSON（按属性名排序且去除 hash）)`；密钥 `audit-hmac-{host|controller}.key`（Windows DPAPI CurrentUser；非 Windows 0600 测试密钥），链头检查点 `audit-chain-{host|controller}.json`（`{seq,hash,hmac}`，HMAC 防篡改/截断）。
- Host `HostAuditLog` 与 Controller `ControllerAuditSink` 写入自动串链；保留 90 天清理后首条 seq>1 允许（记录 FirstSeq，前缀截断不可与清理区分，已文档化）；校验检测内容篡改（HMAC 失败）、删除中间行（seq/prevHash 断裂）、尾部截断/检查点篡改（检查点不匹配/HMAC 失败）、旧格式（LEGACY_OR_MALFORMED）、缺密钥（KEY_MISSING_OR_INVALID）。
- 校验工具：`P2PRemote.AgentCli verify-audit --dir <auditDir> [--type host|controller|auto]`，输出 `AUDIT_VERIFY PASS/FAIL`；回归 `AuditChainTests` 7 项 PASS。

### 8.5 真实公网强制中继复测与 2560×1600 首帧超时

- 在 Windows Server（8.163.29.60，经 Linux 构建产物运行、未在该机编译）运行 `ProtocolIT live --timeout 240`（真实 Auth `8.163.29.60:10163` / Punch `47.114.87.165:3478` / Relay `8.163.29.60:63187`）：**LIVE_RESULT PASS 29/29**。
  - 同账号直连 20KB：22ms；跨账号票据直连 20KB：14ms；强制中继 PPE1：`PPE1 握手成功（中继）`，200KB 大帧载荷（模拟 2560×1600 关键帧规模）**24,370ms 通过**（此前 20KB 为毫秒级，说明中继有效吞吐约 66kbps，低于假设 0.5Mbps）。
- 读取 Relay 日志 `C:\p2p-relay\logs\relay.log`：本次 session `048ec442ecbe44d77e7bb2ea7ee070dd` 双方登记 `ready=2`、持续心跳，无 timeout/error；`frp-watchdog.log` 最近 CHECK 全部 True（未修改服务端、未重启服务）。
- 结论/缓解：真实中继下大帧传输显著慢于假设带宽，旧 20Mbps 4K 关键帧会触发 15s 首帧等待超时；本次以“2.5K60 上限 + 500kbps 初始自适应（200–800，降帧/降分辨率回退）+ 首帧前策略编码器重建/关键帧 + 等待不中断+显式提示”缓解；本地策略/协议测试（SelfTest 新增 2 项 + 中继 256KB 分片 15s 内）通过，真实强制中继 200KB 在 60s 测试上限内通过。**未完成**：真实交互桌面 2560×1600@60 视频经中继的首帧端到端耗时未实测（GPU 机 32322 与 Session 8 不可达；Session 0 无 DXGI）。

### 8.6 R3 缺陷报告（AGENT_OPERATION_R3_DEFECT_REPORT）修复记录

针对 R3 缺陷报告（5 P0 / 12 P1 / 7 P2）逐项修复，去向与回归如下（全部在 `feat/agent-operation-client`）：

#### P0
- **R3-P0-01 Harness 设备范围全路径隔离**：`AgentApiServer` 统一 `IsHarnessScoped` / `EnsureHarnessDeviceAllowed*`；`GET /v1/sessions`、单会话 GET/DELETE、exec、admin-request、`GET /v1/jobs/{id}`、`/cancel`、`/output` 均按 job→session→device 校验（越权 403）；`GET /v1/audit` 支持 `DeviceIds` 交集过滤并拒绝显式越权 deviceId；`GET /v1/devices`、`/devices/{id}/policy` 按范围过滤/拒绝；`GET /v1/settings` 对 Harness 只返回交集范围，**Harness `PATCH /v1/settings` 一律 403 `HARNESS_SETTINGS_READONLY`**；全局 `allowedDeviceIds` 变更同步裁剪全部 Harness 授权（`PruneGlobalDevices`）并关闭被移除设备会话；WS `subscribe` 校验设备范围、`Publish` 按事件设备过滤且授权撤销/轮换后立即 kick；`api_request`/`exec_requested` 审计带 `harnessFingerprint`/`harnessGrantId`。回归 `r3-p0-01-harness-scope-all-paths`。
- **R3-P0-02 信道 4 与视频生命周期解耦**：`HostSessionRunner` 视频任务与功能信道并行，等待 `Task.WhenAny(features + video)`；视频 `start_video` 15s 超时（或媒体异常）只结束视频任务，不取消 `featureCts`、不杀信道 4 作业，会话由连接断开/用户停止驱动；`HostAgent` 媒体初始化失败且配置了信道 4 时使用占位采集/编码器继续 Agent-only；`RemoteSessionHostOptions.StartVideoTimeout` 可配置。回归 `r3-p0-02-agent-only-survives-video-timeout`（视频 200ms 超时后信道 4 正常完成且 0 帧）。
- **R3-P0-03 管理员权限逐命令判定与开关联动**：`Channel4Server` `commandUsesAdmin = RiskLevel==Admin && _adminModeEnabled && AdminAllowed && HostElevated`，普通命令始终受限令牌；`HostSettings.AdminAllowedChanged` 事件 + `SyncAdminPolicy` 在每次 exec/admin-request 前同步；关闭 `AdminAllowed` 立即清会话管理员模式、下发 `admin_mode_result(disabled)` 并写 `reason=policy_changed` 审计；`exec_finished` 审计记录 `adminMode/riskLevel/usedRestrictedToken/launchMode`；管理员确认弹窗期间关闭开关也会拒绝。Windows 实测 `windows-p0-03-admin-per-command-and-revoke`（管理员会话中 `whoami/priv` 显示 `ROLE=False`、`usedRestrictedToken=true`、`adminMode=false`；关闭后审计 disabled、管理员命令 `ADMIN_REQUIRED`）；Linux `r3-p0-03-normal-command-not-admin-and-admin-off-revokes`。
- **R3-P0-04 AuditChain fail-closed**：`VerifyDirectory` 空目录/无条目（`EMPTY_OR_MISSING`）、删光/仅 export 但 checkpoint 存在（`NO_ENTRIES_BUT_CHECKPOINT`）、缺 checkpoint（`CHECKPOINT_MISSING`）、检查点损坏/篡改（`CHECKPOINT_INVALID`）、截尾（checkpoint 与链尾不一致）、前缀删除（首条 seq 与 checkpoint `firstSeq` 不一致）全部 FAIL；`ReadHeadForWrite` 在 checkpoint 缺失而存在审计文件/截尾/分叉时拒绝写入并告警（绝不回退最后一行重锚）；`SaveCheckpoint` 写入 `firstSeq` 并 HMAC 覆盖 `firstSeq|seq|hash`；清理后更新 `firstSeq` 使任意前缀截断可检出。回归 `r3-p0-04-*` 6 项（空目录/基线/删光/仅 export/删 checkpoint+截尾不重锚/前缀删除）+ `r3-p1-04-*` 2 项（崩溃恢复/并发写+verify）。
- **R3-P0-05 Session 0 回退不二次执行 + 无可见控制台 + 每次尝试可审计**：`WindowsNativeLauncher` 改为一次性探针命令（`cmd exit 0`）判定受限令牌启动模式：`restricted-nowindow`（成功）/ Session 0 `restricted-inherit`（`DETACHED_PROCESS` cmd、`NPG|UNICODE` PowerShell）/ 交互会话 fail-closed；真实命令**只启动一次**（不再按退出码/输出重试）；flags 始终含 `CREATE_NO_WINDOW` 或 `DETACHED_PROCESS`；每次实际启动日志与 `exec_finished` 审计 `launchMode`。Windows 实测 `windows-p0-05-no-double-exec-and-launch-audit`（`exit -1073741502` 副作用文件仅 1 行、launchMode 已审计）与 `windows-p0-05-missing-cwd-fails-once`。

#### P1
- **R3-P1-01 共享 Harness Store**：`AgentControllerRunnerOptions.HarnessAuthStore` 注入 UI 共享实例，`AgentControlService` 订阅 `Changed` 刷新；审批回调使用 `gate.Store.Find`；撤销经 `gate.Revoke` 清 `_notified/_denied` 后可再次弹窗；Token 轮换清空全部授权并踢 WS（runner 为空时也清理）；回归 `r3-p1-01-shared-harness-store-sync`。
- **R3-P1-02 Host 并发 accept 与重连**：`AgentHostRunner` 改为 `Channel<NegotiatedConnection>` + 持续 accept + 并发会话任务（`MaxConcurrentSessions` 默认 4）；`HostAgent` 改为 accept 不等待会话结束、并发运行会话任务（`MaxConcurrentSessions` 默认 4；LAN 固定端口模式下保持单会话独占以避免多 socket 抢同一 UDP 端口，WAN/LAN=off 并发）；会话使用接入时最新配置；确认弹窗串行化。回归 `r3-p1-02-concurrent-controller-accept`（首会话 8s 长命令运行期间第二控制器成功建立会话并执行）。
- **R3-P1-03 Console 确认输入归属与串行**：`ConsoleHostConfirmPrompt` 全局 `_promptLock` 串行化确认；发现/读取与 `_activeWaiter` 绑定，提示取消/超时后到达的陈旧输入直接丢弃，不能批准下一确认；回归 `r3-p1-03-stale-line-cannot-approve-next-waiter`、`r3-p1-03-concurrent-confirm-serialized`。
- **R3-P1-04 审计并发/崩溃/共享读**：`AuditChain` 增加跨进程目录锁 `audit-chain-{ns}.lock`，`ReadHeadForWrite + append + SaveCheckpoint` 在同一临界区；写前 `Flush(true)`；`VerifyDirectory`/`ReadLinesShared` 使用 `FileShare.ReadWrite|Delete`；允许 checkpoint+1 的崩溃窗口自动接续（尾行 HMAC 有效且衔接），其他分叉 fail-closed；回归 `r3-p1-04-crash-window-recovery`、`r3-p1-04-concurrent-write-verify`。
- **R3-P1-05 审计读取最新/排除导出/异步**：`AuditLogReader` 从最新文件+尾部读取并只保留最新 N 条、排除 `-export-`；`ControllerAuditSink`/`HostAuditLog` 查询与清理排除导出；导出移至 `exports/` 子目录并含毫秒+随机后缀；审计页/会话页/最近事件后台读取并回 UI 应用；JobStore 提供深拷贝快照（`SnapshotAllClones`）避免跨线程遍历可变 Chunks；回归 `r3-p1-05-reader-latest-and-excludes-export`、`r3-p1-09-job-snapshot-clones-thread-safe`。
- **R3-P1-06 审批弹窗超时/拒绝冷却/异步派发/CLI 串行**：`AgentHarnessGate` 用 `_notifiedAt/_deniedAt` 冷却（拒绝 5s 后重新可弹窗、提示 60s 不重复骚扰）替代永久集合；`ApprovalRequired` 通过 `Task.Run` 异步派发（当前请求立即 403）；WPF `HarnessApprovalWindow` 60s 自动拒绝并通知 `TimedOut`；CLI 审批回调 `SemaphoreSlim` 串行；回归 `r3-p1-06-07-gate-cooldown-reprompt-token-expiry-unknown`。
- **R3-P1-07 进程解析/Unknown/端口竞态/旧 Token**：Windows 解析校验 IPv4/IPv6 四元组 + ESTABLISHED，Linux 解析 `/proc/net/tcp` 与 `/proc/net/tcp6`（IPv4-mapped 归一化）；Unknown 进程直接拒绝 `HARNESS_PROCESS_UNRESOLVED`（不持久化共享授权）；`AgentApiServer.Start(onPortBound)` 先绑定端口再同步 `gate.ServerPort` 消除 `ListenPort=0` 竞态；`Approve` 校验当前 Token 指纹，过期写 `approval_expired` 并返回 null；`harness_denied` 补 `executablePath/requestedPath/pid`。
- **R3-P1-08 视频策略**：`Resolve` 请求分辨率/帧率参与目标计算（`FitWithin(src, min(pathMax, reqBox))`）；`NormalizePath` 精确匹配（`wlan/plan` 不再误判）；`unknown` 路径在 `Resolve` 与 `ResolveDisplayMode` 均按 relay fail-closed（2.5K/500kbps 自适应 + 显式降级提示）；策略编码器重建失败不假报成功：初始/自适应/改帧率重建失败回滚旧策略并下发 `video.policy(reason=encoder_rebuild_failed)`；`video.params` 下发 Fps 并在 UI Fps setter 中生效；`WithSource` 合并降级标记；`TrySendVideoPolicy` 失败日志化。SelfTest `VideoPolicyTests` 新增请求分辨率/unknown/精确路径/WithSource 断言。
- **R3-P1-10 审计目录 ACL 与标准用户**：Windows ACL 移除 `Users`（仅 SYSTEM/Administrators/当前用户完全控制）；启动探测不可写时回退 `%LocalAppData%\P2PRemote\audit` 并记录 `DirectoryFallbackReason`，Host 设置页 `AuditStatusText` 显示降级/写入失败；Unix 目录 700；回归 `r3-p1-10-audit-dir-private-and-verify`。
- **R3-P1-11 脱敏白名单与 Harness 归属**：`SensitiveDataRedactor.IsSensitiveKey` 白名单 `tokenFingerprint/harnessFingerprint/harnessGrantId/usedRestrictedToken`（不掩码）；审批/拒绝/过期审计统一含路径/PID/请求接口；`exec_requested`/`api_request` 带 Harness 指纹与授权 ID；回归 `r3-p1-11-tokenFingerprint-not-masked`。
- **R3-P1-12 WPF 指示器/确认 UI**：`AgentIndicatorWindow` 区分 waiting/running（执行中不再显示“等待确认”），按鼠标所在屏定位；`WpfHostConfirmPrompt` 全局串行弹窗并设置 Owner/CenterOwner；`AgentConfirmWindow` 补 `AutomationProperties` 与默认拒绝焦点；`HarnessApprovalWindow` 默认不自动勾选设备、60s 超时。

#### P2（合理项一并）
- `Channel4Server` 默认 `sameOwner=false, e2e=false`（测试显式传 true）；`HostSettings.ElevatedOverride` 传入执行器；`AgentApiServer` 未注入 Harness gate 且未显式 `harnessGateDisabled=true` 时构造即拒绝（fail-closed）；PATCH 设置持久化（`PersistSettings`）且 `AgentSettingsStore` 持久化 `MaxConcurrentSessions/DefaultTimeoutMs/MaxOutputBytes`；`StartApiAsync` 加 30s 超时取消并提示；`RotateToken` runner 为空也清理 Harness 授权；`AgentHarnessAuthStore` 最大 64 条/30 天 TTL/Unix 0600/保存失败回调；`AgentTokenStore.TryLoad` 损坏/无法解密 fail-closed 不静默重建；Token 离开设置页自动隐藏；Host 关机/注销 `SessionEnding` 不拦截；自适应 fps/scale 只降不升在 UI/文档明确；`WithSource` 合并降级；`NormalizePath` 精确匹配；`HostAuditViewModel` 导出到 `exports/`；`JobStore` 深拷贝快照；导出文件名毫秒+随机防覆盖。

#### 验证结果（2026-12-26）
### 8.7 最终验收缺陷 BLK-01 / BLK-03 修复（2026-12-26）

- **BLK-01（CLI Harness 审批永久 403）**：`P2PRemote.AgentCli/Program.cs` 原 `using var approvalLock` 位于 `if` 块内，块结束即释放 `SemaphoreSlim`，异步审批回调 `approvalLock.Wait()` 抛 `ObjectDisposedException` 被 `AgentHarnessGate` 的 `Task.Run` catch 吞掉，导致 `--harness-approval prompt/auto` 永不授权。修复：新增 `CliHarnessApprovalHandler`（`src/P2PRemote.AgentCli/CliHarnessApprovalHandler.cs`），由 controller 命令整个运行期持有（`using var approvalHandler` 在方法作用域，覆盖 runner 生命周期），内部信号量不提前释放；prompt/auto/deny 三档统一经该类处理并保证输入串行、事件退订安全。测试：新增真实 `P2PRemote.AgentCli controller` 子进程集成回归 `tests/P2PRemote.AgentIT/CliApprovalTests.cs`（本地 mock plaintext Auth + `--dev-plaintext-auth` 仅回环、`--port 0`，从 stdout 解析 `AGENT_API_READY`，首请求 403 `HARNESS_APPROVAL_REQUIRED`，验证 auto 自动允许、prompt 输入 y 允许、deny 拒绝后重试仍 403 且无 `ObjectDisposedException`）；在 Linux `AgentIT`（`blk01-cli-approval-auto/prompt/deny`）与 Windows `winsmoke`（`windows-blk01-cli-approval-*`）均通过。
- **BLK-03（真实公网强制中继低带宽档）**：实测 200KB 约 16.3s（≈98 kbps），原自适应最低 200 kbps 高于实测带宽。调整（不改服务端）：`RelayAdaptiveBitrateController` 初始 500→**100 kbps**、最低 200→**64 kbps**，码率降档 100→70→64；帧率档 60→30→15→10→**5fps**；分辨率缩放 100→75→50→**25%**（低带宽基准 1280×720 最低 320×180）；`VideoStreamPolicy` 中继低带宽初始档 **1280×720@15**（绝对上限仍 2560×1600@60，`MaxWidth/MaxHeight/MaxFps` 保留），`hello`/`video.policy`/`display.result` 显式 `degraded=true` 与低带宽降级消息；`FirstFrameWaitOptions` 慢网 8s、超时 15→**30s**（覆盖 ~100kbps 的 200KB 首帧 16.3s）；`RemoteSessionController` 首帧等待期间每 6s 自动重试 `request_keyframe` 并触发 `FirstFrameRetryRequested`，`FirstFrameWaitStateMachine` 更新等待详情，`RemoteViewModel`/覆盖层显示中继低带宽重试与降档提示；UI 文案与 PROTOCOL 同步。测试：SelfTest 新增 `TestRelayLowBandwidthProfile`（100/64–800、完整降档到 64kbps/5fps/25%/320×180、首帧 16.3s 慢网可达/30s 超时/重试详情）、`TestFirstFrameRetryAsync`（真实 controller 周期发送 `request_keyframe` 且事件计数≥2）并更新视频策略协议断言（中继初始 100kbps、≤1280×720@15）；SelfTest 41/41、Windows App/Host smoke PASS、winsmoke 26/26（NEW-R5-01 后更新为 31/31）。
- 验证汇总（本次最终）：Linux 构建 0 警告 0 错误；SelfTest **41/41**；ProtocolIT `e2e` 33/33、`cross-account` 28/28、`agent-e2e` 22/22；Node 契约 36/36；AgentIT **203/203**；Windows 实机 `App/Host --smoke-test` PASS、`AgentIT winsmoke` **31/31 PASS**。

### 8.8 最终验收缺陷 NEW-R5-01 修复（2026-12-27）

- **问题**：Session 9 复测 WPF Host 无法接受任何 WAN 直连/中继、App WPF 远控失败（实机 502 / `PEER_E2E_UNAVAILABLE`）。根因：`HostAgent`（`src/P2PRemote.Session/Host/HostAgent.cs`）与 App `RemoteViewModel`（`src/P2PRemote.App/ViewModels/RemoteViewModel.cs`）构造 `ConnectionNegotiator` 时未传 `DeviceIdentity`，且两侧未在 WAN 前登记 E2E 身份公钥到 Auth → Punch 返回 `e2e:false`，`RequireE2E=true` fail-closed。
- **修复**：
  - `HostAgentOptions` 新增 `Identity/IdentityKeyPath/KeyProtector`（默认加载 `%LocalAppData%\P2PRemote\keys\device_identity.key`），构造 `ConnectionNegotiator(..., _identity, lan: lanOptions)`；启动监听前通过 `DeviceIdentityRegistrar.RegisterOnceAsync` 登记设备公钥到 Auth，登记失败不监听（fail-closed，重试），设备凭证变更自动重新登记；入站日志打印 `e2e=True/False`。
  - 新增 `ClientWanIdentity`（`src/P2PRemote.Session/Auth/ClientWanIdentity.cs`）：加载/生成设备身份 + 登记公钥（3 次重试，426/TLS pin 错误直抛）；App `AuthService` 登录/恢复/刷新后最佳努力登记，`EnsureDeviceIdentityAsync` 在发起远控前强制登记并返回身份；`RemoteViewModel` 使用该身份构造 `ConnectionNegotiator(ServerEndpoints.Default, new TransportOptions(), HandleLog, identity, lan: lanOptions, onProgress: ...)`（失败明确提示「设备身份公钥登记失败」）。
  - 所有生产 `ConnectionNegotiator` 构造点均已传入身份：`HostAgent`、`AgentHostRunner`、`AgentTransport`、`RemoteViewModel`、旧 `Client` CLI（`agent` / `guest-e2e`，登记身份后再连接），与 `AgentCli` 保持一致。
  - 测试：`tests/P2PRemote.ProtocolIT/AgentE2E.cs` 改为 `RequireE2E=true` + 真实身份登记，新增 `wpf-host-wan-direct-e2e-true`、`wpf-host-wan-forced-relay-e2e-true`（MockPunch 可切换 `DirectFail` 强制回退中继）与强制中继探针；新增 `tests/P2PRemote.AgentIT/WpfParityTests.cs`（HostAgent 自动登记身份 + `ClientWanIdentity` 控制端登记 + 与 RemoteViewModel 相同构造，直连/强制中继下断言 `Offer.E2e=true`、`PeerIdentity` 为被控端公钥、钻过 `RequireE2E` 且 Host 日志 `e2e=True`），在 Linux AgentIT 与 Windows winsmoke 均执行。
- **验证结果（2026-12-27）**：Linux 构建 0 警告 0 错误；SelfTest 41/41；ProtocolIT `e2e` 33/33、`cross-account` 28/28、`agent-e2e` 22/22；Node 契约 36/36；AgentIT **203/203**；Windows 实机 `App --smoke-test` SMOKE PASS、`Host --smoke-test` HOST_SMOKE PASS、`AgentIT winsmoke` **31/31 PASS**（含 `windows-new-r5-01-wpf-host-wan-direct-e2e-true` / `...forced-relay-e2e-true` / `...app-wpf-remote-wan-*-e2e-true` / `...identity-registered`）。
- 已知限制：LAN 固定端口模式下 HostAgent 保持会话独占（并发 accept 适用于 WAN/LAN=off）；WPF 交互桌面（Session 8）真实视觉/交互验收与标准用户实机切换仍受 GPU 机 32322 不可达限制，列为残留项。
