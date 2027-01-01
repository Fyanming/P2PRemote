# P2PRemote 服务端协议说明

本文档描述三套服务端的实际协议：认证服务（HTTP JSON API）、打洞协调服务（UDP JSON）、中继服务（UDP 二进制帧）。
源码与部署方式见 [README.md](README.md)。
独立 HTTPS 更新清单/下载服务（UpdateServer，`/api/update/manifest`、`/api/update/health`、`/download/...`）的契约、Ed25519 签名与信任锚见 [update/README.md](update/README.md)。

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

### 2.1 既有接口（2027-01-01 起全面接入萝卜芽，行为变更）

> **账号体系**：萝卜芽是注册与凭据的权威源；本地 `db.users` 负责设备归属与会话 token，
> 本地 scrypt 哈希为**离线降级缓存**（萝卜芽不可达时本地密码登录仍可用，登录成功即同步）。
> 环境变量 `P2P_LUOBYA_ENABLED=0` 可整体关停回退纯本地账号模式。

#### POST /api/register/send-code（新增）

注册发码（公开）：`{"phone":"139xxxxxxxx"}` → 经萝卜芽 register sendCode 发短信验证码。
成功 `{ok:true, expireIn:300, resendAfter:60}`；错误 `INVALID_PHONE`(400)、`LBY_SEND_FAILED`/`LBY_UNAVAILABLE`(502)、`RATE_LIMITED`(429，每手机号 5 次/小时 + 每 IP 20 次/小时)。

#### POST /api/register

注册账号（**必须手机号 + 短信验证码**，经萝卜芽 submit 代注册）。

请求：`{"username":"alice_01","password":"******","phone":"139xxxxxxxx","code":"123456"}`

- 用户名：3–32 位字母/数字/下划线/横线（须与萝卜芽用户名规则一致）；密码至少 6 位。
- 萝卜芽校验失败透传：`LBY_ALREADY_EXISTS`(409 用户名/手机号已存在)、`LBY_WEAK_PASSWORD`(400)、`LBY_CODE_INVALID`(400)；萝卜芽不可达 `LBY_UNAVAILABLE`(502)。
- 成功：萝卜芽建号 + 本地建号（scrypt + phone 字段）→ `200 {"ok":true, username, phone}`；重复本地 `409`。
- 降级模式（`P2P_LUOBYA_ENABLED=0`）：退回本地直注册 `{username,password}`（phone 可选仅记录）。
- 限速：每来源 IP 10 次/小时。

#### POST /api/login

密码登录。请求：`{"username":"alice_01 或手机号或邮箱","password":"******"}`

- ① 本地 scrypt 快路径（与降级缓存比对）；
- ② 失败或本地无账号 → 萝卜芽密码登录代验：验证通过即**同步本地哈希 / 自动建号**（补全 phone/email），任何萝卜芽账号可直接登录 P2PRemote；
- 萝芽判定密码错误 → `401`（原语义）；萝芽不可达且本地无账号 → `502 LBY_UNAVAILABLE`。
- 成功 `200 {"ok":true, token, user:{username}, devices:[...]}`。

#### POST /api/login-code（新增）

验证码登录：`{"account":"139xxxxxxxx 或 user@example.com","code":"123456"}` → 经萝卜芽 `action=code` 代验，
通过后映射/自动建号（无密码，本地哈希为随机值——密码登录走萝芽代验路径）并签发本地 token。
成功 `200 {"ok":true, token, user:{username}, devices:[...]}`；错误 `INVALID_CONTACT`/`INVALID_BODY`(400)、`LBY_CODE_INVALID`/`LBY_CONTACT_NOT_BOUND`(401)、`RATE_LIMITED`(429)、`LUOBYA_DISABLED`(503)。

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
| `device_renamed` | `device_id, owner` | 设备重命名成功 |
| `device_removed` | `device_id, owner, source` | 设备移除（连同壁纸文件、未用票据一并清理） |
| `wallpaper_uploaded` | `device_id, owner, size` | 壁纸上传统度 |
| `password_reset_request` | `account, source` | 密码重置申请（账号存在，令牌已签发） |
| `password_reset_request_unknown_account` | `account, source` | 重置申请但账号不存在（响应仍为 `{ok,resetTokenSent:false}`） |
| `password_reset_request_rate_limited` | `account, source` | 重置申请触发账号/IP 限速 |
| `password_reset_confirm_fail` | `account, source, reason, locked?` | 确认失败：`not_found`、`account_mismatch`、`expired` |
| `password_reset_ok` | `account, source` | 密码重置成功（旧登录 token 全部吊销） |

