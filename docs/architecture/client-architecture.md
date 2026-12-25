# P2PRemote 客户端架构设计

> 状态：设计草案 v0.3（2026-12-25，新增剪贴板同步与端口映射）
> 适用范围：Windows 客户端（控制端与被控端），.NET 10 自包含部署
> 配套文档：[协议对接契约草案](./protocol-contract.md)

## 0. 依据与标记约定

### 0.1 当前可核对的事实

- 仓库 `main`（提交 `f312565`）只有 [README.md](../../README.md) 与 [LICENSE](../../LICENSE)，没有客户端、服务端、构建脚本或测试代码。
- 服务端三块已完成但源码未入库：登录/注册 `8.163.29.60:10163/TCP`、打洞协调 `47.114.87.165:3478/UDP`、中继兜底 `8.163.29.60:63187/UDP`；纯 Node.js 标准库、零依赖。
- 已确认的认证与在线参数：scrypt 加盐密码哈希、设备 ID 为 9 位数字、token 有效期 30 天、打洞心跳 10 秒、中继空闲 2 分钟清理、打洞失败由协调服务自动下发中继地址。
- 客户端原 M1（ARQ 可靠 UDP）与 M2（DXGI Desktop Duplication → GPU BGRA 转 NV12 → Media Foundation H.264 硬编优先/软编回退 → 解码渲染）代码已于 2026-12-25 丢失，改为在仓库从零重新实现；技术约束不变。原实现仅作设计参考（2560×1600 30.2fps、Annex-B 验证通过），不代表新实现已达标，更不代表 4K60 达标。
- 产品范围：免密同账号设备远程、设备码 + 密码跨账号远程、4K60、虚拟屏、关闭被控显示器但远控画面不变、分辨率/缩放设置、远程控制/观看、远程命令行、文件传输、**剪贴板双向同步（文本/图片，可开关、受权限控制）**、**端口映射（被控端端口映射到控制端本地监听转发）**；**同一局域网内发现设备后优先 LAN 直连，直连不通再回退打洞或中继**；UI 仿 uu 远程，设备卡片背景取被控端桌面壁纸。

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
2. **LAN 优先、直连其次、中继兜底**：同一局域网先通过 UDP 47820 发现并尝试 LAN 直连；失败回退协调打洞（WAN 直连）；再失败由协调服务下发中继地址，自动切换，不要求用户手动选择。
3. **低延迟视频**：DXGI 抓屏、GPU 色彩转换、硬件编码优先、软件回退；控制端硬件解码 + D3D11 渲染；目标 4K60 仅在硬编可用时承诺。
4. **完整远控能力**：远程控制、远程观看、文件传输、远程命令行、虚拟屏、关闭被控显示器、分辨率/缩放设置、剪贴板双向同步、端口映射。
5. **可交付的 Windows 部署**：.NET 10 自包含发布，不依赖目标机器预装运行时；服务开机自启；驱动独立安装与签名。

### 1.2 首版明确不做（边界）

- 音频传输、多控制端协同、移动端、macOS/Linux 被控端、HDR、自动更新。
- 剪贴板同步首版只支持 UTF-8 文本与静态 PNG 图片；不支持文件、HTML/RTF、动图、云剪贴板历史。
- 端口映射首版只支持 TCP；UDP 映射、反向映射（控制端→被控端）、SOCKS/HTTP 代理不在首版；被控端目标默认仅 `127.0.0.1`，非回环目标需主机显式允许。
- **UAC 安全桌面、锁屏/登录界面、Ctrl+Alt+Del**：DXGI Desktop Duplication 在安全桌面上的捕获与注入需要额外的 Winlogon 桌面 Agent 和 `SendSAS` 权限链路。首版不承诺，遇到时返回 `E_NO_ACTIVE_DESKTOP`；进程结构为后续扩展预留。
- 多显示器同时推流：首版一次只采集一个显示输出；支持在会话中切换显示器，切换时重建管线并请求 IDR。
- 多用户/RDP 会话、远程登录与用户切换：首版只附加活动控制台会话，不处理多会话桌面隔离。
- 直连与中继的会话中无缝热切换：首版在路径失效时重连；中继建立后不在同一会话内探测升级回直连。
- LAN 发现的跨 VLAN/跨子网、IPv6 link-local、mDNS/DNS-SD：首版只支持 IPv4 同一广播/组播域；Public 网络默认关闭 LAN 监听与应答。

### 1.3 非功能目标（目标值，需实测校准）

| 指标 | 目标 |
|---|---|
| 4K60 硬编单帧预算 | 抓屏 + BGRA→NV12 + 编码 ≤ 16.7ms（p95） |
| 端到端延迟 p95 | LAN 直连 ≤ 50ms；局域网内 WAN 直连 ≤ 120ms；公网直连 ≤ 200ms；中继 ≤ 250ms |
| LAN 建链预算 | 首次发现 + 直连 ≤ 2.0s；有缓存端点 ≤ 1.2s；失败后自动回退打洞/中继 |
| 视频卡顿恢复 | 检测到帧缺口或路径切换后 1 个 IDR 周期内恢复，不黑屏挂死 |
| 控制信令可用性 | 登录/协调连接断开后自动重连；服务常驻时设备在线状态自动恢复 |
| 安全 | 对端媒体/输入/文件/终端端到端加密；中继只见密文；token 不落明文日志 |

---

## 2. 关键架构决策

| 编号 | 决策 | 理由 | 代价/风险 |
|---|---|---|---|
| D1 | UI 采用 **WPF + MVVM**；视频用独立 D3D11 SwapChain 子窗口（`HwndHost`），工具栏用独立 owned 窗口避免 WPF 空域问题 | .NET 10 成熟、自包含简单、自定义动效和卡片成本低；视频不经过 WPF 合成 | 需处理 WPF 与子 HWND 的焦点/缩放；不引入 WinUI 3 的运行时与打包复杂度 |
| D2 | 进程拆分为 `P2PRemote.App`（控制端 UI）与 `P2PRemote.Host`（`--service` / `--agent` 两种模式）；M2c 阶段可 `--host-dev` 单进程 | 服务常驻保证在线、持有设备凭据与虚拟屏控制；桌面 Agent 在交互会话内做采集/注入；权限边界清晰 | 服务与 Agent 间增加本地 IPC；首版需处理 Agent 崩溃重启 |
| D3 | 高性能数据面从零重建于 `native/p2pr-core`（Rust，基于 RustDesk 改造）；M1/M2 按本文接口重新实现，不再存在待适配的本地旧代码 | 原实现已丢失；从开始就统一 socket、ARQ、加密与 LAN 发现，避免二次改造 | 重建周期与回归风险；原实现经验（MFT/ARQ 踩坑）作为设计约束保留 |
| D4 | 每个运行时只使用**一个本地 UDP socket**，同时承载 LAN 发现（UDP 47820）、协调信令、打洞探测、LAN/WAN 直连与中继数据；首选绑定 `0.0.0.0:47820`，失败回退临时端口 | 协调服务观察到的公网映射必须与对端探测/数据一致；LAN 发现与数据同端口，发现后可直接发 `lan.connect` | 端口冲突/防火墙/Public 网络暴露；回退临时端口时被控端 LAN 发现应答不可用，但 WAN 不受影响 |
| D5 | 直连与中继共用同一套 ARQ/多路复用/加密层；中继只是无状态转发器 | 路径切换不改会话层；中继零知识 | 中继带宽成为 4K60 的容量风险 |
| D6 | 信道 0/1/2/3/4/5/6 固定语义：0 控制、1 视频、2 输入、3 文件、4 终端、5 剪贴板、6 端口映射；控制/输入/文件/终端/剪贴板/端口映射可靠有序；**视频目标为部分可靠**，M2c 先用可靠 ARQ 验证 | 复用同一 Mux/ARQ/加密框架，不新增 socket；大载荷与流式数据独立信道，避免阻塞控制与视频 | 需要视频分片、丢弃过期帧、IDR 恢复机制；信道 5/6 需各自流控与限流 |
| D7 | 对端端到端加密与身份认证独立于服务端；中继只看到密文 | 服务端可能无 TLS/DTLS，且中继不应可信 | 设备公钥分发依赖服务端字段或 TOFU，待核对 |
| D8 | 服务端 wire 格式不进入业务层；`Signaling/Wire/V1` 做防腐适配 | 服务端源码未入库，字段未知；核对后只改适配层 | 需要为每台服务器维护契约测试 |
| D9 | 设备卡片壁纸由被控端经已认证会话按需提供，控制端本地缓存；不要求服务端存储 | 不改服务端即可实现；离线时用上次缓存 | 首次连接前/离线时无壁纸；跨账号不得提前暴露 |
| D10 | 视频默认 H.264（无 B 帧、Annex-B），HEVC 作为双方硬解均支持时的可选协商；硬件不可用自动软编并降级 | 兼容性优先；4K60 必须硬编 | 软编 4K60 不现实，需要明确降级阶梯和 UI 提示 |
| D11 | 被控端关闭显示器时采集**虚拟显示输出**，物理显示器仅做镜像/关闭；不依赖“关掉物理屏后还能抓物理输出” | DXGI 按输出采集，物理屏关闭/移除会导致输出消失或拓扑变化 | 需要签名 IddCx 驱动；镜像时刷新率受物理屏能力限制 |
| D12 | **LAN 直连优先于 WAN 打洞与中继**：UDP 47820 定向发现 + 签名应答 + 设备身份校验后，发 `lan.connect` 建链；LAN 不降低认证/加密标准 | 同网段免打洞、低延迟、可脱离协调服务；必须防止 LAN 上冒充被控端骗取 token/密码 | 发现报文为明文元数据；设备公钥分发/TOFU 依赖服务端或首次 WAN 连接；Public 网络/端口冲突需降级 |
| D13 | **剪贴板走信道 5**：文本统一 UTF-8、图片统一 PNG；`clipboardId + SHA-256 + 来源设备` 去重，本地监听抑制回环；受主机策略/方向/内容类型控制，敏感内容默认不自动发送 | 大载荷不阻塞控制信道；标准化格式避免两端 DIB 差异；哈希与抑制机制防回声风暴；权限与敏感内容默认保守 | 8 MiB 图片会占用带宽；并发复制最后到达者覆盖；密码/密钥误判与漏判需用户可感知 |
| D14 | **端口映射走信道 6 + 流复用**：控制端本地监听（默认 `127.0.0.1`），被控端 Agent 以交互用户连接目标（默认 `127.0.0.1:remotePort`）；主机默认 `Ask` 审批，支持多映射、启停、限额与访问控制 | 复用 Mux/ARQ/E2E，不新增传输；默认回环 + 主机审批避免成为开放代理；Agent 用户权限避免 SYSTEM 越权 | 共享信道存在跨流队头阻塞；本地监听配置不当会暴露服务；目标连接失败需明确提示 |

