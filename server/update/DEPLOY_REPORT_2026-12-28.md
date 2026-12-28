# 更新清单服务部署与验证报告（2026-12-28）

## 0. 结论摘要

1. **已交付并部署**：独立 HTTPS 更新服务 `C:\p2p-update\update-server.js`（纯 Node.js 标准库、零依赖），监听 `0.0.0.0:10443`；计划任务 `P2P-UpdateServer`（SYSTEM/开机/PT0S/失败重启）+ `P2P-UpdateWatchdog`（每 2 分钟巡检）；防火墙 `P2P-Update` TCP 10443；密钥目录 ACL 仅 SYSTEM/Administrators。未修改 Auth/Relay/Punch 任何文件、数据、任务与 frpmgr。
2. **接口与信任契约已实测通过**：`/api/update/manifest`、`/api/update/health`、`/download/<release_id>/<filename>`（Content-Length + Range 206）全部正常；Ed25519 签名对原样响应体字节验证通过（Node `crypto.verify` 与仓库客户端 `src/P2PRemote.Session/Lan/Ed25519.cs` 两种方式均通过，篡改被拒）；SPKI 指纹与证书一致；灰度未命中 `not_in_rollout`、回退较低版本、强制更新 `mandatory=true`、最低兼容版本触发 `below_min_compatible`、下载 SHA-256 一致、429+Retry-After、热加载无需重启（PID 不变）全部实测通过。
3. **公网 10443 当前被挡住（需用户操作）**：`8.163.29.60` 是现有 frp 入口（frpmgr 连接 `8.163.29.60:1210`），现有公网端口仅 `10163`（Auth）/`63187`（Relay UDP）/`22266`（SSH），未发布 `10443`。实测从打洞服务器 47.114.87.165 与构建机均连不上 `8.163.29.60:10443`，服务本身在服务器本机 `127.0.0.1:10443` 正常（`health=True`，证书剩余 3649 天）。**验证经 SSH 本地转发（`127.0.0.1:10443 -> 服务器 127.0.0.1:10443`）对已部署服务完成。** 需用户在 frp 控制台新增 TCP 隧道 `127.0.0.1:10443 -> 远程 10443` 后按第 4 节应用（或由用户放行 10443 端口映射）。
4. **回滚路径**：部署前快照 `C:\p2p-update\backup\predeploy-20261228-202720\`，每次部署前备份 `C:\p2p-update\backup\deploy-20261228-202841|203129|203301|204017\`。完整移除/回滚命令见 [README.md](README.md) 第 8 节；不影响 `C:\p2p-relay`、`C:\p2p-punch` 及 frpmgr。

## 1. 交付产物（已入库 `server/update/`）

| 文件 | 说明 |
|---|---|
| `server/update/update-server.js` | HTTPS 服务：清单决议、Ed25519 签名、下载/Range、热加载、限速、错误码 |
| `server/update/update-config.example.json` | 配置示例（stable/beta、allowlist/percent/deny/mandatory） |
| `server/update/start-update.bat` | 计划任务启动脚本（输出追加 `logs\console.log`） |
| `server/update/deploy-update.ps1` | 可重复部署：备份、语法检查、切换、装任务/防火墙/ACL、重启与健康等待 |
| `server/update/watchdog/update-watchdog.ps1` | 每 2 分钟 health 巡检、证书剩余天数、自愈重启 |
| `server/update/watchdog/install-update-hardening.ps1` | 幂等安装任务/防火墙/密钥 ACL |
| `server/update/frp/conf-update-tunnel.example.toml` | frp 10443 隧道追加示例（占位符） |
| `server/update/frp/apply-frp-update-tunnel.ps1` | 备份+追加隧道配置（默认不重启 frpmgr） |
| `server/update/tools/generate-trust.js` | 生成自签证书 + Ed25519 密钥，输出信任锚 |
| `server/update/tools/verify-response.js` | 客户端同样方式验签/key_id/SPKI pin/字段契约 |
| `server/update/tools/validate-config.js` | 只读校验配置与发布文件 |
| `server/update/README.md` | 契约、运营、部署、回滚、信任锚、验证示例 |

## 2. 信任锚（客户端写死）

| 项 | 值 |
|---|---|
| Manifest 基址（客户端默认） | `https://8.163.29.60:10443/`（公网待打通，见第 4 节） |
| 健康检查 URL | `https://8.163.29.60:10443/api/update/health`（本机 `https://127.0.0.1:10443/api/update/health`） |
| `key_id` | `p2p-update-20261228` |
| SPKI SHA-256（base64） | `F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=` |
| SPKI SHA-256（hex） | `1747d8814775975fbfa8eef3caafaae321f7faefc67f6b34e8289e8d3e5c58a6` |
| Ed25519 公钥（32 字节裸公钥 base64） | `05doTgqhWO0ugFz+Ex3PrMWBIgl1zlyapQ/Cf0pRIXU=` |
| Ed25519 公钥（hex） | `d397684e0aa158ed2e805cfe131dcfacc581220975ce5c9aa50fc27f4a512175` |
| 证书 | 自签名 ECDSA P-256；Subject `CN=P2PRemote Update Server`；SAN `IP:8.163.29.60, DNS:update.p2premote.local, DNS:localhost, IP:127.0.0.1`；有效期 2026-12-28T12:24:45Z ~ 2036-12-25T12:24:45Z；证书 SHA-256 `29989e97a09a2f2f94d457c6fa6566c1d73c5cce5b294bfc254b872d8c9bfd66` |

