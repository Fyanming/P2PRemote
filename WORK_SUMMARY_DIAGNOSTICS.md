# 客户端诊断能力工作总结（v0.2.4 热修诊断 / 面向 v0.2.5）

日期：2026-12-28
角色：客户端开发
范围：只新增诊断日志与导出能力，**不改连接行为、不改服务端、不改正式版本号（仍为 0.2.4）、不发 Release、不打 tag**。

---

## 1. 交付物

| 交付项 | 路径 / 标识 | 说明 |
|---|---|---|
| 独立采集脚本 | `scripts/windows/Export-P2PDiagnostics.cmd`、`scripts/windows/Export-P2PDiagnostics.ps1` | Win10/11 Windows PowerShell 5.1，普通权限可运行；`requires_admin=true` 项单独标注；UTF-8 with BOM（PS5.1 中文必需） |
| 诊断版 exe（工作区交付） | `artifacts/v0.2.4-diag/win-x64/P2PRemote.App.exe` | 单文件自包含 win-x64，版本标识 `0.2.4-diag`（ProductVersion=0.2.4-diag，FileVersion=0.2.4.0，仓库正式版本号仍 0.2.4）；已 rebase 到最新 main（1756569） |
| 上述 exe SHA-256 | `acedc5aeac5ac4eb2182cce5b40e3d95dd37b63679901984580175bd05bfc107`（77,697,875 bytes） | Linux SDK 10.0.100 交叉发布（与源码同源；源码在 Windows 22266 SDK 10.0.403 实测构建 0 警告） |
| Windows 22266 实测 exe（merged main） | 临时 `C:\tmp\p2p-diag2\win-diag\P2PRemote.App.exe`（已随临时目录清理） | Windows SDK 10.0.403 构建并完成 Session 1 隐藏窗口冒烟 + CLI 导出；SHA-256 `89CA52AD011599CC092B3D4C360051FA9700FAEC29E434C2C617F979973E909A`（77,545,248 bytes） |
| Windows 22266 实测 exe（诊断专项，7be215e+诊断） | 临时 `C:\tmp\p2p-diag\win-diag\P2PRemote.App.exe`（已清理） | 完成 Session 1 全量冒烟（WPF + CLI 导出 + 宿主无头日志 + 独立脚本导出）；SHA-256 `A25EDE3C9A45F8CE20F3BEADE05182B7681BC353385BF13887BFFDE1C28F1785`（77,825,430 bytes） |
| 设置页入口 | 设置 → 关于 →「导出诊断日志」按钮 | 与 CLI 共用 `DiagnosticsExporter`，后台导出到桌面 zip，Toast 显示绝对路径 |
| CLI 入口 | `P2PRemote.App.exe --export-diagnostics <zip路径或目录>`（亦支持 `export-diagnostics <path>`、`--config <host.json>` 联合使用）；`P2PRemote.Client.exe --export-diagnostics <path>` | 与设置页按钮共用同一 `DiagnosticsExporter` |
| 结构化日志实现 | `src/P2PRemote.Session/Diagnostics/DiagnosticLog.cs` | JSONL，脱敏、角色、时间戳、session、错误码；写盘失败静默不影响主链路 |
| 采集实现（C#） | `src/P2PRemote.Session/Diagnostics/DiagnosticsExporter.cs` | 与脚本保持同目录结构/同字段/同脱敏规则 |
| 自测 | `tests/P2PRemote.SelfTest/DiagnosticsTests.cs` | 脱敏规则、错误码映射、导出 zip/manifest/无泄漏/排除私钥 |

