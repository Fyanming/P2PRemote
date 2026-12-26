# 远控窗口首帧等待画面 — UI 设计与一致性复核总结（2026-12-26）

## 1. 任务与完成情况

| 任务项 | 状态 | 产出/说明 |
|---|---|---|
| 交互与视觉方案（六态全覆盖） | 完成 | `03-ui.md` 覆盖 Connecting / WaitingFirstFrame（含 8s 慢网）/ TimedOut（15s，继续等待+断开重试）/ Fading（240ms）/ Failed / Cancelled；含布局尺寸、层级、文案表、状态切换、焦点键盘、无障碍、Token 映射、动效与减少动效、壁纸隐私规则、手动验收清单 |
| Design Token 映射 | 完成 | 全部复用 `Tokens.xaml`（Brand500 焦点/旋转、Brand700 阶段文字、Ink800 主按钮、Online 仅真实在线、WarnSoft 慢网/超时）；提出新增 `Brush.WarnInk #B27B00`（现有 3 处硬编码） |
| 壁纸与隐私规则 | 完成 | 同账号复用设备卡片同一 `WallpaperUri`（1600×900，UniformToFill，ScrimCard + `#26050C18`，失败/关闭回退 BrandGradient）；跨账号（`IsAssist`）不展示壁纸，仅品牌渐变 + `协助设备 4321` + 设备码；不显示 IP/端口/票据/密码 |
| 一致性复核（对照 `fc43419`） | 完成 | 必须修正 6 项（M1–M6）、建议 12 项（S1–S12），均附文件/行号、影响与修正建议；另列已对齐项与交互桌面手动验收清单 |
| 静态高保真预览 | 完成 | `design/preview-first-frame-wait.html`：1280×800 远控窗口 + 7 态切换（`?state=` 支持），复用 `tokens.css` 与演示壁纸；已用 headless Chrome 截图核对慢网/超时/失败三态布局 |
| 范围与边界 | 遵守 | 本环节未改实现代码、未改服务端/线协议、未扩大功能范围；构建机 Session 0 未做前台视觉验收 |

## 2. 交付物

```text
/home/trae/p2premote/first-frame-wait/03-ui.md      完整方案（供后续环节读取）
design/preview-first-frame-wait.html                静态高保真预览（可 ?state=connecting|waiting|slow|timeout|fading|failed|cancelled）
WORK_SUMMARY_FIRST_FRAME_WAIT_UI.md                 本总结
```

## 3. 复核结论摘要

### 必须修正（6 项）

| 编号 | 问题 | 位置 |
|---|---|---|
| M1 | Esc/Tab 键盘不可达：覆盖层 `ShowActivated=False` 且 Esc 仅挂覆盖层 `PreviewKeyDown`，主窗口无键盘路由 | `FirstFrameWaitOverlayWindow.xaml:6,12`、`.xaml.cs:101-108`、`RemoteWindow.xaml.cs:333-348` |
| M2 | `Fading` 240ms 期间仍可取消并关窗：`CancelCommand` 无门控、`CancelWaiting` 接受 `Fading` | `FirstFrameWaitOverlayWindow.xaml:173-175`、`FirstFrameWaitViewModel.cs:34`、`RemoteViewModel.cs:1416-1431` |
| M3 | 减少动效未覆盖等待/慢网/超时三处 XAML 过渡（160/240ms 固定） | `FirstFrameWaitOverlayWindow.xaml:67-74,132-149,190-207` |
| M4 | 阶段文字对比度 4.23:1（Brand600 on Brand50）不达 AA；改 Brand700（5.96:1） | `FirstFrameWaitOverlayWindow.xaml:93-95,80` |
| M5 | `LiveSetting=Polite` 未触发 `LiveRegionChanged`，读屏不会播报 | `FirstFrameWaitOverlayWindow.xaml:95,157,216` |
| M6 | 等待期间顶栏无条件显示在线绿点，违反「进度不得用绿色」 | `RemoteWindow.xaml:176` |

### 建议改进（12 项）

S1 慢网副文直连路径仍写「中继」；S2 继续等待后慢网文案未区分；S3 `#B27B00` 未入 Token；S4 `Text3` 小字 4.38:1；S5 壁纸未复用已解码源/45% 锚点/淡入；S6 耗时每 200ms 触发绑定通知；S7 等待/超时面板高度跳动（建议内容区 `MinHeight=250`）；S8 旋转 900ms 与 Loading 0.68s 规范不一致且淡出瞬间冻结；S9 窗口标题固定「连接中」；S10 覆盖卡片/失败卡片/渲染错误卡片尺寸不统一；S11 失败卡片按钮缺焦点环与初始焦点；S12 `Controls.xaml` 按钮颜色无 160ms 过渡（全局既有）。

### 已对齐（复核通过）

覆盖范围 `VideoArea`、owned 透明窗口与不透明底、ARQ 后预显示子窗口于覆盖层下、240ms `CubicEase EaseOut` 淡出与减少动效瞬时完成、8s 锁存/15s 仅一次/继续等待不重连不重置/重试新 `AttemptId`、四阶段+路径三态+单调耗时、无百分比/ETA、按钮复用 `BtnInk`/`BtnSecondary`、焦点环 3px 同心、跨账号不展示壁纸、等待层只读 + 取消/重试两命令、等待期间不启动工具栏自动隐藏、输入在 `Streaming` 后才启用、失败先隐子窗口关覆盖层再显示错误卡片、取消直接关窗返回设备列表。

## 4. 验证记录

- HTML 结构校验：Python `HTMLParser` 标签配对 0 错误。
- headless Chrome（`/opt/google/chrome/chrome`）加载本地静态服务截图核对：默认慢网态、`?state=timeout`、`?state=failed` 三态布局正常，无错位/溢出/遮挡；修复了 `[hidden]` 被 `display:flex` 覆盖导致错误卡片与等待卡片叠加的问题。
- 未做 WPF 交互桌面视觉验收（构建机 Session 0）；`03-ui.md §10.4` 已列 11 项手动验收清单供后续测试环节执行。

## 5. 后续（交实现环节）

1. 按 `03-ui.md §10.1` 修 M1–M6（均可局部完成，零协议/服务端改动）；M3 可顺带覆盖 S7（`MinHeight=250`）。
2. 按 `§10.2` 取舍 S1–S12；若采纳 S3 需同步 `Tokens.xaml`、`design/assets/css/tokens.css`、`DESIGN_SPEC.md §2.1/§8.2`。
3. 交互桌面按 `§10.4` 做真实视觉与键鼠/读屏/多 DPI/最小化/全屏/弹层 z-order 验收。
