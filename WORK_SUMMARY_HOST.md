# 被控端 Host Agent 与双机端到端 — 工作总结（2026-12-26）

## 1. 任务范围与完成情况

| 任务项 | 状态 | 说明 / 产出 |
|---|---|---|
| 常驻被控端 Host 进程 | 完成 | 新增 `src/P2PRemote.Host`（WinExe，WPF 托盘 + 最小 UI，win-x64 自包含）：设备身份、注册/登录绑定、设备凭证校验、Punch 注册/心跳、LAN/Punch/Relay 监听、会话接受与策略；`--headless` 用于计划任务/联调；`scripts/windows/install-host-autostart.ps1` 登录自启计划任务（交互会话 Session 1+，因 DXGI 仅交互桌面可用） |
| 会话授权与准入策略 | 完成 | `HostAgent`：`off` 停止监听；`ask`（默认，不静默后台）每次入站本机弹窗确认（10s 倒计时自动拒绝，无界面拒绝）；`allow` 自动接受已授权会话。同账号免密（Punch `same_owner` / LAN token）、跨账号设备码+密码（WAN 一次性票据 / LAN Auth `/api/device/authorize`）；拒绝时控制信道 `error` 并断开 |
| 整合现有模块 | 完成 | `HostSessionRunner` 在同一 ARQ 连接整合：视频/控制（信道 0/1，DXGI + MFT 硬编优先/软编回退、显示控制、分辨率变化重建编码器）、输入（信道 2，`InputHostSession` → `SendInputInjector`）、剪贴板（信道 3，`WindowsClipboardBridge` 文本/PNG）、文件传输（信道 5，`FileTransferHost`）、端口映射（信道 7，`PortMappingHost`）；信道 4 终端未实现（日志标注，保留编号） |
| 本机信息与最小 UI/托盘 | 完成 | `HostWindow`：设备码/复制、连接密码显示/隐藏/复制/修改、在线状态、当前会话（控制端/路径/认证/对端/开始时间）、最近会话统计、Off/Ask/Allow 分段、文件根目录/剪贴板策略/LAN 模式/输入注入开关、运行日志；托盘图标（显示/断开当前会话/退出）+ 会话开始气泡；`ApprovalWindow` 确认弹窗 |
| WPF 控制端端到端 | 完成（CLI 端到端验证） | WPF 已接线登录→设备列表→远控（视频/输入/剪贴板/文件/端口映射）并通过 `--smoke-test`；真实端到端用 `P2PRemote.Client guest-e2e`（真实 MFT 解码）验证；WPF 远控窗口与 Host 的人工交互视觉/键鼠验收未做（如实记录） |
| 输入注入整合 | 完成 | 已 rebase 合并并行输入任务 `2f7d1f8`：Host 使用 `SendInputInjector`（交互桌面可用，Session 0 自动拒绝）；`--record-input` 仅测试用记录型注入器；Host UI/配置可关闭输入注入 |
| 测试与回归 | 完成 | 新增 SelfTest 2 项（Host 配置/策略、Host 会话整合端到端）→ 28/28；ProtocolIT 新增 `agent-e2e` 18 项 PASS、`cross-account` 27/27 不退化；Linux/Windows 构建 0 警告 0 错误 |
| 双机真实端到端 | 部分完成（如实标注） | 同账号真实双机（22266 Session 1 Host ↔ 32322 Session 0 CLI guest）`path=direct` 全功能 PASS；跨账号真实 LAN 回环 `path=lan auth=password` 全功能 PASS；跨账号公网票据连接/hello 通过但中继大帧 15s 内未收到首帧（限制，未写成通过） |
| 清理与推送 | 完成 | 两台 Windows 机器临时任务/进程/目录已清理，未重启、未改 Auth/Relay/frp/看门狗/防火墙/永久显示设置；rebase 后推送 main |

## 2. 新增/修改文件

