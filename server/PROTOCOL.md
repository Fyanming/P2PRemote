# P2PRemote 服务端协议说明

本文档描述三套服务端的实际协议：认证服务（HTTP JSON API）、打洞协调服务（UDP JSON）、中继服务（UDP 二进制帧）。
源码与部署方式见 [README.md](README.md)。

> **客户端 mux 信道表（已冻结，D4/D12）**：`0 控制 / 1 视频 / 2 输入 / 3 剪贴板 / 4 Terminal-AgentExec / 5 文件传输 / 6 音频 / 7 端口映射`。
> 远程终端与 Agent 操作共用信道 4（`src/P2PRemote.Session/Channel4/`）；控制信道 0 不承载 Agent 消息。
> 本文档仅描述当前服务端已上线协议；Agent 操作 / PPE1 E2E 的服务端扩展契约为 `AGENT_OPERATION_ARCH.md` §9（本仓库服务端代码尚未实施，客户端按契约先行，先以 mock/契约测试验证）。
> 客户端 ARQ mux 信道分配（3 剪贴板 / 4 终端 / 5 文件传输 / 6 音频保留 / 7 端口映射）与三个功能信道的应用层协议见仓库根 [PROTOCOL.md](../PROTOCOL.md)。

## 1. 拓扑与端口

| 服务 | 部署主机 | 对外端口 | 内网端口 | 说明 |
|---|---|---|---|---|
| AuthServer（注册/登录/设备/授权） | 8.163.29.60 | TCP 10163 | TCP 8080 | 经 frp TCP 映射（10163 → 127.0.0.1:8080） |
| RelayServer（中继兜底） | 8.163.29.60 | UDP 63187 | UDP 3479 | 经 frp UDP 映射（63187 → 127.0.0.1:3479） |
| PunchServer（打洞协调） | 47.114.87.165 | UDP 3478 | UDP 3478 | 直连对外，无 frp |
| SSH 管理 | 8.163.29.60 | TCP 22266 | TCP 22 | 经 frp TCP 映射 |

所有源码仅依赖 Node.js 标准库，零第三方依赖。

## 2. AuthServer：HTTP JSON API

基础地址：`http://8.163.29.60:10163`（本机 `http://127.0.0.1:8080`）。

通用约定：

- 请求与响应均为 `Content-Type: application/json; charset=utf-8`，请求体上限 64 KB。
- 成功响应至少包含 `"ok": true`；失败响应为 `{"ok":false,"error":"..."}`，并配合 HTTP 状态码。
- 账号级接口使用 `Authorization: Bearer <token>` 鉴权（登录返回的 30 天 token）。
- 设备级接口使用创建设备时返回的 `device_id` + `device_secret` 认证。
- 服务端日志与审计不记录密码明文、设备密钥明文、token 或票据明文。

### 2.1 既有接口（行为保持不变）

#### POST /api/register

注册账号。

请求：`{"username":"alice_01","password":"******"}`

- 用户名：3–32 位字母/数字/下划线/横线。
- 密码：至少 6 位。
- 成功 `200 {"ok":true}`；重复 `409`；参数错误 `400`。

#### POST /api/login

登录并返回账号 token 与名下设备列表。

请求：`{"username":"alice_01","password":"******"}`

成功 `200`：

```json
{"ok":true,"token":"<48位hex>","devices":[{"device_id":"123456789","created":1798000000000}]}
```

失败 `401 {"ok":false,"error":"用户名或密码错误"}`。

#### POST /api/device

申请并绑定一台新设备（需 Bearer token）。

成功 `200`：

```json
{"ok":true,"device_id":"123456789","device_secret":"<48位hex>"}
```

- `device_id` 为 9 位数字；`device_secret` 仅创建时返回一次。
- token 无效/过期返回 `401`。

#### GET /api/device

查询当前账号名下设备列表（需 Bearer token）。

成功 `200 {"ok":true,"devices":[{"device_id":"123456789","created":1798000000000}]}`。

#### POST /api/device/verify

设备凭证校验（供打洞服务内部调用）。

请求：`{"device_id":"123456789","device_secret":"<48位hex>"}`

- 成功匹配：`200 {"ok":true,"owner":"alice_01"}`。
- 不匹配或设备不存在：`200 {"ok":false,...}`。
- 缺少参数：`400`。

#### POST /api/verify

校验账号 token（需 Bearer token）。

