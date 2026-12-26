# P2PRemote
P2PRemote —— P2P 直连优先的远程控制软件，内核基于 RustDesk 改造。

本仓库当前包含重新实现的 **.NET 10 客户端核心**（自包含部署），覆盖 M1 传输内核、M2 视频管线与 M2c 视频帧经 mux 信道 1 的端到端回环。

> 验证状态：跨平台部分（ARQ 传输、mux、帧协议、Annex-B、合成视频回环）已在 Linux 与 Windows 实机（SelfTest 全部通过）运行验证；**Windows 媒体管线（DXGI 抓屏、D3D11 BGRA↔NV12、MFT 编解码、D3D11 渲染窗口）已于 2026-12-26 在中继服务器 8.163.29.60（Windows 11 26200 / Intel HD Graphics 6000）的交互桌面会话中完成实机回环验证**；该服务器上 Intel QSV 硬编 MFT 运行失败并触发自动回退软件编码、无硬件 H.264 解码 MFT，因此「硬编可用 / 硬解可用 / 4K60」仍需在具备可用硬件 MFT 的机器上验证。详见 4.4 / 4.5。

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
│   │   ├── ConnectionNegotiator.cs 打洞优先、失败自动回退中继，再建 ARQ
│   │   ├── Punch/PunchClient.cs    打洞协调客户端（UDP 3478，共享 ARQ 同一 socket）
│   │   ├── Relay/RelayDatagramLink.cs 中继封装链路（UDP 63187）
│   │   ├── Auth/AuthClient.cs      注册/登录/设备申领/设备列表（TCP 10163）
│   │   ├── Input/InputEvent.cs     输入事件协议定义（mux 信道 2，Win32 注入留待后续阶段）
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
│   │   └── MediaFoundationRuntime.cs MFStartup/Shutdown 与常量（含解码器 PROVIDES_SAMPLES=0x1000）
│   └── P2PRemote.Client/           Windows 可执行程序（net10.0-windows，win-x64 自包含）
│       └── Program.cs              probe / capture-test / vp-test / loopback 命令
└── tests/
    └── P2PRemote.SelfTest/         跨平台自测控制台（net10.0）
        └── Program.cs              M1/协议/中继/丢包/合成 M2c 回环测试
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

| 信道 | 用途 | 本阶段状态 |
|---|---|---|
| 0 | 控制（JSON：hello / start_video / request_keyframe / bye） | 已实现并参与回环 |
| 1 | 视频帧（H.264 Annex-B / 合成） | 已实现，M2c 回环验证 |
| 2 | 输入事件 | 仅协议定义（`InputEvent`），注入待后续 |
| 3/4/5/6 | 剪贴板 / 文件传输 / 终端 / 音频 | 预留编号 |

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

---

## 3. 服务端对接（仅编译验证，协议为假设，需联调）

服务端源码未入库；以下客户端代码按项目档案中的端口、职责和流程实现，**消息字段是推断的假设协议，尚未与线上服务联调**：

- `AuthClient`（TCP `8.163.29.60:10163`）：一行一个 JSON 的 `register` / `login` / `devices` / `claim_device` 请求响应。
- `PunchClient`（UDP `47.114.87.165:3478`）：`register`（返回 `observed` 与 `relay`）、`heartbeat`（10s）、`punch`（目标设备 + sessionId，返回对端地址或 `relay` 兜底）、`PPRB` 二进制探测包（8 字节会话标签）。
- `RelayDatagramLink`（UDP `8.163.29.60:63187`）：在 ARQ 数据报外再包 20 字节头（`"RL" + ver + type + 16 字节 sessionId`），`Bind` 每 10s 保活，`Data` 由服务端按 sessionId 转发。
- `ConnectionNegotiator`：同一 UDP socket 完成登记→打洞指令→探测→成功直连 ARQ；探测失败或服务端下发中继地址则自动套 `RelayDatagramLink` 后建立 ARQ。

联调时若线上字段/封装不一致，只需调整 `Auth/AuthClient.cs`、`Punch/PunchClient.cs`、`Relay/RelayDatagramLink.cs` 中对应的序列化部分。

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
8. 合成视频管线回环（无丢包 20 帧 / 3% 丢包 + 乱序 + 重复 25 帧）：`RemoteSessionHost → 信道 1 → RemoteSessionController`，逐帧校验 NV12 像素与帧头，断言解码错误 0、帧序完整。

当前环境实测结果：全部 10 项 PASS（详见最后一次运行输出）。

