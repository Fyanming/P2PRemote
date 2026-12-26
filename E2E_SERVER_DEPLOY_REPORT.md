# P2PRemote 服务端 E2E 扩展实施与部署报告（2026-12-26）

## 1. 分支与提交

- 分支：`feat/e2e-server`（基于 `origin/main` = `f285d1c`，未 force push main）
- 提交：`0df26ea feat(server): implement E2E extension for Auth and Punch`（本报告随后单独提交）
- 范围：仅服务端（`server/auth`、`server/punch`、`server/relay/watchdog`、`server/README.md`、`server/PROTOCOL.md`、`server/tests`）；未改客户端代码、未改 Relay 代码。

### 改动文件

| 文件 | 说明 |
|---|---|
| `server/auth/auth-server.js` | HTTPS/HTTP 同端口双栈（首字节分流 TLS 0x16）、自签证书加载与 SHA-256 指纹、`GET /api/meta`、`POST/GET /api/device/identity`、`/api/device/verify` 附带 `identity_pub`、硬性版本门控 426、E2E 门控 426、请求体 413、来源限速 60/分、审计 `device_identity_set`/`client_version_rejected`、`data.json` 新增 `identity_pub`/`identity_updated` |
| `server/punch/punch-server.js` | Auth 回调统一 HTTPS + 证书 DER SHA-256 固定指纹（或 CA）fail-closed；Ed25519 签名私钥加载（`P2P_PUNCH_SIGNING_KEY`/`P2P_PUNCH_SIGNING_KEY_ID`）；`register` 接收 `client_version/caps`、硬性版本门控、在线记录保留字段；`connect` 票据流程不变并在其后追加 E2E 判定（候选才查询公钥）、逐字节签名串、`punch/incoming` 追加 `e2e/peer_device_id/peer_identity/expires/sig_alg/sig_key_id/server_sig`；legacy 返回 `e2e:false` 且无身份字段；错误码 `CLIENT_VERSION_TOO_OLD`/`AUTH_UNAVAILABLE`/`E2E_SIGNING_UNAVAILABLE` |
| `server/relay/watchdog/frp-watchdog.ps1` | 新增本机/公网 HTTPS 健康检查（保留 HTTP），状态行追加 `authHttps`/`publicHttps`，重启逻辑不变 |
| `server/PROTOCOL.md` | 同步 Auth HTTPS 双栈/版本头/meta/identity/verify/426/审计/存储；Punch register/connect/E2E 字段/签名规范/错误码/兼容矩阵；Relay 密文透传说明 |
| `server/README.md` | 新增环境变量表、证书/签名密钥生成与 ACL/轮换、部署顺序与步骤、巡检、回滚与兼容矩阵、本次部署验证结果 |
| `server/tests/e2e.test.js` | Node 标准库测试（`node:test`，零第三方依赖），12 个用例 |
| `server/tests/fixtures/auth-test-cert.pem` / `auth-test-key.pem` | **仅测试用**自签证书/私钥（SAN 127.0.0.1/8.163.29.60），不得部署到生产 |

未改动：`server/relay/relay-server.js`（E2E 后仅透传密文 payload）、`server/relay/frp/conf1.example.toml`、`start-auth.bat`、`start-relay.bat`、`punch-watchdog.ps1`、`install-*-hardening.ps1`。

## 2. 自动化测试

```bash
node --test server/tests/e2e.test.js
```

结果：**12/12 通过**（`duration_ms` 约 4.3s）。

覆盖点：
- Auth：HTTPS 双栈、`/api/meta`、证书 DER SHA-256 指纹匹配/不匹配拒绝、旧 HTTP 客户端注册/登录/设备/verify 兼容；`P2P_AUTH_ALLOW_HTTP=0` 仅 HTTPS；证书缺失且禁止 HTTP 时启动失败。
- Auth identity：缺字段/算法/公钥格式 400、E2E 版本门控 426、错误凭证 401、首次/幂等 `updated:false`、轮换 `updated:true`、`GET identity` 各分支、`verify` 附带 `identity_pub`、请求体 413、来源限速 60/分 429、审计事件且不含密钥/公钥。
- Auth 硬性版本门控：`CLIENT_VERSION_TOO_OLD` 426、`/api/meta` 与内部接口（verify/ticket verify/GET identity）豁免、审计 `client_version_rejected`。
- Punch：legacy 注册/心跳/同账号 connect、跨账号票据回归（无票/错票/有效票/重放拒绝）；E2E 新↔新签名下发与独立复算验签、篡改字段验签失败、心跳保留字段、新↔旧 `e2e:false`、未登记公钥 `e2e:false`、事后登记公钥经 `GET /api/device/identity` 补查成功；`canonicalOfferString` 逐字节单元测试；签名密钥缺失 `E2E_SIGNING_UNAVAILABLE`；Auth 指纹不符 fail-closed；Auth 不可达 `AUTH_UNAVAILABLE` 且 legacy 不受影响；旧 Auth（identity 404）回滚兼容 `e2e:false`；硬性版本门控与 `e2e_min` 门控兼容矩阵。

## 3. 线上部署（2026-12-26）

部署前确认：线上 `auth-server.js`、`punch-server.js`、`relay-server.js` 哈希与仓库 `main` 一致；`P2P-AuthServer`/`P2P-PunchServer` Running；`frpmgr` PID 7832/9480 启动时间未变；`data.json` 备份 21 用户/39 设备/35 token。

