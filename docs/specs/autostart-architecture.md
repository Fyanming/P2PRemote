# P2PRemote 客户端「开机自启」架构设计

- 状态：待评审（架构稿，不包含实现代码）
- 日期：2026-12-28
- 适用范围：Windows 客户端（`P2PRemote.App`、`P2PRemote.Session`、`P2PRemote.Media.Windows`、测试/部署脚本）
- 硬约束来源：用户 2026-12-28 补充路线（Session 0 SYSTEM 服务 + 控制令牌到控制台会话的 SYSTEM 助手）
- 关键结论：**采用单程序多角色的「Session 0 LocalSystem 服务 + 控制台会话 SYSTEM 桌面助手」拓扑；通过 SCM 注册为自动启动服务，不再用计划任务直接运行 Host；设置页仍以 UAC 提权完成安装/移除并回读 SCM 真实状态。**

---

## 0. 结论摘要

1. **拓扑**：`P2PRemote.App.exe` 仍是唯一发布产物，但增加两个内部角色：
   - `--service`：由 SCM 启动的 LocalSystem Windows 服务，位于 Session 0，负责 Punch 注册/心跳、LAN 发现/监听、Relay、ARQ 会话、鉴权与准入、文件传输/端口映射、会话监控、助手生命周期、`SendSAS`；
   - `--desktop-helper`：由服务复制自身 SYSTEM 令牌、设置 `TokenSessionId = WTSGetActiveConsoleSessionId()` 后，经 `CreateProcessAsUserW` 在控制台会话的 `WinSta0\Default` 启动；只负责桌面抓屏/编码、输入注入、剪贴板、显示控制。
   - 普通 GUI 进程（用户会话 WPF）负责控制端 UI、设置页、被控端设置展示；当服务接管 Host 时，**GUI 不再启动本地 HostAgent、不申请 UDP 47820/Punch 端点**，只作为控制端和状态/配置前端。
2. **为什么不是“计划任务直接拉起 Host”**：计划任务启动的用户态/非交互进程无法进入 `WinSta0\Default`，无法访问 Winlogon/UAC 安全桌面，也不能在无登录时提供可捕获桌面；计划任务双进程也无法以 LocalSystem 身份完成 `SetTokenInformation(TokenSessionId)` + `CreateProcessAsUserW` 与 `SendSAS`。服务 + 助手是唯一同时满足“开机无登录上线、锁屏/登录界面可抓、跨会话接管、SendSAS”的形态。
3. **网络栈**：Session 0 中运行 Punch UDP、LAN UDP 47820 广播/组播、Relay UDP 完全可行；服务持有唯一 `LocalDeviceEndpoint` 与唯一跨会话 Host 锁。助手不打开网络端口、不注册 Punch，因此不会双实例/重复监听。文件传输（信道 5）和端口映射（信道 7）留在服务侧，不依赖交互桌面；视频（1）、输入（2）、剪贴板（3）、显示控制（0 控制消息）经受限命名管道由助手提供。
4. **桌面跟随**：助手用专用抓屏线程 `OpenInputDesktop` + `SetThreadDesktop` 跟随当前输入桌面（`Default` ↔ `Winlogon`）；输入桌面变化或 DXGI 失效时释放/重建 DXGI Desktop Duplication 与编码器，失败自动回退 GDI（同一线程模型：`OpenInputDesktop` + `SetThreadDesktop` + `BitBlt`，逐帧释放 DC/Bitmap）；两者都不可用时进入 `no_desktop` 状态，**绝不在 Session 0 抓屏，绝不用黑屏/空白帧/旧桌面帧冒充**。
5. **会话切换**：服务监听 `SERVICE_CONTROL_SESSIONCHANGE`（并做 1–2 秒轮询兜底）；同一控制台会话内锁屏/解锁/切到 Winlogon 由助手跟随输入桌面（不重启助手）；控制台会话 ID 变化（快速用户切换/控制台切换）时，服务暂停媒体、释放输入、恢复临时显示、终止旧助手，复制 SYSTEM 令牌到新会话后重启助手；ARQ 网络会话保持，新助手接入后恢复视频/输入/剪贴板/显示。
6. **Ctrl+Alt+Del**：只由 Session 0 的 SYSTEM 服务调用 `sas.dll!SendSAS(FALSE)`，不经过助手和 `SendInput`；新增控制信道消息 `input.sas` / `input.sas.result`，旧 Host 会忽略，新控制端通过 `hello.capabilities` 中的 `sas` 决定是否展示按钮。
7. **协议状态**：新增控制信道能力协商 `client_hello` 与状态消息 `desktop_state`（`waiting_for_login` / `no_desktop` / `active` / `switching` / `helper_unavailable` 等），`hello` 仅在实际桌面可用时发送。新控制端在无桌面时显示“等待用户登录 / 无可用桌面”，保持连接并在助手就绪后自动切到真实画面；旧控制端（不发送 `client_hello`）在无桌面时收到既有 `error` 形态的非黑屏错误提示后断开，不显示黑屏。
8. **安装/状态**：设置页开关触发 UAC 提权 Broker（同一 exe 的 `--autostart-install` / `--autostart-uninstall`），Broker 用 SCM API（`CreateServiceW`/`ChangeServiceConfigW`/`ChangeServiceConfig2W`/`DeleteService`）安装/移除 LocalSystem 自动启动服务；UI 以 `QueryServiceStatusEx`/`QueryServiceConfigW` + 服务控制管道回读为唯一真相，UAC 取消或安装/启动失败时回到真实未启用状态并提示。旧的 `P2PRemote-HostAgent` AtLogOn 计划任务被迁移清理，不再作为运行时机制。
9. **自动更新现状**：当前仓库（v0.2.4）没有更新器，`SettingsViewModel.CheckUpdateAsync` 只是 TODO Toast；本稿给出后续更新器必须遵守的契约（版本目录原子切换、停服务/停助手、健康检查、失败回滚、服务与助手同版本）。**不修改 Auth/Punch/Relay 服务端协议。**

---

## 1. 现状核对（代码事实基线）

> 说明：仓库快照为 `7be215e chore(release): v0.2.4`；团队档案提到的 `design/AGENT_OPERATION_ARCH.md` 不在当前仓库快照中（根目录只有 `PROTOCOL.md`、`README.md`、`design/DESIGN_SPEC.md` 等），因此本稿按仓库实际代码与现行 `PROTOCOL.md` 校准，不引用不存在的文件。

### 1.1 当前实际形态（必须作为改造起点）

| 事项 | 当前实现 | 与本架构的差距/结论 |
|---|---|---|
| 单程序双角色 | `P2PRemote.App` 是 WinExe/WPF，同时是控制端与被控端；`HostViewModel` 内嵌 `HostAgent` | 保留；新增 `--service`/`--desktop-helper` 内部角色，服务运行时 GUI 不再内嵌 HostAgent |
| Host 网络栈 | `HostAgent` 在进程内启动 `LocalDeviceEndpoint`（单 UDP socket：Punch 注册/心跳、LAN、Relay）并 `AcceptOnEndpointAsync`；同一进程还创建抓屏/编码器 | 抽离桌面媒体提供者为 `IHostDesktopMediaProvider`，网络栈搬入服务，媒体能力由助手并经 IPC 提供 |
| 单实例锁 | `HostInstanceLock.cs` 用 `NamedMutexLock`（默认本地会话命名空间）保护 `host.json`；App 还有本地实例锁 | 必须增加**跨会话**互斥（`Global\` 或跨会话锁文件）并由服务持有；助手绝不申请 Host 锁 |
| 抓屏 | `DxgiDesktopCapture` 构造与抓取在调用线程；`DesktopCaptureFactory` 失败回退 `GdiDesktopCapture`；`DxgiDesktopCapture` 仅在 ACCESS_LOST 时重建，未绑定输入桌面；没有 `OpenInputDesktop/SetThreadDesktop` | 新增输入桌面跟踪与桌面亲和抓屏线程；`DxgiDesktopCapture` 的部分实现可复用，但必须在助手会话中绑定当前输入桌面 |
| 输入 | `SendInputInjector` 要求非 Session 0、`UserInteractive`、窗口站可见、`OpenInputDesktop`；`InputHostSession` 校验/限额 | 注入器移入助手；服务只校验后经 IPC 转发；需让注入线程跟随输入桌面并可释放按键 |
| 剪贴板 | `WindowsClipboardBridge` 用 WPF PNG 编解码 + 600ms 轮询，附着于 `ClipboardSession` | 桥移入助手；服务通过 IPC 代理剪贴板事件；避免助手依赖 WPF Dispatcher（建议 WIC 编解码） |
| 显示控制 | `WindowsDisplayController` 在进程内维护 `_originalMode`，会话结束恢复 | 移入助手；临时显示模式/关闭显示器需持久化恢复日志，防止助手崩溃后无法恢复 |
| 准入 | `HostAccessPolicy`：Off / Ask（10s 弹窗，否则拒绝）/ Allow；`HostAgent.ApproveAsync` 无回调即拒绝 | 服务模式下 Ask 需要交互确认面；无人登录/锁屏无法确认时显式拒绝并返回错误，不静默接受；Allow 才支持完全无人值守 |
| 无头入口 | `HostHeadlessRunner` 可 `host --headless`；注释写“计划任务/服务形态”，但实际仍不能抓 Session 0 桌面 | 复用其配置/日志/退出框架思路；Session 0 只跑网络服务，不实例化抓屏 |
| 旧自启脚本 | `scripts/windows/install-host-autostart.ps1` 注册 **AtLogOn、Interactive、Limited** 的 `P2PRemote-HostAgent` 计划任务，注释明确因 DXGI 才用交互会话 | 与新硬约束冲突：该任务不满足开机无登录上线、锁屏/登录界面与提权助手；新功能启用时必须移除/替代它 |
| 自动更新 | `SettingsViewModel.CheckUpdateAsync` 仅延时后 Toast “更新服务尚未接入（TODO）”；无更新器/下载器/回滚代码 | 不与不存在的机制耦合；在第 11 节定义更新契约 |
| 协议 | `PROTOCOL.md`：信道 0 Control JSON、1 Video、2 Input、3 Clipboard、4 Terminal 预留、5 File、6 Audio 保留、7 PortMapping；`ControlMessageTypes` 只有 hello/start_video/request_keyframe/bye/error/input/display.request/display.result | 仅扩展控制信道 JSON（向后兼容）；不新增 mux 信道，不改服务端 |
| 服务端 | Auth HTTP JSON（scrypt、token、票据）、Punch UDP JSON、Relay UDP 0x01/0x02/0x03；Session 0 纯 UDP/TCP 网络可达 | 无需服务端配合；断言 Session 0 网络栈可行，详见第 7 节 |

### 1.2 已确认约束（不偏离）

- 用户已确认的功能范围：免密同账号、设备码+密码跨账号、4K60、虚拟屏、关闭被控显示器但远控画面不变、分辨率/缩放、远程控制/观看/命令行/文件传输。
- 新硬约束：Session 0 SYSTEM 服务负责网络/授权/会话监控；服务复制 SYSTEM 令牌并 `SetTokenInformation(TokenSessionId)` 到活动控制台会话，再 `CreateProcessAsUserW` 在 `WinSta0\Default` 启动 SYSTEM 助手；助手做 DXGI + `OpenInputDesktop` 跟随与 GDI 回退；服务在会话切换时重启助手；`SendSAS(FALSE)` 由服务实现；只走本地受限 IPC + 既有协议，不存明文密码；助手异常可自动重启；覆盖锁屏/登录界面、用户切换、助手崩溃、关闭自启后不启动等测试。
- 非目标（本稿不扩大）：不修改 Auth/Punch/Relay 服务端；不实现信道 4 终端；不实现 IddCx 虚拟屏驱动；不实现自动更新器本体；不改变既有文件/剪贴板/端口映射/输入协议语义。

---

## 2. 架构位置与职责边界

### 2.1 进程/服务拓扑

```text
+-------------------------------- SCM (Windows Service Control Manager) --------------------------------+
|  Service: P2PRemoteAutostart                                                                      |
|  StartType = Auto, Account = LocalSystem, Session = 0, no interactive desktop/window              |
+-----------------------------------------------|----------------------------------------------------+
                                                | SCM 启动
+-----------------------------------------------v----------------------------------------------------+
| P2PRemote.App.exe --service --config <host.json> --owner-sid <SID> --instance <hash>              |
|  [Session 0, LocalSystem]                                                                          |
|                                                                                                    |
|  AutostartServiceHost                                                                             |
|   ├─ CrossSessionHostLock (Global\ / 跨会话锁)  ── 防止与旧 GUI Host/旧任务双实例                  |
|   ├─ HostConfigStore + 配置热更新（FileSystemWatcher/轮询，debounce）                              |
|   ├─ HostAgent (网络核心：Punch 注册/心跳、LAN 发现/监听、Relay、ARQ Accept、准入)                 |
|   │    ├─ 唯一 LocalDeviceEndpoint（UDP socket，UDP 47820 / Punch / Relay）                        |
|   │    └─ SessionOrchestrator（单活动会话；策略/准入；SessionRunner）                              |
|   │         ├─ 信道 0 Control：控制状态、hello/desktop_state/display/sas                           |
|   │         ├─ 信道 1 Video：转发助手编码帧                                                        |
|   │         ├─ 信道 2 Input：InputHostSession 校验/限额 → IPC input_event                          |
|   │         ├─ 信道 3 Clipboard：ClipboardSession ↔ IPC clipboard 代理                              |
|   │         ├─ 信道 5 FileTransfer：服务本地执行（无需桌面）                                       |
|   │         └─ 信道 7 PortMapping：服务本地执行（无需桌面）                                        |
|   ├─ SessionMonitor (SERVICE_CONTROL_SESSIONCHANGE + WTSGetActiveConsoleSessionId 轮询)           |
|   ├─ HelperSupervisor / HelperProcessLauncher (令牌复制、TokenSessionId、CreateProcessAsUserW)     |
|   ├─ SendSasNative (sas.dll!SendSAS(false))                                                        |
|   ├─ NamedPipe Server: \\.\pipe\P2PRemote.Helper.<instance>.<generation>  [DACL: SYSTEM only]      |
|   └─ NamedPipe Server: \\.\pipe\P2PRemote.ServiceControl.<instance>       [DACL: SYSTEM/Admin/Owner]|
+-----------------------------------------------|----------------------------------------------------+
                                                | 本地受限 IPC（无明文密码/设备密钥）
+-----------------------------------------------v----------------------------------------------------+
| P2PRemote.App.exe --desktop-helper --pipe <name> --generation <N> --session <id> --service-pid <pid>|
|  [控制台会话 N，SYSTEM 令牌，窗口站 WinSta0，桌面 WinSta0\Default]                                 |
|                                                                                                    |
|  HelperDesktopHost (无可视 UI，无网络 socket，不读 host.json)                                      |
|   ├─ PipeClient + 心跳/断线自退出                                                                   |
|   ├─ InputDesktopTracker (OpenInputDesktop → 输入桌面名 Default/Winlogon/...)                      |
|   ├─ 桌面亲和抓屏线程 (SetThreadDesktop → DXGI Desktop Duplication 优先 / GDI 回退)               |
|   ├─ MFT H.264 硬件编码优先/软编回退（复用现有视频管线）                                           |
|   ├─ 桌面亲和输入线程 (SendInputInjector + 按键释放；不处理 SAS)                                    |
|   ├─ 剪贴板桥 (按当前输入桌面；仅内存；WIC 或受控 STA)                                               |
|   └─ WindowsDisplayController (临时分辨率/显示器开关/虚拟屏检测；恢复日志)                         |
+----------------------------------------------------------------------------------------------------+

