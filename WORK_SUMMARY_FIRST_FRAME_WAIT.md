# 远控窗口首帧等待画面 — 客户端开发总结（2026-12-26）

## 1. 任务范围与完成情况

| 任务项 | 状态 | 产出/结果 |
|---|---|---|
| 首帧前完整等待画面 | 完成 | 设备名/设备码、阶段（连接中/打洞/直连/中继/等待首帧）、当前路径（LAN Direct / WAN Direct / Relay，尝试中附 `· 连接中`，未定为「链路选择中」）、已等待时间（单调时钟 200ms Tick、按秒显示）、取消按钮；8s 锁存慢网提示；15s 超时面板（继续等待 / 断开重试） |
| 首帧淡出切换、不闪黑 | 完成 | 独立 owned 透明覆盖窗口 `FirstFrameWaitOverlayWindow` 覆盖 `VideoArea`（规避原生视频子窗口 WPF airspace），不透明底（同账号壁纸 + `ScrimCard`，跨账号/无壁纸品牌渐变）；ARQ 建立后在覆盖层下预显示原生视频子窗口 `SW_SHOWNOACTIVATE`；首帧以「解码成功且 D3D11 首次 Present 成功」为准，240ms `CubicEase EaseOut` Opacity 淡出后关闭覆盖层 |
| 超时/失败明确状态与重试 | 完成 | 15s 进入 `TimedOut`（**不取消底层连接**）；「继续等待」仅撤超时面板、不重连、不重置耗时、本尝试不再自动超时；「断开重试」立即显示新等待尝试、串行完整清理旧连接/任务后重新协商（跨账号重新取票）；失败复用现有错误卡片与既有错误分类；首帧前渲染错误进入错误态并可重试 |
| 视觉规范 | 完成 | 复用 `Tokens.xaml`/`Controls.xaml`：主聚焦蓝 `#3A7BFC`（旋转指示/阶段/焦点环）、墨黑 `#242424`（`BtnInk` 主按钮）、在线绿 `#2ED63B` 不用于进度、慢网/超时 `WarnSoft` + 琥珀图标；无百分比/ETA/伪造进度；按钮 hover/press 复用统一模板；等待面板/慢网/超时动效 160ms/240ms |
| 不阻塞 UI、功能隔离 | 完成 | 状态机/计时器/回调切 UI 线程（`BeginInvoke`）；`AttemptId` 过滤旧尝试所有异步回调；`CleanupSessionAsync` 增加串行清理门；输入门控推迟到首帧淡出完成 `Streaming` 后才启用并聚焦视频子窗口；文件/剪贴板/端口映射生命周期保持 ARQ 后启动不变；等待层只读观察 + 取消/重试两个破坏性命令 |
| 协议与服务端 | 零改动 | 未修改 `server/`、Auth/Punch/Relay、Control/Video 线协议；仅客户端进程内接口与状态 |
| 验证 | 完成 | Linux/Windows 构建 0 警告 0 错误；SelfTest 全部通过（含新增状态机用例与进度/hello 事件断言）；ProtocolIT `cross-account` 27 项 PASS；Windows `--smoke-test` PASS（含 `FirstFrameWaitOverlay OK`） |

## 2. 改动文件清单

新增：

```text
src/P2PRemote.Session/ConnectionProgress.cs             ConnectionStage / ConnectionPath / ConnectionProgress / 路径展示映射
src/P2PRemote.Session/FirstFrameWaitStateMachine.cs     纯等待状态机（可注入时间，无 I/O/定时器/线程）
src/P2PRemote.App/ViewModels/FirstFrameWaitViewModel.cs 快照→可绑定属性/命令的薄适配层
src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml   owned 透明覆盖窗口（等待/慢网/超时三态 UI）
src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml.cs 淡出、旋转指示、Esc 取消、减少动效
tests/P2PRemote.SelfTest/FirstFrameWaitTests.cs         状态机假时钟单测（8s/15s/继续等待/失败/竞态/回退）
WORK_SUMMARY_FIRST_FRAME_WAIT.md                        本总结
```

修改：

