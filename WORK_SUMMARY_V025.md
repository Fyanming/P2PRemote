# v0.2.5 连接修复工作总结

> 基线：main `58bdc4f`（诊断导出交付）；工作分支已 rebase 到最新 origin/main。不发 Release、不打 tag、不改服务端。

## 修复范围落地

### 1) LAN 启用引导（Public + auto 不再静默关闭）
- `LanNetworkProfile.Resolve` 新增 `LanEffectiveState`：`Public + auto` 返回 `Enabled=false, DisabledByPublicNetwork=true, Reason=auto_public, StatusText="LAN 直连已关闭（网络位置=公用）"`；Private/on/off/admission_off 均有明确文案；Public+on 提示需放行 UDP 47820 本地子网。
- 被控端 `HostViewModel` 新增 `LanStatusText/LanDisabledByPublic/HasLanWarning/LanWarningText/LanConflictHint` 与 `LanStateChanged`；10s 轮询 + `NetworkChange` 事件监听，网络位置变化自动重建监听（本地 Agent `RestartListener()` 或服务 `NotifyConfigChanged()`）。
- 托盘菜单新增 LAN 状态项（警告色），与 HostView/SettingsView 同步显示「LAN 直连已关闭（网络位置=公用）」。
- 设置页 LAN 卡片新增告警区：`一键启用 LAN 直连`（先弹确认框，再 UAC 提权装规则并切 `lan_mode=on`）、`打开 Windows 网络设置`、`刷新网络状态`；修改 LAN 模式/网络位置/绑定后无需重启即可重建 LAN 端点（`HostAgent.ReloadConfig` 检测 LAN 配置变化：写 `lan_rebuild_requested` 并 `CancelListener()`，监听循环按新配置重建）。
- `HostAgent.RunAsync` 启动监听时记录 `host_listen_start`（含 `lan_effective_enabled/lan_status/subnet_conflicts`）；`WatchLanProfileAsync` 每 3s 检测 profile 变化，写 `lan_profile_changed` 并触发重建。

### 2) 防火墙
- 重写 `scripts/windows/install-lan-firewall.ps1`（UTF-8 BOM）：
  - `-Profile Current|Private|Public|All`（默认 Current，用 `Get-NetConnectionProfile` 映射当前 Profile）
  - Public 规则 `P2PRemote LAN Direct (UDP 47820, Public, LocalSubnet)`，`-RemoteAddress LocalSubnet`；Private/Domain 同样按 Profile 创建
  - `-ProgramPath` 额外创建程序规则 `P2PRemote App LAN Direct (UDP 47820, <Profile>...)`
  - `-Remove` 删除规则；需管理员校验；输出 `PROFILES=` / `INSTALLED=` / `REMOVED=`
- 新增 `LanFirewallService.cs`：检测当前网络 Profile 与已安装规则；应用内一键启用走 UAC（`Verb=runas`，用户确认后调用，取消码 1223 识别为 Cancelled；结果写诊断事件 `firewall_install_result`）。规则命名与 PS 脚本一致。

### 3) 绑定与发现
- `UnifiedUdpOptions.ExclusiveAddressUse`；非 `ReuseAddress` 时 Windows 上设 `ExclusiveAddressUse=true`，绑定失败抛 `LanPortInUseException`（`LAN_PORT_IN_USE` / `LAN_PORT_BIND_FAILED`，明确提示端口被占用）。
- 发现报文按活动接口发送：`DescribeActiveInterfaces()` 枚举活动 IPv4 接口，逐接口发送子网定向广播（去重）+ 通过 `IP_MULTICAST_IF`（先 bytes 后 ifindex 兜底）发送组播；无接口或全部失败回退 `255.255.255.255`。
- 同网段多网卡检测 `FindSameSubnetConflicts()`，写入 `lan_discovery_start.subnet_conflicts` 与 `lan_subnet_conflict` 事件，UI 显示 `LanConflictHint`。

### 4) 超时与错误码（不再与 Auth 1200ms 共用）
- 预算拆分：ARQ 握手 5s（`LanConstants.ArqHandshakeTimeoutMs = 5000`、LAN host `AcceptTimeoutMs = 5000`）、Ask 确认 10s（`HostAgent.DefaultApprovalTimeout = 10s`）、首帧 15s（首帧状态机由收到 HostHello 起计时，避免与 Ask 10s 叠加）。
- 新增 `ConnectionErrors.cs`：`ConnectionTimeoutException(Code, Path, BudgetMs)`、`HostErrorException(Code, Retryable)`。
- 错误码区分：`RELAY_ARQ_TIMEOUT` / `RELAY_ARQ_FAILED` / `RELAY_READY_TIMEOUT` / `LAN_ARQ_TIMEOUT` / `ARQ_HANDSHAKE_TIMEOUT` / `LAN_ACCEPT_TIMEOUT` / `LAN_PORT_IN_USE` / `APPROVAL_TIMEOUT` / `APPROVAL_DENIED` / `APPROVAL_UNAVAILABLE` / `FIRST_FRAME_TIMEOUT` 等；`DiagnosticLog.FromException`/`NormalizeHostErrorCode` 统一映射。
- `RemoteViewModel` 对 `HostErrorException` / `ConnectionTimeoutException` / `LanPortInUseException` 给出可区分 UI 文案，失败卡片新增「错误码：XXX」显示；`controller.ErrorReceived` 带 code 时走统一错误处理。
- Ask 弹窗可见性：`ApprovalWindow` 增加 `ShowInTaskbar=True ShowActivated=True`，Loaded 时恢复 Normal/Activate/Focus（Topmost 保持）。

