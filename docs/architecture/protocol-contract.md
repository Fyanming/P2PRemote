# P2PRemote 客户端—服务端协议对接契约（草案）

> 状态：草案 v0.3（2026-12-25，新增剪贴板同步与端口映射）
> 配套文档：[客户端架构设计](./client-architecture.md)
> 重要前提：服务端源码未入库，仓库 `main` 只有 README 与 LICENSE。除「已确认」外，本文所有消息名、字段、帧格式、超时、错误码均为**客户端语义提案**，不是线上协议。

## 0. 标记与证据边界

| 标记 | 含义 |
|---|---|
| 已确认 | 来自需求、项目档案或已完成的联调结论 |
| 提案 | 客户端侧语义契约；实现时通过 wire 适配层映射，服务端源码入库后可调整 |
| 待核对 | **待服务端源码入库后核对**；核对前不得据此编写线上编解码或硬编码字段 |

### 0.1 已确认事实

| 面 | 已确认 | 未确认（均待服务端源码入库后核对） |
|---|---|---|
| 登录/注册 | `8.163.29.60:10163/TCP`；注册、登录、设备申领可用；scrypt 加盐密码哈希；设备 ID 为 9 位数字；token 有效期 30 天；纯 Node.js 零依赖 | TCP 帧格式、是否 TLS、消息名/字段、token 结构与刷新/注销、设备列表与在线状态、设备密码由谁保存、错误码、限流、协议版本 |
| 打洞协调 | `47.114.87.165:3478/UDP`；设备上线登记、NAT 映射上报、两端互发打洞指令、失败自动下发中继地址；每 10 秒处理心跳 | UDP 报文格式、token 如何校验、sessionId 由谁生成、准入/接受消息、打洞指令字段与超时、失败判定、局域网候选、IPv6、应答/重试、速率限制 |
| 中继 | `8.163.29.60:63187/UDP`；转发正常；空闲 2 分钟清理 session | 绑定/配对握手、鉴权、转发头格式、保活字段、MTU、会话中失效能否重新申请、容量与限速 |
| 对端数据 | 直连（LAN/WAN）或中继 UDP；M2c 编码帧走 mux 信道 1；原实现 Annex-B 已验证 | 信道 1 以外的编号为客户端提案；ARQ 帧格式/MTU 由重建的 M1 定义；对端加密尚未实现 |
| 局域网直连 | 新增需求：同局域网 UDP 发现设备后优先 LAN 直连，直连不通再回退打洞或中继 | 端口/报文/发现与鉴权细节为客户端提案；服务端是否保存设备公钥、同账号 LAN 准入如何复核待核对 |
| 剪贴板同步 | 新增需求：双向文本/图片同步，可开关、受权限控制；需去重、循环抑制、敏感内容处理 | 帧格式/上限/策略为客户端提案；不依赖服务端新消息 |
| 端口映射 | 新增需求：被控端端口映射到控制端本地监听转发；多映射、启停、访问控制、失败提示 | 帧格式/上限/策略为客户端提案；不依赖服务端新消息 |
| 客户端现状 | 原 M1/M2 代码已于 2026-12-25 丢失，改为从零重新实现；技术约束不变（DXGI、硬编优先软编回退、.NET 10 自包含） | 新实现进度与性能；原实现 2560×1600 30.2fps 仅作参考，不代表新实现或 4K60 达标 |
| 网络现状 | 2026-12-25 公网 `8.163.29.60:10163` 可建立 TCP 但返回空，定位为 frpc→frps 隧道中断；计划更换中继网络 | 新服务器地址与可达性；M2c 端到端验证环境 |

> 结论：**登录/上线/发起/打洞/转中继的流程已确认，线上 wire 细节全部待核对；LAN 发现与直连是新增客户端能力，不改服务端流程。** 客户端用 `Signaling/Wire/V1` 隔离服务端不确定性；LAN 发现报文由客户端自定义，业务层只依赖本文的语义消息。

---

## 1. 契约原则与标识

### 1.1 语义层与 wire 层分离

```text
业务层（Client/SessionManager/AdmissionPolicy）
        │ 只依赖语义 DTO
        ▼
Signaling 语义接口（IAuthGateway / IRendezvousGateway / IRelayGateway）
        │
        ▼
Wire Adapter（Signaling/Wire/V1）
  ├─ TcpAuthCodec        ← 待核对：帧格式/TLS/字段
  ├─ UdpRendezvousCodec  ← 待核对：报文格式/字段
  └─ UdpRelayCodec       ← 待核对：绑定/转发头
```

- 业务代码不得出现服务端 JSON 字段名、opcode 数字或错误码字符串。
- wire 适配层负责：编解码、字段缺失默认值、错误码映射、版本差异、日志脱敏。
- 服务端源码入库后，先补契约测试（录制真实请求/响应），再改适配层；语义接口尽量不变。
- LAN 发现（`lan.query` / `lan.reply` / `lan.connect`）是客户端自定义的对端协议，不经服务端 wire 适配；它仍遵守统一版本、签名、限流与日志脱敏规则。

### 1.2 标识与编码

| 标识 | 规则 |
|---|---|
| `deviceId` | 9 位数字字符串，必须保留前导零；正则 `^[0-9]{9}$`；禁止存成整数 |
| `accountId` | 服务端返回的不透明字符串，客户端不解析 |
| `sessionId` | 协调服务分配的不透明字符串/字节；客户端不假设格式与长度；若服务端不分配则由控制端生成随机 128-bit（待核对） |
| `token` | 不透明字符串；仅存于 DPAPI 保护存储；日志只允许记录指纹/长度 |
| `requestId` | 客户端生成的单调递增 ID，用于请求/响应关联；事件可为 0 |
| 时间 | 客户端内部统一 UTC 毫秒；服务端时间戳按 wire 适配 |
| 端点 | `IP:port` + 地址族；首版 IPv4 优先，IPv6 字段保留 |
| LAN 端口 | `47820/UDP`（提案，可配置 `LanPort`）；LAN 发现、协调、打洞、LAN/WAN 数据、中继默认共用同一 socket |
| LAN 端点 | `LAN IP:dataPort`，仅同一广播/组播域可达；不作为 WAN 候选地址使用 |
| `configId` / `mappingId` | `configId` 为控制端持久化 UUID；`mappingId` 为被控端会话内分配的 `u16`（1~65535），用于端口映射控制与信道 6 帧 |
| `streamId` | 控制端为每条本地 TCP 连接分配的 `u32`（会话内唯一），用于信道 6 流复用 |
| `clipboardId` | 每次本地剪贴板变化生成的 16 字节 UUID，用于分片重组、去重与循环抑制 |

### 1.3 信任模型

- **登录服务**：认证账号、签发 token、设备归属与设备列表的权威源。
- **协调服务**：在线状态、会话路由、打洞指令、中继兜底的权威源；不接触媒体明文。
- **中继**：只转发密文与路由元数据；不得解析视频/输入/文件/终端内容。
- **对端**：通过 E2E 密钥交换与会话认证互相验证；中继或协调服务不能冒充对端。
- **局域网**：不可信。LAN 发现查询/应答是明文 UDP，只含设备码、在线状态、公钥等元数据；应答有签名但不加密。**控制端必须先验证被控端设备公钥（服务端注册公钥或 TOFU 缓存），再发送 `peer.auth` 的 token/密码**；无法验证时回退 WAN，公钥不匹配时终止告警。
- **待核对**：设备长期公钥是否随设备申领注册到服务端；若没有，首版只能 TOFU + 本地指纹缓存，首次 LAN-only 无法验证主机身份，必须回退 WAN 或后续增加指纹确认，无法完全防 MITM，需在安全评审中明确。

### 1.4 客户端服务端口（草案）

业务层只依赖以下语义接口；真实 wire 字段由 `Wire/V1` 适配，不要求与服务端字段同名。

```csharp
public interface IAuthGateway
{
    Task<AuthSession> LoginAsync(LoginRequest request, CancellationToken ct);
    Task<DeviceClaimResult> ClaimDeviceAsync(DeviceClaimRequest request, CancellationToken ct);
    Task<IReadOnlyList<DeviceSummary>> ListDevicesAsync(AuthSession session, CancellationToken ct);
    Task<SessionAdmission> VerifySessionAsync(SessionVerifyRequest request, CancellationToken ct);
}

public interface IRendezvousGateway
{
    Task<HostRegistration> RegisterHostAsync(HostOnlineRequest request, CancellationToken ct);
    Task<HeartbeatAck> HeartbeatAsync(HeartbeatRequest request, CancellationToken ct);
    Task<SessionRoute> RequestSessionAsync(SessionRequest request, CancellationToken ct);
    IAsyncEnumerable<RendezvousEvent> Events { get; }
    Task ReportPunchResultAsync(PunchResult request, CancellationToken ct);
    Task RequestRelayAsync(RelayRequest request, CancellationToken ct);
}

public interface IRelayGateway
{
    Task<RelayBinding> BindAsync(RelayBindRequest request, CancellationToken ct);
    ValueTask SendAsync(ReadOnlyMemory<byte> ciphertext, CancellationToken ct);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken ct);
}

public interface ILanDiscovery
{
    Task<LanPeer?> FindAsync(string targetDeviceId, CancellationToken ct);
    Task<LanConnectResult> ConnectAsync(LanPeer peer, LanConnectRequest request, CancellationToken ct);
    event Action<LanPeer> PeerSeen;
}
```

- `IAuthGateway` 对应 TCP 10163；`IRendezvousGateway`、`IRelayGateway`、`ILanDiscovery` 共用同一个 `IUdpDatagramEndpoint`（首选 `0.0.0.0:47820`）。
- 同一个 socket 只能有一个接收者：由 `p2pr-core` 的 UDP demux 统一读包，先按魔数把 `P2PL` 发现帧交给 `ILanDiscovery`，其余按远端地址/上下文分发给协调事件、打洞探测或中继/对端数据；任何 gateway 不得各自并发调用 `ReceiveAsync`。
- `Events` 只投递已解码的语义事件；未知/可选事件由适配层过滤并记录。
- 所有 `*Request/*Result` 的字段以 §3 的语义目录为准；线上字段名、枚举值与错误码待核对。

---

## 2. 端到端交互时序

### 2.1 设备申领、登录与上线

```mermaid
sequenceDiagram
    participant App as 控制端 App / 安装向导
    participant Svc as 被控端 HostService
    participant Auth as 登录服务 TCP 10163
    participant RDV as 打洞协调 UDP 3478

    App->>Auth: TCP 连接 + 账号登录（已确认流程；字段待核对）
    Auth-->>App: token（30 天）、accountId
    App->>Auth: 设备申领 device.claim(deviceId, deviceName, platform, publicKey?)
    Auth-->>App: 申领成功（设备归属账号）
    App->>Svc: 本地 IPC 下发设备凭据（DPAPI 机器范围保存）
    Svc->>Auth: 使用设备凭据登录/续期（待核对）
    Auth-->>Svc: token、accountId、deviceId
    Svc->>RDV: host.online(token, deviceId, capabilities)
    RDV-->>Svc: observedEndpoint、heartbeat=10s、serverTime
    loop 每 10 秒（已确认）
        Svc->>RDV: host.heartbeat(token, deviceId, seq)
        RDV-->>Svc: ack、observedEndpoint、serverTime
    end
```

说明：

1. 设备 ID 由服务端在注册/申领时分配或确认（待核对）；客户端只校验 9 位数字格式。
2. 被控端服务需要独立于用户会话的在线身份。若服务端没有设备维度凭据/刷新接口，首版由 App 把登录 token 经本地 IPC 交给服务，30 天到期前提示用户重新登录/申领；这是已知限制（见架构文档 R11）。
3. 服务使用**同一个 UDP socket** 向协调服务注册/心跳，并用于后续打洞与数据转发；协调服务观察到的 `observedEndpoint` 必须对应这个 socket 的公网映射。

