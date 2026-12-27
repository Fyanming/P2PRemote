# P2PRemote v0.2.1 远控三缺陷根因分析报告

| 项目 | 内容 |
| --- | --- |
| 被测版本 | v0.2.1（单文件 `P2PRemote.App.exe`，App 同时承担控制端与被控端） |
| 被测提交 | `b282afb0834f38fc9e5c463c9caa4d9fc46826c05ce1f499f9682870431d82ef`（`main` / `HEAD` 一致） |
| 分析方式 | 静态代码走查为主 + Windows 实机只读探针（22266 Session 0 探针；22266 Session 1 / 32322 Session 9 窗口枚举；未改动用户运行中的 P2PRemote 进程，未改服务端） |
| 日期 | 2026-12-27 |
| 结论 | 三项均为**客户端缺陷**，无需改服务端；缺陷 1、3 已用代码 + Win32 探针锁定，缺陷 2 给出高置信静态根因并列出待实机确认的备选假设 |

---

## 0. 结论摘要

| 缺陷 | 根因结论 | 置信度 | 修复责任 |
| --- | --- | --- | --- |
| 1. 「控制中心」按钮点击无反应 | `RemoteWindow.xaml` 顶部 28px 热区 `TopHotspot`（`Panel.ZIndex=55`）始终覆盖在顶栏 `TopBar`（`ZIndex=40`）之上；按钮高 32px 垂直居中于 y=8..40，其视觉中心 y=24 落在热区内，点击被透明 `Border` 吃掉，命令未执行 | 高（代码几何 + WPF ZIndex 命中规则确定） | 客户端开发 |
| 2. 远控画面每隔几秒闪一下 | 顶栏 2.2s 自动隐藏与顶部 28px 热区唤出形成循环：光标停在顶部（如尝试点控制中心）或点击画面（子窗口命中穿透到 WPF）→ `ShowChrome` → 2.2s 后隐藏 → 120ms 内又唤出；每次 `IsChromeVisible` 变化使 `VideoArea` 高度 48↔0 重排，`UpdateVideoBounds` 被调用两次并执行 `SetWindowPos` + `SetWindowRgn(_videoHwnd, NULL, TRUE)` 强制重绘；原生视频子窗口是 `static` + `SS_BLACKRECT`（GDI 背景纯黑），重绘把 D3D11 交换链（`SwapEffect.Discard`）当前画面刷黑直到下一帧 Present，同时画面上下跳动 48px | 高（静态链路完整；实机视觉待确认，见 §2.5 备选假设） | 客户端开发 |
| 3. 远程鼠标键盘完全无效果 | 原生视频子窗口以系统类 `static` + `SS_BLACKRECT` 创建，**未带 `SS_NOTIFY`**，其 `WM_NCHITTEST` 返回 `HTTRANSPARENT(-1)`（已实机探针验证；加 `SS_NOTIFY` 返回 `HTCLIENT(1)`）。鼠标消息全部穿透到 WPF 父窗口，子类化 `VideoChildWndProc` 收不到任何鼠标消息；点击又落在 WPF 窗口导致焦点被 WPF 拿走，`FocusVideoSurface` 只在 `CanSendInput` 变化时聚焦一次，失焦后无恢复机制（`WM_KILLFOCUS` 还调用 `ReleaseInput`），键盘也收不到 | 高（Win32 探针 + 代码链路；下游闸门/信道 2/Host 注入均确认正常） | 客户端开发 |

**不是这些原因**（已排除）：