---

## 3. 分层架构

### 3.1 逻辑分层

```mermaid
flowchart TB
    subgraph L1[UI 层]
        APP[P2PRemote.App<br/>WPF 设备卡片/远控窗口/文件/终端/剪贴板/端口映射/设置]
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
        CB[ClipboardSync<br/>文本/图片/权限/敏感检测]
        PM[PortMapping<br/>映射表/本地监听/流复用]
        WP[WallpaperProvider]
    end

    subgraph L4[协议与接入层]
        PR[P2PRemote.Protocol<br/>语义消息/编解码/版本协商]
        SIG[Signaling<br/>Auth TCP 10163 / Rendezvous UDP 3478 / Relay 63187]
        LAN[LAN Discovery<br/>UDP 47820 查询/应答/身份校验]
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
    LAN --> CORE
    PS --> CORE
    RD --> MEDIA
    RD --> SYS
    TM --> SYS
    FT --> SYS
    CB --> SYS
    PM --> SYS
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
        AGENT --> DESK[DXGI 抓屏 / MFT 编码 / SendInput / ConPTY / 文件 / 剪贴板 / 目标端口连接]
    end

    AUTH[(登录服务<br/>8.163.29.60:10163/TCP)]
    RDV[(打洞协调<br/>47.114.87.165:3478/UDP)]
    RELAY[(中继<br/>8.163.29.60:63187/UDP)]

    CAPP --> AUTH
    CAPP --> RDV
    SVC --> AUTH
    SVC --> RDV
    CAPP <-->|LAN 发现 + 直连 UDP（首选 47820）| SVC
    CAPP <-->|WAN 直连 UDP（打洞）| SVC
    CAPP <-->|中继 UDP| RELAY
    RELAY <--> SVC
```

| 进程 | 权限 | 负责 | 不负责 |
|---|---|---|---|
| `P2PRemote.App` | 当前用户 | 控制端登录、设备列表、发起会话、LAN 发现查询、解码渲染、输入采集、文件/终端/剪贴板 UI、端口映射本地监听与映射表、设置、壁纸缓存 | 被控端网络监听、SYSTEM 权限操作、虚拟屏驱动 |
| `P2PRemote.Host --service` | LocalSystem | 设备身份与凭据、登录/协调注册与 10s 心跳、UDP 47820 LAN 发现应答、LAN 直连准入、WAN 打洞/ARQ/多路复用、会话准入、剪贴板/端口映射权限策略、虚拟屏驱动生命周期、拉起/重启 Agent | DXGI 抓屏、用户文件访问、用户级终端、用户剪贴板读写、目标端口连接 |
| `P2PRemote.Host --agent` | 交互用户 | DXGI 抓屏、GPU 转换、硬件/软件编码、输入注入、文件读写、ConPTY、壁纸读取、显示模式应用、剪贴板读写、端口映射目标连接 | 直接对外监听、持有账号 token、网络打洞、端口映射本地监听 |
| `P2PRemote.Host --host-dev` | 当前用户（仅开发/M2c） | 单进程内同时运行 HostRuntime 与 DesktopRuntime，绕过本地 IPC | 不用于正式安装包 |

设计说明：

1. **服务持有网络栈**：设备上线、心跳、NAT 映射与打洞 socket 不随用户会话切换而丢失；Agent 崩溃只影响桌面数据面，服务仍可接受重连并重启 Agent。
2. **Agent 不接触账号 token 和监听端口**：即使被控端用户进程被攻破，也无法直接伪造在线设备或读取设备凭据。服务与 Agent 的命名管道 ACL 仅允许服务 SID 与目标会话用户 SID。
3. **无交互会话时**：服务仍保持设备在线；收到远控请求时返回 `E_NO_ACTIVE_DESKTOP`，不把会话 0 当作桌面采集源。
4. **M2c 先单进程**：`--host-dev` 下 `IDesktopAgent` 使用进程内实现，先验证“M2 编码帧 → 信道 1 → ARQ → 解码渲染”，避免同时引入服务安装、命名管道、驱动签名三个变量；通过后再切到服务/Agent 拆分，接口不变。
5. **LAN 发现由服务/控制端各自处理**：被控端 HostService 监听并应答 UDP 47820，Agent 不监听端口、不接触 LAN 发现报文；LAN 直连的准入仍在 HostService 完成，认证通过后才通知 Agent 启动采集。Public 网络默认不应答。
6. **剪贴板与端口映射都在用户上下文执行**：被控端剪贴板读写、端口映射目标 TCP 连接由 Agent 以交互用户身份执行，HostService 只做策略/权限与信道转发；控制端剪贴板与本地监听在 App 用户进程内完成。Agent 不对外监听，端口映射的监听只在控制端本地。

### 3.3 本地 IPC（服务 ↔ Agent）

| 项 | 提案 |
|---|---|
| 通道 | 命名管道 `\\.\pipe\P2PRemote.Host.<sessionId>`，双向字节流；ACL 仅服务与目标用户 |
| 帧格式 | `4 字节长度 + 1 字节类型 + 1 字节版本 + payload`；单帧上限 32 MiB，超限按媒体管线错误处理并触发降档/IDR |
| 类型 | `Hello/Ready`、`VideoAccessUnit`、`InputEvent`、`DisplayCommand`、`FileChunk`、`TerminalBytes`、`ClipboardFrame`、`PortMapFrame`、`WallpaperRequest/Response`、`Stats`、`Error` |
| 背压 | 每类通道有界队列；视频队列深度 1~2，满时丢弃过期帧并通知服务；文件/终端按窗口流控 |
| 安全 | Agent 启动时带服务生成的随机 nonce；管道连接后先校验 nonce 与进程会话 ID；不传递 token |
| 生命周期 | 服务用 `WTSQueryUserToken` + `CreateProcessAsUser` 在活动会话启动 Agent；Agent 退出后服务按退避重启；服务停止时先发 `Shutdown` |

> 首版 Agent 只附加 `WinSta0\Default`。安全桌面/锁屏不在范围内。

---

## 4. 会话模型与数据流

### 4.1 信道划分

| 信道 | 语义 | 可靠性 | 说明 |
|---|---|---|---|
| 0 | 控制 | 可靠有序 | 会话握手、能力协商、准入、显示/编码控制、光标形状、壁纸、心跳、统计、IDR 请求、剪贴板/端口映射控制消息 |
| 1 | 视频 | M2c：可靠有序；目标：部分可靠 | **已确认 M2c 使用信道 1**；帧分片、帧丢弃、IDR 恢复见 §8.2~§8.3 |
| 2 | 输入 | 可靠有序 | 鼠标/键盘/滚轮；仅 `Control` 模式建立；带序号防重放/乱序 |
| 3 | 文件 | 可靠有序 | 分块、确认、校验、断点续传；与视频隔离，避免相互队头阻塞 |
| 4 | 终端 | 可靠有序 | ConPTY 原始字节流；窗口流控 |
| 5 | 剪贴板 | 可靠有序 | 文本/PNG 图片分片、去重哈希、敏感标记；受权限控制；与视频/控制隔离，见 §4.8 |
| 6 | 端口映射 | 可靠有序 | 多流复用（`mappingId + streamId`）、Open/Data/Fin/Rst/WindowUpdate；窗口流控，见 §4.9 |

> 信道 0/2/3/4/5/6 的编号与语义是客户端提案；信道 1 为已确认的 M2c 接入点。预留 7~255，未协商不得发送。
> 信道 5/6 复用现有 Mux/ARQ/E2E 框架，不新增 socket 或传输；大载荷与流式数据独立于控制/视频信道，避免相互阻塞。
> LAN 发现报文不是 mux 信道：它在同一 UDP socket 上以明文发现帧传输（UDP 47820，见 §4.7 与协议文档 §9.6），认证后的会话数据仍走信道 0~6。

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
    Net-->>App: LAN/WAN 直连或中继密文 UDP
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
- `View` 模式不建立信道 2/3/4/5/6；剪贴板与端口映射仅 `Control` 模式且双方策略允许时可用。
- 控制端 App 可同时打开多个会话窗口，但每个会话独立 `PeerSession` 与解码器；资源上限建议 2 个，超出提示关闭。
- 被控端本地用户可随时“断开远控/禁止输入”，由服务经控制信道通知控制端并停止采集。

### 4.6 会话状态机

