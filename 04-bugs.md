# 远控窗口首帧等待画面 — 缺陷查找报告（04-bugs）

| 项目 | 内容 |
| --- | --- |
| 环节 | 第 4 环节 · Bug 查找（只定位，不修复） |
| 复核对象 | P2PRemote `main` / `ef6fc7e`（UI 复核修复后）；对照 `fc43419`、功能基线 `941455d` |
| 依据 | [`01-arch.md`](./01-arch.md)、[`03-ui.md`](./03-ui.md)、`design/DESIGN_SPEC.md`、仓库源码 |
| 范围 | 客户端 WPF（`P2PRemote.App`）与会话状态（`P2PRemote.Session`）；零服务端改动 |
| 环境 | 构建机 Linux/Session 0；未做交互桌面视觉验收；未改代码、未改服务端 |
| 结论 | **共定位 11 项缺陷：高 1 / 中 4 / 低 6**；状态机与协议/隐私主链路核查通过；另有 8 项残余风险需实机确认 |

---

## 0. 结论摘要

1. **最高风险是覆盖窗口生命周期与外部关闭**：`FirstFrameWaitOverlayWindow` 没有 `Closing` 保护、`RemoteWindow` 也不监听覆盖层 `Closed`，且 `EnsureWaitOverlay` 会复用已关闭窗口。超时态/按 Tab 后覆盖层会被激活为前台窗口，此时用户按 `Alt+F4` 只会关闭覆盖层：等待 UI 消失、已预显示的原生黑色视频子窗口暴露、`Fading` 可能永久卡住（输入永不启用），随后再按 Tab/最小化恢复还可能因对已关闭窗口调用 `Show()`/`Hide()` 抛异常。
2. **`Fading` 与最小化/恢复存在竞态**：恢复路径 `ShowOrUpdateWaitOverlay` 只要发现覆盖层不可见就无条件设 `Opacity=1 / IsHitTestVisible=true / Show()`，不判断 `IsFading`；首帧在最小化期间到达时淡出动画也启动在隐藏窗口上，恢复后可能重现等待层遮挡首帧、违反 `Fading` 不可交互约束。
3. **首帧前状态展示存在“误报”**：输入门控已把 `CanSendInput` 推迟到 `HasVideoFrame && IsStreaming`，但顶栏 `InputStatusText` 仍显示“控制中”、会话胶囊仍显示“鼠标控制 · 输入已开启”、网络胶囊仍显示绿色信号与目标 `60 fps`；这两个 Popup 还未在等待期间隐藏，可能浮在等待层之上。
4. **`Fading` 期间慢网提示会立即折叠**：`ShowSlowHint` 不包含 `Fading`，≥8s 场景首帧到达后，240ms 淡出刚开始时慢网提示条立刻消失、取消按钮行瞬间上移，违背“淡出保持最后一帧内容”和“不闪烁”。
5. **失败态未落实失败清理契约**：首帧前渲染错误/会话结束/ARQ 后建连步骤异常只置 `Failed` 卡片，不取消 `_cts`、不触发 `CleanupSessionAsync`；连接、控制器/解码循环及文件/剪贴板/端口映射任务会继续存活到用户重试或关闭窗口。
6. **其它低严重度问题**：超时态“继续等待/断开重试”后焦点留在已折叠按钮；会话结束/取消关闭顺序先关覆盖层后隐原生黑窗；首帧后失败后迟到尺寸回调把 `HasVideoFrame` 重新置真；进度阶段顶栏路径文案未同步；超时自动激活可能抢前台焦点；失败/渲染错误标题缺读屏播报。

---

## 1. 核查方法与证据

- 通读 `01-arch.md`（860 行）、`03-ui.md`（415 行）、`WORK_SUMMARY_FIRST_FRAME_WAIT.md`。
- 使用 `git diff 941455d..ef6fc7e` 与 `git diff fc43419..ef6fc7e` 对照功能基线与 UI 复核修复，逐段核对：
  - `src/P2PRemote.Session/FirstFrameWaitStateMachine.cs`、`ConnectionProgress.cs`、`ConnectionNegotiator.cs`、`RemoteSessionController.cs`
  - `src/P2PRemote.App/ViewModels/FirstFrameWaitViewModel.cs`、`RemoteViewModel.cs`
  - `src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml(.cs)`、`RemoteWindow.xaml(.cs)`
  - `src/P2PRemote.App/Services/RemoteVideoRenderer.cs`
  - `tests/P2PRemote.SelfTest/FirstFrameWaitTests.cs`、`Program.cs`
- 独立复跑自测：
  - `dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` → **全部自测通过**，其中 `[PASS] 首帧等待状态机（8s/15s/继续等待/失败/竞态）`。
- 未执行：交互桌面 Session 1+ 视觉/端到端验收、`Alt+F4`/多显示器 DPI/最小化实测（按环境约束）。

---

## 2. 缺陷清单（摘要）

| 编号 | 严重级别 | 现象（简述） | 主要环节 |
| --- | --- | --- | --- |
| FFW-01 | **高** | 覆盖层可被单独关闭（Alt+F4）→ 等待 UI 消失/黑屏/Fading 卡死/关闭后复用抛异常 | 客户端 WPF UI + VM 兜底 |
| FFW-02 | **中** | Fading 期间最小化再恢复，覆盖层被强制 `Opacity=1` 且可交互重现；超时最小化恢复丢焦点/播报 | 客户端 WPF UI |
| FFW-03 | **中** | 失败态不取消/清理旧会话与功能任务，错误卡片背后连接/解码/功能模块继续运行 | 客户端 VM 编排 |
| FFW-04 | **中** | 首帧前输入状态与浮动胶囊误报“控制中/输入已开启/60fps/绿色信号”并可能盖住等待层 | 客户端 VM + WPF |
| FFW-05 | **中** | ≥8s 慢网提示在进入 `Fading` 时立即折叠，淡出中内容跳动 | 客户端 VM + WPF |
| FFW-06 | **低** | 超时后“继续等待/断开重试”焦点留在已折叠按钮，键盘焦点环/Enter 失效直到 Tab | 客户端 WPF UI |
| FFW-07 | **低** | 会话结束/取消时先关覆盖层后隐藏预显示的原生黑窗，违背“先隐视频再切换”顺序 | 客户端 VM |
| FFW-08 | **低** | 首帧后失败后迟到 `OnFrameSizeChanged` 将 `HasVideoFrame` 重新置真 | 客户端 VM |
| FFW-09 | **低** | 连接进度阶段顶栏 `ConnectionTypeText` 仍为“连接中”，与覆盖层路径 chip 不一致 | 客户端 VM |
| FFW-10 | **低** | 15s 超时无条件 `overlay.Activate()`，应用在后台时可能抢焦点/任务栏闪烁 | 客户端 WPF UI |
| FFW-11 | **低** | 失败/渲染错误卡片标题未触发读屏播报，仅聚焦重试按钮 | 客户端 WPF UI |

