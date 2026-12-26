# 远控窗口首帧等待画面 — 测试验收报告（05-test）

| 项目 | 内容 |
| --- | --- |
| 环节 | 第 5 环节 · 测试验收（功能测试 + 缺陷回归 + 发布判定） |
| 被测提交 | `db79820b5363f2beaf5d836c9f759a28a0445ffbb3d5dc6c9d187047323be7a6`（`main` / HEAD；父提交 `ef6fc7e`，初版 `fc43419`，功能基线 `941455d`） |
| 测试代码提交 | `ef58408`（分支 `trae/agent-760c591a2feba2bd`；仅新增/补充 `tests/`，未改 `src/`、`server/`） |
| 基准文档 | `01-arch.md`、`03-ui.md`、`04-bugs.md`、`design/DESIGN_SPEC.md`、`design/assets/css/tokens.css` |
| 测试环境 | Linux 构建机（.NET SDK 10.0.100，cross-build win-x64）；Windows 联调机 `8.163.29.60:22266`（Windows 10.0.26200，.NET SDK 10.0.403，SSH Session 0，经 `127.0.0.1:18080` HTTP CONNECT 代理；**未在 Session 1 弹窗、未接管用户键鼠、未重启、未改显示设置**） |
| 日期 | 2026-12-26 |

---

## 0. 结论摘要

1. **总体判定：不可发布（验证阻塞，非功能缺陷）**。
   - **不通过项：0**；未发现需要回退代码的缺陷，db79820 的 FFW-01–FFW-11 修复在可自动化/可离屏验证范围内全部成立。
   - **未验证项：8 项（受环境限制）**：核心视觉与真实端到端仍未取得证据——240ms 淡出无黑帧、真实 DXGI/MFT 首帧、真实链路 8s 慢网/15s 超时→继续等待/断开重试/取消、真实会话下输入/文件/剪贴板/端口映射、交互桌面键盘/焦点/读屏/最小化恢复、多屏 DPI/Popup z-order/长稳。当前构建机为 Session 0，无 DXGI/交互桌面；按约定未在 Session 1 弹前台窗口，因此这些项**不能写成通过**。
   - 发布前置条件：在交互桌面（Session 1/32322）按 `03-ui.md` §10.4 + 下表“未验证清单”完成实机验收；补齐后（若无新缺陷）可发布。若仅内部试用，可灰度并重点观察首帧等待与淡出场景。
2. **通过率**：逐条判定共 **45 项**——**通过 37 / 不通过 0 / 未验证 8**；整体通过率 **82.2%（37/45）**，已执行可判定项通过率 **100%（37/37）**。
3. **自动化结果**：Linux App Release 交叉构建 0 警告 0 错误；SelfTest **30/30 PASS**（含新增 1 项边界/竞态）；ProtocolIT `cross-account` **30/30 PASS**（原 27 + 新增 3）；`agent-e2e` **18/18 PASS**；Windows 完整解决方案构建 0 警告 0 错误；Windows `--smoke-test` **SMOKE_EXIT=0 / SMOKE PASS**；Windows SelfTest 全过；新增 Windows WPF 契约测试 **11/11 PASS**。
4. **真实性**：`git diff 941455d..db79820` 功能改动仅 19 个文件（`design/`、`src/P2PRemote.App`、`src/P2PRemote.Session`、`tests/`、工作总结），**`server/` 零改动**；进度详情不含密码/IP/会话号；等待层无百分比/进度条/ETA/绿色进度。

---

## 1. 被测范围与测试环境

### 1.1 范围内
- 客户端 WPF：`FirstFrameWaitOverlayWindow`、`FirstFrameWaitViewModel`、`RemoteWindow`、`RemoteViewModel`、`RemoteVideoRenderer`、`App --smoke-test`。
- 会话状态：`FirstFrameWaitStateMachine`、`ConnectionProgress`、`ConnectionNegotiator` 进度/重选路、`RemoteSessionController` 可选 `helloTimeout`/`HostHelloReceived`。
- 回归：输入门控、剪贴板/文件传输/端口映射生命周期、LAN/Punch/Relay/跨账号授权票据流程。

### 1.2 不在范围内
- 服务端（Auth/Relay/Punch）与线协议（本功能零改动）；4K60/中继吞吐优化；远程命令行/虚拟屏/关闭显示器等既有功能实现。

### 1.3 环境与复现方法

**Linux 构建机**
```bash
cd /workspace/P2PRemote-itz83k2j
# App（win-x64 自包含交叉编译）
/home/trae/dotnet/dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --nologo
# 自测（30 项）
/home/trae/dotnet/dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick
# 协议回归（本地协议桩，30 项）
/home/trae/dotnet/dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account
# HostAgent 全链路回归（18 项）
/home/trae/dotnet/dotnet run --project tests/P2PRemote.ProtocolIT -c Release --no-build -- agent-e2e
```

