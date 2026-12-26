# P2PRemote「Agent 操作」MVP 回归复验报告（第 2 轮）

- **报告日期**：2026-12-26（UTC 10:55–11:15）
- **测试角色**：测试工程师（独立复验，不采信开发自测结论）
- **上一轮报告**：`test-reports/agent-operation-mvp/AGENT_OPERATION_MVP_ACCEPTANCE_REPORT.md`（结论：不通过）
- **本轮被测对象**
  - 客户端：`feat/agent-operation-client` @ `b055133`（已合并 `origin/main` `2f7d1f8`；含 `AgentHostRunner`/`AgentControllerRunner`/`P2PRemote.AgentCli`/`FullChainTests`、NEW-01~06 修复）
  - 服务端：`feat/e2e-server` @ `88d0c90`（代码修复 `99564eb`：Auth 异步 scrypt/saveDb/audit）
  - UI 设计：`design/agent-operation-ui` @ `a1b6005`（仅设计，WPF 未实现）
- **测试约束**：只测试、未改业务代码；未重启/未改配置线上服务；Windows 实机（`8.163.29.60:32322`）仅拷贝 Linux 发布产物运行，未在主机编译、未重启、未改永久显示设置；未对主机压测（仅 10 并发登录轻量探测）。

---

## 1. 两个结论

> **① 核心 Agent 操作功能（外部 Harness）：通过（限定范围内）**
>
> **② 作为可发布产品：不通过（暂不建议发布）**

### ① 核心功能结论：通过（限定边界）

外部 Harness 通过本机 API 驱动控制端 → 真实 Punch 签名 offer + PPE1 加密会话 + ARQ → 信道 4 → 被控端逐条本机确认（危险/管理员两步二次确认）→ 执行 → 流式输出 → 双端审计，该链路已用**生产代码**跑通：

- **Linux 进程内全链路（FullChainTests）**：直连 + 强制中继（服务端为进程内 MockPunch/MockRelay）**12/12 PASS**（每场景 6 项：Host 登记就绪、Controller 启动、Harness 执行、PPE1 加密、Host 确认路径、双端审计）。
- **Windows 真实公网两实例直连**（同机双实例经公网 Punch 47.114.87.165:3478 / Auth 8.163.29.60:10163）：`AgentCli host` + `AgentCli controller` + `AgentCli run`，双方 `PPE1 握手成功（直连）`、`sameOwner=True e2e=True path=direct`；危险命令经 **步骤 ① y → 步骤 ② CONFIRM** 两步确认后执行成功（`HARNESS_RESULT PASS state=exited exitCode=0`，输出 `full-chain-ok`）；普通命令单步 `y` 执行成功（`normal-ok`）；双端审计关联一致、无口令/无输出全文；Host 审计目录 ACL 生效（Users 只读）。
- **回归测试全绿**：构建 0 警告 0 错误；SelfTest 34/34、ProtocolIT e2e 33/33、cross-account 28/28、AgentIT 158/158、contracts 36/36、服务端 20/20、winsmoke 20/20；独立 harness 21/21、独立 E2E 8/8、Auth 并发探测 PASS。
- **上一轮阻塞的修复已关闭**：NEW-01~04、NEW-06 独立验证通过；NEW-05 两步确认在控制台/实机落地；DEF-01~04、06、17 原缺口补齐。

**限定边界（不视为已通过）**：
1. **真实公网强制中继全链路本轮未复测**：中继全链路仅由 FullChainTests 的进程内 MockPunch（`directFail`）强制中继 + MockRelay 验证（6/6）；真实公网中继本轮未跑（历史 `ProtocolIT live` 中继曾通过但有偶发 20s 超时记录）。
2. **DEF-05 仍为部分修复**：Session 0 下普通命令降级为「仅移除特权」受限令牌（`roleAdmin=True`），交互桌面与标准用户 Host 未验证；生产必须按建议以标准用户运行 Host。
3. **DEF-20 哈希链/防篡改未实现**（仍降级）；逻辑 session 关联与 Windows ACL 已补齐并实测。
4. **DEF-06 静态规则仍非完备安全边界**（设计上以逐条确认为主防线）；本轮已覆盖 PowerShell `-EncodedCommand` 全部合法前缀缩写。
5. 真实弱网/长稳/多会话并发未验证；Windows 交互桌面 WPF 未验证。

### ② 产品发布结论：不通过（暂不建议发布）