### 2.2 发起远控与准入

> 本节描述 WAN 路径。实际发起时先按 §2.6 尝试 LAN 发现/LAN 直连；LAN 无应答、超时或不可用时才进入本节的协调流程。协调服务显示目标离线也不阻止先尝试 LAN 直连。

```mermaid
sequenceDiagram
    participant C as 控制端 App
    participant RDV as 打洞协调
    participant H as 被控端 HostService

    C->>RDV: session.request(targetDeviceId, authMode, sessionMode, token, capabilities)
    alt 目标离线
        RDV-->>C: E_DEVICE_OFFLINE
    else 目标在线
        RDV->>H: session.incoming(sessionId, controllerDeviceId, authMode, sessionMode, capabilities, admissionTicket?)
        alt 同账号免密
            H->>H: 校验账号归属/准入票据（校验方式待核对）
            H-->>RDV: session.accept(sessionId)
        else 设备码 + 密码（跨账号）
            H-->>RDV: session.accept(sessionId, provisional=true)
            Note over C,H: 先建立加密路径；密码在 E2E 加密信道内校验，不经过协调/中继
        end
        RDV-->>C: session.accepted(sessionId, role=controller)
    end
```

准入规则：

- **同账号**：协调服务验证控制端 token 与目标设备归属后，向被控端下发可验证的准入信息（票据/断言）；被控端不得仅信任控制端自报的账号。若服务端不提供票据，被控端在收到请求后调用登录服务校验控制端 token 与设备归属（接口待核对）。验证失败返回 `E_SESSION_DENIED`。
- **跨账号**：协调服务只负责路由与在线判断；被控端先“临时接受”以允许打洞和 E2E 握手，**认证通过前不启动采集、不建立输入/文件/终端信道**。密码由被控端本地 scrypt 哈希校验；错误返回 `E_PASSWORD_INVALID` 并退避。
- **临时接受限流**：同一来源/同一设备同时最多 3 个 provisional 会话，每分钟最多 10 次，防止未认证请求耗尽资源。
- **观看/控制**：`sessionMode` 为 `Control` 或 `View`；被控端可在最终 `SessionProfile` 中把 `Control` 降级为 `View`，控制端必须接受。首版单会话，已有活动会话返回 `E_SESSION_BUSY`。

### 2.3 打洞直连

```mermaid
sequenceDiagram
    participant C as 控制端
    participant RDV as 打洞协调
    participant H as 被控端

    RDV->>C: punch.start(sessionId, role=controller, peerEndpoint, deadlineMs, probeToken?)
    RDV->>H: punch.start(sessionId, role=host, peerEndpoint, deadlineMs, probeToken?)
    par 同时探测
        C->>H: UDP PunchProbe(sessionId, nonce, role)（源端口=共享 UDP socket）
        H->>C: UDP PunchProbe(sessionId, nonce, role)
        H->>C: UDP PunchProbeAck(nonce)
        C->>H: UDP PunchProbeAck(nonce)
    end
    Note over C,H: 双向收到合法探测 → 直连路径可用；否则等待协调下发中继
    C->>H: E2E Hello / 认证 / 能力协商（走直连）
    C->>RDV: punch.result(sessionId, success=true)（若服务端要求，待核对）
    H->>RDV: punch.result(sessionId, success=true)（若服务端要求，待核对）
```

说明：

- 打洞探测与协调注册、后续数据必须使用同一个本地 UDP socket；否则 NAT 映射可能不同，直连失败（架构决策 D4）。
- 探测重试间隔默认 200ms，截止时间优先服从协调指令的 `deadlineMs`（客户端默认 4s，待核对）。双向确认（本端收到对端探测且收到对应 ack）才算成功，单向到达不算。
- 若服务端自行判定超时并下发中继，客户端不重复上报；若服务端要求客户端上报结果，适配层在收到 `punch.result` 响应后停止本地重试。该行为待核对。
- 首版不在同一会话内从直连热切到中继再切回；中继只作为本次建立失败或路径失效后的重连路径。

### 2.4 打洞失败自动转中继

```mermaid
sequenceDiagram
    participant C as 控制端
    participant RDV as 打洞协调
    participant R as 中继 UDP 63187
    participant H as 被控端

    Note over C,H: 打洞超时/失败（或协调判定不可达）
    RDV->>C: relay.fallback(sessionId, relayEndpoint, relayToken?, role=controller)
    RDV->>H: relay.fallback(sessionId, relayEndpoint, relayToken?, role=host)
    par 绑定中继
        C->>R: relay.bind(sessionId, role=controller, bindToken?)
        H->>R: relay.bind(sessionId, role=host, bindToken?)
        R-->>C: relay.bind.ok(sessionId, peerReady?)
        R-->>H: relay.bind.ok(sessionId, peerReady?)
    end
    C->>R: relay.data(sessionId, E2E 密文)
    R->>H: 转发密文（不解析载荷）
    H->>R: relay.data(sessionId, E2E 密文)
    R->>C: 转发密文
    Note over C,H: 中继上运行与直连相同的 ARQ/多路复用/E2E 握手
    loop 中继路径活跃期间每 20 秒
        C->>R: 保活（控制帧）
        H->>R: 保活（控制帧）
    end
```

说明：

- 中继空闲 2 分钟清理 session（已确认）；客户端在控制信道每 20 秒发保活，远小于 2 分钟。保活帧在 wire 上的形式待核对。
- 若直连已经建立并开始握手，晚到的 `relay.fallback` 应忽略（不再绑定中继）；若同时到达，优先使用已确认双向连通的直连路径。
- 中继只看到 `sessionId`、端点与密文；E2E 加密在进入中继前完成。中继绑定鉴权字段待核对。
- 绑定失败（`E_RELAY_UNAVAILABLE` 等）最多重试 2 次，随后向用户报错并结束会话，不无限重试。
- 若首版没有“会话中申请中继”的服务端接口，路径失效时由控制端重新发起一次新会话，重新走 `session.request → punch → relay.fallback`。
- LAN 发现/直连失败的回退也进入本节之后的打洞流程；LAN 直连本身不经过协调服务。

### 2.5 对端 E2E 握手、准入与会话启动

```mermaid
sequenceDiagram
    participant C as 控制端
    participant H as 被控端

    C->>H: PeerHello(version, sessionId, deviceId, ephemeralPub, nonce, identitySig)
    H->>C: PeerHelloAck(version, sessionId, deviceId, ephemeralPub, nonce, identitySig)
    Note over C,H: X25519 ECDH + HKDF → 双向会话密钥；后续报文 AEAD 加密、带序号防重放
    alt 同账号
        C->>H: PeerAuth(kind=account, token 或 admissionTicket, sessionId)
        H->>H: 校验准入（服务端断言或向登录服务复核，待核对）
    else 设备码 + 密码
        C->>H: PeerAuth(kind=deviceCode, deviceCode, password)
        H->>H: 校验本地 scrypt 哈希；失败限流
    end
    H->>C: PeerAuthResult(ok, sessionMode)
    C->>H: Capabilities(protocolVersion, codecs, decodeCaps, features, displays, input)
    H->>C: SessionProfile(selectedMode, codec, profile/level, resolution, fps, bitrate, displayId, features)
    C->>H: SessionStart(profileAck)
    H->>C: 首帧 IDR（信道 1，前置 SPS/PPS）
```

要求：

- E2E 握手必须在任何媒体/输入/文件/终端数据之前完成；握手失败直接断开。
- 同账号准入失败、密码错误、协议版本不兼容、模式不被接受，均返回明确错误并关闭；不允许“降级为无认证”。
- `PeerAuth` 中的密码只出现在 E2E 加密信道内；被控端只比较 scrypt 哈希，使用恒定时间比较。
- 能力协商结果由被控端最终确定；控制端只接受能力交集内的值。切换编码/分辨率/缩放后重新协商并请求 IDR。

### 2.6 局域网发现与 LAN 直连（新增）

**路径优先级**：`LAN Direct > WAN Direct（协调打洞）> Relay`。LAN 直连不依赖协调服务分配 `sessionId`，由控制端生成 128-bit 随机 `sessionId`；被控端仍执行完整的 E2E 认证与准入，认证通过前不启动采集。

```mermaid
sequenceDiagram
    participant C as 控制端 App
    participant LAN as 局域网 UDP 47820
    participant H as 被控端 HostService
    participant RDV as 打洞协调

    Note over C,H: 优先 LAN 直连；失败回退 WAN 打洞/中继
    C->>LAN: lan.query(targetDeviceId, nonce) 广播/组播（t=0/250/500ms）
    LAN->>H: 转发查询
    H->>H: 目标匹配？策略允许？Private/Domain？限流？
    H-->>C: lan.reply(deviceId, nonce, hostNonce, dataPort, pubKey, sig) 单播
    C->>C: 验签 + 校验设备公钥（服务端注册值/TOFU 缓存）
    alt 身份未验证
        C->>C: 不发送 token/密码；回退 WAN
    else 身份不匹配
        C->>C: 终止并告警“设备身份校验失败”
    else 身份可信
        C->>H: lan.connect(sessionId(C 生成), controllerDeviceId, ephemeralPub, nonce, sig, authMode)
        H-->>C: peer.hello.ack(sessionId, deviceId, ephemeralPub, nonce, sig, accepted)
        Note over C,H: X25519/HKDF + AEAD；与 WAN 相同
        C->>H: peer.auth(token/票据 或 deviceCode+password)（AEAD 内）
        H-->>C: peer.auth.result(ok, sessionMode)
        C->>H: session.capabilities → session.profile → session.start
        H-->>C: 首帧 IDR（信道 1）
    end
    alt 发现无应答 / 直连超时 / 主机禁用 LAN / 身份未验证
        C->>RDV: session.request → punch.start → (relay.fallback)
        Note over C,H: 后续流程同 §2.2~§2.4；认证被拒/忙不进入回退
    end
```

说明：

1. **发现窗口**：`lan.query` 在 t=0/250/500ms 发送，800ms 内无合法应答即结束发现并进入 WAN 流程；不发送被动 announce，不枚举局域网设备。
2. **LAN 建链超时**：`lan.connect` → `peer.hello.ack` 默认 1200ms（重试间隔 200ms）；重试复用同一 `sessionId`/`nonce`，被控端幂等处理；超时作废缓存并回退 WAN。准入（同账号服务端复核/密码校验）最长 5s，不计入路径超时。
3. **身份优先**：未验证设备公钥时不得发送 `peer.auth`；公钥不匹配时终止，不得静默回退。首次 LAN-only 且无服务端公钥/TOFU 缓存时，默认回退 WAN。
4. **回退边界**：`E_LAN_DISABLED`、`E_LAN_UNREACHABLE`、`E_LAN_IDENTITY_UNVERIFIED`、无应答/超时 → WAN；`E_LAN_IDENTITY_MISMATCH` → 终止告警；`E_PASSWORD_INVALID`、`E_SESSION_DENIED`、`E_SESSION_BUSY`、`E_NO_ACTIVE_DESKTOP` → 停止报错，不回退。
5. **协调不可用**：LAN 直连不经过协调服务；若协调不可用但登录服务可用，同账号仍可由被控端向登录服务复核后建立 LAN 会话（接口待核对）；跨账号依赖本地密码哈希。
6. **放弃 LAN**：控制端决定回退 WAN 时向被控端发 `session.stop` 释放 provisional 会话；被控端 3s 超时也会自动释放。
7. **多网卡/Public 网络**：只在本机 Private/Domain IPv4 接口收发；Public 网络不监听、不应答；端口绑定失败回退临时端口并禁用被控端 LAN 应答，WAN 不受影响。

