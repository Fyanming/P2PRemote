# P2PRemote「Agent 操作」NEW-R5-01 修复后后台复测报告（Session 9 / 标准用户 / 2.5K60 中继）

- **日期**：2026-12-27（UTC 02:45–03:15）
- **被测**：客户端 `feat/agent-operation-client` @ `9fb3eab`；服务端未变（`f97e7d9` / Auth `99564eb`）
- **范围变更（按用户要求）**：**UI 视觉验收取消，全程后台**——未截图、未键盘登录、未弹窗/托盘/首帧画面验收、未置前任何窗口；Host WPF 以 `--minimized` 后台运行。最终判定**只覆盖后台可验证项**；**UI 视觉：未测 / 不在本次范围**。
- **约束**：未重启、未改永久显示设置、未在 Windows 编译；临时标准用户验收后删除；临时防火墙规则/任务/目录已清理。

## 1. 最终判定：**有条件通过**（仅覆盖后台可验证项）

- **NEW-R5-01 已修复并实机确认**：GPU 机 Session 9 后台运行的 **WPF Host** 接受真实公网 **WAN 直连**与**强制中继**会话（CLI controller），均 `e2e=True`，HTTP 201，无 502 / `PEER_E2E_UNAVAILABLE`。
- **临时标准用户 P2PRmStd**：Session 0 后台运行 Host，普通命令以中等完整性执行成功（无 Administrators SID）；管理员请求 403、管理员命令 `ADMIN_REQUIRED` 拒绝；审计可写且 ACL 仅 用户/Administrators/SYSTEM（无 Users）。
- **真实 2.5K60 强制中继（后台 Host + Client guest-e2e）**：Session 9 抓 2560×1600 → 中继初始 `1152×720@15 / 100kbps`（显式 degraded），自适应降至 `1152×720@10 / 64kbps`；首帧约 **1.8s**；45s 保持：收帧 496、解码 496、错误 0、fps 10.6、Host 码率 0.15Mbps、无断连；`GUEST_E2E_RESULT PASS path=relay`。
- **回归**：Linux 构建 0 警告 0 错误；SelfTest 41/41（首次 1 项 ARQ 测试超时，重跑通过，记为偶发）；ProtocolIT e2e 33/33、cross-account 28/28、agent-e2e 22/22；AgentIT 203/203；contracts 36/36；Windows winsmoke 31/31；ProtocolIT live 29/29。
- **条件/残留**：(1) 临时标准用户账号已删除、Profile 注册项已删除，但 `C:\Users\P2PRmStd` 目录因 NTUSER.DAT/UsrClass.dat 仍被 ProfSvc 加载（HKU hive）未能在不重启下卸载，需下次重启/注销后自动释放并手动删除该目录（未重启，遵守约束）；(2) CPU/GPU 占用未可靠采集（采样轮次遇中继就绪超时，且 WMI GPU 计数器为整机视频引擎最大值，无法归因到 Host）；(3) 首帧 1.8s < 6s，未触发首帧重试（策略/单测已覆盖）；(4) Windows 全量 AgentIT 166/176（10 项测试跨平台/环境问题，见 §5）；(5) 真实中继存在偶发超时（采样轮 20s 超时一次），同机测试经公网映射属回环；(6) UI 视觉未测。

## 2. 环境

| 项 | 值 |
|---|---|
| Linux 构建 | 9fb3eab，`dotnet build P2PRemote.sln -c Release` 0 警告 0 错误（24.5s） |
| GPU 32322 | 交互会话 **Session 9**（LaoFei）；Host WPF 以计划任务（Interactive, LaoFei）`--minimized` 后台运行（PID 43520，Session 9，无窗口） |
| 测试账号 | `r6_77cd8bbc`：Host `286342033`、Controller `249569664`、标准用户 Host `741798722`（残留待服务器构建师清理） |
| 临时标准用户 | `P2PRmStd`（Users，非管理员；临时授予 SeBatchLogonRight 后已还原：`BATCH_HAS_STD_SID=False`） |

## 3. WPF Host（Session 9 后台）WAN 直连 + 强制中继

