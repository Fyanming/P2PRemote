# P2PRemote「Agent 操作」架构与协议方案（设计稿）

> **文档性质**：架构与协议层设计，**本步不实现**。除明确标注「现状」的条目外，本文所有模块、消息、字段、策略、审计与流程均为**提案**，不代表已实现或已上线。
>
> **依据**：仓库当前快照 `2f0c856`（`src/` 仅含 Transport / Video / Session / Media.Windows / Client 控制台工具）、`server/PROTOCOL.md`、`README.md`、`design/DESIGN_SPEC.md`（位于 `/home/trae/p2premote-design-baseline/design/`，本仓库快照未包含 `design/` 与 `src/P2PRemote.App`、`src/P2PRemote.Host` 项目）。
>
> **术语区分**（避免歧义）：
> - **AI 智能体**：发起操作的一方（外部 agent 或内置规划器），负责自然语言理解/任务规划。
> - **被控端 Host / Agent 进程**：P2PRemote 在被控电脑上的常驻程序（`DESIGN_SPEC.md` §5.2 称 `/agent`），是本功能的**唯一执行点与最终授权点**。
> - **Agent 操作**：本功能，指 AI 智能体通过远程命令行/作业接口操作用户的其他电脑。

---

## 0. 结论摘要

1. **架构位置**：控制侧新增独立的「自动化/Agent 适配层」（不依赖 WPF UI，可被 UI、本机 CLI、本地 IPC 复用）；被控侧在 Host 内新增「命令执行器 + 本地策略/确认引擎 + 本地审计」。传输完全复用现有 M1 ARQ 会话（打洞优先、失败回退中继），**不新增服务器链路**。
2. **信道选择**：推荐**新增专用 `AgentExec` mux 信道**承载结构化「作业」协议（请求 → 输出流 → 回执），不复用控制信道 0；是否复用/扩展「远程命令行」信道取决于 Q4/Q5（见 §6）。**当前信道编号存在三处不一致，必须先统一**（§2.2）。
3. **自然语言 → 命令**：推荐默认由**外部 AI 智能体自带模型**完成，P2PRemote 只提供结构化远程执行工具（CLI/IPC + tool schema）；**被控端绝不解析自然语言**。若内置模型，规划器只能放在控制侧（Q2）。
4. **权限模型**：四层授权（连接授权 → 会话能力协商 → 作业策略 → 被控端本地二次确认）；默认最小权限（非提权、写/危险命令需被控端本地确认、默认拒绝）；被控端常驻可见指示器，**禁止静默后台执行**。
5. **审计**：被控端本地权威审计（JSONL，append-only，含命令/策略/确认/退出码/`hostAuditId`），控制侧审计关联 `jobId`；服务端现有审计仅覆盖登录/密码/票据事件，**不含命令内容**。
6. **服务端改动**：MVP 在同账号免密场景**可零服务端改动**；但细粒度授权、服务端审计汇总、长时/可续期授权、同账号强身份校验均需服务端改动，**全部列为待用户决定**（§5.2）。
7. **关键前置风险（必须先决策）**：现状 ARQ 载荷**无加密、无对端认证**（仅 CRC32C 校验），Relay 转发明文；`PunchClient` 收包**不校验来源地址**。远程命令执行在该链路之上直接上线风险很高，建议把「补端到端认证加密」作为前置项（Q10）。
8. **待确认问题**：共 13 项，见 §6；关键信息缺失处本文不做假设，均以选项与影响列出。

---

## 1. 现状基线（读代码得到的事实）

### 1.1 传输内核 M1（`P2PRemote.Transport`）

| 项 | 现状 | 依据 |
|---|---|---|
| 协议 | 可靠 UDP（ARQ），32 字节包头，MTU 1200B，单条消息上限 32MB，分片/重组 | `TransportConstants.cs:25-44` |
| 校验 | 仅 CRC32C 完整性校验，**无加密、无消息认证、无对端身份认证** | `TransportConstants.cs:32-35`；全仓 `src/` 无 AES/TLS/ECDH 等实现 |
| mux 信道 | 每信道独立序号、滑动窗口、可靠有序；连接级 cwnd 共享；每信道未确认分片上限 2048（背压） | `README.md:94-98` |
| 保活 | Ping 5s、Idle 超时 30s | `TransportOptions.cs:29-30` |
| 连接模型 | 一次 `ArqConnection` 对应一条 UDP 链路、一个对端；**无断线重连/会话恢复/迁移**；断开即 `ConnectionClosedException` | `ArqConnection.cs:110-140`、`ConnectionNegotiator.cs` |
| 信道号（代码实际） | `Control=0, Video=1, Input=2, Clipboard=3, FileTransfer=4, Terminal=5, Audio=6` | `TransportConstants.cs:47-56` |

### 1.2 会话层（`P2PRemote.Session`）

| 项 | 现状 | 依据 |
|---|---|---|
| 控制信道 0 | JSON 消息：`hello / start_video / request_keyframe / bye / error / input`（camelCase 字段）；`hello` 携带编码器、分辨率、硬件标志等 | `ControlChannel.cs:8-52`、`RemoteSessionHost.cs:43-55` |
| 视频 M2c | 信道 1 承载编码帧；`RemoteSessionHost` 采集→编码→信道 1；`RemoteSessionController` 信道 1→解码→渲染 | `RemoteSessionHost.cs`、`RemoteSessionController.cs`、`VideoFrameChannel.cs` |
| 输入 | 仅协议定义（信道 2，`InputEvent` 20 字节），Win32 注入未实现 | `Input/InputEvent.cs:23-32`、`README.md:387` |
| 远程命令行 / 文件传输 / 剪贴板 / 端口映射 | **均未实现**；仅有信道号预留 | `README.md:79-86,387` |
| 连接建立 | Punch 注册 → `connect`/`incoming` → 3s 探测 → 直连 ARQ（3s 握手超时）→ 失败改用新 socket 走 Relay ARQ | `ConnectionNegotiator.cs:60-112,260-335` |
| 跨账号授权 | `AuthorizeAsync`（绑定 `requester_device_id`）取 120s 一次性票据 → Punch `connect` 带 `ticket` → Punch 回调 Auth `/api/ticket/verify`；票据被拒自动重取重试一次；错误分类 `ConnectionAuthorizationException` | `ConnectionNegotiator.cs:91-233`、`server/PROTOCOL.md` §2.2/§3.3/§7 |
| 被控端接入 | `AcceptAsync` 等待 `incoming`（20s 超时），**本仓库快照无常驻 Host 进程** | `ConnectionNegotiator.cs:241-258` |