- 不是默认「仅观看」：`DevicesViewModel.ConnectDeviceCommand` 默认 `viewOnly:false`（`DevicesViewModel.cs:69`），连接弹窗 `ConnectMode` 默认 0（`DevicesViewModel.cs:365`），`SubmitConnect` 仅 `ConnectMode==1` 才仅观看（`DevicesViewModel.cs:520`）。
- 不是输入闸门卡住：`CanSendInput = IsConnected && !IsFailed && IsControlMode && !IsInputPaused && _inputController != null && HasVideoFrame && IsStreaming`（`RemoteViewModel.cs:292-293`）；首帧 Present 后 `Fading → Streaming` 单向完成（`FirstFrameWaitStateMachine.cs:217-238`），`PublishWaitState` 在进入 `Streaming` 时调用 `UpdateInputGate()` 与 `RestartHideTimer()`（`RemoteViewModel.cs:1423-1429`），`UpdateInputGate` 会 `SetEnabled(true)`（`RemoteViewModel.cs:2024-2034`）。
- 不是 Host 准入/注入被关闭：22266 与 32322 的 `host.json` 均为 `access_policy=allow`、`input_injection_enabled=true`；`HostAgent` 通过 `WindowsHostMediaFactory.CreateInputInjector()` 创建 `SendInputInjector`（`WindowsHostMediaFactory` 在 `WindowsHostMedia.cs:60-64`；`HostAgent.cs:266-274`），`InputHostOptions.Enabled = cfg.InputInjectionEnabled`、`MaxEventsPerSecond=4000`（`HostAgent.cs:473-477`）；运行实例位于交互会话（22266 Session 1 / 32322 Session 9），非 Session 0。
- 不是信道 2 收发缺失：控制端 `InputController`/`InputSender`/`InputChannel` 走 `MuxChannelIds.Input=2`（`InputChannel.cs:15-18`、`TransportConstants.cs:50-60`）；Host `RemoteSessionHost` 在 `_inputInjector != null` 时创建 `InputHostSession` 并读取同一信道 2（`RemoteSessionHost.cs:71-75`）。

---

## 1. 缺陷 1：「控制中心」按钮点击打不开、无界面响应

### 1.1 现象
远控窗口顶栏中间「控制中心」按钮，鼠标点击无界面响应，`CcPopup` 不弹出。

### 1.2 根因
`RemoteWindow.xaml` 中 `TopHotspot`（顶部 28px 唤出热区）**无条件存在且层级高于顶栏**：

- `Root` 内 `TopBar`：`Grid.Row="0" Height="48"`，`Panel.ZIndex="40"`（`RemoteWindow.xaml:141-142`）。
- `TopHotspot`：`Grid.RowSpan="2" VerticalAlignment="Top" Height="28" Background="Transparent" Panel.ZIndex="55"`，声明在 `TopBar` 之后（`RemoteWindow.xaml:374-376`）。
- WPF 命中测试按 `Panel.ZIndex` 从高到低；`Background="Transparent"` 的 `Border` 可命中。因此 y∈[0,28) 范围内所有鼠标事件先落到 `TopHotspot`。
- 「控制中心」按钮 `Height="32"`，位于 48px 顶栏内垂直居中 → 纵向占 y=8..40，视觉中心/图标/文字中心在 y≈24，**落在 TopHotspot 的 0..28 内**（`RemoteWindow.xaml:251-281`）。
- `TopHotspot` 只有 `MouseEnter="Hotspot_MouseEnter"`（`RemoteWindow.xaml:376`），没有点击处理；事件冒泡到 `Root`，`Root_PreviewMouseDown` 只调用 `ShowChrome()`（`RemoteWindow.xaml:133-134`、`RemoteWindow.xaml.cs:995-998`），不会执行 `ToggleControlCenterCommand`。

### 1.3 调用链与证据
```
点击按钮中心 (x, y≈24)
 → WPF 命中测试: TopHotspot (ZIndex 55) 优先于 TopBar (ZIndex 40)
 → Root_PreviewMouseDown → RemoteViewModel.ShowChrome()（仅重置 2.2s 隐藏计时）
 → Button.Click / ToggleControlCenterCommand 不触发
 → IsControlCenterOpen 保持 false → CcPopup 不打开
```
补充：`ToggleControlCenter` 本身实现正常（`RemoteViewModel.cs:1946-1959`：置 `IsControlCenterOpen=true`、默认 `ActiveSubmenu="quality"`、`KeepChromeAlive`），`CcPopup` 绑定 `IsOpen="{Binding IsControlCenterOpen, Mode=TwoWay}" StaysOpen="False"`（`RemoteWindow.xaml:422-423`），`OnHideTimerTick` 在 `IsControlCenterOpen=true` 时不会隐藏（`RemoteViewModel.cs:2138-2147`）。冒烟测试 `remoteVm.ToggleControlCenterCommand.Execute(null)` 直接执行命令，绕过了真实鼠标命中，故未暴露本问题（`App.xaml.cs:351`）。

