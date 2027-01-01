# P2PRemote 更新清单服务（UpdateServer）

独立 HTTPS 服务，纯 Node.js 标准库、零第三方依赖；不修改 AuthServer/RelayServer/PunchServer 及其数据。
源码、配置示例、部署脚本、看门狗、密钥生成/验签工具均在 `server/update/`。部署与验收记录见 [DEPLOY_REPORT_2026-12-28.md](DEPLOY_REPORT_2026-12-28.md)。

## 1. 端点与契约

基础地址（客户端默认）：`https://8.163.29.60:10443/`（服务监听 `0.0.0.0:10443`，本机可用 `https://127.0.0.1:10443/`；公网 10443 当前未发布，见第 6 节）。

| 方法与路径 | 说明 |
|---|---|
| `GET /api/update/manifest?install_id=<uuid>&channel=<channel>&platform=win-x64&current_version=<ver>` | 更新清单决议；公开只读、无账号鉴权、不接收 token/设备密钥 |
| `GET /api/update/health` | 健康检查：`200 {"ok":true,"service":"update","schema_version":1,"key_id":...,"issued_at":...,"expires_at":...}`，同样带 `X-P2P-Signature`/`X-P2P-Key-Id`，`Cache-Control: no-store` |
| `GET /download/<release_id>/<filename>` | 安装包下载：`Content-Length`、支持单段 `Range`（206/416）、`Accept-Ranges: bytes` |

### 1.1 清单响应

响应头（200 成功）：
- `X-P2P-Signature: ed25519:<base64>`：对**原样发送的响应体字节**做 Ed25519 签名（服务端先定稿 `Buffer`，签名后直接写出，不做二次序列化）。
- `X-P2P-Key-Id: <key_id>`：签名密钥标识，当前为 `p2p-update-20261228`。
- `Content-Type: application/json; charset=utf-8`、`Cache-Control: private, max-age=60, must-revalidate`、`ETag: "u1-<完整响应体 sha256 前 32 hex>"`（`If-None-Match` 命中返回 `304`，无响应体）。
- 响应体含 `issued_at` 与 `expires_at`（ISO-8601 UTC，`expires_at = issued_at + service.manifest_ttl_seconds`，默认 300 秒，配置范围 1..86400，可用环境变量 `P2P_UPDATE_TTL_SECONDS` 临时覆盖）；两者均在签名覆盖范围内，所有 200 清单响应（有更新/灰度未命中/强制/已最新等）以及 `/api/update/health` 都返回未来 `expires_at` 并签名，供客户端防重放校验。
- **ETag/304 与 expires_at 的取舍**：ETag 按完整响应体（含 `issued_at`/`expires_at`）计算，因此跨时间请求通常返回 200 与新 `expires_at`，仅同一毫秒内容完全一致时才会 304。这样 304 命中时客户端缓存体本身就是新鲜且签名有效的，不会出现“304 复用旧 body 但 `expires_at` 已过期”导致客户端 fail closed；代价是放弃跨时间 304 的条件缓存收益（清单约 1KB，可接受）。

