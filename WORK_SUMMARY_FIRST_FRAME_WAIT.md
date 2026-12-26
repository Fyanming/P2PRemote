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

## 6. 未完成 / 待后续验证

- 交互桌面（Session 1+）真实视觉与端到端首帧验收未执行（构建机 Session 0 无 DXGI/无交互桌面）：包括真实壁纸加载、覆盖窗口跟随/最小化/全屏/多显示器不同 DPI、240ms 淡出无闪黑、8s 慢网与 15s 超时/继续等待/断开重试/取消、中继 2560×1600 大帧等待、分辨率切换不重触发等待层、输入/文件/剪贴板/端口映射回归；留待后续 UI 复核与缺陷查找/测试环节。
- 减少动效：旋转指示与覆盖层淡出已遵循 `SystemParameters.ClientAreaAnimation`；XAML 内慢网/超时小过渡仍固定 160/240ms，后续视觉复核可统一处理。
- 已知限制不变：中继大帧吞吐/首帧耗时未修复（不在本功能范围）；4K60 仍待真 4K 显示环境验证。