### 1.4 影响范围
- 「控制中心」按钮中心区域不可点击；仅按钮最下方约 12px（y>28）可点，普通用户按视觉中心点击必失败。
- **同一遮挡影响顶栏全部控件**：控制/仅观看切换（RadioButton 高 26，y=11..37）、暂停控制（高 32）、固定/全屏/最小化/关闭（高 30，y=9..39）在 y<28 的上半部分均被 `TopHotspot` 拦截，只有下沿可点。
- 无全局 Ctrl+Alt+C 热键兜底（`App.xaml.cs` 未注册全局热键；Ctrl+Alt+F 仅在原生子窗口 WndProc 处理，见 `RemoteWindow.xaml.cs:1109-1114`）。

### 1.5 修复建议（客户端开发）
1. `TopHotspot` 仅在工具栏隐藏时启用命中：`IsHitTestVisible` 绑定 `!IsChromeVisible`（或加 DataTrigger 在 `IsChromeVisible=True` 时 `Visibility=Collapsed`/`IsHitTestVisible=False`），或将其 `ZIndex` 降到 `TopBar` 之下并仅在 `IsChromeVisible=False` 时提升。
2. 顺带把 `TopHotspot` 热区高度与顶栏按钮布局解耦（例如工具栏可见时完全禁用，避免重复处理 `Root_MouseMove` 的 y<=28 逻辑）。
3. 修复缺陷 3 后原生子窗口会真正接收鼠标，若工具栏隐藏时子窗口覆盖顶部 28px，需在子窗口 WndProc 中处理顶部热区唤出（见 §3.5）。

### 1.6 验证方法
- 实机打开远控窗口，点击「控制中心」文字/图标中心 → 应弹出 CcPopup 并默认展开「画质」子菜单。
- 点击「控制」「仅观看」「暂停控制」「固定」「全屏」「最小化」「关闭」的视觉中心均应生效。
- 工具栏隐藏时鼠标移入顶部 28px 仍能唤出工具栏；工具栏显示时点击顶栏不再被热区吞掉。
- 冒烟/单测建议补充：离屏对 `RemoteWindow` 在工具栏可见态做 `VisualTreeHelper.HitTest`，断言按钮中心命中的是 Button 而非 TopHotspot。

---

## 2. 缺陷 2：远控画面每隔几秒闪一下

### 2.1 现象
远控画面显示正常，但每隔约 2~3 秒闪一下（用户怀疑黑帧/重绘/首帧等待层误触发/显示控制切换/D3D11 渲染重建）。

### 2.2 根因（高置信）
**顶栏自动隐藏 ↔ 顶部热区唤出循环 + 原生视频子窗口被强制重绘为黑底**。

#### (1) 2.2 秒循环的触发源
- 进入 `Streaming` 后启动 2.2s 自动隐藏计时：`RestartHideTimer()` → `_hideTimer.Start()`（`RemoteViewModel.cs:2120-2128`，在 `RemoteViewModel.cs:1425-1429` 调用）。
- 计时到点：`OnHideTimerTick` 在未固定/未打开面板时置 `IsChromeVisible = false`（`RemoteViewModel.cs:2130-2153`）。
- 工具栏隐藏后，`OnCursorTick` 每 120ms 检查光标是否在窗口顶部 28px 内；若是立即 `_vm.ShowChrome()`（`RemoteWindow.xaml.cs:961-971`），`ShowChrome` 又把隐藏计时重启为 2.2s（`RemoteViewModel.cs:2103-2110`）。
- **光标停在顶部 28px（包括用户尝试点击被缺陷 1 遮挡的「控制中心」按钮时）→ 隐藏后 ≤120ms 立刻重新显示 → 约 2.2~2.3s 周期性显隐**。
- 另外，由于缺陷 3 子窗口 `HTTRANSPARENT`，用户在画面任意位置点击都会落到 WPF `Root`，`Root_PreviewMouseDown` 触发 `ShowChrome()`（`RemoteWindow.xaml.cs:995-998`），2.2s 后再次自动隐藏；即使用户不把光标停在顶部，只要在测试中点击/操作画面，也会反复触发显隐。
- 即使不操作，进入 `Streaming` 后 2.2s 的首次自动隐藏也会触发一次画面闪动。

