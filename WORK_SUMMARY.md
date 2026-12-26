# P2PRemote 服务端入库与跨账号密码授权 — 工作总结（2026-12-26）

## 1. 任务范围与完成情况

| 任务项 | 状态 | 产出/结果 |
|---|---|---|
| 导出三份服务端源码与部署/计划任务/巡检脚本到 `server/` | 完成 | `server/auth/`、`server/relay/`、`server/punch/`（含 watchdog、加固安装脚本、脱敏 frp 示例） |
| 清理源码敏感值 | 完成 | 无 SSH 密码、账号密码、frp 令牌/隧道名入库；frp 配置改为占位符示例；`.gitignore` 排除运行时 `data.json`/日志/备份 |
| 设计并实现跨账号「设备码+密码」授权 | 完成 | 设置/更新连接密码（scrypt 加盐哈希）、申请短时票据、票据校验、限速与失败锁定、审计（无密码明文） |
| Punch connect 校验授权 | 完成 | 同账号免密保持；跨账号必须携带有效票据，Punch 回调 Auth `/api/ticket/verify` 校验，另加 connect 限速 |
| 部署并自测 | 完成 | Auth 部署到 8.163.29.60，Punch 部署到 47.114.87.165；公网 API/UDP 联调与原有功能回归全部通过 |
| 协议与部署文档 | 完成 | `server/PROTOCOL.md`、`server/README.md`、本总结 |
| 提交推送 main | 完成 | 已推送到 `origin/main`（提交 `af4cc46`，后续文档修订提交紧跟其后） |

## 2. 仓库新增/修改文件

```text
server/
├── README.md                            部署说明：端口/frp 映射/计划任务/巡检/回滚/验证清单
├── PROTOCOL.md                          服务端协议：Auth HTTP（含新接口）、Punch UDP、Relay UDP
├── auth/auth-server.js                  新增设备密码/授权票据/限速锁定/审计；原有接口不变
├── auth/start-auth.bat
├── relay/relay-server.js                原样入库（协议未改）
├── relay/start-relay.bat
├── relay/frp/conf1.example.toml         脱敏 frp 配置示例（占位符）
├── relay/watchdog/frp-watchdog.ps1
├── relay/watchdog/install-relay-hardening.ps1
├── punch/punch-server.js                connect 支持并校验票据 + 限速；同账号免密保持
├── punch/start-punch.bat
└── punch/watchdog/
    ├── punch-watchdog.ps1
    └── install-punch-hardening.ps1
.gitignore                               增加 server 运行时数据/日志/备份忽略
WORK_SUMMARY.md                          本总结
```

## 3. 新增 API 与协议要点

### AuthServer（`http://8.163.29.60:10163`，frp → 本机 8080）

- `POST /api/device/password`：被控端用 `device_id + device_secret` 认证，设置/更新 6–128 位连接密码；服务端以 16 字节随机盐 + scrypt(32B) 存储，不存明文；更新后撤销该设备存量票据并清空失败计数。
- `POST /api/device/authorize`：控制端提交 `{device_id, password, requester_device_id?}`；成功返回 64 位 hex 短时票据（默认 120 秒、一次性、仅存 SHA-256 摘要、绑定目标设备及可选发起设备）。错误返回 401；失败锁定：10 分钟内 5 次失败锁 5 分钟（第 5 次起 429，带 `retry_after`/`Retry-After`）；来源限速默认 120 次/分钟（frp 后来源为 127.0.0.1，可用 `P2P_TRUST_PROXY=1` 调整）。
- `POST /api/ticket/verify`：供 Punch 调用，校验票据、目标设备、发起设备绑定并销毁（一次性）；目标/发起不匹配不销毁票据。
- 审计：`C:\p2p-relay\logs\auth-audit.log`（JSON Lines），记录 `device_password_set` / `authorize_ok` / `authorize_fail` / `ticket_verify_ok` / `ticket_verify_fail`，不含密码、设备密钥、token、票据明文或摘要。
- 原有 `/api/register`、`/api/login`、`/api/device`（POST/GET）、`/api/device/verify`、`/api/verify` 行为与响应保持不变。

### PunchServer（`47.114.87.165:3478`）

- `connect` 新增可选字段 `ticket`。同账号（`src.owner === dst.owner`）免密放行；跨账号必须携带票据，Punch 同步调用 Auth `/api/ticket/verify`（目标=`dst_id`、发起=`device_id`），通过后才生成 session 并下发 `punch`/`incoming`。
- 错误：无票据 → `跨账号连接需要设备密码授权票据`；无效/过期/重放 → `连接授权无效或已过期`；Auth 不可达 → `授权服务暂不可用`。
- 限速：每来源 IP 60 次/分钟、每发起设备 30 次/分钟（滑动窗口，内存）。
- `register`/`heartbeat`/`punch`/`incoming` 字段与原协议一致。

### RelayServer（`8.163.29.60:63187` → 本机 3479）

- 未改动，协议与清理逻辑保持原样。

## 4. 部署记录

| 主机 | 操作 | 备份路径 | 结果 |
|---|---|---|---|
| 8.163.29.60 | 部署 `auth-server.js`，仅重启 `P2P-AuthServer`（杀旧 node 后 `Start-ScheduledTask`） | `C:\p2p-relay\backup\auth-server.js.20261226-144942.bak`、`data.json.20261226-144942.bak` | 任务 Running，node PID 17232；本机 8080 存活（404 响应） |
| 47.114.87.165 | 部署 `punch-server.js`，仅重启 `P2P-PunchServer` | `C:\p2p-punch\backup\punch-server.js.20261226-145051.bak` | 任务 Running，node PID 6288；本机 UDP 3478 `heartbeat_ack` 正常 |