响应体字段：
```json
{
  "ok": true,
  "schema_version": 1,
  "issued_at": "2026-12-28T12:37:12.000Z",
  "expires_at": "2026-12-28T12:42:12.000Z",
  "channel": "stable",
  "platform": "win-x64",
  "current_version": "0.2.4",
  "latest_version": "0.2.6",
  "min_compatible_version": "0.2.0",
  "update_available": true,
  "mandatory": false,
  "forced_reason": null,
  "reason": "update_available",
  "rollout": { "eligible": true, "mode": "allowlist", "percent": 0, "bucket": 1, "salt_version": 1, "allowlisted": true, "denied": false },
  "release": {
    "release_id": "win-x64-stable-0.2.6",
    "version": "0.2.6",
    "published_at": "2026-12-28T10:00:00Z",
    "download_url": "https://8.163.29.60:10443/download/win-x64-stable-0.2.6/P2PRemote.App-0.2.6-win-x64.exe",
    "size_bytes": 1048576,
    "sha256": "f568fc220304d71e6149ee64b4ffe183be9bbec1363f32dc6d0621720b146a60",
    "notes": "## v0.2.6\n- ...",
    "mandatory": false,
    "placeholder": true
  }
}
```
- `reason` 仅 `update_available` / `up_to_date` / `not_in_rollout` / `no_release`。
- `issued_at`/`expires_at` 为 ISO-8601 UTC；`expires_at` 必须晚于 `issued_at`，客户端校验过期即 fail closed（服务端默认 +300 秒）。
- `forced_reason` 仅 `release_mandatory` / `below_min_compatible` / `null`。
- 无更新或灰度未命中时 `release=null`；`update_available=false`。
- `release.sha256` 64 位小写 hex；`size_bytes` 1..536870912（512MiB）；`notes` ≤ 16KiB（UTF-8 字节）；`download_url` 必须 `https://`、无 userinfo、≤2048 字符且发布前验证可下载；**加载配置时强制 `download_url` 与 `service.public_base_url` 同源（协议+主机+端口，生产 `https://8.163.29.60:10443`）**，避免客户端证书/公钥 pin 覆盖不到下载主机。
- `release.placeholder`（布尔，`release` 字段内，兼容旧客户端忽略未知字段）：`true` 表示非生产占位包/测试载荷，仅用于联调，不得作为正式版本下发。服务端对 `stable` 渠道强制校验：`placeholder=true` 必须 `mandatory=false` 且 `rollout.mode=allowlist` 且 `allow_install_ids` 非空，否则配置加载失败；加载含 active 占位发布时会记录 `WARN non-production placeholder release(s) active`；`tools/validate-config.js --production` 遇到任何 active placeholder 直接退出码 1 阻断正式发布。
- 限速与占位字段详见 `update-config.example.json`：`service.rate_limit_per_min=60`（IP 回退）、`service.device_rate_limit_per_min=30`（每设备 install_id）。
- `rollout` 仅诊断：`bucket = readUInt32BE(0, SHA-256("p2pupdate:" + salt + ":" + install_id)) % 100`；`deny_install_ids` 优先于 `allow_install_ids` 和百分比；`allow_install_ids` 名单命中直接放行。
- 失败体统一 `{"ok":false,"error":"<可读>","error_code":"<稳定码>","retry_after"?:秒}`，`Cache-Control: no-store`：
  - 400：`invalid_query`（缺参/install_id 非法）、`invalid_version`、`unsupported_platform`、`unknown_channel`
  - 404：`not_found`；405：`method_not_allowed`（带 `Allow`）
  - 429：`rate_limited`，带 `Retry-After` 秒与 `retry_after`。限速键 **install_id 优先**：`install_id` 合法时按设备限速，默认 `device_rate_limit_per_min=30`（每设备 30 次/分，不同设备互不影响）；缺省/非法时回退来源 IP，默认 `rate_limit_per_min=60`。来源 IP 仅在 `service.trust_proxy=true` 时取 `X-Forwarded-For` 首项，否则用 socket 地址（frp 后为 127.0.0.1，但正常请求带 install_id 不受影响）；仅清单接口计数，健康检查不限流
  - 500：`internal_error`；503：`release_unavailable`（`current_version < min_compatible_version` 且无满足条件的有效发布，带 `Retry-After: 30`）

### 1.2 服务端决议规则

对请求的 `channel + platform`：
1. 取所有 `active=true` 发布按 SemVer 降序；`latest_version` = 最高有效发布版本（无则 `null`）。
2. 无有效发布：`current_version < min_compatible_version` 返回 503 `release_unavailable`；否则 `no_release`。
3. `current_version < min_compatible_version`：`mandatory=true`、`forced_reason=below_min_compatible`，**忽略灰度**，选最高有效发布（配置校验保证 `min_compatible_version <= 最高有效发布版本`）。
4. 否则遍历 `version > current_version` 的候选（从高到低）：
   - 该发布 `mandatory=true` → 选中，`mandatory=true`，`forced_reason=release_mandatory`（忽略灰度）；
   - 否则灰度命中 → 选中，`mandatory=false`；
   - 否则继续看更低候选（实现“高版本灰度未命中时回退到较低可下发版本”）。
5. 所有新版本候选均未命中：`not_in_rollout`、`release=null`、`update_available=false`；没有比当前更新的有效发布则为 `up_to_date`。
6. 配置加载时完整校验（SemVer、sha256、URL、`download_url` 与 `public_base_url` 同源、`manifest_ttl_seconds`、size、notes、文件存在且大小一致、release_id/版本唯一、`min_compatible_version <= 最高有效发布版本`）；**热加载校验失败保留旧配置并记日志**。

