# P2PRemote v0.2.2（8b3e312）设备在线状态 Bug 根因报告

- 分析对象：`P2PRemote` main 提交 `8b3e312`（tag `v0.2.2`）
- 分析时间：2026-12-27 16:30–16:50（Asia/Shanghai）
- 实测环境：
  - 被控端/控制端 A：GPU 验证机（`8.163.29.60:32322`，Windows 用户 `LaoFei`，`host.json` 设备码 `433698317`）
  - 被控端/控制端 B：中继服务器本机桌面（`8.163.29.60:22266`，Windows 用户 `laofei`，`host.json` 设备码 `458495924`）
  - 线上服务：Auth `8.163.29.60:10163`、Relay `8.163.29.60:63187`、Punch `47.114.87.165:3478`
- 约束：仅做只读检查与只读 UDP 探针，未改动线上服务、未重启机器、未修改永久显示设置。

---

## 1. 根因结论（摘要）

### 1.1 主根因（P0，直接解释"Host 上线后控制端仍显示不在线、无法发起"）

**v0.2.2 客户端与服务端之间根本不存在"设备在线状态"数据链路，控制端列表的在线状态是一个纯本地、无轮询、且会被失败尝试永久污染的状态机。**

证据分三层：

1. **Auth 设备列表接口没有 `online` 字段，也没有计算在线状态**
   - 仓库 `server/auth/auth-server.js`：
     - `POST /api/login` 返回设备仅 `{ device_id, created }`（第 236–239 行）
     - `GET /api/device` 返回设备仅 `{ device_id, created }`（第 258–266 行）
   - 线上实际部署的 `C:\p2p-relay\auth-server.js` 同样只返回 `{ device_id, created }`（第 416–419、442–445 行）。
   - 线上用控制端 token 实测 `GET /api/device`（2026-12-27 16:46 左右）：
     ```json
     {"ok":true,"devices":[
       {"device_id":"433698317","created":1798355597390},
       {"device_id":"458495924","created":1798355839308}
     ]}
     ```
     没有任何 `online` / `last_seen` 字段。Auth 不缓存设备列表，只是原样映射 `db.devices`；`db.devices` 中也没有在线字段。

2. **Punch 服务端只在自己的内存 Map 里维护在线状态，既不对外提供按设备查询，也不同步给 Auth**
   - 仓库 `server/punch/punch-server.js`：
     - `STALE_MS = 30 * 1000`（第 31 行）
     - `devices: Map<device_id, {addr, port, lastSeen, owner}>`（第 38 行）
     - `heartbeat` 只刷新 `lastSeen`，响应只给全局 `online_devices` 计数；未知设备返回 `need_register:true`（第 124–130 行）
     - `register` 校验凭证后写入 Map（第 132–141 行）
     - `connect` 用 `Date.now() - lastSeen > STALE_MS` 判断双方在线（第 154–159 行）
     - 每 10 秒清理过期设备（第 196–211 行）
   - 线上部署的 `C:\p2p-punch\punch-server.js`（561 行，比仓库 214 行更新）同样只有 UDP 协议，没有 HTTP/查询接口；`online_devices` 仍是全局计数，不返回具体设备是否在线。
   - 线上只读探针（从 `8.163.29.60` 向 `47.114.87.165:3478` 发 `heartbeat`，因来源与注册端点不同按 BIND_SOURCE 逻辑只返回 `need_register`，不更新 `lastSeen`）：
     - `433698317` → `{"type":"heartbeat_ack","online_devices":2,"need_register":true}`
     - `458495924` → `{"type":"heartbeat_ack","online_devices":2,"need_register":true}`
     - `999999999` → `{"type":"heartbeat_ack","online_devices":0,"need_register":true}`
     - 说明：**实测时 Punch 内存里两台设备都已在线（`online_devices=2`），但 Auth/控制端无法获知。**