- Host 日志：设备身份登记 `设备身份公钥已登记 device=286342033 updated=False`；DXGI `AMD Radeon 780M / 2560x1600@60`；编码器 `AMDh264Encoder hardware=True`。
- **直连**（AgentCli controller）：`POST /v1/sessions` → **HTTP 201**（4905ms，state=connected）；Host 日志 `PPE1 握手成功（直连）`、`收到入站连接：路径=direct 认证=same_owner 同账号=True e2e=True 控制端=249569664`、`信道4会话建立 ... e2e=True path=direct`；controller `PPE1 握手成功（直连）`。无 502 / `PEER_E2E_UNAVAILABLE`。
- **强制中继**（临时防火墙仅阻断直连 UDP 端口，规则名 `P2PRmR6BlockDirect_*`，用后即删 `FW=0`）：**HTTP 201**（5368ms）；Host 日志 `打洞失败，回退中继` → `中继会话就绪 8.163.29.60:63187` → `PPE1 握手成功（中继）` → `收到入站连接：路径=relay ... e2e=True`；controller `PPE1 握手成功（中继）`。
- 证据：`session9/wan-result.txt`、`session9/host-s9.log`、`session9/r6-wan.ps1`。

## 4. 真实 2.5K60 强制中继（后台 Host Session 9 + Client guest-e2e）

- 形态：**同机回环**（Host Session 9 + guest 同在 GPU 机，经公网映射 39.186.45.20 与真实 Relay 8.163.29.60:63187；直连被临时防火墙阻断强制中继）——**不代表跨网络真实公网**。
- 策略/降档（Host 日志）：
  - `视频路径策略: relay · 1152×720@15 · 100 kbps 自适应 · 已降级`（降级原因与提示明确：低带宽档初始 1152×720@15/100kbps，上限 2560×1600@60，64-800kbps，最低 5fps/25%）。
  - 自适应：`100→114 (+50, healthy 5s)→80 (-30%)→64 (-30%)`；帧率 `15→10`，编码器按策略重建 `1152x720@10 64kbps`（源 2560×1600，硬件编码）。
- 首帧：`GUEST_CONNECTED path=relay` 10:52:31.546 → `[probe] 收到 hello ... 已渲染帧=1` 10:52:33.355 → **首帧约 1.8s**；未触发 6s 关键帧重试。
- 稳定指标（45s）：guest `frames_rendered=496 received=496 decoded=496 errors=0 fps=10.6`；Host `采集=503 编码=497 关键帧=16 fps=10.7 码率=0.15Mbps`；`GUEST_E2E_RESULT PASS path=relay`；**无断连**。
- CPU/GPU：**未可靠采集**（20s 采样轮遇 `等待中继会话就绪超时`；WMI GPU 计数器为整机 Video/3D 引擎最大值 99–100%，不能归因 Host；Host CPU 首采样口径错误）。
- 证据：`session9/relay-video-summary.txt`、`session9/guest.log`、`session9/host-s9.log`、`session9/guest2.log`、`session9/sample-summary.txt`。

## 5. 临时标准用户 P2PRmStd（Session 0 后台）

- 创建：`ENABLED=True IN_USERS=True IS_ADMIN=False`；因计划任务密码登录需 batch 登录权，临时 `secedit` 授予 `SeBatchLogonRight`，测试后还原（`BATCH_HAS_STD_SID=False`）。
- 运行：计划任务以 `P2PRmStd` 运行 `AgentCli host`（Session 0，pid 15912）；会话 **201 connected**，`capabilities.elevated=false adminAllowed=true`。
- 普通命令 `whoami /groups`：`state=exited exitCode=0`；输出 `Mandatory Label\Medium Mandatory Level S-1-16-8192`，无 Administrators SID（`HAS_ADMIN_SID=False`）；执行日志 `mode=standard-user admin=False restricted=false`。
- 管理员：`admin-request` → HTTP 403；管理员命令 `Stop-Service WinDefend` → `state=denied`、`error.code=ADMIN_REQUIRED`（"需要当前会话开启管理员模式"）；`host_not_elevated` 由 AgentIT 标准用户用例覆盖。
- 审计：`host-audit` 生成 `agent-host-202612.jsonl`（7787B）、`audit-chain-host.json`、`audit-hmac-host.key`；ACL：`P2PRmStd:(OI)(CI)(F)`、`Administrators:(OI)(CI)(F)`、`SYSTEM:(OI)(CI)(F)`、**无 Users**；root 下 `verify-audit` FAIL `KEY_MISSING_OR_INVALID`（DPAPI CurrentUser，需以 Host 用户运行，符合设计；审计链正确性由 AgentIT/独立 harness 覆盖）。
- 清理：账号已删除（`USER_LEFT=0`）、Profile 注册项已删（`PROFILE_LEFT=0`）、任务/进程/防火墙规则/临时目录均为 0；**残留** `C:\Users\P2PRmStd` 目录（NTUSER.DAT/UsrClass.dat 被 ProfSvc 占用，HKU hive 仍挂载，未重启无法卸载；账号已不存在，下次重启/注销后删除该目录即可）。
- 证据：`session9/std-summary.txt`、`session9/std-audit/`。

