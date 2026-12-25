# P2PRemote 客户端架构设计

> 状态：设计草案 v0.1（2026-12-25）
> 适用范围：Windows 客户端（控制端与被控端），.NET 10 自包含部署
> 配套文档：[协议对接契约草案](./protocol-contract.md)

## 0. 依据与标记约定

### 0.1 当前可核对的事实

- 仓库 `main`（提交 `f312565`）只有 [README.md](../../README.md) 与 [LICENSE](../../LICENSE)，没有客户端、服务端、构建脚本或测试代码。
- 服务端三块已完成但源码未入库：登录/注册 `8.163.29.60:10163/TCP`、打洞协调 `47.114.87.165:3478/UDP`、中继兜底 `8.163.29.60:63187/UDP`；纯 Node.js 标准库、零依赖。
- 已确认的认证与在线参数：scrypt 加盐密码哈希、设备 ID 为 9 位数字、token 有效期 30 天、打洞心跳 10 秒、中继空闲 2 分钟清理、打洞失败由协调服务自动下发中继地址。
- 客户端 M1（ARQ 可靠 UDP）与 M2（DXGI Desktop Duplication → GPU BGRA 转 NV12 → Media Foundation H.264 硬编优先/软编回退 → 解码渲染）已在本地完成但未入库；M2 实测 2560×1600 30.2fps，仅证明链路可用，不等于 4K60 达标。
- 产品范围：免密同账号设备远程、设备码 + 密码跨账号远程、4K60、虚拟屏、关闭被控显示器但远控画面不变、分辨率/缩放设置、远程控制/观看、远程命令行、文件传输；UI 仿 uu 远程，设备卡片背景取被控端桌面壁纸。

### 0.2 标记约定

| 标记 | 含义 |
|---|---|
| 已确认 | 来自需求、项目档案或仓库现状，可直接作为约束 |
| 提案 | 本文的客户端架构决策或接口草案，开发按此实施；如与后续服务端源码冲突，以服务端为准并调整适配层 |
| 待核对 | **待服务端源码入库后核对**。在核对前不得把对应字段名、帧格式、超时或错误码当作线上协议实现 |

> 本文中的「待核对」全部指「待服务端源码入库后核对」。所有线上消息名、字段名、编码、错误码均为客户端语义草案，真实 wire 绑定集中在协议适配层，见 [protocol-contract.md](./protocol-contract.md)。

---

## 1. 目标、范围与约束

### 1.1 首版目标

1. **双角色单客户端**：同一套二进制既可作控制端，也可作被控端；控制端可便携运行，被控端通过 Windows 服务常驻。
2. **直连优先、中继兜底**：打洞成功走 UDP 直连；失败或超时由协调服务下发中继地址，自动切换，不要求用户手动选择。
3. **低延迟视频**：DXGI 抓屏、GPU 色彩转换、硬件编码优先、软件回退；控制端硬件解码 + D3D11 渲染；目标 4K60 仅在硬编可用时承诺。
4. **完整远控能力**：远程控制、远程观看、文件传输、远程命令行、虚拟屏、关闭被控显示器、分辨率/缩放设置。
5. **可交付的 Windows 部署**：.NET 10 自包含发布，不依赖目标机器预装运行时；服务开机自启；驱动独立安装与签名。

### 1.2 首版明确不做（边界）

- 音频传输、剪贴板同步、多控制端协同、移动端、macOS/Linux 被控端、HDR、自动更新。
- **UAC 安全桌面、锁屏/登录界面、Ctrl+Alt+Del**：DXGI Desktop Duplication 在安全桌面上的捕获与注入需要额外的 Winlogon 桌面 Agent 和 `SendSAS` 权限链路。首版不承诺，遇到时返回 `E_NO_ACTIVE_DESKTOP`；进程结构为后续扩展预留。
- 多显示器同时推流：首版一次只采集一个显示输出；支持在会话中切换显示器，切换时重建管线并请求 IDR。
- 多用户/RDP 会话、远程登录与用户切换：首版只附加活动控制台会话，不处理多会话桌面隔离。
- 直连与中继的会话中无缝热切换：首版在路径失效时重连；中继建立后不在同一会话内探测升级回直连。

### 1.3 非功能目标（目标值，需实测校准）

| 指标 | 目标 |
|---|---|
| 4K60 硬编单帧预算 | 抓屏 + BGRA→NV12 + 编码 ≤ 16.7ms（p95） |
| 端到端延迟 p95 | 局域网直连 ≤ 120ms；公网直连 ≤ 200ms；中继 ≤ 250ms |
| 视频卡顿恢复 | 检测到帧缺口或路径切换后 1 个 IDR 周期内恢复，不黑屏挂死 |
| 控制信令可用性 | 登录/协调连接断开后自动重连；服务常驻时设备在线状态自动恢复 |
| 安全 | 对端媒体/输入/文件/终端端到端加密；中继只见密文；token 不落明文日志 |

---

## 2. 关键架构决策

| 编号 | 决策 | 理由 | 代价/风险 |
|---|---|---|---|
| D1 | UI 采用 **WPF + MVVM**；视频用独立 D3D11 SwapChain 子窗口（`HwndHost`），工具栏用独立 owned 窗口避免 WPF 空域问题 | .NET 10 成熟、自包含简单、自定义动效和卡片成本低；视频不经过 WPF 合成 | 需处理 WPF 与子 HWND 的焦点/缩放；不引入 WinUI 3 的运行时与打包复杂度 |
| D2 | 进程拆分为 `P2PRemote.App`（控制端 UI）与 `P2PRemote.Host`（`--service` / `--agent` 两种模式）；M2c 阶段可 `--host-dev` 单进程 | 服务常驻保证在线、持有设备凭据与虚拟屏控制；桌面 Agent 在交互会话内做采集/注入；权限边界清晰 | 服务与 Agent 间增加本地 IPC；首版需处理 Agent 崩溃重启 |
| D3 | 高性能数据面收口到 `native/p2pr-core`（Rust，基于 RustDesk 改造）；现有 M1/M2 **先适配、不重写** | 复用已验证资产，降低 M2c 风险；Rust 适合无 GC 的 ARQ/加密/多路复用 | M1/M2 若为托管实现，需薄适配层；后续是否下沉由实测决定 |
| D4 | 每个运行时只使用**一个本地 UDP socket** 同时承载协调信令、打洞探测、直连/中继数据 | 协调服务观察到的公网映射必须与对端探测/数据使用的映射一致，否则打洞必失败 | 现有 M1 若自建 socket，必须改造为共享端点（M2c 重点） |
| D5 | 直连与中继共用同一套 ARQ/多路复用/加密层；中继只是无状态转发器 | 路径切换不改会话层；中继零知识 | 中继带宽成为 4K60 的容量风险 |
| D6 | 信道 0/1/2/3/4 固定语义；控制、输入、文件、终端可靠有序；**视频目标为部分可靠**，M2c 先用可靠 ARQ 验证 | 可靠有序视频在丢包时会产生队头阻塞和延迟尖峰；但先跑通再优化 | 需要视频分片、丢弃过期帧、IDR 恢复机制 |
| D7 | 对端端到端加密与身份认证独立于服务端；中继只看到密文 | 服务端可能无 TLS/DTLS，且中继不应可信 | 设备公钥分发依赖服务端字段或 TOFU，待核对 |
| D8 | 服务端 wire 格式不进入业务层；`Signaling/Wire/V1` 做防腐适配 | 服务端源码未入库，字段未知；核对后只改适配层 | 需要为每台服务器维护契约测试 |
| D9 | 设备卡片壁纸由被控端经已认证会话按需提供，控制端本地缓存；不要求服务端存储 | 不改服务端即可实现；离线时用上次缓存 | 首次连接前/离线时无壁纸；跨账号不得提前暴露 |
| D10 | 视频默认 H.264（无 B 帧、Annex-B），HEVC 作为双方硬解均支持时的可选协商；硬件不可用自动软编并降级 | 兼容性优先；4K60 必须硬编 | 软编 4K60 不现实，需要明确降级阶梯和 UI 提示 |
| D11 | 被控端关闭显示器时采集**虚拟显示输出**，物理显示器仅做镜像/关闭；不依赖“关掉物理屏后还能抓物理输出” | DXGI 按输出采集，物理屏关闭/移除会导致输出消失或拓扑变化 | 需要签名 IddCx 驱动；镜像时刷新率受物理屏能力限制 |

