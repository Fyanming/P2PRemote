# v0.2.3 连接回归修复总结（同账号 LAN 直连 / 中继核查）

- 日期：2026-12-27
- 修复提交：`a3a54ee`（`fix(client): restore same-account LAN direct on shared endpoint (v0.2.3 regression)`）
- 范围：仅客户端 Session 模块与测试；未改服务端、未改 UI。

## 1. 根因与修复

v0.2.3（`6ba0e59`）引入常驻设备端点复用后，同进程内 HostAgent 先以被控端选项创建端点（`HostAgent.cs:432-447`），
但其 `BuildLanOptions` 漏填 `AccountToken`，且 `LocalDeviceEndpoint.MergeLanOptions` 只按“是否带 Verifier”整体替换选项，
导致控制端带 `AccountToken` 的选项被丢弃；`ConnectionNegotiator.ConnectOnEndpointAsync` 又优先使用端点选项，
同账号免密 LAN 连接因“无密码且无 token”跳过 `lan.connect` 并回退 WAN。

针对性修复（未整体回退 `6ba0e59`，保留在线探测与单 socket 注册修复）：

1. `src/P2PRemote.Session/Host/HostAgent.cs`
   - `BuildLanOptions` 补 `AccountToken = 空则 null`（来自 `HostConfig.AccountToken`）。
   - `EnsureEndpointAsync` 复用同 key 端点时合并最新 LAN 选项。
   - LAN 信任存储/缓存默认统一为 `LanTrustStore.Shared` / `LanPeerCache.Shared`（与 App 控制端一致，避免双角色同进程各持一份内存 TOFU/缓存互相覆盖）。
2. `src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs`
   - `MergeLanOptions` 合并而非整块替换：保留带 `Verifier` 的被控端选项，同时保留控制端 `AccountToken` / `DeviceName`（非空优先）及信任/缓存。
3. `src/P2PRemote.Session/ConnectionNegotiator.cs`
   - `ConnectOnEndpointAsync` 优先使用控制端 `_lan`（恢复 v0.2.2 的有效客户端字段），未提供时回退 `endpoint.LanOptions`。

## 2. 回归测试

- `tests/P2PRemote.SelfTest/Program.cs`
  - 新增“LAN 同 device_id 双角色 + 同账号 token 直连（回归）”：
    本机同一 `device_id` 先作为被控端占用常驻端点并同时开启入站监听，再以控制端身份 Acquire 同一端点并发起同账号免密 LAN 连接；
    断言复用同端点、`path=LanDirect`、`auth=token`、被控端 token 校验 1 次且 token 一致、合并选项保留控制端 token/DeviceName 与被控端 Verifier、
    日志无“跳过 LAN 凭据发送”、控制信道收发正常。
- `tests/P2PRemote.SelfTest/HostAgentTests.cs`
  - 新增“HostAgent LAN 选项携带同账号 AccountToken（回归）”：启动真实 HostAgent 后从注册表取回其常驻端点，断言 `AccountToken` 与 `Verifier` 均已填充。
- `tests/P2PRemote.ProtocolIT/AgentE2E.cs`
  - 新增同进程常驻端点 + 强制中继用例：Mock Punch `directFail=true` 下两端通过 `AcceptOnEndpointAsync` / `ConnectOnEndpointAsync`
    回退中继，断言 `path=Relay` 且控制信道收发成功。
- 反证：临时回退上述 3 个源码文件后，两项新增 LAN 回归均按预期失败（回退 WAN 超时 / `BuildLanOptions` 无 token）；恢复修复后全部通过。

## 3. 中继路径对比结论（8b3e312..54a88e2）

对比 v0.2.2（`8b3e312`）到 v0.2.3（`54a88e2`）中继相关改动：

- `ConnectionNegotiator.EstablishAsync`：仅增加 `sharedMode`（跳过 `punch.DetachLinkAsync`、用租约回调代替 `TakeTransportOwnership`）；
  中继建链仍走 `transport.CreateRelayLink(offer.RelayEndPoint)`，该方法仍会 `RegisterRelayEndPoint` 并注册中继源端点路由。