### 3.1 生成的密钥与公开参数（私钥仅存服务器，未入库）

- Auth 自签证书：ECDSA P-256，SAN `IP:8.163.29.60, IP:127.0.0.1`，有效期 10 年；**证书 DER SHA-256 固定指纹**：
  `08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c`
- Punch 签名密钥：Ed25519（PKCS#8 PEM），`sig_key_id = k1`；**公钥（base64url，32 字节）**：
  `X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ`
- `e2e_min_client_version = 0.3.0`；`P2P_MIN_CLIENT_VERSION` 保持空（不强制升级）；`P2P_AUTH_ALLOW_HTTP=1`（双栈兼容旧客户端）。

### 3.2 备份与放置

| 主机 | 备份（`backup\`，ACL 仅 SYSTEM/Administrators） | 新增运行时文件 |
|---|---|---|
| 8.163.29.60 | `auth-server.js.20261226-163240.bak`、`data.json.20261226-163240.bak`、`frp-watchdog.ps1.20261226-163240.bak` | `C:\p2p-relay\certs\auth-cert.pem`、`certs\auth-key.pem`；更新 `auth-server.js`、`watchdog\frp-watchdog.ps1` |
| 47.114.87.165 | `punch-server.js.20261226-163352.bak`、`start-punch.bat.20261226-163352.bak` | `C:\p2p-punch\keys\punch-signing-key.pem`；更新 `punch-server.js`；`start-punch.bat` 注入 `set P2P_AUTH_TLS_PIN_SHA256=08a9...2c9c` |

部署顺序：先 AuthServer（仅重启 `P2P-AuthServer`）→ 验证 → 再 PunchServer（仅重启 `P2P-PunchServer`）→ 验证。未重启 `frpmgr`、未改云安全组、未改 frp 映射（10163→8080、63187→3479、22266→22）。

### 3.3 部署后真实验证结果

| 验证项 | 方式 | 结果 |
|---|---|---|
| Auth 公网 HTTPS/HTTP | `curl --cacert` / `-k` / 明文 HTTP 访问 `https://8.163.29.60:10163/api/meta` | 均 200，`cert_sha256` 与固定指纹一致 |
| Auth 旧 HTTP 客户端 | 明文 HTTP `/api/verify`（无 token）与旧客户端登录（无版本头） | 401 / 登录 200，兼容 |
| 身份公钥接口 | 真实设备 `POST/GET /api/device/identity`、`POST /api/device/verify` | 首次/幂等/轮换、426 门控、verify 附带 `identity_pub` 通过；重启 `P2P-AuthServer` 后公钥仍持久化；公网 GET identity 返回正确 |
| 审计 | 读取 `C:\p2p-relay\logs\auth-audit.log` | `device_identity_set`、`client_version_rejected` 落盘；不含设备密钥与公钥 |
| Punch 真实回调 | `register`（真实设备） | 成功，证明 Punch 以 HTTPS + 证书指纹回调 Auth；返回 `server_protocol:2/e2e_available:true/e2e_min_client_version:0.3.0` |
| Punch E2E 签名 | 新↔新 connect（真实 UDP 3478），独立脚本按 §9.2.4 重算签名串并用 `X4iV...` 验签 | `punch`/`incoming` 均 `e2e:true`、字段齐全、双签名验证通过；心跳后仍 e2e |
| 兼容矩阵 | 新↔旧 connect | `e2e:false` 且无 `peer_device_id/peer_identity/expires/sig_alg/sig_key_id/server_sig` |
| 跨账号票据 | 无票/错票/有效票 + E2E / 重放 | 错误文本与既有行为一致；有效票据下发 `same_owner:false` 且 E2E 签名验证通过；重放被拒 |
| 巡检 | `frp-watchdog.ps1 -CheckOnly`、`punch-watchdog.ps1 -CheckOnly` | 状态行含 `authHttps=True publicHttps=True`；`udp3478=True nodeProcs=1 task=Running` |
| 服务/进程 | 计划任务与进程检查 | `P2P-AuthServer`/`P2P-RelayServer`/`P2P-PunchServer` Running；`frpmgr` PID 7832/9480 启动时间未变；Relay PID 16420 未重启 |
| 数据完整性 | 对比 `data.json.20261226-163240.bak` | 原 21 用户/39 设备/35 token 全部保留，设备密钥未变；新增验证测试账号 4 个、设备 8 台待清理：`e2e_srv_45yv3z24`、`e2e_srv2_45yv3z24`、`e2e_srv_462mb6975`、`e2e_srv2_462mb6975`（设备 `243609515, 308134104, 326360929, 330497580, 417375272, 619816719, 662909892, 922742031`） |
| 重启可重复性 | 再次仅重启 `P2P-PunchServer` 后 register | 成功（`start-punch.bat` 注入的指纹随任务启动生效） |

## 4. 回滚步骤

原则：保留备份，按“**先 Punch 后 Auth**”回滚；证书/私钥与备份文件不入库。

### 4.1 回滚 PunchServer（47.114.87.165）

```powershell
$root = 'C:\p2p-punch'
Copy-Item "$root\backup\punch-server.js.20261226-163352.bak" "$root\punch-server.js" -Force
Copy-Item "$root\backup\start-punch.bat.20261226-163352.bak" "$root\start-punch.bat" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*punch-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-PunchServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\punch-watchdog.ps1" -CheckOnly
```