---

## 3. 分层架构

### 3.1 逻辑分层

```mermaid
flowchart TB
    subgraph L1[UI 层]
        APP[P2PRemote.App<br/>WPF 设备卡片/远控窗口/文件/终端/设置]
        TRAY[Host 托盘与授权提示<br/>由 Agent 或 App 承载]
    end

    subgraph L2[应用编排层]
        SM[SessionManager<br/>控制端/被控端会话状态机]
        DC[DeviceCatalog<br/>设备列表/在线状态/壁纸缓存]
        ST[Settings<br/>分辨率/缩放/编码/虚拟屏策略]
        ADM[AdmissionPolicy<br/>同账号免密/设备码密码/观看权限]
    end

    subgraph L3[能力域]
        RD[RemoteDesktop<br/>视频/输入/显示控制]
        FT[FileTransfer]
        TM[Terminal]
        WP[WallpaperProvider]
    end

    subgraph L4[协议与接入层]
        PR[P2PRemote.Protocol<br/>语义消息/编解码/版本协商]
        SIG[Signaling<br/>Auth TCP 10163 / Rendezvous UDP 3478 / Relay 63187]
        PS[PeerSession<br/>Mux / 信道 QoS / E2E Crypto / PathSelector]
    end

    subgraph L5[传输与媒体内核]
        CORE[native/p2pr-core<br/>共享 UDP Socket / 打洞探测 / ARQ / 中继封装]
        MEDIA[Media<br/>DXGI / MFT / D3D11 / 输入注入]
        SYS[Platform<br/>服务/会话/虚拟屏驱动/ConPTY/文件系统/DPAPI]
    end

    L1 --> L2 --> L3 --> L4 --> L5
    L1 -. 仅 ViewModel 绑定 .-> L2
    SIG --> CORE
    PS --> CORE
    RD --> MEDIA
    RD --> SYS
    TM --> SYS
    FT --> SYS
```

依赖规则：

- UI 只依赖应用编排层的接口与只读模型，不直接引用 `Signaling`、`Transport` 或 P/Invoke。
- `Protocol` 不依赖网络与 UI；只包含 DTO、语义消息、错误码、版本与能力协商规则。
- `Signaling` 只做“服务端 wire ↔ 语义消息”的适配、重连与心跳；不包含会话媒体逻辑。
- `PeerSession` 只依赖 `Protocol` 与 `Transport` 抽象；路径选择、加密、多路复用不感知具体编解码器。
- 媒体/输入/终端/文件通过接口暴露给应用层；`native` 调用只出现在 `Platform`、`Transport.Native`、`Media.Native` 适配器内。

### 3.2 部署与进程视图

```mermaid
flowchart LR
    subgraph Controller[控制端机器]
        APP[P2PRemote.App.exe<br/>用户权限]
        APP --> CAPP[控制端 ClientRuntime<br/>信令/PeerSession/解码/渲染]
    end

    subgraph Host[被控端机器]
        SVC[P2PRemote.Host.exe --service<br/>LocalSystem]
        AGENT[P2PRemote.Host.exe --agent<br/>交互用户会话]
        DRV[P2PRemote IddCx 虚拟显示驱动]
        SVC -->|命名管道 + 帧协议| AGENT
        SVC --> DRV
        AGENT --> DESK[DXGI 抓屏 / MFT 编码 / SendInput / ConPTY / 文件]
    end

    AUTH[(登录服务<br/>8.163.29.60:10163/TCP)]
    RDV[(打洞协调<br/>47.114.87.165:3478/UDP)]
    RELAY[(中继<br/>8.163.29.60:63187/UDP)]

    CAPP --> AUTH
    CAPP --> RDV
    SVC --> AUTH
    SVC --> RDV
    CAPP <-->|直连 UDP| SVC
    CAPP <-->|中继 UDP| RELAY
    RELAY <--> SVC
```

| 进程 | 权限 | 负责 | 不负责 |
|---|---|---|---|
| `P2PRemote.App` | 当前用户 | 控制端登录、设备列表、发起会话、解码渲染、输入采集、文件/终端 UI、设置、壁纸缓存 | 被控端网络监听、SYSTEM 权限操作、虚拟屏驱动 |
| `P2PRemote.Host --service` | LocalSystem | 设备身份与凭据、登录/协调注册与 10s 心跳、UDP 打洞/ARQ/多路复用、会话准入、虚拟屏驱动生命周期、拉起/重启 Agent | DXGI 抓屏、用户文件访问、用户级终端 |
| `P2PRemote.Host --agent` | 交互用户 | DXGI 抓屏、GPU 转换、硬件/软件编码、输入注入、文件读写、ConPTY、壁纸读取、显示模式应用 | 直接对外监听、持有账号 token、网络打洞 |
| `P2PRemote.Host --host-dev` | 当前用户（仅开发/M2c） | 单进程内同时运行 HostRuntime 与 DesktopRuntime，绕过本地 IPC | 不用于正式安装包 |

设计说明：

1. **服务持有网络栈**：设备上线、心跳、NAT 映射与打洞 socket 不随用户会话切换而丢失；Agent 崩溃只影响桌面数据面，服务仍可接受重连并重启 Agent。
2. **Agent 不接触账号 token 和监听端口**：即使被控端用户进程被攻破，也无法直接伪造在线设备或读取设备凭据。服务与 Agent 的命名管道 ACL 仅允许服务 SID 与目标会话用户 SID。
3. **无交互会话时**：服务仍保持设备在线；收到远控请求时返回 `E_NO_ACTIVE_DESKTOP`，不把会话 0 当作桌面采集源。
4. **M2c 先单进程**：`--host-dev` 下 `IDesktopAgent` 使用进程内实现，先验证“M2 编码帧 → 信道 1 → ARQ → 解码渲染”，避免同时引入服务安装、命名管道、驱动签名三个变量；通过后再切到服务/Agent 拆分，接口不变。