> 说明：当前仓库 commit `2756bc3` 的 `UpdateClient.cs` 已按 schema v1 解析 `release{...}`/`latest_version`/`reason`/`mandatory`/`min_compatible_version`，但未见 SPKI/Ed25519 校验代码（由客户端/开发侧接入上述信任锚）。服务端已按约定在每次 200 清单响应返回 `X-P2P-Signature: ed25519:<base64>` 与 `X-P2P-Key-Id`，签名对象为原样响应体字节。

## 3. 部署记录（8.163.29.60）

1. **变更前备份**：`C:\p2p-update\backup\predeploy-20261228-202720\` 保存 `P2P-AuthServer/P2P-RelayServer/P2P-FrpWatchdog` 任务 XML、`C:\p2p-relay` 的 `auth-server.js/relay-server.js/start-*.bat/conf1.toml/data.json` 副本与 SHA-256 清单。
2. **生成信任材料**：`node server/update/tools/generate-trust.js --out-dir /tmp/p2p-update-keys ... --key-id p2p-update-20261228`；私钥仅上传服务器（本地临时私钥副本验证后删除），仓库无任何私钥。
3. **上传与部署**：上传 stage 至 `C:\p2p-update\stage\`，执行 `powershell -NoProfile -ExecutionPolicy Bypass -File C:\p2p-update\stage\deploy-update.ps1`：
   - `node --check` 语法检查通过后切换 `update-server.js`/`start-update.bat`/watchdog；
   - 首次部署安装 keys（ACL 收紧到 SYSTEM + Administrators）与 `update-config.json`、合并 packages；
   - 创建防火墙规则 `P2P-Update`（Inbound TCP 10443 Allow/Any）；
   - 创建任务 `P2P-UpdateServer`（SYSTEM Highest，AtStartup，`ExecutionTimeLimit=PT0S`，`RestartCount=999/PT1M`，`IgnoreNew`，`StartWhenAvailable`）与 `P2P-UpdateWatchdog`（SYSTEM Highest，每 2 分钟，`ExecutionTimeLimit=PT5M`，`IgnoreNew`）。
4. **部署中问题与修复**：首次任务启动 `LastTaskResult=1`，`console.log` 报 `EPERM opening keys\manifest-ed25519.key.pem`。根因：`icacls keys /inheritance:r ... /T` 在文件上留下空 DACL，SYSTEM 无法读取。已修复 `install-update-hardening.ps1` 为逐文件显式授权，重新部署后 `P2P-UpdateServer` Running（最终 node PID 19124；补充 tools/frp 后的部署备份 `deploy-20261228-204017`），`https://127.0.0.1:10443/api/update/health` 200；部署后的 `tools/validate-config.js` 输出 `CONFIG_VALID` 与三发布摘要。
5. **部署后状态**：
   - 任务：`P2P-AuthServer Running`、`P2P-RelayServer Running`、`P2P-FrpWatchdog Ready`、`P2P-UpdateServer Running`、`P2P-UpdateWatchdog Ready`（周期运行）。
   - 既有文件哈希与变更前完全一致（`auth-server.js 31785 2805D18C...`、`relay-server.js 4341 B656A392...`、`data.json 8242 00636F84...`、`conf1.toml`/`start-*.bat` 一致）；既有 node 进程 PID 未变（Auth 860、Relay 16868）；frpmgr 进程未重启（PID 5556/7832 启动时间未变）；`frp-watchdog.ps1 -CheckOnly` 全部 True；本机 Auth 8080 返回 404 存活。
   - 密钥目录 ACL：`BUILTIN\Administrators:(OI)(CI)(F)`、`NT AUTHORITY\SYSTEM:(OI)(CI)(F)`；手动测试验证 key 文件对 SYSTEM 可读。