3. **控制端设备列表没有在线状态来源、没有轮询、且失败后会把目标永久标为离线**
   - 客户端模型 `DeviceInfo` 只有 `DeviceId`/`Created`（`src/P2PRemote.Session/Auth/AuthClient.cs:56-64`），没有 `online`。
   - 设备列表初始状态：`DevicesViewModel.CreateRemoteDevice` 固定 `Presence = DevicePresence.Unknown`（`src/P2PRemote.App/ViewModels/DevicesViewModel.cs:686-702`，第 699 行）；UI 对 `Unknown` 显示"同账号"（蓝色点），不是"在线"（`src/P2PRemote.App/Models/DeviceModel.cs:84-100`）。
   - 刷新时机：只有登录时（`MainViewModel.HandleLoggedIn` 调 `RefreshDevicesAsync`，`MainViewModel.cs:73-91`；恢复会话时 `AuthService.TryRestoreAsync` 调 `GetDevicesAsync`，`AuthService.cs:32-56`）和用户手动点刷新（`DevicesViewModel.RefreshAsync`，`DevicesViewModel.cs:578-600`；`ShellViewModel.RefreshCommand`，`ShellViewModel.cs:61-65`）。**没有定时器、没有轮询、切回设备页不刷新**（`ShellViewModel.ShowDevices`，`ShellViewModel.cs:205-215` 只切页面）。全仓库搜索 `DispatcherTimer/PeriodicTimer`，设备列表相关无任何定时刷新。
   - 在线状态唯一变更入口：`RemoteViewModel` 在 ARQ 连接成功后才回调 `ReportDevicePresence(id, true)`（`RemoteViewModel.cs:1265`）；连接失败时（Punch 错误、超时、HTTP/Socket 异常、其他异常）一律回调 `ReportDevicePresence(id, false)`（`RemoteViewModel.cs:1680-1703`）。
   - `DevicesViewModel.MarkDevicePresence` 直接把 `Presence` 置为 `Online` 或 `Offline`（`DevicesViewModel.cs:375-388`）；`_observedPresence` 只写不读（第 21、383、605 行），无过期时间/TTL。
   - 一旦被标 `Offline`：
     - `DeviceModel.CanConnect => !IsLocal && !IsOffline`（`DeviceModel.cs:75`）
     - `DevicesViewModel.SelectedCanConnect` 同样要求 `!IsOffline`（`DevicesViewModel.cs:188`）
     - `ConnectDevice` 直接拦截并提示"该设备当前离线，暂时无法发起远控"（`DevicesViewModel.cs:415-419`）
     - 手动刷新 `LoadDevices` 会重建模型并把远端设备重置回 `Unknown`（`DevicesViewModel.cs:602-666`），**仍然不会显示"在线"**；只有真正连上一次才可能变 `Online`。
   - 因此：
     - Host 在线时，控制端列表初始只显示"同账号"（蓝色），不会在数秒内变"在线"；
     - 只要用户在 Host 未就绪时点过一次连接并失败（或本机网络/Punch 临时异常导致失败），目标就被永久标成"离线"并禁用连接入口，之后 Host 上线也不会恢复，直到手动刷新（退回"同账号"）或重启 App。

> 结论：**主因不是 Host 没注册/心跳不生效，而是"控制端在线状态没有任何服务端数据源 + 客户端无轮询 + 失败即永久离线"三者叠加。**

### 1.2 次根因/叠加缺陷（P1，导致在线抖动与偶发连接失败）

1. **同一 device_id 在多个 UDP socket 上注册，互相覆盖端点；线上 Punch 又启用了来源绑定，导致心跳被判 mismatch**
   - 客户端每台机器同时存在两个使用同一 `device_id` 的 Punch 注册：
     - HostAgent 常驻监听 socket（`HostAgent.RunAsync → ConnectionNegotiator.AcceptAsync → new UnifiedUdpTransport + new PunchClient`，`HostAgent.cs:146-222`、`ConnectionNegotiator.cs:357-390`）。
     - 控制端发起连接时 `ConnectionNegotiator.ConnectAsync` 又新建一个临时 `UnifiedUdpTransport` 和 `PunchClient`，用**同一个本机 device_id** 调 `RegisterAsync`（`ConnectionNegotiator.cs:139-206`，`PunchClient.cs:67-128`）。临时 socket 的 `register` 会无条件覆盖 Punch `devices` Map 中该设备原本的常驻端点（仓库 `punch-server.js:139`，线上 `punch-server.js:367-370`）。
   - 线上 Punch 启动脚本 `C:\p2p-punch\start-punch.bat` 设置了 `P2P_PUNCH_BIND_SOURCE=1`；线上 `punch-server.js:319-340` 对 `heartbeat` 校验 `d.addr/port === rinfo.address/port`，不一致直接返回 `need_register:true` 且不刷新 `lastSeen`（线上第 324–336 行）；`connect` 也做同样校验（第 395–411 行）。
   - 线上日志（`C:\p2p-punch\logs\punch.log`，探针前快照）已出现大量证据：
     - `heartbeat source mismatch rejected device=433698317 ip=39.186.45.20 need_register` × 22
     - `heartbeat source mismatch rejected device=330497580 ip=39.186.45.20 need_register` × 20
     - `heartbeat source mismatch rejected device=228840781 ip=39.186.45.20 need_register` × 12
     - `connect rejected (source mismatch) src=330497580 ip=39.186.45.20` × 10
   - 本地复现（用线上同版 `punch-server.js` + `P2P_PUNCH_BIND_SOURCE=1` + 仓库 Auth）已确认：
     - 设备 A 的常驻 socket 注册后，第二个 socket 用同一 A 再注册；常驻 socket 心跳收到 `{"online_devices":1,"need_register":true}`，Punch 打印 `heartbeat source mismatch rejected device=...`。
     - 设备 B 的常驻 socket 注册后，B 的"发起连接临时 socket"再注册覆盖；A 向 B 发起 `connect` 时，`incoming` 被发到 B 的临时 socket，B 的常驻监听 socket 收不到任何数据。
   - 影响：控制端本机发起一次连接/失败重试，就会把自己的注册端点短暂切到临时 socket；常驻 Host 心跳被拒后靠 `need_register` 触发重注册（`PunchClient.cs:416-430`、`366-382`）才恢复，期间存在"目标端点指向错误 socket / 被误判离线"的窗口；若线上未启用 BIND_SOURCE，心跳会直接把端点改回常驻 socket，但窗口内 `incoming` 仍可能丢失。