+-------------------------------- 普通用户会话（交互） ------------------------------------------------+
| P2PRemote.App.exe  (WPF GUI，控制端 + 设置页 + 本机被控信息)                                       |
|   ├─ 控制端：连接/解码/渲染/输入/文件/剪贴板/端口映射（既有功能）                                  |
|   ├─ 设置页：开机自启开关 → UAC Broker；显示服务/助手真实状态                                      |
|   ├─ AutostartStatusReader：QueryServiceStatusEx/QueryServiceConfigW + ServiceControl pipe          |
|   ├─ ServiceControlClient：读取运行状态、通知配置变更；不接收密码/密钥                              |
|   └─ 仅当服务未安装/未启用时，保留现有“单进程双角色”本地 Host 作为兼容回退                          |
+----------------------------------------------------------------------------------------------------+
```

### 2.2 角色职责矩阵

| 职责 | Session 0 服务（`--service`） | 控制台会话助手（`--desktop-helper`） | 用户态 GUI（默认） | 旧单进程 Host（回退） |
|---|---|---|---|---|
| Punch 注册/心跳、LAN 发现/监听、Relay、ARQ | **唯一负责** | 不接触网络 | 服务接管时不启动；未安装服务时回退负责 | 仅服务未安装时负责 |
| 登录/设备鉴权、票据、同账号/跨账号准入 | **负责** | 不读取设备密钥/票据/密码 | 仅控制端发起连接 | 负责 |
| 会话准入 Ask 弹窗 | 服务无交互桌面，不能直接弹 UAC/窗口；转交交互确认通道或无人时显式拒绝 | 可做最小确认面（见待确认项）或回传服务拒绝 | 可作为确认 UI | 负责 |
| 视频抓屏、编码（DXGI → GDI 回退） | 不抓屏、不编码 | **负责** | 不作为被控端抓屏 | 仅交互会话本地模式 |
| 输入注入、按键释放 | 校验/限额/转发；`SendSAS` | **负责**（当前输入桌面线程） | 仅控制端发送 | 负责 |
| 剪贴板桥 | ClipboardSession 协议与策略；IPC 代理 | **负责**（当前输入桌面） | 控制端本地剪贴板桥 | 负责 |
| 显示控制（分辨率/缩放/关闭显示器/虚拟屏） | 协议请求路由、会话恢复入口 | **负责**（实际调用 Win32/显示 API） | 控制端 UI | 负责 |
| 文件传输（信道 5）、端口映射（信道 7） | **负责**（无桌面依赖；权限按原策略） | 不参与 | 控制端 UI | 负责 |
| 会话切换监控、助手启动/重启/回收 | **负责** | 跟随输入桌面；退出时清理 | 无 | 无 |
| Ctrl+Alt+Del | **负责**（`SendSAS(FALSE)`） | 不实现 SAS | 控制端发 `input.sas` | 旧版不支持 |
| 开机自启注册/移除/状态回读 | 服务自身由 SCM 管理 | 无 | **发起 UAC Broker + 回读** | 无 |
| 自动更新 | 被更新器停止/替换/健康检查/回滚的对象 | 随服务同版本启动，被服务管理 | 更新 UI/触发提权更新 | 随用户程序更新 |

### 2.3 选型对比与理由

| 方案 | 结论 | 理由 |
|---|---|---|
| A. 计划任务 AtStartup 直接运行完整 Host（Session 0） | **不采用** | Session 0 无 DXGI/交互桌面；无法访问 Winlogon/UAC 安全桌面；用户态令牌无法切到控制台会话桌面；`SendInput`/`SendSAS` 受限；无法满足锁屏/登录界面可看 |
| B. 计划任务 AtStartup 运行交互用户 Host（AtLogOn Interactive） | **不采用（旧脚本模式）** | 必须用户登录后才上线；无法在登录界面/锁屏提供桌面；不支持快速用户切换下的统一控制台会话；AtLogOn 任务不满足“无人登录也要上线” |
| C. 任务内双进程（计划任务拉起 Broker + 子进程） | **不采用** | 计划任务无法以 SYSTEM 服务身份稳定调用 `SendSAS`，令牌/会话切换与 SCM 恢复、失败重启、最小权限边界不如服务清晰；更新/单实例仍要额外治理 |
| D. **SCM LocalSystem 服务（Session 0） + 按控制台会话派生的 SYSTEM 助手** | **采用** | 符合硬约束；服务拥有唯一网络栈与授权；助手进入控制台会话 `WinSta0\Default` 抓屏/注入并跟随输入桌面；服务监听会话变化并重启助手；`SendSAS` 合法；天然覆盖开机无登录、锁屏/登录界面、快速用户切换、助手崩溃重启 |
| E. 服务只做网络/授权，完整 HostSessionRunner 全在助手 | 不采用 | 助手退出/切换会带走 ARQ 会话；网络栈与设备端点会在会话切换时重建，违背“网络不断、只换桌面”的目标；且助手需接触网络与配置 |
| F. 服务运行完整会话，助手仅发送原始 BGRA 帧 | 不采用 | 4K60 原始帧约 2 GB/s，跨 IPC 不可行；必须在助手中完成抓屏+硬编/软编后再送压缩帧 |

**因此本架构的边界是：网络/授权/会话生命周期/文件/端口映射在服务；桌面像素与桌面输入在助手；压缩后的视频帧经受限 IPC 上行，输入/显示/剪贴板下行。**

---

## 3. 关键时序

### 3.1 开机与无人登录上线

```text
Boot
 │
 ▼
SCM 启动 LocalSystem 服务 (Session 0)
 │
 ├─ ServiceHostRuntime 初始化
 │    ├─ 获取跨会话 Host 锁（失败：检测旧 GUI Host/旧任务占用，进入 standby，重试；绝不抢占）
 │    ├─ 读取 host.json（绝对路径由安装时传入；服务以 LocalSystem 访问该用户配置文件）
 │    ├─ 启动 HostAgent 网络循环：
 │    │    ├─ 校验设备凭证（Auth /api/device/verify，允许失败后使用缓存账号信息）
 │    │    ├─ 获取唯一 LocalDeviceEndpoint：UDP socket + Punch 注册/心跳 + LAN(Punch/WAN) + Relay
 │    │    └─ AcceptOnEndpointAsync 等待控制端（LAN Direct > WAN Direct > Relay）
 │    └─ SessionMonitor 开始监听 SERVICE_CONTROL_SESSIONCHANGE + 轮询 WTSGetActiveConsoleSessionId
 │
 ├─ 此时无人登录：网络已上线，控制端可见设备在线并可建立 ARQ
 │    └─ 无助手/无桌面时：会话仅完成鉴权/准入与信道 0 状态交互
 │         └─ 新控制端收到 desktop_state = waiting_for_login/no_desktop
 │         └─ 旧控制端收到 error(code=desktop_unavailable)
 │
 ├─ 控制台会话出现（Winlogon/登录界面 或 已登录桌面）且 WTSGetActiveConsoleSessionId() 有效（=N）
 │    └─ HelperSupervisor.EnsureStarted(session=N)
 │         ├─ 复制服务自身 SYSTEM 令牌 → 改 TokenSessionId=N → CreateProcessAsUserW(WinSta0\Default)
 │         ├─ 助手连接 \\.\pipe\P2PRemote.Helper.<instance>.<generation>
 │         ├─ 握手（协议版本/会话号/世代/版本） + 校验客户端 PID/令牌为 SYSTEM
 │         └─ 助手启动 InputDesktopTracker + 抓屏线程（DXGI 优先；失败 GDI）
 │              ├─ 成功：发送 desktop_state=active + 视频就绪信息
 │              │        └─ 服务向已连接控制端发送 hello/desktop_state=active → 开始视频
 │              └─ 失败：desktop_state=no_desktop（原因），按退避重试；不发送伪造画面
 │
 └─ 用户登录（同一控制台会话内 Winlogon → Default）：
     服务不重启网络、不重启会话；助手 OpenInputDesktop 跟随输入桌面变化，
     释放旧 duplication/DC，重建抓屏并重新关键帧；控制端画面自动从登录界面切到用户桌面。
```

### 3.2 令牌复制与助手启动序列（硬约束核心）

服务端 `HelperProcessLauncher` 按以下顺序执行（全部在 `LocalSystem` 服务内）：

1. 取目标会话：`uint sid = WTSGetActiveConsoleSessionId();` 若 `sid == 0xFFFFFFFF` 或 `sid == 0`，不启动助手，状态记为 `waiting_for_login`（原因 `no_active_console_session`），稍后重试。
2. 启用服务令牌特权（若尚未启用）：
   - `SeTcbPrivilege`（`SetTokenInformation(TokenSessionId)` 所需）；
   - `SeAssignPrimaryTokenPrivilege`、`SeIncreaseQuotaPrivilege`（`CreateProcessAsUserW` 所需）；
   - 通过 `OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY)` + `AdjustTokenPrivileges` 启用并检查 `ERROR_NOT_ALL_ASSIGNED`。
3. 复制主令牌：
   ```csharp
   OpenProcessToken(GetCurrentProcess(),
       TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_SESSIONID,
       out IntPtr selfToken);
   DuplicateTokenEx(selfToken, MAXIMUM_ALLOWED, IntPtr.Zero,
       SecurityImpersonation, TokenPrimary, out IntPtr sessionToken);
   ```
4. 改会话 ID：`SetTokenInformation(sessionToken, TokenSessionId /* 12 */, ref sid, sizeof(uint))`；失败时记录 Win32 错误并进入退避重试（不要在不改会话 ID 的情况下“凑合”在 Session 0 启动；Session 0 助手会拒绝运行）。
5. 构造命令行：`"<安装目录>\P2PRemote.App.exe" --desktop-helper --pipe "<pipeName>" --generation <N> --session <sid> --service-pid <pid>`；`--pipe` 使用带随机实例/世代的管道名，避免旧助手串线。
6. 启动：
   ```csharp
   STARTUPINFOW si = new() { cb = sizeof(STARTUPINFOW) };
   si.lpDesktop = "WinSta0\\Default";
   CreateProcessAsUserW(sessionToken, exePath, commandLine,
       IntPtr.Zero, IntPtr.Zero, false,
       CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW,
       environmentBlock /* 可继承服务环境；路径均显式传入 */,
       workingDirectory, ref si, out PROCESS_INFORMATION pi);
   ```
   - 不传 `CREATE_NEW_CONSOLE`；不使用 `ShellExecute`；不弹出 UAC（已是 SYSTEM 服务）。
   - 成功后 CloseHandle 令牌/线程句柄；保留进程句柄用于等待退出。
7. **Job Object 兜底**：创建带 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 的 Job，`AssignProcessToJobObject` 把助手放入；服务退出/崩溃时句柄关闭，旧助手被内核终止，避免遗留 SYSTEM 助手。若服务本身在受限 Job 中导致 Assign 失败，记录并依赖“助手检测服务管道断开即退出”作为第二重保险。
8. 验证：`Process.GetProcessById(pi.dwProcessId).SessionId == sid` 且令牌用户为 `NT AUTHORITY\SYSTEM`；失败则终止并重试。
9. 启动后：助手主动连接服务管道；服务用 `GetNamedPipeClientProcessId` 核对 PID，并用 `OpenProcessToken`/`GetTokenInformation(TokenUser)` 核对 SID 为 SYSTEM、`Process.SessionId` 为目标会话；握手成功后记录 `helperGeneration` 并启用媒体能力。
10. 服务收到助手退出/管道断开/心跳超时：进入第 8 节重启策略。

> 权限边界：助手是“在同一用户会话的 SYSTEM 令牌”，能访问 Winlogon/UAC 安全桌面，因此其职责被限制为桌面像素/输入/剪贴板/显示，**不携带设备密钥、账号 token、连接密码、票据，也不开放任何网络端口**。

### 3.3 会话切换时序（服务监听 + 轮询兜底）

**事件分类与动作：**

| 事件/状态 | 同一控制台会话？ | 服务动作 | 助手动作 |
|---|---|---|---|
| `WTS_SESSION_LOCK` / `WTS_SESSION_UNLOCK` | 是 | 记录状态；向助手发送 `desktop.refresh`（可选）；不重启助手 | 检测输入桌面 `Default` ↔ `Winlogon` 并重建抓屏；刷新关键帧 |
| `WTS_SESSION_LOGON` / `WTS_SESSION_LOGOFF` | 是（登录/注销发生在同一会话） | 记录；不重启助手（登录界面→用户桌面由输入桌面跟随处理） | 同左：跟随 `Winlogon` → `Default`（或反向），重建抓屏 |
| `WTS_CONSOLE_CONNECT` / `WTS_CONSOLE_DISCONNECT` | 可能变化 | debounce 后重查 `WTSGetActiveConsoleSessionId()`；若无有效控制台会话 → 停止助手，状态 `waiting_for_login`；若换了会话 → 重启助手 | 旧助手退出；新会话助手启动 |
| `WTS_REMOTE_CONNECT` / `WTS_REMOTE_DISCONNECT` | 可能变化 | 仅当活动控制台会话 ID 变化时按上一条处理 | 同上 |
| 轮询（1–2s）发现 `WTSGetActiveConsoleSessionId()` 与当前助手会话不一致 | 否 | 触发重启（覆盖事件丢失/服务启动时已有会话） | 同上 |
| 当前助手进程退出（非服务主动停止） | — | 标记 `helper_unavailable`，按退避重启助手（网络/ARQ 不断） | — |
| `WTS_SESSION_CREATE` / `WTS_SESSION_TERMINATE`（非控制台） | 无关 | 忽略（不切换助手） | — |

**控制台会话切换详细时序（例如 Session 1 → Session 2 快速用户切换）：**

```text
ServiceMonitor 检测到 activeConsoleSession 1 → 2（OnSessionChange 或轮询）
 │
 1. 置 switching 状态；向当前会话 runner 发布 desktop_state=switching(reason=session_changed)
 │    ├─ 新控制端：暂停输入、释放已按下的键鼠、停止接收旧帧、显示“正在切换桌面…”
 │    └─ 旧控制端：尽力而为；后续若无法解码则保持/降级，不崩溃；必要时上层重连
 2. 串行化（SessionLifecycleGate），防重入；记录 generation=N
 3. 通过管道发 shutdown（2s 超时）；发送 display.restore（若临时模式/关屏已应用）；释放输入
 4. 等待助手退出；超时后 TerminateProcess；Job 关闭确保旧 SYSTEM 助手不残留
 5. 关闭并删除旧 generation 的管道实例；清理旧会话资源
 6. 重新读取 WTSGetActiveConsoleSessionId()：
 │    ├─ 0xFFFFFFFF/0：保持网络在线，状态 waiting_for_login/no_active_console_session，不启动助手
 │    └─ 有效新会话 N：复制 SYSTEM 令牌 → TokenSessionId=N → CreateProcessAsUserW 启动新助手
 7. generation=N+1；新助手连接新管道；握手/校验通过
 8. 助手初始化输入桌面抓屏（DXGI→GDI）→ 发送 desktop_state=active + 视频元数据
 9. 服务更新当前会话的媒体源；向控制端发送 hello（新世代）+ desktop_state=active
    重新开始关键帧/视频；恢复输入/剪贴板/显示可用性