> 严重度定义：高=主功能失效/黑屏/卡死/异常；中=状态误导、资源泄漏或常见路径可见/体验缺陷；低=边界体验、无障碍或一致性问题。

---

## 3. 缺陷详情

### FFW-01（高）覆盖层可被独立关闭，导致等待 UI 消失、原生黑窗暴露、Fading 卡死及关闭后复用异常

- **现象**
  1. 等待/超时期间，若覆盖层是活动窗口（超时自动激活，或用户按 Tab/鼠标进入），按 `Alt+F4` 只会关闭覆盖层，主远控窗口不关闭。
  2. ARQ 已建立时原生视频子窗口已 `SW_SHOWNOACTIVATE` 预显示在黑底 `SS_BLACKRECT` 上，覆盖层关闭后直接露出黑色区域；等待画面/超时面板消失且不会再出现。
  3. 若首帧已 Present 进入 `Fading` 后覆盖层被关闭，`BeginFade` 的完成回调因 `_closed` 被跳过，`CompleteWaitFade` 永不调用 → 状态永久停在 `Fading`，输入门控永不启用。
  4. 覆盖层已关闭后按 Tab/连接完成回调/窗口最小化恢复，会对已关闭 `Window` 调用 `Show()`/`Hide()`（WPF 抛 `InvalidOperationException`），经 `DispatcherUnhandledException` 弹警告框。
- **根因（文件/行号）**
  - 覆盖窗口无任何 `Closing` 拦截或向 owner 转发关闭：`src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml:1-13`；`src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml.cs:59-68`（`OnClosed` 仅置 `_closed`/退订）。
  - 覆盖层被激活为前台：`src/P2PRemote.App/Views/RemoteWindow.xaml.cs:347-364`（`IsTimedOut` 时 `overlay.Activate()`）、`:367-399`（Tab 时 `overlay.Activate()`）。
  - `RemoteWindow` 不监听覆盖层 `Closed`；`EnsureWaitOverlay` 无条件返回旧引用：`RemoteWindow.xaml.cs:417-432`（尤其 `:419-421`）。
  - `ShowOrUpdateWaitOverlay` 对已关闭窗口调用 `Show()`：`RemoteWindow.xaml.cs:434-454`（`:447-452`）；`OnRemotePreviewKeyDown`（`:390`）和 `OnLoaded` 续段（`:195-199`）都会走到这里。
  - 恢复路径对已关闭窗口调用 `Hide()`：`RemoteWindow.xaml.cs:401-415`（`:407-410`）。
  - 淡出完成回调无“覆盖层被外部关闭”兜底：`FirstFrameWaitOverlayWindow.xaml.cs:95-127`（`:119-125` 仅 `!_closed` 才调 `completed`）；`RemoteWindow.xaml.cs:456-483`（`StartWaitOverlayFade` 只在开始前判断 `IsClosed`）。
  - 预显示原生视频窗口与黑底样式：`RemoteViewModel.cs:1237-1241`（ARQ 后 `ShowVideoSurface = true`）；`RemoteWindow.xaml.cs:160-169`（`SS_BLACKRECT` 子窗口）、`:234-245`（`ShowWindow(SW_SHOWNOACTIVATE)`）。
  - `Fading` 卡死时输入门控保持关闭：`RemoteViewModel.cs:268-269`（`CanSendInput` 要求 `HasVideoFrame && IsStreaming`）、`:1374-1384`（仅状态变更触发 `UpdateInputGate`）。
- **证据链**
  - `FirstFrameWaitOverlayWindow`/`RemoteWindow` 无 `Closing`/`OnClosing` 处理（`Views` 目录检索无匹配，覆盖窗口也未拦截 `WM_CLOSE`）。
  - 覆盖层激活后成为前台窗口；系统 `Alt+F4` 向活动窗口发 `WM_CLOSE`，关闭的是覆盖层而非 owner。
  - 覆盖层 `Closed` 后 `_closed=true`；`Fading` 的 `BeginFade` 完成回调因 `_closed` 被跳过，`RemoteWindow` 侧没有任何 `overlay.Closed` 事件把尝试推进到 `Streaming` 或 `Failed`。
  - 后续 `EnsureWaitOverlay()` 返回已关闭对象，`overlay.Show()`（`RemoteWindow.xaml.cs:451`）在 WPF 中必然抛出 `InvalidOperationException: Cannot set Visibility or call Show, ShowDialog, or WindowInteropHelper.EnsureHandle after a Window has been closed.`。
- **影响范围**
  - 直接违反“首帧前完整等待画面”“无首帧不黑屏”“15s 超时态”“Fading 240ms 后进入 Streaming”；ARQ 后黑屏且输入永久不可用；异常会惊动用户的全局错误弹窗。
  - 典型触发：等待 ≥15s 超时自动聚焦后按 `Alt+F4`（最常见）；或按 Tab 进入覆盖层后按 `Alt+F4`。
- **建议修复环节**
  - **客户端 WPF UI（必改）**：
    - 覆盖层增加 `Closing` 处理：用户发起关闭（`Application.Current.ShutdownMode != ShutdownMode.OnMainWindowClose` 且 owner 仍打开）时不直接关闭，改为转发 `Owner` 的关闭/取消语义（或 `e.Cancel=true` 并调用等待取消/关闭主窗口）；区分 owner 关闭导致的级联关闭。
    - `RemoteWindow` 订阅覆盖层 `Closed`：清理 `_waitOverlay`/`_waitFadeAttemptId`；若处于 `Fading` 立即调用 `CompleteWaitFade(attemptId)` 兜底；若仍在等待则决定重建或关闭。
    - `EnsureWaitOverlay` 检查 `IsClosed` 并重建；`ShowOrUpdateWaitOverlay`/`OnWindowStateChanged` 防御 `IsClosed`；`Show()`/`Hide()` 包异常保护并记录日志。
  - **客户端 VM（可选加固）**：提供 `NotifyOverlayClosed(attemptId)`，在 `Fading` 推进、等待态触发取消/重试或至少标记状态，避免状态机悬挂。
  - **验证**：超时态/等待态/Tab 激活后分别按 `Alt+F4`，确认关闭主窗口或保持等待层；若以测试钩子直接 `Close()` 覆盖层，确认 `Fading` 不悬挂、无未处理异常；再看无首帧不黑屏回归。