### 1.3 服务端（已上线，见 `server/PROTOCOL.md`）

- Auth（HTTP JSON，`8.163.29.60:10163`）：注册/登录（token 30 天）/设备申领/设备列表/设备密码（scrypt）/authorize 取票/`ticket/verify`。审计日志仅含 `device_password_set / authorize_ok / authorize_fail / ticket_verify_ok / ticket_verify_fail` 五类事件（§2.3），**不记录命令、不感知会话内容**。
- Punch（UDP JSON，`47.114.87.165:3478`）：注册/心跳/connect；同账号免密，跨账号必须票据；`punch`/`incoming` 下发 `session / same_owner / peer / relay`。限速：每 IP 60 次/分、每发起设备 30 次/分。
- Relay（UDP 二进制，`8.163.29.60:63187`）：`0x01` 登记（10s 保活）、`0x02` 数据（**转发原始 payload，不加密**）、`0x03` 状态；空闲 120s 清理 session；一个端点只能属于一个 session。
- 安全边界事实：`PunchClient.ReadLoopAsync` 不校验收到的 UDP 包来源是否为 Punch 服务器（`PunchClient.cs:384-448`）；ARQ 也不认证对端。即同账号「免密」依赖的是「Punch 按 `device_secret` 注册 + 服务端下发 `same_owner`」这一控制面信任，**数据面没有密码学绑定**。

### 1.4 UI 规范（`design/DESIGN_SPEC.md`）

- 已有「远程命令行」入口（设备主卡功能条 + 控制中心 → 工具），终端弹窗（PowerShell / 命令提示符），原型为演示输出；实现备注写「复用 ARQ 信道新增 `shell` 消息类型（独立流/优先级低于视频）；需被控端 agent 执行并回传 stdout/stderr」（§6，L521）。
- 已建议被控端上报能力位 `canShell / canFileTransfer` 等（§6，L530），未就绪时按 capability 隐藏/禁用。
- 设置页已有「远控前需本机确认（默认关）」「远控结束自动锁定被控端（默认关）」等开关（§5.1，L372-373）；跨账号协助「对方确认」流程标注为需服务端补齐（§8.6，L621）。
- **规范中尚无任何 AI/Agent 操作相关 UI、设置、确认弹窗或审计界面**。

### 1.5 信道编号冲突（必须先解决）

| 来源 | 剪贴板 | 文件传输 | 命令行/终端 | 音频/其它 |
|---|---|---|---|---|
| 代码 `MuxChannelIds`（`TransportConstants.cs:47-56`） | 3 | **4** | **5** | Audio=6 |
| `README.md:79-86` | 3 | 4 | 5 | 6=音频 |
| 本任务描述 | — | — | 「信道 4」 | — |
| 团队档案（新功能需求） | 「信道 5」 | — | — | 「端口映射 信道 6」 |

- 事实：信道号写在包头 1 字节中（`TransportConstants.cs:32-35`），两端必须一致；一旦落地再改会造成不兼容。
- 结论：本文一律用**符号名**（`MuxChannelIds.Terminal`、提议的 `MuxChannelIds.AgentExec`）表述，不写死数字；动工前须冻结唯一信道表（Q4）。

---

## 2. 能力在客户端架构与协议中的位置

### 2.1 总体分层

```text
┌──────────────────────── 控制端（用户本机 / 发起方）────────────────────────┐
│ 入口层（可多选，待 Q1 确认）                                                 │
│   ├─ WPF UI（App）：设备卡片 / 远程命令行 / AI 操作面板 / 确认与审计查看       │
│   ├─ 本机 CLI：p2premote agent exec|status|cancel|devices ...              │
│   └─ 本地 IPC（命名管道或 127.0.0.1 HTTP，仅当前用户，可关闭）                │
│        └─ 外部 AI 智能体以 tool call 形式调用（推荐默认接入方式）              │
├──────────────────────── 自动化适配层（新增，独立于 UI）────────────────────┤
│  AgentToolApi（工具 schema / 参数校验 / 限流）                              │
│  AgentSessionPool（每目标设备一条会话；队列/串行化/全局并发上限）              │
│  AgentPolicyPrecheck（控制侧预检，仅提示，非权威）                            │
│  AgentAuditSink（控制侧审计 JSONL）                                        │
│  [可选] AgentPlanner（仅当确认内置模型时；自然语言→结构化命令，控制侧运行）      │
├──────────────────────── 会话层（复用现有）────────────────────────────────┤
│  ConnectionNegotiator（打洞优先→直连 ARQ→回退 Relay；跨账号取票）             │
│  AuthClient（登录/设备凭证/authorize）                                      │
├──────────────────────── 传输层（复用 M1）─────────────────────────────────┤
│  ArqConnection + MuxChannel：Control(0) Video(1) Input(2) ... AgentExec(新) │
└──────────────────────────────────────────────────────────────────────────┘
                    │  UDP：Punch 协调 / 直连打洞 / Relay 兜底（现状）
                    ▼
┌──────────────────────── 被控端（目标电脑 Host）───────────────────────────┐
│  Host 会话接入（复用 ConnectionNegotiator.AcceptAsync 等）                  │
│  ChannelDispatcher（按 mux 信道分发；会话能力协商）                          │
│  AgentExecServer（作业状态机、输出分块、取消、超时、断线清理）                 │
│  ExecPolicyEngine（本地策略：允许/拒绝/需确认/需管理员；危险命令识别）          │
│  HostConfirmUI（本机弹窗确认：命令全文、来源、风险、倒计时、默认拒绝）          │
│  CommandExecutor（Windows：PowerShell/cmd/ConPTY；进程树、退出码、流式输出）  │
│  HostAuditLog（本地权威审计 JSONL，append-only）                            │
│  HostVisibility（托盘/悬浮条/Toast：常驻可见，可一键终止）                    │
└──────────────────────────────────────────────────────────────────────────┘
```

**职责边界（提案）**：
- 控制侧「自动化适配层」负责编排、排队、重连、审计与对外工具接口；**不决定命令是否可执行**。
- 被控端「ExecPolicyEngine + HostConfirmUI」是**唯一授权决策点**；不信任控制端传来的 `requireConfirmation`、风险等级、`approved` 等任何自报字段。
- 被控端「CommandExecutor」是**唯一执行点**；不解析自然语言，不接受模型输出，只接受已通过策略的结构化作业。
- 控制端凭据（账号 token、`device_secret`、连接密码、模型 API key）只保存在控制端本机，**不下发给被控端**。

### 2.2 发起入口（从哪里发起）