### 4.2 回滚 AuthServer（8.163.29.60）

```powershell
$root = 'C:\p2p-relay'
Copy-Item "$root\backup\auth-server.js.20261226-163240.bak" "$root\auth-server.js" -Force
Copy-Item "$root\backup\frp-watchdog.ps1.20261226-163240.bak" "$root\watchdog\frp-watchdog.ps1" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*auth-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-AuthServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\frp-watchdog.ps1" -CheckOnly
```

### 4.3 回滚影响与数据兼容

- 回滚 Punch 后：新客户端收不到 E2E 签名身份（按 legacy 处理）→ 新↔新被新端 fail-closed 拒绝；旧↔旧正常；回滚窗口内新客户端不可用需提前知会。
- 回滚 Auth 但保留新 Punch：`/api/device/identity` 404 → Punch 视为 `identity_pub=null` → `e2e=false` → 新端 fail-closed，旧端正常；普通远控票据流程不受影响。
- `data.json` 新增 `identity_pub`/`identity_updated`，旧 Auth 忽略未知字段，回滚无需改数据；重新升级后客户端幂等重登记即可。
- 证书/签名密钥：保留旧证书与私钥备份；证书轮换由客户端双指纹平滑过渡；私钥泄露需立即轮换并更新客户端指纹/公钥表。
- `certs/`、`keys/`、`backup/` 保持 ACL 仅 SYSTEM/Administrators；不要通过重启 `frpmgr` 或改云安全组处理业务回滚。

## 5. 缺陷修复轮次（DEF-11 / DEF-22 / DEF-23，2026-12-26）

- 分支：`feat/e2e-server`
- 提交：`665f5aa fix(server): address DEF-11/DEF-22/DEF-23 availability and identity cache issues`
- 本地测试：`node --test server/tests/e2e.test.js` → **18/18 通过**（原 12 项 + 新增 6 项缺陷回归；新增测试在修复前可复现 6 项失败）

### 5.1 逐项状态

| 缺陷 | 归属/项 | 状态 | 说明 |
|---|---|---|---|
| DEF-11 | Punch 身份公钥缓存陈旧 | **已修复并上线** | 候选 E2E 连接每次 `connect` 都并行调用 Auth `GET /api/device/identity` 取双方最新公钥（不信任 `verifyCache` 旧公钥），轮换后立即生效；connect 日志记录 `idfp` 指纹；测试覆盖“轮换后不重注册/不心跳立即 connect”与“重注册后仍取新公钥” |
| DEF-22 | Auth slowloris/连接耗尽 | **已修复并上线** | 首字节超时 3s、请求头超时 10s、请求体/请求超时 15s、最大并发连接 1024（均可配）；手工双栈分流下用独立扫描定时器执行 HTTP/HTTPS 读超时；测试覆盖空闲/半截请求头/半截请求体/HTTPS 半截请求头/连接上限；线上实测空闲连接 3009ms 关闭 |
| DEF-22 | Punch register 无速率限制 | **已修复并上线** | 按来源 IP（默认 120/分）与设备（默认 30/分）限速，超限返回 `请求过于频繁，请稍后再试` 且不回调 Auth；测试覆盖 IP/设备两种限速 |
| DEF-22 | Punch verifyCache 无清理 | **已修复并上线** | TTL 默认 300s、容量默认 4096，命中检查 TTL，写入淘汰最旧项，每 10s 清理；测试用 mock Auth 校验调用次数验证 TTL 与容量淘汰 |
| DEF-22 | Auth 回调无并发上限 | **已修复并上线** | 全局并发上限默认 64，超限 fail-closed 返回不可用；测试用延迟 mock Auth 验证第 2 个并发请求失败、首个完成后槽位释放 |
| DEF-22 | heartbeat/connect 凭证校验与来源覆盖 | **已实现并测试；2026-12-26 17:36 已按用户批准在线上启用 `P2P_PUNCH_BIND_SOURCE=1`（见第 6 节）** | 新增 `P2P_PUNCH_BIND_SOURCE=1`：异源 `heartbeat` 不更新端点并返回 `need_register:true`（现有客户端会自动带 `device_secret` 重注册）；异源 `connect` 返回 `code:"SOURCE_MISMATCH"` + 既有错误文本；`heartbeat/connect` 可选 `device_secret`，校验通过后允许异源更新端点。默认 `0` 保持既有行为；测试覆盖默认兼容旧客户端与开启后拒绝来源覆盖。影响：开启后旧客户端在 NAT 端口变化窗口内可能一次 connect 失败，需等待自动重注册/重试 |
| DEF-23 | 服务端部分 | **已修复/已说明** | ① `P2P_RELAY_PUBLIC_HOST` 非 IP 启动打印告警（测试覆盖）；② 文档明确版本门控（版本头/426）仅为兼容性门控、非安全边界，`P2P_AUTH_ALLOW_HTTP=1` 仅兼容期保留及关闭条件；③ offer `expires` 由服务端固定 `now+120000`（已有测试校验 110~130s 窗口），重放/未来过期上限校验属客户端；其余 DEF-23 项（X25519、PPE1、调试明文链路、allowedDeviceIds、AdminMode、协议校验、状态语义）均为客户端项，服务端无需改动 |

### 5.2 本轮部署与验证（2026-12-26）

