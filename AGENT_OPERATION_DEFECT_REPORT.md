# P2PRemote「Agent 操作」缺陷查找与根因定位报告

- **报告日期**：2026-12-26
- **审计对象**
  - 客户端分支 `feat/agent-operation-client` @ `1cb1fc4`（父 `940bfce`，基线 `dd823ea`）
  - 服务端分支 `feat/e2e-server` @ `00e8af3`（实现 `0df26ea`）
  - 架构文档：`/home/trae/p2premote-agent-operation/AGENT_OPERATION_ARCH.md`（v2）
- **审计方式**：只读代码审计 + 静态推演 + 本地快照复现（解包到 `/tmp/p2p-client`、`/tmp/p2p-server`，**未改动任何业务代码、未触碰线上服务/账号**）
- **环境限制**：本沙箱无 `dotnet` SDK，未重跑客户端 SelfTest/ProtocolIT/AgentIT（相关结论基于源码逐行核对与独立脚本复现）；服务端已实际运行 `node --test server/tests/e2e.test.js`，结果 **12/12 PASS**（约 4.1s）；脱敏正则与危险命令正则用 Node 独立复现。
- **证据路径约定**：均相对仓库根目录，行号对应上述两个分支的提交快照。

---

## 1. 结论摘要

本次「Agent 操作」垂直切片在**协议契约、E2E 握手/签名、本机 API 鉴权基线、审计骨架、测试覆盖**上完成度较高，服务端 12 项自动化测试全部通过；但发现 **4 个 P0、12 个 P1、7 个 P2** 级缺陷，核心集中在：

1. **授权边界**：`同账号` 限制只做在控制端（`AgentTransport`），**被控端 `Channel4Server` 完全没有同账号校验**；跨账号普通远控连接（合法票据）即可直达信道 4 提交 `exec_request`（仍有本机逐条确认，但策略边界失效）。
2. **命令执行正确性/安全性**：Windows PowerShell/cmd 输出硬编码按 UTF-8 逐块解码，中文/GBK 与跨块多字节字符必然损坏；`args` 用 `\"` 拼接不符合 PowerShell/cmd 转义规则；取消在「确认通过→建立 ExecCts」窗口会丢失，命令仍被执行；优雅停止（Ctrl+Break）因未建进程组实际为 no-op。
3. **审计脱敏**：`Authorization: Bearer <token>` 的掩码顺序错误，**Bearer/Basic 凭据与部分口令（`cmdkey /pass:` 等）会明文进入 Host/Controller 审计 JSONL 与确认提示**（已用正则复现）。
4. **信道 4/重连状态机**：Host 幂等历史未按 session 隔离，跨会话复用 `idempotencyKey` 会返回旧 `jobId` 导致新作业永久卡死；`HostJobHistory` 默认按连接新建，生产默认即失去跨连接对账；`DispatchNext` 在 `ExecClient` 尚未赋值时会把作业出队并永久卡住。
5. **E2E 数据面**：`EncryptedDatagramLink` 解密失败阈值只在「成功帧」后检查，注入垃圾帧反而在下一正常帧触发断连；直连成功路径 `ownsInner:false` 导致 UDP socket + 接收任务泄漏；Punch 身份公钥缓存 5 分钟且不刷新，轮换后连接失败。
6. **服务端既有风险**：Auth 首字节分流无读超时（公网 slowloris）；Punch `register` 无速率限制且 `verifyCache` 永不清理；`heartbeat`/`connect` 无凭证校验并用来源地址覆盖已注册端点（既有协议问题，E2E 只解决冒充不解决 DoS/端点暴露）。

**建议**：P0 全部修复并补回归用例前，不启用生产 Host 的 Agent 操作；P1 在接线生产 Host runner / UI 之前完成。

### 统计

| 类别 | 数量 | 说明 |
|---|---:|---|
| 缺陷 P0 | 4 | 安全边界/核心功能/取消安全/审计泄密 |
| 缺陷 P1 | 12 | 权限隔离、策略识别、资源泄漏、状态机、服务端可用性等 |
| 缺陷 P2 | 7 | 加固项、低危逻辑/一致性问题 |
| 风险（既有/设计取舍） | 10 | 版本门控非安全边界、明文兼容期、Punch 既有协议弱点、未接线等 |
| 已接受限制/未验证项 | 10 | 对照 README/架构逐条核实 |

---

## 2. 优先级清单

### P0（阻断上线，先修）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| DEF-01 | 高 | 被控端未校验同账号，跨账号票据连接可绕过「仅同账号 Agent」 | 客户端（Host + Session） |
| DEF-02 | 高 | 命令输出编码错误（GBK/OEM 乱码、UTF-8 分块破坏、二进制损坏） | 客户端（Host） |
| DEF-03 | 高 | 取消竞态：确认后取消被吞、命令仍执行；确认前取消最长延迟 60s | 客户端（Host） |
| DEF-04 | 高 | 审计/确认提示脱敏缺陷：Bearer/Basic token、`cmdkey /pass:` 等明文残留 | 客户端（Host + Agent） |

### P1（接线生产 Host/UI 前必须修）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| DEF-05 | 高 | Host 以自身令牌执行命令，管理员模式仅策略门控，无降权/提权隔离 | 客户端（Host/部署） |
| DEF-06 | 中高 | 危险/管理员命令识别可规避（别名、参数缩写、换行、脚本、路径、正则 bug） | 客户端（Host） |
| DEF-07 | 中 | 直连成功路径 UDP socket + 接收任务泄漏（`ownsInner:false`） | 客户端（Session） |
| DEF-08 | 中 | 跨会话 `idempotencyKey` 重放返回旧 `jobId`，新作业永久卡死 | 客户端（Host + Agent） |
| DEF-09 | 中 | `HostJobHistory` 默认按连接新建，重连对账/幂等失效 | 客户端（Host） |
| DEF-10 | 中 | `EncryptedDatagramLink` 解密失败阈值逻辑错误 + 未按源过滤 UDP | 客户端（Crypto/Session） |
| DEF-11 | 中 | Punch 身份公钥缓存陈旧，轮换后 `PEER_AUTH_FAILED` | 服务器构建师 |
| DEF-12 | 中 | 策略拒绝/Agent 关闭的请求未记录命令与哈希 | 客户端（Host） |
| DEF-13 | 中 | 并发审计写同一文件可 `IOException` 并中断会话/作业 | 客户端（Host + Agent） |
| DEF-14 | 中 | 确认提示显示脱敏命令 + 控制字符/换行/ANSI 注入 | 客户端（Host/UI） |
| DEF-15 | 中 | `args` 转义错误（`\"`、`$`/`%` 展开、cmd `/s /c` 引号脆弱） | 客户端（Host） |
| DEF-16 | 中 | `DispatchNext` 在 `ExecClient` 为空时丢作业；Close/Connect 竞态覆盖 `closed` | 客户端（Agent） |

### P2（排期修复/加固）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| DEF-17 | 中低 | 本机 API/WS 加固：无读超时、WS 无限分片、WS 绕过限流、无 Origin、轮换不踢 WS | 客户端（Agent） |
| DEF-18 | 中低 | 优雅停止无效；分离子进程逃逸 KillTree；KillTree 失败仅日志 | 客户端（Host） |
| DEF-19 | 中低 | 内存/资源无界增长（JobStore、会话表、审计查询、活动作业缓冲） | 客户端（Agent/Host） |
| DEF-20 | 低中 | 审计关联/不可抵赖：sessionId 不一致、缺 commandSha256、误掩码、ACL/无 reconnect | 客户端（Host + Agent） |
| DEF-21 | 中低 | 审计 90 天清理仅构造时执行，无周期清理/容量轮转 | 客户端（Host + Agent） |
| DEF-22 | 中 | 服务端可用性：Auth slowloris；Punch register 无速率限制/verifyCache 无清理；heartbeat/connect 未认证覆盖端点 | 服务器构建师 |
| DEF-23 | 低 | 低危集合：offer 重放窗口、X25519 零密钥、PPE1 细节、allowedDeviceIds 未复核、AdminMode 重连不重置等 | 客户端/服务端 |

---

## 3. 缺陷详情

> 每条格式：**严重级别 / 归属 / 现象 / 复现步骤 / 根因 / 证据 / 影响范围 / 修复建议 / 验证方法**

### DEF-01【高｜P0】被控端未校验同账号，跨账号票据连接可绕过「仅同账号 Agent」

- **归属**：客户端开发（`P2PRemote.Host` + `P2PRemote.Session`）
- **现象**：架构 §7.1 L1 规定「仅同账号免密；跨账号设备码+密码票据路径不开放给 Agent 操作」。实现中该限制**只存在于控制端**：`OpenSessionAsync` 查 Auth 设备列表（`AgentSessionPool.cs:138-151`），`NegotiatorAgentTransport` 检查 `negotiated.Offer.SameOwner`（`AgentTransport.cs:178-181`）。被控端 `Channel4Server` 构造与请求处理**完全没有同账号/账号关系校验**；`ConnectionNegotiator.AcceptAsync` 只返回 `ArqConnection`，把已验证的 `PunchOffer` 丢弃（`ConnectionNegotiator.cs:266-282`），Host 即使想校验也拿不到 `same_owner`。一个持有目标设备连接密码、能合法取得跨账号票据的客户端（可用改造过的客户端），在完成 PPE1+ARQ 后可直接打开信道 4 发送 `exec_request`，Host 只会按普通命令弹本机确认。
- **复现步骤**：
  1. 设备 A（账号 1）设置连接密码；设备 B（账号 2）通过 `POST /api/device/authorize` 取票。
  2. 用改造客户端（或测试代码）以 B 身份连接 A：`ConnectionNegotiator.ConnectAsync(B, secret, A, password)`，Punch 下发 `same_owner:false`、`e2e:true` 的签名 offer，握手与 ARQ 均成功（`LiveE2eTests.cs:312-315` 已证明跨账号 ARQ 可建立）。
  3. 打开 `MuxChannelIds.Terminal(4)`，发送 `agent_hello` 读取与 `exec_request`。
  4. 观察 Host 不返回 `CROSS_ACCOUNT_NOT_ALLOWED`，而是正常进入 `exec_waiting_confirm` 并弹本机确认。