---

### FFW-02（中）Fading 期间最小化/恢复会强制重现可交互覆盖层；超时最小化恢复丢焦点/播报

- **现象**
  1. 等待中最小化窗口，期间首帧到达并开始淡出；恢复窗口时若覆盖层尚未完成关闭（`Wait.IsVisible` 对 `Fading` 为真），`ShowOrUpdateWaitOverlay` 会把覆盖层重置为 `Opacity=1`、`IsHitTestVisible=true` 并 `Show()`，首帧视频被再次遮住/重复淡出。
  2. `Fading` 期间覆盖层可交互（违反架构 §5.1「Fading 不可交互」；按钮命令虽禁用，但 Tab/鼠标仍落到该窗口）。
  3. 最小化期间进入 15s 超时，恢复后不会自动聚焦「继续等待」，且超时 live region 播报因窗口隐藏被丢弃。
- **根因（文件/行号）**
  - `IsVisible` 包含 `Fading`：`FirstFrameWaitViewModel.cs:68-71`；`IsFading` `:72`。
  - 最小化隐藏与恢复重显：`RemoteWindow.xaml.cs:401-415`（`:407-410` 最小化 `Hide()`，`:411-414` 恢复时只要 `Wait.IsVisible` 即 `ShowOrUpdateWaitOverlay()`）。
  - 恢复时无条件重置交互/透明度：`RemoteWindow.xaml.cs:447-452`（`if (!overlay.IsVisible) { overlay.Opacity = 1; overlay.IsHitTestVisible = true; overlay.Show(); }`），未判断 `wait.IsFading`。
  - 淡出期间 `_fadeStarted` 为真不会再启动淡出：`FirstFrameWaitOverlayWindow.xaml.cs:102-106`；`ShowOrUpdateWaitOverlay` 也未对 `Fading` 走 `StartWaitOverlayFade`。
  - 最小化状态进入 `Fading` 的顺序：`Wait.Apply` 先抛 `IsVisible`（`FirstFrameWaitViewModel.cs:172-181`）→ `ShowOrUpdateWaitOverlay` 见 `WindowState.Minimized` 调 `Hide()` → 再抛 `IsFading`（`:176`）→ `StartWaitOverlayFade` 在隐藏覆盖层上启动 `DoubleAnimation`（`RemoteWindow.xaml.cs:343-346,456-482`）。WPF 隐藏窗口的动画时钟不保证按可见时节奏完成。
  - 超时激活回调显式跳过最小化，恢复无补做：`RemoteWindow.xaml.cs:347-364`（`:351` 判断 `WindowState == Minimized` 直接 return）；`OnWindowStateChanged` 恢复只 `ShowOrUpdateWaitOverlay()`，不调用 `Activate()`/`FocusDefaultButton()`。
  - 隐藏窗口 live region 被丢弃：`FirstFrameWaitOverlayWindow.xaml.cs:186-198`（`!element.IsVisible` 直接 return）。
- **影响范围**
  - 交互桌面最小化再恢复是常见操作；`Fading` 重现/可交互违背 240ms 淡出与输入门控；超时恢复的键盘/读屏可达性缺失。
- **建议修复环节**
  - **客户端 WPF UI**：
    - `ShowOrUpdateWaitOverlay` 当 `wait.IsFading` 时不要重置 `Opacity/IsHitTestVisible`，也不要 `Show()` 出可交互等待层；若恢复时仍 `Fading` 应直接确保不透明覆盖不可交互并按剩余/完整时长完成淡出，或直接调用 `StartWaitOverlayFade(attemptId)` 幂等完成。
    - 最小化期间收到 `Fading` 可立即视为完成淡出（隐藏窗口无需动画），恢复直接显示视频并进入 `Streaming`；或在 `CompleteWaitFade` 推进后再关闭覆盖层。
    - 最小化期间进入 `TimedOut` 时记录标记，恢复后补一次 `Activate()`/`FocusDefaultButton()` 与超时播报；或者在 `OnWaitViewModelPropertyChanged` 的 `IsTimedOut` 处仅延迟到窗口恢复执行。
  - **验证**：Session 1+ 手动执行「等待→8s/≥8s→最小化→首帧到达→恢复」「等待→最小化→15s 超时→恢复」，确认无覆盖层重现/可交互、焦点与播报恢复；同时回归普通最小化恢复等待态。

---

### FFW-03（中）首帧前失败状态未取消/清理连接、控制器及功能模块任务

- **现象**
  1. ARQ 已建立后发生首帧前渲染错误（`OnRenderError` pre-first-frame）、首帧前会话结束（`OnSessionEnded`）或 ARQ 后建连步骤抛出异常（`HandleConnectError`）：界面切到错误卡片并隐藏视频，但 `_cts` 未取消、`_connection` 未关闭、`_runTask`/`_monitorTask`/剪贴板/文件传输/端口映射/输入任务未停止，直到用户点击「重试连接」或关闭窗口才清理。
  2. 渲染错误路径下背景帧循环仍持续接收/解码但渲染器早退（浪费 CPU/带宽、远端会话仍显示连接中）；端口映射/文件/剪贴板在错误卡片背后可能仍可工作。
- **根因（文件/行号）**
  - 清理仅在 `RetryAsync`（`RemoteViewModel.cs:1495-1525`，调用 `:1511`）与 `DisposeAsync`（`:2927-2948`，调用 `:2947`）执行；`SetFailed`（`:1680-1695`）、`OnSessionEnded`（`:1659-1678`）、`OnRenderError`（`:1745-1771`）、`HandleConnectError`（`:1576-1657`）均未取消 `_cts`/调用 `CleanupSessionAsync`。
  - `_cts` 与各任务创建：`RemoteViewModel.cs:1187-1189`、`:1243-1292`；功能模块启动：`:2328-2361`。
  - 渲染器失败后仅置 `_failed` 并早退，控制器帧循环继续：`RemoteVideoRenderer.cs:58-61,102-109`；`RemoteSessionController.cs:119-171`。
  - 清理串行门已有：`RemoteViewModel.cs:2137-2149,2151-2294`，但失败路径未使用。
  - 架构约束：`01-arch.md` §6.4/§6.5（失败应取消旧 CTS、清理任务/连接、释放输入、隐藏视频、关闭覆盖层、停计时器；清理可后台）。