### 2.4 AuthServer 数据存储

`data.json`（默认同目录，`P2P_AUTH_DATA` 可覆盖）为单文件 JSON，原子写入（写 `.tmp` 后 rename）：

```text
users[username]        = { salt, hash, created }                 # 账号密码 scrypt
tokens[token]          = { user, expire }                        # 账号 token（30 天）
devices[device_id]     = { secret, owner, created, password?, name?, favorite?, wallpaper? }
                       # wallpaper={size,updated}；壁纸文件本体在 wallpapers/<device_id>.jpg（不入库）
connectTickets[sha256(ticket)] = { device_id, requester_device_id, created, expires }
history[user]          = [{ device_id, action, ts }]             # 连接历史，最新在前，默认保留 500 条
notifications[user]    = [{ id, title, body, ts, read }]         # 通知，最新在前，默认保留 200 条
resets[sha256(token)]  = { user, created, expires }              # 密码重置令牌（只存摘要，10 分钟、单次有效）
```

旧版本服务端读取同一 `data.json` 时会忽略新增的 `password` / `connectTickets` / `history` / `notifications` / `resets` 字段，数据向后兼容。

### 2.5 扩展 API（2026-12-31：设备管理/历史/通知/密码重置/壁纸）

与客户端 Agent 共同遵守的契约；除注明"公开读"外均需 `Authorization: Bearer <token>`。失败响应统一 `{ok:false, code:"<错误码>", error:"<中文说明>"}`，错误码见各条目；429 附 `retry_after`（秒）与 `Retry-After` 头。

#### POST /api/device/{deviceId}/rename
- body `{name}`：字符串，去首尾空白后 1–32 个 Unicode 码点。
- 成功 `{ok:true, device_id, name}`；错误 `INVALID_DEVICE_ID`(400，deviceId 非 9 位数字)、`DEVICE_NOT_FOUND`(404)、`DEVICE_NOT_OWNED`(403)、`INVALID_BODY`(400，name 非字符串)、`INVALID_NAME`(400)。
- 同步反映在 `GET /api/device` 列表（新增 `name/favorite/has_wallpaper` 字段，向后兼容）。

#### POST /api/device/{deviceId}/remove
- 无 body。删除设备、其壁纸文件与未用连接票据。成功 `{ok:true}`；错误同上。

#### POST /api/device/{deviceId}/favorite
- body `{on:bool}`。成功 `{ok:true, device_id, favorite}`；错误 `INVALID_BODY`(400)。

#### GET /api/device/favorites
- 返回 `{ok:true, devices:[{device_id,name,created,has_wallpaper}]}`（仅本人收藏设备）。

#### POST /api/device/history
- body `{deviceId, action, ts?}`；`action ∈ connect|disconnect|fail`；`ts` 为毫秒时间戳数字，缺省取服务器时间。
- 按账号存储，最新在前，默认保留 500 条（`P2P_HISTORY_MAX`）。错误 `INVALID_DEVICE_ID`、`INVALID_ACTION`、`INVALID_TS`。

#### GET /api/device/history?limit=50
- `limit` 1–200（缺省 50），返回 `{ok:true, items:[{device_id,action,ts}], total}`（倒序）。

#### GET /api/notifications
- 返回 `{ok:true, items:[{id,title,body,ts,read}], unread}`（倒序）。通知由服务端事件产生（壁纸更新、密码重置申请/成功等）。

#### POST /api/notifications/read
- body `{ids:[string]}`（≤500）。返回 `{ok:true, updated:<本次标记条数>}`。

#### POST /api/account/password-reset-request
- body `{account}`。**account 支持两种形态**：
  - **邮箱**（含 `@`，2027-01-01 起）：走萝卜芽代发（模板 `forgot`），防枚举——无论邮箱是否绑定 P2PRemote 账号，统一返回 `{ok:true, resetTokenSent:true, viaEmail:true, expireIn, resendAfter}`；真实门槛在验码步（见 verify-code）。错误 `INVALID_EMAIL`(400)、`EMAIL_CHANNEL_DISABLED`(503，`P2P_LUOBYA_ENABLED=0`)、`LBY_SEND_FAILED`/`LBY_UNAVAILABLE`(502)。
  - **用户名**：旧 DEV 通道（令牌写日志，见下方红线）。返回 `{ok:true, resetTokenSent:<账号是否存在>}`。
- 限速：邮箱维度 5 次/小时（`P2P_RESET_REQ_MAX_ACCOUNT` / `P2P_EMAIL_REQ_MAX`）+ 每来源 IP 20 次/小时（`P2P_RESET_REQ_MAX_IP`），超限 `RATE_LIMITED`(429)。