### 3.3 本地 IPC（服务 ↔ Agent）

| 项 | 提案 |
|---|---|
| 通道 | 命名管道 `\\.\pipe\P2PRemote.Host.<sessionId>`，双向字节流；ACL 仅服务与目标用户 |
| 帧格式 | `4 字节长度 + 1 字节类型 + 1 字节版本 + payload`；单帧上限 32 MiB，超限按媒体管线错误处理并触发降档/IDR |
| 类型 | `Hello/Ready`、`VideoAccessUnit`、`InputEvent`、`DisplayCommand`、`FileChunk`、`TerminalBytes`、`WallpaperRequest/Response`、`Stats`、`Error` |
| 背压 | 每类通道有界队列；视频队列深度 1~2，满时丢弃过期帧并通知服务；文件/终端按窗口流控 |
| 安全 | Agent 启动时带服务生成的随机 nonce；管道连接后先校验 nonce 与进程会话 ID；不传递 token |
| 生命周期 | 服务用 `WTSQueryUserToken` + `CreateProcessAsUser` 在活动会话启动 Agent；Agent 退出后服务按退避重启；服务停止时先发 `Shutdown` |

> 首版 Agent 只附加 `WinSta0\Default`。安全桌面/锁屏不在范围内。

---

## 4. 会话模型与数据流

### 4.1 信道划分

| 信道 | 语义 | 可靠性 | 说明 |
|---|---|---|---|
| 0 | 控制 | 可靠有序 | 会话握手、能力协商、准入、显示/编码控制、光标形状、壁纸、心跳、统计、IDR 请求 |
| 1 | 视频 | M2c：可靠有序；目标：部分可靠 | **已确认 M2c 使用信道 1**；帧分片、帧丢弃、IDR 恢复见 §8.2~§8.3 |
| 2 | 输入 | 可靠有序 | 鼠标/键盘/滚轮；仅 `Control` 模式建立；带序号防重放/乱序 |
| 3 | 文件 | 可靠有序 | 分块、确认、校验、断点续传；与视频隔离，避免相互队头阻塞 |
| 4 | 终端 | 可靠有序 | ConPTY 原始字节流；窗口流控 |

> 信道 0/2/3/4 的编号与语义是客户端提案；信道 1 为已确认的 M2c 接入点。预留 5~255，未协商不得发送。

### 4.2 视频主链路（M2c 目标）

```mermaid
sequenceDiagram
    participant Host as 被控端 DesktopAgent
    participant Svc as 被控端 HostService
    participant Net as 共享 UDP Socket
    participant App as 控制端 App
    Host->>Host: DXGI 抓屏 BGRA
    Host->>Host: GPU BGRA→NV12
    Host->>Host: MFT 硬编优先 / 软编回退
    Host->>Svc: VideoAccessUnit（Annex-B + 时间戳 + 关键帧标记）
    Svc->>Svc: VideoPacketizer（分片 + 帧头）
    Svc->>Net: 信道 1 帧
    Net-->>App: 直连或中继密文 UDP
    App->>App: ARQ 重组 + 解密 + 去分片
    App->>App: 硬件解码优先 / 软件解码回退
    App->>App: D3D11 NV12→RGB 渲染 + 本地光标叠加
```

关键点：

- 控制端在首帧前通过信道 0 完成能力协商（`session.capabilities` → `session.profile`）：编码格式、profile/level、初始分辨率/刷新率/码率、SPS/PPS、显示器 ID、解码能力。协商失败不得发视频帧。
- 首个视频帧必须是 IDR，且前置 SPS/PPS；后续每个 IDR 前重复参数集或使用已缓存参数集，重连后必须重发。
- 光标不烧进视频：DXGI 提供光标形状与位置，经信道 0 下发形状，控制端本地按最新位置叠加，降低延迟和码率；硬件光标不可得时退回把光标合成进帧。
- 采集端队列深度为 1：编码/网络来不及时优先丢抓屏帧，不积压原始帧；控制端解码落后时丢弃非关键帧，遇到缺口请求 IDR。

### 4.3 输入链路

```mermaid
flowchart LR
    A[App 捕获鼠标/键盘] --> B[坐标归一化/键码采集]
    B --> C[信道 2 可靠有序]
    C --> D[HostService 校验会话/模式]
    D --> E[DesktopAgent InputInjector]
    E --> F[SendInput 扫描码/绝对坐标]
```

- 仅 `SessionMode.Control` 允许建立/发送信道 2；`View` 模式拒绝输入帧。
- 坐标用归一化值 `[0,1] × [0,1]`（线上编码为 `0..65535`）+ 显示器 ID，由被控端映射到虚拟/物理显示器的桌面矩形，避免两端缩放/旋转/DPI 不一致。
- 键盘优先发送扫描码（`KEYEVENTF_SCANCODE`），文本输入作为辅助；修饰键状态随事件携带。首版不支持 Ctrl+Alt+Del 与安全桌面。

### 4.4 文件与终端

- 文件传输走信道 3，控制消息与数据块复用同一可靠有序信道；默认 64 KiB 分块、SHA-256 校验、临时文件 + 原子重命名、断点续传。详见 §6.5。
- 终端走信道 4，Agent 用 ConPTY 启动用户 shell，控制端只收发字节与窗口尺寸；终端进程权限等于 Agent 的交互用户，**不得**以 SYSTEM 运行。详见 §6.6。

### 4.5 会话模式与并发

| 模式 | 视频 | 输入 | 文件/终端 | 说明 |
|---|---|---|---|---|
| `Control` | 是 | 是 | 是 | 默认；被控端可要求授权 |
| `View` | 是 | 否 | 否 | 远程观看；主机 UI 显示观看提示 |

- 首版被控端同时只接受 1 个活动会话；第二个请求返回 `E_SESSION_BUSY`。
- 控制端 App 可同时打开多个会话窗口，但每个会话独立 `PeerSession` 与解码器；资源上限建议 2 个，超出提示关闭。
- 被控端本地用户可随时“断开远控/禁止输入”，由服务经控制信道通知控制端并停止采集。

### 4.6 会话状态机

```mermaid
stateDiagram-v2
    [*] --> Offline
    Offline --> Online: 登录成功 + 协调注册成功
    Online --> Incoming: session.incoming
    Incoming --> Probing: 准入通过/临时接受
    Probing --> Handshaking: 收到对端探测/中继配对
    Probing --> RelayBinding: 打洞超时/失败
    RelayBinding --> Handshaking: 中继配对成功
    Handshaking --> Negotiating: E2E 认证通过
    Negotiating --> Streaming: 能力协商 + 首帧 IDR
    Streaming --> Degraded: 路径心跳丢失/帧缺口
    Degraded --> Streaming: 恢复成功 + IDR
    Degraded --> Offline: 超过重连宽限
    Streaming --> Online: 正常结束
    Incoming --> Online: 拒绝/超时
    RelayBinding --> Online: 中继不可用
```

