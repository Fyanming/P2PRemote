# P2PRemote 客户端「开机自启 + 无登录会话在线」· 视觉与交互规范

| 项目 | 内容 |
| --- | --- |
| 版本 | v1.2（增量规范，向后兼容 v1.0 / v1.1 基线） |
| 日期 | 2026-12-28 |
| 适用 | P2PRemote 桌面客户端（WPF / .NET 10 自包含，Windows 优先） |
| 架构来源 | `docs/specs/autostart-architecture.md`（架构稿 commit `afa82a0`） |
| 代码基线 | 功能实现快照 `61ab5cc`（合并后的实现）；已 rebase 到 `origin/main` `e19d5f6` |
| 缺陷审查衔接 | `docs/reports/autostart-bug-report.md`（`e19d5f6`）：本规范在 §2.2 / §8.1 纳入 AUTO-01 / AUTO-03 / AUTO-21 对 UI 的约束；审查报告指出合并 diagnostics/更新页后行号可能偏移，以函数名/代码片段为准 |
| 对齐实现 | `src/P2PRemote.App/Views/SettingsView.xaml`、`Views/FirstFrameWaitOverlayWindow.xaml`、`Views/RemoteWindow.xaml`、`ViewModels/SettingsViewModel.cs`、`ViewModels/FirstFrameWaitViewModel.cs`、`ViewModels/RemoteViewModel.cs`、`Autostart/AutostartStatus.cs`、`Autostart/HelperSupervisor.cs`、`Session/ControlChannel.cs`、`Session/FirstFrameWaitStateMachine.cs` |
| 设计基线 | `design/DESIGN_SPEC.md` v1.0、`design/UPDATE_DESIGN_SPEC.md` v1.1、`design/assets/css/tokens.css`、`design/assets/css/app.css`、`design/settings.html`、`design/remote.html` |
| 视觉参照 | 网易 UU 远程（冷调浅灰蓝底、墨黑主行动、品牌蓝聚焦、琥珀警示、玻璃胶囊、壁纸场景） |
| 交付人 | UI 设计师（远控开发团队） |
| 状态 | 可落地规范 + 高保真原型 + 可合并 XAML 资源；**未改动任何功能实现代码** |

> 范围说明：本文只定义**界面视觉、交互状态、动效参数、文案与落地映射**。服务/助手拓扑、SCM 安装回读、桌面抓屏、`SendSAS`、状态机与协议均以现有实现与架构文档为准，不新增或修改业务语义。文中标注「UI 适配建议」的属性均为只读派生展示属性，不改变业务逻辑。

---

## 0. 交付物与阅读顺序

| 文件 | 作用 | 读者 |
| --- | --- | --- |
| `design/AUTOSTART_DESIGN_SPEC.md` | 本文件：设置页自启卡片全状态、远控等待/恢复覆盖层、Winlogon 登录界面呈现、助手崩溃重启感知、文案与 XAML 落地、实现对齐与自检 | 全员 |
| `design/autostart.html` | 高保真可交互原型：设置 › 远控与安全 ›「启动与后台」自启卡片 13 种状态（含 AUTO-03 STANDBY）；底部状态条可切换并模拟开关 UAC 流程（成功 / 取消 / 失败） | 客户端、产品、评审 |
| `design/remote-desktop.html` | 高保真可交互原型：远控窗口等待/无桌面/切换/助手恢复轻量覆盖层、Winlogon 登录界面标识与输入状态、Ctrl+Alt+Del 能力门控（可点、发送中、禁用原因）、恢复成功提示 | 客户端、产品、评审 |
| `design/assets/css/autostart.css` | 自启功能增量样式（只消费 `tokens.css` 与 `app.css` 共享组件，不重复定义基线） | 前端 / 客户端对照 |
| `design/assets/js/autostart.js` | 两个原型的演示状态机与交互（仅原型用，不进入产品） | 评审 / 客户端对照 |
| `design/xaml/AutostartSettingsCard.xaml` | **可直接合并**的 WPF ResourceDictionary：`AutostartSettingsCardTemplate` + 徽标/状态条/加载环/结果条/按钮样式 | 客户端开发 |
| `design/xaml/RemoteDesktopStates.xaml` | **可直接合并**的 WPF ResourceDictionary：全量等待面板补充、轻量恢复胶囊、Winlogon 登录界面指示条、Ctrl+Alt+Del 按钮与禁用态、恢复成功胶囊及 Storyboard | 客户端开发 |

**阅读顺序**：§1 设计定位 → §2 自启设置卡片 → §3 远控无桌面/等待/恢复覆盖层 → §4 锁屏/登录界面（Winlogon）与 Ctrl+Alt+Del → §5 助手崩溃重启/重连感知 → §6 文案清单 → §7 XAML 落地与尺寸表 → §8 实现对齐差异与待补 UI 适配 → §9 一致性与自检。

**原型使用说明**：
- 两个页面均可用 `?state=` 直达状态（见各页底部状态条与 `autostart.js` 顶部 `SETTINGS_STATES` / `REMOTE_STATES`）。
- 底部深色「原型状态」条**仅用于设计评审**，不属于产品 UI；落地时不要实现。
- 原型中的设备名、设备码、SCM 状态值、世代号、时间均为演示数据；正式版全部来自真实绑定（见各节绑定表）。
- 产品原型中的 Winlogon 登录画面为**示意场景**（真机由被控端助手真实抓取 `Winlogon` 桌面视频帧渲染）；设计稿不会、产品也不得在客户端伪造登录界面像素。

---

## 1. 设计定位与基线承接

### 1.1 UU 远程视觉语言的延续

| 维度 | 基线做法（`DESIGN_SPEC.md` v1.0 / `UPDATE_DESIGN_SPEC.md` v1.1） | 本次落法 |
| --- | --- | --- |
| 页面底色 | 冷灰蓝窗口底 `#F0F5F8` + 近白面板 `#F8FBFD` + 白卡片 | 设置页不新增背景；只在「远控与安全 → 启动与后台」卡片内扩展状态区 |
| 主行动 | 墨黑按钮（hover -1px / press .975），次级白底，链接品牌蓝 | 开关动作由 `ToggleSwitch` 承担；`NeedsAttention` 等中间态的「关闭开机自启」用次级按钮；「刷新」「查看详情」用链接/轻按钮 |
| 品牌蓝 | `#3A7BFC` 仅用于焦点、选中、开关、链接、进行中 | 安装/卸载/读取中的加载环与徽标用 Brand50/Brand500/Brand700；不用大面积蓝底 |
| 语义色 | 绿=在线/完成，琥珀=警示/需关注/待确认，红=失败/危险 | On→绿；Legacy/NeedsAttention/Misconfigured/Ask 提示→琥珀；失败/Unknown 查询错误→红或中性；Weak 不放按钮主色 |
| 玻璃材质 | 只用于覆盖在壁纸/视频之上的层 | 登录界面指示条、恢复胶囊、会话胶囊同为深色玻璃；不使用大面积毛玻璃面板 |
| 壁纸/场景 | 等待层与远控窗口共用品牌渐变 + 壁纸 + 双层 Scrim | 无桌面/等待覆盖层继续沿用，**绝不黑屏、绝不显示旧帧/假画面** |
| 动效 | 只动 `transform / opacity`；hover -1px、press .975；面板 240ms；`prefers-reduced-motion` 降级 | 全部沿用；新增开关真实回读后的滑块回弹、徽标成功闪、错误抖动、恢复胶囊淡入与 240ms 淡出 |
| 文案 | 结论先行、具体、不夸大；不伪造成功 | 每态都有「当前真实状态 + 做了什么 + 下一步」；错误带 Win32/SCM 事实，不写“请稍后重试”式空话 |

### 1.2 四条硬原则（本功能专属）

1. **状态必须真实回读**：设置页开关、徽标、状态文案只反映 `QueryServiceStatusEx/QueryServiceConfigW` + 服务控制管道 `status.get` 的回读结果；**严禁乐观勾选、严禁本地布尔记忆、严禁把「已安装但未运行」画成已启用**。
2. **无画面时不伪装画面**：没有真实桌面帧时只显示品牌场景 + 状态解释，不显示黑帧、空白帧、旧桌面帧，也不在客户端绘制假登录界面。
3. **轻量恢复不打断**：助手崩溃/重启、输入桌面切换、控制台会话切换期间保持 ARQ 网络连接，使用不阻断的恢复胶囊/覆盖层等待自动恢复；不弹断线错误、不要求用户重新登录、不强制点击。
4. **能力门控可见且可解释**：`Ctrl+Alt+Del` 等能力不可用时**置灰并说明原因**（而非直接隐藏），原因随状态变化（无 `sas` 能力 / 仅观看 / 发送中 / 桌面未就绪 / 未连接）。

### 1.3 代码事实范围（只读核对，不改实现）

| 事实 | 代码位置 | 对设计的影响 |
| --- | --- | --- |
| 自启状态枚举只有 7 值：`Unknown / Off / Starting / On / NeedsAttention / LegacyTaskPresent / Misconfigured` | `Autostart/AutostartStatus.cs` L7–16 | 「安装中 / 卸载中 / UAC 取消 / 安装失败」不新增枚举，由 `AutoStartBusy` + 操作方向 + 回读结果表达（见 §2.2） |
| `AutoStartEnabled` 仅在 `State == On` 时为真；`On` 要求服务 installed + AutoStart + LocalSystem + RUNNING + 控制管道 800ms 可达 + 助手非 `helper_unavailable/no_desktop` + 非 Outdated | `AutostartStatus.cs` L227–260；`SettingsViewModel.cs` L235–255 | `NeedsAttention/Misconfigured/Starting` 时开关必须保持**关闭**（不代表真实已启用），并通过显式「关闭开机自启」按钮完成移除 |
| `ToggleAutoStartAsync` 在点击后立刻 `OnPropertyChanged(AutoStartEnabled)` 撤销 ToggleButton 本地乐观勾选；UAC 取消/失败/异常都会重新 `ReadAsync` 再 `ApplyAutoStartStatus` | `SettingsViewModel.cs` L285–356 | 安装中开关保持「关」；卸载中开关保持「开」；结果反馈以回读后的 `ApplyAutoStartStatus` 为准 |
| 现有卡片绑定：`AutoStartStatusText`、`AutoStartDetailText`、`AutoStartAskHint`、`AutoStartEnabled(OneWay)`、`AutoStartCanToggle`、`AutoStartBusy`、`AutoStartActionText`、`ToggleAutoStartCommand`、`RefreshAutoStartCommand` | `SettingsView.xaml` L390–422；`SettingsViewModel.cs` L234–255 | 可直接消费；`AutoStartActionText` 已实现但当前 XAML 未使用，本次纳入设计 |
| `FirstFrameWaitStateMachine` 新增 `WaitingForDesktop`，`Tick` 期间不触发 8s 慢网/15s 超时；`DesktopActive` 回到 `WaitingFirstFrame` 并重置计时 | `Session/FirstFrameWaitStateMachine.cs` L221–294 | 等待桌面面板绝不显示慢网/超时；恢复后重新按首帧计时 |
| 覆盖层已有两套文案绑定：`DesktopWaitTitle / DesktopWaitSubtitle / DesktopWaitDetail`；`switching → 正在切换桌面…`，其余 → `等待用户登录 / 无可用桌面` | `FirstFrameWaitViewModel.cs` L89–120 | 本次补齐 `no_desktop / helper_unavailable` 标题与文案，并区分会话中轻量恢复 |
| 客户端已解析 `desktopKind / secureDesktop / inputAvailable / clipboardAvailable / helperGeneration / retryAfterMs`，但 `RemoteViewModel` 目前只保存 `_hostDesktopState` 与 `HostDesktopStateText` | `Session/ControlChannel.cs` L32–66；`RemoteViewModel.cs` L1532–1568 | 登录界面指示条、输入受限提示、SAS 禁用原因需要 UI 适配派生属性（§8.2） |
| 控制中心 `Ctrl+Alt+Del` 当前仅 `HasSasCapability` 时**显示**，`CanSendSas = HasSasCapability && IsConnected && !IsFailed && !IsViewOnly && !_sasBusy` | `RemoteWindow.xaml` L590–600；`RemoteViewModel.cs` L336–340 | 设计改为**始终可见（可用时启用、不可用时置灰+原因）**，并补全 `CanSendSas` 的禁用原因层级 |
| 覆盖层 `CancelWaiting()` 当前只允许 `Connecting / WaitingFirstFrame / TimedOut`，未包含 `WaitingForDesktop` | `RemoteViewModel.cs` L1694–1704 | **实现缺陷/对齐项**：桌面等待面板的「断开」当前点击无效果，见 §8.1，需客户端开发修复（本设计不改代码） |

---

## 2. 设置页「开机自动启动」卡片全状态设计

### 2.1 位置与结构

位置不变：**设置 › 远控与安全 › 启动与后台**（`SettingsView.xaml` 第 2 个 Tab 首张卡片）。保持单列、卡片宽 `MaxWidth=900`、`Card` 样式（白底 / 1px `#E4EBF0` / r14 / `Shadow.Card`）。