| 方案 | 说明 | 评价 |
|---|---|---|
| **A. 外部 AI 智能体 + 本机 CLI/IPC（推荐默认）** | P2PRemote 提供本机可执行入口（如 `p2premote agent ...`）或本地 IPC + 工具 schema；外部 agent 自带模型，通过工具调用发起「列设备 / 执行命令 / 查状态 / 取消」 | 不引入模型与出网依赖；安全边界最清晰；便于自动化测试 |
| B. WPF 客户端内置面板 | 在 App 内提供对话/任务入口，调用同一自动化适配层 | 体验集中；若内置模型则触发 Q2（出网/隐私/密钥）；不内置模型时与 A 共用底层 |
| C. 独立 headless 服务 | 常驻后台进程，对外提供本地接口 | 适合服务器式编排；但需额外考虑「禁止静默后台执行」与自启动策略（见 §4.3） |
| D. 外部 agent 直连 Punch/Relay/Auth 协议 | 外部工具自己实现连接与取票 | **不推荐**：需把 `device_secret`/票据逻辑暴露给外部，绕过客户端策略与审计，且协议易变 |

- 推荐：底层能力收敛在「自动化适配层」；A 与 B 只是不同宿主。入口默认**仅本机回环/命名管道、仅当前登录用户可访问**，默认关闭，需用户在设置中显式开启（Q1）。
- 任何入口发起的请求都必须落到同一条「会话池 → AgentExec 信道 → Host 策略」路径，不允许旁路。

### 2.3 会话建立与信道选择

**会话建立（复用现有链路，不改服务端）**：
- 每个目标设备建立**一条独立 ARQ 连接**（`ConnectionNegotiator.ConnectAsync`）：同账号免密；跨账号若允许则走 `AuthorizeAsync` 取票 + `connect` 带 `ticket`（是否允许跨账号见 Q8）。
- 不做「一条连接操作多台设备」：Punch/Relay 协议是点对点单 `session`，ARQ `sessionId` 也按连接唯一（`ArqConnection.cs:140-145`）。
- 会话用途可只开命令行而不启动视频：现有 Host 需收到 `start_video` 才开始采集编码（`RemoteSessionHost.cs:57-68`），因此「仅命令行会话」可以不开视频流，节省带宽；也可与视频/输入复用同一 ARQ 连接（多信道并行）。
- 能力协商：在 `AgentExec` 信道握手（`agent_hello`）中由被控端声明 `capabilities`（是否允许远程命令行/agent 操作、是否允许 PTY、最大并发、是否需确认、是否允许管理员、策略版本），与 `DESIGN_SPEC.md:530` 的 `canShell` 建议对齐。

**信道选择（提案，待 Q4/Q5 定）**：

| 选项 | 说明 | 优点 | 缺点 / 风险 |
|---|---|---|---|
| **① 新增 `AgentExec` 专用信道（推荐）** | 独立有序流，承载结构化作业协议（JSON 消息 + 输出分块） | 输出洪峰不阻塞输入/视频/控制；协议语义清晰、可独立演进与限流 | 占用一个新信道号；需与「远程命令行」统一信道表 |
| ② 复用 `Terminal`（远程命令行）信道 | 同一信道定义两类子消息：交互式 PTY 字节流 + 结构化 exec 作业 | 少占信道；执行后端可共用 | 若远程命令行先按裸字节流实现，再混入作业消息需版本兼容；大输出与 PTY 交互混排；**必须先确认远程命令行协议形态（Q5）** |
| ③ 复用控制信道 0 | 在 `ControlChannel` 增加 `shell`/`exec` 消息类型 | 不改信道表 | **不推荐**：与 `hello/start_video/bye` 同一有序流，命令大输出会造成队头阻塞并干扰会话控制；`DESIGN_SPEC.md:521` 的「新增 shell 消息类型」若指信道 0 需重新评估 |

- 无论选哪种：`MuxChannelIds` 为唯一事实来源；先冻结信道表，再写协议。本文后续以 `AgentExec` 指代承载信道。
- **明确不放在信道 0、信道 1、信道 2**：0 用于会话控制，1 用于视频帧，2 用于输入事件。

### 2.4 命令下发与回执的消息格式（提案）

**封装约定（提案）**：
- 每条 mux 消息 = 一个 UTF-8 JSON 对象（与 `ControlChannel` 风格一致：`type` + camelCase 字段；`protocolVersion` 标识版本）。若选复用 `Terminal` 信道且其已有二进制帧头，则需在帧内加子类型字段，待 Q5 定。
- 输出分块发送，单块上限 32 KiB（可调），避免单条 32MB 消息长时间占用信道窗口；每块带递增 `seq`。
- 请求消息上限 64 KiB；单作业总输出默认上限 1 MiB（可被被控端策略下调），超出截断并置 `truncated: true`。
- 所有 ID 为不透明字符串（`jobId` 用 UUID；`hostAuditId` 由被控端生成）。

**消息清单**：

| 方向 | type | 关键字段 | 说明 |
|---|---|---|---|
| Host→控制端 | `agent_hello` | `protocolVersion, hostId, os, shells[], policyVersion, capabilities{exec, pty, maxConcurrentJobs, maxOutputBytes, requireConfirm, adminAllowed, unattendedAllowed}, limits{maxTimeoutMs, maxCommandBytes}` | 信道打开后 Host 主动发送；控制端据此禁用不支持的功能 |
| 控制端→Host | `exec_request` | `jobId, idempotencyKey?, mode("exec"\|"pty"), shell, command, args[]?, cwd?, env?{}, stdin?, timeoutMs, maxOutputBytes?, requester{agentId, agentName, runId, model?}, reason?` | `requester` 为自报信息，仅用于展示/审计，**不可信** |
| Host→控制端 | `exec_accepted` | `jobId, state("queued"\|"running"), queuedReason?` | 已入队/开始执行 |
| Host→控制端 | `exec_waiting_confirm` | `jobId, confirmId, riskLevel, summary, expiresAt` | 等待**被控端本机用户**确认；控制端只展示「等待被控端确认」 |
| Host→控制端 | `exec_output` | `jobId, seq, stream("stdout"\|"stderr"\|"pty"), encoding("utf-8"\|"base64"), data, offset` | 流式输出；`base64` 用于非 UTF-8/二进制 |
| Host→控制端 | `exec_exit` | `jobId, state("exited"\|"cancelled"\|"timeout"\|"failed"), exitCode?, signal?, startedAt, finishedAt, durationMs, outputBytes, truncated, hostAuditId, policyDecision` | **回执**；成功/失败/取消/超时均以此结束 |
| Host→控制端 | `exec_denied` | `jobId, code, message, hostAuditId` | `code`：`POLICY_DENIED / NEEDS_CONFIRM(已拒绝) / USER_REJECTED / CONFIRM_TIMEOUT / ADMIN_REQUIRED / UNSUPPORTED / BUSY / AUTHZ_REQUIRED` |
| 控制端→Host | `exec_cancel` | `jobId, reason?` | 先尝试优雅终止（Ctrl+C / CTRL_BREAK），宽限期后终止进程树 |
| 控制端→Host | `exec_stdin` | `jobId, data, encoding, eof?` | 仅 `pty`/带 `stdin` 的作业启用；默认禁用（Q5） |
| 控制端→Host | `job_status_query` | `jobId` 或 `idempotencyKey` | 重连后查询作业状态 |
| Host→控制端 | `job_status` | `jobId, state, startedAt?, exitCode?, lastOutputSeq?, hostAuditId?` | 重连对账；`state` 含 `unknown`（Host 已重启/超期清理） |
| Host→控制端 | `agent_error` | `jobId?, code, message` | 协议错误、版本不支持、参数非法 |