### 2.7 剪贴板同步（新增）

```mermaid
sequenceDiagram
    participant C as 控制端 App
    participant H as 被控端 HostService/Agent

    C->>H: session.capabilities(clipboard) / session.profile
    H-->>C: clipboard.state(policy, directions, text/image, limits)
    Note over C,H: 示例：控制端本地复制 → 被控端；反向流程对称
    C->>C: 监听剪贴板 + 去抖 150ms
    C->>C: 检查排除格式/大小/敏感分类/策略/去重
    alt 超限、敏感或策略禁止
        C->>C: 本地提示，不发送
    else 允许发送
        C->>H: ClipboardFrame(Text/Image, clipboardId, hash, chunks) [信道 5]
        H->>H: 校验策略/去重/重组/长度/哈希
        H->>H: 写入剪贴板；记录 lastAppliedRemoteHash 与序列号
        Note over H: 本地监听看到相同哈希/序列号，抑制回送
        H-->>C: clipboard.error（仅失败时）
    end
```

说明：

1. 能力协商与策略：`session.capabilities` 必须包含 `clipboard`；主机在 `session.profile`/`clipboard.state` 返回 `policy`、方向、文本/图片开关与上限。主机策略为 `Off` 或任一方关闭时，不发送/不应用数据。
2. 数据只走信道 5；控制与权限消息（`clipboard.state` / `clipboard.set` / `clipboard.error`）走信道 0。信道 5 可靠有序，分片 ≤64 KiB；接收端按 `clipboardId` 重组并校验 SHA-256。
3. 循环抑制：发送端忽略 `lastSentHash`/`lastAppliedRemoteHash`；接收端应用远端内容后记录哈希与剪贴板序列号，本地监听抑制一次；收到 `sourceDeviceId == 本机` 的帧丢弃；LRU 256 条/10 分钟去重。
4. 敏感内容：尊重 Windows 排除格式；本地分类器命中时默认不自动发送；显式发送需 `sensitiveAllowed=true` 且帧带 `SENSITIVE` 标志；内容与哈希不写日志。
5. 失败：超限/格式不支持/敏感拦截/写入失败分别返回 `E_CLIPBOARD_*`；不破坏原剪贴板，不自动重放。

### 2.8 端口映射（新增）

```mermaid
sequenceDiagram
    participant L as 本地客户端
    participant C as 控制端 App
    participant H as 被控端 HostService/Agent
    participant T as 被控端目标 127.0.0.1:port

    C->>C: 绑定 localBind:localPort（默认 127.0.0.1）
    C->>H: portmap.add(configId, remoteHost, remotePort, protocol=tcp)
    H->>H: 策略检查/本地用户审批（Ask/AllowList）
    alt 拒绝/策略关闭
        H-->>C: portmap.add.result(ok=false, code=E_PORTMAP_DENIED)
        C->>C: 关闭本地监听，显示原因
    else 允许
        H-->>C: portmap.add.result(ok=true, mappingId)
        L->>C: TCP 连接 localBind:localPort
        C->>H: PortMapFrame(Open, mappingId, streamId) [信道 6]
        H->>T: TCP 连接（5s 超时）
        alt 目标可达
            H-->>C: PortMapFrame(OpenOk, window=262144)
            C->>H: Data；H->>T: 转发
            T->>H: 数据；H->>C: Data；C->>L: 转发
            Note over C,H: WindowUpdate 流控；Fin 半关闭；Rst 异常终止
        else 目标拒绝/超时/不允许
            H-->>C: PortMapFrame(OpenErr, code)
            C->>L: 关闭/重置本地连接；UI 显示原因
        end
    end
```

说明：

1. 控制端先绑定本地监听，再向主机申请；绑定失败直接提示 `E_PORTMAP_LOCAL_BIND_FAILED`，不向主机发请求。主机拒绝时关闭监听，映射保持禁用。
2. 数据只走信道 6（多流复用），映射控制走信道 0；`mappingId` 由被控端分配 `u16`，`streamId` 由控制端分配 `u32`；不新增 socket。
3. 默认仅回环：控制端监听 `127.0.0.1`、主机目标 `127.0.0.1`；非回环需显式授权 + 白名单；主机目标连接由 Agent 交互用户执行，禁止 SYSTEM。
4. 限额：16 映射/会话、16 流/映射、64 流/会话；单帧 ≤16 KiB；每流窗口 256 KiB；目标连接超时 5s；停用/断线时 RST 并关闭监听。
5. 失败：主机拒绝/目标拒绝/超时/不允许/超限分别映射到 `E_PORTMAP_*`；本地连接关闭并显示具体目标与原因。

---

## 3. 语义消息目录（草案）

> 下列消息名与字段均为**客户端语义提案**；除特别标注“流程已确认”外，服务端是否支持、真实字段与编码均待服务端源码入库后核对。

### 3.1 通用语义信封（客户端内部，不是线上格式）

```text
Message {
  version: uint16          // 客户端内部协议版本，首版 1
  type: string             // 如 "session.request"
  requestId: uint64        // 请求/响应关联；事件为 0
  sessionId?: string
  tsMs: int64              // UTC 毫秒
  payload: object
}
```

### 3.2 登录服务（TCP 10163）

| 语义消息 | 方向 | 关键字段（草案） | 状态/说明 |
|---|---|---|---|
| `account.register` | C→S / S→C | `username, password, ...` → `accountId` | 注册流程已确认；字段、是否需邮箱/邀请码待核对 |
| `auth.login` | C→S / S→C | `account, password, deviceId?, clientVersion, platform` → `token, expiresAt, accountId, deviceId?` | 登录/token 30 天已确认；帧格式与字段待核对 |
| `auth.logout` | C→S | `token` | 提案；是否存在待核对 |
| `token.refresh` | C→S / S→C | `token` → `token, expiresAt` | 提案；30 天到期后的续期方式待核对 |
| `device.claim` | C→S / S→C | `token, deviceId, deviceName, platform, publicKey?` → `accountId, deviceId` | 申领流程已确认；字段与公钥支持待核对 |
| `device.list` | C→S / S→C | `token` → `devices[{deviceId, name, platform, online?, lastSeen?, publicKey?}]` | 同账号设备列表所需；接口是否存在待核对 |
| `device.password.set` | C→S 或本地 | `token, deviceId, password` 或本地哈希 | 密码校验位置待核对；客户端不假设服务端存明文 |
| `session.verify` | H→S / S→H | `token(控制端), sessionId, controllerDeviceId, targetDeviceId` → `admitted, sessionMode, reason?` | 同账号准入的服务端复核兜底；接口是否存在待核对 |
| `device.credential.issue` | C→S / S→C | `token, deviceId` → `deviceCredential, expiresAt` | 服务常驻凭据；是否存在待核对 |

### 3.3 打洞协调（UDP 3478）

| 语义消息 | 方向 | 关键字段（草案） | 状态/说明 |
|---|---|---|---|
| `host.online` | H→RDV / RDV→H | `token, deviceId, clientVersion, capabilities, localEndpoints?` → `observedEndpoint, heartbeatMs=10000, serverTime` | 上线登记已确认；字段/是否返回 observedEndpoint 待核对 |
| `host.heartbeat` | H→RDV / RDV→H | `token, deviceId, seq` → `ack, observedEndpoint?, serverTime?` | 10 秒心跳已确认；报文格式待核对 |
| `host.offline` | H→RDV | `token, deviceId, reason` | 提案；优雅下线可选 |
| `session.request` | C→RDV / RDV→C | `token, targetDeviceId, authMode(account/deviceCode), sessionMode(control/view), capabilities, requestNonce` → `sessionId, state` | 发起流程已确认；字段/sessionId 生成方待核对 |
| `session.incoming` | RDV→H | `sessionId, controllerDeviceId, controllerAccountId?, authMode, sessionMode, capabilities, admissionTicket?` | 提案；准入票据是否存在待核对 |
| `session.accept` | H→RDV | `sessionId, provisional?, sessionMode?` | 提案；字段待核对 |
| `session.reject` | H→RDV | `sessionId, code, reason?` | 提案；错误码待核对 |
| `session.accepted` | RDV→C | `sessionId, role, state` | 提案；字段待核对 |
| `session.rejected` | RDV→C | `sessionId, code, reason?` | 提案；字段待核对 |
| `punch.start` | RDV→C/H | `sessionId, role, peerDeviceId, peerEndpoint(s), peerPublicKey?, deadlineMs, probeToken?` | 互发打洞指令已确认；字段/超时/多候选待核对 |
| `punch.result` | C/H→RDV | `sessionId, success, observedPeerEndpoint?, reason?` | 提案；服务端是否需要上报待核对 |
| `relay.fallback` | RDV→C/H | `sessionId, role, relayEndpoint, relayToken?, deadlineMs` | 失败自动下发中继地址已确认；字段待核对 |
| `session.cancel` | C/H→RDV | `sessionId, reason` | 提案；字段待核对 |
| `session.relay.request` | C/H→RDV | `sessionId, reason` → `relay.fallback` | 提案；会话中申请中继是否存在待核对 |
| `device.presence` | C→RDV / RDV→C | `deviceIds[]` → `[{deviceId, online, lastSeen?}]` | 提案；设备卡片在线状态可用；接口待核对 |

### 3.4 中继（UDP 63187）

| 语义消息 | 方向 | 关键字段（草案） | 状态/说明 |
|---|---|---|---|
| `relay.bind` | C/H→R | `sessionId, role, bindToken?, deviceId?` | 转发已确认；绑定/鉴权字段待核对 |
| `relay.bind.ok` | R→C/H | `sessionId, peerReady?, expiresInMs?` | 提案；字段待核对 |
| `relay.data` | C/H↔R | `sessionId, payload(opaque E2E 密文)` | 转发已确认；头格式/是否带序号待核对 |
| `relay.unbind` | C/H→R | `sessionId, reason` | 提案；字段待核对 |
| `relay.error` | R→C/H | `code, sessionId?` | 提案；错误码待核对 |

中继约束：不解析 `payload`；不重传/不排序（由 ARQ 负责）；不修改密文；单包大小与 MTU 待核对。

### 3.5 对端控制信道（信道 0）

| 语义消息 | 方向 | 关键字段（草案） | 说明 |
|---|---|---|---|
| `peer.hello` / `peer.hello.ack` | 双向 | `version, sessionId, deviceId, ephemeralPub, nonce, identitySig, timestamp`；ack 额外 `accepted, code?` | E2E 握手；签名覆盖双方 nonce 与 sessionId；LAN 入口用 `lan.connect`，ack 复用本消息 |
| `peer.auth` / `peer.auth.result` | C→H / H→C | `kind(account/deviceCode), token?/ticket?, deviceCode?, password?` → `ok, sessionMode, code?` | 密码只在加密信道内 |
| `session.capabilities` / `session.profile` / `session.start` | C→H / H→C / C→H | 见 §4.1 | 能力交集由被控端确认 |
| `video.keyframe.request` | C→H | `reason, frameId?` | 缺口/解码失败/首帧 |
| `video.config` | H→C | `codec, profile, level, width, height, fps, bitrate, extradataBase64` | 编码/分辨率变化时重发，后随 IDR |
| `display.list` / `display.set_mode` / `display.set_scale` | C↔H | `displays[]`；`displayId, width, height, refreshHz`；`displayId, dpi` | 分辨率/缩放设置；失败返回明确错误 |
| `virtual_display.set` | C→H | `enabled, width, height, refreshHz, mode(primaryMirror/extend)` | 仅服务可应用；无驱动返回 `E_FEATURE_UNAVAILABLE` |
| `monitor.power.set` | C→H | `displayId, on` | DDC/CI 优先；失败返回 `E_MONITOR_CONTROL_UNSUPPORTED` |
| `cursor.shape` / `cursor.position` | H→C | `shapeId, width, height, hotspotX, hotspotY, rgbaBase64`；`x, y, visible, monitorId` | 光标本地叠加 |
| `wallpaper.get` / `wallpaper.data` | C→H / H→C | `maxWidth, maxHeight` → `hash, width, height, jpegBase64` | 认证后返回；跨账号未认证拒绝 |
| `ping` / `pong` / `stats` | 双向 | `nonce`；`rttMs, fps, bitrate, encodeMs, decodeMs, path, idrCount` | 路径探测/可观测 |
| `session.stop` | 双向 | `reason` | 正常结束/本地用户断开 |