```text
┌─ 启动与后台 ────────────────────────────────────── [状态徽标] [↻ 刷新] ─┐  ← 卡片头 14/680，右侧 24px 徽标 + 链接
│                                                                        │
│  开机自动启动                                                  [ 开关 ] │  ← 行：标题 13/620，描述 11.5 max-width 约 700，开关 38×22
│  开启后经 UAC 提权注册 LocalSystem 自动启动服务（Session 0）…             │
│  状态来源：Windows 服务管理器（SCM）+ 服务控制管道 · 最近校验 20:41:08     │  ← 11.5 Text3；真实回读可见证据
│                                                                        │
│  ┌──────────────────────────────────────────────────────────────────┐  │  ← 状态面板：BgSubtle/语义柔底 + 1px 边 + 左侧 3px 色条，r10，p 10,8
│  │ [图标] 状态标题（13/620）                              [可选动作] │  │
│  │        SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem      │  │
│  │        助手已就绪（default · dxgi · 世代 3 · 会话 1）              │  │
│  └──────────────────────────────────────────────────────────────────┘  │
│                                                                        │
│  ┌ ⚠ / ✕ 结果条（仅取消/失败/异常回读后出现，可被下一次操作清空）────┐  │  ← 结果条：语义柔底 + 左侧图标 + 12/1.5 行高，r9，p 10,8
│  │ 已取消 UAC，开机自启未启用                                        │  │
│  └──────────────────────────────────────────────────────────────────┘  │
│                                                                        │
│  ┌ ⚠ 若被控端准入策略为 Ask，无人登录/锁屏时无法弹出本机确认… ────────┐  │  ← 既有 Ask 提示，琥珀柔底，p 10,7，r8
│  └──────────────────────────────────────────────────────────────────┘  │
└────────────────────────────────────────────────────────────────────────┘
```

**尺寸**：卡片 `Padding=14,12`、`Margin=0,0,0,10`；卡片头与行间距 `14`；状态面板上间距 `10`；Ask 提示上间距 `8`。排版全部复用现有 `SettingsView` 资源（`CardTitle` 14 / `RowTitle` 13 / `RowDesc` 11.5 / `SectionLabel` 12.5 / `SmallBadge` 可扩展为 24px 高）。

**新增的只读展示元素**（文本/属性见 §8.2）：
- 状态来源行：`状态来源：Windows 服务管理器（SCM）+ 服务控制管道 · 最近校验 HH:mm:ss`（`AutoStartLastCheckedText`）。它的作用是让“真实回读”**可见**：每次打开设置页、手动刷新、安装/卸载结束后都会更新。
- 结果条：把 UAC 取消 / 失败 / 关闭未完成等**一次性结果**从 `AutoStartDetailText` 的长文本中析出，放到独立语义色结果条；`AutoStartDetailText` 仍显示 SCM/助手客观状态。无新增数据，仅把 `_autoStartError` 用 `AutoStartHasError` 与独立文案承接。

### 2.2 状态判定与全状态矩阵（12 态 + STANDBY 子态）

> `UI 判定` 一列为落地依据：`State` 来自 `AutostartState`，`Busy` 来自 `AutoStartBusy`。`Busy` 方向由 UI 适配属性 `IsAutoStartInstalling / IsAutoStartUninstalling` 提供（见 §8.2；若暂不添加，Busy 时统一显示“正在处理…请在 UAC 窗口确认”，见 §8.3 降级）。

| # | 展示态 | UI 判定 | 徽标（24px，左侧图标/环 + 文本） | 开关状态与可用性 | 操作区 | 状态面板（标题 / 明细） | 结果反馈（结果条 + Toast） |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | **未安装（未启用）** | `State=Off` 且 `!Busy` | 中性：`未启用`（`BgSubtle`/`Ink700`，灰点） | 关；**可点** | 「刷新」可用 | 标题：`未启用`；明细：`开机自启服务未安装；当前由本机用户会话提供被控端能力` | 无 |
| 2 | **旧版任务残留** | `State=LegacyTaskPresent` 且 `!Busy` | 琥珀：`检测到旧版登录自启任务` | 关；**可点**（点击开启会迁移并删除旧任务） | 「刷新」可用；无独立动作按钮 | 标题：`检测到旧版登录自启任务`；明细：`旧计划任务 P2PRemote-HostAgent 仍存在；开启开机自启时将迁移删除并注册 LocalSystem 服务` | 无；开启成功后回到态 5 |
| 3 | **安装中（UAC 提权等待）** | `Busy && IsAutoStartInstalling` | 品牌蓝 + 14px 旋转环：`等待管理员授权…`（步骤 2 可切 `正在安装服务…`） | **关；禁用**（保持真实未启用态，绝不乐观变绿） | 「刷新」禁用 | 标题：`正在安装开机自启服务`；明细：`请在 UAC 窗口点击「是」；取消不会启用开机自启。`；副注：`状态将在服务真实回读后更新` | 无；等待期间不弹 Toast、不弹失败 |
| 4 | **服务启动中** | `State=Starting` 且 `!Busy` | 品牌蓝 + 旋转环：`服务启动中…` | **关；禁用**（`Starting` 非已启用） | 「刷新」可用；**次级按钮**「关闭开机自启」（`AutoStartActionText`） | 标题：`服务已安装，正在启动`；明细：`SCM 状态：START_PENDING · 启动类型：自动 · 账户：LocalSystem` | 无；可点刷新进入态 5 或 7 |
| 5 | **已启用且服务运行（助手活跃）** | `State=On` 且 `detail` 含“助手已就绪” | 绿：`已启用`（绿点 + `OnlineSoft`/`Online600`） | **开；可点**（点击为卸载/关闭流程） | 「刷新」可用 | 标题：`已启用 · 服务运行中`；明细：`SCM 状态：RUNNING · 启动类型：自动 · 账户：LocalSystem · 助手已就绪（default · dxgi · 世代 3 · 会话 1）` | 开启成功时：成功结果条 `开机自启已启用（LocalSystem 服务，无登录也可在线）`（短暂 3.2s，或仅 Toast）+ Toast 成功 3.2s |
| 6 | **已启用但助手等待登录/切换** | `State=On` 且 `detail` 含“等待用户登录/无可用桌面”或“正在切换桌面/会话” | 绿：`已启用`；徽标旁可加信息小胶囊 `助手等待登录`（仅当明细含该状态） | **开；可点** | 「刷新」可用 | 标题：`已启用 · 服务运行中`；明细：`SCM 状态：RUNNING · … · 等待用户登录/无可用桌面（no_active_console_session）`；**这是正常可恢复态**，不使用琥珀/红色 | 无错误条；可加信息结果条 `服务已在线，用户登录后自动切换真实桌面`（可选，与状态面板二选一即可） |
| 7 | **已启用但服务未运行/异常** | `State=NeedsAttention` 且 `!Busy`（含 STOPPED / 控制管道无响应 / 助手 `helper_unavailable` / `no_desktop` / Outdated / **STANDBY**） | 琥珀：`服务需要关注`（`Warn` 图标 + `WarnSoft`/`WarnInk`） | **关；禁用**（不显示为已启用；避免“关着却是开”的误读） | 「刷新」可用；**次级按钮**「关闭开机自启」（绑定 `ToggleAutoStartCommand`，走卸载/移除） | 标题：`服务需要关注`；明细按来源：<br>· STOPPED：`SCM 状态：STOPPED · 启动类型：自动 · 账户：LocalSystem；服务未运行`<br>· **STANDBY（缺陷审查 AUTO-03）**：`SCM 状态：RUNNING · 运行状态：STANDBY（跨会话锁被本机用户会话占用）`<br>· 管道：`服务控制管道无响应；无法读取助手状态`<br>· 助手：`… · 助手不可用（helper_exited）` / `无可用桌面（capture_failed: …）`<br>· 旧路径：`服务二进制路径不存在` | 若由安装失败/操作失败回读而来：错误结果条 `操作失败：{error}`（含 Win32/SCM 事实）；否则无 |
| 8 | **服务配置异常** | `State=Misconfigured` 且 `!Busy` | 琥珀：`服务配置异常` | **关；禁用** | 「刷新」可用；**次级按钮**「关闭开机自启」 | 标题：`服务配置异常`；明细：`SCM 状态：… · 启动类型：手动/其他 · 账户：…（需以 LocalSystem + 自动启动配置；请关闭后重新开启）` | 无 |
| 9 | **卸载中（停止并移除服务）** | `Busy && IsAutoStartUninstalling` | 品牌蓝 + 旋转环：`正在关闭…` | **开；禁用**（保持最后一次回读的真实“已启用”，确认前不改画成关闭） | 「刷新」禁用 | 标题：`正在停止并移除开机自启服务`；明细：`请在 UAC 窗口点击「是」；取消将保持服务启用。`；副注：`状态将在服务真实回读后更新` | 无；成功后回到态 1 |
| 10 | **UAC 取消（开启/关闭）** | `!Busy`，回读后为原状态 | 同回读后的真实态：开启取消→`未启用`；关闭取消→`已启用` | 同真实态（开启取消：关可点；关闭取消：开可点） | 同真实态 | 状态面板恢复真实明细 | 结果条 + Toast：<br>· 开启取消：警告 `已取消 UAC，开机自启未启用`（3.2s）<br>· 关闭取消：警告 `已取消 UAC，服务仍处于启用状态`（3.2s） |
| 11 | **安装失败（真实回退）** | `!Busy`，`result.Ok=false` 且回读为 Off / NeedsAttention | 按回读真实态：回读 Off→`未启用`；回读 NeedsAttention→`服务需要关注` | 按回读真实态（Off：关可点；NeedsAttention：关禁用+动作按钮） | 同真实态 + 可重试 | 状态面板显示真实明细 + 错误详情（Win32 错误码 / 服务状态） | 错误结果条 + Toast 错误（4.2s）：`操作失败：{error}`（例：`StartService 失败 Win32=5`） |
| 12 | **状态未知** | `State=Unknown` 或读取异常 | 红/中性警示：`状态未知`（`DangerSoft`/`Danger600` 或 `BgSubtle`/`WarnInk`，带查询失败图标） | **关；禁用**（禁止显示为 On） | 「刷新」可用（作为“重试读取”）；无动作按钮 | 标题：`状态未知`；明细：`读取开机自启状态失败：{ex.Message}` 或 `状态未知（查询服务失败）`；若为旧任务+未知，按既有明细 | 可无 Toast（页面内已说明）；刷新成功后恢复正常态 |
| 13 | **关闭未完成**（补充） | 卸载成功退出但回读非 Off | 按回读真实态（通常 NeedsAttention 或 On） | 按真实态 | 同真实态 + 刷新 | 状态面板真实明细 | 警告结果条 + Toast（4.0s）：`关闭未完成：{readback.StatusText}` |

> 需求中要求的 7 种状态与表格对应：未安装 → 态 1；安装中（UAC 提权等待）→ 态 3；已启用且服务运行 → 态 5（及助手等待的子态 6）；已启用但服务未运行/异常 → 态 7/8（含缺陷审查 AUTO-03 的 STANDBY 子态）；UAC 被取消或安装失败 → 态 10/11；卸载中 → 态 9。另补全代码中实际存在的旧任务、启动中、未知、关闭未完成 4 态。

### 2.3 开关语义与可用性规则（必须真实回读）

| 场景 | 开关外观（thumb 位置） | `IsEnabled` | 点击行为 | 关键约束 |
| --- | --- | --- | --- | --- |
| Off / LegacyTaskPresent | 关（左侧） | true | 调 `ToggleAutoStartCommand` → UAC `--autostart-install` | 点击后立即撤销乐观勾选（现有代码 `OnPropertyChanged(nameof(AutoStartEnabled))`），保持关 |
| Installing（Busy） | 关（左侧，opacity .45） | false | 无 | 直到回读 `On` 才动画滑到右 |
| On | 开（右侧） | true | 调 `ToggleAutoStartCommand` → UAC `--autostart-uninstall` | 关闭流程期间保持开，确认回读 `Off` 后才动画滑回左 |
| Uninstalling（Busy） | 开（右侧，opacity .45） | false | 无 | 取消/失败回读 `On` 时保持开；不提前改开/关 |
| Starting / NeedsAttention / Misconfigured | 关（左侧，opacity .45） | false | 开关不可点；用状态面板内「关闭开机自启」次级按钮完成移除 | 防止“关着点一下却执行卸载”的语义歧义 |
| Unknown | 关（左侧，opacity .45） | false | 无；点「刷新」重试读取 | 绝不显示为 On |

**为什么安装中开关必须保持关、卸载中必须保持开**：开关表达的是「经回读确认的最终状态」，不是「用户意图」。安装提交后尚未有服务处于 RUNNING 的证据；卸载提交后服务仍在被停止/删除中。这样 UAC 取消或失败时界面与真实状态一致，用户不需要理解“为什么开关自己弹回去了”——它从未离开真实状态。

**刷新与回读时机**：
1. 设置页构造时 `_ = RefreshAutoStartAsync()`（现有）；
2. 点击「刷新」→ 短暂显示 `正在读取服务状态…`（重读 SCM 并等控制管道 ≤800ms）；
3. 每次 Broker 退出（成功/取消/失败）→ 必定 `ReadAsync()` 再 `ApplyAutoStartStatus`（现有）；
4. 设置页重新获得焦点/切回该 Tab 时建议再触发一次 `RefreshAutoStartAsync`（可选增强，不改业务逻辑）。

