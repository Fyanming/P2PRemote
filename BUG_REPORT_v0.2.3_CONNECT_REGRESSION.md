# P2PRemote v0.2.3 连接回归问题定位报告

- 排查角色：Bug 查找师
- 日期：2026-12-27
- 对比范围：`v0.2.2 (8b3e312)` → `v0.2.3 (54a88e2)`
- 线上环境：Auth `8.163.29.60:10163`、Relay `8.163.29.60:63187`、Punch `47.114.87.165:3478`
- 原则：只读排查，未改动仓库代码、未改动任何服务端配置/服务

---

## 1. 结论摘要

**确认是 v0.2.3 引入的回归，根因在提交 `6ba0e59`（在线状态/单 socket 常驻端点改造），不是服务端 Punch/Relay/frp，也不是 `P2P_PUNCH_BIND_SOURCE` 导致。**

具体回归：

1. v0.2.3 为修复 `P2P_PUNCH_BIND_SOURCE=1` 下的来源绑定冲突，把「本机被控端（HostAgent）」与「本机控制端（RemoteViewModel）」合并到同一个进程内常驻端点 `LocalDeviceEndpoint`。
2. 控制端发起连接时改为 `ConnectionNegotiator.ConnectOnEndpointAsync`，LAN 选项取自 **HostAgent 创建的端点选项**：
   `LanDirectOptions? lan = endpoint.LanOptions ?? _lan;`
3. 而 `HostAgent.BuildLanOptions` 构造 `LanDirectOptions` 时 **没有填入 `AccountToken`**（虽然 `HostConfig.AccountToken` 已由登录会话同步）。
4. 于是同账号免密 LAN 连接在发现目标后，`LanDiscoveryClient.ConnectAsync` 判定「既无连接密码、也无 AccountToken」，直接放弃发送 `lan.connect` 并返回 `null`，随后回退 WAN 打洞：
   `[lan] 未提供 token 或连接密码，跳过 LAN 凭据发送并回退 WAN`
5. 两台机器处于同一 NAT（39.186.45.20）时，回退 WAN 后通常进入同 NAT 直连失败 → 中继；而 2560×1600 大帧经中继 15s 内收不到首帧是仓库 README 已记录的已知限制，用户侧表现为「局域网直连没走通、走中继也连不上」。

**动态复现已验证**：同一 `device_id` 先由 Host 选项创建端点、再由控制端选项复用时，端点保留的 `LanOptions.AccountToken = null`；LAN 发现成功但立即回退 WAN。仅把 Host 选项补上 `AccountToken` 后，同一套代码 LAN Direct 成功（`path=LanDirect`，被控端 token 校验 1 次）。

**WAN 打洞 / Relay 路径**：本次差异中未发现 v0.2.3 引入的服务端协议级回归；线上日志与公网中继实测表明 Punch 注册/心跳/connect、Relay 0x01/0x02/0x03 均正常，且 v0.2.3 单 socket 恰好消除了 v0.2.2 的 `heartbeat source mismatch`。19:55 的 v0.2.3 实测已成功走到 Relay `ready=2`，Relay 会话存活约 1 分钟（符合 ARQ 建链后首帧等待超时、用户关闭窗口的特征）；「中继也不成功」更可能是 LAN 被破坏后被迫落到同 NAT 中继大帧首帧超时，仍需客户端侧日志最终确认。

---

## 2. 两版本提交差异

`git log 8b3e312..54a88e2` 仅 3 个提交：

| 提交 | 时间 | 内容 | 是否涉及连接链路 |
|---|---|---|---|
| `6ba0e59` | 12-27 17:16 | fix(presence): 真实在线探测与单 socket 常驻注册，修复设备在线状态滞后/误判 | **是（回归来源）** |
| `45f9281` | 12-27 19:13 | fix(presence): 区分中继不可达与目标无应答，消除时间桶对时钟一致的依赖（v0.2.3-test2） | 否（仅 RelayPresence/DevicesViewModel/测试/版本号） |
| `54a88e2` | 12-27 19:45 | release: v0.2.3 版本元数据 | 否 |

`6ba0e59` 涉及连接链路的核心改动：

