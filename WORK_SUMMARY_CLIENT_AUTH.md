# P2PRemote 客户端对接跨账号密码授权 — 工作总结（2026-12-26）

## 1. 任务范围与完成情况

| 任务项 | 状态 | 产出/结果 |
|---|---|---|
| AuthClient 增加设置/更新设备密码、authorize 取票 | 完成 | `SetDevicePasswordAsync`、`AuthorizeAsync`；设备凭证放 body；`DevicePasswordResult` / `AuthorizeResult` 带 `HttpStatus`、`RetryAfterSeconds`（优先 JSON `retry_after`，回退 `Retry-After` 头） |
| PunchClient 与 ConnectionNegotiator 跨账号取票、携带 ticket、过期/被拒重试与明确错误 | 完成 | `PunchClient.RequestPunchAsync(..., ticket, ct)` 重载与 `PunchException.ServerError`；`ConnectionNegotiator.ConnectAsync(..., connectionPassword, ct)` 自动取票（绑定 `requester_device_id`），票据被拒时自动重取重试一次；`ConnectionAuthorizationException` 分类错误；无密码重载保持同账号免密不变 |
| MockServers 覆盖新 Auth 接口与 Punch ticket 校验 | 完成 | 设备密码（加盐哈希、更新撤销存量票据、清空失败计数）、authorize（一次性票据/TTL/429/失败锁定 5 次/来源限速）、`/api/ticket/verify`；MockPunchServer 跨账号按生产行为回调校验票据并返回一致错误 |
| ProtocolIT 覆盖新接口与新 connect 字段，测试全绿 | 完成 | `auth` 扩展为 17 项；新增 `cross-account` 命令（本地进程内桩 27 项全过）；原有 punch-check / host / guest / 直连 / 中继 / 回退场景全部通过；SelfTest 10/10 通过 |
| 公网跨账号端到端（authorize→connect→Punch 票据校验） | 完成 | Windows 中继服务器 8.163.29.60 运行 `ProtocolIT cross-account` 对公网端点，26/26 通过（详见第 5 节） |
| 更新 README / 协议文档客户端对接说明 | 完成 | 根 `README.md` 3.2 / 3.3 / 4.2.1 / 4.4 / 4.6 / 5 节；`server/PROTOCOL.md` 新增第 7 节客户端对接说明 |

## 2. 修改文件

```text
src/P2PRemote.Session/Auth/AuthClient.cs          新增设备密码/authorize 调用与 429 Retry-After 解析
src/P2PRemote.Session/Punch/PunchClient.cs        connect 支持 ticket；type:error 抛 PunchException（保留 ServerError）
src/P2PRemote.Session/ConnectionNegotiator.cs     跨账号自动取票/携带 ticket/被拒重取重试；明确授权错误分类
tests/P2PRemote.ProtocolIT/MockServers.cs         新 Auth 接口/ticket verify/锁定限速/MockPunch 票据校验
tests/P2PRemote.ProtocolIT/Program.cs             auth 扩展；新增 cross-account；host/guest 支持 --auth/--password
README.md                                         客户端对接实现、命令、验证结果与限制更新
server/PROTOCOL.md                                第 7 节客户端对接说明
WORK_SUMMARY_CLIENT_AUTH.md                       本总结
```

未改动 `src/P2PRemote.App` 与 `design/`（并行 UI 任务范围），未改动服务端 Node.js 源码。

## 3. 关键实现

### 3.1 AuthClient

- `SetDevicePasswordAsync(deviceId, deviceSecret, password, ct)` → `POST /api/device/password`
  - 请求体 `{device_id, device_secret, password}`；返回 `DevicePasswordResult { Ok, Error, DeviceId, Updated, HttpStatus, RetryAfterSeconds }`。
  - 首次设置 `Updated=false`、覆盖已有密码 `Updated=true`；400（参数/长度）/401（设备凭证无效）保留服务端错误文本。
- `AuthorizeAsync(deviceId, password, requesterDeviceId = null, ct)` → `POST /api/device/authorize`
  - `requesterDeviceId` 非空时随请求发送（9 位设备码绑定发起设备）。
  - 返回 `AuthorizeResult { Ok, Error, Ticket, ExpiresInSeconds, DeviceId, HttpStatus, RetryAfterSeconds, RateLimited }`。
  - 429 时 `RetryAfterSeconds` 优先取 JSON `retry_after`，缺失则解析 HTTP `Retry-After` 头；空响应/不可解析响应也保留状态码与重试秒数。

