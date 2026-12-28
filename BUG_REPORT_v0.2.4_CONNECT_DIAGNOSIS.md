# P2PRemote v0.2.4 仍无法连接：根因/假设清单与诊断规范

- 日期：2026-12-28
- 前提：两端均为 v0.2.4（版本提交 `7be215e`，exe SHA-256 `5c47e5edb2c4ad29372fe1913491a593217f8889258296ab59fe4cfd3bf35f18`）
- 排查方式：只读代码（`git show 7be215e:...`）、只读线上日志、只读检查验证机（433698317）配置/网络/防火墙；未改动代码、未改服务端、未改验证机配置/网络/防火墙、未重启/未接管桌面
- 对比/基线：`54a88e2`(v0.2.3) → `a3a54ee`(修复) → `ee55334`(文档) → `7be215e`(v0.2.4)

---

## 0. 结论摘要（先看这里）

1. **v0.2.4 已包含 a3a54ee 修复，不是旧 token 回归。**
   - 源码链：`7be215e` 父提交 `ee55334`，`ee55334` 父提交 `a3a54ee`，`a3a54ee` 父提交 `54a88e2`。
   - 验证机 `433698317` 上运行中的 `C:\Users\LaoFei\Downloads\P2PRemote.App(4).exe`：FileVersion `0.2.4.0` / ProductVersion `0.2.4`，SHA-256 与用户提供值**完全一致**；进程 PID 51216，启动于 `2026-12-28 19:29:14`。
   - 代码特征均在 v0.2.4 树中：`HostAgent.cs:609 AccountToken`、`LocalDeviceEndpoint.cs:80-123 MergeLanOptions`、`ConnectionNegotiator.cs:243 _lan ?? endpoint.LanOptions`、`HostAgent.cs:75-76 Shared 信任/缓存`。

2. **LAN Direct 本次不是“进到发现后 token 丢失”，而是根本没有启用/没有监听 UDP 47820（已在控制器 433698317 上证实）：**
   - 网络位置：`2506-5G 以太网` = **Public**、`2506-5G WLAN` = **Public**（`Get-NetConnectionProfile`）。
   - 配置：`host.json` 的 `lan_mode = auto`、`settings.json` 的 `LanMode = auto`；`lan_bind_address = 0.0.0.0`、`lan_port = 47820`、`lan_admission_policy = same_account_and_device_code`、`access_policy = allow`。
   - 代码：`LanNetworkProfile.IsLanEnabledByDefault(Public) = false`（`LanNetworkProfile.cs:23-24`、`:103`），因此 `HostAgent.BuildLanOptions` / `RemoteViewModel.BuildLanOptions` 均返回 null，控制端日志会打印 `[ui] LAN 直连已关闭（网络位置=Public，模式=auto）`，端点以 `EnableLan=false` 创建。
   - 运行时铁证：PID 51216 的 UDP 端口只有 `0.0.0.0:59587-59591` 五个随机端口（端点 + 2 个在线信标 + 2 个探测），**没有 47820**；`Get-NetUDPEndpoint -LocalPort 47820` 为空。
   - 防火墙铁证：`Get-NetFirewallPortFilter` 无 UDP 47820 规则，`Get-NetFirewallApplicationFilter` 无 P2PRemote 规则；Domain/Private/Public 均 Enabled、入站默认 Block。仓库脚本 `scripts/windows/install-lan-firewall.ps1` **不会自动安装**，且只添加 `-Profile Private` 规则。即使把 `LanMode` 改成“开启”，Public 网络下入站仍会被防火墙拦截。
   - 结论：**控制器侧 LAN 从未发起**；19:29 直接走 WAN Punch 是预期结果。目标机 458495924 是否同样 Public/auto/无防火墙规则需按第 6 节在其上确认（大概率相同）。

3. **Relay 信令与转发链路正常，失败发生在 Relay `ready=2` 之后（约 10–15 秒会话被释放），需客户端日志/UI 文案区分三种情况：**
   - 今日 19:29–19:30 三次尝试（控制器 433698317 → 目标 458495924）：
     - Punch 三次 `connect` 全部接受：`auth=same_owner`，**无 `connect rejected (source mismatch)`、无 `connect denied`、无限速**（punch.log 第 3350/3351/3353 行）。
     - Relay 三个 session（`82198aff`、`8d4e4858`、`d007438e`）均两侧登记 `ready=2`（relay.log 第 166731-166762、166798-166804、166923-166952 行），随后约 10–20 秒内停止保活，120–150 秒后被清理（第 167144/167228/167325 行）。
   - 在验证机（用户网络内）实测公网 Relay `0x01/0x02` 双向转发正常，回包源地址确为 `8.163.29.60:63187`。
   - 服务端无法区分以下三种客户端原因：**ARQ 握手 10s 超时** / **被控端 Ask 确认 10s 超时拒绝** / **ARQ 已建立但首帧 15s 超时**。三者都会让 Relay 会话在 ~10–15s 结束。需要客户端 UI 错误文案/日志（见第 4、5 节判定表）。
   - `P2P_PUNCH_BIND_SOURCE=1` 仍在 `start-punch.bat` 中启用，但今日 19:29 尝试**没有** source mismatch 拒绝；仅 09:50 有一条 `device=458495924` 的 heartbeat mismatch（punch.log 第 2770 行），不在本次窗口，**不是本次根因**。

4. **首要行动**：在两端按第 6 节采集信息（尤其目标机 458495924 的 exe 哈希、网络位置、`host.json/settings.json` 的 `lan_mode`、UDP 47820 监听、防火墙规则、Host 侧日志/是否弹出确认框、控制器错误卡片原文）。若要让 LAN 直连生效，需两端同时满足：网络位置 Private（或显式 Public 防火墙规则）+ 放行入站 UDP 47820 + `LanMode=开启`（或 Private+auto）+ **重启 App**。

---

## 1. 本次取证范围与线上证据

### 1.1 验证机（433698317）只读检查结果