## 4. 公网 10443 阻塞证据与用户待办

| 测试 | 命令/位置 | 结果 |
|---|---|---|
| 打洞服务器直连公网 10443 | 47.114.87.165：`curl.exe -sk https://8.163.29.60:10443/api/update/health` | `HTTP=000 EXIT=7`（连接失败） |
| 构建机经代理 | `curl https://8.163.29.60:10443/api/update/health` | CONNECT 后 TLS EOF（或 502），未到达服务 |
| 服务器访问自身公网 IP | `curl https://8.163.29.60:10443/api/update/health` | `CURLEXIT=7`（WLAN 192.168.1.195 经 NAT/frp，无 hairpin） |
| 服务器本机回环 | `curl -sk https://127.0.0.1:10443/api/update/health` | `200 {"ok":true,"service":"update","schema_version":1,...}` |
| 看门狗日志 | `C:\p2p-update\logs\update-watchdog.log` | `CHECK health=True public10443=False certDays=3649 certOk=True` |
| 控制参照 | `curl http://8.163.29.60:10163/` | `404`（既有 frp 映射端口正常） |

结论：`8.163.29.60` 为现有 frp 入口节点，当前只发布 `10163/63187/22266`；`10443` 未映射。需要用户执行以下任一方案：

- **方案 A（推荐，复用现有 frp）**：在 frp 服务商控制台新建 TCP 隧道：本地 `127.0.0.1:10443` → 远程 `10443`；把控制台生成的隧道名称传给 `C:\p2p-update\frp\apply-frp-update-tunnel.ps1`（先上传该脚本与 `conf-update-tunnel.example.toml` 到服务器；脚本默认只备份 `C:\p2p-relay\conf1.toml` 并追加 `[[proxies]]`、不重启 frpmgr）；在维护窗口加 `-RestartService` 或在 FRP Manager 重新加载配置（会短暂中断 10163/63187/22266，请安排窗口）。回滚：恢复 `C:\p2p-relay\backup\conf1.toml.<ts>.bak` 并重启 frpmgr。
- **方案 B（若 8.163.29.60 云安全组/端口映射由用户直接控制且指向该主机）**：放行入站 TCP 10443。服务端已监听 `0.0.0.0:10443` 且防火墙 `P2P-Update` 已就绪，无需重启服务。
- **临时联调（已验证方式）**：`ssh -p 22266 -L 10443:127.0.0.1:10443 root@8.163.29.60`，本机用 `curl --connect-to 8.163.29.60:10443:127.0.0.1:10443 --cacert server-cert.pem https://8.163.29.60:10443/...`。

打通后验证：`curl -k https://8.163.29.60:10443/api/update/health` 应返回 `{"ok":true,"service":"update","schema_version":1,...}`。

## 5. 验证证据摘要

### 5.1 已部署服务（经 SSH 本地转发访问 8.163.29.60:10443，TLS 主机名按 8.163.29.60 校验）

执行脚本 `/tmp/p2p-update-local/verify-deployed.sh`（`curl --connect-to 8.163.29.60:10443:127.0.0.1:10443 --cacert server-cert.pem`），结果摘要：