- 新增 `src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs`（同 device_id 单 socket 常驻端点 + 会话租约）
- `ConnectionNegotiator` 新增 `ConnectOnEndpointAsync` / `AcceptOnEndpointAsync`，App 改走该入口
- `HostAgent` 新增 `EnsureEndpointAsync`，监听先创建端点
- `UnifiedUdpTransport` 拆分 LAN 收包通道为 `LanHostIncoming` / `LanClientIncoming`
- `PunchClient` 改为常驻（心跳 5s、need_register 退避重注册、并发 punch/incoming 分发）
- `RelayPresence.cs` 新增在线信标/探测

---

## 3. 根因代码证据链（LAN Direct 选路）

### 3.1 v0.2.2（正常）

`8b3e312:src/P2PRemote.Session/ConnectionNegotiator.cs`

```csharp
// 第 162 行：控制端使用自己的 _lan（RemoteViewModel.BuildLanOptions 构造，含 AccountToken）
var lanClient = new LanDiscoveryClient(transport, _lan, identity, _log);
...
// 第 171 行
ArqConnection? lanConnection = await lanClient.ConnectAsync(peer, connectionPassword, _transportOptions, ct);
```

`8b3e312:src/P2PRemote.App/ViewModels/RemoteViewModel.cs` 第 1542 行：

```csharp
AccountToken = session.Token,
```

因此 v0.2.2 同账号免密 LAN 连接会把 token 发进 `lan.connect`，被控端校验通过，走 LAN Direct。

### 3.2 v0.2.3（回归）

1) 登录后 `MainViewModel` 调 `HostViewModel.SyncFromSessionAsync`，把 `session.Token` 写入 `HostConfig.AccountToken`：

`src/P2PRemote.App/Host/HostViewModel.cs:462-465`

```csharp
if (!string.Equals(_config.AccountToken, session.Token, StringComparison.Ordinal))
{
    _config.AccountToken = session.Token;
    changed = true;
}
```

2) `HostAgent.RunAsync` 监听时先创建常驻端点，端点 LAN 选项来自 `HostAgent.BuildLanOptions(cfg)`：

`src/P2PRemote.Session/Host/HostAgent.cs:432-447`

```csharp
LocalDeviceEndpoint endpoint = LocalDeviceEndpointRegistry.Acquire(cfg.DeviceId, cfg.DeviceSecret, _endpoints, lanOptions, _log);
var beacon = new PresenceBeacon(_endpoints, cfg.DeviceId, _log);
beacon.Start();
```

但 `BuildLanOptions` 构造 `LanDirectOptions` 时 **漏掉 `AccountToken`**：

`src/P2PRemote.Session/Host/HostAgent.cs:598-613`

```csharp
return new LanDirectOptions
{
    Enabled = true,
    BindAddress = bind,
    Port = cfg.LanPort,
    AdmissionPolicy = policy,
    Identity = identity,
    TrustStore = _trust,
    Cache = _cache,
    Verifier = verifier,
    DeviceName = cfg.DeviceName,
    ExtraDiscoveryEndpoints = extra,
    IncludeLoopbackInterfaces = cfg.LanIncludeLoopbackInterfaces,
    ReuseAddress = true,
    MulticastLoopback = true,
    // 缺少 AccountToken = cfg.AccountToken
};
```

3) 控制端 `RemoteViewModel` 用同一 `device_id` / `device_secret` 调 `LocalDeviceEndpointRegistry.Acquire`，拿到的是 HostAgent 已创建的那个端点：

`src/P2PRemote.App/ViewModels/RemoteViewModel.cs:1246-1264`

```csharp
LocalDeviceEndpoint endpoint = LocalDeviceEndpointRegistry.Acquire(
    session.DeviceId,
    session.DeviceSecret,
    ServerEndpoints.Default,
    lanOptions,          // 控制端自己的 lanOptions 含 AccountToken
    HandleLog);
...
var conn = await negotiator.ConnectOnEndpointAsync(
    endpoint, session.DeviceId, session.DeviceSecret,
    _request.Device.DeviceId, _request.ConnectionPassword, ct);
```

4) `LocalDeviceEndpoint.MergeLanOptions` 只在「旧选项没有 Verifier、新选项有 Verifier」时才替换；Host 选项带 Verifier，因此控制端选项（含 token）被丢弃，`AccountToken` 仍为 null：

`src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs:71-85`

```csharp
internal void MergeLanOptions(LanDirectOptions? lan)
{
    if (lan is null) return;
    lock (_gate)
    {
        if (_lanOptions is null || (_lanOptions.Verifier is null && lan.Verifier is not null))
        {
            _lanOptions = lan;
        }
    }
}
```