**Windows 联调机（8.163.29.60:22266，SSH Session 0）**
- 连接方式：SSH 22266 经 `127.0.0.1:18080` HTTP CONNECT（`ProxyCommand` 隧道）+ `SSH_ASKPASS`/`setsid` 非交互密码登录；未触碰 Session 1 桌面。
- 源码同步：工作区 tar 包（排除 `.git/bin/obj`）→ `C:\tmp\p2p-src.tgz` → 解压 `C:\tmp\p2p-ffwait-test`（临时目录，验证后清理）。
- 命令（在远程 cmd/PowerShell 中执行；构建机本机通过 `winrun.sh` 封装 SSH）：
```bat
cd /d C:\tmp\p2p-ffwait-test
dotnet build P2PRemote.sln -c Release --nologo
dotnet build tests\P2PRemote.AppTests\P2PRemote.AppTests.csproj -c Release -r win-x64 --nologo
powershell -NoProfile -Command "& C:\tmp\p2p-ffwait-test\tests\P2PRemote.AppTests\bin\Release\net10.0-windows\win-x64\P2PRemote.AppTests.exe; Write-Output ('APP_TESTS_EXIT=' + $LASTEXITCODE)"
powershell -NoProfile -Command "$p = Start-Process -FilePath C:\tmp\p2p-ffwait-test\src\P2PRemote.App\bin\Release\net10.0-windows\win-x64\P2PRemote.App.exe -ArgumentList '--smoke-test','C:\tmp\p2p-ffwait-test\smoke.log' -Wait -PassThru; Write-Output ('SMOKE_EXIT=' + $p.ExitCode); Get-Content C:\tmp\p2p-ffwait-test\smoke.log"
dotnet run --project tests\P2PRemote.SelfTest -c Release --no-build -- --quick
```
- 限制：Session 0 无 DXGI/交互桌面，真实抓屏/硬编硬解/视频子窗口 Present、WPF 可见合成、键鼠注入不可执行；因此所有需要交互桌面或真实视频链路的项标为“未验证”。

### 1.4 本次补充的测试代码（提交 `ef58408`）
| 文件 | 内容 |
| --- | --- |
| `tests/P2PRemote.SelfTest/FirstFrameWaitTests.cs` | 新增 `TestEdgesAndRaces`：8s/15s 精确边界、自定义阈值、时钟负差钳制、首帧先到防超时、同刻“超时→首帧/首帧→超时”竞态、超时/失败/淡出竞态、重复失败保留首错、Idle 边界、Start 完整重置、防重触发、确认后不再超时、进度序号/阶段/超时期间更新、hello 字段缺失与阶段边界、路径映射 |
| `tests/P2PRemote.SelfTest/Program.cs` | 注册新状态机用例 |
| `tests/P2PRemote.ProtocolIT/MockServers.cs` | 本地 Auth 桩增加 `AuthorizeSuccessCount` 计数 |
| `tests/P2PRemote.ProtocolIT/Program.cs` | 新增 `negotiator-progress-sequence`、`negotiator-progress-no-secret`、`negotiator-retry-reconnect-refetch-ticket`（释放旧连接后完整重连，断言 Auth 成功签发次数 +1、路径有效） |
| `tests/P2PRemote.AppTests/`（新增，`net10.0-windows`/WPF，不在 `.sln` 内） | 覆盖层/VM 契约测试 11 项：状态→文案/命令门控、慢网/路径/继续等待/标题、耗时格式与按秒通知、无伪造进度、覆盖层 Token/无障碍/布局/减少动效、FFW-01 转发静态与离屏真实 `Closing`、`RemoteWindow` 离屏覆盖层跟随/最小化/Fading/重建、壁纸异步与跨账号隐私、FFW-09 顶栏映射、清理线程亲和性 |

---

## 2. 构建与自动化结果

| # | 项目 | 命令 | 结果 |
| --- | --- | --- | --- |
| E1 | Linux Release 构建（App，win-x64 自包含交叉编译） | `dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64 --nologo` | **通过**：`已成功生成。0 个警告 0 个错误`（耗时 11.42s） |
| E2 | Linux SelfTest `--quick` | `dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` | **通过**：30 项全部 `[PASS]`，`全部自测通过。`，exit 0；含 `首帧等待状态机（8s/15s/继续等待/失败/竞态）`、`首帧等待状态机边界/竞态/防重触发（补充）` |
| E3 | Linux ProtocolIT `cross-account`（本地桩） | `dotnet run --project tests/P2PRemote.ProtocolIT -c Release -- cross-account` | **通过**：30 项 `[PASS]`，`CROSS_ACCOUNT_RESULT PASS`，exit 0；含 `negotiator-progress-sequence`（count=8~10，stages 覆盖 Preparing/Punching/Direct[/Relay]）、`negotiator-progress-no-secret`、`negotiator-retry-reconnect-refetch-ticket (auth_before=5 auth_after=6 path=WanDirect)` |
| E4 | Linux ProtocolIT `agent-e2e` | `dotnet run --project tests/P2PRemote.ProtocolIT -c Release --no-build -- agent-e2e` | **通过**：18 项 `[PASS]`，`AGENT_E2E_RESULT PASS`，exit 0（同账号/跨账号/LAN、视频/剪贴板/文件/端口映射/输入/显示控制） |
| E5 | Windows 完整解决方案构建 | `dotnet build P2PRemote.sln -c Release --nologo`（`C:\tmp\p2p-ffwait-test`） | **通过**：`BUILD_EXIT=0`、`0 个警告 0 个错误`（耗时 49.29s） |
| E6 | Windows WPF 冒烟 | `P2PRemote.App.exe --smoke-test C:\tmp\p2p-ffwait-test\smoke.log` | **通过**：`SMOKE_EXIT=0`；日志依次 `LoginView OK / ShellView/DevicesView OK / SettingsView tab 0..3 OK / ConnectDialog OK / RemoteWindow OK / FirstFrameWaitOverlay OK / FirstFrameWaitRegression OK / SMOKE PASS` |
| E7 | Windows SelfTest + 补充 AppTests | `dotnet run --project tests\P2PRemote.SelfTest -c Release --no-build -- --quick`；AppTests 构建并运行 | **通过**：SelfTest 30/30 `全部自测通过。`；AppTests 构建 `0 警告 0 错误`，运行 **11/11 `[PASS]`**，`APP_TESTS PASS`，`APP_TESTS_EXIT=0` |