### 4.3 Windows 本机验证步骤（需在 Windows 交互桌面会话中执行）

> **必须在已登录的交互式桌面会话（console / 物理或虚拟显示器）中运行**。通过 SSH、Windows 服务或 Session 0 启动时没有桌面输出，DXGI 输出枚举为空（`capture-test` / `loopback` 会报「未找到任何 DXGI 输出」，旧版本表现为 `HRESULT 0x887A0022`），这是 Windows 平台限制而非程序错误。

```powershell
# 1) 探测硬件能力：进程 SessionId、HW/SW H.264 编解码 MFT、DXGI 适配器与输出
dotnet run --project src\P2PRemote.Client -c Release -- probe

# 2) 诊断 D3D11 VideoProcessor BGRA↔NV12 转换与 NV12 读写路径
dotnet run --project src\P2PRemote.Client -c Release -- vp-test

# 3) 仅验证 DXGI Desktop Duplication 抓屏（打印首帧 BGRA 像素统计）
dotnet run --project src\P2PRemote.Client -c Release -- capture-test --frames 60 --seconds 6

# 4) M2c 无窗口回环校验（推荐先跑，自动化友好；桌面静止时会重复上一帧）
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --seconds 10

# 5) M2c 窗口预览回环：弹出预览窗口，显示的是经 UDP 回环+解码后的桌面画面
dotnet run --project src\P2PRemote.Client -c Release -- loopback --seconds 15

# 6) 验证软件编解码路径（跳过硬件 MFT 枚举）
dotnet run --project src\P2PRemote.Client -c Release -- loopback --no-window --software-only --seconds 10

# 7) 自包含发布（win-x64，内含 .NET 运行时，无需目标机安装 SDK）
dotnet publish src\P2PRemote.Client\P2PRemote.Client.csproj -c Release -r win-x64 --self-contained true -o publish\win-x64
publish\win-x64\P2PRemote.Client.exe probe
publish\win-x64\P2PRemote.Client.exe loopback --no-window --seconds 10

# 8) Windows 上运行跨平台自测
dotnet run --project tests\P2PRemote.SelfTest -c Release
```

`loopback` 通过标准（退出码 0）：渲染帧数 > 0、解码错误 = 0、解码帧数 = 渲染帧数且收到帧数 - 解码帧数 ≤ 4（解码流水线延迟）。输出会打印：

- 编码器 MFT 名称、是否硬件、回退原因；抓屏/输出分辨率；采集/编码帧数、码率与 fps；
- 解码器 MFT 名称、是否硬件、回退原因；收帧/解码/渲染帧数、关键帧数、平均解码/渲染耗时；
- ARQ 统计（发送/重传/无效包、RTT、cwnd、消息数）。

若 `probe` 未列出硬件编码器，`loopback` 日志应出现 `[encoder] 硬件编码器不可用... 自动回退软件编码`，且 `hello` 中 `hardware=False`、`fallback=原因`——这也是硬件不可用时自动回退路径的验证方式。若硬件编码器初始化成功但首帧运行失败，则会出现 `硬件编码运行失败... 运行时回退软件编码`。

### 4.4 验证矩阵（编译 + 实机，如实标注）

