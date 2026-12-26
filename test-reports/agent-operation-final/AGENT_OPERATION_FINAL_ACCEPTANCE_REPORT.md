# P2PRemote「Agent 操作」R3 修复最终独立验收报告

- **报告日期**：2026-12-26（UTC 10:55–11:15 对应本地 22:30–22:55）
- **测试角色**：测试工程师（最终独立验收，不采信开发自测结论）
- **被测对象**
  - 客户端：`feat/agent-operation-client` @ **`ade263a`**（修复 R3 缺陷报告 5 P0 + 12 P1 + 合理 P2；已合并 main）
  - 服务端：`feat/e2e-server` @ **`f97e7d9`**（含 `99564eb` Auth 异步化；已部署，本轮只读核查）
  - R3 缺陷报告：`/home/trae/p2premote-agent-operation/defect-report/AGENT_OPERATION_R3_DEFECT_REPORT.md`
  - README §8.6：`README.md:817-847`
  - UI 设计：`design/agent-operation-ui` @ `a1b6005`
- **测试约束**：只测试、未改业务代码；未重启/未改配置线上服务；Windows 测试仅在 `8.163.29.60:22266`（Session 0）运行 Linux 发布产物，**未在主机编译**；GPU 交互机 `8.163.29.60:32322` 未触碰（不可达）；未压测主机。

---

## 1. 可发布判定

> **结论：不通过（暂不建议发布）**

**理由（1 个新发现代码阻塞 + 2 个实机验收阻塞）**
1. **BLK-01（新发现，代码阻塞）**：`P2PRemote.AgentCli controller` 的 Harness 审批回调失效——`Program.cs:253` 的 `using var approvalLock` 声明在 `if` 块内，块结束（`:297`）即被 Dispose，事件回调执行 `approvalLock.Wait()` 抛 `ObjectDisposedException` 并被门控 `Task.Run` 的 `catch {}` 吞掉。结果：**默认 `--harness-approval prompt` 与 `auto` 模式下审批提示永不出现、授权永不写入，Harness 永远 403 `HARNESS_APPROVAL_REQUIRED`**（Windows/Linux 均复现，`logs/cli-approval-bug.log`）。WPF `AgentControlService` 路径用字段 `_approvalGate` 无此问题，但 CLI 是 README 宣称的生产 CLI/真实链路工具，且现有 AgentIT/FullChain 测试均绕过 `Program.cs`，未能发现。
2. **BLK-02（实机验收阻塞）**：WPF 交互桌面（GPU 机 Session 8）不可达（SSH 连接建立后立即被关闭 `Connection closed by UNKNOWN port 65535`，未触碰用户日常机器）；**标准用户实机**同样无可用会话（仅 root Session 0）。WPF 仅完成 Session 0 运行时冒烟（`SMOKE PASS`/`HOST_SMOKE PASS`），真实视觉/交互/托盘/多屏/无障碍/标准用户边界未验收。
3. **BLK-03（真实验证限制）**：真实公网**强制中继全链路（Agent 会话/视频）**未端到端验证（本轮仅验证真实中继 PPE1 协议层 200KB 大帧 16.3s 通过 + mock 中继 FullChain 6/6）；4K60 真实端到端未验证（仅策略层）。

**已通过部分（范围明确）**
- 构建 0 警告 0 错误；全套自动化全绿：SelfTest **39/39**、ProtocolIT e2e **33/33**、cross-account **28/28**、agent-e2e **18/18**、AgentIT **195/195**、contracts **36/36**、服务端 **20/20**、winsmoke **23/23**、App/Host smoke PASS。
- 真实公网：`ProtocolIT live` **29/29 PASS**，含强制中继 200KB 大帧 **16,309ms**（`path=relay`、双向 PPE1）；独立 Windows 公网直连 E2E（`--harness-approval off` 绕过 BLK-01）**18/18 PASS**（含危险命令两步确认、审计链基线 PASS + 5 类篡改 FAIL、ACL 无 Users）。
- 独立 harness **27/27 PASS**：P0-01 作用域/设置只读/WS 过滤、中继视频策略全项、AuditChain 篡改/截断/删 checkpoint/前缀删除/拒绝重锚。
- P0-01~05、P1-01~12 主体修复经代码核对 + AgentIT R3 回归 + Windows 实机（winsmoke/独立 E2E）确认；**唯 P1-06 的 CLI 接线引入 BLK-01 回归**。