AppTests 通过项（Windows Session 0 离屏）：
```
[PASS] 状态映射与命令门控
[PASS] 慢网文案/路径/继续等待/标题
[PASS] 耗时格式化与按秒通知
[PASS] 无伪造进度/百分比/ETA
[PASS] 覆盖层资源/Token/无障碍/混合布局
[PASS] 覆盖层外部关闭转发判定（FFW-01）
[PASS] 壁纸异步加载与跨账号隐私
[PASS] 静态顶栏路径映射（FFW-09）
[PASS] 流程线程亲和性（清理门竞争时后台线程停止计时器/标量通知）
[PASS] 覆盖层真实 Closing 转发（FFW-01/M2，离屏窗口）
[PASS] RemoteWindow 覆盖层跟随/最小化/Fading/重建（FFW-01/02，离屏）
```

---

## 3. 逐条判定（通过 / 不通过 / 未验证）

> 说明：证据列中“SelfTest”指 `P2PRemote.SelfTest`；“ProtocolIT”指 `P2PRemote.ProtocolIT`；“AppTests”指新增 `tests/P2PRemote.AppTests`（Windows Session 0 离屏运行）；“代码”指对 db79820 源码的逐行核对（附文件:行号）。未验证均因环境限制，不写成通过。

### 3.1 状态机与契约（A）

| 编号 | 检查项 | 判定 | 证据 |
| --- | --- | --- | --- |
| A1 | 8s 慢网提示：7.999s 不触发、8.000s 触发、锁存；连接/等待首帧文案；Relay/直连副文；继续等待后文案；无闪烁/抖动 | **通过** | SelfTest `首帧等待状态机` + `边界/竞态/防重触发`（7.9/8/9s、自定义 2s 阈值、负差钳制）；AppTests `慢网文案/路径/继续等待/标题`（S1/S2 分支文案、Fading 保留）；代码 `FirstFrameWaitStateMachine.cs:197-214`、`FirstFrameWaitViewModel.cs:84-86,106-139,143-224` |
| A2 | 15s 超时：14.999s 不超时、15.000s 进入 `TimedOut`；仅自动一次；超时继续累计耗时；**不取消底层连接/不 dispose/不重发协议**；超时摘要真实阶段/路径/耗时 | **通过** | SelfTest 精确边界 + 超时后继续计时不重复触发；AppTests `TimedOut` 摘要/文案/按钮/延迟；代码 `FirstFrameWaitStateMachine.cs:197-214`（仅切状态，无取消动作）、`RemoteViewModel.cs:1394-1451`（计时继续）、`RemoteSessionController.cs:38-46,75-77,99-103`（WPF 传 `InfiniteTimeSpan`，无 15s hello 硬超时） |
| A3 | 继续等待：仅 `TimedOut` 有效；不重连/不重置耗时/不再自动超时；未连接时回 `Connecting` 保留阶段/候选；慢网保留 | **通过** | SelfTest（含确认后 45s/60s 不再超时、耗时保持、未连接回 Connecting）；AppTests 文案/`ContinueWaitingCommand` 门控；代码 `FirstFrameWaitStateMachine.cs:241-257`、`RemoteViewModel.cs:1453-1463`（无清理/重连调用，仅状态机+发布） |
| A4 | 断开重试：完整清理旧连接/任务后重建选路；跨账号重新取票（不复用旧票）；单飞/重试期间禁用；新 AttemptId/耗时从 0 | **通过** | ProtocolIT `negotiator-retry-reconnect-refetch-ticket`（旧连接释放后再次 `ConnectAsync`，`auth_before=5 auth_after=6`、路径有效；`negotiator-ticket-expired-refetch-retry` 原有）；AppTests `SetRetrying` 禁用继续/重试+取消可用；代码 `RemoteViewModel.cs:1547-1577`（新 AttemptId→`CleanupSessionAsync`→`StartCoreAsync(reuseAttempt:true)`）、`ConnectionNegotiator.cs:246-263`（每次取票/被拒重取） |
| A5 | 取消：关窗返回列表；先隐原生视频再关覆盖层；释放输入/清理；命令仅等待/超时可用 | **通过** | AppTests `CancelCommand` 回调与门控、离屏真实 `Closing` 转发取消回调并关闭 owner；代码 `RemoteViewModel.cs:1465-1485`（`ShowVideoSurface=false`→`Cancel`→发布→`RequestClose`）、`Views/RemoteWindow.xaml.cs:800-821`、`MainViewModel.cs:102-118` 窗口 `Closed` 后调用 `vm.DisposeAsync()`；真实窗口取消全流程见 D8 未验证 |
| A6 | Fading 不可取消：`CancelCommand`/`CancelWaiting`/Esc/覆盖层窗口均不能取消关窗；顶栏关闭仍可关窗 | **通过** | AppTests（Fading `CancelCommand=false`、Continue/Retry=false；离屏 Fading 外部关闭不触发取消回调）；代码 `FirstFrameWaitViewModel.cs:43-47`、`RemoteViewModel.cs:1465-1475`（编排双重门控）、`Views/RemoteWindow.xaml.cs:431-440`、`FirstFrameWaitOverlayWindow.xaml.cs:284-289` |
| A7 | 首帧与超时/失败竞态：同刻两种顺序；超时→首帧直接 Fading；首帧后 Tick 不超时；Fading 中失败→Failed 且淡出完成不覆盖；Failed 后迟到首帧/继续/淡出忽略；Failed 后重复 Fail 保留首错 | **通过** | SelfTest `边界/竞态/防重触发` tie1/tie2、fadeFail、race；代码 `FirstFrameWaitStateMachine.cs:217-271`、`RemoteViewModel.cs:1772-1800`（IsFailed/RenderError 守卫）、`1829-1858`（渲染错误 preFirstFrame 判断含 Fading） |
| A8 | AttemptId 丢弃旧回调：进度/hello/首帧/尺寸变化/渲染错误/会话结束/监控 tick/淡出完成均绑定捕获 AttemptId 并校验；重试先新 AttemptId 再清理，旧连接返回后 dispose | **通过** | 代码逐回调核对：`RemoteViewModel.cs:1191-1202`（当前性判定）、`1246-1258`（Connect 返回后校验并 dispose 旧连接）、`1300-1324`、`1339-1343`、`1365-1371`、`1774-1784`、`1804-1818`、`1831-1837`、`1889-1894`、`1497-1501`、`1937`；真实并发重试端到端归 D8 未验证 |
| A9 | 尺寸变化不重触发等待层：首帧回调仅一次；后续尺寸只更新 chip；状态机重复首帧/淡出忽略；窗口缩放不重建覆盖层 | **通过** | SelfTest `noRetrigger` 5 次重复首帧/淡出/Tick 仍 Streaming；AppTests `RemoteWindow` 缩放后仍唯一覆盖层且尺寸跟随 `VideoArea`；代码 `RemoteVideoRenderer.cs:56-100`（`_firstFrameSignaled` 一次性、首帧 Present 成功后才回调）、`RemoteViewModel.cs:1802-1827`（仅 `Fading/Streaming` 更新）；真实 DXGI 分辨率切换见 D8/D9 未验证 |
| A10 | 单调时钟与计时：200ms tick 按整秒通知；最小化/卡顿后按真实耗时直接进入正确状态 | **通过** | AppTests `耗时格式化与按秒通知`（同秒 4 次 tick 0 通知、跨秒 1 次）、`FormatElapsed` 边界；SelfTest 负时间差钳制/45s/60s；代码 `RemoteViewModel.cs:1189,1437-1451`（`Stopwatch.GetElapsedTime`）、`FirstFrameWaitViewModel.cs:270-280`；最小化恢复状态由 AppTests 离屏实测（等待/Fading） |