成功 `200 {"ok":true,"user":"alice_01"}`；失败 `401`。

### 2.2 新增：跨账号「设备码 + 密码」授权接口

目标：被控端设置/更新连接密码；控制端凭设备码 + 连接密码换取服务端签发的短时票据；打洞服务在 `connect` 时回调 AuthServer 校验票据，不依赖客户端自觉。

#### POST /api/device/password —— 设置/更新设备连接密码

被控端使用自己的设备凭证认证。

请求：

```json
{
  "device_id": "123456789",
  "device_secret": "<48位hex>",
  "password": "********"
}
```

规则：

- 连接密码长度 6–128 位，按 scrypt 加盐哈希存储（每设备独立 16 字节随机盐，32 字节派生密钥），不保存明文。
- 更新密码后，该设备此前签发的所有未使用票据立即作废，并清除该设备的失败计数。
- 重复设置会覆盖旧密码。

响应：

| 状态码 | 响应 | 说明 |
|---|---|---|
| 200 | `{"ok":true,"device_id":"123456789","updated":false}` | 首次设置（`updated:false`） |
| 200 | `{"ok":true,"device_id":"123456789","updated":true}` | 覆盖已有密码 |
| 400 | `{"ok":false,"error":"需要 device_id 和 device_secret"}` | 缺少设备凭证字段 |
| 400 | `{"ok":false,"error":"连接密码需为 6-128 位"}` | 密码长度不合法 |
| 401 | `{"ok":false,"error":"设备凭证无效"}` | 设备不存在或 `device_secret` 不匹配 |

#### POST /api/device/authorize —— 凭设备码 + 密码申请授权票据

控制端调用。`requester_device_id` 可选但推荐：传入时（须为 9 位数字）票据会绑定发起设备，打洞 `connect` 时必须是该设备使用；不传则票据只绑定目标设备。

请求：

```json
{
  "device_id": "123456789",
  "password": "********",
  "requester_device_id": "987654321"
}
```

成功 `200`：

```json
{
  "ok": true,
  "ticket": "<64位hex>",
  "expires_in": 120,
  "device_id": "123456789"
}
```

- 票据默认有效期 120 秒（`P2P_TICKET_TTL_MS` 可调），一次性使用，校验成功即销毁。
- 服务端仅保存票据的 SHA-256 摘要，不保存票据明文。
- 目标设备不存在、未设置密码、密码错误均返回相同的 `401 {"ok":false,"error":"设备码或密码错误"}`，避免枚举设备。

失败与防护：

| 状态码 | 响应 | 说明 |
|---|---|---|
| 400 | `{"ok":false,"error":"需要 device_id 和 password"}` | 缺少参数或类型错误 |
| 400 | `{"ok":false,"error":"requester_device_id 必须为 9 位数字"}` | 发起设备 ID 格式错误 |
| 401 | `{"ok":false,"error":"设备码或密码错误"}` | 设备不存在/未设密码/密码错误 |
| 429 | `{"ok":false,"error":"尝试过于频繁，请稍后再试","retry_after":N}` | 触发限速或失败锁定，响应头带 `Retry-After: N`（秒） |

限速与失败锁定（默认值，可用环境变量调整）：

- **失败锁定（按目标设备）**：10 分钟滑动窗口内失败达到 5 次，锁定该设备 5 分钟；第 5 次失败即返回 429，锁定期内即使密码正确也返回 429。成功授权后清空该设备失败计数。失败计数保存在内存中，服务重启后重置。
- **请求限速（按来源）**：每来源每分钟最多 120 次授权请求，超出返回 429。由于 frp 转发后 `req.socket.remoteAddress` 对所有公网客户端都是 `127.0.0.1`，默认按连接地址计数；若前置了可信代理并希望按真实客户端 IP 限速，可设置 `P2P_TRUST_PROXY=1` 让其读取 `X-Forwarded-For` 首项（不可信网络下不要开启，否则可伪造）。
- 失败/未知设备路径仍执行一次 scrypt，降低时序侧信道差异。

#### POST /api/ticket/verify —— 校验授权票据（供打洞服务调用）

请求：

```json
{
  "ticket": "<64位hex>",
  "device_id": "123456789",
  "requester_device_id": "987654321"
}
```