> 传输说明：191 代理到 22266 的单流带宽约 28–37 KB/s，78 MB exe 回传/上传超时；因此工作区交付 exe 由 Linux 同源发布，Windows 冒烟使用 22266 本地同源构建（同为 0.2.4-diag，构建 0 警告）。两者源码一致，仅 SDK 小版本（10.0.100 vs 10.0.403）与跨平台链接差异。
>
> 合并说明：提交时已 fetch 并 rebase 到 `origin/main`（先后经过 2756bc3、3af03a6、61ab5cc，最终 1756569：合并了自动更新签名/发布脚本、更新页视觉规范与 Session 0 自启动/桌面助手提交）。冲突解决：`RemoteViewModel.OnSessionEnded`、`SettingsViewModel`（同时保留 IAutostartService / UpdateCoordinator / HostViewModel 参数与字段）、`ShellViewModel`（传 autostart/updateCoordinator/host）、`HostAgent.ApproveAsync`（保留新版 ApprovalDecision 错误码并叠加 host_approval 诊断事件）、`RemoteSessionHost`（适配新版 StartVideoSessionLockedAsync/SendHelloLockedAsync/StreamLoopAsync，保留 host_hello_sent/first_frame_sent/video_session_end 事件）、SelfTest 注册列表；已合并保留全部能力。在 2756bc3+诊断上完成 Windows 全量构建（0 警告）、SelfTest/ProtocolIT、Session 1 冒烟与导出；最终 1756569+诊断上完成 Linux 构建、SelfTest/ProtocolIT 全过与工作区 exe 发布（注意：上游 61ab5cc 新增的 `Autostart/*` 文件在完整构建时有 24 个既有 nullable 警告，本次改动文件 0 警告，未修改上游代码）。

---

## 2. 现有日志检查结论与补齐清单

检查范围：`src/P2PRemote.Session`（ConnectionNegotiator / LanSession / PunchClient / LocalDeviceEndpoint / RelayDatagramLink / RemoteSessionController / RemoteSessionHost / HostAgent）与 `src/P2PRemote.App`（RemoteViewModel / HostLog / HostViewModel / HostHeadlessRunner）。

**检查结论（改动前）：**
- App/UI 侧只有内存日志（`RemoteViewModel.Logs` 上限 200 行、`HostViewModel.Logs`），**GUI 模式不落盘**；只有 `host --headless`/`--log-file` 才写 `host.log`。因此 v0.2.4 用户两台机器复现后本地基本没有可发回的日志。
- 已有零散自由文本日志：`[negotiate]`（LAN 发现/回退、打洞注册/探测/成功失败、回退中继、直连/中继 ARQ）、`[lan]`（query/reply/accept/reject/缓存命中）、`[punch]`、`[endpoint]`、`[host] 收到入站连接/会话结束`、`[controller] hello/解码失败`。部分行含完整设备码/账号，无稳定错误码，缺耗时与 LAN 子网/发送计数、Relay 0x01/0x03 细节、首帧耗时。

**本次补齐的结构化事件（两端角色、时间戳、session、错误码、设备码已脱敏）：**

| 要求字段 | 结构化事件（event） | 关键字段 | 位置 |
|---|---|---|---|
| 选路 LAN/WAN Direct/Relay | `connect_start` / `accept_start`、`lan_skipped`、`lan_fallback`、`fallback_to_relay`、`relay_direct_unavailable`、`route_selected`、`connect_failed` / `accept_failed` | role(controller/host/endpoint)、target_device(masked)、local_endpoint、lan_enabled、network_profile、path、auth_mode、same_owner、arq_session(0x...)、elapsed_ms、code | `ConnectionNegotiator.cs` |
| LAN 发现（发送/收到 peer、子网） | `lan_discovery_start`、`lan_discovery_result`、`lan_discovery_cache_hit`、`lan_reply_received`、`lan_reply_invalid_signature`、`lan_connect_start`、`lan_accept_received`、`lan_connect_rejected`、`lan_connect_result`、`lan_query_reply`、`lan_connect_request`、`lan_connect_accepted`、`lan_connect_rejected` | targets(组播/广播/定向广播)、subnets(iface:ip/mask→broadcast)、sent_queries、replies_received、found、peer_endpoint、policy、busy、reason、elapsed_ms | `Lan/LanSession.cs`、`Lan/UnifiedUdpTransport.cs`（`DescribeSubnets`） |
| Punch session 与结果 | `punch_register_result`、`punch_offer_received`、`punch_offer_apply`、`punch_probe_result`、`punch_request_start`、`punch_request_failed`、`punch_wait_result`、`punch_registered`、`punch_error_recv`、`punch_re_register_scheduled`、`endpoint_register_result` | punch_session、same_owner、direct_available、peer_endpoint、relay_endpoint、is_initiator、observed、elapsed_ms、server_error、code | `ConnectionNegotiator.cs`、`Punch/PunchClient.cs`、`Punch/LocalDeviceEndpoint.cs` |
| ARQ 握手结果/耗时 | `arq_handshake`（path=lan/direct/relay，ok，elapsed_ms，arq_session，失败 code）、`arq_handshake` 失败分支 | path、ok、peer_endpoint、arq_session(0x 8 位)、elapsed_ms、message | `ConnectionNegotiator.cs`、`Lan/LanSession.cs` |
| Relay ready（0x01/0x03） | `relay_wait_ready_start`、`relay_register_send`(frame=0x01)、`relay_status_recv`(frame=0x03, ok, ready, initiator)、`relay_ready`、`relay_ready_confirmed`、`relay_wait_ready_failed`、`relay_data_send_first`(0x02) | relay_endpoint、frame、send_seq、ready、initiator、initiator_side、elapsed_ms、code | `Relay/RelayDatagramLink.cs`、`ConnectionNegotiator.cs` |
| 首帧耗时 | `host_hello`、`first_video_frame`、`first_frame_sent`、`first_frame_presented`、`first_frame_timeout`、`host_hello_sent`、`video_session_end`、`session_end` | width/height、encoder/hardware、elapsed_ms、since_transport_connected_ms、path、seq、decode_ms/render_ms | `RemoteSessionController.cs`、`RemoteSessionHost.cs`、`App/ViewModels/RemoteViewModel.cs` |
| 错误码 | 所有失败事件带 `code` 字段（`DiagnosticCodes`） | 见下 | `Diagnostics/DiagnosticLog.cs` |
| 两端角色 | 每条事件含 `role`：`controller` / `host` / `endpoint`；UI/Host 自由文本日志也以 `ui_log`/`host_log` 事件落盘（脱敏） | role、message(masked) | `RemoteViewModel.HandleLog`、`App/Host/HostLog.cs` |
| 设备码脱敏 / session / 时间戳 | 所有事件 `ts`（本地时区 ISO8601）、`session`（连接尝试 8 位 id 或 `attN`；ARQ 事件 `arq_session=0x...`；Punch `punch_session`） | `device`/`target_device`/`controller_device` 均为 `******789` 形式 | `DiagnosticMask` |