### 3.2 缺陷回归（FFW-01–FFW-11，B）

| 编号 | 检查项 | 判定 | 证据 |
| --- | --- | --- | --- |
| B1 | FFW-01 覆盖层 Alt+F4/Closing/Closed 兜底与 Fading 卡死：外部关闭转发 owner；`AllowClose` 区分级联；`Closed` 后重建；`EnsureWaitOverlay` 不复用已关闭；`Show/Hide` 异常保护；`Fading` 外部关闭兜底 `CompleteWaitFade` | **通过**（真实 Alt+F4 按键见 D8 未验证） | AppTests `覆盖层外部关闭转发判定`（5 组真假矩阵）、`覆盖层真实 Closing 转发`（离屏真实 `Window.Close()`：等待态转发取消并关主窗口；Fading 不触发取消但关闭主窗口且无残留；`AllowClose=true` 独立关闭不转发）、`RemoteWindow 覆盖层重建`（外部关闭后新实例出现）；代码 `FirstFrameWaitOverlayWindow.xaml.cs:41-88`、`Views/RemoteWindow.xaml.cs:217-224,619-689,691-745,764-821`、`RemoteViewModel.cs:1497-1509`（Fading→Streaming） |
| B2a | FFW-02（前半）Fading 期间最小化/恢复：不强制重置 `Opacity=1`/可交互重现；最小化中进入 Fading 恢复后不重现等待层；等待态最小化隐藏/恢复重显 | **通过** | AppTests `RemoteWindow 覆盖层跟随/最小化/Fading/重建`：等待态最小化 `IsVisible=false`→恢复重显；最小化期间 Apply Fading→恢复后覆盖层不可见或不可交互；代码 `Views/RemoteWindow.xaml.cs:477-528,691-706,764-783`、`FirstFrameWaitOverlayWindow.xaml.cs:159-165` |
| B2b | FFW-02（后半）超时最小化恢复自动聚焦「继续等待」与延迟 live region 补发 | **未验证** | 需交互桌面真实焦点/最小化恢复；代码审阅已实现：`Views/RemoteWindow.xaml.cs:477-528,532-576`、`FirstFrameWaitOverlayWindow.xaml.cs:237-276`（`_pendingLiveRegion` + `IsVisibleChanged` 补发） |
| B3 | FFW-03 首帧前失败清理：`SetFailed`/`OnRenderError` 立即异步清理连接/控制器/解码器/输入/功能任务；清理串行门；后台线程属性通知安全 | **通过** | 代码 `RemoteViewModel.cs:1736-1770,1829-1858,2229-2389`（`BeginFailureCleanup`→串行 `CleanupSessionAsync`）、AppTests `流程线程亲和性`（后台线程停/启 `DispatcherTimer` 与标量 `PropertyChanged` 绑定更新无异常且生效）；真实失败后台连接/端口映射停止时序见 D8 未验证 |
| B4 | FFW-04 首帧前输入状态与胶囊误报：输入状态「等待首帧」；`ModeStatusText`/`ModeShortLabel` 不报已开启；`CanPauseControl` 需 Streaming；会话/网络胶囊仅 Streaming 显示；FPS 初值 `-- fps` | **通过** | Windows smoke 断言未连接/首帧前胶囊不显示、`InputStatusText=未连接`、`ModeStatusText=未连接`、`CanPauseControl=false`（`App.xaml.cs:131-137`）；AppTests 无伪造进度；代码 `RemoteViewModel.cs:257-344,623-624,2024-2034,2120-2128`；首帧前真实 UI 截图见 D8 未验证 |
| B5 | FFW-05 ≥8s 慢网提示进入 Fading 不折叠、淡出期间内容不跳动；超时进入 Fading 保留超时面板 | **通过** | AppTests：Fading 后 `ShowSlowHint=true`、`ShowWaitingPanel=true`，慢网 Border `Visibility=Visible` 且高度变化 <0.1；超时→Fading `ShowTimeoutPanel=true`/`ShowSlowHint=false`；代码 `FirstFrameWaitViewModel.cs:77-86,156-169` |
| B6 | FFW-06 超时执行「继续等待/断开重试」后焦点迁到可见默认按钮；失败重试新覆盖层后焦点迁移 | **未验证** | 需真实交互桌面键盘焦点（Session 0 离屏窗口无真实激活/焦点）；代码审阅已实现：`Views/RemoteWindow.xaml.cs:388-429,747-762,578-617`、`FirstFrameWaitOverlayWindow.xaml.cs:181-197` |
| B7 | FFW-07 失败/取消顺序：先 `HasVideoFrame=false`、`ShowVideoSurface=false`（同步隐藏原生子窗口）再 Fail/发布/关覆盖层/显示错误卡 | **通过** | 代码核对全部路径：`RemoteViewModel.cs:1465-1484`（取消）、`1707-1712`（建连错误）、`1720-1726`（会话结束）、`1837-1848`（渲染错误）、`1736-1743`（SetFailed）；黑窗实际暴露视觉见 D4/D8 未验证 |
| B8 | FFW-08 首帧后失败后迟到 `OnFrameSizeChanged` 不得把 `HasVideoFrame`/分辨率置真；`OnFirstFramePresented` 只接受首帧前三态且未失败 | **通过** | 代码 `RemoteViewModel.cs:1772-1800`（IsFailed/RenderError + 状态白名单）、`1802-1827`（仅 Fading/Streaming 且未失败）；状态机防重触发 SelfTest（A9） |
| B9 | FFW-09 顶栏 `ConnectionTypeText` 与等待层路径 chip 同源：候选 `LAN/WAN Direct · 连接中`、`Relay · 连接中`、`链路选择中`；确认后精确路径 | **通过** | AppTests `静态顶栏路径映射`（5 种）；Windows smoke `FirstFrameWaitRegression OK`（`App.xaml.cs:268-276`）；代码 `RemoteViewModel.cs:1339-1363` |
| B10 | FFW-10 15s 超时自动聚焦不抢前台：仅主窗口/覆盖层为前台时激活聚焦；后台/最小化仅挂起，`Activated`/恢复后补做 | **未验证** | 需交互桌面多任务/前台切换实测（Session 0 无交互焦点/任务栏）；代码审阅已实现：`Views/RemoteWindow.xaml.cs:530-576,465-475` |
| B11 | FFW-11 失败/渲染错误标题向读屏播报一次并聚焦重试 | **未验证** | 需 NVDA/讲述人真机确认播报；代码/属性已核对：`RemoteWindow.xaml:331-332,351-352`（`LiveSetting=Polite`+`x:Name`）、`RemoteWindow.xaml.cs:362-386`（延后 `RaiseLiveRegion`，按渲染错误/普通失败分支） |