- **影响范围**
  - 错误态背后保留活跃远控会话与功能通道（资源/带宽/状态不一致）；错误卡片期间用户以为已断开，实际端口映射/文件/剪贴板可能仍在线；进入重试后还要等待清理。
- **建议修复环节**
  - **客户端 VM 编排**：失败时立即发起不能阻塞 UI 的串行清理（`_ = CleanupSessionAsync()` 或专用 `FailAndCleanupAsync`），`SetFailed` 前/后均可，但要保证新 `RetryAsync` 通过 `_cleanupGate` 串行；清理异常吞掉仅记日志；确保不误清新尝试（当前失败态无新尝试）。
  - 若考虑既有行为兼容，至少对 ARQ 后失败取消 `_cts`、停止 `_runTask`/功能任务并关闭连接；输入释放已有。
  - **验证**：本地桩/真实环境制造首帧前渲染错误、首帧前会话结束、ARQ 后异常，断言 1s 内 `_connection` 关闭、任务退出、端口映射停止监听，错误卡片仍显示且重试正常。

---

### FFW-04（中）首帧前输入状态与浮动胶囊误报“控制中/输入已开启/60fps/绿色信号”，且可能盖住等待层

- **现象**
  1. 等待首帧/超时/Fading 期间，顶栏输入状态芯片仍显示「控制中」/Tooltip「控制中：键盘鼠标经 ARQ 信道 2 注入被控端」，但实际 `CanSendInput == false`、`InputController.SetEnabled(false)`。
  2. 浮动会话胶囊显示「{用户名} · 鼠标控制」/`ModeStatusText`「鼠标控制 · 输入已开启」；网络胶囊显示绿色信号图标、`ConnectionTypeText`「连接中」、`-- ms`、目标「60 fps」，均与未连上/未启用输入的真实状态不符。
  3. `ShowSessionCapsule` / `ShowNetworkCapsule` 未在等待期间隐藏；它们是独立顶层 `Popup`，在覆盖层转为独立 owned 窗口后 z-order 不再由 WPF 同窗保证，可能浮在等待画面/卡片上方（与 `03-ui.md` §2.1 只预期顶栏菜单/Toast 在上层冲突）。
- **根因（文件/行号）**
  - 门控仅作用于 `CanSendInput` 与内部控制：`RemoteViewModel.cs:268-269`（`HasVideoFrame && IsStreaming`）、`:1937-1947`（`controller.SetEnabled(... HasVideoFrame && IsStreaming)`）；输入控制器在 ARQ 后即创建：`:1245-1250`。
  - `InputStatusText` 仍按 `IsConnected && _inputController != null` 返回「控制中」：`RemoteViewModel.cs:274-292`（`:290`）；`ModeStatusText` `:260` 无条件「输入已开启」；`CanPauseControl` `:267` 仅看 `IsConnected && !IsFailed && IsControlMode`；`NotifyInputState` `:1949-1961` 只发通知不改判定。
  - 胶囊可见性未按首帧/Streaming 门控：`RemoteViewModel.cs:590-591`（`ShowNetworkCapsule` / `ShowSessionCapsule`）；`RemoteWindow.xaml:377-417`（`SessionPopup` / `NetworkPopup`，网络图标硬编码 `Stroke="#7BE38C"` 于 `:409`，文案绑定 `:383,410-414`）。
  - 网络胶囊默认值来自设置目标帧率：`RemoteViewModel.cs:155`（构造 `NetworkFpsText`）、`:1544`（Reset 回目标值），非实测值。
- **影响范围**
  - 状态真实性与“不伪造在线/不伪造进度”要求；首帧前用户看到“输入已开启/控制中”会误判；胶囊若 z-order 高于覆盖层，会遮挡等待卡片/背景并进入等待画面截图；顶栏 M6 状态点已修灰，但同屏胶囊仍为绿/假状态，出现视觉矛盾。
- **建议修复环节**
  - **客户端 VM**：`InputStatusText` 在 `IsConnected && !IsStreaming` 时返回「等待首帧」（或 `!HasVideoFrame` 时「等待画面」），`InputStatusTooltip` 同步；`ModeStatusText` 增加首帧前状态；`CanPauseControl` 可按需禁用；`ShowSessionCapsule` 建议仅 `IsConnected && IsStreaming`（或至少等待期间隐藏胶囊）；`ShowNetworkCapsule` 等待期间隐藏或显示中性状态，仅 Streaming 后显示实测 RTT/FPS。
  - **客户端 WPF UI**：确认等待/超时/淡出期间胶囊不覆盖等待层；如产品要保留胶囊，网络图标与文案需中性且禁止绿色。
  - **验证**：等待/超时/Fading 截图与读屏/工具提示检查；进入 Streaming 后才出现绿色信号与实测值；确认 Popup 不再遮挡覆盖层卡片。

---

### FFW-05（中）≥8s 慢网提示在进入 `Fading` 时立即折叠，淡出期间内容跳动

- **现象**
  - 等待 ≥8s 显示慢网提示后，首帧到达进入 `Fading`（240ms 淡出）瞬间，慢网提示立即 `Collapsed`，等待面板中路径/耗时行与底部「取消」按钮行之间距离骤减，底部按钮行上移（虽 `MinHeight=250` 稳住卡片外框高度，但卡片内部内容仍跳变），淡出中可见内容闪跳；与 `03-ui.md` §1「Fading 保持淡出前最后一帧内容（等待或超时面板）」不一致。
- **根因（文件/行号）**
  - `ShowSlowHint` 条件排除了 `Fading`：`FirstFrameWaitViewModel.cs:81`（`_snapshot.IsSlow && State is Connecting or WaitingFirstFrame`）。
  - 代码仅对超时面板做了 `Fading` 保留：`FirstFrameWaitViewModel.cs:76-80`（`_fadeKeepsTimeoutPanel`）与 `:150-159`；慢网提示无对应保留状态。
  - XAML 慢网提示可见性直接绑定 `ShowSlowHint`，由 `Apply` stateChanged 触发折叠：`FirstFrameWaitViewModel.cs:186-189`；`FirstFrameWaitOverlayWindow.xaml:179-224`（内嵌于等待面板 `StackPanel`），布局见 `:159-250`。
  - `FirstFrameWaitStateMachine.FirstFramePresented` 将状态切到 `Fading`：`FirstFrameWaitStateMachine.cs:217-229`。
- **影响范围**
  - 慢网（≥8s，正是本功能核心场景）首帧出现时淡出画面内部抖动；不至于阻断功能，但违背“淡出保持最后一帧内容/不闪烁/不布局跳动”。