**错误码（稳定字符串）：**
`LAN_NOT_FOUND`、`LAN_TIMEOUT`、`LAN_REJECTED`、`LAN_BUSY`、`LAN_SECURITY`、`LAN_ARQ_TIMEOUT`、`LAN_ARQ_FAILED`；
`PUNCH_REGISTER_TIMEOUT`、`PUNCH_REGISTER_REJECTED`、`PUNCH_REQUEST_TIMEOUT`、`PUNCH_PROBE_FAILED`、`PUNCH_TARGET_OFFLINE`、`PUNCH_RATE_LIMITED`、`PUNCH_ERROR`；
`AUTH_PASSWORD_REQUIRED`、`AUTH_INVALID_CREDENTIALS`、`AUTH_RATE_LIMITED`、`AUTH_REJECTED`、`AUTH_UNAVAILABLE`；
`ARQ_HANDSHAKE_TIMEOUT`、`ARQ_HANDSHAKE_FAILED`、`RELAY_READY_TIMEOUT`、`RELAY_ARQ_TIMEOUT`、`RELAY_ARQ_FAILED`；
`ENDPOINT_BUSY`、`ENDPOINT_REGISTER_TIMEOUT`、`HELLO_TIMEOUT`、`FIRST_FRAME_TIMEOUT`、`RENDER_ERROR`、`NETWORK_UNREACHABLE`、`CONNECT_TIMEOUT`、`UNKNOWN_ERROR`。

**日志落盘：**
- 路径：`%LocalAppData%\P2PRemote\logs\p2premote-YYYYMMDD.log`（JSONL；可用 `P2PRemote_DIAG_LOG_DIR` 覆盖，`P2PRemote_DIAG_LOG=0` 关闭）。
- 单文件 ≥8MB 自动重命名轮转；保留 7 天；写失败静默，不改变连接/UI 行为。
- 选路相关既有自由文本关键字（`LAN 直连成功`、`打洞注册成功`、`打洞成功`、`中继` 等）保持原样，兼容既有测试断言。

---

## 3. 导出能力（脚本与客户端共用同一采集规范）