- **根因**：授权分层 L1 只在控制端实现（纵深防御缺失）；`AcceptAsync` API 不暴露 offer，Host 无 `same_owner`/peer 身份入参；`Channel4Server` 仅检查 `_settings.AgentEnabled` 与 `ExecPolicyEngine`。
- **证据**：
  - `src/P2PRemote.Agent/AgentTransport.cs:171-181`（唯一 `SameOwner` 检查，且在连接建立后才做）
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:266-282`（`AcceptAsync` 丢弃 offer）、`:284-414`（`EstablishAsync` 不校验 SameOwner）
  - `src/P2PRemote.Host/Channel4Server.cs:54-80`（构造函数无 sameOwner/peer 账号参数）、`:260-302`（仅校验 AgentEnabled 与策略）
  - `tests/P2PRemote.ProtocolIT/LiveE2eTests.cs:312-315`（跨账号取票 + PPE1 + ARQ 真实通过）
  - 全仓 `SameOwner` 引用检索仅 `AgentTransport.cs:178` 一处（Host/Session 无引用）
- **影响范围**：跨账号 Agent 隔离策略失效；若 Host 以高权限运行（见 DEF-05），风险放大；确认弹窗也未提示「跨账号」。当前生产 Host runner 尚未接线（README:572），属**潜在边界缺陷**，一旦按设计接线即生效。
- **修复建议**：
  1. `ConnectionNegotiator` 提供 `AcceptWithOfferAsync`（返回 `ArqConnection + PunchOffer`）或把已验证的 `PunchOffer`/`PeerIdentityFingerprint` 交给 Host 会话层。
  2. Host 在打开信道 4 之前强制校验：`offer.E2e == true && offer.SameOwner == true`，否则拒绝建立 Agent 会话/不启动 `Channel4Server`（并写审计）。
  3. `Channel4Server` 构造入参加 `sameOwner`/`peerOwner` 并做防御性断言；`agent_hello` 增加 `sameOwner`/账号绑定标识供控制端与审计核对。
  4. 确认弹窗展示账号关系（同账号/跨账号），跨账号直接拒绝。
- **验证方法**：新增 E2E/AgentIT 用例：跨账号签名 offer（`same_owner=false`，带有效票据）连接后打开信道 4 → 必须被 Host 拒绝且 Host 审计有拒绝记录；同账号回归通过；单测 `Channel4Server` 传 `sameOwner=false` 拒绝所有 `exec_request`。

---

### DEF-02【高｜P0】命令输出编码错误（中文/GBK 乱码、UTF-8 分块破坏、二进制损坏）

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：被控端执行器未设置输出编码，Windows PowerShell 5.1 / cmd.exe 在重定向管道下默认按 OEM 代码页（中文 Windows 为 CP936/GBK）输出；Host 侧却一律按 UTF-8 解码并声明 `encoding:"utf-8"`（`Channel4Server.cs:649-651`）。此外输出按 16 KiB 读取块逐块 `Encoding.UTF8.GetString`，多字节字符跨块会被拆成替换字符；协议支持 `base64` 但 Host 从不使用，二进制输出（`type file.bin` 等）必然损坏。Controller 的 `JobStore.AppendOutput` 再次按 UTF-8 重编码计数/截断（`JobStore.cs:219-245`），截断边界也会切在多字节中间。
- **复现步骤**（需 Windows 中文环境，或模拟 GBK 字节）：
  1. `POST /v1/sessions/{sid}/exec`，`shell:"cmd"`，`command:"echo 中文测试"`（或 `powershell` 的 `Write-Output '中文测试'`）。
  2. 观察 `job.output` / `GET /v1/jobs/{id}/output`：`data` 出现 `�` 乱码（UTF-8 解码 GBK 字节）。
  3. 生成超过 16 KiB 且含中文的连续输出（如 `for($i=0;$i -lt 2000;$i++){ '中' }`）：在 16384 字节边界处出现替换字符（`CommandExecutor.cs:291-316` 按 16 KiB 读，`Channel4Server.cs:630-656` 按块解码）。
  4. 输出二进制文件字节：`certutil -encode` 以外的原始字节流（如 `type C:\Windows\System32\notepad.exe`）→ 全部损坏。
- **根因**：`ProcessStartInfo` 未设置 `StandardOutputEncoding`/`StandardErrorEncoding`；未按 shell 设置 UTF-8 输出（PowerShell `[Console]::OutputEncoding` / cmd `chcp 65001`）；`OutputPump`/`OnOutputAsync`/`JobStore` 均无有状态 `Decoder` 与跨块残留缓冲；协议 `encoding:"base64"` 路径未实现。
- **证据**：
  - `src/P2PRemote.Host/CommandExecutor.cs:88-129`（`CreateDefaultStartInfo` 无编码设置；PowerShell 5.1 默认 OEM）
  - `src/P2PRemote.Host/CommandExecutor.cs:291-316`（16 KiB 原始字节块）、`:318-369`（`OutputPump` 按字节截断）
  - `src/P2PRemote.Host/Channel4Server.cs:630-656`（`Encoding = EncodingUtf8`，`Encoding.UTF8.GetString(data)`）
  - `src/P2PRemote.Agent/JobStore.cs:219-245`（再按 UTF-8 编解码与截断）
  - `README.md:571`（已承认「中文/非 UTF-8 输出可能出现替换字符」，但代码是确定性损坏，不是仅未验证）
- **影响范围**：中文 Windows 上中文路径/错误信息/日志全部乱码；长输出在多字节边界损坏；截断字节数与内容不一致；审计 `outputBytes` 与 Controller 记录可能不一致。
- **修复建议**：
  1. PowerShell 启动参数加 `-Command "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; ..."`（或使用 `-OutputFormat Text` + 明确编码）；cmd 使用 `chcp 65001>nul & ...` 或设置 `StandardOutputEncoding` 为 OEM/GBK；更稳妥是统一以字节流回传。
  2. 协议层使用 `encoding:"base64"` 传原始字节，由控制端按约定解码；或 Host 用有状态 `Decoder` 跨块拼接，保留未完成的多字节尾巴。
  3. `OutputPump`/`JobStore` 截断时按字符边界回退（或截断原始字节后再解码），避免 `U+FFFD`。
  4. 将 README 的「未验证风险」改为已修复并补回归。
- **验证方法**：WindowsSmoke 增加：PowerShell/cmd 中文输出（GBK 默认代码页）、>16 KiB 中文输出边界、二进制输出、`maxOutputBytes` 截断落在多字节中间；断言无 `U+FFFD` 且字节往返一致。

---

### DEF-03【高｜P0】取消竞态：确认后取消被吞、命令仍执行；确认前取消最长延迟 60s

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：
  1. **确认通过→启动进程窗口**：`HandleExecAsync` 在 `SendSafeAsync(accepted)`（`Channel4Server.cs:470`）之后才创建并赋值 `job.ExecCts`（`:487-488`）。期间 `OnExecCancelAsync`（`:659-687`）只设置 `CancelRequested=1` 并对 `job.ExecCts`（仍为 `null`）调用 `Cancel`，无效果；随后 `HandleExecAsync` 用未取消的 `execCts` 启动进程并运行到结束/超时，最后才因 `CancelRequested` 把终态标成 `cancelled`。用户看到「已取消」，命令实际完整执行。
  2. **等待确认窗口**：作业在 `:325` 注册进 `_activeJobs`，而 `job.ConfirmCts` 到 `:394-396` 才赋值。若取消在这段窗口到达，`OnExecCancelAsync` 同样取消不到 CTS，`HandleExecAsync` 仍会弹出确认并等待到用户操作或 `ConfirmTimeoutMs`（默认 60s）后才进入取消分支（`:426-437`）。
- **复现步骤**：
  1. 直连信道 4（参考 `AgentIT/Program.cs:1047`），提交 `exec_request`；在确认提示处允许。
  2. 在收到 `exec_accepted` 后立即发送 `exec_cancel`（或给 `:470-487` 之间加延时/断点），或通过 `/v1/jobs/{id}/cancel` 在 `job.state=running` 瞬间发送。
  3. 观察：命令（如 `sleep 5` / 写文件）完整执行完毕，`exec_exit` 迟到且 `state=cancelled`；写文件标记证明已执行。
  4. 另：提交命令进入 `exec_waiting_confirm` 后立即发送 `exec_cancel` 并保持确认提示不应答 → 提示不消失，直到确认超时（60s）。
- **根因**：每个作业没有从注册起就存在的统一取消 CTS；`ConfirmCts`/`ExecCts` 在 await 之后才赋值，存在两个无保护窗口；取消只作用于当前已赋值的 CTS；启动进程前没有再次原子检查取消。
- **证据**：
  - `src/P2PRemote.Host/Channel4Server.cs:323-336`（注册 active job）
  - `:386-424`（发送 waiting 后才创建/赋值 `ConfirmCts`，`:396`）
  - `:426-449`（取消检查仅在确认返回后）
  - `:451-504`（允许→发送 accepted→创建 `execCts`→`ExecuteAsync`，`:470/:487-488`）
  - `:659-687`（`OnExecCancelAsync` 只取消当时已有的 CTS）
- **影响范围**：用户取消/会话关闭（`_sessionCts` 路径在 `:432` 有检查，但确认后窗口仍可能启动）不能及时阻止命令；危险命令可能在「已取消」后继续执行并产生副作用；与 README「取消先优雅后强杀」承诺不符。
- **修复建议**：
  1. 作业注册时即创建 `JobCts`（链接 `_sessionCts`），`ConfirmCts`/`ExecCts` 都链接自它；`OnExecCancelAsync` 只取消 `JobCts`。
  2. 在 `Process.Start` 之前（`ExecuteAsync` 入口或 `HandleExecAsync` 调用前）原子检查 `CancelRequested`/`JobCts.IsCancellationRequested`，已取消则不发 accepted、不启动进程，直接 `exec_exit(cancelled)`。
  3. 确认提示等待期间对 `JobCts` 注册即时回调关闭提示。
- **验证方法**：`TestChannel4DirectAsync` 增加「accepted 后立即 cancel」用例（可用 hook/延时稳定复现）→ 断言无进程启动、无副作用文件、终态 cancelled 且耗时可忽略；等待确认阶段 cancel → 立即返回 `exec_exit(cancelled)` 而非等超时。

---

### DEF-04【高｜P0】审计/确认提示脱敏缺陷：Bearer/Basic token 与部分口令明文残留

- **归属**：客户端开发（`P2PRemote.Host` + `P2PRemote.Agent`）
- **现象**：`HostAuditLog.AuditRedactor.RedactCommand` 先执行 `KeyValuePattern` 再执行 `BearerPattern`。对 `Authorization: Bearer <token>`：`KeyValuePattern` 把 `Authorization: ` 后的第一个非空 token（即 `Bearer`）替换为 `***`，结果变成 `Authorization: *** <token>`；随后 `BearerPattern` 已无 `Bearer` 可匹配，**真正的 token 原样保留**。`AgentSessionPool.Redact`（控制端审计）甚至没有 Bearer 规则，同样残留。`Basic <base64>` 同理。另外 `cmdkey /add:... /pass:Secret`、`-p Secret`、空格分隔的 `password Secret` 也不在规则内。
- **复现步骤**（已用 Node 独立复现同正则）：
  ```bash
  node -e '
  const kv=/(?<key>\b(?:password|passwd|pwd|token|secret|apikey|api_key|authorization)\b\s*[=:]\s*)(?<value>"[^"]*"|\x27[^\x27]*\x27|\S+)/gi;
  const flag=/(?<flag>(?:-Password|--password|-pwd|--token|--secret|--api-key)\s+)(?<value>"[^"]*"|\x27[^\x27]*\x27|\S+)/gi;
  const bearer=/(?<prefix>\bBearer\s+)(?<value>[A-Za-z0-9._\-]{8,})/gi;
  let s=`curl -H "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig" https://x`;
  s=s.replace(kv,(...a)=>a[a.length-1].key+"***").replace(flag,(...a)=>a[a.length-1].flag+"***").replace(bearer,(...a)=>a[a.length-1].prefix+"***");
  console.log(s);'
  # 输出: curl -H "Authorization: *** eyJhbGciOiJIUzI1NiJ9.payload.sig" https://x
  ```
  再提交该命令（Harness 或直连信道 4），检查 Host 审计 `agent-host-*.jsonl` 的 `command`/`confirm_shown`、Controller 审计 `exec_requested.detail.command` 以及 `ConsoleHostConfirmPrompt` 输出：token 明文可见。
- **根因**：正则顺序错误 + key-value 的 value 只匹配单个 `\S+`，把 `Bearer` 当作值；`BearerPattern` 放在最后且仅在残留 `Bearer` 时生效；控制端 `AgentSessionPool.Redact` 缺少 Bearer/Basic 规则；规则集缺少 `cmdkey /pass:`、`-p`、空格分隔等常见形式。
- **证据**：
  - `src/P2PRemote.Host/HostAuditLog.cs:12-34`（`KeyValuePattern` → `FlagPattern` → `BearerPattern`）
  - `src/P2PRemote.Agent/AgentSessionPool.cs:1463-1474`（控制端 Redact，无 Bearer 规则）
  - `src/P2PRemote.Host/HostConfirmPrompt.cs:64-67`（确认提示也使用该脱敏）
  - 现有测试 `tests/P2PRemote.AgentIT/Program.cs:520-535`、`WindowsSmoke.cs:155-168` 只测 `password=...`
- **影响范围**：违反架构 §7.4「不记录连接密码、账号 token、票据、E2E 私钥/会话密钥」；Harness 命令中常见的 `curl -H "Authorization: Bearer ..."`、`cmdkey`、`-Password`（部分已覆盖）会把凭据写入被控端/控制端 90 天本地审计，并在确认提示中暴露；`Authorization: Basic` 同样泄漏 base64 凭据。
- **修复建议**：
  1. 调整顺序/规则：先匹配 `Bearer\s+\S+`、`Basic\s+\S+`；或把 key-value 的 value 扩展为 `(?:Bearer|Basic)\s+\S+|"..."|'...'|\S+`。
  2. 补充 `pass:`, `/pass:`, `-p`, `--password`（空格形式）、`set PASSWORD=`、`$env:*TOKEN*` 等模式；统一 Host 与 Controller 共用同一脱敏实现（避免两份规则漂移）。
  3. 增加正/反例单测（含 Bearer JWT、Basic base64、cmdkey、PowerShell `ConvertTo-SecureString` 等）。
- **验证方法**：AgentIT + WindowsSmoke 增加上述命令，断言 Host/Controller 审计与确认输出中不出现 token 明文、`***` 位置正确、`commandSha256` 仍对应原文。

---

### DEF-05【高｜P1】Host 以自身令牌执行命令，管理员模式仅策略门控（无降权/提权隔离）

- **归属**：客户端开发（Host）+ 部署/启动器
- **现象**：`SystemProcessExecutor` 直接继承 Host 进程令牌启动 PowerShell/cmd；「管理员模式」只在 `ExecPolicyEngine` 做策略判定（`AdminAllowed` + 会话 `admin_mode`），**不改变实际权限**。若 Host 作为 Windows 服务/计划任务/SYSTEM 运行（被控端常驻程序的常见部署形态），所有「普通」命令都以 SYSTEM/管理员执行，`admin_mode` 只是多一次弹窗；若 Host 以普通用户运行，管理员模式命令仍会因权限不足失败。`agent_hello` 也未上报实际令牌完整性级别。
- **复现步骤**：
  1. 以管理员令牌（或 SYSTEM 服务）运行 Host。
  2. 提交普通命令 `whoami /groups`（非管理员分类）→ 输出显示 High Mandatory Level / SYSTEM。
  3. 提交管理员分类命令在 `AdminAllowed=false` 时被 `ADMIN_REQUIRED` 拒绝；但用 DEF-06 的规避写法（如 `Stop-Service`/`New-Item HKLM:`）以 `normal` 风险进入确认，用户点允许即以高权限执行。
- **根因**：未实现受限令牌/独立低权限子进程；管理员模式未切换执行身份；Host 启动方式与权限级别未约束、未上报。
- **证据**：
  - `src/P2PRemote.Host/CommandExecutor.cs:70`（「实际权限取决于 Host 进程自身令牌」）、`:88-129`（直接 `ProcessStartInfo`）
  - `src/P2PRemote.Host/HostSettings.cs:19`、`Channel4Server.cs:124-135`（能力仅声明 `AdminAllowed`）
  - `README.md:564`（承认不做 UAC 自动提权，但未处理 Host 自身高权限场景）
- **影响范围**：违反架构 D7/§7.1「默认最小权限、非提权默认」；在服务/SYSTEM 部署下，任何被批准的普通命令都是 SYSTEM 权限，管理员开关形同虚设。
- **修复建议**：
  1. 明确并强制执行 Host 以当前交互用户（非提权）运行；若需要管理员模式，使用 UAC 提权 helper / 受限令牌降权启动普通命令。
  2. 启动时检测令牌完整性（`TokenElevation`/`IsInRole(Administrator)`），在 `agent_hello` 上报 `elevated`；若 Host 高权限运行且非管理员模式，普通命令用 `CreateRestrictedToken` 或 `runas /trustlevel` 降权。
  3. 在设置页/可见性提示明确当前执行权限。
- **验证方法**：分别在管理员与标准用户令牌下运行 `whoami /groups` 用例，断言普通命令为非提权、管理员模式命令（本机确认后）才提权；SYSTEM 部署场景加启动拒绝/告警测试。

---

### DEF-06【中高｜P1】危险/管理员命令识别可规避（别名、参数缩写、换行、脚本、路径、正则 bug）

- **归属**：客户端开发（Host）
- **现象**：`ExecPolicyEngine` 仅对 `command + 引号拼接后的 args` 做正则匹配，存在大量直接漏判（已用同正则复现）：
  - 管理员类漏判：`New-Item -Path HKLM:\Software\X`（`New-Item` 未列出）、`Stop-Service WinDefend`、`Restart-Service`、`Disable-ScheduledTask`、`Set-Acl`、`reg save HKLM\SAM ...`；`HKLM:` 因正则尾部 `\b` 紧跟非单词字符 `:` 实际永不匹配。
  - 编码命令漏判：`powershell -e <b64>`、`-ec`、`-en`、`-ep bypass -e ...`（仅匹配 `-EncodedCommand` 与 `\s-enc\s`）。
  - 破坏性漏判：`Remove-Item C:\data -r -fo`、`ri C:\data -Recurse -Force`（别名）、`Remove-Item C:\x -Recurse`（无 `-Force`）、反引号换行拆分 `Remove-Item ... -Recurse`\n` -Force`（`[^\r\n]*` 不跨行）、`del C:\*.* /s /q`、`rd C:\data /s /q`（标志不在命令后第一位）、`format.com C:`、`Stop-Process -Name lsass -Force`。
  - 脚本文件/管道/嵌套：`-File x.ps1`、`& .\x.ps1`、`Get-Content x.ps1 | iex`（后者 `iex` 命中）、`echo ... | powershell -`、字符串拼接 `& ('Set-Ser'+'vice')` 等未检查脚本内容或做规范化。
- **复现步骤**：调用 `POST /v1/sessions/{sid}/exec` 提交上述命令（在 `AdminAllowed=false` 的 Host 上）；观察 `exec_waiting_confirm.riskLevel` 为 `normal` 而非 `admin`/`dangerous`，本应 `ADMIN_REQUIRED` 直接拒绝的进入普通确认流程。复现脚本（已执行）：
  ```bash
  node /tmp/policy_test.mjs
  # 输出摘录:
  # normal  | admin?    | New-Item -Path HKLM:\Software\X
  # normal  | encoded?  | powershell -e SQBFAFgA
  # normal  | encoded?  | powershell -ec SQBFAFgA
  # normal  | danger?   | Remove-Item C:\data -r -fo
  # normal  | danger?   | ri C:\data -Recurse -Force
  # normal  | danger?   | del C:\*.* /s /q
  # normal  | danger?   | rd C:\data /s /q
  # normal  | danger?   | format.com C: /q
  # normal  | admin?    | Stop-Service WinDefend
  # normal  | danger?   | Stop-Process -Name lsass -Force
  ```
- **根因**：静态正则覆盖不全、未做 shell 规范化（去别名/缩写/拼接/续行/引号）、未检查脚本文件、`HKLM:` 正则 `\b` 边界错误；`AdminPatterns` 与 `DangerousPatterns` 只按首次命中给单一等级。
- **证据**：
  - `src/P2PRemote.Host/ExecPolicyEngine.cs:29-40`（管理员规则）、`:42-56`（危险规则）、`:108-143`（等级与管理员门控）
  - `:175-187`（args 拼接，见 DEF-15）
  - 架构 §7.2 明确「静态规则无法完全覆盖、确认是主防线」，但上述属明显漏项与正则 bug，且直接导致 `ADMIN_REQUIRED` 门控可被绕过（结合 DEF-05 风险放大）。
- **影响范围**：风险等级误导用户；`AdminAllowed=false`/会话未开管理员模式时的硬门控可被绕过；编码命令在确认框只显示 base64，用户无法判断内容。
- **修复建议**：
  1. 修复 `HKLM:` 正则（去掉尾部 `\b` 或改为 `(?=:|\\|$)`）；补全 `Stop-Service/Restart-Service/Set-Acl/Disable-ScheduledTask/reg save/New-Item` 等；`Remove-Item` 覆盖别名 `ri/rm/del/erase` 与任意参数顺序；`del/rd` 标志任意位置；`format.com`；`Stop-Process/taskkill`。
  2. 对 `-Command` 的 PowerShell 参数做前缀解析（`-e/-ec/-en/-enc/-encodedcommand`）与 `-File`/脚本路径标记（至少标为 dangerous 并在确认框提示「将执行脚本文件」）。
  3. 做轻量规范化：去引号/反引号续行、识别常见字符串拼接与 base64 解码（`-EncodedCommand` 自动解码展示）。
  4. 更根本：将「管理员命令」从文本规则改为按能力分类（如允许列表/结构化工具），并坚持 Host 非提权（DEF-05）。
- **验证方法**：把上述绕过串做成策略单测表，断言全部至少 `dangerous`/`admin`；WindowsSmoke 增加编码命令提示解码内容与风险等级断言。

---

### DEF-07【中｜P1】直连成功路径 UDP socket + 接收任务泄漏（`ownsInner:false`）

- **归属**：客户端开发（`P2PRemote.Session`）
- **现象**：直连路径 `EncryptedDatagramLink(link, session, ownsInner: false)`（`ConnectionNegotiator.cs:308`）。`ArqConnection.DisposeAsync` 会调用 `_link.DisposeAsync()`（`ArqConnection.cs:1236-1242`），而 `EncryptedDatagramLink.DisposeAsync` 在 `ownsInner=false` 时**不释放内层 `UdpDatagramLink`**（`Ppe1.cs:690-693`）。`UdpDatagramLink` 的接收循环在 `_cts` 取消/`_socket.Dispose()` 前不会退出（`UdpDatagramLink.cs:96-135`），因此每次**成功建立并关闭直连**都会泄漏一个 UDP socket + 一个挂起接收任务（对象无法被 GC，因为挂起的 IOCP 任务持有 `this`）。中继路径 `ownsInner:true` 正常。
- **复现步骤**：在 Windows/Linux 建立一次直连 E2E 会话（Punch 同机/局域网可直连），正常 `DELETE /v1/sessions/{id}` 或断开；循环 N 次后观察进程句柄/`netstat` 端口数持续增长、`/proc/<pid>/fd` 中 UDP socket 不减少（Linux 可用 `ss -uap` 对比）。直连回退中继路径在 `ConnectionNegotiator.cs:378` 显式释放旧 link，因此只有**成功直连**泄漏。
- **根因**：装饰链所有权标记错误；直连成功时未把内层 link 所有权交给 `EncryptedDatagramLink`（或未在 `ArqConnection` 释放后显式释放原 `link`）。
- **证据**：
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:305-311`（直连 `ownsInner:false`）、`:386-391`（中继 `ownsInner:true`）、`:378`（回退时显式释放）
  - `src/P2PRemote.Crypto/Ppe1.cs:676-698`（`DisposeAsync` 仅 `_ownsInner` 时释放内层）
  - `src/P2PRemote.Transport/ArqConnection.cs:1236-1242`
  - `src/P2PRemote.Transport/UdpDatagramLink.cs:96-135`（接收循环依赖 `_cts`/`_socket.Dispose`）