2. **Host 进入会话/探测后停止心跳，超过 30 秒会被 Punch 判离线**
   - `PunchClient.ProbeAsync` 一开始就 `_heartbeatEnabled = false`（`PunchClient.cs:258`）；`DetachLinkAsync` 也停止心跳并取消任务（`PunchClient.cs:292-311`）。
   - `ConnectionNegotiator.EstablishAsync` 在打洞/中继前调用 `ProbeAsync`/`DetachLinkAsync`（`ConnectionNegotiator.cs:565-630`），Host 会话期间不再有心跳；Punch 30 秒后清理该设备（`punch-server.js:197-204`，线上 531–538）。
   - 会话结束回到 `HostAgent.RunAsync` 外层循环才重新注册（`HostAgent.cs:283-291`、循环 159–388）。即：**Host 正在被远控超过 30 秒时，Punch 认为它离线**；其他控制端连接会收到"目标设备不在线"（而非"被控端忙"）。本次未做长会话实测，属于代码级确定结论，列入回归项。

3. **Host 正常退出没有主动注销，离线判定最坏延迟约 30–40 秒**
   - `HostAgent.DisposeAsync` 只取消生命周期 CTS（`HostAgent.cs:697-714`）；`PunchClient.DisposeAsync` 只停心跳（`PunchClient.cs:459-484`）；协议无 `unregister` 消息。
   - Punch 依赖 `STALE_MS=30s` + 10 秒清理周期，最坏约 40 秒后 `devices.delete`。控制端无轮询再叠加一次延迟。

4. **线上服务端版本领先于仓库，行为不一致**
   - 仓库 `server/punch/punch-server.js`：214 行 / 9622 B / sha256 `2352aac0...`；线上 `C:\p2p-punch\punch-server.js`：561 行 / 24471 B / sha256 `a91d4840...`（含 E2E 签名、Auth TLS 指纹固定、register 限速、`P2P_PUNCH_BIND_SOURCE`）。
   - 仓库 `server/auth/auth-server.js`：412 行 / 18017 B / sha256 `a1c4d651...`；线上 `C:\p2p-relay\auth-server.js`：738 行 / 31785 B / sha256 `2805d18c...`（含 HTTPS、E2E 身份公钥接口）。
   - 本次线上日志中的 `heartbeat source mismatch` / `connect rejected (source mismatch)` 即来自线上新增的 BIND_SOURCE 逻辑，仓库代码里没有这段，容易导致"按仓库代码排查不出问题"。

5. **心跳失败处理较弱（P2）**
   - 客户端不跟踪是否收到 `heartbeat_ack`；`need_register` 时只 fire-and-forget 发一次 `register`（`PunchClient.cs:366-382`、`424-428`），不确认 `registered` 响应、不重试/退避。
   - `RegisterAsync` 每 500ms 重发一次 `register`，最多约 5 秒 10 次（`PunchClient.cs:86-128`，`RegisterRetryMs=500`）；线上又新增每设备每分钟 30 次 register 限速（线上 `punch-server.js:45-46, 348-355`），Auth 回调慢或网络抖动时存在触发限速、进入"注册失败→重试"循环的风险。

---

## 2. 对 5 个排查面的逐项回答

### 2.1 Host 端注册/心跳

| 问题 | 结论 | 证据 |
|---|---|---|
| 注册时机 | App 启动即尝试启动 HostAgent：`MainViewModel.InitializeAsync` 先 `_host.EnsureStartedAsync()`，再恢复登录会话；登录/恢复后 `SyncFromSessionAsync` 写入 `host.json` 并再次 `EnsureStartedAsync`。前提：`host.json` 已有 `device_id`+`device_secret` 且准入策略非 `Off`。 | `MainViewModel.cs:44-58`、`HostViewModel.cs:484-491`、`HostViewModel.cs:732-806`、`HostAgent.cs:162-180`、`HostAgent.cs:540-569`、`ConnectionNegotiator.cs:520-525` |
| 注册流程 | `HostAgent.RunAsync` → `ConnectionNegotiator.AcceptAsync` → 新建 `UnifiedUdpTransport`/`PunchClient` → `PunchClient.RegisterAsync` 发 `{type:"register", device_id, device_secret}` → 等 `registered` → `WaitPunchAsync` 长等待。 | `HostAgent.cs:221-222`、`ConnectionNegotiator.cs:357-390`、`PunchClient.cs:86-128` |
| 心跳周期 | 10 秒一次 `{type:"heartbeat", device_id}`；构造 `PunchClient` 即启动循环，首次在 10 秒后。 | `PunchClient.cs:67-76`、`340-364` |
| 心跳失败处理 | 不检查 ack/连续失败；收到 `heartbeat_ack{need_register:true}` 时后台发一次 `register`（不等待/不确认）；`register` 返回 `error` 时若正在 `WaitPunchAsync` 会抛 `PunchException`，HostAgent 记日志后等 2 秒重建监听；否则可能留在消息通道里。 | `PunchClient.cs:366-382`、`416-430`、`168-172`、`HostAgent.cs:309-317` |
| 退出注销 | 无主动注销。仅取消 CTS、停心跳；Punch 靠 30 秒无心跳 + 10 秒清理周期删除。 | `HostAgent.cs:697-714`、`PunchClient.cs:459-484`、`punch-server.js:31,196-211` |
| 线上是否真的注册成功 | **是**。两台实测机 App 启动后 Punch `online devices` 在 1 个 60 秒 tick 内由 0→1→2，与进程启动时间吻合；16:46 实测 `online_devices=2` 且两台设备均能被探针命中（返回 `online_devices:2`）。 | 进程启动 16:34:22 / 16:38:15；Punch 日志末尾连续 8 个 `online devices: 2` tick；只读 UDP 探针响应 |

