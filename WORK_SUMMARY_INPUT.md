# 输入注入端到端（信道 2）— 工作总结（2026-12-26）

## 1. 任务范围与完成情况

| 任务项 | 状态 | 产出/结果 |
|---|---|---|
| 控制端捕获与坐标映射 | 完成 | WPF `RemoteWindow` 原生视频子窗口 WndProc 捕获鼠标/键盘/滚轮，按客户区映射归一化坐标；多显示器虚拟桌面标志；VK+扫描码+扩展位；本地保留 Ctrl+Alt+F |
| 控制端闸门/焦点释放 | 完成 | `InputController`：控制/观看/暂停闸门、按下的键鼠跟踪、切仅观看/暂停/失焦/断开自动释放全部键鼠、快捷键开关 |
| 信道 2 | 完成 | `InputEvent` 20 字节协议与严格边界校验；`InputChannel` 接入 Mux/ARQ；`InputSender` 移动合并（约 8ms/125Hz）与顺序保证 |
| 被控端注入 | 完成 | `SendInputInjector`（仅交互桌面 Session，非 Session 0；权限/输入桌面校验；鼠标归一化/多屏、滚轮、X 键；键盘扫描码/虚拟键/扩展键）；`InputHostSession` 暂停/权限/限额/不记按键内容 |
| Host 宿主入口（最小） | 完成 | `P2PRemote.Client agent`（`--agent`/`--service` 等价）承载视频+输入注入，支持 `--no-video`/`--no-input`/`--direct-port`/`--once`；完整常驻 Host Agent 与多信道整合另派任务 |
| WPF 接线 | 完成 | 控制/观看切换、顶栏输入状态（控制中/仅观看/已暂停/未连接）、暂停/恢复控制按钮、外设菜单发送快捷键开关、快捷键说明弹窗 |
| 测试 | 完成 | SelfTest 新增 5 项（合并并行 LAN/显示控制后 26 项全过）；ProtocolIT cross-account 27/27 不退化；Windows 交互桌面 `input-selftest` 全 PASS；信道 2 端到端记事本/鼠标脚本 |
| 文档与推送 | 完成 | 更新 `README.md`、`PROTOCOL.md`；本总结；构建 0 警告并推送 main |

## 2. 仓库新增/修改文件

```text
src/P2PRemote.Session/Input/
├── InputEvent.cs             20 字节协议扩展：标志位、键值打包（低 16 扫描码/高 16 虚拟键）、严格校验/TryDeserialize
├── InputChannel.cs           信道 2 收发视图（定长 20B，非法消息 InvalidDataException）
├── InputSender.cs            非阻塞队列、移动合并限速、顺序刷出、背压丢弃计数
├── InputController.cs        控制/观看/暂停闸门、键鼠按下跟踪、自动释放、快捷键开关
├── InputKeyMap.cs            Win32 VK 常量与修饰键/扩展键判断
├── InputInjector.cs          IInputInjector 抽象
└── InputHostSession.cs       被控端接收/暂停/权限/速率限制/仅计数日志
src/P2PRemote.Media.Windows/
├── SendInputInjector.cs      Win32 SendInput 注入器（交互桌面校验、鼠标虚拟桌面、键盘扫描码/虚拟键）
└── InputInjectorSelfTest.cs  input-selftest：测试窗口回读验证键盘/修饰键/退格/点击/拖拽/滚轮
src/P2PRemote.Session/RemoteSessionHost.cs   可选挂载 InputHostSession（视频+输入）
src/P2PRemote.Client/Program.cs              input-selftest / input-host / input-client / agent（--agent/--service）命令
src/P2PRemote.App/ViewModels/RemoteViewModel.cs  输入控制器接线、闸门/暂停/状态/快捷键说明/外设开关
src/P2PRemote.App/Views/RemoteWindow.xaml(.cs)   顶栏状态/暂停按钮、快捷键说明弹窗、原生子窗口输入捕获与坐标映射
src/P2PRemote.App/App.xaml.cs                    冒烟测试覆盖新增输入命令
tests/P2PRemote.SelfTest/InputTests.cs           输入协议/信道/发送合并/闸门释放/主机会话 5 项测试
tests/P2PRemote.SelfTest/Program.cs              注册新增测试
PROTOCOL.md / README.md                          信道 2 协议、验证记录与限制说明
```

## 3. 协议与实现要点