**状态来源可见化**：
- 状态来源行常显：`状态来源：Windows 服务管理器（SCM）+ 服务控制管道 · 最近校验 HH:mm:ss`。
- 成功/失败的唯一判定是回读后的 `State`：
  - 成功开启要求 `State == On`（installed + AutoStart + LocalSystem + RUNNING + 管道可达 + 助手健康）；
  - 仅安装但启动失败 → 回读 `NeedsAttention`，绝不显示 On；
  - 取消 → 回读原状态并提示。
- 状态面板中的 `SCM 状态 / 启动类型 / 账户 / 助手状态` 直接使用 `AutostartStatus.DetailText`（代码已生成），设计不做二次“美化”到失真；只在其上补充标题与结果条。

### 2.4 按钮与操作规格

| 控件 | 规格 | 状态/反馈 |
| --- | --- | --- |
| 开关 `ToggleSwitch` | 38×22，r11，关 `#CBD5DE`，开 `#3A7BFC`，thumb 18px 白色带 1px 投影；动画 200ms `BackEase EaseOut(Amplitude=0.3)` 位移 0→16；hover 轨道 opacity .9；disabled opacity .45 | 仅回读改变 `IsChecked`（OneWay）；Busy 时禁用；不在鼠标点击时本地翻转 |
| 链接按钮「刷新」 | `LinkButton` 12/600 `Brand600`，hover `Brand500`；禁用 `Text4`；左侧可选 14px Refresh 图标（hover 旋转 180° 260ms 可选，谨慎：仅点击时转 360° 360ms） | 点击后进入短加载态 `正在读取服务状态…`（状态面板顶部/结果条位置 12px 文本，不遮内容）；失败变为态 12 |
| 次级按钮「关闭开机自启」 | `BtnSecondary` 高 32（卡片内）/ r9 / 12.5 SemiBold；白底 1px `Line2`；hover 上浮 1px、边框 `Line3`；press scale .96 | 仅态 4/7/8 显示；文案由 `AutoStartActionText` 提供（=「关闭开机自启」）；点击走 `ToggleAutoStartCommand` |
| 状态徽标 | 高 24 / r7 / padding 8,0 / 11px 600；可含 6px 圆点或 14px 旋转环 | 见矩阵；状态切换 160ms 颜色淡入 + scale 0.96→1（180ms spring）；成功时绿色对勾 160ms 弹出 |
| 结果条 | r9 / padding 10,8 / 12px 行高 18；左侧 15px 图标；警告 `WarnSoft`+`#9A6B00`；错误 `DangerSoft`+`Danger600`；成功 `OnlineSoft`+`Online600`；信息 `Brand50`+`Brand700` | 进入 160ms opacity + translateY(4→0)；错误额外 300ms shake（复用基线 `.field.is-error` 抖动参数：±4px，3 次，300ms）；可被下一次操作或刷新清除 |

### 2.5 加载与结果反馈动效参数

| 动效 | 参数 | 应用 |
| --- | --- | --- |
| 旋转加载环 | 14×14（面板内 16×16），2px 轨道/2px 弧（Brand500 + Brand200），`StrokeDashArray="7 19"`，360° / 900ms linear infinite（与现有覆盖层 `StartSpinner` 一致） | 徽标、状态面板、刷新中 |
| 徽标状态切换 | 颜色 160ms ease-out；scale 0.96→1 180ms CubicEase EaseOut；成功对勾 Path scale .4→1 160ms spring | 回读完成后 |
| 结果条入场 | opacity 0→1 + Y 4→0，160ms CubicEase EaseOut；退出 opacity→0 120ms（不阻塞新结果） | Toast 之外的页内反馈 |
| 错误抖动 | TranslateX 0→-4→4→-4→4→0，300ms ease-in-out；只抖结果条/状态面板，不抖整个卡片 | 安装失败、关闭未完成 |
| Toast | 成功 3200ms / 警告 3200ms / 错误 4200ms（代码既有 `durationMs` 不变）；底部居中，圆角 999，`rgba(22,25,31,.93)`，进入 280ms spring，退出 200ms | 与 `ToastService` 完全一致 |
| 减少动效 | 系统 `ClientAreaAnimation=false` 时：去掉旋转环动画（保留静态环 + 文本“处理中”）、去掉 translate/scale/shake，直接显示终态；Toast 仍保留 | 遵循现有 `ReducedMotion` 约定 |

### 2.6 状态流程（文字时序）

```text
[Off]
  └─ 点击开关 → Busy(Installing)，开关保持关/禁用，徽标“等待管理员授权…”（UAC 弹窗）
       ├─ 用户点「否」→ Broker exit 1223 → 回读 Off → 结果条+Toast 警告“已取消 UAC，开机自启未启用”
       ├─ Broker 失败 → 回读真实状态（Off 或 NeedsAttention）→ 错误结果条+Toast“操作失败：{error}”
       └─ Broker 成功 → 回读 On（必须 RUNNING+管道+助手健康）→ 开关滑到开、徽标绿“已启用”、Toast 成功
            └─ 点击开关 → Busy(Uninstalling)，开关保持开/禁用，徽标“正在关闭…”
                 ├─ 取消 → 回读 On → Toast 警告“已取消 UAC，服务仍处于启用状态”（开关保持开）
                 ├─ 失败/超时 → 回读 On/NeedsAttention → 错误结果条+Toast“关闭未完成/操作失败”
                 └─ 成功 → 回读 Off → 开关滑回关、徽标中性“未启用”、Toast 成功“已关闭开机自启（服务已停止并删除）”
```

---

## 3. 远控窗口无桌面 / 等待态 / 恢复覆盖层

### 3.1 触发来源与状态映射（以协议为准）

| 协议 `desktop_state.state` | 常见 `reason`（代码） | 画面/帧 | 设计层级 | 覆盖层标题 | 副标题（按 reason） |
| --- | --- | --- | --- | --- | --- |
| `waiting_for_login` | `no_active_console_session`、`service_starting` | 不发帧 | **全量等待卡**（首次连接/尚无画面） | `等待用户登录 / 无可用桌面` | `no_active_console_session` → `被控端当前没有活动的控制台会话；用户登录后会自动显示真实桌面`；其它 → `被控端服务已在线，等待可用的桌面会话` |
| `no_desktop` | `open_input_desktop_failed: Win32=…`、`capture_failed: …`、`video_start_failed` | 不发帧 | **全量等待卡** | `无可用桌面` | `被控端当前无法打开输入桌面（可能处于无桌面会话）；将自动重试`；`capture_failed` → `被控端桌面抓屏暂不可用；将自动重试，恢复后自动显示真实画面` |
| `switching` | `desktop_changed`、`session_changed`、`helper_starting`、`manual_restart` | 丢弃旧帧、不发帧 | 已出过画面 → **轻量恢复胶囊**；首次连接 → 全量等待卡 | `正在切换桌面…`（首次连接）/ `正在切换桌面…`（轻量胶囊同标题） | `desktop_changed` → `被控端正在切换输入桌面（Default ↔ 登录界面），画面恢复后自动继续`；`session_changed` → `被控端正在切换控制台会话，网络连接保持，稍后自动恢复画面`；`helper_starting`/`manual_restart` → `被控端正在重启桌面助手，网络连接保持，画面恢复后自动继续` |
| `helper_unavailable` | `helper_exited`、`heartbeat_timeout`、`pipe_eof`、`pipe_error`、`helper_fatal_error`、`helper_handshake_failed: …`、`helper_launch_exception: …`、`CreateProcessAsUserW 失败`、`session_switch_failed: …` | 丢弃旧帧、不发帧 | **轻量恢复胶囊**（会话中）；首次连接仍用全量等待卡 | `正在恢复被控端桌面…` | `桌面助手正在自动重启，网络连接保持，画面恢复后自动继续`；`retryAfterMs ≥ 5000` 或持续 >8s → 追加 `仍在恢复中，可耐心等待或断开后重连` |
| `active` / `degraded` | — | 真实帧 | 正常远控画面 | — | —（`degraded`：画面正常，输入/剪贴板能力按 `inputAvailable/clipboardAvailable` 置灰说明） |

**硬规则**：
- 进入任何非 `active` 状态时，客户端立即 `HasVideoFrame=false`、`ShowVideoSurface=false`、暂停输入并释放已按下键鼠（现有 `ApplyHostDesktopState` 已实现），**不得**继续显示旧桌面最后一帧，尤其禁止 Default↔Winlogon 之间残留旧帧。
- 覆盖层必须完全覆盖视频区且不透明（品牌渐变 + 壁纸 + Scrim 至少一层不透明底），底层视频子窗口必须在覆盖层之下，避免黑窗露出；`Fading` 前不得提前显示裸视频窗口。
- 等待桌面期间**不触发** 8s 慢网提示与 15s 首帧超时（现有状态机已保证），界面也不得出现“等待首帧超时/网络较慢”。
- 恢复不是“重连”：ARQ 保持，账号会话保持；不出现“已断开/请重新连接/重新输入密码”。

### 3.2 全量等待卡（首次连接 / 尚无真实画面可用）

沿用现有 `FirstFrameWaitOverlayWindow` 结构，保持 456 宽白色卡片（r20 / padding 28,26 / `Shadow.Pop`）与设备头，仅完善图形与文案层次：

```text
┌─ 全屏不透明覆盖（FirstFrameWaitOverlayWindow）─────────────────────────────┐
│  品牌渐变底 → 同账号壁纸（若可用，240ms 淡入）→ ScrimCard → #26050C18 压暗   │
│                                                                           │
│        ┌─ 456 白卡 r20 p28,26 ──────────────────────────────────┐          │
│        │ [设备首字 44 r13]  设备名 18/700                          │          │
│        │                    [设备码 987 654 321] 等宽 11.5         │          │
│        │ ───────────────────────────────────────────────────────  │          │
│        │ ┌ 状态图形区 40×40 r12（按状态）───────────────────────┐  │          │
│        │ │ waiting_for_login: Brand50 底 + 显示器/用户线性图标    │  │          │
│        │ │ no_desktop:        WarnSoft 底 + 显示器断开线性图标    │  │          │
│        │ │ switching/helper:  Brand50 底 + 旋转环 20px           │  │          │
│        │ └──────────────────────────────────────────────────────┘  │          │
│        │ 标题 18/700 Ink900（如：等待用户登录 / 无可用桌面）          │          │
│        │ 副标题 12.5/1.6 Text2（2 行内）                            │          │
│        │ ┌ 明细条 BgSubtle 1px Line r9 p10,8 ───────────────────┐  │          │
│        │ │ 连接保持 · 线路 P2P 直连 · 已等待 00:12 · 桌面类型：无  │  │          │
│        │ └──────────────────────────────────────────────────────┘  │          │
│        │ 自动恢复提示 11.5 Text2：                                │          │
│        │ “连接保持中，不会触发首帧超时；桌面就绪后自动切换到真实画面。”│          │
│        │ ┌ 断开（次）────────┐ ┌ 重试连接（墨黑）──────────┐        │          │
│        └─────────────────────────────────────────────────────────┘          │
└───────────────────────────────────────────────────────────────────────────┘
```

**图形元素**：不使用插画大图；用 40×40 圆角块 + 20px 线性图标（`Icon.Monitor` / `Icon.User` / 旋转环）+ 可选 3 个 4px 圆点指示“等待 → 登录 → 切换”阶段（仅装饰，不伪造进度百分比）。`waiting_for_login` 用心的用户/显示器图标；`no_desktop` 用 Warn 色显示器图标；`switching/helper` 用 20px 旋转环（360°/900ms linear）。

**信息层次**（从强到弱）：状态标题（18/700）→ 副标题（12.5/1.6，解释原因与预期）→ 明细条（11.5，连接保持/线路/已等待/桌面类型/助手世代）→ 自动恢复提示（11.5）→ 操作（断开 次按钮 40 / 重试连接 墨黑 40，各占一半，间距 10）。

**操作**：保留「断开」「重试连接」（现有 `CancelCommand` / `RetryCommand`）。`ContinueWaiting` 不出现（现有测试已契约）。**注意**：当前 `CancelWaiting` 未接受 `WaitingForDesktop`，`断开` 实际无效，见 §8.1。

### 3.3 轻量恢复覆盖层（会话中 `switching` / `helper_unavailable` / 重建画面）

当本次会话已经显示过真实画面（`HasStreamedOnce=true`）后再进入等待桌面态，不再弹 456 大白卡，避免“掉线重连”的错觉。改为**全屏不透明品牌场景 + 顶部设备胶囊 + 居中深色玻璃恢复胶囊**，保持轻量、可自动恢复、不打断：