#### POST /api/account/contact/send-code（2027-01-01，萝卜芽代发；`/api/account/email/send-code` 为兼容别名）
- body `{contact, purpose}`；contact 为手机号或邮箱；`purpose ∈ bind|reset|login|register`（bind 需登录态，其余公开）。
- 经萝卜芽 `action=sendCode`（模板 bind/forgot）发码。成功 `{ok:true, expireIn, resendAfter}`。
- 限速：每邮箱 5 次/小时（`P2P_EMAIL_REQ_MAX`）+ 每 IP 20 次/小时。错误 `INVALID_EMAIL`、`INVALID_PURPOSE`(400)、`AUTH_INVALID`(401)、`RATE_LIMITED`(429)、`EMAIL_CHANNEL_DISABLED`(503)、`LBY_SEND_FAILED`/`LBY_UNAVAILABLE`(502)。

#### POST /api/account/contact/bind-confirm（2027-01-01，需登录态；`/api/account/email/bind-confirm` 为兼容别名）
- body `{contact, code}`。服务端经萝卜芽 `action=code` 代验（code=0 即证明所有权），手机号写 `db.users[<user>].phone`、邮箱写 `email`（小写归一）。
- 成功 `{ok:true, contact}` 并产生通知。错误 `LBY_CODE_INVALID`（萝卜芽 1004）、`LBY_CONTACT_NOT_BOUND`（萝卜芽 2003：未注册萝卜芽）、`LBY_UNAVAILABLE`(400)、`CONTACT_TAKEN`(409，已绑定其他 P2PRemote 账号)、`INVALID_CONTACT`/`INVALID_BODY`(400)、`RATE_LIMITED`(429)。
- 同一邮箱换绑到新账号：直接覆盖（先删旧账号的 email 由冲突检查兜底——旧账号的 email 保留，需用户自行换绑）。

#### GET /api/account/contact（2027-01-01，需登录态；`/api/account/email` 兼容）
- 返回 `{ok:true, email:<绑定邮箱|null>, phone:<绑定手机号|null>}`。

#### POST /api/account/password-reset-verify-code（2027-01-01，公开）
- body `{contact, code}`（contact=手机号或邮箱）。萝卜芽代验通过 → 按手机号/邮箱解析 P2PRemote 账号 → 签发重置令牌（SHA-256 落库，10 分钟、单次、同账号仅保留最新）。令牌经 HTTPS 返回给刚证明拥有该邮箱的请求方，等价于邮件投递。
- 成功 `{ok:true, account, resetToken(64hex), expiresInMs}`。错误 `LBY_CODE_INVALID`/`LBY_CONTACT_NOT_BOUND`/`LBY_UNAVAILABLE`、`CONTACT_NOT_BOUND_P2P`（真实存在但未绑定 P2PRemote 账号）(400)、`INVALID_EMAIL`/`INVALID_BODY`(400)、`RATE_LIMITED`/`LOCKED`(429，失败 5 次锁 15 分钟，与 confirm 同一套锁定但键为 `email:<addr>`)。
- 通知：验码通过即向该账号推送"密码重置验证通过"提醒。

#### POST /api/account/password-reset-confirm
- body `{account, token, newPassword}`（6–128 位）。**account 也支持邮箱**（自动解析为对应账号，`EMAIL_NOT_BOUND_P2P`(400)）。令牌单次使用：确认成功即销毁并清理同账号其他令牌、重设 scrypt（**保留 email 字段**）、**吊销该账号全部登录 token**。
- 失败（令牌无效/过期/账号不匹配）计失败次数，5 次/小时（`P2P_RESET_FAIL_MAX`）触发锁定 15 分钟（`P2P_RESET_FAIL_LOCK_MS`）返回 `LOCKED`(429)；确认尝试限每账号 10 次/小时（`P2P_RESET_CONFIRM_MAX`）。错误 `INVALID_ACCOUNT`/`INVALID_EMAIL`、`INVALID_BODY`、`INVALID_PASSWORD`(400)、`RESET_TOKEN_INVALID`(400)、`RATE_LIMITED`/`LOCKED`(429)。

