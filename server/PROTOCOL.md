# P2PRemote 服务端协议说明

本文档描述三套服务端的实际协议：认证服务（HTTPS/HTTP 双栈 JSON API）、打洞协调服务（UDP JSON）、中继服务（UDP 二进制帧）。
源码与部署方式见 [README.md](README.md)。

## 1. 拓扑与端口

| 服务 | 部署主机 | 对外端口 | 内网端口 | 说明 |
|---|---|---|---|---|
| AuthServer（注册/登录/设备/授权/设备身份公钥） | 8.163.29.60 | TCP 10163 | TCP 8080 | 经 frp TCP 映射（10163 → 127.0.0.1:8080）；同端口 HTTPS/HTTP 双栈 |
| RelayServer（中继兜底） | 8.163.29.60 | UDP 63187 | UDP 3479 | 经 frp UDP 映射（63187 → 127.0.0.1:3479） |
| PunchServer（打洞协调） | 47.114.87.165 | UDP 3478 | UDP 3478 | 直连对外，无 frp |
| SSH 管理 | 8.163.29.60 | TCP 22266 | TCP 22 | 经 frp TCP 映射 |

所有源码仅依赖 Node.js 标准库，零第三方依赖。

## 2. AuthServer：HTTPS/HTTP 双栈 JSON API

基础地址：`https://8.163.29.60:10163`（本机 `https://127.0.0.1:8080`）。为兼容旧客户端，同一端口在兼容期同时接受明文 `http://8.163.29.60:10163`（由 `P2P_AUTH_ALLOW_HTTP=1` 控制，默认开启；设为 `0` 后明文连接直接断开）。新客户端应使用 HTTPS 并固定服务器证书 DER 的 SHA-256 指纹（`GET /api/meta` 的 `auth_tls.cert_sha256` 便于部署核对）。

通用约定：

- 请求与响应均为 `Content-Type: application/json; charset=utf-8`，请求体上限 64 KiB（超限 `413 {"ok":false,"error":"请求体过大"}`）。
- 成功响应至少包含 `"ok": true`；失败响应为 `{"ok":false,"error":"..."}`，并配合 HTTP 状态码。
- 账号级接口使用 `Authorization: Bearer <token>` 鉴权（登录返回的 30 天 token）。
- 设备级接口使用创建设备时返回的 `device_id` + `device_secret` 认证。
- 新客户端每个 Auth 请求携带 `X-P2P-Client-Version: <major.minor.patch>` 与 `X-P2P-Client-Protocol: 2`；旧客户端不携带时按 legacy 处理（`P2P_MIN_CLIENT_VERSION` 默认空，不强制升级）。版本头由客户端自报，426 版本门控仅为兼容性门控，**不是安全边界**（可被伪造头绕过）；不要依赖它做鉴权。
- 可用性限制（DEF-22）：首字节超时 `P2P_AUTH_FIRST_BYTE_TIMEOUT_MS`（默认 3000）、请求头超时 `P2P_AUTH_HEADERS_TIMEOUT_MS`（默认 10000）、请求体/请求超时 `P2P_AUTH_REQUEST_TIMEOUT_MS`（默认 15000）、最大并发连接 `P2P_AUTH_MAX_CONNECTIONS`（默认 1024）；超时连接被直接销毁。
- 服务端日志与审计不记录密码明文、设备密钥明文、token、票据明文或设备身份公钥。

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

设备凭证校验（供打洞服务内部调用；不受版本门控影响）。

请求：`{"device_id":"123456789","device_secret":"<48位hex>"}`

- 成功匹配：`200 {"ok":true,"owner":"alice_01","identity_pub":"<base64url>|null"}`（`identity_pub` 为新增追加字段，旧调用方忽略）。
- 不匹配：`200 {"ok":false}`；设备不存在：`200 {"ok":false,"error":"设备不存在"}`。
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

### 2.3 E2E 扩展接口与版本门控（架构文档 §9.1）

#### GET /api/meta（无鉴权）

新客户端启动/登录后调用，用于读取版本门控、功能开关与当前证书指纹。不受版本门控影响。

```json
{
  "ok": true,
  "protocol": 2,
  "min_client_version": null,
  "e2e_min_client_version": "0.3.0",
  "features": { "e2e": true, "device_identity": true, "ticket": true, "password": true },
  "auth_tls": { "https": true, "cert_sha256": "<64位小写hex>" }
}
```