### 2.2 Punch 服务端在线判定

| 问题 | 结论 | 证据 |
|---|---|---|
| 注册表结构 | 内存 `Map<device_id, {addr, port, lastSeen, owner, ...}>`；线上另含 `clientVersion/caps/identityPub`。无持久化、无对外查询接口。 | 仓库 `punch-server.js:38`；线上 `punch-server.js:64-65` |
| 30 秒判离线 | `STALE_MS=30s`；`connect` 校验 `now - lastSeen > STALE_MS`；每 10 秒清理过期项并打 `device ... offline (timeout)`。 | 仓库 `punch-server.js:31,154-159,196-211`；线上 `punch-server.js:41,388-393,530-546` |
| 心跳刷新条件 | 设备必须已存在；线上 `BIND_SOURCE=1` 时还要求来源 IP+端口与注册一致，否则返回 `need_register:true` 且**不刷新 lastSeen**。 | 仓库 `punch-server.js:124-130`；线上 `punch-server.js:319-340`；`start-punch.bat` |
| 注册覆盖/key 不匹配 | device_id 字符串 key 一致（两端都 `String(...)`），不是 key 类型不匹配；但 `register` 无条件 `devices.set` 覆盖旧端点。同机多 socket 用同一 device_id 注册会互相覆盖，配合 BIND_SOURCE 产生心跳 mismatch。 | 仓库 `punch-server.js:139`；线上 `punch-server.js:367-370`；线上日志 mismatch 计数；本地复现 |
| 线上实测 | 当前 16:46 两台设备均在线；但历史上出现 54 次 heartbeat mismatch（3 台设备）与 10 次 connect source mismatch。 | `C:\p2p-punch\logs\punch.log` |

### 2.3 控制端设备列表在线状态来源

| 问题 | 结论 | 证据 |
|---|---|---|
| 是否用登录快照 | 是。登录/恢复时各拉一次 `/api/device`，结果作为 `initialDevices` 构造 `DevicesViewModel`；之后不自动更新。 | `MainViewModel.cs:73-91`、`AuthService.cs:32-56`、`ShellViewModel.cs:40-44` |
| 本地缓存/TTL | 没有真正的在线缓存/TTL。`_observedPresence` 只写不读，`LoadDevices` 时清空；`DeviceModel.Presence` 只是内存枚举，无时间戳。 | `DevicesViewModel.cs:21,375-388,602-666` |
| 刷新时机 | 仅登录/恢复会话 + 手动刷新按钮；无定时轮询、无切页刷新、无窗口激活/网络恢复刷新。 | `ShellViewModel.cs:61-65,205-215`；`DevicesViewModel.cs:578-600`；全仓无设备列表 Timer |
| 同账号接口 `online` 含义 | 接口没有 `online` 字段，无法表达含义；客户端 `DeviceInfo` 也未定义。 | `AuthClient.cs:56-64`；线上 API 实测响应 |
| 失败后行为 | 任意连接失败（Punch/超时/本机网络/未知异常）都把目标置 `Offline`；随后按钮禁用、`ConnectDevice` 拦截；手动刷新只重置为 `Unknown`（"同账号"），不会变"在线"。 | `RemoteViewModel.cs:1680-1703`、`DevicesViewModel.cs:375-388,415-419`、`DeviceModel.cs:71-75` |

### 2.4 同账号免密 vs 跨账号"设备码+密码"

