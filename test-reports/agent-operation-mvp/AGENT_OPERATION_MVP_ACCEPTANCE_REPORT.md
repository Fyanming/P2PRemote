# P2PRemote「Agent 操作」MVP 独立测试与回归验收报告

- **报告日期**：2026-12-26
- **测试角色**：测试工程师（独立验证，不采信开发自测结论）
- **被测对象**
  - 架构文档：`/home/trae/p2premote-agent-operation/AGENT_OPERATION_ARCH.md`（v2）
  - 缺陷报告：`/home/trae/p2premote-agent-operation/defect-report/AGENT_OPERATION_DEFECT_REPORT.md`
  - 客户端：`feat/agent-operation-client` @ `f5f3e48`（修复提交，父 `1cb1fc4`）
  - 服务端：`feat/e2e-server` @ `3ac6e8c`（已部署；`P2P_PUNCH_BIND_SOURCE=1`）
  - UI 设计：`design/agent-operation-ui` @ `a1b6005`（仅设计稿 + 原型，WPF 未实现）
- **测试约束**：只测试、未修改业务代码；未重启/未改配置线上服务；Windows 实机未重启、未改永久显示设置。

---

## 1. 验收结论

> **结论：不通过（暂不建议发布）**

**判定依据（按验收范围）**

| 验收项 | 结果 | 说明 |
|---|---|---|
| 独立构建 + 全套测试 | ✅ 通过 | Release 构建 0 警告 0 错误；SelfTest 18/18、ProtocolIT e2e 33/33、cross-account 28/28、AgentIT 138/138、contracts 36/36、服务端 18/18、live（Windows 实网）29/29、winsmoke 20/20 均通过 |
| P0（DEF-01~04）回归 | ✅ 原报告向量全部关闭 | DEF-01/02/03/04 报告所述复现路径均已修复并验证；DEF-03 修复引入新控制台确认缺陷（NEW-01），DEF-04 仍有 3 类未列出的低危形式（NEW-04） |
| 关键 P1 回归 | ⚠️ 部分通过 | DEF-05、DEF-06、DEF-17、DEF-20 为**部分修复**；其余 DEF-07~10、12~16、18~19、21 已修复；DEF-23 客户端项基本修复，残留调试入口隔离问题 |
| 端到端全链路（Harness/API → **加密会话** → Host 确认 → 输出 → 审计） | ❌ **未通过** | 生产 Host runner/启动编排**未接线**（README §6.3 已声明）：`AgentApiServer`/`Channel4Server` 仅被测试与 `serve-demo` 使用。独立 E2E 只能分别验证「API→回环 Host（明文 ARQ，非 PPE1）」与「真实 Punch→PPE1→ARQ 加密链路」，**无法用生产代码串成一条真实加密全链路** |
| 危险命令两步确认 | ❌ **未实现** | 仅 UI 设计稿 K4 定义；客户端控制台确认仅为单步 y/n（`HostConfirmPrompt.cs`），无两步二次确认 |
| 管理员四道门 | ✅ 逻辑通过 | 控制端开关 403、Host `AdminAllowed` 拒绝、会话级 `admin_mode` 本机确认/不持久、管理员命令仍逐条确认；均为 AgentIT 回环验证，无 WPF 界面 |
| Windows 实机 | ✅ 通过（Session 0 限制） | winsmoke 20/20 PASS；DEF-05 在 Session 0 下退化为「仅移除特权」令牌（`roleAdmin=True`），交互桌面未验证 |
| 服务端只读核查 | ✅ 通过（附风险） | 已部署文件哈希与 `3ac6e8c` 一致；`P2P_PUNCH_BIND_SOURCE=1` 已生效；观察期间 Auth 出现约 2~3 分钟本机/公网同时无响应后自恢复（未重启未改配置） |
| UI 设计稿核对 | ✅ 设计覆盖完整 / ❌ 未上线 | 设计稿覆盖 9 场景 29 状态与 6 类异常；WPF 未实现（被测客户端分支不含 `P2PRemote.App`），不能算已上线能力 |

**结论**：客户端协议/库层对缺陷报告所列 P0/P1 的修复质量总体较高，原报告 P0 复现路径已全部关闭；但作为「Agent 操作 MVP」**整体不通过**：真实加密全链路未接线、危险命令两步确认未实现、新发现 2 项 P1 级缺陷（取消后确认输入被吞、`-encoded` 缩写绕过策略分级），且多项 P1 仅部分修复。需回退实现环节，见 §11。

---

## 2. 测试环境

| 项目 | 值 |
|---|---|
| Linux 构建/测试机 | Debian 13（内核 6.18.5），.NET SDK 10.0.100（`/home/trae/dotnet`），Node v22.23.4；工作区 `/workspace/P2PRemote-6gvpfihd`（`feat/agent-operation-client` @ `f5f3e48`） |
| Windows GPU 实机 | `8.163.29.60:32322`（SSH `root`，Session 0），Windows NT 10.0.26300.0，.NET SDK 10.0.405，运行时 10.0.16；AMD Ryzen 7 8845H；未重启、未改显示设置 |
| 线上 Auth/Relay | `8.163.29.60`（SSH `:22266`），Auth TCP 10163→8080、Relay UDP 63187→3479，`P2P-AuthServer` PID 4240（启动 17:30:26）、`P2P-RelayServer` PID 16420（启动 13:28:17） |
| 线上 Punch | `47.114.87.165`（SSH `:22`），UDP 3478，`P2P-PunchServer` PID 5084（启动 17:36:29），`P2P_PUNCH_BIND_SOURCE=1` |
| 网络约束 | Linux 沙箱 UDP 出网受限（公网 live 全量在沙箱内失败，改在 Windows 实机执行）；SSH/SCP 经 `127.0.0.1:18080` HTTP CONNECT 代理 |
| 服务端代码快照 | `git archive origin/feat/e2e-server`（`3ac6e8c`）解包至 `/tmp/p2p-server-3ac6e8c` 仅本地运行测试，未连线上 |

---

## 3. 独立构建与全套测试结果

所有命令均独立重跑，未使用开发留存产物；日志见 `test-reports/agent-operation-mvp/logs/`。

