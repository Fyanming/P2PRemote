# P2PRemote 服务端部署与运维说明

服务端为纯 Node.js 标准库实现、零第三方依赖。两台 Windows 服务器分工：

- **8.163.29.60（中继服务器）**：AuthServer（注册/登录/设备/跨账号密码授权）+ RelayServer（UDP 中继兜底）+ UpdateServer（独立 HTTPS 更新清单/下载，`C:\p2p-update\`，详见 [update/README.md](update/README.md)）
- **47.114.87.165（打洞服务器）**：PunchServer（UDP 打洞协调）

协议细节见 [PROTOCOL.md](PROTOCOL.md)。仓库中不包含任何密码、令牌、私钥或真实 frp 配置。

## 1. 目录结构

```text
server/
├── README.md                         本文件：部署、计划任务、frp 映射、巡检、回滚
├── PROTOCOL.md                       服务端协议（Auth HTTP / Punch UDP / Relay UDP）
├── auth/
│   ├── auth-server.js                AuthServer 源码（含设备连接密码/票据/限速/审计、设备管理/历史/通知/密码重置/壁纸扩展 API）
│   ├── tests/
│   │   └── api-ext.test.js           扩展 API 自测（node --test，起本地服务真实请求断言）
│   └── start-auth.bat                计划任务 P2P-AuthServer 启动脚本
├── relay/
│   ├── relay-server.js               RelayServer 源码
│   ├── start-relay.bat               计划任务 P2P-RelayServer 启动脚本
│   ├── frp/
│   │   └── conf1.example.toml        frp 客户端配置示例（令牌/隧道名均为占位符）
│   └── watchdog/
│       ├── frp-watchdog.ps1          中继主机巡检与自愈（Auth/Relay/frp 隧道）
│       └── install-relay-hardening.ps1  计划任务加固 + 安装巡检任务（幂等）
├── punch/
│   ├── punch-server.js               PunchServer 源码（含 connect 票据校验/限速）
│   ├── start-punch.bat               计划任务 P2P-PunchServer 启动脚本
│   └── watchdog/
│       ├── punch-watchdog.ps1        打洞主机巡检与自愈（UDP 3478）
│       └── install-punch-hardening.ps1  计划任务加固 + 安装巡检任务（幂等）
└── update/                           独立 HTTPS 更新清单服务（详见 update/README.md）
    ├── update-server.js              manifest/health/download + Ed25519 签名 + 热加载
    ├── update-config.example.json    配置示例（stable/beta、灰度/强制/白名单）
    ├── start-update.bat              计划任务 P2P-UpdateServer 启动脚本
    ├── deploy-update.ps1             可重复部署（备份/语法检查/切换/任务/防火墙/ACL）
    ├── watchdog/                     update-watchdog.ps1 + install-update-hardening.ps1
    ├── frp/                          10443 隧道追加示例与脚本（待用户创建隧道后应用）
    ├── tools/                        generate-trust.js / verify-response.js / validate-config.js
    └── DEPLOY_REPORT_2026-12-28.md   部署与验证报告
