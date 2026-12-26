# P2PRemote「Agent 操作」架构与协议方案（MVP 设计稿 v2）

> **文档性质**：架构与协议层设计，**本步不实现**。除明确标注「现状」的条目外，本文所有模块、接口、消息、字段、策略、审计与流程均为**设计提案**，不代表已实现或已上线。
>
> **版本**：v2（2026-12-26）。根据用户拍板的 MVP 入口与保守默认更新，替代 v1。
>
> **依据**：仓库当前快照 `2f0c856`（`src/` 仅含 Transport / Video / Session / Media.Windows / Client 控制台工具，**不含** `P2PRemote.App`、`P2PRemote.Host` 与 `design/`）、`server/PROTOCOL.md`、`README.md`、`design/DESIGN_SPEC.md`（位于 `/home/trae/p2premote-design-baseline/design/`）。
>
> **术语**：
> - **Harness**：用户自己的 AI 智能体/编排程序，负责模型调用与自然语言理解；通过本机接口驱动 P2PRemote。
> - **被控端 Host / Agent 进程**：P2PRemote 在被控电脑上的常驻程序，是本功能**唯一执行点与最终授权点**。
> - **Agent 操作**：Harness 通过 P2PRemote 在用户其他电脑上执行命令行作业。

---

## 0. 已拍板决定（用户 2026-12-26）

| # | 决定 | 落实位置 |
|---|---|---|
| D1 | **不做内置 AI 面板、不内置模型**；只提供对外接口，由用户自己的 Harness 接入驱动；模型与自然语言理解全部留在 Harness 侧，软件不接模型 | §3、§4 |
| D2 | 接口形态在**本地 HTTP/WebSocket** 与 **MCP** 中选定一种，带 token 鉴权；定义会话建立、命令执行与流式输出、取消、审计查询、权限设置的接口契约与消息 schema | §4（选型结论：**本地 HTTP + WebSocket**） |
| D3 | 被控端**仅 Windows** | §3、§5、§9 |
| D4 | **统一并复用信道 4**：信道表冻结为 `4 = Terminal / AgentExec`；远程终端与 Agent 操作共用信道 4 | §5 |
| D5 | **逐条命令确认 + 审计**；**管理员权限显式开启**（默认关）；**不做无人值守** | §5、§7 |
| D6 | **先补传输 E2E 与对端认证**，再上 Agent 执行 | §6、§9 |
| D7 | 其余按保守默认：仅同账号免密设备可被操作（跨账号不开放）；默认最小权限；禁止静默后台执行 | §2、§7 |
| D8 | 不自行扩大范围；与现有设计/票据/仓库现状的关键冲突列在 §10 交用户拍板 | §10 |

---

## 1. 结论摘要

1. **接口选型：本地 HTTP（REST）+ WebSocket**（仅 `127.0.0.1`，Bearer token 鉴权）。理由：语言/运行时无关、协议稳定、REST 覆盖会话/执行/取消/审计/权限设置、WebSocket 覆盖流式输出与状态事件，且易用 curl/ProtocolIT 做自动化验收；MCP 版本与传输形态演进快、stdio 形态无 token 鉴权、并非所有 Harness 都支持。若后续需要 MCP，可在不改核心的前提下加薄适配层（不在 MVP 范围）。
2. **架构位置**：控制端新增本机 **Agent API 服务**（`P2PRemote.Agent` 或 Session 内模块）+ **会话池/作业队列**；被控端 Host 新增 **信道 4 服务端 + 命令执行器 + 本地策略/逐条确认 + 本地审计 + 可见性提示**。不新增服务器链路；控制端不提供 UI 对话入口（仅设置页、token 管理、被控端确认与审计查看）。
3. **信道 4 协议**：在 `Terminal / AgentExec` 信道上用结构化 JSON 消息承载「作业」协议（`exec_request` → `exec_waiting_confirm` → `exec_accepted` → `exec_output` 分块 → `exec_exit/exec_denied` 回执），并预留 `pty_*` 消息给远程终端；不复用控制信道 0。
4. **E2E 与对端认证（前置）**：每设备 Ed25519 身份密钥 + 会话内 X25519 临时密钥握手（绑定 Punch `session` 与设备 ID）+ HKDF + AES-256-GCM/ChaCha20-Poly1305；在 `IDatagramLink` 层加密，直连与中继路径统一生效；需服务端最小改动（Auth 登记设备公钥、Punch 下发对端公钥与服务器签名），客户端内置服务器验签公钥。**纯客户端零服务端改动无法实现可信对端认证**（§6.6）。
5. **权限模型**：MVP 仅同账号免密；被控端本机逐条确认（默认拒绝、超时拒绝）；危险命令策略 + 管理员默认禁止（需被控端本机显式开启并确认，仅当前会话有效）；无无人值守；被控端常驻可见指示器；审计为被控端本地权威 JSONL，控制端本地审计经本机 API 查询。
6. **必须先解决的冲突**：信道表其余编号冲突（代码 `FileTransfer=4/Terminal=5` 等）、E2E 所需服务端改动与 Auth 明文 HTTP、设备在线状态无接口、Harness 与客户端是否同一 Windows 用户会话、审计查询范围——详见 §10。

---

## 2. 现状基线（读代码得到的事实）

### 2.1 传输 M1（`P2PRemote.Transport`）

| 项 | 现状 | 依据 |
|---|---|---|
| 协议 | 可靠 UDP（ARQ），32 字节包头，MTU 1200B，单条消息上限 32MB，分片/重组 | `TransportConstants.cs:25-44` |
| 校验 | 仅 CRC32C；**无加密、无消息认证、无对端身份认证** | `TransportConstants.cs:32-35`；`src/` 无 AES/TLS/ECDH 实现 |
| mux 信道 | 每信道独立序号、可靠有序；连接级 cwnd 共享；每信道未确认分片上限 2048（背压） | `README.md:94-98` |
| 保活 | Ping 5s、Idle 超时 30s | `TransportOptions.cs:29-30` |
| 连接模型 | 一次 `ArqConnection` 对应一条链路一个对端；**无断线重连/会话恢复** | `ArqConnection.cs:110-145` |
| 信道号（代码实际） | `Control=0, Video=1, Input=2, Clipboard=3, FileTransfer=4, Terminal=5, Audio=6` | `TransportConstants.cs:47-56` |

### 2.2 会话与连接（`P2PRemote.Session`）

| 项 | 现状 | 依据 |
|---|---|---|
| 控制信道 0 | JSON：`hello / start_video / request_keyframe / bye / error / input`（camelCase） | `ControlChannel.cs:8-52` |
| 视频 M2c | 信道 1；Host 采集→编码→信道 1；Controller 信道 1→解码→渲染 | `RemoteSessionHost.cs`、`RemoteSessionController.cs` |
| 输入 | 仅协议定义（信道 2），Win32 注入未实现 | `Input/InputEvent.cs:23-32` |
| 命令行/文件传输/剪贴板/端口映射 | **均未实现**，仅常量预留 | `README.md:79-86,387` |
| 连接建立 | Punch 注册 → `connect`/`incoming` → 3s 探测 → 直连 ARQ（3s 握手超时）→ 失败改用新 socket 走 Relay ARQ | `ConnectionNegotiator.cs:60-112,260-335` |
| 跨账号授权 | `AuthorizeAsync`（绑定 `requester_device_id`）取 120s 一次性票据 → `connect` 带 `ticket` → Punch 回调 Auth 校验；失败重取一次；`ConnectionAuthorizationException` 分类 | `ConnectionNegotiator.cs:91-233`、`server/PROTOCOL.md` §2.2/§3.3/§7 |
| 被控端接入 | `AcceptAsync` 等 `incoming`（20s 超时）；本快照无常驻 Host 进程 | `ConnectionNegotiator.cs:241-258` |

### 2.3 服务端与安全事实（`server/PROTOCOL.md`）