| 测试 | 命令 | 结果 | 日志 |
|---|---|---|---|
| 构建 | `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误（17.4s） | `logs/build.log` |
| SelfTest | `dotnet run --project tests/P2PRemote.SelfTest -c Release --no-build` | ✅ 18/18 PASS | `logs/selftest.log` |
| ProtocolIT `e2e` | `dotnet run --project tests/P2PRemote.ProtocolIT -c Release --no-build -- e2e` | ✅ 33/33 PASS（`E2E_CONTRACT_RESULT PASS`） | `logs/protocolit-e2e.log` |
| ProtocolIT `cross-account` | `... -- cross-account` | ✅ 28/28 PASS（`CROSS_ACCOUNT_RESULT PASS`；注：README 写 30/30，实际输出 28 个检查项） | `logs/protocolit-cross-account.log` |
| AgentIT | `dotnet run --project tests/P2PRemote.AgentIT -c Release --no-build` | ✅ 138/138 PASS（`AGENTIT_RESULT PASS (138/138)`） | `logs/agentit.log` |
| 契约夹具 | `node tests/contracts/verify-contracts.mjs` | ✅ 36/36 PASS（`CONTRACTS_RESULT PASS`） | `logs/contracts.log` |
| ProtocolIT `live --auth-only`（沙箱） | `... -- live --auth-only` | ✅ 16/16 PASS（生产 Auth HTTPS 指纹、HTTP 双栈、identity 登记/轮换、426 等） | `logs/protocolit-live-auth-only.log` |
| ProtocolIT `live` 全量（沙箱） | `... -- live --timeout 180` | ❌ 16/17：`live-main-flow` 等待 Punch registered 超时（**沙箱 UDP 出网受限，环境限制**） | `logs/protocolit-live.log` |
| ProtocolIT `live` 全量（Windows 实机） | `P2PRemote.ProtocolIT.exe live --timeout 180` | ✅ 29/29 PASS（同账号直连 PPE1、跨账号票据+PPE1、强制中继 PPE1；首次因 Auth 瞬时无响应失败，重试通过） | `logs/protocolit-live-windows.log`（失败）、`logs/protocolit-live-windows-retry.log`（29/29） |
| AgentIT `winsmoke`（Windows 实机） | `P2PRemote.AgentIT.exe winsmoke` | ✅ 20/20 PASS（`WINSMOKE_RESULT PASS (20/20)`） | `logs/winsmoke.log` |
| 服务端自动化（`3ac6e8c` 快照） | `node --test server/tests/e2e.test.js` | ✅ 18/18 PASS（含 DEF-11、DEF-22、DEF-23） | `logs/server-tests.log` |
| 独立 C# 回归 harness（本报告新增） | 直接引用构建产物调用 `SensitiveDataRedactor`/`ExecPolicyEngine`/`CommandTextBuilder`/`Utf8TextUtil`/`HostJobHistory`/`AgentApiServer` | ⚠️ 73 PASS / 7 FAIL（7 项均为**残余缺陷发现**，见 §9） | `logs/independent-harness.log`、`scripts/independent-harness-Program.cs` |
| 独立 E2E（serve-demo + Harness CLI/WS/curl） | `node scripts/e2e-serve-demo-drive.mjs` | ✅ 37/37 PASS | `logs/e2e-serve-demo.log`、`scripts/e2e-serve-demo-drive.mjs` |

> 说明：`serve-demo` 的被控端传输为 `LoopbackHostTransport`（本机回环 ARQ，**不经 PPE1 加密**），策略/确认/执行器/审计为真实实现；真实加密链路由 ProtocolIT live 单独验证。两者不能合并宣称「真实加密全链路 E2E 通过」。

---

## 4. 缺陷回归逐条状态

状态定义：**已修复**（原报告复现路径关闭且有独立证据）/ **部分修复**（主要向量关闭但仍有明确缺口）/ **未修复**。

### 4.1 P0（DEF-01~04）

| ID | 状态 | 验证证据（独立） | 备注 |
|---|---|---|---|
| DEF-01 被控端同账号校验 | ✅ 已修复 | `ConnectionNegotiator.AcceptWithOfferAsync` 返回已验证 offer（`ConnectionNegotiator.cs:275-292`）；`Channel4Server` 构造强制 `sameOwner/e2e`，拒绝会话并拒绝所有 `exec_request` 且写 `session_open(accepted=false)`/`exec_denied` 审计（`Channel4Server.cs:150-190, 216-247, 459-467`）；`AgentTransport.cs:174-205`；AgentIT `def01-*` 3 项 PASS；独立 E2E：API 跨账号 403 `CROSS_ACCOUNT_NOT_ALLOWED`、本机设备 403 `DEVICE_NOT_ALLOWED`；Host 直连 `sameOwner=false` 拒绝（AgentIT） | 生产 Host runner 未接线，真实 Punch offer → Host 的调用方接入尚不存在（见 §5） |
| DEF-02 输出编码 | ✅ 已修复 | Host 有状态 UTF-8 流式编码 + 二进制/非 UTF-8 分块 `base64`；PowerShell `-EncodedCommand` + UTF-8 前缀、cmd `chcp 65001` UTF-8 批处理（`CommandExecutor.cs:89-171, 885-895`）；Controller `JobStore` 按 encoding 计长/截断；AgentIT `def02-*` 3 项 PASS；**Windows 实机** winsmoke：PS 中文 5000 汉字无 U+FFFD、cmd 中文、二进制 base64 往返 PASS | 原报告「确定性损坏」已关闭 |
| DEF-03 取消竞态 | ✅ 已修复（原路径）+ ⚠️ 新问题 | 作业注册即创建 `JobCts` 并链接会话取消；确认/执行 CTS 链接它；启动前再次检查（`Channel4Server.cs:517-572, 623-759`；`CommandExecutor.cs:182-221, 904-908`）；AgentIT `def03-cancel-during-waiting-confirm-fast`（3ms）、`def03-accepted-then-cancel-never-starts-process` PASS；独立 E2E 等待确认取消 37ms `cancelled` | 修复引入控制台确认遗留阻塞 `ReadLine`（**NEW-01，P1**，见 §9） |
| DEF-04 审计/提示脱敏 | ✅ 已修复（原向量）+ ⚠️ 残余低危 | 统一 `SensitiveDataRedactor`（Host/Controller 共用）；原报告 Bearer/Basic/Authorization/cmdkey `/pass:`/`-Password`/`-p`(空格)/`--token`/`--secret`/`ConvertTo-SecureString`/`$env:*TOKEN` 全部无泄漏（SelfTest 11 组、AgentIT、独立 harness 17/20 组）；`idempotencyKey` 不误掩码；独立 E2E 控制端/Host 审计均不含 `topsecret123` | 残余：`curl -u user:pass`、`mysql -pSecret`（紧贴）、`Authorization: Digest ... response=...` 未脱敏（**NEW-04，P2**） |

### 4.2 关键 P1（客户端归属）

| ID | 状态 | 验证证据 | 说明 |
|---|---|---|---|
| DEF-05 执行权限模型 | ⚠️ **部分修复（明确降级）** | `HostPrivilege` 检测提权；`agent_hello.capabilities.elevated/restrictedToken`；Windows 原生启动器 `CreateRestrictedToken` 降权；winsmoke：`hostElevated=True capElevated=True restricted=True privilegesStripped=True roleAdminFirst=True roleAdminFallback=True (Session=0)` | Session 0 下完整过滤令牌启动失败（0xC0000142）回退「仅移除特权」令牌，Administrators 组仍可见（`ROLE=True`）；仅剥离 `SeDebugPrivilege`/`SeTakeOwnershipPrivilege` 等；交互桌面（LaoFei Session 8）与标准用户 Host 未验证；无 WPF 权限提示 |
| DEF-06 危险/管理员命令识别 | ⚠️ **部分修复** | 原报告全部绕过向量已覆盖：AgentIT 22 条 + 独立 harness 37 条策略用例（别名/参数变体/`-File`/`.ps1`/管道/字符串拼接/编码命令解码/注册表/服务/ACL/计划任务/`format.com` 等）PASS | **残余绕过（NEW-02，P1）**：PowerShell 合法前缀缩写 `-encoded`/`-enco`/`-encod` 未识别。真实 Windows 实测 `powershell -encoded <b64>`、`-enco`、`-encod` 均执行成功（exit 0，输出 `ABBREV_OK`），但独立 harness 判定 `ClassifyRisk` = `normal`（`powershell -encoded <b64 of Set-Service...>` 也判 `normal`），可绕过 `admin` 分类与 `ADMIN_REQUIRED` 门控（仍需普通确认） |
| DEF-07 直连链路泄漏 | ✅ 已修复 | 直连/中继均 `EncryptedDatagramLink(ownsInner:true)`（`ConnectionNegotiator.cs:318,400`）；`DisposeAsync` 释放底层并清零会话密钥（`Ppe1.cs:741-763`）；SelfTest「PPE1 flags/连续失败阈值/链路所有权释放」PASS（`TrackingLink.Disposed=True, DisposeCount=1`） | — |
| DEF-08 跨会话幂等重放 | ✅ 已修复 | `HostJobHistory` 按 `(sessionId,idempotencyKey)` 作用域（`HostJobHistory.cs:43-67`）；命中回放重写 `jobId`（`Channel4Server.cs:469-482, 576-621`）；Controller 忽略未知 jobId；AgentIT `def08-*` 2 项 PASS（`exitB_job=job_B`、`exitC_host` 独立、`starts=2`） | — |
| DEF-09 HostJobHistory 默认新建 | ✅ 已修复 | `Channel4Server` 构造函数要求显式传入 `history`（无默认 `new`）；`HostJobHistory.Shared` 进程级单例；AgentIT `def08-09-history-session-scoped-and-shared` + 重连用例 PASS | 生产 runner 尚未使用 `Shared`（未接线） |
| DEF-10 解密失败阈值/来源过滤 | ✅ 已修复 | 连续 8 次失败关闭链路（`Ppe1.cs:726-739`）；重放丢弃上限；`Ppe1Frame.TryParse` 校验 `flags=0`（`Ppe1.cs:64`）；Ppe1 拒绝 X25519 全零共享密钥（`:285, :427`）；Responder 拒绝更换 eph（`:395`）；`UdpDatagramLink.FilterByRemoteEndPoint`（默认 true，`UdpDatagramLink.cs:70,109`）；SelfTest 阈值/UDP 来源过滤 PASS | — |
| DEF-12 策略拒绝未记命令 | ✅ 已修复 | `DenyWithAuditAsync`/`SendDeniedAsync` 同时写 `exec_requested` + `exec_denied`，含 `command`（脱敏）/`commandSha256`/`cwd`/`shell`/`requester`（`Channel4Server.cs:1185-1239`）；AgentIT `def12` PASS；独立 E2E：管理员拒绝 Host 审计含 `Stop-Service wuauserv`、`commandSha256`、`riskLevel=admin` | — |
| DEF-13 并发审计写冲突 | ✅ 已修复 | `HostAuditLog` 按文件全路径静态互斥 + 5 次重试 + 异常计数不抛出（`HostAuditLog.cs:59,102-165`）；`ControllerAuditSink` 同类；AgentIT `def13` 20×20 并发 400+400 行全部合法 JSON、未降级 | — |
| DEF-14 确认提示展示与注入 | ✅ 已修复（展示层） | `TerminalSanitizer` 转义 CR/LF/TAB/ESC/NUL；`ConsoleHostConfirmPrompt` 展示**完整命令/args/cwd/reason（不脱敏）**并转义控制字符（`HostConfirmPrompt.cs:60-93`）；`exec_waiting_confirm.summary` 同样转义（`ExecPolicyEngine.cs:246-263`）；AgentIT `def14` PASS；独立 harness sanitizer PASS | **危险命令「两步二次确认」未实现**（仅设计稿 K4）：客户端为单步 y/n，见 **NEW-05** |
| DEF-15 args 转义 | ✅ 已修复 | `CommandTextBuilder`（PS `'`→`''`、cmd `"`→`""` 且 `%`→`%%`）+ PS `-EncodedCommand`/cmd UTF-8 `.cmd`；SelfTest + 独立 harness 断言通过；**真实 Windows 实测**：PS 输出 `a'b`、`$env:USERNAME`、`"q"`、`a b`、空串均为字面量；cmd `echo "%%USERNAME%%"` 输出字面 `"%USERNAME%"`（`logs/windows-args-check.log`） | — |
| DEF-16 DispatchNext/Close 竞态 | ✅ 已修复 | 先构造并赋值 `ExecClient` 再置 `connected`（`AgentSessionPool.cs:225-256`）；`DispatchNext` 在 `ExecClient==null` 时不从队列取出（`:582-606`）；`Close`/`Connect` 竞态保持 `closed`；AgentIT `def16-close-during-connect-stays-closed` PASS | — |
| DEF-17 本机 API/WS 加固 | ⚠️ **部分修复** | 已修：Origin 403、Transfer-Encoding 400、非 JSON Content-Type 400、请求体 ≤64KiB、15s 读取超时、WS 连接上限 32→429、单帧/续帧 64KiB、慢消费 1013、安全响应头、token 轮换/清除审计（不记值）；AgentIT `def17-*` 6 项 PASS | **未修**：① `RotateToken()` 仅换 token，不关闭既有 WS（独立 harness：旧 token WS 在轮换后仍收到 `job.finished`，HTTP 旧 token 已 401）；② WS 升级分支仍在 token 校验/`CheckRateLimit` 之前返回（`AgentApiServer.cs:230-237`），仅靠连接上限，未接入请求限流；README §7 标「✅ 已修复」不准确（**NEW-03，P2**） |
| DEF-18 优雅停止/进程树 | ✅ 已修复 | Windows Job Object（`KILL_ON_JOB_CLOSE`）+ `CREATE_NEW_PROCESS_GROUP` + 检查 `GenerateConsoleCtrlEvent` 返回值（`CommandExecutor.cs:611-800, 931, 1102`）；Linux `/proc` 后代清理；`cleanupFailed` 入审计；AgentIT `def18` PASS；**winsmoke**：取消 `Start-Process` 启动的 PowerShell 子进程 `elapsed=530ms leftover=0 childPid=37208 childAlive=False` | 低危残留：`RunAttemptAsync` 取消早退路径（`CommandExecutor.cs:904`）不删除已写入的临时 `.cmd` 文件（**NEW-06，P2**） |
| DEF-19 资源无界增长 | ✅ 已修复 | `waitMs` 0..60000、`idempotencyKey` ≤256、args ≤64 且 ≤4096、cwd ≤1024、命令 ≤16KiB；`JobStore` 最多 2048 作业；已关闭会话保留 64；限流桶 >512 清理；策略缓存清理；AgentIT `def19/23` PASS | 长时压测未做 |
| DEF-20 审计关联/不可抵赖 | ⚠️ **部分修复（两处降级）** | Controller 审计补 `commandSha256`/`args`/`confirmId`，`idempotencyKey` 不误掩码；Host 作业级事件使用控制器逻辑 `sessionId`（独立 E2E：`exec_requested.sessionId == ses_xxx`）；补 `reconnect` 审计与 token 轮换审计；AgentIT `def20` PASS | **未做**：Host `session_open/close` 仍为连接级 sessionId（独立 E2E Host 审计：`ses_host_1`/`ses_host_2`，与控制器 `ses_xxx` 不一致）；Windows 审计目录 ACL 未设置（`HostAuditLog.TouchDirectory` 仅对 Unix chmod，`:236-264`）；无哈希链/防篡改 |
| DEF-21 审计 90 天清理 | ✅ 已修复 | 构造时 + 每日写入触发自动清理；单文件 64MiB 轮转；可注入 `TimeProvider`；AgentIT `def21` 主机/控制端均 PASS | — |
| DEF-23 客户端低危项 | ✅ 大部分已修复 / ⚠️ 少量残余 | 已修并验证：offer 未来过期上界/relay_host 非 IP/session 重放（ProtocolIT e2e）；X25519 零密钥/PPE1 flags/Dispose 清零/Responder 拒换 eph/ClientAuth 后台补发；移除允许设备关闭会话并 403（AgentIT + 独立 E2E）；AdminMode 重连重置（`:1192`）、admin 请求检查 `AgentEnabled`（`Channel4Server.cs:1070`）；`protocolVersion` 必填、`idempotencyKey` 长度、`waitMs` 上限、settings/轮换审计、`/api/meta` cert_sha256 核对（`AuthClient.cs:311-314`）、registrar 必填、AuthClient pin 串行化（`_sendGate`）、token 文件损坏 fail-closed、离线取消 `cancelled`、cancelled/timeout 不返回被杀退出码、排除本机设备 | 残余：`ConnectDirectAsync/AcceptDirectAsync` 明文调试入口仍在生产程序集（仅注释说明，无编译隔离/Agent 禁用断言，Agent 路径未调用）；其余极低危项未逐一复核 |

### 4.3 服务端归属（只读核查 + 本地快照测试）

| ID | 状态 | 证据 |
|---|---|---|
| DEF-11 Punch 身份公钥缓存 | ✅ 已修复（已部署） | 部署 `punch-server.js` SHA-256 `a91d4840…ccdd3` 与 `3ac6e8c` 一致；服务端测试 18/18（含「轮换后 connect 立即使用新公钥」）；live 实网 identity rotate/restore + 签名 offer 验签 PASS |
| DEF-22 服务端可用性 | ✅ 已修复（代码/测试/配置），⚠️ 线上仍观察到瞬时不可用 | Auth：首字节/请求头/请求体超时、最大连接 1024；Punch：register 按 IP/设备限速、`verifyCache` TTL+容量、Auth 回调并发上限、来源绑定 `P2P_PUNCH_BIND_SOURCE=1`（已写入 `C:\p2p-punch\start-punch.bat` 并生效于 PID 5084）；服务端测试 18/18；**观察**：18:31–18:34 期间 Auth 本机与公网同时无响应约 2~3 分钟，随后自恢复（见 §7） |
| DEF-23 服务端项 | ✅ 已修复 | 服务端测试 18/18（含 `RELAY_PUBLIC_HOST` 非 IP 启动告警、offer 过期上界等）；ProtocolIT e2e 33/33（含 `FarFutureExpiry`、`BadRelayHost`、`session-replay`） |

---

## 5. 端到端验收矩阵

独立 E2E 使用 `serve-demo`（真实 `AgentApiServer` + `AgentSessionPool` + `JobStore` + `ControllerAuditSink` + `Channel4Server` + `ExecPolicyEngine` + `SystemProcessExecutor` + `HostAuditLog`；传输为回环 ARQ）由 Node 脚本驱动 HTTP/WS/Harness CLI，并直接核对 Host/Controller 审计 JSONL。日志：`logs/e2e-serve-demo.log`（37/37 PASS）。

| 验收点 | 结果 | 证据 / 说明 |
|---|---|---|
| Harness CLI 端到端（允许） | ✅ PASS | `harness-cli-e2e-allow`：`HARNESS_RESULT PASS state=exited exitCode=0`，输出 `harness-e2e-ok`；经 WS 收到 `job.waiting_confirm` → 本机确认 → 输出 → `job.finished` |
| 本机 API 允许 + 流式输出 | ✅ PASS | `allow-job-finished`、`allow-output-stdout-stderr`（stdout/stderr 分离，`encoding=utf-8`）；`allow-job-confirm-allowed`（confirmId/result/hostAuditId） |
| 本机拒绝 | ✅ PASS | `reject-user-rejected`：`job.denied USER_REJECTED`；Host 审计 `confirm_result=rejected` |
| 危险命令 | ⚠️ 分级+单步确认通过；两步未实现 | `dangerous-requires-confirm-and-flagged`：`riskLevel=dangerous`、仍需本机确认、拒绝后 `USER_REJECTED`；**无两步二次确认**（NEW-05） |
| 管理员四道门 | ✅ 逻辑通过 | 独立 E2E：控制端 `POST admin-request` → 403 `ADMIN_REQUEST_DISABLED`；Host `AdminAllowed=false` → `ADMIN_REQUIRED` 且不弹确认（`promptCount` 不变）；AgentIT：`admin-mode-enabled-session-scoped`、`admin-mode-not-persisted-across-sessions`、`admin-command-after-enable-still-confirmed`、`admin-request-host-not-allowed-403`、`settings-patch-readonly-rejected-allowAdminRequest` PASS；重连重置 `AdminMode=disabled`（代码 `:1192`） |
| 取消（等待确认） | ✅ PASS | 独立 E2E：`cancel-during-waiting-confirm-fast`，HTTP 202，`state=cancelled`，37ms；AgentIT 3ms |
| 取消（运行中）/进程树 | ✅ PASS | AgentIT `exec-cancel-running-job`（527ms）、`def18-cancel-kills-process-tree`（父子均亡）；winsmoke `windows-cancel-kills-process-tree`（`Start-Process` 子进程 `leftover=0`） |
| 确认超时 | ✅ PASS | AgentIT `exec-confirm-timeout` → `job.denied CONFIRM_TIMEOUT`（独立 E2E 默认 60s，未等待） |
| 执行超时 | ✅ PASS | AgentIT `exec-timeout-kills-job`（325ms）；winsmoke `windows-timeout-kills`（454ms） |
| 断线重连 / job unknown | ✅ PASS（回环） | AgentIT `reconnect-reconciles-terminal-and-no-rerun`、`reconnect-unknown-status-not-rerun`（`state=unknown err=JOB_STATUS_UNKNOWN`，不重跑）、`ch4-job-status-unknown`；真实公网重连未测 |
| token 轮换 | ⚠️ 部分通过 | AgentIT `api-token-rotation`（旧 401/新 200）、`def20-token-rotation-audited-without-value`；独立 harness：旧 token HTTP 401 PASS；**旧 WS 未被踢** FAIL（NEW-03） |
| 426 版本门控 | ✅ PASS | ProtocolIT e2e：`version-gate-hard-min-426`、`version-gate-identity-426-e2e-required`、`identity-registrar-426-stops-retry`；生产只读探针：`POST /api/device/identity`（`X-P2P-Client-Version: 0.1.0`）→ 426 `E2E_CLIENT_VERSION_REQUIRED`（`e2e_min_client_version=0.3.0`），0.3.0 → 401 设备凭证无效；Auth 审计记 `client_version_rejected`（`logs/` 终端输出，见 §7） |
| 跨账号拒绝 | ✅ PASS | 独立 E2E：允许列表放入 444444444 后 `POST /v1/sessions` → 403 `CROSS_ACCOUNT_NOT_ALLOWED`；AgentIT Host `sameOwner=false` 拒绝并审计；ProtocolIT live 跨账号票据路径正常（普通远控），Punch 下发 `same_owner=false`；`NegotiatorAgentTransport` 无密码/非 same_owner → `CROSS_ACCOUNT_NOT_ALLOWED`（代码 `AgentTransport.cs:146-149,178-181`） |
| 非 E2E 拒绝 | ✅ PASS | ProtocolIT e2e：`punch-reject-legacy-e2e-unavailable`、`negotiator-fail-closed-legacy-peer`、`identity-registrar-meta-e2e-false-fail-closed`；AgentIT `def01-api-non-e2e-session-rejected-502`（`PEER_E2E_UNAVAILABLE`） |
| 同账号强制 | ✅ PASS | live Windows：`live-ppe1-same-account-auto`（`same_owner=true`、`e2e=true`、PPE1 直连）；Host 仅 `sameOwner=true` 放行（AgentIT `def01`） |
| 加密会话（真实 Punch→PPE1→ARQ） | ✅ PASS | live Windows 29/29：同账号直连 PPE1、跨账号票据+PPE1、强制中继 PPE1（`logs/protocolit-live-windows-retry.log`）；中继仅透传密文（协议层） |
| 审计（双端） | ✅ PASS | 独立 E2E：Controller `/v1/audit` 含 `exec_requested/confirm_result/exec_finished`，无明文口令/输出；Host JSONL 含 `session_open/exec_requested/confirm_shown/confirm_result/exec_started/exec_finished/exec_denied/session_close`、`commandSha256`、`confirmId`、`sessionId`，`password=***`，无输出全文 |
| **全链路：Harness→API→加密会话→Host 确认→输出→审计** | ❌ **未通过（未接线）** | 生产 Host runner 与客户端启动编排未实现（README §6.3、缺陷报告 R-04）；`serve-demo` 为回环 ARQ 非 PPE1；真实 PPE1 链路未接 `Channel4Server`。需实现后用真实双机/公网跑通整链 |

---

## 6. Windows 实机验证（`8.163.29.60:32322`）

- 运行方式：Linux 交叉发布 `AgentIT` win-x64 框架依赖版（532,746 字节，MD5 `EAC6B43B…EA97` 与本地一致）→ SCP 至 `C:\tmp` → 解压 → `P2PRemote.AgentIT.exe winsmoke`。未重启、未改显示设置。
- 环境：`WINSMOKE_ENV os=Microsoft Windows NT 10.0.26300.0 user=root session=0 dotnet=10.0.16 defaultAudit=C:\ProgramData\P2PRemote\audit`。
- 结果：**20/20 PASS**（`logs/winsmoke.log`）：
  - DPAPI 设备身份/API token（重载/轮换/清除、文件无明文）
  - 控制台确认默认拒绝（n/空/EOF/admin 默认均拒绝）
  - 会话建立、可见性指示器
  - 权限降级：`hostElevated=True capElevated=True restricted=True privilegesStripped=True roleAdminFirst=True roleAdminFallback=True (Session=0)`；日志出现「完整受限令牌启动失败（会话 ACL 限制），已降级为仅移除特权的受限令牌重试」
  - PowerShell/cmd 流式输出与退出码（0/7）、PS 中文 5000 汉字 UTF-8、cmd 中文、二进制 base64
  - 本机拒绝 `USER_REJECTED`、管理员策略 `ADMIN_REQUIRED`（不弹确认）
  - 取消 `Start-Process` 子进程树：`elapsed=530ms leftover=0 childPid=37208 childAlive=False`
  - 超时强杀 454ms、输出截断 1024B、审计字段/脱敏/不落输出全文、90 天清理
  - Harness CLI（真实 PowerShell）通过、会话关闭可见性清除
- 额外实机验证（`logs/windows-args-check.log`）：DEF-15 参数转义在真实 PowerShell/cmd 下均为字面量；`powershell -encoded/-enco/-encod/-enc` 均被真实 PowerShell 接受并执行（证明 NEW-02 可利用）。
- **限制与未覆盖**：
  - 以 `root` + **Session 0** 运行，非交互桌面；无 WPF 弹窗/托盘/一键停止视觉验收；DPAPI 落在 `root` 配置而非交互用户 LaoFei（Session 8）。
  - Session 0 服务窗口站 ACL 下完整过滤令牌失败（0xC0000142），降级令牌仍保留 Administrators 组（`roleAdmin=True`），仅剥离部分特权 → DEF-05 不能视为完整修复。
  - 未在交互桌面（Session 8）或标准用户令牌下复验 DEF-05/DEF-14/可见性。

---

## 7. 服务端只读核查（未重启、未改配置）

### 7.1 部署一致性（SHA-256）

| 文件 | 线上哈希 | `3ac6e8c` 分支哈希 | 一致 |
|---|---|---|---|
| `C:\p2p-relay\auth-server.js` | `d0f0666a90d2b2d99d1d21b3987d42255315794acea49971c281eae378a7ba25` | 同左 | ✅ |
| `C:\p2p-relay\relay-server.js` | `4a3422782f69dd3b095a4278e35b654a2d29d541364cd904fcfd14e79165cda2` | 同左 | ✅ |
| `C:\p2p-punch\punch-server.js` | `a91d48409b97fea11b49816a790140118ff9c707ba56d2a0de7192d4b96ccdd3` | 同左 | ✅ |

### 7.2 进程/任务/端口

- Auth：`P2P-AuthServer` Running，node PID 4240（启动 2026-12-26 17:30:26），监听 `0.0.0.0:8080`（TCP 10163 由 frp 映射）。
- Relay：`P2P-RelayServer` Running，node PID 16420（启动 13:28:17），监听 `0.0.0.0:3479`（UDP 63187 由 frp 映射）；`frpmgr` PID 7832/9480 未变。
- Punch：`P2P-PunchServer` Running，node PID 5084（启动 17:36:29），监听 `0.0.0.0:3478`；`P2P-PunchWatchdog` Ready，`watchdog.log` 最近多轮 `CHECK udp3478=True nodeProcs=1 task=Running`。
- `C:\p2p-punch\start-punch.bat` 当前内容：
  ```bat
  @echo off
  set P2P_AUTH_TLS_PIN_SHA256=08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c
  set P2P_PUNCH_BIND_SOURCE=1
  "C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js >> C:\p2p-punch\logs\punch.log 2>&1
  ```
  → **来源绑定已启用**；`punch.log` 156 行，均为周期性 `online devices: 0`，无 `CONNECT_SOURCE_MISMATCH`/`HEARTBEAT_SOURCE_MISMATCH`/`ERROR` 异常。
- 未主动对线上 Punch 发起来源伪造/攻击探针（遵守只读要求）；来源绑定行为由分支测试 `DEF-22: heartbeat/connect 来源绑定…`（18/18 中）与部署配置核对支撑。

### 7.3 接口只读核对

- `GET https://8.163.29.60:10163/api/meta` 与 `GET http://8.163.29.60:10163/api/meta` 均 200：
  `{"ok":true,"protocol":2,"min_client_version":null,"e2e_min_client_version":"0.3.0","features":{"e2e":true,"device_identity":true,"ticket":true,"password":true},"auth_tls":{"https":true,"cert_sha256":"08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c"}}`
  证书指纹与客户端内置 pin 一致；`min_client_version=null`（硬门控未启用，符合 D11），E2E 门控 0.3.0 生效。