### 3.3 UI 复核修复回归（M1–M6，C）

| 编号 | 检查项 | 判定 | 证据 |
| --- | --- | --- | --- |
| C1 | M1 键盘可达：覆盖层不抢初始焦点；主窗口 Esc 取消、Tab 进入覆盖层聚焦默认按钮；覆盖层 Tab/Shift+Tab 循环（等待=取消；超时=继续等待→断开重试）、Esc 取消；进入超时聚焦继续等待 | **未验证** | 需交互桌面真实键盘事件/焦点环；代码审阅已实现：`FirstFrameWaitOverlayWindow.xaml:7`（`ShowActivated=False`）、`.xaml.cs:284-328`（Esc/Tab 循环/禁用跳过）、`Views/RemoteWindow.xaml.cs:431-463`（PreviewKeyDown Esc/Tab）、`FirstFrameWaitOverlayWindow.xaml:15-24,173-175,232-237`（焦点环/无障碍名称） |
| C2 | M2 Fading 禁取消（CanExecute/编排/Esc） | **通过** | AppTests（Fading `CancelCommand=false`、继续/重试=false、离屏 Fading 外部关闭不走取消）；代码 `FirstFrameWaitViewModel.cs:43-47`、`RemoteViewModel.cs:1465-1475`；Windows smoke `Fading 期间取消命令应禁用`（`App.xaml.cs:185-191`） |
| C3 | M3 减少动效：等待/慢网/超时/壁纸过渡直接到终态；旋转不启动；淡出瞬时完成 | **通过** | AppTests（`reducedMotion:true` 下慢网 Border 可见且 `Opacity=1`；覆盖层 920×512 布局通过）；代码 `FirstFrameWaitOverlayWindow.xaml:38-64,104-131,189-222,264-297`（`MultiDataTrigger ReducedMotion`）、`.xaml.cs:99-102,159-165`；注：全局 `Controls.xaml` 按钮 hover 位移/按压缩放未随减少动效降级，属既有效果（03-ui S12/全局），非 M3 修复范围，列为残余 |
| C4 | M4 对比度：阶段文字 `Brand700 #0B55CC` on `Brand50 #EDF4FF` = 5.96:1（AA）；旋转/焦点 `Brand500 #3A7BFC`；辅助 `Text2` 5.87:1；`WarnInk #B27B00` on `WarnSoft #FFF6DE` = 3.40:1 | **通过** | AppTests 运行时读取资源：阶段文字色 `#0B55CC`、Brand500 `#3A7BFC`、WarnInk `#B27B00`、Online `#2ED63B`、Ink800 `#242424`；`Tokens.xaml:8-54,85`、`DESIGN_SPEC.md §2.1/§8.2` 同步；对比度实测计算值 5.96/5.87/3.40/15.52 |
| C5 | M5 LiveRegion：阶段文字变化、慢网出现、超时出现触发 `LiveRegionChanged`；耗时秒更新不播报；隐藏期间挂起、恢复补发；初始阶段播报 | **通过**（真机读屏见 B11 未验证） | AppTests 断言 `StageTextBlock/SlowHintTitleText/TimeoutTitleText` 均 `AutomationLiveSetting.Polite`；代码 `FirstFrameWaitOverlayWindow.xaml.cs:103-106,199-282`（`StageText`/`ShowSlowHint`/`IsTimedOut`、延后 `DispatcherPriority.Loaded`、`_pendingLiveRegion` 队列、`ElapsedText` 不订阅） |
| C6 | M6 在线绿点条件：默认灰 `Text4`；`IsConnected && IsStreaming` 才 `Online #2ED63B`；失败 `Danger` | **通过** | 代码/XAML 核对 `Views/RemoteWindow.xaml:188-207`；等待/超时/淡出/失败时 `IsStreaming=false`（`RemoteViewModel.cs:287`、`PublishWaitState`），smoke 首帧前胶囊不显示 |