```text
┌─ 全屏不透明恢复层（Brand 渐变 + 壁纸 0.96 + ScrimCard + 压暗；不显示任何旧帧）─┐
│ ┌ 左上设备胶囊（深玻璃 h28 r14 p0 10）┐                          ┌ 断开 h30 r9 白玻璃 ┐ │
│ │ ● 家里电脑 · P2P 直连 · 保持连接中   │                          │ ⏻ 断开            │ │
│ └────────────────────────────────────┘                          └───────────────────┘ │
│                                                                             │
│                    ┌─ 居中深色玻璃胶囊：max-width 460，r18，p 14,12 ─────┐   │
│                    │ ◌ 16px 旋转环  正在恢复被控端桌面…   14.5/620 白字 │   │
│                    │                桌面助手自动重启中，网络连接保持，    │   │
│                    │                恢复后画面自动继续。  11.5 白 66%    │   │
│                    │ ── 可选（>8s 或冷却中）────────────────────────── │   │
│                    │ 恢复时间较长？可断开后重连，或检查被控端是否已开启  │   │
│                    │ 开机自启服务。                                     │   │
│                    │ [ 重试连接 ]  [ 断开 ]（白玻璃次按钮，h32，r9）       │   │
│                    └────────────────────────────────────────────────────┘   │
│                                                                             │
│   ┌─ 恢复过渡（active 已到、等待首帧）──────────────────────────────────┐    │
│   │ ◌ 桌面已就绪，正在恢复画面…   11.5 白 70%（同胶囊，不换白卡）         │    │
│   └──────────────────────────────────────────────────────────────────────┘    │
└─────────────────────────────────────────────────────────────────────────────────┘
```

| 项 | 规格 |
| --- | --- |
| 覆盖层背景 | 与全量等待层相同的品牌渐变 + 壁纸 + `Brush.ScrimCard` + `#26050C18` 压暗；**始终不透明**；不显示视频帧/黑底/旧画面 |
| 顶部设备胶囊 | 深玻璃 `rgba(12,19,31,.56)` + blur 18，高 28，r14，padding 0 10；绿/灰状态点 + 设备名 12/620 + `· 网络连接保持` 11.5 白 66%；与现有网络胶囊同族 |
| 右上「断开」 | 白玻璃 `#E6FFFFFF` 高 30 r9 padding 0 11，字 12/620 Ink800；hover 纯白 + 上浮 1px；press scale .96；不抢主焦点 |
| 恢复胶囊 | 宽自适应 `MinWidth=360 MaxWidth=460`，高 ≥56，r18，padding 14,12；背景 `#E60C1420`（同更新横幅深玻璃），1px `#40FFFFFF`，`Shadow.Pop` 柔和投影；左 16px 旋转环（Brand300 弧 + 白 24% 轨）；标题 14.5/620 白；副文 11.5/1.55 白 66%，最多两行 |
| 轻量延迟提示（>8s 或 `retryAfterMs>=5000`） | 胶囊内出现 1px 分隔线 + 提示 11.5 白 72% + 两个白玻璃小按钮（重试连接 / 断开，高 32 r9，间距 8）；不弹窗、不遮工具栏（若工具栏仍位于覆盖层下，则胶囊内保留断开入口即可） |
| 阶段切换 | `helper_unavailable` →（助手就绪）`switching`/`active` → `等待首帧`：胶囊内文案原位替换（“正在恢复被控端桌面…” → “正在恢复画面…”），胶囊本身不重建、不闪白 |
| 恢复成功 | 首帧 Present 后覆盖层 240ms 淡出（现有 `BeginFade`）；画面右上/顶部居中短暂显示恢复成功胶囊 `✓ 远控已恢复`（高 28，深玻璃 `rgba(12,46,28,.82)` + 绿边 `rgba(106,226,121,.34)`，1.8s 自动消失，160ms 淡入/200ms 淡出）；**不弹 Toast**，不打断输入 |
| 动效 | 覆盖层进入 opacity 0→1 160ms；胶囊进入 opacity 0→1 + Y 6→0 180ms CubicEase EaseOut；旋转环 900ms linear；恢复成功胶囊 160ms 淡入、停留 1.8s、200ms 淡出；reduced-motion 下全部即时切换 |
| 键盘/无障碍 | 覆盖层出现时把焦点保持在远控窗口或覆盖层断开按钮（不抢系统焦点）；`AutomationProperties.LiveSetting="Polite"` 朗读状态标题（避免每次刷新重复朗读，仅状态变化时）；Esc 不直接关闭窗口（保持与现有覆盖层一致的关闭语义） |

**核心判定（UI 适配建议）**：`IsDesktopRecoveryMode = HasStreamedOnce && Wait.IsWaitingForDesktop`（或 `_hostDesktopState` 非 active 且此前已进入过 Streaming）。在此之前一律走全量等待卡，避免首次连接时显示过于“轻”的恢复胶囊造成信息不足。

### 3.4 恢复过渡与自动恢复提示

- 收到 `desktop_state=active`（`DesktopActive`）：状态机回到 `WaitingFirstFrame` 并重置 8s/15s 计时（现有代码）；**界面不要切回 456 首帧等待卡**，若处于轻量恢复模式，胶囊文案改为 `桌面已就绪，正在恢复画面…`，等待新 `hello` + 关键帧 + 首帧。
- 收到新 `hello`（世代变化）：保持覆盖层；显示编码器/分辨率非必需（避免技术噪声），仅恢复成功后由顶部工具栏芯片更新。
- 首帧 Present：覆盖层 240ms 淡出 → Streaming → 恢复成功胶囊 1.8s → 正常远控；输入门控恢复（`UpdateInputGate`）。
- 自动恢复提示文案常驻在副文/提示中：`网络连接保持`、`画面恢复后自动继续`；不使用倒计时/百分比（`retryAfterMs` 仅作为是否显示“恢复时间较长”提示的阈值，不显示具体毫秒数）。

### 3.5 与现有实现映射

| 设计项 | 现有绑定/属性 | 需要的 UI 适配（建议） |
| --- | --- | --- |
| 全量等待面板 | `FirstFrameWaitViewModel.ShowDesktopWaitPanel`、`DesktopWaitTitle/Subtitle/Detail`、`WindowTitle` | `DesktopWaitTitle` 增加 `no_desktop` / `helper_unavailable` 分支；`DesktopWaitSubtitle` 补齐 `session_changed/helper_starting/manual_restart/helper_exited/capture_failed` 等 reason 文案 |
| 等待桌面图标/阶段 | 无 | `DesktopWaitGlyphKind`（Monitor/User/Spinner/Warn）或 XAML 多触发器基于 `DesktopState/DesktopReason` |
| 轻量恢复层 | 无（当前 `WaitingForDesktop` 一律显示全量白卡） | `HasStreamedOnce` / `IsDesktopRecoveryMode`、`IsRecoveryDelayed`（>8s 或 `DesktopRetryAfterMs>=5000`）、`RecoveryStageText` |
| 覆盖层恢复成功 | 现有 240ms fade | 可选 `ShowRecoverySuccessChip`（进入 Streaming 且此前为恢复模式时 1.8s） |
| 断开/重试 | `CancelCommand` / `RetryCommand` | 修复 `CancelWaiting` 接受 `WaitingForDesktop`（§8.1） |

---

## 4. 锁屏 / 登录界面（Winlogon）在远控窗口中的呈现

### 4.1 判定与边界

- 判定来源：`desktop_state`（`active`/`degraded`）或 `hello.desktopState` 中 `desktopKind == "winlogon"`（`desktopName` 通常为 `Winlogon`，`secureDesktop=true`）；`desktopKind == "other" && secureDesktop == true` 视为其他安全桌面（如 UAC 提示）。
- **画面本身**：真实 `Winlogon` 桌面帧由助手抓屏编码，经现有 D3D11 视频渲染显示；客户端**只叠加轻量 chrome 与状态标识**，不绘制、不模糊、不遮挡登录输入框与用户头像（中央区域保持净空）。
- **输入能力**：`inputAvailable` 来自助手当前桌面注入可用性；`secureDesktop` 下剪贴板与用户桌面隔离，`clipboardAvailable=false` 时剪贴板相关入口置灰并说明。
- 若 `desktop_state` 非 active（切换中/无桌面），按 §3 覆盖层处理，登录标识随视频一起隐藏。

### 4.2 登录/安全桌面指示条（顶部居中，常驻）

位置：远控窗口顶部居中，距顶 `56px`（工具栏 48px + 8px），高度 `32px`，圆角 `16px`（胶囊），深色玻璃 `rgba(12,19,31,.82)` + blur 18 + 1px `rgba(255,255,255,.16)` + `Shadow.Card`；`Panel.ZIndex=56`（与更新横幅同层，低于弹窗/控制中心 50? 控制中心为 Popup 独立层，实际始终在视频之上；指示条需低于控制中心 Popup，且不与更新横幅同时显示——更新时让位给更新横幅）。

```text
              ┌─ 登录界面指示条（h32 r16，深玻璃，顶部居中 56）──────────────────────┐
              │ [锁图标 14] 登录界面 · Winlogon │ ● 可输入          [ ⌨ Ctrl+Alt+Del ] │
              └──────────────────────────────────────────────────────────────────────┘
   工具栏（h48）可见时距顶 56；沉浸隐藏工具栏时滑到距顶 12，opacity .86，仍不遮挡中央登录框
```

| 元素 | 规格 | 文案/状态 |
| --- | --- | --- |
| 前置图标 + 标题 | 14px 线性锁/盾图标（白 92%）+ 文本 12/620 白 `登录界面 · Winlogon`；`other` 安全桌面 → `安全桌面` | 始终显示，表明“当前是受保护桌面” |
| 分隔线 | 1×12，`rgba(255,255,255,.24)`，左右 8px | — |
| 输入状态胶囊 | 高 22，r11，padding 0 8，11/600；前置 6px 圆点；按下表变化 | 见 §4.3 |
| 快捷 `Ctrl+Alt+Del` 按钮 | 高 28，r8，padding 0 9；左 14px 键盘图标 + 文字 12/620；可用：白玻璃 `#F2FFFFFF` / 墨字；hover 纯白 + 上浮 1px；press scale .96；禁用：白 16% 底 + 白 45% 字 + 锁图标；`发送中`：旋转环 14 + `发送中…` | 绑定 `SendSasCommand`、`CanSendSas`、`IsSasSending`；不可用原因见 §4.4 |
| 自动隐藏联动 | chrome 可见 → top 56；chrome 隐藏（2.2s 自动隐藏或主动隐藏）→ top 12、opacity .86；点击指示条任意非按钮区域唤醒工具栏 | 安全桌面期间**不消失**；离开 Winlogon 后 160ms 淡出 |
| 无障碍 | 指示条 `AutomationProperties.Name="当前为被控端登录界面（Winlogon 安全桌面）"`；输入状态变化 `LiveSetting=Polite` | — |

### 4.3 输入受限 / 可输入状态矩阵

| 当前条件（按优先级） | 状态胶囊 | 颜色 | 说明 / 行为 |
| --- | --- | --- | --- |
| `IsViewOnly` | `仅观看 · 输入受限` | 中性深灰底 `rgba(255,255,255,.12)` + 白 86% | 只读；键鼠门控关闭；`Ctrl+Alt+Del` 禁用，原因“仅观看模式不可发送” |
| 控制模式 且 `IsInputPaused`（用户暂停控制） | `已暂停输入` | 琥珀 `rgba(255,178,0,.22)` + `#FFD27A` | 键鼠暂停；工具栏「恢复控制」按钮恢复；SAS 不因暂停禁用？——设计建议：暂停控制时仍可发送 SAS？按服务端“控制模式 + 会话建立”判定可发送；但为避免误操作，设计将 SAS 在 `IsInputPaused` 时保持可用（由用户主动点按钮，不涉及键盘注入），Tooltip 说明。 |
| 控制模式 且 `!inputAvailable`（`degraded`/安全桌面策略） | `输入受限` | 琥珀 `rgba(255,178,0,.22)` + `#FFD27A`，带 ⚠/锁小图标 | 键鼠门控关闭；Tooltip：`被控端当前桌面未开放键鼠输入（安全桌面策略或助手未就绪）；仍可通过 Ctrl+Alt+Del 唤起安全桌面`；SAS 仍可点（由服务 SendSAS 独立执行） |
| 控制模式 且 `inputAvailable` 且未暂停 | `可输入` | 绿点 `#2ED63B` + `OnlineSoft` 字 `#129B22`（深底上可用 `rgba(46,214,59,.18)` + `#7BE38C`） | 正常键鼠注入；提示“登录界面可操作” |
| 非 active（切换/无桌面） | 指示条隐藏 | — | 由 §3 覆盖层接管 |

> 说明：安全桌面下剪贴板与用户桌面天然隔离；若 `clipboardAvailable=false`，控制中心「安全 → 剪贴板同步」显示禁用并附原因“登录/安全桌面下剪贴板隔离，暂不可用”，不伪造开关状态。

### 4.4 Ctrl+Alt+Del 按钮与能力门控视觉

**入口 1：登录指示条内的快捷按钮**（仅安全桌面/登录界面出现，见 §4.2）。
**入口 2：控制中心一级菜单项**（`RemoteWindow.xaml` 现有「Ctrl+Alt+Del」行，所有连接形态始终可见）：