### 3.6 局域网发现与 LAN 入口（新增，UDP 47820）

| 语义消息 | 方向/载体 | 关键字段（草案） | 状态/说明 |
|---|---|---|---|
| `lan.query` | C→LAN 广播/组播，UDP 47820，明文 | `magic="P2PL", version, type=Query, flags, nonce, targetDeviceId(9 位), timestampMs, dataPort` | 新增；35B；定向查询，不枚举设备；不进入 mux/ARQ |
| `lan.reply` | H→C 单播，UDP 47820，明文+签名 | `deviceId, nonce(回显), hostNonce, timestampMs, dataPort, capabilities, identityPubKey, signature` | 新增；143B；仅目标匹配/Private/Domain/策略允许时回复；不含账号/token/密码 |
| `lan.connect` | C→H 单播，UDP 47820，签名 | `version, flags, sessionId(128-bit, C 生成), controllerDeviceId, authMode, nonce, timestampMs, ephemeralPub, identityPubKey, signature` | 新增；LAN 版 `peer.hello`；不携带 token/密码；失败按 §2.6 回退或终止 |
| `peer.hello.ack` | H→C，UDP 47820 | `sessionId, deviceId(host), ephemeralPub(host), nonce(host), accepted, code?, identitySig` | **复用**；接受/拒绝 LAN 会话；拒绝可带 `E_LAN_DISABLED` / `E_SESSION_BUSY` / `E_VERSION_UNSUPPORTED` |
| `peer.auth` / `peer.auth.result` | C↔H，E2E AEAD 内 | 同 §3.5 | **复用**；密码/token 只允许在加密后发送 |
| `session.capabilities` / `session.profile` / `session.start` | C↔H，信道 0 | 同 §3.5；`SessionProfile` 可带 `path=lan` | **复用**；不新增媒体信道 |
| `session.stop` | C↔H | `reason` | **复用**；放弃 LAN 尝试/正常结束，释放 provisional 会话 |
| 信道 0~6 | LAN/WAN 共用 | 同 §4.1 | **复用**；LAN 与 WAN 只差路径，不差信道语义 |

> `lan.query` / `lan.reply` 不是 mux 信道，也不经过 ARQ；`lan.connect` 是 LAN 路径上的第一个签名报文，之后进入与 WAN 相同的 E2E 握手。服务端协调消息（`session.request` / `punch.start` / `relay.fallback`）在 LAN 失败回退时原样复用。

### 3.7 剪贴板控制消息（信道 0）

| 语义消息 | 方向 | 关键字段（草案） | 说明 |
|---|---|---|---|
| `clipboard.state` | H→C | `policy(off/ask/allow), hostToController, controllerToHost, text, image, sensitiveAllowed, maxTextBytes, maxImageBytes, maxImagePixels` | 会话启动、策略变化、用户撤销时发送 |
| `clipboard.set` | C→H | `enabled, allowText?, allowImage?` | 控制端请求开关/内容类型；不能覆盖主机 `Off`/敏感限制 |
| `clipboard.set.result` | H→C | `enabled, policy, code?` | 主机批准/拒绝；`Ask` 时由主机本地用户确认后返回 |
| `clipboard.error` | H→C 或 C→H | `code, clipboardId?` | 写入失败/被拒/超限/敏感拦截；不含内容与哈希 |
| `ClipboardFrame` | C↔H，信道 5 | 见 §9.8 | 文本/图片/清空；可靠有序 |

### 3.8 端口映射控制消息（信道 0）

| 语义消息 | 方向 | 关键字段（草案） | 说明 |
|---|---|---|---|
| `portmap.policy` | H→C | `policy(off/ask/allowList), allowNonLoopbackTargets, maxMappings, maxStreamsPerMapping, maxTotalStreams` | 会话启动/策略变化时发送 |
| `portmap.add` | C→H | `configId, name?, remoteHost, remotePort, protocol(tcp), maxStreams?` | 控制端已成功绑定本地监听后发送；主机审批 |
| `portmap.add.result` | H→C | `ok, mappingId?, code?, reason?` | 成功分配会话内 `mappingId`；拒绝返回错误码 |
| `portmap.enable` / `portmap.disable` | C→H | `mappingId` | 启用/停用；停用时主机关闭活动目标连接 |
| `portmap.enable.result` / `portmap.disable.result` | H→C | `mappingId, ok, code?` | 结果；主机 `Ask` 可能重新审批 |
| `portmap.remove` / `portmap.remove.result` | C→H / H→C | `mappingId` → `ok, code?` | 删除会话映射 |
| `portmap.state` | H→C | `mappingId, state(enabled/disabled/error), activeStreams, bytesIn, bytesOut, lastError?` | 状态/统计/错误推送 |
| `portmap.error` | H→C | `mappingId?, streamId?, code, message?` | 目标拒绝/超时/策略变更等 |
| `PortMapFrame` | C↔H，信道 6 | 见 §9.9 | 多流复用数据帧；可靠有序 |

> 剪贴板与端口映射均复用现有 Mux/ARQ/E2E 与信道 0 控制消息；新增的只是逻辑信道 5/6 与上述语义消息，不新增 UDP/TCP 服务端协议。所有帧字段与上限为客户端提案，需与最终实现/抓包对齐。

---

## 4. 关键协商与数据格式

### 4.1 能力协商

```json
{
  "protocolVersion": 1,
  "clientVersion": "0.1.0",
  "platform": "windows",
  "codecs": ["h264", "hevc"],
  "decode": { "maxWidth": 3840, "maxHeight": 2160, "maxFps": 60, "hardware": true },
  "features": {
    "virtualDisplay": true,
    "monitorOff": true,
    "resolutionScale": true,
    "fileTransfer": true,
    "terminal": true,
    "viewOnly": true,
    "wallpaper": true,
    "multiMonitorSwitch": true,
    "lanDirect": true,
    "lanDiscovery": true,
    "clipboard": true,
    "portMapping": true
  },
  "clipboard": {
    "text": true,
    "image": true,
    "maxTextBytes": 1048576,
    "maxImageBytes": 8388608,
    "maxImagePixels": 16000000,
    "maxImageSide": 8192,
    "formats": ["text/plain;charset=utf-8", "image/png"]
  },
  "portMapping": {
    "protocols": ["tcp"],
    "maxMappings": 16,
    "maxStreamsPerMapping": 16,
    "maxTotalStreams": 64,
    "maxChunkBytes": 16384,
    "windowBytes": 262144
  },
  "displays": [
    { "id": "\\\\.\\DISPLAY1", "width": 2560, "height": 1600, "scale": 125, "primary": true, "virtual": false }
  ],
  "input": { "keyboard": true, "mouse": true, "absolute": true, "relative": true }
}
```

`SessionProfile`（被控端最终决定，控制端确认）：

```json
{
  "sessionMode": "control",
  "codec": "h264",
  "profile": "high",
  "level": "5.2",
  "width": 3840,
  "height": 2160,
  "fps": 60,
  "bitrateKbps": 30000,
  "encoder": "hardware",
  "displayId": "\\\\.\\DISPLAY1",
  "path": "lan",
  "features": ["fileTransfer", "terminal", "virtualDisplay", "monitorOff", "wallpaper", "clipboard", "portMapping"]
}
```

规则：

- 只选择双方交集的编码与特性；`hevc` 必须双方硬解支持，否则回落 `h264`。
- `fps/分辨率/码率` 受编码器能力、网络路径（LAN 直连/WAN 直连/中继）与实测帧时间约束；中继模式默认限制码率并允许自动降档。
- `lanDirect` / `lanDiscovery` 为能力位；任一方不支持或策略关闭时直接走 WAN，不影响既有流程。
- `clipboard` / `portMapping` 为能力位；主机策略为 `Off` 或任一方不支持时，对应信道 5/6 不建立；`View` 模式默认不启用剪贴板/端口映射。
- 剪贴板/端口映射的具体上限取双方交集；被控端可在 `SessionProfile` 中下调（例如中继模式限制图片大小/流数）。
- `SessionProfile.path` 可为 `lan` / `wan` / `relay`（仅诊断/UI 展示，不改变信道语义）。
- `View` 模式不得建立信道 2/3/4/5/6；`SessionProfile.sessionMode` 由被控端最终决定。
- 能力 JSON 是客户端对端协议提案；服务端消息字段不沿用此结构。

### 4.2 对端 E2E 安全

| 项 | 提案 |
|---|---|
| 设备身份 | 安装时生成 Ed25519 长期密钥；公钥随 `device.claim` 注册（服务端是否支持待核对）；否则 TOFU + 指纹缓存 |
| 会话密钥 | 每次会话生成 X25519 临时密钥；`PeerHello` 签名覆盖 `sessionId + 双方 deviceId + 双方 nonce + ephemeralPub + timestamp`；HKDF-SHA256 派生双向密钥 |
| 报文加密 | AEAD（提案 ChaCha20-Poly1305；若复用 RustDesk 现有 NaCl 实现，保持同等安全属性）；nonce 含方向与 64 位序号；接收端防重放窗口 |
| 密钥更新 | 单会话密钥用尽前不重用 nonce；会话重连必须重新握手，不复用旧会话密钥 |
| 密码 | 只在 E2E 加密后的 `peer.auth` 中发送；被控端本地 scrypt 哈希恒定时间比较；失败指数退避 |
| token | 仅发往登录/协调服务；若服务端无 TLS，token 在公网可被窃听，属 P0 风险，必须由服务端加 TLS 或可信隧道解决 |
| 中继 | 只看到密文与路由元数据；不得要求客户端上传明文或会话密钥 |
| LAN 发现 | `lan.query`/`lan.reply` 为明文 UDP，只含设备码、在线状态、dataPort、能力位、Ed25519 公钥与签名；不含账号、token、密码、壁纸、设备名；Public 网络禁用；限流防放大 |
| LAN 身份 | 控制端先验证 `lan.reply` 签名并比对服务端注册公钥或 TOFU 缓存；未验证不得发 `peer.auth`，回退 WAN；公钥不匹配终止告警 |
| LAN 数据 | `lan.connect`/`peer.hello.ack` 后与 WAN 完全相同的 X25519/HKDF/AEAD 会话加密；不因同局域网降级为明文或跳过准入 |

### 4.3 准入时序的待核对点

1. 同账号：协调服务是否下发可验证票据？被控端是否需要向登录服务复核？若两者都没有，同账号免密无法安全实现，必须补服务端能力。
2. 跨账号：设备密码哈希保存在被控端本地还是服务端？若服务端保存，`device.password.set` 与校验接口待核对；若本地保存，按本文流程。
3. 临时接受阶段是否允许协调服务下发打洞指令？若协调要求先 accept 再 punch，`provisional=true` 的 accept 必须被服务端接受。
4. 会话中路径失效：是否支持 `session.relay.request`；不支持则客户端以新会话重连。
5. 设备公钥是否随 `device.claim` 注册并在 `device.list` / `punch.start` 返回；若没有，LAN 首次连接只能回退 WAN 或 TOFU。

