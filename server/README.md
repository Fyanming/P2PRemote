# P2PRemote 服务端部署与运维说明

服务端为纯 Node.js 标准库实现、零第三方依赖。两台 Windows 服务器分工：

- **8.163.29.60（中继服务器）**：AuthServer（注册/登录/设备/跨账号密码授权/设备身份公钥；HTTPS/HTTP 双栈）+ RelayServer（UDP 中继兜底，透传客户端密文）
- **47.114.87.165（打洞服务器）**：PunchServer（UDP 打洞协调；E2E 身份签名下发）

协议细节见 [PROTOCOL.md](PROTOCOL.md)。仓库中不包含任何密码、令牌、私钥或真实 frp 配置。

## 1. 目录结构

```text
server/
├── README.md                         本文件：部署、计划任务、frp 映射、巡检、回滚
├── PROTOCOL.md                       服务端协议（Auth HTTP / Punch UDP / Relay UDP）
├── auth/
│   ├── auth-server.js                AuthServer 源码（HTTPS/HTTP 双栈、设备身份公钥、版本门控、审计）
│   └── start-auth.bat                计划任务 P2P-AuthServer 启动脚本
├── relay/
│   ├── relay-server.js               RelayServer 源码（E2E 后无代码改动）
│   ├── start-relay.bat               计划任务 P2P-RelayServer 启动脚本
│   ├── frp/
│   │   └── conf1.example.toml        frp 客户端配置示例（令牌/隧道名均为占位符）
│   └── watchdog/
│       ├── frp-watchdog.ps1          中继主机巡检与自愈（Auth HTTP/HTTPS/Relay/frp 隧道）
│       └── install-relay-hardening.ps1  计划任务加固 + 安装巡检任务（幂等）
├── punch/
│   ├── punch-server.js               PunchServer 源码（HTTPS 回调、Ed25519 签名、E2E 判定/兼容）
│   ├── start-punch.bat               计划任务 P2P-PunchServer 启动脚本
│   └── watchdog/
│       ├── punch-watchdog.ps1        打洞主机巡检与自愈（UDP 3478）
│       └── install-punch-hardening.ps1  计划任务加固 + 安装巡检任务（幂等）
└── tests/
    ├── e2e.test.js                   Node 标准库测试（identity/HTTPS 指纹/版本门控/签名/兼容矩阵）
    └── fixtures/                     仅测试用自签证书与私钥（auth-test-cert.pem / auth-test-key.pem）
```

两台服务器上的运行时文件、数据与真实配置**不随仓库分发**：