5) `ConnectOnEndpointAsync` 优先使用端点上的 Host 选项：

`src/P2PRemote.Session/ConnectionNegotiator.cs:241-254`

```csharp
LanDirectOptions? lan = endpoint.LanOptions ?? _lan;
bool lanActive = lan is { Enabled: true } && lan.Identity is not null
                 && lan.Identity.DeviceId == deviceId && endpoint.Transport.LanEnabled;
...
var lanClient = new LanDiscoveryClient(endpoint.Transport, lan, identity, _log);
LanPeerInfo? peer = await lanClient.DiscoverAsync(targetDeviceId, allowCache: true, ct);
...
ArqConnection? lanConnection = await lanClient.ConnectAsync(peer, connectionPassword, _transportOptions, ct, takeTransportOwnership: false);
```

6) `LanDiscoveryClient.ConnectAsync` 因 `connectionPassword == null` 且 `_options.AccountToken == null` 直接放弃 LAN：

`src/P2PRemote.Session/Lan/LanSession.cs:413-429`

```csharp
if (!string.IsNullOrEmpty(connectionPassword)) { ... password ... }
else if (!string.IsNullOrEmpty(_options.AccountToken)) { ... token ... }
else
{
    _log?.Invoke("[lan] 未提供 token 或连接密码，跳过 LAN 凭据发送并回退 WAN");
    return null;
}
```

随后 `ConnectOnEndpointAsync` 打印 `LAN 直连建链超时/失败，回退 WAN 打洞`，进入 Punch。

### 3.3 影响边界

- **受影响**：同账号免密（无连接密码）+ 本机 Host 正在监听（App 默认行为，登录后自动启动 HostAgent）时的 LAN Direct。
- **不受影响**：跨账号「设备码 + 密码」LAN（`connectionPassword` 非空，走 password 分支）；本机 Host 未启动/策略 Off 时控制端自己创建端点（选项含 token）。
- 由于 `ConnectOnEndpointAsync` 复用 Host 选项，还连带导致：控制端自己的 `LanPeerCache`（Shared）与 `ExtraDiscoveryEndpoints` 被 Host 选项覆盖，LAN 发现缓存/自定义发现端点行为与 v0.2.2 不一致（次要影响）。

---

## 4. 动态复现结果（使用仓库真实 Session 代码）

在 `/tmp` 安装 .NET 10.0.405 SDK，复制仓库 `src/P2PRemote.Session` 等工程到 `/tmp/p2p-repro`（未改仓库代码），编写最小复现程序模拟 App 的双角色场景：

- 进程 A：同一 `device_id` 先以 Host 选项 `Acquire` 端点，再以控制端选项（含 `AccountToken="same-account-token"`、`Verifier=null`）`Acquire` 复用同一端点；
- 进程 B（127.0.0.2:47820）：以被控端选项 `AcceptOnEndpointAsync` 监听；
- A 调 `ConnectOnEndpointAsync(..., connectionPassword: null)`。

### 4.1 复现（Host 选项无 AccountToken，等同当前 v0.2.3 代码）

```text
[repro-no-host-token] sameEndpoint=True endpoint.LanOptions.AccountToken=<null>
[B] [lan] 回复 lan.query -> 127.0.0.1:47820 requester=111111111 busy=False
[A] [lan] TOFU 固定被控端公钥 device=222222222
[A] [lan] 发现目标 222222222 @ 127.0.0.2:47820 policy=same_account_and_device_code
[A] [negotiate] LAN 发现目标 222222222 @ 127.0.0.2:47820，尝试 LAN 直连
[A] [lan] 未提供 token 或连接密码，跳过 LAN 凭据发送并回退 WAN
[A] [negotiate] LAN 直连建链超时/失败，回退 WAN 打洞
outcome=... hostAccepted=False tokenVerifierCalls=0
```

### 4.2 对照（仅把 Host 选项补上 AccountToken，等同修复后）

```text
[control-host-token] sameEndpoint=True endpoint.LanOptions.AccountToken=same-account-token
[A] [lan] 发现目标 444444444 @ 127.0.0.2:47820 policy=same_account_and_device_code
[B] [lan] 接受 LAN 连接来自 333333333@127.0.0.1:47820（token）
[A] [negotiate] LAN 直连成功 444444444 @ 127.0.0.2:47820
[B] [negotiate] LAN 直连成功（被控端） peer=333333333 @ 127.0.0.1:47820
outcome=connected path=LanDirect hostAccepted=True tokenVerifierCalls=1
```