```text
src/P2PRemote.Session/Host/
├── HostConfig.cs            HostConfig（身份/连接密码/准入/剪贴板/文件/端口映射/LAN/视频/输入/端点覆盖）、HostConfigStore、HostRuntimeInfo、HostApprovalRequest、HostProvisioner（登录/注册→设备→同步连接密码）
├── HostInterfaces.cs        IHostClipboardBridge、IHostMediaFactory、RecordingInputInjector（测试）、UnavailableInputInjector
├── HostSessionRunner.cs     单会话整合：视频/控制 + 输入(InputHostSession) + 剪贴板 + 文件 + 端口映射
├── HostAgent.cs             常驻核心：设备校验、Punch/LAN 接受循环、策略审批、媒体/剪贴板/输入生命周期、状态快照、配置热更新、线程池下限
├── RemoteSessionProbe.cs    控制端 E2E 探针：视频解码/渲染计数、剪贴板、文件上传下载、端口映射回显、输入事件、显示 get_state
src/P2PRemote.Media.Windows/
├── WindowsHostMedia.cs      WindowsHostMediaFactory（DXGI/GDI 抓屏、MFT 编码、WindowsDisplayController、SendInputInjector、剪贴板桥）+ WindowsClipboardBridge（P/Invoke CF_UNICODETEXT/CF_DIB ↔ PNG，仅内存）
├── P2PRemote.Media.Windows.csproj  UseWPF（PNG 编解码）
└── MftH264Decoder.cs        显式 using System.IO（UseWPF 下隐式 using 变化）
src/P2PRemote.Host/          新工程（WinExe，WPF + WinForms NotifyIcon，win-x64 自包含）
├── Program.cs / HostArguments.cs / HostLog.cs / HostHeadlessRunner.cs
├── HostViewModel.cs / HostWindow.xaml(.cs) / ApprovalWindow.xaml(.cs) / HostInfrastructure.cs
├── App.xaml(.cs) / app.manifest / P2PRemote.Host.csproj
src/P2PRemote.Session/ConnectionNegotiator.cs   LastPath/LastAuthMode/LastControllerDeviceId/LastPeerEndPoint；AcceptAsync 可选等待超时；LAN 直连时 Punch 失败继续等 LAN 15s；LAN 被拒后继续等 Punch
src/P2PRemote.Session/Lan/LanSession.cs         LanAcceptResult 携带 AuthMode
src/P2PRemote.Session/RemoteSessionController.cs hello 等待时识别控制信道 error（被控端拒绝提示）
src/P2PRemote.Client/Program.cs                 host-setup / guest-e2e 命令（与并行输入命令并存）
scripts/windows/install-host-autostart.ps1      登录自启计划任务（laofei/当前用户交互会话；-Remove 卸载）
tests/P2PRemote.SelfTest/HostAgentTests.cs      Host 配置/策略、Host 会话整合端到端
tests/P2PRemote.SelfTest/Program.cs             注册新增 2 项
tests/P2PRemote.ProtocolIT/AgentE2E.cs          HostAgent 全链路联调（同账号/跨账号/Ask/Off/LAN + 全功能信道）
tests/P2PRemote.ProtocolIT/Program.cs           注册 agent-e2e
P2PRemote.sln                                   加入 P2PRemote.Host
README.md / PROTOCOL.md                         模块树、Host 设计、Windows 步骤、4.11 验证记录、限制
```

## 3. 关键设计说明

- **进程形态**：DXGI Desktop Duplication 只能在交互桌面会话工作，Host 以登录用户交互会话（Session 1+）托盘常驻方式运行，同时承担身份/心跳/Punch/LAN 监听与会话接受；`--headless` 复用同一核心用于计划任务/联调。`scripts/windows/install-host-autostart.ps1` 创建当前用户 AtLogOn 的交互式计划任务。
- **身份与配置**：`host-setup` 或 Host UI 登录/注册账号 → 复用或创建设备 → 调用 Auth 设置/更新连接密码 → 写 `host.json`（设备凭证 + 本地展示用密码 + 策略 + 路径）；运行时仅用设备凭证校验与注册心跳，不保存账号密码。LAN 身份与信任文件与 WPF 控制端共用目录约定。
- **准入**：策略在连接建立后、采集/编码前执行；`Ask` 弹窗展示控制端设备码（LAN 已知）/对端地址、路径、认证方式，10 秒倒计时自动拒绝；拒绝发送控制信道 `error`（控制端 `RemoteSessionController` 显示「被控端拒绝连接」）。`Off` 停止监听并断开当前会话；配置热更新支持切换策略/设置。
- **常驻接受与 LAN**：`ConnectionNegotiator.AcceptAsync` 支持长等待超时保持同一 UDP socket；Punch 注册失败时继续等待 LAN 直连 15s 再重试，解决离线局域网/仅回环测试监听被中断的问题；`LastPath/LastAuthMode/LastSameOwner` 供 Host 状态与日志使用。
- **剪贴板桥**：P/Invoke 读写 Windows 剪贴板（`CF_UNICODETEXT`/`CF_DIB`），WPF 仅用于 PNG 编解码；600ms 轮询 + 一次性忽略标记防回声；敏感格式标记（`ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory`）传给协议；仅内存，不落盘、不记录内容。
- **输入注入**：整合并行任务 `SendInputInjector`（交互桌面可用、Session 0 拒绝），`InputHostSession` 负责边界校验/暂停/限额/仅计数日志；`HostSessionRunner` 不再重复读信道 2；测试使用 `RecordingInputInjector`（不触碰真实键鼠）。
- **线程池**：`HostAgent.RunAsync` 将线程池最小线程提升至 `max(16, CPU*4)`，避免软件编码占用 CPU 时 ARQ/文件/剪贴板异步任务饥饿（2 核服务器实测改善文件/剪贴板响应）。

## 4. 构建与验证结果