- Auth（**HTTP 明文**，`http://8.163.29.60:10163`，见 `AuthClient.cs:131`）：注册/登录（token 30 天）/设备申领/设备列表/设备密码/authorize/`ticket/verify`；审计仅 5 类登录与授权事件，不含命令。
- Punch（UDP JSON，无签名）：`register/heartbeat/connect`；`punch/incoming` 下发 `session / same_owner / peer / relay`；`heartbeat_ack` 只返回 `online_devices` 总数（`PunchClient.cs:416-430`），**无单设备在线查询**。
- Relay（UDP 二进制）：`0x02` 转发原始 payload（**明文**）；空闲 120s 清理；客户端 10s 保活（`RelayDatagramLink.cs:195-197`）。
- 客户端 `PunchClient.ReadLoopAsync` 不校验 UDP 包来源（`PunchClient.cs:384-448`）；ARQ 不认证对端。同账号「免密」仅依赖 Punch 控制面的 `same_owner` 判定。

### 2.4 UI 规范（`design/DESIGN_SPEC.md`）

- 已有「远程命令行」入口与终端弹窗原型；实现备注「复用 ARQ 信道新增 `shell` 消息类型（独立流/优先级低于视频）；需被控端 agent 执行并回传 stdout/stderr」（§6，L521）。
- 已建议能力位 `canShell / canFileTransfer` 等（§6，L530）；设置页有「远控前需本机确认（默认关）」等开关（§5.1，L372-373）；跨账号确认流程标注需服务端补齐（§8.6，L621）。
- 规范中无 AI/Agent 操作 UI；本方案按 D1 **不新增 AI 面板**，仅新增设置页项、被控端确认弹窗、可见性提示与审计查看。

### 2.5 信道编号冲突

| 来源 | 剪贴板 | 文件传输 | 终端/AgentExec | 音频 | 端口映射 |
|---|---|---|---|---|---|
| 代码 `MuxChannelIds`（`TransportConstants.cs:47-56`） | 3 | **4** | **5** | 6 | — |
| `README.md:79-86` | 3 | 4 | 5 | 6 | — |
| 团队档案/并行任务约定 | 5 | — | — | — | 6 |
| 本任务描述 | — | — | 4 | — | — |
| **本次冻结（D4）** | 待确认（建议 3） | 待确认（建议 5） | **4** | 待确认（建议 6） | 待确认（建议 7） |

- 信道号写在包头 1 字节（`TransportConstants.cs:32-35`），两端必须一致。**4=Terminal/AgentExec 已冻结**；其余编号见 §10-C1，动工前须统一。

---

## 3. 架构位置与模块划分

### 3.1 分层图