结论：LAN 发现本身正常；唯一阻断点就是复用 Host 选项后 `AccountToken` 丢失。

### 4.3 现有测试为何未拦住

- `tests/P2PRemote.SelfTest/Program.cs` 的 LAN 自测走的是旧入口 `ConnectionNegotiator.ConnectAsync/AcceptAsync`（直接使用控制端自己的 `_lan`），且用「设备码+密码」而非同账号 token；
- `tests/P2PRemote.ProtocolIT/AgentE2E.cs` 新增的端点复用测试调用 `Acquire(..., lan: null, ...)`，只覆盖 WAN，没有覆盖端点复用下的 LAN。

---

## 5. 三条路径逐项结论

### 5.1 路径 1：LAN Direct（UDP 47820 发现 → 建链）——**确认回归**

- 代码：见第 3 节。v0.2.3 在发现目标后因 `AccountToken=null` 不发 `lan.connect`，直接回退 WAN。
- 服务端/线上证据：用户两台设备 `433698317`、`458495924`（均属账号 `laofei`，公网出口均为 `39.186.45.20`）在 v0.2.3 的 19:55 尝试中，Punch 日志出现 `connect` 记录；若 LAN Direct 成功，正常情况下不会走到 Punch。
- 动态复现：见第 4 节（复现失败 / 补 token 成功）。
- 待确认：用户两台机器的网络位置/`LanMode` 是否确实开启 LAN（若为 Public 且未显式开启，两版本都会走 WAN，需用户确认）。

### 5.2 路径 2：WAN 打洞（Punch connect → punch/incoming → 直连 ARQ）——**未发现 v0.2.3 回归**

- `P2P_PUNCH_BIND_SOURCE`：线上 `C:\p2p-punch\start-punch.bat` 明确设置 `set P2P_PUNCH_BIND_SOURCE=1`，线上 `punch-server.js`（12-26 17:31 版本）在 heartbeat/connect 上做来源地址+端口绑定校验（第 324/395 行附近）。
- v0.2.2 时期（服务 12-26 17:37 启动后）日志存在大量来源不匹配：
  - `[Punch] connect rejected (source mismatch) src=330497580 ...`（punch.log 第 10/18/22/40/52/63/75/87/98/110 行）
  - `[Punch] heartbeat source mismatch rejected device=433698317 ...`（第 1541、1586-1621 行等）
  - 原因：v0.2.2 同进程 Host 与控制端各建一个 socket、同 device_id 反复覆盖注册端点。
- v0.2.3 单 socket 常驻端点修复了该问题：
  - 19:55 的 connect 被正常接受：`[Punch] connect session=847b71fe... src=433698317(39.186.45.20:7547) dst=458495924(39.186.45.20:7488) auth=same_owner e2e=false`（punch.log 第 1875 行）
  - 此后无 `heartbeat source mismatch`，设备保持在线约 4 分钟，直到用户关闭/退出。
- 结论：`P2P_PUNCH_BIND_SOURCE` **不是 v0.2.3 失败原因**；相反 v0.2.3 在这一点上优于 v0.2.2。不要为此关闭服务端 BIND_SOURCE。

### 5.3 路径 3：Relay（0x01/0x03 ready 后转发）——**服务端/注册正常；客户端侧未见 v0.2.3 回归**

- 线上 Relay 日志：会话 `847b71fe` 两侧登记成功：
  - `[Relay] register session=847b71fe... side=a ep=127.0.0.1:54087 ready=1`
  - `[Relay] register session=847b71fe... side=b ep=127.0.0.1:54088 ready=2`
  - 之后每 ~10s 保活，持续约 1 分钟后停止，120s 空闲后在 `relay.log` 第 8904 行被清理。