```

- 网络层（Punch/心跳/LAN/Relay/ARQ）在步骤 1–9 期间**不释放、不重绑、不重新注册**。
- 助手世代号（generation）写入每个 IPC 消息头和 `desktop_state`/`hello`；旧世代消息一律丢弃。
- 会话切换时如果控制端仍在观看，新桌面画面使用新的关键帧；解码器重建/重置（详见 9.3）。

### 3.4 关闭自启 / 停止服务

1. UI 开关关闭 → UAC Broker（`--autostart-uninstall`）→ SCM `ControlService(SERVICE_CONTROL_STOP)`。
2. 服务 `OnStop`：停止接受新会话 → 断开当前会话并发送 `bye`/`error`（策略允许优雅关闭）→ 通知助手 `shutdown`、恢复显示、释放输入 → 退出进程并释放 `LocalDeviceEndpoint`（发送 Punch unregister、停止心跳）→ 释放跨会话锁。
3. 服务进入 `STOPPED` 后 `DeleteService`；删除/清理旧版计划任务 `P2PRemote-HostAgent`；可选清理 `%ProgramData%\P2PRemote\` 下服务状态/日志/显示恢复日志（保留用户 `host.json`/`settings.json` 除非“卸载”动作明确要求删除）。
4. UI 回读 SCM：若服务不存在/停止且无旧任务，开关为关闭；若停止超时/删除失败，保持真实“服务仍在”的状态并提示错误，不把开关置为关闭。
5. 关闭后重启：SCM 不再启动服务，无助手进程，无 UDP 47820 监听，Punch 不再续命（服务端 30s 心跳超时离线）。

---

## 4. 桌面捕获、桌面跟随与输入

### 4.1 原则

- **只在助手进程、只在控制台会话抓屏**；Session 0 服务不加载 DXGI/GDI 抓屏路径，不生成任何像素。
- 助手始终以**当前输入桌面**为抓屏目标，而不是固定 `Default` 桌面；这样锁屏/登录界面（`Winlogon`）、用户桌面（`Default`）以及 UAC 安全桌面都能真实呈现。
- 任何暂时不可用状态（无控制台会话、助手未就绪、抓屏失败、切换中）都不输出黑帧/空白帧/旧桌面帧，统一由协议 `desktop_state` 表达，控制端显示“等待用户登录 / 无可用桌面”或“正在切换桌面…”。
- 允许重复上一帧的前提是：**同一桌面世代内、已成功抓到过至少一帧**；输入桌面切换、DXGI 重建、助手重启必须清空 `hasLastFrame`，防止把解锁后的桌面帧继续显示在锁屏上（反之亦然）。

### 4.2 输入桌面跟踪（`InputDesktopTracker`）

- 在助手内使用独立监控循环（建议 150–250ms 间隔）：
  ```text
  hDesk = OpenInputDesktop(0, FALSE, DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS)
  if hDesk == NULL: 报告 desktop_unavailable / access_denied，退避重试
  GetUserObjectInformationW(hDesk, UOI_NAME, name) → "Default" / "Winlogon" / 其他
  与当前世代桌面比较（句柄/名称/桌面对象变更）
  ```
- 发现名称变化或句柄失效：触发 `DesktopChanged`，进入 4.3 重建流程。
- 句柄生命周期：仅保留当前世代句柄；重建前先停止旧抓屏线程并释放旧句柄；任何 `OpenInputDesktop` 失败分支立即 `CloseDesktop`，防止句柄泄漏。
- `WinSta0` 访问要求：助手由服务在 `WinSta0\Default` 启动，令牌为 SYSTEM；`OpenInputDesktop` 需要 SYSTEM 权限才能打开 `Winlogon` 桌面。禁止在服务 Session 0 调用任何桌面 API 抓屏。

### 4.3 抓屏线程模型与 DXGI/GDI 回退

**线程亲和性**：`SetThreadDesktop` 只能用于没有创建窗口/钩子的线程。因此助手为每一代桌面创建**专用抓屏工作线程**：

1. 工作线程入口先 `OpenInputDesktop`（或接收 tracker 提供的句柄）并 `SetThreadDesktop(hDesk)`；该线程不创建任何 HWND/消息循环。
2. 在该线程上创建 DXGI Desktop Duplication（`DxgiDesktopCapture` 复用/改造：`D3D11Device` + `IDXGIOutputDuplication` + 纹理）；
3. 若 DXGI 创建失败/无输出/访问被拒：释放所有 DXGI/D3D 资源，回退 GDI（同一线程已绑定输入桌面）：
   - `GetDC(NULL)` + `CreateCompatibleDC`/`CreateCompatibleBitmap` + `BitBlt(SRCCOPY | CAPTUREBLT)` + `GetDIBits`；
   - 每一帧/每次异常路径在 `finally` 中 `SelectObject` 还原、`DeleteObject(bitmap)`、`DeleteDC`、`ReleaseDC`；重建/退出时关闭桌面句柄；
4. 抓屏得到的 BGRA 帧交给现有 MFT 编码器（硬件优先、软编回退，沿用 `MftH264Encoder` 及 `MF_MT_FRAME_SIZE` 等既有踩坑约定）；
5. 编码后的 `EncodedVideoFrame` 通过 IPC `video_frame` 上行；不把原始帧跨进程传输。

**桌面切换/失效重建触发条件：**

| 触发 | 处理 |
|---|---|
| `InputDesktopTracker` 检测到输入桌面名称/句柄变化（Default ↔ Winlogon/UAC） | 停止当前抓屏线程并等待退出（建议 2s 上限）；释放 duplication/纹理/D3D 资源；关闭旧桌面句柄；清空上一帧与编码器状态；以新桌面重建线程；DXGI 优先，失败 GDI |
| `AcquireNextFrame` 返回 `DXGI_ERROR_ACCESS_LOST`（0x887A0026） | 释放 duplication（保留同一线程/桌面句柄），重建 duplication；若连续失败（如 2 次）回退 GDI 或按 tracker 检查桌面是否已切换 |
| `DXGI_ERROR_SESSION_DISCONNECTED` / 会话断开 / 无输出 | 关闭当前捕获，状态 `no_desktop`/`switching`，等待会话有效后重建 |
| 显示器关闭/分辨率变化（现有 ACCESS_LOST 逻辑） | 同世代重建 duplication；清空旧帧；重建编码器并请求关键帧；分辨率变化沿用 `EncoderFactory` |
| 助手启动/重启 | 全新线程、全新世代，`hasLastFrame=false` |

**DXGI 抓屏细节（复用现有 `DxgiDesktopCapture` 并改造）：**

- `DxgiOutputEnumerator.EnumerateAll()` + 选主输出/多显卡/虚拟显示输出逻辑保留；
- 与桌面绑定：DXGI 枚举/`DuplicateOutput` 放在已 `SetThreadDesktop` 的抓屏线程；桌面切换后不假设旧 `IDXGIOutputDuplication` 仍有效；
- `RepeatLastFrameOnTimeout` 只允许在同一桌面世代且 `hasLastFrame==true` 时输出上一帧；桌面世代切换、切到 Winlogon/UAC、重建开始时强制 `hasLastFrame=false`；
- 暴露诊断计数：`RebuildCount`、`DesktopGeneration`、`DesktopName`、`CaptureSource`（`dxgi`/`gdi`）、`LastFallbackReason`，写入助手状态与日志（不含屏幕内容）。

**GDI 回退策略：**

- 仅作为同一输入桌面上的备选源，不用于 Session 0；
- 必须与 `InputDesktopTracker` 的句柄同线程绑定（`SetThreadDesktop`），不能简单在任意线程调用 `GetDC(NULL)`；
- 每帧分配/释放 GDI 对象的路径要确保 `try/finally`，避免长时间锁屏/切换造成 GDI 句柄耗尽；
- 若 `BitBlt` 成功即发送真实像素（即使画面是纯色也可能是用户真实桌面；不以“像素全黑”武断判定为假画面）；
- 若 `OpenInputDesktop`/`SetThreadDesktop`/`BitBlt`/`GetDIBits` 任一步失败：报告 `no_desktop`/`capture_failed` 的具体 Win32 错误码，按 500ms→1s→2s 退避重试；期间**没有帧**。

### 4.4 输入注入

- 服务侧保留 `InputHostSession` 的既有校验、权限开关、暂停、每秒事件上限和仅计数日志；其注入后端替换为 `IpcInputInjector`：
  - `TryInject(InputEvent)` 做本地入队（有界队列，连续 `MouseMove` 合并为最新；按键/按钮/滚轮不得乱序丢弃），通过 `input_event` 消息发给助手；
  - 队列背压丢弃最旧的非关键移动并计数；按键按下/抬起使用可靠有序队列，避免卡键；
  - 当助手不可用/切换桌面时，服务应发送 `input_release`（或在断线时由助手本地释放已按下键鼠），避免修饰键/鼠标键卡住。
- 助手的输入线程同样绑定当前输入桌面：
  - 新线程 `SetThreadDesktop` 后调用 `SendInputInjector`（扩展：可显式绑定/重绑输入桌面，不再只做启动时 `OpenInputDesktop` 检查；保持 Session 0 拒绝注入的防线）；
  - 桌面切换时先释放本地记录的所有按下键/按钮（`SendInput` KeyUp/MouseButton up），再随新桌面重建输入线程；
  - 若当前桌面为 Winlogon/UAC 安全桌面，使用 SYSTEM 助手身份注入真实键鼠事件以支持登录界面操作；**Ctrl+Alt+Del 不通过输入事件发送**（见第 5 节）。
- `AllowShortcuts`、控制/观看模式、暂停控制、焦点丢失释放等控制端逻辑不变。

### 4.5 剪贴板

- 服务侧 `ClipboardSession` 继续执行既有 Offer/Chunk/Ack/Complete/Cancel、去重、敏感内容与策略（同账号 Allow、跨账号 Ask 等）。
- 助手侧 `WindowsClipboardBridge` 移入当前输入桌面工作线程/专用 STA 线程：
  - 轮询本机剪贴板变化 → IPC `clipboard_offer`（文本/PNG 仅内存，遵循现有 1MiB/8MiB/像素限制）；
  - 收到 `clipboard_apply` → 写入当前输入桌面剪贴板并抑制一次回环；
  - 锁屏/Winlogon/UAC 安全桌面切换时先 detach 再 attach 到新桌面；安全桌面剪贴板与用户桌面剪贴板天然隔离，若读取失败按无内容处理，不伪造、不落盘、不记录内容；
  - PNG 编解码不要依赖 WPF UI 线程：新增/改造为 WIC 编解码实现（或助手专用 STA 线程运行现有逻辑并明确无 Dispatcher 依赖），保证 SYSTEM 助手无 WPF Application 也能工作。
- 助手中断/切换时：服务侧暂停剪贴板桥，待 `desktop_state=active` 后重新 attach；控制端 UI 按现有状态展示，不显示伪造成功。

### 4.6 显示控制

- 服务侧 `ControlMessageTypes.DisplayRequest` 处理改为路由到 `IpcDisplayController`：
  - `get_state` / `set_mode` / `set_scale` / `restore` / `monitor_off` / `virtual_display` 通过 `display_request` 发助手，等待 `display_result`（5s 超时），保持现有 `display.result` 协议字段与错误语义；
  - 助手侧在控制台会话中调用现有 `WindowsDisplayController`（分辨率临时模式、关闭显示器、虚拟屏检测）；缩放仍仅影响控制端本机显示比例（现有产品约定）。
- **恢复日志**：`WindowsDisplayController` 当前仅在内存保存原始模式；助手崩溃/切换会导致无法恢复。改造为在应用临时模式/关屏前，将恢复所需信息（原分辨率/刷新率/设备名/是否关屏）原子写入服务可读路径（如 `%ProgramData%\P2PRemote\display-restore.json`，ACL：SYSTEM/Administrators），恢复成功或服务确认后删除；助手启动和会话结束/服务停止时若发现遗留日志，先执行恢复，再进入正常抓屏。避免永久修改显示设置。
- 助手不可用/无桌面时，显示控制请求返回明确错误（不返回假成功）；会话切换/结束时服务触发 `restore` 并等待回执。

---

## 5. Ctrl+Alt+Del（SendSAS）通道

- **实现位置**：Session 0 的 LocalSystem 服务；`[DllImport("sas.dll")] static extern void SendSAS(bool asUser);` 调用 `SendSAS(false)`（asUser=false 表示以服务身份发送 SAS）。满足 Windows 对“服务进程可调用 SendSAS”的要求，不依赖助手、不受 `SendInput` 无法注入 SAS 的限制。
- **协议**：
  - 控制端新增 `input.sas` 控制消息（控制信道 0，JSON）：
    ```json
    {"type":"input.sas","requestId":"17"}
    ```
  - 服务处理：校验会话已建立、处于控制模式（非仅观看）且存在控制权限；限频（如 1 次/秒、每会话 10 次/分钟）；调用 `SendSAS(false)`；回执：
    ```json
    {"type":"input.sas.result","requestId":"17","ok":true}
    ```
    或 `{"type":"input.sas.result","requestId":"17","ok":false,"error":"SendSAS 调用失败/策略限制"}`。
  - `SendSAS` API 本身无丰富返回码，服务以“DLL/导出可用 + 无异常”作为调用成功；实际是否出现安全桌面由会话状态变化/控制端观察验证；若系统策略禁止（返回失败/无法触发）应记录错误日志并回执失败，不伪造成功。
- **能力发现与兼容**：
  - 新服务在 `hello.capabilities`（以及等待态的 `desktop_state.capabilities`）中声明 `"sas"`；
  - 新控制端仅在具备 `sas` 能力时在控制中心启用“Ctrl+Alt+Del”按钮；未声明的旧 Host 显示不可用/隐藏，不发送该消息；
  - 旧 Host 的 `ControlLoop` 对未知 `input.sas`/`input.sas.result` 类型默认忽略，不会崩溃；旧控制端不发新消息，无需兼容处理。
- **安全边界**：SAS 是不可逆的系统级安全操作；仅已准入且处于控制模式的会话可调用；不提供快捷键自动映射（避免用户误触 Ctrl+Alt+Del 直接锁定/弹安全桌面）；日志仅记录请求计数/结果，不记录凭据。
- **本地兼容模式**：服务未安装、GUI 以旧单进程 Host 运行时，不具备 `sas` 能力（不伪造成功），控制端隐藏/禁用该按钮；启用开机自启服务后才启用。

---

## 6. 服务与助手的本地 IPC 契约

### 6.1 通道、ACL 与认证

| 项目 | 约定 |
|---|---|
| 服务↔助手管道 | `\\.\pipe\P2PRemote.Helper.<instanceHash>.<generation>`；每个世代创建独立实例，限制 `nMaxInstances=1` |
| 模式 | 字节流或消息模式；建议消息模式（`PIPE_TYPE_MESSAGE` + `PIPE_READMODE_MESSAGE`），使用长度前缀适配；`PIPE_REJECT_REMOTE_CLIENTS` 禁止远程客户端 |
| 安全描述符 | DACL 仅授予 `NT AUTHORITY\SYSTEM`（S-1-5-18）完全控制；不授予 Users/Administrators（Administrators 必要时仅只读诊断由控制管道提供，不开放助手管道） |
| 服务端 | 服务创建并监听；启动助手前先创建管道实例 |
| 客户端 | 助手以 SYSTEM 连接；连接后立即发送 `helper_hello` |
| 互相认证 | 服务：`GetNamedPipeClientProcessId` 校验 PID 等于自己启动的助手 PID；`OpenProcessToken`/`GetTokenInformation(TokenUser)` 校验 SID=SYSTEM；检查 `Process.SessionId == targetSession`；校验 `generation`/`sessionId` 与命令行/握手一致。助手：校验管道服务端 PID=service-pid 且令牌为 SYSTEM（`GetNamedPipeServerProcessId` + 令牌检查） |
| 随机性/防串线 | `instanceHash` 来自配置路径哈希；`generation` 单调递增；每次启动生成随机 128-bit `pipeNonce` 放入命令行和握手；旧世代管道立即关闭，旧消息丢弃 |
| 禁止内容 | 不通过 IPC 传输 `device_secret`、账号 token、连接密码、票据、授权票据；助手不读取 `host.json`/`session.json`；不记录剪贴板内容、按键内容/坐标明细 |
| 心跳 | 双向 `heartbeat`，建议 2s 间隔；连续 3 次（约 6s）未收到 = 失联，服务终止并重启助手 |

### 6.2 帧格式

固定 36 字节小端头 + 负载（最大 16 MiB；超大剪贴板/视频帧由上层限制确保不超过）：

| 字段 | 大小 | 说明 |
|---|---|---|
| magic | 4 | `"PPHI"`（P2P Host IPC） |
| version | u16 | IPC 协议版本，当前 `1`；服务与助手必须匹配 |
| type | u16 | 消息类型（见 6.3） |
| flags | u16 | bit0=response、bit1=error、bit2=keyframe、其余保留 |
| reserved | u16 | 必须为 0 |
| generation | u32 | 助手世代；不匹配即丢弃/致命错误 |
| requestId | u64 | 请求/响应关联；单向消息为 0 或递增序列 |
| sequence | u64 | 每方向单调递增，用于诊断/排序 |
| payloadLength | u32 | 负载字节数，≤ 16 MiB |
| payload | n | 按 type 定义 |

- 帧边界错误/版本不匹配/超限：记录错误并断开当前助手连接（服务重启助手；助手退出），不尝试解析后续字节。
- 所有字符串使用 UTF-8；JSON 消息仅用于控制/状态（可读、可扩展），媒体/帧数据用二进制头。

### 6.3 消息类型与载荷

| type | 方向 | 载荷 | 语义/限制 |
|---|---|---|---|
| 1 `helper_hello` | H→S | `{ipcVersion, appVersion, sessionId, generation, pipeNonce, desktopName?, tokenUser:"SYSTEM", capabilities[]}` | 连接后第一帧；版本/世代/会话不符服务拒绝 |
| 2 `service_hello_ack` | S→H | `{ipcVersion, generation, options:{fps, bitrateBps, keyFrameInterval, preferHardware}, displayJournalPath, inputEnabled, clipboardEnabled}` | 不含密码/密钥；可后续 `session_config` 更新 |
| 3 `heartbeat` | 双向 | `{timestampMs}` | 请求/响应均可；超时判定见 6.1 |
| 4 `desktop_state` | H→S | `{state, desktopKind, desktopName, secureDesktop, captureSource, reason, display?, inputAvailable, clipboardAvailable}` | 助手状态变化主动上报，含 `active/default/winlogon/no_desktop/switching` |
| 5 `session_config` | S→H | 同 ack 中 options/策略；可带 `desktopRefresh` 触发重新探测输入桌面 | 服务配置热更新/会话切换通知 |
| 6 `video_start` | S→H | `{sessionId, generation, options}` | 开始/重建视频管线；助手初始化抓屏+编码并发 `video_ready`（type 7） |
| 7 `video_ready` | H→S | `{generation, width, height, fps, codec, encoder, hardware, fallbackReason, captureSource, desktopKind}` | 替代现有 hello 中的编码信息；服务据此向控制端发 hello |
| 8 `video_stop` | S→H | `{reason}` | 会话结束/暂停/切换；助手停止采集并释放编码器 |
| 9 `video_frame` | H→S | 二进制：`seq u64, ptsUs i64, flags u16(keyframe…), codec u8, width u32, height u32, bytes`（或复用 `VideoFrameProtocol` 序列化字节） | 仅在服务给的 credit 内发送；服务转发到 ARQ 信道 1 |
| 10 `video_keyframe` | S→H | `{}` | 控制端 `request_keyframe` 或新世代恢复 |
| 11 `video_credit` | S→H | `{frames, bytes}` | 服务在 ARQ 发送完成后归还额度；初始窗口建议 8 帧/32MiB；助手在无 credit 时保留最新帧/优先关键帧，不无限堆积 |
| 12 `input_event` | S→H | 20 字节既有 `InputEvent` 二进制 | 服务端已完成边界校验/限额；单向，有序；队列上限建议 512，移动事件可合并 |
| 13 `input_release` | S→H | `{}` | 释放所有按下键/鼠标键（切桌面/断会话/暂停） |
| 14 `display_request` | S→H | `{requestId, action, width?, height?, refreshHz?, scalePercent?, enabled?, monitorOff?}` | 动作沿用 `DisplayActions`；等待 `display_result`（type 15，5s 超时） |
| 15 `display_result` | H→S | `{requestId, ok, error, display:{...}}` | 复用 `DisplayOperationResult/DisplayState` JSON 字段 |
| 16 `clipboard_offer` | H→S | 二进制：`kind(1文本/2PNG), flags(sensitive), totalLength, sha256, data`（≤ 8MiB；可沿用 64KiB 分片字段） | 助手本机剪贴板变化；服务校验后交 `ClipboardSession.SendAsync` |
| 17 `clipboard_apply` | S→H | 二进制同载荷（含 `sourceDeviceId`、元数据） | 服务接受远端内容后让助手写入当前输入桌面剪贴板 |
| 18 `clipboard_ack` | H→S | `{requestId, status, reason?}` | 写入结果/拒绝；不记录内容 |
| 19 `status_snapshot` | H→S | `{captureSource, desktopKind, generation, inputAvailable, clipboardAvailable, lastError?}` | 周期/按需状态，用于服务控制管道/UI 展示 |
| 20 `shutdown` | S→H | `{reason}` | 助手恢复显示、释放输入/剪贴板/抓屏，退出；服务 2s 等待后强杀 |
| 21 `error` | 双向 | `{code, message, fatal}` | 协议/资源错误；fatal=1 断开并由服务决定重启 |

> 说明：type 编号为规划值，实现时集中在 `HelperPipeProtocol` 常量中；关键不是编号本身，而是方向、字段、超时与世代隔离约束。

### 6.4 视频流控与顺序

- 服务收到控制端 `start_video` 时：
  - 若助手未连接/未就绪：按第 9 节发送 `desktop_state`（新客户端）或 `error`（旧客户端）；**不发送 hello**；
  - 若助手已就绪：服务向助手 `video_start` → 等 `video_ready`（3s 超时）→ 发控制端 `hello` → 接收 `video_frame` 并写 ARQ 信道 1；
  - 控制端 `request_keyframe` → 服务 `video_keyframe` 转助手；
  - 每帧发送完经 ARQ 后归还 `video_credit`；助手发送量受初始 credit 窗口约束，避免服务内存膨胀；
  - 服务侧 ARQ 发送阻塞时不再读 IPC 新帧，额度自然收紧；助手优先保留关键帧并丢弃过期非关键帧（不增加静态延迟）。
- 助手在收到 `video_stop`、`shutdown`、播放端断开（服务发 `session_stopped`）后立即停止编码，避免后台持续占用 GPU/CPU。
- 切换桌面/重建编码器期间服务停止发旧帧；新世代第一帧必须是关键帧。

### 6.5 服务控制管道（UI ↔ 服务）

- 名称：`\\.\pipe\P2PRemote.ServiceControl.<instanceHash>`；
- DACL：`SYSTEM` + `Administrators` 完全控制；安装时记录的 `ownerSid`（发起安装的交互用户）读写控制/读取状态；不授予其他用户；
- 消息（JSON 行或简单帧）：`status.get` / `status`（服务状态、版本、设备码摘要、当前会话路径/认证类型、助手状态/会话/桌面类型/抓屏源、lastError）、`config.changed`（UI 修改 `host.json` 后通知服务 ReloadConfig）、`disconnect_session`（可选，与托盘“断开当前被控会话”等价）、`approval.request` / `approval.response`（服务模式下 `Ask` 策略转交 owner GUI 的既有 `ApprovalWindow` 确认；请求只含控制端设备码/路径/认证方式/对端地址，不含密码/票据/内容）、`restart_helper`（可选诊断）；**不返回连接密码、设备密钥、账号 token、剪贴板/输入内容**。
- 服务模式 `Ask` 的边界：无 owner GUI 连接（未登录/锁屏/仅控制台）、拒绝连接或 10s 超时 → 服务拒绝并回 `error(code="approval_unavailable")`；**不静默接受**。无人值守必须使用 `Allow` 策略；设置页在开启自启时给出提示。
- 服务读取配置：启动时读取 `host.json`；同时监听文件变化（FileSystemWatcher + 500ms debounce）或收到 `config.changed` 后 `HostConfigStore.Load()` 并 `HostAgent.ReloadConfig`，与现有 UI 配置保存流程兼容。
- UI 若无法打开控制管道（服务未安装/未启动/无权限），状态读取回退 SCM + 显示“服务不可用”，不回退到本地 Host（安装/启用服务后避免双监听，见第 10 节）。

---

## 7. 开机自启注册、提权与最小权限

> 原需求中的“UAC 提权注册计划任务（At startup、最高权限）”在最新硬约束下由 **SCM 自动启动 LocalSystem 服务** 实现；设置页开关语义保持不变，底层由计划任务改为服务。旧的 AtLogOn 计划任务仅作为迁移清理对象存在。

### 7.1 服务定义（SCM）

| 配置 | 值 |
|---|---|
| 服务名 | `P2PRemoteAutostart`（稳定不变；代码常量集中定义） |
| 显示名 | `P2PRemote 开机自启服务` |
| 描述 | `P2PRemote 开机自启网络服务：无登录上线、设备鉴权与桌面会话助手管理` |
| 启动类型 | `SERVICE_AUTO_START`（开机由 SCM 启动；非 Delayed） |
| 账户 | `LocalSystem`（`NT AUTHORITY\SYSTEM`，`lpServiceStartName = NULL` / `"LocalSystem"`） |
| 登录类型 | Service（Session 0，非交互） |
| 依赖 | `Tcpip`（可选，网络未就绪时服务自身会重试 Punch）；不依赖桌面/插件服务 |
| 二进制路径 | `"%ProgramFiles%\P2PRemote\versions\<version>\P2PRemote.App.exe" --service --config "<host.json绝对路径>" --owner-sid "<安装用户SID>" --instance "<hash>"`（路径加引号；`lpBinaryPathName` 长度限制内） |
| 失败恢复 | `ChangeServiceConfig2W(SERVICE_CONFIG_FAILURE_ACTIONS)`：首次 5s 重启、二次 15s、之后 30s；`ResetPeriod=86400s`；`SERVICE_CONFIG_FAILURE_ACTIONS_FLAG` 对非崩溃退出不重启（按需） |
| 停止/超时 | 服务 `OnStop` 自行在 5s 内清理助手并退出；SCM 不需强制杀掉服务（若超时强制，Job 对象兜底杀助手） |

> 不再生成/依赖新计划任务 XML。若运维需要从旧版本迁移，旧任务 `P2PRemote-HostAgent` 的等价设置（AtLogOn/Interactive/Limited）在安装新服务时被删除（见 7.4）。服务路径使用版本化目录是为自动更新原子切换与回滚服务（第 11 节）。

### 7.2 安装/移除/状态回读接口

设置页（非提权 GUI）不能直接 `CreateService`（`ERROR_ACCESS_DENIED`）。采用**同 exe 的 UAC Broker**：

**UI 侧**：
- 使用 `Process.Start(new ProcessStartInfo { FileName = 当前 exe 绝对路径, Arguments = "--autostart-install --config \"...\" --owner-sid \"...\" --instance \"...\"", UseShellExecute = true, Verb = "runas", WindowStyle = Hidden })`；
- 等待退出，捕获 `Win32Exception.NativeErrorCode == 1223`（`ERROR_CANCELLED`）视为用户取消 UAC；
- **不**在本地 `settings.json` 中把开关作为真相；安装后调用 `AutostartStatusReader.Read()`（SCM + 控制管道）决定 UI 状态；
- 若当前 exe 不在稳定安装目录（如从下载/临时目录运行），Broker 负责将完整发布目录（单文件发布则仅 exe；多文件发布则整目录）复制到 `%ProgramFiles%\P2PRemote\versions\<version>\`，校验 hash/版本后以稳定路径注册服务；此操作需要管理员权限（UAC Broker 已提权）。开发/测试可传 `--no-stage` 跳过复制，但生产默认必须落稳定目录。

**Broker 侧（已提权，LocalSystem 之外的管理员令牌）**：
- 调用 Win32 SCM API（P/Invoke `advapi32.dll`，避免解析本地化 `sc.exe`/PowerShell 文本）：
  - `OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE)`
  - `CreateServiceW(...)`：`dwStartType = SERVICE_AUTO_START`，`dwServiceType = SERVICE_WIN32_OWN_PROCESS`，`lpBinaryPathName` 如上，`lpServiceStartName = null`（LocalSystem），`dwErrorControl = SERVICE_ERROR_NORMAL`；若已存在则 `OpenServiceW` + `ChangeServiceConfigW` 更新路径/启动类型/账户。
  - `ChangeServiceConfig2W(SERVICE_CONFIG_DESCRIPTION, ...)`、`ChangeServiceConfig2W(SERVICE_CONFIG_FAILURE_ACTIONS, ...)`。
  - `StartServiceW`；随后 `QueryServiceStatusEx(SC_STATUS_PROCESS_INFO)` 轮询至 `SERVICE_RUNNING`（建议 15s 超时，等待期间检查 `dwCurrentState`）。
  - 删除：`OpenServiceW(SERVICE_STOP | SERVICE_QUERY_STATUS | DELETE)` → `ControlService(SERVICE_CONTROL_STOP)` → 轮询 `SERVICE_STOPPED`（10s）→ `DeleteService`；失败按 `GetLastError` 映射给 UI（如 `ERROR_SERVICE_MARKED_FOR_DELETE` 提示重启/重试）。
  - `QueryServiceStatusEx` / `QueryServiceConfigW` 用于回读；必要时 `QueryServiceConfig2W` 查描述/恢复策略。
- 写服务配置元数据 `%ProgramData%\P2PRemote\service.json`（仅 SYSTEM/Administrators 写，owner 只读；记录 configPath、ownerSid、version、instanceHash、installedAt；不含密码/密钥）。
- 源码实现建议：`AutostartServiceInstaller` 集中封装以上调用；返回结构化 `InstallResult { Ok, ErrorCode, Win32Error, ServiceState }`，不把密码/密钥写入日志或参数回显。

**状态回读（`AutostartStatusReader`，非提权 UI 可用）**：
1. `OpenSCManagerW(SC_MANAGER_CONNECT)` + `OpenServiceW(serviceName, SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG)`：
   - 服务不存在（`ERROR_SERVICE_DOES_NOT_EXIST`）→ `NotInstalled`；
   - `QueryServiceConfigW` 的 `dwStartType` 必须为 `SERVICE_AUTO_START` 且账户为 LocalSystem；否则 `Misconfigured`；
   - `QueryServiceStatusEx`：`RUNNING` / `START_PENDING` / `STOPPED` / `STOP_PENDING` / `PAUSED`；
   - 检查二进制路径是否指向当前/有效版本（版本不一致 = `Outdated`/`RepairRequired`）。
2. 若服务 `RUNNING`：
   - 通过 `\\.\pipe\P2PRemote.ServiceControl.<instance>` 请求 `status.get`（短超时 800ms）；返回助手状态、会话切换/错误；若管道不可达 → `ServiceUnresponsive`；
   - UI 状态模型：`On`（服务 installed+AutoStart+Running+helper healthy）、`Starting`、`NeedsAttention`（installed but stopped/crashed/helper failed/outdated）、`Off`、`Unknown`（无权限/查询失败，禁止显示为 On）。
3. 状态记录可选缓存仅用于即时展示，刷新/打开设置页时必须重新查询 SCM；任何查询失败显示“状态未知/服务异常”，不得假定成功。

**UI 开关行为（必须真实回读）**：
- 初始加载：不读本地布尔值作为开关，调用 `Read()`；若 `Unknown`，禁用开关并显示原因/重试。
- 打开：`ToggleAutoStartCommand` 置 busy → 启动 UAC Broker → 等待退出 → 重新 `Read()`：
  - 用户取消 UAC（退出码/异常 1223）→ 读回仍为 Off/原状态，Toast“已取消，开机自启未启用”；
  - Broker 非 0（服务创建失败/启动失败/超时）→ 回滚（Broker 尽力删除刚创建的服务或保持未启动），UI 读回实际状态并显示错误（含 Win32 错误码/服务状态，不显示假成功）；
  - 成功 → 读回 On（必须 SCM RUNNING + 管道健康）；若仅 installed 但 start failed，显示 NeedsAttention，不显示 On。
- 关闭：UAC Broker `--autostart-uninstall` → 重新读回；取消/失败保持原真实状态并提示（“已取消，服务仍处于启用状态”）。
- 旧任务冲突：`Read()` 同时检查旧任务 `P2PRemote-HostAgent` 是否存在（Task Scheduler COM 查询 `GetFolder("\\").GetTask`，不解析本地化 `schtasks` 文本）；若存在且新服务未启用，状态标 `LegacyTaskPresent`，开关操作时提示并迁移；旧任务不得与新服务同时运行（见 10 节）。
- 不自动修改用户准入策略：若当前 `access_policy=ask`，界面提示“无人登录/锁屏时无法弹出本机确认，将无法无人值守远控；如需无人值守请使用 Allow 策略”（是否自动引导切换由产品确认，见 13 节）。

### 7.3 最小权限说明

- 服务必须 `LocalSystem`：`SetTokenInformation(TokenSessionId)`、`CreateProcessAsUserW` 跨会话启动、访问 `Winlogon`/UAC 安全桌面、`SendSAS` 均需要 SYSTEM/对应特权；这是硬约束选择，不能降为普通用户服务。
- 降低暴露面：
  - 服务二进制、版本目录置于 `%ProgramFiles%\P2PRemote`（仅 Administrators/SYSTEM 可写），防普通用户替换二进制提权；
  - 服务仅加载网络/会话/IPC 代码，不在 Session 0 加载或使用桌面捕获/输入注入；
  - 助手仅桌面职责，不读取密钥/配置、不开放端口、不接受远程管道客户端；Job 对象随服务退出杀助手；
  - 助手/服务管道 DACL 仅 SYSTEM，校验对端令牌/PID/会话/世代；
  - UI 只读控制管道受 owner SID + Admin + SYSTEM 限制；
  - 服务不保存密码；健康检查/日志禁止输出设备密钥、token、票据、连接密码、剪贴板内容、按键内容/坐标；
  - 服务安装/删除/更新都必须经过 UAC；关闭自启即停止并移除服务，不遗留常驻进程。
- 仍需用户/安全评审确认：锁屏/UAC 安全桌面可被抓屏并由已授权控制端输入（包括登录凭据）是产品功能要求，但属于高敏感能力，建议在 UI/文档明确风险，并保留 `access_policy`/准入限制；必要时增加“安全桌面禁止输入”开关（本稿默认按需求允许登录界面操作，列为待确认）。

### 7.4 与旧计划任务迁移

- `scripts/windows/install-host-autostart.ps1` 的旧任务（`P2PRemote-HostAgent`，AtLogOn/Interactive/Limited，运行 `P2PRemote.App.exe host --config ... --minimized|--headless`）**废弃**：
  - 新服务安装成功后，Broker 通过 Task Scheduler COM `GetFolder("\\").DeleteTask("P2PRemote-HostAgent", 0)` 删除旧任务（找不到则忽略）；也可保留脚本但重写为调用 `--autostart-install`，避免再生成 AtLogOn 任务。
  - 若迁移时旧任务进程正在运行：旧 GUI Host 占用 Host 锁；新服务启动会检测锁忙并进入 standby/重试；Broker/UI 提示“检测到旧版后台进程，正在切换，请退出旧进程/重启”，旧进程退出后服务接管。不得通过强杀用户 GUI 来抢锁（避免丢失用户会话/编辑状态）；如旧的无头进程需清理，记录提示由用户或安装器显式处理。
- 关闭自启时也要删除旧任务（避免用户关闭新开关后旧任务仍拉起 Host）。
- **原计划任务 XML 关键设置的替代映射**（不生成新任务；以下仅用于迁移核对）：

  | 原计划任务设置 | 新 SCM 服务等价物 |
  |---|---|
  | `BootTrigger` / At startup | `SERVICE_AUTO_START`（SCM 开机启动） |
  | `RunLevel=HighestAvailable` | `LocalSystem` 账户（服务本身具备所需特权） |
  | 无交互/隐藏窗口 | Session 0 服务，不加载桌面/UI；助手由服务显式创建到目标会话 |
  | `RestartCount/RestartInterval` | `ChangeServiceConfig2W(SERVICE_CONFIG_FAILURE_ACTIONS)` 5s/15s/30s，reset 24h |
  | `ExecutionTimeLimit=PT0S` | 无执行时限（服务持续运行） |
  | `MultipleInstancesPolicy=IgnoreNew` | 跨会话 Host 锁 + 单实例服务 + 助手世代管道 |

- 定制/多实例：服务名和管道实例默认单机单实例；如未来需要多实例/多设备，再扩展 instanceHash 与服务名后缀（本稿不做）。

---

## 8. 失败与重启策略

### 8.1 助手生命周期

| 场景 | 检测 | 处理 |
|---|---|---|
| 助手启动失败（令牌/权限/路径/桌面） | `CreateProcessAsUserW` 返回错误或启动后校验失败 | 记录 Win32 错误码/原因；状态 `helper_unavailable`；按退避重试；网络/ARQ 保持 |
| 助手崩溃/异常退出 | 进程句柄 WaitForExit / Job 通知 / 管道 EOF | 清理旧世代管道；恢复输入（若可能）；`helper_unavailable`；按退避重启；已建立控制会话保留并通知 `desktop_state`，新助手就绪后发 `hello`/恢复视频 |
| 助手挂起/心跳超时 | 6s 无心跳（2s×3）或关键请求超时 | 视为不健康：停止/强杀进程（Job 兜底），重启助手；防重复重启用单飞锁 |
| 助手正常退出（服务请求） | 服务主动 shutdown/会话切换 | 不计入崩溃次数；立即按新会话/停止流程处理 |
| 助手握手版本不符/认证失败 | 首帧校验 | 关闭管道并终止该进程；记录安全事件；按失败重启；若同版本持续失败进入 `helper_failed` 冷却，不忙等 |
| 重复崩溃 | 60s 内连续失败次数 | 退避：0/0.5s → 1s → 2s → 5s（上限）；连续 5 次失败进入 30s 冷却并记录 `helper_unavailable`，服务继续在线；UI 显示需关注 |
| 服务崩溃/停止 | SCM 状态/Job 关闭 | Job 杀助手；SCM 按恢复策略重启服务；服务重启后重新注册 Punch/重建端点并启动新助手；期间控制端断开，重连后继续 |

- 助手自身也需健壮：管道断开（服务退出/重启）立即退出；启动时若 `Process.SessionId==0` 或会话号与参数不符立即退出；不自行重连旧世代管道（由服务重新拉起）。

### 8.2 服务级

- SCM 恢复动作：崩溃/非零退出后按 `FailureActions` 重启（5s/15s/30s，reset 24h）；服务 `OnStart` 尽快返回 RUNNING，网络注册在后台循环中重试（沿用 `HostAgent` 现有退避）。
- 服务启动时网络未就绪（开机早于网卡/DHCP）：Punch 注册失败按退避重试；LAN socket 绑定失败重试；配置/设备证书缺失时状态 `not_configured` 但服务运行，UI 显示未绑定设备。
- 服务停止/卸载超时：先取消 Accept/断开会话/关闭助手；`LocalDeviceEndpoint` 释放发送 unregister；若助手 2s 内未退出则强杀；避免 SCM 标记删除后仍占用端口。
- 助手切换期间 ARQ：保持连接；服务端 Input 暂停；视频停发并清空待发队列；控制端超时/断线可正常重连；不因切换把异常抛到服务主循环导致服务退出。

### 8.3 配置/身份变更

- 服务监听 `host.json` 变化或 UI `config.changed`：`HostAgent.ReloadConfig`；设备 ID/secret 变化或策略切 Off 时，按现有逻辑停止监听/断开当前会话并释放端点；切回 On/Allow 后重新注册。
- 设备身份变更（重新绑定）时服务需要停止旧端点、重建 `LocalDeviceEndpoint`，并通知助手更新 `session_config`（不含密钥）；助手无需重启（除非会话断开）。
- 连接密码修改由 UI 调用 Auth 后写 `host.json`；服务 reload 后下次授权生效；助手不接触密码。

---

## 9. 对既有协议的状态表达与兼容

### 9.1 新增控制消息与字段（仅信道 0，JSON）

保持 `ControlChannel.ProtocolVersion = 1` 基础协议不变，新增可选能力；旧客户端/旧 Host 遵循 JSON 未知字段忽略策略。

**（1）`client_hello`（控制端 → 被控端，可选前置）**

```json
{
  "type": "client_hello",
  "protocolVersion": 2,
  "capabilities": ["desktop_state", "sas", "waiting_desktop"]
}
```

- 新控制端在发送 `start_video` 之前发送；旧 Host 的 `ControlLoopAsync` 默认忽略未知类型，后续 `start_video` 照常工作。
- 新 Host 收到后记录客户端能力；未收到则按 v1 旧客户端处理。控制信道可靠有序，不会丢失或乱序。

**（2）`desktop_state`（被控端 → 控制端，新增 type）**

```json
{
  "type": "desktop_state",
  "desktopState": {
    "state": "waiting_for_login",
    "reason": "no_active_console_session",
    "desktopKind": "none",
    "desktopName": null,
    "secureDesktop": false,
    "captureSource": "none",
    "helperGeneration": 0,
    "inputAvailable": false,
    "clipboardAvailable": false,
    "retryAfterMs": 1000
  },
  "capabilities": ["desktop_state", "sas"]
}
```

状态定义：

| `state` | 触发 | 控制端表现 | 是否发帧 |
|---|---|---|---|
| `waiting_for_login` | 服务在线，但无有效控制台会话/助手尚未启动（如开机早期、无控制台会话） | 覆盖层“等待用户登录 / 无可用桌面”，保持连接、不进入首帧超时 | 否 |
| `no_desktop` | 助手在但 DXGI/GDI 都失败/无输出/权限不足，或无可用输入桌面 | 同上，可显示原因（不黑屏） | 否 |
| `helper_unavailable` | 助手崩溃/重启冷却/版本不匹配 | “正在恢复被控端桌面…”/必要时显示“等待用户登录 / 无可用桌面”，保持连接等待恢复 | 否 |
| `switching` | 同一会话输入桌面切换（Default↔Winlogon）或控制台会话切换中 | “正在切换桌面…”；暂停输入、清空旧画面，等待新 `hello` | 否（丢弃旧世代帧） |
| `active` | 助手已就绪并持续抓屏 | 正常远控；随后发送 `hello` 和关键帧 | 是 |
| `degraded`（可选） | 抓屏可用但输入/剪贴板不可用（权限/安全桌面策略） | 正常画面，能力按钮禁用并说明 | 是 |

> 说明：在硬约束下，正常锁屏/登录界面由 SYSTEM 助手进入 `Winlogon` 桌面抓屏，状态应为 `active`（`desktopKind="winlogon"`、`secureDesktop=true`），画面就是真实登录界面；`waiting_for_login/no_desktop` 主要覆盖无控制台会话、助手未就绪、抓屏失败、重启等无真实画面的情况。两者不混淆，均不伪造画面。

**（3）`hello` 扩展（保持既有字段）**

现有 `hello` 字段（`protocolVersion/role/width/height/fps/codec/hardware/encoder/reason/display`）不变，追加可选字段：

```json
{
  "type": "hello",
  "protocolVersion": 1,
  "role": "host",
  "width": 2560,
  "height": 1600,
  "fps": 60,
  "codec": "H264",
  "hardware": true,
  "encoder": "AMDh264Encoder",
  "desktopState": { "state": "active", "desktopKind": "default", "secureDesktop": false, "captureSource": "dxgi", "helperGeneration": 3 },
  "capabilities": ["desktop_state", "sas", "dxgi", "gdi"]
}
```

- 仅当助手已就绪、真实桌面可用时发送；
- 分辨率/编码器切换（分辨率变化、助手重启、桌面切换后）时服务发送新的 `hello`（新 `helperGeneration`）；旧 Host 客户端控制循环会忽略重复 hello 的未知字段，继续解帧；新客户端据此重建解码器/更新状态。

**（4）错误扩展**

旧 `error` 字段保留，增加可选 `code`/`retryable`：

```json
{"type":"error","code":"desktop_unavailable","message":"等待用户登录 / 无可用桌面","retryable":true}
```

- 新客户端在 `client_hello` 已发送时以 `desktop_state` 为主，不把可恢复的 `desktop_unavailable` 当作会话终止；仅在旧 Host（无法发 desktop_state）时按原错误处理。
- 新 Host 对 v1 旧客户端在无桌面时回 `error(code="desktop_unavailable", message="等待用户登录 / 无可用桌面")`，等待约 200ms 后按既有 `SendErrorAsync` 关闭；旧 UI 显示明确错误文案，不黑屏。

**（5）`input.sas` / `input.sas.result`**：见第 5 节。

**（6）能力位**：`hello.capabilities` / `desktop_state.capabilities` 使用字符串数组，当前定义：

- `desktop_state`：支持等待/切换状态消息；
- `sas`：支持 `input.sas`（由服务调用 SendSAS）；
- `dxgi` / `gdi`：当前抓屏源能力（gdi 表示可回退）；
- 未来可追加 `esc`（Esc 释放）、`terminal` 等，未知字符串忽略。

### 9.2 新旧组合兼容矩阵

| 控制端 \ 被控端 | 旧 Host（无服务/无桌面状态） | 新 Host（服务+助手） |
|---|---|---|
| 旧控制端（只发 start_video） | 现状不变 | 有桌面：标准 `hello`（新增字段被旧 JSON 忽略）→ 正常；无桌面：`error(code=desktop_unavailable, message=...)` → 旧 UI 显示错误并断开（不黑屏、不挂 15s） |
| 新控制端（先发 client_hello） | `client_hello` 被旧 Host 忽略；随后 start_video；旧 Host 发标准 hello → 正常；无 `sas` 能力则不显示 Ctrl+Alt+Del；无 `desktop_state` 时沿用原首帧状态机 | 有桌面：`hello` + 扩展；等待：`desktop_state` 覆盖层“等待用户登录 / 无可用桌面”，不超时；恢复后自动 `hello`+首帧；切换：`desktop_state=switching` 暂停输入/清屏，随后新 `hello` 恢复；支持 `input.sas` |

### 9.3 控制端状态机与 UI 改造点

- `RemoteSessionController`：
  - 启动时先发送 `client_hello`，再发送 `start_video`；
  - 在 hello 前循环处理 `hello` / `desktop_state` / `error`：收到 `desktop_state` 触发 `DesktopStateReceived` 并继续等待，不因等待超时（当前 `RemoteViewModel` 已用 `Timeout.InfiniteTimeSpan`，仍需避免把等待态误判成 15s 首帧超时）；
  - 进入流媒体后，控制循环持续处理 `desktop_state`、`hello`（重复/新世代）、`display.result`、`input.sas.result`；`desktop_state=switching/helper_unavailable/waiting` 时暂停帧消费/清空旧帧并通知上层；
  - 新 `hello`（世代变化/分辨率变化）时重建解码器或调用既有分辨率重建逻辑，重置关键帧请求；`RemoteViewModel` 释放当前输入按键并暂停输入门控；剪贴板/文件/端口映射按服务端能力独立处理。
  - `RemoteViewModel` 暴露 `SendSasCommand`（仅 `HostCapabilities` 含 `sas` 且控制模式可执行），以及桌面状态属性。
- `FirstFrameWaitStateMachine`：
  - 新增状态 `WaitingForDesktop`（或在现有状态机增加 `DesktopState` 维度；推荐显式新增，避免 `TimedOut` 误显示）；
  - `DesktopWaiting(reason/desktopKind/retryAfterMs)`：进入等待态，不触发 15s 超时/慢网提示；`DesktopActive`/`HelloReceived` 返回 `WaitingFirstFrame`；`Switching` 可作为等待态子原因并在 UI 显示“正在切换桌面…”；
  - 现有 `Connecting/WaitingFirstFrame/TimedOut/Fading/Streaming/Failed/Cancelled` 语义不变，回归测试保持。
- UI 覆盖层：
  - `FirstFrameWaitOverlayWindow` 在 `WaitingForDesktop` 显示标题“等待用户登录 / 无可用桌面”，副标题显示原因（如“被控端尚未提供可捕获的桌面；将自动重试/登录后自动显示”），提供“断开/重试”而非“继续等待首帧超时”；
  - 切换桌面时保留不透明覆盖层/状态胶囊，不显示黑窗；不展示旧桌面的最后一帧（尤其从 Default→Winlogon 时）；
  - 控制中心增加“Ctrl+Alt+Del”按钮（仅能力支持时），不绑定为普通键盘组合。

---

## 10. 单实例锁、角色仲裁与兼容

### 10.1 需要修正的现有锁问题

- 现有 `NamedMutexLock` 创建命名互斥未加 `Global\` 前缀，Windows 上默认属于当前会话的 `Local\` 命名空间；服务（Session 0）与 GUI（Session 1+）互相看不到，无法防止双 Host 同时监听 UDP 47820/注册 Punch。
- 新实现需引入跨会话锁：
  - 方案：`Global\P2PRemote.Host.<hash>` 命名互斥，显式 `MutexSecurity` 授予 `SYSTEM`、`Administrators`、安装用户 SID；或 `%ProgramData%\P2PRemote\instances\<hash>.lock` 独占 `FileStream(FileShare.None)`（服务/用户均可访问；天然跨会话，进程退出自动释放）。推荐 **Global 互斥 + 冲突时只读状态查询双保险**；若 Global 创建权限受策略影响，回退锁文件。
  - 锁持有者唯一：正常开机由服务持有；服务未安装/未启用时由 GUI 本地 Host 持有。
- `HostInstanceLock.cs` 中现有 `NamedMutexLock` 的线程亲和性（UI 线程释放）保留给 UI 自身实例锁；新增 `CrossSessionHostLock` 由服务或本地 Host 独立持有，不与 UI 线程绑定。

### 10.2 角色仲裁规则

```text
GUI 启动 (Session 1+):
 1. 读取 SCM 服务状态 + 控制管道（短超时）：
    ├─ 服务 installed + (Running/Starting) 且服务持有 Host 锁/管道可达
    │    → ServiceBacked 模式：不创建 HostAgent、不启动本地 Host 监听、不申请 LocalDeviceEndpoint
    │    → HostViewModel 从服务状态/本地配置展示在线、会话、设备码；配置改动写 host.json + 通知服务
    ├─ 服务 installed 但 STOPPED/异常/未响应
    │    → 不自动回退本地 Host（避免与服务/旧任务双监听）；显示“服务异常/需修复”，提供重试/修复/卸载入口
    │    （用户显式关闭/卸载服务后可切回本地模式）
    └─ 服务未安装 / StartType=Disabled / 无服务元数据
         → 保持当前单进程双角色：GUI 获得 Host 锁并启动 HostAgent（现有行为）
 2. 本地 Host 启动失败（锁被占）→ 再检查服务/其他实例；若服务已接管则切 ServiceBacked；否则按现有“被其他实例占用”提示