- 426 只读探针：`POST /api/device/identity`（`X-P2P-Client-Version: 0.1.0` + 合法 32 字节公钥占位、无效凭证）→ **426 `E2E_CLIENT_VERSION_REQUIRED`**，`e2e_min_client_version=0.3.0`；同请求 0.3.0 → 401「设备凭证无效」；Auth 审计出现 `client_version_rejected`（source 127.0.0.1，reason `e2e_min_client_version`）。未创建/修改任何数据。
- **异常观察（重要风险）**：约 18:31–18:34（UTC 10:31–10:34）Auth 服务出现约 2~3 分钟无响应：Windows live 首次在 HTTP meta 15s 超时；随后 Linux 沙箱对公网 HTTP/HTTPS curl 均 15s 超时；服务器本机 `Invoke-WebRequest http://127.0.0.1:8080/api/meta` 5s 超时（进程 PID 4240 存活、8080 LISTENING、CPU 由 4.28→4.42 有增长、8 线程；存在来自 frpmgr 的 3 个 CLOSE_WAIT）。约 10:34 自恢复（本机 HTTP 1.0s/HTTPS 7.5s，公网 HTTP 0.43s/HTTPS 2.29s），之后 Windows live 重试 29/29 全绿。未重启、未改配置。可能与 `auth-server.js` 使用同步 `crypto.scryptSync`（`:69-70`）与同步 `fs.writeFileSync`（`saveDb :56-58`）在并发注册/登录/定期清理时阻塞事件循环有关（推断，未根因）；与 README 既有「Auth 公网瞬时不可达 10~15s」记录同源但本次更长且本机同样无响应。建议服务器构建师排查并优化（异步 scrypt / 写入合并），并观察是否复发。