阻塞项（详见 §9）：
1. **WPF Agent UI 未实现**：`src/P2PRemote.App/Views` 仅 Devices/Login/Main/Remote/Settings/Shell，无 Agent 设置页、会话页、确认弹窗、可见性指示器/托盘、审计查看器（grep Agent 相关 UI 命中 0）；当前仅控制台 `ConsoleHostConfirmPrompt`/`ConsoleHostVisibility` 与 CLI。
2. **`HARNESS_APPROVAL_REQUIRED` 首次接入授权门控未实现**：`src/` 无任何实现；仅 Bearer token 门控。
3. **DEF-05 权限降级限制**：Session 0/服务部署形态下 `roleAdmin=True`；需标准用户运行 Host 的部署约束未产品化（无安装器/启动约束/UI 提示），交互桌面未验证。
4. **真实公网强制中继全链路未复测**，且中继存在历史偶发超时未根因。
5. **服务端可用性风险**：Auth/Relay 与 GPU/构建/桌面工作负载共置同一 Windows 主机（上一轮 18:31–18:34 无响应主因）；异步化只消除了代码层阻塞放大器，主机级资源饥饿风险仍在。
6. **DEF-20 审计不可抵赖仍降级**：无哈希链/防篡改，本机管理员仍可修改审计文件。
7. 线上测试数据残留（无删除接口）：本轮新增 `r2_8b2a7c8f` 账号及设备 `310430097`/`853426237`，另有历次 `live_*`/`chainreal_*`/`e2e_srv_*` 等。

---

## 2. 测试环境

| 项目 | 值 |
|---|---|
| Linux 构建/测试机 | Debian 13（内核 6.18.5），.NET SDK 10.0.100，Node v22.23.4；工作区 `/workspace/P2PRemote-6gvpfihd`（`feat/agent-operation-client` @ `b055133`） |
| Windows GPU 实机 | `8.163.29.60:32322`（SSH `root`，Session 0），Windows NT 10.0.26300.0，.NET SDK 10.0.405，运行时 10.0.16；Node 22 可用；未编译、未重启、未改显示设置 |
| 线上 Auth/Relay | `8.163.29.60`：Auth `auth-server.js` SHA-256 `2805d18c…47fe2`（= `99564eb`），PID 15144（18:45:29 启动）；Relay PID 16420（13:28:17 启动，未重启）；`P2P-AuthServer`/`P2P-RelayServer` Running |
| 线上 Punch | `47.114.87.165`：`punch-server.js` SHA-256 `a91d4840…ccdd3`（= `3ac6e8c`，未变），PID 5084；`P2P_PUNCH_BIND_SOURCE=1` 保持启用；watchdog `udp3478=True nodeProcs=1 task=Running` |
| 网络 | Linux 沙箱出网经 `127.0.0.1:18080` HTTP CONNECT 代理；Windows 实机直连公网 UDP/TCP |

---

## 3. 构建与全套测试（独立重跑）

| 测试 | 结果 | 期望/核对 | 日志（`test-reports/agent-operation-mvp-r2/logs/`） |
|---|---|---|---|
| `dotnet build P2PRemote.sln -c Release`（含 WPF App 交叉编译） | ✅ 0 警告 0 错误（21.5s） | — | `build.log` |
| SelfTest | ✅ **34/34 PASS** | 34 | `selftest.log` |
| ProtocolIT `e2e` | ✅ **33/33 PASS**（`E2E_CONTRACT_RESULT PASS`） | 33 | `protocolit-e2e.log` |
| ProtocolIT `cross-account` | ✅ **28/28 PASS**（`CROSS_ACCOUNT_RESULT PASS`） | 28 | `protocolit-cross-account.log` |
| AgentIT | ✅ **158/158 PASS**（含 FullChainTests 12 项、NEW-01~05、DEF 回归） | 158 | `agentit.log` |
| contracts（Node） | ✅ **36/36 PASS**（`CONTRACTS_RESULT PASS`） | 36 | `contracts.log` |
| 服务端 `node --test server/tests/e2e.test.js`（`88d0c90` 快照） | ✅ **20/20 PASS**（含「并发 scrypt 不阻塞 /api/meta」「并发注册异步 saveDb 持久化」） | 20 | `server-tests.log` |
| Windows `AgentIT winsmoke`（单实例，仅拷贝产物） | ✅ **20/20 PASS** | 20 | `winsmoke-r2.log` |
| 独立 C# harness（NEW-01~05 / 脱敏 / 策略 / WS 轮换限流） | ✅ **21/21 PASS** | — | `independent-harness-r2.log`、`scripts/independent-harness-r2-Program.cs` |
| 独立 E2E（serve-demo + 两步确认 + NEW-01） | ✅ **8/8 PASS** | — | `e2e-serve-demo-r2.log`、`scripts/e2e-serve-demo-r2.mjs` |
| Auth 异步化并发探测（10 并发错误密码登录 + /api/meta 延迟） | ✅ **PASS**（详见 §6） | — | `auth-concurrency-r2.log`、`scripts/auth-concurrency-r2.py` |