| 状态 | 触发条件（代码/适配） | 菜单项外观 | 右侧 meta / 原因 | 快捷按钮外观 | Tooltip |
| --- | --- | --- | --- | --- | --- |
| 可用 | `HasSasCapability && IsConnected && !IsFailed && !IsViewOnly && !_sasBusy`（现有 `CanSendSas`；建议增加 `IsDesktopActive` 门控，见 §8.2） | 正常 40px 行，图标 `Ink700`，文字 `Ink800` 13/400 | 等宽 11 `SendSAS` / `Text3` | 白玻璃可用 | `发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS）` |
| 发送中 | `_sasBusy=true` | 禁用；左侧 14px 旋转环替换键盘图标；文字 `发送中…` | `请求中` 等宽 Text3 | 旋转环 + `发送中…`；禁用 | `正在请求被控端发送 Ctrl+Alt+Del…` |
| 仅观看 | `IsViewOnly` | 置灰：文字/图标 `Text4` `#9AA5AF`；背景透明；不可点 | 右侧显示锁图标 + `仅观看不可用`（11/500 Text4） | 禁用白 16% 底 + 白 45% + 锁 | `仅观看模式不可发送 Ctrl+Alt+Del；切换为「控制」后可用` |
| 无 `sas` 能力（旧 Host / 本地未安装服务回退） | `!HasSasCapability` | **始终显示但置灰**：文字/图标 `Text4`；不可点；行尾保留锁图标 | 右侧 `需开机自启服务`（11/500 Text4） | 禁用 + 锁；原因 `需开机自启服务` | `当前被控端不支持 Ctrl+Alt+Del（需在被控端设置中开启开机自启服务）`；若为本地单进程模式：`本地兼容模式不支持 Ctrl+Alt+Del（开启开机自启服务后可用）` |
| 桌面未就绪（切换/恢复/首帧等待） | 建议新增 `!IsDesktopActive` 或 `!IsStreaming` | 置灰；不可点 | 右侧 `桌面未就绪` | 不显示（覆盖层接管） | `当前桌面未就绪，恢复后可发送 Ctrl+Alt+Del` |
| 未连接/失败 | `!IsConnected \|\| IsFailed` | 置灰（通常被失败卡片覆盖） | `未连接` | 不显示 | `连接建立后可发送 Ctrl+Alt+Del` |

**门控视觉规范**：
- 菜单项保持 40px 行高、r9、padding 10,0,9,0；禁用时**不降低整行 opacity 到不可读**，而是固定 `Text4 #9AA5AF` 图标与文字、右侧原因文本 11px 同色、无 hover 背景、`Cursor=Arrow`；不显示成“不存在”。
- 禁用原因优先级（从高到低）：`!IsConnected || IsFailed` → 未连接；`_sasBusy` → 发送中；`IsViewOnly` → 仅观看不可用；`!HasSasCapability` → 需开机自启服务；`!IsDesktopActive` → 桌面未就绪。
- 点击反馈：可用点击后立刻进入 `发送中`（图标旋转，按钮禁用）直到 `input.sas.result`；成功 Toast `已发送 Ctrl+Alt+Del`（成功，2.2s）；失败 Toast `Ctrl+Alt+Del 失败：{error}`（错误，3.6s），并恢复可点；限频（1 次/秒、10 次/分钟，服务端）错误文案直接来自 `error`，不重试、不伪造成功。
- 旧文案冲突修复：`ShortcutsPopup` 中 `Ctrl + Alt + Del` 行当前写“Windows 安全桌面快捷键，无法注入”。**必须改为**：左侧 `Ctrl + Alt + Del`，右侧 `不通过键盘注入；请用控制中心「Ctrl+Alt+Del」按钮（需开机自启服务）`，颜色不再用危险红，改为正常 `Text2`；或仅在有 `sas` 能力时改为 `由被控端服务发送（SendSAS）`。

### 4.5 画面叠加层级（Winlogon）

```text
（最底）D3D11 真实视频帧（Winlogon 桌面）
  └─ Scrim/Net/Toast（仅必要浮层）
  └─ 顶部工具栏（z40，自动隐藏）
  └─ 会话胶囊（z30，左 60）/ 网络胶囊（z30，左下 58）
  └─ 登录界面指示条（z56，顶部居中 56，常驻；chrome 隐藏时 top 12）
（最上，Popup 独立层）控制中心 / 子菜单 / Toast / 覆盖层窗口（仅非 active）
```

指示条不覆盖中央登录框（Win11 登录 UI 居中偏下/居中，指示条位于顶部 56–88px 区域）；若被控端分辨率较低或工具栏可见，指示条可收缩为仅图标+“登录界面”胶囊（宽度自适应，最大 420px）。

---

## 5. 助手崩溃重启 / 重连过程的用户感知（轻量、不打断）

### 5.1 过程与用户感知目标

| 阶段 | 服务端/协议事实（代码） | 用户看到 | 用户不需要做 |
| --- | --- | --- | --- |
| 助手崩溃/失联 | `helper_exited` / `heartbeat_timeout` / `pipe_eof` → `desktop_state=helper_unavailable`（`retryAfterMs` 500/1000/2000/5000/30000） | 画面立即冻结并被不透明恢复层替换（无旧帧、无黑屏）；居中恢复胶囊 `正在恢复被控端桌面…` + 旋转环；左上网状胶囊 `网络连接保持` | 不需要点任何按钮；不需要重新登录 |
| 服务自动重启助手 | 退避 0.5/1/2/5s，连续 5 次失败进入 30s 冷却；网络与 ARQ 不释放 | 胶囊保持；若持续 >8s 或 `retryAfterMs>=5000` 出现延迟提示与「重试连接 / 断开」白玻璃按钮 | 不需要断开；可继续等待 |
| 助手就绪/重建 | `desktop_state=switching`（`helper_starting`/`desktop_changed`）→ `active` → 新 `hello`（新世代）→ 关键帧/首帧 | 胶囊文案变为 `正在恢复画面…`；首帧 Present 后覆盖层 240ms 淡出；短暂恢复成功胶囊 `✓ 远控已恢复` 1.8s | 不需要手动刷新/重连 |
| 恢复后 | 输入门控恢复、按键状态已释放、剪贴板重新 attach | 画面继续；顶部状态点恢复绿色；若安全桌面/输入受限，按 §4 显示 | — |
| 服务/网络真正中断（非助手重启） | ARQ 断开/服务停止/更新 | 走既有路径：被控端更新→顶部更新横幅自动重连；否则→既有错误卡片与「重试连接」；**不把助手重启误报为断线** | 按既有提示 |

**禁止事项**：不得弹出模态对话框；不得显示“连接已断开/会话已结束”；不得建议重新输入密码；不得把恢复过程表达成百分比进度或倒计时；不得多次 Toast 刷屏；不得在恢复期间显示旧桌面帧或黑帧；不得在覆盖层下暴露裸视频窗口。

### 5.2 轻量恢复组件规格

| 组件 | 位置/尺寸 | 样式 | 文案 |
| --- | --- | --- | --- |
| 恢复覆盖层 | 全窗口 `inset: 0`；不透明背景同 §3.3 | 品牌渐变 + 壁纸 0.96 + ScrimCard + `#26050C18` | — |
| 顶部设备胶囊 | 左上 16,14；高 28 r14 p 0 10 | 深玻璃 `rgba(12,19,31,.56)` + blur 18 + 1px 白 14% | `● 家里电脑 · 网络连接保持`（绿点 6px；若只有设备名则可省略状态点） |
| 重新连接/断开（右上） | 右上 14,12；高 30 r9 p 0 11 | 白玻璃 `#E6FFFFFF` / Ink800 12/620；hover 纯白、上浮 1px；press .96 | `断开`（图标 Power/Arrow） |
| 恢复胶囊 | 居中；`MinWidth=360 MaxWidth=460`；r18；p 14,12；深玻璃 `#E60C1420` + 1px `#40FFFFFF` + `Shadow.Pop` | 左 16px 旋转环（900ms linear）；标题 14.5/620 白；副文 11.5/1.55 白 66% | 见 §6 文案表 |
| 延迟提示行 | 胶囊内分隔线下方；11.5 白 72%；两枚白玻璃小按钮 h32 r9（重试连接 / 断开） | 分隔线 `rgba(255,255,255,.14)` | `恢复时间较长？可断开后重连，或检查被控端是否已开启开机自启服务。` |
| 恢复成功胶囊 | 顶部居中 56；高 28 r14 p 0 10；深绿玻璃 `rgba(12,46,28,.82)` + 1px `rgba(106,226,121,.34)` | 绿勾 14px + 文本 12/600 白 | `远控已恢复` |
| 顶部更新横幅（既有） | 顶部居中 62；高约 34；深玻璃 `#E60C1420` r18 p 16,8 | 与恢复胶囊同族，但**不同时出现**：更新横幅存在时，恢复胶囊让位/合并为 `被控端正在更新…` | 保持既有 `UpdateBannerText` |

### 5.3 动效与时间轴

| 时刻 | 动效 |
| --- | --- |
| 收到非 active `desktop_state` | 160ms 内：覆盖层 opacity 0→1；视频子窗口立即隐藏（先隐藏再显示覆盖层，避免黑帧）；输入立即释放 |
| 恢复胶囊首次出现 | opacity 0→1 + Y 6→0，180ms CubicEase EaseOut；旋转环启动 |
| 文案阶段切换（恢复桌面 → 恢复画面） | 文本 120ms 交叉淡入/淡出（不重建胶囊，不改变尺寸；宽度变化 160ms ease-out 可选） |
| 持续 >8s（或冷却 30s） | 延迟提示区高度展开 180ms ease-out + 按钮淡入 160ms |
| 首帧 Present | 覆盖层 240ms opacity 1→0 CubicEase EaseOut（既有）；`IsHitTestVisible=false` 期间禁止点击 |
| 进入 Streaming | 恢复成功胶囊 160ms 淡入，停留 1.8s，200ms 淡出；不发声、不抢焦点 |
| 减少动效 | 取消 Y/scale/淡入淡出，直接切换；保留静态旋转环或静态文案；恢复成功胶囊直接显示 1.8s 或省略（不影响信息） |

### 5.4 可访问性与焦点

- 恢复胶囊标题 `AutomationProperties.LiveSetting="Polite"`；只在阶段变化时触发朗读，不每秒重复。
- 覆盖层出现时若用户焦点在视频子窗口，自动释放键鼠并阻止输入注入；不主动抢系统前台焦点（保留既有窗口激活策略）。
- 断开/A11y 名称：`断开远控并返回设备列表`；重试连接：`断开并重试连接`。
- 不显示技术原因码（`helper_exited` 等）在主文案；可在日志（现有 `HandleLog`）中保留，必要调试信息放次级 Tooltip/日志页。

---

## 6. 文案清单（当前项目仅中文；英文为参考翻译）

> **项目现状**：`src/P2PRemote.App` 当前没有 `.resx`/本地化资源，所有界面文案为中文硬编码（`LoginViewModel`/`SettingsViewModel`/`RemoteViewModel` 等）。因此本次交付的**最终上线文案为中文**，与现有 UI 保持一致；英文列为后续引入 i18n 时的参考翻译，**当前不接线、不切换语言**。新增文案统一使用下表中文列。

### 6.1 设置页 · 启动与后台 / 开机自动启动