- `min_client_version` 为硬性下限（`P2P_MIN_CLIENT_VERSION`，空时为 `null`）。
- `auth_tls.https` 表示是否已加载 TLS 证书并启用 HTTPS；`cert_sha256` 为证书 DER 的 SHA-256（小写 hex），证书不可用时为 `null`。

#### POST /api/device/identity —— 登记/轮换设备身份公钥

设备凭证放 body（不要求账号 token）。请求头需带 `X-P2P-Client-Version`（≥ `P2P_E2E_MIN_CLIENT_VERSION`，默认 `0.3.0`）与 `X-P2P-Client-Protocol: 2`。

请求：

```json
{
  "device_id": "123456789",
  "device_secret": "<48位hex>",
  "identity_pub": "<base64url(32字节 Ed25519 公钥，无填充)>",
  "alg": "ed25519"
}
```

校验顺序与响应：

| 情况 | 响应 |
|---|---|
| 缺 `device_id`/`device_secret`/`identity_pub` | `400 {"ok":false,"error":"需要 device_id、device_secret 和 identity_pub"}` |
| `alg` 非 `ed25519`（缺省按 ed25519） | `400 {"ok":false,"error":"不支持的算法"}` |
| `identity_pub` 非 base64url 或解码后非 32 字节 | `400 {"ok":false,"error":"identity_pub 必须为 32 字节 Ed25519 公钥"}` |
| 客户端版本低于 `P2P_E2E_MIN_CLIENT_VERSION` 或缺失 | `426 {"ok":false,"code":"E2E_CLIENT_VERSION_REQUIRED","error":"当前客户端版本不支持端到端认证，请升级","e2e_min_client_version":"0.3.0"}` |
| 设备不存在或 `device_secret` 不匹配 | `401 {"ok":false,"error":"设备凭证无效"}` |
| 来源限速（每来源 60 次/分） | `429 {"ok":false,"error":"请求过于频繁，请稍后再试"}` |
| 首次登记 / 公钥相同（幂等） | `200 {"ok":true,"device_id":"...","identity_pub":"...","updated":false}` |
| 公钥不同（轮换覆盖，旧公钥立即失效） | `200 {"ok":true,"device_id":"...","identity_pub":"...","updated":true}` |
| 请求体 > 64 KiB | `413 {"ok":false,"error":"请求体过大"}` |

- 存储：`devices[id].identity_pub`、`devices[id].identity_updated`（Unix 毫秒），原子写入。
- 每次成功调用写审计 `device_identity_set`；不记录 `device_secret` 与公钥。

#### GET /api/device/identity?device_id=<9位>

供打洞服务在 `connect` 时查询公钥；无鉴权，不受版本门控影响，只返回公钥。

| 情况 | 响应 |
|---|---|
| 设备存在且已登记 | `200 {"ok":true,"device_id":"123456789","identity_pub":"<base64url>","updated":1798300000000}` |
| 设备存在但未登记 | `200 {"ok":true,"device_id":"123456789","identity_pub":null}` |
| 设备不存在 | `200 {"ok":false,"error":"设备不存在"}` |
| `device_id` 缺失或非 9 位数字 | `400 {"ok":false,"error":"需要 9 位 device_id"}` |

#### 版本门控（D11，不强制升级）

- **硬性下限** `P2P_MIN_CLIENT_VERSION`（默认空=禁用）：设置后，除 `/api/meta`、`POST /api/device/verify`、`POST /api/ticket/verify`、`GET /api/device/identity` 外的所有 `/api/*`，版本头缺失/无法解析/低于下限 → `426 {"ok":false,"code":"CLIENT_VERSION_TOO_OLD","error":"客户端版本过低，请升级","min_client_version":"..."}`。
- **E2E 功能门控** `P2P_E2E_MIN_CLIENT_VERSION`（默认 `0.3.0`）：旧接口按 legacy 正常服务；仅 `POST /api/device/identity` 在版本缺失/低于该版本时返回 `426 E2E_CLIENT_VERSION_REQUIRED`。
- 版本比较为 `major.minor.patch` 逐段数字比较；无法解析视为低于已配置门控。
- 被拒绝时写审计 `client_version_rejected`（`source, path, client_version, reason`），不记录请求体。
- **安全边界说明**：版本头由客户端自报，可伪造；上述门控仅用于兼容/提示，不得作为鉴权或防旧客户端手段。
- **明文 HTTP 兼容期**：`P2P_AUTH_ALLOW_HTTP=1` 仅为旧客户端保留；关闭条件为旧客户端退役并经用户确认（关闭后旧 HTTP 客户端不可用，Punch 回调仍走 HTTPS）。