> 说明：SelfTest 34 项包含合并 main 后的剪贴板/文件传输/端口映射/LAN/显示控制/输入注入等既有功能回归，均通过。

---

## 4. 真实全链路验证

### 4.1 FullChainTests（Linux，生产代码 + 进程内协议桩）

AgentIT 日志 12/12 PASS（`fullchain-direct-*` / `fullchain-relay-*` 各 6 项）：

| 场景 | 验证项 | 结果 |
|---|---|---|
| 直连（`MockPunch` 正常打洞） | host-ready-registered / controller-started / harness-exec / ppe1-encrypted / host-confirm-path / audit-both-sides | 6/6 PASS；`out=full-chain-ok\nfull-token=hostchainsecret`；`hostPpe1=True controllerPpe1=True relayUsed=False`；Host 审计含 `scope=logical`、`sessionId=ses_c777a56709d6`、无口令/输出全文 |
| 强制中继（`MockPunch directFail:true` + `MockRelay`） | 同上 6 项 | 6/6 PASS；`relayUsed=True`；`sid=ses_481c860f8070` |

- 使用生产 `AgentHostRunner` / `AgentControllerRunner` / `NegotiatorAgentTransport` / `Channel4Server` / `ConsoleHostConfirmPrompt` / `HostAuditLog` / `ControllerAuditSink`。
- **中继为 mock 服务端**（进程内 MockPunch/MockRelay），非真实公网中继；真实公网强制中继本轮未复测。
- 注：Linux 上 FullChainTests 命令为 `printf 'full-%s\n' chain-ok ...`（普通风险，单步 `y`）；Windows 上该用例命令含 `' + '` 会被判 `dangerous` 需 `y+CONFIRM`，故 Windows 未直接跑该测试，而以 §4.2 真实两实例覆盖两步确认。

### 4.2 Windows 公网两实例直连（真实 Auth/Punch/PPE1/ARQ）

- 方式：Linux 交叉发布 `P2PRemote.AgentCli`（win-x64 框架依赖，1.3MB tar.gz，MD5 `2af21be1…9f1b4` 与本地一致）→ SCP 至 `C:\tmp` → 解压；**未在 8.163.29.60 编译**；未重启、未改显示设置。
- 账号：独立注册新测试账号 `r2_8b2a7c8f`，创建两台同账号设备：被控端 `310430097`、控制端 `853426237`（身份由 CLI 自动登记到 Auth）。
- 进程：`AgentCli host`（被控端，控制台确认，stdin 预置 `y / CONFIRM / y`）+ `AgentCli controller`（控制端，`--allowed 310430097`，本机 API `127.0.0.1:47831`，DPAPI 保护 token）+ `AgentCli run`（模拟 Harness）。
- 结果（`logs/windows-fullchain-r2.log`）：
  - 作业 1（危险命令 `Write-Output ('full-'+'chain-ok') token=hostchainsecret`，命中 `' + '` 规则 → `dangerous`）：Host 日志显示 `步骤 ①/②` → 输入 `y` → `步骤 ②/②` → 输入 `CONFIRM` → 执行中；`HARNESS_RESULT PASS state=exited exitCode=0`，输出含 `full-chain-ok`；`RUN1_OK=True`。
  - 作业 2（普通命令 `Write-Output 'normal-ok'`）：单步 `y` → `HARNESS_RESULT PASS state=exited exitCode=0`，输出 `normal-ok`；`RUN2_OK=True`。
  - 加密/选路：Host/Controller 日志均 `PPE1 握手成功（直连）`；Host 会话行 `sameOwner=True e2e=True path=direct ppe1=True`；`LOG_HOST ppe1=True pathDirect=True sameOwner=True e2e=True dangerous=True confirmWord=True`；UTF-8 复核 `HOSTLOG_UTF8 step1=True step2=True confirm=True ppe1Direct=True twoStepPrompt=True`。
  - 审计：`AUDIT_HOST logicalOpen=True execFinished=True sidMatch=True closeLogical=True hasSecret=False hasOutput=False`；`AUDIT_CTRL sidMatch=True hasSecret=False hasOutput=False`（`sid=ses_ecd1d232fbd4`）。
  - ACL：`icacls host-audit` → `BUILTIN\Users:(OI)(CI)(R)`、`DESKTOP-DTQG6M1\root:(OI)(CI)(F)`、`BUILTIN\Administrators:(OI)(CI)(F)`、`NT AUTHORITY\SYSTEM:(OI)(CI)(F)`。
  - 清理：`LEFTOVER_PROCS=0`，临时目录/凭据文件/脚本已删除（Windows 与本地 `/tmp/r2-account.json`）。