```text
┌──────────────────────── 用户自己的 Harness（软件外，模型/NLU 全在此）──────────────────────┐
│  自然语言 → 计划 → tool call（HTTP/WS 客户端）                                              │
└───────────────────────────────────┬───────────────────────────────────────────────────────┘
                                    │ 本机回环：http://127.0.0.1:47821 + Bearer token
                                    ▼
┌──────────────────────── 控制端（用户本机，P2PRemote）───────────────────────────────────────┐
│  P2PRemote.AgentApi（新增）                                                                 │
│    ├─ LoopbackHttpServer + WebSocket /v1/events（token 鉴权、限流、Host 头校验）              │
│    ├─ SessionPool（每设备 1 会话；同账号；串行作业队列；全局并发上限）                         │
│    ├─ JobStore（作业状态/输出缓冲/回执，内存有界；支持 afterSeq 补拉）                        │
│    ├─ ControllerAuditSink（本机审计 JSONL；供 /v1/audit 查询）                               │
│    └─ AgentPolicyConfig（本地允许设备/上限/超时；管理员请求总开关仅设置页可改）                  │
│  设置页 / 状态栏（WPF，仅设置与提示，不做 AI 面板）：启用 API、token 生成/轮换、允许设备、审计查看  │
├──────────────────────── 会话层（复用现有）────────────────────────────────────────────────┤
│  ConnectionNegotiator（打洞→直连 ARQ→回退 Relay；同账号免密；E2E 握手接入）                    │
│  AuthClient（登录/设备列表/设备凭证）                                                       │
├──────────────────────── 传输层（复用 M1 + 新增 E2E）───────────────────────────────────────┤
│  ArqConnection + MuxChannel：0 Control | 1 Video | 2 Input | ... | 4 Terminal/AgentExec     │
│  [新增] EncryptedDatagramLink（PPE1 握手 + AEAD；直连/中继统一）                              │
└───────────────────────────────────┬───────────────────────────────────────────────────────┘
                                    │ UDP：Punch 协调 / 直连打洞 / Relay 兜底（密文数据面）
                                    ▼
┌──────────────────────── 被控端 Host（仅 Windows，P2PRemote.Host）───────────────────────────┐
│  Host 会话协调（复用 AcceptAsync；信道分发；信道 0 hello/bye）                                 │
│  Channel4Server（Terminal/AgentExec：作业状态机、输出分块、取消、超时、断线清理）               │
│  ExecPolicyEngine（本地策略：逐条确认、危险命令、管理员开关；权威判定）                         │
│  HostConfirmUI（本机逐条确认弹窗：命令全文/来源/风险/倒计时；默认拒绝）                         │
│  CommandExecutor（Windows：PowerShell/cmd；进程树、退出码、流式输出；非提权默认）               │
│  HostAuditLog（本地权威 JSONL，append-only）                                                │
│  HostVisibility（托盘/悬浮条/Toast：常驻可见，一键停止）                                      │
│  HostSettings（仅本机 UI：允许 Agent 操作[默认关]、逐条确认[强制开]、允许管理员[默认关]）        │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

### 3.2 模块清单（提案，供实施拆分）

| 模块 | 新增/修改 | 职责 |
|---|---|---|
| `src/P2PRemote.Crypto`（或 `Transport` 内） | 新增 | `DeviceIdentity`（Ed25519 密钥生成/DPAPI 存取）、`Ppe1Handshake`、`EncryptedDatagramLink`、`ServerSignatureVerifier` |
| `src/P2PRemote.Transport` | 修改 | 冻结 `MuxChannelIds`；`IDatagramLink` 装饰链兼容加密链路；不改 ARQ 语义 |
| `src/P2PRemote.Session/Punch/PunchClient.cs` | 修改 | 解析并校验 `peer_identity` + `server_sig`；暴露给协商层 |
| `src/P2PRemote.Session/ConnectionNegotiator.cs` | 修改 | 直连/中继建立后执行 PPE1 握手再进 ARQ；握手失败处理与超时调整 |
| `src/P2PRemote.Session/Auth/AuthClient.cs` | 修改 | 设备身份公钥登记/查询（新服务端接口，见 §6.6） |
| `src/P2PRemote.Session/Channel4/`（新增） | 新增 | 信道 4 消息定义、编解码、作业客户端 `AgentExecClient` |
| `src/P2PRemote.Agent/`（新增） | 新增 | `AgentApiServer`（HTTP/WS）、`SessionPool`、`JobStore`、`AgentPolicyConfig`、`ControllerAuditSink`、token 管理 |
| `src/P2PRemote.Host/Channel4/`（新增） | 新增 | `Channel4Server`、`CommandExecutor`（Windows）、`ExecPolicyEngine`、`HostAuditLog`、`HostVisibility` |
| `src/P2PRemote.App/`（WPF，全仓库） | 修改 | 设置页（API 开关/token/允许设备/管理员请求开关/审计查看）；被控端设置与确认弹窗、可见性提示；**不做 AI 面板** |
| `server/auth/auth-server.js`、`server/punch/punch-server.js` | 修改（需拍板） | 设备公钥登记/查询；Punch 下发并签名对端身份（§6.6） |
| `tests/P2PRemote.SelfTest`、`tests/P2PRemote.ProtocolIT`、新增 `tests/P2PRemote.AgentIT` | 修改/新增 | E2E 握手/防篡改/防重放、信道 4 协议、API 契约与验收（§9） |

### 3.3 信任边界与禁止事项

- Harness 是**不可信输入源**：只能通过本机 token 鉴权的 API 提交结构化请求；不得接触 `device_secret`、账号 token、连接密码、设备身份私钥。
- 被控端 `ExecPolicyEngine + HostConfirmUI` 是**唯一授权决策点**；不信任控制端/协议中的 `approved`、`riskLevel`、`admin` 等自报字段。
- 被控端 `CommandExecutor` 是**唯一执行点**；不解析自然语言、不接模型。
- 禁止：内置模型/AI 面板；被控端静默/隐藏执行；无人值守自动批准；通过 API 修改被控端策略或管理员开关；把 token 放 URL query 或写入日志。

---

## 4. 本机接口：选型与契约

### 4.1 选型：本地 HTTP + WebSocket（不做 MCP）

| 维度 | 本地 HTTP + WebSocket（选定） | MCP |
|---|---|---|
| 通用 Harness 支持 | 任何语言/运行时都能发 HTTP、开 WS；curl/脚本即可接入与验收 | 需要 Harness 内置 MCP 客户端；stdio 形态最常见，Streamable HTTP 等形态支持度不一 |
| 稳定性 | HTTP/WS 标准稳定，协议版本由本项目自控 | MCP 规范与传输形态仍在演进，需跟随升级 |
| token 鉴权 | Bearer token 自然适配（HTTP 头 / WS 握手头或首帧认证） | stdio 形态无网络 token；HTTP 形态鉴权依赖较新规范 |
| 流式输出/取消/审计/设置 | WS 推送事件 + REST 查询/操作，模型简单 | 需借助 progress/cancel 通知，能力映射受限 |
| 测试与排障 | ProtocolIT 直接 HTTP/WS 断言 | 需 MCP 客户端测试桩 |

**理由**：MVP 目标是「稳定支撑通用 Harness」，HTTP/WS 覆盖面最广、协议最稳定、token 鉴权最直接、流式/取消/审计/设置都能自然表达。MCP 适配层留作后续可选项（不改核心 API），本步不做。

### 4.2 通用约定

- **监听**：`127.0.0.1:47821`（TCP，可配置；避开团队档案中预留的 UDP 47820 LAN 发现）。**仅绑定回环**；拒绝非回环来源；校验 `Host` 头为 `127.0.0.1:<port>` 或 `localhost:<port>`（防 DNS rebinding）；不返回 CORS 通配头。
- **开关**：默认关闭；用户在客户端设置页显式启用；启用时生成 token。
- **token**：32 字节随机数 → 64 位 hex；DPAPI（CurrentUser）存储；仅在设置页显示/复制/轮换/关闭；请求头 `Authorization: Bearer <token>`；常量时间比较；**禁止 query 传 token**；日志不记录 token。
- **WebSocket 鉴权**：优先握手请求头 `Authorization: Bearer <token>`；若 Harness 无法设置头，允许连接后 5 秒内发送首帧 `{"type":"auth","token":"..."}`，超时关闭（4001）。
- **格式**：请求/响应 `application/json; charset=utf-8`；字段 camelCase；时间为 ISO-8601 UTC；ID 为不透明字符串（`ses_`/`job_` 前缀 + 随机）。
- **成功/失败信封**：成功 `{"ok":true, ...}`；失败 HTTP 4xx/5xx + `{"ok":false,"code":"...","error":"...","retryAfterMs"?:N}`。
- **限流**：单 token 每 IP（仅本机）基础限流（如 120 req/min，可配置）；作业并发受 SessionPool 与 Host 限制。
- **大小限制**：请求体 ≤ 64 KiB；`maxOutputBytes` 默认 1 MiB、上限由 Host 策略裁剪；`timeoutMs` 默认 60s、上限由 Host 策略裁剪。

### 4.3 REST 接口契约

#### 4.3.1 设备与会话

| 方法与路径 | 说明 |
|---|---|
| `GET /v1/health` | 存活/版本：`{"ok":true,"version":"x.y.z","protocolVersion":1,"apiEnabled":true}` |
| `GET /v1/devices` | 当前账号设备列表（来自 Auth `GET /api/device`）：`{"ok":true,"devices":[{"deviceId":"924018573","name":null,"isCurrentDevice":true,"presence":"unknown"}]}`。**现状服务端无单设备在线查询**，`presence` 固定 `unknown`（§10-C4） |
| `POST /v1/sessions` | 建立到目标设备的 Agent 会话（仅同账号；复用 `ConnectionNegotiator` + PPE1 + 信道 4 `agent_hello`）。同一设备已有活跃会话时返回现有会话（`reused:true`） |
| `GET /v1/sessions` | 列出会话（状态、设备、创建时间、最后活动时间） |
| `GET /v1/sessions/{sessionId}` | 查询单个会话状态/能力/策略 |
| `DELETE /v1/sessions/{sessionId}` | 优雅关闭会话（信道 0 `bye` + ARQ Close；默认终止该会话运行中作业并杀进程树） |

`POST /v1/sessions` 请求：

```json
{ "deviceId": "924018573", "waitMs": 20000 }
```

- `waitMs` 可选，默认 20000；0 表示立即返回（异步连接，通过 WS `session.state` 或轮询获取结果）。

成功响应（`200`/`201`）：

```json
{
  "ok": true,
  "sessionId": "ses_7f3c9a12",
  "deviceId": "924018573",
  "state": "connected",
  "reused": false,
  "createdAt": "2026-12-26T08:00:00Z",
  "capabilities": {
    "exec": true,
    "pty": false,
    "adminAllowed": false,
    "requirePerCommandConfirm": true,
    "unattendedAllowed": false,
    "maxConcurrentJobs": 1,
    "maxOutputBytes": 1048576,
    "maxTimeoutMs": 300000
  },
  "policy": { "agentEnabled": true, "policyVersion": 3 }
}
```

- `state`：`connecting | negotiating | handshaking | connected | closing | closed | failed`。
- 被控端未开启「允许 Agent 操作」：`403 {"ok":false,"code":"AGENT_DISABLED","error":"被控端未开启 Agent 操作"}`。
- 目标非本账号/跨账号：`403 {"ok":false,"code":"CROSS_ACCOUNT_NOT_ALLOWED",...}`（MVP 仅同账号，D7）。
- 设备不在本地允许列表：`403 {"ok":false,"code":"DEVICE_NOT_ALLOWED",...}`。
- 连接/握手失败：`502 {"ok":false,"code":"CONNECT_FAILED"|"PEER_AUTH_FAILED","error":"..."}`。

`GET /v1/sessions/{sessionId}` 响应：同上结构 + `lastActivityAt`、`error`（失败时）。

#### 4.3.2 命令执行、状态与取消

| 方法与路径 | 说明 |
|---|---|
| `POST /v1/sessions/{sessionId}/exec` | 提交一条命令作业（**异步**，返回 `jobId`；输出走 WS，或 `GET /v1/jobs/{jobId}/output` 补拉） |
| `GET /v1/jobs/{jobId}` | 查询作业状态/回执（含 `hostAuditId`） |
| `POST /v1/jobs/{jobId}/cancel` | 取消作业（幂等） |
| `GET /v1/jobs/{jobId}/output?afterSeq=0` | 补拉输出分块（WS 断线/慢消费兜底；缓冲区有界） |

`POST /v1/sessions/{sessionId}/exec` 请求：

```json
{
  "command": "Get-ChildItem -Force",
  "args": null,
  "shell": "powershell",
  "cwd": "C:\\Users\\me",
  "timeoutMs": 60000,
  "maxOutputBytes": 1048576,
  "idempotencyKey": "run-42-step-3",
  "reason": "列出用户目录"
}
```

- `shell`：`powershell`（默认）| `cmd`；被控端仅 Windows。
- `command`：非空字符串；`args` 为可选字符串数组（为 null 时按 shell 命令文本执行；提供时按参数拼接并记录审计）。`reason` 仅展示/审计，可选。
- 每条命令都会触发被控端本机确认（D5）；`idempotencyKey` 用于重连去重（§5.5）。
- 参数校验失败：`400 VALIDATION_ERROR`；会话不存在：`404 NOT_FOUND`；会话未连接：`409 SESSION_NOT_CONNECTED`；本地并发/队列满：`429 RATE_LIMITED`。

成功响应（`202`）：

```json
{
  "ok": true,
  "jobId": "job_9a1b2c3d",
  "sessionId": "ses_7f3c9a12",
  "state": "pending_confirm",
  "createdAt": "2026-12-26T08:00:01Z"
}
```

- `state` 初始为 `queued | pending_confirm | waiting_confirm`（以被控端回执为准）；后续变化通过 WS 事件推送。

`GET /v1/jobs/{jobId}` 响应：

```json
{
  "ok": true,
  "job": {
    "jobId": "job_9a1b2c3d",
    "sessionId": "ses_7f3c9a12",
    "deviceId": "924018573",
    "state": "exited",
    "exitCode": 0,
    "signal": null,
    "startedAt": "2026-12-26T08:00:05Z",
    "finishedAt": "2026-12-26T08:00:06Z",
    "durationMs": 1024,
    "outputBytes": 2048,
    "truncated": false,
    "hostAuditId": "ha_5e6f7a8b",
    "confirm": { "confirmId": "cf_1a2b", "result": "allowed", "decidedAt": "2026-12-26T08:00:04Z" },
    "error": null
  }
}
```

- `state`：`queued | waiting_confirm | running | exited | cancelled | timeout | failed | denied`。
- `denied` 时 `error` 为 `{code, message}`（如 `USER_REJECTED`、`CONFIRM_TIMEOUT`、`POLICY_DENIED`、`ADMIN_REQUIRED`）。

`POST /v1/jobs/{jobId}/cancel` 请求 `{"reason":"..."}`（可选）→ `202 {"ok":true,"jobId":"...","state":"cancelling"}`；终态事件 `job.finished`（`state:"cancelled"`）。

`GET /v1/jobs/{jobId}/output?afterSeq=0` 响应：

```json
{
  "ok": true,
  "jobId": "job_9a1b2c3d",
  "chunks": [
    { "seq": 0, "stream": "stdout", "encoding": "utf-8", "offset": 0, "data": "..." }
  ],
  "nextSeq": 1,
  "eof": false
}
```

- 输出缓冲受 `maxOutputBytes` 限制；作业结束且缓冲区被淘汰后返回 `410 OUTPUT_EVICTED`（控制端审计仍可查摘要）。

#### 4.3.3 审计查询

| 方法与路径 | 说明 |
|---|---|
| `GET /v1/audit` | 查询**控制端**审计（`%LocalAppData%\P2PRemote\audit\agent-controller-*.jsonl`）；被控端审计仅在 Host 本机查看/导出，不经 API 暴露（§10-C6） |

查询参数：`from`、`to`（ISO-8601）、`deviceId`、`sessionId`、`jobId`、`event`、`limit`（默认 50，最大 200）、`cursor`。

响应：

```json
{
  "ok": true,
  "items": [
    {
      "ts": "2026-12-26T08:00:04Z",
      "event": "confirm_result",
      "sessionId": "ses_7f3c9a12",
      "jobId": "job_9a1b2c3d",
      "deviceId": "924018573",
      "hostAuditId": "ha_5e6f7a8b",
      "detail": { "result": "allowed" }
    }
  ],
  "nextCursor": null
}
```

- 控制端审计事件：`api_request`、`session_open`、`session_close`、`exec_requested`、`job_state`、`confirm_result`、`exec_finished`、`exec_denied`、`exec_cancelled`、`reconnect`、`error`。敏感信息按 §7.4 脱敏。

#### 4.3.4 权限设置

| 方法与路径 | 说明 |
|---|---|
| `GET /v1/settings` | 读取本机 API 设置（不含 token） |
| `PATCH /v1/settings` | 修改**控制端侧**约束：`allowedDeviceIds`、`maxConcurrentSessions`、`defaultTimeoutMs`、`maxOutputBytes` |
| `GET /v1/devices/{deviceId}/policy` | 读取被控端最近一次协商的策略/能力（只读；未连接时 `policy:null, stale:true`） |
| `POST /v1/sessions/{sessionId}/admin-request` | 请求为当前会话开启管理员模式；需被控端本机显式确认；默认关闭 |

`GET /v1/settings` 响应：

```json
{
  "ok": true,
  "settings": {
    "apiEnabled": true,
    "listen": { "host": "127.0.0.1", "port": 47821 },
    "tokenConfigured": true,
    "allowedDeviceIds": ["924018573"],
    "maxConcurrentSessions": 4,
    "defaultTimeoutMs": 60000,
    "maxOutputBytes": 1048576,
    "allowAdminRequest": false
  }
}
```

- `allowedDeviceIds`：空数组表示**不允许任何设备**（保守默认）；用户可在设置页或通过 `PATCH` 添加同账号设备。
- 只读字段（仅客户端设置页可改）：`apiEnabled`、`listen`、`tokenConfigured`、`allowAdminRequest`（API 不能自行开启管理员请求）。
- 被控端策略（`agentEnabled`、`requirePerCommandConfirm` 强制 true、`adminAllowed`、`unattendedAllowed` 固定 false）**只能在被控端本机设置页修改**，API 只读。
- `PATCH /v1/settings` 请求示例：`{"allowedDeviceIds":["924018573"],"maxConcurrentSessions":2,"defaultTimeoutMs":30000}`；返回更新后的 `settings`。

`POST /v1/sessions/{sessionId}/admin-request` 请求 `{"reason":"需要安装驱动"}`：

- 前置条件：控制端 `allowAdminRequest=true`（设置页）且被控端 `adminAllowed=true`（本机设置页）；否则 `403 ADMIN_REQUEST_DISABLED` / `ADMIN_NOT_ALLOWED`。
- 成功：`202 {"ok":true,"state":"pending_confirm"}`；被控端本机弹窗确认后通过 WS `session.policy` 事件返回 `adminMode:"enabled"|"denied"`。
- 管理员模式仅当前会话有效，会话结束/断开即失效；每条管理员命令仍逐条确认。

### 4.4 WebSocket 事件契约

- 连接：`GET /v1/events`（Upgrade）。服务端推送事件；客户端可发送 `{"type":"subscribe","sessionId":"...","jobId":"..."}`（缺省订阅全部）、`{"type":"ping"}`（服务端回 `{"type":"pong"}`）。
- 事件信封：

```json
{
  "type": "event",
  "eventSeq": 42,
  "event": "job.output",
  "ts": "2026-12-26T08:00:05Z",
  "sessionId": "ses_7f3c9a12",
  "jobId": "job_9a1b2c3d",
  "data": { "seq": 0, "stream": "stdout", "encoding": "utf-8", "offset": 0, "data": "..." }
}
```

- 事件类型与 `data`：

| event | data 关键字段 |
|---|---|
| `session.state` | `deviceId, state, error?` |
| `session.policy` | `capabilities, policy, adminMode?` |
| `job.state` | `state, startedAt?, confirm?` |
| `job.waiting_confirm` | `confirmId, riskLevel, summary, expiresAt`（提示等待被控端本机确认） |
| `job.output` | `seq, stream("stdout"\|"stderr"), encoding, offset, data`（单块 ≤ 32 KiB；`data` 为 base64 时 `encoding:"base64"`） |
| `job.finished` | `state, exitCode?, signal?, startedAt, finishedAt, durationMs, outputBytes, truncated, hostAuditId, policyDecision` |
| `job.denied` | `code, message, hostAuditId` |
| `audit.appended` | 控制端审计新增（可选，便于 Harness 实时观察） |

- **顺序与恢复**：`eventSeq` 为服务端进程内单调递增，不持久化、不保证重连补发。WS 断开后 Harness 通过 `GET /v1/jobs/{jobId}`、`GET /v1/jobs/{jobId}/output?afterSeq=`、`GET /v1/audit` 对账。
- **背压**：单连接待发缓冲上限（建议 4 MiB）；超限关闭连接（1009/1013），作业不受影响，Harness 用补拉接口恢复。
- 服务端每 15s 发送 `{"type":"ping"}`，客户端需回 `pong`；否则 45s 后关闭。

### 4.5 错误码（HTTP 与 WS 共用）

| code | HTTP | 含义 |
|---|---|---|
| `TOKEN_INVALID` / `TOKEN_MISSING` | 401 | token 缺失/错误/已轮换 |
| `VALIDATION_ERROR` | 400 | 字段缺失/非法/超限 |
| `DEVICE_NOT_ALLOWED` | 403 | 不在 `allowedDeviceIds` |
| `CROSS_ACCOUNT_NOT_ALLOWED` | 403 | 目标非本账号（MVP 不开放） |
| `AGENT_DISABLED` | 403 | 被控端未开启 Agent 操作 |
| `ADMIN_REQUEST_DISABLED` / `ADMIN_NOT_ALLOWED` | 403 | 管理员请求开关未开/被控端不允许 |
| `NOT_FOUND` | 404 | 会话/作业/设备不存在 |
| `SESSION_NOT_CONNECTED` | 409 | 会话未就绪或已关闭 |
| `OUTPUT_EVICTED` | 410 | 输出缓冲已淘汰，仅剩审计摘要 |
| `RATE_LIMITED` / `BUSY` | 429 | 本地限流或队列满 |
| `CONNECT_FAILED` | 502 | 打洞/中继/ARQ 失败 |
| `PEER_AUTH_FAILED` | 502 | E2E 对端认证失败（签名/身份/会话绑定不通过） |
| `INTERNAL_ERROR` | 500 | 未预期错误 |

---

## 5. 信道 4：Terminal / AgentExec 协议（冻结）

### 5.1 信道表冻结（D4）

| 信道 | 用途 | 状态 |
|---|---|---|
| 0 | 控制（`hello / start_video / request_keyframe / bye / error / input`） | 现状不变 |
| 1 | 视频帧（M2c） | 现状不变 |
| 2 | 输入事件 | 现状不变 |
| 3 | 剪贴板 | 预留（编号见 §10-C1） |
| **4** | **Terminal / AgentExec（远程终端与 Agent 操作共用）** | **冻结（D4）**；MVP 只实现 `exec_*` 作业消息，`pty_*` 预留 |
| 5 | 文件传输 | 建议（原代码 4 → 5；见 §10-C1） |
| 6 | 音频 | 建议（现状 6） |
| 7 | 端口映射 | 建议（见 §10-C1） |

- 实现前必须把 `TransportConstants.MuxChannelIds` 更新为冻结值，并同步 `README.md`、`DESIGN_SPEC.md` 及并行任务；当前仅常量，无实现依赖，改动安全。
- 不改控制信道 0 承载 Agent 消息；会话关闭沿用信道 0 `bye` + ARQ Close。

### 5.2 封装与消息清单

- 每条 mux 消息 = 一个 UTF-8 JSON 对象；`type` + `protocolVersion`（MVP=1）；camelCase 字段；请求 ≤ 64 KiB；输出分块 ≤ 32 KiB。
- 消息：

| 方向 | type | 关键字段 | 说明 |
|---|---|---|---|
| Host→控制端 | `agent_hello` | `protocolVersion, hostId, os("windows"), shells["powershell","cmd"], policyVersion, capabilities{exec, pty, adminAllowed, requirePerCommandConfirm, unattendedAllowed, maxConcurrentJobs, maxOutputBytes, maxTimeoutMs}, policy{agentEnabled}` | 信道打开后 Host 主动发送；`requirePerCommandConfirm` 恒为 `true`；`unattendedAllowed` 恒为 `false`；`pty` MVP 为 `false` |
| 控制端→Host | `exec_request` | `jobId, idempotencyKey?, shell, command, args?[], cwd?, timeoutMs, maxOutputBytes?, reason?, requester{agentId?, agentName?, runId?}` | `requester` 为自报，仅展示/审计，不可信 |
| Host→控制端 | `exec_waiting_confirm` | `jobId, confirmId, riskLevel("normal"\|"dangerous"\|"admin"), summary, expiresAt` | 每条命令均触发；控制端只展示「等待被控端确认」 |
| Host→控制端 | `exec_accepted` | `jobId, state("queued"\|"running"), startedAt?` | 本机用户允许后发送 |
| Host→控制端 | `exec_output` | `jobId, seq, stream("stdout"\|"stderr"), encoding("utf-8"\|"base64"), offset, data` | 分块流式输出 |
| Host→控制端 | `exec_exit` | `jobId, state("exited"\|"cancelled"\|"timeout"\|"failed"), exitCode?, signal?, startedAt, finishedAt, durationMs, outputBytes, truncated, hostAuditId, policyDecision` | 回执 |
| Host→控制端 | `exec_denied` | `jobId, code, message, hostAuditId` | `code`：`POLICY_DENIED / USER_REJECTED / CONFIRM_TIMEOUT / ADMIN_REQUIRED / UNSUPPORTED / BUSY / INVALID_REQUEST` |
| 控制端→Host | `exec_cancel` | `jobId, reason?` | 先优雅（Ctrl+C/CTRL_BREAK）后强杀进程树 |
| 控制端→Host | `job_status_query` | `jobId` 或 `idempotencyKey` | 重连对账 |
| Host→控制端 | `job_status` | `jobId, state, startedAt?, exitCode?, lastOutputSeq?, hostAuditId?` | `state` 含 `unknown` |
| 控制端→Host | `admin_mode_request` | `reason` | 请求本会话管理员模式；Host 本机确认 |
| Host→控制端 | `admin_mode_result` | `state("enabled"\|"denied"\|"pending"), expiresAt?` | 仅当前会话有效；每条命令仍逐条确认 |
| Host→控制端 | `agent_error` | `jobId?, code, message` | 版本不支持/参数非法/协议错误 |
| 预留（MVP 不实现） | `pty_open / pty_input / pty_output / pty_resize / pty_close` | — | 远程终端复用信道 4 时使用，编号与语义在此预留，避免后续冲突 |

### 5.3 作业状态机（Host 侧）

```text
exec_request ──策略拒绝──▶ exec_denied(POLICY_DENIED / ADMIN_REQUIRED / UNSUPPORTED / BUSY)
     │
     └─▶ waiting_confirm（本机弹窗，默认拒绝/超时拒绝）
              ├─拒绝/超时──▶ exec_denied(USER_REJECTED / CONFIRM_TIMEOUT)
              └─允许──▶ exec_accepted(queued) ──▶ running ──▶ exec_exit(exited)
                                                    ├─exec_cancel──▶ exec_exit(cancelled)
                                                    ├─超时──▶ exec_exit(timeout)
                                                    └─异常──▶ exec_exit(failed)