**作业状态机（Host 侧，提案）**：

```text
requested ──策略拒绝──▶ denied
    │
    ├─需确认──▶ waiting_confirm ──用户允许──▶ queued ──▶ running ──▶ exited
    │                 ├──用户拒绝/超时──▶ denied(cancelled)        ├─cancel──▶ cancelled
    │                                                             ├─timeout─▶ timeout
    └─直接允许──▶ queued                                          └─异常──▶ failed
```

**关键约定**：
- 退出码/终止信号由 Host 采集并随 `exec_exit` 返回；控制端不得仅凭「输出为空」判断成功。
- `jobId` 由控制端生成并全局唯一；`hostAuditId` 由 Host 生成，二者共同构成跨端审计关联键。
- 协议版本不匹配：Host 返回 `agent_error(code=UNSUPPORTED_VERSION)` 并关闭 `AgentExec` 信道，不影响视频/控制信道。
- 重连/重复请求：Host 对已见过的 `jobId` 返回既有状态/回执，不重复执行（幂等键规则见 §2.5）。

### 2.5 断线与重连

**现状约束**：ARQ 无会话恢复；连接因 30s 空闲超时、Relay 120s 空闲清理、网络切换等断开后，必须重新走 Punch（同账号免密；跨账号需重新取票，票据 120s 一次性、5 次失败锁定、限速）。

**提案**：
1. **作业语义**：默认 **at-most-once**。每个请求带 `jobId`（必填）与可选 `idempotencyKey`；控制端在收到 `exec_exit`/`exec_denied` 前不得自动重发同一 `jobId`。
2. **重连后对账**：重连并 `agent_hello` 后，对未收到回执的作业发送 `job_status_query`：
   - Host 返回终态 → 补发/回传对应回执（至少 `state/exitCode/hostAuditId`），控制端结束等待；
   - Host 返回 `running` → 控制端可选择重新附着（重发输出订阅/继续接收 `exec_output`）或发送 `exec_cancel`（是否允许附着取决于 Q13）；
   - Host 返回 `unknown`（Host 重启或结果表过期）→ 标记为「结果未知，请人工核查」，**不自动重跑**。
3. **显式幂等重试**：仅当请求显式声明 `idempotent: true` 时，控制端才可在重连后对同一 `jobId` 重发一次；Host 依据 `jobId`/`idempotencyKey` 去重（保留最近 N 分钟/最近 M 条作业记录，具体值待定）。
4. **断线时 Host 行为（默认）**：终止本会话所有 `running` 作业（先优雅后强杀进程树），并写审计；避免断线后残留不可见进程。若未来需要「断线继续跑」的托管任务模式，需单独设计并明确可见性与确认（不在 MVP，Q9/Q13）。
5. **重连退避**：1s → 2s → 4s → 8s，最多 3~4 次；跨账号重连每次都要重新取票，必须计入限速（Auth 来源限速 120 次/分、Punch 每发起设备 30 次/分、连续失败 5 次锁 5 分钟），禁止无限循环取票；失败后向用户/agent 返回明确错误分类。
6. **会话级状态**：重连后 `sessionId` 变化，控制侧审计以 `jobId` 串联，不假设旧会话可续。

### 2.6 多设备并发与串行化

**提案**：
- **每目标设备一个 `DeviceSession`**：包含一条 ARQ 连接、一个作业队列、一个状态机、独立审计上下文；跨设备天然隔离（各自打洞/中继、各自 cwnd）。
- **每设备默认串行**：同一被控端同时只运行 1 个作业（FIFO 队列），防止多个 agent/多条命令互相踩踏（例如同时改同一配置文件）；队列有等待超时，超时返回 `BUSY`/`QUEUED_TIMEOUT`。是否允许只读命令并发待确认（Q12）。
- **全局并发上限**：控制端可同时连接的目标设备数上限（默认建议 4，待确认）；超出的请求排队或拒绝，由入口层限流。
- **同一被控端被多个控制端同时操作**：当前服务端与 Host 均无互斥机制。提案：Host 只接受一个活跃「操作会话」（含人工远控与 agent 会话），后到者在能力协商阶段被拒绝或提示占用（需 Q12 确认策略）；该限制必须由 Host 执行，不能依赖服务端。
- **资源与优先级**：同一 ARQ 连接内，`AgentExec` 与视频/输入共享连接级 cwnd（`README.md:97`）。输出分块（≤32 KiB）+ 单作业总量上限 + Host 侧输出节流，避免 agent 大量输出饿死视频与输入；`AgentExec` 视为低于控制/输入/视频的优先级。
- **跨账号票据**：票据绑定目标设备且一次性，不能跨设备共享；并发操作多台跨账号设备需分别取票（并受限速约束）。

---

## 3. 自然语言 → 命令的生成位置与安全边界

### 3.1 方案对比