- **影响范围**：长稳运行（常驻 Host/Controller 多次直连）句柄/端口/任务泄漏，最终无法建连或资源耗尽；E2E 测试因进程短命未暴露。
- **修复建议**：直连成功路径改为 `ownsInner: true`（由 `EncryptedDatagramLink` 统一拥有 `UdpDatagramLink`）；或明确把 `link` 所有权移交并在 `ArqConnection` 释放后释放；`EncryptedDatagramLink` 可增加「链式释放回调」。
- **验证方法**：SelfTest/ProtocolIT 循环建立+关闭 50 次直连，断言进程 UDP socket 数/句柄数回到基线；Linux 可断言 `/proc/self/fd` 数量稳定。

---

### DEF-08【中｜P1】跨会话 `idempotencyKey` 重放返回旧 `jobId`，新作业永久卡死

- **归属**：客户端开发（`P2PRemote.Host` + `P2PRemote.Agent`）
- **现象**：Host 幂等去重 `HostJobHistory.TryGet(jobId, idempotencyKey)` **不按 session 隔离**（`HostJobHistory.cs:36-53`），命中后原样重发 `existing.TerminalMessage/AcceptedMessage/WaitingMessage`（`Channel4Server.cs:263-281`）——消息里的 `jobId` 是**旧作业**的。控制端去重按 `sessionId+idempotencyKey`（`AgentSessionPool.cs:492-497`），新会话中复用同一 `idempotencyKey` 会创建新 `jobId` 并发送；Host 重放旧 `jobId` 的 `exec_exit` 后，控制端 `HandleJobStatus/HandleExit` 只更新旧作业，`CompleteCurrentJob` 只匹配当前 `jobId`（`AgentSessionPool.cs:927-941`），新作业永远停在 `CurrentJob`，后续队列不再派发。
- **复现步骤**：
  1. 使用共享 `HostJobHistory`（生产按 DEF-09 修复后的预期形态，或 `TestEnv` 默认 `sharedHistory`）。
  2. 会话 A 提交作业 J1，`idempotencyKey:"run-42-step-3"`，等待完成。
  3. `DELETE` 会话 A，新建会话 B；提交新命令，`idempotencyKey:"run-42-step-3"` → 得到 J2。
  4. 观察 Host 立即回放 J1 的 `exec_exit`（`jobId=J1`）；`GET /v1/jobs/J2` 永远 `queued`，会话 B 后续命令全部排队不执行。