```text
src/P2PRemote.Session/ConnectionNegotiator.cs   新增 onProgress 回调（各选路节点发进度、异常吞掉仅日志）、LastPathKind；保留 LastPath/日志
src/P2PRemote.Session/RemoteSessionController.cs 可选 helloTimeout（默认 15s，WPF 传 InfiniteTimeSpan）、HostHelloReceived 事件
src/P2PRemote.App/Services/RemoteVideoRenderer.cs 拆分一次性 onFirstFramePresented 与 onFrameSizeChanged（仅 Present 成功后触发）
src/P2PRemote.App/ViewModels/RemoteViewModel.cs   接入状态机/200ms 计时器/AttemptId/命令（继续等待/重试/取消）/类型化路径/输入首帧门控
src/P2PRemote.App/Views/RemoteWindow.xaml(.cs)    移除旧静态等待遮罩；管理覆盖窗口位置/显隐/最小化/淡出/焦点归还
src/P2PRemote.App/App.xaml.cs                     --smoke-test 增加首帧等待覆盖窗口三态实例化与布局验证
tests/P2PRemote.SelfTest/Program.cs               新增状态机用例；LAN 用例断言进度序号/LAN 进度/LastPathKind；hello 事件断言
```

## 3. 关键实现说明

- **事实产生在 Session**：`ConnectionNegotiator` 在 LAN 发现/建链、回退 WAN、Punch 登记、授权取票、请求打洞、探测、直连 ARQ、中继回退/就绪各节点同步发 `ConnectionProgress`（递增 `Sequence`，不含 IP/票据/密码/密钥）；回调异常仅记日志不影响建连；`LastPathKind` 供 UI 使用，既有 `LastPath` 字符串保持兼容。
- **策略在纯状态机**：`Connecting → WaitingFirstFrame → (Fading) → Streaming`，含 `TimedOut/Failed/Cancelled`；`Elapsed` 从 `Start` 起算且不因阶段/路径回退/hello/继续等待重置；`8s` 慢网锁存；`15s` 仅首次自动进入 `TimedOut`；`WaitingFirstFrame` 后忽略阶段回退与确认路径覆盖；重复/迟到首帧忽略。
- **会话控制器**：`helloTimeout` 默认 15s 保持 CLI/probe/SelfTest 原语义；WPF 显式传 `Timeout.InfiniteTimeSpan`，由状态机负责 15s UX 超时，避免与「继续等待」冲突；`HostHelloReceived` 在控制器线程触发（订阅者异常被隔离，不影响会话）。
- **首帧语义**：`RemoteVideoRenderer` 仅在 `D3D11VideoRenderer.Render` 成功后首次触发 `onFirstFramePresented`；后续分辨率变化只走 `onFrameSizeChanged`（更新分辨率 chip/主机尺寸），不再误触发等待/淡出；渲染失败走 `onError` 不触发首帧。
- **WPF airspace**：覆盖窗口为 owned 顶层窗口，跟随 `VideoArea`（`LocationChanged/SizeChanged/StateChanged/DpiChanged/VideoArea.SizeChanged/IsChromeVisible`）；最小化隐藏、恢复重显；首帧前预显示原生子窗口于不透明覆盖层下方，首帧 Present 面向可见 HWND，淡出露出真实画面，避免黑帧；失败/取消/重试先隐子窗口、关覆盖层再显示错误卡片。
- **尝试隔离与清理**：每次尝试递增 `AttemptId` 并新建状态机；进度、hello、首帧、尺寸变化、渲染错误、会话结束、监控 Tick 均校验 `AttemptId`；重试立即进入新等待尝试（耗时从点击起算），旧回调丢弃，`CleanupSessionAsync` 通过 `SemaphoreSlim` 串行化避免重复 dispose/并发操作连接。
- **输入门控**：`InputController` 仍按原生命周期在 ARQ 建立后创建，但 `SetEnabled`/`CanSendInput` 增加 `HasVideoFrame && IsStreaming` 条件；`Fading` 完成进入 `Streaming` 后启用并聚焦原生视频子窗口；等待/超时/淡出期间覆盖层接收键鼠；重试/失败/取消经现有清理释放按下的键鼠。
- **工具栏**：等待期间不启动 2.2s 自动隐藏；进入 `Streaming` 后恢复；`ConnectionTypeText` 改为同一 `ConnectionPath` 映射（不再从中文日志字符串推断）。

## 4. 采用的 §10.2 默认契约