### 2.4 AuthServer 审计日志

默认写入 `C:\p2p-relay\logs\auth-audit.log`（环境变量 `P2P_AUTH_AUDIT` 可覆盖），每行一条 JSON，只含事件与元数据，不含密码、设备密钥、token、票据明文或其摘要。事件类型：

| event | 字段 | 触发 |
|---|---|---|
| `device_password_set` | `device_id, owner, updated, source` | 设置/更新连接密码成功 |
| `device_identity_set` | `device_id, owner, updated, source` | 设备身份公钥首次登记/幂等/轮换成功 |
| `client_version_rejected` | `source, path, client_version, reason` | 硬性下限拒绝（`reason=min_client_version`）或 E2E 门控拒绝（`reason=e2e_min_client_version`） |
| `authorize_ok` | `device_id, requester_device_id, source` | 签发授权票据 |
| `authorize_fail` | `device_id, requester_device_id, source, reason, failures?, locked?` | 密码错误/未设密码/未知设备/锁定中/来源限速；`reason` 取 `bad_password`、`no_password`、`unknown_device`、`locked`、`rate_limited` |
| `ticket_verify_ok` | `device_id, requester_device_id` | 票据校验通过并销毁 |
| `ticket_verify_fail` | `device_id, requester_device_id?, reason` | `not_found`、`expired`、`target_mismatch`、`requester_mismatch` |

### 2.5 AuthServer 数据存储

`data.json`（默认同目录，`P2P_AUTH_DATA` 可覆盖）为单文件 JSON，原子写入（写 `.tmp` 后 rename）：

```text
users[username]        = { salt, hash, created }                 # 账号密码 scrypt
tokens[token]          = { user, expire }                        # 账号 token（30 天）
devices[device_id]     = { secret, owner, created, password?, identity_pub?, identity_updated? }
connectTickets[sha256(ticket)] = { device_id, requester_device_id, created, expires }
```

旧版本服务端读取同一 `data.json` 时会忽略新增的 `password` / `connectTickets` / `identity_pub` / `identity_updated` 字段，数据向后兼容；回滚无需改数据文件。

## 3. PunchServer：UDP JSON 协议（47.114.87.165:3478）

每包一条 JSON 文本，字段 `snake_case`，带 `type`。

### 3.1 客户端 → 服务端

| type | 字段 | 说明 |
|---|---|---|
| `register` | `device_id, device_secret[, client_version, caps]` | 上线登记，服务端回调 Auth `/api/device/verify` 校验并记录公网端点；`client_version` 为 semver，`caps` 为能力字符串数组（已知值仅保留 `e2e`，去重，≤16 项、每项 ≤32 字符）。按来源 IP（默认 120/分）与设备（默认 30/分）限速，超出返回 `{"type":"error","error":"请求过于频繁，请稍后再试"}` |
| `heartbeat` | `device_id[, device_secret]` | 心跳保活；服务端 30 秒无心跳判离线；保留注册时的 `clientVersion/caps/identityPub`。`device_secret` 仅在启用来源绑定（`P2P_PUNCH_BIND_SOURCE=1`，默认关闭）时用于异源端点更新鉴权 |
| `connect` | `device_id, dst_id[, ticket][, device_secret]` | 发起连接；**跨账号必须携带 `ticket`**，同账号可省略；`device_secret` 同上仅来源绑定开启时用于异源鉴权 |

### 3.2 服务端 → 客户端

| type | 字段 | 说明 |
|---|---|---|
| `registered` | `your_ip, your_port, server_protocol:2, e2e_available:true, e2e_min_client_version:"0.3.0"` | 注册成功，返回观察到的 NAT 公网端点；后三个字段为追加字段，旧客户端忽略 |
| `heartbeat_ack` | `online_devices[, need_register:true]` | 心跳响应；未知设备时带 `need_register:true` |
| `punch` | `session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:true, e2e[, e2e 字段]` | 发给发起方；`e2e:false` 时不含任何身份字段 |
| `incoming` | `session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:false, e2e[, e2e 字段]` | 发给被控方；字段同上，按被控方视角 |
| `error` | `error[, code][, min_client_version]` | 失败原因；新增错误码见 3.5 |