```

- **逐条确认（D5）**：每条 `exec_request` 都进入 `waiting_confirm`；不存在「本会话全部允许」「记住命令」的快捷放行。确认弹窗展示：完整命令与参数、`cwd`、shell、来源设备/Agent 自报信息、风险等级、倒计时（默认 60s，可配置）、允许/拒绝按钮；关闭/失焦不视为允许。
- **管理员命令**：`adminAllowed=false` 时直接 `exec_denied(ADMIN_REQUIRED)`；即使 `adminAllowed=true`，也需当前会话 `admin_mode` 为 `enabled` 且逐条确认。
- **取消/超时**：Host 执行超时强制终止进程树；控制端取消先优雅后强杀（宽限 3s）。
- **断线**：ARQ 断开时 Host 终止本会话所有 `running` 作业并杀进程树、写审计；重连后 `job_status_query` 对账（见 §5.5）。
- **输出限制**：单块 ≤ 32 KiB；总输出超过 `maxOutputBytes` 截断并置 `truncated:true`；Host 侧输出节流，避免饿死同连接视频/输入（连接级 cwnd 共享）。

### 5.4 审计事件（Host 权威）

- 本地 JSONL：`%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl`（append-only；系统/管理员写，当前用户可读；轮转与保留期见 §7.4）。
- 事件：`session_open / session_close / exec_requested / policy_decision / confirm_shown / confirm_result / exec_started / exec_finished / exec_denied / exec_cancelled / admin_mode_requested / admin_mode_result / reconnect / job_status_query`。
- 每条记录含 `hostAuditId`、`jobId`、`sessionId`、`peerDeviceId`、`peerIdentityFingerprint`（E2E 对端公钥指纹）、`requester`（自报）、`command`（按 §7.4 脱敏）、`cwd`、`shell`、`riskLevel`、`policyDecision`、`confirmId/confirmResult`、`exitCode/durationMs/outputBytes/truncated`、`hostVersion/policyVersion`。

### 5.5 断线与重连（MVP 语义）

- 默认 **at-most-once**：未收到 `exec_exit/exec_denied` 前不自动重发同一 `jobId`。
- 重连后 `job_status_query`：终态 → 补回执；`running` → 控制端仅可 `exec_cancel`（MVP 不实现输出重新附着）；`unknown` → 标记「结果未知，人工核查」，不自动重跑。
- 仅当请求显式带 `idempotencyKey` 且 Host 侧命中同键历史记录时，返回既有结果而不重复执行（Host 保留最近作业记录表，容量/时长待定，内存有界）。
- 重连退避 1s/2s/4s/8s，最多 3~4 次；重连需重新握手（新临时密钥），不恢复旧会话密钥。

---

## 6. E2E 与对端认证最小方案（PPE1，前置项）

### 6.1 目标与威胁

- 目标：数据面（直连与中继）**机密性 + 完整性 + 双向对端认证**；防中间人替换对端/注入命令、防重放、防 Punch 响应伪造；会话级前向保密。
- 不在本方案内解决：Auth 仍为明文 HTTP 的凭据传输风险（§10-C2）、服务端账号体系与审计、流量分析。

### 6.2 身份与密钥

- **设备身份**：每设备生成 Ed25519 长期密钥对（`device_identity_key`）；私钥 DPAPI（CurrentUser）存 `%LocalAppData%\P2PRemote\keys\device_identity.key`；公钥 `identityPub`（32 字节 base64url）在设备申领/首次启用时登记到 Auth（`POST /api/device/identity`，用 `device_id + device_secret` 认证；`GET /api/device/identity?device_id=` 供 Punch 查询，服务端内部调用）。
- **会话临时密钥**：每次连接生成 X25519 临时密钥对（内存，不落盘），握手后派生会话密钥，连接关闭即销毁。
- **服务器签名密钥**：服务端 Ed25519 签名密钥（Auth/Punch 共享配置，私钥仅在服务器）；客户端内置其公钥（`ServerEndpoints` 配置），用于验证 Punch 下发的对端身份绑定。

### 6.3 Punch 身份绑定（服务端最小改动）

- `punch` / `incoming` 新增字段：`peer_device_id`、`peer_identity`（Ed25519 公钥 base64url）、`server_sig`。
- `server_sig` = 服务器 Ed25519 签名，覆盖规范化字符串：
  `PPE1|v1|session|initiator_device_id|responder_device_id|initiator_identity|responder_identity|same_owner|expires`。
- 客户端收到 `punch`/`incoming` 后**先验签**（内置服务器公钥），校验 `session`、双方设备 ID、`peer_identity` 与签名一致；失败则中止连接（不发起探测/ARQ）。这同时修复了「Punch 收包不校验来源/可伪造 incoming」的问题。

### 6.4 握手（在链路建立后、ARQ Connect 之前）

```text
控制端(initiator)                                         被控端(responder)
  │  Punch connect + 验 server_sig                             │ Punch incoming + 验 server_sig
  │  探测成功(直连) 或 Relay ready                               │ 探测成功 或 Relay ready
  │────────── PPE1 ClientHello ──────────────────────────────▶│
  │  {sessionTag, initiatorId, ephX25519_pub, nonce, suites}   │
  │◀───────── PPE1 ServerHello ───────────────────────────────│
  │  {responderId, ephX25519_pub, nonce, identityPub,          │
  │   sig_ed25519(transcript)}                                 │
  │  校验：identityPub == Punch 下发的 peer_identity；验签       │
  │────────── PPE1 ClientAuth ────────────────────────────────▶│
  │  {identityPub, sig_ed25519(transcript)}                    │
  │                                                            │ 校验身份与签名
  │  双方：shared = X25519(eph_priv, peer_eph_pub)              │
  │        key = HKDF-SHA256(salt=SHA256(session),              │
  │               ikm=shared, info="PPE1|v1|" + transcriptHash) │
  │────────── 进入加密数据面（AEAD），随后 ARQ Connect/Accept ───▶│