**采集目录结构（zip 内）：**
```
summary.txt                    脱敏摘要（系统/进程/配置/网络/端口防火墙/连通性/采集告警）
manifest.txt                   文件清单（relative path / bytes / sha256；排除项声明）
app/version.txt                版本、OS、.NET/PS 版本、机器名、脱敏用户、管理员标记、会话、时间
app/processes.txt / .json      P2PRemote* 进程：名称/PID/角色/会话/启动时间/路径/文件版本/脱敏命令行
config/*.masked.json           host.json / settings.json / session.json / lan_trust.json（脱敏）
config/config-summary.txt      host 配置摘要（设备码脱敏、密码是否设置布尔、策略/LAN/端点）
config/excluded.txt            排除项说明
logs/*.log (≤50MB)             最近日志（结构化日志 + host.log + 其它 .log/.txt），逐行脱敏
logs/README.txt                日志采集说明（总数/上限/脱敏/来源）
network/interfaces.txt         IP/子网掩码/前缀/广播/网关/DNS/DHCP/网络位置（枚举失败自动 PowerShell/ipconfig 回退）
network/routes.txt             IPv4 路由
network/network-profile.txt    Get-NetConnectionProfile
network/proxy.txt              netsh winhttp show proxy
ports/udp-47820.txt            47820/3478/63187 与 P2PRemote 进程占用 UDP 端点；非管理员 netstat 兜底；requires_admin=true elevated=...
ports/firewall-rules.txt       P2PRemote / 47820 相关防火墙规则 + netsh advfirewall state（查询失败标注需管理员）
ports/firewall-profiles.txt    各防火墙配置文件状态
connectivity/dns.txt           域名解析 + 本地时间
connectivity/auth-http.txt     GET http://8.163.29.60:10163/api/meta（取状态/延迟/Date 时钟偏差，不带凭据）
connectivity/auth-tcp.txt      TCP 10163 连通性/耗时
connectivity/punch-udp.txt     UDP 3478：发送 heartbeat（dummy device 000000000，不注册/无凭据），期待 heartbeat_ack；另附 ICMP
connectivity/relay-udp.txt     UDP 63187：发送 0x01 登记一次性 `ppr-diag-*` session，期待 0x03（ready=1）；服务端 120s 空闲清理；不影响真实会话
connectivity/summary.txt       连通性摘要
```

**脱敏规则（C# 与 PS 脚本一致）：**
- 密钥类字段（`password/passwd/token/ticket/secret/device_secret/account_token/connection_password/authorization/signature/privatekey/cookie/credential`）→ `<redacted>`（JSON 递归处理，日志 key=value 与长十六进制 ≥32 位/长令牌 ≥48 位也替换）。
- 设备码：保留后 3 位，其余 `*`（`123456789` → `******789`）；JSON 中 `device_id` 及 6+ 位数字属性名同样处理；日志中 9 位数字整体脱敏。
- 账号：保留首尾（`laofei` → `l***i`；2 位 `a*`；1 位 `*`）；JSON `username/user/account/owner`、日志 `账号=/username=/account=/owner=` 以及路径 `C:\Users\<user>` / `/home/<user>` 均脱敏。
- **明确不采集**：`lan_identity.json`（Ed25519 种子/私钥）、屏幕画面、剪贴板内容、文件传输内容。
- 日志总量上限 50MB：按修改时间从新到旧采集，超出部分取文件尾部完整行并在文件头标注 truncated。

**独立脚本用法：**
```bat
:: 双击或命令行：默认输出到桌面
Export-P2PDiagnostics.cmd

:: 指定输出目录 / 指定 zip / 自动化不暂停
Export-P2PDiagnostics.cmd -OutputDirectory C:\tmp
Export-P2PDiagnostics.cmd -OutputPath C:\tmp\diag.zip -NoPause
:: 可指定自定义配置：-ConfigPath C:\path\host.json
```
脚本打印 `ZIP: 绝对路径`、大小与文件清单；非管理员时 UDP 端点/防火墙各项仍输出但标注 `requires_admin=true elevated=False` 及采集告警。

---

## 4. 用户操作步骤（两端各跑一次）

1. **先升级到诊断版（推荐，两端都替换）**：退出正在运行的 P2PRemote（托盘右键退出），用 `P2PRemote.App.exe`（0.2.4-diag）替换原 v0.2.4 程序并启动；「设置 → 关于」应显示 `v0.2.4-diag`。
2. **复现问题**：保持两端运行，从控制端发起一次连接（等待出现失败/超时提示）。
3. **两端各导出一次（二选一）**：
   - 设置 → 关于 → 点击「导出诊断日志」，等待 Toast 显示 `诊断日志已导出：<绝对路径>`（默认桌面 `P2PRemote-Diag-<机器名>-<时间>.zip`）；
   - 或命令行：`P2PRemote.App.exe --export-diagnostics C:\tmp\diag.zip`；
   - 或在现有 v0.2.4（未升级）上：直接运行 `Export-P2PDiagnostics.cmd`（若要导到指定目录：`Export-P2PDiagnostics.cmd -OutputDirectory C:\tmp`），把终端打印的 ZIP 绝对路径发回即可。**注：v0.2.4 GUI 未持久化日志，脚本只能收集现有 host.log（如有）；诊断版会写结构化日志，定位根因必须优先使用 0.2.4-diag。**