- **根因**：Host 幂等键为 Host 全局作用域且回放不重写 `jobId`；控制端按 session 作用域去重；双方作用域不一致且缺少 `jobId` 不匹配处理。
- **证据**：
  - `src/P2PRemote.Host/Channel4Server.cs:262-282`、`:336`（注册）
  - `src/P2PRemote.Host/HostJobHistory.cs:36-53`（`_byIdempotencyKey` 无 session）
  - `src/P2PRemote.Agent/AgentSessionPool.cs:492-497`（控制端按 session 去重）
  - `:798-880`（`HandleJobStatus` 用 `status.JobId`）、`:927-941`（`CompleteCurrentJob`）
- **影响范围**：Harness 在会话重建/重试时复用幂等键（文档示例 `run-42-step-3`）即可触发；作业永久挂起且无超时兜底；若 Host 历史被淘汰则反而可能重复执行。
- **修复建议**：
  1. Host 幂等记录按 `(sessionId, idempotencyKey)` 作用域，或命中时把回放消息的 `jobId` 改写为请求的 `jobId` 并注明 `replayed`。
  2. 控制端 `HandleExit/Denied/JobStatus` 校验 `jobId` 必须等于当前 `CurrentJob` 或已存在作业，否则忽略并记录 `error` 审计，同时提供超时兜底。
  3. 明确跨会话幂等语义（架构 §5.5 需补 session 维度）。
- **验证方法**：AgentIT 新增「两会话同幂等键」用例，断言 J2 正常执行一次且不重放旧回执；Host 直连测试覆盖同 session 重放仍幂等。

---

### DEF-09【中｜P1】`HostJobHistory` 默认按连接新建，重连对账/幂等失效

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：`Channel4Server` 构造函数默认 `_history = history ?? new HostJobHistory()`（`Channel4Server.cs:77`），而 `Channel4Server` 是每连接/每会话创建的；注释却称「跨连接保留以支持断线重连后的 job_status_query 与幂等去重」（`HostJobHistory.cs:22-34`）。若生产 Host runner 不显式传入进程级共享实例，重连后 `job_status_query` 恒返回 `unknown`（即使作业已完成），幂等去重也丢失。测试默认注入 `sharedHistory`（`TestEnv.cs:264-266`），恰好掩盖了该默认行为；测试 (b) 用 `FreshHistoryOnReconnect=true` 才模拟无历史。
- **复现步骤**：按默认构造 `new Channel4Server(..., history: null)`（即不传第 10 参）建立会话 A，完成作业 J1；断开后新建 `Channel4Server` 接收重连；发送 `job_status_query(J1)` → 返回 `job_status{state:"unknown"}`；再重发同 `jobId/idempotencyKey` 的 `exec_request` → 重新执行。
- **根因**：作业历史未提升为 Host 进程级单例；默认值使「跨连接保留」不成立；生产 Host runner 尚未接线（README:572），无法从调用方兜底。
- **证据**：
  - `src/P2PRemote.Host/Channel4Server.cs:77`
  - `src/P2PRemote.Host/HostJobHistory.cs:22-34`
  - `tests/P2PRemote.AgentIT/TestEnv.cs:264-266`（共享实例）、`:221`（`FreshHistoryOnReconnect`）
  - `tests/P2PRemote.AgentIT/Program.cs:972-1043`（(a) 依赖共享历史）
- **影响范围**：断线重连后已完成作业被判 `unknown` 需人工核查；幂等去重失效可能重复执行；与架构 §5.5 和 README 宣称不一致。
- **修复建议**：将 `HostJobHistory` 作为 Host 进程级单例显式注入所有 `Channel4Server`；删除默认 `new`（改为必填）以防误用；测试默认走生产默认构造，另加「跨连接历史保留」用例。
- **验证方法**：AgentIT 增加「使用默认构造重连后对账终态 + 幂等去重」用例；`FreshHistoryOnReconnect` 仅用于模拟 Host 重启场景。

---

### DEF-10【中｜P1】`EncryptedDatagramLink` 解密失败阈值逻辑错误 + 未按源过滤 UDP

- **归属**：客户端开发（`P2PRemote.Crypto` + `P2PRemote.Transport`）
- **现象**：
  1. `PumpAsync` 中解密失败分支 `RecordDecryptFailure(); continue;`（`Ppe1.cs:646-650`），而阈值判断 `if (_decryptFailures > MaxDecryptFailures) break;` 只在**成功解密之后**执行（`:651-656`）。因此：连续垃圾帧不会断开；但攻击者先注入 >8 个「合法 PPE1 头 + type=Data + 负载≥24」的坏标签帧，再等任意一个正常帧到达（ARQ Ping/数据），正常帧解密成功后被 `break` → `Incoming` 完成 → ARQ 连接被断开。
  2. `UdpDatagramLink` 接收循环不校验来源地址（`UdpDatagramLink.cs:96-135`），所有来源报文都进入 `Incoming`；`RelayDatagramLink` 也把任何非 `0x03` 报文当载荷转发（`RelayDatagramLink.cs:112-126`）。攻击者只要能向客户端直连/中继端口发包（NAT 全锥/同网段/在途），即可注入坏帧触发上述断连（DoS），或刷 `_decryptFailures` 后借正常帧断连。
  3. 重放/过旧帧直接 `continue` 不计失败（`:623-626`），可被无限重放刷 CPU（低危）。
- **复现步骤**：SelfTest 构造 `EncryptedDatagramLink` 对端，向接收侧注入 9 个 `PPE1` 头 + `type=Data` + 24 字节随机负载的帧，再发 1 个合法帧；观察接收侧 `Incoming` 被完成、后续正常帧不再交付（`MaxDecryptFailures` 阈值被触发），而仅注入 100 个坏帧不发正常帧时连接反而不断。可用 `SelfTest` 的 `MemoryLink`/`TamperLink` 模式复现。
- **根因**：失败路径缺少阈值检查；阈值语义（累计 vs 连续）不明确；传输层未按已协商的 `RemoteEndPoint` 过滤来源。
- **证据**：
  - `src/P2PRemote.Crypto/Ppe1.cs:613-616`（非 Data/解析失败静默忽略）、`:623-626`（重放不计）、`:646-656`（失败后 continue，阈值仅在成功后）
  - `src/P2PRemote.Transport/UdpDatagramLink.cs:96-135`（无来源过滤）
  - `src/P2PRemote.Session/Relay/RelayDatagramLink.cs:112-126`（非状态包全部转发）
- **影响范围**：直连/中继可被注入垃圾帧 DoS（打断正常会话/作业）；「超过阈值断开」设计目标失效；未认证 UDP 流量可消耗处理资源。
- **修复建议**：
  1. 失败分支立即检查阈值并统一语义（建议：连续失败阈值或滑动窗口，超限关闭并记录原因）。
  2. `UdpDatagramLink` 增加可选 `RemoteEndPoint` 过滤（直连路径按 Punch 校验后的对端 IP:port 过滤；中继按 relay 地址过滤；Punch/Relay 阶段按需关闭）。
  3. 重放帧计入独立的轻量速率限制；`Ppe1Frame.TryParse` 校验 flags=0。
- **验证方法**：SelfTest 增加：连续 9 个坏帧后连接状态断言（按设计应断开或不应被后续合法帧误杀）；来源伪造帧应被过滤；重放帧不影响连接且不导致误断。

---

### DEF-11【中｜P1】Punch 身份公钥缓存陈旧，轮换后 `PEER_AUTH_FAILED`

- **归属**：服务器构建师
- **现象**：设备轮换 Ed25519 身份公钥（`POST /api/device/identity`，旧公钥立即失效）后，Punch 仍用旧公钥签名 `punch/incoming`：
  - `verifyDevice` 结果按 `deviceId|deviceSecret` 缓存 300 秒（`punch-server.js:192-210`），`register` 存入 `identityPub: v.identity_pub`（`:299-302`）；
  - `connect` 只在 `src.identityPub`/`dst.identityPub` 为空时才查询 Auth（`:347-374`），非空永不再刷新；
  - 设备正常保持长连接心跳，不会重新 `register`；即使立刻重 `register`，5 分钟内仍可能命中旧缓存。
  结果：Punch 签名的 `peer_identity` 是旧公钥，而双方 PPE1 使用新身份 → `ServerHello`/`ClientAuth` 身份比对失败 `PEER_AUTH_FAILED`，且错误信息指向对端身份不一致，易误导排障。
- **复现步骤**：
  1. 设备注册身份 pub1，`register` 到 Punch，建立连接正常。
  2. 调用 `POST /api/device/identity` 轮换为 pub2（`updated:true`）。
  3. 立即（或 5 分钟内）发起 `connect` → 检查 `punch/incoming` 的 `peer_identity` 仍为 pub1；客户端 PPE1 用 pub2 → 握手失败。
  4. 服务端 `server/tests/e2e.test.js` 未覆盖「轮换后 connect」。
- **根因**：Punch 对身份公钥做了长缓存且 `connect` 不刷新；Auth 侧轮换不通知 Punch。
- **证据**：
  - `server/punch/punch-server.js:54-55`、`:192-210`（300s 缓存）、`:299-302`、`:347-374`
  - `server/auth/auth-server.js:442-448`（轮换直接覆盖）
- **影响范围**：设备重装/密钥重建/主动轮换后连接失败最长 5 分钟或直到客户端重启重注册；运维排障困难；与架构 §9.6「轮换 `updated:true`」验收点未闭环。
- **修复建议**：Punch 不缓存 `identity_pub`（`connect` 时按需查 `GET /api/device/identity`，或缓存 ≤5s）；或在 `register` 时绕过 `verifyDevice` 缓存直接取最新公钥；Auth 轮换后可选通知 Punch 失效（无状态方案优先）。同时在 `connect` 日志记录使用的公钥指纹。
- **验证方法**：服务端测试新增「register → 轮换 → connect」断言 offer 携带新公钥；客户端 LiveE2E 增加轮换后握手成功用例；缓存过期用例。

---

### DEF-12【中｜P1】策略拒绝/Agent 关闭的请求未记录命令与哈希

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：`OnExecRequestAsync` 在 `AgentEnabled=false` 或 `ExecPolicyEngine` 拒绝时直接调用 `SendDeniedAsync`（`Channel4Server.cs:284-302`）；`SendDeniedAsync` 写入的 `exec_denied` 审计只有 `code/message/riskLevel/policyDecision`，**没有 `command`/`commandSha256`/`shell`/`cwd`/`requester`**（`:861-879`）。只有通过策略进入确认流程的请求才在 `exec_requested` 记录命令（`:339-367`）。因此「被拒绝的高危/管理员命令」在权威审计中无命令内容与哈希可追溯。
- **复现步骤**：`AdminAllowed=false` 时提交 `Set-Service -Name wuauserv -StartupType Disabled`；检查 `agent-host-*.jsonl` 的 `exec_denied` 记录：无 `command`、无 `commandSha256`。提交非法 `jobId`/超长命令/`BUSY` 同理。
- **根因**：审计写入位置在策略判定之后；`SendDeniedAsync` 签名未接收请求上下文。
- **证据**：`src/P2PRemote.Host/Channel4Server.cs:284-302`、`:861-879`；对照 `:339-367`。
- **影响范围**：Harness 尝试执行的被拒命令（尤其管理员/危险命令）无法事后审计与取证；违反架构 §5.4 事件字段完整性（`command`/`commandSha256`）。
- **修复建议**：所有 `exec_request`（含策略拒绝/Agent 关闭/非法请求）先写 `exec_requested`（含脱敏命令 + `commandSha256` + requester + cwd/shell），再写 `exec_denied`；`SendDeniedAsync` 接收 `ExecRequest`（或至少 fullCommand/sha256）。
- **验证方法**：AgentIT 断言管理员拒绝用例的 Host 审计同时含 `exec_requested`（含 `commandSha256`）与 `exec_denied`，且不落明文口令。

