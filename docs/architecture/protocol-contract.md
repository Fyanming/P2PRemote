# P2PRemote 客户端—服务端协议对接契约（草案）

> 状态：草案 v0.1（2026-12-25）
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
| 对端数据 | 直连或中继 UDP；M2c 编码帧走 mux 信道 1；Annex-B 码流已验证 | 信道 1 以外的编号为客户端提案；ARQ 帧格式/MTU 由 M1 现状决定；对端加密尚未实现 |
| 网络现状 | 2026-12-25 公网 `8.163.29.60:10163` 可建立 TCP 但返回空，定位为 frpc→frps 隧道中断；计划更换中继网络 | 新服务器地址与可达性；M2c 端到端验证环境 |

> 结论：**登录/上线/发起/打洞/转中继的流程已确认，线上 wire 细节全部待核对。** 客户端用 `Signaling/Wire/V1` 隔离不确定性；业务层只依赖本文的语义消息。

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

### 1.3 信任模型

- **登录服务**：认证账号、签发 token、设备归属与设备列表的权威源。
- **协调服务**：在线状态、会话路由、打洞指令、中继兜底的权威源；不接触媒体明文。
- **中继**：只转发密文与路由元数据；不得解析视频/输入/文件/终端内容。
- **对端**：通过 E2E 密钥交换与会话认证互相验证；中继或协调服务不能冒充对端。
- **待核对**：设备长期公钥是否随设备申领注册到服务端；若没有，首版只能 TOFU + 本地指纹缓存，无法完全防中继 MITM，需在安全评审中明确。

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
```

- `IAuthGateway` 对应 TCP 10163；`IRendezvousGateway` 与 `IRelayGateway` 共用 `IUdpDatagramEndpoint`。
- 同一个 socket 只能有一个接收者：由 `p2pr-core` 的 UDP demux 统一读包，按远端地址/上下文分发给协调事件、打洞探测或中继/对端数据；两个 gateway 不得各自并发调用 `ReceiveAsync`。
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
| `peer.hello` / `peer.hello.ack` | 双向 | `version, sessionId, deviceId, ephemeralPub, nonce, identitySig, timestamp` | E2E 握手；签名覆盖双方 nonce 与 sessionId |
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
    "multiMonitorSwitch": true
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
  "features": ["fileTransfer", "terminal", "virtualDisplay", "monitorOff", "wallpaper"]
}
```

规则：

- 只选择双方交集的编码与特性；`hevc` 必须双方硬解支持，否则回落 `h264`。
- `fps/分辨率/码率` 受编码器能力、网络路径（直连/中继）与实测帧时间约束；中继模式默认限制码率并允许自动降档。
- `View` 模式不得建立信道 2/3/4；`SessionProfile.sessionMode` 由被控端最终决定。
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

### 4.3 准入时序的待核对点

1. 同账号：协调服务是否下发可验证票据？被控端是否需要向登录服务复核？若两者都没有，同账号免密无法安全实现，必须补服务端能力。
2. 跨账号：设备密码哈希保存在被控端本地还是服务端？若服务端保存，`device.password.set` 与校验接口待核对；若本地保存，按本文流程。
3. 临时接受阶段是否允许协调服务下发打洞指令？若协调要求先 accept 再 punch，`provisional=true` 的 accept 必须被服务端接受。
4. 会话中路径失效：是否支持 `session.relay.request`；不支持则客户端以新会话重连。

---

## 5. 定时器与默认值

> 规则：服务端指令带超时/截止时间时，**以服务端为准**；下表客户端默认值仅用于服务端未提供或用于本地保护。

| 项 | 默认值 | 状态 |
|---|---|---|
| 设备 ID 长度 | 9 位数字 | 已确认 |
| token 有效期 | 30 天 | 已确认 |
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
| 目标设备离线 | `E_DEVICE_OFFLINE` | 结束请求 | “对方不在线” | 否（可手动重试） |
| 目标拒绝/忙 | `E_SESSION_DENIED` / `E_SESSION_BUSY` | 结束请求 | 原因提示 | 否 |
| 临时准入超时/过多 | 服务端/本地计数 | 拒绝新请求 | 主机提示 | 稍后 |
| 打洞超时/失败 | 截止时间到/协调下发 | 自动绑定协调下发的中继 | “正在通过中继连接” | 服务端驱动；客户端不重复打洞 |
| 中继绑定失败 | 超时/`E_RELAY_UNAVAILABLE` | 重试 2 次后结束 | “中继不可用” | 有限 |
| 中继空闲被清理 | 无确认/保活失败 | 视为路径失效；重连或新会话 | “连接中断，正在重连” | 是，宽限 30s |
| 直连路径中断 | 3s 无确认 | 进入 Degraded；有 `session.relay.request` 则申请中继，否则新会话重连 | 状态“直连中断，正在重连” | 是，宽限 30s |
| 登录服务中途不可用 | TCP 断开/超时 | 已有 P2P 会话继续；后台重连登录/心跳 | 不打断当前远控；设备卡片可能离线 | 是 |
| 协调服务中途不可用 | UDP 无响应 | 已有直连/中继会话继续；后台重连 | 不打断当前远控 | 是 |
| 中继中途不可用 | 无确认 | 直连会话不受影响；中继会话进入重连 | “连接中断，正在重连” | 是 |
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

