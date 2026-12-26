# P2PRemote「Agent 操作」BLK-01 / BLK-03 聚焦复验报告（最终轮 R2）

- **报告日期**：2026-12-26（本地 23:05–23:40）
- **测试角色**：测试工程师（聚焦独立复验，不采信开发自测）
- **被测对象**：客户端 `feat/agent-operation-client` @ **`0e282b0`**（修复 BLK-01 CLI 审批信号量提前释放 + BLK-03 中继 100kbps 低带宽档/首帧重试）；服务端 `feat/e2e-server` @ `f97e7d9`（未变，只读/本地快照测试）；README §8.7
- **测试约束**：只测试、未改业务代码；未重启/未改配置线上服务；Windows 仅在 `8.163.29.60:22266`（Session 0）运行 Linux 发布产物（未在主机编译）；GPU 交互机 `8.163.29.60:32322` 未触碰。

---

## 1. 可发布判定

> **结论：有条件通过**
>
> - **BLK-01（CLI Harness 审批永久 403）：已关闭**（Linux + Windows Session 0，prompt/auto/deny 三模式真子进程实测通过）
> - **BLK-03（中继低带宽档/首帧重试）：已关闭**（策略/自适应/首帧状态机/重试 + 真实公网中继 200KB 大帧 16.10s 通过；直连 4K60 不降级）
> - **BLK-02（WPF Session 8 交互 + 标准用户实机）：仍阻塞**（GPU 32322 SSH 连接建立后立即关闭，仍不可达；仅 root Session 0 可用）
> - **发布条件**：若发布准入要求「交互桌面实机 + 标准用户实机签核」，则 BLK-02 未关闭前**仍视为阻塞、不宜正式全量发布**（可内部/灰度）；若允许在具备交互机后补验签核，则本构建的代码/功能/回归验收均已通过，判定为**有条件通过**。
> - 其余为已记录的真实验证限制与风险（§5），无新增代码阻塞缺陷。

---

## 2. 聚焦复验结果总览