---

### DEF-13【中｜P1】并发审计写同一文件可 `IOException` 并中断会话/作业

- **归属**：客户端开发（`P2PRemote.Host` + `P2PRemote.Agent`）
- **现象**：`HostAuditLog.Write` 以 `FileShare.Read` 打开月度文件追加（`HostAuditLog.cs:154`），锁是**实例级** `_gate`（`:115`）。若按设计为每个会话/连接创建 `HostAuditLog` 实例（构造函数接受外部注入，未强制共享），两个会话同时写同一文件会触发共享冲突 `IOException`；`Write` 未捕获该异常。`Channel4Server.RunAsync` 的 `session_open` 审计写在 `try` 之前（`:99-113` vs `:115`），异常会直接终止会话；其他审计调用在后台任务/分发循环中也可能抛出导致作业失败或会话循环退出。`ControllerAuditSink.Write` 同样是实例锁 + `FileShare.Read`（`ControllerAuditSink.cs:84-92`）。
- **复现步骤**：创建两个 `HostAuditLog` 指向同一目录，两线程循环 `Write` → 出现 `IOException: The process cannot access the file ...`；在 `Channel4Server` 中用两个会话实例共享目录并同时提交作业 → 观察会话/作业异常。磁盘满/权限不足同样使审计异常向上抛出。
- **根因**：缺少进程级单写者/文件锁/重试；审计失败策略未定义（不应静默丢失，也不应让业务异常退出）。
- **证据**：`src/P2PRemote.Host/HostAuditLog.cs:115-160`；`src/P2PRemote.Host/Channel4Server.cs:97-115`、`:386-628`（多处 `_audit.Write` 无 try）；`src/P2PRemote.Agent/ControllerAuditSink.cs:56-93`。
- **影响范围**：多会话并发/多用户/磁盘异常时审计丢失或会话崩溃；与「审计为权威」要求冲突。
- **修复建议**：Host 进程内全局单例 `HostAuditLog`（或静态文件锁 + 重试）；打开文件用 `FileShare.ReadWrite` + 进程内锁；`Write` 失败按明确策略处理（记录到 stderr/事件日志并标记审计降级，不让业务异常退出）；`session_open` 移入 try。
- **验证方法**：并发写测试（多实例/多线程）无异常且行不交错；模拟只读目录断言行为符合约定。

---

### DEF-14【中｜P1】确认提示显示脱敏命令 + 控制字符/换行/ANSI 注入

- **归属**：客户端开发（Host/UI）
- **现象**：
  1. 架构 §5.3 要求确认弹窗展示「完整命令与参数」。`ConsoleHostConfirmPrompt` 展示的是 `AuditRedactor.RedactCommand(request.Command)`（`HostConfirmPrompt.cs:64`），参数也用脱敏函数（`:67`）。用户看不到真实命令（例如 `password=***` 掩盖了关键参数），与「逐条确认是主防线」冲突；审计脱敏与确认展示应分离。
  2. 命令/参数/`reason`/`cwd`/对端设备 ID 未做控制字符净化，直接 `WriteLine`（`:61-74`）。恶意命令可含 `\n`、`\r`、ANSI ESC（`\x1b[2J` 等）在终端伪造提示文本、覆盖行、隐藏真实内容；`ConsoleHostVisibility.OnChanged` 也直接打印含命令摘要的 `summary`（`HostVisibility.cs:165`）。
- **复现步骤**：提交命令 `Write-Output "ok"\n允许执行？输入 y 确认: y` 或带 `\x1b[2J\x1b[H` 的命令；观察控制台提示被换行/清屏/伪造；提交 `echo password=realvalue` 观察提示显示 `password=***` 而用户无法确认实际参数。
- **根因**：展示层复用了审计脱敏函数；未对不可信文本做终端安全转义；后续 WPF UI 也未定义转义策略。
- **证据**：`src/P2PRemote.Host/HostConfirmPrompt.cs:59-88`、`:90-110`；`src/P2PRemote.Host/HostVisibility.cs:151-171`；架构 §5.3。
- **影响范围**：用户可能在误导性提示下批准危险命令；被控端可见性指示被伪造/刷屏；确认 UI 不可信。
- **修复建议**：确认 UI 显示**完整**命令/参数/`cwd`/来源/风险/倒计时，但将 CR/LF/TAB/ESC 等控制字符转义为可见符号（或限制单行并标注）；仅审计使用脱敏文本；WPF 使用只读、禁用富文本的控件；可见性摘要同样转义。
- **验证方法**：WindowsSmoke/单测传入含换行、ANSI、`password=...` 的命令，断言提示中控制字符被转义、完整命令可见（含密码原文）、审计仍脱敏。

---

### DEF-15【中｜P1】`args` 转义错误（`\"`、`$`/`%` 展开、cmd `/s /c` 引号脆弱）

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：`ExecPolicyEngine.BuildFullCommandText` 用 `QuoteArgIfNeeded` 拼接 `command + args`（`ExecPolicyEngine.cs:166-187`），需要引号时用 `"\"" + arg.Replace("\"", "\\\"") + "\""`。`\"` 既不是 PowerShell 转义（PowerShell 用反引号 `` ` ``），也不是 cmd 转义（cmd 用 `""` 或 `^"`）。同时 `$`、`%` 触发了加引号但仍被 PowerShell/cmd 展开：`"$env:SECRET"` 会展开环境变量，`%USERPROFILE%` 在 cmd 展开。`CreateDefaultStartInfo` 把拼接后的整串作为 `-Command` / `/s /c` 的单个 `ArgumentList` 项传入（`CommandExecutor.cs:105-123`）；.NET 对 `ArgumentList` 使用 CRT 风格引号转义，cmd `/s /c` 并不按此解析，含引号的 cmd 命令会被错误处理（如 `cmd /c echo "hi"` 可能输出带反斜杠的引号）。审计记录的是拼接后的 `FullCommandText`，与实际 shell 解释结果可能不一致。
- **复现步骤**（Windows）：
  - PowerShell：`command:"Write-Output"`，`args:["$env:USERNAME"]` → 输出实际用户名而非字面量 `$env:USERNAME`；`args:["a\"b"]` 产生 `a\"b`/语法错误。
  - cmd：`command:"echo \"hi\""` 或 args 含 `"` → 输出含反斜杠或引号被截断；`args:["%USERNAME%"]` 展开。
- **根因**：用错误的引号/转义规则拼接 shell 参数；未按 shell 分别编码；未区分「脚本文本」与「参数数组」。
- **证据**：`src/P2PRemote.Host/ExecPolicyEngine.cs:166-187`；`src/P2PRemote.Host/CommandExecutor.cs:105-123`；`tests/P2PRemote.AgentIT/WindowsSmoke.cs:130,174` 未覆盖含引号/`$`/`%` 的 args。
- **影响范围**：含特殊字符的参数被篡改语义（路径/密码/过滤表达式错误）；参数中的 `$()`/`%VAR%` 可被意外执行/展开，扩大注入面；Harness 难以安全传递参数。
- **修复建议**：
  1. 推荐：`exec_request` 传结构化 `command` + `args` 时，由 Host 用 base64(JSON) 通过 `-EncodedCommand`/环境变量传递参数并构造脚本变量，或改用 `ProcessStartInfo.ArgumentList` 直接启动可执行文件（若 `command` 为程序名）。
  2. 若保留脚本模式：PowerShell 单引号转义 `'`→`''`，cmd 用 `""` 并禁用 `%` 展开（或 `cmd /v:off` + 转义 `%`→`%%`）；不要在双引号内保留 `$`/`%`。
  3. 审计记录最终实际命令行/脚本的哈希与脱敏文本。
- **验证方法**：WindowsSmoke 增加 args 向量（`"`, `'`, `$env:X`, `$(...)`, `%X%`, 反引号, 空格, 空串, 换行），断言输出为字面量且无额外执行；单测覆盖转义函数。

---

### DEF-16【中｜P1】`DispatchNext` 在 `ExecClient` 为空时丢作业；Close/Connect 竞态覆盖 `closed`

- **归属**：客户端开发（`P2PRemote.Agent`）
- **现象**：
  1. `ConnectSessionAsync` 先把 `session.State = "connected"`（`AgentSessionPool.cs:231`），之后才 `new AgentExecClient(...)` 并赋值 `session.ExecClient`（`:241-247`）；`ReconnectLoopAsync` 同样先置 `connected`（`:1085`）后赋值 `ExecClient`（`:1108`）。窗口内并发的 `SubmitExecAsync` 看到 `connected`，把作业入队并调用 `DispatchNext`；`DispatchNext` 出队、置 `CurrentJob = toSend` 后取 `client = session.ExecClient`（仍为 null），`if (toSend is null || client is null) return;`（`:535-538`）→ **作业既已出队又未发送，`CurrentJob` 占位导致后续 `DispatchNext` 也不会再发**；随后的 `DispatchNext`（`:256`）因 `CurrentJob != null` 直接返回，作业永久卡死。
  2. `CloseSessionAsync` 在 `ConnectSessionAsync` 等待连接期间把 `State` 置 `closing`/`closed` 并设 `Closing=true`（`:393-411`, `:468-475`）；但 `ConnectSessionAsync` 成功路径加锁后**不检查 `Closing`**，仍写 `Transport/State="connected"`（`:225-236`），覆盖 `closed` 并泄漏未跟踪的 transport；此外失败路径 `catch` 也无条件写 `State="failed"`（`:271-277`），会把已关闭会话改成 `failed`。
- **复现步骤**：
  1. 在 `ConnectSessionAsync` 的 `:231` 与 `:247` 之间插入延时（或高并发压测 `POST /v1/sessions` 与 `POST /v1/sessions/{id}/exec` 抢窗口），提交命令 → `GET /v1/jobs/{id}` 永远 `queued`，无 `exec_requested` 到 Host；会话仍 `connected`。
  2. 在 `OpenSessionAsync` 等待连接时调用 `DELETE /v1/sessions/{id}` → 连接完成后 `GET` 会话显示 `connected`（而非 `closed`），Host 侧可见性/会话残留。
- **根因**：状态置位早于依赖资源就绪；`DispatchNext` 未处理 `client==null`（应回滚出队/不置 `CurrentJob`）；`ConnectSessionAsync` 缺少 `Closing` 检查；状态机转换非原子。
- **证据**：`src/P2PRemote.Agent/AgentSessionPool.cs:225-256`、`:521-540`、`:1077-1109`、`:387-479`。
- **影响范围**：并发 Harness 或连接瞬间提交命令可永久卡死会话队列；关闭/连接竞态导致状态不一致与 transport 泄漏；测试未覆盖该并发窗口。
- **修复建议**：先构造并赋值 `ExecClient` 再置 `State="connected"`；`DispatchNext` 在 `client==null` 时把作业放回队首并清空 `CurrentJob`；`ConnectSessionAsync` 成功/失败分支均在 `session.Gate` 内检查 `Closing`，已关闭则立即释放 transport 并不改状态；引入显式状态机/转换断言。
- **验证方法**：AgentIT 增加并发/注入延时测试（connect 与 submit、connect 与 close），断言无作业丢失、终态一致、无 transport 泄漏。

---

### DEF-17【中低｜P2】本机 API/WS 加固：无读超时、WS 无限分片、WS 绕过限流、无 Origin、轮换不踢 WS

- **归属**：客户端开发（`P2PRemote.Agent`）
- **现象**：
  1. `ReadRequestAsync` 逐字节读请求头、无超时；`AcceptLoopAsync` 每连接 `Task.Run` 无上限（`AgentApiServer.cs:152-175, 353-455`）。任意本机进程（无需 token）可建立大量连接并挂起，耗尽线程/套接字并占满 listen backlog，导致合法 Harness 无法连接（本机 DoS）。
  2. WS 握手无 `Origin` 校验（`IsValidHostHeader` 只校验 Host，`HandleWebSocketAsync` 未看 Origin）：任意网页可 `new WebSocket("ws://127.0.0.1:47821/v1/events")` 建连（101 在鉴权前返回），无 token 时 5 秒内可发大量 `Continuation` 帧；`continuation` 数组无总大小上限（`AgentApiServer.cs:1174-1196`，单帧 128 KiB，累计无界）→ 内存放大（5 秒内即可分配大量内存；已认证后无限制）。
  3. WS 分支在 `HandleConnectionAsync` 中先于 token/限流返回（`:205-212`），完全绕过 `CheckRateLimit`（`:230, 309-336`）；首帧 `auth` 暴力尝试也无速率限制（token 256 位，实际不可暴力，但属加固缺口）。
  4. `RotateToken()` 只换 `_token`（`:108-113`），已通过头/首帧认证的 WS 连接继续有效，直到断开；泄露的旧 token 建立的 WS 不会随轮换失效。
  5. WS 升级不校验 `Connection: Upgrade` / `Sec-WebSocket-Version: 13` / 方法 GET（`:205-212`），`HandleWebSocketAsync` 不检查 `Sec-WebSocket-Protocol`（无影响）。