---

## 8. UI 设计稿核对（`design/agent-operation-ui` @ `a1b6005`）

- 交付物：`design/AGENT_OPERATION_UI.md`（733 行）+ 高保真原型 `design/agent-operation.html`（245,522 字节）+ `agent.css` + `agent.js`；**仅设计，不含 WPF 实现**。
- 关键状态覆盖（静态核对 + 文档自检）：**覆盖完整**
  - 控制端设置 › Agent 接入：`off / on / rotated / v426`（开关、Token 掩码/复制/轮换、允许设备空选=拒绝、Harness 授权/撤销、高级约束、接入信息、最近事件）。
  - 控制端 Agent 会话：`waiting/running/done/cancelled/denied/unknown/e2e/offline/token/v426`；等待确认仅展示倒计时不可代确认；流式输出/截断/410 淘汰；取消；最近作业；审计入口。
  - 首次接入授权弹窗 `c-auth`（`HARNESS_APPROVAL_REQUIRED` 语义，标注待实现/需确认）。
  - 被控端设置 `off/on/admin`；逐条确认 `normal/danger/admin-request/admin-cmd/timeout`（含危险/管理员**两步二次确认**、默认焦点拒绝、倒计时不重置、Esc 拒绝）。
  - 常驻可见指示器/托盘 `waiting/running/stopped` + 一键停止（无二次确认）；被控端审计查看器（过滤/搜索/详情/导出/90 天）。
  - 6 类必须异常（Token 无效、E2E 失败、对端离线、job unknown、确认超时、426）+ 其他错误码落点；无内置 AI 对话入口、无「全部允许」、无跨账号 Agent、无远程改被控端策略入口。