## 2. 信任锚（客户端写死值）

| 项 | 值 |
|---|---|
| `key_id` | `p2p-update-20261228` |
| SPKI SHA-256（base64，客户端固定校验推荐） | `F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=` |
| SPKI SHA-256（hex） | `1747d8814775975fbfa8eef3caafaae321f7faefc67f6b34e8289e8d3e5c58a6` |
| Ed25519 公钥（裸 32 字节 base64） | `05doTgqhWO0ugFz+Ex3PrMWBIgl1zlyapQ/Cf0pRIXU=` |
| Ed25519 公钥（hex） | `d397684e0aa158ed2e805cfe131dcfacc581220975ce5c9aa50fc27f4a512175` |
| 证书 Subject | `CN=P2PRemote Update Server`（自签名，ECDSA P-256，SHA-256） |
| 证书 SAN | `IP:8.163.29.60, DNS:update.p2premote.local, DNS:localhost, IP:127.0.0.1` |
| 证书有效期（UTC） | `2026-12-28T12:24:45Z` ~ `2036-12-25T12:24:45Z`（3650 天） |
| 证书 SHA-256（hex） | `29989e97a09a2f2f94d457c6fa6566c1d73c5cce5b294bfc254b872d8c9bfd66` |

签名对象是 HTTP 响应体的**原始字节**（UTF-8 JSON），客户端应按 `X-P2P-Key-Id` 选择对应公钥，再对 `X-P2P-Signature` 去掉 `ed25519:` 后 base64 解码得到 64 字节签名进行 Ed25519 验签，然后才解析 JSON；`download_url` 仍需 HTTPS + 哈希/大小校验。

> 证书后续换域名时需重新生成证书（SAN 加域名）并更新客户端 SPKI 指纹；Ed25519 密钥轮换需先让客户端同时信任新旧 `key_id`/公钥，再切换服务端（当前服务端单密钥）。

复现证书指纹：
```bash
echo | openssl s_client -connect 127.0.0.1:10443 2>/dev/null \
  | openssl x509 -pubkey -noout | openssl pkey -pubin -outform DER \
  | openssl dgst -sha256 -binary | openssl base64 -A
# F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=
```

## 3. 目录与运行文件

仓库 `server/update/`：
```text
server/update/
├── update-server.js                  HTTPS 服务（清单决议/Ed25519 签名/下载/Range/热加载/限速）
├── update-config.example.json        配置示例（stable/beta、allowlist/percent/deny/mandatory 示例）
├── start-update.bat                  计划任务 P2P-UpdateServer 启动脚本（输出追加 logs\console.log）
├── deploy-update.ps1                 可重复部署：备份 → 语法检查 → 切换 → 装任务/防火墙/ACL → 重启与健康检查
├── watchdog/
│   ├── update-watchdog.ps1           每 2 分钟巡检本机 health + 公网探活 + 证书剩余天数，不健康重启任务
│   └── install-update-hardening.ps1  幂等安装：密钥 ACL、防火墙 P2P-Update、两个计划任务
├── frp/
│   ├── conf-update-tunnel.example.toml  frp TCP 隧道配置追加示例（10443 -> 10443）
│   └── apply-frp-update-tunnel.ps1      备份并追加隧道配置（默认不重启 frpmgr）
├── tools/
│   ├── generate-trust.js             生成自签名证书 + Ed25519 密钥，输出 SPKI 指纹/公钥/key_id
│   ├── verify-response.js            用客户端同样方式校验响应签名、key_id、SPKI 指纹与字段契约
│   └── validate-config.js            只读校验 update-config.json 与发布文件
└── README.md
```