#### (2) 每次显隐都导致视频子窗口重排 + 强制重绘
- `IsChromeVisible` 变化时 `OnVmPropertyChanged` 设置 `TopRow.Height = IsChromeVisible ? 48 : 0` 并调用 `UpdateVideoBounds()`（`RemoteWindow.xaml.cs:280-285`）。
- `TopRow` 高度变化使 `VideoArea` 高度/位置变化，触发 `VideoArea.SizeChanged`，其处理器再次调用 `UpdateVideoBounds()`（`RemoteWindow.xaml.cs:142-146`）——**一次显隐至少调用两次**。
- `UpdateVideoBounds` 对原生子窗口执行 `SetWindowPos`（`RemoteWindow.xaml.cs:915`），并在 `ScaleFactor==1.0`（默认「适应窗口」/100%）时执行 `SetWindowRgn(_videoHwnd, IntPtr.Zero, true)`（`RemoteWindow.xaml.cs:917-931`，else 分支 930 行）。`redraw=true` 会强制系统重绘子窗口。
- 原生视频子窗口是系统 `static` 控件且样式含 `SS_BLACKRECT`（`RemoteWindow.xaml.cs:167-176`：`WsChild | WsClipSiblings | SsBlackRect`），其 GDI 背景为纯黑；被强制重绘时静态控件窗口过程先用黑色填充客户区。
- D3D11 渲染器使用 `SwapEffect = SwapEffect.Discard`（`D3D11VideoRenderer.cs:29-43`）的 blt 模型交换链（`Present(1, None)`，`D3D11VideoRenderer.cs:63`）；GDI 重绘会覆盖窗口重定向表面上的已呈现内容，直到下一次 `Present`（60fps 下最多约 16.7ms，若遇关键帧/ARQ 停顿更久）才恢复，于是肉眼看到一帧黑闪。
- 同时 `VideoArea` 高度 48↔0 来回变化，画面整体上下跳动 48px 并重新拉伸，进一步放大“闪一下”的观感。

#### (3) 与用户操作叠加
用户测试时正在尝试点击画面/控制中心（缺陷 3 导致点击穿透到 WPF、缺陷 1 导致光标停在顶部热区），正好持续触发上述 2.2s 显隐循环，表现为“每隔几秒闪一下”。

### 2.3 证据链
```
_hideTimer(2.2s) → OnHideTimerTick → IsChromeVisible=false
  → RemoteWindow.OnVmPropertyChanged(IsChromeVisible)
      → TopRow.Height=0 → VideoArea.SizeChanged → UpdateVideoBounds()
      → UpdateVideoBounds() 再调用一次
  → SetWindowPos(_videoHwnd, ...) + SetWindowRgn(_videoHwnd, NULL, redraw:true)
  → static/SS_BLACKRECT 子窗口 WM_PAINT 黑底覆盖 D3D11 SwapEffect.Discard 画面
  → 下一帧 Present 才恢复（黑闪/跳动）
120ms 内 _cursorTimer.Tick → 光标仍在顶部 28px → ShowChrome() → 重复上述过程（2.2s 循环）
```
关键代码位置：
- 顶栏高度/热区/按钮：`RemoteWindow.xaml:141-142, 251-281, 374-376`
- 显隐联动重排与重绘：`RemoteWindow.xaml.cs:142-146, 280-285, 889-936, 938-976, 995-998`
- 自动隐藏计时与 Streaming 启动：`RemoteViewModel.cs:1394-1435, 2103-2128, 2130-2153`
- 原生子窗口样式：`RemoteWindow.xaml.cs:167-176`
- D3D11 交换链模型：`D3D11VideoRenderer.cs:29-43, 52-68`

### 2.4 影响范围
- 所有远控会话都会在进入 Streaming 约 2.2s 后出现一次顶栏隐藏触发的闪动；光标位于顶部 28px 或用户点击/操作画面时会周期性持续闪动。
- 画面区域在工具栏显隐时上下跳动 48px，影响观感与坐标稳定性（配合缺陷 3 时更明显）。
- 与分辨率/显示控制无关；与首帧等待状态机无关（Streaming 为单向终态）。

### 2.5 待验证假设与验证方式
主结论基于静态链路，因用户运行中的实例未打开远控窗口、且不宜在用户桌面弹窗做视觉复现，以下为实机确认步骤与备选假设：