| 项 | 内容 | 结果 |
|---|---|---|
| 备份 | Auth `backup\auth-server.js.20261226-173013.bak`；Punch `backup\punch-server.js.20261226-173106.bak` | 已备份 |
| Auth 部署 | 上传 `auth-server.js.new`、语法检查、切换、仅重启 `P2P-AuthServer`（PID 4240） | 成功 |
| Punch 部署 | 上传 `punch-server.js.new`、语法检查、切换、仅重启 `P2P-PunchServer`（PID 6600）；`start-punch.bat` 未改动（仅含证书指纹，无 `P2P_PUNCH_BIND_SOURCE`，来源绑定保持关闭） | 成功 |
| 公网回归 | `https://8.163.29.60:10163/api/meta`（`-k` 核对 `cert_sha256`）与 HTTP `/api/meta` 均 200；旧 HTTP/HTTPS `/api/verify` 均 401 | 通过 |
| Auth 抗 slowloris | 线上本机空闲 TCP 连接 3009ms 自动关闭；`frp-watchdog -CheckOnly`：`auth8080=True authHttps=True publicHttps=True` | 通过 |
| Punch 真实 E2E | 线上真实 UDP 3478：legacy register、new register、新↔新签名验签、新↔旧 `e2e:false` | 通过 |
| DEF-11 线上验证 | 对测试设备 `243609515` 轮换身份公钥后不重注册/不心跳立即 connect，`peer_identity` 立即为新公钥且签名验签通过；心跳后仍为新公钥 | 通过 |
| 巡检/进程 | `punch-watchdog -CheckOnly`：`udp3478=True nodeProcs=1 task=Running`；`frpmgr` PID 7832/9480 未变；Relay PID 16420 未重启；三个 Node 任务均 Running | 通过 |

### 5.3 本轮回滚步骤

```powershell
# 1) 先回滚 PunchServer（47.114.87.165）
$root = 'C:\p2p-punch'
Copy-Item "$root\backup\punch-server.js.20261226-173106.bak" "$root\punch-server.js" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*punch-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-PunchServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\punch-watchdog.ps1" -CheckOnly

# 2) 再回滚 AuthServer（8.163.29.60）
$root = 'C:\p2p-relay'
Copy-Item "$root\backup\auth-server.js.20261226-173013.bak" "$root\auth-server.js" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*auth-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-AuthServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\frp-watchdog.ps1" -CheckOnly
```

- 本轮无 `data.json` 结构变更；仅测试设备 `243609515` 的 `identity_pub` 被轮换（测试账号，无需回滚）。
- 来源绑定代码默认关闭，线上未设置 `P2P_PUNCH_BIND_SOURCE`；回滚后行为与修复前一致（DEF-11/部分 DEF-22 防护随旧代码回退）。

## 6. 启用 P2P_PUNCH_BIND_SOURCE=1（2026-12-26 17:36）

### 6.1 配置变更（仅 Punch 主机 47.114.87.165，配置层）

- 备份：`C:\p2p-punch\backup\start-punch.bat.20261226-173551.bak`（启用前版本）
- 当前 `C:\p2p-punch\start-punch.bat`：
  ```bat
  @echo off
  set P2P_AUTH_TLS_PIN_SHA256=08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c
  set P2P_PUNCH_BIND_SOURCE=1
  "C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js >> C:\p2p-punch\logs\punch.log 2>&1
  ```
- 仅重启 `P2P-PunchServer`（旧 PID 6600 → 新 PID 5084，启动 17:36:29）；未改 `punch-server.js`、`data.json`、Auth、Relay、frpmgr、云安全组与 frp 映射。新增 `logs\punch.log` 仅用于观察（无自动轮转）。
- 启动验证：`P2P-PunchServer` Running；`punch-watchdog.ps1 -CheckOnly` → `udp3478=True nodeProcs=1 task=Running`；`logs\punch.log` 出现 `[PunchServer] listening on 0.0.0.0:3478/udp`。

### 6.2 验证命令与结果

验证使用临时 Node 标准库脚本在 `8.163.29.60` 上执行（读取 `data.json` 中 `e2e_srv_*` 测试设备，仅连接 Punch UDP 3478 与本地 Auth 8080，不打印密钥；执行后已删除）。核心命令形态：

```powershell
# 查看/备份/切换配置并重启
Get-Content C:\p2p-punch\start-punch.bat
Copy-Item C:\p2p-punch\start-punch.bat C:\p2p-punch\backup\start-punch.bat.20261226-173551.bak
# 写入新 bat 后：
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*punch-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2; Start-ScheduledTask -TaskName 'P2P-PunchServer'; Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-punch\watchdog\punch-watchdog.ps1 -CheckOnly
```

```powershell
# Punch 日志统计（按观察基线行号截取）
$all = @(Get-Content C:\p2p-punch\logs\punch.log); $base = 31
$obs = $all[$base..($all.Count-1)]
@($obs | Where-Object { $_ -match '\[Punch\] connect session=' }).Count
@($obs | Where-Object { $_ -match 'connect rejected \(source mismatch\)' }).Count
@($obs | Where-Object { $_ -match 'heartbeat source mismatch rejected' }).Count
```

验证结果：