```

两台服务器上的运行时文件、数据与真实配置**不随仓库分发**：

| 主机 | 服务器目录 | 运行时文件（不入库） |
|---|---|---|
| 8.163.29.60 | `C:\p2p-relay\` | `data.json`（账号/设备/密码哈希/票据摘要/历史/通知/重置令牌摘要）、`wallpapers\`（设备壁纸 JPEG）、`conf1.toml`（真实 frp 配置，含令牌）、`logs\`（含 `auth-audit.log`、`reset-delivery.log`——后者仅限开发期使用，见 PROTOCOL.md 2.5 红线）、`backup\` |
| 8.163.29.60 | `C:\p2p-update\` | `update-config.json`、`keys\`（TLS/Ed25519 私钥，ACL 仅 SYSTEM/Administrators）、`packages\`、`logs\`、`backup\`、`stage\` |
| 47.114.87.165 | `C:\p2p-punch\` | `logs\`、`backup\` |

## 2. 端口、映射与防火墙

| 服务 | 主机 | 对外 | 监听（内网） | 说明 |
|---|---|---|---|---|
| AuthServer | 8.163.29.60 | TCP 10163 | 0.0.0.0:8080 | HTTP JSON API；经 frp TCP 10163 → 127.0.0.1:8080 |
| RelayServer | 8.163.29.60 | UDP 63187 | 0.0.0.0:3479 | 中继兜底；经 frp UDP 63187 → 127.0.0.1:3479 |
| SSH（中继） | 8.163.29.60 | TCP 22266 | 127.0.0.1:22 | 经 frp TCP 映射 |
| UpdateServer | 8.163.29.60 | TCP 10443（**待发布**） | 0.0.0.0:10443 | 独立 HTTPS 清单/下载；本机 127.0.0.1:10443 已就绪，公网 10443 需用户新增 frp TCP 隧道或放行端口映射（见 update/README.md 第 6 节） |
| PunchServer | 47.114.87.165 | UDP 3478 | 0.0.0.0:3478 | 直连，无 frp |
| SSH（打洞） | 47.114.87.165 | TCP 22 | 22 | 直连 |

- Windows 防火墙入站规则：中继主机 `P2P-Auth`、`P2P-Relay`、`P2P-Update`；打洞主机 `P2P-Punch`（均 Allow + Enabled）。
- 云安全组/公网映射：既有 10163/63187/22266 已放行；UpdateServer 公网 10443 尚未发布（需用户新增 frp TCP 隧道或放行端口映射，见 [update/README.md](update/README.md) 第 6 节），**变更前不要改动云安全组**。
- frp 服务名：`frpmgr_6e73acdbedc1054aaf63e94897ec04ac`（FRP Manager 服务，进程 `frpmgr.exe`）。
- frp 客户端配置位于中继服务器 `C:\p2p-relay\conf1.toml`（仓库仅提供脱敏示例 `relay/frp/conf1.example.toml`）。映射关系：SSH 22266→22、Auth 10163→8080、Relay 63187→3479；frps 为 `8.163.29.60:1210`；Update 10443→127.0.0.1:10443 待用户在 frp 控制台新建隧道后追加（示例 `update/frp/conf-update-tunnel.example.toml`）。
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
| `P2P_WALLPAPER_DIR` | `<脚本目录>\wallpapers\` | 壁纸存盘目录（运行时文件，不入库） |
| `P2P_WALLPAPER_MAX_BYTES` | `307200` | 单张壁纸上限（300KB） |
| `P2P_WALLPAPER_PER_ACCOUNT` | `20` | 每账号壁纸数量配额 |
| `P2P_HISTORY_MAX` | `500` | 每账号连接历史保留条数 |
| `P2P_NOTIF_MAX` | `200` | 每账号通知保留条数 |
| `P2P_RESET_TTL_MS` | `600000` | 密码重置令牌有效期（10 分钟） |
| `P2P_RESET_REQ_MAX_ACCOUNT` | `5` | 每账号每小时重置申请上限 |
| `P2P_RESET_REQ_MAX_IP` | `20` | 每来源 IP 每小时重置申请上限 |
| `P2P_RESET_CONFIRM_MAX` | `10` | 每账号每小时重置确认尝试上限 |
| `P2P_RESET_FAIL_MAX` | `5` | 重置确认失败次数阈值（超过锁定） |
| `P2P_RESET_FAIL_LOCK_MS` | `900000` | 重置确认失败锁定时长（15 分钟） |
| `P2P_RESET_DELIVERY_LOG` | `<脚本目录>\logs\reset-delivery.log` | 开发投递通道：重置令牌输出文件（⚠️ 生产必须接入邮件/短信后关闭） |

### PunchServer

| 变量 | 默认值 | 说明 |
|---|---|---|
| `P2P_PUNCH_PORT` | `3478` | UDP 监听端口 |
| `P2P_AUTH_PUBLIC_HOST` | `8.163.29.60` | AuthServer 地址（回调 `/api/device/verify`、`/api/ticket/verify`） |
| `P2P_AUTH_PUBLIC_PORT` | `10163` | AuthServer 对外端口 |
| `P2P_RELAY_PUBLIC_HOST` | `8.163.29.60` | 下发给客户端的中继地址 |
| `P2P_RELAY_PUBLIC_PORT` | `63187` | 下发给客户端的中继端口 |
| `P2P_CONNECT_RATE_MAX_IP` | `60` | 每来源 IP 每分钟 `connect` 上限 |
| `P2P_CONNECT_RATE_MAX_DEVICE` | `30` | 每发起设备每分钟 `connect` 上限 |

RelayServer 端口/空闲超时为源码常量：监听 UDP 3479，session 空闲 120 秒清理。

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

### 4.2 计划任务与服务

| 任务名 | 主机 | 运行账户 | 触发 | 动作 | 关键设置 |
|---|---|---|---|---|---|
| `P2P-AuthServer` | 8.163.29.60 | SYSTEM（ServiceAccount） | 开机启动 | `C:\p2p-relay\start-auth.bat` | ExecutionTimeLimit=PT0S，失败重启 999 次/1 分钟，IgnoreNew，StartWhenAvailable |
| `P2P-RelayServer` | 8.163.29.60 | SYSTEM（ServiceAccount） | 开机启动 | `C:\p2p-relay\start-relay.bat` | 同上 |
| `P2P-FrpWatchdog` | 8.163.29.60 | SYSTEM（Highest） | 每 2 分钟 | `powershell -File C:\p2p-relay\watchdog\frp-watchdog.ps1` | ExecutionTimeLimit=PT5M，IgnoreNew |
| `P2P-UpdateServer` | 8.163.29.60 | SYSTEM（Highest） | 开机启动 | `C:\p2p-update\start-update.bat` | ExecutionTimeLimit=PT0S，失败重启 999 次/1 分钟，IgnoreNew，StartWhenAvailable |
| `P2P-UpdateWatchdog` | 8.163.29.60 | SYSTEM（Highest） | 每 2 分钟 | `powershell -File C:\p2p-update\watchdog\update-watchdog.ps1` | ExecutionTimeLimit=PT5M，IgnoreNew |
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
4. 本机 Relay UDP 3479 登记是否返回 `0x03`；
5. 公网 `http://8.163.29.60:10163/` 是否可响应（判断 frp 隧道端到端）。