```

- `transcript` = `PPE1|v1|session|initiatorId|responderId|initiatorIdentity|responderIdentity|ephC|ephS|nonceC|nonceS`（双方一致拼接）；签名覆盖 `SHA256(transcript)`。
- 帧格式：`magic "PPE1"(4) | ver(1) | type(1: 1=ClientHello,2=ServerHello,3=ClientAuth,4=Data) | flags(1) | len(2 BE) | payload`。
- 重发：initiator 每 200ms 重发 ClientHello，总超时与直连 ARQ 握手超时合并考虑（见 §6.6）；responder 对同 `session` 重复 ClientHello 幂等重发 ServerHello。
- 失败处理：身份不符/验签失败/超时 → 中止该路径（直连失败可回退中继重试一次完整握手；仍失败则 `PEER_AUTH_FAILED`），不进入 ARQ。

### 6.5 加密数据面

- 算法：AES-256-GCM（.NET BCL `AesGcm`）或 ChaCha20-Poly1305，握手协商（MVP 固定 AES-256-GCM）；密钥由 HKDF 派生 `c2sKey`、`s2cKey`（各 32 字节）。
- 每个 Data 帧：`nonce = dirByte(1) | counter(8 BE) | 0x000000`（12 字节，计数器每方向独立递增，连接内不复用）；`AAD = magic|ver|type|flags|len`；密文含 16 字节 tag。
- 接收端维护 64/128 位滑动重放窗口，拒绝重复/过旧 counter；解密失败丢弃并计数（超过阈值断开）。
- 链路装饰顺序：
  - 直连：`UdpDatagramLink` → `EncryptedDatagramLink` → `ArqConnection`
  - 中继：`UdpDatagramLink` → `RelayDatagramLink`（0x01/0x02/0x03）→ `EncryptedDatagramLink` → `ArqConnection`
  - 即 Relay 只看到 `0x02 + session + 密文`；ARQ 的 Connect/Ack/Nack/Ping/Pong/Data 全部在加密帧内。
- 兼容：旧客户端无 PPE1 无法与新端建连（见 §10-C2 过渡策略）。

### 6.6 与现有连接流程整合与最小服务端改动

**客户端改动**：
- `ConnectionNegotiator.EstablishAsync`：直连探测成功/Relay ready 后，先执行 `Ppe1Handshake`（角色由 `offer.IsInitiator` 决定），再用 `EncryptedDatagramLink` 包装后调用 `ArqConnection.ConnectAsync/AcceptAsync`。
- 直连路径总预算：现有 `DirectHandshakeTimeoutMs = 3000`（`ConnectionNegotiator.cs:63`）需覆盖 PPE1 握手 + ARQ 握手；建议调至 5000ms（可配置），超时仍回退中继（中继路径重新完整握手）。
- `PunchClient`：解析并校验 `peer_identity`/`server_sig`；提供 `PunchOffer.PeerIdentity`；验签失败抛 `PeerAuthenticationException`。
- 被控端 `AcceptAsync` 同样执行 responder 握手与验签。

**服务端最小改动（需用户拍板，§10-C2）**：
1. Auth：`devices[id]` 增加 `identity_pub`；新增 `POST /api/device/identity`（设备凭证认证登记/轮换公钥）与内部查询接口；`/api/device/verify` 可附带返回 `identity_pub`。
2. Punch：`connect` 校验通过后查询双方 `identity_pub`，在 `punch`/`incoming` 中附加 `peer_device_id`、`peer_identity`、`server_sig`；配置服务器 Ed25519 签名私钥；`punch`/`incoming` 其他字段不变。
3. 兼容性：新字段为追加；旧客户端忽略新字段仍可用旧链路（但**新 Host 强制要求 PPE1** 时旧控制端会被拒）。过渡期方案（如服务端下发 `e2e_required` 或版本门控）需用户决定。

**零服务端改动降级（不推荐，仅列出）**：TOFU（首次见到的对端公钥按 deviceId 固定，变更告警）+ 人工核对指纹。无法防御首次连接中间人，且无法证明设备归属账号；需用户明确拍板才可采用。

---

## 7. 权限、确认、审计（MVP）

### 7.1 授权分层

| 层 | MVP 规则 |
|---|---|
| L1 连接授权 | 仅**同账号免密**（Punch `same_owner`）；跨账号设备码+密码票据路径**不开放给 Agent 操作**（现有票据授权仅继续服务普通远控，逻辑不变） |
| L2 被控端总开关 | Host 设置「允许 Agent 操作」默认**关**，需本机用户显式开启；关闭时 `agent_hello.policy.agentEnabled=false`，会话建立被拒（`AGENT_DISABLED`） |
| L3 作业策略 | Host `ExecPolicyEngine` 权威判定：危险命令识别、管理员判定、并发/超时/输出上限；未知命令按写操作处理 |
| L4 逐条确认 | 每条命令由 Host 本机弹窗确认（默认拒绝、超时拒绝）；控制端只显示等待状态 |
| L5 管理员 | 默认关；Host 设置显式开启 + 每次会话 `admin_mode_request` 经本机确认；仅当前会话有效；管理员命令仍逐条确认 |

### 7.2 危险命令识别（Host 本地，权威）

- 规则维度：破坏性（删除/格式化/分区/批量覆盖）、系统状态（关机重启/服务/注册表/计划任务/启动项）、账户权限（用户/ACL/提权/UAC/Defender/防火墙）、网络与远程（网络配置/远程服务/端口转发）、执行链（下载执行/编码命令/绕过执行策略/脚本宿主）、持久化/横向（WMI/远程执行/凭据读取）。
- 输入按结构化字段（`shell/command/args/cwd`）判定；脚本文件内容与混淆无法完全覆盖 → **逐条确认是主防线**，规则只用于标注风险等级与直接拒绝明确高危项。
- 控制端可在 UI/审计中展示风险等级，但不作为放行依据。

### 7.3 可见性与禁止静默后台执行

- 被控端会话期间常驻可见指示（托盘/悬浮条 + 开始/结束 Toast），显示「AI 智能体正在操作」、当前作业摘要、来源设备；提供「立即停止并断开」。
- 不提供隐藏/无提示执行模式；不随系统启动自动开启 Agent 操作；不提供无人值守/自动批准/限时免确认（D5）。
- 会话空闲超时断开；断开会话终止运行中作业并杀进程树。

### 7.4 审计

**被控端（权威）**：`%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl`，append-only，JSONL，字段见 §5.4；保留期默认 90 天（可配置，§10-C6）；容量上限轮转。
- 命令文本：默认记录并按常见敏感模式（`password=`、`token=`、`Authorization`、`-Password` 等）掩码，同时记录原始命令 SHA-256 以便比对；是否允许完整明文留存由用户决定（保守默认脱敏）。
- 输出：默认**不记录** stdout/stderr 全文，只记录字节数、截断标志、可选 SHA-256 摘要。
- 不记录：连接密码、`device_secret`、账号 token、票据、E2E 私钥/会话密钥。
- 仅在被控端本机查看/导出（设置页）；清除需本机管理员。

**控制端**：`%LocalAppData%\P2PRemote\audit\agent-controller-YYYYMM.jsonl`，记录 API 调用、会话、作业状态、确认结果、重连、错误；`/v1/audit` 可查（§4.3.3）；不记录 token 与设备密钥。

**关联**：`jobId`（控制端生成）↔ `hostAuditId`（被控端生成）↔ `sessionId` ↔ `confirmId`；时间戳统一 UTC。

**服务端**：现状仅 Auth 登录/密码/票据审计（`server/PROTOCOL.md` §2.3），不记录命令；MVP 不上报命令/审计到服务端（如需集中审计见 §10-C6）。

---

## 8. 复用关系与服务端改动汇总

| 现有能力 | 复用方式 |
|---|---|
| M1 ARQ + mux | 复用；新增 `EncryptedDatagramLink` 装饰层与信道 4 消息 |
| 打洞/中继选路 | 复用 `ConnectionNegotiator`；握手在探测/Relay ready 之后、ARQ 之前插入 |
| 跨账号票据授权 | 代码/服务端不变；MVP Agent 操作仅同账号，不使用票据（普通远控继续使用） |
| 同账号免密 | 复用 `same_owner`，并由 PPE1 对端身份认证补强（身份来自 Punch 签名绑定） |
| 控制信道 0 | 复用 `hello/bye` 会话语义；不承载 Agent 消息 |
| M2c 视频 / 输入信道 2 | 不变；Agent 会话可不启动视频；同连接时共享 cwnd，靠输出分块与节流避免饿死 |
| 远程终端（未实现） | 共用信道 4 与 `CommandExecutor`/策略/审计；`pty_*` 消息预留，MVP 不实现 |
| Auth 登录 token | 用于 `GET /v1/devices`（Auth `/api/device`）；不参与会话内认证 |

**服务端改动（仅 E2E 所需，均需用户拍板）**：
1. Auth：设备身份公钥登记/查询（`identity_pub`）；服务器签名密钥配置。
2. Punch：`punch`/`incoming` 追加 `peer_device_id / peer_identity / server_sig`；不改变既有字段与票据校验流程。
3. （建议但独立）Auth 目前为明文 HTTP（`AuthClient.cs:131`），密码/token/票据在公网明文传输；建议改 HTTPS 或至少列入风险接受（§10-C2）。
4. 其余（细粒度授权、服务端审计汇总、可续期票据、跨账号 Agent）**不在 MVP 范围**，未设计改动。

---

## 9. 最小落地顺序、涉及模块与验收点

> 顺序原则：先冻结常量与 E2E（D6），再被控端执行，再控制端 API，最后 UI 与验收。每阶段可独立验收，不把未验证项写成已通过。

### 阶段 0：冻结信道表与常量
- **改动**：`TransportConstants.MuxChannelIds`（4=Terminal/AgentExec；其余按 §10-C1 拍板结果）；同步 `README.md`、`DESIGN_SPEC.md` 与并行任务。
- **验收**：编译通过；现有 SelfTest/ProtocolIT 全绿；全仓无旧 `FileTransfer=4/Terminal=5` 引用残留。

### 阶段 1：E2E 身份与 Punch 身份绑定
- **模块**：`P2PRemote.Crypto/DeviceIdentity`、`AuthClient`、`PunchClient`、`server/auth`、`server/punch`、`MockServers`。
- **内容**：设备 Ed25519 密钥生成/DPAPI 存取；Auth 登记/查询公钥；Punch 下发并签名对端身份；客户端验签并校验 session/双方设备 ID。
- **验收**：
  - 设备首次启动生成密钥并登记；重启后复用同一密钥；
  - 篡改 `punch/incoming` 任一字段（`peer_identity`、`session`、`same_owner`、设备 ID）→ 客户端验签失败并中止，不发起探测/ARQ；
  - 错误服务器公钥 → 拒绝；未知/未登记对端 → 拒绝；
  - 现有同账号/跨账号普通远控流程回归通过（票据逻辑不变）。

### 阶段 2：PPE1 握手与加密数据面
- **模块**：`P2PRemote.Crypto/Ppe1Handshake`、`EncryptedDatagramLink`、`ConnectionNegotiator`、`PunchClient`；测试 `SelfTest`/`ProtocolIT`。
- **内容**：ClientHello/ServerHello/ClientAuth；HKDF + AEAD；重放窗口；直连与中继两条路径均接入；超时与回退；直连握手预算调至 5s（可配置）。
- **验收**：
  - 抓包验证：直连与中继路径均无明文 ARQ 载荷（命令/输出/控制消息不可见）；Relay 仅见 `0x02+session+密文`；
  - 冒充对端（攻击者自签身份）→ 握手失败 `PEER_AUTH_FAILED`；
  - 重放旧 ClientAuth/旧 Data 帧 → 拒绝；跨 `session` 重放 → 拒绝；
  - 丢包/重复/乱序装饰链路下 M1 自测与 M2c 合成回环全绿；
  - 直连握手失败/超时仍能正确回退中继并完成握手+ARQ；
  - 旧端无 PPE1 与新端连接被明确拒绝（错误可读）。

### 阶段 3：被控端 Agent 执行（Host，仅 Windows）
- **模块**：`P2PRemote.Session/Channel4`（消息定义）、`P2PRemote.Host/Channel4`（`Channel4Server`、`CommandExecutor`、`ExecPolicyEngine`、`HostAuditLog`、`HostVisibility`）、`HostSettings`。
- **内容**：`agent_hello`；`exec_request` 逐条确认；非提权执行（PowerShell/cmd）；流式输出分块；取消/超时/断线杀进程树；危险命令规则；管理员开关与 `admin_mode_request`；审计；可见性提示。
- **验收**：
  - 每条命令都弹出本机确认；拒绝/超时 → `exec_denied` + 审计；允许 → `exec_accepted` → `exec_output` → `exec_exit`（退出码/耗时/`hostAuditId` 正确）；
  - 被控端总开关关闭时拒绝建立 Agent 会话；`adminAllowed=false` 时管理员命令 `ADMIN_REQUIRED`；开启后仍需会话管理员确认 + 逐条确认，会话结束失效；
  - 取消/超时/断线后进程树无残留；大输出按 `maxOutputBytes` 截断并置 `truncated`；
  - 审计事件完整、敏感字段脱敏、不落密码/token/密钥；可见性提示常驻且一键停止有效；
  - 信道 4 版本不支持/非法请求返回 `agent_error`，不影响控制信道与视频。

### 阶段 4：控制端本机 HTTP/WS API
- **模块**：`P2PRemote.Agent`（`AgentApiServer`、`SessionPool`、`JobStore`、`AgentPolicyConfig`、`ControllerAuditSink`、token 管理）、`P2PRemote.Session/Channel4/AgentExecClient`。
- **内容**：loopback HTTP + WS、token 鉴权、§4 全部端点与事件、会话池（同账号、每设备 1 会话、串行队列）、取消、审计查询、设置与策略读取、管理员请求、重连对账。
- **验收**（ProtocolIT/AgentIT 自动化）：
  - 无 token/错 token/轮换后旧 token → 401；非回环来源不可达；`Host` 头非法拒绝；WS 头鉴权与首帧鉴权均可用；
  - `POST /v1/sessions` 同账号建立成功、跨账号/未允许设备/被控端未开启分别返回对应错误码；
  - `POST exec` → 202 + WS 全事件序列（`waiting_confirm` → `state` → `output` → `finished`）；`GET /v1/jobs/{id}` 与 WS 一致；
  - 取消/断线重连对账（不重复执行、`unknown` 不重跑）；同设备第二条命令排队；跨设备并发至上限；
  - `/v1/audit` 过滤/分页/脱敏正确；`PATCH /v1/settings` 仅能改允许字段；`admin-request` 前置条件与拒绝码正确；
  - WS 慢消费超限断开后，`GET output?afterSeq=` 可补齐。

### 阶段 5：WPF 设置与确认界面（无 AI 面板）
- **模块**：`P2PRemote.App` 设置页（控制端：启用 API、token 显示/复制/轮换、允许设备、管理员请求开关、审计查看；被控端：允许 Agent 操作、允许管理员、审计查看/导出）、`HostConfirmUI`、`HostVisibility`。
- **验收**：设置默认值符合 §7（Agent 操作默认关、逐条确认强制、管理员默认关、无无人值守项）；token 不落明文日志；确认弹窗信息完整且默认拒绝；可见性提示与一键停止可用。

### 阶段 6：整体安全与回归验收
- 安全：篡改/冒充/重放/明文抓包/审计泄露/API 越权（改被控端策略、伪造 `approved`、未授权设备）全部有对应用例与结论。
- 回归：M1/M2c 回环、跨账号普通远控、公网直连/中继选路不回归；未验证项明确列出，不写成通过。

---

## 10. 关键冲突与需用户拍板的点

| # | 冲突/缺口 | 事实与依据 | 需拍板 | 建议 |
|---|---|---|---|---|
| **C1** | 信道表其余编号冲突 | 代码/README：`Clipboard=3, FileTransfer=4, Terminal=5, Audio=6`（`TransportConstants.cs:47-56`、`README.md:79-86`）；团队档案：剪贴板 5、端口映射 6；用户已冻结 `4=Terminal/AgentExec` | 3/5/6/7 的最终归属，并通知并行任务同步 | `0 Control / 1 Video / 2 Input / 3 Clipboard / 4 Terminal-AgentExec / 5 FileTransfer / 6 Audio / 7 PortMapping`；仅改常量与文档，无实现依赖，现在改成本最低 |
| **C2** | E2E 需服务端改动 + Auth 明文 HTTP | 设备公钥登记/查询与 Punch 签名需改 Auth/Punch；Auth 当前为 `http://` 明文（`AuthClient.cs:131`），密码/token/票据公网明文；Punch UDP 无签名 | ① 是否批准 Auth/Punch 最小改动与上线方式（服务端为线上共享）；② 是否同时给 Auth 加 HTTPS（或接受现状风险）；③ 旧客户端过渡策略（强制 PPE1 或版本门控） | 批准最小改动；Auth 加 TLS 或明确风险接受；当前客户端少，建议统一升级并强制 PPE1，不做长过渡 |
| **C3** | 票据授权与 Agent 操作的关系 | 现有票据 120s 一次性、绑定发起设备，只证明连接授权；MVP 仅同账号不使用票据 | 确认 MVP 不开放跨账号 Agent（当前按 D7 保守默认）；若后续要开，需另设计（票据 TTL/续期、Agent 权限语义、服务端改动） | 保持同账号；跨账号留到后续单独立项 |
| **C4** | 仓库现状缺口 | 本快照无 `App`/`Host` 项目、无账号 token/设备密钥存储实现；Auth `GET /api/device` 仅返回 `device_id/created`，Punch `heartbeat_ack` 只有在线总数 → 无法提供单设备在线状态 | 确认在全仓库对齐模块路径；`GET /v1/devices` 的 `presence` 是否接受 MVP 固定 `unknown`，或需要服务端新增在线查询（扩大服务端改动） | 接受 `unknown`（连接时由 Punch 判定）；不为此扩大服务端范围 |
| **C5** | Harness 与客户端运行环境 | 本机 API 仅绑定 `127.0.0.1`、token 存于当前 Windows 用户 DPAPI | 确认 Harness 与 P2PRemote 是否同一 Windows 用户会话；若 Harness 在 WSL/容器/其他用户，回环与 DPAPI 不通用 | 按同用户会话设计；跨环境接入需另行决策（命名管道/端口/证书），本步不做 |
| **C6** | 审计范围与保留 | `/v1/audit` 仅控制端审计；被控端审计仅本机查看/导出；服务端不汇总 | 确认是否接受 MVP 范围；保留期默认 90 天是否合适；是否需要后续服务端汇总（新需求） | 接受本地审计；保留期做成可配置 |
| **C7** | 本快照 `DESIGN_SPEC` 无 Agent 相关 UI | 需新增设置项、确认弹窗、可见性提示、审计查看；不做 AI 面板 | 确认 UI 范围仅限上述四类（不含对话入口） | 按此范围交 UI 任务 |
| **C8** | 直连握手超时预算 | 现有直连 ARQ 握手超时 3s（`ConnectionNegotiator.cs:63`），加入 PPE1 握手后偏紧 | 是否接受将直连预算调到 5s（可配置） | 接受；中继回退逻辑不变 |