线上 `C:\p2p-update\`：
```text
C:\p2p-update\
├── update-server.js / start-update.bat / deploy-update.ps1 / update-config.json
├── keys\server-cert.pem / server-key.pem / manifest-ed25519.key.pem   # ACL 仅 SYSTEM + Administrators
├── packages\<release_id>\<filename>                                   # 发布的安装包（下载源）
├── watchdog\update-watchdog.ps1 / install-update-hardening.ps1
├── logs\update.log / console.log / update-watchdog.log
├── backup\predeploy-*\ deploy-*\
└── stage\                                                            # 上传暂存目录
```
`.gitignore` 已排除 `server/update/keys/`、`packages/`、`stage/`、`backup/`、`update-config.json`、`*.pem`、`*.key`；仓库不保存任何私钥与线上配置。复核命令：`git check-ignore -v server/update/keys/server-key.pem server/update/keys/manifest-ed25519.key.pem`、`git ls-files | grep -Ei '\.(pem|key|pfx|p12|cer)$'`（应为空）。

## 4. 运营修改（无需重启服务）

配置文件 `C:\p2p-update\update-config.json`，服务每秒检查文件变化（mtime/size），也在每次请求前检查；合法即热加载生效（含 `key_id`/签名密钥路径变更），**非法配置拒绝加载并继续使用旧配置**（`update.log` 记 `CONFIG reload rejected`）。TLS 证书变更需重启任务。

### 4.1 发布/升级新版本

1. 把安装包上传到 `C:\p2p-update\packages\<release_id>\<filename>`；
2. 计算 `size_bytes` 与 `sha256`（小写 hex）：
   ```powershell
   $f = 'C:\p2p-update\packages\win-x64-stable-0.2.7\P2PRemote.App-0.2.7-win-x64.exe'
   (Get-Item $f).Length
   (Get-FileHash $f -Algorithm SHA256).Hash.ToLower()
   ```
3. 编辑 `update-config.json` 的 `channels.<channel>.releases`：新增/更新 `release_id`(唯一)、`version`(SemVer，同频道/平台唯一)、`published_at`、`download_url`（https）、`file`（相对 `packages_dir`）、`size_bytes`、`sha256`、`notes`（≤16KiB）、`mandatory`、`active`、`rollout`（`mode: all|percent|allowlist|none`、`percent`、`allow_install_ids`、`deny_install_ids`）。录入配置前先改 `rollout` 为 `allowlist`/`percent` 灰度，再扩大。
4. 先校验（只读，不启动服务）；测试/灰度阶段可不带参数，**正式发布前必须加 `--production` 确认没有 active 的 `placeholder=true` 发布**：
   ```powershell
   $env:P2P_UPDATE_CONFIG='C:\p2p-update\update-config.json'
   & 'C:\Program Files\nodejs\node.exe' C:\p2p-update\tools\validate-config.js
   & 'C:\Program Files\nodejs\node.exe' C:\p2p-update\tools\validate-config.js --production
   ```
   限速逻辑单测：`node --test server/update/tests/rate-limit.test.js`（覆盖不同 install_id 互不影响、每设备 30 次/分、IP 回退与 trust_proxy）。
5. 原子保存配置（临时文件 + `Move-Item -Force`）；约 1 秒后热加载，日志出现 `CONFIG loaded: ...`。无需重启，进程 PID 不变。
6. 公网验证（隧道打通后）：
   ```bash
   curl -sD - 'https://8.163.29.60:10443/api/update/manifest?install_id=11111111-1111-4111-8111-111111111111&channel=stable&platform=win-x64&current_version=0.2.4' -o manifest.json
   ```

### 4.2 撤回/回退/强制/最低兼容

- 撤回某个版本：把该发布 `active` 置 `false`（保留包文件，避免已开始下载的客户端失败）；或把 `rollout.mode` 改 `none`。客户端只收到 `not_in_rollout` / `up_to_date`；已升级客户端不会自动降级，需发更高修复版本。
- 回退到较低可下发版本：无需服务器特殊操作；高版本灰度未命中会按规则自动继续选择下一个更低候选（见第 7 节 fallback 验证）。
- 强制更新：发布记录 `mandatory: true`（忽略灰度，`forced_reason=release_mandatory`）；或把 `min_compatible_version` 提高到高于当前版本（低于它的客户端忽略灰度强制升级，`forced_reason=below_min_compatible`）。`min_compatible_version` 不得高于该频道/平台最高有效发布版本，否则配置校验失败并保留旧配置。
- 配置回滚：从 `C:\p2p-update\backup\deploy-*\update-config.json` 恢复或恢复上一份配置，等待热加载；或按 4.3 安全重启任务。

### 4.3 安全重启任务

```powershell
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*update-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Stop-ScheduledTask -TaskName 'P2P-UpdateServer' -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-UpdateServer'
Start-Sleep -Seconds 3
curl.exe -sk https://127.0.0.1:10443/api/update/health
```

### 4.4 重新部署代码（可重复）

上传 `server/update/` 文件到 `C:\p2p-update\stage\`（含 `keys\`、`packages\` 时按需），在服务器执行：
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-update\stage\deploy-update.ps1
# 需要覆盖线上配置/轮换密钥时显式加 -ReplaceConfig / -ReplaceKeys
```
脚本会备份现有运行文件到 `C:\p2p-update\backup\deploy-<ts>\`、对 `update-server.js` 做 `node --check`（失败不切换）、保护既有 keys/config（默认不覆盖）、合并 packages、安装任务/防火墙/ACL、只重启 `P2P-UpdateServer` 并等待健康检查。

## 5. 计划任务、看门狗、权限

| 任务 | 账户 | 触发 | 动作 | 关键设置 |
|---|---|---|---|---|
| `P2P-UpdateServer` | SYSTEM（Highest） | 开机启动 | `C:\p2p-update\start-update.bat` | ExecutionTimeLimit=PT0S，失败重启 999 次/1 分钟，IgnoreNew，StartWhenAvailable |
| `P2P-UpdateWatchdog` | SYSTEM（Highest） | 每 2 分钟 | `powershell -File C:\p2p-update\watchdog\update-watchdog.ps1` | ExecutionTimeLimit=PT5M，IgnoreNew |

- Windows 防火墙入站规则 `P2P-Update`：TCP 10443 Allow/Any。
- 看门狗每 2 分钟 `https://127.0.0.1:10443/api/update/health` 探活、记录证书剩余天数（≤30 天告警）、尝试公网 10443 探活（仅诊断，不据此重启）；本机健康失败才杀 `*update-server.js*` 并 `Start-ScheduledTask P2P-UpdateServer`，日志 `C:\p2p-update\logs\update-watchdog.log`。
- 密钥目录 ACL 仅 `NT AUTHORITY\SYSTEM` 与 `BUILTIN\Administrators`（逐文件设置，避免继承被清空导致 SYSTEM EPERM）；日志 `C:\p2p-update\logs\update.log`、`console.log`（>5MB 由看门狗轮转）。
- 不修改 `P2P-AuthServer`、`P2P-RelayServer`、`P2P-FrpWatchdog`、`P2P-PunchServer`、`P2P-PunchWatchdog`、`frpmgr_*` 服务/进程。