| 维度 | 同账号免密 | 跨账号设备码+密码 |
|---|---|---|
| 入口 | 设备列表卡片/按钮 → `ConnectDevice` → `RemoteViewModel`（带 `ReportDevicePresence`） | "设备码连接"弹窗 → `SubmitConnect` 构造临时 `DeviceModel`（`Presence=Unknown`）→ 直接 `_openRemote`，不经过列表 | 
| 在线状态来源 | 列表里的 `DeviceModel.Presence`（初始 Unknown，仅连接结果更新） | 弹窗不展示在线状态；目标不在 `AllDevices` 中，`MarkDevicePresence` 找不到目标直接 return（无 UI 状态可更新） |
| 失败后影响 | 会把列表设备永久标 `Offline`，进而阻止再次点击（"该设备当前离线，暂时无法发起远控"） | 不会污染列表（目标不在列表），但每次都要重新走弹窗/连接，且无法提前看到在线状态 |
| 连接协议差异 | Punch `connect` 不带 ticket，服务端 `same_owner=true` 免密 | 先 `POST /api/device/authorize` 取 120 秒一次性 ticket，再 `connect` 带 ticket；Punch 调 `/api/ticket/verify` |
| 在线判定差异 | 无。两者在 Punch `connect` 中都先检查 `src`/`dst` 是否在 `devices` Map 且 `lastSeen<=30s`；在线状态基础设施缺失对两条路径完全相同 | 同左；额外依赖 Auth 授权接口可用性（授权失败不等同于离线，但客户端未区分在线状态） |

证据：`DevicesViewModel.cs:403-427,480-530,375-388`、`ConnectionNegotiator.cs:139-283`、`punch-server.js:144-190`。

### 2.5 Auth 设备列表接口缓存/online 计算

| 问题 | 结论 | 证据 |
|---|---|---|
| 是否有缓存 | 无缓存，每次直接遍历 `db.devices` 过滤 owner。 | 仓库 `auth-server.js:235-239,257-266`；线上 `auth-server.js:415-419,437-446` |
| `online` 字段计算错误 | 不是计算错误，而是**完全没有该字段、也没有在线数据来源**。Auth 与 Punch 之间只有 Punch→Auth 的 verify/ticket/identity 回调，没有 Punch→Auth 的在线状态同步，也没有 Auth→Punch 的在线查询。 | 同上；线上 `auth-server.js` grep 无 `online/lastSeen/presence` |
| 线上实测 | 控制端 token 调 `GET /api/device` 仅返回两个设备的 `device_id`/`created`；同一时刻 Punch 探针显示 `online_devices=2`。 | 2026-12-27 16:46 实测 |

---

## 3. 现场时间线（实测证据，含推断标注）

> 说明：Punch 日志行无时间戳，只有每 60 秒一次的 `online devices: N` tick。以下时间线用进程启动时间与 tick 数对齐，属于**合理推断**，非逐毫秒日志。

- 16:34:22　GPU 机（`433698317`）启动 `P2PRemote.App(2).exe`；`host.json` 已有设备凭证，HostAgent 启动并注册 Punch。Punch `online devices` 由 0→1（连续 4 个 tick 为 1）。
- ~16:35　Punch 日志出现 `heartbeat source mismatch rejected device=433698317 ... need_register`。这与"控制端发起过一次连接，临时 socket 用同一 device_id 注册并覆盖常驻端点"的行为一致；若当时目标 `458495924` 尚未上线（其 App 16:38:15 才启动），Punch 对 `connect` 会直接返回 `{"type":"error","error":"目标设备不在线"}`（该错误服务端不打印日志），客户端 `RemoteViewModel` 随即 `ReportDevicePresence(false)`，把 `458495924` 永久标为离线。
- 16:38:15　中继服务器本机（`458495924`）启动 App，HostAgent 注册 Punch；Punch `online devices` 变为 2，并连续 8 个 tick（截至 16:46:22）保持为 2。
- 16:46:22　实测：Punch 中两台设备均在线（探针 `online_devices=2`）；Auth `GET /api/device` 仍只返回 `device_id/created`；控制端代码没有任何轮询/自动刷新路径，因此列表不会从"离线"（或"同账号"）自动变为"在线"，离线状态下连接入口被本地拦截。
- 注：`458495924` 的 `session.json` 中 `LocalPasswordSet=false`，而 Auth 审计显示 16:19 已设置密码，属另一处状态同步小问题，与本在线 Bug 无直接因果关系。

---

## 4. 复现步骤

### 4.1 本地确定性复现（已执行，验证 Punch 端点覆盖 + BIND_SOURCE + Auth 无 online）

环境：Linux + Node.js v22.23.4；使用仓库 `server/auth/auth-server.js` 与**线上同版** `punch-server.js`（从 `47.114.87.165:C:\p2p-punch\punch-server.js` 只读拷贝）加 `P2P_PUNCH_BIND_SOURCE=1`、`P2P_AUTH_USE_TLS=0`，端口 `28081/23478`。

步骤/结果（实测输出摘要）：

1. 注册用户并 `POST /api/device` 创建设备 A、B。
2. socket `HA` 注册 A 并心跳 → `registered` / `heartbeat_ack{online_devices:1}`。
3. socket `TA`（模拟控制端 `ConnectAsync` 的临时 socket）用同一 A 注册 → `registered`；随后 `HA` 心跳 → `{"online_devices":1,"need_register":true}`；Punch 日志出现：
   ```text
   [Punch] heartbeat source mismatch rejected device=602859408 ip=127.0.0.1 need_register
   ```