| 验证项 | 结果 |
|---|---|
| 异源 heartbeat（无/错 `device_secret`） | `heartbeat_ack.need_register:true`；端点未更新（后续 incoming 仍到原注册端口） |
| 异源 connect（无凭证） | `{"type":"error","code":"SOURCE_MISMATCH","error":"本机未注册或已离线，请先 register"}`；目标未收到 incoming |
| 异源 heartbeat 携带正确 `device_secret` | 允许并更新端点（`need_register` 不出现） |
| 异源 connect 携带正确 `device_secret` | 允许并更新端点，`punch`/`incoming` 正常送达 |
| 正常注册/心跳/连接 | legacy 与新↔新 E2E（签名验签）均正常 |
| 旧客户端 NAT 端口变化模拟 | 新源端口首次 connect 得 `SOURCE_MISMATCH` → 心跳得 `need_register:true` → 自动重新 `register` → 重试 connect 成功；心跳优先路径亦成功 |
| 验证套件客户端侧统计 | `sourceMismatch=2 needRegister=4 connectOk=8 registerFail=0`（均符合预期） |

### 6.3 15 分钟观察日志统计

- 观察窗口：2026-12-26 17:38:41 ～ 17:54:11（905s，90 tick），由临时脚本在 `8.163.29.60` 持续产生正常心跳/连接/E2E 连接/模拟 NAT 端口变化/异源心跳样本（脚本已删除）。
- 客户端侧汇总：`hbOk=271 hbFail=0 connectOk=37 connectFail=0 e2eOk=15 e2eFail=0 peerAuthFail=0 registerOk=7 registerFail=0 sourceMismatchExpected=7 needRegisterExpected=12 timeout=0 unexpected=0`
- Punch `logs\punch.log` 统计（基线 31 行 @17:38:41 → 120 行 @17:54:22，观察段 89 行）：

| 指标 | 次数 | 说明 |
|---|---:|---|
| `connect session=` 成功 | 52 | 30 次正常 A→C + 15 次 E2E A→B + 7 次 NAT 恢复重试 |
| `connect rejected (source mismatch)` | 7 | 全部为模拟旧客户端 NAT 变化后的首次 connect（预期） |
| `heartbeat source mismatch rejected` | 12 | 7 次 NAT 变化心跳 + 5 次异源心跳（均返回 need_register，预期） |
| `connect denied` | 0 | 无票据/授权类失败 |
| `connect rate limited` | 0 | 未触发限速 |
| `register rejected/rate limited` | 0 | 未触发版本/限速拒绝 |
| handler/socket error | 0 | 无内部错误 |
| `offline (timeout)` | 3 | 观察结束后测试设备停止心跳导致的正常离线 |
| `online devices:` | 15 | 每分钟在线状态日志 |
| 连接日志中出现的设备 | 3 台测试设备 | 无真实客户端异常样本 |

- 同期 `punch-watchdog -CheckOnly` 均为 `udp3478=True nodeProcs=1 task=Running`；`frpmgr` PID 7832/9480 未变，Auth/Relay 未重启；`frp-watchdog -CheckOnly` 正常。

### 6.4 立即关闭/回滚步骤

```powershell
# 方式 A：仅关闭开关（保留日志重定向）
$bat = 'C:\p2p-punch\start-punch.bat'
(Get-Content $bat) -replace 'set P2P_PUNCH_BIND_SOURCE=1', 'set P2P_PUNCH_BIND_SOURCE=0' | Set-Content $bat -Encoding ASCII
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*punch-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-PunchServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File 'C:\p2p-punch\watchdog\punch-watchdog.ps1' -CheckOnly

# 方式 B：恢复启用前备份（同时移除来源绑定与日志重定向）
Copy-Item 'C:\p2p-punch\backup\start-punch.bat.20261226-173551.bak' 'C:\p2p-punch\start-punch.bat' -Force
# 然后重复上面的杀进程 + Start-ScheduledTask + watchdog 验证
```

关闭后验证：`udp3478=True nodeProcs=1 task=Running`；正常 register/heartbeat/connect 可用；异源 heartbeat 恢复旧行为（更新端点），`SOURCE_MISMATCH` 不再出现。未改代码与数据，无需回滚 `punch-server.js`。

### 6.5 剩余风险

- 旧客户端 NAT 端口变化后若立即 connect，首次会收到 `SOURCE_MISMATCH`（错误文本为通用的“本机未注册或已离线，请先 register”），需等下一次 10 秒心跳自动重注册或用户重试；观察中 7 次模拟均恢复成功。
- 当前客户端未在 `heartbeat/connect` 携带可选 `device_secret`，异源更新只能走 `need_register → register` 路径；后续客户端可增加可选凭证以立即更新。
- `logs\punch.log` 无内置轮转/时间戳，观察统计基于行号基线；需按需归档清理，长期建议改代码加入轮转与时间戳。
- `register` 成功/普通凭证失败未逐条记日志（仅限速/版本拒绝有日志）；`PEER_AUTH_FAILED` 属客户端侧错误，服务端日志不可统计（本次通过独立验签统计为 0）；真实客户端仍建议观察客户端日志。
- 观察窗口内仅测试设备流量（同一公网出口不同端口模拟 NAT 变化），无真实多 NAT 用户样本；若后续真实用户 NAT 重绑定频繁，应关注 `SOURCE_MISMATCH`/`need_register` 日志量并按 6.4 立即关闭。

## 7. Auth 18:31–18:34 无响应排查与异步化修复（2026-12-26）

### 7.1 现象与证据