1. 8s/15s 计时起点：从等待画面出现/发起连接开始，同一单调时钟；继续等待不重置。
2. 继续等待后不再自动弹超时（慢网提示保留），无 30s/60s 二次提醒与客户端硬上限，直到首帧/失败/用户取消/断开重试。
3. 取消：中止当前尝试并关闭远控窗口返回设备列表。
4. 断开重试：完整断开旧连接/任务并重新走 LAN/Punch/Relay（跨账号重新取票），非仅重发 `start_video`/请求关键帧。
5. 跨账号等待画面：默认隐私安全策略，不展示被控端壁纸，使用品牌渐变 + 设备名/设备码（同账号复用设备卡片壁纸）。
6. 覆盖范围：覆盖 `VideoArea`，保留顶栏关闭/控制中心可用。
7. 首帧定义：解码成功且 D3D11 首次 Present 成功。
8. 超时视觉：琥珀警告色且底层不中断，与失败（危险红、必须重试/返回）区分。

## 5. 验证命令与结果

```bash
# Linux 构建（App / win-x64 自包含交叉编译）
/home/trae/dotnet/dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --nologo
# → 0 警告 0 错误

# Linux 自测（含新增状态机单测、LAN 进度断言、HostHelloReceived 断言）
/home/trae/dotnet/dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick
# → 全部自测通过（含 [PASS] 首帧等待状态机（8s/15s/继续等待/失败/竞态））

# Linux 协议回归（本地桩）
/home/trae/dotnet/dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account
# → CROSS_ACCOUNT_RESULT PASS（27 项 PASS）

# Windows 构建 + 运行时冒烟（8.163.29.60，Session 0，经代理 SSH；源码临时目录 C:\tmp\p2p-ffwait）
dotnet build P2PRemote.sln -c Release   # → BUILD_EXIT=0，0 警告 0 错误
P2PRemote.App.exe --smoke-test C:\tmp\p2p-ffwait-smoke.log
# → SMOKE_EXIT=0，SMOKE PASS（新增 FirstFrameWaitOverlay OK）
```

## 6. UI 复核修复（03-ui，M1–M6 + 建议项）

| 编号 | 修复内容 |
|---|---|
| M1 | 覆盖层保持 `ShowActivated=False` 不抢初始焦点；`RemoteWindow.PreviewKeyDown` 在等待/超时且非 Fading 时处理 `Esc`→取消、`Tab`→激活覆盖层并聚焦首按钮；覆盖层内 `Tab/Shift+Tab` 循环聚焦（等待=取消；超时=继续等待→断开重试）、`Esc` 取消；进入 `TimedOut` 自动激活覆盖层并聚焦「继续等待」；失败态聚焦「重试连接/重试」 |
| M2 | `CancelCommand.CanExecute` 仅允许 `Connecting/WaitingFirstFrame/TimedOut`（Fading 禁用）；`CancelWaiting` 移除 `Fading` 分支，淡出中 Esc/取消不会关窗；顶栏关闭仍可关窗 |
| M3 | 等待面板/慢网/超时三处 XAML 过渡改为 `MultiDataTrigger` 同时判断 `ReducedMotion`（`SystemParameters.ClientAreaAnimation`）：关闭动画时直接设 `Visibility=Visible/Opacity=1/Y=0`，无动画；旋转与覆盖层淡出同样遵循；壁纸淡入亦支持减少动效 |
| M4 | 阶段文字改用 `Brush.Brand700 #0B55CC`（对 `Brand50` 5.96:1 达 AA）；旋转弧/焦点环保留 `Brush.Brand500`；已同步 `DESIGN_SPEC.md §8.2` |
| M5 | 覆盖层订阅 `Wait.PropertyChanged`：阶段文字变化、慢网提示出现、超时面板出现时，通过 `UIElementAutomationPeer` 触发 `AutomationEvents.LiveRegionChanged`（延后至布局更新后）；耗时仍不播报；初始化时播报当前阶段 |
| M6 | 顶栏状态点绑定状态：等待/超时/淡出=中性灰 `Brush.Text4`，`IsConnected && IsStreaming` 才为 `Brush.Online` 绿，失败=`Brush.Danger` 红，不伪造在线 |
| S1 | 慢网副文按路径：Relay→「中继转发大帧传输可能需要更久」；LAN/WAN Direct→「大帧编码与传输可能需要更久」；Unknown→「可继续等待，或取消后重试」 |
| S2 | 继续等待后慢网标题/副文切换为「仍在等待首帧，网络较慢…」/「已确认继续等待，本实例不再自动超时」 |
| S3 | 新增 `Color.WarnInk`/`Brush.WarnInk #B27B00`；同步 `design/assets/css/tokens.css` `--warn-ink` 与 `DESIGN_SPEC.md §2.1`；覆盖层/渲染错误卡片/原硬编码 `#B27B00` 改用 Token |
| S4 | 超时说明、编码器信息、失败上下文与渲染提示改 `Brush.Text2`（4.38:1→5.87:1） |
| S5 | 壁纸改为后台异步解码（`DecodePixelWidth=1400`、`BitmapCacheOption.OnLoad`、冻结并缓存）→ 240ms 淡入；`Opacity=1`；`BitmapScalingMode=HighQuality`；不阻塞等待首屏；解码失败回退品牌渐变（45% 锚点仍为居中裁切，留待实机复核） |
| S6 | 耗时按格式化秒数比较后再通知，200ms tick 不再产生每 200ms 绑定刷新（仅整秒触发 `ElapsedText`/`TimeoutSummaryText`） |
| S7 | 等待/超时内容宿主 `MinHeight=250`，消除面板切换时卡片垂直居中跳动 |
| S8 | `BeginFade` 不再立即停旋转，改为淡出完成/窗口关闭时停止；`DESIGN_SPEC.md §7` 增补等待首帧旋转规格（22px/2.5px/900ms linear/弧长≈28%） |
| S9 | 覆盖层 `Title` 与 `AutomationProperties.Name` 随状态更新（连接中/等待首帧·设备名/等待首帧超时·设备名/连接失败/已取消） |
| S10 | 等待覆盖、失败、渲染错误三张卡片统一 `Width=456 / CornerRadius=20 / Padding=28,26` |
| S11 | 失败/渲染错误卡片按钮挂 `WaitFocusRing` 焦点环；失败时自动聚焦「重试连接/重试」 |
| S12 | 未采纳：按钮颜色 160ms 过渡属 `Controls.xaml` 全局既有实现，影响所有页面，超出本次缺陷修复范围 |