4. socket `HB` 注册 B；socket `TB`（模拟 B 的发起连接临时 socket）再用 B 注册覆盖；A 从 `TA` 向 B 发 `connect`：
   - `TA` 收到 `punch`；
   - `TB` 收到 `incoming`；
   - `HB` 等待 800ms 收不到任何数据（`null`）。
   - Punch 日志：
     ```text
     [Punch] connect session=1d11eda0... src=602859408(127.0.0.1:33653) dst=526192322(127.0.0.1:38090) auth=same_owner e2e=false
     ```
5. `GET /api/device` 返回：
   ```json
   {"ok":true,"devices":[{"device_id":"526192322","created":1798361277611},{"device_id":"602859408","created":1798361277608}]}
   ```
   无 `online` 字段。

### 4.2 线上只读实测（已执行，不改状态）

1. 用控制端 `session.json` 的 token 在服务器本机请求 `http://8.163.29.60:10163/api/device` → 仅返回两个设备的 `device_id`/`created`（见 1.1 节响应）。
2. 从 `8.163.29.60` 向 `47.114.87.165:3478` 发 `heartbeat` 探针（不同源，只触发 `need_register` 响应，不更新 `lastSeen`）→ 两个真实设备均返回 `online_devices:2`，不存在设备返回 0。
3. 读取 `C:\p2p-punch\logs\punch.log`（16:42–16:46 快照）：统计 mismatch 次数、offline timeout、online devices tick；读取 `start-punch.bat` 确认 `P2P_PUNCH_BIND_SOURCE=1`。

### 4.3 双机 UI 复现（建议回归时执行，本次因 SSH 会话与桌面会话隔离未直接抓屏）

1. 控制端登录同账号，确认设备列表目标设备初始为"同账号"（蓝色），不会显示"在线"。
2. 关闭被控端 App（或确保 Host 未启动）→ 控制端点击目标设备"进入桌面"→ 出现"目标设备不在线"等错误 → 返回设备列表，目标变为"离线"，再次点击被拦截提示"该设备当前离线，暂时无法发起远控"。
3. 启动被控端 App（观察 Punch 日志 `online devices` 变 2）→ 控制端等待 10 秒/切页/手动刷新：不会自动变"在线"；手动刷新只变回"同账号"。
4. 此时直接点"进入桌面"（若未被本地 Offline 拦截）实际可以连通（因为 Punch 中双方在线）——证明"显示离线"是客户端本地状态错误，不是服务端实际不在线。

---

## 5. 影响范围

- 所有 v0.2.2 客户端（`8b3e312`）的**同账号设备列表**：永远无法在连接前显示真实"在线"；初始"同账号"，失败后永久"离线"并禁用连接。
- 所有**跨账号设备码+密码**路径：弹窗/连接前无在线状态可展示；失败重试需重新输入；服务端实际在线时也可能因无提示让用户误判。
- 一次失败即误伤：目标离线、Punch 暂时不可达、本机网络异常、探测/中继超时等都会把目标标 `Offline`（`RemoteViewModel.cs:1686-1703`），与真实在线状态无关。
- 同机多 socket 注册覆盖 + 线上 `BIND_SOURCE=1`：造成本机注册端点被临时 socket 覆盖、心跳 `need_register` 抖动、目标 `incoming` 可能发到错误 socket（本地已复现）；线上日志已有 54 次 heartbeat mismatch、10 次 connect source mismatch。
- Host 正在会话中 >30 秒：Punch 判离线；其他控制端连接报"目标设备不在线"而非"忙"。
- Host 正常退出：离线判定最坏延迟约 30–40 秒（30s STALE + 10s 清理）；若后续只加客户端轮询不缩短/注销，仍会显得"离线滞后"。
- 线上服务端与仓库 `server/` 不一致，后续按仓库代码排查/回归会失真。

---

## 6. 修复建议

### 6.1 客户端可解决（建议与 6.2 并行，先止血）

1. **移除"失败即永久离线"**（`DevicesViewModel.MarkDevicePresence` / `RemoteViewModel.HandleConnectError`）：
   - 区分错误类型：只有服务端明确返回"目标设备不在线"才可短暂标记离线（带 TTL，例如 5–10 秒后自动恢复为未知/待确认）；本机网络异常、超时、授权失败、Punch 服务不可用不应标记目标离线。
   - `Offline` 不应永久禁用连接入口；允许点击后重试（或提供"重新检测"）。
2. **加入在线状态刷新框架**：
   - 设备页可见/窗口激活/网络恢复/切回设备页时立即拉取；页面停留时每 3–5 秒轮询（配合服务端新字段）。
   - 刷新时保留/合并已知状态，不要每次 `LoadDevices` 全部重置为 `Unknown`；按 `last_seen` 做平滑防抖（例如连续 2 次离线才显示离线），避免网络抖动导致闪烁。