#### 萝卜芽集成配置（2027-01-01）
- 环境变量：`P2P_LUOBYA_LOGIN_URL`（必填，上游 punycode 域名不随仓库分发，未配置即禁用邮箱/短信通道）、`P2P_LUOBYA_TIMEOUT_MS`（默认 15000）、`P2P_LUOBYA_ENABLED=0` 关闭邮箱通道。
- **约束（萝卜芽侧确认）**：验证码只能通过其 `action=code` 登录接口消费，要求邮箱绑定过萝卜芽账号（否则 2003）；没有独立"只验码"接口。因此邮箱找回只覆盖"绑定过萝卜芽账号且已在 P2PRemote 绑定邮箱"的用户。测试用本地 mock：`server/auth/tests/email-reset.test.js`（12 项）。

#### POST /api/device/{deviceId}/wallpaper
- Content-Type 必须为 `image/jpeg`，body 为 JPEG 原始字节：≤300KB（`P2P_WALLPAPER_MAX_BYTES`），魔数校验（SOI/EOI），SOF 宽高 >8192 拒绝（建议 1600x900）。覆盖同一设备壁纸不受配额限制；新设备受每账号 20 张配额（`P2P_WALLPAPER_PER_ACCOUNT`）。每账号上传限 30 次/分钟。
- 成功 `{ok:true, device_id, size}`；错误 `DEVICE_NOT_FOUND`/`DEVICE_NOT_OWNED`、`RATE_LIMITED`(429)、`WALLPAPER_QUOTA`(403)、`NOT_JPEG`(400)、`BODY_TOO_LARGE`(413)、`IMAGE_TOO_LARGE`(400)。文件落盘 `wallpapers/<device_id>.jpg`（原子写入）。

#### GET /wallpaper/{deviceId}（公开读，无需鉴权）
- 静态返回 `image/jpeg`，`Cache-Control: public, max-age=600`；不存在 404（`NOT_FOUND`）。deviceId 严格 9 位数字，无路径穿越面。

> ⚠️ **红线（更新于 2027-01-01）**：邮箱验证码通道（萝卜芽代发代验）已上线，覆盖"已绑定邮箱"的账号，是生产推荐路径。但**用户名路径的旧 DEV 通道仍在**：`deliverResetToken()` 把令牌写入 `logs/reset-delivery.log` 并打印到控制台——任何能读服务器日志的人可重置任意未绑定邮箱账号的密码。若被控端/网关无法保证日志私有，应在网关层拒绝"用户名形态"的 reset-request（邮箱形态不受影响）。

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

### 4.1 RelayServer TCP 变体（127.0.0.1:3480，公网经 frp TCP 隧道暴露）

自 2026-12-29 起同一进程新增 TCP 监听，与 UDP 共享同一 `sessions` 表与 a/b 侧别逻辑，**UDP 协议完全不变**，两协议端点以传输类型区分（内部端点键 `udp://ip:port` / `tcp://ip:port`），互不混淆。

帧格式（双向统一，**长度前缀分帧**，保留数据报边界）：`[u16 BE 帧长][帧体]`，帧长上限 65535 字节。

| 方向 | 帧体格式 | 说明 |
|---|---|---|
| 客户端 → 服务端 | `0x01 + JSON {"session":"...","device":"..."}` | 注册/保活，语义与 UDP 相同（注册帧也包进分帧） |
| 客户端 → 服务端 | `0x02 + u16 BE session长度 + session UTF-8 + payload` | 数据帧，语义与 UDP 相同 |
| 服务端 → 客户端 | `0x03 + JSON {"ok":true,"ready":1\|2,"initiator":bool}` | 注册响应，语义与 UDP 相同（同样包分帧） |
| 服务端 → 客户端 | `0x04 + payload` | 转发数据；**新增 0x04 帧类型**（UDP 转发为无头 payload，TCP 流上需类型头避免与 0x03 状态帧歧义） |

行为与限制：

- TCP 断开即注销对应端点并清理反查表（比 120s 空闲更快回收）；连接建立后未在注册超时内发送 `0x01` 即被断开（默认 10s）。
- 连接数限流：每 IP 默认最多 2 条、总量默认 64 条，超限直接断开；均可由环境变量覆盖（`RELAY_UDP_PORT`/`RELAY_TCP_PORT`/`RELAY_TCP_HOST`/`RELAY_TCP_MAX_CONNS`/`RELAY_TCP_MAX_PER_IP`/`RELAY_TCP_REG_TIMEOUT_MS`）。UDP 监听端口也可用 `RELAY_UDP_PORT` 覆盖（默认 3479）。
- TCP 侧 `setNoDelay(true)` 禁用 Nagle；半包/粘包按帧长缓冲解析。
- 兼容性矩阵：旧客户端（仅 UDP）对新服务端零影响；新客户端对旧服务端（无 TCP 监听）TCP 尝试失败自动回退 UDP。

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