控制端对应状态：`Idle → Requesting → Punching → (Direct | RelayBinding) → Handshaking → Negotiating → Streaming → Degraded/Reconnecting → Closed`。状态迁移的触发、超时与失败处理见协议文档 §6~§7。

---

## 5. 模块划分与接口契约

### 5.1 工程与职责

| 工程 | 目标框架 | 职责 | 关键依赖 |
|---|---|---|---|
| `P2PRemote.App` | `net10.0-windows`（WPF，WinExe） | 设备卡片、登录、远控窗口、文件/终端面板、设置、托盘 | Client、Protocol、Media facade |
| `P2PRemote.Client` | `net10.0` | SessionManager、DeviceCatalog、AdmissionPolicy、Settings、重连编排 | Protocol、Signaling、Transport、能力域接口 |
| `P2PRemote.Protocol` | `net10.0` | 语义消息 DTO、序列化接口、版本/能力、错误码、通道帧定义 | 无网络/UI 依赖 |
| `P2PRemote.Signaling` | `net10.0` | Auth TCP、Rendezvous UDP、Relay 控制、心跳、wire 适配、重连 | Protocol、Transport 的 UDP 端点 |
| `P2PRemote.Transport` | `net10.0` | `IPeerSession`、Mux、信道 QoS、路径选择、加密适配、Native FFI 封装 | Protocol、`p2pr_core` |
| `P2PRemote.Media` | `net10.0-windows` | 采集/编码/解码/渲染 facade、M2 现有实现适配、视频协商 | Protocol、Platform |
| `P2PRemote.Input` | `net10.0-windows` | 输入采集（控制端）、注入（被控端）、坐标映射 | Protocol、Platform |
| `P2PRemote.FileTransfer` | `net10.0` | 文件协议、分块、校验、续传、冲突策略 | Protocol、Transport 信道 3 |
| `P2PRemote.Terminal` | `net10.0-windows` | ConPTY 会话、窗口流控、终端控制消息 | Protocol、Transport 信道 4 |
| `P2PRemote.Platform` | `net10.0-windows` | Win32/COM 封装、DPAPI、路径、日志、服务/会话、驱动控制 | Windows API |
| `P2PRemote.Host` | `net10.0-windows`（WinExe/Console） | `--service` / `--agent` / `--host-dev` 组合根 | Client、Signaling、Transport、Media、Input、FileTransfer、Terminal、Platform |
| `P2PRemote.Testing` | `net10.0` | 假服务器、故障注入、协议契约测试、内存传输 | Protocol、Signaling、Transport |

### 5.2 核心接口（草案）

```csharp
// 传输与路径：协调信令、打洞、直连/中继数据共用同一本地 UDP 端点
public interface IUdpDatagramEndpoint : IAsyncDisposable
{
    IPEndPoint LocalEndPoint { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken ct);
    ValueTask<UdpDatagram> ReceiveAsync(CancellationToken ct);
}

public interface IPeerTransportFactory
{
    Task<IPeerSession> ConnectAsync(
        PeerConnectContext context,      // sessionId、角色、对端候选端点、relay 信息、超时
        IUdpDatagramEndpoint udp,
        CancellationToken ct);
}

public interface IPeerSession : IAsyncDisposable
{
    string SessionId { get; }
    PathKind Path { get; }               // Direct | Relay
    PeerState State { get; }
    IChannel Control { get; }            // channel 0
    IChannel Video { get; }              // channel 1
    IChannel? Input { get; }             // channel 2，View 模式为 null
    IChannel? File { get; }              // channel 3，View 模式为 null
    IChannel? Terminal { get; }          // channel 4，View 模式为 null
    // 仅用于路径失效后的重连；首版不做会话中直连↔中继热切换
    Task<PathKind> SwitchToRelayAsync(RelayEndpoint relay, CancellationToken ct);
    event Action<PeerState, PeerState> StateChanged;
}

public interface IChannel
{
    ChannelId Id { get; }
    ChannelQos Qos { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct);
    ValueTask<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken ct);
}

// 应用编排
public interface ISessionManager
{
    Task StartHostingAsync(CancellationToken ct);
    Task<RemoteSession> ConnectAsync(ConnectTarget target, SessionMode mode, CancellationToken ct);
    event Action<IncomingSession> Incoming;
}

// 视频：M2 现有管线从这些接口后面接入
public interface IVideoSource
{
    Task<VideoSourceInfo> StartAsync(DisplayTarget target, VideoProfile profile, CancellationToken ct);
    ValueTask<VideoFrame?> TryCaptureAsync(CancellationToken ct);
    Task ApplyProfileAsync(VideoProfile profile, CancellationToken ct);
    event Action<DisplayTopologyChanged> TopologyChanged;
}

public interface IVideoEncoder
{
    Task<EncoderInfo> ConfigureAsync(VideoProfile profile, CancellationToken ct);
    ValueTask<EncodedAccessUnit?> EncodeAsync(VideoFrame frame, bool forceKeyframe, CancellationToken ct);
    Task ForceKeyframeAsync(CancellationToken ct);
}

public interface IVideoDecoder
{
    Task<DecoderInfo> ConfigureAsync(VideoProfile profile, ReadOnlyMemory<byte> extradata, CancellationToken ct);
    ValueTask<DecodedFrame?> DecodeAsync(EncodedAccessUnit unit, CancellationToken ct);
}

// 被控端桌面能力：HostService 通过本地 IPC 代理到 Agent
public interface IDesktopAgent
{
    Task<VideoStartResult> StartVideoAsync(VideoProfile profile, DisplayTarget target, CancellationToken ct);
    ValueTask SendInputAsync(InputEvent evt, CancellationToken ct);
    Task<IReadOnlyList<DisplayInfo>> GetDisplaysAsync(CancellationToken ct);
    Task SetDisplayModeAsync(string displayId, DisplayMode mode, CancellationToken ct);
    Task SetDisplayScaleAsync(string displayId, int dpi, CancellationToken ct);
    Task SetVirtualDisplayAsync(VirtualDisplayRequest request, CancellationToken ct);
    Task SetPhysicalMonitorPowerAsync(string displayId, bool on, CancellationToken ct);
    Task<WallpaperThumbnail?> GetWallpaperAsync(CancellationToken ct);
    IFileTransferServer Files { get; }
    ITerminalServer Terminal { get; }
}

public interface IWallpaperProvider
{
    Task<WallpaperThumbnail?> GetThumbnailAsync(int maxWidth, int maxHeight, CancellationToken ct);
}

public interface ISecretStore
{
    ValueTask<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, SecretScope scope, CancellationToken ct);
    ValueTask<byte[]> UnprotectAsync(ReadOnlyMemory<byte> protectedData, SecretScope scope, CancellationToken ct);
}
```

> 接口是客户端内部契约，不要求与服务端消息一一对应。服务端 wire 绑定由 `Signaling/Wire/V1` 实现；服务端源码入库后，若字段与本文草案不一致，只改该层与 DTO 映射。

### 5.3 准入策略