### 4.4 局域网身份校验与准入

| 步骤 | 控制端（发起 LAN） | 被控端（接受 LAN） |
|---|---|---|
| 1. 发现 | 发 `lan.query`；校验收到的 `lan.reply` 中 `deviceId` 匹配、`nonce` 回显、时间戳在 ±30s 内、签名有效 | 仅当目标 `deviceId` 匹配、`LanDiscoveryMode` 允许、网络为 Private/Domain、未超限流时回复 |
| 2. 主机身份 | 按优先级校验 `identityPubKey`：服务端注册公钥 > TOFU 缓存；无可用公钥→回退 WAN；不匹配→终止告警 | 不参与（主机无需证明给自身） |
| 3. 发起连接 | 发 `lan.connect`（`sessionId` 128-bit 随机、临时 X25519 公钥、nonce、controller 身份签名、authMode）；不携带 token/密码 | 校验签名/时间戳/限流；创建 provisional 会话（最多 3 个）；回 `peer.hello.ack` |
| 4. E2E | 用 `peer.hello.ack` 的主机临时公钥派生密钥；后续 AEAD 加密 | 同左；AEAD 建立前不接收任何媒体/输入/文件/终端帧 |
| 5. 准入 | 在 `peer.auth` 发送账号 token/票据，或设备码+密码 | 同账号：校验票据或向登录服务复核；跨账号：本地 scrypt 哈希恒定时间比较；失败退避 |
| 6. 启动 | 收 `peer.auth.result` 后发 `session.capabilities` | 返回 `session.profile`；`session.start` 后启动采集，首帧 IDR |

规则：

- **不信任 LAN 来源**：不因源 IP 在私网而跳过签名、身份校验或准入；`LanDiscoveryMode` 仅控制“是否应答/允许哪种 authMode”，不是免认证。
- **不发送凭据给未验证主机**：设备公钥未验证（无服务端公钥且无 TOFU）时，控制端不得发送 `peer.auth`；默认回退 WAN，由 WAN 流程建立首次信任并缓存公钥。可选“6 位指纹人工确认”后续再做。
- **不暴露敏感信息**：发现应答不含账号、token、密码、设备名、壁纸；`lan.query` 也不带控制端账号/设备名。
- **限流与防 DoS**：`lan.query` 不建状态；`lan.connect` 才建 provisional；provisional 并发 3、每分钟 10 次；失败退避；被控端可随时关闭 LAN 发现。
- **公钥不匹配**：视为安全事件，终止本次连接并提示；不得自动回退到 WAN 继续发送凭据。
- **协调服务不可用**：LAN 直连仍可工作，但同账号准入需登录服务复核（待核对）；跨账号依赖本地密码哈希。若登录服务也不可达，仅跨账号+本地密码可尝试，否则报错。

### 4.5 剪贴板策略、上限与循环抑制

| 项 | 提案 |
|---|---|
| 主机策略 | `ClipboardPolicy`: `Off` / `Ask` / `Allow`；方向 `hostToController`、`controllerToHost`；类型 `text`、`image`；`sensitiveAllowed=false` 默认 |
| 默认值 | 同账号 `Allow`（敏感仍拦截）；跨账号 `Ask`；`View` 模式关闭；控制端可本地关闭 |
| 文本上限 | 1 MiB UTF-8；超限不发送、不截断 |
| 图片上限 | PNG ≤8 MiB；≤16,000,000 像素；单边 ≤8192；超限不发送、不缩放 |
| 分片/重组 | 信道 5，单帧载荷 ≤64 KiB；最多 2 个并发 `clipboardId`；重组超时 10s |
| 格式优先级 | 同时存在图片与文本时优先图片；只同步一个逻辑内容 |
| 去重 | `clipboardId` + SHA-256 `contentHash` + `sourceDeviceId`；LRU 256 条/10 分钟 |
| 循环抑制 | 发送端忽略 `lastSentHash`/`lastAppliedRemoteHash`；接收端应用后记录哈希与剪贴板序列号，本地监听抑制一次；不转发远端应用内容；丢弃 `sourceDeviceId==本机` 帧 |
| 并发复制 | 两端同时复制时以到达顺序为准，后到覆盖先到；不形成循环 |
| 敏感内容 | 尊重 `ExcludeClipboardContentFromMonitorProcessing`、`Clipboard Viewer Ignore`、`CanIncludeInClipboardHistory=0`；分类器命中默认不自动发送；显式发送需 `sensitiveAllowed=true` 且带 `SENSITIVE` 标志 |
| 留存 | 内容/哈希不写日志、不落盘；重组缓冲用完清零；会话结束清空缓存；可选断开清空剪贴板默认关闭 |
| 失败 | 写入重试 3 次（50ms）；失败返回 `E_CLIPBOARD_BUSY`；哈希/分片错误丢弃不写入 |

### 4.6 端口映射访问控制与资源限制

| 项 | 提案 |
|---|---|
| 主机策略 | `PortMappingPolicy`: `Off` / `Ask` / `AllowList`；默认 `Ask`；`AllowList` 仅允许预配置 `(remoteHost, remotePort)` |
| 默认监听 | 控制端 `localBind=127.0.0.1`；`localPort=0` 自动分配；非回环需显式开启 + `allowedClients` CIDR 白名单 |
| 默认目标 | `remoteHost=127.0.0.1`；非回环目标默认拒绝，需主机显式允许并提示风险；禁止任意 `remoteHost` 透传 |
| 执行上下文 | 被控端 Agent 交互用户连接目标；HostService 只做策略/转发；禁止 SYSTEM 连接；控制端本地监听在 App 用户进程 |
| 协议 | 首版仅 TCP；UDP 映射不在首版 |
| 并发上限 | 16 映射/会话；16 流/映射；64 流/会话；监听 backlog 64 |
| 流控 | 单帧载荷 ≤16 KiB；每流窗口 256 KiB；`WindowUpdate` 补充；信道 6 公平调度 |
| 生命周期 | 控制端先绑定本地端口再 `portmap.add`；主机审批后返回 `mappingId`；停用/断线关闭监听并 RST 活动流；重连不自动恢复 |
| 权限撤销 | 主机本地用户可一键关闭全部映射；HostService 推送 `portmap.state/error`；控制端立即停止监听/关闭连接 |
| 失败提示 | 本地绑定失败、主机拒绝、目标拒绝/超时/不允许、限额、主机停用分别映射到 `E_PORTMAP_*`；UI 显示目标与原因 |

---

## 5. 定时器与默认值

> 规则：服务端指令带超时/截止时间时，**以服务端为准**；下表客户端默认值仅用于服务端未提供或用于本地保护。

| 项 | 默认值 | 状态 |
|---|---|---|
| 设备 ID 长度 | 9 位数字 | 已确认 |
| token 有效期 | 30 天 | 已确认 |
| LAN 发现/数据端口 | `47820/UDP`（可配置；与数据共用） | 提案 |
| LAN 查询发送 | t=0、250ms、500ms，共 3 次；发现窗口 800ms | 提案 |
| LAN 直连探测 | 1200ms；重试间隔 200ms | 提案 |
| LAN 准入等待 | 最长 5s（不计入路径超时） | 提案 |
| LAN 端点缓存 TTL | 10 分钟；网络变化立即失效 | 提案 |
| LAN provisional 超时 | 3s | 提案 |
| LAN 应答限流 | 每来源 IP 20 次/秒；每设备 5 次/秒 | 提案 |
| Public 网络 LAN 策略 | 默认 Off（不监听、不应答） | 提案 |
| 剪贴板监听去抖 | 150ms | 提案 |
| 剪贴板重组超时 | 10 秒；最多 2 个并发 `clipboardId` | 提案 |
| 剪贴板去重 LRU | 256 条 / 10 分钟 | 提案 |
| 剪贴板文本/图片上限 | 文本 1 MiB；PNG 8 MiB、16,000,000 像素、单边 8192 | 提案 |
| 剪贴板分片/重试 | 64 KiB/帧；写入重试 3 次 × 50ms | 提案 |
| 端口映射目标连接超时 | 5 秒 | 提案 |
| 端口映射并发上限 | 16 映射/会话；16 流/映射；64 流/会话；backlog 64 | 提案 |
| 端口映射分片/窗口 | 16 KiB/帧；每流窗口 256 KiB | 提案 |
| 协调心跳间隔 | 10 秒 | 已确认 |
| 协调离线判定 | 连续 3 次无响应（约 30 秒） | 提案；服务端判定待核对 |
| 登录 TCP 连接超时 | 5 秒 | 提案 |
| 登录重连退避 | 1s、2s、4s、8s、16s、30s + 抖动，封顶 30s | 提案 |
| 登录连接保活 | 20 秒 | 提案；服务端空闲超时待核对 |
| 会话请求等待 | 10 秒 | 提案；服务端超时待核对 |
| 打洞截止 | 4 秒（服从 `deadlineMs`） | 提案；服务端指令待核对 |
| 打洞探测重试 | 200ms | 提案 |
| 中继绑定超时 | 3 秒，最多重试 2 次 | 提案 |
| 中继保活 | 20 秒（空闲 2 分钟清理已确认） | 提案；wire 形式待核对 |
| 路径失效判定 | 3 秒无控制/数据确认 | 提案 |
| 会话重连宽限 | 30 秒 | 提案 |
| 视频周期 IDR | 5 秒 | 提案 |
| 视频帧最大等待（目标部分可靠） | 200ms | 提案；M2c 可靠模式先不启用 |
| 临时准入并发/速率 | 3 会话 / 每分钟 10 次 | 提案 |
| 设备密码失败退避 | 1s、2s、4s…封顶 60s | 提案 |

---

## 6. 失败与重连矩阵