3. **修复同 device_id 多 socket 注册**：
   - 方案 A（推荐）：每台机器只保留一个持久 `UnifiedUdpTransport`/Punch 注册，控制端 `ConnectAsync` 复用该 socket，不再用临时 socket 以同一 device_id 注册。
   - 方案 B：若必须保留临时 socket，Punch `connect` 应支持带 `device_secret` 的未注册/异源来源（不覆盖 Host 常驻端点），或协议为"常驻注册端点"和"连接来源端点"分字段存储。
   - 至少：发起连接前不要用临时 socket 调 `register` 覆盖常驻注册；临时 `PunchClient` 不要启动心跳循环。
4. **会话期间保持在线心跳**：Host 进入会话/探测时不要永久关闭心跳；若共享 socket 被 ARQ 接管，保留 JSON 路由并继续发送 heartbeat（或设计独立 presence 心跳通道，需与服务端配合避免 BIND_SOURCE 冲突）。建议服务端同时支持 `busy/in_session` 状态。
5. **退出主动注销**：`HostAgent.DisposeAsync`/`PunchClient.DisposeAsync` 发送一次 `{type:"unregister", device_id, device_secret}`（需服务端新增处理），等待短超时（如 500ms）；崩溃场景仍由服务端 STALE 兜底。
6. **心跳/注册健壮性**：
   - 记录最近一次 `heartbeat_ack` 时间；连续 2–3 次（20–30 秒）无 ack 时重建 socket 并重新 `register`。
   - `need_register` 后重注册要等待并校验 `registered` 响应，失败按 1s/2s/4s 退避重试，避免 500ms 固定重发打满线上 register 限速（30 次/分/设备）。
   - 注册/心跳状态纳入本机日志（当前 App 模式 `HostLog` 不落盘，排障困难）。

### 6.2 需要服务端配合（实现"数秒内显示在线"的核心）

1. **在 Auth 设备列表返回在线状态**（优先级最高）：
   - `GET /api/device` 与 `POST /api/login` 的 `devices[]` 增加 `online: bool` 与 `last_seen: <unix_ms>`（或 `online: true/false/null`，未知用 `null`）。
   - 数据源必须是 Punch 的 `devices` Map / `lastSeen`：
     - 方案 A：Punch 暴露受控内部查询接口（HTTP，仅内网/鉴权/TLS），Auth 按请求实时查；
     - 方案 B：Punch 在 `register` / `heartbeat` / `unregister` / 超时清理时回调 Auth 更新 presence 表，Auth 用 `now - last_seen <= threshold` 判定。
   - 故障降级：Auth 查不到 Punch（超时/不可达）时返回 `online:null`（未知）而非 `false`，避免服务故障被当成设备离线。
2. **明确在线判定阈值与延迟**：
   - 当前 30s STALE + 10s 清理 → 最坏 40s。建议心跳 5s、STALE 15s、清理 5s；`online` 用 `lastSeen` 实时计算（不要等 Map 清理），目标"上线数秒内在线、退出后 10–15 秒内离线"。
   - `connect` 与列表查询使用同一判定阈值，避免"列表显示在线但连接报离线"或相反。
3. **支持 `unregister`**：校验 `device_id+device_secret` 后立即删除并触发 presence 更新，保证 Host 正常退出秒级离线；异常退出仍靠 STALE。
4. **处理 BIND_SOURCE 与客户端兼容**：
   - 线上当前 `P2P_PUNCH_BIND_SOURCE=1` 与 v0.2.2 客户端多 socket 注册不兼容。客户端修复发布前，建议先关闭该开关或对"携带有效 `device_secret` 的异源 heartbeat/connect"允许更新/重注册，而不是一律拒绝。
   - 若保留 BIND_SOURCE，需确保客户端单 socket 后再启用；并补充"register 覆盖已有在线端点"的日志/告警（记录旧端点→新端点、来源）。
5. **在线 vs 忙**：Host 会话中保持 `online=true`，另加 `busy:true` 或 `state:"in_session"`；`connect` 对忙设备返回明确错误"被控端忙"而不是"目标设备不在线"。
6. **版本基线对齐**：把线上已部署的 Punch/Auth 脚本（E2E、HTTPS、BIND_SOURCE、register 限速）同步回仓库 `server/` 或在 README 标注线上版本/开关；Punch 日志补时间戳及 register/offline 事件，便于后续定位。

---

## 7. 回归验证方案（修复后）

1. **本地协议/单测**：
   - 本地起 Auth+Punch，验证 `GET /api/device` 的 `online/last_seen` 随 register/heartbeat/unregister/超时正确变化；
   - 模拟同机双 socket 注册，确认不再出现 `heartbeat source mismatch` 且目标 `incoming` 始终送达常驻监听 socket；
   - 模拟 Host 会话 60 秒，确认 `online` 不丢或返回 `busy`。