| 主机 | 服务器目录 | 运行时文件（不入库） |
|---|---|---|
| 8.163.29.60 | `C:\p2p-relay\` | `data.json`（账号/设备/密码哈希/票据摘要/设备身份公钥）、`certs\auth-cert.pem`、`certs\auth-key.pem`、`conf1.toml`（真实 frp 配置，含令牌）、`logs\`、`backup\` |
| 47.114.87.165 | `C:\p2p-punch\` | `keys\punch-signing-key.pem`（Ed25519 签名私钥）、`start-punch.bat` 中的 `P2P_AUTH_TLS_PIN_SHA256` 注入、`logs\`、`backup\` |

## 2. 端口、映射与防火墙

| 服务 | 主机 | 对外 | 监听（内网） | 说明 |
|---|---|---|---|---|
| AuthServer | 8.163.29.60 | TCP 10163 | 0.0.0.0:8080 | HTTPS/HTTP 双栈 JSON API；经 frp TCP 10163 → 127.0.0.1:8080（映射不变） |
| RelayServer | 8.163.29.60 | UDP 63187 | 0.0.0.0:3479 | 中继兜底；经 frp UDP 63187 → 127.0.0.1:3479 |
| SSH（中继） | 8.163.29.60 | TCP 22266 | 127.0.0.1:22 | 经 frp TCP 映射 |
| PunchServer | 47.114.87.165 | UDP 3478 | 0.0.0.0:3478 | 直连，无 frp |
| SSH（打洞） | 47.114.87.165 | TCP 22 | 22 | 直连 |

- Windows 防火墙入站规则：中继主机 `P2P-Auth`、`P2P-Relay`；打洞主机 `P2P-Punch`（均 Allow + Enabled）。
- 云安全组已放行上述端口，**变更前不要改动云安全组**。
- frp 服务名：`frpmgr_6e73acdbedc1054aaf63e94897ec04ac`（FRP Manager 服务，进程 `frpmgr.exe`）。
- frp 客户端配置位于中继服务器 `C:\p2p-relay\conf1.toml`（仓库仅提供脱敏示例 `relay/frp/conf1.example.toml`）。映射关系：SSH 22266→22、Auth 10163→8080、Relay 63187→3479；frps 为 `8.163.29.60:1210`。
- 注意：经 frp 到达 AuthServer 的连接源地址均为 `127.0.0.1`，因此 AuthServer 的来源限速默认按该地址全局计数（详见 PROTOCOL.md 2.2）。

## 3. 服务端配置（环境变量）

未设置时使用下列默认值；`start-*.bat` 未注入环境变量，即使用默认值。如需调整，可在计划任务动作或包装脚本中设置环境变量后重启对应任务。

### AuthServer

| 变量 | 默认值 | 说明 |
|---|---|---|
| `P2P_AUTH_PORT` | `8080` | 监听端口 |
| `P2P_AUTH_DATA` | `<脚本目录>\data.json` | 数据文件 |
| `P2P_AUTH_AUDIT` | `<脚本目录>\logs\auth-audit.log` | 审计日志（JSON Lines） |
| `P2P_TRUST_PROXY` | `0` | `1` 时按 `X-Forwarded-For` 首项识别来源；仅在可信代理后开启 |
| `P2P_TICKET_TTL_MS` | `120000` | 授权票据有效期（毫秒） |
| `P2P_PASSWORD_MAX_FAILURES` | `5` | 单设备失败次数阈值 |
| `P2P_PASSWORD_FAILURE_WINDOW_MS` | `600000` | 失败计数窗口（10 分钟） |
| `P2P_PASSWORD_LOCK_MS` | `300000` | 锁定时长（5 分钟） |
| `P2P_AUTHORIZE_RATE_MAX` | `120` | 每来源每分钟 `POST /api/device/authorize` 上限 |
| `P2P_IDENTITY_RATE_MAX` | `60` | 每来源每分钟 `POST /api/device/identity` 上限 |
| `P2P_AUTH_TLS_CERT` | `<脚本目录>\certs\auth-cert.pem` | 服务器证书 PEM（自签，SAN 含 IP） |
| `P2P_AUTH_TLS_KEY` | `<脚本目录>\certs\auth-key.pem` | 私钥 PEM（PKCS#8），ACL 仅 SYSTEM/Administrators 可读 |
| `P2P_AUTH_ALLOW_HTTP` | `1` | `1`=同端口同时接受明文 HTTP（兼容旧客户端）；`0`=仅 HTTPS（明文连接直接断开） |
| `P2P_AUTH_TLS_MIN_VERSION` | `TLSv1.2` | 最低 TLS 版本 |
| `P2P_MIN_CLIENT_VERSION` | 空（禁用） | 硬性最低客户端版本；空=不拒绝旧客户端（D11 不强制升级） |
| `P2P_E2E_MIN_CLIENT_VERSION` | `0.3.0` | E2E 功能门控版本（`POST /api/device/identity` 与 Punch E2E 判定） |
| `P2P_AUTH_FIRST_BYTE_TIMEOUT_MS` | `3000` | 建连后等待首字节超时（抗 slowloris，超时销毁连接） |
| `P2P_AUTH_HEADERS_TIMEOUT_MS` | `10000` | 请求头接收超时（手工双栈分流下由内置扫描定时器执行） |
| `P2P_AUTH_REQUEST_TIMEOUT_MS` | `15000` | 单请求（含请求体）接收超时 |
| `P2P_AUTH_MAX_CONNECTIONS` | `1024` | 最大并发 TCP 连接数（超出由 Node 直接丢弃新连接） |

> 证书缺失时：`P2P_AUTH_ALLOW_HTTP=1` 仅告警并退回 HTTP-only；`P2P_AUTH_ALLOW_HTTP=0` 则启动失败（拒绝启动）。
>
> 版本门控（`X-P2P-Client-Version` / 426）是**兼容性门控而非安全边界**：版本头由客户端自报，可被伪造；不要依赖它做鉴权或防旧客户端。`P2P_AUTH_ALLOW_HTTP=1` 仅为兼容旧客户端保留，待旧客户端退役并经用户确认后关闭（关闭前应确认无旧客户端调用；关闭后旧 HTTP 客户端不可用，Punch 回调仍走 HTTPS）。

### PunchServer

| 变量 | 默认值 | 说明 |
|---|---|---|
| `P2P_PUNCH_PORT` | `3478` | UDP 监听端口 |
| `P2P_AUTH_PUBLIC_HOST` | `8.163.29.60` | AuthServer 地址（回调 `/api/device/verify`、`/api/ticket/verify`、`/api/device/identity`） |
| `P2P_AUTH_PUBLIC_PORT` | `10163` | AuthServer 对外端口 |
| `P2P_RELAY_PUBLIC_HOST` | `8.163.29.60` | 下发给客户端的中继地址 |
| `P2P_RELAY_PUBLIC_PORT` | `63187` | 下发给客户端的中继端口 |
| `P2P_CONNECT_RATE_MAX_IP` | `60` | 每来源 IP 每分钟 `connect` 上限 |
| `P2P_CONNECT_RATE_MAX_DEVICE` | `30` | 每发起设备每分钟 `connect` 上限 |
| `P2P_REGISTER_RATE_MAX_IP` | `120` | 每来源 IP 每分钟 `register` 上限（超出返回 `请求过于频繁，请稍后再试`） |
| `P2P_REGISTER_RATE_MAX_DEVICE` | `30` | 每设备每分钟 `register` 上限 |
| `P2P_VERIFY_CACHE_TTL_MS` | `300000` | 设备凭证校验缓存 TTL（毫秒） |
| `P2P_VERIFY_CACHE_MAX` | `4096` | 设备凭证校验缓存容量上限（超出淘汰最旧项） |
| `P2P_AUTH_MAX_CONCURRENCY` | `64` | Auth 回调并发上限（超出 fail-closed 按不可用处理） |
| `P2P_PUNCH_BIND_SOURCE` | `0` | 默认关闭。设为 `1` 启用 heartbeat/connect 来源绑定（协议行为变更，需评估/批准后再启用，见下方说明） |
| `P2P_AUTH_USE_TLS` | `1` | Punch 回调 Auth 使用 HTTPS |
| `P2P_AUTH_TLS_PIN_SHA256` | 空 | Auth 证书 DER SHA-256 固定指纹（64 位小写 hex）；自签时必填（与 `P2P_AUTH_TLS_CA` 二选一） |
| `P2P_AUTH_TLS_CA` | 空 | 备选：Auth 证书 PEM 路径（需 IP SAN）；与固定指纹二选一 |
| `P2P_PUNCH_SIGNING_KEY` | `<脚本目录>\keys\punch-signing-key.pem` | Punch Ed25519 签名私钥（PKCS#8 PEM），ACL 仅 SYSTEM/Administrators |
| `P2P_PUNCH_SIGNING_KEY_ID` | `k1` | 签名密钥 ID，随 `punch/incoming` 下发；客户端固定 `key_id → 公钥` |
| `P2P_MIN_CLIENT_VERSION` | 空（禁用） | 硬性最低客户端版本（与 Auth 保持一致） |
| `P2P_E2E_MIN_CLIENT_VERSION` | `0.3.0` | E2E 能力所需最低版本（与 Auth 保持一致） |

> 回调 TLS 校验失败或未配置指纹/CA 时按不可用 fail-closed 处理（`verifyDevice` 失败、`verifyTicket`/`getIdentity` 返回不可用）；签名私钥缺失仅告警，e2e 连接返回 `E2E_SIGNING_UNAVAILABLE`。Punch 的 `start-punch.bat` 默认不注入环境变量，部署时需在服务器本机该 bat 中设置 `P2P_AUTH_TLS_PIN_SHA256`（见 4.2）。
>
> `P2P_RELAY_PUBLIC_HOST` 应为 IP（默认 `8.163.29.60`）；非 IP 时启动打印告警（客户端对 `relay_host` 非 IP 会按 fail-closed 拒绝，避免静默回退）。
>
> 候选 E2E 连接（双方 `caps` 含 `e2e` 且版本达标）每次 `connect` 都会通过 Auth `GET /api/device/identity` 重新获取双方最新公钥，因此设备轮换身份公钥后立即生效，不受 `verifyCache` 旧值影响。
>
> **来源绑定（DEF-22）**：`P2P_PUNCH_BIND_SOURCE=1` 时，异源 `heartbeat` 不更新端点并返回 `need_register:true`（现有客户端收到后会自动带 `device_secret` 重新 `register`）；异源 `connect` 返回 `code:"SOURCE_MISMATCH"` 与既有错误文本 `本机未注册或已离线，请先 register`。`heartbeat`/`connect` 可选携带 `device_secret`，校验通过后允许异源更新端点（用于 NAT 映射/IP 变化场景）。默认 `0`；**线上已于 2026-12-26 17:36 启用为 `1`**（验证与关闭步骤见 8.3）。

### RelayServer

RelayServer 监听 UDP 3479，session 空闲 120 秒清理；协议未变，仅透传客户端密文 payload。2026-12-26 起：启动脚本以高优先级运行并重定向日志到 `C:\p2p-relay\logs\relay.log`（`start-relay.bat`）；UDP socket 缓冲改为 `P2P_RELAY_RECV_BUFFER_BYTES`（默认 4 MiB）/ `P2P_RELAY_SEND_BUFFER_BYTES`（默认 1 MiB），与客户端 4 MiB/1 MiB 对齐，避免关键帧/ARQ 突发在 Relay 侧丢包（本地 800 包突发由 63.6% 丢包降为 0%）。

## 4. 部署流程（可重复）

前提：Node.js 安装于 `C:\Program Files\nodejs\node.exe`（线上实测 v22.23.4），无需 npm 依赖。

仓库文件与线上路径对应：

| 仓库路径 | 线上路径 |
|---|---|
| `server/auth/auth-server.js` | `C:\p2p-relay\auth-server.js` |
| `server/auth/start-auth.bat` | `C:\p2p-relay\start-auth.bat` |
| `server/relay/relay-server.js` | `C:\p2p-relay\relay-server.js` |
| `server/relay/start-relay.bat` | `C:\p2p-relay\start-relay.bat` |
| `server/relay/watchdog/frp-watchdog.ps1` | `C:\p2p-relay\watchdog\frp-watchdog.ps1` |
| `server/relay/watchdog/install-relay-hardening.ps1` | `C:\p2p-relay\watchdog\install-relay-hardening.ps1` |
| `server/punch/punch-server.js` | `C:\p2p-punch\punch-server.js` |
| `server/punch/start-punch.bat` | `C:\p2p-punch\start-punch.bat` |
| `server/punch/watchdog/punch-watchdog.ps1` | `C:\p2p-punch\watchdog\punch-watchdog.ps1` |
| `server/punch/watchdog/install-punch-hardening.ps1` | `C:\p2p-punch\watchdog\install-punch-hardening.ps1` |

### 4.1 升级 AuthServer / PunchServer 的安全步骤

以 PowerShell（管理员）在对应服务器执行；先上传为 `.new`，做语法检查与备份后再切换，避免半截文件/坏语法上线：

```powershell
# 1) 备份旧文件与数据（AuthServer 需备份 data.json）
$root = 'C:\p2p-relay'; $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
New-Item -ItemType Directory -Path "$root\backup" -Force | Out-Null
Copy-Item "$root\auth-server.js" "$root\backup\auth-server.js.$ts.bak" -Force
Copy-Item "$root\data.json" "$root\backup\data.json.$ts.bak" -Force