| 场景 | 控制端凭证 | 被控端校验 | 是否提示用户 | 状态 |
|---|---|---|---|---|
| 同账号免密 | 账号 token / 协调服务下发的准入票据 | 校验账号归属与目标设备一致 | 否 | 流程已确认；校验位置待核对 |
| 跨账号设备码 + 密码 | 9 位设备码 + 设备密码 | 打洞后 E2E 加密信道内校验本地 scrypt 哈希；失败指数退避 | 首版不弹窗，错误次数限流；可配置本地确认 | 密码存储位置待核对 |
| 远程观看 | 同账号或设备码 + 密码 | 同上；会话模式降级为 `View` | 主机 UI 显示观看提示 | 客户端提案 |

安全要求：

- 设备密码绝不发送给协调服务或中继；只在 E2E 加密建立后发送给被控端。被控端只存 scrypt 哈希（DPAPI 机器范围保护），不存明文。
- 同账号免密必须由可信服务端断言或由被控端向登录服务二次校验；不得仅凭控制端自报 `accountId` 放行。具体校验接口待服务端源码入库后核对。
- 失败限流：同一设备码/来源 IP 连续失败按 1s、2s、4s… 退避，上限 60s；日志只记录脱敏标识。

---

## 6. 媒体、显示与输入设计

### 6.1 采集与编码策略

- **采集**：DXGI Desktop Duplication 按输出采集；处理 `DXGI_ERROR_ACCESS_LOST`、超时无新帧、显示器热插拔、分辨率/旋转变化。拓扑变化时重建采集、重协商编码、请求 IDR。
- **色彩**：GPU BGRA→NV12；优先在采集 GPU 上完成转换和编码，避免跨 GPU 拷贝。双显卡笔记本需枚举编码器所在适配器，必要时 CPU 拷贝并记录性能降级。
- **编码**：Media Foundation 硬编优先（H.264，HEVC 可选）；硬编不可用或初始化失败自动回退软编。沿用已踩坑：先设输出类型再设输入类型；异步 MFT 事件用专用后台线程阻塞接收；解码器 `PROVIDES_SAMPLES = 0x1000`；事件计数缓存；`ProcessOutput` 的 `pSample` 传 NULL。
- **码流**：Annex-B；无 B 帧；IDR + P；周期性 IDR 默认 5s，另有按需 IDR（首帧、重连、丢包缺口、分辨率/缩放变化、编码器重启、路径切换）。
- **4K60 降级阶梯**（按编码器能力与实测帧时间自动选择，并在 UI 显示当前档位）：

| 优先级 | 模式 | 前提 |
|---|---|---|
| 1 | 3840×2160@60 H.264 硬编 | 采集 GPU 支持硬编且单帧预算达标 |
| 2 | 3840×2160@30 H.264 硬编 | 4K60 不达标 |
| 3 | 2560×1440@60 H.264 硬编 | 4K 不达标或带宽受限 |
| 4 | 1920×1080@60 H.264 硬编/软编 | 兜底可用档 |
| 5 | 1920×1080@30 H.264 软编 | 无硬编兜底 |

- 软编不承诺 4K60；中继模式按可用带宽限制码率并提示用户，必要时自动降到 1440p60/1080p60。
- 编码器/解码器重启后必须从 IDR 开始；切换 H.264/HEVC 必须重新协商并重置解码器。

### 6.2 解码与渲染

- 控制端硬件解码优先（D3D11 输出纹理），不可用回退软件解码；解码器输出 NV12 直接进 D3D11 像素着色器转 RGB，避免 CPU 回读。
- 视频渲染使用独立 SwapChain 子 HWND；WPF 只承载窗口框架与工具栏。工具栏用独立 owned 窗口覆盖在视频区域上方，规避 WPF `HwndHost` 空域限制。
- 帧节奏：按 PTS 做有限抖动缓冲（最多 1~2 帧）；不做无限追帧。解码落后时丢非关键帧并请求 IDR。
- 光标本地叠加：位置随帧/控制消息更新，形状由信道 0 下发；光标不可得时由采集端合成。
- 高 DPI：App 声明 Per-Monitor V2 DPI 感知；视频区域按物理像素渲染，UI 按 DPI 缩放。

### 6.3 虚拟屏与关闭被控显示器

**目标**：被控端物理显示器关闭或黑屏时，控制端仍看到原桌面、原分辨率/刷新率，输入继续有效。

**实现边界**：

1. 虚拟显示驱动采用 IddCx（Indirect Display Driver），由服务安装/启用，支持至少 3840×2160@60、常见 16:9/16:10 模式和自定义分辨率列表；驱动需 EV 证书签名与 Microsoft 认证，属于独立交付物。
2. 启用“关闭显示器但远控可用”时，显示拓扑采用：**虚拟显示为主显示 + 物理显示克隆（镜像）**。DXGI 采集目标切到虚拟输出；物理屏关闭不影响虚拟输出。若物理屏与虚拟屏无法克隆（刷新率/分辨率/DPI 不兼容），则退化为“虚拟显示为主显示、物理显示扩展或关闭”，此时物理屏可能不显示桌面，但远控画面保持。
3. 关闭物理屏优先用 DDC/CI（VCP 0xD6）或显示器厂商接口；`SC_MONITORPOWER` 仅作为“黑屏”兜底，可能被本地输入唤醒且不保证面板断电。硬件不支持 DDC/CI 时必须在 UI 明确提示“仅黑屏，无法确认物理断电”。
4. 关闭物理屏不能通过“移除显示器”实现，否则会触发拓扑重排、窗口迁移和 DXGI `ACCESS_LOST`。
5. 分辨率/缩放设置作用于虚拟显示：
   - 分辨率：从驱动报告的模式列表选择，经 `SetDisplayConfig`/驱动 IOCTL 应用；应用后重建采集与编码器，重发 SPS/PPS 和 IDR。
   - 缩放：按每显示器 DPI 设置；输入使用归一化坐标，由 Agent 映射到虚拟显示桌面矩形，避免缩放导致点击偏移。
6. 边界与风险：
   - 克隆模式下刷新率受物理屏能力限制；物理屏只有 4K30 时无法同时得到“镜像 + 4K60”，此时优先保证远控 4K60，物理屏扩展/黑屏。
   - 受保护内容（DRM）、安全桌面、HDR 输出不在首版支持范围，可能显示黑帧或色彩异常。
   - 本地用户输入可能唤醒物理屏；是否自动重新关闭由设置决定，默认重新关闭。
   - 驱动安装/升级/卸载需要管理员权限，失败时回退到“仅采集物理显示”，并禁用相关开关。

### 6.4 设备卡片壁纸与 UI