| 项目 | 结果 | 日志（`test-reports/agent-operation-final-r2/logs/`） |
|---|---|---|
| 构建 `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误（31.3s） | `build.log` |
| SelfTest | ✅ **41/41**（含首帧状态机 8s/30s/重试、中继低带宽档、首帧重试关键帧） | `selftest.log` |
| ProtocolIT `e2e` / `cross-account` / `agent-e2e` | ✅ **33/33** / **28/28** / **18/18** | `protocolit-*.log` |
| AgentIT | ✅ **198/198**（含 `blk01-cli-approval-auto/prompt/deny`） | `agentit.log` |
| contracts | ✅ **36/36** | `contracts.log` |
| 服务端测试（`f97e7d9` 快照） | ✅ **20/20** | `server-tests.log` |
| Windows `AgentIT winsmoke`（Session 0） | ✅ **26/26**（含 `windows-blk01-cli-approval-auto/prompt/deny`） | `winsmoke.log` |
| Windows `App --smoke-test` / `Host --smoke-test` | ✅ **SMOKE PASS** / **HOST_SMOKE PASS** | `windows-smokes.log` |
| Windows `ProtocolIT live --timeout 240` | ✅ **29/29 PASS**；强制中继 200KB **16,102ms**（`path=relay`、双向 PPE1） | `protocolit-live-windows.log` |
| **BLK-01 独立真子进程测试（Linux）** | ✅ **11/11**（prompt/auto/deny + 冷却重触发 + 无 ODE） | `cli-approval-linux.log` |
| **BLK-01 独立真子进程测试（Windows Session 0）** | ✅ **11/11** | `cli-approval-windows.log` |
| **BLK-03 独立 harness（策略/自适应/首帧/审计链）** | ✅ **21/21** | `independent-harness-r4.log` |
| GPU 32322 Session 8 可达性 | ❌ 仍不可达（`Connection closed by UNKNOWN port 65535`）→ BLK-02 继续阻塞 | `gpu-32322-session8-attempt.log` |

---

## 3. BLK-01 聚焦复验（真实 `AgentCli controller` 子进程）

### 3.1 修复核对
- 新增 `src/P2PRemote.AgentCli/CliHarnessApprovalHandler.cs`：`prompt`/`auto`/`deny` 三档统一处理；信号量 `_promptLock` 为实例字段、`Dispose` 不主动 Dispose 信号量，仅退订事件并置 `_disposed`。
- `Program.cs:257-262`：`using var approvalHandler = runner.HarnessGate is { } gate ? new CliHarnessApprovalHandler(...) : null;` 位于方法作用域，生命周期覆盖 `runner.StartAsync` 与后续无限等待（原 `using var approvalLock` 在 `if` 块内提前释放的问题已消除）。
- 回归测试：`tests/P2PRemote.AgentIT/CliApprovalTests.cs`（真实子进程 + mock plaintext Auth）；AgentIT `blk01-cli-approval-auto/prompt/deny` 3 项 PASS；Windows winsmoke `windows-blk01-cli-approval-*` 3 项 PASS。

### 3.2 独立真子进程复验（`scripts/cli-approval-modes.mjs`，生产 Auth 登录 + DPAPI/明文密钥）
对每个模式独立启动 `P2PRemote.AgentCli controller --harness-approval <mode> --port 0 ...`，解析 `AGENT_API_READY`，用同一 Node 进程发起真实 HTTP 请求：

| 模式 | 验证点 | Linux | Windows Session 0 |
|---|---|---|---|
| prompt | 首请求 403 `HARNESS_APPROVAL_REQUIRED`；出现 `允许该 Harness 接入？` 提示；输入 `y` → `已允许 Harness 接入` → 重试 200；无 `ObjectDisposedException` | ✅ | ✅ |
| auto | 首请求 403；自动 `已允许 Harness 接入` → 重试 200；无 ODE | ✅ | ✅ |
| deny | 首请求 403；出现 `HARNESS_APPROVAL_REQUIRED 进程=` 并 `已拒绝本次 Harness 接入` → 仍 403；冷却 6s 后再次请求重新触发审批事件并再次拒绝（仍 403）；无 ODE | ✅ | ✅ |

结果：Linux `CLI_APPROVAL_MODES_RESULT pass=11 fail=0`；Windows 同 `pass=11 fail=0`。无永久 403（prompt/auto 批准后 200；deny 为预期 403 且可重触发）。

---

## 4. BLK-03 聚焦复验（中继低带宽档 / 首帧）

### 4.1 策略与自适应（独立 harness `logs/independent-harness-r4.log` 21/21 PASS + SelfTest 41/41）

| 验收点 | 结果 | 实测 |
|---|---|---|
| 中继初始 100kbps / 最低 64kbps / 最高 800 | ✅ | `RelayInitialBitrateKbps=100, RelayMinBitrateKbps=64, RelayMaxBitrateKbps=800`；策略 `Initial=100, Min=64, Max=800` |
| 初始档 1280×720@15 | ✅ | `Resolve("relay", 3840×2160@60)` → **1280×720@15**，`degraded=True`，Notice 含「中继低带宽档：初始 1280×720@15 / 100 kbps（自适应 64-800 kbps，帧率最低 5fps，缩放最低 25%）；上限 2560×1600@60 …（显式降级，非静默）」；`2560×1600` 源 → 1152×720@15；`1280×720@60` 请求 → 1280×720@15 |
| 绝对上限保留 | ✅ | `MaxWidth=2560, MaxHeight=1600, MaxFps=60` |
| 降档阶梯（码率→帧率→缩放） | ✅ | `100 → 70 → 64 kbps`；帧率 `15 → 10 → 5`；缩放 `100% → 75% → 50% → 25%`；到底后不再变化（`70/15/100 → 64/15/100 → 64/10/100 → 64/5/100 → 64/5/75 → 64/5/50 → 64/5/25 → 不变`） |
| 帧率档 60→30→15→10→5 | ✅ | `NextLowerFps` 序列（初始 60）：`30,15,10,5,5` |
| 缩放至 25% → 最低 320×180@5 | ✅ | `WithAdaptive(64, 5, scale 25%)` → **320×180@5**，Notice 含「实际 320×180@5（初始基准 1280×720 缩放 25%）；当前码率 64 kbps（自适应 64-800 kbps，最低 25%/5fps） · 已降级」；越界输入钳制到 64kbps / 320×180 |
| 健康上探 | ✅ | 连续健康每 5s +50kbps，最高 800kbps（独立 harness 观测 14 次上探至 800） |
| unknown 路径 fail-closed | ✅ | `Resolve("unknown",4K)` → 1280×720@15 / 100 / 64-800 / `degraded=True` / Notice 含 `fail-closed` |
| 直连 4K60 不降级 | ✅ | `Resolve("direct",3840×2160@60,20Mbps)` → 3840×2160@60、`degraded=False`、`Initial=20000`、无自适应、无提示；请求 1080p → 1920×1080 |
| 30s 首帧 / 8s 慢网 | ✅ | `FirstFrameWaitOptions.Default`: Slow=8s, Timeout=30s；状态机：9s 标记慢网；**16.3s 仍 WaitingFirstFrame 不超时**；29.9s 仍等待；30s → TimedOut；`ContinueWaiting` 撤超时面板不重置耗时；首帧到达 → Fading → Streaming |
| 6s 关键帧重试 | ✅ | `RemoteSessionController.cs:71` `FirstFrameRetryInterval = 6s`，`:144-176` 首帧等待期间周期发送 `request_keyframe` 并触发 `FirstFrameRetryRequested`；状态机 `FirstFrameRetryRequested(2)` 更新详情「已重试请求关键帧 x2（中继低带宽将自动降档）」；SelfTest「首帧等待重试关键帧（控制端周期重试/事件/降档提示）」PASS |
| `degraded` 提示 | ✅ | `hello`/`video.policy`/`display.result` 带 `degraded=true` 与低带宽可读消息（SelfTest「视频路径策略协议」PASS + 独立 harness Notice 断言）；WPF 覆盖层/顶部栏/网络胶囊显示路径/实际分辨率/码率与降级提示（代码核对；交互未验 BLK-02） |

### 4.2 真实公网中继 200KB 大帧复测
- Windows 22266（Session 0，运行 Linux 发布产物）`ProtocolIT live --timeout 240`：**`LIVE_RESULT PASS (29/29)`**。
- 强制中继：`PPE1 握手成功（中继）`，**`LARGE_FRAME bytes=200000 elapsed_ms=16102 ok=True`**（`path=relay host_ppe1=True guest_ppe1=True`），达到约 16.3s 目标（与上次 16,309ms 一致；有效吞吐约 99kbps，与 100kbps 初始档设定吻合）。
- 同账号直连 20KB：14ms；跨账号票据+PPE1 直连 20KB：10ms。

---

## 5. 回归与审计链

- **全量关键回归**：构建 0/0；SelfTest 41/41；ProtocolIT e2e 33/33、cross-account 28/28、agent-e2e 18/18；AgentIT 198/198；contracts 36/36；服务端 20/20；winsmoke 26/26；App/Host smoke PASS；live 29/29。全绿。
- **审计链（独立 harness 6 项 + 回归）**：基线 PASS（5 条）；内容篡改 FAIL；尾部截断 FAIL（`检查点与链尾不一致`）；删光日志 FAIL（`NO_ENTRIES_BUT_CHECKPOINT`）；删 checkpoint+截尾 FAIL；前缀删除 FAIL（`首条 seq=2 与检查点 firstSeq=1 不一致`）；AgentIT `r3-p0-04-*`/`r3-p1-04-*` 仍 PASS；Windows winsmoke 审计字段/脱敏/清理 PASS。

---

## 6. BLK-02 与剩余限制/风险

| 编号 | 类型 | 状态/说明 |
|---|---|---|
| **BLK-02** | **阻塞（实机验收）** | GPU 交互机 `8.163.29.60:32322` 仍不可达（SSH 连接建立后立即关闭，`logs/gpu-32322-session8-attempt.log`）→ **Session 8 WPF 交互桌面视觉/交互验收未执行**；**标准用户实机**仍无可用会话（仅 root Session 0，Session 0 下 winsmoke 普通命令 `roleAdminFirst=False roleAdminFallback=False`、`restricted-inherit`）。本轮仅 Session 0 冒烟（App `SMOKE PASS` 15 步、Host `HOST_SMOKE PASS` 9 步）。未触碰用户日常机器。 |
| LIM-01 | 限制 | 真实公网强制中继仅协议层 200KB 通过（16.1s）；Agent/视频全链路经真实中继端到端与 4K60 真实端到端仍未验证（4K60 仅策略/单测；GPU 虚拟显示不支持 4K）。 |
| LIM-02 | 限制 | 真实中继有效吞吐约 99kbps（200KB/16.1s），存在波动；首帧/视频体验依赖降档重试，交互观感未实机验证。 |
| RSK-01 | 风险 | Auth/Relay 与 GPU/构建机共置；主机级资源饥饿风险仍在；登录/注册无限速、异步 scrypt 仍耗线程。 |
| RSK-02 | 风险 | 审计 HMAC 密钥 DPAPI CurrentUser 保护，同用户可读密钥伪造链（威胁模型内）；无服务端锚定。 |
| RSK-03 | 风险 | P1-02 仅测并发 accept，未测真实静默丢包断线重连；LAN 固定端口模式单会话独占。 |
| RSK-04 | 风险 | `FullChainTests` 在 Windows 直接运行会因危险命令（`' + '`）需 `y+CONFIRM` 而失败（测试跨平台一致性，非产品缺陷）。 |
| DATA-01 | 数据 | 线上新增测试账号 `fin2_*` 及两设备（`893871560`/`502029808`，本轮）与历次测试数据；按要求待验收后由服务器构建师清理。 |

---

## 7. 发布建议与复验准入

- **代码/功能层面**：BLK-01、BLK-03 已修复并由 Linux + Windows Session 0 独立实测验证；全量回归与审计链通过；**可进入发布候选**。
- **发布条件（BLK-02）**：恢复 GPU 交互机 32322 访问后完成 Session 8 交互桌面 WPF 验收（两步/管理员确认窗、指示器 waiting/running、托盘一键停止、设置/会话/审计页、多屏、读屏）与标准用户实机验收（DEF-05 标准用户 + 审计目录回退/ACL），签核后即可转为**通过**；在此之前按“有条件通过”管理（若发布准入硬性要求交互实机签核，则维持阻塞、暂不全量发布）。
- **建议同步**：服务器构建师清理测试账号/设备；明确 Auth/Relay 主机禁止编译/重负载；如需更强不可抵赖，评估审计链远端锚定。

---

## 8. 证据索引

- 工作区：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-final-r2/`
  - 本报告：`AGENT_OPERATION_FINAL_R2_BLK_REVERIFY_REPORT.md`
  - `logs/`：`build.log`、`selftest.log`、`protocolit-e2e.log`、`protocolit-cross-account.log`、`protocolit-agent-e2e.log`、`agentit.log`、`contracts.log`、`server-tests.log`、`winsmoke.log`、`windows-smokes.log`、`protocolit-live-windows.log`、`cli-approval-linux.log`、`cli-approval-windows.log`、`independent-harness-r4.log`、`gpu-32322-session8-attempt.log`、`auth-account-create.log`
  - `scripts/`：`cli-approval-modes.mjs`、`auth-account-create.py`、`independent-harness-r4-Program.cs`、`independent-harness-r4.csproj`
- 共享路径：`/home/trae/p2premote-agent-operation/test-report/final-r2/`（同结构）+ 根目录副本 `AGENT_OPERATION_FINAL_R2_BLK_REVERIFY_REPORT.md`
- 关键代码：`src/P2PRemote.AgentCli/CliHarnessApprovalHandler.cs`、`src/P2PRemote.AgentCli/Program.cs:257-262`、`src/P2PRemote.Session/VideoStreamPolicy.cs:29-170, 172-410`、`src/P2PRemote.Session/FirstFrameWaitStateMachine.cs:18-25, 201-275`、`src/P2PRemote.Session/RemoteSessionController.cs:70-74, 144-176`、`tests/P2PRemote.AgentIT/CliApprovalTests.cs`、`tests/P2PRemote.SelfTest/VideoPolicyTests.cs`、`README.md:845-850`
- 服务端（未变）：`feat/e2e-server` @ `f97e7d9`；线上 Auth `2805d18c…47fe2`、Relay `b656a392…1fee`、Punch `a91d4840…ccdd3`

---

*本报告基于 2026-12-26 最终轮聚焦独立复验；未修改业务代码，未重启/修改线上配置；GPU 交互机未触碰。*