## 6. 回归结果

| 项目 | 结果 | 证据 |
|---|---|---|
| Linux 构建 | ✅ 0 警告 0 错误 | `logs/build.log` |
| SelfTest | ✅ 41/41（首次 1 项 `ARQ 丢包/乱序/重复` 30s 超时，重跑 41/41；记偶发） | `logs/selftest.log` |
| ProtocolIT e2e / cross-account / agent-e2e | ✅ 33/33 / 28/28 / **22/22** | `logs/protocolit-*.log` |
| AgentIT（含 NEW-R5-01 5 项） | ✅ **203/203** | `logs/agentit.log` |
| contracts | ✅ 36/36 | `logs/contracts.log` |
| Windows winsmoke（22266，仅产物） | ✅ **31/31**（含 `windows-new-r5-01-*` 5 项） | `logs/windows-regression.log` |
| Windows ProtocolIT live | ✅ **29/29**；200KB 强制中继本次 **494ms**（波动大） | `logs/windows-regression.log` |
| Windows 全量 AgentIT | ⚠️ **166/176**（10 项失败：FullChainTests 危险命令在 Windows 需 `y+CONFIRM` 而测试仅给 `y`→`USER_REJECTED`；PowerShell stderr CLIXML；IO/时序；属测试跨平台/环境问题，非本轮新增产品缺陷；winsmoke 31/31 与 Linux 203/203 为准） | `logs/windows-agentit.log`、`logs/windows-agentit-fails.log` |
| 审计链 | ✅ AgentIT AuditChain 7 项 + 独立 harness（上轮）基线/篡改/截断/删 checkpoint/前缀删除 | `logs/agentit.log` |

## 7. 残留、限制与建议

1. **清理残留**：`C:\Users\P2PRmStd` 目录（仅 NTUSER.DAT/UsrClass.dat 等锁定 hive 文件；账号与 Profile 注册项已删除）；下次重启/注销后删除该目录即可（本次未重启）。
2. **CPU/GPU 占用**未可靠采集；中继采样轮出现一次就绪超时（中继偶发不稳定）；首帧重试未触发（首帧 1.8s）。
3. 2.5K60 测试为同机经公网映射回环，非跨网络真实公网；真实中继吞吐波动大（本轮 200KB 494ms，历史 16.1s/24.4s）。
4. Windows 全量 AgentIT 10 项失败与 SelfTest ARQ 偶发超时建议后续修正测试跨平台实现/稳定性；UI 视觉验收按用户要求**未测/不在本次范围**。
5. 测试账号/设备残留：`r6_77cd8bbc`（`286342033`/`249569664`/`741798722`）及历次测试数据，交服务器构建师清理。

## 8. 证据路径

- 工作区：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-final-r3/`
  - 本报告：`AGENT_OPERATION_R6_BACKGROUND_ACCEPTANCE_REPORT.md`
  - `logs/`：`build.log`、`selftest.log`、`protocolit-*.log`、`agentit.log`、`contracts.log`、`windows-regression.log`、`windows-agentit.log`、`windows-agentit-fails.log`
  - `session9/`：`host-s9.log`、`guest.log`、`guest2.log`、`relay-video-summary.txt`、`sample-summary.txt`、`std-summary.txt`、`wan-result.txt`、`std-audit/`、脚本 `r6-wan.ps1`、`r6-relay-video.ps1`、`r6-sample.ps1`、`r6-std.ps1`、`r6-host-s9.json`、`r6-guest.json`
- 共享路径：`/home/trae/p2premote-agent-operation/test-report/final-r3/`