- **消息格式（20 字节）**：`type(1) button(1) flags(1) reserved(1) x(i32) y(i32) wheel(i32) key(u32)`；`flags` bit0=ButtonDown、bit1=VirtualDesktop、bit2=ExtendedKey；`key` 低 16 扫描码、高 16 虚拟键码。
- **边界校验**：长度必须恰为 20；类型 1..5；按键 1..5；坐标 0..65535；滚轮非 0 且 ≤12000；键盘至少一个键码；未知标志拒绝。非法消息丢弃计数，不影响后续合法事件。
- **坐标映射**：控制端视频子窗口客户区 → [0,65535]；被控端以 `MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK` 注入，覆盖多显示器虚拟桌面；按钮/滚轮前确保光标移动到事件坐标。
- **键盘**：控制端从原生消息取 VK、扫描码与扩展位；被控端有扫描码用 `KEYEVENTF_SCANCODE`（扩展键带 `EXTENDEDKEY`），否则用虚拟键码；被控端当前输入法（IME）按物理键盘行为生效。
- **闸门与释放**：仅控制模式+已连接+未暂停发送；暂停/仅观看/失焦/断开自动发 KeyUp/MouseButton up 并清空按下集合；`AllowShortcuts=false` 时不转发 Ctrl/Alt/Win 组合，Shift 与普通字符仍可输入。
- **安全与隐私**：注入器仅在交互桌面 Session（非 Session 0，检查用户交互/窗口站可见/`OpenInputDesktop`）；Host 日志仅记状态与计数，不记录按键内容/坐标明细；测试程序默认只绑定 127.0.0.1，避免触发防火墙弹窗。

## 4. 验证结果（如实记录）

| 项目 | 环境 | 结果 |
|---|---|---|
| Linux 构建 | `dotnet build`（SelfTest/Client/App 分别 win-x64） | ✅ 0 警告 0 错误 |
| Windows 解决方案构建 | 8.163.29.60:22266（.NET SDK 10.0.403） | ✅ 0 警告 0 错误 |
| SelfTest | Linux + Windows Session 0 + Windows Session 1 | ✅ 合并后 26/26 PASS（含输入 5 项） |
| ProtocolIT | Linux + Windows `cross-account` | ✅ 27/27 PASS（`CROSS_ACCOUNT_RESULT PASS`） |
| WPF 冒烟 | Windows Session 1 `P2PRemote.App.exe --smoke-test` | ✅ `SMOKE PASS`（含暂停/快捷键说明命令） |
| 注入器短测（交互桌面） | Windows Session 1 `input-selftest` | ✅ `INPUT_SELFTEST PASS`：`p2p` 输入、Ctrl 组合键状态、Shift+P 大写、退格、点击/拖拽/滚轮；测试控件禁用 IME 验证字面输入 |
| 注入器拒绝（非交互） | Windows Session 0 `input-selftest` | ✅ `non-interactive-refused`（拒绝注入） |
| 信道 2 端到端文本 | Session 1 `input-host --port 47831` + `input-client --click --text "p2p remote input 2026"` | ✅ 控制端 posted/sent=45；主机 received=45 injected=45 ignored=0 malformed=0 errors=0；记事本 `notepad_test.txt` 文本变化（中文 IME 影响部分字母） |
| 信道 2 端到端鼠标 | Session 1 `input-host --port 47832` + `input-client --mouse` | ✅ 控制端 posted=45 sent=7（合并 38）；主机 received=7 injected=7 errors=0；光标与点击/拖拽/滚轮脚本执行完成 |

**清理**：临时计划任务已注销，`C:\tmp\p2p-input` 已删除，测试触发的防火墙 Block 规则（仅指向该临时路径）已移除；未重启，未改动 Auth/Relay/frp/看门狗/永久显示设置。

**未验证/受限（不写成通过）**：
- WPF 远控窗口键鼠捕获/坐标映射未做双机真实远控视觉验收（按收窄范围，完整常驻 Host Agent、多信道整合与双机端到端另行安排）；
- 被控端中文 IME 激活时字母进入输入法组合（与物理键盘一致）；测试控件禁用 IME 验证了字面字符；未做中文上屏专项验证；
- 键盘事件不传 Unicode，Ctrl+Alt+Del 无法注入，Alt+Tab/Win 等系统热键可能被本机拦截；`MouseModeIndex`（本地/远程/触控）仍为占位 TODO。