验证（本轮修复后重跑）：
- Linux `dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --nologo` → 0 警告 0 错误。
- Linux `dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` → 全部自测通过。
- Windows `dotnet build P2PRemote.sln -c Release` → `BUILD_EXIT=0`；`P2PRemote.App.exe --smoke-test` → `SMOKE_EXIT=0`、`SMOKE PASS`（含 `FirstFrameWaitOverlay OK`，新增 Fading 取消禁用断言与 reduced-motion 覆盖层 920×512 布局验证）。

## 7. 缺陷修复（04-bugs，FFW-01–FFW-11）

| 编号 | 修复内容 |
|---|---|
| FFW-01 | 覆盖层 `OnClosing` 拦截外部关闭（`AllowClose=false` 且 owner 已加载/非应用关闭时 `e.Cancel=true`）并转发 owner：等待/超时走取消语义、Fading/其他直接关闭主远控窗口；`RemoteWindow` 监听覆盖层 `Closed`：Fading 兜底 `CompleteWaitFade` 进入 Streaming，等待/超时态重建覆盖层；`EnsureWaitOverlay` 检查 `IsClosed` 重建；`Show()/Hide()` 加异常保护并记日志；`CloseWaitOverlay` 先置 `AllowClose=true` 再关闭并退订事件；owner `Closing` 置 `AllowClose=true` |
| FFW-02 | Fading 不再被 `ShowOrUpdateWaitOverlay` 重置为 Opaque/可交互；最小化/隐藏期间进入 Fading 直接视为淡出完成（恢复后直接显示视频）；恢复时若仍 Fading 立即 `CompleteWaitFade`；最小化窗口上的覆盖层 fade 不启动动画；覆盖层隐藏期间 live region 改为挂起队列，恢复可见时补发；恢复超时态补聚焦「继续等待」 |
| FFW-03 | 新增 `BeginFailureCleanup/CleanupAfterFailureAsync`：`SetFailed`、`OnRenderError` 失败即异步串行清理 `_cts`/输入/连接/控制器/解码器/剪贴板/文件/端口映射任务；`NotifyInputState`/清理属性通知切回 UI 线程 |
| FFW-04 | `InputStatusText`/Tooltip 在已连接未 Streaming 时返回「等待首帧」；`ModeStatusText`/`ModeShortLabel` 不再误报输入已开启；`CanPauseControl` 要求 `HasVideoFrame && IsStreaming`；`ShowSessionCapsule`/`ShowNetworkCapsule` 仅在 `IsConnected && !IsFailed && HasVideoFrame && IsStreaming` 显示（等待/超时/Fading 不浮在覆盖层上）；网络胶囊 FPS 初值改为 `-- fps`（仅实测更新） |
| FFW-05 | 新增 `_fadeKeepsSlowHint`：从 `Connecting/WaitingFirstFrame`（≥8s 慢网）进入 Fading 时保留慢网提示，淡出期间面板内容不跳动；从 `TimedOut` 进入 Fading 继续保留超时面板 |
| FFW-06 | 记录超时状态变化：`IsTimedOut` 变 false（继续等待/超时重试）时把焦点迁移到当前可见默认按钮（取消）；失败后重试在新覆盖层显示时将焦点迁移到取消；最小化恢复后按状态恢复视频或超时按钮焦点 |
| FFW-07 | 所有失败/取消路径统一先 `HasVideoFrame=false`、`ShowVideoSurface=false`（同步隐藏原生子窗口）再 `Fail/PublishWaitState/RequestClose/SetFailed`（`HandleConnectError`、`OnSessionEnded`、`OnRenderError`、`CancelWaiting`、`SetFailed`） |
| FFW-08 | `OnFrameSizeChanged` 增加 `IsFailed`/`RenderErrorText` 守卫并要求状态为 `Fading/Streaming`；`OnFirstFramePresented` 收紧为仅首帧前三态且未失败，迟到回调不再把 `HasVideoFrame` 置真 |
| FFW-09 | 新增 `ResolveConnectionTypeText`：`ApplyConnectionProgress` 中用状态机快照同步顶栏 `ConnectionTypeText`（候选阶段「LAN Direct · 连接中」等，确认后精确路径），与等待层/网络胶囊一致 |
| FFW-10 | 超时自动聚焦仅在 `IsActive`（主窗口或覆盖层为前台）时 `Activate()+FocusDefaultButton()`；后台/最小化仅挂起 `_pendingTimeoutFocus`，等 `Activated` 或恢复后再聚焦，不抢前台焦点/不触发任务栏闪烁 |
| FFW-11 | 失败/渲染错误卡片标题加 `x:Name` + `AutomationProperties.LiveSetting=Polite`；`IsFailed` 变真时延后布局后用 `UIElementAutomationPeer` 触发一次 `LiveRegionChanged`（渲染错误/普通失败各自标题），再聚焦重试按钮 |

