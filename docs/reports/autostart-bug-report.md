# P2PRemote「开机自启 + 无登录会话在线」缺陷审查报告

- 审查对象：`main` 提交 `61ab5cc`（功能提交 `b6a9d9f`，已合并自动更新 / 远控暂停逻辑）
- 架构基线：`docs/specs/autostart-architecture.md`（commit `afa82a0`）
- 审查日期：2026-12-28
- 审查方式：代码审查 + Linux 交叉构建 / SelfTest / ProtocolIT + 最小协议复现
- 变更范围说明：当前沙箱为浅克隆，仅含 `61ab5cc` 快照；尝试拉取 `b6a9d9f` 失败（`git fetch origin b6a9d9f` 找不到远程引用），因此未做 `b6a9d9f..61ab5cc` 逐行 diff，改为对 `61ab5cc` 完整代码按 7 个审查面逐文件核对。
- 行号基准：本报告文件行号均以 `61ab5cc` 为准。合并到最新 `origin/main`（`bb5b26d`）后，后续 diagnostics/更新页提交仅在 `HostAgent.cs`、`RemoteSessionHost.cs`、`RemoteSessionController.cs`、`SettingsViewModel.cs` 等文件追加日志/UI 代码，相关缺陷逻辑未变，行号可能整体偏移；复查时以函数名/代码片段为准。
- 标记约定：
  - **【Linux 已复现】**：已在沙箱通过可运行测试或最小复现程序验证；
  - **【代码审查，待实机验证】**：Windows 专属路径（SCM/令牌/桌面/DXGI/GDI/WPF/管道 ACL 等）无法在 Linux 实测，结论来自代码与调用链分析。

---

## 0. 结论摘要

### 0.1 阻断级（置顶）

| 编号 | 严重级别 | 问题 | 证据位置 |
|---|---|---|---|
| **AUTO-01** | **阻断级** | **同一助手世代内输入桌面切换（Default ↔ Winlogon/UAC）时，`switching → active` 状态在服务侧合并/乱序后，服务不重启视频会话、不通知控制端，助手侧又已把 `_videoActive` 置 false 且不会在 active 时恢复 → 远控视频永久冻结；且 active→active 的桌面类型/安全桌面变化不会下发 `desktop_state`/`hello`。** | `HelperDesktopHost.cs:213-233, 615-632`；`WindowsDesktopMediaService.cs:215-250, 285-305`；`RemoteSessionHost.cs:376-477`；复现见 §1 |

### 0.2 高危（P1）

| 编号 | 严重级别 | 问题 |
|---|---|---|
| AUTO-02 | 高 | 自动更新与服务模式未打通：更新只替换 GUI exe，不更新/不重启服务；服务托管远控时更新暂停/告别钩子全部空转；服务版本不参与状态校验 |
| AUTO-03 | 高 | 运行时开启开机自启：GUI 仍持本地 Host 锁，服务进入 `STANDBY`；UI 仍回读为“已启用/在线”；关闭自启后 GUI 仍保持 ServiceBacked，不再拉起本地 Host |
| AUTO-04 | 高（安全） | 服务控制管道 DACL 授予 owner 完全控制且 `approval.request` 广播给所有客户端、`approval.response` 不绑定发起连接 → owner 任意本地进程可伪造 Ask 人工确认；同时 JSON 行长度无上限 |
| AUTO-05 | 高（安全） | `%ProgramData%\P2PRemote` 下 `display-restore.json` / `service.json` / 日志 / 回退锁文件均无显式 ACL，普通用户可篡改被 SYSTEM 助手读取的显示恢复日志 |
| AUTO-06 | 高（隐私） | `DxgiDesktopCapture` 在 `ACCESS_LOST`/重建时保留 `_hasLastFrame` 与旧纹理，可能把解锁前/旧桌面帧重复输出到锁屏/UAC 安全桌面 |
| AUTO-07 | 高 | 助手 IPC 的 `desktop_state` / `video_ready` 使用 fire-and-forget `Task.Run` 无顺序保证；`VideoStart` / `VideoStop` 处理并发执行，可能乱序停止新视频 |
| AUTO-08 | 高 | SCM 安装/卸载幂等与失败回滚缺陷：重装/升级时运行中的服务不重启却报成功；启动失败回滚会删除原有服务；卸载可能把运行中服务标记待删除却返回成功 |
| AUTO-09 | 高 | `StageExecutable` 递归复制当前 exe 所在整个目录到 Program Files（单文件发布也会复制目录内全部文件/子目录），可能把用户敏感文件复制到机器级可读目录，且无原子/版本保护 |
| AUTO-10 | 高（策略绕过） | 服务模式下 `DisplayControlEnabled=false` 被 `RemoteSessionHost` 回退到 `desktopSession.DisplayControl` 绕过，显示控制仍可用 |
| AUTO-11 | 高（安全） | `--no-stage` 在生产 Broker 中可用，会把 LocalSystem 服务二进制注册到用户可写路径，存在本地提权风险 |

### 0.3 中低危（P2）