| 用例 | 输出摘要 |
|---|---|
| `GET /api/update/health` | `health_http=200`；`{"ok":true,"service":"update","schema_version":1,"key_id":"p2p-update-20261228",...}` |
| stable 白名单命中（install_id `11111111-...`, cur 0.2.4） | `200`；`reason=update_available, update_available=true, mandatory=false, release=win-x64-stable-0.2.6, rollout{bucket=1,allowlisted=true}` |
| 高版本未命中→回退（`22222222-...`, stable, cur 0.2.4） | `200`；`reason=update_available, release=win-x64-stable-0.2.5`（0.2.6 未命中自动回退到 0.2.5） |
| 灰度未命中（`33333333-...`, stable, cur 0.2.4） | `200`；`reason=not_in_rollout, update_available=false, latest_version=0.2.6, release=null, rollout{bucket=53,eligible=false}` |
| 强制更新（beta, cur 0.2.4） | `200`；`reason=update_available, mandatory=true, forced_reason=release_mandatory, release=win-x64-beta-0.2.5` |
| 最低兼容版本（stable, cur 0.1.0） | `200`；`reason=update_available, mandatory=true, forced_reason=below_min_compatible, release=win-x64-stable-0.2.6`（忽略灰度） |
| 已是最新（stable, cur 0.2.6） | `200`；`reason=up_to_date, update_available=false, release=null` |
| 签名校验（hit / mandatory） | `verify-response.js`：`SIGNATURE_OK`、`KEY_ID_OK=p2p-update-20261228`、`CERT_SPKI_SHA256_BASE64=F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=`、`SPKI_PIN_OK`、`CONTRACT_OK` |
| 客户端 Ed25519 验签（仓库 `Ed25519.cs`） | 对已部署响应体：`CLIENT_ED25519_VERIFY_OK=True`、`CLIENT_ED25519_TAMPER_REJECTED=True`、`BODY_SHA256=8edea7d120ef4f8fef833fd6e9b5191a7c0727207e6a5000fe2db806a98e005b` |
| 下载 `win-x64-stable-0.2.6` | `200`；`bytes=1048576`，`Content-Length: 1048576`，`sha256=f568fc220304d71e6149ee64b4ffe183be9bbec1363f32dc6d0621720b146a60` == 清单 `release.sha256`/`size_bytes` |
| Range `100-199` | `206`；`bytes=100`；`Content-Range: bytes 100-199/1048576`；与本地下载切片 `range_bytes_match=true` |
| 错误码 | 缺参 `400 invalid_query`；非法平台 `400 unsupported_platform`；未知频道 `400 unknown_channel`；非法版本 `400 invalid_version`；非法 install_id `400 invalid_query`；POST `405 method_not_allowed`；未知路径 `404 not_found` |
| 条件请求 | `If-None-Match` 命中返回 `304 Not Modified` |
| 证书 SPKI（openssl 实连） | `F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=`（与信任锚一致） |
| 配置热加载 | 重写 `update-config.json` 内容触发 mtime 变化：日志新增 `CONFIG loaded: channels=stable,beta releases=3 ...`，`pid_before=9724 pid_after=9724`（未重启；该 PID 为当时进程，补充 tools/frp 部署后最终 PID 19124） |

已部署响应头样例：
```text
HTTP/1.1 200 OK
X-Content-Type-Options: nosniff
Referrer-Policy: no-referrer
Content-Type: application/json; charset=utf-8
Content-Length: 861
X-P2P-Signature: ed25519:d8NmSI6IFoNabU44Nj9HHqiXqTtbYRqtpUKtYH9l77zpQl69yWXMLDnlzaNWpZMWBPTfLYbZeepgvZ3t+gaYCg==
X-P2P-Key-Id: p2p-update-20261228
Cache-Control: private, max-age=60, must-revalidate
ETag: "u1-920b0c32e945c8f1f7bc54916a28eb1f"
```

### 5.2 本机临时实例补充验证（Linux，`update-server.js` 端口 18443/18445/18446/18447）

使用临时配置/密钥与已部署同一份源码，补充验证部署环境不易覆盖的边界：