- **与实现差距**：
  - WPF 未实现：被测客户端分支 `feat/agent-operation-client` **不含 `src/P2PRemote.App`**（main 有 `P2PRemote.App` 但无任何 Agent UI 文件）；确认/可见性仍为 `ConsoleHostConfirmPrompt` / `ConsoleHostVisibility`；无托盘、无 WPF 设置页/会话页/审计页。
  - 设计稿中的危险命令两步确认未落地到当前 Host 确认接口/控制台实现。
  - `HARNESS_APPROVAL_REQUIRED` 首次接入门控未实现（README §7 已承认，当前仅 Bearer token 门控）。
  - 结论：设计稿可作为后续 WPF 落地基线，**不能算已上线能力**。

---

## 9. 新发现问题与残余缺陷（独立测试发现）

| 编号 | 级别 | 归属 | 现象与复现 | 证据 | 影响 |
|---|---|---|---|---|---|
| NEW-01 | P1（中） | 客户端（Host/Console 确认） | **取消/超时后下一次确认吞输入**：`ConsoleHostConfirmPrompt.ReadLineCancellableAsync` 取消时遗留阻塞的 `Task.Run(input.ReadLine)`，未退出；下一次确认又启动新 `ReadLine`，二者竞争 stdin。复现：serve-demo 提交作业 A → 等待确认 → 取消 A → 提交 B → 等待确认 → 输入一次 `y`：B 保持 `waiting_confirm` 12s 不执行；再输入一次 `y` 后 B 才 `exited`（1607ms，输出 `job-B-ok`） | `logs/orphan-readline-check.log`、`scripts/orphan-readline-check.mjs`；`HostConfirmPrompt.cs:114-146` | 控制台 MVP 确认流程：任一取消/超时后，后续命令确认可能被吞/挂起直至超时（fail-safe 拒绝，但功能受阻）；AgentIT/winsmoke 使用独立 `StringReader` 或 ScriptedPrompt，未覆盖 |
| NEW-02 | P1（中） | 客户端（Host 策略） | **PowerShell `-EncodedCommand` 前缀缩写漏判**：`ExecPolicyEngine` 仅识别 `-EncodedCommand` 与 `-e/-ec/-en/-enc`（`ExecPolicyEngine.cs:30-32,53`）；真实 PowerShell 接受任意唯一前缀，实测 `-encoded/-enco/-encod/-enc` 均执行成功（exit 0）。独立 harness：`powershell -encoded <b64 of "IEX 'calc'">` 与 `-enco` 判 `normal`；`powershell -encoded <b64 of Set-Service…>` 判 `normal` | `logs/independent-harness.log`、`logs/windows-args-check.log`；`ExecPolicyEngine.cs:30-32,52-57` | 可绕过危险/管理员分类与 `ADMIN_REQUIRED` 门控（仍需普通本机确认；结合 DEF-05 高权限 Host 风险放大）。DEF-06 部分修复 |
| NEW-03 | P2（中低） | 客户端（Agent API） | **token 轮换不踢既有 WS**：`RotateToken()` 仅换 `_tokens` 并审计，不关闭 `_wsClients`；旧 token 已建立的 WS 继续收到 `job.*` 事件；另 WS 升级分支在 token 校验/`CheckRateLimit` 前返回（`AgentApiServer.cs:230-237,109-120,1430-1450`） | `logs/independent-harness.log`（`def17-rotation-invalidates-http-token` PASS、`def17-rotation-kicks-existing-ws` FAIL）；代码 | 旧 token 泄露后的 WS 订阅不能随轮换立即吊销；WS 绕过请求限流。DEF-17 部分修复，README 标 ✅ 不准确 |
| NEW-04 | P2（低） | 客户端（脱敏） | 3 类常见形式未脱敏：`mysql -u root -pMyPassword123`（紧贴 `-p`）、`curl -u admin:BasicPwd99`、`curl -H "Authorization: Digest username=u, response=DigestResp99"` | `logs/independent-harness.log`（3 项 LEAK）；`SensitiveDataRedactor.cs` | 这些形式的凭据可能进入 90 天本机审计/确认提示；原报告列出的形式已全部覆盖 |
| NEW-05 | P1（功能缺口） | 客户端（Host 确认 UI/接口） | **危险命令两步二次确认未实现**：验收范围要求覆盖，UI 设计 K4 定义「两步 + 勾选核对 + 倒计时不重置」；当前 `HostConfirmRequest`/`ConsoleHostConfirmPrompt` 仅单步 y/n，`src/`、`tests/`、README 均无「二次确认」实现 | `HostConfirmPrompt.cs:60-93`；`grep 二次 src/ tests/ README.md` 无结果；独立 E2E 仅验证 `riskLevel=dangerous` + 单步确认 | 危险/管理员命令缺少设计要求的强确认；当前仅靠单步确认 + 风险标注 |
| NEW-06 | P2（低） | 客户端（Host 执行器） | `RunAttemptAsync` 先写临时 `.cmd` 文件再检查取消（`CommandExecutor.cs:885-908`），取消早退路径不删除该临时文件（`finally` 在 `:1032` 之后才进入） | 代码审阅（未单独复现） | 被取消的 cmd 作业残留 `%TEMP%\p2prm-cmd-*.cmd`（低危） |
| OBS-01 | 风险 | 服务端（Auth） | 18:31–18:34 Auth 约 2~3 分钟本机/公网同时无响应后自恢复（见 §7.3） | `logs/protocolit-live-windows.log`、`logs/server-auth-relay-readonly.log` | 公网可用性抖动；同步 scrypt/saveDb 可能阻塞事件循环，需排查 |
| OBS-02 | 风险 | 工程/集成 | `feat/agent-operation-client` 基于旧基线（`dd823ea`，无 `P2PRemote.App`），与 `origin/main`（含 WPF App 与并行功能，无 Crypto/Agent/Host）分叉，无共同 merge-base；合并需解冲突并回归 | `git log`/`git ls-tree` 输出 | 不能直接合并发布；WPF 与 Agent 需接线整合 |
| OBS-03 | 文档偏差 | 客户端文档 | README §7：DEF-17 标「✅ 已修复」但 NEW-03 未修；DEF-06 标「✅」但 NEW-02 未修；§6.2 写 cross-account「30/30」实际 28 个检查项；`feat/agent-operation-client` README 未反映与 main 分叉 | 本报告 §3/§4/§9 | 发布说明需修正，避免过度声明 |