1. **确认主因（推荐先做）**：
   - 在 v0.2.1 远控窗口点击「固定」按钮（或直接验证固定状态），或将光标移到画面中部并保持 5 秒不点击；若周期性闪动消失/显著减少，即确认是顶栏显隐循环。
   - 临时去掉 `UpdateVideoBounds` 中 `SetWindowRgn(_videoHwnd, IntPtr.Zero, true)` 的强制重绘，或把子窗口类改为无黑色背景并处理 `WM_ERASEBKGND` 返回 1，若闪动消失则确认黑底重绘链路。
2. **H2：2s GOP 关键帧叠加**（若固定工具栏、光标不在顶部仍周期性闪）：
   - Host 端 `KeyFrameInterval = Math.Max(1, fps * 2)`（`HostAgent.cs:491`，60fps → 120 帧 = 2s 一个 IDR）。
   - 验证：在客户端记录每帧 `frame.IsKeyFrame`/`frame.Width/Height` 与渲染时间，或在 Host 临时把 `KeyFrameInterval` 调大（如 fps*10），观察闪动周期是否随 GOP 变化；也可抓 `D3D11VideoRenderer.Present` 时间戳判断黑闪是否落在 IDR 大帧传输/ARQ 停顿窗口。静态代码上解码器/渲染器对关键帧无重建逻辑（`MftH264Decoder.cs:521-552`、`RemoteVideoRenderer.cs:56-110`），该假设概率较低。
3. **H3：D3D11 渲染重建/ResizeBuffers**：
   - `RemoteVideoRenderer` 仅在 `frame.Width/Height` 变化时触发 `EnsureSize → ResizeBuffers`（`RemoteVideoRenderer.cs:76-90`、`D3D11VideoRenderer.cs:70-87`）。
   - 验证：日志记录每帧宽高与 `ResizeBuffers` 次数；正常情况下 Host 采集/编码尺寸固定，不应变化。
4. **H4：Host 显示模式切换 / DXGI ACCESS_LOST 重建编码器**：
   - `RemoteSessionHost.cs:147-176` 在抓屏尺寸变化时重建编码器并打印“显示分辨率变化为…”；`DxgiDesktopCapture.cs:119-123, 236-330` 在 ACCESS_LOST 时重建 duplication。
   - 验证：查看 Host 日志是否出现上述记录；`host.json` 虽 `display_control_enabled=true`，但客户端没有定时显示控制请求（`RemoteViewModel.MonitorAsync` 仅首次同步 `HostDisplayState`，`RemoteViewModel.cs:1916-1923`），概率低。
5. **H5：首帧等待层误触发**：
   - 状态机 `Fading → Streaming` 单向，`FirstFramePresented` 仅接受前三态（`FirstFrameWaitStateMachine.cs:217-238`）；`RemoteVideoRenderer` 首帧回调只触发一次（`RemoteVideoRenderer.cs:75-86`）。
   - 验证：检查日志/AttemptId 是否出现新的等待尝试；正常不会。

### 2.6 修复建议（客户端开发）
1. **自动隐藏逻辑**：光标位于顶部热区/顶栏上（或窗口未失焦且指针在顶栏范围）时不要自动隐藏；隐藏后若光标仍停留在热区内，不应每 120ms 反复唤出形成 2.2s 循环（可加冷却或仅在鼠标真正进入/移动时唤出）。
2. **避免顶栏显隐引起视频区重排**：顶栏改为覆盖层（不改变 `VideoArea` 尺寸/位置），或显隐时只移动/调整顶部，不触发视频子窗口 `SetWindowPos` 两次。
3. **去掉无条件强制重绘**：`UpdateVideoBounds` 只在尺寸/位置真正变化时更新，且 `SetWindowRgn` 仅在缩放裁剪需要时设置；无 region 时不要以 `redraw=true` 反复 `SetWindowRgn(NULL, TRUE)`。
4. **消除黑色 GDI 背景**：视频子窗口不要用 `static`+`SS_BLACKRECT`；注册自定义窗口类（`hbrBackground = NULL`，处理 `WM_ERASEBKGND` 返回 1），并考虑改用 `DXGI_SWAP_EFFECT_FLIP_*`/DirectComposition 以避免 GDI 绘制覆盖交换链。
5. 修复缺陷 3 后，点击画面不再触发 `Root_PreviewMouseDown → ShowChrome`；需同步确保顶部热区由子窗口 WndProc 或保留的 WPF 热区处理。