- **429 限速**（`P2P_UPDATE_RATE_MAX=3`）：连续 4 次清单请求 → `statuses=200,200,200,429`，`Retry-After=60`，体 `{"ok":false,"error":"too many requests","error_code":"rate_limited","retry_after":60}`。
- **热加载与非法配置保护**：同进程 `same_pid=1970`；改配置后由 0.2.6 切到 0.2.5；写入非法 JSON 后仍返回旧配置 `0.2.5`（`hot-log-reject=true`）；恢复配置后回到 0.2.6。
- **percentage 灰度与 deny 优先**：salt `stable-v1`，id `1111...` bucket=1 命中 percent 20 → 0.2.6；id `3333...` bucket=53 未命中 → `not_in_rollout`；把 `1111...` 加入 `deny_install_ids` 后 `eligible=false denied=true` → `not_in_rollout`（deny 覆盖命中）。
- **无发布/强制不可用**：空发布池 → `200 reason=no_release latest_version=null release=null`；`min_compatible_version` 高于当前且无发布 → `503 {"ok":false,"error":"no release satisfies min_compatible_version","error_code":"release_unavailable","retry_after":30}`（带 `Retry-After: 30`）。
- **域名与迭代**：stable 命中返回 0.2.6；`up_to_date`/304/错误码/A-B 均与部署环境一致。

### 5.3 复现命令（摘要）

```bash
# 本机生成信任材料（示例；实际私钥只在服务器）
node server/update/tools/generate-trust.js --out-dir /tmp/p2p-update-keys \
  --common-name "P2PRemote Update Server" \
  --san "IP:8.163.29.60,DNS:update.p2premote.local,DNS:localhost,IP:127.0.0.1" \
  --days 3650 --key-id p2p-update-20261228

# SSH 本地转发后验收（公网 10443 打通后去掉 --connect-to/改为直连即可）
ssh -p 22266 -L 10443:127.0.0.1:10443 root@8.163.29.60
curl -sS --noproxy '*' --connect-to 8.163.29.60:10443:127.0.0.1:10443 \
  --cacert /tmp/p2p-update-keys/server-cert.pem -D hit.headers -o hit.body \
  'https://8.163.29.60:10443/api/update/manifest?install_id=11111111-1111-4111-8111-111111111111&channel=stable&platform=win-x64&current_version=0.2.4'

node server/update/tools/verify-response.js --body hit.body --headers hit.headers \
  --public-key '05doTgqhWO0ugFz+Ex3PrMWBIgl1zlyapQ/Cf0pRIXU=' \
  --key-id 'p2p-update-20261228' \
  --cert server-cert.pem --spki-sha256 'F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY='

# openssl 实测 SPKI 指纹
echo | openssl s_client -connect 127.0.0.1:10443 2>/dev/null | openssl x509 -pubkey -noout \
  | openssl pkey -pubin -outform DER | openssl dgst -sha256 -binary | openssl base64 -A
```

## 6. 测试用示例版本条目（部署当前值）

| release_id | 频道 | 版本 | 灰度/强制 | 文件 | size_bytes | sha256 |
|---|---|---|---|---|---|---|
| `win-x64-stable-0.2.6` | stable | 0.2.6 | allowlist `11111111-1111-4111-8111-111111111111` | `win-x64-stable-0.2.6/P2PRemote.App-0.2.6-win-x64.exe` | 1048576 | `f568fc220304d71e6149ee64b4ffe183be9bbec1363f32dc6d0621720b146a60` |
| `win-x64-stable-0.2.5` | stable | 0.2.5 | allowlist `22222222-2222-4222-8222-222222222222` | `win-x64-stable-0.2.5/P2PRemote.App-0.2.5-win-x64.exe` | 1000000 | `319a94d1cb6fa3632b651c8dc38f20d36a748b1546939339bdba8342506760f2` |
| `win-x64-beta-0.2.5` | beta | 0.2.5 | `mandatory=true`（忽略灰度） | `win-x64-beta-0.2.5/P2PRemote.App-0.2.5-beta-win-x64.exe` | 1024000 | `a65c3cfca80fd6f211363f6160ed1e5428e2e76bfe947254021d15592a063696` |

> 上述三个 `.exe` 是 **1MiB 级占位测试载荷**（重复文本，非真实安装器），仅用于本次清单/签名/下载/Range 验收。`stable` 条目均白名单限制（普通 install_id 返回 `not_in_rollout`，不会下载占位包）；`beta` 的 `win-x64-beta-0.2.5` 为强制更新测试条目，正式启用 beta 前请替换/停用。