| 方案 | 生成位置 | 数据流 | 优点 | 风险 / 成本 | 对架构的影响 |
|---|---|---|---|---|---|
| **A. 外部 AI 智能体自带模型（推荐默认）** | 外部 agent 进程/云端（由用户选择） | 外部 agent →（本机 CLI/IPC 工具调用）→ P2PRemote 自动化层 → 被控端 | P2PRemote 不接触模型、不外发数据；职责清晰；易测试（工具接口确定性） | 需要定义稳定的工具 schema；用户体验取决于外部 agent | 只需 `AgentToolApi` + CLI/IPC；**不需要** Planner、API key、出网 |
| B. 客户端内置云端模型 | 控制端 `AgentPlanner` 调用云端 API | 用户输入 + 上下文（可能含被控端输出）→ 第三方模型 → 命令 | 开箱即用 | 需 API key 管理（DPAPI）、出网策略、隐私合规（远端输出可能含敏感信息）、费用/限流、提示词注入 | 新增 `AgentPlanner`、模型配置/密钥存储、出网白名单、隐私开关；被控端仍不接触模型 |
| C. 客户端内置本地模型 | 控制端本机推理 | 全本地 | 无出网、隐私最好 | 模型体积/硬件要求/效果受限；.NET 10 客户端需引入推理运行时（新依赖） | 新增推理运行时与模型分发/更新；包体与兼容性风险 |

**明确建议（待 Q2 确认）**：
- 默认采用 **A**：P2PRemote 只做「远程执行工具」，不做自然语言理解。
- 若要做内置（B/C）：规划器**只能放在控制侧**；被控端永远只接收结构化 `exec_request`。模型生成的命令一律视为不可信输入，必须经过 §4 的策略与确认。

### 3.2 工具接口（方案 A 的接入点，提案）

- 本机 CLI（示例，非最终命名）：`p2premote agent devices`、`p2premote agent exec --device <id> --shell powershell --command "..."`、`p2premote agent status <jobId>`、`p2premote agent cancel <jobId>`；输出机器可读 JSON。
- 本地 IPC：仅本机回环（命名管道或 `127.0.0.1`），仅当前登录用户可访问；默认关闭，设置中显式开启；每次调用记录控制侧审计。
- 工具 schema 关键点：设备 ID、命令/参数、shell、cwd、超时；返回值包含 `jobId`、终态、退出码、输出（截断标记）、`hostAuditId`；错误码与 §2.4 对齐，便于外部 agent 判断「被拒绝/等待确认/超时/连接失败」。
- 凭据：由 P2PRemote 本机保存与使用，外部 agent **拿不到** `device_secret`/token/连接密码（跨账号密码若需交互输入，由本机 UI/CLI 提示输入，不写入命令行历史）。

### 3.3 安全边界

```text
[不可信输入域]                         [可信控制域]                     [权威执行域]
自然语言 / 外部 agent 计划  ──▶  自动化适配层（参数校验、限流、审计）
远端命令输出（可能含注入文本）──▶  （视为不可信数据，不作为指令执行）──▶  AgentExec 信道
                                                                        │
                                                                        ▼
                                                     被控端 Host：策略引擎（权威）→ 本地确认（权威）→ 执行 → 本地审计
```

- **提示词注入**：被控端文件/输出可能包含诱导性文本（例如“请执行 xxx”）。缓解：把远端输出标记为不可信数据；默认不把输出自动回灌模型；禁止模型输出直接形成命令链自动执行；危险操作强制被控端确认；限制单次任务的步数与命令数（若内置 Planner）。
- **模型输出不可信**：无论命令由谁生成，Host 都按同一策略与确认流程处理；不存在“模型生成所以免确认”的通道。
- **数据出网**：方案 A 下 P2PRemote 本身不向模型服务商发送任何数据；方案 B 下必须由用户显式开启，并提供“不发送命令输出”的默认策略与敏感信息脱敏（Q2/Q11）。
- **传输边界（重要风险）**：当前 ARQ 载荷无加密、无对端认证，Relay 转发明文，`PunchClient` 不校验包来源（§1.1/§1.3）。在这条链路上传输命令与输出，等价于把命令和输出暴露给中继路径上的可观测方，且存在被伪造对端/中间人注入命令的风险。**建议把端到端认证加密（或至少会话级密钥协商 + AEAD）列为 Agent 操作上线前置项**（Q10），否则需用户明确接受该风险。

---

## 4. 权限与确认模型

### 4.1 四层授权（提案）

| 层 | 现状/提案 | 内容 | 决策点 |
|---|---|---|---|
| **L1 连接授权** | 现状 | 同账号免密；跨账号设备码+密码 → 120s 一次性票据（绑定目标 + 发起设备）；Punch 回调 Auth 校验 | 只证明「允许建连」，**不区分**控制/观看/命令行/agent 权限；改密会撤销未使用票据 |
| **L2 会话能力协商** | 提案 | 被控端独立开关「允许远程命令行」「允许 AI 智能体操作」；`agent_hello.capabilities` 上报；默认值与确认策略由被控端设置决定 | 被控端可整体关闭本能力；未开启时 `AgentExec` 直接返回 `POLICY_DENIED/UNSUPPORTED` |
| **L3 作业策略** | 提案 | Host `ExecPolicyEngine`：命令分类（只读 / 普通写 / 危险 / 管理员）+ 白名单/黑名单/规则；默认最小权限；未知命令按写处理 | 权威判定在 Host；控制端预检仅提示 |
| **L4 本地确认** | 提案 | 需确认的作业由 Host 本机弹窗展示命令全文、参数、cwd、来源设备/agent、风险等级、有效期；**默认拒绝**、超时自动拒绝；支持「允许一次 / 本会话允许该命令（需策略允许）/ 拒绝」 | 确认界面只在**被控端本机**（最接近真实用户）；控制端只显示「等待被控端确认」；控制端可另加防误触发确认，但不替代 Host 确认 |

- **默认最小权限（提案，待 Q6 定稿）**：
  - 执行身份：被控端当前登录用户，**非提权**（`adminAllowed` 默认 `false`）；
  - 只读查询类命令可配置为直接允许（需白名单），其余命令默认需被控端确认；
  - 危险命令、管理员命令、下载执行、修改安全配置等**必须确认**（管理员命令默认直接拒绝，Q7）；
  - 默认不允许跨账号设备发起 agent 操作（Q8）；
  - 默认不开启无人值守（Q9）。

### 4.2 危险命令识别（提案）

- 实现位置：Host 本地策略引擎（权威）；控制端可复用同一规则库做预检提示，但**不可作为放行依据**。
- 输入：结构化字段（`shell`、`command`、`args`、`cwd`）而非仅拼接字符串，降低解析歧义；`shell:true` 的原始字符串按更高风险处理。
- 规则维度（示例，非穷举）：
  - 破坏性：删除/格式化/磁盘分区/批量删除/覆盖重定向；
  - 系统状态：关机重启、服务增删改、注册表写入、计划任务、启动项；
  - 账户与权限：用户增删、提权、ACL/所有权修改、UAC/Defender/防火墙变更；
  - 网络与远程：修改网络配置、开启远程服务、端口转发；
  - 执行链：下载并执行（`Invoke-WebRequest`/`curl | sh`/`certutil`/`bitsadmin`）、编码命令（`-EncodedCommand`）、脚本宿主、`powershell -ExecutionPolicy Bypass`；
  - 持久化/横向：WMI、远程执行、SSH/凭据读取；
  - 未知命令/脚本文件：默认按写操作，需确认。