- 限制：同机双实例经公网映射（`observed=39.186.45.20:*`），非跨 NAT 双机；未测跨网络弱网；Host 以 `root` Session 0 运行，日志再次出现「完整受限令牌启动失败（会话 ACL 限制），已降级为仅移除特权的受限令牌重试」（DEF-05 限制）。

### 4.3 真实公网强制中继

- **本轮未复测**（按任务说明）；中继全链路仅 §4.1 的 mock 验证通过。真实公网中继的历史偶发 20s 超时（上一轮 README/验收记录）仍为未根因风险。

---

## 5. 重点修复项验证

| 项 | 状态 | 独立验证证据 |
|---|---|---|
| **危险命令/管理员命令两步确认（NEW-05，K4）** | ✅ 已修复 | 代码：`HostConfirmPrompt.cs:93-145`（risk=dangerous/admin 两步；第一步 `y/yes`；第二步必须 `CONFIRM`（忽略大小写）；`b/back` 返回上一步；同 CTS 倒计时不重置；其他输入/EOF 拒绝；普通命令仍单步；管理员模式请求单步）。独立 harness 9 项 PASS（`y+CONFIRM` 允许、大小写、错误词拒绝、第一步 n 拒绝且无第二步、EOF 拒绝、b 返回后允许、admin 同样两步、admin-request 单步、普通命令 `CONFIRM` 不生效）；独立 E2E 8/8（步骤① n、y+错误词、y+b+y+CONFIRM 允许并输出 `DANGER+OK`）；AgentIT `new05-*` 2 项；Windows 实机两步确认日志见 §4.2 |
| **NEW-01 取消后遗留 ReadLine 吞输入** | ✅ 已修复 | 独立 harness `BlockingLineReader`：A 取消→TimedOut；取消后迟到 `y` 被丢弃；B 单次 `y` → Allowed；C `n` → Rejected。独立 E2E：取消等待确认后下一普通命令单次 `y` 即执行（`after-cancel-ok`）。AgentIT `new01-*` PASS |
| **NEW-02 `-EncodedCommand` 前缀缩写绕过** | ✅ 已修复 | 代码 `ExecPolicyEngine.cs:30-38` 覆盖全部唯一前缀 `e/ec/en/enc/enco/encod/encode/encoded/encodedc/.../encodedcommand`。独立 harness 33 组策略向量 0 失配（含 `-e/-ec/-en/-enc/-enco/-encod/-encode/-encoded/-encodedc/-encodedcommand` 的 dangerous 与 admin 解码分级、`-ep bypass -encoded`）。Windows 实测：真实 PowerShell 接受 `-encoded <b64>`（执行成功）；`-encoded=`/`-encoded:` 为无效 PowerShell 语法（策略正则对 `=`/`:` 宽匹配无害）。AgentIT `new02-*` PASS |
| **NEW-03 token 轮换不踢 WS / WS 限流** | ✅ 已修复 | 独立 harness：轮换后旧 WS 收到 4001 关闭且未收到后续 `job.finished`；旧 token HTTP 401、新 token 200；WS 升级按 token 限流（RateLimit=2 时第 3 次 429）。AgentIT `new03-*` 2 项 PASS |
| **NEW-04 脱敏残余** | ✅ 已修复 | 独立 harness 19 类样本 0 泄漏（含 `mysql -u root -pMyPassword123`、`curl -u/--user user:pass`、`Authorization: Digest ... response=...`、Bearer/Basic/cmdkey/`-p` 空格/`--token=`/`$env:*TOKEN`/ConvertTo-SecureString 等）；`-path`/`-Process` 反例不误伤；`idempotencyKey` 不误掩码。AgentIT `new04-*` PASS |
| **NEW-06 取消早退残留临时 .cmd** | ✅ 已修复（代码审阅） | `CommandExecutor.cs` `RunAttemptAsync` 将工作目录校验与 `sessionCt.IsCancellationRequested` 检查移到创建临时 `.cmd` 之前（原 885-908 区域），取消早退不再生成 `.cmd`；未单独做 Windows 文件残留注入复现 |
| **DEF-05 权限模型** | ⚠️ **仍部分修复（明确降级）** | winsmoke：`hostElevated=True capElevated=True restricted=True privilegesStripped=True roleAdminFirst=True roleAdminFallback=True (Session=0)`；Windows 全链路 Host 日志出现完整受限令牌失败（会话 ACL）→ 仅移除特权回退；生产需标准用户运行 Host；交互桌面（LaoFei Session 8）/标准用户未验证；无 WPF 权限提示 |
| **DEF-20 审计关联/不可抵赖** | ✅ 逻辑/ACL 已修复；⚠️ 哈希链仍降级 | 逻辑 session：Host 首个携带控制器逻辑 sessionId 的 `exec_request` 补写 `session_open(scope=logical, connectionSessionId)`，关闭写逻辑/连接两 scope `session_close`；AgentIT `def20-host-logical-session-open-close` PASS；Windows 全链路 `logicalOpen=True sidMatch=True closeLogical=True`。ACL：`HostAuditLog.ApplyWindowsAcl` 用 `icacls` 关闭继承并授权 SYSTEM/Administrators/当前用户 F、Users R；Windows 实测 ACL 输出符合。**未实现**哈希链/防篡改（代码检索 0 命中），本机管理员仍可改审计文件 |