### 2.7 验证方法
- 实机录屏/高速拍照对比：固定工具栏、光标移离顶部时连续观察 30s，确认无周期性黑帧/跳动；光标停在顶部 28px 与移入移出时不应出现 2.2s 循环闪动。
- 在 `UpdateVideoBounds`/`Present` 加临时计数日志，确认显隐切换期间重绘/尺寸变化次数符合预期。
- 回归首帧淡出 240ms 无黑帧（FFW 验收项）。

---

## 3. 缺陷 3：远程操作完全不生效（鼠标键盘对远端无效果）

### 3.1 现象
远控画面可正常观看，但控制端鼠标移动/点击/滚轮/键盘输入对远端无任何效果；顶栏输入状态应显示「控制中」（非仅观看/未暂停）。

### 3.2 链路逐段核查

| 链路环节 | 代码/配置 | 结论 |
| --- | --- | --- |
| 默认控制/观看模式 | `DevicesViewModel.cs:69`（`ConnectDeviceCommand` → `viewOnly:false`）；`DevicesViewModel.cs:365`（`ConnectMode=0`）；`DevicesViewModel.cs:520`（仅 `ConnectMode==1` 仅观看） | 默认控制模式，**不是仅观看** |
| 控制端输入闸门 | `RemoteViewModel.cs:292-293`（`CanSendInput` 需 `HasVideoFrame && IsStreaming`）；`RemoteViewModel.cs:2024-2034`（`UpdateInputGate` → `SetEnabled/SetPaused`）；`RemoteViewModel.cs:1423-1429`（Streaming 时开启）；`InputController.cs:51-85` | 首帧淡出完成后开启，**不是闸门卡住** |
| 控制端发送队列/信道 2 | `RemoteViewModel.cs:1278-1284` 创建 `InputController`；`InputController.cs:87-192`；`InputSender.cs:52-198`；`InputChannel.cs:15-18`（`MuxChannelIds.Input=2`） | 实现完整 |
| Host 信道 2 接收 | `RemoteSessionHost.cs:71-75` 创建 `InputHostSession`；`InputHostSession.cs:114-208` 接收/计数/限额 | 实现完整 |
| Host 准入/注入开关 | 22266 `host.json`：`access_policy=allow`、`input_injection_enabled=true`；32322 同样 | **未拒绝、未关闭** |
| Host 注入器 | `HostAgent.cs:266-274` 经 `WindowsHostMediaFactory.CreateInputInjector()` 创建 `SendInputInjector`（`WindowsHostMedia.cs:60-64`）；`HostAgent.cs:473-477` 传入 `InputHostOptions{Enabled=true, MaxEventsPerSecond=4000}`；运行实例在交互会话（22266 Session 1 / 32322 Session 9） | **注入器可用**（非 Session 0） |
| **控制端原生视频窗口捕获** | `RemoteWindow.xaml.cs:167-176` 创建 `static` + `SS_BLACKRECT` 子窗口；`RemoteWindow.xaml.cs:1034-1047` 子类化；`RemoteWindow.xaml.cs:1049-1132` 捕获 WndProc | **断点在此**：子窗口命中测试穿透，收不到鼠标；点击落到 WPF 导致焦点丢失，键盘也收不到 |

### 3.3 根因（已实机探针验证）
1. **鼠标事件被命中穿透**：
   - `RemoteWindow.xaml.cs:167-176` 使用系统类 `"static"`，样式仅 `WsChild | WsClipSiblings | SsBlackRect`，**没有 `SS_NOTIFY`**。
   - 在 22266（Windows Session 0）用与源码相同的样式创建 `STATIC` 子窗口并发送 `WM_NCHITTEST` 探测：
     - `SS_BLACKRECT`：`WM_NCHITTEST = -1`（`HTTRANSPARENT`）
     - `SS_BLACKRECT | SS_NOTIFY`：`WM_NCHITTEST = 1`（`HTCLIENT`）
   - `HTTRANSPARENT` 使所有鼠标消息（`WM_MOUSEMOVE`/`WM_LBUTTONDOWN`/`WM_LBUTTONUP`/`WM_RBUTTON*`/`WM_MOUSEWHEEL`）直接交给父窗口（WPF 顶层窗口），`VideoChildWndProc` 永远收不到这些消息，`OnRemoteMouseMove/OnRemoteMouseButton/OnRemoteMouseWheel` 不会执行。