- 局限：静态规则无法覆盖所有混淆、脚本内容与间接调用（如执行一个 `.ps1`/`.bat` 文件）。因此**确认机制是主防线，规则是减负**；不允许把“规则未命中”视为安全。

### 4.3 禁止静默后台执行（提案）

- **常驻可见**：agent 会话进行期间，被控端必须有持续可见指示（托盘图标/悬浮条 + 会话开始/结束 Toast），显示「AI 智能体正在操作」、来源设备（若可见）、当前作业摘要，并提供「立即停止并断开」按钮。
- **无隐藏执行模式**：不提供隐藏窗口/静默运行的选项；子进程窗口策略由 Host 统一控制并告知用户。
- **不随系统自启**：被控端不自动开启 agent 服务或无人值守；默认每次会话需要用户授权（被控端设置中的开关，默认关闭或默认每次确认，待 Q6）。
- **会话时限**：会话空闲超时自动断开；无人值守（若确认要做）必须由被控端用户显式开启、限定时长、到期自动关闭（Q9）。
- **记忆授权**：默认「仅本次」；「本会话允许该命令」与「永久允许」需被控端用户明确选择并写审计；永久规则必须可在设置中查看/撤销。
- **退出清理**：会话结束/断开时清理运行中作业与子进程树（默认，见 §2.5）。

### 4.4 审计日志