1. **不改已确认流程**：登录、设备申领、上线、心跳、发起、打洞、自动中继的现有行为保持兼容；客户端按服务端实际字段适配。
2. **只做加法**：新增字段/消息必须可选，客户端忽略未知字段；未知可选事件忽略并记录，必需响应中的未知类型视为 `E_PROTOCOL`。服务端应对客户端未知字段宽容（需与服务端确认）。
3. **版本门控**：客户端在登录/上线/会话请求中携带 `clientVersion` 与能力；新功能通过能力位协商，不以客户端版本号猜测服务端行为。服务端拒绝时返回 `E_VERSION_UNSUPPORTED`。
4. **需要服务端新增/确认的能力**（首版按降级处理）：

| 能力 | 服务端支持时 | 不支持时降级 |
|---|---|---|
| 设备列表/在线状态 | 卡片显示实时在线 | 显示本地缓存/“状态未知” |
| 同账号准入票据/复核 | 免密自动接受 | 无法安全免密；需服务端补齐（阻塞项） |
| 设备公钥注册 | 防 MITM | TOFU + 指纹缓存，安全评审确认 |
| token 刷新/设备凭据 | 服务长期在线 | 30 天到期前提示重新登录/申领 |
| 会话中申请中继 | 路径失效无感重连 | 新会话重连 |
| 设备密码服务端存储 | 服务端校验 | 本地哈希 + E2E 内校验（本文默认） |
| 壁纸缩略图服务端存储 | 离线可见 | 仅在线拉取 + 本地缓存（本文默认） |

5. **契约测试**：每个服务端消息至少覆盖成功、业务错误、超时、未知字段四类用例；抓包样本放 `scenarios/wire-samples/`，脱敏后入库。

---

## 9. 对端数据通道帧格式（提案）

### 9.1 多路复用帧

```text
MuxFrame {
  version:      u8      // 1
  channelId:    u8      // 0..4
  flags:        u8      // bit0=ACK_REQUIRED，其余保留
  reserved:     u8
  seq:          u32     // 每信道单调递增，用于诊断/防重放
  payloadLen:   u32     // 大端
  payload:      [u8; payloadLen]
}
```

- `MuxFrame` 在 ARQ 载荷内；E2E AEAD 加密在发送前完成，接收端先解密再解析。具体加密位置（整包/每帧）由 `p2pr-core` 统一，不能双重加密。
- 信道 0 的 `payload` 为 UTF-8 JSON（长度由 `payloadLen` 给出）；信道 1/2/3/4 为二进制结构。
- 未知 `channelId` 或 `version` 直接丢弃并记录；不得崩溃。
- 单帧上限：控制 1 MiB；视频分片 ≤1200 字节（含帧头，待按实际 MTU/加密开销校准）；文件块 64 KiB；终端块 16 KiB。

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

---

## 11. 待服务端源码入库后核对（汇总）

以下内容在核对前不得视为已实现或已兼容：

- 所有服务端消息名、字段名、编码、帧头、错误码、超时与重试语义。
- 登录链路是否 TLS、token 刷新/设备凭据、设备列表与在线状态。
- 同账号准入票据/复核接口、跨账号设备密码保存位置。
- 打洞指令的超时与多候选、失败判定与 `punch.result` 是否需要、会话中申请中继。
- 中继绑定鉴权、转发头、MTU、保活、限速。
- 设备公钥注册与 E2E 身份信任链。
- 协调信令与数据面是否必须共用 UDP 源端口。

> 以上全部为「**待服务端源码入库后核对**」。客户端先按本文语义接口实现，wire 适配层保持可替换；拿到源码或抓包样本后先补契约测试，再接通线上。