- `device_id` 必须是票据绑定的目标设备。
- 若票据绑定了 `requester_device_id`，请求中的 `requester_device_id` 必须一致。
- 校验成功即销毁票据（一次性）；目标不匹配或发起设备不匹配时拒绝但不销毁票据（仍可由正确设备在有效期内使用）。

响应（HTTP 200，用 `ok` 区分结果）：

| 响应 | 说明 |
|---|---|
| `{"ok":true,"device_id":"123456789","requester_device_id":"987654321"}` | 校验通过（`requester_device_id` 可能为 `null`） |
| `{"ok":false,"error":"票据无效或已过期"}` | 票据不存在、已使用或已过期 |
| `{"ok":false,"error":"票据与目标设备不匹配"}` | 目标设备不一致 |
| `{"ok":false,"error":"票据与发起设备不匹配"}` | 发起设备与票据绑定值不一致 |
| `400 {"ok":false,"error":"需要 ticket 和 device_id"}` | 缺少参数 |

### 2.3 AuthServer 审计日志

默认写入 `C:\p2p-relay\logs\auth-audit.log`（环境变量 `P2P_AUTH_AUDIT` 可覆盖），每行一条 JSON，只含事件与元数据，不含密码、设备密钥、token、票据明文或其摘要。事件类型：

| event | 字段 | 触发 |
|---|---|---|
| `device_password_set` | `device_id, owner, updated, source` | 设置/更新连接密码成功 |
| `authorize_ok` | `device_id, requester_device_id, source` | 签发授权票据 |
| `authorize_fail` | `device_id, requester_device_id, source, reason, failures?, locked?` | 密码错误/未设密码/未知设备/锁定中/来源限速；`reason` 取 `bad_password`、`no_password`、`unknown_device`、`locked`、`rate_limited` |
| `ticket_verify_ok` | `device_id, requester_device_id` | 票据校验通过并销毁 |
| `ticket_verify_fail` | `device_id, requester_device_id?, reason` | `not_found`、`expired`、`target_mismatch`、`requester_mismatch` |

### 2.4 AuthServer 数据存储

`data.json`（默认同目录，`P2P_AUTH_DATA` 可覆盖）为单文件 JSON，原子写入（写 `.tmp` 后 rename）：

```text
users[username]        = { salt, hash, created }                 # 账号密码 scrypt
tokens[token]          = { user, expire }                        # 账号 token（30 天）
devices[device_id]     = { secret, owner, created, password? }   # password={salt,hash,updated}
connectTickets[sha256(ticket)] = { device_id, requester_device_id, created, expires }
```

旧版本服务端读取同一 `data.json` 时会忽略新增的 `password` / `connectTickets` 字段，数据向后兼容。

## 3. PunchServer：UDP JSON 协议（47.114.87.165:3478）

每包一条 JSON 文本，字段 `snake_case`，带 `type`。

### 3.1 客户端 → 服务端

| type | 字段 | 说明 |
|---|---|---|
| `register` | `device_id, device_secret` | 上线登记，服务端回调 Auth `/api/device/verify` 校验并记录公网端点 |
| `heartbeat` | `device_id` | 心跳保活；服务端 30 秒无心跳判离线 |
| `connect` | `device_id, dst_id[, ticket]` | 发起连接；**跨账号必须携带 `ticket`**，同账号可省略 |

### 3.2 服务端 → 客户端

| type | 字段 | 说明 |
|---|---|---|
| `registered` | `your_ip, your_port` | 注册成功，返回观察到的 NAT 公网端点 |
| `heartbeat_ack` | `online_devices[, need_register:true]` | 心跳响应；未知设备时带 `need_register:true` |
| `punch` | `session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:true` | 发给发起方 |
| `incoming` | `session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:false` | 发给被控方 |
| `error` | `error` | 失败原因 |

### 3.3 connect 授权校验流程

1. 先做限速：每来源 IP 每分钟 60 次、每发起设备每分钟 30 次（默认值，内存滑动窗口，超出返回 `{"type":"error","error":"请求过于频繁，请稍后再试"}`）。
2. 校验发起方与目标设备均已注册且在线。
3. 计算 `same_owner = src.owner && src.owner === dst.owner`。
4. **同账号**：免密，直接进入打洞协调（保持原有行为）。
5. **跨账号**：
   - 未携带 `ticket`：返回 `{"type":"error","error":"跨账号连接需要设备密码授权票据"}`。
   - 携带 `ticket`：同步调用 Auth `POST /api/ticket/verify`，传 `{ticket, device_id:dst_id, requester_device_id:src_id}`。
     - 校验失败：返回 `{"type":"error","error":"连接授权无效或已过期"}`。
     - Auth 不可达/超时（3 秒）：返回 `{"type":"error","error":"授权服务暂不可用"}`。
     - 校验通过：生成 32 位 hex `session`，分别下发 `punch` 与 `incoming`（字段与原协议一致）。