| 场景 | 检测 | 客户端动作 | 用户可见 | 重试 |
|---|---|---|---|---|
| 登录 TCP 连不上/返回空 | 连接超时/EOF | 指数退避重连；保留本地配置 | “登录服务不可用” | 是，封顶 30s |
| 账号或密码错误 | `E_AUTH_INVALID` | 停止重试，清空密码框 | 明确错误 | 否，用户修改后重试 |
| token 过期/无效 | `E_TOKEN_EXPIRED` | 有 refresh 则刷新；否则重新登录/重新申领 | “登录已过期” | 一次刷新后重试 |
| 协调心跳无响应 | 30s 无 ack | 标记离线，重新 `host.online`；token 被拒则重登 | 托盘/设备卡片离线 | 是，带抖动 |
| 目标设备离线（WAN 阶段） | `E_DEVICE_OFFLINE` | 结束请求（LAN 已先尝试） | “对方不在线” | 否（可手动重试） |
| 目标拒绝/忙 | `E_SESSION_DENIED` / `E_SESSION_BUSY` | 结束请求 | 原因提示 | 否 |
| 临时准入超时/过多 | 服务端/本地计数 | 拒绝新请求 | 主机提示 | 稍后 |
| LAN 发现无应答 | 800ms 内无合法 `lan.reply` | 结束发现，进入 WAN `session.request` | “正在连接” | 是，转 WAN |
| LAN 端口 47820 绑定失败 | `bind` 失败 | 数据 socket 用临时端口；被控端禁用 LAN 应答；WAN 不受影响 | 无（或设置页提示端口占用） | 否；转 WAN |
| LAN 应答身份未验证 | 无服务端公钥且无 TOFU 缓存 | **不发送 `peer.auth`**，回退 WAN | “正在连接” | 是，转 WAN |
| LAN 设备公钥不匹配 | 与服务端/TOFU 公钥不一致 | 终止并告警，不发送凭据 | “设备身份校验失败” | 否 |
| LAN 直连超时 | `lan.connect`/`peer.hello.ack` 1200ms 无进展 | 作废缓存端点，回退 WAN | “正在连接” | 是，转 WAN |
| 被控端禁用 LAN | `E_LAN_DISABLED` | 回退 WAN | 无 | 是，转 WAN |
| LAN 准入被拒/忙 | `E_PASSWORD_INVALID` / `E_SESSION_DENIED` / `E_SESSION_BUSY` | 停止并提示；不转 WAN | 明确错误 | 否（密码错误退避后可手动重试） |
| LAN provisional 超时 | 被控端 3s 未认证/未收到 `session.stop` | 释放 provisional 会话与资源 | 无 | 否 |
| Public 网络 | 网络类别为 Public | 不监听、不应答 LAN 查询；WAN 可用 | 设置页提示 LAN 不可用 | 否；转 WAN |
| LAN 会话路径中断 | 3s 无控制/数据确认 | 进入 Degraded；按重连策略重新选路（LAN→WAN→中继） | “连接中断，正在重连” | 是，宽限 30s |
| 打洞超时/失败 | 截止时间到/协调下发 | 自动绑定协调下发的中继 | “正在通过中继连接” | 服务端驱动；客户端不重复打洞 |
| 中继绑定失败 | 超时/`E_RELAY_UNAVAILABLE` | 重试 2 次后结束 | “中继不可用” | 有限 |
| 中继空闲被清理 | 无确认/保活失败 | 视为路径失效；重连或新会话 | “连接中断，正在重连” | 是，宽限 30s |
| 直连路径中断 | 3s 无确认 | 进入 Degraded；有 `session.relay.request` 则申请中继，否则新会话重连 | 状态“直连中断，正在重连” | 是，宽限 30s |
| 登录服务中途不可用 | TCP 断开/超时 | 已有 P2P 会话继续；后台重连登录/心跳 | 不打断当前远控；设备卡片可能离线 | 是 |
| 协调服务中途不可用 | UDP 无响应 | 已有直连/中继会话继续；后台重连 | 不打断当前远控 | 是 |
| 中继中途不可用 | 无确认 | 直连会话不受影响；中继会话进入重连 | “连接中断，正在重连” | 是 |
| 剪贴板被关闭/拒绝 | `clipboard.state` / `E_CLIPBOARD_DENIED` | 停止该方向；忽略在途帧 | “对方未允许剪贴板同步” | 否，用户可重试 |
| 剪贴板超限/格式不支持 | 本地检查 / `E_CLIPBOARD_TOO_LARGE` / `E_CLIPBOARD_UNSUPPORTED_FORMAT` | 不发送、不写入；不截断 | 本地提示 | 否 |
| 剪贴板敏感内容被拦截 | 分类器/排除格式 | 不发送；可显式发送（策略允许时） | 提示“可能包含敏感信息，未同步” | 否，用户确认后可发 |
| 剪贴板写入失败 | 剪贴板被占用 | 重试 3 次 ×50ms；仍失败发 `E_CLIPBOARD_BUSY` | 提示，不破坏原剪贴板 | 有限 |
| 剪贴板哈希/分片错误 | 校验失败 | 丢弃该 `clipboardId`，不写入 | 记录脱敏错误 | 否 |
| 端口映射本地绑定失败 | 绑定 `localBind:localPort` 失败 | 不向主机发请求；关闭监听 | 显示地址/端口与原因 | 否，用户改端口 |
| 端口映射被主机拒绝 | `E_PORTMAP_DENIED` | 关闭本地监听；映射保持禁用 | “对方未允许映射到 host:port” | 否，可重试审批 |
| 端口映射目标拒绝/超时 | `E_PORTMAP_TARGET_REFUSED` / `E_PORTMAP_TARGET_TIMEOUT` | 关闭本次本地连接；映射保留启用 | 显示目标与“拒绝/超时（5s）” | 可重试连接 |
| 端口映射目标不允许 | `E_PORTMAP_TARGET_NOT_ALLOWED` | 关闭本地连接 | 提示主机策略限制 | 否 |
| 端口映射超限 | `E_PORTMAP_LIMIT` | 拒绝新映射/新连接 | 提示上限 | 否 |
| 端口映射主机停用/会话中断 | `E_PORTMAP_DISABLED` / 会话断开 | 停止监听、RST 活动流 | “端口映射已停止” | 重连后手动启用 |
| Agent 崩溃/被杀 | IPC 断开 | 服务重启 Agent；重建采集并请求 IDR；超过宽限则结束 | 短暂卡顿/重连 | 是 |
| 编码器失败 | 初始化/编码错误 | 硬编→软编→降档；重启管线 | 提示当前档位 | 是，有限 |
| DXGI ACCESS_LOST | 采集返回错误 | 重新枚举输出、重建采集、重协商、IDR | 短暂黑屏/恢复 | 是 |
| 解码失败 | 解码器错误 | 重置解码器、请求 IDR；连续失败则重连 | 短暂恢复/重连 | 是 |
| 协议版本不兼容 | `E_VERSION_UNSUPPORTED` | 停止并提示升级 | “版本不兼容” | 否 |
| 未知错误码/未知消息 | 解析失败 | 记录脱敏日志与 requestId；必需消息失败则断开；可选消息忽略 | 通用错误 | 视错误而定 |

---

## 7. 错误码草案

> 以下均为客户端语义错误码；服务端真实错误码待服务端源码入库后核对，由 wire 适配层映射。未知错误统一映射为 `E_UNKNOWN` 并保留原始码供日志排查（脱敏）。

| 语义错误码 | 含义 | 可重试 | 典型处理 |
|---|---|---|---|
| `E_AUTH_INVALID` | 账号/密码错误 | 否 | 用户修改 |
| `E_TOKEN_EXPIRED` | token 过期或无效 | 刷新后一次 | 刷新/重登 |
| `E_DEVICE_NOT_CLAIMED` | 设备未申领/未绑定 | 否 | 引导申领 |
| `E_DEVICE_OFFLINE` | 目标不在线 | 否 | 提示稍后 |
| `E_DEVICE_ID_INVALID` | 不是合法 9 位设备码 | 否 | 输入校验 |
| `E_SESSION_DENIED` | 准入被拒/账号不匹配 | 否 | 提示无权限 |
| `E_SESSION_BUSY` | 被控端已有会话 | 否 | 提示忙 |
| `E_PASSWORD_REQUIRED` | 需要设备密码 | 否 | 弹出密码框 |
| `E_PASSWORD_INVALID` | 设备密码错误 | 退避后 | 提示并限流 |
| `E_RATE_LIMITED` | 请求过频 | 是（退避） | 延迟重试 |
| `E_PUNCH_FAILED` | 打洞失败 | 转中继 | 自动中继 |
| `E_RELAY_UNAVAILABLE` | 中继不可用/绑定失败 | 有限 | 重试后报错 |
| `E_LAN_DISABLED` | 被控端策略关闭 LAN 发现/直连 | 回退 WAN | 自动回退，不打扰用户 |
| `E_LAN_UNREACHABLE` | LAN 发现/直连超时或网络不可达 | 回退 WAN | 自动回退 |
| `E_LAN_IDENTITY_UNVERIFIED` | 无服务端公钥且无 TOFU 缓存，无法验证主机 | 回退 WAN | 不发送凭据；自动回退 |
| `E_LAN_IDENTITY_MISMATCH` | LAN 应答公钥与已知公钥不一致 | 否 | 终止并告警“设备身份校验失败” |
| `E_LAN_PORT_UNAVAILABLE` | 本地 47820 绑定失败，回退临时端口/禁用 LAN 应答 | 否 | 记录；WAN 可用 |
| `E_CLIPBOARD_DISABLED` | 剪贴板同步被任一方关闭 | 否 | 停止同步，不提示内容 |
| `E_CLIPBOARD_DENIED` | 主机策略/用户拒绝 | 否 | 显示“对方未允许剪贴板同步” |
| `E_CLIPBOARD_TOO_LARGE` | 文本/图片超限 | 否 | 本地提示，不发送/不截断 |
| `E_CLIPBOARD_UNSUPPORTED_FORMAT` | 非文本/PNG 或格式不支持 | 否 | 忽略该内容，不提示具体内容 |
| `E_CLIPBOARD_SENSITIVE_BLOCKED` | 敏感内容被策略拦截 | 否 | 提示“可能包含敏感信息，未同步” |
| `E_CLIPBOARD_BUSY` | 剪贴板被占用/写入失败 | 有限 | 重试 3 次后提示 |
| `E_CLIPBOARD_HASH_MISMATCH` | 分片/长度/哈希校验失败 | 否 | 丢弃不写入；记录脱敏错误 |
| `E_PORTMAP_LOCAL_BIND_FAILED` | 控制端本地端口绑定失败 | 否 | 显示地址/端口/原因 |
| `E_PORTMAP_DENIED` | 主机策略/用户拒绝映射 | 否 | 映射保持禁用 |
| `E_PORTMAP_TARGET_REFUSED` | 被控端目标拒绝连接 | 可重试 | 关闭本次连接，显示原因 |
| `E_PORTMAP_TARGET_TIMEOUT` | 被控端目标连接超时（5s） | 可重试 | 关闭本次连接，显示原因 |
| `E_PORTMAP_TARGET_NOT_ALLOWED` | 目标不在主机允许列表/非回环未授权 | 否 | 关闭本地连接 |
| `E_PORTMAP_LIMIT` | 映射/流数量超限 | 否 | 拒绝新映射/连接 |
| `E_PORTMAP_DISABLED` | 映射被主机停用/删除 | 否 | 停止监听/关闭连接 |
| `E_PORTMAP_STREAM_RESET` | 流被重置/会话中断 | 视情况 | 关闭本地连接；重连后手动启用 |
| `E_VERSION_UNSUPPORTED` | 协议/客户端版本不兼容 | 否 | 提示升级 |
| `E_NO_ACTIVE_DESKTOP` | 无活动交互桌面/仅安全桌面 | 否 | 提示首版不支持锁屏/UAC |
| `E_FEATURE_UNAVAILABLE` | 虚拟屏/文件/终端等未启用 | 否 | 禁用对应入口 |
| `E_MONITOR_CONTROL_UNSUPPORTED` | 显示器不支持 DDC/CI 控制 | 否 | 提示仅黑屏 |
| `E_TIMEOUT` | 客户端本地超时 | 是 | 按场景重连 |
| `E_PROTOCOL` | 报文/状态机非法 | 否 | 断开并记录 |
| `E_INTERNAL` | 服务端内部错误 | 视情况 | 提示重试 |
| `E_UNKNOWN` | 未映射错误 | 视情况 | 记录原始码 |

---

## 8. 兼容性与变更策略

1. **不改已确认流程**：登录、设备申领、上线、心跳、发起、打洞、自动中继的现有行为保持兼容；客户端按服务端实际字段适配。LAN 发现/直连、剪贴板同步、端口映射均为客户端会话内能力，不要求协调/中继新增消息；LAN 失败回退时原样复用 WAN 流程。
2. **只做加法**：新增字段/消息必须可选，客户端忽略未知字段；未知可选事件忽略并记录，必需响应中的未知类型视为 `E_PROTOCOL`。服务端应对客户端未知字段宽容（需与服务端确认）。
3. **版本门控**：客户端在登录/上线/会话请求中携带 `clientVersion` 与能力；新功能通过能力位协商，不以客户端版本号猜测服务端行为。服务端拒绝时返回 `E_VERSION_UNSUPPORTED`。
4. **需要服务端新增/确认的能力**（首版按降级处理）：