- 现象：Auth 在 18:31–18:34（CST）本机与公网同时无响应约 2–3 分钟后自恢复；未重启、未改配置。
- 进程/任务：Auth PID 4240 自 17:30:26 未变（无崩溃/重启）；18:45 部署修复前仍为 4240；`P2P-AuthServer`/`P2P-RelayServer` Running；`frpmgr` PID 7832/9480 未变。
- 巡检日志 `frp-watchdog.log`：`18:31:05` 全 True → 下一行 `18:34:18` 全 True（3m13s 无记录，18:33 巡检被延迟/拖慢）→ `18:35:05` 恢复；无重启动作。
- 业务日志：`auth-audit.log` 在 UTC 10:14 后至 10:34:22 无审计事件；`data.json` 仅见用户 `live_host_3061d5ff` 于 UTC 10:33:54（18:33:54）创建且无 token/设备（疑似测试中断）；无请求洪峰、无 scrypt 风暴证据。
- 主机负载证据（8.163.29.60 同时为桌面/GPU 验证机，常驻 WorkBuddy/Trae CN/msedgewebview2/GameViewerServer/MsMpEng 等）：
  - `C:\Users\root\AppData\Local\Temp\Microsoft.NET.Workload_*.log` 显示 4 个 `dotnet build P2PRemote.sln -c Release` 并发/重叠：
    - 18:32:01–18:33:11（PID 7924，PPID 19232）
    - 18:32:21–18:33:52（PID 5804，PPID 3464）
    - 18:33:26–18:33:54（PID 5816，PPID 16964）
    - 18:33:59–18:34:17（PID 17056，PPID 16900）
  - 同期 `p2p-selftest-*` 临时目录 18:34:13–18:34:38；`C:\tmp\p2p-host-build`、`C:\tmp\p2p-host-test` 测试产物 18:34:31–18:34:41；对照 18:22:48 单次构建耗时 32s，18:40:15 构建耗时 51s。
- 代码侧复现：
  - 主机 `crypto.scryptSync` 单次平均 **100.2ms**（沙箱 38.2ms）；`JSON.stringify/parse` 28KB 约 0.48ms。
  - 本地 Auth 实例 30 个并发错误密码登录（每次触发 scrypt）使 `/api/meta` 延迟 **1090ms**（修复前测试失败）；修复后同一测试延迟 **19ms**。
  - `saveDb` 原为 `writeFileSync`+`renameSync`、审计为 `appendFileSync`，磁盘竞争时同样阻塞事件循环。

### 7.2 根因结论

1. **本次事件主因（系统/运维层）**：Auth/Relay 与构建/测试/桌面工作负载共用同一 Windows 主机；18:32–18:34 多个 `dotnet build` 与测试并发造成 CPU/磁盘/内存争用，Node 事件循环与巡检任务同时被严重饿死/延迟（时间窗口与无响应区间完全重叠；Auth 未重启；无请求洪峰/无 scrypt 风暴证据）。
2. **代码层真实隐患（放大器风险，已复现）**：Auth 同步 `scryptSync`、同步 `saveDb`、同步审计追加会阻塞单线程事件循环；一旦出现并发登录/注册/授权突发或磁盘抖动，所有接口（含 `/api/meta` 与 Punch 回调）会被一起卡住。本次已修复该隐患，但不能阻止主机级资源饥饿。

### 7.3 修复与部署（低风险项，已上线）

- 提交：`99564eb fix(auth): use async scrypt, saveDb and audit to avoid event-loop blocking`
- 内容：
  - `scryptHash` 改为 `crypto.scrypt` 异步（libuv 线程池；默认参数与 `scryptSync` 一致，**哈希兼容**）。
  - `saveDb` 改为异步串行队列 + `fs.promises.writeFile/rename` 原子写；每次调用快照按序落盘，路由 `await` 保证响应前落盘。
  - `audit` 改为异步串行队列（`fs.promises.mkdir/appendFile`，保持失败静默容错）；调用方 `await` 保证顺序与测试确定性。
  - 协议/响应格式/哈希/限速与失败锁定逻辑均未变；对现有客户端无协议影响。
- 备份与重启：`C:\p2p-relay\backup\auth-server.js.20261226-184519.bak`；仅重启 `P2P-AuthServer`（旧 PID 4240 → 新 PID 15144，18:45:29）；未重启 Relay/frpmgr。
- 本地测试：`node --test server/tests/e2e.test.js` → **20/20 通过**（新增并发 scrypt 非阻塞测试与并发注册持久化测试）。
- 线上验证：
  - 公网 HTTPS（`-k`）/HTTP `/api/meta` 200；旧 HTTP/HTTPS `/api/verify` 401。
  - 既有账号（哈希由旧 `scryptSync` 生成）登录 200、token `/api/verify` 200（`e2e_srv_45yv3z24`）。
  - 10 个并发错误密码登录期间 `/api/meta` 延迟 **15ms**（修复前同类场景本地 1090ms）。
  - `data.json` 可解析：44 用户/78 设备/66 token；`frp-watchdog -CheckOnly`：`authHttps=True publicHttps=True`。
- 回滚：恢复 `backup\auth-server.js.20261226-184519.bak` → 杀 `*auth-server.js*` 进程 → `Start-ScheduledTask P2P-AuthServer` → `frp-watchdog.ps1 -CheckOnly`。无数据格式变更。

### 7.4 高风险/运维建议（未直接上线，待拍板）