# 2) 上传的新文件暂存为 auth-server.js.new 后，用 .js 临时副本做语法检查
Copy-Item "$root\auth-server.js.new" "$root\auth-server.check.js" -Force
& 'C:\Program Files\nodejs\node.exe' --check "$root\auth-server.check.js"
if ($LASTEXITCODE -ne 0) { Remove-Item "$root\auth-server.check.js" -Force; throw '语法检查失败，未切换' }
Remove-Item "$root\auth-server.check.js" -Force
Move-Item "$root\auth-server.js.new" "$root\auth-server.js" -Force

# 3) 仅重启对应 Node 服务（与 watchdog 相同方式，不重启 frpmgr、不改巡检任务）
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*auth-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-AuthServer'
Start-Sleep -Seconds 3

# 4) 验证
Get-ScheduledTask -TaskName 'P2P-AuthServer' | Select-Object TaskName,State
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*auth-server.js*' } | Select-Object ProcessId,CommandLine
Invoke-WebRequest -UseBasicParsing http://127.0.0.1:8080/ -TimeoutSec 5   # 期望 404（服务存活）
```

PunchServer 同理：备份 `C:\p2p-punch\punch-server.js`，语法检查，切换后杀 `*punch-server.js*` 进程并 `Start-ScheduledTask -TaskName 'P2P-PunchServer'`，再用本地 UDP 心跳验证 3478。

注意事项：

- **部署顺序**：先 AuthServer，后 PunchServer。新 Punch 依赖 Auth 的 `POST /api/ticket/verify`。
- 同机不要手工启动第二份 Node 进程（会抢占 8080/3479/3478）；只通过计划任务启动。
- 不要停用/修改 `P2P-FrpWatchdog`、`P2P-PunchWatchdog`、`P2P-AuthServer`、`P2P-RelayServer`、`P2P-PunchServer` 的既有设置（`ExecutionTimeLimit=PT0S` 等）。
- 不要重启 `frpmgr` 服务或 `frpmgr.exe` 进程，不要修改云安全组。
- `data.json` 向后兼容：新增 `devices[id].password`、`connectTickets` 字段，旧版服务端读取时会忽略。

### 4.2 E2E 扩展部署（证书、签名密钥与顺序）

> 原则：证书与签名私钥不入库、不写日志；仅存服务器受保护目录（ACL 仅 SYSTEM/Administrators）；不重启 frpmgr、不改云安全组、不改 frp 映射（10163→8080、63187→3479、22266→22 均不变）。本地/CI 可先跑测试：
>
> ```bash
> node --test server/tests/e2e.test.js
> ```

**步骤 1：在服务器生成证书与签名密钥（或本地生成后经 SSH 上传）**

Auth 自签证书（ECDSA P-256 / SHA256，SAN 含公网 IP 与 127.0.0.1，10 年；服务器无 openssl 时可在本地生成后上传）：

```bash
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
  -keyout auth-key.pem -out auth-cert.pem -days 3650 \
  -subj "/CN=P2PRemote Auth" \
  -addext "subjectAltName=IP:8.163.29.60,IP:127.0.0.1" \
  -addext "keyUsage=digitalSignature,keyEncipherment" \
  -addext "extendedKeyUsage=serverAuth"
# 证书 DER SHA-256（64 位小写 hex），即客户端固定指纹与 /api/meta auth_tls.cert_sha256
openssl x509 -in auth-cert.pem -outform DER | sha256sum
```

Punch 签名密钥（Ed25519，PKCS#8 PEM）：

```bash
openssl genpkey -algorithm ED25519 -out punch-signing-key.pem
# 导出原始 32 字节公钥 base64url（无填充）随客户端发布内置，key_id 默认 k1
node -e "const fs=require('fs'),c=require('crypto');const k=c.createPrivateKey(fs.readFileSync('punch-signing-key.pem'));const p=c.createPublicKey(k).export({type:'spki',format:'der'});console.log(p.subarray(-32).toString('base64url'))"
```

**步骤 2：上传、备份与 ACL**

```powershell
# Auth 主机 8.163.29.60
$root = 'C:\p2p-relay'; $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
New-Item -ItemType Directory -Path "$root\backup","$root\certs" -Force | Out-Null
Copy-Item "$root\auth-server.js" "$root\backup\auth-server.js.$ts.bak" -Force
Copy-Item "$root\data.json" "$root\backup\data.json.$ts.bak" -Force
Copy-Item "$root\watchdog\frp-watchdog.ps1" "$root\backup\frp-watchdog.ps1.$ts.bak" -Force
# 上传新文件：auth-server.js.new、certs\auth-cert.pem、certs\auth-key.pem、watchdog\frp-watchdog.ps1.new
icacls "$root\certs" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
icacls "$root\backup" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"