| 项目 | 值 |
|---|---|
| 运行进程 | PID 51216，`C:\Users\LaoFei\Downloads\P2PRemote.App(4).exe`，启动 2026-12-28 19:29:14，运行账号 `DESKTOP-DTQG6M1\LaoFei` |
| 文件版本 | FileVersion `0.2.4.0`，ProductVersion `0.2.4` |
| SHA-256 | `5c47e5edb2c4ad29372fe1913491a593217f8889258296ab59fe4cfd3bf35f18`（与用户提供一致） |
| 本机设备 | `device_id=433698317`（laofei，DESKTOP-DTQG6M1）；`account_token` 长度 48、`device_secret` 长度 48、`connection_password` 空 |
| host.json | `lan_mode=auto`、`lan_admission_policy=same_account_and_device_code`、`lan_bind_address=0.0.0.0`、`lan_port=47820`、`lan_extra_discovery=[]`、`lan_include_loopback_interfaces=false`、`access_policy=allow` |
| settings.json | `LanMode=auto`、`LanAdmissionPolicy=same_account_and_device_code`、`ConfirmBeforeControl=False`、Fps=60、HardwareAcceleration=True |
| 网络位置 | `2506-5G 以太网`：Public / Internet；`2506-5G WLAN`：Public / Internet |
| IPv4 | 以太网 `192.168.1.182/24`、WLAN `192.168.1.122/24`，网关 `192.168.1.1`；另有 3 个 `169.254.x`（本地连接*1/*2、蓝牙） |
| 运行中 UDP | `0.0.0.0:59587/59588/59589/59590/59591`（5 个）；**无 47820** |
| 防火墙 | 三 Profile 均 Enabled、DefaultInboundAction=NotConfigured（默认阻止）；**无 UDP 47820 规则、无 P2PRemote 程序规则** |
| Auth 可达性 | `GET http://8.163.29.60:10163/api/meta` 200，单次耗时约 145ms |
| ARP | 同网段见 `192.168.1.195`（Stale）等；ICMP ping 未通（可能被对端防火墙拦截，不能据此判断不在线） |

### 1.2 Punch 日志（47.114.87.165 `C:\p2p-punch\logs\punch.log`）

- 今日用户尝试（19:29–19:30）：
  - 第 3350 行：`connect session=82198aff... src=433698317(39.186.46.183:3632) dst=458495924(39.186.46.183:3682) auth=same_owner e2e=false`
  - 第 3351 行：`connect session=8d4e4858...`（同上 src/dst）
  - 第 3353 行：`connect session=d007438e...`（同上 src/dst）
- 全窗口无 `connect rejected` / `connect denied` / `connect rate limited` / `register rate limited`。
- 今日唯一来源不匹配：第 2770 行 `[Punch] heartbeat source mismatch rejected device=458495924 ip=39.186.46.183 need_register`（约 09:50，早于 19:27 升级/启动），之后设备重新注册并在线。
- 截至 19:44，`online devices: 2` 持续，说明两端 App 均在运行并保持心跳。

### 1.3 Relay 日志（8.163.29.60 `C:\p2p-relay\logs\relay.log`）

| session | 两侧登记 | 登记行号 | 保活情况 | 120s 空闲清理行号 |
|---|---|---|---|---|
| `82198aff` | a(50822)/b(50823) 均 `ready=2` | 166731-166762 | a/b 各约 3-4 次后停止（~10–15s） | 167144 |
| `8d4e4858` | a/b 均 `ready=2` | 166798-166804 | 仅初始突发，无 +10s 保活 | 167228 |
| `d007438e` | a(57747)/b(57748) 均 `ready=2` | 166923-166952 | a 有 +10s 保活，b 无 | 167325 |

- 三次均为两侧登记成功 `ready=2`，**不是“中继注册失败/ready 超时”**（否则每侧会 500ms 重试约 20 次）。
- 会话在 ready 后约 10–15 秒停止保活（由保活次数与日志行速率估算，行速率约 2.4–2.8 行/秒），随后 120–150s 被清理。
- 另：relay.log 已被 `ppr-presence-*` 在线探测会话刷到约 16.8 万行/10MB，属日志噪声，未见与业务 session 冲突。

### 1.4 在验证机上的 Relay 公网实测

在 433698317 上用 Node 起两个临时 UDP socket（同 NAT 下），经公网 `8.163.29.60:63187` 登记同一随机 session：两侧 `ready=2`，A→B、B→A 原始 payload 双向收到，回包源 `8.163.29.60:63187`。测试文件已删除，会话自动过期。说明**用户网络/NAT/防火墙不拦截 Relay 数据面**。

---

## 2. v0.2.4 发布内容核验（是否含 a3a54ee）

| 核验项 | 结果 |
|---|---|
| 版本提交 | `7be215e` = `chore(release): v0.2.4`，仅改 `Directory.Build.props`、`P2PRemote.App.csproj`（0.2.3→0.2.4）、`SettingsViewModel.VersionText` 默认值 |
| 父提交 | `ee55334`（仅新增 `WORK_SUMMARY_V023_LAN_FIX.md`）→ 父 `a3a54ee`（代码+测试修复）→ 父 `54a88e2`（v0.2.3） |
| 文件版本 | 7be215e 源码 `Version=0.2.4`、`AssemblyVersion=0.2.4.0`、`FileVersion=0.2.4.0`；验证机 exe 实际 `0.2.4.0/0.2.4` |
| exe 哈希 | 验证机 exe SHA-256 与用户提供的 `5c47e5ed...f35f18` 完全一致 |
| 代码特征 | `HostAgent.cs:75-76` Shared 信任/缓存、`:437` 复用端点 MergeLanOptions、`:609` AccountToken；`LocalDeviceEndpoint.cs:80-123` 字段合并；`ConnectionNegotiator.cs:243` `_lan ?? endpoint.LanOptions`；测试 `SelfTest/Program.cs:54/653`、`HostAgentTests.cs:76-150`、`AgentE2E.cs:318/320/366/373` 均在树中 |
| 运行时旁证 | 本次 LAN 失败原因是“LAN 被策略关闭，从未绑定 47820”，不是 v0.2.3 的“已进入 LAN 发现但因 AccountToken 为空回退”；v0.2.4 的 `_lan ?? endpoint.LanOptions` 与 BuildLanOptions token 修复不会改变“Public+auto 关闭 LAN”的行为 |

> 说明：目标机 458495924 的 exe 无法从本沙箱直接读取，需用户按其上第 6 节命令复核哈希/版本；本报告不假设其为旧版。

---

## 3. 真实双机 LAN（非回环）静态审查

### 3.1 绑定地址与端口

- `HostConfig.LanBindAddress` 默认 `"0.0.0.0"`（`HostConfig.cs:129`），`LanPort=47820`（`:132`）；`LocalDeviceEndpoint.BuildUdpOptions` 在 LAN 启用时 `BindAddress=lan.BindAddress, Port=lan.Port, EnableLan=true, ReuseAddress=lan.ReuseAddress, LanPort=lan.Port`（`LocalDeviceEndpoint.cs:139-165`），LAN 未启用时 `BindAddress=Any, Port=0, EnableLan=false`（`:144-150`）。
- 验证机配置为 `0.0.0.0:47820`，但 `lan_mode=auto` + Public 使 `EnableLan=false`，实际绑定随机端口 59587。
- **风险**：若 `host.json` 被改成 `lan_bind_address=127.0.0.1`（回环测试配置），跨机 LAN 必然失败；诊断需检查该字段及 `Get-NetUDPEndpoint` 是否绑定 `0.0.0.0:47820`。

### 3.2 广播/组播与多网卡

- `UnifiedUdpTransport.BuildDiscoveryEndPoints`（`:109-142`）发送目标 = `ExtraDiscoveryEndpoints` + `239.255.42.99:47820`（组播 TTL=1）+ `255.255.255.255:47820` + 每个 Up 非回环 IPv4 接口的定向广播（`:136-140`、`:350-390`）。
- `ConfigureLanSocket`（`:267-291`）设置 `EnableBroadcast`、`MulticastTimeToLive=1`、`MulticastLoopback`；`JoinMulticastGroups`（`:293-348`）在 `BindAddress=Any` 时遍历所有 Up 网卡的 IPv4 加入组播组（验证机包括以太网/WLAN/3 个 169.254 接口）。
- **只在回环/单网卡成立的假设/风险**：
  1. **发送端只有单 socket（`Bind(0.0.0.0, 47820)`），发送组播时未指定 `MulticastInterface`，由系统默认路由选一个接口**；发送定向广播时同一 IP（如 `192.168.1.255`）被 `seen` 去重，只发一次，实际也只从路由选中的一个接口发出。验证机同时有以太网 `192.168.1.182/24` 与 WLAN `192.168.1.122/24`（同网段、同网关），若对端只在一个二层网络/接口可达，广播/组播可能走错接口。回环/单机测试不会暴露。
  2. `EnumerateDirectedBroadcasts` 把 `169.254.x`（本地连接*1/*2、蓝牙）也作为广播目标，可能产生无效发送/噪声；不影响主路径但会拉长发送循环。
  3. 组播**接收**已按全部接口加入，但**发送**未按接口逐个发；建议按接口绑定或设置 `IP_PKTINFO`/组播出口，或至少把定向广播按接口发出。
- 验证机上 `192.168.1.0/24` 同网段存在邻居 `192.168.1.195`，但无法确认是否目标机（ICMP 不通，可能被对端防火墙拦截）。

### 3.3 SO_REUSEADDR / ExclusiveAddressUse

- `UnifiedUdpTransport` 构造时始终 `SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true)`（`:56-65`），未设置 `ExclusiveAddressUse`。
- Windows 上 `SO_REUSEADDR` 允许多个 socket 绑定同一 UDP 端口，单播报文可能被后绑定/其他 socket 抢走；若旧版本/其他进程/双实例占用 47820，`Bind` 不会报错，LAN 发现回复或 ARQ 单播可能进错 socket。回环测试/单进程无此问题。
- 诊断必须检查 `Get-NetUDPEndpoint -LocalPort 47820` 是否**恰好一个**且 OwningProcess 是当前 App。建议 Windows 上改为独占绑定（`ExclusiveAddressUse=true` 或 `ReuseAddress=false`），至少启动时检测端口占用并明确报错。

### 3.4 Windows 网络位置（Private/Public）与自动开关

- `LanNetworkProfile.DetectWindows`（`LanNetworkProfile.cs:49-116`）：运行 `powershell.exe Get-NetConnectionProfile`，只要出现任意 `Public`（`sawPublic`/`publicInternet`，`:80-107`）就返回 `Public`；`Unknown` 也按关闭处理（`:23-24` 仅 Private 默认开启）；结果缓存 60 秒（`:30-38`）。
- `HostAgent.BuildLanOptions`（`HostAgent.cs:574-584`）：`cfg.LanMode` 为 `"on"→true / "off"→false / 其他(auto)→IsLanEnabledByDefault(Detect())`；`RemoteViewModel.BuildLanOptions`（`RemoteViewModel.cs:1523-1544`）同逻辑。
- **验证机已证实**：两块网卡均 Public、`lan_mode=auto` → LAN 关闭；控制器直接跳到 WAN。即使网卡本身是专用，只要有一个虚拟/蓝牙/其它适配器为 Public，也会整体判 Public（多网卡误判风险）。
- **运行时切换不生效**：`HostAgent` 只在监听循环开头调用 `BuildLanOptions`/`EnsureEndpointAsync`（`HostAgent.cs:189-193`）；`ReloadConfig` 仅在 `DeviceId/DeviceSecret` 变化或 `AccessPolicy=Off` 时取消监听（`:103-125`），**仅网络位置 Public→Private 不会重建端点**；`DevicesViewModel.OnNetworkChanged`（`:920` 附近）只触发在线探测，不通知 HostAgent。控制器 `ConnectOnEndpointAsync` 又要求 `endpoint.Transport.LanEnabled`（`ConnectionNegotiator.cs:244`），所以把网络改成 Private 后若不重启 App（或改 LAN 设置触发 `RestartListener`），LAN 仍不会启用。`OnSettingsChanged` 在 `LanMode/LanAdmissionPolicy` 变化时会 `RestartListener()`（`HostViewModel.cs:992-1010`），可触发重建。
- 启动同步顺序：`MainViewModel.InitializeAsync` 先 `_host.EnsureStartedAsync()`（`:89`），再 `TryRestoreAsync()`/`SyncFromSessionAsync()`（`:90-93`）。若 host.json 已有设备身份，HostAgent 先用 host.json 的配置创建端点；随后登录同步的 token/username 变化只走 `ReloadConfig`，不重建端点。v0.2.4 中控制端 `_lan ?? endpoint.LanOptions` 用当前 session token，且 Host 侧校验用 username/secret 而非 token，因此该时序目前不阻断 token；但端点上的 `AccountToken/DeviceName` 可能滞后到下次监听循环，属残留风险（若 `_lan` 为空回退端点选项时可能用到旧值）。

### 3.5 防火墙

- `scripts/windows/install-lan-firewall.ps1` 仅创建 `DisplayName="P2PRemote LAN Direct (UDP 47820, Private)"`、`-Direction Inbound -Action Allow -Protocol UDP -LocalPort 47820 -Profile Private`。
- **不会被 App 自动调用**；单文件 exe 分发不包含该脚本；验证机上**没有**任何 UDP 47820 规则、也没有 P2PRemote 程序规则。
- 验证机 Public/Private/Domain 防火墙均开启，入站默认阻止。结论：即使把 `LanMode` 改为“开启”，在 Public 网络下入站 `lan.query/lan.connect/ARQ` 会被丢弃；脚本的 Private 规则对 Public 无效。必须先切 Private 并运行脚本，或显式加 Public 放行规则。

### 3.6 LAN 开关、准入策略、发现窗口/缓存

- `LanMode=auto`（默认）；`LanAdmissionPolicy=same_account_and_device_code`（默认）；`AccessPolicy` 默认 `ask`（`HostConfig.cs:86`），但 App 首次生成 host.json 时若 `settings.ConfirmBeforeControl=false`（默认）会同步为 `allow`（`HostViewModel.cs:1071-1078`）；验证机 `access_policy=allow`。
- `HostAgent.BuildLanOptions` 在 `LanAdmissionPolicy=Off` 时也返回 null（`:585-589`），即 Host 不监听且端点 LAN 关闭；控制端 `BuildLanOptions` 不检查 Off（仍 Enabled=true），但 `ConnectOnEndpointAsync` 因 `endpoint.Transport.LanEnabled=false` 会跳过 LAN。
- 常量（`LanProtocol.cs:10-17`）：`DiscoveryWindowMs=800`、`EstablishTimeoutMs=1200`、`CacheTtl=10min`、`ClockSkewWindowMs=120s`。
- **真实网络风险**：
  1. 800ms 发现窗口在 Wi-Fi 省电/ARP 首次解析下偏紧（虽然每 250ms 重发）；建议 1500–2000ms。
  2. **1200ms 建链窗口包含 Host 侧对 Auth 的公网 HTTP 校验**：`LanHostListener.HandleConnectAsync` 在回 `lan.accept` 前 `await _verifier.VerifySameAccountAsync`（`LanSession.cs:210-214`），内部 `new AuthClient` + `POST /api/verify`（`LanAdmission.cs:71-106`）。验证机实测一次 Auth HTTP 约 145ms；若公网抖动/首次连接 >1.2s，Host 会 `auth_unavailable` 拒绝或控制端先超时回退 WAN；控制端剩余 ARQ 握手预算也会被压缩。建议拆分预算（如发现 1500ms、Auth 校验独立 3s、ARQ 握手 3s），并复用 HttpClient。
  3. 发现缓存 10 分钟：对端 IP 变化后最多 10 分钟使用旧端点直到失败回退 WAN；连接失败时应失效缓存并重新发现。
  4. 准入拒绝/公钥不一致按设计不回退 WAN（`LanRejectedException/LanSecurityException`），会直接报“局域网连接被拒绝/校验失败”，不会出现在 Punch 日志；本次 Punch 有 connect，说明未发生此类拒绝。

---

## 4. 中继链路：ready → 转发 → 首帧

### 4.1 代码路径（v0.2.4）

- `ConnectionNegotiator.ConnectOnEndpointAsync`（`:243-260`）：LAN 未启用时跳过 LAN → `RequestPunchAsync` → `EstablishAsync(sharedMode:true)`。
- `EstablishAsync`（`:805-915`）：
  - 先 `punch.ProbeAsync(peer, tag, 3s)`（`:816`）；探测成功则尝试直连 ARQ（`DirectHandshakeTimeoutMs=3000`，`:63/837`）；失败/未探测则回退中继。
  - 中继：`transport.CreateRelayLink(offer.RelayEndPoint)`（`:888`，注册 `_relayEndPoints`）→ `RelayDatagramLink` 0x01 登记/0x03 ready → `WaitReadyAsync(10s)`（`:894`）→ `ArqConnection.ConnectAsync/AcceptAsync(relay, _transportOptions)`（`:897-898`，`ConnectTimeoutMs=10s`，`TransportOptions.cs:7`）。
- `RelayDatagramLink`：0x01 登记未 ready 时每 500ms 重试、ready 后每 10s 保活；`UnifiedUdpTransport.Route` 按来源 `8.163.29.60:63187` 将 0x03/ARQ 送入 `_relayChannel`（`:462-488`）。
- Host 侧：`AcceptOnEndpointAsync` 收到 `incoming` → `EstablishAsync(initiator:false)` → `HostAgent.ApproveAsync`（`ApprovalTimeout=10s`，`HostAgent.cs:26/649-690`）；`AccessPolicy=Ask` 时等待本机用户确认，超时/无回调则拒绝并发 `被控端拒绝连接`。
- 首帧：`FirstFrameWaitOptions.Default = (Slow 8s, Timeout 15s)`（`FirstFrameWaitStateMachine.cs:20`）；15s 无首帧只进入超时面板（可继续等待），不会断开 ARQ。

### 4.2 本次日志能确定/不能确定

- **能确定**：Punch 注册/心跳/connect 正常；`P2P_PUNCH_BIND_SOURCE=1` 未在 19:29 拒绝；Relay 两侧 ready=2；本机到 Relay 的公网数据转发正常；两端 App 在线。
- **不能确定**：ready=2 之后是 (a) ARQ 握手 10s 超时（两侧/单侧）、(b) ARQ 已建立但目标 Host 以 Ask 10s 超时拒绝、(c) ARQ 已建立且已接受但首帧 15s 未到。三者都会让 Relay 会话在约 10–15s 内释放，且服务端不记录数据面/ARQ 事件。
- 判定所需：控制器错误卡片原文/客户端日志；目标机 Host 日志（`[host] 收到入站连接：路径=relay`、`[host] 等待本机确认超时，已拒绝入站会话`、`[host] 本机用户已接受入站会话`）；目标机 `host.json access_policy`；目标机是否弹出“远程连接请求”确认框。

---

## 5. 根因/假设清单（按优先级）

| 优先级 | 假设 | 当前证据 | 最能区分的证据 |
|---|---|---|---|
| **P0 已证实（控制器端）** | **LAN Direct 未启用**：网络 Public + `lan_mode=auto` → 不绑定 47820；且无防火墙规则（即使强制开启也会被 Public 入站阻止） | 验证机 Get-NetConnectionProfile 两网卡 Public；host/settings lan_mode=auto；PID 51216 仅 59587-59591 无 47820；无 47820/程序防火墙规则 | 目标机同项检查；两端改 Private+规则+LanMode=on 并重启后，`Get-NetUDPEndpoint -LocalPort 47820` 出现且日志 `LAN 发现目标 → LAN 直连成功` |
| **P1 高** | **Relay 已 ready，但 ARQ 握手 10s 超时**（或目标侧单边超时） | Relay ready=2 后 ~10–15s 释放；Relay 转发实测正常；BIND_SOURCE 未拒绝 | 控制器日志出现 `[negotiate] 中继会话就绪 ...` 后报 `TimeoutException: 连接握手超时（10000 ms）` 或 `等待对端连接超时（10000 ms）`；目标 Host 日志出现 `入站连接建立失败，继续监听: 等待对端连接超时（10000 ms）` |
| **P1 高** | **目标 Host 策略 Ask，10s 确认超时拒绝** | HostConfig 默认 ask（旧 host.json 可能保留 ask）；ApprovalTimeout=10s 与观察到的 ~10s 释放吻合；验证机是 allow，目标机未知 | 目标 Host 日志 `[host] 等待本机确认超时，已拒绝入站会话` / 控制器显示 `被控端拒绝连接`；或目标机看到确认弹窗但未点击 |
| **P2 中** | **ARQ 已建立并接受，但中继首帧 15s 超时**（既有同 NAT 大帧吞吐限制） | README/WORK_SUMMARY 已记录同 NAT 强制中继 2560×1600 首帧超时；验证机分辨率 2560×1600；15s 超时与 ~10–20s 释放接近 | 控制器 UI 从“连接中”进入“已连接，等待被控端响应…”后出现超时面板（非错误卡片）；日志有 `[ui] ARQ 会话已建立`；目标 Host 有 `收到入站连接：路径=relay` 且 `会话结束` 在 15s 后 |
| **P2 中** | **目标机同样 LAN 关闭/Public/无规则** | 同 NAT 同家庭网络；目标机配置未读；即便目标机 LAN 开，控制器 LAN 关闭也不会发发现 | 目标机执行第 6 节检查 |
| **P3 低** | 多网卡广播/组播出口错误、`SO_REUSEADDR` 抢包、发现缓存旧 IP、1200ms 预算被 Auth 校验吃掉 | 静态代码风险；验证机以太网+WLAN 同网段；Auth 实测 145ms | 开启 LAN 后看日志卡在“发现”（广播问题）还是“等待 lan.accept/ARQ 握手”（预算/单播/端口问题）；`Get-NetUDPEndpoint -LocalPort 47820` 是否多实例；Host 日志是否 `auth_unavailable` |
| **P3 低** | 旧版 source mismatch/BIND_SOURCE 拒绝 | 今日 19:29 日志无拒绝；仅 09:50 一条旧 mismatch | 无需处理服务端；若出现 `connect rejected (source mismatch)` 再查本机是否双端点/双实例 |

---

## 6. 一键导出诊断日志：设计规范（采集字段 + 脱敏 + 判定表）

> 以下为产品设计规范（本次未改代码）；同时在第 7 节给出**当前即可在两台机器运行的只读 PowerShell 采集片段**。

### 6.1 采集字段（建议 `diagnostic.json` + 文本日志）

```text
schema_version, generated_at (local + UTC), report_id, role(host/controller/both), app_version, os_version

app:
  exe_name(仅文件名), exe_path(%USERPROFILE% 归一化), file_version, product_version,
  sha256, pid, start_time, session_id, is_admin

device (脱敏):
  device_id_masked, device_id_sha256_8, username_masked, hostname_masked,
  device_secret_present(bool), device_secret_len, account_token_present(bool), account_token_len,
  connection_password_set(bool), local_password_set(bool)

config_effective:
  lan_mode, lan_admission_policy, access_policy, confirm_before_control,
  lan_bind_address, lan_port, lan_extra_discovery, lan_include_loopback_interfaces,
  endpoints{auth_host:port, punch_host:port, relay_host:port}

network:
  profiles[] {interface_alias, interface_index, network_category, ipv4_connectivity}
  adapters[] {alias, description, status, link_speed, ipv4_addresses[], prefix_lengths[], gateways[]}
  default_routes[] {interface_alias, next_hop, metric}
  udp_47820_endpoints[] {local_address, local_port, pid, process_name}
  app_udp_endpoints[] {local_address, local_port}
  observed_public_endpoint_masked (仅末段掩码), observed_public_port
  arp_neighbors[] {ip_masked, state}（可选）

firewall:
  profiles[] {name, enabled, default_inbound_action, default_outbound_action}
  rules_47820[] {display_name, direction, action, profile, protocol, local_port, enabled}
  app_program_rules[] {display_name, direction, action, profile, program_basename, enabled}

lan_assessment:
  profile_private(bool), lan_policy_enabled(bool), lan_socket_bound_47820(bool),
  firewall_allow_47820(bool), endpoint_lan_enabled(bool), effective_lan_ready(bool), blockers[]

presence:
  punch_registered(bool), last_heartbeat_ack_age_ms, online_devices,
  beacon_running(bool), relay_ready_events[]

attempts[] (最近 N 次，建议 10 次):
  attempt_id, started_at, ended_at, duration_ms,
  stage_reached(preparing/punching/wan_direct/relay_ready/arq_connected/approval/first_frame/streaming),
  candidate_path, confirmed_path, result(ok/failed/canceled),
  error_title, error_message, error_hint, exception_type,
  session_id_prefix8, relay_ready_seen(bool), arq_connected(bool), host_approval_result,
  first_frame_seen(bool), first_frame_ms, host_encoder_info,
  log_lines[] (带时间戳，已脱敏)

host_logs[] / client_logs[]: 最近 2000 行环形缓冲（带毫秒时间戳、角色、阶段）
manifest: files[] + sha256, redaction_version
```

### 6.2 脱敏规则（强制）

| 类别 | 规则 |
|---|---|
| 设备密钥/账号 token/连接密码/票据/私钥 | **永不导出**；仅导出 `present`、`length`；日志中 `device_secret=`/`account_token=`/`password=`/`ticket=`/`Authorization` 一律替换为 `<redacted>`；32–128 位 hex/base64 长串在敏感键附近做正则清洗；`keys/device_identity.key`、`lan_identity.json` 种子不导出 |
| 设备码（9 位） | 显示为 `433***317`（前 3 后 3）；另导出 `device_id_sha256_8 = SHA256("p2pdiag|" + device_id)[:8]` 供服务端 data.json 对照；日志中 `device_id=`、`requester=`、`控制端=`、`peer=` 后的 9 位数字同样掩码 |
| 票据/会话 | 票据不导出；session 仅导出前 8 位（与 relay/punch 日志截断一致）+ 总长度 |
| 公网 IP | 末段掩码（如 `39.186.46.x`）；**保留公网端口**用于匹配 punch.log 的 `src/dst` |
| 用户名/主机名 | 中间字符掩码（`la***ei`、`DESKTOP-***`） |
| 路径 | `C:\Users\<user>` → `%USERPROFILE%`；仅保留 exe 文件名 |
| 剪贴板/文件/输入内容 | 永不采集 |
| 日志文本 | 导出前统一跑 scrub 规则并记录 `redaction_version`；提供“预览将要导出的内容”与“仅导出汇总（不含日志）”选项 |

### 6.3 “字段/日志 → 结论”判定表

| 观察到的事实 | 结论 / 下一步 |
|---|---|
| `profiles` 含 Public 且 `lan_mode=auto` | **LAN 被策略关闭**（本次已命中）：改 Private 或 LanMode=开启 |
| `lan_mode=on` 但 `udp_47820_endpoints=[]` | HostAgent 未重建端点/启动失败：看日志 `[host] 创建设备常驻端点失败`、`开始监听`；重启 App 或改设置触发 RestartListener |
| `udp_47820_endpoints` 多于 1 个 PID 或非本 App | 端口被旧实例/其他程序占用（`SO_REUSEADDR` 风险）：结束多余进程，考虑独占绑定 |
| `firewall.rules_47820=[]` 或 action=Block，或规则 profile 不含当前网络类别 | Windows 防火墙阻止入站 LAN：切 Private+运行脚本，或添加当前 Profile 的 UDP 47820 放行规则 |
| 控制器日志 `LAN 直连已关闭（网络位置=...，模式=...）` | 控制端 LAN 未启用；按上两条修复 |
| 控制器 `LAN 未发现目标（800ms 窗口）`，目标机日志无 `回复 lan.query` | 发现报文未到目标：防火墙/网络位置/不同子网/多网卡出口/目标未监听 |
| 目标机有 `回复 lan.query`，控制器仍 `LAN 未发现目标` | 回包被控制器入站防火墙拦截或源地址不对称；核对两端防火墙与网卡 |
| 控制器 `LAN 发现目标 ...` 后 `[lan] 未提供 token 或连接密码` | 控制端 `_lan` 为空且端点选项无 token（检查 settings LanMode/登录态；v0.2.4 正常不应出现） |
| 控制器 `等待 lan.accept 超时（1200ms）`，目标机 `准入拒绝 ... reason=auth_unavailable` 或日志耗时 >1.2s | Auth 校验超出 1200ms 预算：查 Auth 可达性/RTT，建议拆分预算 |
| 目标机 `准入拒绝 ... reason=trust_mismatch` | TOFU 固定公钥不一致：清理/核对一端 `lan_trust.json` |
| 控制器 `LAN 直连 ARQ 握手失败/超时`，目标机已 `接受 LAN 连接` | 单播 ARQ 被拦/端口被抢/预算不足：查防火墙、UDP 47820 占用、多网卡 |
| Punch 日志 `connect rejected (source mismatch)` | `P2P_PUNCH_BIND_SOURCE` 命中：检查是否双端点/双实例/自定义 endpoints 导致注册与 connect 不同 socket |
| Punch 日志 `connect denied (ticket ...)` | 跨账号票据问题（本次同账号不涉及） |
| Punch 日志 `目标设备不在线` | 目标 App 未运行/未注册/心跳超时 |
| Relay 日志仅 `side=a ready=1` 无 `ready=2` | 一方未到 Relay；看哪端缺少 `中继会话就绪`（或 WaitReady 超时） |
| Relay `ready=2` + 控制器日志 `中继会话就绪` 后 `TimeoutException: 连接握手超时（10000 ms）` / `等待对端连接超时（10000 ms）` | ARQ 握手失败：检查两端 `[negotiate] 中继会话就绪` 是否同时出现、目标是否收到 ARQ；必要时抓包 63187 |
| Relay `ready=2` + 控制器显示 `被控端拒绝连接`，目标日志 `等待本机确认超时，已拒绝入站会话` | 目标 Ask 策略 10s 未确认：目标改 Allow 或及时点确认 |
| Relay `ready=2` + 日志 `[ui] ARQ 会话已建立` + UI 超时面板（`已连接，等待被控端响应…` → 15s） | **已连接但首帧超时**（非连不上）：查 Host 抓屏/编码日志与首帧大小；同 NAT 中继大帧既有吞吐问题，优先修复 LAN |
| 目标 Host 日志 `[host] 收到入站连接：路径=relay` 后 `[host] 会话结束` 且采集/编码为 0 或报错 | Host 媒体管线失败（Session 0/无桌面/编码器错误），按 Host 日志继续查 |

---

## 7. 用户两端操作步骤与预期输出（当前即可执行，只读）

### 7.1 两端各执行一次（普通 PowerShell 即可，部分防火墙/网络命令需管理员）

```powershell
$ErrorActionPreference='SilentlyContinue'
$p = Get-Process -Name 'P2PRemote.App*' | Select-Object -First 1
Write-Output "== APP =="
if($p){ $exe=$p.Path; Get-Item $exe | ForEach-Object {
  "Exe=$($_.FullName -replace [regex]::Escape($env:USERPROFILE),'%USERPROFILE%')"
  "Version=$($_.VersionInfo.FileVersion)/$($_.VersionInfo.ProductVersion)"
  "SHA256=$((Get-FileHash $exe -Algorithm SHA256).Hash.ToLower())"
  "Pid=$($p.Id) Start=$($p.StartTime)" } } else { "APP_NOT_RUNNING" }
Write-Output "== NETWORK =="
Get-NetConnectionProfile | ForEach-Object { "Profile=$($_.Name)|$($_.InterfaceAlias)|$($_.NetworkCategory)|$($_.IPv4Connectivity)" }
Get-NetIPAddress -AddressFamily IPv4 | Where-Object {$_.IPAddress -notlike '127.*'} | ForEach-Object { "IP=$($_.InterfaceAlias)|$($_.IPAddress)/$($_.PrefixLength)" }
Write-Output "== UDP47820 =="
$u = Get-NetUDPEndpoint -LocalPort 47820
if($u){ $u | ForEach-Object { "UDP47820=$($_.LocalAddress):$($_.LocalPort) pid=$($_.OwningProcess)" } } else { "UDP47820=NONE" }
if($p){ Get-NetUDPEndpoint -OwningProcess $p.Id | ForEach-Object { "AppUDP=$($_.LocalAddress):$($_.LocalPort)" } }
Write-Output "== FIREWALL =="
$pf = Get-NetFirewallPortFilter -Protocol UDP | Where-Object { $_.LocalPort -eq '47820' }
if($pf){ $pf | ForEach-Object { $r=$_ | Get-NetFirewallRule; "Rule47820=$($r.DisplayName)|dir=$($r.Direction)|action=$($r.Action)|profile=$($r.Profile)|enabled=$($r.Enabled)" } } else { "Rule47820=NONE" }
Get-NetFirewallProfile | ForEach-Object { "FWProfile=$($_.Name)|enabled=$($_.Enabled)|in=$($_.DefaultInboundAction)" }
Write-Output "== CONFIG (redacted) =="
$b = Join-Path $env:LOCALAPPDATA 'P2PRemote'
if(Test-Path "$b\host.json"){ $h = Get-Content "$b\host.json" -Raw | ConvertFrom-Json
  "host.device_id_masked=$($h.device_id.Substring(0,3))***$($h.device_id.Substring(6))"
  "host.lan_mode=$($h.lan_mode)"; "host.lan_admission_policy=$($h.lan_admission_policy)"
  "host.lan_bind_address=$($h.lan_bind_address)"; "host.lan_port=$($h.lan_port)"
  "host.access_policy=$($h.access_policy)"; "host.token_len=$([string]$h.account_token).Length"
  "host.secret_len=$([string]$h.device_secret).Length"; "host.conn_pwd_set=$(-not [string]::IsNullOrEmpty($h.connection_password))" }
if(Test-Path "$b\settings.json"){ $s = Get-Content "$b\settings.json" -Raw | ConvertFrom-Json
  "settings.LanMode=$($s.LanMode)"; "settings.LanAdmissionPolicy=$($s.LanAdmissionPolicy)"; "settings.ConfirmBeforeControl=$($s.ConfirmBeforeControl)" }
Write-Output "== ARP =="
Get-NetNeighbor -AddressFamily IPv4 | Where-Object {$_.State -ne 'Unreachable'} | ForEach-Object { "Neighbor=$($_.IPAddress)|$($_.State)" }
```

**预期（当前验证机 433698317 的实际输出）**：
- `Version=0.2.4.0/0.2.4`，`SHA256=5c47e5ed...f35f18`
- `Profile=2506-5G|以太网|Public|Internet`、`Profile=2506-5G|WLAN|Public|Internet`
- `UDP47820=NONE`；`AppUDP=0.0.0.0:59587..59591`
- `Rule47820=NONE`；`FWProfile=Public|enabled=True|in=NotConfigured`
- `host.lan_mode=auto`、`settings.LanMode=auto`、`host.access_policy=allow`

**在目标机 458495924 上请重点回报**：`Version/SHA256`（确认 v0.2.4）、`Profile`、`UDP47820`、`Rule47820`、`host.lan_mode`、`host.access_policy`、`settings.ConfirmBeforeControl`。

### 7.2 连接失败时用户需提供的 UI/日志信息

1. 控制器远控窗口的**错误卡片标题/正文/提示原文**（或截图），以及是否出现过“已连接，等待被控端响应…”/超时面板；进度停在“发现局域网/打洞探测/建立中继/等待首帧”哪一步。
2. 目标机 458495924 是否弹出过“远程连接请求”确认框、是否点击、目标机 Host 页面日志（若可复制）。
3. 尝试连接的起止时间（到秒），以及是否仍为 `Punch/Relay` 失败；如有 session 前缀 8 位更好（客户端日志/服务端可对）。
4. 若可复现，请用 `P2PRemote.App.exe --log-file C:\temp\p2p-host.log` 启动（仅 Host 日志落盘；客户端 UI 日志目前未落盘，见第 8 节改进建议），把该文件带回。

### 7.3 临时恢复 LAN 直连的验证步骤（需用户同意/管理员，验证后可按需恢复）

1. 两端都把当前家庭网络设为专用（设置 → 网络和 Internet → 属性 → 专用；或管理员 `Set-NetConnectionProfile -InterfaceAlias "以太网" -NetworkCategory Private`，WLAN 同理），**或**保留 Public 但显式添加规则。
2. 两端添加/运行放行规则：运行仓库 `scripts/windows/install-lan-firewall.ps1`（仅 Private），或为当前 Profile 显式添加：
   `New-NetFirewallRule -DisplayName "P2PRemote LAN Direct (UDP 47820)" -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47820 -Profile Private,Public`
3. 两端 App 设置页将“局域网直连”改为**开启**（或 Private 下保持自动）；**两端重启 App**（确保 HostAgent 以 LAN 启用重建端点）。
4. 两端验证：`Get-NetUDPEndpoint -LocalPort 47820` 各应出现 **恰好 1 个** `0.0.0.0:47820`（OwningProcess 为 P2PRemote.App），`Rule47820` 存在且 action=Allow、profile 含当前类别。
5. 再发起连接。预期控制器日志依次出现：
   `[ui] LAN 直连已启用（网络位置=Private/…，UDP 47820，准入=…）`
   → `[lan] 发现目标 458495924 @ 192.168.1.x:47820`
   → `[lan] 接受 LAN 连接…`（目标侧）
   → `LAN 直连成功`（`LastPathKind=LanDirect`）；
   同时 Punch 日志**不应**出现新的 `connect`（LAN 成功不经过 Punch）。若仍失败，按第 6.3 表区分“未发现/被拒/ARQ 握手/首帧”。

### 7.4 Relay 失败时的下一步（不改服务端）

- 先在目标机确认 `access_policy`：若为 `ask`，改为 `allow`（设置页“连接前确认”关闭）或连接时在目标机点击确认；重试并观察是否仍约 10s 失败。
- 若目标已是 `allow` 仍失败：采集两端客户端日志/错误卡片；若为 ARQ 超时，需进一步抓包（两端 UDP 63187 与 3478）或在后续版本给 Relay 服务端增加数据面计数/日志；当前服务端日志已能确认 ready=2 且无 BIND_SOURCE 拒绝。

---

## 8. 代码级修复建议（本次仅建议，未改动）

1. **LAN 可用性显式化与防火墙引导**
   - 设置页/主界面显示“LAN 实际状态：关闭（Public 网络 + 自动）/ 未放行防火墙（缺少 UDP 47820 入站规则）”，提供“一键放行 UDP 47820（当前网络 Profile）”按钮/脚本；单文件发布随附或内嵌该操作。
   - `install-lan-firewall.ps1` 支持 `-Profile Private,Public` 或按当前活动 Profile 添加，并明确告知 Public 网络风险。
2. **网络位置检测与运行时响应**
   - `LanNetworkProfile.DetectWindows` 不要因任意虚拟/蓝牙/169.254 适配器 Public 就把整体判 Public；按活动局域网接口判断，或返回每接口结果。
   - 网络位置/地址变化时（`NetworkChange`）通知 HostAgent 重新评估 LAN 配置并重建端点（`RestartListener`/`EnsureEndpointAsync`），避免必须重启 App。
3. **UDP 端口与多网卡**
   - Windows 下端点 socket 使用独占绑定（`ExclusiveAddressUse=true` 或 `ReuseAddress=false`），绑定失败时在日志/UI 明确报“UDP 47820 被占用”，而不是静默共享。
   - 发现发送按活动接口逐接口发送定向广播/组播（或 `IP_PKTINFO`/`MulticastInterface`），过滤 169.254 链路本地与重复广播；减少多网卡场景下“只发一个接口”的漏发现。
4. **发现/建链超时预算**
   - `DiscoveryWindowMs` 800→1500–2000ms；`EstablishTimeoutMs` 1200ms 与 Auth 校验/ARQ 握手解耦（如 Auth 校验独立 3s、ARQ 握手 3s），并在日志记录各阶段耗时。
   - 复用 `AuthClient`/`HttpClient`，避免每次 LAN 连接新建连接；连接失败时失效 `LanPeerCache` 条目并重试一次发现。
5. **共享端点选项时序**
   - `HostAgent.BuildEndpointKey` 纳入 `AccountToken`/`DeviceName` 或监听 token 变化触发 `EnsureEndpointAsync` 合并；确保 `SyncFromSessionAsync` 后端点选项立即更新（当前 v0.2.4 因 `_lan ?? endpoint` 暂未阻断，但属残留风险）。
6. **诊断与日志**
   - GUI 模式将 Host 日志与 RemoteViewModel 连接阶段日志写入滚动文件（按天/大小轮转，默认不记录敏感内容），实现第 6 节“一键导出诊断包”。
   - 在 UI 中明确区分“信令/ARQ 未建立（连不上）”与“已连接但首帧超时”，并显示实际路径/阶段与错误码；为 Relay 数据面增加可选的计数/首帧到达时间日志（服务端/客户端），便于后续定位。

---

## 9. 证据索引

- 代码（v0.2.4 = `7be215e`）：
  - `src/P2PRemote.Session/Lan/LanNetworkProfile.cs:23-24,30-38,49-116`（Public/Unknown 默认关闭、缓存 60s、任一 Public 即 Public）
  - `src/P2PRemote.Session/Host/HostAgent.cs:26`（ApprovalTimeout 10s）、`:103-125`（ReloadConfig 仅身份变化/Off 重启）、`:189-193`（BuildLanOptions/EnsureEndpoint）、`:264-268`（Approval 拒绝）、`:432-447`（EnsureEndpoint/MergeLanOptions）、`:574-615`（BuildLanOptions：auto/Public→null、AccountToken、Shared 信任/缓存）
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs:1243-1264`（Acquire+ConnectOnEndpointAsync）、`:1523-1556`（BuildLanOptions，Public+auto 返回 null）
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:243-260`（LAN 使用 `_lan ?? endpoint.LanOptions`）、`:805-915`（Probe 3s、直连 3s、Relay WaitReady 10s、ARQ 10s）
  - `src/P2PRemote.Session/Lan/UnifiedUdpTransport.cs:56-65`（ReuseAddress）、`:77`（Bind）、`:109-142`（发现端点：组播+255.255.255.255+定向广播）、`:267-348`（EnableBroadcast/组播加入）、`:350-390`（定向广播枚举）、`:444-493`（路由：LAN/ARQ/Relay 分流）
  - `src/P2PRemote.Session/Lan/LanSession.cs:81-125`（lan.query 回复）、`:127-256`（lan.connect 校验/TOFU/Auth 校验/accept/reject）、`:315-404`（800ms 发现+缓存）、`:406-534`（1200ms 内 lan.connect/lan.accept+ARQ）、`:536-566`（ARQ 握手超时回退）
  - `src/P2PRemote.Session/Lan/LanAdmission.cs:71-106`（VerifySameAccount：新建 AuthClient + POST /api/verify）
  - `src/P2PRemote.Session/Lan/LanProtocol.cs:10-17`（47820、组播、800ms/1200ms/10min/120s）
  - `src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs:139-165`（BuildUdpOptions：LAN 绑定/EnableLan）
  - `src/P2PRemote.Session/TransportOptions.cs:7`（ConnectTimeoutMs 10s）
  - `src/P2PRemote.Session/FirstFrameWaitStateMachine.cs:20`（Slow 8s / Timeout 15s）
  - `src/P2PRemote.App/Host/HostViewModel.cs:69,106-123`（host.json→settings 同步/监听）、`:992-1010`（LAN 变化重启监听）
  - `src/P2PRemote.App/ViewModels/MainViewModel.cs:89-94`（先 EnsureStarted 后恢复/同步会话）
  - `scripts/windows/install-lan-firewall.ps1`（仅 Private 规则，无自动调用）
- 线上日志（2026-12-28）：
  - `punch.log` 第 3350/3351/3353 行（三次 connect 接受）、第 2770 行（09:50 唯一 heartbeat source mismatch）
  - `relay.log` 第 166731-166762（`82198aff`）、166798-166804（`8d4e4858`）、166923-166952（`d007438e`），清理行 167144/167228/167325
  - `start-punch.bat`：`set P2P_PUNCH_BIND_SOURCE=1`
- 验证机（433698317，只读）：exe 哈希/版本、host.json/settings.json 脱敏字段、Get-NetConnectionProfile（Public）、Get-NetUDPEndpoint（仅 59587-59591）、防火墙规则为空、Auth HTTP 145ms、公网 Relay 双向转发测试通过。
- 动态复现（前序）：`/tmp/p2p-repro`（a3a54ee 之前 token 丢失复现）；本次未改任何文件/服务。