| Key（建议） | 中文（上线） | English (reference) | 出现位置 |
| --- | --- | --- | --- |
| `autostart.card.title` | 启动与后台 | Startup & Background | 卡片标题（已有） |
| `autostart.row.title` | 开机自动启动 | Start automatically at boot | 行标题（已有） |
| `autostart.row.desc` | 开启后经 UAC 提权注册 LocalSystem 自动启动服务（Session 0），无需用户登录即可上线；锁屏/登录界面由控制台会话 SYSTEM 助手抓屏。关闭将停止并删除服务及旧版登录自启任务。 | Enabling registers a LocalSystem auto-start service (Session 0) via UAC so the device comes online without user sign-in; lock/login screens are captured by the console-session SYSTEM helper. Disabling stops and removes the service and any legacy logon task. | 行描述（已有） |
| `autostart.refresh` | 刷新 | Refresh | 卡片头链接（已有） |
| `autostart.source` | 状态来源：Windows 服务管理器（SCM）+ 服务控制管道 · 最近校验 {0} | Source: Windows SCM + service control pipe · Last verified {0} | 状态来源行（新增） |
| `autostart.badge.off` | 未启用 | Off | 徽标 |
| `autostart.badge.legacy` | 检测到旧版登录自启任务 | Legacy logon task detected | 徽标 |
| `autostart.badge.installing` | 等待管理员授权… | Waiting for administrator… | 徽标（安装 Busy） |
| `autostart.badge.starting` | 服务启动中… | Service starting… | 徽标 |
| `autostart.badge.on` | 已启用 | Enabled | 徽标 |
| `autostart.badge.attention` | 服务需要关注 | Service needs attention | 徽标 |
| `autostart.badge.misconfigured` | 服务配置异常 | Service misconfigured | 徽标 |
| `autostart.badge.uninstalling` | 正在关闭… | Disabling… | 徽标（卸载 Busy） |
| `autostart.badge.unknown` | 状态未知 | Unknown | 徽标 |
| `autostart.state.off.title` | 未启用 | Off | 状态面板标题 |
| `autostart.state.off.detail` | 开机自启服务未安装；当前由本机用户会话提供被控端能力 | Auto-start service is not installed; host capability is currently provided by the local user session. | 状态面板明细（已有，来自代码） |
| `autostart.state.legacy.detail` | 旧计划任务 P2PRemote-HostAgent 仍存在；开启开机自启时将迁移删除并注册 LocalSystem 服务 | Legacy task P2PRemote-HostAgent still exists; enabling will migrate/remove it and register the LocalSystem service. | 状态面板明细（已有） |
| `autostart.state.installing.title` | 正在安装开机自启服务 | Installing auto-start service | 状态面板标题 |
| `autostart.state.installing.detail` | 请在 UAC 窗口点击「是」；取消不会启用开机自启。 | Click "Yes" in the UAC prompt; cancelling will not enable auto-start. | 状态面板明细 |
| `autostart.state.installing.note` | 状态将在服务真实回读后更新 | State updates only after a real readback. | 状态面板副注 |
| `autostart.state.starting.title` | 服务已安装，正在启动 | Service installed, starting | 状态面板标题 |
| `autostart.state.on.title` | 已启用 · 服务运行中 | Enabled · Service running | 状态面板标题 |
| `autostart.state.on.waiting` | 已启用 · 服务运行中（等待用户登录/无可用桌面） | Enabled · Service running (waiting for sign-in / no desktop) | 状态面板标题（助手等待时） |
| `autostart.state.on.waitingDetail` | 服务已在线，用户登录后自动切换真实桌面 | Service is online; the real desktop appears automatically after sign-in. | 信息条（可选） |
| `autostart.state.attention.title` | 服务需要关注 | Service needs attention | 状态面板标题 |
| `autostart.state.attention.stopped` | 服务已安装但未运行；可刷新重试，或关闭后重新开启 | Service is installed but not running; refresh to retry, or turn it off and on again. | 状态面板补充说明 |
| `autostart.state.attention.helper` | 服务在线，但桌面助手异常；助手会自动重启 | Service is online but the desktop helper failed; it will restart automatically. | 状态面板补充说明 |
| `autostart.state.attention.standby.title` | 服务待命 · 需要关注 | Service standby · Needs attention | 状态面板标题（AUTO-03 STANDBY） |
| `autostart.state.attention.standby.detail` | SCM 状态：RUNNING · 运行状态：STANDBY（被本机用户会话占用跨会话锁）；请退出本地监听或重启应用后自动接管 | SCM: RUNNING · STANDBY (host lock held by the local user session); exit local listening or restart the app to hand over. | 状态面板明细（AUTO-03） |
| `autostart.badge.attention` | 服务需要关注 | Service needs attention | 徽标（STANDBY 复用） |
| `autostart.state.misconfigured.title` | 服务配置异常 | Service misconfigured | 状态面板标题 |
| `autostart.state.uninstalling.title` | 正在停止并移除开机自启服务 | Stopping and removing auto-start service | 状态面板标题 |
| `autostart.state.uninstalling.detail` | 请在 UAC 窗口点击「是」；取消将保持服务启用。 | Click "Yes" in the UAC prompt; cancelling keeps the service enabled. | 状态面板明细 |
| `autostart.state.unknown.title` | 状态未知 | Unknown | 状态面板标题 |
| `autostart.state.unknown.detail` | 读取开机自启状态失败：{0} | Failed to read auto-start state: {0} | 状态面板明细（代码已有前缀） |
| `autostart.action.close` | 关闭开机自启 | Disable auto-start | 次级按钮（已有 `AutoStartActionText`） |
| `autostart.result.cancelledOn` | 已取消 UAC，开机自启未启用 | UAC cancelled; auto-start was not enabled | 结果条 + Toast 警告（已有 Toast 文案） |
| `autostart.result.cancelledOff` | 已取消 UAC，服务仍处于启用状态 | UAC cancelled; the service remains enabled | 结果条 + Toast 警告（已有） |
| `autostart.result.failed` | 操作失败：{0} | Operation failed: {0} | 结果条 + Toast 错误（已有 Toast 文案） |
| `autostart.result.closeIncomplete` | 关闭未完成：{0} | Disable incomplete: {0} | 结果条 + Toast 警告（已有） |
| `autostart.toast.enabled` | 开机自启已启用（LocalSystem 服务，无登录也可在线） | Auto-start enabled (LocalSystem service; online without sign-in) | Toast 成功（已有，3200ms） |
| `autostart.toast.disabled` | 已关闭开机自启（服务已停止并删除） | Auto-start disabled (service stopped and removed) | Toast 成功（已有，3200ms） |
| `autostart.toast.installedNotOn` | 服务已安装但当前状态：{0} | Service installed but current state: {0} | Toast 警告（已有，4000ms） |
| `autostart.toast.reading` | 正在读取服务状态… | Reading service state… | 刷新/回读短暂提示（新增） |
| `autostart.askHint` | 若被控端准入策略为 Ask，无人登录/锁屏时无法弹出本机确认，将无法无人值守远控；如需无人值守请使用 Allow 策略。 | If the host access policy is Ask, confirmation cannot be shown while signed out/locked; use Allow for unattended access. | 琥珀提示（已有） |

### 6.2 远控窗口 · 无桌面 / 等待 / 恢复

| Key（建议） | 中文（上线） | English (reference) | 位置 |
| --- | --- | --- | --- |
| `desktop.wait.title` | 等待用户登录 / 无可用桌面 | Waiting for sign-in / No desktop available | 全量等待标题（已有） |
| `desktop.wait.titleNoDesktop` | 无可用桌面 | No desktop available | 全量等待标题（新增分支） |
| `desktop.wait.switching` | 正在切换桌面… | Switching desktop… | 标题（已有） |
| `desktop.wait.recovering` | 正在恢复被控端桌面… | Restoring remote desktop… | 轻量恢复胶囊标题（新增） |
| `desktop.wait.restoringFrame` | 桌面已就绪，正在恢复画面… | Desktop ready, restoring video… | 恢复过渡（新增） |
| `desktop.reason.noActiveSession` | 被控端当前没有活动的控制台会话；用户登录后会自动显示真实桌面 | No active console session on the host; the real desktop appears after sign-in. | 副标题（已有） |
| `desktop.reason.desktopChanged` | 被控端正在切换输入桌面（Default ↔ 登录界面），画面恢复后自动继续 | The host is switching input desktops (Default ↔ sign-in screen); video resumes automatically. | 副标题（已有） |
| `desktop.reason.sessionChanged` | 被控端正在切换控制台会话，网络连接保持，稍后自动恢复画面 | The host is switching console sessions; the connection stays up and video resumes automatically. | 副标题（已有） |
| `desktop.reason.helperStarting` | 被控端助手正在启动，就绪后自动显示画面 | The host helper is starting; video appears automatically when ready. | 副标题（已有） |
| `desktop.reason.openInputFailed` | 被控端当前无法打开输入桌面（可能处于无桌面会话）；将自动重试 | The host cannot open the input desktop (possibly no desktop session); retrying automatically. | 副标题（已有） |
| `desktop.reason.captureFailed` | 被控端桌面抓屏暂不可用；将自动重试，恢复后自动显示真实画面 | Host desktop capture is temporarily unavailable; retrying automatically. | 副标题（新增） |
| `desktop.reason.helperUnavailable` | 桌面助手正在自动重启，网络连接保持，画面恢复后自动继续 | The desktop helper is restarting; the connection stays up and video resumes automatically. | 副标题（新增） |
| `desktop.reason.default` | 被控端尚未提供可捕获的桌面；登录或桌面就绪后将自动显示真实画面 | The host has not provided a capturable desktop yet; the real desktop appears once ready. | 副标题（已有） |
| `desktop.detail.connected` | 连接保持中，等待被控端桌面可用 | Connection kept alive; waiting for the host desktop. | 明细条（已有） |
| `desktop.autoRecover` | 连接保持中，不会触发首帧超时；桌面就绪后自动切换到真实画面。 | The connection stays alive with no first-frame timeout; video switches automatically when the desktop is ready. | 全量等待提示（已有） |
| `desktop.recovery.connectionKept` | 网络连接保持 | Network connection kept alive | 恢复层设备胶囊（新增） |
| `desktop.recovery.delayed` | 恢复时间较长？可断开后重连，或检查被控端是否已开启开机自启服务。 | Taking longer than expected? Reconnect, or check whether auto-start is enabled on the host. | 延迟提示（新增） |
| `desktop.recovery.success` | 远控已恢复 | Remote control restored | 恢复成功胶囊（新增） |
| `desktop.action.disconnect` | 断开 | Disconnect | 按钮（已有） |
| `desktop.action.retry` | 重试连接 | Retry connection | 按钮（已有） |
| `desktop.wait.noDesktopDetail` | 被控端暂无可用桌面，等待恢复… | No desktop available on the host; waiting to recover… | 当前 `HandleLog`/状态说明（可保留） |

### 6.3 远控窗口 · 登录界面 / Ctrl+Alt+Del

| Key（建议） | 中文（上线） | English (reference) | 位置 |
| --- | --- | --- | --- |
| `login.chip.title` | 登录界面 · Winlogon | Sign-in screen · Winlogon | 指示条标题（新增） |
| `login.chip.secureTitle` | 安全桌面 | Secure desktop | 其他安全桌面（新增） |
| `login.input.available` | 可输入 | Input enabled | 输入状态（新增） |
| `login.input.viewOnly` | 仅观看 · 输入受限 | View only · Input restricted | 输入状态（新增） |
| `login.input.limited` | 输入受限 | Input restricted | 输入状态（新增） |
| `login.input.paused` | 已暂停输入 | Input paused | 输入状态（新增） |
| `login.input.limitedTip` | 被控端当前桌面未开放键鼠输入（安全桌面策略或助手未就绪）；仍可通过 Ctrl+Alt+Del 唤起安全桌面 | The host desktop is not accepting keyboard/mouse input (secure-desktop policy or helper not ready); Ctrl+Alt+Del is still available. | Tooltip（新增） |
| `login.clipboard.isolated` | 登录/安全桌面下剪贴板隔离，暂不可用 | Clipboard is isolated on the sign-in/secure desktop. | 安全子菜单说明（新增） |
| `sas.item.label` | Ctrl+Alt+Del | Ctrl+Alt+Del | 菜单项（已有） |
| `sas.item.meta` | SendSAS | SendSAS | 菜单项右侧（已有） |
| `sas.item.sending` | 发送中… | Sending… | 发送中（新增） |
| `sas.item.sendingMeta` | 请求中 | Requesting | 发送中（新增） |
| `sas.reason.viewOnly` | 仅观看不可用 | Unavailable in view-only | 禁用原因（新增） |
| `sas.reason.noCapability` | 需开机自启服务 | Requires auto-start service | 禁用原因（新增） |
| `sas.reason.localMode` | 本地模式不支持 | Not supported in local mode | 禁用原因（新增，本地单进程回退） |
| `sas.reason.desktopNotReady` | 桌面未就绪 | Desktop not ready | 禁用原因（新增） |
| `sas.reason.disconnected` | 未连接 | Not connected | 禁用原因（新增） |
| `sas.tooltip.available` | 发送 Ctrl+Alt+Del（由被控端 Session 0 服务调用 SendSAS） | Send Ctrl+Alt+Del (invoked by the host Session 0 service via SendSAS) | Tooltip（已有） |
| `sas.tooltip.noCapability` | 当前被控端不支持 Ctrl+Alt+Del（需在被控端设置中开启开机自启服务） | This host does not support Ctrl+Alt+Del (enable auto-start in host settings). | Tooltip（已有扩展） |
| `sas.tooltip.viewOnly` | 仅观看模式不可发送 Ctrl+Alt+Del；切换为「控制」后可用 | Ctrl+Alt+Del is unavailable in view-only mode; switch to Control first. | Tooltip（新增） |
| `sas.tooltip.sending` | 正在请求被控端发送 Ctrl+Alt+Del… | Requesting Ctrl+Alt+Del from the host… | Tooltip（新增） |
| `sas.tooltip.desktopNotReady` | 当前桌面未就绪，恢复后可发送 Ctrl+Alt+Del | Desktop not ready; available once video resumes. | Tooltip（新增） |
| `sas.tooltip.disconnected` | 连接建立后可发送 Ctrl+Alt+Del | Available once connected. | Tooltip（新增） |
| `sas.toast.ok` | 已发送 Ctrl+Alt+Del | Ctrl+Alt+Del sent | Toast 成功 2.2s（已有） |
| `sas.toast.fail` | Ctrl+Alt+Del 失败：{0} | Ctrl+Alt+Del failed: {0} | Toast 错误 3.6s（已有） |
| `sas.shortcuts.note` | 不通过键盘注入；请用控制中心「Ctrl+Alt+Del」按钮（由被控端服务发送，需开机自启服务） | Not injected as keystrokes; use Ctrl+Alt+Del in the control center (sent by the host service; requires auto-start). | 快捷键说明弹窗（替换旧文案） |