```mermaid
stateDiagram-v2
    [*] --> Offline
    Offline --> Online: 登录成功 + 协调注册成功
    Online --> Incoming: session.incoming（WAN）
    Online --> LanIncoming: lan.connect（LAN 发现/缓存端点）
    LanIncoming --> Handshaking: LAN 身份校验/临时接受
    LanIncoming --> Online: 拒绝/超时/策略不允许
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

控制端对应状态：`Idle → LanDiscovering → LanProbing → Handshaking → Negotiating → Streaming`；LAN 不可用/失败时进入 `Requesting → Punching → (Direct | RelayBinding) → Handshaking`；之后 `Degraded/Reconnecting → Closed`。状态迁移的触发、超时与失败处理见 §4.7 与协议文档 §5~§6。

### 4.7 局域网发现与 LAN 直连（新增）

#### 4.7.1 路径优先级与判定

路径优先级固定为：

```text
LAN Direct（同网段 UDP 直连） > WAN Direct（协调打洞直连） > Relay（中继）
```

判定顺序：

1. 若存在未过期的 LAN 端点缓存（`deviceId + 设备身份指纹`，TTL 默认 10 分钟），直接向缓存端点发 `lan.connect`，不重复广播。
2. 否则在 Private/Domain 网络发起定向 `lan.query`；收到合法 `lan.reply` 且**设备身份校验通过**后，向应答来源的 `dataPort` 发 `lan.connect`。
3. LAN 发现/建链失败（无应答、超时、端口不可用、主机禁用 LAN、身份未验证）→ 自动回退现有 WAN 流程：`session.request → punch.start → relay.fallback`。
4. LAN 建链后若准入被拒（密码错误、账号无权限、忙、无活动桌面），**停止并报错，不再回退**；只有“路径不可用/身份未验证”才回退 WAN。
5. LAN 直连不依赖协调服务分配 `sessionId`：由控制端生成 128-bit 随机 `sessionId`，被控端将其视为 provisional LAN 会话并执行与 WAN 相同的 E2E 认证与准入。

| 阶段 | 默认超时/参数 | 失败动作 |
|---|---|---|
| LAN 端点缓存 TTL | 10 分钟；网络变化立即失效 | 重新发现或走 WAN |
| `lan.query` 发送 | t=0、250ms、500ms，共 3 次 | 800ms 内无合法应答 → WAN |
| LAN 直连探测（`lan.connect` → `peer.hello.ack`） | 1200ms，重试间隔 200ms | 超时 → 作废缓存 → WAN |
| LAN 准入（同账号服务端复核/密码校验） | 最长 5s（不计入路径超时） | 拒绝/超时 → 报错，不回退 |
| LAN 首次建链总预算 | 发现 800ms + 探测 1200ms ≤ 2.0s | 回退 WAN |
| 缓存命中建链预算 | 探测 ≤ 1.2s | 回退 WAN |
| WAN 打洞 | 服从协调 `deadlineMs`（客户端默认 4s） | 自动转中继 |
| LAN 会话被放弃 | 控制端发 `session.stop`；被控端 provisional 超时 3s | 释放资源 |

> 首版不做 LAN 与 WAN 并行竞速（避免被控端同时收到两路会话）；首次连接最多增加 2.0s LAN 优先窗口，重复连接命中缓存后 ≤1.2s。用户可在设置中关闭“LAN 优先”。
> `lan.connect` 超时重试必须复用同一 `sessionId`/`nonce`；被控端按 `sessionId` 去重，重复包返回同一 `peer.hello.ack`，不得为每次重试新建 provisional 会话。

#### 4.7.2 发现机制：端口、广播/组播与报文

| 项 | 提案 |
|---|---|
| 端口 | `47820/UDP`（首选固定端口，发现与数据共用；可配置 `LanPort`） |
| 广播 | `255.255.255.255:47820` + 每个 Private/Domain 接口的定向子网广播（如 `192.168.1.255:47820`）；需 `SO_BROADCAST` |
| 组播 | `239.255.42.99:47820`，TTL=1，仅本链路；在每个 Private/Domain IPv4 接口加入组；广播与组播同时发，任一到达即可 |
| 发现方式 | **定向查询**：控制端已知目标 `deviceId`（同账号设备列表或用户输入的 9 位设备码），发 `lan.query{targetDeviceId}`；被控端仅在目标匹配、策略允许、网络为 Private/Domain 时单播 `lan.reply` |
| 不做的 | 首版不发送被动 `announce`、不枚举/列出局域网设备、不支持 mDNS/DNS-SD、不支持 IPv6 link-local 与跨 VLAN；Wi-Fi AP 隔离/交换机抑制广播时发现失败，回退 WAN |
| 报文 | 见协议文档 §9.6：查询 35 字节；应答 143 字节，含 `identityPubKey` 与 Ed25519 签名；应答必须回显 `nonce` 并带 `hostNonce` |
| 防放大/限流 | 查询 35B → 应答 143B；被控端每来源 IP 最多 20 次/秒、每设备最多 5 次/秒；目标不匹配静默丢弃 |
| 网络配置 | 仅 Private/Domain 网络应答；Public 网络默认不监听不应答；安装器仅在“专用网络”放行入站 UDP 47820 |

`lan.query` 只包含：魔数、版本、类型、flags、查询 `nonce`、目标 `deviceId`、时间戳、发送方 `dataPort`。`lan.reply` 额外包含：`hostNonce`、能力位、设备 Ed25519 公钥、签名。**发现报文不包含账号、token、设备名、壁纸、设备密码或任何会话数据。**

#### 4.7.3 与「单一 UDP socket」的关系

- **默认只有一个 socket**：每个运行时由 `p2pr-core` 创建并持有一个 UDP socket，首选绑定 `0.0.0.0:47820`，同时用于：
  - LAN 发现（广播/组播/单播应答）；
  - 协调服务注册/心跳（`47.114.87.165:3478`）；
  - 打洞探测；
  - LAN 直连、WAN 直连、中继数据。
- **映射一致性**：协调服务观察到的公网映射与对端打洞/数据使用同一本地端口（47820 或回退的临时端口），不会出现“心跳一个端口、打洞另一个端口”的映射错位。
- **收包分流**：socket 单读者（`p2pr-core` UDP demux）先看魔数：`P2PL` 为明文 LAN 发现帧，交给 `P2PRemote.Discovery`；其余为对端加密报文，按远端端点/`sessionId` 交给 ARQ 与会话层。发现帧绝不进入 ARQ，明文数据帧绝不进入发现解析。
- **回退临时端口**：若 47820 被占用，数据 socket 绑定临时端口，WAN 流程不受影响；此时被控端无法接收广播查询，**LAN 发现应答禁用**（仍可接受控制端主动发来的 `lan.connect`，若控制端通过缓存/其他方式知道端点）；控制端仍可从临时端口向 `255.255.255.255:47820` 查询，命中绑定 47820 的被控端后单播建链。若双方都只能绑定临时端口，LAN 发现不可用，直接走 WAN。
- **不引入第二个 socket 作为默认**：若未来确需独立发现端口，只允许“发现专用 socket”，绝不能用于协调/打洞/数据，且必须把数据端点写入 `lan.reply.dataPort`；首版不实现。
- **同机测试**：同一台机器上 App 与 Host 同时绑定 47820 会冲突；测试时用 `--lan-port` 给一侧指定不同端口，或关闭一侧 LAN 发现。不要默认启用 `SO_REUSEADDR` 造成收包不确定性。
- **多网卡/多接口**：按接口枚举 Private/Domain IPv4 地址，在每个接口发送查询；用 `IP_PKTINFO` 从收到查询的接口回复，避免 VPN/双网卡路由导致源地址不一致。跳过 Public、VPN、Loopback 接口。

#### 4.7.4 局域网鉴权、加密与防蹭连

**原则：局域网不可信，LAN 直连不降低认证与加密标准。**

1. **设备身份**：安装时生成 Ed25519 长期密钥；公钥随 `device.claim` 注册（服务端是否支持待核对）。`lan.reply` 带设备公钥与签名，控制端必须校验：
   - 服务端设备列表/协调服务提供了目标设备公钥：必须匹配；
   - 无服务端公钥但有历史可信缓存（TOFU）：必须匹配缓存；
   - 既无服务端公钥也无缓存：**不得向 LAN 对端发送 token 或设备密码**，回退 WAN 打洞流程（由协调/账号路径完成首次信任，成功后缓存主机公钥作为 TOFU）；可选“显示 6 位指纹让用户确认”作为后续增强，首版默认不启用；
   - 公钥与已知值不匹配：终止并告警“设备身份校验失败”，不得静默回退。
2. **会话密钥**：`lan.connect` 与 `peer.hello.ack` 交换 X25519 临时公钥并签名绑定 `sessionId + 双方 deviceId + nonce + timestamp`；HKDF 派生双向密钥，后续报文 AEAD 加密、序号防重放，与 WAN 完全相同。`peer.auth`（账号 token/票据或设备码+密码）只允许在 E2E 加密信道内发送。
3. **被控端准入**：LAN 连接与 WAN 使用同一 `AdmissionPolicy`：
   - 同账号：校验协调服务票据，或由被控端向登录服务复核控制端 token 与设备归属（待核对）；不能仅凭 LAN 来源放行；
   - 跨账号：校验本地 scrypt 设备密码哈希，恒定时间比较；失败按 1s、2s、4s…退避；
   - 首版 LAN 仍单会话；LAN 会话占用活动会话名额，忙时返回 `E_SESSION_BUSY`。
4. **防蹭连**：
   - 被控端策略 `LanDiscoveryMode`：`Off` / `SameAccountOnly` / `SameAccountAndDeviceCode`；Private/Domain 默认 `SameAccountAndDeviceCode`，Public 默认 `Off`；用户可在设置中关闭。
   - `lan.query` 不创建任何会话状态；`lan.connect` 才创建 provisional 会话；provisional 并发上限 3、每分钟最多 10 次，未认证不启动采集/不建输入、文件、终端信道。
   - 主机本地用户可随时断开 LAN 远控/禁止输入；UI 显示“局域网直连”状态。
5. **明文风险**：
   - 发现查询/应答是明文 UDP：局域网内可见“某设备在找某 9 位设备码、某设备在线及其身份公钥”；设备码不是秘密，但会暴露在线状态。首版不包含敏感字段，且 Public 网络禁用。
   - 应答有签名但**不加密**；签名只证明“持有某私钥”，不能单独证明“是该设备”，必须结合服务端公钥/可信缓存校验（见第 1 点）。
   - 认证后的媒体/输入/文件/终端全部 E2E 加密，不因同局域网而改用明文；中继/协调仍不可见明文。
   - 登录 token/设备凭据本身仍受服务端链路是否 TLS 的约束（见风险 R2），LAN 直连不解决该问题。

#### 4.7.5 新增/复用消息与信道

| 类型 | 名称 | 方向/载体 | 说明 |
|---|---|---|---|
| 新增 | `lan.query` | C → LAN 广播/组播，UDP 47820 | 定向发现目标设备；35B 明文；非 mux 信道 |
| 新增 | `lan.reply` | H → C 单播，UDP 47820 | 目标匹配且策略允许时返回；含公钥与签名；143B |
| 新增 | `lan.connect` | C → H 单播，UDP 47820 | LAN 版 `peer.hello`：控制端生成 `sessionId`，携带临时公钥、nonce、身份签名、authMode |
| 复用 | `peer.hello.ack` | H → C | 接受/拒绝 LAN 会话；拒绝带 `E_LAN_DISABLED` / `E_SESSION_BUSY` / `E_VERSION_UNSUPPORTED` 等 |
| 复用 | `peer.auth` / `peer.auth.result` | 双向 | 同账号 token/票据或设备码+密码；只在 E2E 加密后 |
| 复用 | `session.capabilities` / `session.profile` / `session.start` | 双向 | 能力协商与启动；`SessionProfile` 可带 `path=lan` |
| 复用 | `session.stop` | 双向 | 放弃 LAN 尝试/正常结束，释放被控端 provisional 会话 |
| 复用 | 信道 0~6 | LAN/WAN 相同 | **不新增媒体信道**；LAN 与 WAN 共用同一套 Mux/ARQ/加密/信道语义 |
| 复用 | WAN 消息 | 回退时 | `session.request → punch.start → relay.fallback` 原样复用，服务端无需感知 LAN 发现 |

新增语义错误码：`E_LAN_DISABLED`、`E_LAN_UNREACHABLE`、`E_LAN_IDENTITY_UNVERIFIED`、`E_LAN_IDENTITY_MISMATCH`、`E_LAN_PORT_UNAVAILABLE`。其中 `E_LAN_DISABLED` / `E_LAN_UNREACHABLE` / `E_LAN_IDENTITY_UNVERIFIED` 触发 WAN 回退；`E_LAN_IDENTITY_MISMATCH` 终止并告警；`E_LAN_PORT_UNAVAILABLE` 仅记录并走 WAN。

#### 4.7.6 LAN 失败与回退

| 情况 | 处理 |
|---|---|
| 无 `lan.reply`（800ms） | 结束 LAN 发现，进入 WAN `session.request` |
| 收到应答但设备公钥无法验证 | 不发送 `peer.auth` 凭据（token/密码）；回退 WAN |
| 设备公钥与已知值不匹配 | 终止，提示身份校验失败；不回退、不发送凭据 |
| `lan.connect`/`peer.hello.ack` 超时（1200ms） | 作废缓存端点，回退 WAN |
| 被控端返回 `E_LAN_DISABLED` | 回退 WAN（若 WAN 也禁用则报错） |
| 被控端返回 `E_SESSION_BUSY` / `E_PASSWORD_INVALID` / `E_SESSION_DENIED` | 停止并提示，不回退 |
| 同账号服务端复核超时（5s） | 提示认证超时；不回退（WAN 同样依赖登录服务） |
| 47820 绑定失败 | 数据 socket 用临时端口；被控端 LAN 应答禁用；控制端仍可尝试查询；否则 WAN |
| WAN 打洞失败/超时 | 继续既有流程：协调下发中继地址，自动转中继 |
| LAN 建链成功后路径中断 | 按 §4.6 进入 Degraded；首版不热切 WAN，按重连策略重新选路（可先 LAN 再 WAN） |

### 4.8 剪贴板同步（新增）

#### 4.8.1 目标与权限模型

- 双向同步：控制端本地复制 → 被控端剪贴板；被控端本地复制 → 控制端剪贴板。
- 支持内容：UTF-8 文本、静态 PNG 图片；不支持文件列表、HTML/RTF、动图、云剪贴板历史。
- 复用现有 Mux/ARQ/E2E：**数据走信道 5**，控制/权限消息走信道 0；不新增 socket 或传输。
- 主机策略 `ClipboardPolicy`：`Off` / `Ask` / `Allow`，按方向（`hostToController`、`controllerToHost`）与内容类型（文本/图片）控制；`sensitiveAllowed` 默认 `false`。
  - 同账号默认 `Allow`（文本+图片，敏感内容仍默认拦截）；跨账号默认 `Ask`（首次同步/首次请求时主机弹窗，允许一次/本次会话/拒绝）。
  - 主机本地用户可随时在托盘/会话窗口撤销；撤销后发送 `clipboard.state`，控制端立即停止发送并忽略在途数据。
- 控制端本地开关：关闭后不再发送本地复制、不再应用远端内容，并向主机发 `clipboard.set{enabled=false}`；控制端不能覆盖主机策略。
- 能力协商：双方 `session.capabilities` 必须包含 `clipboard` 与格式/上限，`session.profile` 确认最终启用方向与上限；任一方不支持或策略为 `Off` 则不建立剪贴板同步。

#### 4.8.2 数据格式与上限

信道 5 使用二进制 `ClipboardFrame`（详见协议文档 §9.8）：

| 字段 | 说明 |
|---|---|
| `version/type/flags/contentType` | 版本；类型 `1=Text, 2=Image, 3=Clear`；`flags.bit0=SENSITIVE`；`contentType` `1=UTF-8 text, 2=PNG` |
| `clipboardId` | 16 字节 UUID，每次本地复制变化生成；用于去重/重组 |
| `sourceDeviceId` | 9 字节 ASCII 设备码，标识来源，防止回送来源 |
| `chunkIndex/chunkCount` | 分片序号/总数，从 0 开始 |
| `totalLength` | 完整内容字节数（文本 UTF-8 字节 / PNG 字节） |
| `width/height` | 图片像素尺寸；文本为 0 |
| `contentHash` | 完整内容的 SHA-256（32 字节），用于去重与完整性校验 |
| `payload` | 分片数据，单帧 ≤ 64 KiB；帧头 73 字节 |

上限与策略：

| 项 | 默认值 | 超限处理 |
|---|---|---|
| 文本大小 | 1 MiB（UTF-8 字节） | 不发送/不应用，本地提示“剪贴板文本过大，未同步” |
| 图片大小 | 8 MiB（PNG 字节） | 不发送/不应用，提示“剪贴板图片过大，未同步” |
| 图片像素 | ≤ 16,000,000 像素，单边 ≤ 8192 | 不发送，提示超限；不静默缩放 |
| 单帧载荷 | ≤ 64 KiB | 发送端按 64 KiB 分片；接收端拒绝超限帧 |
| 同时传输 | 最多 2 个 `clipboardId` | 超出丢弃最旧未完成项并记录 |
| 重组超时 | 10 秒 | 丢弃未完成项，不写入剪贴板 |

- 同一时刻只同步一个逻辑内容：剪贴板同时有图片和文本时**优先图片**，否则发送文本，避免一次复制触发两条同步。
- 图片在发送端统一编码为 PNG（保留透明通道；剥离 EXIF 等元数据）；接收端写入 `CF_DIBV5` 与注册的 `PNG` 格式，保证应用兼容。文本以 UTF-8 传输，接收端写 `CF_UNICODETEXT`。
- 接收端按 `clipboardId` 重组，校验 `chunkCount/totalLength/contentHash`；任一不符丢弃并回报 `E_CLIPBOARD_HASH_MISMATCH`（不写剪贴板）。

#### 4.8.3 去重与循环抑制

双向同步必须防止 A→B→A 回声环：

1. **身份与哈希**：每次本地变化生成新 `clipboardId`，计算 `contentHash`，携带 `sourceDeviceId`。
2. **发送端抑制**：本地剪贴板监听（`WM_CLIPBOARDUPDATE` / `GetClipboardSequenceNumber`）去抖 150ms；若内容哈希等于 `lastSentHash` 或 `lastAppliedRemoteHash`，忽略；**远端应用触发的变化绝不再次发送**。
3. **接收端去重**：维护 LRU（256 条 / 10 分钟）记录 `clipboardId` 与 `contentHash`；命中则忽略。应用远端内容前记录 `lastAppliedRemoteHash` 与当前剪贴板序列号；监听器看到该序列号/哈希时抑制一次。
4. **不回送来源**：`sourceDeviceId == 本机 deviceId` 的帧直接丢弃；收到远端内容后只应用，不转发。
5. **并发复制**：两端几乎同时复制时，各自发送；以到达顺序为准，后到者覆盖先到者；不保证因果一致，但不会形成循环。UI 可提示“剪贴板已更新”。
6. **清空**：`Clear` 帧清除远端剪贴板（需策略允许）；会话结束清空内存中的重组/去重缓存，不持久化内容。

#### 4.8.4 敏感内容处理

- **尊重系统排除标记**：检测到 `ExcludeClipboardContentFromMonitorProcessing`、`Clipboard Viewer Ignore`，或 `CanIncludeInClipboardHistory=0` 时，视为“禁止自动同步”，不读取、不发送、不提示具体内容。
- **本地敏感分类器**：对文本做保守规则/熵检测（私钥块、`Authorization: Bearer`、`password=`/`secret=`、常见 API Key 形态、银行卡号等）；对图片不做 OCR，仅按大小/来源策略处理。分类器命中时设置 `SENSITIVE`，默认**不自动发送**，仅本地提示“可能包含敏感信息，未同步”。
- **显式发送**：用户可在本地明确选择“仍要发送”；仅在主机 `sensitiveAllowed=true` 且当前方向允许时发送，帧带 `flags.bit0=SENSITIVE`；接收端仍受主机策略约束，可拒绝并提示。
- **最小化留存**：剪贴板内容与哈希不写日志、不落盘；日志只记录类型、字节数、结果码；重组缓冲用完清零；会话结束丢弃缓存。可选设置“会话结束时清空本机剪贴板”，默认关闭以免影响本地用户。
- **权限优先**：主机 `Off`/`Ask` 拒绝或用户撤销后，任何敏感/非敏感内容都不得发送；`clipboardId`/哈希不得用于跨会话追踪。

#### 4.8.5 消息与失败

- 控制信道 0：`clipboard.state`（主机策略/方向/上限/敏感开关）、`clipboard.set` / `clipboard.set.result`（控制端开关请求与主机结果）、`clipboard.error`（写入失败/被拒/超限/敏感拦截）。
- 数据信道 5：`ClipboardFrame`（Text/Image/Clear）。
- 失败处理：

| 情况 | 处理 |
|---|---|
| 主机策略 `Off` 或控制端关闭 | 不建立/停止同步；忽略在途帧；不提示对方内容 |
| 主机 `Ask` 被拒绝 | 停止本次会话该方向同步；控制端显示“对方未允许剪贴板同步” |
| 内容超限/格式不支持 | 本地提示，不发送、不截断；不写入剪贴板 |
| 敏感内容被拦截 | 本地提示“可能包含敏感信息，未同步”；不自动重试 |
| 远端写入剪贴板失败（被占用） | 重试 3 次（50ms 间隔）；仍失败发 `clipboard.error{E_CLIPBOARD_BUSY}`，不破坏原剪贴板 |
| 哈希/分片校验失败 | 丢弃该 `clipboardId`；不写入；记录脱敏错误 |
| 会话断开/切换 | 停止同步，清空重组与去重缓存；不自动重放 |

### 4.9 端口映射（新增）

#### 4.9.1 目标与边界

- 控制端在本地监听 TCP 端口；本地客户端连接经 E2E 隧道转发到被控端，由被控端连接目标 `remoteHost:remotePort`。
- 首版仅 **TCP**；UDP、反向映射、SOCKS/HTTP 代理不做。支持多条映射、启用/停用、删除、访问控制、状态与失败提示。
- 复用现有 Mux/ARQ/E2E：**数据走信道 6（多流复用）**，映射控制消息走信道 0；不新增 socket 或传输。
- 默认安全姿态：控制端只监听 `127.0.0.1`；被控端只连接 `127.0.0.1:<remotePort>`；非回环监听/目标必须显式开启并配置允许列表。被控端目标连接在 Agent 交互用户上下文执行，**不以 SYSTEM 身份连接**。

#### 4.9.2 映射表

控制端持久化配置表（`P2PRemote.PortMapping`，默认存本地设置，不存凭据）：

| 字段 | 说明 |
|---|---|
| `configId` | UUID，持久化配置标识 |
| `name` | 用户可读名称（可选） |
| `localBind` | 默认 `127.0.0.1`；非回环需显式开启 |
| `localPort` | 1~65535；`0` 表示由系统分配并在 UI 显示实际端口 |
| `remoteHost` | 默认 `127.0.0.1`；非回环需主机允许 |
| `remotePort` | 1~65535，被控端目标端口 |
| `protocol` | 首版固定 `tcp` |
| `allowedClients` | 默认 `127.0.0.1/32`；非回环监听时必须显式配置 CIDR 白名单 |
| `enabled` | 会话内是否启用；应用重启/新会话默认不自动启用（`autoStart=false`） |

被控端会话内映射表（由 HostService 策略控制，Agent 执行连接）：

| 字段 | 说明 |
|---|---|
| `mappingId` | 会话内 `u16`（1~65535），由被控端在 `portmap.add.result` 分配；信道 6 与控制消息使用 |
| `configId` | 控制端配置 UUID，仅用于幂等/对账 |
| `remoteHost/remotePort` | 经主机审批的目标 |
| `state` | `enabled` / `disabled` / `error` |
| `activeStreams` / `bytesIn` / `bytesOut` / `lastError` | 运行状态 |

并发与资源上限（提案）：

| 项 | 默认上限 |
|---|---|
| 活动映射数/会话 | 16 |
| 每映射并发连接（stream） | 16 |
| 总会话并发 stream | 64 |
| 本地监听 backlog | 64 |
| 单帧数据载荷 | 16 KiB |
| 每 stream 窗口 | 256 KiB（`WindowUpdate` 补充） |
| 目标连接超时 | 5 秒 |
| 本地端口绑定 | 仅绑定成功后才向主机请求启用；失败立即提示 |

#### 4.9.3 建立、启用、停用与删除流程

1. **新增/启用**：
   - 控制端先尝试绑定 `localBind:localPort`（`0` 由系统分配）；失败则立即提示 `E_PORTMAP_LOCAL_BIND_FAILED`（含地址/端口），不向被控端发请求。
   - 绑定成功后发 `portmap.add{configId, name?, remoteHost, remotePort, protocol, maxStreams?}`（或对已有映射发 `portmap.enable`）。
   - 被控端按 `PortMappingPolicy` 审批（`Ask` 时本地弹窗显示目标 `127.0.0.1:3306`、请求方设备、用途）；拒绝返回 `E_PORTMAP_DENIED`；通过则分配 `mappingId` 并返回 `portmap.add.result{ok, mappingId}`。
   - 控制端收到成功后开始 `Accept`；若失败/拒绝，关闭监听并保留映射为禁用状态，显示原因。
2. **本地连接**：
   - 控制端 `Accept` 本地 TCP 连接（校验来源是否在 `allowedClients` 内），分配 `streamId`，发 `PortMapFrame{type=Open, mappingId, streamId, seq=0}`。
   - 被控端 Agent 校验映射已启用且目标在允许范围，连接 `remoteHost:remotePort`（5s 超时）；成功回 `OpenOk{window=262144}`，失败回 `OpenErr{code}`；控制端关闭本地连接并显示具体原因。
   - 建链后双向 `Data`（≤16 KiB/帧）、`WindowUpdate`、`Fin`（半关闭）、`Rst`；共享信道 6 按 stream 轮询/公平调度，避免单流占满。
3. **停用**：控制端停止 `Accept`、关闭监听、向被控端发 `portmap.disable`，并对所有活动 stream 发 `Rst`；被控端关闭对应目标连接、保留映射为 disabled。重新启用需重新审批（若策略 `Ask`）。
4. **删除**：先停用，再发 `portmap.remove`；被控端删除映射并返回结果；控制端删除本地配置（可保留审计记录，不含数据）。
5. **会话结束/断线**：所有映射停止，监听关闭；被控端清空会话映射表；控制端保留配置但 `enabled=false`。重连后不自动恢复，用户可手动启用。
6. **重连/应用重启**：不自动续传已有 TCP 连接；本地客户端连接会失败/重置；需用户重新启用映射。

#### 4.9.4 访问控制与安全

- **主机策略 `PortMappingPolicy`**：`Off` / `Ask` / `AllowList`；默认 `Ask`；`AllowList` 仅允许预先配置的 `(remoteHost, remotePort)`；`Ask` 每次新增/启用时由本地用户确认，可记住本次会话。
- **目标限制**：`remoteHost` 默认 `127.0.0.1`；非回环（含局域网/公网/元数据地址）默认拒绝，必须由主机显式加入允许列表并提示风险。禁止把任意 `remoteHost` 透传为开放代理。
- **控制端本地监听**：默认 `127.0.0.1`；用户选择非回环时需二次确认、配置 `allowedClients` CIDR，并显示“局域网/其他主机可访问”警示；不默认监听 `0.0.0.0`。Windows 防火墙不为端口映射自动放行入站，需用户显式操作。
- **身份与传输**：映射控制与数据均在已认证 E2E 会话内；无会话不监听；不提供匿名映射。
- **权限边界**：被控端目标连接由 Agent 交互用户发起，不能访问 SYSTEM 专属资源；HostService 只做策略与转发；主机本地用户可随时“一键关闭全部映射”。
- **资源限制**：达到映射/stream 上限返回 `E_PORTMAP_LIMIT`；每 stream 窗口流控，信道 6 公平调度；目标连接失败/超时及时 RST，避免半开连接堆积。
- **UI 提示**：映射表显示本地地址、被控端目标、状态、活动连接数、流量与最近错误；本地监听非回环或目标非回环时显示醒目标识。

#### 4.9.5 信道与消息

- 控制信道 0：`portmap.policy`（主机策略/上限）、`portmap.add` / `portmap.add.result`、`portmap.enable` / `portmap.disable` / `portmap.remove` 及结果、`portmap.state`、`portmap.error`。
- 数据信道 6：`PortMapFrame`（`Open/OpenOk/OpenErr/Data/Fin/Rst/WindowUpdate`），帧头 24 字节；字段 `mappingId u16`、`streamId u32`、`seq u32`、`window u32`、`length u32`；详见协议文档 §9.9。
- 复用说明：信道 6 是现有 Mux 的逻辑信道，不新增 socket；控制消息复用信道 0 的 JSON 控制帧；不改变既有信道 0~4 语义，新增 5/6 各自独立。

#### 4.9.6 失败提示

| 情况 | 错误码 | 用户可见/动作 |
|---|---|---|
| 本地端口被占用/无权限绑定 | `E_PORTMAP_LOCAL_BIND_FAILED` | 对话框显示 `localBind:localPort` 与原因；不向主机发请求 |
| 主机策略关闭/拒绝审批 | `E_PORTMAP_DENIED` | 映射保持禁用；显示“对方未允许映射到 127.0.0.1:3306” |
| 目标端口拒绝连接 | `E_PORTMAP_TARGET_REFUSED` | 关闭本次本地连接；映射保留启用，状态显示最近错误；可重试 |
| 目标连接超时 | `E_PORTMAP_TARGET_TIMEOUT` | 同上，提示“被控端连接目标超时（5s）” |
| 目标不在允许列表/非回环未授权 | `E_PORTMAP_TARGET_NOT_ALLOWED` | 关闭本地连接；提示主机策略限制 |
| 映射/连接数超限 | `E_PORTMAP_LIMIT` | 拒绝新连接/新映射；提示上限 |
| 主机停用/删除映射 | `E_PORTMAP_DISABLED` | 控制端停止监听、关闭活动连接；更新映射状态 |
| 会话中断/隧道断开 | `E_PORTMAP_STREAM_RESET` / 会话状态 | 所有映射停止；提示“连接中断，端口映射已停止”；重连后手动启用 |
| 本地来源不在 `allowedClients` | 本地拒绝（非协议错误） | 关闭连接并记录脱敏日志；UI 可提示拦截计数 |

---

## 5. 模块划分与接口契约

### 5.1 工程与职责

| 工程 | 目标框架 | 职责 | 关键依赖 |
|---|---|---|---|
| `P2PRemote.App` | `net10.0-windows`（WPF，WinExe） | 设备卡片、登录、远控窗口、文件/终端/剪贴板/端口映射面板、设置、托盘 | Client、Protocol、Media facade、Clipboard、PortMapping |
| `P2PRemote.Client` | `net10.0` | SessionManager、DeviceCatalog、AdmissionPolicy、Settings、重连与 LAN/WAN 选路编排 | Protocol、Signaling、Discovery、Transport、能力域接口 |
| `P2PRemote.Protocol` | `net10.0` | 语义消息 DTO、序列化接口、版本/能力、错误码、通道帧定义、LAN 发现帧定义、剪贴板/端口映射帧定义 | 无网络/UI 依赖 |
| `P2PRemote.Signaling` | `net10.0` | Auth TCP、Rendezvous UDP、Relay 控制、心跳、wire 适配、重连 | Protocol、Transport 的 UDP 端点 |
| `P2PRemote.Discovery` | `net10.0` | LAN 查询/应答、签名与身份校验、端点缓存、LAN 策略、广播/组播发送 | Protocol、Transport 的共享 UDP 端点、网络环境抽象（Platform 实现） |
| `P2PRemote.Transport` | `net10.0` | `IPeerSession`、Mux、信道 QoS、LAN/WAN 路径选择、加密适配、Native FFI 封装 | Protocol、`p2pr_core` |
| `P2PRemote.Media` | `net10.0-windows` | 采集/编码/解码/渲染 facade、按接口重建 M2 管线、视频协商 | Protocol、Platform |
| `P2PRemote.Input` | `net10.0-windows` | 输入采集（控制端）、注入（被控端）、坐标映射 | Protocol、Platform |
| `P2PRemote.FileTransfer` | `net10.0` | 文件协议、分块、校验、续传、冲突策略 | Protocol、Transport 信道 3 |
| `P2PRemote.Terminal` | `net10.0-windows` | ConPTY 会话、窗口流控、终端控制消息 | Protocol、Transport 信道 4 |
| `P2PRemote.Clipboard` | `net10.0-windows` | 剪贴板读写、格式转换（文本/PNG）、去抖、去重/抑制、敏感分类、权限状态机 | Protocol、Transport 信道 5、Platform |
| `P2PRemote.PortMapping` | `net10.0` | 映射表、本地 TCP 监听、流复用/窗口流控、目标连接、访问控制与状态 | Protocol、Transport 信道 6、网络抽象 |
| `P2PRemote.Platform` | `net10.0-windows` | Win32/COM 封装、DPAPI、路径、日志、服务/会话、驱动控制 | Windows API |
| `P2PRemote.Host` | `net10.0-windows`（WinExe/Console） | `--service` / `--agent` / `--host-dev` 组合根；LAN 应答与准入；剪贴板/端口映射策略 | Client、Signaling、Discovery、Transport、Media、Input、FileTransfer、Terminal、Clipboard、PortMapping、Platform |
| `P2PRemote.Testing` | `net10.0` | 假服务器、故障注入、协议契约测试、内存传输、LAN 假应答器、剪贴板/端口映射假端点（基于 Protocol 帧） | Protocol、Signaling、Discovery、Transport |

### 5.2 核心接口（草案）

```csharp
// 传输与路径：LAN 发现、协调信令、打洞、直连/中继数据共用同一本地 UDP 端点（首选 47820）
public interface IUdpDatagramEndpoint : IAsyncDisposable
{
    IPEndPoint LocalEndPoint { get; }
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remote, CancellationToken ct);
    ValueTask<UdpDatagram> ReceiveAsync(CancellationToken ct);
}