4. 把两端生成的 zip（或终端打印的路径对应文件）发回开发；zip 内 `summary.txt` 与 `logs/` 即可定位。**不会包含密码/token/票据/完整设备码、屏幕、剪贴板、文件内容。**
5. 预期输出：zip 位于桌面/指定路径；打印绝对路径与文件列表；`summary.txt` 含 `app_version=0.2.4-diag`、脱敏设备码 `******xxx`、网络接口（IP/掩码/网关）、UDP 47820 监听/防火墙（或需管理员标注）、Auth/Punch/Relay 连通性结果；`logs/p2premote-*.log` 含 `lan_discovery_start`（targets/subnets）、`punch_offer_received`（punch_session）、`arq_handshake`、`relay_register_send`(0x01)/`relay_status_recv`(0x03)/`relay_ready`、`route_selected`/`connect_failed`（含 code）及首帧 `first_frame_presented`/`first_frame_timeout`。

---

## 5. 验证记录

| 项目 | 环境/方式 | 结果 |
|---|---|---|
| Linux Release 构建（App/Client/SelfTest/ProtocolIT win-x64/AnyCPU） | .NET SDK 10.0.100（诊断改动之初在 7be215e 上全 0 警告；最终 rebase 61ab5cc 后 0 错误，本次改动文件 0 警告，上游 Autostart 新文件含 24 个既有 nullable 警告） | ✅ 0 错误 |
| Linux SelfTest `--quick` | 含新增 2 项诊断测试 | ✅ 全部 PASS（含诊断脱敏/错误码映射、诊断导出 zip/manifest/脱敏/排除私钥；既有 ARQ 丢包用例首次偶发 30s 超时，重跑全部 PASS，属既有已知偶发） |
| Linux ProtocolIT | `cross-account` / `agent-e2e`（本地桩） | ✅ 全部 PASS（`CROSS_ACCOUNT_RESULT PASS`、`AGENT_E2E_RESULT PASS`，无回归） |
| Windows 完整解决方案构建 | 8.163.29.60:22266，.NET SDK 10.0.403（最终源码） | ✅ **0 警告 0 错误** |
| 诊断版发布（0.2.4-diag） | 22266 `dotnet publish -p:Version=0.2.4-diag ... PublishSingleFile=true` | ✅ `P2PRemote.App.exe` 77,825,430 bytes；`ProductVersion=0.2.4-diag`、`FileVersion=0.2.4.0`；SHA-256 `A25EDE3C...8F1785`；0 警告 |
| Session 1 隐藏窗口 WPF 冒烟 | 22266 Session 1（laofei，普通权限，临时计划任务 Interactive/Limited，`-WindowStyle Hidden`）运行 `--smoke-test` | ✅ `SMOKE PASS`（exit 0；含 SettingsView tab 0..3 新按钮绑定、RemoteWindow、首帧等待回归） |
| Session 1 CLI 导出 | 同上 `P2PRemote.App.exe --export-diagnostics`（默认配置与 `--config <temp host-test.json>` 各一次） | ✅ exit 0；26 / 39 个条目；包含全部要求的目录/文件；`summary.txt` 与 manifest 显示 `0.2.4-diag`；`******789` / `l***t` / `<redacted>` 生效 |
| Session 1 宿主结构化日志 | `--config <temp host.json> host --headless --seconds 6`（端点指向 127.0.0.1:9，不触达生产） | ✅ exit 0；生成 `p2premote-20261228.log`；包含 `host_listen_start`（device=******789、lan_enabled、network_profile）、`punch_register_result`、`endpoint_register_result`(code `PUNCH_REGISTER_TIMEOUT`)、`host_log`（账号/设备脱敏）；`host-test.log` 原文件导出后逐行脱敏 |
| Session 1 独立脚本 | 同一 Session 1 普通权限（elevated=False）执行 `Export-P2PDiagnostics.ps1 -OutputPath ... -NoPause` | ✅ exit 0；39 个条目；zip 条目使用 `/` 分隔（Linux `unzip` 无警告）；`network/interfaces.txt` 含 IP/子网/网关/路由/网络位置；`ports/udp-47820.txt` 含 `requires_admin=true elevated=False` 与当前 P2PRemote 进程 UDP 端点；`summary.txt`/日志路径账号脱敏 |
| 脱敏泄漏扫描 | 对三种 zip 全文扫描测试敏感串 `test_secret_123456`、`TestPass#123`、`laofei_test`、`123456789` 及 `lan_identity` 私钥串 | ✅ 全部 `False`（未泄漏）；同时确认 `******789`、`l***t`、`<redacted>` 存在；`lan_identity.json` 未进入 zip |
| 真实服务端连通性探测 | 22266 上脚本使用默认端点（8.163.29.60 / 47.114.87.165） | ✅ `auth_http reachable=True status=200 126ms`（clock skew -0.6s）、`auth_tcp connected=True 53ms`、`punch_udp response=heartbeat_ack 17ms`、`relay_udp response_frame=0x03 {"ok":true,"ready":1,"initiator":true} 81ms` |
| 合并 main 后复验（2756bc3 + 诊断） | Linux 构建 + SelfTest + ProtocolIT；Windows 22266 `dotnet build P2PRemote.sln -c Release` / publish / Session 1 隐藏窗口 | ✅ Windows `0 警告 0 错误`（69s）；Linux 0 警告；SelfTest 全过（含更新 8 项 + 会话暂停 2 项 + 诊断 2 项）、ProtocolIT `CROSS_ACCOUNT_RESULT PASS` / `AGENT_E2E_RESULT PASS`；Session 1 `SMOKE PASS`（`SettingsView tab 0..4 OK`、`UpdatePage OK`）且 `--export-diagnostics` exit 0（26 条目、`summary_has_diag_version=True`、`has_redacted=True`） |
| 清理 | 22266 | ✅ 已注销临时任务 `P2PDiagSmoke`/`P2PDiagMerge`、删除 `C:\tmp\p2p-diag` 与 `C:\tmp\p2p-diag2` 及测试生成的 laofei 结构化日志；未动服务端服务/frp/防火墙/显示设置；未重启 |