2. **键盘焦点无法保持**：
   - `InstallInputHook` 的子类化本身有效（同进程 `SetWindowLongPtrW`），探针也验证了静态子窗口可被 `SetFocus` 聚焦（`GetFocus == child`）。
   - 但点击画面时消息落到 WPF 父窗口（因上述 `HTTRANSPARENT`），WPF 激活/命中 WPF 元素并接管 Win32 焦点；子窗口收到 `WM_KILLFOCUS` 后 `VideoChildWndProc` 还调用 `vm?.ReleaseInput()`（`RemoteWindow.xaml.cs:1126-1129`）。
   - `FocusVideoSurface()` 只在 `CanSendInput` 属性变化时 `Dispatcher.BeginInvoke` 执行一次 `SetFocus(_videoHwnd)`（`RemoteWindow.xaml.cs:313-339`）；点击/切窗后没有任何机制把焦点还给子窗口。WPF 的 `PreviewKeyDown` 只处理等待层的 Esc/Tab（`RemoteWindow.xaml.cs:431-463`），不会把键盘转发给 VM。因此键盘事件落在 WPF 窗口，`VideoChildWndProc` 的 `WM_KEYDOWN/WM_KEYUP` 分支不会执行。
3. **下游正常**：一旦事件进入 `VideoChildWndProc`，`TryGetNormalizedPoint` 坐标映射、`InputController` 闸门/队列、`InputEvent` 20 字节协议、ARQ 信道 2、`InputHostSession`、`SendInputInjector` 均已按协议实现，且 Host 侧配置允许；因此断点就是控制端捕获层。

### 3.4 影响范围
- 所有远控会话的鼠标移动/左中右键/X 键/滚轮/键盘全部无效（与用户实测一致）。
- 因点击穿透到 WPF，还连带触发 `Root_PreviewMouseDown → ShowChrome`（加剧缺陷 2 的顶栏显隐闪动）。
- Host 侧不会记录输入收到/注入计数（预期 `EventsReceived=0`），可用于验证修复。

### 3.5 修复建议（客户端开发）
1. **让原生视频子窗口可命中**：
   - 最小改动：创建样式加 `SS_NOTIFY (0x00000100)`（探针已验证 `WM_NCHITTEST` 变为 `HTCLIENT`）；或在子类 WndProc 中处理 `WM_NCHITTEST` 直接返回 `HTCLIENT (1)`。
   - 更稳妥：注册自定义窗口类（不使用系统 `static`），在 WndProc 中处理 `WM_NCHITTEST`、`WM_ERASEBKGND`（返回 1，配合缺陷 2 消除黑底）、`WM_PAINT`。
2. **键盘焦点**：
   - 子窗口 `WM_LBUTTONDOWN` 已调用 `SetFocus(hWnd)`；保持该逻辑，并在 `CanSendInput` 变真、窗口 `Activated`、从弹窗/顶栏操作返回时重新 `SetFocus(_videoHwnd)`；避免 WPF 点击/焦点管理把焦点抢回（必要时在 `HwndSource` 层处理 `WM_SETFOCUS`/`WM_KILLFOCUS` 转发或使用 `HwndHost` 托管输入）。
   - 若继续使用 `WM_KILLFOCUS → ReleaseInput`，确保恢复时只释放按键并重新聚焦，不永久关闭输入。
3. **顶部热区适配**：
   - 修复命中后，工具栏隐藏时原生子窗口覆盖窗口顶部 28px，WPF 的 `TopHotspot` 将被原生子窗口挡住（原生子窗口始终在 WPF 内容之上）。需在子窗口 WndProc 中检测鼠标进入顶部 28px 调用 `ShowChrome()`，或让子窗口避开顶部热区/使用 WPF `HwndHost` 统一输入。
4. **可选加固**：
   - 子窗口 `WM_MOUSEMOVE` 也可直接返回 `HTCLIENT` 路径；处理 `WM_CAPTURECHANGED` 释放按键；确保多屏/DPI 下坐标映射（当前 `TryGetNormalizedPoint` 用子窗口客户区归一化到 0..65535，`SendInputInjector` 用 `MOUSEEVENTF_ABSOLUTE|VIRTUALDESK`，逻辑正确）。