- **建议修复环节**
  - **客户端 VM + WPF**：像 `_fadeKeepsTimeoutPanel` 一样记录 `_fadeKeepsSlowHint`（进入 `Fading` 前处于 `Connecting/WaitingFirstFrame && IsSlow`），`ShowSlowHint` 在 `Fading` 时返回该值；或等待面板在 Fading 保留慢网提示 DOM 仅随整窗淡出。
  - **验证**：人工/自动化将耗时推进到 9s 后触发首帧，逐帧检查淡出 240ms 内慢网提示与取消行位置不跳变；<8s 路径不受影响。

---

### FFW-06（低）超时执行「继续等待 / 断开重试」后焦点留在已折叠按钮

- **现象**
  - 在超时面板聚焦/点击「继续等待」或「断开重试」后，按钮所在超时面板立即 `Collapsed`；实现没有把焦点迁回可见按钮（等待态的「取消」或新尝试默认按钮），键盘焦点环消失，Enter/Space 不再触发可见操作，直到用户按 Tab；读屏焦点也落到隐藏元素/空焦点。
- **根因（文件/行号）**
  - 焦点只在 `IsTimedOut` 变为 true 时给默认按钮：`RemoteWindow.xaml.cs:347-364`；Tab 进入时给默认按钮 `:387-398`。
  - 状态迁移到 `WaitingFirstFrame`/`Connecting` 后无焦点处理：`RemoteViewModel.cs:1404-1414`（`ContinueWaiting`）、`:1495-1525`（`RetryAsync`）；`OnWaitPropertyChanged` 只监听 `IsVisible/IsFading/IsTimedOut`（`RemoteWindow.xaml.cs:325-365`）。
  - 超时面板折叠后按钮不可见：`FirstFrameWaitViewModel.cs:77-80`、`FirstFrameWaitOverlayWindow.xaml:254-330`；`FocusDefaultButton` 仅外部调用（`FirstFrameWaitOverlayWindow.xaml.cs:130-146`）。
  - 最小化期间超时恢复也不补焦点（见 FFW-02）。
- **影响范围**
  - 键盘/读屏用户在超时后操作可达性退化；与 03-ui M1 的焦点要求不完全一致。
- **建议修复环节**
  - **客户端 WPF UI**：`OnWaitViewModelPropertyChanged`/`FirstFrameWaitViewModel.Apply` 在状态从 `TimedOut` 回到 `Connecting/WaitingFirstFrame` 且覆盖层仍显示时，调用 `FocusDefaultButton()`（此时应为「取消」）；重试后同样；若焦点元素已不可见则主动迁移。
  - **验证**：键盘全流程：等待→Tab→Esc/Enter→15s 超时→Enter 继续等待→确认可见焦点环在「取消」且 Enter 可取消；重试路径同样；读屏焦点顺序正确。

---

### FFW-07（低）会话结束/取消时先关闭覆盖层、后隐藏预显示原生视频子窗口（顺序违约）

- **现象**
  - ARQ 已建立后首帧前会话结束，或用户在等待/超时点击取消：代码先切状态/关覆盖层，随后才隐藏 `_videoHwnd`（取消路径直到主窗口关闭才销毁）。在覆盖层关闭与子窗口隐藏/销毁之间存在原生 `SS_BLACKRECT` 黑窗暴露窗口，违反架构 §7.4「失败/取消/重试：先隐藏 `_videoHwnd`、设置 `ShowVideoSurface=false`，再切换覆盖层/错误态」。
- **根因（文件/行号）**
  - `OnSessionEnded`：`RemoteViewModel.cs:1665-1669`（`Fail`/`PublishWaitState` 触发覆盖层关闭）早于 `:1672`（`ShowVideoSurface = false`）；`SetFailed` `:1680-1695`。
  - `CancelWaiting`：`:1429-1430`（`Cancel`/`PublishWaitState` 关覆盖层）早于 `:1432`（`RequestClose`）；内部 `cleanup` 异步稍后。
  - 正确顺序参考 `OnRenderError` `:1754-1764`（先 `ShowVideoSurface=false` 再 `Fail`）。
  - 覆盖层关闭副作用：`RemoteWindow.xaml.cs:325-342`（`IsVisible=false` → `CloseWaitOverlay`）；子窗口黑底/预显示：`RemoteWindow.xaml.cs:160-169,234-251`。
- **影响范围**
  - 低概率一帧黑闪；多数情况同一 UI 栈内 WPF 渲染合并可掩盖，但顺序不符合明确生命周期约束，且 `CancelWaiting` 路径中间还有日志/关闭窗口调用。
- **建议修复环节**
  - **客户端 VM**：失败/取消路径统一先设置 `ShowVideoSurface=false`（触发器同步 `ShowWindow(SW_HIDE)`）再 `Fail`/`PublishWaitState`/`RequestClose`；重试路径已有 `ResetTransientState` 先隐藏，保持。
  - **验证**：首帧前会话断开/渲染错误/取消三路径慢动作/录屏检查无黑帧；代码顺序审查。

---

### FFW-08（低）首帧后失败后迟到 `OnFrameSizeChanged` 将 `HasVideoFrame` 重新置真

- **现象**
  - 首帧已呈现并进入 `Streaming` 后发生会话结束/渲染错误，`SetFailed`/`OnRenderError` 置 `IsFailed=true`、`HasVideoFrame=false`、`ShowVideoSurface=false`；但 `RemoteVideoRenderer` 首次帧会连续回调 `onFirstFramePresented` + `onFrameSizeChanged`，或后续尺寸变化回调已在队列中；此时等待状态机仍为 `Streaming`（未转 Failed），`OnFrameSizeChanged` 守卫只拦 `Failed/Cancelled`，于是把 `HasVideoFrame` 重新置 `true` 并刷新分辨率 chip/标题为旧值。
- **根因（文件/行号）**
  - `OnFrameSizeChanged` 守卫：`RemoteViewModel.cs:1731`（仅 `Failed or Cancelled`），随后 `:1735-1741` 写入 `HasVideoFrame = true`、`ResolutionChipText`。
  - 首帧后失败不改等待状态机：`OnSessionEnded` `:1665` 仅在 `IsOverlayVisible` 时 `Fail`；`OnRenderError` `:1753` 仅 `preFirstFrame` 时 `Fail`；`SetFailed` `:1680-1695` 不触碰 `_waitMachine`。
  - 渲染器首帧双回调：`RemoteVideoRenderer.cs:74-90`。