# Punch 主机 47.114.87.165
$root = 'C:\p2p-punch'; $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
New-Item -ItemType Directory -Path "$root\backup","$root\keys" -Force | Out-Null
Copy-Item "$root\punch-server.js" "$root\backup\punch-server.js.$ts.bak" -Force
Copy-Item "$root\start-punch.bat" "$root\backup\start-punch.bat.$ts.bak" -Force
# 上传新文件：punch-server.js.new、keys\punch-signing-key.pem
icacls "$root\keys" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
icacls "$root\backup" /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F"
```

**步骤 3：先升级 AuthServer，再验证**

按 4.1 流程做语法检查、切换 `auth-server.js` 并仅重启 `P2P-AuthServer`；同时更新 `watchdog\frp-watchdog.ps1`。验证：

```powershell
# 本机：HTTP 与 HTTPS 均存活；/api/meta 返回证书指纹与版本门控
Invoke-WebRequest -UseBasicParsing http://127.0.0.1:8080/api/meta
# 自签证书跳过校验仅用于本地巡检（客户端必须固定指纹校验）
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12
(Invoke-WebRequest -UseBasicParsing https://127.0.0.1:8080/api/meta).Content
```

```bash
# 任意外部主机（经公网 frp）
curl -k https://8.163.29.60:10163/api/meta
curl --cacert auth-cert.pem https://8.163.29.60:10163/api/meta      # SAN 含 8.163.29.60，可校验证书链
# 如需公钥 pin：openssl x509 -in auth-cert.pem -pubkey -noout | openssl pkey -pubin -outform DER | openssl dgst -sha256 -binary | openssl enc -base64
# curl --pinnedpubkey "sha256//<上述base64>" https://8.163.29.60:10163/api/meta
curl -i http://8.163.29.60:10163/                                   # 旧 HTTP 客户端兼容（期望 404 JSON）
```

**步骤 4：再升级 PunchServer（注入证书指纹）**

在 `C:\p2p-punch\start-punch.bat` 顶部加入（替换为实际 64 位小写 hex；该文件含运行时配置，不随仓库分发）：

```bat
@echo off
set P2P_AUTH_TLS_PIN_SHA256=<64位小写hex>
"C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js
```

按 4.1 流程做语法检查、切换 `punch-server.js` 并仅重启 `P2P-PunchServer`。验证：本机/公网 `punch-watchdog.ps1 -CheckOnly` 显示 `udp3478=True`；用测试设备（或旧客户端）`register` 成功，且 `registered` 返回 `server_protocol:2/e2e_available:true`；新客户端 `punch/incoming` 含 `e2e:true` 与可验签的 `server_sig`，旧客户端收到 `e2e:false` 且无身份字段。完成后可在中继主机执行 `frp-watchdog.ps1 -CheckOnly`，确认状态行新增 `authHttps=True publicHttps=True`。

**证书/密钥轮换**

- Auth 证书：客户端同时内置新旧两个指纹 → 服务器切换新证书 → 旧指纹在下个客户端版本移除；`/api/meta` 的 `cert_sha256` 用于部署核对。保留旧证书备份。
- Punch 签名密钥：生成新密钥并分配新 `sig_key_id`（客户端内置 `key_id → 公钥`，支持 1~2 个）；轮换窗口内客户端需同时信任新旧公钥。私钥泄露需立即轮换并更新客户端。
- `P2P_AUTH_ALLOW_HTTP` 仅在旧客户端存在期间保持 `1`；关闭时机交用户确认（关闭后旧 HTTP 客户端不可用，Punch 回调仍走 HTTPS）。

### 4.3 计划任务与服务

| 任务名 | 主机 | 运行账户 | 触发 | 动作 | 关键设置 |
|---|---|---|---|---|---|
| `P2P-AuthServer` | 8.163.29.60 | SYSTEM（ServiceAccount） | 开机启动 | `C:\p2p-relay\start-auth.bat` | ExecutionTimeLimit=PT0S，失败重启 999 次/1 分钟，IgnoreNew，StartWhenAvailable |
| `P2P-RelayServer` | 8.163.29.60 | SYSTEM（ServiceAccount） | 开机启动 | `C:\p2p-relay\start-relay.bat` | 同上 |
| `P2P-FrpWatchdog` | 8.163.29.60 | SYSTEM（Highest） | 每 2 分钟 | `powershell -File C:\p2p-relay\watchdog\frp-watchdog.ps1` | ExecutionTimeLimit=PT5M，IgnoreNew |
| `P2P-PunchServer` | 47.114.87.165 | SYSTEM（Highest） | 开机启动 | `C:\p2p-punch\start-punch.bat` | ExecutionTimeLimit=PT0S，失败重启 999 次/1 分钟，IgnoreNew，StartWhenAvailable |
| `P2P-PunchWatchdog` | 47.114.87.165 | SYSTEM（Highest） | 每 2 分钟 | `powershell -File C:\p2p-punch\watchdog\punch-watchdog.ps1` | ExecutionTimeLimit=PT5M，IgnoreNew |
| `UdpHolePunchServer` | 47.114.87.165 | SYSTEM | 开机启动 | 旧版服务脚本 | **已禁用**（防占用 UDP 3478，勿重新启用） |

`install-relay-hardening.ps1` / `install-punch-hardening.ps1` 为幂等加固脚本：设置任务账户/电源/超时/失败重启、配置 frpmgr 服务失败恢复（60 秒后重启）、创建巡检任务。仅在重建服务器或需要修复任务定义时执行，执行前确认脚本与本仓库一致。`frp-watchdog.ps1` 还会通过 `sc.exe failure` 配置 frpmgr 服务恢复（不改动服务本身）。

## 5. 巡检与自愈（Watchdog）

### 5.1 中继主机 `frp-watchdog.ps1`

每 2 分钟由 SYSTEM 运行，检查并记录到 `C:\p2p-relay\logs\frp-watchdog.log`，状态写入 `frp-watchdog.state`：

1. `frpmgr_6e73acdbedc1054aaf63e94897ec04ac` 服务是否 Running；
2. 是否存在 `frpmgr.exe` 到 `8.163.29.60:1210` 的 Established 连接；
3. 本机 Auth `http://127.0.0.1:8080/` 是否有 HTTP 响应（2xx–4xx 视为存活）；
4. 本机 Auth `https://127.0.0.1:8080/` 是否有 HTTPS 响应（巡检进程跳过自签证书校验，仅判存活）；
5. 本机 Relay UDP 3479 登记是否返回 `0x03`；
6. 公网 `http://8.163.29.60:10163/` 与 `https://8.163.29.60:10163/` 是否可响应（判断 frp 隧道端到端，双栈期两者均应通过）。

自愈动作（与既有逻辑一致，未改变触发条件）：

- 本机 Auth 不健康（HTTP 检查失败）→ 杀 `auth-server.js` 进程并 `Start-ScheduledTask P2P-AuthServer`；
- 本机 Relay 不健康 → 杀 `relay-server.js` 进程并 `Start-ScheduledTask P2P-RelayServer`；
- 隧道不健康（连续 2 次检查失败，且距上次重启 ≥ 5 分钟）→ `Restart-Service frpmgr_...`，并记录 `ACTION restarted service`。

日志行示例：`CHECK svc=True frpConn=True auth8080=True relay3479=True public10163=True tunnel=True failCount=0 authHttps=True publicHttps=True`（`authHttps`/`publicHttps` 为追加字段，既有字段顺序与解析不变）。

只读检查（不触发修复）：`powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-relay\watchdog\frp-watchdog.ps1 -CheckOnly`。

### 5.2 打洞主机 `punch-watchdog.ps1`

每 2 分钟检查本机 UDP 3478 心跳是否返回 `heartbeat_ack`，记录到 `C:\p2p-punch\logs\watchdog.log`；不健康时杀 `punch-server.js` 进程并 `Start-ScheduledTask P2P-PunchServer`，记录 `ACTION restarted ...`。

只读检查：`powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-punch\watchdog\punch-watchdog.ps1 -CheckOnly`。

### 5.3 人工巡检清单

```powershell
# 中继主机
Get-ScheduledTask -TaskName 'P2P-AuthServer','P2P-RelayServer','P2P-FrpWatchdog' | Select TaskName,State
Get-Content C:\p2p-relay\logs\frp-watchdog.log -Tail 5
Get-Content C:\p2p-relay\logs\auth-audit.log -Tail 20
Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Select ProcessId,CommandLine
# 公网验证（任意外部主机）
curl -i http://8.163.29.60:10163/                  # 期望 404 JSON，说明隧道与服务存活（旧 HTTP 兼容）
curl -i -X POST http://8.163.29.60:10163/api/verify  # 期望 401 JSON
curl -k https://8.163.29.60:10163/api/meta         # 期望 200 JSON，含 cert_sha256 与版本门控
curl -k https://8.163.29.60:10163/                 # 期望 404 JSON（HTTPS 双栈存活）
```

```powershell
# 打洞主机
Get-ScheduledTask -TaskName 'P2P-PunchServer','P2P-PunchWatchdog' | Select TaskName,State
Get-Content C:\p2p-punch\logs\watchdog.log -Tail 5
```

### 5.4 frp 隧道中断排查与恢复

现象：公网 8.163.29.60:10163 可建连但返回空/超时，而本机 127.0.0.1:8080 正常。排查顺序：

1. 看 `frp-watchdog.log` 最近几条 `CHECK`：区分 `svc` / `frpConn` / `public10163` 哪项为 False；
2. 看 `Get-Service frpmgr_...` 与 `frpmgr.exe` 进程、`Get-NetTCPConnection -RemotePort 1210`；
3. 确认 frp 服务商侧节点状态与 `C:\p2p-relay\conf1.toml` 配置（令牌是否失效、端口是否被回收）；
4. 优先依赖 watchdog 自愈（连续 2 次失败自动 `Restart-Service`，5 分钟冷却）；不要手工反复重启 `frpmgr` 进程或改配置；
5. 若链路持续中断：记录证据后按既定迁移方案更换中继网络（带宽测算、切换、回滚另行评审），客户端仅需更新 `ServerEndpoints` 指向的新地址。

## 6. 数据、审计与备份

- `C:\p2p-relay\data.json`：账号（scrypt 加盐哈希）、30 天 token、设备（`secret`、`owner`、`created`、可选 `password={salt,hash,updated}`、可选 `identity_pub`、`identity_updated`）、连接授权票据摘要（`connectTickets`，key 为票据 SHA-256，含过期时间）。写入采用临时文件 + rename 原子替换；旧版服务端忽略新增字段，回滚无需改数据。
- 审计：`C:\p2p-relay\logs\auth-audit.log`（JSON Lines），事件见 PROTOCOL.md 2.4。只记录事件、设备 ID、来源与原因，不记录密码明文、设备密钥、token、票据明文、设备身份公钥。日志按需归档/轮转，避免无限增长。
- 证书与密钥（不入库）：`C:\p2p-relay\certs\auth-cert.pem`、`auth-key.pem`；`C:\p2p-punch\keys\punch-signing-key.pem`。目录 ACL 仅 SYSTEM/Administrators；备份目录同样限制访问；不写日志。
- 部署备份：`C:\p2p-relay\backup\`（`auth-server.js.<时间戳>.bak`、`data.json.<时间戳>.bak`、`frp-watchdog.ps1.<时间戳>.bak`）、`C:\p2p-punch\backup\`（`punch-server.js.<时间戳>.bak`、`start-punch.bat.<时间戳>.bak` 及早期任务 XML）。
- 仓库 `.gitignore` 已排除 `server/**/data.json`、`server/**/logs/`、`server/**/*.bak`，防止运行时敏感数据误提交。

## 7. 回滚步骤

原则：保留备份文件，按“先 Punch 后 Auth”的顺序回滚（旧 Punch 不调用新接口；若只回滚 Auth 会导致新 Punch 的跨账号校验回调 404、跨账号连接被拒，同账号不受影响）。

### 7.1 回滚 PunchServer（47.114.87.165）

```powershell
$root = 'C:\p2p-punch'
# 选择要回滚到的备份（本次上线前版本为 punch-server.js.<ts>.bak）
Copy-Item "$root\backup\punch-server.js.<ts>.bak" "$root\punch-server.js" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*punch-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-PunchServer'
Start-Sleep -Seconds 3
# 验证本地 UDP 3478 heartbeat_ack（可用 watchdog -CheckOnly）与任务状态
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\punch-watchdog.ps1" -CheckOnly
```

### 7.2 回滚 AuthServer（8.163.29.60）

```powershell
$root = 'C:\p2p-relay'
Copy-Item "$root\backup\auth-server.js.<ts>.bak" "$root\auth-server.js" -Force
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*auth-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-AuthServer'
Start-Sleep -Seconds 3
powershell -NoProfile -ExecutionPolicy Bypass -File "$root\watchdog\frp-watchdog.ps1" -CheckOnly
```

- 旧 Auth 代码会忽略 `data.json` 中的 `password` / `connectTickets` / `identity_pub` / `identity_updated` 字段，回滚不需要改数据文件。
- 仅当数据损坏时才从 `backup\data.json.<ts>.bak` 恢复：先停止 `P2P-AuthServer`，替换 `data.json`，再启动任务。恢复备份会丢失备份时间点之后的账号/设备/密码变更，需先评估影响面。
- 不要通过回滚/重启 `frpmgr` 或改云安全组来处理业务回滚。

### 7.3 E2E 扩展回滚与兼容注意

回滚顺序仍为**先 Punch 后 Auth**（保留旧证书与签名密钥备份）：

1. 回滚 Punch：恢复 `punch-server.js.<ts>.bak` 与 `start-punch.bat.<ts>.bak`（去掉新增 pin 环境变量），仅重启 `P2P-PunchServer`。新客户端收不到 `e2e` 签名身份（按 legacy 处理）→ 新↔新被新端 fail-closed 拒绝；旧↔旧正常。**回滚窗口内新客户端不可用，需提前知会。**
2. 回滚 Auth：恢复 `auth-server.js.<ts>.bak`（与可选 `frp-watchdog.ps1.<ts>.bak`），仅重启 `P2P-AuthServer`。若只回滚 Auth 而保留新 Punch：`/api/device/identity` 返回 404 → Punch 视 `identity_pub=null` → `e2e=false` → 新端 fail-closed，旧端正常；跨账号票据校验接口仍存在，普通远控不受影响。
3. 证书/私钥回滚：保留旧证书与指纹，客户端双指纹可平滑；私钥泄露需立即轮换并更新客户端指纹。证书文件可留在 `certs/`（旧 Auth 忽略），回滚后如需恢复 HTTP-only 行为，旧代码本来只监听 HTTP，`certs/` 不影响。
4. 数据：`data.json` 中 `identity_pub`/`identity_updated` 可保留；重新升级后客户端幂等重登记（`updated:false` 或轮换 `updated:true`）。
5. 兼容矩阵见 PROTOCOL.md 3.5：旧客户端在 Auth（HTTP 双栈）、Punch（legacy 字段 + `e2e:false`）、Relay（协议不变）三条链路保持可用；`P2P_MIN_CLIENT_VERSION` 默认空确保不强制升级。

## 8. 验证清单（2026-12-26 已执行）

| 项目 | 端点/方式 | 结果 |
|---|---|---|
| 原有 Auth 回归：注册/重复注册/错误密码/登录/设备列表/申请设备/token 校验/设备凭证校验 | 公网 8.163.29.60:10163（经本地代理） | 全部通过 |
| 设置/更新连接密码（scrypt）、错误设备密钥拒绝、长度校验 | 公网 8.163.29.60:10163 | 全部通过 |
| 正确/错误密码授权、票据目标/发起设备绑定、一次性消费、重放拒绝 | 公网 Auth 与真实 Punch 联动 | 全部通过 |
| 失败锁定：连续 4 次 401，第 5 次起 429 + `retry_after`/`Retry-After`，锁定期内正确密码仍 429 | 公网 8.163.29.60:10163 | 通过 |
| 来源限速：临时实例 `P2P_AUTHORIZE_RATE_MAX=3`，第 4 次 429 | 本机临时实例 | 通过 |
| Punch 回归：register/heartbeat_ack/同账号免密 connect/offline error/relay 地址下发 | 公网 47.114.87.165:3478（从 8.163.29.60 发起） | 通过 |
| Punch 新能力：跨账号无票据拒绝/错票据拒绝/有效票据放行且 incoming 送达/重放拒绝/发起设备绑定/限速触发 | 公网 Punch + 公网 Auth | 通过 |
| Relay 回归：0x01 双端登记 ready=1→2、0x02 双向转发原始 payload | 公网 8.163.29.60:63187（从 47.114.87.165 发起） | 通过 |
| Watchdog/任务状态：P2P-AuthServer/P2P-PunchServer Running，巡检正常，frpmgr 进程未重启（PID 7832/9480 启动时间未变） | 两台服务器 | 通过 |
| 数据完整性与审计：上线前 `data.json` 中 9 用户/18 设备/22 token 全部保留且设备密钥未变；审计 48 行，无密码明文/无 64 位 hex 票据 | 中继服务器 | 通过 |

手工验证片段（变量替换为实际值，勿写入脚本或日志）：

```bash
# 设置连接密码
curl -sS -X POST http://8.163.29.60:10163/api/device/password \
  -H 'Content-Type: application/json' \
  -d '{"device_id":"<9位设备码>","device_secret":"<设备密钥>","password":"<连接密码>"}'

# 申请授权票据
curl -sS -X POST http://8.163.29.60:10163/api/device/authorize \
  -H 'Content-Type: application/json' \
  -d '{"device_id":"<被控端设备码>","password":"<连接密码>","requester_device_id":"<控制端设备码>"}'

# 校验票据（打洞服务内部调用；单次有效）
curl -sS -X POST http://8.163.29.60:10163/api/ticket/verify \
  -H 'Content-Type: application/json' \
  -d '{"ticket":"<票据>","device_id":"<被控端设备码>","requester_device_id":"<控制端设备码>"}'
```

### 8.1 E2E 扩展部署验证（2026-12-26）

部署顺序：先生成证书/签名密钥并备份 → 升级 AuthServer（含 watchdog）→ 验证 → 升级 PunchServer（注入指纹）→ 验证。

| 项目 | 端点/方式 | 结果 |
|---|---|---|
| 本地自动化测试 | `node --test server/tests/e2e.test.js` | 12/12 通过（identity 幂等/轮换/426/429/413、HTTPS 双栈与指纹、版本门控豁免、签名串与独立验签、新旧兼容矩阵、签名密钥缺失、Auth 不可达/指纹不符、旧 Auth 404 回滚兼容） |
| Auth 部署 | 备份 `auth-server.js.20261226-163240.bak`、`data.json.20261226-163240.bak`、`frp-watchdog.ps1.20261226-163240.bak` | 已备份并 ACL 仅 SYSTEM/Administrators；`certs\auth-cert.pem`/`auth-key.pem` 已放置 |
| Auth HTTPS/HTTP 双栈 | 公网 `https://8.163.29.60:10163/api/meta`（`--cacert` 与固定指纹）、`http://.../api/meta` | 均 200；`cert_sha256=08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c`；旧 HTTP `/api/verify` 仍 401 正常 |
| 设备身份公钥 | 公网/本机 `POST/GET /api/device/identity`、`POST /api/device/verify` | 首次 `updated:false`、幂等 `updated:false`、轮换 `updated:true`、旧公钥立即失效；无版本 426 `E2E_CLIENT_VERSION_REQUIRED`；重启 Auth 后仍持久化；verify 附带 `identity_pub`；审计 `device_identity_set`/`client_version_rejected` 落盘且不含密钥/公钥 |
| Punch 部署 | 备份 `punch-server.js.20261226-163352.bak`、`start-punch.bat.20261226-163352.bak`；`keys\punch-signing-key.pem`；`start-punch.bat` 注入 `P2P_AUTH_TLS_PIN_SHA256` | 已部署并仅重启 `P2P-PunchServer`；签名密钥 `sig_key_id=k1`，公钥 `X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ`（base64url 32 字节） |
| Punch 真实 E2E 签名 | 真实 UDP 3478 `register/connect`，独立脚本用上述公钥重算签名串验签 | 新↔新 `e2e:true`，`punch`/`incoming` 字段齐全且签名验证通过；心跳后字段保留；新↔旧 `e2e:false` 且无身份字段；跨账号票据 + E2E 签名通过，重放拒绝；Punch 回调 Auth 的 HTTPS 指纹校验生效 |
| 既有回归 | Auth 旧 HTTP 登录/设备/密码/authorize/票据；Punch legacy register/heartbeat/connect；Relay 无代码改动 | 全部通过；`frpmgr` 进程 PID 7832/9480 启动时间未变（未重启） |
| 巡检 | `frp-watchdog.ps1 -CheckOnly`、`punch-watchdog.ps1 -CheckOnly` | 状态行 `authHttps=True publicHttps=True`，`udp3478=True nodeProcs=1 task=Running`；任务 P2P-AuthServer/P2P-RelayServer/P2P-PunchServer Running |
| 数据完整性 | 对比部署前 `data.json.20261226-163240.bak` | 原 21 用户/39 设备/35 token 全部保留、设备密钥未变；新增验证测试账号 4 个（`e2e_srv_45yv3z24`、`e2e_srv2_45yv3z24`、`e2e_srv_462mb6975`、`e2e_srv2_462mb6975`）及 8 台设备待清理（与既有测试账号处理方式一致） |

客户端接入配置（公开信息，非密钥）：Auth 固定指纹 `08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c`；Punch `sig_key_id=k1` 对应公钥 `X4iVGYl6f3xS93YWskmJO6imsc2SHBMwTdlf-2ZxTxQ`；`e2e_min_client_version=0.3.0`。

### 8.2 缺陷修复部署验证（2026-12-26，DEF-11/DEF-22/DEF-23）

| 项目 | 端点/方式 | 结果 |
|---|---|---|
| 本地自动化测试 | `node --test server/tests/e2e.test.js` | 18/18 通过（新增 6 项缺陷回归：身份轮换即时生效、Auth 读超时/连接上限、register 限速与缓存 TTL/容量、Auth 回调并发上限、来源绑定默认关闭与启用行为、RELAY_HOST 非 IP 告警） |
| 备份 | Auth `backup\auth-server.js.20261226-173013.bak`；Punch `backup\punch-server.js.20261226-173106.bak` | 已备份 |
| Auth 部署 | 仅重启 `P2P-AuthServer`；公网 HTTPS/HTTP `/api/meta` 200、旧 `/api/verify` 401；空闲 TCP 3009ms 关闭；`frp-watchdog -CheckOnly` `authHttps=True publicHttps=True` | 通过 |
| Punch 部署 | 仅重启 `P2P-PunchServer`；`start-punch.bat` 未加 `P2P_PUNCH_BIND_SOURCE`（默认关闭）；真实 UDP 注册/新↔新签名验签/新↔旧 `e2e:false` | 通过 |
| DEF-11 线上验证 | 测试设备 `243609515` 轮换公钥后立即 connect（不重注册/不心跳）offer 使用新公钥且验签通过；心跳后仍为新公钥 | 通过 |
| 巡检 | `punch-watchdog -CheckOnly` `udp3478=True nodeProcs=1 task=Running`；`frpmgr` PID 7832/9480 未变；Relay 未重启 | 通过 |

### 8.3 `P2P_PUNCH_BIND_SOURCE=1` 线上启用与观察（2026-12-26）

**配置变更**（Punch 主机 `47.114.87.165`，仅配置变更，未改 `punch-server.js`、未改 `data.json`）：

- 备份：`C:\p2p-punch\backup\start-punch.bat.20261226-173551.bak`（启用前版本，含证书指纹、无来源绑定、无日志重定向）
- 当前 `start-punch.bat`：
  ```bat
  @echo off
  set P2P_AUTH_TLS_PIN_SHA256=08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c
  set P2P_PUNCH_BIND_SOURCE=1
  "C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js >> C:\p2p-punch\logs\punch.log 2>&1
  ```
- 重启：仅杀 `*punch-server.js*` 进程并 `Start-ScheduledTask -TaskName 'P2P-PunchServer'`（新 PID 5084，启动 17:36:29）；`P2P-PunchServer` Running，`punch-watchdog -CheckOnly` 显示 `udp3478=True nodeProcs=1 task=Running`。新增 `logs\punch.log` 仅用于本次与后续观察（无自动轮转，见剩余风险）。

**线上验证结果**（临时 Node 标准库脚本在 `8.163.29.60` 上执行，验证后已删除）：

| 验证项 | 结果 |
|---|---|
| 正常注册/心跳/连接不受影响 | 通过（legacy 与 E2E 新↔新均正常，E2E 签名验签通过） |
| 异源 `heartbeat`（无/错 `device_secret`） | 返回 `heartbeat_ack.need_register:true`，端点不更新，后续 incoming 仍发往原注册端点 |
| 异源 `connect`（无凭证） | 返回 `{"type":"error","code":"SOURCE_MISMATCH","error":"本机未注册或已离线，请先 register"}`，不通知目标设备 |
| 异源 `heartbeat` 携带正确 `device_secret` | 允许并更新端点（返回无 `need_register` 的 `heartbeat_ack`） |
| 异源 `connect` 携带正确 `device_secret` | 允许并更新端点，`punch`/`incoming` 正常送达 |
| 旧客户端 NAT 端口变化（切换源端口） | 首次 connect 得 `SOURCE_MISMATCH`；随后心跳得 `need_register:true` → 自动重新 `register` → 重试 connect 成功；心跳优先路径同样成功 |
| 15 分钟观察（905s，90 tick）客户端侧统计 | `hbOk=271 hbFail=0 connectOk=37 connectFail=0 e2eOk=15 e2eFail=0 peerAuthFail=0 registerOk=7 registerFail=0 sourceMismatchExpected=7 needRegisterExpected=12 timeout=0 unexpected=0` |
| 同期 `logs\punch.log` 统计（基线 31 行→120 行，89 行） | `CONNECT_OK=52`、`CONNECT_SOURCE_MISMATCH=7`（均为模拟 NAT 变化首次 connect）、`HEARTBEAT_SOURCE_MISMATCH=12`（均为模拟异源/need_register）、`CONNECT_DENIED=0`、`CONNECT_RATE_LIMITED=0`、`REGISTER_REJECTED_OR_LIMITED=0`、`HANDLER_OR_SOCKET_ERROR=0`、`OFFLINE_TIMEOUT=3`（观察结束后测试设备停止心跳的正常离线）、`ONLINE_LOG_LINES=15`；connect 日志仅出现 3 台测试设备，无真实客户端异常样本 |
| 其他服务 | 未重启 `frpmgr`（PID 7832/9480 未变）、未重启 Auth/Relay；`frp-watchdog -CheckOnly` 正常 |

**立即关闭/回滚步骤**

```powershell
# 方式 A：仅关闭来源绑定（保留 punch.log 重定向）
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
# 再执行上面的杀进程 + Start-ScheduledTask + watchdog 验证
```

关闭后验证：`udp3478=True nodeProcs=1 task=Running`；正常 register/heartbeat/connect 可用；异源 heartbeat 恢复旧行为（更新端点），`SOURCE_MISMATCH` 不再出现。

**剩余风险**

- 旧客户端在 NAT 端口变化后若立即 connect，首次会收到 `SOURCE_MISMATCH`（错误文本为通用的“本机未注册或已离线，请先 register”）；需等待下一次 10 秒心跳触发自动重注册或用户重试。15 分钟观察中 7 次模拟均按此恢复，无失败。
- 当前客户端尚未在 `heartbeat/connect` 携带 `device_secret`，异源更新只能走“心跳 need_register → register”路径；后续客户端可加可选凭证以立即更新。
- `logs\punch.log` 无内置轮转与时间戳；观察统计基于行号基线。需按需归档/清理，长期建议加入轮转与时间戳（需改代码，另行安排）。
- `register` 成功/普通凭证失败未逐条写日志（仅限速/版本拒绝有日志）；本次通过客户端响应统计 `registerFail=0`。`PEER_AUTH_FAILED` 属客户端侧错误，服务端日志不可统计，本次通过独立验签统计 `peerAuthFail=0`；真实客户端侧仍建议观察客户端日志。
- 观察窗口内仅测试设备流量（同一公网出口不同端口模拟 NAT 变化），无真实多 NAT 用户样本；若后续真实用户出现大量 NAT 重绑定，需关注 `SOURCE_MISMATCH`/`need_register` 日志量并按上述方式立即关闭。

### 8.4 Auth 18:31–18:34 无响应事件排查与异步化修复（2026-12-26）

**现象**：线上 Auth 在 18:31–18:34（CST）本机与公网同时无响应约 2–3 分钟后自恢复；未重启（Auth PID 4240 自 17:30 未变）、未改配置。

**证据**：
- `frp-watchdog.log`：18:31:05 全 True，下一行直接跳到 18:34:18 全 True（3m13s 无巡检记录；18:33 巡检被延迟/拖慢），之后 18:35:05 恢复每 2 分钟。
- `auth-audit.log`：UTC 10:14 后至 10:34:22 无审计事件；`data.json` 仅见 1 个用户在 10:33:54 UTC（18:33:54）创建且无 token/设备（疑似测试被中断），**无请求洪峰/无 scrypt 风暴证据**；进程未崩溃重启。
- 主机负载证据：8.163.29.60 同时是桌面/GPU 验证机（WorkBuddy、Trae CN、msedgewebview2、GameViewerServer 等常驻）；`C:\Users\root\AppData\Local\Temp\Microsoft.NET.Workload_*.log` 显示 **4 个 `dotnet build P2PRemote.sln -c Release` 并发/重叠**：18:32:01–18:33:11（PID 7924）、18:32:21–18:33:52（PID 5804）、18:33:26–18:33:54（PID 5816）、18:33:59–18:34:17（PID 17056）；同期还有 `p2p-selftest-*` 临时目录（18:34:13–18:34:38）与 `C:\tmp\p2p-host-build` / `p2p-host-test` 测试产物（18:34:31–18:34:41）。时间窗口与无响应区间完全重叠。
- 代码侧复现：本机 `crypto.scryptSync` 单次约 100.2ms（沙箱 38ms），30 个并发错误密码登录使 `/api/meta` 延迟 **1090ms**（同步阻塞事件循环）；`JSON.stringify/parse` 28KB 约 0.48ms；`saveDb`/`audit` 原为同步磁盘写入，在磁盘竞争时也可能阻塞事件循环。

**根因结论**：
1. **本次事件主因（系统/运维层）**：Auth/Relay 与构建/GPU 桌面工作负载共用同一台 Windows 主机，18:32–18:34 多个 `dotnet build` 与测试并发执行造成 CPU/磁盘/内存争用，导致 Node 事件循环与巡检任务同时被严重饿死/延迟（Auth 与 watchdog 均受影响），并非 Auth 收到大量 scrypt 请求。
2. **代码层真实隐患（已复现，作为放大器风险）**：Auth 原使用 `scryptSync`、同步 `saveDb`（writeFileSync/renameSync）和同步审计追加，任何并发登录/注册/授权突发或磁盘抖动都会阻塞单线程事件循环，使所有接口（含 `/api/meta` 与 Punch 回调）一起卡住。

**已部署的低风险修复（`99564eb`）**：
- `scryptSync` → `crypto.scrypt` 异步（libuv 线程池，默认参数与旧实现一致，**哈希完全兼容**；已有账号登录实测成功）。
- `saveDb` → 异步串行队列 + `fs.promises.writeFile/rename` 原子写；每次调用快照按序落盘，响应等待对应快照写完。
- 审计追加 → 异步串行队列（`fs.promises.mkdir/appendFile`，沿用失败静默容错），调用方等待落盘以保证顺序与测试确定性。
- 协议、请求/响应格式、scrypt 参数与哈希、限速/失败锁定逻辑均未变；对现有客户端无影响（仅消除事件循环阻塞，接口延迟更稳定）。

**测试与线上验证**：
- 本地 `node --test server/tests/e2e.test.js`：**20/20 通过**（新增“并发 30 次 scrypt 不阻塞 `/api/meta`”：修复前失败 1090ms，修复后 19ms；新增“并发注册异步 saveDb 持久化”）。
- 部署：备份 `backup\auth-server.js.20261226-184519.bak`；仅重启 `P2P-AuthServer`（新 PID 15144，18:45:29）；Relay/frpmgr 未重启。
- 线上验证：公网 HTTPS/HTTP `/api/meta` 200、旧 `/api/verify` 401；既有账号（旧同步哈希）登录 200、token 校验 200；10 个并发错误密码登录期间 `/api/meta` 延迟 **15ms**；`data.json` 可解析（44 用户/78 设备/66 token）；`frp-watchdog -CheckOnly` 正常。

**未上线的高风险/运维建议（需拍板）**：
- 禁止在 8.163.29.60（Auth/Relay 主机）上运行 `dotnet build/test`、GPU/桌面压测等重负载；最佳为将 Auth/Relay 迁至专用主机/独立 VM（涉及迁移与客户端/配置变更，先评审）。
- 可为 Auth 任务设置更高进程优先级/CPU 亲和性或限制构建任务资源（需评估对桌面/GPU 验证机影响，未实施）。
- 登录/注册尚无请求限速（`authorize` 120/分、`identity` 60/分已有）；因 frp 后所有公网来源均为 `127.0.0.1`，按来源限流会变成全局限流，需结合 `P2P_TRUST_PROXY` 或按用户名维度另行设计，本次未上线。

**回滚**：恢复 `C:\p2p-relay\backup\auth-server.js.20261226-184519.bak` → 杀 `*auth-server.js*` 进程 → `Start-ScheduledTask -TaskName 'P2P-AuthServer'` → `frp-watchdog.ps1 -CheckOnly`。无数据格式变更。

**剩余风险**：主机共置仍是最主要风险（本次修复不能阻止主机级 CPU/磁盘饥饿）；异步 scrypt 仍占用 libuv 线程与 CPU，恶意大量登录可拖慢认证但不阻塞事件循环；审计异步队列在进程崩溃/磁盘故障时可能丢失尾部记录（与原静默容错语义一致）；Punch 日志无轮转。

### 8.5 发布缺口补齐（2026-12-26 20:00）

**Host 共置架构结论与低风险修复**：
- 结论：`8.163.29.60` 仅 4 逻辑核/8 GiB 内存（可用约 1.7 GiB）、15.5 GiB 磁盘余量，同时承担 Auth/Relay、桌面/GPU 验证、其他代理 `dotnet build/test` 与常驻旧服务（旧 relay-auth-server/WorkBuddy 等），**不适合作为生产 Auth/Relay 主机**；18:31–18:34 事件即并发构建争用所致。`47.114.87.165` 仅 2 vCPU/2 GiB 内存（可用约 0.36 GiB），也不足以承接迁移。
- 已部署低风险修复：`start-auth.bat`/`start-relay.bat` 改为 `start "" /b /high /wait node ...`（Auth PID 19260、Relay PID 16868 实测 `PriorityClass=High`，任务保持 Running，watchdog 杀进程后 cmd 正常退出）；`start-relay.bat` 追加 `>> logs\relay.log 2>&1`；备份 `start-auth.bat.20261226-200104.bak`、`start-relay.bat.20261226-195924.bak`。CPU 亲和未启用（会限制 scrypt/转发吞吐，需另行评估）。
- 未上线（需新资源/审批）：将 Auth/Relay 迁至专用主机/独立 VM；在构建机/GPU 机禁止对 `8.163.29.60` 运行 `dotnet build/test` 或压测；若迁移，需保持客户端公网端点不变（新公网 IP/端口或 DNS）、迁移 `data.json`/证书/密钥/frp 映射并准备回滚（恢复旧机数据与 frp 配置，双机并行验证后再切流）。

**测试数据清理（2026-12-26 20:01）**：
- 备份：`backup\data.json.20261226-200104.bak`（30,419 字节）、`backup\start-auth.bat.20261226-200104.bak`、清单 `backup\cleanup-manifest-20261226-200104.txt`。
- Dry-run：清理前 46 用户/82 设备/70 token/0 票据；删除 44 用户/79 设备/58 token（`prod_t*`、`pu*`、`xa_*`、`it_*`、`live_host_*`、`live_guest_*`、`host_agent_*`、`cross_agent_*`、`e2e_*`、`chainreal_*`、`r2_*`、`diagverify_*`）；保守保留 2 个 12-21 早期账号 `acct2`、`clitest`（3 设备/12 token；`clitest` 被 `test-login.cmd` 引用）。
- 执行：短暂停止 Auth（避开 watchdog 窗口）→ 原子改写 `data.json` → 启动高优先级 Auth（PID 19260）。
- 清理后验证：`data.json` 2 用户/3 设备/12 token/0 票据；`clitest` 登录 200、设备列表 2 台、设备凭证 verify 200；触发版本门控 426 后审计新增 `client_version_rejected` 事件；HTTP `/api/meta` 200；`frp-watchdog -CheckOnly` 全 True。
- 回滚：停止 Auth → 恢复 `data.json.20261226-200104.bak` 与 `start-auth.bat.20261226-200104.bak` → `Start-ScheduledTask P2P-AuthServer` → 验证。

**公网强制中继复测证据（Relay/MTU/带宽）**：
- Relay 资源/日志：Relay 进程内存约 24.8 MiB、CPU 累计 4.19s，日志 `logs\relay.log` 已启用（含 register/ready/timeout）；本地 Relay 合成测试（客户端同规格 4 MiB/1 MiB 缓冲）：载荷 1176~60000 字节均 10/10；突发 50/100/200/400/800 包 0% 丢包；持续 5/10/20/40 Mbps 均 **0% 丢包**（调优前 100 包突发 21%、800 包 63.6% 丢包）。
- MTU/帧上限：Relay 主机 WLAN MTU 1500，打洞主机→公网 1472 字节 DF ping 通过（路径 MTU 1500）；frp UDP 代理单包上限约 1500 字节，Relay 帧头 35 字节 → 单帧最大 payload 1465 字节；客户端 ARQ 包上限 1200 字节（Relay 帧 1235 字节）< 1500，**MTU/截断不是客户端 2560×1600 首帧超时原因**。
- 公网 Relay 带宽瓶颈：经 `8.163.29.60:63187`（frp UDP 代理）从 `47.114.87.165` 测试：0.1~0.5 Mbps 丢包 10.7~16%；1 Mbps 丢包 46.2%；2 Mbps 丢包 77%；3 Mbps 丢包 83.8%（此前 5 Mbps 85~92%、40 Mbps 98%）；有效吞吐约 50~90 KB/s，RTT 68~240ms。同机直连 Relay 本地 40 Mbps 0% 丢包，证明 Relay 进程本身非瓶颈，瓶颈在 **frp UDP 公网隧道**。
- 真实 `ProtocolIT host/guest --relay-only` 20KB ARQ 复测：`HOST_RESULT PASS path=relay` / `GUEST_RESULT PASS path=relay`，耗时约 5s（小载荷靠 ARQ 重传可通过）；`relay.log` 记录 register side=a/b ready=2。
- 结论：2560×1600@60 全链路约 39 Mbps（约 4.9 MB/s）远超当前公网 Relay 路径 ~0.5 Mbps 能力，首帧关键帧分片在 frp UDP 隧道大量丢失/重传，导致首帧超时；建议不要在视频中继上使用 frp UDP 隧道，改为直连公网 Relay（独立公网 IP/UDP 3479）或更换高吞吐隧道；短期客户端可降低强制中继码率/分辨率（属客户端策略，本次不改客户端）。

## 9. 安全约定

- 仓库与脚本中不出现 SSH 密码、账号密码、frp 用户令牌、隧道名称或私钥；`conf1.example.toml` 仅保留占位符。
- 账号密码与设备连接密码均使用 scrypt + 独立随机盐；密码校验使用定时安全比较；授权失败路径对未知设备执行等时 scrypt。
- 授权票据为 32 字节随机值，服务端仅存 SHA-256 摘要，默认 120 秒过期、一次性使用、绑定目标设备及（可选）发起设备；更新设备密码会撤销该设备存量票据。
- 审计与日志不写入密码、设备密钥、token、票据明文、设备身份公钥；排查问题时只记录设备 ID、来源与原因。
- Auth 证书私钥（`certs\auth-key.pem`）与 Punch 签名私钥（`keys\punch-signing-key.pem`）仅存服务器受保护目录，ACL 仅 SYSTEM/Administrators；不入库、不写日志；Punch 回调 Auth 必须固定证书指纹（或 CA）校验，失败 fail-closed。
- 设备身份公钥非机密，可经 `GET /api/device/identity` 查询；`POST /api/device/identity` 用 `device_id + device_secret` 认证并受来源限速（60 次/分）。`P2P_AUTH_ALLOW_HTTP=1` 仅为兼容旧客户端，关闭时机交用户确认。