- 未重启 `frpmgr`（PID 7832/9480 启动时间仍为 2026-12-21），未改动 `P2P-FrpWatchdog`/`P2P-PunchWatchdog` 设置，未改云安全组。
- 巡检状态：中继主机 dashboard Check 显示 svc/frpConn/auth8080/relay3479/public10163 全部健康；打洞主机 watchdog 日志 `udp3478=True nodeProcs=1 task=Running`。
- 部署顺序为先 Auth 后 Punch；数据文件 `data.json` 向后兼容（新增 `devices[id].password` 与 `connectTickets` 字段）。

## 5. 自测与回归结果

### 5.1 本地预验证（部署前）

- Auth 全量接口用例（注册/明确 409/登录/设备/校验/密码设置更新/授权/票据/锁定/404）全部通过。
- 临时实例 `P2P_AUTHORIZE_RATE_MAX=3`：第 4 次授权请求 429，验证来源限速。
- Punch 与本机 Auth 联动：同账号免密、跨账号无票据/错票据拒绝、有效票据下发 `punch/incoming`、票据重放与发起设备绑定拒绝、离线目标报错全部通过。
- Punch 限速临时实例：第 3 次 connect 触发 `请求过于频繁`。

### 5.2 线上公网验证（部署后）

| 类别 | 用例 | 结果 |
|---|---|---|
| Auth 原有功能回归 | 注册、重复注册 409、错误密码 401、登录 token、GET 设备列表、POST 申请设备、`/api/verify`、`/api/device/verify` 正确/错误密钥 | 全部 PASS |
| Auth 新能力 | 密码长度 400、错误设备密钥 401、设置/更新密码、错误密码 401、正确密码发票据、票据目标/发起不匹配拒绝、正确校验成功、重放拒绝、未设密码设备 401 | 全部 PASS |
| Auth 限速锁定 | 连续 4 次 401，第 5 次 429（`retry_after` + `Retry-After`），锁定期内正确密码仍 429；锁 5 分钟内有效 | 全部 PASS |
| Punch 原有功能回归 | register（返回公网映射如 39.186.45.20:xxxx）、heartbeat_ack、同账号 connect 免密、relay_host/relay_port 下发、离线目标报错 | 全部 PASS |
| Punch 新能力 | 跨账号无票据拒绝、错票据拒绝、旧密码失效/新密码票据有效、有效票据下发 `punch`+`incoming`、票据消费后重放拒绝、发起设备绑定拒绝、connect 限速触发 | 全部 PASS |
| Relay 回归 | 公网 63187 双端 `0x01` 登记 ready=1→2，`0x02` 双向转发原始 payload | 全部 PASS |
| 数据完整性 | 对比上线前备份：原 9 用户/18 设备/22 token 全部保留，设备 secret/owner 无变更 | PASS（现 18 用户/30 设备/31 token，含本次测试数据） |
| 审计检查 | 48 行审计记录，无测试密码明文、无 64 位 hex 票据/摘要、无 ticket 字段值 | PASS |
| 巡检与任务 | P2P-AuthServer/P2P-PunchServer Running，两个 Watchdog 定时正常，frpmgr 未重启 | PASS |

测试账号前缀：`prod_t*_*`、`pu*_*`；测试设备由本次测试创建，保留在 `data.json` 中（与历史联调留下的测试数据一致，密码均为测试脚本随机生成，未写入仓库或日志）。

## 6. 影响面与回滚

- **影响面**：跨账号 `connect` 从“无校验”变为“必须提供票据”，未升级的跨账号控制端会被拒绝；同账号连接、注册/登录/设备/心跳/中继转发不受影响。客户端对接（设置密码、密码输入、`authorize` 取票、`connect` 带 `ticket`）另行安排。
- **回滚路径**：
  - Punch：用 `C:\p2p-punch\backup\punch-server.js.20261226-145051.bak` 覆盖 `punch-server.js`，杀对应 node 后 `Start-ScheduledTask P2P-PunchServer`，跑 `punch-watchdog.ps1 -CheckOnly` 验证。
  - Auth：用 `C:\p2p-relay\backup\auth-server.js.20261226-144942.bak` 覆盖 `auth-server.js`，重启 `P2P-AuthServer`，跑 `frp-watchdog.ps1 -CheckOnly` 验证；旧代码忽略新增字段，无需回滚 `data.json`。
  - 顺序：先 Punch 后 Auth；除非数据损坏，不要恢复 `data.json` 备份（会丢失备份点后的账号/设备变更）。
- 详细部署、巡检、frp 映射与回滚命令见 `server/README.md`，协议细节见 `server/PROTOCOL.md`。

## 7. 后续建议

1. 客户端按 `server/PROTOCOL.md` 对接：被控端设置密码；控制端 `authorize`（建议带 `requester_device_id`）并在 Punch `connect` 携带 `ticket`；处理 401/429 与 `retry_after`。
2. 若未来在 frp 前增加可信代理，可评估开启 `P2P_TRUST_PROXY=1` 按真实客户端 IP 限速；当前 frp 直连模式下来源统一为 127.0.0.1。
3. 审计日志按需增加轮转/归档策略（当前仅 frp watchdog 日志有 5MB 轮转）。
4. 按需清理 `data.json` 中本次及历史联调测试账号/设备。