---

## 10. 其他风险与未验证项

1. **生产 Host runner 未接线**（R-04）：`Channel4Server`、`AgentApiServer` 无生产启动入口；`sameOwner/e2e` 从真实 Punch offer 传入 `Channel4Server`、`HostJobHistory.Shared` 注入、设置页/确认 UI 接线均未实现。
2. **真实全链路未测**：真实加密会话（PPE1）→ 信道 4 → Host 策略/确认/执行/审计未串接；弱网丢包/重传、长稳、并发多会话仅单测级。
3. **WPF/交互桌面未验证**：Session 0 仅验证控制台与核心库；无 WPF 确认弹窗/托盘/一键停止/设置页/审计页。
4. **DEF-05 降级**：Session 0 下普通命令仍可见 Administrators 组；交互桌面与标准用户 Host 未测；生产建议以标准用户运行 Host。
5. **审计不可抵赖**：无 Windows 目录 ACL、无哈希链；本机用户可修改审计文件（DEF-20 降级）。
6. **测试数据残留**：本次独立运行 ProtocolIT live 在线上 Auth `data.json` 新增了 `live_*`、`host_agent_w1`、`cross_agent_w1` 等测试账号/设备（10:34 UTC 前后），无删除接口，需按既有清理流程处理。
7. **4K60/视频/文件传输/命令行 PTY 等**不属于本次 Agent 操作 MVP 验收范围，未测。