| 项目 | Linux 编译/发布 | Linux 实际运行 | Windows 实机（8.163.29.60） |
|---|---|---|---|
| P2PRemote.Transport（ARQ/mux/UDP/中继封装） | ✅ | ✅ SelfTest 全部通过 | ✅ SelfTest 全部通过（Windows 10.0.26200 / .NET 10.0.14） |
| P2PRemote.Video（帧协议/AnnexB/合成编解码） | ✅ | ✅ SelfTest 全部通过 | ✅ SelfTest 全部通过 |
| P2PRemote.Session（Host/Controller/控制/视频信道） | ✅ | ✅ 合成管线回环通过 | ✅ 真实桌面回环通过（见 4.5） |
| P2PRemote.Session（Auth/Punch/Relay 服务端对接） | ✅ | ❌ 未运行（协议假设） | ⚠️ 未联调（本次只做本机回环验证） |
| DXGI Desktop Duplication 抓屏 | ✅ 编译通过 | ❌ 无法运行 | ✅ 交互 Session 1：2560x1600，60 帧/1664ms ≈ 36 fps；Session 0 无输出（不可用） |
| D3D11 VideoProcessor BGRA→NV12 / NV12→BGRA | ✅ 编译通过 | ❌ | ✅ `vp-test` 合成图校验通过；真实桌面首帧 NV12 亮度均值 43.3（非黑屏） |
| MFT H.264 硬件编码 + 软件回退 | ✅ 编译通过 | ❌ | ⚠️ Intel QSV MFT 可枚举，但运行时报 `E_UNEXPECTED (0x8000FFFF)`（DXGI 表面输入与系统内存输入均失败）→ **自动回退软件 `H264 Encoder MFT` 成功** |
| MFT H.264 硬件解码 + 软件回退 | ✅ 编译通过 | ❌ | ⚠️ 未发现硬件 H.264 解码 MFT（仅 HW MJPEG/VP8）→ **自动回退软件 `Microsoft H264 Video Decoder MFT` 成功** |
| D3D11 SwapChain 渲染 + Win32 窗口 | ✅ 编译通过 | ❌ | ✅ 预览窗口 `P2PRemoteRenderWindow` 可见（1296x839），截图确认窗口内显示经回环解码的桌面画面 |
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
- **未验证 / 受限**：该服务器 2 核 CPU + 旧版 Intel HD 6000 驱动下 2560x1600 软件编解码仅约 **10~16 fps**（4K60 与硬编吞吐未验证）；Intel QSV 硬编 MFT 虽被枚举但运行时 `E_UNEXPECTED`，硬件 H.264 解码 MFT 不存在，因此**硬件编解码成功路径需在具备可用硬件 MFT 的 Windows 机器上复验**；SSH/服务（Session 0）无法访问 DXGI，部署为服务形态时需额外处理交互会话/驱动支持；Auth/Punch/Relay 服务端协议仍未联调。

---

## 5. 已知限制 / 后续阶段

- **未包含**：仿 uu 远程的桌面端 UI、输入注入（Win32 SendInput）、远程命令行、文件传输、剪贴板、音频、虚拟屏、关闭被控显示器但远控画面不变、分辨率/缩放设置、4K60 专项性能调优与实测。`MuxChannelIds` 与 `InputEvent` 已为这些功能预留信道与协议位置。
- **4K60 / 硬件编解码**：管线已按单帧完整分辨率设计（MTU 1200、窗口 2048 包、pacing、GPU 转换、硬编 DXGI 表面输入），但中继服务器上 2560x1600 软件编解码仅约 10~16 fps，且 Intel QSV 硬编 MFT 运行时报 `E_UNEXPECTED`、无硬件 H.264 解码 MFT；**4K60 与硬编/硬解成功路径仍需在具备可用硬件 MFT 的 Windows 机器上实测并调优**（窗口、pacing、GOP、码率、多线程）。
- **解码输出路径**：硬件解码表面目前在解码器内回读为系统内存 NV12 再上传渲染，逻辑简单但多一次 GPU↔CPU 往返；后续可改为 D3D11 纹理零拷贝直渲（跨解码/渲染设备共享纹理或同设备渲染）。
- **关键帧强制**：`RequestKeyFrame` 通过样本属性 `MFSampleExtension_VideoEncodePictureType=IDR` 尽力而为，未接入 `ICodecAPI::SetValue(CODECAPI_AVEncVideoForceKeyFrame)`；不支持的编码器会在下一个 GOP（默认 2s）恢复。
- **抓屏细节**：全帧抓取 + 全帧转换，未利用 dirty rects/move rects 优化；未合成硬件鼠标指针（Desktop Duplication 帧默认不含指针，后续需读取 pointer shape 绘制）；已按所有 DXGI 适配器枚举输出并在拥有目标输出的适配器上创建设备（适配虚拟显示器/多显卡）；**DXGI Desktop Duplication 要求交互式桌面会话**，SSH/服务 Session 0 下枚举不到输出。
- **中继/打洞/认证**：协议字段未与线上服务核对；中继当前为数据报封装假设，若服务端要求连接/会话建立握手需同步调整 `RelayDatagramLink`。
- **传输层**：视频信道按要求采用可靠有序传输（ARQ 信道 1）；弱网高丢包下可能出现队头阻塞影响实时性，后续可增加不可靠/部分可靠模式或帧级丢弃策略（当前由发送端背压自然降帧）。
- **测试**：跨平台自测为控制台断言程序（无 xUnit 依赖），覆盖点见 4.2，已在 Linux 与 Windows 通过；Windows 媒体链路目前用 `probe` / `vp-test` / `capture-test` / `loopback` 做实测验证，尚未固化为自动化断言测试。