### 3.4 真实性与隔离（D）

| 编号 | 检查项 | 判定 | 证据 |
| --- | --- | --- | --- |
| D1 | 路径/阶段真实、无伪造百分比/ETA：进度来自协商器真实节点且序号单调；等待层四阶段+连接中占位；路径三态；无百分比/进度条/ETA/绿色进度 | **通过** | ProtocolIT `negotiator-progress-sequence`（count=8~10，Preparing/Punching/Direct[/Relay]，严格递增）、`negotiator-progress-no-secret`；SelfTest 阶段回退/确认路径锁定/非法 `WaitingFirstFrame` 进度拒绝；AppTests 全状态文案无 `%`/ETA/预计/剩余、无 `ProgressBar`、素材/布局检查；代码 `ConnectionNegotiator.cs:112-128,158-248,568-643`、`ConnectionProgress.cs:4-69`、`FirstFrameWaitStateMachine.cs:135-183` |
| D2 | 输入首帧门控：`CanSendInput`/`InputController.SetEnabled` 要求 `HasVideoFrame && IsStreaming`；Fading 完成才聚焦视频子窗口；等待/超时/失败不发送输入并释放按键 | **通过** | 代码 `RemoteViewModel.cs:268-269,2024-2034,2089-2092`、`PublishWaitState`（Streaming 才 `UpdateInputGate`）、`Views/RemoteWindow.xaml.cs:313-339`；SelfTest 输入 5 项全过（闸门/暂停释放/快捷键/端到端）；Windows smoke `InputStatus/CanPauseControl`；真实首帧后输入注入见 D8 未验证 |
| D3 | 文件/剪贴板/端口映射生命周期：仍在 ARQ 建立后启动；等待层只读观察不启动/停止/阻塞；失败/重试/取消经 `_cts`/清理释放 | **通过** | SelfTest `剪贴板会话`/`文件传输端到端`/`端口映射端到端`/`Host 会话整合端到端` 全过；ProtocolIT `agent-e2e`（clipboard/file/port/input/display 全链路）18/18；代码 `RemoteViewModel.cs:1276,2423-2455`（ARQ 后启动）、`2229-2389`（清理），等待层仅绑定 `Wait` 命令；真实 WPF 同屏操作见 D8 未验证 |
| D4 | 无首帧不黑屏 / 240ms 淡出真实视觉：不透明覆盖层（品牌渐变+壁纸+遮罩）、ARQ 后子窗口预显示于覆盖层下、240ms `CubicEase EaseOut` 淡出、减少动效瞬时 | **未验证** | 逻辑/布局证据：代码 `FirstFrameWaitOverlayWindow.xaml:27-70`、`.xaml.cs:145-178`、`RemoteViewModel.cs:1270-1273`、`Views/RemoteWindow.xaml.cs:252-275,764-798`；AppTests 离屏布局与减少动效通过；**真实 DXGI Present、DWM 合成、240ms 淡出是否无黑/白帧必须交互桌面录屏/高速拍照确认（Session 0 无 DXGI）** |
| D5 | 跨账号壁纸隐私：`IsAssist` 不展示被控端壁纸/真实名，仅品牌渐变+设备码+「协助设备 NNNN」；同账号复用设备卡片 `WallpaperUri`；壁纸异步解码不阻塞 | **通过** | AppTests `壁纸异步加载与跨账号隐私`（同账号 pack URI 后台解码成功；null/跨账号 `HasWallpaper=false`、`WallpaperSource=null`，不串缓存）；代码 `RemoteViewModel.cs:253-255`、`DevicesViewModel.cs:503-514`（协助名/`ApplyWallpaper(false)`）、`FirstFrameWaitViewModel.cs:282-341`（`Task.Run`+`DecodePixelWidth=1400`+`OnLoad`+冻结缓存）；真实跨账号视觉见 D8 未验证 |
| D6 | 不阻塞 UI 线程：后台回调 `BeginInvoke`；计时器 200ms 仅轻量更新；清理/重试异步串行；壁纸异步；失败清理后台线程亲和性 | **通过** | AppTests `耗时按秒通知`、`壁纸异步加载`、`流程线程亲和性`；代码 `RemoteViewModel.cs:1220-1325,1437-1451,2216-2227,2229-2389,3022-3043`、`FirstFrameWaitOverlayWindow.xaml.cs:237-282`；长稳/弱网见 D9 未验证 |
| D7 | 范围仅客户端 WPF 与会话状态，不改服务端/线协议 | **通过** | `git diff --stat 941455d..db79820`：19 个文件，仅 `design/`、`src/P2PRemote.App`（含 `Resources/Tokens.xaml`、`Services/RemoteVideoRenderer.cs`、`ViewModels`、`Views`、`App.xaml.cs`）、`src/P2PRemote.Session`（`ConnectionNegotiator.cs`、`ConnectionProgress.cs`、`FirstFrameWaitStateMachine.cs`、`RemoteSessionController.cs`）、`tests/`、`WORK_SUMMARY_FIRST_FRAME_WAIT.md`；`git diff 941455d..db79820 -- server` 为空；ProtocolIT 协议校验全过 |
| D8 | 真实端到端 WPF 会话：真实链路下 8s 慢网、15s 超时→继续等待/断开重试/取消、跨账号重新取票、首帧 240ms 淡出、首帧后输入/文件/剪贴板/端口映射、跨账号壁纸、Alt+F4/窗口关闭真实交互、中继 2560×1600 大帧首帧 | **未验证** | 环境限制：构建机 Linux 无 DXGI；Windows 仅 Session 0 离屏，未在 Session 1 弹前台窗口、未接管键鼠；流程逻辑在 A1–A10 已由状态机/VM/离屏窗口与本地协议桩覆盖，但真实链路与真实视频呈现未观测 |
| D9 | 多屏/混合 DPI/150%/全屏/最大化/拖动跟随、Popup（控制中心/文件/端口/Toast/胶囊）z-order、>60s 长稳/内存、弱网/断线重连真实网络 | **未验证** | 需交互桌面/GPU 机实测（`03-ui.md` §10.4 清单第 1–2、11 项）；离屏仅验证 1280×800→1000×640 缩放跟随与 920×512 最小布局不溢出（AppTests） |