回归测试：`--smoke-test` 新增 `FirstFrameWaitRegression OK` 步骤，断言覆盖层关闭转发判定、Fading 保留慢网/超时面板且禁用取消、候选/确认路径与顶栏连接类型映射、慢网路径副文与继续等待文案、首帧前胶囊/输入状态不误报；原有状态机/LAN/hello/输入等 SelfTest 全量通过。

验证（本轮修复后重跑）：
- Linux `dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --nologo` → 0 警告 0 错误。
- Linux `dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` → 全部自测通过。
- Windows `dotnet build P2PRemote.sln -c Release` → `BUILD_EXIT=0`；`P2PRemote.App.exe --smoke-test` → `SMOKE_EXIT=0`、`SMOKE PASS`（含 `FirstFrameWaitRegression OK`）。

## 8. 未完成 / 待后续验证

- 交互桌面（Session 1+）真实视觉与端到端首帧验收未执行（构建机 Session 0 无 DXGI/无交互桌面）：包括真实壁纸加载、覆盖窗口跟随/最小化/全屏/多显示器不同 DPI、240ms 淡出无闪黑、8s 慢网与 15s 超时/继续等待/断开重试/取消、中继 2560×1600 大帧等待、分辨率切换不重触发等待层、输入/文件/剪贴板/端口映射回归；留待后续 UI 复核与缺陷查找/测试环节。
- 减少动效：旋转指示与覆盖层淡出已遵循 `SystemParameters.ClientAreaAnimation`；XAML 内慢网/超时小过渡仍固定 160/240ms，后续视觉复核可统一处理。
- 已知限制不变：中继大帧吞吐/首帧耗时未修复（不在本功能范围）；4K60 仍待真 4K 显示环境验证。