### 6.4 助手恢复 / 既有更新文案

| Key | 中文（上线） | English (reference) | 位置 |
| --- | --- | --- | --- |
| `helper.recovery.title` | 正在恢复被控端桌面… | Restoring remote desktop… | 恢复胶囊 |
| `helper.recovery.subtitle` | 桌面助手自动重启中，网络连接保持，恢复后画面自动继续。 | The desktop helper is restarting; the connection stays up and video resumes automatically. | 恢复胶囊 |
| `helper.recovery.subtitleSwitching` | 被控端正在切换桌面/会话，网络连接保持，恢复后画面自动继续。 | The host is switching desktops/sessions; the connection stays up and video resumes automatically. | 恢复胶囊（switching） |
| `helper.recovery.subtitleRestoring` | 桌面已就绪，正在重建视频画面… | Desktop ready; rebuilding video… | 恢复过渡 |
| `helper.recovery.delayedTitle` | 仍在恢复中 | Still recovering | 延迟提示（可选标题） |
| `helper.recovery.delayedBody` | 恢复时间较长？可断开后重连，或检查被控端是否已开启开机自启服务。 | Taking longer than expected? Reconnect, or check whether auto-start is enabled on the host. | 延迟提示 |
| `helper.recovery.disconnect` | 断开 | Disconnect | 按钮 |
| `helper.recovery.retry` | 重试连接 | Retry connection | 按钮 |
| `helper.recovery.success` | 远控已恢复 | Remote control restored | 成功胶囊 |

---

## 7. XAML 落地与尺寸/资源表

### 7.1 `design/xaml/AutostartSettingsCard.xaml`

**合并方式**：

```xml
<!-- App.xaml：放在 Tokens.xaml / Icons.xaml / Controls.xaml 之后 -->
<ResourceDictionary Source="Resources/AutostartSettingsCard.xaml"/>
```

**替换方式**：把 `SettingsView.xaml` 中「启动与后台」卡片（当前 L391–422）替换为：

```xml
<ContentControl Content="{Binding}" ContentTemplate="{StaticResource AutostartSettingsCardTemplate}"/>
```

**模板消费的绑定**：现有 `AutoStartState`、`AutoStartBusy`、`AutoStartEnabled`、`AutoStartCanToggle`、`AutoStartStatusText`、`AutoStartDetailText`、`AutoStartAskHint`、`AutoStartActionText`、`ToggleAutoStartCommand`、`RefreshAutoStartCommand`；新增只读 UI 适配属性：`AutoStartBusyText`、`AutoStartHasError`、`AutoStartErrorText`、`AutoStartLastCheckedText`（定义见 §8.2；若暂不添加，XAML 内已提供降级说明）。状态面板标题直接使用 `AutoStartStatusText`（“未启用 / 已启用 / 服务需要关注 / 服务配置异常 / 状态未知”等）；如需规范表格中的“已启用 · 服务运行中”完整标题，可再加只读 `AutoStartStatusTitle` 并替换绑定。

**主要资源 Key**（均为 `Auto.*` 前缀，避免与现有资源冲突）：
`Auto.Card`（复用 `Card` 样式）、`Auto.Badge` / `Auto.BadgeText`、`Auto.StatusPanel` / `Auto.StatusTitle` / `Auto.StatusDetail`、`Auto.ResultBar` / `Auto.ResultText`、`Auto.SpinRing`、`Auto.RefreshLink`、`Auto.CloseButton`、`Auto.AskHint`、`AutostartSettingsCardTemplate`。

### 7.2 `design/xaml/RemoteDesktopStates.xaml`

**合并方式**：合并到 `App.xaml`（位于 `Tokens.xaml` / `Icons.xaml` / `Controls.xaml` 之后）。不直接替换整窗；按资源 Key 嵌入现有 `FirstFrameWaitOverlayWindow.xaml` / `RemoteWindow.xaml`：

| 资源 Key | 用途 | 嵌入位置 |
| --- | --- | --- |
| `Remote.RecoveryBackdrop`（Style Border） | 不透明品牌渐变/壁纸/压暗底 | 覆盖层根 Grid（替换/叠加现有底） |
| `Remote.RecoveryCapsule` / `Remote.RecoveryCapsuleTitle` / `Remote.RecoveryCapsuleSub` | 居中深色玻璃恢复胶囊 | `FirstFrameWaitOverlayWindow.xaml` 新增恢复面板 |
| `Remote.RecoveryDevicePill` / `Remote.RecoveryDisconnectButton` | 顶部设备胶囊与右上断开 | 恢复层顶部 |
| `Remote.RecoverySuccessChip` | 恢复成功胶囊（`远控已恢复`） | `RemoteWindow.xaml` 顶部居中（`Panel.ZIndex=56`，与更新横幅互斥） |
| `Remote.LoginIndicator` / `Remote.LoginInputPill`（含 `IsInputAvailable/IsViewOnly/IsInputPaused` 触发器） | Winlogon 登录界面指示条 | `RemoteWindow.xaml` 顶部居中 `Panel.ZIndex=56`，`Margin=0,56,0,0` |
| `Remote.LoginSasButton` | 指示条内 `Ctrl+Alt+Del` 快捷按钮（可用/禁用/发送中） | 指示条右侧 |
| `Remote.SasMenuItem` / `Remote.SasMenuDisabledText` | 控制中心 `Ctrl+Alt+Del` 行（始终可见、禁用原因） | 替换 `RemoteWindow.xaml` L590–600 的 Button |
| `Remote.DesktopWaitPanelTemplate` | 全量等待面板（含 `no_desktop`/`helper_unavailable` 图标与文案） | 替换 `FirstFrameWaitOverlayWindow.xaml` L254–316 的桌面等待面板 |
| Storyboards：`RecoveryInStoryboard` / `RecoverySuccessStoryboard` / `LoginChipFadeStoryboard` | 160/180/240ms 动效 | 触发器 |

**依赖的 UI 适配只读属性**：`IsDesktopActive`、`IsSecureDesktop`、`DesktopKind`、`InputAvailable`、`IsSasSending`、`SasDisabledReason`、`SasButtonTooltip`、`HasStreamedOnce`、`IsDesktopRecoveryMode`、`IsRecoveryDelayed`（见 §8.2）。

### 7.3 尺寸速查表

| 元素 | 宽/高 | 圆角 | 内边距 | 字号/字重 | 颜色 |
| --- | --- | --- | --- | --- | --- |
| 自启状态徽标 | 高 24（自适应宽） | 7 | 8,0 | 11 / SemiBold | 语义柔底 + 深字（绿 `OnlineSoft/Online600`；琥珀 `WarnSoft/#9A6B00`；蓝 `Brand50/Brand700`；中性 `BgSubtle/Ink700`；错误 `DangerSoft/Danger600`） |
| 自启状态面板 | 自适应 | 10 | 12,10 | 标题 13/SemiBold；明细 11.5/Regular 行高 18 | 底 `BgSubtle`/语义柔底；1px `Line` 或语义边；左 3px 色条 |
| 自启结果条 | 自适应 | 9 | 10,8 | 12/Medium 行高 18 | 语义柔底 + 语义边 |
| 旋转环 | 14/16/20 | 999 | — | — | Brand500 弧 / Brand200 轨；Stroke 2–2.5 |
| 全量等待卡 | 456 宽，最小内容高 250 | 20 | 28,26 | 标题 18/Bold；副文 12.5/1.6；明细 11.5 | 白底 / Ink900 / Text2 / BgSubtle |
| 轻量恢复胶囊 | 360–460 宽，高 ≥56 | 18 | 14,12 | 14.5/SemiBold + 11.5/1.55 | `#E60C1420` + `#40FFFFFF` 边 |
| 恢复层设备胶囊 | 高 28 | 14 | 10,0 | 12/600 | `rgba(12,19,31,.56)` + 白 14% 边 |
| 登录指示条 | 高 32，最大 440 | 16 | 10,0 | 12/620；输入胶囊 11/600 | `rgba(12,19,31,.82)` + 白 16% 边；绿/琥珀/灰状态点 |
| 登录快捷 SAS 按钮 | 高 28 | 8 | 9,0 | 12/620 | 可用：白玻璃 `#F2FFFFFF`/Ink800；禁用：白 16%/白 45% + 锁 |
| 控制中心 SAS 菜单项 | 高 40 | 9 | 10,0,9,0 | 13/400；meta 11 Mono | 可用 Ink800/Ink700；禁用 `#9AA5AF` + 锁 + 原因 11 |
| 恢复成功胶囊 | 高 28 | 14 | 10,0 | 12/600 | `rgba(12,46,28,.82)` + 绿边 |

---

## 8. 实现对齐差异与待补 UI 适配

### 8.1 发现的实现对齐项（本设计不改 `src/`，请客户端开发处理）

| 编号 | 现象（代码事实） | 影响 | 建议动作 |
| --- | --- | --- | --- |
| A1 | `RemoteViewModel.CancelWaiting()`（L1694–1704）只处理 `Connecting / WaitingFirstFrame / TimedOut`，未包含 `WaitingForDesktop`；而 `FirstFrameWaitViewModel.CancelCommand` 在 `WaitingForDesktop` 时可执行 | 桌面等待面板的「断开」「重试连接」中，「断开」实际无响应（测试仅断言 `CanExecute`，未跑回调） | 将 `WaitingForDesktop` 加入 `CancelWaiting` 守卫；重试继续由 `RetryCommand` 走清理重建 |
| A2 | `Ctrl+Alt+Del` 菜单项 `Visibility` 绑定 `HasSasCapability`：无能力时直接隐藏 | 与“不可用时置灰并说明原因”的要求不符，用户不知道为什么没有入口 | 去掉 Visibility 隐藏；始终显示，用 `IsEnabled=CanSendSas` + 禁用原因文案（§4.4）；同步修复快捷键弹窗旧文案 |
| A3 | `CanSendSas` 未检查桌面是否 `active`/首帧是否就绪 | 切换/等待桌面期间仍可点击发送 SAS（服务端允许控制会话），但界面语义不一致 | UI 层增加 `IsDesktopActive && IsStreaming` 门控；或在控制中心显示 `桌面未就绪` 禁用原因 |
| A4 | 正在流媒体中收到 `switching`/`helper_unavailable` 时 `DesktopWaiting` 会把状态机从 `Streaming` 置为 `WaitingForDesktop`，覆盖层显示**456 全量白卡** | 助手崩溃时感知过重，像“重新连接/出错” | 增加 `HasStreamedOnce`；流媒体中进入等待态走轻量恢复层（§3.3/§5）；保留全量卡给首次连接/尚无桌面 |
| A5 | `SettingsViewModel` 无 Busy 方向属性；`AutoStartActionText` 未在 XAML 使用；`_autoStartError` 与 `DetailText` 拼接为多行文本 | 无法区分“安装中 UAC 等待”与“卸载中”；中间态缺少明确关闭入口；错误与客观明细混在一起 | 增加 §8.2 展示属性；用 `AutoStartActionText` 渲染中间态次级按钮；把 `AutoStartHasError` 用于结果条 |
| A6 | `SettingsViewModel` 未暴露“最近校验时间”，也没有在切回设置页/该 Tab 时自动重读 | “状态真实回读”可见性与新鲜度不足 | 增加 `AutoStartLastCheckedText`；设置页 `OnActivated`/Tab 切换时调用 `RefreshAutoStartAsync`（非轮询） |
| A7 | `host.json` 无自启开关；状态完全来自 SCM/管道（正确）；但 `AskHint` 常显，未与 `ConfirmBeforeControl` 联动 | 关闭自启时也常驻一条琥珀提示，略显噪声 | 可保持常显（与架构 7.2 一致）；建议后续按 `ConfirmBeforeControl`/实际准入策略决定是否显示，需产品确认 |
| A8 | 桌面等待面板 `DesktopWaitDetail` 只显示“桌面类型：…”或“连接保持中，等待被控端桌面可用” | 没有体现线路/已等待时间/自动重试，用户等待缺少上下文 | 复用 `FirstFrameWaitSnapshot` 的 `ConfirmedPath/CandidatePath/Elapsed` 生成明细（`DesktopWaitDetail` 扩展），不改变状态机 |
| A9 | **STANDBY 被回读成 `On`（缺陷审查 AUTO-03）**：`ServiceControlPipe` 的 `HelperState` 为 `standby` 时 `AutostartStatusReader`（L215–216、L246–260）未判为 `NeedsAttention`；设置卡片与 HostView 会把“服务 STANDBY（本地 Host 仍持锁）”显示为“已启用/在线” | 运行时开启自启后 GUI 不释放本地 Host 锁，服务 STANDBY；用户看到假“已启用”，实际被控端仍由旧本地 Host 服务或双模式切换异常 | 客户端按审查报告修复回读：`serviceState=STANDBY` / `helperState=standby/unknown` → `NeedsAttention`，卡片显示态 7 的 STANDBY 文案；安装成功/卸载成功时 HostViewModel 完成本地模式 ↔ ServiceBacked 交接。UI 不做“先假装启用再后台切换” |
| A10 | **桌面状态同步依赖 AUTO-01 修复**：`switching → active` 被合并或 `active→active` 的 `desktopKind/secureDesktop` 变化未下发时，UI 收不到新 `desktop_state`/`hello` | 锁屏/登录/UAC 切换后可能画面冻结或仍显示旧桌面标识（Winlogon 指示条不出现/不消失） | 本规范的覆盖层与登录指示条只消费协议 `desktop_state`/`hello`；请客户端按审查报告 AUTO-01 补齐完整状态差异协调与有序发送。UI 不从画面像素反推桌面类型 |
| A11 | **SendSAS 回执语义（缺陷审查 AUTO-21）**：服务以 `SendSAS` 无异常视为成功，未校验特权/active/系统策略 | 界面 Toast“已发送 Ctrl+Alt+Del”可能代表“服务调用已发出”，不代表安全桌面必然出现 | UI 文案保持“已发送”，不写“已锁定/已弹出安全桌面”；若服务未来返回更细错误码，直接显示 `error`；成功仅由 `input.sas.result.ok=true` 驱动 |