- `UnifiedUdpTransport`：仅拆分 LAN 入站/控制通道，新增 `SendToAsync`/`SetOnDisposed`；ARQ/中继按来源端点分流逻辑与 v0.2.2 一致。
- `PunchClient`：心跳 5s、重注册退避、并发分发 punch/incoming/connect、探针不改控制面目标；`relay_host/relay_port` 解析与中继地址使用与 v0.2.2 一致。
- `HostAgent`：常驻单 socket 端点，入站/发起会话结束时仅释放租约、不释放 socket；中继会话仍使用独立的中继链路视图。
- `Presence`/在线信标：使用独立临时 UDP socket，中继会话名 `ppr-presence-*` 与业务 session 不同；中继服务端按 `ip:port` 关联会话，不与业务端点冲突。

协议层共享端点强制中继用例在 Linux 与 Windows 均 PASS（小帧/控制信道，`path=relay`）。
因此未发现 v0.2.3 引入的中继回归；用户反馈的 v0.2.3 中继连不上判断为既有
“同 NAT 下直连握手超时回退中继后，2560×1600 大帧首帧 15s 内未到达”限制（此前已记录于 `WORK_SUMMARY_HOST.md` / `05-test.md`），
本次不扩大改动，不改动中继代码与服务端。LAN token 修复后，同局域网连接会优先直连，不再被迫回退 WAN/中继。

## 4. 验证结果

- Linux（.NET SDK 10.0.100，Release）：
  - `dotnet build` Session/SelfTest/ProtocolIT：0 警告 0 错误。
  - `P2PRemote.SelfTest` 完整模式：全部 PASS（含两项新增回归）；首次运行既有 ARQ 丢包用例偶发 30s 超时，重跑全部 PASS，与本次改动无关。
  - `ProtocolIT cross-account`（本地桩）：全部 PASS。
  - `ProtocolIT agent-e2e`（本地桩）：全部 PASS（含 `lan-token-connected`、`lan-probe`、`shared-endpoint-relay-path`、`shared-endpoint-relay-control`）。
- Windows（8.163.29.60:22266，.NET SDK 10.0.403，SSH 非交互/无前台窗口，未接管桌面）：
  - `dotnet build P2PRemote.sln -c Release`：**0 警告 0 错误**。
  - `P2PRemote.SelfTest --quick`：全部 PASS（含“LAN 同 device_id 双角色 + 同账号 token 直连（回归）”、“HostAgent LAN 选项携带同账号 AccountToken（回归）”）。
  - `ProtocolIT agent-e2e`：全部 PASS（含 `lan-token-connected` / `lan-probe` / `shared-endpoint-relay-path` / `shared-endpoint-relay-control`）。
  - `ProtocolIT cross-account`（本地桩）：全部 PASS。

## 5. 遗留风险与说明

1. **中继大帧限制仍在**：同 NAT 强制中继 2560×1600 首帧超时属既有吞吐/首帧限制，未在本次修复范围内；需后续专项优化中继大帧窗口/重传/吞吐。
2. **双机真实广播/组播 LAN 未复测**：受测试机 Public 网络位置与防火墙约束，本次验证为同机回环/双角色（Windows 与 Linux）；未修改防火墙或网络位置。
3. **HostAgent 默认信任/缓存改为 Shared**：生产默认路径与原 `HostConfigStore.LanTrustPath` 一致；如外部以自定义配置目录并依赖独立信任文件，可通过 `HostAgentOptions.LanTrustStore/LanPeerCache` 显式覆盖。
4. **Windows 验证环境**：本次在 SSH 非交互会话内完成构建与协议/回环测试，未启动前台窗口、未接管用户桌面；未进行交互桌面 UI 视觉验收。
5. **服务端**：未改服务端；未发现需记录的新服务端问题（中继大帧限制为客户端侧既有已知问题）。