6. 跨账号连接的无票据/错误票据拒绝不消耗票据；合法票据在校验成功后即作废，重放会被拒绝。

> 兼容性影响：跨账号连接从“无校验”变为“必须提供有效票据”。同账号连接、注册、心跳、打洞/中继地址下发均不变。客户端需按本协议先调用 `/api/device/authorize` 获取票据并在 `connect` 中携带 `ticket`（客户端已对接，见第 7 节）。

## 4. RelayServer：UDP 二进制帧（8.163.29.60:63187 → 127.0.0.1:3479）

协议未改动：

| 方向 | 格式 | 说明 |
|---|---|---|
| 客户端 → 服务端 | `0x01 + JSON {"session":"...","device":"..."}` | 登记/保活；按登记顺序分配 a/b 侧，返回 `0x03+JSON {"ok":true,"ready":1|2,"initiator":bool}` |
| 客户端 → 服务端 | `0x02 + u16 BE session长度 + session UTF-8 + payload` | 数据帧；仅转发给同一 session 的另一侧成员，对端收到的是**原始 payload（无头）** |
| 服务端 → 客户端 | `0x03 + JSON {...}` | 登记响应 |
| 服务端 → 客户端 | 原始 payload | 转发的数据帧 |

- 两侧都登记（`ready=2`）后才转发数据。
- 空闲超过 120 秒的 session 由服务端清理，客户端需重新 `0x01` 保活。
- 服务端按端点（`ip:port`）反查 session/side，一个端点只能属于一个 session。

## 5. 端到端调用顺序（跨账号控制）

1. 被控端注册设备，启动时 `register` 到 Punch；用户设置连接密码：`POST /api/device/password`。
2. 控制端注册设备，启动时 `register` 到 Punch。
3. 控制端提示输入被控端设备码与连接密码，调用 `POST /api/device/authorize`（建议带 `requester_device_id`）换取 `ticket`。
4. 控制端发送 Punch `{"type":"connect","device_id":<自己>,"dst_id":<被控端>,"ticket":"..."}`。
5. Punch 回调 `/api/ticket/verify` 通过后，向双方下发 `punch`/`incoming`（`same_owner:false`，含 `session` 与中继地址）。
6. 双方按原有流程打洞直连；失败则使用 `session` 经 Relay 兜底。
7. 票据 120 秒过期或使用一次即失效；连接建立后链路由 `session` 维持，不依赖票据。

## 6. 错误与边界说明

- 认证服务所有未知路径返回 `404 {"ok":false,"error":"未知接口"}`；未捕获异常返回 `500 {"ok":false,"error":"服务器内部错误"}`。
- `POST /api/device/authorize` 的 429 响应同时提供 JSON `retry_after` 与 HTTP `Retry-After` 头（秒）。
- 失败锁定与限速状态仅保存在内存中，服务重启会重置；票据与设备密码哈希持久化在 `data.json`。
- 密码设置接口使用设备密钥认证；请妥善保存 `device_secret`（仅创建时返回一次）。

## 7. 客户端对接说明（.NET 10 客户端 `src/P2PRemote.Session`）

客户端协议层已按本协议完成对接（UI 上的密码设置与取票提示另行接线）：