## 6. 公网入口现状与替代方案（需用户操作）

现状（2026-12-28 实测）：
- 服务在服务器本机 `https://127.0.0.1:10443` 正常（`health=True`），Windows 防火墙规则已建、监听 `0.0.0.0:10443`。
- 服务器 WLAN 地址 `192.168.1.195`，`frpmgr` 连向 `8.163.29.60:1210`；公网 `8.163.29.60` 仅发布 `10163`(Auth)/`63187`(Relay UDP)/`22266`(SSH)，`10443` 未发布。
- 外部实测：从打洞服务器 47.114.87.165 执行 `curl https://8.163.29.60:10443/...` 失败（curl exit 7）；构建机经代理 CONNECT 返回 502/连接被关闭；服务器本机访问公网 IP 也不通（无 hairpin）；看门狗日志 `public10443=False`。**因此公网 10443 目前不可用，不是服务或防火墙问题，而是 10443 尚未映射到公网入口。**

可用替代方案：
1. **推荐：复用现有 frp 隧道发布 10443（需用户在 frp 服务商控制台操作）**
   - 在 frp 控制台新建一条 **TCP 隧道**：本地 `127.0.0.1:10443` → 远程端口 `10443`，记下控制台生成的隧道 `name`；
   - 上传并执行 `frp/apply-frp-update-tunnel.ps1 -ProxyName <隧道名>`（默认只备份 `C:\p2p-relay\conf1.toml` 并追加 `[[proxies]]`，不重启 frpmgr）；确认维护窗口后加 `-RestartService`，或在 FRP Manager 中重新加载配置。**注意：重载/重启 frpmgr 会短暂中断 Auth/Relay/SSH 现有隧道，请安排窗口；不要手工改其他代理块。**
   - 回滚：恢复 `C:\p2p-relay\backup\conf1.toml.<ts>.bak`，维护窗口重启 frpmgr 服务。
   - 打通后验证：`curl -k https://8.163.29.60:10443/api/update/health` → `{"ok":true,"service":"update","schema_version":1,...}`。