### 3.2 PunchClient

- 新增 `RequestPunchAsync(targetDeviceId, timeout, ticket, ct)`；`ticket` 非空（去首尾空白）才随 `connect` 发送；旧三参重载等价 `ticket: null`。
- 服务端 `type:error` 统一抛 `PunchException : InvalidOperationException`，`ServerError` 为原始错误文本；旧调用方按 `InvalidOperationException` 捕获仍兼容。
- 支持错误文本：`跨账号连接需要设备密码授权票据`、`连接授权无效或已过期`、`授权服务暂不可用`。

### 3.3 ConnectionNegotiator

- 保留 `ConnectAsync(deviceId, deviceSecret, targetDeviceId, ct)`：无密码 → 不调用 authorize、不携带 ticket，同账号免密路径完全不变。
- 新增 `ConnectAsync(deviceId, deviceSecret, targetDeviceId, connectionPassword, ct)`：
  1. 调用 Auth `AuthorizeAsync(targetDeviceId, password, requesterDeviceId: 本机 deviceId)` 取票；
  2. 在 Punch `connect` 携带 `ticket`；
  3. Punch 返回“连接授权无效或已过期”（如票据过期/被撤销/重放）时自动重新取票并重试一次；
  4. 后续打洞/中继/ARQ 流程不变。
- 错误模型 `ConnectionAuthorizationException`（继承 `InvalidOperationException`）：
  - `Failure = PasswordRequired`：未带密码但目标为跨账号设备（消息提示需提供目标设备连接密码）；
  - `InvalidCredentials`：HTTP 401（消息含“设备码或密码错误”）；
  - `RateLimited`：HTTP 429（`HttpStatus=429`、`RetryAfterSeconds` 为服务端等待秒数，消息含倒计时提示）；
  - `Rejected`：票据被拒重试后仍失败 / 400 参数拒绝；
  - `AuthUnavailable`：Auth 超时/网络异常/5xx，或 Punch 返回“授权服务暂不可用”。
- 日志不输出密码与票据明文。

### 3.4 MockServers / ProtocolIT

- `MockAuthState`：设备密码（16 字节随机盐 + 哈希，行为一致；本地桩非 scrypt 实现）、首次/覆盖 `updated`、更新撤销该设备存量票据并清空失败计数；`authorize` 生成 64 位 hex 票据、一次性、目标/发起绑定；失败锁定（10 分钟窗口 5 次 → 锁 5 分钟，第 5 次即 429）、来源限速（默认 120 次/分钟，可配置）、`/api/ticket/verify` 全部分支；429 同时返回 JSON `retry_after` 与 `Retry-After` 头。
- `MockPunchServer`：跨账号 `connect` 必须携带 `ticket`，同步经 HTTP 调用 MockAuthServer `/api/ticket/verify`；同账号免密；错误文本与生产一致。
- `ProtocolIT`：
  - `auth --auth host:port`：新增 7 项设备密码/authorize 检查（共 17 项）；
  - `cross-account`：无参数自动起进程内 Auth/Punch/Relay 桩，含票据过期重取重试（`ExpireNextTicketOnce` 测试钩子）与独立低限速 Auth 实例验证限速 429；传 `--auth/--punch/--relay` 跑远端/公网；覆盖 27 项（远端模式 26 项，跳过本地专属过期钩子/限速项）；
  - `host`/`guest` 支持可选 `--auth` 与 `guest --password`，保留原有双进程直连/强制中继/回退场景。

## 4. 本地验证结果（2026-12-26，Linux 沙箱，.NET SDK 10.0.100）

- `dotnet build tests/P2PRemote.ProtocolIT -c Release`：0 警告 0 错误。
- `ProtocolIT cross-account`（进程内本地桩）：**27/27 PASS**，`CROSS_ACCOUNT_RESULT PASS`。覆盖：
  - Auth：注册/登录双账号、设置密码长度 400、错误设备密钥 401、首次设置/覆盖、旧密码/错密码 401、requester 格式 400、64 位 hex 票据 `expires_in=120`、第 5 次失败 429（`retry_after=300`）、锁定期正确密码仍 429、来源限速 429（`retry_after=60`）；
  - Punch：跨账号无票/错票/改密撤销票据/发起设备绑定不匹配（不消耗票据）/有效票据下发 `punch`+`incoming`（session 一致、`same_owner=false`）/票据重放拒绝、同账号免密；
  - ConnectionNegotiator：`PasswordRequired`、`InvalidCredentials`、`RateLimited(retry_after=300)`、票据过期自动重取重试后直连 ARQ 20KB 校验通过。