---

## 6. 已知限制与说明

1. **v0.2.4 旧 GUI 无持久化日志**：旧版用户不升级仅运行脚本，只能采集配置文件、网络/端口/防火墙/连通性与可能存在的 `host.log`；重要字段（选路/LAN/Punch/ARQ/Relay/首帧）需使用 `0.2.4-diag` 复现才能进入结构化日志。这是 v0.2.4 既有缺口，本次已在诊断版补上。
2. **跨平台发布 exe 与 Windows 实测 exe 的字节差异**：受 191 代理到 22266 带宽限制（单流 28–37 KB/s，78MB 回传不可行），工作区 exe 为 Linux 同源 0.2.4-diag 发布；Windows 冒烟使用 22266 本地构建的同源 0.2.4-diag。两者版本标识/源码一致，SHA-256 分别记录见 §1。
3. **连通性探测副作用**：Punch 探测只发 `heartbeat`（无效设备码，不注册、不影响在线表）；Relay 探测发送一次 0x01 登记临时 `ppr-diag-*` session，服务端 120 秒空闲自动清理；均不携带任何真实凭据，不修改服务端状态机。
4. **管理员项**：`Get-NetUDPEndpoint`/`Get-NetFirewall*` 在普通权限下可能失败，报告显式标注 `requires_admin=true elevated=False` 并回退 `netstat`/`netsh`；如需完整防火墙规则可用管理员运行脚本（非必需）。
5. **日志脱敏边界**：脚本/导出按字段名、设备码形态、账号对与用户目录路径做脱敏；不采集屏幕/剪贴板/文件内容与 `lan_identity.json`。若日志消息中出现非约定格式的私有串（例如自定义设备名中的敏感信息），仍可能被保留；`device_name` 仅作为机器名保留。
6. **未改动**：连接协议/选路/超时/重试/服务端均未改变；既有测试日志关键字保持兼容；仓库正式版本仍 0.2.4，未发 Release、未打 tag。
7. **本次未验证项**：4K60 真实双机长稳（与本任务无关）；设置页按钮的鼠标点击视觉验收（受 Session 1 隐藏窗口限制，改为冒烟实例化 + CLI 共用逻辑验证；导出逻辑已由 CLI/脚本实测）。