---

## 11. 发布建议与回退实现环节

**结论：不通过（暂不建议发布）**。建议回退以下实现环节，完成后重新提交回归：

### 客户端开发（阻塞项）
1. **接线生产 Host runner + 客户端启动编排**：`AcceptWithOfferAsync` 取 `offer.SameOwner/E2e` → 构造 `Channel4Server`；注入 `HostJobHistory.Shared`；提供真实 Host 进程入口与确认/可见性实现；补「Harness/API → 真实 Punch/PPE1 加密会话 → 信道 4 → Host 确认 → 输出 → 审计」端到端用例（双机/公网）并跑通。
2. **实现危险命令/管理员命令两步二次确认**（至少落在 Host 确认接口与可用的确认 UI；对齐 UI 设计 K4），并补回归（第二步未勾选禁用、倒计时不重置、返回上一步、Esc 语义）。
3. **修复 NEW-01**：`ConsoleHostConfirmPrompt` 取消/超时后不得遗留阻塞 `ReadLine`（例如改用专用读线程 + 通道/取消时关闭输入或标记废弃读取，确保下一次确认只由当前提示消费输入）；补「取消后下一作业确认」回归。
4. **修复 NEW-02**：`ExecPolicyEngine` 覆盖 PowerShell `-EncodedCommand` 任意唯一前缀缩写（`-e/-ec/-en/-enc/-enco/-encod/-encode/-encoded/...`，或解析 `-` 参数按前缀匹配）并补策略单测/Windows 回归。
5. **修复 NEW-03**：`RotateToken()` 关闭既有 WS（或每次发布/订阅校验 token 版本）；WS 接入限流/首帧认证限速；补回归。
6. **补齐 NEW-04**：脱敏规则补 `-u user:pass`、紧贴 `-p<secret>`、Digest 参数等；补单测。
7. **DEF-05**：交互桌面 + 标准用户 Host 复验；明确生产部署以标准用户运行，或在降级令牌下确保 Administrators 组不可见/功能受限；WPF 中展示当前执行权限。
8. **DEF-20**：Windows 审计目录 ACL（SYSTEM/Administrators 写、Users 只读）与防篡改/哈希链评估；`session_open/close` 关联 ID 方案。
9. **NEW-06**：取消早退路径清理临时 `.cmd`。
10. **文档**：修正 README §7 对 DEF-06/DEF-17 的「已修复」表述与 cross-account 计数；补分支合并说明。