- `ProtocolIT mock-server` + `auth`：**17/17 PASS**（`AUTH_RESULT PASS`）。
- `ProtocolIT punch-check`：**4/4 PASS**（`PUNCH_CHECK_RESULT PASS`）。
- 双进程 `host`/`guest`：直连 `path=direct` PASS；强制中继 `path=relay` PASS（20KB 双向校验）。
- `cross-account` 显式指向本地 mock 端点：**26/26 PASS**。
- `P2PRemote.SelfTest`：**10/10 PASS**。

## 5. 公网跨账号端到端验证结果

环境：Windows 中继服务器 `8.163.29.60`（经 HTTP CONNECT 代理 SSH 登录；Linux 沙箱出站 UDP 被阻断），运行本次构建的 `P2PRemote.ProtocolIT.dll`（net10.0，框架依赖，服务器 .NET 10 运行时），端点为：
- Auth `8.163.29.60:10163`
- Punch `47.114.87.165:3478`
- Relay `8.163.29.60:63187`

执行：`dotnet P2PRemote.ProtocolIT.dll cross-account --auth 8.163.29.60:10163 --punch 47.114.87.165:3478 --relay 8.163.29.60:63187 --timeout 120`

结果：**26/26 PASS**，`CROSS_ACCOUNT_RESULT PASS`。关键记录：

- Auth 新接口：密码长度 400、错误设备密钥 401、首次设置 `updated=False`、覆盖 `updated=True`、旧密码 authorize 401、requester 格式 400、正确授权签发 64 位 hex 票据 `expires_in=120`；5 次失败第 5 次 429 `retry_after=300`、锁定期正确密码仍 429。
- Punch：跨账号无票拒绝（`跨账号连接需要设备密码授权票据`）、错票拒绝（`连接授权无效或已过期`）、改密后存量票据被撤销拒绝、发起设备绑定不匹配拒绝且不消耗票据、有效票据下发 `punch`+`incoming`（`session_match=True same_owner=False`）、票据重放拒绝；同账号 connect 免密下发（`same_owner=True`）。
- ConnectionNegotiator：未带密码跨账号抛 `PasswordRequired`；错误密码抛 `InvalidCredentials`；锁定设备抛 `RateLimited`（`retry_after≈298`）；跨账号带密码端到端（authorize→connect 携带 ticket→Punch 回调 verify→打洞直连→ARQ 20KB 双向校验）**PASS**，观察到公网映射 `39.186.45.20:7547/7548`，`path=direct`。
- 同一公网 Auth 从 Linux 经代理跑 `ProtocolIT auth`：**17/17 PASS**。
- 验证后已清理 Windows 服务器临时测试目录；测试账号/设备为 `xa_host_*` / `xa_guest_*` 及 `it_*` 本次创建的测试数据。

未在公网直接验证的项（本地桩已覆盖或另行安排）：
- 公网等待真实 120 秒票据自然过期（本地桩通过“下一张票据立即过期”钩子验证了被拒→重新取票重试路径）；
- 来源限速 429 在公网的 120 次/分钟阈值（本地以独立低限速 Auth 实例验证同一客户端解析路径）；
- 真实对称型 NAT/CGNAT 与 4K 视频流下跨账号链路性能（本次仅 20KB ARQ 校验）。

## 6. 影响面与后续

- 影响面：`P2PRemote.Session` 新增公开类型/重载（`PunchException`、`ConnectionAuthorizationException`、`ConnectionAuthorizationFailure`、`DevicePasswordResult`、`AuthorizeResult`、`AuthClient.SetDevicePasswordAsync`/`AuthorizeAsync`、`PunchClient.RequestPunchAsync` ticket 重载、`ConnectionNegotiator.ConnectAsync` 密码重载）；既有调用与同账号路径保持兼容。
- UI 接线（另行任务）：被控端设置/更新密码调用 `SetDevicePasswordAsync`；控制端跨账号连接传入用户输入密码调用 `ConnectionNegotiator.ConnectAsync(..., connectionPassword, ct)`，按 `ConnectionAuthorizationException.Failure` 展示密码错误、需输入密码、429 倒计时重试、服务不可用等提示。
- 服务端无需改动；本次未改 `src/P2PRemote.App`、`design/`、`server/**/*.js`。
