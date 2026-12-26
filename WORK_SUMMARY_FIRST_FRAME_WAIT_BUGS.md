# 首帧等待画面缺陷查找 — 本环节工作总结（2026-12-26）

## 1. 任务与范围

- 环节：第 4 环节 · Bug 查找（只定位、不修复）。
- 对象：P2PRemote 客户端 `main` 提交 `ef6fc7e`（首帧等待画面实现 + UI 复核 6 项必须修正/部分建议）；对照 `fc43419`、`941455d`。
- 范围：客户端 WPF 与会话状态；不改代码、不改服务端。
- 依据：`/home/trae/p2premote/first-frame-wait/01-arch.md`、`03-ui.md`、`WORK_SUMMARY_FIRST_FRAME_WAIT.md`、仓库源码。
- 环境：Linux 构建机（Session 0），未做前台视觉验收。

## 2. 核查动作

1. 通读架构（860 行）与 UI 方案（415 行），核对状态机、8s/15s 契约、覆盖层/airspace、路径真实性、输入/功能隔离、隐私与可访问性要求。
2. 用 `git fetch --depth=3` 取得 `941455d` / `fc43419` 历史，审阅 `git diff 941455d..ef6fc7e`、`fc43419..ef6fc7e`，逐文件核对 `FirstFrameWaitStateMachine`、`ConnectionProgress`、`ConnectionNegotiator`、`RemoteSessionController`、`RemoteVideoRenderer`、`FirstFrameWaitViewModel`、`RemoteViewModel`、`FirstFrameWaitOverlayWindow`、`RemoteWindow`。
3. 独立复跑 `dotnet run --project tests/P2PRemote.SelfTest -c Release -- --quick` → 全部自测通过（含首帧等待状态机、LAN 进度、hello 事件、输入门控）。
4. 静态走查高/中风险场景，形成证据链与行号；未执行交互桌面实测（按环境约束）。

## 3. 产出

- 缺陷报告（用户指定路径）：`/home/trae/p2premote/first-frame-wait/04-bugs.md`
- 工作区副本：[`04-bugs.md`](./04-bugs.md)
- 报告包含：11 项缺陷清单（高 1 / 中 4 / 低 6：编号、严重级别、现象、根因含文件/行号、证据链、影响范围、建议修复环节）；已核查无问题项；8 项残余风险；验证记录。

## 4. 关键发现摘要

| 级别 | 编号 | 结论 |
| --- | --- | --- |
| 高 | FFW-01 | 覆盖层无 `Closing` 拦截、`RemoteWindow` 不监听覆盖层 `Closed`、`EnsureWaitOverlay` 复用已关闭窗口；超时/Tab 激活后 `Alt+F4` 只关覆盖层 → 等待 UI 消失、预显示 `SS_BLACKRECT` 子窗口黑屏、`Fading` 卡死输入永不启用、后续 `Show()/Hide()` 抛异常 |
| 中 | FFW-02 | `Fading` 期间最小化再恢复时 `ShowOrUpdateWaitOverlay` 强制 `Opacity=1/IsHitTestVisible=true` 重现覆盖层；超时最小化恢复丢焦点与 live region |
| 中 | FFW-03 | 首帧前失败态只显示错误卡片，不取消 `_cts`/不触发 `CleanupSessionAsync`，连接/解码循环/文件/剪贴板/端口映射任务继续存活到重试或关窗 |
| 中 | FFW-04 | 输入首帧门控已生效但 `InputStatusText` 仍显示“控制中”、`ModeStatusText`/会话胶囊显示“输入已开启”、网络胶囊显示绿色信号与目标 60fps；胶囊 Popup 可能盖住等待层 |
| 中 | FFW-05 | ≥8s 慢网提示在进入 `Fading` 时立即折叠，淡出 240ms 内等待面板内容跳动，违背“保持最后一帧内容” |
| 低 | FFW-06 | 超时“继续等待/断开重试”后焦点留在已折叠按钮，焦点环/Enter 失效直到 Tab |
| 低 | FFW-07 | 会话结束/取消先关覆盖层再隐预显示原生黑窗，违反“先隐视频再切换”顺序 |
| 低 | FFW-08 | 首帧后失败后迟到 `OnFrameSizeChanged` 把 `HasVideoFrame` 重新置真 |
| 低 | FFW-09 | 连接进度阶段顶栏 `ConnectionTypeText` 仍为“连接中”，与覆盖层路径 chip 不一致 |
| 低 | FFW-10 | 超时无条件 `overlay.Activate()`，应用在后台时可能抢焦点/任务栏闪烁 |
| 低 | FFW-11 | 失败/渲染错误卡片标题未向读屏播报，仅聚焦重试按钮 |

已核查通过：状态机主流程/8s/15s/ContinueWaiting/竞态、AttemptId 旧回调隔离、helloTimeout=Infinite 与 CLI 15s 兼容、typed 连接路径与无伪造百分比、错误分类与跨账号壁纸/敏感信息隐私、输入首帧门控、文件/剪贴板/端口映射 ARQ 后启动、工具栏等待期不自动隐藏、M1–M6 主体修复、减少动效/焦点环/live region、线程与 Dispatcher 非阻塞、服务端零改动。

残余风险：真实交互桌面 airspace/首帧淡出无黑帧、多显示器/DPI/全屏/拖动跟随与 1px 缝、Popup z-order、后台壁纸解码真机行为、清理超时后旧渲染器重建竞态、固定“已等待 15 秒”文案、`ClientAreaAnimation` 仅初始化读取、长稳/读屏真机验收。

## 5. 仓库状态

- 未修改任何源码/服务端/设计文件；工作区仅新增本总结与 `04-bugs.md` 副本（未提交）。
- 当前分支：`trae/agent-9937efc61dba0ea3`，HEAD `ef6fc7e`（有效本地分支，无 detached HEAD）。
- 说明：为对照基线执行过 `git fetch --depth=3 origin main`，仅新增历史对象/远端跟踪信息，未改动工作树源码。

## 6. 后续建议

- 将 FFW-01/FFW-02 交客户端 WPF UI（+VM 兜底）优先修复；FFW-03/04/05 交客户端 VM/WPF；FFW-06–11 可随实现环节修复。
- 修复后按报告建议补充自动化/交互桌面回归：`Alt+F4`、最小化/恢复、失败清理、首帧前截图/读屏、≥8s 慢网首帧淡出、多屏 DPI。