- **影响范围**
  - 低：错误卡片仍显示（`IsFailed`/`ShowBackdrop` 控制），输入仍禁用（`CanSendInput` 有 `!IsFailed`），但 `HasVideoFrame`/分辨率/标题状态进入不一致，可能影响重试前统计或后续判断。
- **建议修复环节**
  - **客户端 VM**：`OnFrameSizeChanged` 增加 `IsFailed`/`ShowRenderError`/`_disposed` 判断，或基于可视状态门控（`_waitMachine is { State: Fading or Streaming } && !IsFailed`）；重试清理时注意排空旧调用（已有 AttemptId 与 cleanup）。
  - **验证**：首帧后在 UI 线程注入一次尺寸回调再触发失败，断言 `HasVideoFrame` 保持 false、chip 不再更新；正常分辨率切换仍更新 chip。

---

### FFW-09（低）连接进度阶段顶栏 `ConnectionTypeText` 未随候选路径更新，与覆盖层路径 chip 不一致

- **现象**
  - LAN 发现/建链、WAN 打洞后直连、回退中继期间，覆盖层路径 chip 已显示 `LAN Direct · 连接中` / `WAN Direct · 连接中` / `Relay · 连接中`，但顶栏（以及网络胶囊）仍显示「连接中」，直到 ARQ 建立后才变为最终路径；与架构 §5.4「顶层工具栏 `ConnectionTypeText` 也从同一 `ConnectionPath` 映射，避免与等待层不一致」有偏差。
- **根因（文件/行号）**
  - 路径映射工具已有：`src/P2PRemote.Session/ConnectionProgress.cs:53-60`。
  - `ConnectionTypeText` 仅在 ARQ 成功后赋值：`RemoteViewModel.cs:1229-1235`（`:1233`），Reset 回「连接中」`:1542`；`ApplyConnectionProgress` 只更新状态机，不更新 `ConnectionTypeText`：`:1306-1314`。
  - 覆盖层路径由状态机 Snapshot 映射：`FirstFrameWaitViewModel.cs:248-259`；进度携带 CandidatePath：`ConnectionNegotiator.cs:112-128` 及各进度点。
- **影响范围**
  - 低：文案不一致、用户看顶栏/网络胶囊误以为仍在选路；不伪造路径，只是未同步。
- **建议修复环节**
  - **客户端 VM**：在 `ApplyConnectionProgress` 中根据状态机快照（未确认路径时用候选/「连接中」策略与 `PathDisplayText` 保持一致，或至少更新为候选加「连接中」）更新 `ConnectionTypeText`；注意不要覆盖已确认路径（状态机已忽略回退）。
  - **验证**：强制 LAN 未发现 → Punch → 直连失败 → Relay 时，顶栏、覆盖层、网络胶囊同一阶段路径一致；ARQ 后精确显示 `LAN Direct/WAN Direct/Relay`。

---

### FFW-10（低）15s 超时自动 `overlay.Activate()` 在应用非前台时可能抢焦点/任务栏闪烁

- **现象**
  - 用户等待期间切到其他应用；15s 到期时，`Dispatcher` 回调无条件对覆盖层 `Activate()` + `FocusDefaultButton()`。在 Windows 前台锁策略下可能抢焦点或导致任务栏闪烁，且 `FocusDefaultButton` 可能因激活失败返回 false 被忽略。
- **根因（文件/行号）**
  - `RemoteWindow.xaml.cs:347-364`：仅检查 `_vm.Wait.IsTimedOut`/`WindowState != Minimized`，未检查主窗口/应用是否前台（`IsActive`/`IsForegroundWindow`），直接 `overlay.Activate()`（`:361`）与 `overlay.FocusDefaultButton()`（`:362`）。
  - 超时时覆盖层本身是 `ShowActivated=False` 的 owned 窗口（`FirstFrameWaitOverlayWindow.xaml:7`；`RemoteWindow.xaml.cs:423-429`）。
- **影响范围**
  - 低：多任务场景打扰用户；激活失败时也无兜底（恢复前台时焦点不会自动到「继续等待」）。
- **建议修复环节**
  - **客户端 WPF UI**：仅在 `this.IsActive`（或 `GetForegroundWindow() == main/overlay hwnd`）时自动 `Activate()+FocusDefaultButton()`；否则仅设状态，等主窗口 `Activated` 或恢复时再聚焦。保留超时面板文案/读屏状态。
  - **验证**：切到记事本等待 15s，观察无抢焦点/无任务栏闪烁；切回后焦点行为符合预期。

---

### FFW-11（低）失败/渲染错误卡片标题未向读屏播报，仅聚焦重试按钮

- **现象**
  - 首帧前连接失败/渲染错误后，`FocusFailureRetryButton` 把焦点移到「重试连接/重试」，但错误标题/原因没有 `LiveSetting` 或 `LiveRegionChanged` 通知；读屏用户只听到按钮名称，听不到失败原因（如密码错误/限流/渲染不可用）。覆盖层三态已有 live region 播报（M5），失败卡片未覆盖。
- **根因（文件/行号）**
  - `FirstFrameWaitOverlayWindow.xaml.cs:186-198` 仅对覆盖层元素触发 `LiveRegionChanged`。
  - `RemoteWindow.xaml:325-368` 渲染错误/失败卡片标题无 `AutomationProperties.LiveSetting`，也未在代码中对标题 peer 触发事件；`RemoteWindow.xaml.cs:304-323` 只 `Focus()/Keyboard.Focus()`；`SetFailed`/`OnRenderError` 无自动化事件。
  - `03-ui.md` §8 第 8 条建议失败态 `ErrorTitle` 播报一次（Polite）。
- **影响范围**
  - 低：无障碍（读屏）信息缺失；不影响鼠标/键盘视觉用户。
- **建议修复环节**
  - **客户端 WPF UI**：给 `FailureRetryButton` 所在卡片的标题 TextBlock 命名并设置 `AutomationProperties.LiveSetting=Polite`，在 `IsFailed` 变 true 时延后到布局后用 `UIElementAutomationPeer` 触发 `LiveRegionChanged`；渲染错误标题同理（或合并成一段 `AutomationProperties.Name`）。
  - **验证**：NVDA/讲述人触发密码错误/渲染错误，确认播报错误标题后聚焦重试按钮；重复失败不重复播报过频。

---

## 4. 已核查无问题项

以下项经代码审阅/自测确认符合 01-arch/03-ui 契约：