---

## 6. Auth 异步化验证（不压测主机）

- **部署一致性**：线上 `C:\p2p-relay\auth-server.js` SHA-256 `2805d18c4c3b3e3c979e6f41daf7bb2d27f1f6334e1625716710f9c431f47fe2` 与分支 `99564eb` 一致；Auth PID 15144（18:45:29 启动，仅 Auth 重启）；Relay PID 16420、Punch PID 5084 未变；`frp-watchdog.log` 19:05/19:07/19:09 连续 `authHttps=True publicHttps=True failCount=0`（无巡检缺口）。
- **代码/测试**：`scryptHash` 改为 `crypto.scrypt` 异步、`saveDb` 异步串行队列 + 原子写、`audit` 异步串行队列；本地服务端测试 **20/20**（含「并发 scrypt 不阻塞 /api/meta」「并发注册写入持久化」）。
- **独立线上探测**（`logs/auth-concurrency-r2.log`，经代理，绝对 RTT 约 400–700ms）：
  - 注册 200（410ms）、登录 200（658ms）、创建 2 设备 200。
  - `/api/meta` 基线 5 次：`698/383/568/359/711ms`（max 711ms）。
  - 10 个并发错误密码登录：全部 **401**，总耗时 1941ms，单请求最长 1935ms；期间 `/api/meta` 4 次探测：`470/656/605/392ms`（max **656ms**，不高于基线峰值，无停顿/无 5xx）。
  - 并发后立即正确登录 200（442ms）、设备列表 200（2 台）。
  - 结论：未复现事件循环阻塞/停顿；异步化生效。
- **剩余风险**：主机共置（Auth/Relay 与 GPU/桌面/构建工作负载同机）仍是主要可用性风险；异步 scrypt 仍占 libuv 线程/CPU，恶意大量登录可拖慢认证（不阻塞事件循环）；审计异步队列在崩溃/磁盘故障时可能丢尾部；登录/注册仍无请求限速。

---

## 7. WPF Agent UI 与 HARNESS_APPROVAL_REQUIRED（明确不算上线能力）

- **WPF Agent UI 未实现**：`src/P2PRemote.App/Views` 仅 `DevicesView/LoginView/MainWindow/RemoteWindow/SettingsView/ShellView`；对 `Agent 接入|Agent 会话|Harness|AgentApi|AgentSettings|HostConfirm` 检索命中 **0**；无 Agent 设置页/会话页/确认弹窗/指示器托盘/审计查看器；确认与可见性仍为控制台实现（`ConsoleHostConfirmPrompt`/`ConsoleHostVisibility`）。设计稿 `design/AGENT_OPERATION_UI.md` 覆盖 9 场景 29 状态（上轮已核对），可作为后续落地基线，但**不能算已上线能力**。
- **`HARNESS_APPROVAL_REQUIRED` 未实现**：`src/` 无任何实现；维持 Bearer token 门控（拒绝/轮换审计）；README §7 已明确降级。