---

## 11. 风险与边界（MVP）

- **传输**：E2E 只覆盖数据面；Auth 明文 HTTP 风险需 C2 决策；Punch 签名密钥轮换需支持双公钥过渡（实现细节）。
- **提示词注入**：Harness 侧模型可能被远端输出/文件诱导；本软件不做模型，但通过逐条本机确认、危险规则、管理员默认关、输出不自动回灌来限制影响面。
- **危险命令绕过**：静态规则不能覆盖脚本/混淆；确认是主防线；不承诺「规则拦截所有危险命令」。
- **可用性**：逐条确认意味着每条命令都需被控端用户在场点击；这是 D5 的明确取舍，不提供无人值守/批量自动批准。
- **弱网**：ARQ 可靠有序；agent 输出与视频共享连接 cwnd；靠分块、总量上限、Host 节流缓解；断线重连不做输出续传（MVP）。
- **不在 MVP**：内置模型/AI 面板、MCP、跨账号 Agent、无人值守、远程终端 PTY 实现、文件传输/剪贴板/端口映射、服务端审计汇总、远程拉取被控端审计、非 Windows 被控端。
- **未实现声明**：本文所有新增模块、接口、协议、E2E、策略与审计均为设计；当前仓库仅有 M1/M2/M2c 与跨账号票据对接，且本快照无 App/Host 项目。

---

## 12. 参考

- [server/PROTOCOL.md](../server/PROTOCOL.md)
- [README.md](../README.md)（§1 模块、§2 设计、§4 验证、§5 已知限制）
- [WORK_SUMMARY_CLIENT_AUTH.md](../WORK_SUMMARY_CLIENT_AUTH.md)
- UI 规范：`/home/trae/p2premote-design-baseline/design/DESIGN_SPEC.md`（§5.2 `/agent`、§6 功能入口映射 L521/L530、§8.6 待确认 L621）
- 关键代码：`src/P2PRemote.Transport/TransportConstants.cs`、`src/P2PRemote.Transport/ArqConnection.cs`、`src/P2PRemote.Session/ControlChannel.cs`、`src/P2PRemote.Session/ConnectionNegotiator.cs`、`src/P2PRemote.Session/Punch/PunchClient.cs`、`src/P2PRemote.Session/Relay/RelayDatagramLink.cs`、`src/P2PRemote.Session/Auth/AuthClient.cs`
