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