---

## 8. 服务端只读核查

- 部署文件哈希：Auth `2805d18c…47fe2`（=`99564eb`）；Relay `4a342278…cda2`（与 `3ac6e8c` 一致，未变）；Punch `a91d4840…ccdd3`（与 `3ac6e8c` 一致，未变）。
- 进程/任务：`P2P-AuthServer`/`P2P-RelayServer`/`P2P-PunchServer` Running；Auth PID 15144、Relay PID 16420、Punch PID 5084；`frpmgr` 未触碰。
- `GET https://8.163.29.60:10163/api/meta` 200（286ms）：`protocol=2, min_client_version=null, e2e_min_client_version=0.3.0, e2e/device_identity/ticket/password=true, cert_sha256=08a92066…c392c9c`（与客户端 pin 一致）。
- 426 只读探针：`POST /api/device/identity`（版本 0.1.0 + 合法公钥占位、无效凭证）→ **426 `E2E_CLIENT_VERSION_REQUIRED`**（`e2e_min_client_version=0.3.0`）；Auth 审计记 `client_version_rejected`（11:10:32Z）。
- Punch：`start-punch.bat` 仍含 `P2P_PUNCH_BIND_SOURCE=1` 与证书指纹；`punch.log` 观察无异常；watchdog 19:07/19:09 `udp3478=True nodeProcs=1 task=Running`。
- 本轮未对线上 Punch 做来源伪造/攻击探针（只读要求）；来源绑定行为由分支测试（20/20 中 DEF-22 项）与部署配置支撑。

---

## 9. 剩余阻塞与风险

| 编号 | 级别 | 归属 | 说明 | 证据 |
|---|---|---|---|---|
| BLK-01 | 阻塞（产品） | 客户端 UI | WPF Agent 设置/会话/确认/可见性/审计 UI 未实现；仅控制台 + CLI | `src/P2PRemote.App/Views`、grep 0 命中、README §6.3/§7 |
| BLK-02 | 阻塞（产品） | 客户端 | `HARNESS_APPROVAL_REQUIRED` 首次接入授权门控未实现（仅 Bearer token） | `src/` 无实现；README §7 |
| BLK-03 | 阻塞（产品/安全） | 客户端/部署 | DEF-05：Session 0/管理员 Host 降级令牌仍 `roleAdmin=True`；生产须标准用户运行 Host，无安装/启动约束与 UI 提示；交互桌面/标准用户未验证 | `logs/winsmoke-r2.log`、`logs/windows-fullchain-r2.log` |
| BLK-04 | 阻塞（验证） | 客户端/服务端 | 真实公网强制中继全链路本轮未复测（仅 mock 6/6）；中继历史偶发 20s 超时未根因 | `logs/agentit.log`、上轮记录 |
| BLK-05 | 阻塞（发布风险） | 运维/服务端 | Auth/Relay 与 GPU/桌面/构建工作负载共置；异步化仅消除代码层阻塞，主机级资源饥饿风险仍在 | server README §8.4；本轮 watchdog/探测 |
| RSK-01 | 风险 | 客户端 | DEF-20 审计哈希链/防篡改未实现（ACL 已生效，本机管理员仍可改文件） | `HostAuditLog.cs` 无哈希链；Windows ACL 实测 |
| RSK-02 | 风险 | 服务端 | 异步 scrypt 仍占 libuv 线程/CPU；审计异步队列崩溃/磁盘故障可能丢尾部；登录/注册无限速；Punch 日志无轮转 | server README §8.4 |
| RSK-03 | 风险 | 测试数据 | 线上残留测试账号/设备（本轮新增 `r2_8b2a7c8f` + `310430097`/`853426237`；另有 `chainreal_*`/`live_*`/`e2e_srv_*`），无删除接口 | Auth 审计日志；README §6.3 |
| RSK-04 | 风险 | 客户端/测试 | 真实弱网/长稳/多会话并发未测；PPE1 弱网重传仅单测；Windows 仅 Session 0 控制台 | README §6.3；本轮范围 |
| RSK-05 | 风险 | 客户端测试 | FullChainTests 在 Windows 直接跑会因命令含 `' + '`（dangerous）需 `y+CONFIRM` 而失败（Linux 单 y）；非产品缺陷，但测试跨平台一致性不足 | `FullChainTests.cs:189-205` |