| 编号 | 严重级别 | 问题 |
|---|---|---|
| AUTO-12 | 中 | 服务模式剪贴板 Ask 确认恒拒绝（`ClipboardApprovalCallback` 固定返回 false）；助手在无远控会话时也持续轮询读取本机剪贴板并经 IPC 上报 |
| AUTO-13 | 中 | 服务模式修改 LAN 配置热更新不重启监听（仅本地模式调用 `RestartListener`），关闭 LAN/改准入策略不会立即生效 |
| AUTO-14 | 中 | `HelperSupervisor.DisposeAsync` 忽略 `_lifecycleGate.WaitAsync(2s)` 返回值仍执行 `Release()`，可能释放他人持有的互斥 |
| AUTO-15 | 中 | `WindowsDesktopMediaService.DisposeAsync` 无论显示恢复是否成功都删除 `display-restore.json`，恢复失败时丢失恢复日志 |
| AUTO-16 | 中 | GDI 回退在 bitmap 仍选入 DC 时调用 `GetDIBits`（文档要求先取消选择）；GDI 抓屏不跟随分辨率变化 |
| AUTO-17 | 中（待实机） | 助手剪贴板路径仍使用 WPF `PngBitmapEncoder` / `BitmapDecoder`，无 WPF Application 的 SYSTEM 助手是否稳定需实机验证 |
| AUTO-18 | 中低 | 服务模式 `HostAgent` 未传 `AppVersion`，`hello.version/agentVersion` 为空 |
| AUTO-19 | 中低 | `AutostartServiceBase` 多次 Stop/Shutdown/PreShutdown 时第二次处理立即上报 `STOPPED`，可能提前结束清理 |
| AUTO-20 | 中低 | 旧版计划任务/旧 GUI 使用 Local 会话互斥，与新服务 `Global\` 互斥不冲突，升级过渡期可能双 Host；回退锁文件目录无 ACL |
| AUTO-21 | 低 | `SendSAS` 以“调用无异常”视为成功，未校验特权是否已启用、暂停/非 active 态及实际策略拒绝 |
| AUTO-22 | 低 | `SessionMonitor` 忽略 `WTS_SESSION_TERMINATE` 的即时重查，仅靠 1s 轮询兜底；事件回调与轮询并发可能乱序 |
| AUTO-23 | 低 | 服务停止助手等待 2s，可能短于助手优雅清理（含显示恢复/按键释放）耗时；强杀时可能残留按键状态 |
| AUTO-24 | 低（待旧版实测） | 新 Host 对旧控制端也会在 `hello` 前先发 `desktop_state`，且 `hello.protocolVersion=2`；旧控制端兼容性需用旧版本实测确认 |

### 0.4 已核对通过的关键点（正向结论）

- 助手管道安全边界基本符合设计：`WindowsNamedPipe.CreateSystemOnly` 使用 `D:P(A;;GA;;;SY)` 且 `PIPE_REJECT_REMOTE_CLIENTS`（`WindowsNamedPipe.cs:51-91`）；`HelperPipeServer.AcceptAsync` 校验客户端 PID、SYSTEM SID、会话、`ipcVersion`、generation、session、pipeNonce、appVersion（`HelperPipeServer.cs:80-143`）；助手侧校验服务端 PID/SYSTEM/Session 0（`HelperPipeClient.cs:40-130`）。
- IPC 帧边界校验完整：magic/version/reserved/payloadLength ≤ 16 MiB，帧头非法直接断开（`HelperPipeProtocol.cs:65-66, 100-145, 165-215`）；视频/剪贴板二进制载荷有元数据与 SHA-256 校验。
- Session 0 守卫存在：`InputDesktopTracker.TryOpen`（`InputDesktopTracker.cs:55-59`）、`GdiDesktopCapture`（`GdiDesktopCapture.cs:150-153`）、`DesktopCaptureWorker`（`DesktopCaptureWorker.cs:40-43`）、`WindowsDesktopMediaService`（`WindowsDesktopMediaService.cs:64-67`）、`HelperDesktopHost`（`HelperDesktopHost.cs:59-64`）、`HelperPipeClient`（`HelperPipeClient.cs:40-48`）。
- 令牌/会话/Job 主路径符合硬约束：复制 SYSTEM 主令牌 → `SetTokenInformation(TokenSessionId)` → `CreateProcessAsUserW` 到 `WinSta0\Default` → 校验会话与 SYSTEM SID → `KILL_ON_JOB_CLOSE` Job；失败不退到 Session 0（`HelperProcessLauncher.cs:242-414`）。
- 首帧等待状态机 `WaitingForDesktop` 不触发 8s/15s 超时，恢复后重新计时（`FirstFrameWaitStateMachine.cs:229-233, 249-294`）；旧控制端无桌面收到 `error(code=desktop_unavailable)` 后断开（SelfTest/ProtocolIT 通过）。
- `SendSAS` 仅在 Session 0 调用、有限频（1 次/秒、10 次/分钟）且仅声明 `sas` 能力时 UI 可用；IPC/日志未发现传输或记录设备密钥、连接密码、token、票据、剪贴板内容、按键内容。
- 跨会话锁使用 `Global\P2PRemote.Host.<hash>`，ACL 含 SYSTEM/Administrators/owner，服务锁冲突进入 standby 不抢占（`HostInstanceLock.cs:62-169`、`ServiceHostRuntime.cs:119-150`）。
- Linux 构建与现有自动化测试全部通过（见 §3）。

---

## 1. 阻断级缺陷（置顶）

### AUTO-01 同一助手世代内桌面切换后视频永久冻结、控制端收不到桌面状态变化

- **严重级别**：阻断级
- **验证状态**：【Linux 已复现】
- **文件:行号证据**：
  - 助手侧在非 active 状态清空视频发送状态，且 active 时不恢复：
    - `src/P2PRemote.App/Autostart/HelperDesktopHost.cs:213-233`：`OnMediaStatusChanged` 中 `if (payload.State != "active") { _videoActive = false; _videoReadySent = false; _pendingFrame = null; _creditFrames = 0; _creditBytes = 0; }`；`active` 分支只发送 `DesktopState`，没有把 `_videoActive` 恢复为 true。
    - `src/P2PRemote.App/Autostart/HelperDesktopHost.cs:257-282`：`OnMediaFrameEncoded` 在 `!_videoActive || !_videoReadySent` 时直接丢帧。
  - 媒体服务在同一 `TickDesktopAsync` 内先发 `switching` 再立即启动新 worker，worker Ready 很快发 `active`：
    - `src/P2PRemote.Media.Windows/Desktop/WindowsDesktopMediaService.cs:215-250`：`SetState(Switching, "desktop_changed"); NotifyStatus();` → 停止旧 worker/输入/剪贴板 → `StartWorkerLocked()`（因媒体服务自身 `_videoActive` 仍为 true）。
    - `src/P2PRemote.Media.Windows/Desktop/WindowsDesktopMediaService.cs:285-305`：worker `Ready` 回调里 `SetState(Active, null); NotifyStatus();`。
    - `src/P2PRemote.Media.Windows/Desktop/DesktopCaptureWorker.cs:133-154`：新 worker 创建抓屏/编码器后立即触发 `StateChanged`/`Ready`。
  - 助手状态通知是 fire-and-forget，且每条都新起 `Task.Run`，无顺序保证：
    - `src/P2PRemote.App/Autostart/HelperDesktopHost.cs:232, 254, 615-632`：`_ = SendFireAndForgetAsync(...)`，内部 `Task.Run(...)`。
  - 服务侧只按“当前状态”协调，已处于流媒体且 `_videoSession` 非空、`_helloSent=true` 时对 active 不做任何处理：
    - `src/P2PRemote.Session/RemoteSessionHost.cs:376-477`：`ReconcileDesktopStateAsync` 在 `active` 分支只在 `_videoSession is null` 时 `StartVideoSessionLockedAsync`，只在 `!_helloSent` 时发送 `desktop_state + hello`；否则直接结束。`_helloSent` 只在观察到非 active 时于 442-456 行置 false。
    - `src/P2PRemote.Session/RemoteSessionHost.cs:303-319`：`OnProviderDesktopStateChanged` 仅把 `_desktopState = state` 并释放信号；`ReconcileDesktopStateAsync` 读取的是 `_provider.CurrentState`（389 行），因此 `switching → active` 连续发生时，协调器可能只看到最终 `active`。
  - 控制端对 active 状态也不会自行恢复帧消费：
    - `src/P2PRemote.Session/RemoteSessionController.cs:791-810`：`UpdateDesktopState` 非 active 置 `_acceptFrames = false`；只有 `UpdateHostHello`（778-789 行）把 `_acceptFrames = true`。
- **根因**：
  1. 助手把 `video_start` 之后的生命周期与“桌面状态 active”耦合：非 active 即永久关闭视频发送，必须依赖服务重新下发 `video_start` 才能恢复；
  2. 服务只在“观察到非 active 并执行停止视频”后才会在 active 时重新 `video_start` + `hello`，但服务对桌面状态的观测是采样式的（`_provider.CurrentState`），无法保证捕获每一个中间态；
  3. 助手状态消息与 `VideoStart/VideoStop` 处理均为异步 fire-and-forget，进一步放大了状态丢失/乱序概率；
  4. 服务在已 streaming 时对 active→active（如 `default → winlogon`、安全桌面、采集源变化、分辨率变化）没有状态同步逻辑，控制端永远不会收到新的 `desktop_state`/`hello`。
- **复现（Linux 沙箱，临时工程 `/tmp/autostart-repro`，不改仓库功能代码）**：
  - 使用真实 `RemoteSessionHost` + `RemoteSessionController` + ARQ 回环，`FakeProvider` 模拟助手：非 active 后停止发帧，只有新的 `StartVideoAsync` 才恢复（等价于 `HelperDesktopHost` 的 `_videoActive` 行为）。
  - 先建立连接并收到首帧/hello（`hellos=1`，`frames>0`），随后模拟同一会话桌面切换：
    1. 连续调用 `SetState(Switching)` 后立即 `SetState(Active(winlogon))`（服务只看到 active）；
    2. 仅调用 `SetState(Active(winlogon))`（模拟中间态丢失）。
  - 实测输出：
    ```text
    [coalesced switching->active] hellos 1->1, frames 2->2, states=[active:default]
    [active-only state change] hellos 1->1, frames 2->47, states=[active:default]
    ```
    说明：合并场景视频帧停在 2 帧不再增长且无任何新 `desktop_state`/`hello`；仅 active 场景帧虽继续但控制端完全不知道桌面已变为 `winlogon/secureDesktop=true`。
- **影响范围**：
  - 锁屏/解锁、登录界面→用户桌面、UAC 安全桌面切换等**同一助手世代**的核心路径（架构 T1/T2/T3/T8）；
  - 远控中切换后画面冻结，直到下一次助手重启/控制台会话切换/重连；安全桌面状态未同步，控制端覆盖层/输入门控与能力显示错误；
  - 若未来某路径只发 active 而不发 hello，控制端还会因 `_acceptFrames=false` 永久丢弃帧。
- **建议修复（归属：客户端开发；回归：测试）**：
  1. 服务侧 `ReconcileDesktopStateAsync` 改为对完整状态做差异协调，而不是只看 `_videoSession` 是否为空：记录已下发的 `State/DesktopKind/DesktopName/SecureDesktop/CaptureSource/HelperGeneration`，当 active 状态关键字段变化时强制重新发 `desktop_state` + `hello`，并按需重建视频会话（至少发关键帧/重置解码器）；对非 active 与 active 之间增加状态版本/序号，避免采样丢失。
  2. 助手侧将 `DesktopState`/`VideoReady`/`VideoStart`/`VideoStop` 统一进入单线程有序发送/处理队列；`VideoStart`/`VideoStop` 用串行门保证顺序。
  3. 明确 `_videoActive` 语义：同一世代 active↔active 不应停发；若因安全桌面策略必须停止，则 active 恢复时必须由服务显式 `video_start` 驱动（当前实现依赖此），并在服务侧保证一定会发；建议助手在 active 且已有有效 `video_start` 时自动恢复 `_videoActive`（或把 `video_start` 会话生命周期与桌面状态解耦，由 `video_stop` 唯一关闭）。
  4. 增加确定性测试：`switching` 与 `active` 连续/乱序/合并发送时，必须收到新的 `desktop_state`/`hello` 并恢复视频帧（现有 SelfTest 在两次状态间等待了 `WaitUntil`，未覆盖合并场景）。

---

## 2. 高危缺陷（P1）

### AUTO-02 自动更新与服务模式未打通（合并 61ab5cc 回归）

- **严重级别**：高
- **验证状态**：【代码审查，待 Windows 集成验证】
- **文件:行号证据**：
  - GUI 更新钩子直接调用 `HostViewModel`：`src/P2PRemote.App/App.xaml.cs:130-136`（`PauseForUpdateAsync` / `ResumeAfterUpdateCanceledAsync` / `BroadcastUpdateStateAsync` / `FinalizeForUpdateAsync`）。
  - `HostViewModel` 这些方法只操作本地 `_agent`，ServiceBacked 时 `_agent` 为 null 直接返回：`src/P2PRemote.App/Host/HostViewModel.cs:594-609, 612-630, 633-648, 651-666`；而 `IsSessionActive` 在 ServiceBacked 时返回服务 `HostBusy`（318 行），导致更新协调器认为存在活动会话但暂停/告别全部空转。
  - `UpdateCoordinator` 只替换当前 GUI 进程 exe：`src/P2PRemote.App/Services/UpdateCoordinator.cs:695-753`；`SelfReplacement` 仅做单文件 exe 换位/健康确认/回滚（`src/P2PRemote.Update/SelfReplacement.cs:177-260`）。
  - 服务注册指向版本目录：`src/P2PRemote.App/Autostart/AutostartServiceInstaller.cs:302-399, 613-637`；更新流程没有停服务、切服务二进制路径、重启服务、健康检查、回滚逻辑。
  - 状态回读未使用版本参数：`src/P2PRemote.App/Autostart/AutostartStatus.cs:61`（`currentVersion` 参数未被引用）；`outdated` 仅检查文件存在（118-128 行）。
  - 若 GUI 从已 staging 的 `%ProgramFiles%\P2PRemote\versions\<ver>\P2PRemote.App.exe` 启动，`UpdateCoordinator.LaunchHelperProcess` 会在同目录复制 `P2PRemote.App.updater.exe` 并替换 exe，非提权进程无写 Program Files 权限。
- **根因**：功能提交只做了“单文件 GUI 自更新”，合并后未按架构 §11.1 扩展为“停服务/停助手 → 切版本目录 → 启动服务 → 健康检查 → 失败回滚”；服务模式 Host 能力全部在服务进程内，GUI 的更新钩子没有经控制管道转发。
- **影响范围**：
  - 自动更新后 GUI 与服务/助手版本分叉；服务继续运行旧版本二进制，直到下次重装/重启；
  - 服务托管的远控会话在更新前收不到 `session.pause`/`session.updating`/`bye(updating)`，更新体验与暂停语义失效；
  - 从 Program Files 版本目录启动的 GUI 自动更新必然失败（权限）；
  - 状态页显示“已启用”但实际服务版本已过期，无法提示 NeedsAttention/RepairRequired。
- **建议修复（归属：客户端开发；更新/测试配合）**：
  1. ServiceBacked 时更新钩子经 `ServiceControlPipe` 调用服务端暂停/告别/恢复（新增 `session.pause`、`session.resume`、`updating` 控制命令，或在服务内实现更新协调）；
  2. 更新流程按架构 §11.1：暂停 SCM failure actions → 停止服务（优雅停助手/恢复显示）→ 将新版本 stage 到 `%ProgramFiles%\P2PRemote\versions\<new>` → `ChangeServiceConfigW` 切换路径 → 启动服务 → 控制管道/IPC/助手健康检查 → 失败回滚旧路径并恢复 failure actions；
  3. `AutostartStatusReader` 比较服务版本/二进制路径与当前版本，标记 `Outdated/RepairRequired`；
  4. 若 GUI 运行于受保护目录，更新必须走 UAC Broker 或明确提示不可自更新；禁止无权限时静默失败。

### AUTO-03 运行时开启自启后服务 STANDBY 且 UI 误报“已启用/在线”；关闭自启后不恢复本地 Host

- **严重级别**：高
- **验证状态**：【代码审查，待 Windows 集成验证】（逻辑可由代码直接推导）
- **文件:行号证据**：
  - 启动时只在 `MainViewModel.InitializeAsync` 调用一次 `EnsureStartedAsync`：`src/P2PRemote.App/ViewModels/MainViewModel.cs:97-106`；`HostViewModel.EnsureStartedAsync` 在 `_agent is not null` 时直接返回（`src/P2PRemote.App/Host/HostViewModel.cs:669-705`）。
  - 本地模式 `StartAgentAsync` 获取 `CrossSessionHostLock` 并启动本地 `HostAgent`：`HostViewModel.cs:1077-1152`（1086 行获取锁）。
  - 设置页开关只调用 Broker 安装/卸载并回读状态，没有通知 `HostViewModel` 交接/切换：`src/P2PRemote.App/ViewModels/SettingsViewModel.cs:285-356`。
  - 服务在锁被占用时进入 STANDBY，但 SCM 服务状态已为 RUNNING：`src/P2PRemote.App/Autostart/ServiceHostRuntime.cs:119-150`（134 行 `_serviceState = "STANDBY"`；`ServiceMain` 在 `AutostartServiceBase.cs:107-113` 已上报 Running）。
  - 状态回读只把 `helper_unavailable`/`no_desktop` 判为失败，`standby`/`unknown` 仍返回 `State=On`：`src/P2PRemote.App/Autostart/AutostartStatus.cs:215-216, 246-260`；`BuildStatusSnapshot` 在 STANDBY 时 `HelperState = "standby"`（`ServiceHostRuntime.cs:299-330`，314 行）。
  - HostView 状态文案默认把未知 helper 状态显示为“在线”：`src/P2PRemote.App/Host/HostViewModel.cs:245-264`（263 行 `_ => "服务模式 · 在线"`）。
  - 关闭自启后 `_serviceBacked` 不会复位，也不会启动本地 Host：`HostViewModel.cs:707-740`（`EnterServiceBacked` 只置 true），`CanToggleAgent` 在 ServiceBacked 时为 false（393-394 行），`Dispose`/状态循环没有回退逻辑。
- **根因**：安装服务与本地 Host 生命周期没有交接协议；服务 STANDBY 未被状态机视为异常；卸载后没有“回到本地模式”的转换。
- **影响范围**：
  - 用户在运行中的 GUI 开启开机自启后，服务因本地 Host 持锁长期 STANDBY（直到退出 GUI 才接管），但 UI 显示“已启用/在线”；
  - 用户关闭自启后，服务被停止删除，但当前 GUI 仍认为 ServiceBacked，不启动本地 Host，设备在重启 App 前无法被远控；
  - 违反架构 §7.2/§10.2“开关操作后回读真实状态、ServiceBacked 交接”的要求。
- **建议修复（归属：客户端开发）**：
  1. 安装成功（或检测到服务 Running）后，`HostViewModel` 主动停止本地 Host、释放 Host 锁并 `EnterServiceBacked`；或由服务检测锁冲突并通过控制管道通知 GUI 退出本地监听；
  2. 卸载成功后将 `HostViewModel` 切回本地模式并重新 `StartAgentAsync`；
  3. `AutostartStatusReader` 将 `serviceState=STANDBY`、`helperState=standby/unknown`（或 `helperConnected=false` 且无活动会话）映射为 `NeedsAttention`，HostView 不再显示“在线”；
  4. 在设置页提示“正在从本地模式切换到服务模式/请退出本地监听”。

### AUTO-04 服务控制管道 owner 可伪造 Ask 确认 + JSON 行长度无上限（安全）

- **严重级别**：高（安全）
- **验证状态**：【代码审查，待 Windows 集成验证】
- **文件:行号证据**：
  - 控制管道 DACL 授予 `SYSTEM + Administrators + ownerSid` 完全控制：`src/P2PRemote.App/Autostart/ServiceControlPipe.cs:101-107`。
  - 服务处理任意客户端发来的 `approval.response`，只按 `RequestId` 查 pending 并置结果：`ServiceControlPipe.cs:261-273`。
  - `RequestApprovalAsync` 将 `approval.request` 广播给所有已连接客户端：`ServiceControlPipe.cs:297-313, 316-371`（352 行 `BroadcastAsync`）。
  - 读取客户端消息使用无长度上限的 `ReadLineAsync`：`ServiceControlPipe.cs:156-194`（174 行）。
  - 服务调用点：`src/P2PRemote.App/Autostart/ServiceHostRuntime.cs:173-182`。
- **根因**：Ask 策略的安全假设是“只有本机交互用户通过 UI 确认”，但控制管道把“能连接管道”等价于“可信 UI”。任何以 owner 身份运行的本地进程都能连上管道，收到广播的 `requestId` 并回 `approval.response(approved=true)`；同时单行 JSON 无上限，可被本地进程用于内存消耗。
- **影响范围**：
  - 恶意/被控的本地用户态进程可在用户锁屏或不在电脑前时自动批准入站远控请求，绕过 `Ask` 人工确认（结合服务可在 Winlogon 抓屏/输入，风险放大）；
  - 状态查询客户端也可能收到广播的 `approval.request` 并干扰其响应解析；
  - 无界行读取可造成 SYSTEM 服务内存压力。
- **建议修复（归属：客户端开发 + 安全评审）**：
  1. 不要向所有客户端广播审批请求；为审批建立独立注册/鉴权通道（例如 GUI 启动时通过控制管道注册并获取一次性随机令牌，审批请求只发给注册连接；虽然同用户恶意进程仍可能抢先注册，但至少不能随意旁听/响应）；
  2. 更严格方案：审批 UI 由服务在目标用户会话以受控方式拉起/使用 `WTSSendMessage` 或独立安全桌面确认，避免 owner 普通进程直接回执；
  3. 对控制管道消息增加最大长度（如 64 KiB）与超时；限制每客户端请求速率；将 `approval.response` 绑定到接收请求的连接（连接标识/随机 nonce）；
  4. 安全文档明确 `Ask` 对同用户恶意进程不构成强安全边界。

### AUTO-05 `%ProgramData%\P2PRemote` 文件/目录无显式 ACL，SYSTEM 助手读取可被普通用户篡改的恢复日志

- **严重级别**：高（安全/权限边界）
- **验证状态**：【代码审查，待 Windows 权限实测】
- **文件:行号证据**：
  - `DisplayRestoreJournal.DefaultPath` 指向 `%ProgramData%\P2PRemote\display-restore.json`：`src/P2PRemote.Media.Windows/Desktop/DisplayRestoreJournal.cs:28-39`；`Save` 仅 `Directory.CreateDirectory` + 写文件（41-59 行），无 ACL 设置。
  - 助手启动时 `WindowsDisplayController` 构造函数直接读取并恢复：`src/P2PRemote.Media.Windows/WindowsDisplayController.cs:134-148`（143 行 `TryRecover`）；恢复逻辑会把记录中的 `Width/Height/RefreshHz/DeviceName` 传给 `ChangeDisplaySettingsExW`（`DisplayRestoreJournal.cs:131-168`）。
  - 其他 ProgramData 文件同样无 ACL：`ServiceLog.Create`（`src/P2PRemote.App/Autostart/ServiceLog.cs:33-48`，轮转删除/移动同目录文件 68-78 行）、`AutostartServiceInstaller.MetadataPath/WriteMetadata`（`AutostartServiceInstaller.cs:648-685`）、`WriteLastBrokerError`（701-730 行）、回退锁文件目录（`src/P2PRemote.App/Host/HostInstanceLock.cs:129-146`）。
  - 全仓库未发现对 `%ProgramData%\P2PRemote` 设置 `FileSecurity/DirectorySecurity` 或显式 ACL 的代码。
- **根因**：实现依赖 ProgramData 继承 ACL，未按架构 §4.6/§7.2 要求显式设置 `SYSTEM/Administrators` 可写、owner 只读。若目录/文件继承允许普通用户创建/修改，则用户可预先放置/替换 `display-restore.json`，诱导 SYSTEM 助手在启动/恢复时执行任意显示模式变更；日志/错误文件/元数据也可被篡改或用于 reparse/hardlink 滥用。
- **影响范围**：本地低权限用户可影响 SYSTEM 助手显示控制行为、伪造 UI 错误信息、篡改服务元数据/日志；违反最小权限与文件 ACL 设计。
- **建议修复（归属：客户端开发/服务安装器）**：
  1. 安装时或服务首次启动时以 SYSTEM/管理员创建 `%ProgramData%\P2PRemote` 及子目录，显式 DACL：SYSTEM/Administrators 完全控制，owner 只读（日志/状态），拒绝其他用户写入；禁止继承未授权 ACE；
  2. `display-restore.json` 校验字段范围，且 `DeviceName` 必须匹配当前枚举到的显示设备；读取前验证文件所有者为 SYSTEM/Admin（可用 `File.GetAccessControl` 或打开时限制）；
  3. 对日志/元数据使用受保护目录内原子写入；避免跟随符号链接/重解析点。

### AUTO-06 `DxgiDesktopCapture` 在 `ACCESS_LOST`/重建时保留上一帧，可能跨锁屏/安全桌面重放旧画面

- **严重级别**：高（隐私/画面正确性）
- **验证状态**：【代码审查，待实机验证】
- **文件:行号证据**：
  - `CaptureAsync` 收到 `DXGI_ERROR_ACCESS_LOST` 时只 `ResetDuplication()` + 触发 `DuplicationLost`，不清 `_hasLastFrame`：`src/P2PRemote.Media.Windows/DxgiDesktopCapture.cs:122-133`。
  - `ResetDuplication` 明确保留 `_bgraTexture/_hasLastFrame`：`DxgiDesktopCapture.cs:349-356`（注释“保留 _bgraTexture/_hasLastFrame：ACCESS_LOST 重建后无需等待新桌面帧即可继续输出上一帧”）。
  - `EnsureDuplication` 在分辨率不变时保留旧纹理与 `_hasLastFrame`：`DxgiDesktopCapture.cs:329-339`。
  - `WaitTimeout` 分支在 `RepeatLastFrameOnTimeout=true` 时直接返回上一帧纹理：`DxgiDesktopCapture.cs:97-119`。
  - 上层 `DesktopCaptureWorker` 收到 `DuplicationLost` 只在下一帧重建编码器，不清理抓屏旧帧：`src/P2PRemote.Media.Windows/Desktop/DesktopCaptureWorker.cs:174-210, 298-301`。
- **根因**：架构 §4.1/§4.3 明确要求“输入桌面切换、DXGI 重建、助手重启必须清空 `hasLastFrame`”，但 DXGI 实现选择跨 `ACCESS_LOST` 保留旧纹理以“画面保持”。在锁屏/UAC/显示模式切换的竞态窗口内（tracker 200ms 轮询尚未切 worker，或 ACCESS_LOST 先于桌面名变化），会把旧桌面帧继续编码发送到控制端/安全桌面。
- **影响范围**：锁屏瞬间可能短暂看到解锁前桌面内容；解锁后可能看到锁屏旧帧；违反“不输出旧帧/黑帧”和隐私要求（尤其 Winlogon/UAC 安全桌面）。
- **建议修复（归属：客户端开发 - Media.Windows；回归：WindowsIT）**：
  1. `ACCESS_LOST`/`ResetDuplication`/桌面世代切换时强制 `_hasLastFrame=false` 并清空纹理（或至少禁止重复旧帧，直到本世代拿到首帧）；
  2. 暴露 `ResetForDesktopSwitch()` 由 `DesktopCaptureWorker`/媒体服务在切换时调用；`RepeatLastFrameOnTimeout` 仅在“同一桌面世代且已成功抓取过帧”时生效；
  3. 增加测试/日志字段 `RebuildCount/DesktopGeneration/CaptureSource`，实机验证锁屏→解锁、UAC 前后不会出现旧帧。

### AUTO-07 助手 IPC 状态/视频消息乱序与 `VideoStart/VideoStop` 并发竞态

- **严重级别**：高
- **验证状态**：【代码审查，待实机/压力验证】
- **文件:行号证据**：
  - `HelperDesktopHost.OnMediaStatusChanged` 每次状态变化都 fire-and-forget 新 `Task.Run` 发送：`src/P2PRemote.App/Autostart/HelperDesktopHost.cs:213-233, 615-632`；`OnMediaMetadataChanged` 同样（235-255 行）。
  - `OnServiceFrame` 对 `VideoStart`/`VideoStop` 直接 `_ = HandleVideoStartAsync(...)` / `_ = HandleVideoStopAsync(...)` 并发启动，未 await/串行：`HelperDesktopHost.cs:311-324`；两个方法各自读写 `_videoGate` 并调用 `_media.HandleVideoStartAsync/HandleVideoStopAsync`（381-451 行）。
  - 媒体服务 `HandleVideoStartAsync`/`HandleVideoStopAsync` 共用 `_lifecycleGate`，但调用顺序取决于上述并发任务调度：`src/P2PRemote.Media.Windows/Desktop/WindowsDesktopMediaService.cs:364-431`。
- **根因**：IPC 读循环按序接收帧，但处理函数异步 fire-and-forget，且状态发送另起线程池任务；Windows 线程池不保证 FIFO。服务在 `switching → active` 恢复时会连续发送 `VideoStop`（旧会话 Dispose）与 `VideoStart`（新会话 Start），可能出现：
  - 助手收到 `VideoStop` 后启动的异步处理晚于 `VideoStart` 执行 → 新视频被停止，服务等待帧但助手 `_videoActive=false`；
  - `active` 状态帧先于 `switching` 到达服务 → 服务最终停在 `switching` 状态或反之，造成覆盖层卡住/视频状态错乱。
- **影响范围**：桌面切换/会话切换/手动重启助手/更新后恢复时，视频可能无法恢复、覆盖层卡住、助手与服务的视频状态不一致；与 AUTO-01 叠加放大。
- **建议修复（归属：客户端开发）**：
  1. 助手侧为所有控制面 IPC 消息建立单一串行发送队列（`Channel<HelperPipeFrame>` + 单消费者），保证 `desktop_state/video_ready/error` 严格按产生顺序写出；
  2. 服务帧处理使用串行队列（或对 `VideoStart/VideoStop/Shutdown` 加异步锁/序号），确保先入帧先处理，旧序号帧丢弃；
  3. `VideoStart/VideoStop` 携带 session/video generation，助手拒绝过期控制命令。

### AUTO-08 SCM 安装/卸载幂等、运行中服务升级与失败回滚缺陷

- **严重级别**：高
- **验证状态**：【代码审查，待 Windows SCM 实测】
- **文件:行号证据**：
  - `Install` 创建/更新服务后直接 `StartServiceW`，把 `ERROR_SERVICE_ALREADY_RUNNING(1056)` 当成功：`src/P2PRemote.App/Autostart/AutostartServiceInstaller.cs:340-399`（378-386 行）；随后 `WaitForState(Running)` 对已运行服务立即返回成功（387-392 行）。运行中的旧进程不会加载新二进制，但安装返回成功、元数据写成新版本。
  - 启动失败回滚调用 `RollbackService` 直接停止并 `DeleteService`：`AutostartServiceInstaller.cs:496-515`；对“原本已存在”的服务也会被删除。
  - 卸载时若 `QueryServiceStatusEx` 失败则跳过停止；`ControlService` 返回值未检查；对运行中服务 `DeleteService` 会成功“标记待删除”并返回 true，函数仍返回 `Ok=true, STOPPED`：`AutostartServiceInstaller.cs:411-494`（444-477 行）。
  - 卸载先删除旧任务再处理服务：423 行；服务卸载失败时旧任务已被删。
- **根因**：缺少“服务是否原本存在/是否运行”的状态机；SCM 的“标记待删除/已运行”语义未被区分；回滚范围未区分新建与既有服务。
- **影响范围**：
  - 升级/修复/重装服务时 UI 报成功但仍在跑旧二进制（与 AUTO-02 叠加）；
  - 安装启动失败会误删用户原有可用服务；
  - 卸载报成功但服务仍在运行并处于 `MARKED_FOR_DELETE`，之后重装失败 `Win32=1072`，需重启机器；
  - 旧计划任务被提前删除，无法回退。
- **建议修复（归属：客户端开发 - Installer；回归：WindowsIT）**：
  1. `Install` 先 `Query`：若已存在且运行，先优雅 `ControlService(STOP)` 并等待 `STOPPED`（超时给明确错误），再 `ChangeServiceConfig` + `StartService`；若已是同一二进制/版本且健康可幂等返回；
  2. 记录 `createdNew`，`RollbackService` 仅删除本次新建的服务；既有服务启动失败应恢复原配置/原状态；
  3. `Uninstall` 检查 `ControlService` 结果并强制等待 `STOPPED`；`QueryServiceStatusEx` 失败时返回错误而不是继续 `DeleteService`；处理 `ERROR_SERVICE_MARKED_FOR_DELETE` 并提示重启；
  4. 旧任务清理放在服务卸载成功之后（或保留回滚）。

### AUTO-09 `StageExecutable` 递归复制整个源目录（含用户文件）到 Program Files，无原子/校验保护

- **严重级别**：高（隐私/安装可靠性）
- **验证状态**：【代码审查，待 Windows 安装实测】
- **文件:行号证据**：
  - `StageExecutable` 对 `sourceDir` 执行 `Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)` 并全部复制到 `%ProgramFiles%\P2PRemote\versions\<version>`：`src/P2PRemote.App/Autostart/AutostartServiceInstaller.cs:613-637`（624-634 行）。
  - 项目明确为单文件自包含发布：`src/P2PRemote.App/P2PRemote.App.csproj`（`PublishSingleFile=true`、`IncludeNativeLibrariesForSelfExtract=true`）。
  - 架构 §7.2 要求“单文件发布则仅 exe；多文件发布则整目录”，且需校验 hash/版本、原子切换。
- **根因**：未区分单文件/多文件发布形态，直接以“当前 exe 所在目录”为发布目录；若用户从下载目录/桌面运行 exe，会把该目录下所有个人文件、子目录一并复制到机器级 `Program Files`（Users 默认可读）。
- **影响范围**：
  - 隐私/数据泄露：用户桌面/下载目录文件被复制到所有本地用户可读的 Program Files 目录；
  - 磁盘/时间开销大，可能因权限/占用/空间失败；
  - 目标版本目录直接覆盖复制，非原子；若服务正从该目录运行，覆盖 exe 会失败或留下半更新目录；
  - 复制整个目录还可能把无关 `.updater.exe`、日志、配置、临时文件带入稳定目录。
- **建议修复（归属：客户端开发 - Installer）**：
  1. 单文件发布仅复制当前 exe（或识别发布清单/固定伴随文件列表），多文件发布仅复制明确清单；
  2. 先复制到 `versions\<version>.staging-<guid>`，校验 SHA-256/文件列表后原子重命名为 `versions\<version>`；已存在且校验一致则复用，不一致且被占用时报错；
  3. 复制前校验源路径，禁止把用户目录其他文件带入；目标目录 ACL 仅 Admin/SYSTEM 可写。

### AUTO-10 服务模式绕过 `DisplayControlEnabled=false` 配置

- **严重级别**：高（策略绕过）
- **验证状态**：【代码审查，待实机/单测验证】
- **文件:行号证据**：
  - `HostAgent` 服务模式在配置关闭时传 `display = null`：`src/P2PRemote.Session/Host/HostAgent.cs:294`。
  - `HostSessionRunner` 将 `_options.DisplayControl`（此时 null）传给 `RemoteSessionHostOptions.DisplayControl`：`src/P2PRemote.Session/Host/HostSessionRunner.cs:117-125`。
  - `RemoteSessionHost` 构造函数却回退到 `_desktopSession.DisplayControl`：`src/P2PRemote.Session/RemoteSessionHost.cs:143-146`（145 行 `_displayControl = displayControlOverride ?? _desktopSession.DisplayControl;`）。
  - `IpcDesktopSession.DisplayControl` 永远返回非空 `IpcDisplayController`：`src/P2PRemote.App/Autostart/IpcDesktopMediaProvider.cs:20-30`。
  - 本地模式 `LocalDesktopMediaAdapter` 的 DisplayControl 为 null，故本地模式不受影响。
- **根因**：用 `null` 同时表达“未指定（使用默认）”和“显式禁用”，服务模式回退逻辑覆盖了禁用配置。
- **影响范围**：被控端在设置中关闭显示控制（`DisplayControlEnabled=false`）后，服务模式下控制端仍可调用 `display.request` 修改被控端分辨率/关闭显示器，策略失效。
- **建议修复（归属：客户端开发）**：
  1. `RemoteSessionHostOptions` 增加 `bool DisplayControlSpecified`/`UseDesktopSessionDisplayControl` 或让 `HostSessionRunner` 直接显式传最终 `IHostDisplayController?` 且禁用时不回退；
  2. 服务模式在 `HostAgent` 层即拒绝 `display.request`（`IpcDisplayController` 也检查配置）；
  3. 添加单测：`DisplayControlEnabled=false` + service provider 时 `display.request` 返回明确错误。

### AUTO-11 `--no-stage` 允许把 LocalSystem 服务二进制注册到用户可写路径（提权风险）

- **严重级别**：高（安全）
- **验证状态**：【代码审查，待 Windows 实测】
- **文件:行号证据**：
  - `AutostartArguments.Parse` 接受 `--no-stage`：`src/P2PRemote.App/Autostart/AutostartArguments.cs:168-170`。
  - `AutostartServiceInstaller.Install` 在 `noStage` 时直接把当前 `sourceExe` 全路径注册为服务二进制：`src/P2PRemote.App/Autostart/AutostartServiceInstaller.cs:313-328`（322 行）。
  - `AutostartBroker.RunInstall` 将 `args.NoStage` 透传：`src/P2PRemote.App/Autostart/AutostartBroker.cs:58-63`。
- **根因**：Broker 以管理员 UAC 运行，但未校验最终服务二进制目录是否仅管理员/SYSTEM 可写；`--no-stage` 作为调试开关保留在发布产物中。
- **影响范围**：若以 `--no-stage` 从用户可写目录（Downloads/Desktop）安装，普通用户可直接替换该 exe，服务下次启动/重启时以 LocalSystem 执行任意代码，造成本地提权；即使不传 `--no-stage`，若 `StageExecutable` 的目标/源被替换（见 AUTO-09）也有风险。
- **建议修复（归属：客户端开发 - Installer）**：
  1. 发布版移除或默认拒绝 `--no-stage`（仅显式开发环境变量/编译符号允许）；
  2. 安装前校验服务 exe 所在目录 ACL：仅 SYSTEM/Administrators 可写（如检查 `DirectoryInfo` 的 ACL 或强制要求位于 `%ProgramFiles%`）；
  3. 安装后回读 `lpBinaryPathName` 并再次校验路径/ACL；对源文件计算并校验哈希。

---

## 3. 中低危缺陷（P2）

### AUTO-12 服务模式剪贴板 Ask 恒拒绝；助手无会话时仍持续读取本机剪贴板

- **严重级别**：中
- **验证状态**：【代码审查，待实机验证】
- **文件:行号证据**：
  - 服务模式固定拒绝剪贴板确认：`src/P2PRemote.App/Autostart/ServiceHostRuntime.cs:183` `ClipboardApprovalCallback = _ => Task.FromResult(false)`。
  - 跨账号默认剪贴板策略为 Ask：`src/P2PRemote.Session/Host/HostAgent.cs:669-677`（`ClipboardPolicy` Auto 时 `info.SameAccount ? Allow : Ask`），`HostSessionRunner.cs:77-98` 传入；因此跨账号剪贴板在默认配置下永远被拒。
  - 助手 ack 硬编码 `ClipboardEnabled = true`：`src/P2PRemote.App/Autostart/HelperPipeServer.cs:146-154`（153 行）。
  - 媒体服务在输入桌面变化时无条件启动输入/剪贴板线程，不依赖是否有已授权会话：`src/P2PRemote.Media.Windows/Desktop/WindowsDesktopMediaService.cs:237-238, 614-637`；剪贴板线程每 600ms 读取本机剪贴板并上报：`WindowsDesktopMediaService.cs:639-712`（652-698 行）。
- **根因**：服务模式只实现了主机准入 Ask 转发，未实现剪贴板 Ask 转发；助手未感知远端会话/策略状态，启动即持续采集剪贴板。
- **影响范围**：
  - 跨账号剪贴板功能在服务模式下默认不可用（仅显式 Allow 可用）；
  - 隐私/合规：无任何远程会话或策略 Off 时，SYSTEM 助手仍周期读取用户剪贴板内容并通过 IPC 传给服务（服务侧虽可能丢弃），与“最小必要/无会话不采集”原则不符。
- **建议修复（归属：客户端开发）**：
  1. 为剪贴板 Ask 增加经控制管道的审批转发（或在服务模式明确策略为拒绝并调整默认文案/提示）；
  2. 助手剪贴板/输入线程按服务下发的 `session_config`（是否活跃会话/策略开关）启停；`HelperPipeServer` ack 传真实配置而非硬编码 true；
  3. 会话结束/策略 Off 时停止轮询并清空内存状态。

### AUTO-13 服务模式 LAN 配置热更新不重启监听

- **严重级别**：中
- **验证状态**：【代码审查，待实机验证】
- **文件:行号证据**：
  - GUI 保存设置时仅在本地模式调用 `RestartListener`：`src/P2PRemote.App/Host/HostViewModel.cs:1049-1053`（1052 行 `if (lanChanged && !_serviceBacked) _agent?.RestartListener();`）。
  - 服务模式只发送 `config.changed`：`HostViewModel.cs:808-820` → `ServiceControlPipe.cs:242-254` → `ServiceHostRuntime.cs:235-245` 调用 `_agent.ReloadConfig(reloaded)`。
  - `HostAgent.ReloadConfig` 只在设备身份变化或策略 Off 时取消监听/断开会话：`src/P2PRemote.Session/Host/HostAgent.cs:108-132`；LAN 相关字段（`LanMode/LanAdmissionPolicy/LanPort/LanBindAddress` 等）变化不会重启 listener/重建 endpoint。
  - `ServiceControlPipe` 没有 `restart_listener` 命令。
- **根因**：LAN 监听参数在 `HostAgent` 循环进入 `AcceptOnEndpointAsync` 前构建，`ReloadConfig` 未处理 LAN 变化；本地模式靠 GUI 主动 `RestartListener`，服务模式没有对应路径。
- **影响范围**：服务模式下修改 LAN 开关/准入策略/端口后不生效，直到当前会话结束或服务重启；关闭 LAN 或收紧准入策略不能立即生效，存在策略滞后。
- **建议修复（归属：客户端开发）**：
  1. `HostAgent.ReloadConfig` 比较 `BuildLanOptions` 关键字段，变化时 `CancelListener()`（或提供 `RestartListener` 经控制管道转发）；
  2. 添加测试：ServiceBacked 下修改 `LanMode=off` 立即停止 LAN 监听。

### AUTO-14 `HelperSupervisor.DisposeAsync` 忽略 `_lifecycleGate` 等待超时仍 Release

- **严重级别**：中
- **验证状态**：【代码审查】
- **文件:行号证据**：`src/P2PRemote.App/Autostart/HelperSupervisor.cs:849-868`：
  ```csharp
  try { await _lifecycleGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
  catch { }
  try { ... StopHelperAsync(...) ... }
  finally { _lifecycleGate.Release(); }
  ```
  `SemaphoreSlim.WaitAsync(TimeSpan)` 返回 bool；超时返回 false 不抛异常，代码未判断仍执行 `Release()`。
- **根因**：未记录是否真正获取到信号量；超时后 `Release()` 会把计数从 0 增到 1，破坏互斥。
- **影响范围**：服务停止/会话切换与 `HandleActiveSessionChangedAsync`/`TryLaunchHelperAsync` 并发时，`DisposeAsync` 可能释放别人持有的 gate，导致 StopHelper 与 TryLaunch 并发执行、助手双启动/孤儿进程/状态错乱。
- **建议修复**：记录 `bool acquired = await _lifecycleGate.WaitAsync(...)`，仅 `if (acquired) Release()`；超时记录日志并依赖 Job 兜底。

### AUTO-15 `WindowsDesktopMediaService.DisposeAsync` 无条件删除 `display-restore.json`

- **严重级别**：中
- **验证状态**：【代码审查，待实机故障注入验证】
- **文件:行号证据**：`src/P2PRemote.Media.Windows/Desktop/WindowsDesktopMediaService.cs:909-927`：
  ```csharp
  await _display.RestoreAsync().ConfigureAwait(false);
  await _display.SetMonitorOffAsync(false).ConfigureAwait(false);
  ...
  DisplayRestoreJournal.Delete(_journalPath);
  ```
  `RestoreAsync`/`SetMonitorOffAsync` 返回的 `DisplayOperationResult.Ok` 被忽略；`WindowsDisplayController.DisposeAsync` 自身只在 `!_modeApplied && !_monitorOffApplied` 时删除（`WindowsDisplayController.cs:515-536`），但媒体服务已无条件先删。
- **根因**：恢复失败未保留恢复日志，破坏“失败保留日志重试”的设计（`DisplayRestoreJournal.TryRecover` 明确失败时保留日志，见 `DisplayRestoreJournal.cs:119-127`）。
- **影响范围**：助手正常退出时若显示恢复失败（驱动/模式暂不可用），恢复日志被删，后续助手/服务重启无法恢复原分辨率或显示器点亮，可能永久改变用户显示设置。
- **建议修复**：仅当 `RestoreAsync().Ok` 且 `SetMonitorOffAsync(false).Ok` 时删除日志；否则保留日志并记录错误，由下次 `TryRecover` 重试。

### AUTO-16 GDI 回退：`GetDIBits` 在 bitmap 仍选入 DC 时调用；不跟随分辨率变化

- **严重级别**：中
- **验证状态**：【代码审查，待实机/驱动验证】
- **文件:行号证据**：
  - `src/P2PRemote.Media.Windows/GdiDesktopCapture.cs:88-106`：`SelectObject(memDc, bitmap)` 后直接 `GetDIBits(memDc, bitmap, ...)`，直到 finally（115-128 行）才 `SelectObject(memDc, oldObj)`。MSDN 要求调用 `GetDIBits` 时 bitmap 不得选入 DC。
  - `GdiDesktopCapture` 构造时固定 `_rawWidth/_rawHeight` 和 `Format`：`GdiDesktopCapture.cs:148-168`；`CaptureAsync` 始终按旧尺寸抓取（174-206 行），`DesktopCaptureWorker` 只在 `raw.Width/Height` 变化时重建编码器（`DesktopCaptureWorker.cs:174-205`），GDI 的 `raw` 尺寸永不变化。
- **根因**：GDI 回退实现沿用了旧单进程代码，未按桌面切换/分辨率变化模型改造。
- **影响范围**：
  - 部分驱动/安全桌面下 `GetDIBits` 可能返回 0，导致 GDI 回退不可用（架构 R3 风险）；
  - GDI 回退期间分辨率变化不会重建抓屏/编码器，画面可能裁剪、错位或保持旧尺寸，直到桌面切换/助手重启。
- **建议修复**：`GetDIBits` 前先 `SelectObject(memDc, oldObj)` 恢复，再调用；GDI 每帧或通过 `GetSystemMetrics` 变化检测重建 `GdiDesktopCapture`/通知 worker 重建；实机验证 GDI 锁屏/UAC 场景。

### AUTO-17 助手剪贴板路径仍依赖 WPF 图像编解码（待实机验证）

- **严重级别**：中（待实机确认）
- **验证状态**：【代码审查，待 Windows 实机验证】
- **文件:行号证据**：
  - `src/P2PRemote.Media.Windows/WindowsHostMedia.cs:5-6` 引入 `System.Windows.Media` / `System.Windows.Media.Imaging`；`ConvertDibToPng` 使用 `BitmapSource.Create` + `PngBitmapEncoder`（562-567 行）；`ConvertPngToDib` 使用 `BitmapDecoder.Create`（575 行）。
  - 助手侧 `WindowsDesktopMediaService.ClipboardThreadMain` 直接调用 `WindowsClipboardBridge.TryReadLocalPayload/ApplyToLocalClipboard`（`WindowsDesktopMediaService.cs:639-712`），未走 WIC；虽然剪贴板线程设置为 STA（`WindowsDesktopMediaService.cs:623-634`），但助手进程不创建 WPF `Application`/Dispatcher（架构 R12 明确要求改 WIC 或专用 STA）。
- **根因**：实现未按架构 §4.5/R12 替换 WPF PNG 编解码。
- **影响范围**：SYSTEM 助手无 WPF Application 时，剪贴板图片同步可能抛异常/失败（文本不受影响），或加载不必要 WPF UI 组件增加攻击面/启动开销；需在真实 Windows 上验证。
- **建议修复**：使用 WIC（`IWICImagingFactory`）或纯 P/Invoke 实现 DIB↔PNG；若保留 WPF，需在 WindowsIT 中覆盖助手进程剪贴板图片双向测试并确认无 Dispatcher 依赖。

### AUTO-18 服务模式 `hello` 缺少版本信息

- **严重级别**：中低
- **验证状态**：【代码审查】
- **文件:行号证据**：`src/P2PRemote.App/Autostart/ServiceHostRuntime.cs:168-186` 构造 `HostAgentOptions` 未设置 `AppVersion`；`src/P2PRemote.Session/Host/HostAgent.cs:733-740` 传入 `AppVersion = _options.AppVersion`；`RemoteSessionHost.SendHelloLockedAsync` 写入 `Version = _options.Version, AgentVersion = _options.Version`（`RemoteSessionHost.cs:1001-1019`）。对比本地模式 `HostViewModel.cs:1108` 设置了 `BuildInfo.Version`。
- **影响范围**：服务模式下 `hello.version/agentVersion/minVersion` 为空，控制端版本展示、更新兼容判断/诊断信息缺失；与服务自动更新版本检测叠加。
- **建议修复**：`ServiceHostRuntime` 传 `AppVersion = _version`（或 BuildInfo.Version）。

### AUTO-19 `AutostartServiceBase` 多次停止请求提前上报 `STOPPED`

- **严重级别**：中低
- **验证状态**：【代码审查，待 Windows SCM 实测】
- **文件:行号证据**：`src/P2PRemote.App/Autostart/AutostartServiceBase.cs:127-152`：每次 Stop/Shutdown/PreShutdown 都新起 `Task.Run`；`ServiceHostRuntime.StopAsync` 在 `_stopping` 已为 1 时立即返回（`ServiceHostRuntime.cs:61-66`）；该任务 `finally` 立即 `SetState(Stopped)` + `_stopEvent.Set()`。
- **根因**：未串行化停止流程；后续停止请求直接返回并提前标记服务停止。
- **影响范围**：SCM 在 PreShutdown/Shutdown 连续下发时可能认为服务已停止，实际首次清理（断会话、停助手、恢复显示、释放端点/锁）仍在进行，可能导致服务被强杀、卸载/重启竞态。
- **建议修复**：使用单次停止任务/`TaskCompletionSource`，仅当清理任务完成才上报 `STOPPED`；后续停止请求等待同一任务。

### AUTO-20 旧版本迁移双 Host 锁不互斥；回退锁文件目录无 ACL

- **严重级别**：中低
- **验证状态**：【代码审查，待升级场景实测】
- **文件:行号证据**：
  - 旧 `NamedMutexLock` 使用 Local 会话命名空间 `P2PRemote.Host.*`（`src/P2PRemote.App/Host/HostInstanceLock.cs:10-60, 171-180`）；新 `CrossSessionHostLock` 使用 `Global\P2PRemote.Host.*`（62-169 行、180 行）。旧版 GUI/旧 `P2PRemote-HostAgent` 计划任务运行中的进程不会与新服务互斥。
  - 安装服务后才 `LegacyTaskMigration.Delete()`（`AutostartServiceInstaller.cs:393-398`）；没有检测/等待旧进程退出或提示；服务锁冲突只进入 standby（`ServiceHostRuntime.cs:119-150`），若旧进程持 Local 锁，服务可同时拿到 Global 锁并启动 HostAgent，出现双监听/端口冲突。
  - 回退锁文件目录 `%ProgramData%\P2PRemote\instances` 无显式 ACL（`HostInstanceLock.cs:129-146`）。
- **影响范围**：从旧版本（AtLogOn 计划任务或旧 GUI Host）升级时可能短暂双 Host/Punch 双注册/UDP 47820 冲突；回退锁文件可被本地用户抢占造成服务长期 standby（DoS）。
- **建议修复**：
  1. 安装/启动服务前检测旧任务/旧进程并提示用户退出；新服务兼容尝试获取旧 Local 互斥（或迁移期同时检查）；文档化升级步骤；
  2. 回退锁目录显式 ACL（SYSTEM/Admin 写，owner 读/受限）；避免用户预先创建锁文件。

### AUTO-21 `SendSAS` 成功判定过宽、未覆盖暂停/非 active/特权未启用

- **严重级别**：低
- **验证状态**：【代码审查，待实机验证】
- **文件:行号证据**：
  - `src/P2PRemote.App/Autostart/SendSasNative.cs:16-46`：仅检查 Session 0 + P/Invoke 无异常即返回 `Ok=true`；`SendSAS` 返回 void，无法区分策略禁用/实际未触发。
  - 特权启用只发生在 `HelperProcessLauncher.EnablePrivileges`（`HelperProcessLauncher.cs:416-455`）；若从未启动助手（无控制台会话/启动失败），服务 token 的 `SeTcbPrivilege` 等可能未启用，`SendSAS` 可能无效但仍回报成功。
  - `RemoteSessionHost.HandleInputSasAsync`（`RemoteSessionHost.cs:879-932`）只检查 provider 能力、inputEnabled、限频；未检查 `_pauseState.IsPaused` / `_desktopState.IsActive` / 观看模式（Host 侧无观看态信息）。
- **影响范围**：用户点击 Ctrl+Alt+Del 显示成功但实际未触发安全桌面（尤其在策略禁用或等待桌面时）；暂停/切换期间仍可触发 SAS。
- **建议修复**：服务启动时统一启用所需特权并检查结果；SAS 调用前校验桌面状态/暂停态/控制权限；无法确认时返回失败或在文档/UI 标注“已调用（系统策略可能禁止）”；实机验证 Win11 家庭版/专业版策略。

### AUTO-22 `SessionMonitor` 忽略 `SessionTerminate` 即时重查；事件回调可能乱序

- **严重级别**：低
- **验证状态**：【代码审查】
- **文件:行号证据**：`src/P2PRemote.App/Autostart/SessionMonitor.cs:111-141`：`SessionCreate/SessionTerminate/Other` 直接 return（135-138 行），活动会话终止后需等 1s 轮询（167-188 行）；`RecheckActiveSession` 在锁内更新 `_lastActiveSession` 后在锁外触发事件（147-165 行），SCM 回调与轮询并发可能以乱序调用订阅者。
- **影响范围**：控制台会话终止时助手回收/重启最多延迟约 1s；极端并发下可能先处理较旧会话事件再被轮询纠正（短暂切错会话）。
- **建议修复**：`SessionTerminate` 也触发 `RecheckActiveSession`；事件投递串行化（单消费者队列）或携带递增序号丢弃过期事件。

### AUTO-23 服务停止助手等待 2s 可能短于助手优雅清理；强杀可能残留按键

- **严重级别**：低
- **验证状态**：【代码审查，待实机验证】
- **文件:行号证据**：`src/P2PRemote.App/Autostart/HelperSupervisor.cs:438-489`：`sendShutdown` 后只 `WaitForExitAsync(2s)`，超时即 `Terminate()`；助手 `HelperDesktopHost.CleanupAsync`（`HelperDesktopHost.cs:634-682`）需等待媒体服务 Dispose（`WindowsDesktopMediaService.DisposeAsync` 含 monitor 2s + 输入/剪贴板线程 join 各 1s + 显示恢复），可能超过 2s。
- **影响范围**：会话切换/服务停止时助手可能在显示恢复或 `ReleasePressed` 前被强杀；虽然 `display-restore.json` 可由新助手恢复（但见 AUTO-15 删除缺陷），已按下按键可能残留（系统不会自动 KeyUp）。
- **建议修复**：延长优雅退出等待或让助手在收到 Shutdown 后先快速执行 `ReleasePressed` + 显示恢复，再释放媒体资源；服务按阶段等待/日志记录超时原因。

### AUTO-24 旧控制端兼容：`desktop_state` 先于 `hello`、`protocolVersion=2`（待旧版实测）

- **严重级别**：低（兼容风险）
- **验证状态**：【代码审查，待用旧版本 v0.2.4/旧控制端实测】
- **文件:行号证据**：
  - 服务对新/旧控制端在 active 时都先发 `desktop_state` 再发 `hello`：`src/P2PRemote.Session/RemoteSessionHost.cs:428-438`（430 行 `SendDesktopStateIfChangedLockedAsync(state, ct, force: true)`，431 行 `SendHelloLockedAsync`）。
  - `SendHelloLockedAsync` 在 `_supportsDesktopState` 为 true 时写 `ProtocolVersion = 2`：`RemoteSessionHost.cs:1001-1005`。
  - 旧控制端不发送 `client_hello`，当前代码仅在 `_clientHelloReceived=false` 时于无桌面路径走 `error`（`RemoteSessionHost.cs:452-470`）；有桌面路径仍先发 `desktop_state`。
- **影响范围**：若旧控制端在等待 `hello` 的循环中对未知消息不是忽略而是报错/退出，会导致旧控制端连新 Host 失败；需用旧版本实测。架构 §9.2 表述为旧控制端“标准 hello 正常”。
- **建议修复**：仅对声明 `client_hello` 的客户端发送 `desktop_state`；旧客户端直接发标准 `hello`（`protocolVersion=1`），减少兼容风险；补充旧版本实测用例。

---

## 4. 验证记录

### 4.1 构建（Linux 沙箱，.NET SDK 10.0.100，`DOTNET_ROOT=/home/trae/dotnet`）

```text
dotnet build tests/P2PRemote.SelfTest/P2PRemote.SelfTest.csproj -c Release      # 成功，0 警告 0 错误
dotnet build tests/P2PRemote.ProtocolIT/P2PRemote.ProtocolIT.csproj -c Release  # 成功，0 警告 0 错误
dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -p:RuntimeIdentifier=win-x64     # 成功（24 个可空警告，0 错误）
dotnet build src/P2PRemote.Client/P2PRemote.Client.csproj -c Release -p:RuntimeIdentifier=win-x64 # 成功
dotnet build tests/P2PRemote.AppTests/P2PRemote.AppTests.csproj -c Release -p:RuntimeIdentifier=win-x64 # 成功（2 警告）
```

说明：解决方案级 `dotnet build P2PRemote.sln -c Release` 在 Linux 因 WPF 工程默认 RID `linux-x64` 报 `NETSDK1082`；带 `-p:RuntimeIdentifier=win-x64` 又报 `NETSDK1134`（SDK 不允许解决方案级指定 RID），故按项目分别交叉构建验证。`P2PRemote.AppTests` 为 `net10.0-windows` WPF，Linux 只能构建不能运行，需在 Windows 交互桌面执行。

### 4.2 自测 / 协议联调

```text
dotnet tests/P2PRemote.SelfTest/bin/Release/net10.0/P2PRemote.SelfTest.dll --quick
# 结果：全部自测通过（含开机自启控制协议扩展、首帧等待桌面等待态、助手 IPC 编解码、
# 服务-助手桌面状态流转（等待→active→切换→恢复+SAS）、旧控制端无桌面 error 断开、
# 更新/暂停/自替换等全部 PASS）

dotnet tests/P2PRemote.ProtocolIT/bin/Release/net10.0/P2PRemote.ProtocolIT.dll autostart-e2e
# [PASS] autostart-new-controller-wait-resume-sas-switch frames=1 states=3
# [PASS] autostart-legacy-controller-error
# [PASS] autostart-new-controller-old-host-compat
# AUTOSTART_E2E PASS

dotnet tests/P2PRemote.ProtocolIT/bin/Release/net10.0/P2PRemote.ProtocolIT.dll agent-e2e
# AGENT_E2E_RESULT PASS（same-account / cross-account / Ask / Off / LAN / Relay / 文件/剪贴板/端口/输入/显示）
```

### 4.3 最小复现（AUTO-01）

- 临时工程：`/tmp/autostart-repro`（不修改仓库代码），引用仓库 `P2PRemote.Session`，使用真实 `RemoteSessionHost` + `RemoteSessionController` + ARQ 回环 + 模拟助手 provider（非 active 后停帧，只有新的 `StartVideoAsync` 才恢复，等价 `HelperDesktopHost` 行为）。
- 结果：

```text
[coalesced switching->active] hellos 1->1, frames 2->2, states=[active:default]
[active-only state change] hellos 1->1, frames 2->47, states=[active:default]
```

结论：`switching → active` 合并后视频永久停在旧帧（无新 hello/desktop_state/新帧）；仅 active 状态变化时控制端完全收不到桌面类型/安全桌面更新。

---

## 5. 测试缺口与建议（WindowsIT / 回归）

现有 Linux 测试覆盖协议编解码、状态机、伪 provider 流程，但未覆盖以下真实 Windows 路径，建议新增 `tests/P2PRemote.WindowsIT`（管理员 + 交互控制台 Session，带环境前置检查与清理）：

1. **桌面切换竞态（AUTO-01/AUTO-07）**：锁屏/解锁、登录界面、UAC 安全桌面；人为在助手侧连续/乱序发 `switching`/`active`，断言控制端必收到新 `desktop_state + hello` 且视频恢复；重复 100 次压力测试。
2. **自动更新 + 服务（AUTO-02）**：服务托管远控时触发更新，断言 `session.pause/updating/bye`、服务停止/切换版本/重启/健康检查/回滚、版本一致。
3. **运行时开关自启交接（AUTO-03）**：本地 Host 运行时开启自启，断言本地 Host 退出/释放锁、服务接管、UI 回读 On；关闭自启后本地 Host 恢复。
4. **安全 IPC/ACL（AUTO-04/AUTO-05/AUTO-11）**：非 SYSTEM 进程无法打开助手管道；owner 非 Admin 进程访问控制管道/伪造 approval.response 的边界；ProgramData 文件 ACL 与篡改恢复日志验证；`--no-stage` 拒绝策略。
5. **SCM 幂等（AUTO-08）**：重复安装、升级运行中服务、启动失败回滚既有服务、卸载运行中服务/标记待删除、UAC 取消。
6. **Staging（AUTO-09）**：从含额外文件的下载目录安装，断言只复制单文件 exe 到受保护版本目录且 hash 校验/原子。
7. **显示控制策略（AUTO-10）**：`DisplayControlEnabled=false` 时 `display.request` 必须失败。
8. **显示恢复日志（AUTO-15）**：故障注入强杀助手/恢复失败，验证日志保留并在下次启动恢复。
9. **GDI 回退/安全桌面（AUTO-06/AUTO-16）**：DXGI ACCESS_LOST 后不重放旧帧；GDI 回退在 Winlogon/UAC 下抓屏/分辨率变化。
10. **旧版本兼容（AUTO-24）**：用旧版控制端连新 Host（有桌面/无桌面/切换），验证不因先收到 `desktop_state` 或 `protocolVersion=2` 出错。
11. **助手剪贴板/输入（AUTO-12/AUTO-17/AUTO-23）**：无会话不读取剪贴板；SYSTEM 助手无 WPF Application 下图片剪贴板双向；强杀助手后按键释放/显示恢复。

---

## 6. 修复优先级建议

1. **立即修复（阻断）**：AUTO-01（含 AUTO-07 的顺序/并发修复）——否则锁屏/登录/UAC 切换核心验收无法通过。
2. **合并自动更新前必须修复**：AUTO-02、AUTO-03、AUTO-08、AUTO-09、AUTO-10。
3. **安全加固**：AUTO-04、AUTO-05、AUTO-06、AUTO-11。
4. **随后处理**：AUTO-12 ~ AUTO-24，并在真实 Windows 交互环境补齐 WindowsIT 回归。