- **复现步骤**：本机脚本开 200 个 TCP 连接只发 `GET /v1/health HTTP/1.1\r\n` 不发完头 → 观察合法请求排队/超时；浏览器/脚本开 WS 后发 FIN=0 文本帧 + 连续 continuation → 观察进程内存增长；旋转 token 后旧 WS 仍收到 `job.*` 事件。
- **根因**：自研 HTTP/WS 服务器缺少超时/连接上限/Origin/限流统一入口；WS 认证与 token 轮换未联动连接生命周期。
- **证据**：`src/P2PRemote.Agent/AgentApiServer.cs:108-113, 152-175, 205-212, 230, 283-293, 309-336, 353-455, 1084-1114, 1174-1196`；`src/P2PRemote.Agent/WebSocketProtocol.cs:64-112`。
- **影响范围**：本机任意进程/恶意网页可造成本机 API 不可用或内存压力；轮换 token 后无法立即吊销已有 WS 订阅。
- **修复建议**：为请求头/体读取加超时（如 5s）与并发连接上限；WS 校验 `Origin`（仅允许空或 `http://127.0.0.1:<port>`/`localhost`）或要求首帧鉴权前不接受数据帧；WS 接入限流与累计消息上限（如 256 KiB）；`RotateToken`/`DisableAsync` 关闭现有 WS 或让 WsClient 记录 token 版本并在轮换时校验；要求 GET + `Connection: Upgrade` + `Sec-WebSocket-Version: 13`。
- **验证方法**：AgentIT 增加 slowloris/连接上限/Origin 拒绝/WS 超大分片/轮换后旧 WS 被关闭用例。

---

### DEF-18【中低｜P2】优雅停止无效；分离子进程逃逸 KillTree；KillTree 失败仅日志

- **归属**：客户端开发（Host）
- **现象**：
  1. `RequestGracefulStop` 调 `GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, pid)`（`CommandExecutor.cs:393-414`），但 `CreateDefaultStartInfo` 未设置 `CREATE_NEW_PROCESS_GROUP`，子进程不是进程组 leader，调用通常失败；返回值未检查。实际取消路径总是等 `CancelGraceMs`（默认 3s）后 `Kill(entireProcessTree:true)`。
  2. `Process.Kill(entireProcessTree:true)` 依赖当前父子关系；若命令启动后父 shell 已退出或子进程被 `Start-Process`/`Start-Job`/服务等方式重新挂接，脱离树的进程不会被杀（无 Windows Job Object）。测试只验证同树 `sleep` 子进程。
  3. `KillTree` 捕获所有异常仅 `_log`（`CommandExecutor.cs:416-429`），失败后仍继续 `exitTask.WaitAsync(5s)` 超时、`process.Dispose()`，作业可能报 `cancelled/timeout` 而进程仍存活。
- **复现步骤**：Windows 下提交 `Start-Process powershell -ArgumentList '-NoProfile','-Command','Start-Sleep 60'`，运行后取消/超时/断线 → 检查后台 PowerShell 仍在；或 `cmd /c start /b ping -t 127.0.0.1`。观察取消耗时恒为宽限期（优雅停止无效）。
- **根因**：未创建独立进程组；未使用 Job Object；错误只记录不升级处理。
- **证据**：`src/P2PRemote.Host/CommandExecutor.cs:88-129, 256-289, 393-429`；`README.md:569`（承认 Ctrl+Break best-effort）。
- **影响范围**：取消/超时/断线后仍可能有残留进程；取消响应固定延迟 3s；与 README「进程树无残留」宣称不完全一致（仅同树场景通过）。
- **修复建议**：Windows 用 Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）包裹每个作业进程树，取消/超时/断线时 `TerminateJobObject`；启动时 `CREATE_NEW_PROCESS_GROUP` 并检查 `GenerateConsoleCtrlEvent` 返回值；KillTree 失败时记录审计并在终态中体现（如 `failed`/`cleanupFailed`）。
- **验证方法**：WindowsSmoke 增加 `Start-Process`/`start /b` 脱离场景与 Job 残留检查；断言取消耗时 < 宽限期（优雅成功时）或残留为 0。

---

### DEF-19【中低｜P2】内存/资源无界增长（JobStore、会话表、审计查询、活动作业缓冲）

- **归属**：客户端开发（`P2PRemote.Agent` / `P2PRemote.Host`）
- **现象**：
  1. `JobStore._jobs/_order` 只增不删（`JobStore.cs:97-98, 126-131`）；`AgentSessionPool._sessions/_sessionOrder` 只增不删，`CloseSessionAsync` 不移除（`AgentSessionPool.cs:98-100, 387-479`）；`ListSessions`/`/v1/audit` 随历史无限增长。
  2. `JobStore.EnforceGlobalBufferLocked` 只淘汰终态作业（`JobStore.cs:273-298`），活动作业缓冲不受 8 MiB 全局上限约束（受 Host `MaxOutputBytes` 限制，默认 1 MiB，但可配置/多会话叠加）；`_policyCache` 无上限。
  3. `ControllerAuditSink.Query` 每次请求把所有审计文件读入内存再排序过滤（`ControllerAuditSink.cs:153-197`），90 天日志可达数十万行，单次 `/v1/audit` 可造成显著内存/CPU 峰值；`GET /v1/jobs/{id}/output` 无分页上限。
  4. `HostJobHistory` 512 条有界（`HostJobHistory.cs:31-34`），但 `IdempotencyKey` 未限制长度（Host 侧未校验，消息 ≤64 KiB），极端下可占较多内存。
- **复现步骤**：Harness 循环创建/关闭会话 1000 次或提交 10 万条短作业，观察进程 RSS 持续增长、`GET /v1/sessions` 返回长度不断增大；在 90 天日志目录上反复调用 `/v1/audit` 观察内存峰值。
- **根因**：缺少 TTL/容量淘汰与分页/流式查询。
- **证据**：`src/P2PRemote.Agent/JobStore.cs:97-98, 108-132, 273-298`；`src/P2PRemote.Agent/AgentSessionPool.cs:98-100, 324-330, 387-479`；`src/P2PRemote.Agent/ControllerAuditSink.cs:135-197`；`src/P2PRemote.Host/Channel4Server.cs` / `HostJobHistory.cs:36-53`。
- **影响范围**：常驻控制端长时间运行内存单调增长；`/v1/audit` 可被本机调用打爆内存；多会话大输出可突破全局缓冲预期。
- **修复建议**：为终态会话/作业加 TTL（如 24h）或数量上限并清理；活动作业缓冲纳入全局配额（超限暂停/截断）；`/v1/audit` 按文件流式过滤+游标（基于 `(file,line)` 而非全量 offset）；`/output` 增加 `limit`；Host 校验 `idempotencyKey` 长度（如 ≤256）。
- **验证方法**：压测/单测循环创建关闭后断言字典/文件句柄/内存稳定；`/v1/audit` 在大日志下内存受控。

---

### DEF-20【低中｜P2】审计关联/不可抵赖：sessionId 不一致、缺 commandSha256、误掩码、ACL/无 reconnect

- **归属**：客户端开发（Host + Agent）
- **现象**：
  1. 信道 4 协议消息（`agent_hello/exec_request/exec_*`）**没有 `sessionId` 字段**（`Channel4Protocol.cs:86-247`）；控制端 `sessionId` 为本地生成（`AgentSessionPool.cs:123`），Host `Channel4Server` 的 `sessionId` 由调用方传入（测试为 `ses_host_N`）。双方审计的 `sessionId` 不一致，违反架构 §7.4「关联：jobId ↔ hostAuditId ↔ sessionId ↔ confirmId」，只能靠 `jobId/hostAuditId` 关联。
  2. Controller 审计 `exec_requested` 无 `commandSha256`、无 `args` 内容（仅 `argsCount`）、`confirm_result` 无 `confirmId`（`AgentSessionPool.cs:507-516, 664-665`），无法与 Host 审计的 `commandSha256` 交叉校验。
  3. `ControllerAuditSink.Redact` 以键名包含 `"key"` 判敏感（`ControllerAuditSink.cs:107-111`），把 `idempotencyKey` 误掩码为 `***`；同时 `RedactString` 不做模式脱敏（依赖调用方预脱敏），其他 detail 字符串（如 `reason`/错误消息）未做敏感模式处理。
  4. Host 审计目录 `%ProgramData%\P2PRemote\audit` 未显式设置 ACL（`HostSettings.cs:34-38`、`HostAuditLog.cs:119-125`）；Host 以普通用户运行时创建的文件属该用户，用户可修改/删除；无哈希链/签名，不满足架构 §5.4「系统/管理员写，当前用户可读」「不可抵赖」。
  5. Host 未写 `reconnect` 审计事件（架构 §5.4 列出）；`session_close` 的 `reason` 因先取消 `_sessionCts` 恒为 `"closed"`（`Channel4Server.cs:208-217`）。
- **复现步骤**：检查 Host 与 Controller 审计同一作业的 `sessionId` 不同；搜索 Controller 审计 `idempotencyKey` 为 `***`；用普通用户运行 Host 后尝试编辑 `agent-host-*.jsonl` 成功。
- **根因**：协议未携带会话关联 ID；审计字段设计与脱敏键名规则粗糙；文件权限/防篡改未实现。
- **证据**：`src/P2PRemote.Session/Channel4/Channel4Protocol.cs:122-136`；`src/P2PRemote.Host/Channel4Server.cs:54-80, 208-217`；`src/P2PRemote.Agent/AgentSessionPool.cs:123, 507-516`；`src/P2PRemote.Agent/ControllerAuditSink.cs:95-133`；`src/P2PRemote.Host/HostSettings.cs:34-38`。
- **影响范围**：审计关联困难、交叉取证弱；`idempotencyKey` 审计不可用；审计文件可被本机用户篡改，不可抵赖性弱。
- **修复建议**：`exec_request`/`agent_hello` 增加 `sessionId`（或 Host 生成并回传）；Controller 记录 `commandSha256`/完整 args 摘要/`confirmId`；脱敏按明确键名单（`idempotencyKey` 白名单）并统一模式脱敏；Host 安装/启动时设置审计目录 ACL（SYSTEM/Administrators 写，Users 只读）并加哈希链/只追加文件属性；补 `reconnect` 事件；`session_close` reason 在取消前记录。
- **验证方法**：E2E 作业后比对两端审计 `sessionId` 一致；脱敏单测覆盖 `idempotencyKey` 保留；ACL 检查脚本。

---

### DEF-21【中低｜P2】审计 90 天清理仅构造时执行，无周期清理/容量轮转

- **归属**：客户端开发（Host + Agent）
- **现象**：`HostAuditLog` 与 `ControllerAuditSink` 只在构造函数调用一次 `PruneOldLogs`（`HostAuditLog.cs:119-125`、`ControllerAuditSink.cs:60-66`）；常驻 Host/客户端运行超过 90 天不会清理旧月度文件，也无容量上限轮转。README/架构声称「90 天清理」；WindowsSmoke 的保留期测试是**手动调用** `PruneOldLogs`（`WindowsSmoke.cs:269-276`），未验证自动清理。
- **复现步骤**：创建 `agent-host-202001.jsonl`（mtime -120 天）后启动 Host，清理发生；但保持进程运行并新增一个超过 90 天的文件（或跨 90 天）→ 不清理，直到重启。可用假时钟/长跑模拟。
- **根因**：无定时器/写入时检查；测试绕过自动路径。
- **证据**：`src/P2PRemote.Host/HostAuditLog.cs:119-125, 163-189`；`src/P2PRemote.Agent/ControllerAuditSink.cs:60-66, 232-258`；`tests/P2PRemote.AgentIT/WindowsSmoke.cs:269-276`。
- **影响范围**：长期运行磁盘占用持续增长，违反 90 天保留承诺；无容量保护。
- **修复建议**：启动时 + 每日定时（或写入时按日检查）执行清理；增加单文件/总量上限与轮转；用 `TimeProvider` 注入测试自动清理。
- **验证方法**：单测用假时钟推进 >90 天断言自动删除；长跑集成测试。