---

## 2. 测试环境

| 项目 | 值 |
|---|---|
| Linux 构建/测试机 | Debian 13，.NET SDK 10.0.100，Node v22.23.4；工作区 `feat/agent-operation-client` @ `ade263a` |
| Windows Server（实机 Session 0） | `8.163.29.60:22266`，Windows NT 10.0.26200.0，.NET 10.0.14 运行时，root Session 0；仅运行 Linux 发布产物（tar.gz 5.8MB，MD5 本地/远端一致 `52267c0d…d699`） |
| GPU 交互机（Session 8） | `8.163.29.60:32322`：SSH 连接建立后立即关闭（`Connection closed by UNKNOWN port 65535`）→ 不可达，未操作 |
| 线上服务（只读） | Auth `auth-server.js` SHA-256 `2805d18c…47fe2`（=`99564eb`）；Relay `relay-server.js` `b656a392…1fee`（=`f97e7d9`）；Punch `a91d4840…ccdd3`（=`3ac6e8c`）；Auth/Relay node PID 19260/16868（20:01:07/20:02:48 启动，由服务器构建师部署，本轮未重启）；watchdog 22:43/22:45 全 True |

---

## 3. 全量回归结果（独立重跑）

| 项目 | 结果 | 日志（`test-reports/agent-operation-final/logs/`） |
|---|---|---|
| `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误（29.8s） | `build.log` |
| SelfTest | ✅ **39/39** | `selftest.log` |
| ProtocolIT `e2e` / `cross-account` / `agent-e2e` | ✅ **33/33** / **28/28** / **18/18** | `protocolit-e2e.log`、`protocolit-cross-account.log`、`protocolit-agent-e2e.log` |
| AgentIT（含 R3 回归 19 项 + FullChain 直连/中继 + P1-02 并发接入） | ✅ **195/195** | `agentit.log` |
| contracts（Node） | ✅ **36/36** | `contracts.log` |
| 服务端 `node --test`（`f97e7d9` 快照） | ✅ **20/20** | `server-tests.log` |
| Windows `AgentIT winsmoke`（单实例） | ✅ **23/23**（含 `windows-p0-03`、`windows-p0-05`×2） | `windows-smokes.log` |
| Windows `P2PRemote.App.exe --smoke-test` | ✅ **SMOKE PASS**（AgentSettingsView/AgentSessionsView/AgentAuditView/HarnessApprovalWindow/ConfirmDialogWindow/RemoteWindow/FirstFrameWaitOverlay 等） | `windows-smoke-logs.log` |
| Windows `P2PRemote.Host.exe --smoke-test` | ✅ **HOST_SMOKE PASS**（AgentHostSettingsWindow/HostAuditWindow/AgentConfirmWindow danger step2/admin-request/AgentIndicatorWindow） | `windows-smoke-logs.log` |
| Windows `ProtocolIT live --timeout 240` | ✅ **29/29 PASS**；强制中继 200KB 大帧 **16,309ms**（`path=relay`，`host_ppe1=True guest_ppe1=True`） | `protocolit-live-windows.log` |
| 独立 C# harness（P0-01/视频策略/审计链） | ✅ **27/27** | `independent-harness-final.log` |
| 独立 Windows E2E（`--harness-approval off`，真实公网直连+两步确认+审计篡改+ACL） | ✅ **18/18** | `windows-final-e2e2.log` |
| 独立 Windows E2E（默认审批模式） | ❌ 失败 → **BLK-01**（审批事件回调抛异常被吞，403 永不解除） | `windows-final-e2e.log`、`cli-approval-bug.log` |

---

## 4. P0 逐条验证

| ID | 状态 | 验证证据 |
|---|---|---|
| **P0-01 Harness 全路径范围与设置只读** | ✅ 已修复 | 代码：`AgentApiServer.cs:971-1108`（audit 按 `DeviceIds` 交集/显式越权 403）、`:1030-1108`（Harness `PATCH /v1/settings` → 403 `HARNESS_SETTINGS_READONLY`，GET 返回交集）、`IsHarnessScoped/EnsureHarnessDeviceAllowed*` 覆盖 sessions/jobs/output/cancel/devices/policy；WS `HandleWsTextAsync` 订阅校验 + `Publish` 按设备过滤；全局设备裁剪 `PruneGlobalDevices`。测试：AgentIT `r3-p0-01-harness-scope-all-paths` PASS（scope=[A] 对 B 的 session/job/output/cancel/audit/WS/settings PATCH 全部 403 或过滤）。**独立**：harness `p0-01-*` 11 项 PASS（未审批 403+事件触发、批准子集 scope、settings 交集读/PATCH 403/未被改写、devices 过滤、audit 越权 403、WS 越权订阅 `DEVICE_NOT_ALLOWED`） |
| **P0-02 信道 4 与视频解耦** | ✅ 已修复 | 代码：`HostSessionRunner.cs:140-199` 视频任务与功能信道并行、`Task.WhenAny(features+video)`，视频 `start_video` 超时仅结束视频任务不取消 `featureCts`；`HostAgent` 媒体失败时 Agent-only 继续。测试：AgentIT `r3-p0-02-agent-only-survives-video-timeout` PASS（视频 200ms 超时后信道 4 正常完成、`cancelled=False frames=0`） |
| **P0-03 管理员逐命令** | ✅ 已修复 | 代码：`Channel4Server.cs:869-879` `commandUsesAdmin = RiskLevel==Admin && _adminModeEnabled && AdminAllowed && HostElevated`，普通命令始终受限令牌；`AdminAllowedChanged`+`SyncAdminPolicy`（`:184-245, 620, 1188`）关闭开关立即清会话管理员模式并下发 disabled/审计 `policy_changed`；`exec_finished` 记录 `usedRestrictedToken/adminMode/riskLevel`。测试：AgentIT `r3-p0-03-normal-command-not-admin-and-admin-off-revokes` PASS；Windows 实机 winsmoke `windows-p0-03-admin-per-command-and-revoke` PASS（`elevated=True enabled=True normalRoleNotAdmin=True normalAudit=True revoked=True adminDenied=True`）；winsmoke 普通命令 `roleAdminFirst=False roleAdminFallback=False` |
| **P0-04 AuditChain fail-closed** | ✅ 已修复 | 代码：`AuditChain.VerifyDirectory/ReadHeadForWrite/SaveCheckpoint`（空目录/无条目、删光/仅 export、缺 checkpoint、篡改、截尾、前缀删除、首条 seq 与 checkpoint firstSeq 不一致均 FAIL；`ReadHeadForWrite` 拒绝无 checkpoint 重锚；跨进程目录锁 + `Flush(true)`）。测试：AgentIT `r3-p0-04-*` 6 项 + `r3-p1-04-*` 2 项 PASS。**独立**：harness `audit-*` 7 项 PASS；Windows `AgentCli verify-audit` 基线 PASS（host 14 条/controller 45 条）→ 内容篡改/截尾/删光/删 checkpoint+截尾/仅 export 5 类均 FAIL（`windows-final-e2e2.log`） |
| **P0-05 不二次执行 + 无可见控制台** | ✅ 已修复 | 代码：`CommandExecutor.cs:806-930` 一次性探针 `cmd exit 0` 判定启动模式（`restricted-nowindow` / Session 0 `restricted-inherit` 且 flags 含 `DETACHED_PROCESS`/`NPG|UNICODE`，交互会话 fail-closed），真实命令只启动一次、`LaunchMode` 入日志与审计。测试：Windows winsmoke `windows-p0-05-no-double-exec-and-launch-audit` PASS（`execCount=1 launchModeAudited=True`）、`windows-p0-05-missing-cwd-fails-once` PASS；日志 `尝试执行 job=... mode=restricted-inherit restricted=true ...（最多执行一次，不按退出码重放）` |

---

## 5. P1 逐条验证 + 新发现问题

| ID | 状态 | 证据 |
|---|---|---|
| P1-01 共享 Harness Store | ✅ 已修复 | `AgentControllerRunnerOptions.HarnessAuthStore` 注入；`AgentControlService` 共享同一 Store 并订阅 `Changed`；AgentIT `r3-p1-01-shared-harness-store-sync` PASS（`same=True visible=True revoked=True reprompt=True cleared=True changed=3`） |
| P1-02 Host 并发 accept/重连 | ✅ 已修复（重连仅间接覆盖） | `AgentHostRunner` Channel + 并发会话任务；`HostAgent` 并发 accept（LAN 固定端口单会话独占文档化）；AgentIT `r3-p1-02-concurrent-controller-accept` PASS（首会话 8s 长命令期间第二控制器 990ms 成功）；真实静默丢包重连未单独复测（限制） |
| P1-03 Console 确认归属与串行 | ✅ 已修复 | `HostConfirmPrompt.cs:175-301` 全局 `_promptLock` + 读取与 `_activeWaiter` 绑定、陈旧行丢弃；AgentIT `r3-p1-03-stale-line-cannot-approve-next-waiter`（`A=TimedOut bStillWaiting=True B=Rejected`）与 `r3-p1-03-concurrent-confirm-serialized` PASS |
| P1-04 审计并发/崩溃/共享读 | ✅ 已修复 | 目录锁 + 临界区 + `Flush(true)` + `FileShare.ReadWrite|Delete`；AgentIT `r3-p1-04-crash-window-recovery`（`crashVerify=True recovered=True`）、`r3-p1-04-concurrent-write-verify`（`writeFailures=0/0 verifyFails=0 final=True/51`）PASS；独立 harness `audit-no-reanchor` PASS |
| P1-05 审计读取最新/排除导出/异步 | ✅ 已修复 | `AuditLogReader` 排除 `-export-` 并尾部读取最新 N；`ControllerAuditSink/HostAuditLog` 查询/清理排除导出；导出移至 `exports/` 且文件名含毫秒+随机（`AgentAuditViewModel.cs:187-194`、`AgentHostWindowsViewModels.cs:296-302`）；AgentIT `r3-p1-05-reader-latest-and-excludes-export` PASS（`count=50 newest=... exportedIncluded=False`） |
| P1-06 审批超时/冷却/异步派发/CLI 串行 | ⚠️ **门控已修，CLI 接线回归 → BLK-01** | 门控：`HarnessApproval.cs` `_notifiedAt/_deniedAt` 冷却（60s/5s）、`Task.Run` 异步派发、Unknown 拒绝；AgentIT `r3-p1-06-07-*` PASS（`reprompt=True expiredNull=True expiredAudit=True unknown=True`）。**新缺陷 R4-NEW-01**：`AgentCli/Program.cs:253` `using var approvalLock` 在 `if` 块内、`:297` 提前 Dispose → 回调 `approvalLock.Wait()` 抛 `ObjectDisposedException` 被吞；`prompt`/`auto` 均永不弹窗/永不批准（`logs/cli-approval-bug.log`；Windows/Linux 复现）；README §8.2 的 CLI 真实链路审批结论在 `ade263a` 不可复现 |
| P1-07 进程解析/Unknown/端口竞态/旧 Token | ✅ 已修复（CLI 侧被 BLK-01 掩盖） | 四元组+ESTABLISHED、IPv6/`tcp6`、Unknown 直接拒绝 `HARNESS_PROCESS_UNRESOLVED`、`Start(onPortBound)` 同步 gate 端口、`Approve` 校验当前 Token 指纹并写 `approval_expired`；AgentIT `r3-p1-06-07-*` PASS |
| P1-08 视频策略 | ✅ 已修复 | `VideoStreamPolicy.Resolve` 请求分辨率/帧率参与 `FitWithin`；`NormalizePath` 精确匹配；`unknown` 在 `Resolve`/`ResolveDisplayMode` 按 relay fail-closed；重建失败回滚并下发 `encoder_rebuild_failed`；Fps 下发；`WithSource` 合并降级。SelfTest 视频策略 PASS + 独立 harness `video-*` 10 项 PASS（详见 §6） |
| P1-09 WPF 跨线程/同步读 | ✅ 已修复 | `JobStore.SnapshotAllClones` 深拷贝；审计/会话后台读取；AgentIT `r3-p1-09-job-snapshot-clones-thread-safe` PASS（`error= ok=True maxLen=200`） |
| P1-10 审计 ACL/标准用户 | ✅ 已修复（标准用户实机未验） | Windows ACL 移除 `Users`（仅 SYSTEM/Administrators/当前用户 F）；不可写回退 `%LocalAppData%\P2PRemote\audit` 并显示降级；AgentIT `r3-p1-10-audit-dir-private-and-verify` PASS；**独立 Windows** `icacls host-audit` 无 `BUILTIN\Users`，仅 root/Administrators/SYSTEM `(OI)(CI)(F)`（`windows-final-e2e2.log`）。标准用户实机未验证（BLK-02） |
| P1-11 脱敏白名单/Harness 归属 | ✅ 已修复 | `SensitiveDataRedactor.IsSensitiveKey` 白名单 `tokenFingerprint/harnessFingerprint/harnessGrantId/usedRestrictedToken`；审批/拒绝/过期审计含路径/PID/请求接口；`api_request/exec_requested` 带 Harness 指纹/授权 ID；AgentIT `r3-p1-11-tokenFingerprint-not-masked` PASS（`tokenFingerprint` 保留、`token/password` 仍 `***`） |
| P1-12 WPF 指示器/确认 UI | ✅ 代码已实现（交互未验） | `AgentIndicatorWindow.xaml.cs:79-101` 区分 waiting/running（执行中不再显示“等待确认”）、按鼠标屏定位；`WpfAgentHostService.cs:89-93` 全局串行弹窗 + Owner/CenterOwner + 超时；`AgentConfirmWindow.xaml.cs:32-34` 设置 `AutomationProperties`、默认拒绝焦点；`HarnessApprovalWindow` 默认不自动勾选设备、60s 超时。Host smoke 覆盖 AgentConfirmWindow 两步/管理员请求/AgentIndicatorWindow；**真实交互桌面未验（BLK-02）** |

### 新发现缺陷 R4-NEW-01（阻塞）

- **现象**：`AgentCli controller` 默认 `--harness-approval prompt`（或 `auto`）启动后，Harness 首次请求返回 403 `HARNESS_APPROVAL_REQUIRED`，但控制器控制台**从不打印审批提示**（`HARNESS_APPROVAL_REQUIRED ...` / `允许该 Harness 接入？` 均无输出），重试仍永久 403；`--harness-approval auto` 同样不批准。
- **根因**：`src/P2PRemote.AgentCli/Program.cs:250-297`：`using var approvalLock = new SemaphoreSlim(1, 1);` 声明在 `if (runner.HarnessGate is { } gate) { ... }` 块内，块在 `:297` 结束即 Dispose；事件回调（`:254-296`）内 `approvalLock.Wait()`（`:256`）抛 `ObjectDisposedException`，被 `HarnessApproval.cs:869-878` 的 `catch {}` 静默吞掉；因此既不打印提示也不调用 `Approve/Deny`。
- **复现**：Windows 22266 与 Linux 本地均复现；`logs/cli-approval-bug.log`、`scripts/win-approval-test.mjs`。独立 harness 证明 `AgentHarnessGate` 本身事件正常（`p0-01-unapproved-403-and-event-fires` PASS，手动 `gate.Approve` 后 200），WPF `AgentControlService` 使用字段 `_approvalGate` 无此问题。
- **影响**：生产 CLI 控制端默认模式完全不可用（任何 Harness 都无法接入）；`--harness-approval off` 可绕过但关闭了首次接入授权门控（安全降级，不可作为发布替代）。现有 AgentIT/FullChain 测试直接使用 `AgentControllerRunner` 而非 CLI `Program.cs`，未覆盖此接线。
- **修复建议**：将 `approvalLock` 提升为方法级 `using`（或字段/`SemaphoreSlim` 不 Dispose），并新增启动 `AgentCli`（或抽出可测的 CLI 审批处理器）的端到端回归，覆盖 prompt 与 auto 两种模式；同步修正 README §8.2/§8.6 结论。

---

## 6. 中继视频策略验收（2.5K60 上限 / 4K 降级 / 直连 4K60 / 自适应）

独立 harness（`logs/independent-harness-final.log`）与 SelfTest（`selftest.log`）结果：

| 验收点 | 结果 | 证据 |
|---|---|---|
| Relay 上限 2560×1600@60 | ✅ | `Resolve("relay", 2560,1600,60)` → 2560×1600@60 不降级；120fps → 60fps 降级 |
| Relay 4K 显式降级提示 | ✅ | `Resolve("relay", 3840,2160,60)` → **2560×1440@60**，`degraded=True`，Notice 含「强制上限 2560×1600@60…已降级为 2560×1440（显式降级，非静默）；初始码率 500 kbps（自适应 200-800 kbps）」；`ResolveDisplayMode("relay",4K)` 同样降级提示 |
| 直连 4K60 | ✅ | `Resolve("direct", 3840,2160,60, 20Mbps)` → 3840×2160@60、`degraded=False`、`InitialBitrateKbps=20000`、无自适应、无提示；直连 1080p120 保持 120fps |
| 请求分辨率生效（P1-08） | ✅ | direct 4K + req 1920×1080 → 1920×1080；relay 4K + req 1920×1080 → 1920×1080 |
| unknown 路径 fail-closed | ✅ | `Resolve("unknown",4K)` → relay 2560×1440@60、500kbps、`degraded=True`、Notice 含 `fail-closed`；`NormalizePath("wlan"/"plan")="unknown"` |
| 初始 500kbps / 范围 200–800 | ✅ | `InitialBitrateKbps=500, Min=200, Max=800, Adaptive=true` |
| 降码率→降帧率→降分辨率阶梯 | ✅ | 拥塞序列：`350/60/100 → 250/60/100 → 200/60/100 → 200/30/100 → 200/15/100 → 200/15/75 → 200/15/50`，每步 `Changed=True` |
| 健康上探 | ✅ | 连续健康后 +50kbps 上探（独立 harness 观测 200→250kbps；fps/scale 保持保守不回退，文档化） |
| 日志 | ✅ | `RemoteSessionHost.cs:322` 每次决策输出 `[adaptive] {decision.Reason}`；SelfTest 输出 `[host] 视频路径策略: relay · ... · 500 kbps 自适应` / 策略提示（`selftest.log:19-20`） |
| 编码器重建失败回滚 | ✅（代码+单测） | `RemoteSessionHost` 初始/自适应/改帧率重建失败回滚旧策略并下发 `video.policy(reason=encoder_rebuild_failed)`；`TrySendVideoPolicy` 失败日志化 |

---

## 7. 真实公网中继 200KB 大帧与 live 29/29

- Windows 22266（Session 0，运行 Linux 发布产物）执行 `P2PRemote.ProtocolIT.exe live --timeout 240`：**`LIVE_RESULT PASS (29/29)`**（`logs/protocolit-live-windows.log`）。
  - 同账号直连 20KB：14ms（`path=direct`）；跨账号票据+PPE1 直连 20KB：11ms；强制中继 PPE1：`PPE1 握手成功（中继）`，**200KB 大帧 16,309ms** `payload_ok=True path=relay host_ppe1=True guest_ppe1=True`。
  - 实测有效吞吐约 98 kbps（上次 24,370ms/约 66kbps），仍显著低于假设 500kbps → 2.5K60+500kbps 初始+自适应降档是必要的；真实视频首帧端到端仍未验证（无交互桌面/DXGI，BLK-03）。
- 服务端只读：Relay 日志可见本次会话登记/清理；`frp-watchdog.log` 22:43/22:45 `svc/frpConn/auth8080/relay3479/public10163/tunnel/authHttps/publicHttps` 全 True、`failCount=0`；`/api/meta` 200（protocol=2、e2e_min=0.3.0、cert pin 一致）；426 只读探针仍返回 426 `E2E_CLIENT_VERSION_REQUIRED`。

---

## 8. 独立 E2E/WS/curl 与审计篡改

1. **独立 C# harness（27/27 PASS）**：见 §4 P0-01、§4 P0-04、§6。
2. **独立 Windows 公网 E2E（`--harness-approval off`，18/18 PASS，`logs/windows-final-e2e2.log`）**：
   - 新账号 `fin_*` 两设备，`AgentCli host` + `controller`（allowed 目标设备）经真实 Punch/Auth 公网直连；Host 日志 `PPE1`、`sameOwner=True e2e=True path=direct`，Controller 日志 `PPE1`。
   - 普通命令单步 `y` → `state=exited exitCode=0` 输出 `normal-ok`；危险命令 `Write-Output ('full-'+'chain-ok') token=hostchainsecret` → **步骤 ①/② y → 步骤 ②/② CONFIRM** → 执行成功输出 `full-chain-ok`；Controller 审计无明文口令/输出全文。
   - `AgentCli verify-audit` 双端基线 PASS（Host 14 条、Controller 45 条）；篡改副本：内容篡改 → `HMAC 校验失败` FAIL；截尾 → `检查点与链尾不一致` FAIL；删光 → `NO_ENTRIES_BUT_CHECKPOINT` FAIL；删 checkpoint+截尾 → FAIL；仅 export → FAIL。
   - ACL：`icacls host-audit` 仅 `root/Administrators/SYSTEM (OI)(CI)(F)`，无 `BUILTIN\Users`。
3. **默认审批模式 E2E（未通过 → BLK-01）**：`logs/windows-final-e2e.log` + `logs/cli-approval-bug.log`。

---

## 9. WPF 与实机限制

- **代码**：控制端 `AgentSettingsView`、`AgentSessionsView`、`AgentAuditView`、`HarnessApprovalWindow`、`ConfirmDialogWindow`；被控端 `AgentHostSettingsWindow`、`HostAuditWindow`、`AgentConfirmWindow`（两步/管理员请求/超时/AutomationProperties/默认拒绝焦点）、`AgentIndicatorWindow`（waiting/running 区分、鼠标屏定位）；`HostSessionRunner` 信道 4 解耦；`WpfAgentHostService` 串行确认弹窗+Owner/CenterOwner+超时。`HarnessApprovalWindow` 60s 超时、默认不自动勾选设备；`AgentControlService` 共享 Store + Changed 刷新。
- **smoke（Session 0，仅实例化/Measure）**：`App --smoke-test` → `SMOKE PASS`（15 步全过）；`Host --smoke-test` → `HOST_SMOKE PASS`（9 步全过）；`winsmoke` 23/23（含 P0-03、P0-05）。
- **阻塞（BLK-02）**：
  - GPU 交互机 `8.163.29.60:32322` SSH 不可达（`Connection closed by UNKNOWN port 65535`，`logs/gpu-32322-session8-attempt.log`）→ **Session 8 交互桌面视觉/交互验收未执行**；未触碰用户日常机器。
  - **标准用户实机**：仅 root Session 0 可用，无标准用户会话/凭据，未执行真实标准用户切换验证（DEF-05 标准用户边界仅由 AgentIT `ElevatedOverride=false` 与代码覆盖）；Session 0 实测普通命令 `roleAdminFirst=False roleAdminFallback=False`（完整过滤令牌已生效）。

---

## 10. 剩余阻塞、限制与风险

| 编号 | 类型 | 说明 |
|---|---|---|
| **BLK-01** | **阻塞（代码）** | `AgentCli controller` Harness 审批回调因 `using var approvalLock` 作用域提前释放而失效；`prompt`/`auto` 均永不批准，默认 CLI 控制端不可用（R4-NEW-01） |
| **BLK-02** | **阻塞（实机验收）** | WPF Session 8 交互桌面不可达 + 标准用户实机不可用；仅 Session 0 冒烟，视觉/交互/托盘/多屏/无障碍/标准用户未验收 |
| **BLK-03** | **阻塞（真实验证）** | 真实公网强制中继仅协议层 200KB 验证，Agent/视频全链路中继端到端与 4K60 真实端到端未验证 |
| RSK-01 | 风险 | 真实中继实测有效吞吐约 66–98 kbps（远低于 500kbps 假设），首帧/视频体验存在不确定性；中继历史偶发超时 |
| RSK-02 | 风险 | Auth/Relay 与 GPU/构建机共置；主机级资源饥饿风险仍在；登录/注册无限速、异步 scrypt 仍耗线程 |
| RSK-03 | 风险 | 审计 HMAC 密钥 DPAPI CurrentUser 保护，同用户可读密钥伪造链；90 天清理后前缀截断依赖 checkpoint `firstSeq`（已实现检测，威胁模型仍为“本机同用户可写”） |
| RSK-04 | 风险 | P1-02 仅测并发 accept，未测真实静默丢包断线重连；LAN 固定端口模式单会话独占 |
| RSK-05 | 风险 | `FullChainTests` 在 Windows 直接运行会因命令含 `' + '`（dangerous）需 `y+CONFIRM` 而失败（Linux 单 y），测试跨平台一致性不足（非产品缺陷） |
| RSK-06 | 数据 | 线上新增测试账号 `fin_*` 及两设备（本轮）、历次 `r2_*`/`chainreal_*`/`live_*` 等；按要求待验收后由服务器构建师清理 |

---

## 11. 发布建议与复验准入

**建议：不通过（暂不建议发布）**。回退实现/验收环节：
1. **客户端开发（阻塞）**：修复 R4-NEW-01（`AgentCli/Program.cs` `approvalLock` 生命周期），补 CLI 级审批回归（prompt + auto + 拒绝后冷却重弹 + 并发串行），并修正 README §8.2/§8.6。
2. **实机验收（阻塞）**：恢复 GPU 交互机 32322 访问后完成 Session 8 交互桌面 WPF 验收（确认弹窗两步/管理员、指示器、托盘一键停止、设置/会话/审计页、多屏、读屏）与标准用户实机验收（DEF-05 标准用户 + 审计目录回退）；不影响用户日常机器。
3. **真实验证（阻塞/限制）**：补真实公网强制中继的 Agent/视频全链路测试（或明确以 2.5K60+500kbps 策略 + mock 中继为发布基线并接受限制）；如条件允许补 4K60 真实端到端。
4. **运维/数据**：保持服务端只读稳定；由服务器构建师清理测试账号/设备；明确主机共置约束。
5. **复验准入**：修复 BLK-01 后重跑全套测试 + CLI 默认审批 E2E + Windows 公网两实例直连 + 审计篡改；BLK-02 完成后补 WPF 交互验收记录；给出通过/条件通过结论。

---

## 12. 证据索引

- 工作区报告与证据：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-final/`
  - `AGENT_OPERATION_FINAL_ACCEPTANCE_REPORT.md`（本报告）
  - `logs/`：`build.log`、`selftest.log`、`protocolit-e2e.log`、`protocolit-cross-account.log`、`protocolit-agent-e2e.log`、`agentit.log`、`contracts.log`、`server-tests.log`、`windows-smokes.log`、`windows-smoke-logs.log`、`windows-smokes-capture.log`、`protocolit-live-windows.log`、`independent-harness-final.log`、`windows-final-e2e.log`、`windows-final-e2e2.log`、`cli-approval-bug.log`、`gpu-32322-session8-attempt.log`、`server-readonly.log`、`auth-account-create.log`
  - `scripts/`：`independent-harness-final-Program.cs`、`independent-harness-final.csproj`、`win-final-e2e.mjs`、`win-final-e2e2.mjs`、`win-approval-test.mjs`、`auth-account-create.py`