- **主机隔离**：禁止在 8.163.29.60（Auth/Relay 主机）上运行 `dotnet build/test`、GPU/桌面压测等重负载；长期建议将 Auth/Relay 迁至专用主机/独立 VM（涉及迁移评审与客户端端点不变，需另行安排）。
- 可选：提高 Auth 进程优先级/设置 CPU 亲和性，或限制构建任务资源（需评估对桌面/GPU 验证机影响）。
- 登录/注册尚无请求限速（authorize 120/分、identity 60/分已有）；frp 后来源均为 `127.0.0.1`，按来源限流会成为全局限流，需结合 `P2P_TRUST_PROXY` 或按用户名维度设计，本次未上线。

### 7.5 剩余风险

- 主机共置仍是最主要风险；代码异步化不能阻止主机级 CPU/磁盘饥饿。
- 异步 scrypt 仍占用 libuv 线程池与 CPU，恶意大量登录可拖慢认证（但不再阻塞事件循环）。
- 审计异步队列在进程崩溃/磁盘故障时可能丢失尾部记录（沿用原静默容错语义）；`saveDb` 串行写盘在磁盘极慢时会使写请求等待，但事件循环保持可响应。
- Punch 日志无轮转/时间戳（见 6.5）。

### 7.6 `P2P_PUNCH_BIND_SOURCE=1` 日志复核（18:43–18:46）

- `logs\punch.log` 自观察基线 120 行至 187 行（67 行）：`CONNECT_OK=7`、`CONNECT_SOURCE_MISMATCH=0`、`HEARTBEAT_SOURCE_MISMATCH=0`、`CONNECT_DENIED=3`（均为跨账号测试的 `ticket required`/`ticket invalid`，属预期）、`CONNECT_RATE_LIMITED=0`、`REGISTER_REJECTED_OR_LIMITED=0`、`ERROR_LINES=0`；无来源绑定相关异常。

## 8. 发布缺口补齐（2026-12-26 20:00）

### 8.1 Host 共置：架构结论与低风险修复

**结论**：`8.163.29.60` 仅 4 逻辑核 / 8 GiB 内存（可用约 1.7 GiB）/ 15.5 GiB 磁盘余量，同时承担 Auth/Relay、桌面/GPU 验证、其他代理 `dotnet build/test` 以及 12-16 遗留的旧 relay-auth-server/WorkBuddy 等常驻进程，**不适合作为生产 Auth/Relay 主机**；18:31–18:34 事件即多个并发构建造成资源争用。`47.114.87.165` 仅 2 vCPU / 2 GiB 内存（可用约 0.36 GiB），也不具备承接迁移的余量。

**已部署低风险修复（不改业务协议、不新增资源、不影响日常桌面使用）**：
- `start-auth.bat` → `start "" /b /high /wait "C:\Program Files\nodejs\node.exe" C:\p2p-relay\auth-server.js`
- `start-relay.bat` → 同上高优先级并追加 `>> C:\p2p-relay\logs\relay.log 2>&1`
- 实测：Auth PID `19260`、Relay PID `16868` 均为 `PriorityClass=High`，计划任务 Running；watchdog 杀进程后 cmd 包装正常退出并可被 `Start-ScheduledTask` 拉起；`frp-watchdog -CheckOnly` 全 True。
- 备份：`backup\start-auth.bat.20261226-200104.bak`、`backup\start-relay.bat.20261226-195924.bak`。
- 未启用 CPU 亲和：会把 Node/scrypt/转发线程限制在少量核心，可能降低吞吐且影响需评估；当前用高优先级 + 异步化 + Relay 缓冲调优缓解。

**未上线（涉及新资源/迁移，需方案与审批）**：
- 将 Auth/Relay 迁至专用主机/独立 VM（或至少将构建/GPU 负载迁出 `8.163.29.60`）；建议禁止在 Auth/Relay 主机运行 `dotnet build/test` 与压测。
- 迁移方案要点：保持客户端公网端点不变（新公网 IP/端口或 DNS 切换）；迁移 `data.json`、`certs/`、`keys/`、frp 映射与计划任务；双机并行验证（Auth HTTPS 指纹/旧 HTTP 兼容/Punch 回调/Relay 强制中继）；回滚为恢复旧机数据/配置并把入口切回 `8.163.29.60`。

### 8.2 测试数据清理（20:01）

- 备份：`backup\data.json.20261226-200104.bak`（30,419 字节）、`backup\start-auth.bat.20261226-200104.bak`、清单 `backup\cleanup-manifest-20261226-200104.txt`。
- Dry-run：清理前 46 用户/82 设备/70 token/0 票据；**删除 44 用户/79 设备/58 token**（`prod_t*`、`pu*`、`xa_*`、`it_*`、`live_host_*`、`live_guest_*`、`host_agent_*`、`cross_agent_*`、`e2e_*`、`chainreal_*`、`r2_*`、`diagverify_*`）；**保留 2 用户/3 设备/12 token**：`acct2`、`clitest`（12-21 早期账号；`clitest` 被 `test-login.cmd` 引用）。
- 执行：避开 watchdog 窗口短暂停 Auth → 原子替换 `data.json` → 高优先级启动 Auth（PID 19260）。
- 清理后验证：`data.json` 2 用户/3 设备/12 token/0 票据；`clitest` 登录 200、`GET /api/device` 2 台、`POST /api/device/verify` 200；版本门控 426 触发审计 `client_version_rejected`；随后验证登录新增 1 token（共 13）；HTTP `/api/meta` 200；watchdog 全 True。
- 回滚：停止 Auth → 恢复 `data.json.20261226-200104.bak` 与 `start-auth.bat.20261226-200104.bak` → `Start-ScheduledTask P2P-AuthServer` → 验证。