2. **若 8.163.29.60 的云安全组/端口映射由用户直接控制且指向该 Windows 主机**：放行入站 TCP 10443 即可；服务端已监听 0.0.0.0:10443 且防火墙规则已就绪，无需改服务。
3. **临时联调（不面向客户端）**：SSH 本地转发 `ssh -p 22266 -L 10443:127.0.0.1:10443 root@8.163.29.60`，本机 `curl --connect-to 8.163.29.60:10443:127.0.0.1:10443 --cacert <server-cert.pem> https://8.163.29.60:10443/...`；本次部署验证即用此方式完成。

> 客户端默认基址是 `https://8.163.29.60:10443/`；在方案 1/2 完成前，公网客户端会连接失败（超时/被阻断），不会降级 HTTP。

## 7. 测试用示例版本条目（2026-12-28 部署占位）

> 当前 `packages/` 中为 1MiB 级**占位测试载荷**（文件名是 `.exe`，内容为重复文本，不是真实安装包），三条发布均已标 `"placeholder": true`，清单 `release.placeholder=true` 返回该标记；仅用于验证清单/签名/灰度/下载/Range。正式发布前必须替换为真实 `P2PRemote.App.exe`、重算 `size_bytes`/`sha256`、去掉 `placeholder`（或置 false），并确保 `validate-config.js --production` 输出 `CONFIG_VALID_PRODUCTION`。
> 为避免影响真实客户端：`stable` 两个条目均为 `allowlist` 白名单（普通 install_id 返回 `not_in_rollout`，不会下载占位包）；`beta` 条目为强制更新测试（任何切到 beta 的客户端都会收到 `mandatory=true`），正式使用 beta 渠道前请停用/替换该条目。

| release_id | 频道 | 版本 | 灰度/强制 | 文件大小 | SHA-256 |
|---|---|---|---|---|---|
| `win-x64-stable-0.2.6` | stable | 0.2.6 | allowlist `11111111-1111-4111-8111-111111111111` | 1048576 | `f568fc220304d71e6149ee64b4ffe183be9bbec1363f32dc6d0621720b146a60` |
| `win-x64-stable-0.2.5` | stable | 0.2.5 | allowlist `22222222-2222-4222-8222-222222222222` | 1000000 | `319a94d1cb6fa3632b651c8dc38f20d36a748b1546939339bdba8342506760f2` |
| `win-x64-beta-0.2.5` | beta | 0.2.5 | `mandatory=true`，忽略灰度 | 1024000 | `a65c3cfca80fd6f211363f6160ed1e5428e2e76bfe947254021d15592a063696` |

`min_compatible_version`：stable/beta 均为 `0.2.0`；salt：`stable-v1` / `beta-v1`，`salt_version=1`。

示例请求（部署经 SSH 转发后在服务器本机或本机转发端口执行；`-k` 仅本机自签测试用）：
```bash
BASE=https://127.0.0.1:10443
# 灰度命中 -> 0.2.6
curl -sk "$BASE/api/update/manifest?install_id=11111111-1111-4111-8111-111111111111&channel=stable&platform=win-x64&current_version=0.2.4"
# 高版本未命中 -> 回退 0.2.5
curl -sk "$BASE/api/update/manifest?install_id=22222222-2222-4222-8222-222222222222&channel=stable&platform=win-x64&current_version=0.2.4"
# 灰度未命中 -> not_in_rollout
curl -sk "$BASE/api/update/manifest?install_id=33333333-3333-4333-8333-333333333333&channel=stable&platform=win-x64&current_version=0.2.4"
# 强制更新 -> mandatory=true, forced_reason=release_mandatory
curl -sk "$BASE/api/update/manifest?install_id=33333333-3333-4333-8333-333333333333&channel=beta&platform=win-x64&current_version=0.2.4"
# 最低兼容版本触发 -> mandatory=true, forced_reason=below_min_compatible
curl -sk "$BASE/api/update/manifest?install_id=33333333-3333-4333-8333-333333333333&channel=stable&platform=win-x64&current_version=0.1.0"
# 已是最新 -> up_to_date
curl -sk "$BASE/api/update/manifest?install_id=11111111-1111-4111-8111-111111111111&channel=stable&platform=win-x64&current_version=0.2.6"
```