5. **测试补充**：
   - 双机/同机实机验证：鼠标移动、左/右/中键点击拖拽、滚轮、普通键/组合键/扩展键；确认 Host 日志出现 `[host] 输入注入就绪: Win32 SendInput`、`[input] 控制闸门: 开启`、会话结束 `[host] 输入统计: 收到>0 注入>0`。
   - 自动化：在 Windows 交互会话用真实窗口对 `VideoChildWndProc` 做 `WM_NCHITTEST`/鼠标消息注入回归。

### 3.6 验证方法
- 修复后启动两端 v0.2.1+ 实机远控：在控制端点击画面后移动鼠标，观察被控端光标是否移动；在记事本/输入框输入文本、点击按钮、滚轮滚动；确认被控端注入成功且 Host 统计 `EventsReceived/EventsInjected > 0`。
- 点击顶栏按钮后再点画面，验证焦点能回到视频子窗口（键盘仍生效）。
- 验证仅观看/暂停控制切换后输入确实被释放和禁用（回归既有闸门逻辑）。

---

## 4. 实机检查与探针记录（未改动线上服务与用户进程）

1. **版本与运行实例**
   - 22266：`P2PRemote.App(1).exe` PID 16600，交互 Session 1（用户 laofei），启动于 2026-12-27 15:16:55；主窗口 `P2PRemote` 可见，未打开远控窗口。
   - 32322：`P2PRemote.App(1).exe` PID 62836，交互 Session 9（用户 LaoFei），启动于 2026-12-27 15:18:41；主窗口在屏幕外最小化位置，未打开远控窗口。
   - 两机 `host.json`（脱敏）：`access_policy="allow"`、`input_injection_enabled=true`、`display_control_enabled=true`、`fps=60`、`bitrate_bps=20000000`；`settings.json`：`HardwareAcceleration=true`、`ResolutionIndex=0`、`ScaleIndex=0`、`Fps=60`。
2. **Win32 探针（22266 Session 0，未触碰 Session 1 桌面）**
   - 创建 `STATIC` 子窗口（样式 `WS_CHILD(0x40000000)|WS_CLIPSIBLINGS(0x04000000)|SS_BLACKRECT(0x4)`，与 `RemoteWindow.xaml.cs:167-176` 一致）：
     - `WM_NCHITTEST(0x84)` 返回 `-1 (HTTRANSPARENT)`
     - 加 `SS_NOTIFY(0x100)` 后返回 `1 (HTCLIENT)`
   - `SetFocus` 探针：两种样式下 `SetFocus(child)` 后 `GetFocus()==child`（说明 Win32 层允许静态子窗口聚焦；缺陷 3 的键盘问题是 WPF 点击抢焦点/子窗口收不到鼠标导致，而非 SetFocus API 不可用）。
3. **临时任务/文件清理**
   - 仅在 22266/32322 使用过隐藏计划任务做窗口枚举（无前台窗口）；已删除 `P2P-WinProbe` 任务与 `C:\tmp` 下探针脚本/输出，确认无残留。
   - 未停止/重启用户运行中的 P2PRemote 进程；未修改 `server/`、服务端、用户配置或显示设置。

---

## 5. 建议分工与修复优先级

| 优先级 | 缺陷 | 责任方 | 说明 |
| --- | --- | --- | --- |
| P0 | 缺陷 3 输入完全失效 | 客户端开发 | 修复原生子窗口命中（`SS_NOTIFY`/自定义类 + `WM_NCHITTEST`）与焦点管理；影响核心可用性 |
| P0 | 缺陷 1 控制中心按钮不可点 | 客户端开发 | `TopHotspot` 命中层级/条件修复；同时恢复顶栏所有按钮可点 |
| P1 | 缺陷 2 周期性闪动 | 客户端开发 | 修自动隐藏/热区循环、避免视频区重排与强制重绘、去 `SS_BLACKRECT` 黑底；与缺陷 1/3 有联动，建议同批修复并一起回归 |
| — | 服务端 | 服务器构建师 | 本三项无需服务端改动；Auth/Punch/Relay 链路已建立且视频可观看 |

**建议回归组合**：修复后必须同时验证「控制中心可点 → 不触发 2.2s 顶栏循环 → 点击画面输入生效 → 键盘焦点保持 → 顶栏显隐不再闪黑」，避免单修其中一项后由 `TopHotspot`/子窗口命中变化引入新的遮挡或热区失效。