---

### DEF-22【中｜P2】服务端可用性：Auth slowloris；Punch register 无速率限制/verifyCache 无清理；heartbeat/connect 未认证覆盖端点

- **归属**：服务器构建师（部分为既有协议问题，非本次引入）
- **现象**：
  1. **Auth 双栈首字节分流无超时**：`net.createServer({pauseOnConnect:true})` 等待 `readable` 才分流（`auth-server.js:612-636`），之前没有读超时；公网 10163 上攻击者可建大量空闲 TCP 连接长期占用 fd/内存，Node 单线程下造成连接耗尽（原 `http.createServer` 的 `headersTimeout` 不覆盖此阶段）。另外 `socket.once('readable')` 若 `read()` 返回 null 且未结束，连接会永久挂起。
  2. **Punch register 无速率限制 + verifyCache 无清理**：仅 `connect` 有限速（`punch-server.js:310-319`）；`register` 对每个新 `device_id|device_secret` 调 Auth `/api/device/verify` 并写入 `verifyCache`（`:192-210`），缓存**永不清理**（清理定时器 `:452-466` 只清 devices/rate maps），且 `authRequest` 无并发上限；攻击者伪造 UDP 包即可放大打 Auth 并撑爆 Punch 内存/fd。
  3. **heartbeat/connect 未认证且用 rinfo 覆盖端点（既有）**：`heartbeat` 仅凭 `device_id` 就更新 `addr/port/lastSeen`（`:276-281`）；`connect` 凭 `device_id` 把 `src.addr/port` 改为 `rinfo`（`:327`）并计算 `same_owner`。知道目标 9 位设备码即可：伪造 `heartbeat` 使设备「在线」并劫持其端点、消耗其 connect 配额、以该设备身份取得含目标真实 IP:port 的签名 offer（虽无法完成 PPE1，但泄露端点并 DoS 对端）；`devices` map 中 `owner` 来自旧记录。E2E 解决了冒充（无身份私钥无法完成握手），未解决端点劫持/信息泄露/DoS。
- **复现步骤**（本地起服务端或线上只读验证）：
  - 起 Auth 后 `nc` 建 500 个 TCP 连接不发数据 → 连接保持，服务内存/fd 增长。
  - 起 Punch 后发送 1000 个 `register{device_id:随机, device_secret:随机}` UDP → `verifyCache.size` 增长、Auth 收到 1000 次 verify；再发 `heartbeat{device_id:某在线设备}` 从另一地址 → 该设备端点被改为攻击者地址，后续 connect 的 `incoming` 中 `peer_ip` 变成攻击者。
- **根因**：缺少连接/读超时与速率限制；缓存无 TTL/容量；Punch 控制面未绑定源地址或凭证。
- **证据**：`server/auth/auth-server.js:607-636`；`server/punch/punch-server.js:54-55, 192-210, 276-281, 284-307, 310-327, 452-466`；基线 `f285d1c` 的 punch-server 已有 heartbeat/connect 无认证逻辑（既有）。
- **影响范围**：公网服务可用性（slowloris、UDP 放大、内存增长）；设备端点被劫持导致连接 DoS 与 IP 暴露；`connect` 配额被冒用。
- **修复建议**：
  1. Auth：首字节阶段加 `socket.setTimeout(3000)` 并销毁超时连接；限制 `maxConnections`；`server.headersTimeout` 生效。
  2. Punch：`register` 按来源 IP/设备限速；`verifyCache` 加 TTL（如 5 分钟）+ 容量上限或改 LRU；限制并发 Auth 回调；`authRequest` 全局并发上限。
  3. `heartbeat`/`connect` 要求携带 `device_secret` 或会话凭证，或至少校验 `rinfo.address/port` 与已注册端点一致（NAT 映射变化时要求重新 register/凭证）；`devices` 记录来源地址；对端点变更写日志/限速。
- **验证方法**：服务端测试增加 slowloris 超时断言、register 限速/缓存上限断言、伪造 heartbeat/connect 被拒断言。

---

### DEF-23【低｜P2】低危集合（逐项）

| 项 | 现象/根因 | 证据 | 建议/验证 |
|---|---|---|---|
| offer 重放/未来过期 | 仅校验 `expires >= now-300s`，无上限/一次性；5 分钟 skew 内旧 offer 可重放；UDP 响应不验源，伪造 `error`/`punch` 可致连接失败 | `PunchClient.cs:306-314, 519-583`；`punch-server.js:48` | 校验 `expires <= now + offerTtl + skew`；记录已用 session；对 punch 响应校验来源或错误消息不直接终止（重试） |
| relay_host 非 IP 静默回退 | E2E 仅检查 `relay_host` 非空，非 IP 时客户端回退默认 relay 而非拒绝 | `PunchClient.cs:240-247, 328-331` | 要求 `IPAddress.TryParse` 成功，否则 `PEER_AUTH_FAILED` |
| X25519 零共享密钥 | 未拒绝全零 shared secret（低阶点） | `X25519.cs:87-88` | 派生后检查非全零并抛错；自测加低阶点向量 |
| PPE1 细节 | `Ppe1Frame.TryParse` 忽略 flags；`Ppe1Session` 密钥未 Dispose 清零；Responder 收到新 ClientHello 会重置 transcript（DoS）；ClientAuth 连发 3 次无 ACK，早期 ARQ 加密包在 ClientAuth 前到达会被 responder 丢弃（弱网可能失败） | `Ppe1.cs:52-76, 282-285, 360-392, 676-698` | 校验 flags=0；Dispose 清零；Responder 首帧后拒绝换 eph；加 ClientAuth 确认或重发兜底 |
| 直接调试链路明文 | `ConnectDirectAsync/AcceptDirectAsync` 不经 PPE1（调试入口） | `ConnectionNegotiator.cs:469-480` | 标注仅测试/编译条件隔离；Agent 禁止使用 |
| allowedDeviceIds 未复核 | 移除设备后已建会话仍可执行命令 | `AgentSessionPool.cs:133, 481-519` | `SubmitExecAsync` 复核 `IsDeviceAllowed` 或关闭会话 |
| AdminMode 重连不重置/不可撤销 | 重连成功未把 `AdminMode` 重置为 `disabled`（Host 新连接已重置）；会话中无法主动关闭管理员模式 | `AgentSessionPool.cs:230, 1077-1091`；`Channel4Server.cs:82, 734-802` | 重连置 disabled；增加 `admin_mode_revoke` 或会话设置入口 |
| AdminMode 请求不检查 AgentEnabled | `OnAdminModeRequestAsync` 未检查 `_settings.AgentEnabled`（exec 仍会被拒，但会弹管理员确认） | `Channel4Server.cs:734-750` | 请求前检查并直接 denied |
| 协议校验宽松 | `Channel4Codec` 缺 `protocolVersion` 默认接受；Host 不校验 `idempotencyKey` 长度；`waitMs` 无上限（int.Max ≈ 24 天）；`PATCH /v1/settings`/token 轮换无审计详情；`GetMeta` 不比对 `meta.cert_sha256` 与固定指纹；`NegotiatorAgentTransport` 在 registrar 为 null 时跳过登记校验；`AuthClient` 共享 `_pinMismatch` 并发误判；`AgentTokenStore.TryLoad` 任何异常静默轮换 token | `Channel4Protocol.cs:306-311`；`Channel4Server.cs:73-95`；`AgentApiServer.cs:564-569, 259-265, 108-113`；`AuthClient.cs:210-237, 182, 480, 547`；`AgentTransport.cs:135-139`；`AgentTokenStore.cs:55-86` | 逐项收紧：必填版本、长度上限、waitMs 上限（如 60s）、设置/轮换审计、meta 指纹核对、registrar 必填、pin 状态按请求隔离、加载失败区分损坏与临时错误 |
| 状态/错误语义小问题 | 离线取消把作业标 `failed/CANCELLED` 而非 `cancelled`；`CancelJobAsync` 用 `lock(job)` 与 `JobStore._gate` 不一致；`ExecExit.ExitCode` 在 cancelled/timeout 仍返回被杀退出码；`GetOutput` 含死代码；`AgentSessionPool` 不排除本机设备码 | `AgentSessionPool.cs:1315-1321, 1233-1237`；`CommandExecutor.cs:247`；`JobStore.cs:263`；`AgentSessionPool.cs:148` | 统一状态语义与锁；cancelled/timeout 置空或明确字段；排除当前设备 |

---

## 4. 风险（既有/设计取舍，非本次新增缺陷或需拍板）

| ID | 风险 | 说明/证据 | 建议 |
|---|---|---|---|
| R-01 | 版本门控 426 可被伪造头绕过 | `X-P2P-Client-Version` 由客户端自报；`P2P_MIN_CLIENT_VERSION` 线上为空（部署报告:47）；`isMinVersionExempt` 豁免 verify/ticket/GET identity（`auth-server.js:293-321`） | 定位为兼容性门控而非安全控制；不要依赖它做鉴权/防旧客户端；文档明确 |
| R-02 | Auth 兼容期明文 HTTP | 线上 `P2P_AUTH_ALLOW_HTTP=1`（部署报告:47）；旧客户端/任意工具可走明文 | 按 D11 保留；用户确认旧客户端退役后关闭；新客户端不降级 |
| R-03 | Punch 既有协议弱点 | heartbeat/connect 无凭证、端点覆盖、verifyCache 无界、register 无限速（DEF-22 已列；基线 `f285d1c` 已存在） | 服务器构建师排期修复；E2E 仅解决冒充 |
| R-04 | 生产 Host runner 与客户端启动编排/UI 未接线 | `Channel4Server`/`AgentApiServer` 仅被测试与 `serve-demo` 使用；README:572 声明 | 接线时同步落 DEF-01/05/09/14 等 |
| R-05 | Session 0/交互桌面差异 | WindowsSmoke 以 `root`、Session 0 运行（README:569），DPAPI 落在 root 配置；无 WPF 弹窗/托盘 | 交互桌面（LaoFei Session）复验；Host 必须在用户会话运行 |
| R-06 | Host 确认/可见性仅控制台 | Session 0 服务无控制台时 `Console.In` 读取失败/EOF → 全部拒绝（fail-safe 但功能不可用）；可见性仅控制台输出 | WPF 确认弹窗 + 托盘/悬浮条（阶段 5） |
| R-07 | PPE1 弱网未验证 | ClientAuth 3 连发无确认、早到加密包被 responder 丢弃；真实丢包/限速链路未测（README:573） | 增加 ClientAuth 确认/重试与弱网模拟测试 |
| R-08 | 同机 frp 回环强制中继偶发超时 | 3 次 live 中 1 次中继数据阶段 20s 超时（README:570），未根因 | 跨网络复测；服务器/客户端联合定位 |
| R-09 | 审计仅本机、用户可写、无服务端汇总 | D14 取舍；Host 审计 ACL/防篡改未实现（DEF-20） | 接受本地存储；补 ACL/哈希链；明确不可抵赖边界 |
| R-10 | 线上测试数据残留 | live_*/e2e_srv_* 账号/设备无删除接口（部署报告:72；README:574） | 按团队清理流程处理 |

---

## 5. 已接受限制与未验证项（对照 README/架构核实）