自愈动作：

- 本机 Auth 不健康 → 杀 `auth-server.js` 进程并 `Start-ScheduledTask P2P-AuthServer`；
- 本机 Relay 不健康 → 杀 `relay-server.js` 进程并 `Start-ScheduledTask P2P-RelayServer`；
- 隧道不健康（连续 2 次检查失败，且距上次重启 ≥ 5 分钟）→ `Restart-Service frpmgr_...`，并记录 `ACTION restarted service`。

日志行示例：`CHECK svc=True frpConn=True auth8080=True relay3479=True public10163=True tunnel=True failCount=0`。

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
curl -i http://8.163.29.60:10163/                  # 期望 404 JSON，说明隧道与服务存活
curl -i -X POST http://8.163.29.60:10163/api/verify  # 期望 401 JSON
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

- `C:\p2p-relay\data.json`：账号（scrypt 加盐哈希）、30 天 token、设备（`secret`、`owner`、`created`、可选 `password={salt,hash,updated}`）、连接授权票据摘要（`connectTickets`，key 为票据 SHA-256，含过期时间）。写入采用临时文件 + rename 原子替换。
- 审计：`C:\p2p-relay\logs\auth-audit.log`（JSON Lines），事件见 PROTOCOL.md 2.3。只记录事件、设备 ID、来源与原因，不记录密码明文、设备密钥、token、票据明文。日志按需归档/轮转，避免无限增长。
- 部署备份：`C:\p2p-relay\backup\`（`auth-server.js.<时间戳>.bak`、`data.json.<时间戳>.bak`）、`C:\p2p-punch\backup\`（`punch-server.js.<时间戳>.bak` 及早期任务 XML）。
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

- 旧 Auth 代码会忽略 `data.json` 中的 `password` / `connectTickets` 字段，回滚不需要改数据文件。
- 仅当数据损坏时才从 `backup\data.json.<ts>.bak` 恢复：先停止 `P2P-AuthServer`，替换 `data.json`，再启动任务。恢复备份会丢失备份时间点之后的账号/设备/密码变更，需先评估影响面。
- 不要通过回滚/重启 `frpmgr` 或改云安全组来处理业务回滚。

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

## 9. 安全约定

- 仓库与脚本中不出现 SSH 密码、账号密码、frp 用户令牌、隧道名称或私钥；`conf1.example.toml` 仅保留占位符。
- 账号密码与设备连接密码均使用 scrypt + 独立随机盐；密码校验使用定时安全比较；授权失败路径对未知设备执行等时 scrypt。
- 授权票据为 32 字节随机值，服务端仅存 SHA-256 摘要，默认 120 秒过期、一次性使用、绑定目标设备及（可选）发起设备；更新设备密码会撤销该设备存量票据。
- 审计与日志不写入密码、设备密钥、token、票据明文；排查问题时只记录设备 ID、来源与原因。