- **壁纸来源**：被控端 Agent 读取当前用户桌面壁纸（`SystemParametersInfo(SPI_GETDESKWALLPAPER)` / `TranscodedWallpaper`），生成最长边 640px 的 JPEG 缩略图，附内容哈希；仅在被控端已绑定账号且控制端已通过准入后，经信道 0 返回。
- **缓存**：控制端按 `deviceId/hash.jpg` 存于 `%LocalAppData%\P2PRemote\wallpapers\`；离线时用最近缓存，无缓存用默认渐变/品牌背景。哈希变化才重新传输。
- **隐私**：跨账号设备在输入正确设备密码前不返回壁纸；同账号设备列表可预取，但不得在日志或未认证服务端请求中携带壁纸内容。
- **UI 结构**（仿 uu 远程的布局与交互节奏，不使用其商标与素材）：
  - 设备卡片：壁纸背景、设备名、在线状态、9 位设备码、最近连接；悬停/按下动效 60fps，列表虚拟化。
  - 连接入口：设备码 + 密码输入、同账号设备一键连接、连接中/打洞中/中继中/认证中状态反馈。
  - 远控窗口：顶部悬浮工具栏（模式、显示器、画质、文件、终端、断开）、底部状态（直连/中继、分辨率、帧率、延迟）。
  - 文件/终端面板：非模态侧栏或独立窗口，不阻塞视频渲染。
  - 设置：分辨率/缩放、编码偏好、虚拟屏、关闭物理屏、文件保存目录、安全策略。
- **服务端依赖**：设备列表/在线状态来自登录或协调服务（待核对）；壁纸不要求服务端存储。若未来要离线展示壁纸缩略图，需要服务端新增存储接口，首版不做。

### 6.5 文件传输

- 控制消息：`offer / accept / reject / chunk / ack / complete / cancel / error`，带 `transferId`、方向（上传/下载）、相对路径、大小、修改时间、SHA-256。
- 分块默认 64 KiB；接收端按窗口（如 32 块）确认；发送端有界队列，不阻塞控制信道。
- 断点续传：重连后按已确认偏移续传；接收端校验偏移与文件标识，不匹配则重新开始。
- 写入策略：写入同目录临时文件，完整校验后原子重命名；冲突默认“重命名”，可选覆盖/跳过；保留扩展属性非首版目标。
- 安全：拒绝 `..`、绝对路径、保留设备名、符号链接/重解析点逃逸；只能访问 Agent 交互用户有权限的路径；磁盘满/权限拒绝返回明确错误；单文件大小与并发数（默认 2）可配置。

### 6.6 远程命令行

- 使用 Windows ConPTY 在 Agent 会话内启动 shell（默认 PowerShell，可配置 cmd/PowerShell 7）；以 Agent 的交互用户身份运行，不以 SYSTEM 运行。
- 信道 4 上传输 `Open / Data / Resize / Close / Exit`；终端字节按 UTF-8 处理，输出有窗口流控，避免 `yes` 类输出打爆内存。
- 首版重连会新建 shell；终端历史与断点恢复不在首版范围。关闭终端必须终止 ConPTY 进程树，避免遗留进程。

### 6.7 输入注入细节

- 鼠标绝对坐标使用 `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_MOVE`，按虚拟桌面归一化到 0~65535；多显示器用 `MOUSEEVENTF_VIRTUALDESK`。旋转/缩放后由 Agent 重新计算目标显示器矩形。
- 鼠标移动在控制端按 60~120Hz 合并，按键/滚轮不合并；信道 2 有序可靠，带序号，重复/过期事件丢弃。
- 键盘使用扫描码，处理扩展键（`KEYEVENTF_EXTENDEDKEY`）与按下/抬起；避免本地按键重复与远端重复叠加。
- 首版不支持 Ctrl+Alt+Del（需 `SendSAS` 与安全桌面权限），不支持 UAC 提权窗口输入；返回/提示不可用。

---

## 7. 仓库目录结构与 .NET 10 构建

### 7.1 目录结构（提案）

```text
P2PRemote/
├─ P2PRemote.sln
├─ global.json
├─ Directory.Build.props
├─ Directory.Packages.props
├─ README.md
├─ LICENSE
├─ docs/
│  └─ architecture/
│     ├─ client-architecture.md
│     └─ protocol-contract.md
├─ src/
│  ├─ P2PRemote.App/                 # WPF 控制端/设置/托盘
│  ├─ P2PRemote.Client/              # 会话编排/设备目录/准入策略
│  ├─ P2PRemote.Protocol/            # 语义消息/帧格式/错误码/版本
│  ├─ P2PRemote.Signaling/           # Auth/Rendezvous/Relay 适配器
│  ├─ P2PRemote.Transport/           # PeerSession/Mux/QoS/PathSelector/FFI
│  ├─ P2PRemote.Media/               # 采集/编解码/渲染 facade（接 M2）
│  ├─ P2PRemote.Input/               # 输入采集/注入/坐标映射
│  ├─ P2PRemote.FileTransfer/
│  ├─ P2PRemote.Terminal/
│  ├─ P2PRemote.Platform/            # Win32/DPAPI/服务/驱动/日志
│  ├─ P2PRemote.Host/                # --service / --agent / --host-dev
│  └─ P2PRemote.Testing/             # 假服务器/故障注入/内存传输
├─ native/
│  ├─ p2pr-core/                     # Rust cdylib：共享 UDP/打洞/ARQ/Mux/Crypto
│  │  ├─ Cargo.toml
│  │  ├─ include/p2pr_core.h
│  │  └─ src/
│  ├─ p2pr-media/                    # 可选：现有 M2 若为 C++/Rust 原生实现则放此
│  └─ virtual-display/               # IddCx 驱动（独立 WDK 工程与签名流水线）
├─ tests/
│  ├─ P2PRemote.Protocol.Tests/
│  ├─ P2PRemote.Transport.Tests/
│  ├─ P2PRemote.Signaling.Tests/
│  └─ P2PRemote.Integration.Tests/
├─ scenarios/                        # 双进程/双机测试脚本与抓包样本
└─ build/
   ├─ publish.ps1
   ├─ install-service.ps1
   └─ driver-signing.md
```

### 7.2 工程引用关系

```text
App ──> Client ──> Protocol
 │        ├──────> Signaling ──> Protocol, Transport（UDP 端点抽象）
 │        ├──────> Transport ──> Protocol, native/p2pr-core (FFI)
 │        └──────> Media/Input/FileTransfer/Terminal (接口)
 └─────> Media (渲染实现), Platform

Host ──> Client, Signaling, Transport, Media, Input, FileTransfer, Terminal, Platform
Testing ──> Protocol, Signaling, Transport (无真实网络)
```

约束：

- `Protocol`、`FileTransfer` 不引用 Windows 专属包，便于单元测试和后续跨平台。
- `Transport` 通过 `IUdpDatagramEndpoint` 抽象 socket，测试用内存端点替换；生产实现由 `p2pr-core` 提供。
- `Media` 对上层暴露 `IVideoSource/IVideoEncoder/IVideoDecoder/IVideoRenderer`；现有 M2 代码放在实现内部，不在接口上暴露 MFT/DXGI 类型。
- `Host` 是唯一包含 `--service/--agent` 组合根与 IPC 序列化的工程。

### 7.3 构建与发布

`global.json`：

```json
{
  "sdk": {
    "version": "10.0.100",
    "rollForward": "latestFeature"
  }
}
```

`Directory.Build.props` 关键项：

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>latest</LangVersion>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <InvariantGlobalization>false</InvariantGlobalization>
  </PropertyGroup>
</Project>
```