- 公网中继实测（在打洞服务器上用两个临时 UDP socket 经公网 `8.163.29.60:63187` 做 0x01 登记 + 0x02 双向转发）：`ready=2`，A→B、B→A 均收到，回包源地址确认为 `8.163.29.60:63187`。测试会话自动过期，临时文件已清理。
- 线上 Relay 脚本与仓库 `server/relay/relay-server.js` 仅差 UDP 收发缓冲设置（4MB/1MB），转发/会话逻辑一致。
- 客户端 v0.2.2→v0.2.3 的 `RelayDatagramLink`、`ArqConnection` 未改动；`UnifiedUdpTransport` 中继路由逻辑未变；`PunchClient` 在共享模式保持心跳不影响 `_relayChannel`。
- 推论：Relay 协议层可用。19:55 会话存活约 1 分钟、随后关闭，符合「ARQ 已建立 → 2560×1600 大帧经同 NAT 中继未在 15s 内出首帧 → 用户取消/关窗」的已知限制（README 4.11「跨账号公网票据」记录：同 NAT 下中继路径 2560×1600 大帧 15s 内未收到首帧，未根因）。
- **待验证假设**：用户所说「走中继也连接不成功」是否即首帧超时/画面不出（需客户端 UI 错误文案/日志确认）；目前无证据表明 Relay 注册/ready/转发在 v0.2.3 退化。

### 5.4 其它核查项

- **认证 / frp 隧道**：实测公网 `http://8.163.29.60:10163/api/meta` 返回 200 正常 JSON；`frp-watchdog.log` 最近巡检 `svc/frpConn/auth8080/relay3479/public10163/tunnel/authHttps/publicHttps` 全 True，`failCount=0`。团队档案中「10163 建连返回空/frp 隧道中断」本次未复现，与 v0.2.3 回归无关。
- **设备凭证/票据/端口**：线上 Punch 接受 `433698317 → 458495924` 同账号 connect，凭证有效；跨账号 ticket 路径本次不涉及；端口未变。
- **在线状态刷新副作用**：PresenceBeacon/PresenceProbeClient 使用独立 UDP socket 与 Relay 的 `ppr-presence-*` 会话，不占用 Punch 端点 socket、不与 32 位 hex 真实中继会话冲突；relay.log 中 `ppr-presence` 记录量很大（约 7323 行）但未见干扰真实会话。`PresenceClock` 每次校准时新建 `HttpClient`，Auth 不可达时可能产生较多短连接（次要资源问题，非本次根因）。

---

## 6. 影响范围

- 所有升级到 v0.2.3、本机 Host 正在监听（登录后默认自动启动）且使用**同账号免密**发起连接的客户端：LAN Direct 必然失效，强制回退 WAN。
- 同局域网/同 NAT 场景：回退 WAN 后直连常因 NAT 回流失败，落到中继；大分辨率视频在已知的中继首帧问题上表现为「连接不成功」。
- 跨账号「设备码+密码」LAN 连接不受此缺陷影响。
- 纯跨公网 WAN 直连/中继的协议行为未发现 v0.2.3 回归（仍需真实双机公网回归确认）。

---

## 7. 修复 / 回退建议

### 7.1 最小修复（推荐，不整体回退）

回归由 `6ba0e59` 的端点复用引入，`45f9281`、`54a88e2` 无需回退。建议二选一或同时做：

1. `src/P2PRemote.Session/Host/HostAgent.cs` 的 `BuildLanOptions` 补上：
   ```csharp
   AccountToken = string.IsNullOrEmpty(cfg.AccountToken) ? null : cfg.AccountToken,
   ```
   并确保 `HostConfig.AccountToken` 在登录/恢复后已同步（现有 `SyncFromSessionAsync` 已做）。
2. `src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs` 的 `MergeLanOptions` 在保留 Host 选项（带 Verifier）的同时合并控制端选项的 `AccountToken`/`DeviceName` 等控制端字段；或让 `ConnectOnEndpointAsync` 在 `_lan` 非空时优先使用 `_lan` 的客户端字段（同时保留 `endpoint.Transport` 与端点身份）。
3. 顺带修正 `ConnectOnEndpointAsync` 中 `lan.Cache`/`TrustStore` 使用 Host 私有实例的问题（改用 `LanPeerCache.Shared` / `LanTrustStore.Shared` 或合并），避免 LAN 发现缓存与信任库双实例不一致。
4. 补充回归测试：
   - 同 `device_id` 双角色（Host 先创建端点、控制端复用）下，同账号 token 的 LAN Direct 应得到 `path=lan`；
   - 断言 `ConnectOnEndpointAsync` 发出的 `lan.connect` 携带 token（verifier 被调用）。

### 7.2 如必须整体回退