## 8. 回滚

### 8.1 更新服务代码/配置回滚（不影响现有服务）
```powershell
# 选择目标备份目录（deploy-* 含当时运行文件；predeploy-* 为部署前现有服务快照）
$bk = 'C:\p2p-update\backup\deploy-20261228-203301'
Copy-Item "$bk\update-server.js" 'C:\p2p-update\update-server.js' -Force
Copy-Item "$bk\start-update.bat" 'C:\p2p-update\start-update.bat' -Force
Copy-Item "$bk\update-config.json" 'C:\p2p-update\update-config.json' -Force
# watchdog 文件按需从 $bk\watchdog\ 恢复
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*update-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Stop-ScheduledTask -TaskName 'P2P-UpdateServer' -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Start-ScheduledTask -TaskName 'P2P-UpdateServer'
```
仅改配置时直接恢复 `update-config.json` 等待热加载即可。回滚后验证 `update-watchdog.ps1 -CheckOnly` 与日志。

### 8.2 完全移除更新服务（如需）
```powershell
Stop-ScheduledTask -TaskName 'P2P-UpdateServer' -ErrorAction SilentlyContinue
Stop-ScheduledTask -TaskName 'P2P-UpdateWatchdog' -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'P2P-UpdateServer' -Confirm:$false
Unregister-ScheduledTask -TaskName 'P2P-UpdateWatchdog' -Confirm:$false
Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
  Where-Object { $_.CommandLine -like '*update-server.js*' } |
  ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Remove-NetFirewallRule -DisplayName 'P2P-Update' -ErrorAction SilentlyContinue
# 确认无需保留后：Remove-Item C:\p2p-update -Recurse -Force
```
如已按第 6 节添加 frp 隧道：恢复 `conf1.toml` 备份并在维护窗口重启 `frpmgr_6e73acdbedc1054aaf63e94897ec04ac`。以上操作不涉及 `C:\p2p-relay`、`C:\p2p-punch` 业务文件与任务。

## 9. 证书到期与密钥轮换

- 看门狗每天记录 `certDays=...`，≤30 天写 `WARN`；证书有效期 10 年（至 2036-12-25）。
- 轮换步骤：`tools/generate-trust.js` 生成新证书/密钥 → 发布支持新 `key_id`/公钥（或同时信任新旧）的客户端 → 服务端以 `deploy-update.ps1 -ReplaceKeys -ReplaceConfig` 切换并在维护窗口重启 `P2P-UpdateServer` → 验证新指纹与签名 → 旧私钥备份按安全要求清理。仅换证书（同 Ed25519 密钥）只需更新客户端 SPKI 指纹。

## 10. 发布新版本（自动轮换：只保留最新版 + 上一版回退）

**发布契约**：更新服务器每个 channel 物理只保留两个版本包——最新版（active，灰度 100%）+ 上一版（自动停用，作回退目标）；更旧的包目录与配置条目由脚本自动删除。发布后同步上传 GitHub Release。

### 10.1 服务器侧（一条命令）
```powershell
node C:\p2p-update\tools\apply-new-release.js `
  --channel stable --platform win-x64 --version 0.2.8 `
  --file C:\path\to\P2PRemote.App-0.2.8-win-x64.exe `
  --notes-file C:\path\notes.md
```
脚本行为：备份 config → 复制 exe 进 packages 并计算 sha256/size → 新条目插入头部（active=true, percent=100）→ 只保留最新 + 上一版（上一版自动 active=false）→ 物理删除更旧的包目录 → 结构自检后写回（热加载约 1 秒）。失败时不动现有 config（退出码非 0）。

### 10.2 发布后验证
```powershell
node C:\p2p-update\tools\validate-config.js
curl.exe -sk "https://127.0.0.1:10443/api/update/manifest?channel=stable&platform=win-x64&current_version=<上一版>&install_id=<测试ID>"
```
期望：`update_available:true`、`latest_version` 为新版本、灰度 `eligible:true`。

### 10.3 GitHub 侧（自动化）
`scripts/release/release.sh` 负责：从 csproj 读版本 → 构建单文件 → 打 annotated tag → 生成说明 → 上传 Release 资产（`GH_TOKEN` 必需，资产命名 `P2PRemote.App.exe`）。同版本 tag 已存在时禁止重发。