Windows 工程单独覆盖为 `net10.0-windows`；WPF 工程加 `<UseWPF>true</UseWPF>`，`App`/`Host` 设置 `<OutputType>WinExe</OutputType>`，`Host` 需要控制台调试时可设置 `OutputType=Exe` 并按模式隐藏窗口。

发布命令（Windows 构建机）：

```powershell
# 托管部分（自包含、非单文件、不裁剪；WPF 与 COM/MFT 需要完整运行时）
dotnet publish src/P2PRemote.App  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishReadyToRun=true
dotnet publish src/P2PRemote.Host -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishReadyToRun=true

# 原生核心
cargo build --release --manifest-path native/p2pr-core/Cargo.toml
```

构建规则：

- 仅 `win-x64` 首版；ARM64 在核心稳定后再加 RID。
- `PublishTrimmed=false`：WPF、COM 互操作、反射绑定不适合裁剪；`PublishSingleFile=false`：避免原生 DLL 与驱动资源解压问题。
- MSBuild 在 `P2PRemote.Transport`/`Host` 中添加目标，将 `p2pr_core.dll` 复制到输出目录；Cargo 不在 `dotnet build` 内隐式执行，CI 显式先构建原生库，避免本地无 Rust 工具链时阻塞托管开发。
- `native/virtual-display` 用 WDK/EWDK 单独构建与签名，不加入日常 `dotnet build`；安装包只打包已签名产物。
- CI 使用 Windows runner；单元测试 `dotnet test`，原生 `cargo test`；集成测试需要双进程/双网卡环境，可 nightly 运行。

发布目录（安装包布局）：

```text
publish/
├─ app/
│  └─ P2PRemote.App.exe + .NET 10 运行时
├─ host/
│  ├─ P2PRemote.Host.exe + .NET 10 运行时
│  └─ p2pr_core.dll
├─ driver/
│  ├─ p2pr_idd.inf
│  └─ p2pr_idd.sys
└─ install/
   ├─ install-service.ps1
   └─ P2PRemote.msi（建议 WiX）
```

服务注册（安装时执行）：

```powershell
sc.exe create P2PRemoteHost binPath= "C:\Program Files\P2PRemote\host\P2PRemote.Host.exe --service" start= auto
sc.exe failure P2PRemoteHost reset= 86400 actions= restart/5000/restart/15000/restart/60000
```

- 安装器负责：复制文件、注册服务、配置恢复策略、安装/启用驱动、创建开始菜单快捷方式、按需配置防火墙（仅出站 UDP/TCP，被控端不监听入站端口）。
- 卸载时先停止服务与 Agent、卸载驱动、保留或清理用户配置需明确选择。
- 自包含部署不依赖机器预装 .NET；但仍依赖 Windows 10 1809+（DXGI/ConPTY）与对应 GPU 驱动。

---

## 8. M2c 接入点与验证

### 8.1 接入点

| 位置 | 现状（本地 M2） | M2c 要做的 | 约束 |
|---|---|---|---|
| 编码输出 | M2 输出 Annex-B 编码帧 | 包装为 `EncodedAccessUnit`（帧数据、PTS、IDR、SPS/PPS、宽高） | 不改编码器内部；先设输出类型再设输入类型等已有规则不变 |
| 发送端 | 无网络出口 | 新增 `VideoPacketizer`，写入 `IPeerSession.Video`（信道 1） | 首个 AU 必须 IDR；分片 ≤1200 字节；参数集随 IDR |
| 会话建立 | 无 | 信道 0 完成 E2E 握手、准入、`session.profile` 协商后再启动采集 | 协商失败不启动编码 |
| 接收端 | M2 解码器直接吃 Annex-B | 新增 `VideoDepacketizer`，按 `frameId` 重组后喂给现有解码器 | 乱序/缺口处理；缺口丢弃到下一个 IDR |
| 渲染 | M2 已有渲染 | 保持现有渲染；加首帧等待与 IDR 后恢复 | 不阻塞 UI 线程 |
| 网络端点 | M1 自建 UDP socket | 与协调信令共用同一 socket，或显式导出绑定端点 | **关键**：映射不一致会导致打洞失败 |
| 日志/统计 | 无 | 每会话输出 fps、码率、编码/解码耗时、RTT、丢包、路径、IDR 次数 | 脱敏，不记录画面内容 |

### 8.2 视频分片格式（草案）