| 能力 | 服务端支持时 | 不支持时降级 |
|---|---|---|
| 设备列表/在线状态 | 卡片显示实时在线 | 显示本地缓存/“状态未知” |
| 同账号准入票据/复核 | 免密自动接受 | 无法安全免密；需服务端补齐（阻塞项） |
| 设备公钥注册 | 防 MITM；LAN 首次直连可验证主机 | TOFU + 指纹缓存；首次 LAN-only 回退 WAN，安全评审确认 |
| 同账号 LAN 准入复核 | 协调不可用时 LAN 仍可免密 | 仅 WAN 或跨账号本地密码可用 |
| token 刷新/设备凭据 | 服务长期在线 | 30 天到期前提示重新登录/申领 |
| 会话中申请中继 | 路径失效无感重连 | 新会话重连 |
| 设备密码服务端存储 | 服务端校验 | 本地哈希 + E2E 内校验（本文默认） |
| 壁纸缩略图服务端存储 | 离线可见 | 仅在线拉取 + 本地缓存（本文默认） |
| 剪贴板/端口映射 | 无需服务端新增；会话内协商与权限 | 双方能力位/策略协商；不满足则不建立对应信道 |

5. **契约测试**：每个服务端消息至少覆盖成功、业务错误、超时、未知字段四类用例；抓包样本放 `scenarios/wire-samples/`，脱敏后入库。LAN 发现额外覆盖：签名正确/错误、nonce 回显、超时、限流、Public 网络不回复、公钥未验证/不匹配、端口冲突回退、LAN 失败转 WAN。

---

## 9. 对端数据通道帧格式（提案）

### 9.1 多路复用帧

```text
MuxFrame {
  version:      u8      // 1
  channelId:    u8      // 0..6（0 控制、1 视频、2 输入、3 文件、4 终端、5 剪贴板、6 端口映射）
  flags:        u8      // bit0=ACK_REQUIRED，其余保留
  reserved:     u8
  seq:          u32     // 每信道单调递增，用于诊断/防重放
  payloadLen:   u32     // 大端
  payload:      [u8; payloadLen]
}
```

- `MuxFrame` 在 ARQ 载荷内；E2E AEAD 加密在发送前完成，接收端先解密再解析。具体加密位置（整包/每帧）由 `p2pr-core` 统一，不能双重加密。
- LAN 发现帧（§9.6）不是 `MuxFrame`：它在同一 UDP socket 上以 `P2PL` 魔数明文传输，不经过 ARQ/Mux/加密；收到后先分流到发现模块，绝不进入会话解码器。
- 信道 0 的 `payload` 为 UTF-8 JSON（长度由 `payloadLen` 给出）；信道 1/2/3/4/5/6 为二进制结构。
- 信道 5/6 复用同一 Mux/ARQ/E2E，不新增 socket；信道 5 只承载剪贴板帧，信道 6 只承载端口映射流帧。
- 未知 `channelId` 或 `version` 直接丢弃并记录；不得崩溃。
- 单帧上限：控制 1 MiB；视频分片 ≤1200 字节（含帧头，待按实际 MTU/加密开销校准）；文件块 64 KiB；终端块 16 KiB；剪贴板帧载荷 ≤64 KiB；端口映射帧载荷 ≤16 KiB。

### 9.2 视频信道 1 分片

```text
VideoFragment {
  version:        u8      // 1
  flags:          u8      // 0x01=KEYFRAME, 0x02=CONFIG(参数集), 0x04=LAST_FRAG, 0x08=DISCONTINUITY
  codec:          u8      // 1=H264, 2=HEVC
  reserved:       u8
  frameId:        u32     // 单调递增，按 2^32 回绕比较
  fragmentIndex:  u16     // 从 0 开始
  fragmentCount:  u16     // 总片数，>=1
  ptsUs:          i64     // 采集/编码时间戳，微秒
  width:          u16
  height:         u16
  payload:        [u8]    // Annex-B 分片
}
```

- 帧头 24 字节（大端）。`CONFIG` 帧携带 SPS/PPS（Annex-B），必须紧邻其后的 IDR；`KEYFRAME` 帧为 IDR 切片。`DISCONTINUITY` 表示编码器/显示拓扑刚重建，解码端应清空参考帧。
- 同一 `frameId` 的分片按 `fragmentIndex` 重组；收齐后按 `ptsUs` 送解码器。M2c 可靠有序模式下乱序概率低，但仍必须校验；发现缺口时丢弃到下一个 `KEYFRAME` 并发送 `video.keyframe.request`。
- 首帧必须是 `CONFIG` + `KEYFRAME`；重连、路径切换、分辨率/缩放变化、编码器重启后同样。
- 参数集可缓存；每个 IDR 前重复发送参数集（带宽开销可接受，避免解码器重建失败）。
- 目标部分可靠模式：仅对 `CONFIG`/`KEYFRAME` 重传；普通帧超过最大等待（默认 200ms）丢弃；接收端不等待过期分片。

### 9.3 输入事件（信道 2）

```text
InputEvent {
  version:    u8
  type:       u8      // 1=MouseMove, 2=MouseButton, 3=MouseWheel, 4=KeyDown, 5=KeyUp, 6=Text, 7=ReleaseAll
  flags:      u8      // bit0=absolute, bit1=extendedKey, ...
  displayId:  u16     // 0=当前显示器
  seq:        u32
  timestampUs: i64
  xNorm:      u16     // 0..65535，绝对坐标
  yNorm:      u16
  button:     u8
  wheelDelta: i16
  scanCode:   u16
  virtualKey: u16
  modifiers:  u16
  textLen:    u16
  text:       [u8]    // UTF-8
}
```

- 可靠有序；`ReleaseAll` 在会话结束/失焦/切换时发送，防止按键卡住。
- 坐标映射在被控端完成；控制端不得发送物理像素绝对坐标。

### 9.4 文件帧（信道 3）

```text
FileFrame {
  version:    u8
  type:       u8      // 1=Offer, 2=Accept, 3=Reject, 4=Chunk, 5=Ack, 6=Complete, 7=Cancel, 8=Error
  reserved:   u16
  transferId: u32
  offset:     u64
  length:     u32
  payload:    [u8]    // Offer 为 UTF-8 JSON 元数据；Chunk 为文件数据；Ack 为位图/偏移
}
```

- `Offer` 元数据：`direction(upload/download), path, size, mtimeUtc, sha256, conflictPolicy`。
- `Chunk` 默认 64 KiB；接收端按窗口确认（默认 32 块）；`Ack` 返回已确认偏移/窗口。
- 重连续传：以已确认偏移重新 `Offer`/`Resume`（可用 `Accept` 带 `resumeOffset`）；校验不匹配则从头开始。
- 文件块不跨信道，不阻塞控制信道；单会话默认最多 2 个并发传输。

### 9.5 终端帧（信道 4）

```text
TerminalFrame {
  version:   u8
  type:      u8      // 1=Open, 2=Data, 3=Resize, 4=Close, 5=Exit
  reserved:  u8
  streamId:  u16
  rows:      u16
  cols:      u16
  length:    u32
  payload:   [u8]    // Data 为原始字节；Open 可带 shell 配置
}
```

- 可靠有序；输出窗口流控（默认未确认字节上限 1 MiB），超限暂停 ConPTY 读取。
- `Close` 必须终止对应进程树；`Exit` 带退出码。

### 9.6 局域网发现报文（UDP 47820，明文）

```text
LanPacket {
  // Header：35 字节，大端
  magic:          u8[4]   // "P2PL"
  version:        u8      // 1
  type:           u8      // 1=Query, 2=Reply
  flags:          u16     // bit0=replyRequested，其余保留
  nonce:          u64     // Query 随机；Reply 回显
  deviceId:       u8[9]   // ASCII 数字；Query=目标设备，Reply=主机设备
  timestampMs:    i64     // UTC 毫秒
  dataPort:       u16     // 发送方数据 socket 端口；首版要求等于 UDP 源端口

  // 仅 Reply（108 字节）
  hostNonce:      u64
  capabilities:   u32     // bit0=lanDirect, bit1=accountAuth, bit2=deviceCodeAuth
  identityPubKey: u8[32]  // 主机 Ed25519 公钥
  signature:      u8[64]  // Ed25519，覆盖整个报文（signature 字段置零）
}
```

- 查询 35 字节；应答 143 字节。`magic` 不是 `P2PL` 的 UDP 包不得进入发现解析。
- `lan.query`：`type=1`，`flags` 置 `replyRequested`，`deviceId` 为目标设备；只发往广播/组播地址，不带签名、不带任何账号/密码/设备名。
- `lan.reply`：`type=2`，`deviceId` 为被控端自己的设备 ID，`nonce` 回显查询值，`hostNonce` 随机，`timestampMs` 为当前时间；签名覆盖 Header + `hostNonce` + `capabilities` + `identityPubKey`（`signature` 置零）。
- 控制端校验：`deviceId` 匹配目标、`nonce` 为未过期查询值、时间戳在 ±30s 内、`dataPort == UDP 源端口`、签名有效；随后按 §4.4 校验公钥归属。任一失败丢弃，不回复、不建会话。
- 被控端：仅 Private/Domain 接口、策略允许、目标匹配时回复；查询时间戳超过 ±30s 丢弃；每来源 IP 20 次/秒、每设备 5 次/秒；不匹配静默丢弃；查询不创建任何状态。
- 首版不允许 `dataPort != 源端口`（即不允许发现与数据分离端口）；未来若支持，必须升 `version` 并同步更新架构文档 §4.7.3。

### 9.7 LAN 连接首包 `lan.connect`（UDP 47820，签名明文）

```text
LanConnect {
  version:            u8      // 1
  flags:              u8      // bit0=lanDirect，其余保留
  reserved:           u16
  sessionId:          u8[16]  // 控制端随机生成 128-bit
  controllerDeviceId: u8[9]   // ASCII 数字
  authMode:           u8      // 1=account, 2=deviceCode；仅声明，不含凭据
  nonce:              u64
  timestampMs:        i64
  ephemeralPub:       u8[32]  // X25519 临时公钥
  identityPubKey:     u8[32]  // 控制端 Ed25519 公钥
  signature:          u8[64]  // Ed25519，覆盖前面所有字段
}
```

- 共 174 字节；`lan.connect` 只发往 `lan.reply` 的源 IP + `dataPort`（或缓存的可信 LAN 端点），不携带 token/密码。
- 被控端校验签名、时间戳（±30s）、限流；通过后回 `peer.hello.ack`（字段：`sessionId, deviceId(host), ephemeralPub(host), nonce(host), accepted, code?, identityPubKey, identitySig`）。同一 `sessionId`/`nonce` 的重复 `lan.connect` 在重试窗口内必须幂等返回同一 ack，不得新建 provisional 会话；同一 `sessionId` 配不同 `nonce` 或过期重放则丢弃并限流。
- `peer.hello.ack` 后双方用 X25519 + HKDF 派生会话密钥；`peer.auth`、`session.capabilities`、`session.profile`、`session.start` 及信道 0~6 与 WAN 完全一致，且全部在 AEAD 内。
- 被控端允许在未收到 `lan.query` 时接受缓存端点的 `lan.connect`，但必须执行同样的策略、身份校验、限流与准入；不能因为“未查询”而放行。

### 9.8 剪贴板帧（信道 5）