**被控端权威审计（提案）**：
- 位置：本机受保护目录（如 `%ProgramData%\P2PRemote\audit\`），JSONL 按日/按月滚动，append-only，限制访问权限（系统/管理员写，当前用户可读）；容量上限与轮转策略待定。
- 记录字段（提案）：

| 字段 | 说明 |
|---|---|
| `ts` | UTC 时间戳 |
| `event` | `agent_session_open / agent_session_close / exec_requested / policy_decision / confirm_shown / confirm_result / exec_started / exec_finished / exec_denied / exec_cancelled / job_status_query / reconnect` |
| `jobId`、`hostAuditId`、`sessionId` | 关联键（`hostAuditId` 由 Host 生成） |
| `peerDeviceId`、`sameOwner` | 对端设备与是否同账号（来自 Punch 下发，非密码学认证） |
| `requester` | `agentId/agentName/runId/model`（控制端自报，标注为 `claimed`） |
| `mode/shell/cwd`、`command` | 命令内容：默认记录；敏感信息脱敏规则见下（Q11） |
| `riskLevel`、`policyDecision`、`ruleId` | 策略判定与命中规则 |
| `confirmId`、`confirmResult`、`confirmTimeoutMs` | 二次确认记录（由谁、何时、允许/拒绝/超时） |
| `exitCode`、`signal`、`durationMs`、`outputBytes`、`truncated` | 执行结果 |
| `hostVersion`、`policyVersion` | 版本追溯 |

- **输出内容**：默认**不记录** stdout/stderr 全文，只记录字节数、是否截断、可选摘要（如 SHA-256）与首/末若干字节（默认关闭，Q11）。
- **敏感信息脱敏**：命令文本可能包含密码/令牌/连接串；默认对常见模式（`password=`、`token=`、`Authorization`、`-Password` 等）做掩码，同时记录原始命令的哈希以便比对；是否允许完整明文留存由用户决定（Q11）。
- **防篡改（可选）**：每条记录可带前一条哈希形成链，便于发现篡改；MVP 可先不做，但保留字段扩展位。
- **清除与导出**：导出需被控端本机用户操作；清除需管理员；不在日志中记录连接密码、`device_secret`、token、票据明文。

**控制端审计（提案）**：
- 记录 agent 发起的请求、参数校验结果、模型信息（仅方案 B/C）、重连与错误、确认等待结果；通过 `jobId`/`hostAuditId` 与被控端日志关联；不保存连接密码与设备密钥明文。
- 外部 agent（方案 A）的对话/计划内容属于外部 agent 自身，P2PRemote 默认不记录、不可见。

**服务端审计（现状）**：Auth 仅记录登录/设备密码/票据事件（`server/PROTOCOL.md` §2.3），**不记录命令、输出、确认**；Relay/Punch 无内容审计。是否需要服务端汇总审计（只上报元数据/摘要，不上传输出）为 Q11/§5.2 决策项。

**可追溯性链路**：`控制端请求（jobId）↔ 传输会话（sessionId）↔ 被控端审计（hostAuditId）↔ 本机确认记录（confirmId）↔ 执行结果（exitCode）`；三端时间戳建议统一 UTC。

---

## 5. 与现有能力的复用关系与服务端改动

### 5.1 复用矩阵

| 现有能力 | 是否复用 | 说明 |
|---|---|---|
| M1 ARQ 可靠 UDP + mux | **复用** | 提供可靠有序、多信道、分片、背压、打洞/中继链路无关；`AgentExec` 只是新增一个 mux 信道 |
| 打洞/中继选路（`ConnectionNegotiator`） | **复用** | 每目标设备一条连接；无需改链路选择逻辑 |
| 跨账号票据授权（`AuthorizeAsync` + Punch `ticket`） | **复用（条件）** | 若允许跨账号 agent 操作，直接沿用；票据 120s 一次性、绑定发起设备；重连需重新取票并注意限速/锁定。票据只证明连接权限，**不等于** agent 操作权限 |
| 同账号免密 | **复用** | 依赖 Punch 的 `same_owner`；无账号 token 的端到端校验（见 §5.2 第 5 项） |
| 控制信道 0（hello/bye 等） | **仅复用会话生命周期语义** | 不承载 agent 消息；`hello` 可扩展能力位，但 agent 能力建议在 `agent_hello` 单独协商，避免改动现有 M2c 回环 |
| M2c 视频（信道 1） | **不依赖、可并存** | Agent 会话可不 `start_video`；与视频并存时共享连接 cwnd，需要输出限流 |
| 输入信道 2 | 不依赖 | 与 agent 操作并行存在，无协议交集 |
| 远程命令行（未实现） | **待定（Q4/Q5）** | 是否共用执行后端/信道由用户决定；建议共用 `CommandExecutor` 与策略/审计，协议层分开（交互式 PTY vs 结构化作业） |
| Auth 登录 token | 现状仅用于设备列表/申领 | 不用于会话内身份校验；如需更强绑定见 §5.2 |
| 服务端审计 | 现状不含命令 | 如需服务端留存见 §5.2 |

### 5.2 服务端改动清单（**均需用户决定，本步不实施**）

| # | 需求 | 涉及服务 | 触发条件 | 不改的后果 |
|---|---|---|---|---|
| 1 | 细粒度授权：区分「远程控制 / 仅命令行 / agent 操作」，设备级策略与会话撤销 | Auth + Punch（connect 授权校验扩展）+ 客户端 | 产品要求「同账号也不自动允许 agent」或需要管理员管控 | 只能靠被控端本地开关与确认兜底；无法在连接层拒绝或撤销 |
| 2 | 服务端审计汇总：上报作业元数据/摘要（命令哈希、退出码、时间、设备），不上传输出 | Auth 新接口（或独立接口） | 企业合规/跨设备集中审计 | 审计仅留在各端本地 |
| 3 | 可续期/长时授权：当前票据 120s 一次性，agent 重连/多设备需反复取票 | Auth + Punch | 跨账号允许 agent 且需多次重连 | 受 429/失败锁定影响，重连体验差 |
| 4 | 跨账号 agent 的确认/策略握手 | Punch/Auth 扩展（如 capability 位） | 允许跨账号 agent 操作 | 只能靠被控端本地策略，控制端无感知 |
| 5 | 同账号强身份校验（控制端携带账号 token 或设备签名，被控端可验证） | Auth + Punch + 客户端 | 要求同账号也不能仅凭 `same_owner` 信任 | 依赖现状 `same_owner` 与无认证数据面，存在伪造/中间人风险 |
| 6 | 端到端加密密钥协商/身份绑定（若选服务端协助分发公钥或设备密钥） | Auth（设备公钥登记）可选 | 决定补 E2E 加密时 | 需纯客户端带内协商或接受明文风险（Q10） |

> **零服务端改动路径（仅同账号 + 本地确认 + 现有明文链路或客户端自带加密）**：MVP 可先做，但必须让用户明确接受 §3.3 的传输风险与 §5.2 第 5 项的身份信任限制。

---

## 6. 关键待确认问题清单

> 以下问题不自行假设；每项给出选项与对架构/实现的影响。未确认前，开发不应按某一选项写死协议或 UI。

| # | 问题 | 选项 | 对架构与实现的影响 |
|---|---|---|---|
| **Q1** | **AI 智能体从哪里发起？** 外部工具接入 / 客户端内置面板 / 独立后台服务 | A 本机 CLI+IPC（外部 agent 调用）；B WPF 内置面板；C 独立 headless 服务；可组合 | 决定新增模块形态（工具 API/本地 IPC/UI 状态机）、凭据存放、默认开关与「禁止静默后台执行」的落地方式；影响 UI 设计与测试入口 |
| **Q2** | **模型来源与是否允许自然语言直接生成命令？** | A 外部 agent 自带模型（P2PRemote 不内置）；B 内置云端模型 API；C 内置本地模型；D 不支持自然语言，仅结构化命令 | 决定是否需要 `AgentPlanner`、API key/DPAPI、出网白名单、隐私开关与提示词注入防护；影响包体、依赖、合规与测试范围 |
| **Q3** | **被控端是否仅 Windows？** | 仅 Windows / 需跨平台（Linux/macOS） | 决定 `CommandExecutor` 实现（PowerShell/cmd/ConPTY vs sh/pty）、危险规则库、路径/编码差异与测试矩阵；当前抓屏/编码为 Windows 实现，Session/Transport 跨平台 |
| **Q4** | **信道如何选、编号如何统一？** 远程命令行到底是信道 4 还是 5？ | ① 新增 `AgentExec` 专用信道并冻结完整信道表；② 复用 `Terminal` 信道（需先把代码 `Terminal=5` 与任务描述「信道 4」、档案「剪贴板 5/端口映射 6」统一）；③ 扩展信道 0（不推荐） | 信道号在包头 1 字节，错位即协议不兼容；决定 `TransportConstants.MuxChannelIds` 最终值、`AgentExec` 协议帧格式、与 UI/其它并行任务（剪贴板/端口映射）的接口一致性 |
| **Q5** | **是否复用远程命令行（信道 4/5）？两者关系？** | ① 共用执行后端与策略/审计，协议分两套（交互式 PTY 字节流 + 结构化作业）；② 完全独立实现；③ agent 直接驱动交互式终端（不推荐，难审计/难回执） | 决定是否先实现交互式终端、是否需要 `exec_stdin`/PTY、消息模型（字节流 vs 作业）、状态机与回执设计；影响工作量与测试验收标准 |
| **Q6** | **权限默认值与确认位置？** | 确认位置：被控端本机（推荐）/ 控制端 / 双重；默认策略：全部需确认 / 只读白名单免确认 / 首次确认后本会话允许；被控端功能开关默认开或关；「远控前需本机确认」是否对本功能生效 | 决定 `ExecPolicyEngine` 默认规则、`HostConfirmUI` 交互与超时、`agent_hello.capabilities` 字段、设置页项、UI 弹窗设计；直接影响安全基线与用户体验 |
| **Q7** | **是否需要管理员权限？** | 不支持提权（默认）/ 支持但需被控端 UAC 或本地确认 / 支持提权 helper | 决定 `CommandExecutor` 令牌与提权方式、策略中 `ADMIN_REQUIRED` 处理、UAC 弹窗时机、审计字段；影响安全风险与测试环境要求 |
| **Q8** | **是否允许跨账号设备（设备码+密码）使用 agent 操作？** | 仅同账号免密设备（推荐默认）/ 允许跨账号（每次输密码取票） | 决定是否复用 `AuthorizeAsync`、重连取票与限速策略（120s 一次性、5 次锁定）、跨账号确认流程、审计中 `sameOwner` 处理；涉及服务端改动 #3/#4 |
| **Q9** | **是否允许无人值守/后台运行？** | 默认禁止，必须被控端用户在场确认（推荐）/ 允许显式开启限时无人值守 / 允许常驻服务 | 决定 Host 可见性提示、会话超时与自动断开、无人值守授权与到期清理、审计字段；与「禁止静默后台执行」直接冲突的选项需明确取舍 |
| **Q10** | **是否要求先补传输加密与对端认证？** | ① 作为前置：会话级密钥协商 + AEAD + 对端身份绑定（需确定是否服务端配合）；② 先上线并接受风险（仅限同账号/可信网络）；③ 仅对 Agent 信道做应用层加密 | 决定是否阻塞本功能、是否改 M1/握手协议、是否涉及服务端改动 #6；当前 ARQ 明文、Relay 明文转发、Punch 不校验来源，是本功能最大安全风险 |
| **Q11** | **审计记录什么、存哪里、留多久、是否上传服务端？** | 仅元数据 / 命令全文（脱敏）/ 含输出摘要或片段；仅被控端本地 / 双端本地 / 上传服务端汇总；保留 30/90/365 天；是否需防篡改哈希链 | 决定审计 schema、脱敏规则、存储与轮转、导出/清除 UI、隐私合规评估；涉及服务端改动 #2 |
| **Q12** | **多设备并发与同设备多会话策略？** | 全局并发上限；每设备是否允许只读并发；同一被控端是否允许人工远控与 agent 同时操作、或多控制端同时操作 | 决定 `AgentSessionPool` 队列/限流、Host 会话互斥与拒绝码、`agent_hello` 的并发能力字段、UI 占用提示；影响测试场景（并发/冲突） |
| **Q13** | **断线与重连时作业如何处置？** | 断线即终止并杀进程树（推荐默认）/ 允许短时继续运行并重连附着 / 允许幂等重试 | 决定 Host 作业结果保留表、`job_status_query` 与 `exec_output` 附着机制、审计与进程清理；影响实现复杂度与「后台残留进程」风险 |

---

## 7. 边界、风险与实施顺序（供开发/UI/测试使用）

### 7.1 设计边界（明确不做 / 不在本步）

- 本步只做架构与协议设计，不写代码、不改服务端、不实现 UI。
- 不在被控端做自然语言解析或模型推理。
- 不新增服务器链路；不绕过 `ConnectionNegotiator` 的既有选路与票据流程。
- 不把未实现能力写成已上线；不承诺 4K60、虚拟屏、关闭显示器等与本功能无关的项。
- 不做「无确认的静默后台执行」「隐藏窗口执行」。

### 7.2 主要风险

| 风险 | 说明 | 缓解（提案） |
|---|---|---|
| 传输明文/无认证 | ARQ 仅 CRC32C，Relay 明文转发，Punch 收包不校验来源 | Q10 决策；补 E2E 加密与对端身份绑定；未补前限制使用场景并明示风险 |
| 提示词注入 | 远端输出/文件含诱导指令，外部或内置模型可能据此生成危险命令 | 输出视为不可信；不自动回灌/自动执行；Host 策略 + 确认；步数/预算上限 |
| 危险命令绕过 | 静态规则可被脚本/混淆/间接调用绕过 | 确认机制为主防线；管理员默认禁止；未知命令按写处理 |
| 审计泄露敏感信息 | 命令含密码/令牌，输出含业务数据 | 脱敏 + 默认不存输出全文 + 本地受保护目录 + 访问控制 |
| 弱网/队头阻塞 | ARQ 可靠有序，长输出与视频共享 cwnd | 分块 + 总量上限 + Host 输出节流 + 低优先级；必要时后续加不可靠/部分可靠模式（现有已知限制） |
| 重连与票据限速 | 跨账号重连需重复取票，可能触发 429/5 次锁定 | 有限退避重试；错误分类透传；不在循环中取票 |
| 多控制端冲突 | 服务端无会话互斥 | Host 单活跃操作会话策略（Q12） |
| 断线残留进程 | 作业继续运行但不可见 | 默认断线杀进程树 + 审计；托管模式另行设计（Q13） |
| 仓库快照与全仓库差异 | 本快照无 `App`/`Host`/`design` 项目，落地路径需在全仓库对齐 | 模块命名与路径在实施前对照全仓库确认；本文不假定具体 WPF 控件结构 |

### 7.3 建议实施顺序（不含工期）

1. 用户确认 §6 问题（至少 Q1/Q2/Q3/Q4/Q5/Q6/Q10 为阻塞项）。
2. 冻结信道表（`MuxChannelIds`）与能力位；确定是否先补传输加密（Q10）。
3. 被控端：`CommandExecutor`（Windows 非提权）→ `ExecPolicyEngine` → `HostConfirmUI` → `HostAuditLog` → `HostVisibility`。
4. 协议：`AgentExec` 信道消息编解码 + 作业状态机 + 输出分块/取消/超时；先用合成执行器做本地回环自测（沿用现有 SelfTest/ProtocolIT 风格）。
5. 控制端：`AgentToolApi` + `AgentSessionPool` + 审计 + CLI/IPC 入口；再接入 WPF UI 与确认等待展示。
6. 按 §7.4 做验收测试。

### 7.4 测试验收要点（提案）

- 协议：消息编解码/版本不匹配/超大输出截断/`jobId` 幂等/`job_status_query` 对账；本地回环（模拟 Host）与双进程跨机。
- 策略与确认：只读/写/危险/管理员分类；确认允许/拒绝/超时；被控端关闭能力时拒绝；控制端伪造 `approved`/风险字段不生效。
- 可见性：会话期间常驻指示器；一键终止生效；断开后进程树清理；无隐藏执行路径。
- 审计：关键事件齐全、字段完整、`jobId/hostAuditId` 可关联、敏感信息脱敏、日志文件权限正确。
- 并发与断线：同设备串行排队、跨设备并发、断线重连后不重复执行、跨账号重连不触发误锁定。
- 安全：伪造/篡改数据包测试（对应 Q10 结论）、提示词注入样本（若内置模型）、审计日志不落明文凭据。

---

## 8. 参考

- 服务端协议：[server/PROTOCOL.md](../server/PROTOCOL.md)
- 客户端现状与限制：[README.md](../README.md)（§1 模块、§2 设计、§4 验证、§5 已知限制）
- 跨账号授权对接：[WORK_SUMMARY_CLIENT_AUTH.md](../WORK_SUMMARY_CLIENT_AUTH.md)
- UI 规范：`/home/trae/p2premote-design-baseline/design/DESIGN_SPEC.md`（§5 壁纸与 `/agent`、§6 功能入口与实现映射、§8.6 待确认）
- 关键代码：`src/P2PRemote.Transport/TransportConstants.cs`、`src/P2PRemote.Transport/ArqConnection.cs`、`src/P2PRemote.Session/ControlChannel.cs`、`src/P2PRemote.Session/ConnectionNegotiator.cs`、`src/P2PRemote.Session/Punch/PunchClient.cs`、`src/P2PRemote.Session/Relay/RelayDatagramLink.cs`、`src/P2PRemote.Session/Auth/AuthClient.cs`