详见 [protocol-contract.md §9.2](./protocol-contract.md#92-视频信道-1-分片)。要点：

- 固定帧头 + Annex-B 分片；`frameId` 单调递增，`flags` 标记 `KEYFRAME / CONFIG / LAST_FRAG`。
- 一个 `EncodedAccessUnit` 可拆多片；同一帧的分片按序发送；M2c 先用信道 1 可靠有序传输，保证重组简单。
- 接收端发现 `frameId` 缺口且尚未到关键帧时，丢弃当前帧并发送 `video.keyframe.request`；不得把残缺帧送进解码器。
- 帧头带 `ptsUs`，用于端到端延迟估算与抖动缓冲；`width/height` 用于解码器重建前校验。

### 8.3 视频 QoS 演进（重要取舍）

- **M2c 先可靠有序**：实现最快、可与现有 ARQ 对齐，适合功能验收。
- **上线前必须评估部分可靠**：可靠有序传输在 1%~5% 丢包时可能因重传造成数百毫秒队头阻塞，表现为画面“停一下再追上”。目标方案：
  - 关键帧/参数集/控制帧可靠重传；P 帧过期后不再重传，直接丢弃并请求 IDR；
  - 每帧带最大等待时间（如 200ms），超时丢弃；
  - 视频发送队列只保留最新帧，不积压旧 P 帧；
  - 解码端维护有限重排窗口，过期帧直接丢。
- 该演进不改变信道编号与上层接口，只改 `ChannelQos` 与 ARQ 调度策略；M2c 验收数据将决定切换阈值。

### 8.4 M2c 验收场景

| 场景 | 配置 | 通过标准 |
|---|---|---|
| 单机回环 | 同机两个进程，经本机 UDP | 1080p30/60 连续 5 分钟无解码错误；首帧为 IDR |
| 局域网直连 | 两台 Windows，同网段 | 1080p60、1440p60 稳定；硬编可用时验证 4K60；记录 p50/p95 延迟与掉帧 |
| 强制中继 | 阻断直连或由协调下发中继 | 与直连功能一致；中继空闲 2 分钟前有保活；带宽受限时按策略降档 |
| 丢包注入 | 1%、5% 丢包（网络模拟或测试端点） | 不崩溃、不花屏累积；IDR 恢复；记录队头阻塞时长，作为部分可靠改造依据 |
| 路径中断/恢复 | 切换网络或断网 5s | 进入 Degraded/Reconnecting；恢复后从 IDR 继续；超时给明确 UI 状态 |
| 编码器切换 | 强制硬编失败 | 自动回退软编并提示档位；解码端重建成功 |
| 显示拓扑变化 | 改分辨率/插拔显示器 | 采集重建、重新协商、IDR，控制端不黑屏挂死 |
| 长稳 | 30~60 分钟 1080p60/4K30 | 无句柄/内存持续增长；无断流；统计可观测 |

### 8.5 现有踩坑清单（M2c 必须保留）

- MFT 编码器必须先设输出类型，再设输入类型。
- 异步 MFT 事件必须用专用后台线程阻塞接收，不能靠 `GetEvent(NO_WAIT)` 轮询，否则会死锁。
- 解码器 `PROVIDES_SAMPLES` 常量是 `0x1000`。
- MFT 事件计数需缓存，避免 `NeedInput` 丢失；`ProcessOutput` 时 `pSample` 传 `NULL`。
- 打洞服务器旧同名服务会占用 UDP 3478；部署/重启前检查端口占用。
- 同一 NAT 内两台设备无法验证真实打洞；必须跨网络测试，并把同 NAT 直连失败视为可接受、由中继兜底。

---

## 9. 风险清单

| 编号 | 风险 | 影响 | 概率 | 缓解/验证 |
|---|---|---|---|---|
| R1 | 服务端协议字段、帧格式、错误码未知；当前无法核对 | 高 | 高 | 防腐适配层 + 契约测试；服务端源码入库后先抓包核对；未核对前不把草案当线上协议 |
| R2 | 登录 TCP 可能无 TLS，token/密码在公网明文 | 高 | 待核对 | 核对 TLS；若无，生产前必须加 TLS 或可信隧道；E2E 只保护对端数据，不能保护登录凭证 |
| R3 | 协调服务与数据面使用不同 UDP socket，NAT 映射不一致导致打洞失败 | 高 | 中 | 单 socket 设计；M2c 先验证 M1 能否共享端点；无法共享则改造 M1 |
| R4 | 视频走可靠 ARQ 在丢包时队头阻塞 | 高 | 高 | M2c 先验证功能，随后切部分可靠/过期丢弃/按需 IDR；以 1%/5% 丢包测试决策 |
| R5 | 4K60 硬编兼容性（GPU 厂商、MFT 异步、双显卡拷贝） | 高 | 中 | 能力探测 + 降级阶梯；按 GPU 建兼容矩阵；硬件不可用明确降档 |
| R6 | 虚拟显示驱动需签名/WHQL，开发与发布周期不可控 | 高 | 高 | 尽早做驱动选型与签名流程；无驱动时回退物理屏并禁用相关功能 |
| R7 | 关闭物理显示器依赖 DDC/CI，部分显示器/接口不支持 | 中 | 高 | 虚拟屏为主 + 物理屏镜像/关闭；DDC/CI 失败时明确提示仅黑屏；不承诺所有硬件断电 |
| R8 | 安全桌面/锁屏/提权窗口无法捕获或注入 | 中 | 高 | 首版明确不支持并返回 `E_NO_ACTIVE_DESKTOP`；后续增加 Winlogon 桌面 Agent 与 SendSAS |
| R9 | 同 NAT hairpinning / 对称 NAT 导致直连失败 | 中 | 高 | 依赖中继兜底；记录直连成功率；可选局域网候选交换需服务端支持（待核对） |
| R10 | 中继带宽承载 4K60 成本高、可能限速 | 中 | 中 | 中继模式码率上限与自动降档；监控带宽；与运维确认中继容量 |
| R11 | 设备凭据/30 天 token 续期机制未知，服务可能离线 | 中 | 中 | 核对 refresh/设备凭据接口；无 refresh 时提前提示重新登录/重新绑定 |
| R12 | 服务与 Agent IPC 增加延迟/故障点；Agent 崩溃 | 中 | 中 | 单进程 `--host-dev` 先行；IPC 有界队列与超时；服务重启 Agent 并请求 IDR |
| R13 | 文件传输路径穿越/符号链接逃逸/权限越界 | 高 | 低 | 规范化路径、拒绝重解析点、仅用户权限、校验哈希、限流 |
| R14 | 终端以过高权限运行 | 高 | 低 | 终端固定运行在 Agent 交互用户；禁止 SYSTEM；关闭时清理进程树 |
| R15 | 壁纸缩略图泄露隐私或离线不可用 | 中 | 中 | 认证后传输、跨账号不暴露、仅本地缓存；无缓存用默认背景 |
| R16 | 仿 uu UI 的商标/素材/许可证风险 | 中 | 中 | 只仿布局与交互，不使用其商标、图标、截图；设计自查 |
| R17 | RustDesk 为 AGPL-3.0，而本仓库为 MIT | 高 | 中 | 引入 RustDesk 代码前做许可证合规评估；AGPL 义务不被 MIT 覆盖；必要时隔离/替换或调整许可 |
| R18 | 当前公网 8.163.29.60:10163 可连但返回空（frpc→frps 隧道中断） | 高 | 已发生 | 先恢复隧道/更换中继网络并验证三台服务器可达，再做 M2c 端到端 |
| R19 | 设备列表/在线状态/同账号准入的服务端接口未知 | 中 | 高 | 服务端源码入库后核对；设备卡片在线状态可先显示“未知/最近在线” |
| R20 | WPF 视频空域与 4K60 渲染性能 | 中 | 中 | 独立 SwapChain 子窗口 + owned 工具栏；尽早做 4K60 实机渲染压测 |

---

## 10. 待核对与实施顺序

### 10.1 阻塞项（必须拿到服务端源码/可抓包环境）

1. 登录/注册 TCP 的帧格式、是否 TLS、登录/设备申领/设备列表/错误码；token 是否可刷新；服务如何保存设备密码。
2. 协调服务的注册/心跳/发起远控/准入/打洞指令/失败转中继消息格式与超时；sessionId 由谁生成；是否支持局域网候选。
3. 中继的绑定、配对、转发头格式、保活与 MTU；会话中直连失效是否可再次申请中继。
4. 同账号免密的校验位置与凭证形式；跨账号设备密码由谁校验、是否存在服务端哈希。
5. 服务端观察到的 UDP 源端口是否必须与数据面一致（决定 M1 socket 改造方式）。

### 10.2 建议实施顺序

1. **协议核对与适配层**：恢复服务器可达；抓包/读源码确认 wire；补齐 `Signaling/Wire/V1` 契约测试。
2. **M2c 单进程闭环**：`--host-dev` + 共享 UDP 端点 + 信道 1 + `VideoPacketizer/Depacketizer`，先局域网/回环。
3. **打洞/中继接入**：协调注册、10s 心跳、打洞、自动中继；跨网络验证直连成功率与中继保活。
4. **服务/Agent 拆分**：服务安装、命名管道、Agent 拉起与崩溃恢复；控制端 WPF 远控窗口。
5. **输入/文件/终端**：信道 2/3/4 与对应 UI；权限与路径安全测试。
6. **虚拟屏/关闭显示器/分辨率缩放**：驱动签名、拓扑切换、4K60 验证；明确硬件边界。
7. **同账号/跨账号准入与设备卡片**：设备列表、壁纸缓存、授权策略、限流与安全审计。
8. **性能与稳定性**：丢包/弱网、长稳、GPU 兼容矩阵、4K60 验收。