## 7. 回滚与清理

- 撤回/回滚测试条目：编辑 `C:\p2p-update\update-config.json` 将对应 `active` 设为 `false`（或从 `releases` 移除），约 1 秒热加载生效；无需重启，不影响其他服务。
- 回滚服务代码/配置：从 `C:\p2p-update\backup\deploy-20261228-203301\`（或 `203129`/`202841`）恢复文件并按 README 4.3 重启 `P2P-UpdateServer`；完整移除见 README 8.2。
- 若后续按方案 A 添加了 frp 隧道：恢复 `C:\p2p-relay\backup\conf1.toml.<ts>.bak` 并在维护窗口重启 frpmgr；再由用户确认是否保留/回退。
- 本地构建机临时私钥副本（`/tmp/p2p-update-keys/server-key.pem`、`manifest-ed25519.key.pem`）在验收后删除；服务器 `C:\p2p-update\keys` ACL 仅 SYSTEM + Administrators。

## 8. 补丁：expires_at（防重放 fail closed 修复，2026-12-28）

### 8.1 变更内容

- 所有 200 清单响应（`update_available` / `not_in_rollout` / `up_to_date` / `mandatory` / `below_min_compatible`）与 `/api/update/health` 的响应体在签名覆盖范围内新增 `expires_at`（ISO-8601 UTC，`expires_at = issued_at + service.manifest_ttl_seconds`，默认 300 秒，可配置 1..86400，环境变量 `P2P_UPDATE_TTL_SECONDS` 可临时覆盖）。
- 签名仍对原样发送的响应体字节计算（先定稿含 `expires_at` 的 `Buffer`，Ed25519 签名后直接写出）。
- **ETag/304 与 expires_at 的取舍**：ETag 改为对完整响应体（含 `issued_at`/`expires_at`）计算。304 仅在同一毫秒内容字节完全一致时命中，此时缓存的 body 本身含新鲜 `expires_at` 且签名有效，不会出现 304 复用旧 body 导致客户端用过期 `expires_at` fail closed；代价是跨时间请求通常返回 200（清单约 1KB，可接受）。
- `download_url` 配置校验新增同源约束：必须与 `service.public_base_url` 协议+主机+端口一致（生产 `https://8.163.29.60:10443`），避免客户端 pin 覆盖不到下载主机；不同源配置加载会被拒绝并保留旧配置。
- 工具 `tools/verify-response.js` 增加 `expires_at` 校验与 health 模式校验（`HEALTH_CONTRACT_OK`）；`update-config.example.json` 增加 `manifest_ttl_seconds: 300`。

### 8.2 部署与热加载记录