---

## 10. 发布建议与复测准入

- **核心功能**：可作为「外部 Harness/CLI 内部验证版本」交付；真实公网直连全链路已通。
- **正式产品发布**：**暂不通过**。需完成：
  1. 落地 WPF Agent UI（设置 › Agent 接入、会话页、确认弹窗含两步二次确认/管理员请求/超时、可见性指示器/托盘/一键停止、双端审计查看器）；
  2. 实现 `HARNESS_APPROVAL_REQUIRED` 门控（按设计 §5.6 语义：本地授权记录 + 403 + 审计，或挂起 ≤20s）；
  3. DEF-05：以标准用户运行 Host 的部署/安装约束或完整过滤令牌在交互桌面验证；WPF 展示当前权限；
  4. 复测真实公网强制中继全链路并根因历史 20s 超时；
  5. 服务端去共置或明确运维约束（禁止在 Auth/Relay 主机编译/重负载），观察异步化后稳定性；
  6. DEF-20 哈希链/防篡改评估与实现；清理线上测试账号/设备；
  7. 补齐弱网/长稳/交互桌面验证。
- **复测准入**：上述 1~4 完成并提供实机/公网证据；全套测试重跑通过；独立复验两实例公网直连 + 中继 + 两步确认 + 审计/ACL 复跑通过。

---

## 11. 证据索引

- 报告与产物目录：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-mvp-r2/`
  - 日志：`logs/build.log`、`selftest.log`、`protocolit-e2e.log`、`protocolit-cross-account.log`、`agentit.log`、`contracts.log`、`server-tests.log`、`winsmoke-r2.log`、`independent-harness-r2.log`、`e2e-serve-demo-r2.log`、`auth-concurrency-r2.log`、`windows-fullchain-r2.log`、`windows-encoded-prefix-check.log`、`server-auth-readonly.log`、`server-punch-readonly-r2.log`
  - 脚本：`scripts/independent-harness-r2-Program.cs`、`scripts/independent-harness-r2.csproj`、`scripts/e2e-serve-demo-r2.mjs`、`scripts/auth-concurrency-r2.py`、`scripts/win-fullchain-r2.ps1`、`scripts/win-run-fullchain-r2.ps1`、`scripts/win-encoded-check.ps1`
- 关键代码位置（`b055133`）：
  - `src/P2PRemote.Host/AgentHostRunner.cs`、`src/P2PRemote.Agent/AgentControllerRunner.cs`、`src/P2PRemote.AgentCli/Program.cs`
  - `src/P2PRemote.Host/HostConfirmPrompt.cs:45-301`（两步确认 + 单读线程）
  - `src/P2PRemote.Host/ExecPolicyEngine.cs:29-58`（编码命令前缀缩写）
  - `src/P2PRemote.Host/Channel4Server.cs:149-150, 353-420, 521-522`（逻辑 session）
  - `src/P2PRemote.Host/HostAuditLog.cs:273-332`（Windows ACL）
  - `src/P2PRemote.Host/CommandExecutor.cs`（NEW-06 取消检查提前）
  - `src/P2PRemote.Session/Security/SensitiveDataRedactor.cs:20-82`（NEW-04）
  - `src/P2PRemote.Agent/AgentApiServer.cs:109-114, 1182-1190, 1389`（WS 轮换/限流）
  - `tests/P2PRemote.AgentIT/FullChainTests.cs`、`tests/P2PRemote.AgentIT/DefectRegressionTests.cs`
- 服务端（`88d0c90`）：`server/auth/auth-server.js`（异步 scrypt/saveDb/audit）、`server/tests/e2e.test.js`（20 项）、`server/README.md` §8.4、`E2E_SERVER_DEPLOY_REPORT.md` §7
- 上一轮报告与证据：`test-reports/agent-operation-mvp/`；共享路径 `/home/trae/p2premote-agent-operation/test-report/`

---

*本报告结论基于 2026-12-26 第 2 轮独立重跑、独立脚本与 Windows 实机/公网实测；未修改业务代码，未重启/修改线上配置；测试账号/设备残留已记录。*