```

- 开机竞争：服务启动早于用户登录；若 GUI 在服务启动完成前已获得锁并启动 Host，服务检测锁忙 → 不注册 Punch/不监听，进入 standby 周期重试；GUI 退出后服务接管。过渡期间只有一个网络栈。GUI 检测到服务安装时应优先让服务接管（可提示重启 GUI 或退出本地监听，避免长期双角色）。
- 多个交互会话（快速用户切换）：每个会话可有自己的 GUI 进程（各自 App 实例锁保持本地），但服务只有一个 Host；所有 GUI 均为 ServiceBacked（只允许安装 owner/配置可访问用户读取状态）；助手只跟随**活动控制台会话**，其他会话的 GUI 不启动被控端。
- 助手锁：每个会话/世代可有本地互斥 `Local\P2PRemote.Helper.<sessionId>` 或仅依赖服务管道单实例；助手不参与 Host 锁。服务强杀旧助手后再启动新世代，避免旧助手残留。
- 旧计划任务：迁移删除；若仍存在，服务启动时若检测到 `P2PRemote-HostAgent` 任务，记录告警并在安装/开关操作中清理，不与其并行监听。

---

## 11. 与自动更新、LAN/Relay 的兼容

### 11.1 自动更新现状与契约

当前代码事实：无更新器、无版本目录、无回滚逻辑；`SettingsViewModel.CheckUpdateAsync` 仅延时后显示“更新服务尚未接入（TODO）；当前版本 ...”。本架构不实现更新器，但为后续实现规定以下契约：

1. **发布物**：仍为单二进制（或完整发布目录）`P2PRemote.App.exe`，内含 GUI/服务/助手全部角色；版本号在 `P2PRemote.App.csproj` 与清单中一致；服务与助手必须同版本，握手校验 `appVersion`/`ipcVersion`。
2. **版本化安装目录**：
   ```text
   %ProgramFiles%\P2PRemote\
     current.json                      # 当前版本/回滚信息（管理员/SYSTEM 可写）
     versions\0.2.5\P2PRemote.App.exe  # 服务二进制路径指向这里
     versions\0.2.4\P2PRemote.App.exe  # 保留上一版供回滚
   ```
   SCM `lpBinaryPathName` 指向具体版本目录；更新通过 `ChangeServiceConfigW` 切换路径，不覆盖正在运行的 exe（Windows 锁定运行中的 exe）。
3. **需要管理员权限**：服务是 LocalSystem 机器级服务，替换 `Program Files` 下的服务/助手二进制需要管理员提权。更新器若运行在非提权 UI，应复用 `--autostart-update --package <path>` 的 UAC Broker；若未来要做“静默自动更新”，需要独立的提权更新服务/任务（**待确认，不在本稿假装已有**）。
4. **更新步骤（服务已安装时）**：
   - 校验更新包签名/哈希/版本/兼容的 IPC 协议版本；暂存到新版本目录；保留旧版本目录与 `current.json`。
   - 暂停 SCM 自动恢复（`ChangeServiceConfig2` 临时清空/禁用 failure actions）避免更新期间自动拉起旧/新服务；`ControlService(STOP)` 等待服务停止（服务内部优雅停助手、恢复显示、Punch unregister、释放锁）；确认旧助手已退出。
   - `ChangeServiceConfigW` 将二进制路径指向新版本（保留服务名、LocalSystem、AutoStart、failure actions 配置）；`StartServiceW`；等待 `RUNNING`。
   - 健康检查：控制管道 `status.get` 成功；IPC 握手 `ipcVersion`/`appVersion` 匹配；有控制台会话时助手成功启动并上报 `desktop_state`；若失败进入回滚。
   - 回滚：停止新服务（若已起）→ 把 SCM 路径切回旧版本 → 启动旧服务 → 健康检查；恢复 failure actions；保留日志与旧版本目录。若旧版本也无法启动，服务保持停止并明确报错，不删除旧二进制、不修改用户 `host.json`。
   - 成功：更新 `current.json`；恢复 failure actions；延迟清理超过保留策略的旧版本目录与临时包。
5. **最近版本与活跃会话**：更新会中断服务与所有远程会话（客户端收到断开，需重连）；更新前 UI 可提示正在远控的会话。不得在服务/助手版本不一致状态下运行（新服务启动会拒绝旧助手握手，导致 `helper_unavailable`；更新器必须先停旧助手再切版本）。
6. **关闭自启时更新**：服务未安装/已禁用时仅更新用户程序；下次开启自启时由 Broker 将当前版本复制/指向新版本目录并注册服务。
7. **回滚与配置**：`host.json`/`settings.json`/LAN 身份/信任文件保持原路径不变；历史版本读取到新增字段时忽略；回滚不得重新生成/覆盖设备身份。服务失败恢复策略在更新完成后恢复，避免更新失败时 SCM 反复拉起损坏版本。

### 11.2 LAN / Relay 链路兼容

- 服务运行在 Session 0 的 LocalSystem，网络能力与交互会话一致：
  - **Punch**：UDP 注册/10s 心跳/退避重注册由服务内 `LocalDeviceEndpoint` 负责；Session 0 无桌面依赖；
  - **LAN**：UDP 47820 绑定 `0.0.0.0`、广播/组播 `239.255.42.99` TTL=1；`LanNetworkProfile.Detect()` 当前调用 PowerShell `Get-NetConnectionProfile`，在 LocalSystem 服务中需实测（或改为 Windows Network List Manager COM），超时/失败按 `Unknown` 默认关闭 LAN；Windows 防火墙规则按本地 UDP 端口 47820/Private 放行（现有 `install-lan-firewall.ps1` 为端口规则，不依赖进程路径，服务路径外移至 Program Files 后仍适用）；
  - **Relay**：服务发起/接受 Relay 登记与数据，无桌面依赖；服务停止/更新时现有 Relay 会话断开、空闲 120s 清理，重启后按现有重试/重注册恢复；
  - **PresenceBeacon**：`RelayPresence` 在线信标在服务侧启动/停止（`HostAgent.EnsureEndpointAsync` 既有逻辑），助手绝不启动信标/端点；
  - **端口**：服务是唯一 UDP socket 所有者；控制端 GUI 仅发起出站连接，不申请被控端 47820 监听（除非服务未安装时本地 Host 回退）；不会双实例监听或端口冲突；
  - **服务端协议**：不改动 Auth/Punch/Relay；所有连接仍按现有 LAN Direct > WAN Direct > Relay、票据/同账号 token、`BIND_SOURCE` 等逻辑；桌面状态/`input.sas` 仅在客户端控制信道内，不影响服务端。
  - **服务器配合**：**本功能不需要服务端修改**；若未来要让服务端显示“等待用户登录/无可用桌面”给设备列表/在线状态探测，需另行扩展 Punch/Auth 协议，本稿不纳入、不假设。

---

## 12. 安全、隐私与合规要点

- 高权限面：服务与助手均为 SYSTEM；必须保持二进制路径仅管理员可写、管道仅 SYSTEM、最小职责、无网络/无密钥助手。
- 锁屏/登录界面/UAC 安全桌面可被已授权控制端查看和操作（包括远程输入登录密码）；这是需求目标，也是高风险能力：
  - 严格遵守现有准入：同账号免密 / 跨账号设备码+密码票据；`access_policy=off` 不监听、`ask` 在无人值守时显式拒绝；不引入“绕过密码”的路径；
  - 不记录/不落盘屏幕内容、剪贴板内容、按键内容/坐标；日志只记录状态、计数、Win32 错误码与世代；
  - `SendSAS` 仅控制模式、已认证、限频；不对仅观看会话开放；
  - 安全桌面（Winlogon/UAC）下剪贴板与用户桌面隔离；读取失败不伪造内容；敏感剪贴板策略继续生效；
  - 建议后续提供“禁止在安全桌面输入/操作”的管理策略（待确认，本稿按需求支持登录界面操作，但把该风险列为待确认项）。
- 配置文件：`host.json` 现有 `connection_password`/`account_token` 明文存储是历史实现；本功能不新增任何明文密码存储；服务读取同一文件，助手不读取；IPC/命令行/日志不出现密钥/密码/票据。若后续加强密钥保护，可在服务侧引入 DPAPI（需注意服务 SCM 账户与用户 DPAPI 的兼容），不在本稿改变存储格式。
- UAC Broker：仅执行固定白名单操作（install/uninstall/status/update-staging），参数校验（路径规范化、拒绝任意命令/脚本）；日志不含密码；UAC 取消无副作用；失败回滚。

---

## 13. 风险、边界与待确认问题

### 13.1 风险清单

| 编号 | 风险/边界 | 影响 | 缓解/验证 |
|---|---|---|---|
| R1 | 服务与助手均为 SYSTEM，权限高；安全桌面可被远程操作 | 高安全风险 | 最小职责、仅 SYSTEM IPC、严格 ACL/二进制保护、准入策略、审计；产品/安全确认高敏感能力边界 |
| R2 | `SetTokenInformation(TokenSessionId)`/`CreateProcessAsUserW` 需要启用 `SeTcbPrivilege`/`SeAssignPrimaryTokenPrivilege`/`SeIncreaseQuotaPrivilege`；部分环境被 EDR/组策略限制 | 助手无法启动，Session 0 无桌面 | 启动前显式启用并检查 `ERROR_NOT_ALL_ASSIGNED`；错误上报/重试；真实 Win11 家庭版/专业版/企业版验证；保留无助手时的明确错误状态 |
| R3 | DXGI Desktop Duplication 在 Winlogon/UAC 安全桌面下可能 `ACCESS_LOST`、重建失败或驱动不支持；GDI 在部分驱动/安全桌面可能失败或空白 | 锁屏/登录界面无画面或短暂切换 | 双路径（DXGI→GDI）；按输入桌面世代重建并清旧帧；真实锁屏/登录/UAC 实机验证；失败明确 `no_desktop`，不伪造；必要时专项适配特定 GPU/驱动 |
| R4 | 多用户共用一台机器：服务和设备身份是机器级，`host.json` 属于安装时用户；其他登录用户 UI 看不到/不能编辑该配置 | 状态/配置权限困惑，切换用户后设备身份仍同一 | 安装时固定 configPath/ownerSid；控制管道仅授权 owner/Admin/SYSTEM；文档明确“开机自启=整机服务、由安装用户绑定设备”；待确认是否需要每用户配置/多设备（本稿不支持） |
| R5 | `Ask` 策略在无人登录/锁屏时无法弹本机确认 | 无人值守连接被拒，用户以为故障 | 明确拒绝并回错误；设置页开启自启时提示 Ask 限制；不自动改策略（待确认是否提供一键改 Allow 引导） |
| R6 | 自动更新尚未实现；服务更新需管理员权限，静默更新需要额外提权机制 | 更新流程无法立即对接/用户需 UAC | 本稿给出版本目录+SCM 切换+回滚契约；待确认更新器归属与提权模型 |
| R7 | 助手崩溃时临时显示分辨率/关闭显示器状态可能残留 | 被控端显示设置异常 | 显示恢复日志（ProgramData）+ 助手启动/服务停止恢复；测试强杀助手场景 |
| R8 | 输入桌面切换/安全桌面下键鼠注入可能受 UIPI/系统策略/输入法影响；卡键 | 远程操作异常或残留按键 | 切换前释放全部键鼠；输入线程绑定输入桌面；保持 `SendInput` 既有边界；SAS 独立通道；实机验证锁屏/登录输入 |
| R9 | 会话切换时视频暂停/重连体验、旧客户端中断 | 用户感知卡顿/断开 | 新客户端 `switching` 状态 + 自动恢复；旧客户端明确错误；网络层不重建；测试会话切换不掉线 |
| R10 | Session 0 中 `LanNetworkProfile` 通过 PowerShell 检测网络位置可能慢/失败；LocalSystem 下 PowerShell 执行策略/环境差异 | LAN 直连默认开启判断异常 | 实测；失败按 `Unknown` 保守关闭 LAN（可用显式 `lan_mode=on` 覆盖）；后续替换 NLM COM |
| R11 | 防火墙/EDR 对 Program Files 下服务进程的 UDP 入站拦截；LAN 规则仅 Private | LAN 不可达、WAN 仍可用 | 现有端口规则复用；安装说明/测试 Private 网络；不静默放宽 Public |
| R12 | 助手在 SYSTEM 下运行 WPF 编解码/剪贴板代码可能依赖 STA/Dispatcher | 剪贴板异常/崩溃 | 改为 WIC 编解码或专用 STA 线程；助手不创建 WPF Application/窗口 |
| R13 | Clipboard on Winlogon/UAC 与用户桌面隔离；安全桌面剪贴板可能不可用 | 锁定期间剪贴板不同步 | 状态标示 `clipboardAvailable=false` 或安全桌面隔离；不伪造；切回 Default 后重新 attach |
| R14 | 旧计划任务/旧 GUI Host 与新服务抢占 | 双实例/端口冲突 | 跨会话锁、迁移删除旧任务、GUI 服务感知与提示；测试迁移场景 |
| R15 | 文件传输/端口映射在无登录时仍被服务托管，可能超出用户预期 | 安全/隐私 | 默认沿用现有准入与策略；如要求“仅登录后允许文件”，增加 helper active 门控（待确认） |
| R16 | 硬件编码在 SYSTEM 助手的控制台会话可用性（GPU/MFT/驱动）与性能 | 4K60 硬编回退软编、CPU 开销 | 复用现有硬编/软编回退；SYSTEM 助手实机测 4K60/2560×1600；性能不达标则回退软编并上报原因 |
| R17 | SCM/服务恢复策略与更新、安装失败交互（服务启动中删除、标记待删除） | 安装/卸载提示错误或需重启 | Broker 统一返回 Win32 错误码；更新暂停恢复策略；测试 `ERROR_SERVICE_MARKED_FOR_DELETE` 等路径 |
| R18 | 本仓库缺少 `design/AGENT_OPERATION_ARCH.md`，且当前自动更新仍是占位 | 与团队其它设计文档衔接需复核 | 开发前对齐团队最新架构/更新器设计；协议变更仅追加可选字段，不破坏现有 |
| R19 | 存量 `host.json` 含 `connection_password`/`account_token` 明文（历史实现，用于本机展示） | “不存明文密码”要求若按字面审计会指出现有存储 | 本功能不新增任何明文密码/IPC 传密钥；是否将存量 `host.json` 迁移为 DPAPI/仅哈希需单独安全任务（待确认） |

### 13.2 需要用户确认的问题（不擅自扩大范围）

1. **无人登录但控制端连接时的准入**：`access_policy=ask` 在无交互确认面时应拒绝（本稿默认拒绝）；是否允许把“同账号免密”在无人值守时自动视为 Allow，或需要在设置页提示/引导用户启用 Allow？（本稿不自动放宽。）
2. **安全桌面操作范围**：锁屏/登录界面允许“查看 + 键鼠输入 + Ctrl+Alt+Del”是需求；是否允许在 UAC 提权确认框（secure desktop）上同样输入/点击？是否需要管理开关禁止安全桌面输入？
3. **多用户机器语义**：开机自启服务是否按“整机一个设备身份（安装用户配置）”交付？若要求每个 Windows 用户独立开机自启/独立设备身份，需要重新设计服务实例/配置隔离（当前单服务单实例不支持）。
4. **默认“文件传输/端口映射”在锁屏/无登录时是否可用**：本稿默认由服务托管并沿用既有策略可用；若要求仅交互登录后可用，请确认（需增加门控）。
5. **设置页位置/文案**：开关放在设置「远控与安全」还是「关于」页签？本稿建议「远控与安全」新增“启动与后台”卡片，明确“开机自启需要管理员权限，UAC 取消将不启用”。
6. **自动更新提权模型**：后续自动更新是否允许每次弹 UAC，还是需要独立提权更新服务/计划任务做静默更新？需要更新器团队确认版本目录/SCM 切换/回滚契约的归属。
7. **旧版计划任务清理策略**：启用新自启时自动删除旧 `P2PRemote-HostAgent` 任务并提示重启旧进程，是否接受？
8. **Windows 版本/服务器范围**：是否只支持 Windows 10/11 客户端（家庭版/专业版），是否需要 Windows Server？Server Core/无控制台会话无法捕获桌面，只能永久 `waiting_for_login/no_desktop`。
9. **`SendSAS` 系统策略**：目标环境是否存在禁用/限制 SAS 的组策略或安全软件？需要在目标机验证。

---

## 14. 测试与验收计划

### 14.1 必须覆盖的场景（用户要求 + 架构风险）

| 编号 | 场景 | 类型 | 验收标准 |
|---|---|---|---|
| T1 | 锁屏抓屏 | Windows 交互集成 | 服务/助手运行中锁定工作站；新控制端连接后收到 `desktop_state=active(desktopKind=winlogon, secureDesktop=true)`；收到真实登录/锁屏画面（非全黑/非旧桌面帧；与解锁后截图明显不同）；解锁后自动切回 Default 桌面并恢复输入；每次重建日志有 generation/来源 |
| T2 | 登录界面（无人登录） | Windows 交互集成 | 注销所有用户回到登录界面，服务仍在线（Punch 在线、控制端可连）；助手在 `Winlogon` 抓屏可看；无控制台会话时返回 `waiting_for_login` 而非黑屏；登录后同一控制端会话自动切到用户桌面（或按设计重连恢复） |
| T3 | 用户切换/控制台会话切换 | Windows 交互集成 | 两个本地用户快速切换（Ctrl+Alt+Del/切换用户），服务 `OnSessionChange` 或轮询触发旧助手退出、新会话助手启动；`Process.SessionId` 与 `WTSGetActiveConsoleSessionId()` 一致；网络端点未重新绑定、设备未掉线；远控中切换后不崩溃，恢复画面（或明确 `switching` 后恢复）；无旧助手残留 |
| T4 | 助手崩溃/重启 | Windows 集成 | 强杀助手进程：服务检测、状态 `helper_unavailable`、按退避重启新世代；控制端会话保持/恢复，新画面关键帧；重复崩溃进入冷却不忙等；旧世代管道拒绝；显示临时模式恢复；Job 在服务退出时杀助手 |
| T5 | 关闭自启后不启动 | 安装/重启集成 | 开启自启 → 重启（或重启服务）验证服务自动启动且无登录上线；关闭自启 → 服务停止/删除、旧任务不存在；再次重启后无服务、无助手、无 UDP 47820 监听、Punch 不再在线；UI 读回 Off |
| T6 | UAC 取消/失败 | UI + 安装 | 开启时取消 UAC：开关回到 Off，提示“未启用”，SCM 无服务；模拟创建服务失败/启动超时：无假成功、回滚/状态 NeedsAttention；关闭时取消 UAC：服务仍 On，提示实际状态 |
| T7 | 旧客户端兼容 | 协议测试 | 旧控制端连接新 Host（桌面可用）：标准 hello 正常；无桌面：收到明确 `error` 文本并断开，不黑屏、不挂死；新控制端连旧 Host：正常、`sas` 按钮不出现 |
| T8 | 新客户端等待→桌面恢复 | 协议/端到端 | 新控制端连接无助手/无桌面 Host：显示“等待用户登录 / 无可用桌面”，不触发 15s 首帧超时；助手就绪后自动收 hello+首帧并进入 Streaming；`switching` 期间暂停输入、释放按键、清屏不显示旧帧 |
| T9 | Ctrl+Alt+Del | 交互集成 | 能力声明含 `sas` 时按钮可用，服务调用 `SendSAS(false)` 出现安全桌面/锁屏；仅观看/未连接/限频被拒；旧 Host 不显示按钮；回执正确 |
| T10 | 单实例/迁移 | 集成 | 服务已运行 + 用户启动 GUI：仅一份 Punch 注册/UDP 47820；GUI 不启动 HostAgent；旧 AtLogOn 任务存在时迁移删除且不同时监听；GUI 在服务停止/未安装时按规则处理 |
| T11 | 临时显示恢复 | 集成/故障注入 | 远控中设置临时分辨率/关闭显示器后强杀助手：重启后/服务停止后恢复原模式；无残留注册表永久修改 |
| T12 | 自动更新契约 | 集成（更新器就绪后） | 停旧服务→切新版本目录→健康检查→成功；新版本启动失败自动回滚旧版本并恢复服务；配置/身份保留；服务与助手版本一致；关闭自启后更新不产生服务 |
| T13 | 安全 IPC/无明文 | 安全测试 | 非 SYSTEM 进程无法打开/模拟助手管道；helper 参数/日志/管道无设备密钥/密码/token；控制管道无密码；非 owner 用户不能访问控制管道 |
| T14 | 既有回归 | 全量 | 现有 SelfTest 28 项、ProtocolIT agent-e2e/cross-account、AppTests、LAN/Relay/文件/剪贴板/端口映射/输入/首帧等待全部不退化 |

### 14.2 自动化分层

- **SelfTest（Linux/Windows，纯逻辑）**：
  - IPC 帧编解码/版本/超限/世代校验；
  - `desktop_state` 状态机、首帧等待新状态不超时、旧/新协议序列化；
  - 服务会话编排与助手提供者假实现（fake media provider）：等待→active→switching→重启；
  - 单实例锁/SCM 结果模型（不真正注册服务）。
- **ProtocolIT（本地协议桩）**：
  - `AutostartE2E`：旧客户端/新客户端/旧 Host 分支、`input.sas`、桌面等待恢复、切换；用 `IHostDesktopMediaProvider` 测试替身模拟助手。
- **AppTests（Windows 离屏）**：
  - SettingsViewModel 自启开关状态映射、UAC 取消/失败回读（注入 `IAutostartService` 假实现）、等待覆盖层文案、SAS 按钮能力门控；
  - 现有 UI 覆盖层回归。
- **Windows 交互集成测试（需管理员 + 交互控制台，独立测试程序/VM）**：
  - 真实 SCM 安装/启动/停止/删除；真实 `SetTokenInformation/CreateProcessAsUserW`；DXGI/GDI 抓屏；锁屏/登录/用户切换；故意杀助手；`SendSAS`；重启验证“关闭后不启动”。需在真实 Windows 10/11 物理机/VM（带控制台会话）执行，Session 0/SSH 无法验证这些项。
  - 建议新增 `tests/P2PRemote.WindowsIT`（net10.0-windows，需 `--interactive` 前置检查 `Process.SessionId != 0` 且管理员），带明确 `SKIP` 条件，不纳入无交互 CI。

---

## 15. 模块/文件级改动清单（供开发直接实施）

> 标记：`[新增]` / `[修改]`；路径相对仓库根。优先级 P0 为开机自启闭环（服务/助手/协议/UI），P1 为更新/迁移/完善测试。

### 15.1 Session 协议与会话核心（P0）

| 文件 | 变更 | 内容 |
|---|---|---|
| `src/P2PRemote.Session/ControlChannel.cs` | 修改 | 新增 `ClientHello`/`DesktopState`/`InputSas`/`InputSasResult` 类型与可选 DTO 字段（`DesktopStateWire`、`Capabilities`、`ErrorCode`、`Retryable`、`HelperGeneration`）；`hello` 扩展保持字段兼容 |
| `src/P2PRemote.Session/Host/DesktopMedia.cs` | 新增 | 定义 `HostDesktopStateKind`/`HostDesktopState`、`IHostDesktopMediaProvider`、`IHostVideoSession`（元数据/`ReadFrameAsync`/`RequestKeyFrame`/`ReconfigureAsync`/状态事件）、`IHostDesktopSession`（输入/剪贴板/显示代理生命周期） |
| `src/P2PRemote.Session/Host/HostAgent.cs` | 修改 | 拆出网络核心与媒体依赖：可注入 `IHostDesktopMediaProvider`；服务模式不直接创建 `WindowsHostMediaFactory`；支持无助手等待态；`EnsureOwnerAsync`/端点/LAN/Punch 逻辑保持；admission Ask 无确认面显式拒绝并返回原因；`ReloadConfig` 支持通知媒体提供者 |
| `src/P2PRemote.Session/Host/HostSessionRunner.cs` | 修改 | 改为基于 `IHostDesktopMediaProvider`/`IHostVideoSession` 组装控制/视频/输入/剪贴板/显示 + 文件/端口；保留信道 4 TODO 日志；助手状态切换时暂停/恢复媒体模块 |
| `src/P2PRemote.Session/RemoteSessionHost.cs` | 修改 | 抽象视频源（本地适配器保留旧路径；IPC 源供服务用）；新增 `client_hello`/`desktop_state` 握手与等待态、`sas` 回调/回执；`hello` 仅桌面就绪发送；支持新世代/重复 hello、切换暂停/恢复；显示请求路由提供者 |
| `src/P2PRemote.Session/RemoteSessionController.cs` | 修改 | 先发 `client_hello`；hello 前循环处理 `desktop_state`/`error`；新增 `DesktopStateReceived` 事件、`HostCapabilities`、`SendSasAsync`；流媒体中处理 `desktop_state`/新 hello（解码器重建/暂停输入/清旧帧）；保持旧 Host 兼容 |
| `src/P2PRemote.Session/FirstFrameWaitStateMachine.cs` | 修改 | 新增 `WaitingForDesktop` 状态、等待原因/桌面类型、`DesktopWaiting`/`DesktopActive` 方法；等待态不触发 8s/15s 超时；现有状态回归不变 |
| `src/P2PRemote.Session/Input/InputHostSession.cs` / `InputInjector.cs` | 修改 | 支持注入后端接口不变；增加“当前注入器切换/不可用”处理与释放；`IInputInjector` 可由 IPC 实现；服务侧会话切换时调用释放（`input_release`） |
| `src/P2PRemote.Session/Clipboard/ClipboardSession.cs`（或 `Host/HostInterfaces.cs`） | 修改 | 为远程剪贴板桥抽象事件/发送接口（现有 `IHostClipboardBridge` 与 `ClipboardSession` 解耦，供 `IpcClipboardBridge` 实现）；保留现有策略/校验/去重 |
| `src/P2PRemote.Session/FileTransfer/*`、`PortMapping/*` | 基本不变 | 继续在 `HostSessionRunner` 服务侧运行；仅确认服务模式下 RootDirectory 路径与 ACL（LocalSystem 可访问安装用户目录） |
| `src/P2PRemote.Session/Host/HostConfig.cs` | 修改（小） | 不新增“开机自启”持久化布尔作为真相（SCM 为真相）；可增加 `ServiceMode`/日志配置辅助（如需要），保持 `host.json` 向后兼容 |
| `tests/P2PRemote.SelfTest/AutostartTests.cs` | 新增 | 协议状态机、首帧等待新状态、IPC 帧、等待→active→切换、旧/新兼容逻辑单测 |
| `tests/P2PRemote.SelfTest/Program.cs` | 修改 | 注册上述测试；更新 HostAgent 测试适配 provider 注入 |
| `tests/P2PRemote.ProtocolIT/AutostartE2E.cs` / `Program.cs` | 新增/修改 | 本地桩验证 `client_hello`/`desktop_state`/`input.sas`、旧客户端 error、等待恢复、切换；`AgentE2E` 回归保留 |

### 15.2 Windows 媒体/桌面能力（P0）

| 文件 | 变更 | 内容 |
|---|---|---|
| `src/P2PRemote.Media.Windows/Desktop/InputDesktopTracker.cs` | 新增 | `OpenInputDesktop`/`GetUserObjectInformationW`/`CloseDesktop` 封装；桌面名称/类型分类（Default/Winlogon/Other）；轮询/事件触发；句柄生命周期 |
| `src/P2PRemote.Media.Windows/Desktop/DesktopCaptureWorker.cs` | 新增 | 专用抓屏线程（`SetThreadDesktop` + DXGI→GDI 回退）；世代切换重建；输出编码帧/元数据/状态；`hasLastFrame` 按世代隔离 |
| `src/P2PRemote.Media.Windows/DxgiDesktopCapture.cs` | 修改 | 支持线程亲和/输入桌面重建；桌面切换清空 `_hasLastFrame`；补充 `SessionDisconnected`/桌面切换错误处理；暴露 `DesktopName`/`Generation`；保留现有 ACCESS_LOST 重建与 4K 性能优化 |
| `src/P2PRemote.Media.Windows/GdiDesktopCapture.cs` | 修改 | 增加绑定输入桌面构造/线程模型；`OpenInputDesktop + SetThreadDesktop + BitBlt`；逐帧资源 finally 释放；失败返回明确错误；禁止在 Session 0 使用（显式守卫） |
| `src/P2PRemote.Media.Windows/SendInputInjector.cs` | 修改 | 支持显式重绑输入桌面/释放已按下键鼠；保持 Session 0 拒绝与现有校验；供助手专用输入线程使用 |
| `src/P2PRemote.Media.Windows/WindowsHostMedia.cs` | 修改 | 工厂接入桌面亲和抓屏；`WindowsClipboardBridge` 支持输入桌面/STA/WIC；新增 `WindowsLocalDesktopMediaProvider` 供本地/助手复用；新增 `WindowsDesktopMediaService`（助手侧提供者实现） |
| `src/P2PRemote.Media.Windows/ClipboardPngCodec.cs` | 新增（可选但建议） | 用 WIC 替代 WPF PNG 编解码，避免 SYSTEM 助手依赖 WPF Dispatcher；保留现有 1MiB/8MiB/像素校验 |
| `src/P2PRemote.Media.Windows/WindowsDisplayController.cs` | 修改 | 支持恢复日志路径（ProgramData）、启动时检测并恢复遗留状态、助手关闭/切换时可靠恢复；保留不改永久设置的语义 |
| `tests/P2PRemote.SelfTest/...`、`tests/P2PRemote.WindowsIT/...` | 新增/修改 | 桌面切换/句柄释放/假 tracker 单测；真实 DXGI/GDI/锁屏/显示恢复在 WindowsIT |

### 15.3 服务、助手、IPC、安装（P0，单二进制内 `src/P2PRemote.App/Autostart/`）

| 文件 | 变更 | 内容 |
|---|---|---|
| `src/P2PRemote.App/Program.cs` | 修改 | 在 DPI/WPF 初始化前解析角色：`--service` 进入服务入口（不创建 WPF Application）；`--desktop-helper` 进入助手入口；`--autostart-install/uninstall/status` 进入 Broker/查询；普通 GUI 保持现有；避免 WinExe 在服务模式弹窗 |
| `src/P2PRemote.App/Host/AppStartupOptions.cs` | 修改 | 增加 `ServiceMode`/`DesktopHelperMode`/`AutostartBrokerMode`/解析，兼容旧 `host/agent/--headless` |
| `src/P2PRemote.App/Autostart/AutostartArguments.cs` | 新增 | 强类型解析服务/助手/Broker 参数（pipe、generation、session、service-pid、config、owner-sid、instance），拒绝未知/危险参数 |
| `src/P2PRemote.App/Autostart/AutostartServiceBase.cs` | 新增 | `ServiceBase` 子类：`OnStart/OnStop/OnSessionChange/OnShutdown`；`CanHandleSessionChangeEvent=true`；`CanShutdown=true`；启动失败上报 `ServiceStatus`；不阻塞 SCM 启动（网络后台任务） |
| `src/P2PRemote.App/Autostart/ServiceHostRuntime.cs` | 新增 | 服务组合根：跨会话锁、配置加载/监听、`HostAgent`（注入 `IpcDesktopMediaProvider`）、`SessionMonitor`、`HelperSupervisor`、`ServiceControlPipe`、`SendSasNative`、日志；无 WPF/桌面捕获 |
| `src/P2PRemote.App/Autostart/SessionMonitor.cs` | 新增 | `WTSGetActiveConsoleSessionId`、`WTSEnumerateSessionsW`/`WTSQuerySessionInformation`（ConnectState）、事件 + 轮询兜底、debounce、会话生命周期单一入口 |
| `src/P2PRemote.App/Autostart/HelperProcessLauncher.cs` | 新增 | 启用特权、复制 SYSTEM 令牌、`SetTokenInformation(TokenSessionId)`、`CreateProcessAsUserW`（`WinSta0\Default`）、Job Object、进程会话/令牌验证、错误码日志（无密钥） |
| `src/P2PRemote.App/Autostart/HelperSupervisor.cs` | 新增 | 助手世代管理、启动/停止/重启退避、心跳/退出监控、单飞锁、与 SessionMonitor 协调；状态快照 |
| `src/P2PRemote.App/Autostart/HelperDesktopHost.cs` | 新增 | 助手入口：管道客户端连接、握手、心跳、运行 `WindowsDesktopMediaService`、处理视频/输入/剪贴板/显示命令、管道断开/会话不符即退出；不读 host.json、不建网络 |
| `src/P2PRemote.App/Autostart/HelperPipeProtocol.cs` | 新增 | 36 字节帧头、消息类型常量、序列化/反序列化、大小/版本/世代校验（可把纯协议部分放 `P2PRemote.Session` 以便跨平台单测） |
| `src/P2PRemote.App/Autostart/HelperPipeServer.cs` | 新增 | 按世代创建命名管道、ACL 仅 SYSTEM、`PIPE_REJECT_REMOTE_CLIENTS`、`GetNamedPipeClientProcessId` + 令牌校验、异步读写/超时 |
| `src/P2PRemote.App/Autostart/HelperPipeClient.cs` | 新增 | 助手连接、服务端令牌/PID 校验、握手、读写循环、心跳 |
| `src/P2PRemote.App/Autostart/IpcDesktopMediaProvider.cs` | 新增 | 实现 `IHostDesktopMediaProvider`：助手状态映射、`video_start/stop/credit`、输入代理、剪贴板代理、显示代理、等待/切换事件；不含密钥 |
| `src/P2PRemote.App/Autostart/ServiceControlPipe.cs` | 新增 | UI 状态/配置通知管道（DACL SYSTEM/Admin/ownerSid）、`status.get`/`config.changed`/`disconnect_session`、JSON 小型协议 |
| `src/P2PRemote.App/Autostart/SendSasNative.cs` | 新增 | `sas.dll!SendSAS(bool)` P/Invoke、调用限频、结果封装；仅服务调用 |
| `src/P2PRemote.App/Autostart/AutostartServiceInstaller.cs` | 新增 | SCM P/Invoke：`OpenSCManagerW/CreateServiceW/ChangeServiceConfigW/ChangeServiceConfig2W/OpenServiceW/StartServiceW/ControlService/DeleteService/QueryServiceStatusEx/QueryServiceConfigW`；稳定目录 staging；结果模型；旧任务删除（Task Scheduler COM） |
| `src/P2PRemote.App/Autostart/AutostartBroker.cs` | 新增 | `--autostart-install`/`--autostart-uninstall`/`--autostart-status` 入口；提权检查；固定白名单动作；退出码/错误映射；回滚；不打印密钥 |
| `src/P2PRemote.App/Autostart/AutostartStatus.cs` | 新增 | `AutostartState` 模型、SCM 查询 + 控制管道合并、真实状态映射（含 LegacyTaskPresent/Outdated/NeedsAttention/Unknown）；UI 只读 |
| `src/P2PRemote.App/Autostart/ServiceLog.cs` | 新增 | 写 `%ProgramData%\P2PRemote\logs\service.log`（轮转/大小上限），仅状态/错误/世代，无敏感内容；服务/助手无文件权限冲突时降级到事件日志/不写 |
| `src/P2PRemote.App/Host/HostInstanceLock.cs` | 修改 | 新增 `CrossSessionHostLock`（`Global\` 互斥显式 ACL 或 ProgramData 锁文件）；保留 UI 本地实例锁；助手不参与 Host 锁 |
| `src/P2PRemote.App/P2PRemote.App.csproj` | 修改 | 增加 `System.ServiceProcess.ServiceController` 引用（如采用 `ServiceBase`；或改原生 P/Invoke 并记录决策）；保持单文件/自包含发布参数 |
| `src/P2PRemote.App/app.manifest` | 保持不变/确认 | 继续 `asInvoker`（UAC 由 Broker 子进程触发；不需要 uiAccess，`SendSAS` 由服务调用） |

### 15.4 WPF UI、设置、控制端（P0）

| 文件 | 变更 | 内容 |
|---|---|---|
| `src/P2PRemote.App/Host/HostViewModel.cs` | 修改 | ServiceBacked 模式：检测服务持有 Host 时不启动 `HostAgent`、不申请 Host 锁/端点；状态/会话/错误来自 `AutostartStatus`/控制管道；配置保存后通知 `config.changed`；服务未安装时保留现有本地 Host 逻辑；Ask 说明/错误提示；托盘状态同步 |
| `src/P2PRemote.App/ViewModels/SettingsViewModel.cs` | 修改 | 新增自启状态/命令：`AutoStartState`、`AutoStartStatusText`、`AutoStartBusy`、`ToggleAutoStartCommand`、`RefreshAutoStartCommand`；`ToggleAutoStart` 调 UAC Broker 后 `Read()` 回读；处理取消/失败/NeedsAttention/Unknown；启动时刷新；`CheckUpdateAsync` 保留与未来更新器对接点 |
| `src/P2PRemote.App/Views/SettingsView.xaml` / `.xaml.cs` | 修改 | 在「远控与安全」或新“启动与后台”卡片增加“开机自动启动”开关、说明（需管理员权限/无登录上线/锁屏登录界面）、真实状态徽标/错误/重试；禁用 busy；不乐观更新；必要时提示 Ask 策略限制 |
| `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` | 修改 | 订阅 `DesktopStateReceived`；等待/切换覆盖层状态；`SendSasCommand` + 能力门控；切换时暂停输入/释放按键/清旧画面；新 hello 重建解码器；保持现有控制/观看/文件/剪贴板/端口映射流程 |
| `src/P2PRemote.App/Views/RemoteWindow.xaml` / `.xaml.cs` | 修改 | 控制中心增加 Ctrl+Alt+Del 按钮（能力支持时可见/可用）；等待态不黑屏、覆盖层文案；切换态处理 |
| `src/P2PRemote.App/ViewModels/FirstFrameWaitViewModel.cs`、`Views/FirstFrameWaitOverlayWindow.xaml/.cs` | 修改 | 映射 `WaitingForDesktop` 状态、标题“等待用户登录 / 无可用桌面”、副标题/重试/断开；不显示慢网首帧超时面板 |
| `src/P2PRemote.App/App.xaml.cs` | 修改 | 启动时创建 `AutostartStatusReader`；向 `HostViewModel`/托盘注入服务状态；保证非服务角色才会创建 WPF；Service 模式下不进入此路径；关闭时清理 |
| `src/P2PRemote.App/Services/TrayService.cs` | 修改 | 状态文本在 ServiceBacked 下显示服务/助手真实状态；断开当前会话可走服务控制管道 |
| `tests/P2PRemote.AppTests/Program.cs`（或新增 `AutostartUiTests.cs`） | 修改/新增 | 自启开关取消/失败/成功回读、状态文案、等待覆盖层、SAS 门控、ServiceBacked 不启动本地 Host 的 VM 测试 |

### 15.5 脚本、文档、测试工程（P1 同步）

| 文件 | 变更 | 内容 |
|---|---|---|
| `scripts/windows/install-host-autostart.ps1` | 修改/废弃 | 不再生成 AtLogOn 任务；改为提示/调用 `P2PRemote.App.exe --autostart-install`，或明确标记 deprecated 并在 README 指向新方式；保留 `-Remove` 清理旧任务 |
| `scripts/windows/install-lan-firewall.ps1` | 保持不变/核对 | UDP 47820 Private 端口规则对服务进程仍适用；文档说明服务安装后可复用它 |
| `PROTOCOL.md` | 修改 | 新增控制信道 `client_hello`、`desktop_state`、`input.sas/result`、`hello` 扩展、错误码/能力、旧客户端兼容矩阵 |
| `README.md` | 修改 | 更新进程拓扑、SCM 安装/移除、锁屏/登录行为、自动更新契约、测试/限制说明；替换旧“登录自启”描述 |
| `server/PROTOCOL.md` | 不修改 | 明确本功能不需服务端改动 |
| `P2PRemote.sln` | 可能修改（若测试用 `ServiceBase` 包/新增 WindowsIT） | 保持现有项目结构，不新增运行时二进制；`P2PRemote.App` 仍唯一发布产物 |
| `tests/P2PRemote.WindowsIT/` | 新增（P1） | 管理员+交互桌面集成测试：T1–T5、T9–T11、锁屏/登录/用户切换/杀助手/SendSAS/关闭自启后重启不启动；带环境断言和清理逻辑（恢复显示、注销测试用户、删除测试服务），不得在普通 CI 误跑 |
| `tests/P2PRemote.AppTests` / `SelfTest` / `ProtocolIT` | 修改 | 注册新增测试；保持现有全部用例通过 |

---

## 16. 实施顺序建议（依赖关系）

1. **协议与抽象先行**：`ControlChannel` 扩展、`IHostDesktopMediaProvider`、`desktop_state`/`client_hello` 与首帧状态机、旧/新兼容单测（P0，不依赖 Windows 服务即可验）。
2. **助手桌面能力**：`InputDesktopTracker` + 桌面亲和抓屏（DXGI/GDI/重建/句柄释放）+ 输入/剪贴板/显示恢复日志（Windows IT 可先在调试入口验证）。
3. **IPC 与服务/助手骨架**：管道协议/ACL/认证、`HelperProcessLauncher`（令牌/会话）、`SessionMonitor`、`HelperSupervisor`；先跑无媒体/合成媒体联调。
4. **服务内 Host 接入**：`HostAgent`/`HostSessionRunner` 注入 IPC provider，服务网络栈 + 会话状态上线；验证无人登录在线、等待状态、旧客户端错误。
5. **SCM 安装/移除/回读与 UI**：Installer/Broker/StatusReader、设置页开关、UAC 取消/失败回滚、旧任务迁移；验证 T5/T6/T10。
6. **联调与稳测**：真实 DXGI/GDI 锁屏/登录/用户切换/助手崩溃/SAS/显示恢复/4K 性能；按第 14 节补齐 WindowsIT 与文档。
7. **自动更新对接**（后续）：按第 11.1 节契约与更新器团队联调版本目录/SCM 切换/回滚。

---

## 17. 参考与依据

- 仓库实际代码与文档（v0.2.4）：`PROTOCOL.md`、`README.md`、`design/DESIGN_SPEC.md`、`src/P2PRemote.App/*`、`src/P2PRemote.Session/*`、`src/P2PRemote.Media.Windows/*`、`scripts/windows/install-host-autostart.ps1`、`tests/*`。
- Microsoft Win32 文档：
  - `SendSAS`（服务进程调用要求）：https://learn.microsoft.com/windows/win32/api/sas/nf-sas-sendsas
  - `WTSGetActiveConsoleSessionId`、`SetTokenInformation`（TokenSessionId）、`CreateProcessAsUserW`、`OpenInputDesktop`、`SetThreadDesktop`、`SERVICE_CONTROL_SESSIONCHANGE`、`ChangeServiceConfig2`（实现时以官方文档校准）。
- 可参考但不引入代码的同业思路：`freerdp-shadow-service` 的“服务 + 会话进程”边界；本设计按其硬约束（令牌切会话/控制台助手/输入桌面跟随）用现有 .NET 组件自实现，不复制其源码。