- 备份：`C:\p2p-update\backup\deploy-20261228-205310\`（第一次补丁代码部署前快照）；`C:\p2p-update\backup\update-config.json.20261228-205332.bak`（写入 `manifest_ttl_seconds=300` 前配置备份）；`C:\p2p-update\backup\deploy-20261228-205352\`（health 响应补 `expires_at` 部署前快照）。
- 配置热加载：向 `update-config.json` 写入 `manifest_ttl_seconds=300` 后 2 秒内日志出现 `CONFIG loaded: ...`，进程 PID 前后均为 `15272`（未重启）。
- 代码更新（`update-server.js`）需重启 Node 进程，按部署脚本备份+`node --check`+切换+重启；最终 `P2P-UpdateServer` Running（PID `2240`），`P2P-UpdateWatchdog` Ready；密钥/配置未替换。
- 公网 10443 阻塞状况未变（仍待用户新增 frp 隧道或放行端口映射）；以下验证经 SSH 本地转发对已部署服务完成。

### 8.3 验证输出摘要（已部署服务，经 SSH 转发）

| 响应 | expires_at 检查 | 签名校验（verify-response.js / 客户端 Ed25519.cs） |
|---|---|---|
| `GET /api/update/health` | `200`；`issued_at=2026-12-28T12:54:19.486Z`，`expires_at=2026-12-28T12:59:19.486Z`（ttl=300s，未来 299s） | `SIGNATURE_OK`、`KEY_ID_OK=p2p-update-20261228`、`SPKI_PIN_OK`、`HEALTH_CONTRACT_OK`；`CLIENT_ED25519_VERIFY_OK=True`、篡改拒绝 `True` |
| 灰度未命中（install `33333333-...`, stable, cur 0.2.4） | `reason=not_in_rollout`、`release=null`；`issued_at=12:54:20.416Z`，`expires_at=12:59:20.416Z`（ttl=300s，future=true） | `SIGNATURE_OK`、`KEY_ID_OK`、`SPKI_PIN_OK`、`CONTRACT_OK`；`CLIENT_ED25519_VERIFY_OK=True` |
| 强制条目（install `33333333-...`, beta, cur 0.2.4） | `reason=update_available`、`mandatory=true`、`forced_reason=release_mandatory`、`release=win-x64-beta-0.2.5`；`issued_at=12:54:20.925Z`，`expires_at=12:59:20.925Z`（ttl=300s，future=true） | `SIGNATURE_OK`、`KEY_ID_OK`、`SPKI_PIN_OK`、`CONTRACT_OK`；`CLIENT_ED25519_VERIFY_OK=True` |
| 灰度命中（install `11111111-...`, stable, cur 0.2.4） | `release=win-x64-stable-0.2.6`，`download_url=https://8.163.29.60:10443/download/...`，`expires_at` ttl=300s，future=true | `SIGNATURE_OK`、`KEY_ID_OK`、`SPKI_PIN_OK`、`CONTRACT_OK` |

- `validate-config.js`：`CONFIG_VALID`；部署配置 `public_base_url=https://8.163.29.60:10443`、`manifest_ttl_seconds=300`；三条发布 `download_origin=https://8.163.29.60:10443 same_origin=True`。
- 本地临时实例（端口 18448，TTL=120）：hit/miss/mandatory 三者 `expires_at` 均存在、ttl=120s、签名与契约校验通过；`download_url` 改为 `https://github.com/...` 的配置被拒绝（`FATAL ... 必须与 service.public_base_url 同源`，exit 1）；跨时间条件请求返回 200 与新 ETag（避免 304 旧体）。

## 9. 补丁：限速键、占位包标记与密钥排除复核（2026-12-28）

### 9.1 变更内容

- **限速键改为 install_id 优先**：
  - `install_id` 合法（UUID 或 32-hex，统一小写）时使用独立设备桶 `device:<install_id>`，默认 `service.device_rate_limit_per_min=30`（每设备 30 次/分，不同 install_id 互不影响）；
  - 缺省/非法时回退来源 IP 桶 `ip:<source>`，默认 `service.rate_limit_per_min=60`；仅当 `service.trust_proxy=true` 时取 `X-Forwarded-For` 首项，否则用 socket 地址（frp 后为 127.0.0.1，但正常清单请求带 install_id，不再形成全局 60 次/分误伤）；
  - 429 日志只记录 `key_type=device|ip` 与 `retry_after`，不写 install_id；`device_rate_limit_per_min` / `rate_limit_per_min` 均可用环境变量 `P2P_UPDATE_DEVICE_RATE_MAX` / `P2P_UPDATE_RATE_MAX` 临时覆盖；
  - 新增单测 `server/update/tests/rate-limit.test.js`（`node --test`）：不同 install_id 互不影响、每设备 30 次/分、IP 回退、`trust_proxy` 控制 `X-Forwarded-For`、32-hex install_id 归一。
- **非生产占位包标记/校验**：
  - 发布配置新增 `placeholder: true|false`（默认 false），清单 `release.placeholder` 返回该标记（兼容旧客户端忽略未知字段）；
  - `update-server.js` 对 `stable` 渠道硬校验：`placeholder=true` 必须 `mandatory=false` 且 `rollout.mode=allowlist` 且 `allow_install_ids` 非空，否则配置加载失败并保留旧配置；加载到 active 占位发布时日志输出 `WARN non-production placeholder release(s) active: ...`；
  - `tools/validate-config.js` 输出每条发布 `placeholder=...` 与 `WARN_PLACEHOLDER_ACTIVE=...`；新增 `--production` 模式，遇到任何 active 的 `placeholder=true` 发布输出 `CONFIG_INVALID_PRODUCTION...` 并退出码 1，阻断误把占位包当正式版本发布；
  - README 正式发布流程要求先执行 `validate-config.js --production`（输出 `CONFIG_VALID_PRODUCTION`）。