### 客户端 UI（后续阶段，不能算已上线）
- 按 `design/AGENT_OPERATION_UI.md` 落地 WPF：设置 › Agent 接入、Agent 会话页、WPF 确认弹窗（含两步二次确认/管理员请求/超时）、可见性指示器/托盘/一键停止、双端审计查看器；实现或明确降级 `HARNESS_APPROVAL_REQUIRED`。
- 将 `feat/agent-operation-client` 与 main 合并/变基，接入 `P2PRemote.App` 与并行功能，重新全量回归。

### 服务器构建师
- 排查并优化 Auth 瞬时无响应（同步 `scryptSync`/`saveDb` 阻塞事件循环风险）；保持 `P2P_PUNCH_BIND_SOURCE=1` 观察并积累真实跨 NAT 样本；清理线上测试账号/设备残留。

### 复测准入条件
- 上述阻塞项 1~5 完成并有自动化/实机证据；全套测试（SelfTest/ProtocolIT e2e+cross-account+live/AgentIT/contracts/服务端测试/winsmoke）重跑通过；独立验收重跑全链路 E2E 与新增缺陷回归。

---

## 12. 证据索引

- 报告与日志目录：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-mvp/`
  - `logs/build.log`、`logs/selftest.log`、`logs/protocolit-e2e.log`、`logs/protocolit-cross-account.log`、`logs/agentit.log`、`logs/contracts.log`、`logs/server-tests.log`
  - `logs/protocolit-live-auth-only.log`、`logs/protocolit-live.log`（沙箱 UDP 受限）、`logs/protocolit-live-windows.log`、`logs/protocolit-live-windows-retry.log`
  - `logs/winsmoke.log`、`logs/windows-args-check.log`
  - `logs/independent-harness.log`、`logs/e2e-serve-demo.log`、`logs/orphan-readline-check.log`
  - `logs/server-auth-relay-readonly.log`、`logs/server-punch-readonly.log`
  - `scripts/independent-harness-Program.cs`、`scripts/independent-harness.csproj`、`scripts/e2e-serve-demo-drive.mjs`、`scripts/orphan-readline-check.mjs`、`scripts/win-args-check.ps1`
- 关键代码位置（`feat/agent-operation-client` @ `f5f3e48`）：
  - `src/P2PRemote.Host/Channel4Server.cs:150-190,216-247,459-482,517-572,623-759,965-1011,1185-1239`
  - `src/P2PRemote.Host/ExecPolicyEngine.cs:30-58,86-164,246-263`
  - `src/P2PRemote.Host/HostConfirmPrompt.cs:60-146`
  - `src/P2PRemote.Host/HostAuditLog.cs:59,102-165,236-264`
  - `src/P2PRemote.Host/CommandExecutor.cs:89-171,182-221,885-908,931,1032-1046`
  - `src/P2PRemote.Agent/AgentApiServer.cs:109-120,190-306,1145-1320,1430-1450`
  - `src/P2PRemote.Agent/AgentSessionPool.cs:225-256,582-606,1192`
  - `src/P2PRemote.Session/Security/SensitiveDataRedactor.cs:12-70`
  - `src/P2PRemote.Session/Channel4/CommandTextBuilder.cs`
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:275-292,302-424`
  - `src/P2PRemote.Crypto/Ppe1.cs:52-76,118-126,285,395,613-763`
- 服务端分支 `origin/feat/e2e-server` @ `3ac6e8c`：`server/auth/auth-server.js`、`server/punch/punch-server.js`、`server/tests/e2e.test.js`、`server/README.md` §8.3
- UI 设计分支 `origin/design/agent-operation-ui` @ `a1b6005`：`design/AGENT_OPERATION_UI.md`、`design/agent-operation.html`

---

*本报告所有结论基于 2026-12-26 独立重跑与只读核查；未改动仓库业务代码、未重启或修改线上服务配置。*