1. **等待状态机主流程**
   - `Connecting → WaitingFirstFrame → Fading → Streaming`、`TimedOut`、`Failed`、`Cancelled`、`Idle` 迁移完整；`Start` 重置时钟/慢网/确认标记；`Elapsed` 单调不因阶段回退/hello/继续等待重置（`FirstFrameWaitStateMachine.cs:113-287`）。
   - 8s 慢网锁存、15s 仅首次自动超时且不取消底层；`ContinueWaiting` 仅 TimedOut 有效、不重连不重置耗时、本尝试不再自动超时（`FirstFrameWaitStateMachine.cs:197-257`；SelfTest 已通过）。
   - 重复/迟到首帧忽略；尺寸变化不触发等待/淡出（`FirstFrameWaitStateMachine.cs:217-229`；`RemoteVideoRenderer.cs:74-90`）；超时期间首帧/失败/继续等待优先级符合契约；首帧后失败不重入等待层。
2. **AttemptId 与旧回调隔离**
   - 进度、hello、首帧、尺寸变化、渲染错误、会话结束、Monitor Tick、清理/取消均带/检查 `AttemptId`；旧尝试在 `StartCoreAsync` await 后检查 `ct`/`attemptId` 并 dispose 旧连接（`RemoteViewModel.cs:1158-1169,1214-1225,1254-1267,1291-1303,1306-1343,1697-1771`）。
   - 清理串行门 `_cleanupGate` 覆盖 `RetryAsync`/`DisposeAsync`（`RemoteViewModel.cs:2137-2149`）；重试按钮 `_retryInProgress`/`CanExecute` 单飞（`:186,1495-1525`）。
3. **helloTimeout 与状态机超时叠加**
   - WPF 显式传 `helloTimeout: Timeout.InfiniteTimeSpan`（`RemoteViewModel.cs:1260-1266`）；控制器仅在非无限时 `CancelAfter`（`RemoteSessionController.cs:72-102`）；CLI/probe 默认 15s 保持不变（`:46`）。未发现「继续等待」被 15s hello 硬超时打断的问题。
   - `HostHelloReceived` 订阅者异常隔离（`RemoteSessionController.cs:107-114`）；hello 只更新详情/编码器展示，不结束等待。
4. **路径/阶段真实性与无伪造进度**
   - 进度来自 `ConnectionNegotiator` 真实选路节点（LAN 发现/建链、Punch 登记/授权/请求/探测、直连 ARQ、Relay 回退/就绪，`ConnectionNegotiator.cs:158-206,231-258,565-643`）；`Sequence` 单调、`WaitingFirstFrame` 后拒绝回退/覆盖确认路径（`FirstFrameWaitStateMachine.cs:135-162`）。
   - `LastPathKind` 在 LAN/直连/中继成功处均设置并用于工具栏文案（`ConnectionNegotiator.cs:85,174,505,593,642`；`RemoteViewModel.cs:1229-1235`）；不再从中文日志推断。
   - 等待层无百分比/进度条/ETA（`FirstFrameWaitOverlayWindow.xaml` 检索无 `%`/进度条，仅不定量旋转）；耗时来自 `Stopwatch` 单调时钟（`RemoteViewModel.cs:41,1156`；`FirstFrameWaitViewModel.cs:261-271`）。
   - 顶栏状态点已绑定 `IsConnected && IsStreaming` 才绿、失败红、其余灰（`RemoteWindow.xaml:189-207`）；等待层不使用在线绿。
5. **错误态分类与隐私**
   - 认证失败（密码/限流/拒绝/服务不可用）、LAN 校验/忙/拒绝/失败、打洞、超时、网络不可达、通用失败分类保留在 `HandleConnectError`（`RemoteViewModel.cs:1576-1657`）；首帧前渲染错误为「视频渲染不可用」；首帧前会话结束/异常区分（`:1659-1678,1745-1771`）。
   - 跨账号 `BackdropWallpaperUri` 返回 null、`HasBackdropWallpaper=false`（`RemoteViewModel.cs:253-255`）；覆盖层仅品牌渐变 + 设备码/派生名「协助设备 {后4位}」（`DevicesViewModel.cs:503-514`；`FirstFrameWaitOverlayWindow.xaml:27-70`）；`ConnectionProgress` 详情均为固定文案，不含 IP/端口/票据/密码（`ConnectionNegotiator.cs` 各 `ReportProgress` 字符串；`ConnectionProgress.cs:31-40`）。
6. **隔离与回归**
   - 输入首帧门控生效：`CanSendInput` 与 `InputController.SetEnabled` 均要求 `HasVideoFrame && IsStreaming`（`RemoteViewModel.cs:268-269,1943`）；`Fading` 完成才进入 `Streaming` 并启用/聚焦视频子窗口（`:1374-1384`；`RemoteWindow.xaml.cs:281-301`）；失败/取消/重试释放按下的键鼠（`SetFailed` `:1680-1695`、`CleanupSessionCoreAsync` `:2153-2170`、`RemoteWindow.OnClosed` `:203-212`）。
   - 文件传输/剪贴板/端口映射仍在 ARQ 后启动（`RemoteViewModel.cs:2328-2361`），等待层不启动/停止/阻塞它们；重试/取消通过 `_cts`/`_fileCts`/`CleanupSessionAsync` 清理（除 FFW-03 的失败即时清理缺口）。
   - 工具栏 2.2s 自动隐藏在等待/超时/Fading 不启动，进入 Streaming 后恢复（`RemoteViewModel.cs:2033-2066`）；原有失败/渲染错误遮罩保留并统一卡片规格（`RemoteWindow.xaml:325-368`）。
7. **UI 复核项与减少动效/键盘/可访问性已核查通过的部分**
   - M1：覆盖层 `ShowActivated=False` 不抢初始焦点；主窗口 `PreviewKeyDown` 支持 Esc 取消、Tab 进入并聚焦默认按钮；覆盖层 Tab 循环/Esc 处理（`FirstFrameWaitOverlayWindow.xaml.cs:200-244`；`RemoteWindow.xaml.cs:367-399`）。
   - M2：`Fading` 期间 `CancelCommand` CanExecute 禁用且 `CancelWaiting` 移除 Fading 分支（`FirstFrameWaitViewModel.cs:42-46`；`RemoteViewModel.cs:1416-1433`）；顶栏关闭仍可关窗。
   - M3：等待面板/慢网/超时/壁纸淡入均通过 `MultiDataTrigger` 判断 `ReducedMotion` 直接到终态；旋转不启动、淡出瞬时（`FirstFrameWaitOverlayWindow.xaml:38-65,104-131,189-222,264-297`；`xaml.cs:48-51,108-114`）。
   - M4/M5：阶段 `Brand700` 对比度 Token、`WarnInk`；覆盖层 `StageText`/慢网/超时 live region 延后触发（`FirstFrameWaitOverlayWindow.xaml.cs:148-198`）。
   - M6/S1-S11：在线点、按路径慢网副文、继续等待慢网文案、警告 Token、Text2 对比度、异步壁纸、按秒通知、MinHeight、S8 旋转保持、状态标题、卡片统一、错误重试焦点环均已在代码中体现（对应 `FirstFrameWaitViewModel.cs`、`FirstFrameWaitOverlayWindow.xaml(.cs)`、`RemoteWindow.xaml(.cs)`）；残余问题见 FFW-05/06/10/11。