### 3.5 建议项（S，1 项汇总）

| 编号 | 检查项 | 判定 | 证据 |
| --- | --- | --- | --- |
| S1 | 03-ui 建议项：S1 慢网副文按路径、S2 继续等待文案、S3 `WarnInk` Token、S4 `Text2` 关键说明、S6 按秒通知、S7 `MinHeight=250`、S8 淡出中旋转继续、S9 标题随状态、S10 卡片统一 456/r20/p28,26、S11 错误卡焦点环；S12 按钮颜色 160ms 过渡未采纳（全局既有） | **通过** | AppTests 验证 S1/S2/S3/S4/S6/S9/S10 相关文案、Token、布局与按秒通知；代码 `FirstFrameWaitOverlayWindow.xaml:96-97,306-316`、`.xaml.cs:181-197`、`RemoteWindow.xaml:324-371`、`FirstFrameWaitViewModel.cs:90-139,154-155,270-280`；S8 `BeginFade` 不立即停旋转（`.xaml.cs:121-143,146-178`）；S12 记录为全局既有残余，不影响本功能判定 |

**计数核对**：A 10 通过；B 通过 8（B1、B2a、B3、B4、B5、B7、B8、B9）+ 未验证 4（B2b、B6、B10、B11）；C 通过 5（C2–C6）+ 未验证 1（C1）；D 通过 6（D1–D3、D5–D7）+ 未验证 3（D4、D8、D9）；E 通过 7；S 通过 1。合计 **45 项：通过 37 / 不通过 0 / 未验证 8**。

---

## 4. 失败与未验证清单

### 4.1 不通过项
- **无（0 项）**。未发现需要修代码或回退 db79820 的缺陷；无需回退建议。

### 4.2 未验证项（受环境限制，发布前必须补测）
1. **D4 240ms 淡出不闪黑/不闪白 + 真实首帧呈现**：Session 0 无 DXGI/MFT 与可见 DWM 合成；需在交互桌面用被控端在线实测并录屏/高速拍照，确认覆盖层不透明、子窗口预显示、首帧 Present 后 240ms 淡出无黑帧/白帧/闪跳，减少动效下瞬时切换正常。
2. **D8 真实端到端 8s/15s 交互**：等待画面首帧前真实显示与计时；8s 慢网提示只出现一次、不挡取消；15s 超时（不打断底层）→「继续等待」（不重连/不重置耗时/本尝试不再自动超时，直至真实首帧自动淡出）；「断开重试」（完整清理旧连接/任务，跨账号重新取票，耗时从 00:00 起算）；「取消」关闭窗口返回列表并清理；真实跨账号（设备码+密码）与中继 2560×1600 大帧首帧超 15s 场景；真实 Alt+F4/顶栏关闭。
3. **D8 等待期间真实功能回归**：首帧前真实键鼠不注入；首帧淡出完成后输入启用并聚焦视频子窗口；等待/超时期间文件传输/剪贴板/端口映射面板（Popup 在覆盖层之上）可用且生命周期不受影响；分辨率切换（如 2560×1600→1920×1080）不重触发等待层，样式与尺寸保持一致。
4. **C1 键盘可达性真机**：覆盖层显示后 Esc 取消、Tab 进入覆盖层 3px 蓝环、等待态 Tab=取消、超时态=继续等待→断开重试、Enter/Space 激活；Fading 期间 Esc 无效；焦点归还视频子窗口。
5. **B2b / B6 焦点迁移与最小化恢复**：等待中最小化→恢复保持等待层；最小化期间进入超时→恢复后自动聚焦「继续等待」并补发播报；超时「继续等待/断开重试」/失败重试后焦点迁到可见默认按钮；首帧淡出中最小化恢复不重现可交互层、直接进入视频。
6. **B10 不抢前台**：等待期间切换到其他应用，15s 到期不抢焦点/不任务栏闪烁；切回后焦点落在「继续等待」。
7. **B11 / C5 读屏真机**：讲述人/NVDA 验证进入播报当前阶段、慢网出现播报一次、超时播报一次、耗时秒更新不逐秒播报、窗口名随状态更新、失败/渲染错误播报标题后聚焦重试。
8. **D9 多屏/DPI/Popup/长稳/弱网**：1280×800、920×560、全屏、150% DPI、主副屏混合 DPI 跟随无缝；拖动/缩放/最大化/最小化/恢复/切屏；Alt+Tab 不出现覆盖层；控制中心/文件/端口/Toast/胶囊 z-order；>60s 等待 UI 不卡/内存稳定；弱网/断线重连及中继兜底。