1. **MVP 仅同账号、无跨账号 Agent、无无人值守、无内置 AI 面板/模型**：代码符合（`OpenSessionAsync` 查同账号、`HostSettings.UnattendedAllowed=>false`、`RequirePerCommandConfirm=>true`、`AgentEnabled/AdminAllowed` 默认 false）。但同账号仅在控制端（DEF-01）。
2. **逐条确认强制、管理员默认关、超时默认拒绝**：代码符合（`ConfirmTimeoutMs=60s`，超时→`CONFIRM_TIMEOUT`；但 Console 阻塞可能不响应超时，DEF-03/14）。
3. **Host 确认/可见性 UI 未实现（WPF 待做）**：README:565 已声明；控制台实现仅用于 MVP/测试。
4. **客户端启动编排未接线**：`/api/meta` 检查、identity 登记退避循环、设置页 API 开关/token/允许设备/审计查看、WPF 接线未做（README:572）；`DeviceIdentityRegistrar`、`AgentTokenStore` 等类已提供。
5. **Windows 交互桌面/WPF 未验证**：winsmoke 在 Session 0/root 完成（README:569）；DPAPI CurrentUser 落在 root 配置；WPF 弹窗/托盘/一键停止未验证。
6. **非 ASCII 输出编码**：README:571 列为未验证风险；本报告将其升级为确定性缺陷 DEF-02（代码主动按 UTF-8 解码 GBK/分块）。
7. **Ctrl+Break 优雅停止 best-effort**：README:569；本报告确认实际为 no-op（DEF-18）。
8. **中继回环偶发超时、Auth 公网瞬时不可达**：README:570 已记录，未根因。
9. **长时/并发压测未做**：README:573；重连仅覆盖终态/unknown 两种、1~2 次退避；PPE1 弱网未验证。
10. **4K60/媒体管线相关未验证项**：与本次 Agent 操作无关，沿用 README 4.x/5 节记录。

---

## 6. 测试有效性评估

| ID | 问题 | 证据 | 影响 |
|---|---|---|---|
| T-01 | AgentIT 默认注入共享 `HostJobHistory`，掩盖生产默认「按连接新建」 | `TestEnv.cs:264-266`；`Channel4Server.cs:77` | DEF-09 被测试通过掩盖；重连用例 (a) 只在共享历史下成立 |
| T-02 | Linux 上用 `/bin/sh -c` 替代 PowerShell/cmd | `TestEnv.cs:88-104` | 不覆盖编码（DEF-02）、args 转义（DEF-15）、PowerShell 策略语义、Ctrl+Break（DEF-18） |
| T-03 | 强制中继测试未断言实际走中继（`relayLog` 变量计算后未使用） | `E2eContractTests.cs:393-396` | 若 mock 配置变化可能假阳性（当前 `directFail:true` 仍能走到中继，但断言不证明） |
| T-04 | 审计分页断言运算符优先级错误 | `AgentIT/Program.cs:739-743` | `&&` 优先于 `||`，条件退化为「ts 不同或 event 不同」，断言偏弱 |
| T-05 | 90 天清理测试手动调用 `PruneOldLogs` | `WindowsSmoke.cs:269-276` | 未验证自动清理（DEF-21） |
| T-06 | WindowsSmoke 只用 ASCII 命令/输出 | `WindowsSmoke.cs:130, 174` | 未覆盖中文/GBK/跨块（DEF-02）、引号/`$`/`%`（DEF-15） |
| T-07 | 缺少针对 P0/P1 的用例 | — | 无：Host 同账号拒绝（DEF-01）、取消竞态（DEF-03）、Bearer 脱敏（DEF-04）、高权限 Host（DEF-05）、策略绕过表（DEF-06）、直连泄漏（DEF-07）、跨会话幂等（DEF-08）、解密失败阈值（DEF-10）、身份轮换（DEF-11）、策略拒绝审计（DEF-12）、并发审计（DEF-13）、确认提示转义（DEF-14）、DispatchNext 竞态（DEF-16） |
| T-08 | SelfTest 篡改测试仅 1 个失败帧 | `CryptoPpe1Tests.cs:169-180` | 未覆盖 >8 连续失败/后续成功帧触发断连（DEF-10）；未测旧 counter 越窗重放、跨 session 重放 |
| T-09 | LiveE2E 未抓包验证密文，未测真实 Punch 篡改/过期/轮换 | `LiveE2eTests.cs:473-489`；`LiveE2eTests.cs:145-169` | 「中继只透传密文」仅靠日志与代码推断；篡改/过期只在 mock 验证；轮换后连接未测（DEF-11） |
| T-10 | 服务端测试质量总体好但缺 DoS 面 | 实测 `node --test server/tests/e2e.test.js` 12/12 PASS；缺 slowloris/register 洪泛/端点劫持用例 | DEF-22 无回归保护；mock 与真实差异：mock Punch 未模拟 `verifyCache` 陈旧、heartbeat/connect 无认证、register 无限速 |

---

## 7. 修复优先级与分工建议

### 客户端开发（Host/Session/Agent）
1. **P0**：DEF-01（Host 同账号校验 + `AcceptWithOfferAsync`）、DEF-02（输出编码/base64/有状态解码）、DEF-03（作业级 CTS + 启动前取消检查）、DEF-04（统一脱敏实现，修 Bearer/顺序/补规则）。
2. **P1**：DEF-05（执行权限模型/令牌上报）、DEF-06（策略规则与规范化 + 单测表）、DEF-07（`ownsInner:true`）、DEF-08（幂等作用域/回执 jobId 改写）、DEF-09（Host 进程级历史单例）、DEF-10（失败阈值/来源过滤）、DEF-12（拒绝也记命令+哈希）、DEF-13（单写者/异常隔离）、DEF-14（确认展示完整命令+转义）、DEF-15（args 安全传递）、DEF-16（ExecClient 就绪后再 connected；DispatchNext 回滚）。
3. **P2**：DEF-17~DEF-21、DEF-23 中客户端项。

### 服务器构建师
1. **P1**：DEF-11（Punch 不缓存/短缓存身份公钥，轮换后 connect 取最新）。
2. **P2**：DEF-22（Auth 首字节超时/连接上限；Punch register 限速、verifyCache TTL/容量、并发限制；heartbeat/connect 认证或源地址绑定）。
3. 文档：明确版本门控（426/Header）非安全边界；`ALLOW_HTTP=1` 关闭条件与时间表。

### 客户端 UI（后续阶段）
- WPF 确认弹窗：完整命令、控制字符转义、默认拒绝/超时拒绝、与管理员确认串行化（避免 DEF-14 + 控制台并发提示问题）。
- 可见性托盘/悬浮条/一键停止（现有 `HostVisibilityTracker.RequestStop` 可复用）；设置页 API 开关/token/允许设备/审计查看。

---

## 8. 附录：本次复现/验证命令与输出摘录

### 8.1 服务端自动化测试（本地快照 `/tmp/p2p-server`，未连线上）

```bash
cd /tmp/p2p-server && node --test server/tests/e2e.test.js
# 结果：tests 12 / pass 12 / fail 0 / duration_ms 4137.88
```

### 8.2 脱敏正则复现（DEF-04）

```bash
node -e '
const kv=/(?<key>\b(?:password|passwd|pwd|token|secret|apikey|api_key|authorization)\b\s*[=:]\s*)(?<value>"[^"]*"|\x27[^\x27]*\x27|\S+)/gi;
const flag=/(?<flag>(?:-Password|--password|-pwd|--token|--secret|--api-key)\s+)(?<value>"[^"]*"|\x27[^\x27]*\x27|\S+)/gi;
const bearer=/(?<prefix>\bBearer\s+)(?<value>[A-Za-z0-9._\-]{8,})/gi;
function red(s){let r=s.replace(kv,(...a)=>a[a.length-1].key+"***");r=r.replace(flag,(...a)=>a[a.length-1].flag+"***");r=r.replace(bearer,(...a)=>a[a.length-1].prefix+"***");return r;}
console.log(red(`curl -H "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig" https://x`));
console.log(red(`cmdkey /add:host /user:u /pass:SuperSecret1`));
'
# 输出：
# curl -H "Authorization: *** eyJhbGciOiJIUzI1NiJ9.payload.sig" https://x   ← token 明文残留
# cmdkey /add:host /user:u /pass:SuperSecret1                              ← 未脱敏
```

### 8.3 策略正则分类复现（DEF-06）

```bash
node /tmp/policy_test.mjs
# 输出摘录：
# normal  | admin?    | New-Item -Path HKLM:\Software\X
# normal  | encoded?  | powershell -e SQBFAFgA
# normal  | encoded?  | powershell -ec SQBFAFgA
# normal  | danger?   | Remove-Item C:\data -r -fo
# normal  | danger?   | ri C:\data -Recurse -Force
# normal  | danger?   | del C:\*.* /s /q
# normal  | danger?   | rd C:\data /s /q
# normal  | danger?   | format.com C: /q
# normal  | admin?    | Stop-Service WinDefend
# normal  | danger?   | Stop-Process -Name lsass -Force
```

### 8.4 关键证据索引（按主题）

| 主题 | 文件:行 |
|---|---|
| 同账号仅在控制端 | `src/P2PRemote.Agent/AgentTransport.cs:178`；`src/P2PRemote.Session/ConnectionNegotiator.cs:266-282`；`src/P2PRemote.Host/Channel4Server.cs:54-80, 260-302` |
| 输出编码 | `src/P2PRemote.Host/CommandExecutor.cs:88-129, 291-316`；`src/P2PRemote.Host/Channel4Server.cs:630-656`；`src/P2PRemote.Agent/JobStore.cs:219-245`；`README.md:571` |
| 取消竞态 | `src/P2PRemote.Host/Channel4Server.cs:323-336, 386-424, 426-504, 659-687` |
| 脱敏 | `src/P2PRemote.Host/HostAuditLog.cs:12-34`；`src/P2PRemote.Agent/AgentSessionPool.cs:1463-1474`；`src/P2PRemote.Host/HostConfirmPrompt.cs:64-67` |
| 执行权限/策略 | `src/P2PRemote.Host/CommandExecutor.cs:70, 88-129`；`src/P2PRemote.Host/ExecPolicyEngine.cs:29-56, 108-143, 166-187` |
| 直连泄漏 | `src/P2PRemote.Session/ConnectionNegotiator.cs:305-311, 386-391`；`src/P2PRemote.Crypto/Ppe1.cs:676-698`；`src/P2PRemote.Transport/ArqConnection.cs:1236-1242` |
| 幂等/历史/重连 | `src/P2PRemote.Host/Channel4Server.cs:77, 262-282`；`src/P2PRemote.Host/HostJobHistory.cs:22-53`；`src/P2PRemote.Agent/AgentSessionPool.cs:492-497, 521-540, 798-941, 1077-1109`；`tests/P2PRemote.AgentIT/TestEnv.cs:264-266` |
| E2E 数据面 | `src/P2PRemote.Crypto/Ppe1.cs:52-76, 282-285, 360-392, 613-656, 676-698`；`src/P2PRemote.Transport/UdpDatagramLink.cs:96-135`；`src/P2PRemote.Session/Relay/RelayDatagramLink.cs:112-126` |
| 服务端 | `server/punch/punch-server.js:54-55, 192-210, 276-307, 310-374, 452-466`；`server/auth/auth-server.js:293-321, 414-455, 607-636`；`E2E_SERVER_DEPLOY_REPORT.md:47` |
| 审计 | `src/P2PRemote.Host/HostAuditLog.cs:115-189`；`src/P2PRemote.Agent/ControllerAuditSink.cs:56-197, 232-258`；`src/P2PRemote.Host/Channel4Server.cs:97-115, 208-217, 861-879` |
| 本机 API/WS | `src/P2PRemote.Agent/AgentApiServer.cs:108-113, 152-175, 205-212, 283-336, 353-455, 563-569, 1084-1114, 1174-1196`；`src/P2PRemote.Agent/WebSocketProtocol.cs:64-112` |
| 测试 | `tests/P2PRemote.AgentIT/Program.cs:739-743, 972-1043`；`tests/P2PRemote.AgentIT/TestEnv.cs:88-104, 221, 264-266`；`tests/P2PRemote.AgentIT/WindowsSmoke.cs:130, 174, 269-276`；`tests/P2PRemote.ProtocolIT/E2eContractTests.cs:393-396`；`tests/P2PRemote.SelfTest/CryptoPpe1Tests.cs:169-180`；`tests/P2PRemote.ProtocolIT/LiveE2eTests.cs:473-489` |

---

**声明**：本报告仅做缺陷排查与根因定位，未修改仓库业务代码，未对线上服务/账号/配置做任何变更；所有客户端结论基于 `1cb1fc4` 快照静态审计（本沙箱无 dotnet，未重跑客户端测试），服务端测试在本地快照实际运行通过。