### 8.2 建议新增的只读 UI 适配属性（不改业务逻辑）

> 与 `UPDATE_DESIGN_SPEC.md` §4.3 同思路：只为 XAML 提供展示派生值，不新增状态、不改变命令语义。

**`SettingsViewModel`（`ViewModels/SettingsViewModel.cs`）**
```csharp
// 仅 UI 展示：由 ToggleAutoStartAsync 中已有的 shouldUninstall 记录
public bool IsAutoStartInstalling => _autoStartBusy && !_autoStartLastWasUninstall;
public bool IsAutoStartUninstalling => _autoStartBusy && _autoStartLastWasUninstall;
public string AutoStartBusyText => IsAutoStartUninstalling ? "正在关闭…" : "等待管理员授权…";
public bool AutoStartHasError => !string.IsNullOrEmpty(_autoStartError);
public string AutoStartErrorText => _autoStartError;
public string AutoStartLastCheckedText => $"最近校验 {_autoStartLastChecked:HH:mm:ss}"; // _autoStartLastChecked 在 ReadAsync 成功后赋值
// 可选：public string AutoStartStatusTitle => AutoStartState switch { On => "已启用 · 服务运行中", NeedsAttention => "服务需要关注", ... };
```
> 降级方案（若开发不愿加属性）：XAML 中 Busy 时统一显示“处理中…”，并依据 `AutoStartState` 判断：`On` → 关闭中，否则 → 开启中；`AutoStartErrorText` 可暂用 `AutoStartDetailText` 替代；`AutoStartLastCheckedText` 可暂不显示，保留“状态来源：SCM + 服务控制管道”。`design/xaml/AutostartSettingsCard.xaml` 已按 `AutoStartBusyText / AutoStartHasError / AutoStartErrorText / AutoStartLastCheckedText` 编写。

**`FirstFrameWaitViewModel`（`ViewModels/FirstFrameWaitViewModel.cs`）**
```csharp
public string DesktopWaitKind => _snapshot.DesktopState ?? "no_desktop"; // waiting_for_login / no_desktop / switching / helper_unavailable
public bool IsRecoveryOverlay => HasStreamedOnce && IsWaitingForDesktop; // 已出过画面后走轻量恢复层
public bool IsRecoveryDelayed => IsRecoveryOverlay &&
    ((_snapshot.DesktopRetryAfterMs ?? 0) >= 5000 || _snapshot.Elapsed >= TimeSpan.FromSeconds(8));
public string RecoveryTitleText => ...;    // 正在恢复被控端桌面… / 正在切换桌面… / 桌面已就绪，正在恢复画面…
public string RecoverySubtitleText => ...; // 按 reason 映射（见 §6.2）
```
> `HasStreamedOnce` 可在首次 `FirstFramePresented` 成功后置真（或 `_lastPublishedWaitState == Streaming` 曾到达）。`FullDesktopWaitTemplate` 依赖 `DesktopWaitKind`；若暂不添加，三个图标可固定显示旋转环或按 `DesktopWaitTitle` 触发器替代。

**`RemoteViewModel`（`ViewModels/RemoteViewModel.cs`）**
```csharp
public bool IsDesktopActive => _hostDesktopState?.IsActive == true;
public bool IsSecureDesktop => IsDesktopActive && _hostDesktopState?.SecureDesktop == true; // 或仅 secureDesktop 标志
public bool IsLoginDesktop => IsDesktopActive &&
    string.Equals(_hostDesktopState?.DesktopKind, "winlogon", StringComparison.OrdinalIgnoreCase);
public string SecureDesktopTitle => IsLoginDesktop ? "登录界面 · Winlogon" : "安全桌面";
public bool InputAvailable => _hostDesktopState?.InputAvailable != false; // 缺省不误报受限
public bool ClipboardAvailable => _hostDesktopState?.ClipboardAvailable != false;
public string LoginInputText => IsViewOnly ? "仅观看 · 输入受限" : IsInputPaused ? "已暂停输入" : !InputAvailable ? "输入受限" : "可输入";
public string LoginInputTooltip => ...; // 对应 §4.3 说明
public bool IsSasSending => _sasBusy;
public string SasDisabledReason => ...; // 优先级：未连接 > 发送中 > 仅观看 > 无能力(需开机自启服务/本地模式不支持) > 桌面未就绪
public string SasButtonTooltip => ...;   // 现有属性扩展：覆盖可用与全部禁用原因（见 §6.3）
public bool ShowRecoverySuccessChip => ...; // 从恢复模式进入 Streaming 后 1.8s 内为真
```
> 现有 `HasSasCapability`、`CanSendSas`、`SendSasCommand`、`IsViewOnly`、`IsInputPaused`、`IsChromeVisible` 直接复用。建议 `CanSendSas` 增加 `IsDesktopActive && IsStreaming` 门控（见 §8.1 A3）。

### 8.3 改动范围与影响

- **代码实现零改动**：本次只新增 `design/` 下规范、原型、样式、脚本与 XAML 资源片段；未修改 `src/`、`docs/`、`tests/`。
- **设计基线**：不新增全局 Token 颜色（复用 v1.0 色板与 v1.1 深玻璃数值）；新增资源前缀 `Auto.*` 与 `Remote.*` 仅在各自 XAML 字典内生效，不覆盖现有 Key；`autostart.css` 只新增 `.auto-*`、`.as-*`、`.login-*` 等类名。
- **对其他页面影响**：无。`autostart.html` / `remote-desktop.html` 复用现有 `tokens.css` / `app.css` / 图标与壁纸资源；`remote-desktop.html` 的登录场景为演示占位，不影响 `remote.html`。
- **后续接入顺序建议**：1) 补 `AutostartSettingsCard.xaml` 与 UI 适配属性 → 2) 修 `CancelWaiting` 与 SAS 改为置灰（A1/A2/A3）→ 3) 接入轻量恢复层与登录指示条（A4 + §4/§5）→ 4) 视觉验收（Windows 交互桌面，锁屏/登录界面/杀助手/UAC 取消/安装失败）。

---

## 9. 一致性与交付自检

### 9.1 与基线一致性对照

| 检查项 | 结论 |
| --- | --- |
| 配色全部来自 `tokens.css`/`Tokens.xaml`（外加 v1.1 深玻璃同值） | ✅ 无新品牌色/中性色；语义色仅使用既有绿/琥珀/红/蓝柔底 |
| 按钮状态机与基线一致（hover -1px / press .975 或 .96 / focus ring 3px 28% / disabled 灰） | ✅ 所有新按钮复用 `BtnSecondary`、`LinkButton`、`IconButton` 或基线参数 |
| 圆角体系：6/7/8/9/10/12/14/16/18/20/999 | ✅ 徽标 7、按钮 9、面板 10、卡片 14、恢复胶囊 18、全量卡 20 |
| 阴影：`Shadow.Card` / `Shadow.Pop` | ✅ 覆盖层卡片 Pop；恢复胶囊 Pop；指示条 Card |
| 动效：只动 transform/opacity；减少动效降级 | ✅ 旋转环/淡入/位移/抖动均可在 reduced-motion 下直接切终态 |
| 不伪造状态：开关回读、无桌面不黑屏/不假画面、SAS 不隐藏只置灰说明 | ✅ 规范硬约束 + 原型演示 |
| 可访问性：标题 live region、语义化按钮名称、键盘焦点不被覆盖层吞掉、对比度 | ✅ 文本/底色对比：Brand700 on Brand50 ≈ 5.96:1；WarnInk on WarnSoft ≈ 3.4:1（仅辅助说明；主标题用 Ink900/白字）；白字 on `#E60C1420` > 12:1 |
| 图标一致：1.7px 线性、24 视窗、圆角端点 | ✅ 复用 `Icon.Monitor/User/Lock/Keyboard/Shield/Power/Warn/Info/Refresh`；新增仅锁与安全桌面复用 `Icon.Lock/Shield` |

### 9.2 验收自检清单

**设置页自启卡片**
- [ ] 初始加载调用 `ReadAsync()`，`Unknown` 时开关禁用 + 显示原因 + 可刷新；未假设成功。
- [ ] 点击开启：UAC 等待期间开关保持关闭/禁用、徽标显示旋转环“等待管理员授权…”；取消后回读 Off + 结果条/Toast 警告；失败后回读真实状态 + 错误码，不出现假“已启用”。
- [ ] 成功开启：必须回读 `State=On` 才滑到开；徽标绿“已启用”；Toast 成功 3.2s；状态面板含 SCM RUNNING / LocalSystem / 助手状态。
- [ ] `NeedsAttention / Misconfigured / Starting` 开关为关且禁用，显示「关闭开机自启」次级按钮；不把已安装未运行显示成已启用。
- [ ] 点击关闭：卸载中开关保持开/禁用 + “正在关闭…”；取消后仍为开 + “已取消 UAC，服务仍处于启用状态”；成功后回读 Off 才滑回关。
- [ ] 状态来源行显示最近校验时间；刷新可重读；旋转环 900ms；错误条 300ms 抖动；reduced-motion 下无抖动/旋转。
- [ ] 旧版计划任务存在时显示态 2，开启可迁移删除并注册服务。

**远控等待 / 恢复覆盖层**
- [ ] 进入 `waiting_for_login / no_desktop / switching / helper_unavailable` 时不显示黑屏、旧帧或假画面；视频子窗口先隐藏再显示不透明覆盖层。
- [ ] 全量等待卡显示正确的标题/副标题/明细/自动恢复提示 + 断开/重试连接；不出现慢网/15s 超时面板；`等待用户登录 / 无可用桌面` 与 `正在切换桌面…` 标题符合测试契约。
- [ ] 已出画面后的 `switching / helper_unavailable` 走轻量恢复胶囊（不弹 456 白卡、不显示断线错误、不需用户操作）；>8s 或 `retryAfterMs>=5000` 出现延迟提示与重试/断开。
- [ ] 收到 `active` 后不切回首帧等待卡；首帧 Present 后 240ms 淡出，显示 1.8s `远控已恢复` 胶囊；不弹 Toast。
- [ ] 桌面等待面板「断开」可生效（修复 A1 后回归）。

**Winlogon / 登录界面 / Ctrl+Alt+Del**
- [ ] `desktopKind=winlogon` 且 active 时，顶部居中显示“登录界面 · Winlogon”指示条，不遮挡中央登录框；工具栏隐藏时指示条仍可见且上移，离开后淡出。
- [ ] 输入状态四态可区分：可输入（绿）/ 仅观看·输入受限（灰）/ 输入受限（琥珀）/ 已暂停输入（琥珀）；安全桌面剪贴板禁用并说明。
- [ ] 控制中心 `Ctrl+Alt+Del` 始终可见：可用/SendSAS；发送中旋转环；仅观看、无 `sas` 能力、桌面未就绪、未连接均置灰且右侧/ Tooltip 给出原因；旧 Host 不显示假成功。
- [ ] 点击可用 SAS：进入发送中 → 成功 Toast 2.2s / 失败错误 Toast 3.6s；快捷键弹窗旧“无法注入”文案已替换。

**助手恢复**
- [ ] 强杀助手：网络/ARQ 不掉线；恢复胶囊轻量展示；连续失败冷却期显示延迟提示；恢复后自动回到真实画面。
- [ ] 不弹窗、不抢焦点、不显示“断线/重新登录”、不刷屏 Toast。
- [ ] 可访问性：恢复胶囊标题 live region；断开/重试连接有明确 `AutomationProperties.Name`。

### 9.3 已知取舍

- **全量等待 vs 轻量恢复的判定依赖 `HasStreamedOnce`**：若开发暂不新增该属性，首版可让 `switching/helper_unavailable` 统一使用全量等待卡（功能正确但感知较重），后续再补轻量层；规范与原型按最终目标描述。
- **Ask 提示**：保持现有常显琥珀提示，不自动修改准入策略；是否改为仅 Ask 时显示需产品确认。
- **原型中的登录画面**：仅为演示被控端 Winlogon 真实帧的占位插画；产品实现必须以真实抓屏帧为准，禁止客户端伪造。
- **英文文案**：当前应用无本地化基础设施，英文列为参考不接线；引入 i18n 时按 §6 表格的 key 迁移。