- 共享路径：`/home/trae/p2premote-agent-operation/test-report/final/`（同结构）+ 根目录副本 `AGENT_OPERATION_FINAL_ACCEPTANCE_REPORT.md`
- 关键代码：`src/P2PRemote.AgentCli/Program.cs:250-297`（BLK-01）；`src/P2PRemote.Agent/AgentApiServer.cs:971-1108, 1182-1190`；`src/P2PRemote.Agent/HarnessApproval.cs:788-880`；`src/P2PRemote.Session/Host/HostSessionRunner.cs:140-199`；`src/P2PRemote.Host/Channel4Server.cs:184-245, 869-879, 967-969, 1188`；`src/P2PRemote.Host/CommandExecutor.cs:806-930`；`src/P2PRemote.Session/Security/AuditChain.cs`；`src/P2PRemote.Session/VideoStreamPolicy.cs`；`src/P2PRemote.Session/RemoteSessionHost.cs:322`；`src/P2PRemote.Host/AgentIndicatorWindow.xaml.cs:79-101`；`src/P2PRemote.Host/AgentConfirmWindow.xaml.cs:32-34`；`src/P2PRemote.App/Services/AgentControlService.cs:58-175, 335-395`
- 服务端（`f97e7d9`）：`server/relay/relay-server.js`（SHA-256 `b656a392…1fee` 已部署）、`server/auth/auth-server.js`（`2805d18c…47fe2`）、`server/punch/punch-server.js`（`a91d4840…ccdd3`）

---

*本报告基于 2026-12-26 最终轮独立重跑、独立脚本、Windows Session 0 实机与真实公网测试；未修改业务代码，未重启/修改线上配置；GPU 交互机未触碰。*