### 4.3 残余风险（不改变本次判定，需随实机验收关注）
- `RemoteVideoRenderer.Dispose()` 未置 disposed 标志（`RemoteVideoRenderer.cs:112-119`），清理超时后旧帧循环若继续 `Render` 可能重建 `_inner` 干扰新尝试（04-bugs §5.5 遗留）；本功能失败清理已尽量先等 `_runTask`，仍建议压测超时/卡死场景。
- 超时面板正文固定「已等待 15 秒」，若系统睡眠/UI 阻塞导致实际 >15s，摘要 chip 显示真实耗时而正文仍写 15 秒（当前按设计文案）。
- `ReducedMotion` 在 `FirstFrameWaitViewModel` 构造时读取一次，运行期间修改系统动画设置需重开窗口生效。
- 全局 `Controls.xaml` 按钮 hover 位移/按压缩放在减少动效下未降级（既有全局行为，S12 同源），不在本功能修复范围。
- 壁纸 45% 裁切锚点未实现（当前 `UniformToFill` 居中）；演示壁纸未接入壁纸服务。

---

## 5. 关键代码审查证据索引（db79820）

| 主题 | 位置 |
| --- | --- |
| 纯状态机（Start/ReportProgress/TransportConnected/HostHelloReceived/Tick/FirstFramePresented/FadeCompleted/ContinueWaiting/Fail/Cancel） | `src/P2PRemote.Session/FirstFrameWaitStateMachine.cs:113-287` |
| 进度模型/路径映射 | `src/P2PRemote.Session/ConnectionProgress.cs:4-69` |
| 协商器进度（LAN/授权/Punch/直连/中继）与 `LastPathKind` | `src/P2PRemote.Session/ConnectionNegotiator.cs:74-128,158-248,568-643` |
| 控制器 `helloTimeout`（默认 15s/无限）与 `HostHelloReceived` | `src/P2PRemote.Session/RemoteSessionController.cs:29-50,72-114` |
| VM 尝试/计时/发布/继续/取消/重试/失败清理/首帧/尺寸/渲染错误 | `src/P2PRemote.App/ViewModels/RemoteViewModel.cs:1191-1451,1453-1509,1547-1577,1736-1858,2024-2042,2120-2128,2229-2389,3022-3043` |
| VM 等待适配层（命令门控/文案/Fading 保内容/壁纸） | `src/P2PRemote.App/ViewModels/FirstFrameWaitViewModel.cs:27-224,248-341` |
| 覆盖层 XAML（不透明底/壁纸/四阶段/慢网/超时/无障碍/Token） | `src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml:1-335` |
| 覆盖层代码（Closing 转发/淡出/焦点/读屏/键盘/减少动效） | `src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml.cs:20-329` |
| 主机窗口覆盖层管理（创建/跟随/最小化/淡出/Closed 兜底/焦点） | `src/P2PRemote.App/Views/RemoteWindow.xaml.cs:124-215,217-250,388-463,465-617,619-856` |
| 顶栏状态点/错误卡/LiveSetting/胶囊 | `src/P2PRemote.App/Views/RemoteWindow.xaml:188-207,316-372,379-419` |
| 首帧回调拆分（一次性 Present 成功 / 尺寸变化） | `src/P2PRemote.App/Services/RemoteVideoRenderer.cs:56-119` |
| 冒烟回归 | `src/P2PRemote.App/App.xaml.cs:166-277` |
| Token 值（Brand700/Brand500/Ink800/Online/WarnInk） | `src/P2PRemote.App/Resources/Tokens.xaml:8-85`、`design/assets/css/tokens.css` |

---

## 6. 交付物与复现备注

- 本报告：`/home/trae/p2premote/first-frame-wait/05-test.md`
- 工作区副本：`/workspace/P2PRemote-itz83k2j/05-test.md`
- 本次工作总结：`/workspace/P2PRemote-itz83k2j/WORK_SUMMARY_FIRST_FRAME_WAIT_TEST.md`
- 补充测试提交：`ef58408`（分支 `trae/agent-760c591a2feba2bd`，基于 `db79820`；仅 `tests/` 变更）
- Windows 验证使用 `8.163.29.60:22266` Session 0 SSH 后台执行；临时源码/构建目录 `C:\tmp\p2p-ffwait-test` 与上传包 `C:\tmp\p2p-src.tgz` 验证完成后已清理；未修改任何服务进程、计划任务、防火墙或永久显示设置。