`e2e:true` 时追加字段：

| 字段 | 说明 |
|---|---|
| `e2e` | `true` |
| `peer_device_id` | 对端设备 ID（`punch` 为目标设备，`incoming` 为发起设备） |
| `peer_identity` | 对端设备 Ed25519 公钥（base64url 无填充，32 字节） |
| `expires` | 消息过期时间（Unix 毫秒，`now + 120000`） |
| `sig_alg` | 固定 `"ed25519"` |
| `sig_key_id` | 服务器签名密钥 ID（默认 `"k1"`，支持轮换） |
| `server_sig` | Punch 服务器 Ed25519 签名（base64url 无填充，64 字节） |

### 3.3 connect 授权校验流程

1. 先做限速：每来源 IP 每分钟 60 次、每发起设备每分钟 30 次（默认值，内存滑动窗口，超出返回 `{"type":"error","error":"请求过于频繁，请稍后再试"}`）。
2. 校验发起方与目标设备均已注册且在线。
3. 计算 `same_owner = src.owner && src.owner === dst.owner`。
4. **同账号**：免密，直接进入下一步（保持原有行为）。
5. **跨账号**：
   - 未携带 `ticket`：返回 `{"type":"error","error":"跨账号连接需要设备密码授权票据"}`。
   - 携带 `ticket`：同步调用 Auth `POST /api/ticket/verify`（HTTPS + 证书指纹固定），传 `{ticket, device_id:dst_id, requester_device_id:src_id}`。
     - 校验失败：返回 `{"type":"error","error":"连接授权无效或已过期"}`。
     - Auth 不可达/超时（3 秒）/TLS 指纹不符：返回 `{"type":"error","code":"AUTH_UNAVAILABLE","error":"授权服务暂不可用"}`（保留原错误文本）。
     - 校验通过：继续下一步。
6. **E2E 判定**：仅当双方均满足 `caps` 含 `"e2e"`、`client_version >= P2P_E2E_MIN_CLIENT_VERSION` 时才作为候选；候选时**每次 `connect` 都调用 Auth `GET /api/device/identity?device_id=`（HTTPS，超时 2 秒，并行查询双方）获取最新公钥**（不信任本地/凭证校验缓存中的旧公钥，设备轮换后立即生效，DEF-11）：
   - 查询失败（超时/5xx/TLS 指纹不符）→ `{"type":"error","code":"AUTH_UNAVAILABLE","error":"授权服务暂不可用"}`。
   - 旧 Auth 返回 404（回滚场景）或设备未登记公钥（`identity_pub:null`）→ 视为公钥为空，`e2e=false`。
   - 双方公钥均非空 → `e2e=true`；否则 `e2e=false`（走 legacy 消息）。
   - 任一方不满足能力/版本（旧客户端）时直接 `e2e=false`，**不调用身份查询**，legacy 链路不受 Auth 状态影响。
   - connect 日志记录使用的公钥指纹（`idfp`，SHA-256 前 12 位），便于轮换排障。
7. 生成 `session`（16 字节随机 hex，32 位）。
8. 若 `e2e=true`：使用 Punch Ed25519 私钥按 3.4 规范分别签发 `punch`（发起方视角）与 `incoming`（被控方视角）；私钥不可用/签名失败 → `{"type":"error","code":"E2E_SIGNING_UNAVAILABLE","error":"端到端认证服务暂不可用"}`（fail-closed，不降级、不下发任何 offer）。
9. 分别向双方下发 `punch` / `incoming`；`e2e=false` 时为原字段 + `"e2e": false`，不含 `peer_device_id/peer_identity/expires/sig_alg/sig_key_id/server_sig`。

跨账号连接的无票据/错误票据拒绝不消耗票据；合法票据在校验成功后即作废，重放会被拒绝。

> 兼容性影响：跨账号连接从“无校验”变为“必须提供有效票据”。同账号连接、注册、心跳、打洞/中继地址下发均不变。客户端需按本协议先调用 `/api/device/authorize` 获取票据并在 `connect` 中携带 `ticket`（客户端已对接，见第 7 节）。

### 3.4 E2E 签名规范（逐字节）