- 回退到 `8b3e312`（v0.2.2）可恢复 LAN Direct；但会同时丢掉在线状态探测与单 socket 端点修复，且服务端 `P2P_PUNCH_BIND_SOURCE=1` 仍开启，v0.2.2 的 `heartbeat/connect source mismatch` 会重新出现（历史日志已见）。
- 因此建议 **不要整体回退 `6ba0e59`**，采用 7.1 的定点修复；若发布窗口紧急，至少先回退 `ConnectionNegotiator.ConnectOnEndpointAsync` 对 `endpoint.LanOptions` 的依赖（LAN 客户端字段改用控制端 `_lan`）。

---

## 8. 验证方法 / 回归清单

1. **单测/协议测试**：新增并运行「同 device_id 双角色 + 同账号免密 LAN」用例，确认日志出现 `LAN 直连成功` 且不再出现 `[lan] 未提供 token 或连接密码`。
2. **双机同局域网**：两台 v0.2.3 修复版登录同账号（确认设置中 LAN 为「开启」或网络为专用），从 A 连 B：
   - 期望路径 `LAN Direct`（`LastPathKind=LanDirect`，`[negotiate] LAN 直连成功`）；
   - 期望不产生 Punch `connect` 日志。
3. **双机跨公网**：A、B 不同网络，验证 WAN Direct / Relay 回退；核对 Punch 日志无 `connect rejected (source mismatch)`，Relay 日志 ready=2 且会话保活。
4. **跨账号设备码+密码**：回归 LAN 与公网票据路径。
5. **观察项**：同 NAT 下 Relay 2560×1600 首帧超时问题建议单独立项（与本回归独立）。

---

## 9. 待验证假设 / 需用户本机环境提供的信息

以下信息无法从服务端/仓库获得，需用户配合：

1. 两台机器的网络位置与 LAN 设置：`Get-NetConnectionProfile`（Private/Public）、`%LOCALAPPDATA%\P2PRemote\host.json` 中 `LanMode`/`LanAdmissionPolicy`（勿发 `DeviceSecret`/密码）、设置页「局域网直连」是否开启。
2. 两台机器是否都已升级到 v0.2.3，还是仅控制端升级；被控端 Host 的策略（Ask/Allow）及是否弹出过确认框。
3. 远控窗口的错误卡片标题/正文/提示原文，以及连接进度停留在哪一步（`正在发现局域网设备…` / `正在打洞探测…` / `正在建立中继会话…` / `等待首帧` / `连接超时`）。
4. 被控端（目标机）Host 侧日志（可用 `P2PRemote.App.exe --log-file C:\temp\p2p-host.log` 复现一次），重点看是否出现 `收到入站连接`、`路径=relay/direct/lan`、`本机会话占用中`、`已拒绝入站会话`。
5. 如方便，抓包过滤 UDP 47820 / 3478 / 63187，确认是否有 `lan.query/lan.reply`、是否发出 `lan.connect`。
6. 确认「走中继也连接不成功」的具体表现：是 ARQ 阶段报错（如 `等待中继会话就绪超时`）、首帧等待超时、还是被控端拒绝。

---

## 10. 证据索引

- 代码：
  - `src/P2PRemote.Session/Host/HostAgent.cs:432-447`（端点由 Host 选项创建）、`:573-614`（BuildLanOptions 缺 AccountToken）
  - `src/P2PRemote.Session/Punch/LocalDeviceEndpoint.cs:71-85`（MergeLanOptions 丢弃控制端选项）
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:241-254`（LAN 使用 endpoint.LanOptions）
  - `src/P2PRemote.Session/Lan/LanSession.cs:413-429`（无 token/密码则回退 WAN）
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs:1246-1264,1546-1556`
  - `src/P2PRemote.App/Host/HostViewModel.cs:462-465`
- 线上服务：
  - `47.114.87.165:C:\p2p-punch\start-punch.bat`：`set P2P_PUNCH_BIND_SOURCE=1`
  - `47.114.87.165:C:\p2p-punch\punch-server.js`（12-26 17:31）：BIND_SOURCE 校验位于 heartbeat/connect 分支
  - `punch.log` 第 1875 行（v0.2.3 19:55 connect 成功）；第 1541/1586-1621 行等（v0.2.2 时期 source mismatch）；第 10-110 行（早期 connect source mismatch）
  - `relay.log` 第 8357-8541 行（session 847b71fe ready=2 与保活）、第 8904 行（120s 空闲清理）
  - `frp-watchdog.log` 最近巡检全 True；公网 `/api/meta` 实测 200
- 动态复现：`/tmp/p2p-repro`（临时目录，未写入仓库），输出见第 4 节。