- **密钥目录排除复核**：
  - `git check-ignore -v` 显示 `server/update/keys/server-cert.pem`、`server-key.pem`、`manifest-ed25519.key.pem` 命中 `.gitignore:13 server/update/keys/`；`update-config.json`、`packages/`、`backup/`、`logs/` 同样被忽略；
  - `git ls-files | grep -Ei '\.(pem|key|pfx|p12|cer)$'` 为空；`git ls-files server/update | grep -E 'keys|packages|update-config.json$'` 为空；仓库无真实私钥/证书（仅 `git grep "BEGIN .*PRIVATE KEY|BEGIN CERTIFICATE"` 命中检测器正则/测试字符串与 watchdog PEM 解析正则）。

### 9.2 部署记录（8.163.29.60）

- 备份：`C:\p2p-update\backup\deploy-20261228-210234\`（代码部署前快照）、`C:\p2p-update\backup\update-config.json.20261228-210254.bak`（写 `device_rate_limit_per_min=30` 与三条 `placeholder=true` 前配置备份）。
- 代码更新（限速/占位校验/告警）按部署脚本做 `node --check` 后切换并重启 `P2P-UpdateServer`，当前 PID `18640`；配置变更通过热加载生效：日志刷新 `CONFIG loaded` 并输出 `WARN non-production placeholder release(s) active: stable/win-x64-stable-0.2.6, stable/win-x64-stable-0.2.5, beta/win-x64-beta-0.2.5 (run validate-config.js --production before formal release)`，热加载前后 PID 均为 `18640`。
- 任务状态：`P2P-UpdateServer Running`、`P2P-UpdateWatchdog Ready`；未触碰 Auth/Relay/Punch 与 GPU 机。

### 9.3 验证输出摘要

- 本机单测：`node --test server/update/tests/rate-limit.test.js` → `tests 2 / pass 2 / fail 0`（`不同 install_id 互不影响，每设备 30 次/分`、`缺省 install_id 回退来源 IP；仅 trust_proxy=true 才使用 X-Forwarded-For`）。
- 已部署服务（经 SSH 转发）：
  - 健康检查 `200`，`issued_at/expires_at` 相差 300s、future=true，`SIGNATURE_OK`、`KEY_ID_OK`、`SPKI_PIN_OK`、`HEALTH_CONTRACT_OK`；
  - 灰度命中：`release=win-x64-stable-0.2.6`、`placeholder=true`、`expires_at` future=true，`SIGNATURE_OK`/`SPKI_PIN_OK`/`CONTRACT_OK`；
  - 灰度未命中：`reason=not_in_rollout`、`release=null`，`SIGNATURE_OK`/`CONTRACT_OK`；
  - 强制条目：`mandatory=true`、`release=win-x64-beta-0.2.5`、`placeholder=true`，`SIGNATURE_OK`/`CONTRACT_OK`；
  - 限速实测（设备 A `aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa`）：前 30 次 `200`，第 31 次及后续 `429`，响应头 `Retry-After: 41`，体 `{"ok":false,"error":"too many requests","error_code":"rate_limited","retry_after":41}`；随后设备 B `bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb` 请求 `200`（`reason=not_in_rollout`），证明不同 install_id 互不影响；日志仅记 `MANIFEST rate_limited key_type=device retry_after=41`，无 install_id 明文。
- 配置校验：默认模式 `CONFIG_VALID` + `WARN_PLACEHOLDER_ACTIVE=stable/win-x64-stable-0.2.6,stable/win-x64-stable-0.2.5,beta/win-x64-beta-0.2.5`（exit 0）；`--production` 模式 `CONFIG_INVALID_PRODUCTION: active placeholder releases are not allowed for production: ...`（exit 1）；配置为 `rate_limit_per_min=60 device_rate_limit_per_min=30 manifest_ttl_seconds=300 trust_proxy=false`。