public enum PathKind { LanDirect, WanDirect, Relay }

public interface IPeerTransportFactory
{
    Task<IPeerSession> ConnectAsync(
        PeerConnectContext context,      // sessionId、角色、LAN 候选端点、WAN 候选端点、relay 信息、超时
        IUdpDatagramEndpoint udp,
        CancellationToken ct);
}

public interface IPeerSession : IAsyncDisposable
{
    string SessionId { get; }
    PathKind Path { get; }               // LanDirect | WanDirect | Relay
    PeerState State { get; }
    IChannel Control { get; }            // channel 0
    IChannel Video { get; }              // channel 1
    IChannel? Input { get; }             // channel 2，View 模式为 null
    IChannel? File { get; }              // channel 3，View 模式为 null
    IChannel? Terminal { get; }          // channel 4，View 模式为 null
    IChannel? Clipboard { get; }         // channel 5，策略关闭/View 模式为 null
    IChannel? PortMapping { get; }       // channel 6，策略关闭/View 模式为 null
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

// LAN 发现与身份校验：与 Signaling/Transport 共用同一 UDP 端点
public interface ILanDiscovery
{
    Task<LanPeer?> FindAsync(string targetDeviceId, CancellationToken ct);
    Task<LanConnectResult> ConnectAsync(LanPeer peer, LanConnectRequest request, CancellationToken ct);
    event Action<LanPeer> PeerSeen;
}

public interface ILanIdentityVerifier
{
    // 先校验 lan.reply 签名，再比对服务端公钥或 TOFU 缓存；未验证/不匹配不得发送凭据
    Task<LanIdentityDecision> VerifyAsync(string deviceId, LanIdentity identity, CancellationToken ct);
}

public interface INetworkEnvironment
{
    // 仅返回 Private/Domain 的 IPv4 接口；Public/VPN/Loopback 不返回
    IReadOnlyList<LanInterface> GetLanInterfaces();
    event Action NetworkChanged;
}

// 剪贴板：控制端 App / 被控端 Agent 的用户上下文实现
public interface IClipboardHost
{
    Task<ClipboardContent?> ReadAsync(CancellationToken ct);       // 已过滤排除格式/超限内容
    Task WriteAsync(ClipboardContent content, CancellationToken ct); // 写入前由调用方完成权限/去重校验
    event Action<ClipboardContent> LocalChanged;                   // 本地用户复制触发，已去抖/排除
}

public interface IClipboardSync
{
    Task ApplyPolicyAsync(ClipboardPolicy policy, CancellationToken ct);
    Task SetEnabledAsync(bool enabled, CancellationToken ct);
    Task OnRemoteFrameAsync(ClipboardFrame frame, CancellationToken ct);
    event Action<ClipboardState> StateChanged;
}

// 端口映射：控制端负责本地监听；被控端 Agent 负责连接目标
public interface IPortMappingController
{
    Task<PortMappingStatus> AddAsync(PortMappingConfig config, CancellationToken ct);
    Task EnableAsync(MappingId mappingId, CancellationToken ct);
    Task DisableAsync(MappingId mappingId, CancellationToken ct);
    Task RemoveAsync(MappingId mappingId, CancellationToken ct);
    IReadOnlyList<PortMappingStatus> Mappings { get; }
    event Action<PortMappingStatus> StatusChanged;
}

public interface IPortMappingHost
{
    Task<PortMapOpenResult> OpenAsync(MappingId mappingId, StreamId streamId, CancellationToken ct);
    ValueTask OnFrameAsync(PortMapFrame frame, CancellationToken ct);
    Task CloseAllAsync(CancellationToken ct);
}

// 应用编排
public interface ISessionManager
{
    Task StartHostingAsync(CancellationToken ct);
    Task<RemoteSession> ConnectAsync(ConnectTarget target, SessionMode mode, CancellationToken ct);
    event Action<IncomingSession> Incoming;
}

// 视频：按这些接口从零重建 M2 管线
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
    IClipboardHost Clipboard { get; }
    IPortMappingHost PortMapping { get; }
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
| 同账号免密（WAN） | 账号 token / 协调服务下发的准入票据 | 校验账号归属与目标设备一致 | 否 | 流程已确认；校验位置待核对 |
| 跨账号设备码 + 密码（WAN） | 9 位设备码 + 设备密码 | 打洞后 E2E 加密信道内校验本地 scrypt 哈希；失败指数退避 | 首版不弹窗，错误次数限流；可配置本地确认 | 密码存储位置待核对 |
| 同账号免密（LAN） | 账号 token / 准入票据 | 先校验设备公钥（服务端/TOFU），再在 E2E 内校验账号归属；策略 `SameAccountOnly` 或 `SameAccountAndDeviceCode` | 否 | 新增提案；公钥来源待核对 |
| 跨账号设备码 + 密码（LAN） | 9 位设备码 + 设备密码 | 先校验设备公钥，再在 E2E 内校验本地 scrypt 哈希；策略 `SameAccountAndDeviceCode` | 首版不弹窗；失败退避 | 新增提案；公钥来源待核对 |
| 远程观看 | 同账号或设备码 + 密码 | 同上；会话模式降级为 `View` | 主机 UI 显示观看提示 | 客户端提案 |
| 剪贴板同步 | 会话内开关 `clipboard.set`；不能覆盖主机策略 | 主机 `ClipboardPolicy`（Off/Ask/Allow）+ 方向/类型；`Ask` 时本地确认；敏感内容默认拦截 | 同账号默认 Allow；跨账号默认 Ask；主机可随时撤销 | 新增提案 |
| 端口映射 | 映射配置 + 会话内启用请求 | 主机 `PortMappingPolicy`（Off/Ask/AllowList）；默认 Ask；非回环目标需显式允许；Agent 用户上下文连接 | 默认每次新增/启用时主机弹窗显示目标；可记住本次会话 | 新增提案 |

安全要求：

- 设备密码绝不发送给协调服务、中继或未验证身份的 LAN 对端；只在 E2E 加密建立后发送给被控端。被控端只存 scrypt 哈希（DPAPI 机器范围保护），不存明文。
- 同账号免密必须由可信服务端断言或由被控端向登录服务二次校验；不得仅凭控制端自报 `accountId` 放行。具体校验接口待服务端源码入库后核对。
- LAN 直连前必须先校验 `lan.reply` 签名与设备公钥：无服务端公钥且无 TOFU 缓存时回退 WAN，不得把 token/密码发给未验证的 LAN 对端；公钥不匹配时终止告警。
- 发现报文只含设备码/在线状态/公钥等元数据，不含账号、token、密码、壁纸或会话内容；Public 网络默认关闭应答。
- 剪贴板内容与哈希不写日志、不落盘；敏感内容默认不自动发送；主机策略撤销后立即停止；会话结束清空缓存。
- 端口映射默认仅回环监听/回环目标；非回环必须显式授权并配置白名单；主机目标连接以 Agent 用户权限执行，禁止 SYSTEM 越权；不提供匿名或持久自动映射。
- 失败限流：同一设备码/来源 IP 连续失败按 1s、2s、4s… 退避，上限 60s；日志只记录脱敏标识。

---

## 6. 媒体、显示与输入设计

### 6.1 采集与编码策略

- **采集**：DXGI Desktop Duplication 按输出采集；处理 `DXGI_ERROR_ACCESS_LOST`、超时无新帧、显示器热插拔、分辨率/旋转变化。拓扑变化时重建采集、重协商编码、请求 IDR。
- **色彩**：GPU BGRA→NV12；优先在采集 GPU 上完成转换和编码，避免跨 GPU 拷贝。双显卡笔记本需枚举编码器所在适配器，必要时 CPU 拷贝并记录性能降级。
- **编码**：Media Foundation 硬编优先（H.264，HEVC 可选）；硬编不可用或初始化失败自动回退软编。沿用原实现踩坑经验：先设输出类型再设输入类型；异步 MFT 事件用专用后台线程阻塞接收；解码器 `PROVIDES_SAMPLES = 0x1000`；事件计数缓存；`ProcessOutput` 的 `pSample` 传 NULL。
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
  - 远控窗口：顶部悬浮工具栏（模式、显示器、画质、文件、终端、剪贴板开关、端口映射、断开）、底部状态（局域网直连/WAN 直连/中继、分辨率、帧率、延迟、剪贴板状态）。
  - 文件/终端/剪贴板/端口映射面板：非模态侧栏或独立窗口，不阻塞视频渲染；端口映射面板显示本地地址、被控端目标、状态、连接数、流量与最近错误。
  - 设置：分辨率/缩放、编码偏好、虚拟屏、关闭物理屏、文件保存目录、安全策略、LAN 发现模式（关闭/仅同账号/同账号+设备码）与“LAN 优先”开关、剪贴板策略/敏感内容、端口映射策略/允许列表。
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
│  ├─ P2PRemote.Discovery/           # LAN 查询/应答/身份校验/端点缓存
│  ├─ P2PRemote.Transport/           # PeerSession/Mux/QoS/PathSelector/FFI
│  ├─ P2PRemote.Media/               # 采集/编解码/渲染 facade（重建 M2）
│  ├─ P2PRemote.Input/               # 输入采集/注入/坐标映射
│  ├─ P2PRemote.FileTransfer/
│  ├─ P2PRemote.Terminal/
│  ├─ P2PRemote.Clipboard/           # 文本/PNG 读写、去重抑制、敏感分类
│  ├─ P2PRemote.PortMapping/         # 映射表、本地监听、流复用、访问控制
│  ├─ P2PRemote.Platform/            # Win32/DPAPI/服务/驱动/日志
│  ├─ P2PRemote.Host/                # --service / --agent / --host-dev
│  └─ P2PRemote.Testing/             # 假服务器/故障注入/内存传输
├─ native/
│  ├─ p2pr-core/                     # Rust cdylib：共享 UDP 47820/LAN 发现 demux/打洞/ARQ/Mux/Crypto
│  │  ├─ Cargo.toml
│  │  ├─ include/p2pr_core.h
│  │  └─ src/
│  ├─ p2pr-media/                    # 可选：M2 重建若采用 C++/Rust 原生实现则放此
│  └─ virtual-display/               # IddCx 驱动（独立 WDK 工程与签名流水线）
├─ tests/
│  ├─ P2PRemote.Protocol.Tests/
│  ├─ P2PRemote.Discovery.Tests/
│  ├─ P2PRemote.Clipboard.Tests/
│  ├─ P2PRemote.PortMapping.Tests/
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
 │        ├──────> Discovery ──> Protocol, Transport（UDP 端点抽象）
 │        ├──────> Transport ──> Protocol, native/p2pr-core (FFI)
 │        └──────> Media/Input/FileTransfer/Terminal/Clipboard/PortMapping (接口)
 └─────> Media (渲染实现), Clipboard, PortMapping, Platform

Host ──> Client, Signaling, Discovery, Transport, Media, Input, FileTransfer, Terminal, Clipboard, PortMapping, Platform
Testing ──> Protocol, Signaling, Discovery, Transport (无真实网络)
```

约束：

- `Protocol`、`FileTransfer` 不引用 Windows 专属包，便于单元测试和后续跨平台。
- `Transport` 通过 `IUdpDatagramEndpoint` 抽象 socket，测试用内存端点替换；生产实现由 `p2pr-core` 提供。
- `Discovery` 不直接引用 Windows API；Private/Domain 网络判定、接口枚举、网络类别变化通过 `INetworkEnvironment` 注入（Platform 提供实现），测试可伪造。
- `PortMapping` 不直接引用 Windows API；本地 TCP 监听/连接通过 `ITcpConnector` 抽象，测试可注入内存流；`Clipboard` 为 `net10.0-windows`，通过 `IClipboardHost` 隔离 Win32 剪贴板细节。
- `Media` 对上层暴露 `IVideoSource/IVideoEncoder/IVideoDecoder/IVideoRenderer`；重建的 M2 实现放在内部，不在接口上暴露 MFT/DXGI 类型。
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

- 安装器负责：复制文件、注册服务、配置恢复策略、安装/启用驱动、创建开始菜单快捷方式、配置防火墙。
- 防火墙规则：WAN 模式只需出站 UDP/TCP；LAN 发现需要**仅在“专用网络”放行入站 UDP 47820**（可配置 `LanPort`），公共网络默认禁止。被控端不开放其他入站端口；关闭 LAN 发现时移除/禁用该规则。
- LAN 发现默认只在 Private/Domain 网络启用；安装/首次启动时检测网络类别，Public 网络不监听、不应答。同机测试用 `--lan-port` 或关闭一侧发现，避免 47820 冲突。
- 端口映射不自动添加防火墙入站规则；控制端默认只监听 `127.0.0.1`，非回环监听需用户显式确认并自行配置防火墙。
- 卸载时先停止服务与 Agent、卸载驱动、保留或清理用户配置需明确选择。
- 自包含部署不依赖机器预装 .NET；但仍依赖 Windows 10 1809+（DXGI/ConPTY）与对应 GPU 驱动。

---

## 8. M2c 接入点与验证

### 8.1 接入点

| 位置 | 目标（从零重建 M2） | M2c 要做的 | 约束 |
|---|---|---|---|
| 编码输出 | M2 需输出 Annex-B 编码帧 | 包装为 `EncodedAccessUnit`（帧数据、PTS、IDR、SPS/PPS、宽高） | 先设输出类型再设输入类型等原实现经验继续遵守 |
| 发送端 | M2 需新增网络出口 | 新增 `VideoPacketizer`，写入 `IPeerSession.Video`（信道 1） | 首个 AU 必须 IDR；分片 ≤1200 字节；参数集随 IDR |
| 会话建立 | 需新增 | 信道 0 完成 E2E 握手、准入、`session.profile` 协商后再启动采集；LAN 直连与 WAN 共用同一流程 | 协商失败不启动编码 |
| 接收端 | M2 解码器需重建 | 新增 `VideoDepacketizer`，按 `frameId` 重组后喂给解码器 | 乱序/缺口处理；缺口丢弃到下一个 IDR |
| 渲染 | M2 渲染需重建 | 实现 D3D11 SwapChain 渲染；加首帧等待与 IDR 后恢复 | 不阻塞 UI 线程 |
| 网络端点 | M1 需新建 UDP socket | 与 LAN 发现（47820）、协调信令、打洞、中继共用同一 socket；demux 区分 `P2PL` 发现帧与密文 | **关键**：映射不一致会导致打洞失败；端口冲突回退见 §4.7.3 |
| LAN 发现/选路 | 需新增 | `lan.query/reply/connect`；LAN 优先，失败回退 WAN 打洞/中继 | 身份未验证不得发 token/密码；Public 网络禁用 |
| 日志/统计 | 需新增 | 每会话输出 fps、码率、编码/解码耗时、RTT、丢包、路径（LAN/WAN/中继）、IDR 次数 | 脱敏，不记录画面内容 |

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
| 单机回环 | 同机两个进程，经本机 UDP；配置不同 `lan-port` 或关闭 LAN 发现 | 1080p30/60 连续 5 分钟无解码错误；首帧为 IDR |
| 局域网发现与直连 | 两台 Windows，同网段 Private 网络 | 800ms 内发现、1200ms 内建链；优先 LAN 直连；关闭/阻断 LAN 后自动回退 WAN/中继；身份未验证时不发送 token/密码 |
| 局域网直连画质 | 两台 Windows，同网段 | 1080p60、1440p60 稳定；硬编可用时验证 4K60；记录 p50/p95 延迟与掉帧 |
| 同机端口冲突 | App 与 Host 同机、均想绑定 47820 | 不崩溃；按配置改端口或禁用一侧 LAN；WAN 流程仍可用 |
| 强制中继 | 阻断直连或由协调下发中继 | 与直连功能一致；中继空闲 2 分钟前有保活；带宽受限时按策略降档 |
| 丢包注入 | 1%、5% 丢包（网络模拟或测试端点） | 不崩溃、不花屏累积；IDR 恢复；记录队头阻塞时长，作为部分可靠改造依据 |
| 路径中断/恢复 | 切换网络或断网 5s | 进入 Degraded/Reconnecting；恢复后从 IDR 继续；超时给明确 UI 状态 |
| 编码器切换 | 强制硬编失败 | 自动回退软编并提示档位；解码端重建成功 |
| 显示拓扑变化 | 改分辨率/插拔显示器 | 采集重建、重新协商、IDR，控制端不黑屏挂死 |
| 长稳 | 30~60 分钟 1080p60/4K30 | 无句柄/内存持续增长；无断流；统计可观测 |

### 8.5 原实现踩坑清单（重建时必须保留）

> 原 M1/M2 代码已丢失，以下为原实现留下的工程约束，重建时直接规避。

- MFT 编码器必须先设输出类型，再设输入类型。
- 异步 MFT 事件必须用专用后台线程阻塞接收，不能靠 `GetEvent(NO_WAIT)` 轮询，否则会死锁。
- 解码器 `PROVIDES_SAMPLES` 常量是 `0x1000`。
- MFT 事件计数需缓存，避免 `NeedInput` 丢失；`ProcessOutput` 时 `pSample` 传 `NULL`。
- 打洞服务器旧同名服务会占用 UDP 3478；部署/重启前检查端口占用。
- 同一 NAT 内两台设备可通过 LAN 发现直连；仍需跨网络验证真实打洞效果；LAN 不可用时由中继兜底。
- 局域网发现端口 47820 与打洞端口 3478 不同；同机多进程/旧服务占用端口时优先检查 47820。

### 8.6 剪贴板与端口映射验收场景

| 功能 | 场景 | 通过标准 |
|---|---|---|
| 剪贴板文本 | 控制端/被控端分别复制文本 | 对端 1 秒内可粘贴；UTF-8 中文/emoji 正确；不产生回送循环 |
| 剪贴板图片 | 复制 PNG/截图（含透明通道） | 对端可粘贴图片；尺寸/颜色正确；PNG 元数据已剥离 |
| 循环抑制 | 连续双向复制 20 次；同时复制 | 无回声风暴；每次变化最多到达对端一次；并发覆盖可解释 |
| 去重/重复 | 重复发送相同 `clipboardId`/内容 | 不重复写剪贴板；不重复触发通知 |
| 大小限制 | 文本 >1 MiB、图片 >8 MiB 或 >16MP | 本地提示超限；不发送、不截断；会话不中断 |
| 敏感内容 | 复制私钥/`Bearer` token；使用排除格式 | 默认不自动发送；排除格式完全忽略；显式发送需策略允许 |
| 权限开关 | 主机 Ask 拒绝/允许；控制端关闭；主机撤销 | 立即停止对应方向；控制端显示原因；无在途数据写入 |
| 剪贴板失败 | 剪贴板被占用/写入失败 | 重试 3 次后提示；不破坏原剪贴板；不崩溃 |
| 端口映射基础 | 映射被控端 127.0.0.1:8080 到控制端 127.0.0.1:18080 | 本地访问 18080 得到被控端服务响应；断开后监听关闭 |
| 多映射/启停 | 同时启用 3 条映射；禁用其中 1 条 | 3 条互不干扰；禁用后新连接拒绝、旧连接关闭；重新启用可恢复 |
| 目标失败 | 映射未监听端口/不可达端口 | 本地连接被关闭；UI 显示“连接被拒绝/超时（5s）”；映射可重试 |
| 本地端口占用 | 控制端 localPort 已被占用 | 立即提示 `E_PORTMAP_LOCAL_BIND_FAILED`；不向主机发请求 |
| 主机拒绝 | 主机策略 Ask 拒绝/AllowList 不含目标 | 映射保持禁用；显示拒绝原因；不建立监听 |
| 访问控制 | 非回环监听 + `allowedClients`；主机非回环目标未授权 | 非白名单本地来源被拒；非回环目标被主机拒绝；UI 有警示 |
| 并发/限额 | 超过 16 映射或 64 流 | 返回 `E_PORTMAP_LIMIT`；已有连接不受影响；无崩溃 |
| 会话中断 | 远控断开/切换网络 | 所有映射停止、监听关闭、目标连接清理；重连后需手动启用 |

---

## 9. 风险清单

| 编号 | 风险 | 影响 | 概率 | 缓解/验证 |
|---|---|---|---|---|
| R1 | 服务端协议字段、帧格式、错误码未知；当前无法核对 | 高 | 高 | 防腐适配层 + 契约测试；服务端源码入库后先抓包核对；未核对前不把草案当线上协议 |
| R2 | 登录 TCP 可能无 TLS，token/密码在公网明文 | 高 | 待核对 | 核对 TLS；若无，生产前必须加 TLS 或可信隧道；E2E 只保护对端数据，不能保护登录凭证 |
| R3 | 协调服务与数据面使用不同 UDP socket，NAT 映射不一致导致打洞失败；LAN 发现再开第二个端口会放大问题 | 高 | 中 | 重建时从开始就用单 socket（首选 47820）；发现/协调/打洞/数据共用；回退临时端口时禁用 LAN 应答，WAN 仍一致 |
| R4 | 视频走可靠 ARQ 在丢包时队头阻塞 | 高 | 高 | M2c 先验证功能，随后切部分可靠/过期丢弃/按需 IDR；以 1%/5% 丢包测试决策 |
| R5 | 4K60 硬编兼容性（GPU 厂商、MFT 异步、双显卡拷贝） | 高 | 中 | 能力探测 + 降级阶梯；按 GPU 建兼容矩阵；硬件不可用明确降档 |
| R6 | 虚拟显示驱动需签名/WHQL，开发与发布周期不可控 | 高 | 高 | 尽早做驱动选型与签名流程；无驱动时回退物理屏并禁用相关功能 |
| R7 | 关闭物理显示器依赖 DDC/CI，部分显示器/接口不支持 | 中 | 高 | 虚拟屏为主 + 物理屏镜像/关闭；DDC/CI 失败时明确提示仅黑屏；不承诺所有硬件断电 |
| R8 | 安全桌面/锁屏/提权窗口无法捕获或注入 | 中 | 高 | 首版明确不支持并返回 `E_NO_ACTIVE_DESKTOP`；后续增加 Winlogon 桌面 Agent 与 SendSAS |
| R9 | 同 NAT hairpinning / 对称 NAT 导致 WAN 打洞失败 | 中 | 高 | 同网段优先 LAN 发现直连；跨网段对称 NAT 依赖中继兜底；记录直连成功率 |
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
| R21 | LAN 上冒充被控端，骗取控制端账号 token 或设备密码 | 高 | 中 | 应答 Ed25519 签名 + 设备公钥校验；无服务端公钥/TOFU 缓存时回退 WAN、不发送凭据；公钥不匹配终止告警；凭据只在 E2E AEAD 内发送 |
| R22 | LAN 发现报文泄露在线状态/设备码，或被用于放大/扫描 | 中 | 中 | 定向查询不枚举；不主动 announce；应答 143B 且限流；不含账号/token/密码/壁纸；Public 网络默认关闭 |
| R23 | UDP 47820 端口冲突、防火墙拦截、组播/广播被交换机或 Wi-Fi AP 隔离过滤 | 中 | 高 | 广播 + 组播同时发；定向子网广播；绑定失败回退临时端口并禁用应答；安装器仅对专用网络放行入站 47820；WAN 兜底 |
| R24 | Public 网络/不可信局域网暴露监听与应答 | 高 | 中 | 按网络类别策略：Public 默认 Off；仅 Private/Domain 应答；用户可完全关闭；防火墙规则不覆盖 Public |
| R25 | 同机 App/Host 同时绑定 47820 冲突，影响 M2c 同机测试 | 中 | 中 | 支持 `--lan-port` 与关闭 LAN 发现；测试用不同端口或双机/虚拟机；不默认启用 SO_REUSEADDR |
| R26 | 服务端不存设备公钥，首次 LAN-only 无法验证主机身份 | 高 | 待核对 | 优先补 `device.claim`/`device.list` 公钥字段；无公钥时首次走 WAN 并缓存 TOFU；后续可加指纹确认；禁止未验证发送凭据 |
| R27 | 剪贴板泄露密码/密钥等敏感内容，或双向同步形成回声循环 | 高 | 中 | 尊重系统排除格式；敏感分类默认拦截、需显式发送；`clipboardId+哈希+来源` 去重；本地监听抑制远端应用；不记录内容/哈希；主机可撤销 |
| R28 | 大图片同步占用带宽、阻塞或拖慢视频/控制 | 中 | 中 | 独立信道 5；文本 1 MiB、PNG 8 MiB/16MP；64 KiB 分片；最多 2 个并发；超限不发送并提示；中继模式可限制图片同步 |
| R29 | 剪贴板被其他进程占用、格式兼容性差或并发复制覆盖 | 中 | 中 | 写入重试 3 次；接收端同时写 CF_DIBV5+PNG；并发复制以到达顺序为准并提示；失败发 `E_CLIPBOARD_BUSY` 不破坏原内容 |
| R30 | 端口映射成为开放代理/SSRF，或非回环监听暴露本地服务 | 高 | 中 | 控制端默认 `127.0.0.1`；被控端默认 `127.0.0.1` 目标；主机 `Ask/AllowList`；非回环需显式授权 + CIDR 白名单；Agent 用户上下文连接，禁止 SYSTEM |
| R31 | 端口映射资源耗尽或共享信道 6 跨流队头阻塞 | 中 | 中 | 上限 16 映射/16 流每映射/64 总流；256 KiB 窗口；16 KiB 分片；公平调度；失败/超时 RST；不自动恢复旧连接 |
| R32 | 控制端本地监听被局域网/其他用户访问，或用户误以为仅本机 | 高 | 中 | 默认仅回环；非回环二次确认并显示警示；`allowedClients` CIDR；不自动添加防火墙规则；映射表醒目标识监听范围 |

---

## 10. 待核对与实施顺序

### 10.1 阻塞项（必须拿到服务端源码/可抓包环境）

1. 登录/注册 TCP 的帧格式、是否 TLS、登录/设备申领/设备列表/错误码；token 是否可刷新；服务如何保存设备密码。
2. 协调服务的注册/心跳/发起远控/准入/打洞指令/失败转中继消息格式与超时；sessionId 由谁生成；是否支持局域网候选。
3. 中继的绑定、配对、转发头格式、保活与 MTU；会话中直连失效是否可再次申请中继。
4. 同账号免密的校验位置与凭证形式；跨账号设备密码由谁校验、是否存在服务端哈希。
5. 服务端观察到的 UDP 源端口是否必须与数据面一致（重建 M1 时直接按单 socket 设计）。
6. 服务端是否保存并返回设备 Ed25519 公钥（决定 LAN 直连首次身份校验能否免 WAN）。
7. 同账号 LAN 直连的 token/票据校验接口；协调服务不可用时是否允许仅经登录服务复核。
8. 安装器/防火墙对 UDP 47820 专用网络入站规则的策略；是否需要可配置端口。

### 10.2 建议实施顺序

1. **协议核对与适配层**：恢复服务器可达；抓包/读源码确认 wire；补齐 `Signaling/Wire/V1` 契约测试。
2. **重建 M1/M2 + M2c 单进程闭环**：`--host-dev` + 单 UDP socket（47820/回退端口）+ ARQ/Mux + 信道 1 + `VideoPacketizer/Depacketizer`；先回环/局域网。
3. **LAN 发现与直连**：`lan.query/reply/connect`、签名与身份校验、LAN 优先与 WAN 回退、47820 端口/防火墙/网络类别策略；同网段实测。
4. **WAN 打洞/中继接入**：协调注册、10s 心跳、打洞、自动中继；跨网络验证直连成功率与中继保活。
5. **服务/Agent 拆分**：服务安装、命名管道、Agent 拉起与崩溃恢复；控制端 WPF 远控窗口。
6. **输入/文件/终端/剪贴板**：信道 2/3/4/5 与对应 UI；剪贴板格式/去重/敏感内容/权限测试。
7. **端口映射**：信道 6 流复用、映射表、本地监听、主机审批/允许列表、失败提示与并发限额。
8. **虚拟屏/关闭显示器/分辨率缩放**：驱动签名、拓扑切换、4K60 验证；明确硬件边界。
9. **同账号/跨账号准入与设备卡片**：设备列表、壁纸缓存、授权策略、限流与安全审计。
10. **性能与稳定性**：LAN 发现/回退、剪贴板/端口映射并发、丢包/弱网、长稳、GPU 兼容矩阵、4K60 验收。

> 剪贴板与端口映射均为会话内能力，复用 Mux/ARQ/E2E 与信道 0，不要求服务端新增消息；服务端只需继续提供既有的登录/在线/打洞/中继与准入能力。