### 8.3 公网强制中继复测：Relay / MTU / 带宽证据

**Relay 资源与日志**：
- Relay PID `16868`，内存约 24.8 MiB，CPU 累计约 4.19s；`logs\relay.log` 已启用，含 `listening ... recvBuf=4194304 sendBuf=1048576`、`register side=a/b ready=...`、`session ... timeout, removed`。
- 低风险修复：`relay-server.js` 绑定后设置 UDP socket 收发缓冲 4 MiB/1 MiB（环境变量 `P2P_RELAY_RECV_BUFFER_BYTES`/`P2P_RELAY_SEND_BUFFER_BYTES` 可覆盖）；备份 `backup\relay-server.js.20261226-200242.bak`。

**本地 Relay 合成测试（客户端同规格 4 MiB/1 MiB 缓冲，127.0.0.1:3479）**：

| 场景 | 调优前（Relay 默认 64 KiB 缓冲） | 调优后（4 MiB/1 MiB） |
|---|---|---|
| 载荷 1176~60000 字节 ×10 | 全 10/10 | 全 10/10 |
| 突发 50/100/200/400/800 包（1176B） | 0% / 21% / 39% / 57.8% / 63.6% 丢包 | **全部 0% 丢包** |
| 持续 5/10/20/40 Mbps（3s） | 5~20 Mbps 0%，40 Mbps 0.04~0.89% | **全部 0% 丢包**，RTT p95 4~5ms |

**MTU/帧上限**：
- Relay 主机 WLAN MTU 1500；`47.114.87.165 → 8.163.29.60` 的 1472 字节 DF ping 通过（路径 MTU 1500）。
- frp UDP 代理单包上限约 1500 字节；Relay 数据帧头 `1+2+32=35` 字节 → 单帧最大 payload **1465 字节**（实测 >1465 被截断到 1465）。
- 客户端 ARQ 包上限 `MaxPacketSize=1200`（Relay 帧 1235 字节）< 1500 → **MTU/截断不是 2560×1600 首帧超时原因**。

**公网 Relay（frp UDP 隧道）瓶颈实测（47.114.87.165 → 8.163.29.60:63187，客户端同规格缓冲）**：

| 发送速率 | 丢包（首次/调优后） | 有效接收吞吐 | RTT p50/p95 |
|---|---:|---:|---:|
| 0.1 Mbps | 12.1% / 15.2% | ~11 KB/s | 68/71~183ms |
| 0.25 Mbps | 12.3% / 16.0% | ~26~27 KB/s | 67~68/72~74ms |
| 0.5 Mbps | 13.2% / 10.7% | ~53~54 KB/s | 67~68/98~123ms |
| 1 Mbps | 47.2% / 46.2% | ~64~65 KB/s | 68~74/176~218ms |
| 2 Mbps | 77.2% / 77.0% | ~56 KB/s | 69~75/224~249ms |
| 3 Mbps | 89.4% / 83.8% | ~39~59 KB/s | 94~134/240~949ms |
| 5 Mbps（仅首次） | 85.1% | ~90 KB/s | 116/308ms |
| 40 Mbps（仅首次） | 98.5% | ~74 KB/s | 137/348ms |

- 从 Relay 主机自身发往公网 `8.163.29.60:63187` 同样在 >0.5 Mbps 后丢包急剧上升（1 Mbps 43.7%、3 Mbps 74.9%），而本机直连 Relay 40 Mbps 0% 丢包 → 瓶颈在 **frp UDP 公网隧道**（frpc 日志显示单一 work connection，无报错）。
- 真实 `ProtocolIT host/guest --relay-only` 20KB ARQ 复测：`HOST_RESULT PASS path=relay`、`GUEST_RESULT PASS path=relay`，耗时约 5s；`relay.log` 记录 `session=ff6b99df... side=a/b ready=2`。

**结论**：2560×1600@60 视频全链路约 39 Mbps（≈4.9 MB/s），而当前公网 Relay 经 frp UDP 隧道有效吞吐仅约 0.5 Mbps 且 >1 Mbps 丢包 46~98%，关键帧分片必然大量丢失/重传，导致首帧超时；Relay 进程与 MTU 均非瓶颈。建议：强制中继视频不要走 frp UDP 隧道，改为独立公网 IP/UDP 直连 Relay 或更换高吞吐隧道；短期客户端可降低中继码率/分辨率（客户端策略，本次未改客户端）。

### 8.4 本轮回滚与剩余风险

- 回滚顺序：Auth/Relay 配置与数据备份均在 `C:\p2p-relay\backup\`（`start-auth.bat.20261226-200104.bak`、`start-relay.bat.20261226-195924.bak`、`relay-server.js.20261226-200242.bak`、`data.json.20261226-200104.bak`）；恢复后按对应任务重启并 `frp-watchdog.ps1 -CheckOnly`。
- 剩余风险：主机共置仍存在（高优先级仅缓解，不能消除磁盘/内存争用）；frp UDP 隧道带宽/丢包是强制中继视频的硬瓶颈，需改网络/隧道或客户端策略；`relay.log` 无轮转/时间戳；`relay.log` 启动时有一行 cmd 输出“系统找不到指定的路径。”不影响运行（待后续清理启动脚本）；`clitest`/`acct2` 为保守保留的早期账号，若确认非生产可再清理。