8. **线程与响应**
   - 状态机只在 UI 线程调用（`OnUi` `RemoteViewModel.cs:2124-2135`；所有 `PublishWaitState` 调用路径均在 UI Dispatcher/同步上下文）；后台回调不使用同步 `Invoke` 阻塞清理线程；200ms 计时按格式化秒比较后通知，无每 200ms 绑定刷新（`FirstFrameWaitViewModel.cs:148-149`）；清理/重试 `await` 不阻塞 UI，串行门防重入。
9. **协议/服务端零改动**
   - `server/`、Auth/Punch/Relay、Control/Video 线协议无改动；仅客户端进程内接口/状态；自测含原有 LAN/输入/管线回归全部通过。

---

## 5. 残余风险（需实测/后续环节确认）

1. **WPF airspace / 首次 Present 真机效果未验证**：240ms 淡出是否绝对无黑帧/白帧、DWM 合成顺序、首帧 Present 面向预显示子窗口的实际画面，需 Session 1+ 交互桌面录屏或高速拍照验证（`RemoteWindow.xaml.cs:234-251,456-483`；`RemoteVideoRenderer.cs:56-110`）。
2. **覆盖层多显示器/DPI/最大化/全屏/拖动跟随**：`UpdateWaitOverlayBounds` 用 `PointToScreen` + `VisualTreeHelper.GetDpi` 转 `Left/Top` DIP 后再 `SetWindowPos` 物理像素校正（`RemoteWindow.xaml.cs:503-536`）；混合 DPI、负坐标副屏、缩放/拖动过程 1px 缝或一帧滞后、Alt+Tab 是否出现覆盖层均未验证（`03-ui.md` §10.4）。`Window.Left/Top` 与每显示器 DPI 换算的真实行为依赖 WPF/系统。
3. **Popup z-order**：控制中心/文件传输/端口映射/Toast 与 `SessionPopup`/`NetworkPopup` 是独立顶层 Popup；覆盖层改为独立 owned 顶层窗口后，谁在上层需交互桌面验证（`RemoteWindow.xaml:377-417,419+`；`03-ui.md` §2.1）。若 Popup 被覆盖层压住会阻塞等待期间功能面板使用。
4. **壁纸异步解码真机验证**：`FirstFrameWaitViewModel.BeginLoadWallpaper` 在线程池线程创建 `BitmapImage` + pack URI 解码并 Freeze（`FirstFrameWaitViewModel.cs:273-320`）；未在 Windows 实机确认 pack URI 在后台线程可解析、`Application.Current` 为空时的降级分支（`:310-318` 可能回到后台线程调用 `SetWallpaperSource` 触发跨线程 PropertyChanged）及实际解码耗时。`WallpaperCache` 无淘汰上限（当前演示壁纸数量有限）。
5. **清理超时下旧渲染器/解码器竞态**：`CleanupSessionCoreAsync` 等 `_runTask` 最多 3s（`RemoteViewModel.cs:2216-2225`）后继续 dispose `_renderer`/`_decoder`/`_connection`（`:2262-2291`）；`RemoteVideoRenderer.Dispose` 只清 `_inner`，未置 disposed/failed 标志（`RemoteVideoRenderer.cs:112-119`），若旧 `Render` 在 dispose 后继续执行会因 `_inner is null` 重建 `D3D11VideoRenderer`（`:58-72`），而新尝试复用同一 `VideoHwnd`（`RemoteViewModel.cs:1240,1254-1258`），可能用旧帧干扰新画面或泄漏 GPU 资源。需要在清理超时/卡死场景压测；建议增加 disposed 标志并禁止 Dispose 后重建。
6. **超时文案固定「已等待 15 秒」**：超时面板正文固定 15 秒（`FirstFrameWaitOverlayWindow.xaml:308`），若因系统睡眠/UI 阻塞导致实际耗时 >15s，摘要 chip 显示真实 `已等待 mm:ss`，正文仍写 15 秒；当前按设计文案固定，若产品要求严格一致需后续统一为动态/近似文案。
7. **`SystemParameters.ClientAreaAnimation` 只初始化读取一次**：`FirstFrameWaitViewModel.cs:41` 构造时固化 `ReducedMotion`；窗口打开期间用户修改系统动画设置不会动态降级，下次打开生效（可接受但需知晓）。
8. **长稳/性能/读屏真机**：分层透明窗口（`AllowsTransparency=True`）渲染整屏壁纸 + 阴影 + 900ms 旋转在低端机 CPU 占用、>60s 等待内存/计时抖动、讲述人/NVDA 实际播报顺序与初始焦点是否可听见；当前仅静态检查与 Session 0 冒烟，需交互桌面验收（`WORK_SUMMARY_FIRST_FRAME_WAIT.md` §7）。

---

## 6. 验证记录

| 命令/操作 | 结果 |
| --- | --- |
| `git diff --stat 941455d..ef6fc7e` / `fc43419..ef6fc7e` 对照 | 已核对全部新增/修改文件，未改代码、未改 `server/` |
| `/home/trae/dotnet/dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` | 全部自测通过（含首帧等待状态机、LAN 进度、hello 事件、输入门控等） |
| 前台视觉/多屏/Alt+F4 实测 | 按环境约束未执行；相关高/中风险建议交测试环节按 `03-ui.md` §10.4 + 本报告 FFW-01/02/05/10 补充 |

---

## 7. 一句话结论

状态机/协议/隐私/AttemptId 主链路实现扎实、自测通过，但 **覆盖层独立生命周期（Alt+F4 / 关闭后复用 / Fading 卡死）是必须先修的 High 缺陷**；Fading 最小化恢复、失败清理缺口、首帧前输入/胶囊误报与慢网提示淡出跳变应在 UI/VM 实现环节修复后再做交互桌面验收。