### 5) 日志
- 新增 `RollingTextLog`：默认写 `%LocalAppData%\P2PRemote\logs\<name>.log`，5MB 轮转保留 3 份，写入前脱敏。
- GUI 默认落盘滚动日志：`HostLog` 默认写 `host.log`，`RemoteViewModel` 追加 `client.log`；同时继续写结构化 JSONL（`p2premote-YYYYMMDD.log`）。
- 关键事件覆盖：`route_selected`、`lan_discovery_start`/`lan_subnet_conflict`、`punch_*`、`arq_handshake_*`、`relay_ready`、`first_frame_*`（含 `since_hello_ms`）、`host_error_sent`、`firewall_install_result`、错误码。
- 诊断导出保留并增强：`DiagnosticsExporter` config-summary 增加 `lan_effective_status` / `lan_firewall_hint`。

### 6) 版本/构建/测试
- `P2PRemote.App.csproj` 版本 `0.2.5`（0 个本次新增构建警告；App 构建仍有上游 Autostart/更新既有 nullable/IL3000 警告）。
- SelfTest 新增 `LanV025Tests.cs` 并注册 4 项：LAN 有效状态与文案、UDP 独占绑定冲突、超时/被控端错误映射、滚动日志轮转与脱敏。
- Linux 自测：`SelfTest --quick` 全过（含新增 4 项）；`ProtocolIT cross-account` / `agent-e2e` 全 PASS；构建 SelfTest/ProtocolIT 0 警告 0 错误。
- Windows 8.163.29.60:22266 Session 1（laofei）隐藏窗口 smoke：App `SMOKE PASS`、host `HOST_SMOKE PASS`；诊断 CLI 导出 exit=0（26 条目、`has_version_025=True`、脱敏命中）；两个 PS 脚本语法 parse errors=0。测试后已清理临时任务/目录/日志。

## 产物

- 工作区 exe：`artifacts/v0.2.5/win-x64/P2PRemote.App.exe`
  - 大小：77,750,291 字节
  - SHA-256：`b217afdcd31530158554132e68dcd2eea33363f894a48fee40ba5b1e13313009`
  - FileVersion 0.2.5.0 / ProductVersion 0.2.5
- Windows 22266 构建发布 exe（最终 rebase 后源码，Session 1 smoke 用）：`C:\tmp\p2p-v025\win-v025\P2PRemote.App.exe`（测试后已清理）
  - 大小：77,743,703 字节；SHA-256：`E7C2180A3DBE34387CC59B94E240A00F90F187EB0573C95D46C45908CAC78B4C`

## 合并基线附带修复
- rebase 到 origin/main 后发现 `UpdatePage.xaml`、`AutostartSettingsCard.xaml`、`RemoteDesktopStates.xaml` 三个模板型 ResourceDictionary 引用了 App.xaml 顶层的 `BoolToVis/InvBoolToVis/NotNullToVis/StringEqualsToVis`，WPF 加载 DataTemplate 时无法回溯导致 XamlParseException；已在各自字典内补充本地 converter 声明。
- `RemoteDesktopStates.xaml` 中 `Brush.GlassBorder` 键不存在（实际为 `Remote.GlassBorder`），会触发 `{DependencyProperty.UnsetValue}` 作为 BorderBrush 异常；已修正。

## 遗留风险 / 未验证项
- 应用内「一键启用」实际 UAC 提权 + 防火墙规则安装未在共享 GPU 机执行（避免修改机器防火墙），仅做脚本语法检查与代码审查；需测试工程师在目标机验证 UAC 流程与规则生效。
- `LanFirewallService` 结果通过临时文件回传、取消码 1223 识别为 Cancelled，尚未在真实交互桌面人工点选验证。
- 多网卡同网段场景仅实现检测与提示，未在真实多网卡同网段环境验证广播/组播选路。
- 4K60、长稳/公网 60fps 带宽、精确码率等历史遗留项本次未涉及。
- 本次未改服务端；未发 Release、未打 tag。