| 服务端接口/字段 | 客户端入口 | 行为要点 |
|---|---|---|
| `POST /api/device/password` | `AuthClient.SetDevicePasswordAsync(deviceId, deviceSecret, password)` | `device_id`/`device_secret` 放 JSON body 认证；返回 `DevicePasswordResult { Ok, Error, DeviceId, Updated, HttpStatus }`；400/401 原样返回 `Error` |
| `POST /api/device/authorize` | `AuthClient.AuthorizeAsync(deviceId, password, requesterDeviceId?)` | 返回 `AuthorizeResult { Ok, Error, Ticket, ExpiresInSeconds, DeviceId, HttpStatus, RetryAfterSeconds }`；`requester_device_id` 非空时随请求发送；429 时 `RetryAfterSeconds` 优先取 JSON `retry_after`，缺失回退解析 `Retry-After` 响应头 |
| Punch `connect.ticket` | `PunchClient.RequestPunchAsync(targetDeviceId, timeout, ticket, ct)` | `ticket` 非空时随 `connect` 发送；`type:error` 抛 `PunchException`（`ServerError` 为原始错误文本）；不传 `ticket` 的旧重载保持同账号免密行为 |
| 跨账号一键连接 | `ConnectionNegotiator.ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword, ct)` | 自动调用 `authorize`（带本机 `requester_device_id`）取票并携带 `ticket`；Punch 返回“连接授权无效或已过期”时自动重新取票重试一次；授权失败抛 `ConnectionAuthorizationException`，含 `Failure`（`PasswordRequired/InvalidCredentials/RateLimited/Rejected/AuthUnavailable`）、`HttpStatus`、`RetryAfterSeconds`、`ServerError` |
| 被控端接收 | `ConnectionNegotiator.AcceptAsync(deviceId, deviceSecret, ct)` | 无需改动：Punch 校验票据后才下发 `incoming`，沿用 `same_owner` 字段 |
| `POST /api/ticket/verify` | 客户端不直接调用 | 仅由 PunchServer 在 `connect` 时同步调用 |

客户端协议联调工具 `ProtocolIT cross-account` 覆盖：Auth 密码设置/覆盖与 authorize 取票、5 次失败锁定与来源限速 429 `Retry-After`、Punch 无票/错票/改密撤销票据/发起设备绑定不匹配（不消耗票据）/有效票据下发 `punch`+`incoming`/重放拒绝、同账号免密，以及 `ConnectionNegotiator` 跨账号端到端（本地桩另含票据过期自动重取重试）。公网联调结果见仓库根目录 `README.md` 4.6 节。

## 8. 客户端 Agent 操作与信道 4（服务端 E2E 扩展已部署：`feat/e2e-server` 0df26ea/00e8af3）

> 本节说明客户端实现的协议引用关系；服务端扩展契约见 `AGENT_OPERATION_ARCH.md` §9。真实环境参数（2026-12-26 部署验证）：Auth `8.163.29.60:10163`（HTTPS/HTTP 同端口，自签证书 SHA-256 指纹 `08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c`）、Punch `47.114.87.165:3478`（`sig_key_id=k1`，Ed25519 公钥 `X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ`，`e2e_min_client_version=0.3.0`）；客户端 `ServerEndpoints` 默认已内置上述指纹与公钥。

- **mux 信道表冻结（D4/D12）**：`0 控制 / 1 视频 / 2 输入 / 3 剪贴板 / 4 Terminal-AgentExec / 5 文件传输 / 6 音频 / 7 端口映射`。远程终端与 Agent 操作共用信道 4；控制信道 0 仅沿用 `hello/start_video/request_keyframe/bye/error/input`，不承载 Agent 消息。
- **信道 4 消息**：每条 mux 消息为一个 UTF-8 JSON 对象（`protocolVersion=1`，camelCase），定义于 `src/P2PRemote.Session/Channel4/Channel4Protocol.cs`：`agent_hello / exec_request / exec_waiting_confirm / exec_accepted / exec_output / exec_exit / exec_denied / exec_cancel / job_status_query / job_status / admin_mode_request / admin_mode_result / agent_error`；`pty_*` 为预留常量（MVP 不实现）。单消息 ≤ 64 KiB，输出分块 ≤ 32 KiB。
- **PPE1 E2E 数据面**：`EncryptedDatagramLink` 装饰在 `IDatagramLink` 层（直连：Udp→Encrypted→ARQ；中继：Udp→Relay→Encrypted→ARQ），Relay 仅看到 `0x02 + session + 密文`，服务端协议无改动；握手/密钥/帧格式见 `src/P2PRemote.Crypto/Ppe1.cs` 与 README §6.3（含 counter 放置等实现约定）。
- **本机接口**：控制端 `127.0.0.1:47821` HTTP + WebSocket `/v1/events`（Bearer token），不改变本文档描述的三套服务端协议；Auth `/api/meta`、`/api/device/identity`、Punch `client_version/caps` 与 `server_sig` 字段已按 §9 契约在真实服务端联调通过（见 README §6.2 实测记录：`ProtocolIT live` 29/29）。