```text
ClipboardFrame {
  version:        u8      // 1
  type:           u8      // 1=Text, 2=Image, 3=Clear
  flags:          u8      // bit0=SENSITIVE，其余保留
  contentType:    u8      // 1=UTF-8 text, 2=PNG
  clipboardId:    u8[16]  // UUID，每次本地变化唯一
  sourceDeviceId: u8[9]   // ASCII 设备码
  chunkIndex:     u16     // 从 0 开始
  chunkCount:     u16     // >=1
  totalLength:    u32     // 完整内容字节数
  width:          u16     // 图片像素宽；文本=0
  height:         u16     // 图片像素高；文本=0
  contentHash:    u8[32]  // 完整内容 SHA-256
  payload:        [u8]    // 分片数据，<=64 KiB
}
```

- 帧头 73 字节，大端；`Text` 的 `contentType=1`，内容为 UTF-8 字节；`Image` 的 `contentType=2`，内容为 PNG；`Clear` 的 `chunkCount=1`、`totalLength=0`、`payload` 为空、`contentHash` 全零。
- 文本 ≤1 MiB、图片 PNG ≤8 MiB/16,000,000 像素/单边 ≤8192；超限不发送、不截断。`totalLength` 与 `chunkCount` 必须自洽；接收端按 `clipboardId` 重组，校验 `totalLength` 与 `contentHash`。
- 接收端最多同时重组 2 个 `clipboardId`，超时 10 秒丢弃；重复 `clipboardId`/`contentHash` 由 LRU（256 条/10 分钟）忽略；应用远端内容后记录 `lastAppliedRemoteHash` 与剪贴板序列号，本地监听抑制一次，避免 A→B→A 循环。
- 敏感内容：尊重 Windows 排除格式；分类器命中默认不自动发送；显式发送时置 `flags.bit0=SENSITIVE` 且需主机 `sensitiveAllowed=true`；内容与哈希不写日志、不落盘。
- 失败：哈希/长度不符丢弃并回报 `E_CLIPBOARD_HASH_MISMATCH`；写入失败重试 3 次 ×50ms，仍失败回报 `E_CLIPBOARD_BUSY`，不破坏原剪贴板。

### 9.9 端口映射帧（信道 6）

```text
PortMapFrame {
  version:      u8      // 1
  type:         u8      // 1=Open, 2=OpenOk, 3=OpenErr, 4=Data, 5=Fin, 6=Rst, 7=WindowUpdate
  flags:        u8      // 保留
  reserved:     u8
  mappingId:    u16     // 被控端分配的会话内映射 ID
  reserved2:    u16
  streamId:     u32     // 控制端分配的会话内流 ID
  seq:          u32     // 每流单调递增
  window:       u32     // OpenOk=初始窗口；WindowUpdate=增量；其余=0
  length:       u32     // payload 字节数，<=16 KiB
  payload:      [u8]
}
```

- 帧头 24 字节，大端；`Data` 载荷 ≤16 KiB；每流初始窗口 256 KiB，接收端消费后发 `WindowUpdate` 补充；信道 6 可靠有序，按 stream 公平调度。
- `Open`：控制端在本地 TCP 连接建立后发送，`mappingId` 必须已启用；`OpenOk`：被控端目标连接成功；`OpenErr`：目标拒绝/超时/不允许/限额，`payload` 为 UTF-8 错误码；`Rst`：异常终止，`payload` 可带错误码；`Fin`：半关闭。
- 被控端目标连接超时 5 秒；连接目标默认 `127.0.0.1`，非回环需主机允许；由 Agent 交互用户执行，禁止 SYSTEM。控制端本地监听默认 `127.0.0.1`，非回环需显式授权与 `allowedClients` 白名单。
- 限额：16 映射/会话、16 流/映射、64 流/会话、监听 backlog 64；停用/断线时关闭监听、对活动流发 `Rst` 并清理目标连接；重连不自动恢复。
- 失败映射：本地绑定失败 `E_PORTMAP_LOCAL_BIND_FAILED`；主机拒绝 `E_PORTMAP_DENIED`；目标拒绝/超时/不允许 `E_PORTMAP_TARGET_REFUSED` / `E_PORTMAP_TARGET_TIMEOUT` / `E_PORTMAP_TARGET_NOT_ALLOWED`；超限 `E_PORTMAP_LIMIT`；主机停用 `E_PORTMAP_DISABLED`。

---

## 10. 服务端源码入库后的核对清单

### 10.1 登录/注册（TCP 10163）

- [ ] TCP 帧格式：换行分隔 JSON、长度前缀，还是其他？单帧上限？编码 UTF-8？
- [ ] 是否 TLS？证书校验方式？若否，是否有反向代理/隧道终止 TLS？
- [ ] 注册/登录/设备申领的精确消息名、字段、响应结构与错误码。
- [ ] token 的结构、签发/过期/刷新/注销；30 天到期后的预期行为；是否支持多设备登录。
- [ ] 设备 ID 由谁生成、如何保证唯一、前导零处理。
- [ ] 设备列表、在线状态、设备名称修改、解绑/重新申领的接口。
- [ ] 设备密码由服务端还是被控端保存；scrypt 参数；是否有 `device.password.set` 或校验接口。
- [ ] 同账号准入如何验证：协调服务下发票据、登录服务复核，还是其他？
- [ ] 服务端是否存储设备公钥；申领时是否接受 `publicKey`。
- [ ] 心跳/空闲超时、限流、错误码全集、协议版本字段。

### 10.2 打洞协调（UDP 3478）

- [ ] 报文格式（JSON/二进制/TLV）、最大长度、是否分片、应答与重试规则。
- [ ] `host.online`/心跳的字段；协调服务是否在响应中返回 `observedEndpoint`；心跳 10 秒的准确含义（发送间隔/超时）。
- [ ] token 如何在 UDP 上校验；是否防重放；是否有时间戳窗口。
- [ ] sessionId 由谁生成、格式、是否可预测；重复请求如何处理。
- [ ] 发起远控/准入/接受/拒绝的精确消息与字段；`provisional` 是否被支持。
- [ ] 打洞指令：对端端点列表、是否含局域网候选、角色、超时、探测令牌、重试次数。
- [ ] 失败判定：协调服务超时自动转中继，还是等待 `punch.result`？客户端是否需要上报？
- [ ] 中继兜底消息：relay 地址/端口、token、过期时间、会话中失效是否可重新申请。
- [ ] 是否要求协调信令与数据面同源 UDP socket；是否支持 IPv6、对称 NAT、hairpin。
- [ ] 设备在线状态查询接口；离线判定阈值；断线重连是否自动覆盖旧登记。

### 10.3 中继（UDP 63187）

- [ ] 绑定/配对消息：sessionId、角色、鉴权 token、是否等待对端就绪。
- [ ] 数据转发头：是否携带 sessionId/序号/长度；是否允许客户端自定义载荷；单包最大尺寸。
- [ ] 保活方式与空闲 2 分钟清理的准确触发条件（单向/双向、是否包含控制包）。
- [ ] 中继是否会重传/乱序/丢弃；是否有速率限制或带宽上限。
- [ ] 中继错误码；会话中失效/重绑语义。
- [ ] 中继是否可被用作反射/放大攻击；客户端需做哪些校验。

### 10.4 对端与安全

- [ ] 服务端是否提供设备公钥/指纹；若无，产品是否接受 TOFU + 指纹确认。
- [ ] 跨账号密码校验位置；若服务端校验，接口与限流；若本地校验，哈希存储与升级方式。
- [ ] 登录/协调链路无 TLS 时的安全方案与上线门槛。
- [ ] 会话超时、并发限制、单设备多会话策略。

### 10.5 当前阻塞 M2c 的最小问题集

1. 登录 TCP 的帧格式与登录/申领响应（用于拿到 token/设备 ID）。
2. 协调注册/心跳/发起远控/打洞指令/失败转中继的精确报文与超时。
3. 中继绑定/配对/转发头格式与保活字段。
4. 同账号免密与跨账号设备密码的校验位置。
5. 服务端是否要求协调信令与数据面使用同一个 UDP 源端口。
6. 服务端是否保存/返回设备 Ed25519 公钥；同账号 LAN 直连如何复核控制端 token。
7. 安装器是否允许为专用网络添加 UDP 47820 入站规则（LAN 发现必需）。

### 10.6 局域网发现与 LAN 直连（新增）

- [ ] 服务端是否随 `device.claim` 保存设备公钥，并在 `device.list`/`punch.start` 返回；字段名待核对。
- [ ] 同账号 LAN 直连的 token/票据校验：协调服务是否可下发票据？登录服务是否有复核接口？协调不可用时能否只走登录服务？
- [ ] 设备密码哈希保存位置；LAN 跨账号是否沿用本地校验。
- [ ] 服务端是否允许 LAN 直连会话不经过协调 `session.request`；是否有在线状态/审计要求（建议不强制，LAN 可脱离协调工作）。
- [ ] 协调/中继是否感知 LAN 路径（建议不感知；`SessionProfile.path=lan` 仅客户端 UI 展示）。
- [ ] 安装器/防火墙是否允许按网络类别（Private/Domain）放行 UDP 47820 入站；Public 默认禁止。
- [ ] 是否有端口 47820 冲突的现网服务；是否需要改为可配置端口并同步防火墙规则。
- [ ] 设备身份公钥不匹配/未验证时的产品交互：自动回退 WAN 还是提示用户确认指纹。

### 10.7 剪贴板与端口映射（新增，不依赖服务端新消息）

- [ ] 服务端无需新增消息；确认登录/在线/准入流程不限制会话内新增信道 5/6（仅客户端对端协商）。
- [ ] 产品确认剪贴板默认策略：同账号 `Allow`、跨账号 `Ask`、敏感内容默认拦截；是否需要“断开清空剪贴板”默认开启。
- [ ] 产品确认敏感分类器范围/误报处理/显式发送入口；排除格式清单与 Windows 版本兼容性。
- [ ] 产品确认端口映射默认 `Ask`、非回环监听/目标的二次确认文案、`allowedClients` 与主机 `AllowList` 的配置入口。
- [ ] 安全评审确认：控制端默认 `127.0.0.1`、主机目标默认 `127.0.0.1`、Agent 用户上下文连接、禁止 SYSTEM、映射表持久化不含凭据。
- [ ] 客户端实现确认：信道 5/6 的帧头/上限/流控与现有 ARQ/Mux 的 MTU、重传、队头阻塞影响；端口映射 16/16/64 上限的实机压力。

---

## 11. 待服务端源码入库后核对（汇总）

以下内容在核对前不得视为已实现或已兼容：

- 所有服务端消息名、字段名、编码、帧头、错误码、超时与重试语义。
- 登录链路是否 TLS、token 刷新/设备凭据、设备列表与在线状态。
- 同账号准入票据/复核接口、跨账号设备密码保存位置。
- 打洞指令的超时与多候选、失败判定与 `punch.result` 是否需要、会话中申请中继。
- 中继绑定鉴权、转发头、MTU、保活、限速。
- 设备公钥注册与 E2E 身份信任链（同时决定 LAN 首次直连能否免 WAN）。
- 协调信令与数据面是否必须共用 UDP 源端口。
- LAN 直连的同账号准入复核接口、设备密码保存位置、服务端是否感知 LAN 路径。
- LAN 发现端口/防火墙策略与现网端口占用（客户端自定义部分已明确为提案，不需要服务端消息）。
- 剪贴板与端口映射的帧格式、上限、默认策略、访问控制与 UI 交互（均为客户端提案，不依赖服务端消息；需产品/安全评审）。

> 以上全部为「**待服务端源码入库后核对**」。客户端先按本文语义接口实现，wire 适配层保持可替换；拿到源码或抓包样本后先补契约测试，再接通线上。