2. **双机实测**（GPU 32322 + 服务器本机桌面）：
   - Host 启动 → 控制端列表 ≤5 秒内变"在线"，点击可连；
   - Host 正常退出 → ≤10 秒（或约定阈值）变"离线"；Host 强杀 → STALE 阈值内变"离线"；
   - Host 断网/恢复、NAT 端口变化、Punch 短暂不可达 → 不出现永久"离线"或频繁误判；
   - 同账号免密与跨账号设备码+密码两条路径分别验证状态显示一致；
   - 被控端会话持续 >60 秒时，其他控制端看到"在线/忙"而非"离线"。
3. **日志/抓包验收**：
   - Punch 日志无异常 `heartbeat source mismatch`、`connect rejected (source mismatch)`；
   - 同一 device_id 仅一个常驻注册端点；`online devices` 与 Auth `online` 一致。

---

## 8. 待验证假设与未确认项

1. **控制端当前 UI 精确文案未直接抓屏**：SSH 会话与桌面交互会话隔离，无法直接读取运行中 WPF 窗口；"显示不在线"按用户描述 + 代码推断。无论显示"同账号"（初始）还是"离线"（失败后），v0.2.2 代码都没有自动变"在线"的路径。
2. **运行包与提交对应关系**：两台机器运行的 `P2PRemote.App(2).exe` 文件版本显示 `0.2.1.0` / ProductVersion `0.2.1`，与仓库 tag `v0.2.2` 元数据不一致（`Directory.Build.props` 中 `Version=0.1.0`）；推测是构建参数/版本号未更新，未对二进制做哈希比对。若运行包并非 `8b3e312` 构建，需重新核对。
3. **线上服务端与仓库不一致**：线上 Punch/Auth 明显领先仓库（E2E/HTTPS/BIND_SOURCE）；本报告对 Punch 行为的线上结论基于只读下载的线上脚本与日志，仓库代码仅用于对比。
4. **精确点击时刻**：Punch 日志无时间戳、App 无落盘日志，16:35 的失败连接时间点为按 tick/进程启动时间的推断；但 16:46 实测"Punch 两端在线、Auth 无 online 字段"是直接观测。
5. **会话中判离线**：由 `ProbeAsync/DetachLinkAsync` 停心跳代码推断，未做 60 秒长会话实测，列入回归项。
6. **多 socket 覆盖导致线上连接失败的比例**：本地已证明 `incoming` 会投递到错误 socket；线上实际造成多少次连接失败未做抓包统计（日志无失败 connect 记录/无时间戳）。

---

## 9. 关键文件与行号索引

- 仓库服务端：
  - `server/auth/auth-server.js:235-239`（login 设备列表）、`257-266`（GET /api/device）
  - `server/punch/punch-server.js:31`（STALE_MS）、`38`（devices Map）、`124-141`（heartbeat/register）、`144-190`（connect 在线校验与协调）、`196-211`（清理）
- 线上实测文件（只读拷贝）：
  - `C:\p2p-punch\punch-server.js:50`（BIND_SOURCE）、`319-340`（heartbeat 来源校验）、`343-375`（register）、`378-429`（connect 在线/来源校验）、`530-546`（清理）
  - `C:\p2p-punch\start-punch.bat`（`set P2P_PUNCH_BIND_SOURCE=1`）
  - `C:\p2p-relay\auth-server.js:415-419,437-446`（设备列表仍仅 device_id/created）
- 客户端：
  - `src/P2PRemote.Session/Auth/AuthClient.cs:56-64`（DeviceInfo 无 online）、`197-207`（GetDevicesAsync）
  - `src/P2PRemote.App/Services/AuthService.cs:32-56,119-127`
  - `src/P2PRemote.App/Models/DeviceModel.cs:5-10,37-55,71-75,84-100`
  - `src/P2PRemote.App/ViewModels/DevicesViewModel.cs:21,188,375-388,403-427,578-600,602-666,686-702,712-735`
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs:1265,1680-1703`
  - `src/P2PRemote.App/ViewModels/MainViewModel.cs:44-58,73-91`
  - `src/P2PRemote.App/ViewModels/ShellViewModel.cs:40-44,61-65,205-215`
  - `src/P2PRemote.Session/Punch/PunchClient.cs:67-76,86-128,138-180,252-311,340-382,416-430,459-484`
  - `src/P2PRemote.Session/ConnectionNegotiator.cs:139-221,357-477,520-525,552-650`
  - `src/P2PRemote.Session/Host/HostAgent.cs:146-222,283-317,540-569,697-714`
  - `src/P2PRemote.App/Host/HostViewModel.cs:127-130,484-491,537-564,732-806`
- 文档旁证：
  - `WORK_SUMMARY_UI.md:46`："服务端未暴露设备在线查询接口，非本机设备初始显示「同账号」……发起连接成功标记在线、网络/打洞失败标记离线"
  - `WORK_SUMMARY_UI.md:82`："服务端 GET /api/device 只返回 device_id/created；在线状态……需服务端/被控端上报能力"
  - `README.md:210`："登录/列表仅返回 `{device_id, created}`"