- 算法：Ed25519（Node：`crypto.sign(null, Buffer.from(canonical, 'utf8'), privateKey)`），签名 64 字节，base64url 无填充。
- 规范化签名串（UTF-8，`|` 分隔）：

```text
PPE1|v1|<type>|<session>|<initiator_device_id>|<responder_device_id>|<initiator_identity>|<responder_identity>|<same_owner>|<peer_device_id>|<peer_identity>|<peer_ip>|<peer_port>|<relay_host>|<relay_port>|<initiator>|<e2e>|<expires>
```

| 占位 | 取值 |
|---|---|
| `<type>` | `punch` 或 `incoming`（收件方视角的消息类型） |
| `<session>` | 32 位小写 hex |
| `<initiator_device_id>` / `<responder_device_id>` | 发起方 `src_id` / 被控方 `dst_id` |
| `<initiator_identity>` / `<responder_identity>` | 发起方 / 被控方 Ed25519 公钥 base64url |
| `<same_owner>` | `1` / `0` |
| `<peer_device_id>` / `<peer_identity>` | 该收件方消息中的对端设备 ID / 公钥（`punch` 为 dst，`incoming` 为 src） |
| `<peer_ip>` / `<peer_port>` | 该收件方消息中 `peer_ip` / `peer_port` 的原样字符串 |
| `<relay_host>` / `<relay_port>` | 下发的中继地址原样字符串 |
| `<initiator>` | `true` / `false` |
| `<e2e>` | `true` |
| `<expires>` | Unix 毫秒，`now + 120000` |

客户端验签顺序：① 按 `sig_key_id` 查内置 Punch 公钥（未知 key → 拒绝）→ ② 按上表用收到的字段重算签名串并验签 → ③ 校验 `session` 为 32 位 hex、`peer_device_id` 为 9 位数字且非本机、`peer_identity` 解码 32 字节、`initiator` 与本机角色一致、`same_owner` 与本机账号关系一致（同账号必须 true）、`expires >= now - 5 分钟`（时钟偏差容限可配置）。任一失败 → `PEER_AUTH_FAILED`，不探测、不建 ARQ。

### 3.5 失败处理、错误码与兼容矩阵

| 场景 | Punch 响应 | 客户端行为 |
|---|---|---|
| 硬性版本过低（register） | `{"type":"error","code":"CLIENT_VERSION_TOO_OLD","error":"客户端版本过低，请升级","min_client_version":"..."}` | 新客户端提示升级并中止；旧客户端显示错误文本 |
| 对端 legacy（任一方无 `e2e` 能力/版本不足/未登记公钥） | 正常下发 `e2e:false` | 旧客户端继续；新客户端 `PEER_E2E_UNAVAILABLE` 中止（fail-closed） |
| 签名密钥不可用 | `{"type":"error","code":"E2E_SIGNING_UNAVAILABLE","error":"端到端认证服务暂不可用"}` | 中止并提示服务端异常 |
| Auth 不可达/超时/指纹不符 | `{"type":"error","code":"AUTH_UNAVAILABLE","error":"授权服务暂不可用"}`（跨账号票据校验与身份查询失败均适用） | 按现有 `AuthUnavailable` 分类 |
| 客户端验签失败 | — | `PEER_AUTH_FAILED`，不重试同一消息；可重新 `connect` 取新 session |
| 来源与注册端点不一致（仅 `P2P_PUNCH_BIND_SOURCE=1` 时） | 异源 `heartbeat` 返回 `{"type":"heartbeat_ack","online_devices":N,"need_register":true}`；异源 `connect` 返回 `{"type":"error","code":"SOURCE_MISMATCH","error":"本机未注册或已离线，请先 register"}` | 现有客户端收到 `need_register` 自动重新 `register`；可选携带 `device_secret` 允许异源更新端点 |

> **可用性加固（DEF-22）**：`register` 按来源 IP/设备限速；凭证校验缓存 `verifyCache` 带 TTL（默认 300 秒）与容量上限（默认 4096），每 10 秒清理；Auth 回调全局并发上限（默认 64，超出 fail-closed 返回不可用）。`P2P_PUNCH_BIND_SOURCE=1` 的来源绑定为协议行为变更，代码默认关闭；**线上已于 2026-12-26 17:36 按用户批准启用为 `1`**（验证、观察与关闭/回滚步骤见 README 8.3 与部署报告）。