| 验证 | 环境 | 结果 |
|---|---|---|
| Linux 构建 | Host win-x64 / Client / SelfTest / ProtocolIT | ✅ 0 警告 0 错误 |
| Windows 完整解决方案 | 8.163.29.60:22266 `.NET SDK 10.0.403` `dotnet build P2PRemote.sln -c Release` | ✅ 0 警告 0 错误 |
| SelfTest | Linux + Windows Session 0 `--quick` | ✅ 28/28 PASS（含 Host 2 项） |
| ProtocolIT agent-e2e | Linux + Windows 本地协议桩 | ✅ 18 项 PASS（同账号直连、跨账号票据中继、错误密码、Ask 拒绝/接受、Off、LAN token、全部功能信道） |
| ProtocolIT cross-account | Linux | ✅ 27/27 PASS（不退化） |
| WPF / Host UI 冒烟 | 22266 Session 1 laofei | ✅ `SMOKE PASS` / `HOST_SMOKE PASS` |
| 双机同账号真实 E2E | Host 22266 Session 1（DXGI 2560x1600 + QSV 失败回退软编 + 剪贴板桥 + 记录输入）；Guest 32322 Session 0 后台无窗口（DXVA 硬解） | ✅ `GUEST_E2E_RESULT PASS path=direct`：50 帧解码 0 错误（fps≈6.9，2 核软编限制）、剪贴板双向、文件 128KiB 往返一致、端口映射回显一致、输入 6 条收到/注入 6、显示 get_state 正常 |
| 跨账号真实 E2E（LAN 回环） | Host 22266 Session 1（LAN 127.0.0.2:47820）；Guest 22266 Session 0 `--password ... --lan ...` | ✅ `GUEST_E2E_RESULT PASS path=lan same_owner=False auth=password`：Auth 授权通过，47 帧解码 0 错误、剪贴板双向、文件往返一致、端口映射回显、输入 6 条、显示正常 |
| 跨账号公网票据 | Guest 32322 → Host 22266 公网 Punch/Relay | ⚠️ 取票成功、`same_owner=False auth=ticket`、ARQ/hello 建立；同 NAT 直连握手超时回退中继，2560x1600 大帧在中继路径 15s 内未收到首帧（限制） |
| SendInput 可用性 | Host 22266 Session 1 默认模式，Guest 不发送输入事件 | ✅ 日志 `输入注入: Win32 SendInput 可用=True`、`输入注入就绪: Win32 SendInput`（真实注入行为见 4.10 `input-selftest`；本次为避免干扰用户桌面仅用记录型注入器验证信道 2） |
| 清理 | 22266 / 32322 | ✅ 临时计划任务/进程/目录已清理；`P2P-AuthServer`/`P2P-RelayServer`/`P2P-FrpWatchdog` 状态未变；未重启、未改防火墙/永久显示设置 |

## 5. 已知问题与限制

1. **公网中继大帧吞吐**：跨账号公网路径两机同处同一 NAT，直连握手超时回退中继后，2560x1600 首帧 15s 内未到达（日志显示主机已完成首帧编码并阻塞在发送）；小帧（控制/hello）正常。LAN 与直连路径全功能通过。需后续针对中继路径大帧窗口/重传/吞吐专项排查；现有 README 也记录同机 frp 回环中继偶发不稳定。
2. **2 核服务器软件编码性能**：22266 上 Intel QSV 硬编运行时报 `E_UNEXPECTED` 自动回退软件编码，2560x1600 仅约 2~5 fps（fps 配置 10）；测试时为降低 CPU 占用把测试配置 `fps=10, bitrate=4Mbps`。未改永久显示设置/分辨率。
3. **输入注入真实端到端**：`SendInputInjector` 已接入 Host 并在 Session 1 验证可用；为避免接管用户桌面，真实双机 E2E 使用 `--record-input`（记录型注入器）验证信道 2 收发与统计；真实注入由并行任务 4.10 `input-selftest` 覆盖。Host UI/配置可关闭输入注入。
4. **WPF 远控窗口 ↔ Host 人工视觉/键鼠验收未做**：WPF 已接线并通过冒烟，真实端到端由 CLI `guest-e2e` 验证（任务允许 CLI guest）；WPF 端输入捕获/注入本身由并行任务实现并已合并。
5. **信道 4 终端**：仍未实现，Host 会话保留编号并在日志标注；WPF 为占位 TODO。
6. **虚拟屏**：创建/激活 IddCx 虚拟屏仍为阻塞点（仅检测现有虚拟显示输出，服务器 GameViewer 活动虚拟输出可用）。
7. **Host 进程形态**：采用交互会话托盘常驻 + 登录自启计划任务，而非 Session 0 Windows 服务（Session 0 无 DXGI 输出）；未实现“服务 + 跨会话 Agent”双进程拆分。
8. **测试数据**：公网 Auth 测试账号 `host_agent_w1`、`cross_agent_w1` 及测试设备保留在服务端 `data.json`（与历史测试数据一致，未清理服务端数据）；本地 `C:\tmp\p2p-host-*` 已清理。