新旧版本兼容矩阵（D11，不强制升级）：

| 控制端 | 被控端 | 服务端下发 | 结果 |
|---|---|---|---|
| 旧 | 旧 | `e2e:false`（旧端忽略） | legacy 明文链路，普通远控可用；无 Agent |
| 新 | 新 | `e2e:true` + 签名身份 | HTTPS + PPE1 加密；Agent 可用（受被控端策略/逐条确认约束） |
| 新 | 旧 | `e2e:false` | 新端 fail-closed：`PEER_E2E_UNAVAILABLE`，不降级明文；Agent 不可用 |
| 旧 | 新 | 新 Host 要求 PPE1，旧端无握手 | 连接失败/超时；新 Host 不降级明文 |
| 新（低于 `e2e_min`） | 新 | 不判定为 e2e（`e2e:false`） | 新端按 legacy/fail-closed 处理并提示升级 |

- 旧客户端（无版本/能力）在 Auth（HTTP 双栈）、Punch（legacy 字段 + `e2e:false`）、Relay（协议不变）三条链路保持可用。

## 4. RelayServer：UDP 二进制帧（8.163.29.60:63187 → 127.0.0.1:3479）

**E2E 扩展后 Relay 无代码改动**：`0x02` 帧携带的 `payload` 为客户端 `EncryptedDatagramLink` 产出的密文帧（PPE1 握手与 AEAD 加密数据），中继只按 session 透传原始 payload，不解析内容；`0x01/0x02/0x03` 与 120 秒空闲清理保持不变。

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

1. 被控端注册设备，启动时 `register` 到 Punch（新客户端附带 `client_version`/`caps`）；用户设置连接密码：`POST /api/device/password`；新客户端另需登记设备身份公钥：`POST /api/device/identity`。
2. 控制端注册设备，启动时 `register` 到 Punch。
3. 控制端提示输入被控端设备码与连接密码，调用 `POST /api/device/authorize`（建议带 `requester_device_id`）换取 `ticket`。
4. 控制端发送 Punch `{"type":"connect","device_id":<自己>,"dst_id":<被控端>,"ticket":"..."}`。
5. Punch 回调 `/api/ticket/verify` 通过后，按 3.3 进行 E2E 判定与签名，向双方下发 `punch`/`incoming`（`same_owner:false`，含 `session` 与中继地址；双方均为新客户端且已登记身份时 `e2e:true` 并附签名身份字段）。
6. 新客户端先校验 `server_sig` 与对端身份，再按原有流程打洞直连并执行 PPE1 握手；失败则使用 `session` 经 Relay 兜底（Relay 仅转发密文）。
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
| `GET /api/meta` | 新客户端启动/登录后 | HTTPS + 证书指纹固定；读取 `min_client_version`/`e2e_min_client_version`/`features.e2e`/`auth_tls.cert_sha256`（客户端开发中） |
| `POST /api/device/identity` | 设备首次生成身份密钥后及每次启动 | 带 `X-P2P-Client-Version`/`X-P2P-Client-Protocol: 2`；幂等 `updated:false`、轮换 `updated:true`；426 提示升级（客户端开发中） |
| `GET /api/device/identity` | 客户端不直接调用 | 仅由 PunchServer 在 `connect` 判定 E2E 时查询 |
| Punch `register.client_version/caps` | 新客户端上线/重注册 | 追加 `client_version` 与 `caps:["e2e"]`；旧客户端不传仍按 legacy 处理（客户端开发中） |
| Punch `punch/incoming` E2E 字段 | 新客户端连接/接收 | 校验 `e2e/peer_device_id/peer_identity/expires/sig_alg/sig_key_id/server_sig`；`e2e:false` → `PEER_E2E_UNAVAILABLE`，验签失败 → `PEER_AUTH_FAILED`（客户端开发中） |

客户端协议联调工具 `ProtocolIT cross-account` 覆盖：Auth 密码设置/覆盖与 authorize 取票、5 次失败锁定与来源限速 429 `Retry-After`、Punch 无票/错票/改密撤销票据/发起设备绑定不匹配（不消耗票据）/有效票据下发 `punch`+`incoming`/重放拒绝、同账号免密，以及 `ConnectionNegotiator` 跨账号端到端（本地桩另含票据过期自动重取重试）。公网联调结果见仓库根目录 `README.md` 4.6 节。
