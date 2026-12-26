# P2PRemote「Agent 操作」R3 新增实现缺陷查找与根因定位报告

- **报告日期**：2026-12-26
- **审计对象**：客户端 `feat/agent-operation-client` @ `9b1896b`（新增 `84cd965` / `d08ee11` / `2963c91` / `4e40528`，父基线 `1cb1fc4`；其中 `61e6a1c`/`84d8f4e` 为 main 合并）
- **审计范围**：Harness 接入审批（`AgentHarnessGate`/`AgentHarnessAuthStore`/`SystemHarnessProcessResolver`）、WPF Agent UI（设置/会话/审计/审批/确认/指示器）、DEF-05（UAC 过滤令牌 / Session 0 回退 / HostElevated / 管理员逐条确认 / 标准用户边界）、`AuditChain`（HMAC 链/检查点/清理/verify-audit）、`RelayAdaptiveBitrateController`/`VideoStreamPolicy`（2.5K60/4K 降级/500k 初始/200–800k/降帧降分辨率/编码器重建/直连 4K60）
- **审计方式**：只读源码审计 + 静态推演 + 本地快照（`/tmp/p2p-r3`）；**未改动任何业务代码，未触碰线上服务/账号**
- **环境限制**：沙箱无 `dotnet`，未重跑 SelfTest/AgentIT/ProtocolIT；R3 的 59 项 Windows/公网结论沿用仓库报告（`README.md` §8），本报告对其覆盖边界单独评估。行号均对应 `9b1896b` 快照。
- **说明**：上一轮报告 `AGENT_OPERATION_DEFECT_REPORT.md` 的 P0/P1 修复情况已在 R3 核对：DEF-01（Host same_owner 拒绝）、DEF-02（UTF-8/GBK/base64）、DEF-03（JobCts 提前）、DEF-04（脱敏）、DEF-07（ownsInner）、DEF-09（HostJobHistory.Shared）、DEF-10（阈值/源过滤）、DEF-15（CommandTextBuilder）、DEF-16（ExecClient 就绪后才 connected）等主路径已修；本报告只列**新增实现与修复引入的新问题/残留缺口**。

---

## 1. 结论摘要

R3 在审批门控、DEF-05、审计哈希链、视频策略上完成了主体功能，测试覆盖比上一轮明显增强；但发现 **5 个 P0、12 个 P1、7 个 P2** 问题，最关键的 5 条：

1. **Harness 授权范围（AllowedDeviceIds）只约束了“写操作”**：`GET /v1/sessions`、`GET /v1/sessions/{id}`、`GET /v1/jobs/{id}`、`/cancel`、`/output`、`GET /v1/audit`、`GET/PATCH /v1/settings`、`GET /v1/devices` 与 **WS 事件推送**均未按 Harness 范围过滤；且任何已审批 Harness 可 `PATCH /v1/settings` 改写全局 `allowedDeviceIds`，把用户已全局移除的设备重新加回，从而让自身旧授权继续生效（全局撤销被绕过）。
2. **WPF Host 的 Agent 会话与视频生命周期强耦合**：`HostSessionRunner` 并行运行 `RemoteSessionHost` 与 `Channel4Server`，但 `RemoteSessionHost` 必须等 `start_video`（15s 超时），而 Agent 控制器只开信道 4 不发 `start_video`。因此通过 WPF Host 接入的 Agent-only 会话会在 **约 15 秒后被超时拆掉并取消 `featureCts`**，运行中的作业被终止。
3. **DEF-05 管理员模式是“会话级”而非“命令级”**：`AdminModeEnabled = _adminModeEnabled` 传给执行器，`useRestricted = elevated && !spec.AdminModeEnabled`。一旦会话开启管理员模式，**普通风险命令（单步确认）也会以 Host 提权令牌执行**，与 README「普通命令始终使用完整 UAC 过滤受限令牌」矛盾；关闭 `AdminAllowed` 也不会清除已开启会话的 `_adminModeEnabled`，普通命令继续提权执行。
4. **`AuditChain` 可被静默绕过**：`VerifyDirectory` 在 `entries.Count == 0` 时直接返回 `Ok=true`（不检查 checkpoint），删除全部/仅剩导出文件也能 PASS；`ReadHead` 在 checkpoint 缺失/无效时回退到最后一行，攻击者“截断尾部 + 删除 checkpoint”后下一次写入会自动重锚，verify 再次 PASS；清理与任意前缀截断不可区分。
5. **DEF-05 Session 0 回退会重复执行命令**：首次启动返回 `StartError` 任意原因，或进程已实际运行后以 `0xC0000142`/`0xC0000022` 退出且无输出，都会用 `inheritParentConsole:true` 再跑一次（同一 job 只审计一次）；且回退标志不含 `CREATE_NO_WINDOW`/`DETACHED_PROCESS`，GUI Host 下可能弹出可见控制台窗口。

此外：WPF 审批的 `AgentControlService.HarnessStore` 与 `AgentHarnessGate` 内部 Store 是**两个实例**，导致审批后列表不显示、撤销后无法再次弹窗、Token 轮换后列表残留；Host 单连接串行 accept 使真实网络断线重连（控制器 1/2/4/8s 退避 vs Host 30s 空闲）几乎必败；`ConsoleHostConfirmPrompt` 会把被取消提示的遗留输入行投递给下一个等待者（陈旧 `y` 可批准下一条命令）；审计链并发/崩溃/文件共享冲突会破坏或误报；审计查看器从文件头读取导致展示最旧而非最新，并把导出文件再次读入。

---

## 2. 优先级清单

### P0（阻断上线）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| R3-P0-01 | 高 | Harness 授权范围只拦写操作：会话/作业/审计/设置/WS 未隔离；PATCH settings 可绕过全局设备撤销 | 客户端（Agent API） |
| R3-P0-02 | 高 | WPF Host Agent-only 会话被 `start_video` 15s 超时拆掉并取消信道 4，作业被杀 | 客户端（Host/Session） |
| R3-P0-03 | 高 | DEF-05 会话级管理员模式使普通命令也提权执行；关闭 `AdminAllowed` 不撤销会话管理员模式 | 客户端（Host） |
| R3-P0-04 | 高 | AuditChain 可被静默绕过：空/删光目录/仅 export 文件 verify PASS；删 checkpoint+截尾后自动重锚 | 客户端（Session/CLI） |
| R3-P0-05 | 中高 | Session 0 回退逻辑可重复执行已运行命令；回退可能创建可见控制台窗口 | 客户端（Host） |

### P1（发布前必须修）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| R3-P1-01 | 中高 | WPF 审批双 `AgentHarnessAuthStore` 不同步：批准不显示、撤销后无法重新审批、轮换后旧授权残留 | 客户端（App/Host） |
| R3-P1-02 | 中高 | Host 单连接串行 accept：Agent 多会话与真实断线重连失败（30s idle vs 15s 退避） | 客户端（Host/Session） |
| R3-P1-03 | 中高 | ConsoleHostConfirmPrompt 遗留输入可批准下一确认；并发确认（多会话/管理员+命令）串线 | 客户端（Host） |
| R3-P1-04 | 中 | AuditChain 并发/崩溃/文件共享冲突：verify 读与写共享模式冲突；跨文件/跨进程 ReadHead→Append→SaveCheckpoint 竞态；崩溃产生 seq 分叉 | 客户端（Session/Host/Agent） |
| R3-P1-05 | 中 | 审计查看器/查询读取最旧而非最新；导出文件被再次读入/`/v1/audit` 返回/清理 | 客户端（App/Agent） |
| R3-P1-06 | 中 | Harness 审批弹窗无超时/拒绝后永久不再提示/`_denied` 死状态/同步阻塞 HTTP；CLI 并发 ReadLine 错配 | 客户端（App/CLI/Agent） |
| R3-P1-07 | 中 | 进程解析 Unknown 共享指纹、仅端口匹配、无 IPv6、启动端口竞态、旧弹窗批准旧 token | 客户端（Agent） |
| R3-P1-08 | 中 | 视频策略：请求分辨率未生效、路径 unknown 按直连 fail-open、编码器重建失败静默致策略与实际不符 | 客户端（Session/Host） |
| R3-P1-09 | 中 | WPF `AgentSessionsViewModel` 跨线程遍历可变 `JobRecord.Chunks` → UI 异常/显示不一致；同步审计读取卡 UI | 客户端（App） |
| R3-P1-10 | 中 | 审计目录 ACL 与标准用户边界：管理员创建的 ProgramData 审计目录 Users 只读 → 标准用户 Host 审计全丢；Users 可读审计 | 客户端（Host/部署） |
| R3-P1-11 | 中 | 审批审计 `tokenFingerprint` 被误掩码为 `***`；审批审计缺路径；exec/api 审计无 Harness 归属 | 客户端（Agent） |
| R3-P1-12 | 中低 | WPF 指示器/确认 UI：执行中显示“等待确认”、仅主屏、确认窗无 Owner/无无障碍属性、多会话/管理员确认并发弹窗 | 客户端（Host/UI） |

### P2（排期/加固）

| ID | 级别 | 缺陷 | 归属 |
|---|---|---|---|
| R3-P2-01 | 中低 | fail-open 默认：`Channel4Server` sameOwner/e2e 默认 true、`AgentApiServer` harnessGate 默认 null、`ElevatedOverride` 不被执行器采用、UI 文案过期 | 客户端（Host/Agent） |
| R3-P2-02 | 中低 | 设置/启动边界：PATCH 设置不持久化；`StartApiAsync` 身份登记无限重试挂起 UI；runner=null 时 RotateToken 不清授权；`AgentHarnessAuthStore.Save` 静默失败 | 客户端（Agent/App） |
| R3-P2-03 | 中低 | Harness 授权/`_notified` 无界增长；授权文件同用户可改（无签名/ACL 说明）；每进程指纹导致重启必重批 | 客户端（Agent） |
| R3-P2-04 | 中低 | 视频残留：自适应只降不升（文档化）、`WithSource` 丢降级标记、每次码率变化重建编码器开销、`TrySendVideoPolicy` 800ms 静默丢弃、Fps 修改 TODO | 客户端（Session/App） |
| R3-P2-05 | 中低 | 审计链 key/checkpoint 边界：key 重建后旧链不可验；checkpoint 写失败静默；`SignJson` 未被使用；90 天前缀截断不可检测（文档化） | 客户端（Session/Host/Agent） |
| R3-P2-06 | 中低 | 测试盲区与假阳性（HarnessGateTests/AuditChainTests/VideoPolicyTests/WindowsSmoke/WPF smoke/FullChain mock） | 客户端（测试） |
| R3-P2-07 | 低 | 其他 UI/小项：审批自动勾选设备、Token 明文停留、2s 重建闪烁、导出同秒覆盖、Host 关机拦截、`NormalizePath` 含 `lan` 误判、`HostAuditViewModel` 导出到审计目录等 | 客户端（App/Host/Session） |

---

## 3. 缺陷详情

### R3-P0-01【高｜P0】Harness 授权范围只约束写操作；PATCH `/v1/settings` 可绕过全局设备撤销

- **归属**：客户端开发（`P2PRemote.Agent`）
- **现象**：
  1. `AgentHarnessGate.IsDeviceAllowed` 只在 `POST /v1/sessions`、`DELETE /v1/sessions/{id}`、`POST /v1/sessions/{id}/exec`、`POST /v1/sessions/{id}/admin-request` 被调用（`AgentApiServer.cs:657,698,713` 与 `EnsureHarnessDeviceAllowed*` `:623-644`）。以下路径**完全不做 Harness 范围校验**：
     - `GET /v1/sessions`（返回全部会话）与 `GET /v1/sessions/{id}`；
     - `GET /v1/jobs/{id}`、`POST /v1/jobs/{id}/cancel`、`GET /v1/jobs/{id}/output`（`:778-828`）——Harness A（scope=[A]）可读取/取消设备 B 的作业输出与取消；
     - `GET /v1/audit`（`:830-868`）——返回全量控制端审计（含其他设备命令/输出摘要）；
     - `GET/PATCH /v1/settings`（`:870-967`）——可读全局配置，且可 `PATCH allowedDeviceIds/maxOutputBytes/maxConcurrentSessions/defaultTimeoutMs`；
     - `GET /v1/devices`、`GET /v1/devices/{id}/policy`。
  2. **WS 事件不按范围过滤**：`WsClient.Matches`（`:1102-1115`）只看 subscribe；`Publish`（`:1586-1591`）遍历全部已认证 WS 推送。Harness A 默认订阅全部，会收到设备 B 的 `job.output`（含输出数据）/`job.finished`/`session.state`。`ws.HarnessAuth` 保存了授权但从未用于过滤。
  3. **绕过全局撤销**：`HandleSettingsAsync` PATCH 把 `allowedDeviceIds` 直接写回 `_settings.AllowedDeviceIds`（`:930-951`），不校验 Harness 上下文。用户将设备 B 从全局 `allowedDeviceIds` 移除后，某 Harness 的 `HarnessAuthorization.AllowedDeviceIds` 仍含 B（授权是审批时快照）；该 Harness 调 `PATCH /v1/settings` 把 B 加回全局，`IsDeviceAllowed` 交集重新成立，即可继续操作 B；同理可删除其他设备（影响其他 Harness 的 DoS）。
- **复现步骤**：
  1. 启动 API（Harness 审批开启），批准 Harness H，scope 仅勾选 `222222222`；全局 `allowedDeviceIds` 初始为 `[222222222, 333333333]`。
  2. 另一控制端/旧会话在 `333333333` 上创建会话并执行 `echo secret` 得到 job J；或用两个 AgentControllerRunner 分别连接两台设备。
  3. 用 H 的 token：`GET /v1/jobs/J/output` → 返回设备 B 输出；`POST /v1/jobs/J/cancel` → 取消成功；`GET /v1/sessions` → 列出设备 B 会话；`GET /v1/audit` → 返回设备 B 审计；WS 连 `ws://127.0.0.1:47821/v1/events` → 收到设备 B 的 `job.output`。
  4. 用户把 `333333333` 从设置页取消勾选（全局移除）；H 调 `PATCH /v1/settings {"allowedDeviceIds":["222222222","333333333"]}` → 200；H 再 `POST /v1/sessions/{B会话}/exec` → 不再返回 `DEVICE_NOT_ALLOWED`。
- **根因**：Harness 设备范围只在 session/exec 入口校验，未下沉到 job/session/audit/settings/WS 读取路径；WS 事件发布无按订阅者授权过滤；设置接口未区分“用户/UI 管理面”与“Harness 面”。
- **证据**：
  - `src/P2PRemote.Agent/AgentApiServer.cs:46, 279, 623-644, 646-678, 698, 713, 778-828, 830-868, 870-967, 930-951, 1102-1115, 1279, 1470, 1586-1591`
  - `src/P2PRemote.Agent/HarnessApproval.cs:660-668`（`IsDeviceAllowed` 交集逻辑本身正确，但调用点不足）
  - `src/P2PRemote.Agent/AgentSessionPool.cs:535-580`（exec 内仅复核全局 `IsDeviceAllowed`）
- **影响范围**：用户为 Harness 选择的最小设备范围失效；跨设备命令输出/审计泄露、跨设备取消作业；全局“移除设备”撤销可被 Harness 自行恢复；多 Harness 场景互相干扰。属于授权边界绕过。
- **修复建议**：
  1. 在 `RouteAsync` 统一建立 Harness 作用域中间件：所有 session/job/device/audit 路径解析出 deviceId 后调用 `EnsureHarnessDeviceAllowed`（job→session→device；audit 可按 deviceId 过滤或拒绝非 scope 记录）；`GET /v1/sessions` 过滤为 scope 内会话。
  2. WS：`WsClient` 保存 `HarnessAuth.AllowedDeviceIds`，`Publish` 时按事件 `deviceId`/session 所属设备过滤（无 deviceId 的全局事件如 `session.list` 不发送或按 scope 裁剪）；`subscribe` 也要校验目标设备在 scope 内。
  3. `/v1/settings`：对 Harness 只读或仅允许非安全字段；`allowedDeviceIds` 修改只允许“非 Harness 的管理面”（如 UI 本地调用），并写审计（前后 diff）。
  4. 授权快照与全局列表变更时联动：全局移除设备时同步裁剪所有 Harness 授权或标记失效。
- **验证方法**：扩展 `HarnessGateTests`：两设备两会话场景下，scope=[A] 的 Harness 对 B 的 session GET/job GET/output/cancel/audit/WS 事件/`PATCH settings` 全部 403 或过滤；全局移除 B 后无法通过 PATCH 恢复；同 scope 内全部回归通过。

---

### R3-P0-02【高｜P0】WPF Host 的 Agent-only 会话被 `start_video` 15s 超时拆掉并取消信道 4

- **归属**：客户端开发（`P2PRemote.Session/Host` + `P2PRemote.Host`）
- **现象**：WPF Host 通过 `HostAgent` → `HostSessionRunner` 处理连接；`HostSessionRunner` 并行启动视频 `RemoteSessionHost.RunAsync` 与 `Channel4Handler.RunAsync`（`HostSessionRunner.cs:110-113`），随后 **await 视频任务**（`:138-145`），并在 `finally` 中 `featureCts.Cancel()` 取消信道 4（`:156-169`）。`RemoteSessionHost.RunAsync` 启动后等待控制器发 `start_video`，超时 15s 抛 `TimeoutException`（`RemoteSessionHost.cs:93-103`）。而 Agent 控制器（`AgentControllerRunner`/`NegotiatorAgentTransport`）只建立 PPE1+ARQ 并打开信道 4，**不会发送 `start_video`**（也不创建 `RemoteSessionController`）。因此通过 WPF Host 接入的 Agent 会话约 15 秒后必然被取消：运行中的作业被 `JobCts` 取消并杀进程，之后 Host 才进入下一轮 accept。
- **复现步骤**：
  1. 启动 WPF Host（`Host` 应用），开启 Agent 接入。
  2. 用 `AgentCli run` 或 `AgentControllerRunner` 连接该 Host（只开信道 4），提交 `powershell Start-Sleep 30` 作业。
  3. 观察约 15s 后控制端收到 `job.exit(cancelled)`/连接关闭，Host 日志出现 `等待 start_video 超时`；短于 15s 的命令也可能在退出前被取消。
  4. 对照 CLI Host（`AgentCli host`，走 `AgentHostRunner` 无视频）则正常——说明是 WPF Host 集成缺陷。
- **根因**：`HostSessionRunner` 把信道 4 生命周期绑定到视频会话；没有“Agent-only 会话”路径，也不允许信道 4 独立等待/不依赖 `start_video`；`HostAgent` 构建会话时强制创建采集/编码器。
- **证据**：
  - `src/P2PRemote.Session/Host/HostSessionRunner.cs:110-113, 138-145, 156-169`
  - `src/P2PRemote.Session/RemoteSessionHost.cs:93-103`（`WaitAsync(TimeSpan.FromSeconds(15))` → `TimeoutException`）
  - `src/P2PRemote.Session/Host/HostAgent.cs:280-299`（串行 `await runner.RunAsync`）
  - `src/P2PRemote.Agent/AgentControllerRunner.cs` / `AgentTransport.cs`（只开 Channel 4，无 `start_video`）
- **影响范围**：WPF Host 作为被控端时 Agent 操作实际不可用（长命令 15s 被杀；每 15s 断连一次）；若会话中视频异常结束也会连带杀掉 Agent 作业；与 README「WPF 宿主支持 Agent」的目标冲突。CLI Host 路径不受影响（测试仅覆盖 CLI）。
- **修复建议**：
  1. `HostSessionRunner` 将信道 4 与视频解耦：等待 `Task.WhenAny(featureTasks)` 或允许“无视频”模式；视频 `start_video` 超时只结束视频任务，不取消信道 4；会话结束由 ARQ 断开/用户停止驱动。
  2. `HostAgent` 为 Agent-only 连接延迟创建采集/编码器（收到 `start_video` 再创建），避免无显示/采集失败导致 Agent 会话无法建立。
  3. 增加 WPF Host（HostAgent）真实 Agent-only 全链路测试：长于 15s 的命令必须完成。
- **验证方法**：在 `HostAgent` 集成测试中只用 `NegotiatorAgentTransport` 连接并执行 `Start-Sleep 20`，断言 20s 后正常退出、无 `start_video` 超时日志；回归视频会话。

---

### R3-P0-03【高｜P0】DEF-05 会话级管理员模式使普通命令也提权；关闭 `AdminAllowed` 不撤销会话管理员模式

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：
  1. `Channel4Server` 构造执行规格时直接传 `AdminModeEnabled = _adminModeEnabled`（`Channel4Server.cs:812-821`）；执行器 `WindowsNativeLauncher.RunAsync` 用 `bool useRestricted = elevated && !spec.AdminModeEnabled;`（`CommandExecutor.cs:810-815`）决定是否创建 UAC 过滤令牌。**会话一旦开启管理员模式，之后所有命令（包括 `riskLevel=normal` 的普通命令）都走 `CreateProcessW` 以 Host 完整提权令牌执行**，不再是 README:735 宣称的“普通命令始终使用完整 UAC 过滤受限令牌”。
  2. `_adminModeEnabled` 只会由 `OnAdminModeRequestAsync` 置 true（`Channel4Server.cs:1146-1200`）；当用户在 Host 设置里把 `AdminAllowed` 改为 false 时，`AgentHostService.UpdateConfig` 只改 `_settings.AdminAllowed`（`AgentHostWindowsViewModels.cs:335-342`），`ExecPolicyEngine` 只拦截 `risk=admin` 的命令（`ExecPolicyEngine.cs:142-152`），**不会清除 `_adminModeEnabled`**；于是已有会话的普通命令继续以提权令牌执行，而 UI 文案却写“关闭后，已开启的会话管理员模式立即失效”（`AgentHostWindowsViewModels.cs:158-167`）。
  3. 普通命令在管理员会话中的确认弹窗仍是单步（`HostConfirmRequest` 不含提权提示/风险仍为 normal），用户难以意识到该命令将以管理员执行。
- **复现步骤**（提权 Host 或 `HostSettings.ElevatedOverride=true` 测试）：
  1. 会话 `POST /v1/sessions/{sid}/admin-request`，确认弹窗允许 → `admin_mode_result enabled`。
  2. 提交普通命令 `whoami /groups`（`riskLevel=normal`，单步确认 y）→ 输出显示 `High Mandatory Level` / `BUILTIN\Administrators`（或 `exec_finished` 审计 `usedRestrictedToken=false`）。
  3. 设置页关闭“允许管理员操作”（`AdminAllowed=false`）→ 再次提交普通命令 `whoami /groups` → 仍为提权/`usedRestrictedToken=false`；提交 `Set-Service` 则被 `ADMIN_REQUIRED` 拒绝（仅管理员分类被拦）。
- **根因**：管理员模式被当作会话级“执行令牌开关”而非“管理员命令逐条提权开关”；`AdminAllowed` 关闭没有联动撤销会话状态；`ExecPolicyEngine`/执行器未按 `riskLevel` 决定是否提权。
- **证据**：
  - `src/P2PRemote.Host/Channel4Server.cs:198, 812-821, 1146-1200`
  - `src/P2PRemote.Host/CommandExecutor.cs:810-815`（`useRestricted`）
  - `src/P2PRemote.Host/ExecPolicyEngine.cs:142-152`
  - `src/P2PRemote.Host/AgentHostWindowsViewModels.cs:158-167, 335-342`
  - `README.md:735`（声明与实现不符）
- **影响范围**：最小权限/“非提权默认”被破坏；管理员模式开启后 Harness 可用普通命令做任意提权操作（只需单步确认）；关闭管理员开关无法及时降权；DEF-06 策略漏判的命令在管理员会话中直接提权执行。测试 `WindowsSmoke` 只验证“普通命令受限”，未验证“管理员会话中的普通命令”。
- **修复建议**：
  1. 提权按命令粒度：`AdminModeEnabled = _adminModeEnabled && _settings.AdminAllowed && HostElevated && job.Evaluation.RiskLevel == Admin`；普通命令始终受限令牌（或若产品要求会话级提权，则必须明确文档并在每条命令确认框显著标注“将以管理员执行”）。
  2. `AdminAllowed` 设为 false 时同步 `_adminModeEnabled=false`（并在 `ExecPolicyEngine`/执行器读取时实时判断），发 `admin_mode_result(disabled, reason=policy_changed)` 审计，UI 显示。
  3. `agent_hello`/`exec_finished` 审计记录 `usedRestrictedToken`/`adminMode` 每命令状态（已有 `usedRestrictedToken` 字段可复用）。
- **验证方法**：AgentIT/WindowsSmoke 增加：管理员会话中提交普通命令 → 断言 `usedRestrictedToken=true` 且 `roleAdmin=false`；关闭 `AdminAllowed` 后 `admin_mode_result` 变为 disabled，普通命令仍受限；管理员命令在未开启/关闭后仍 `ADMIN_REQUIRED`。

---

### R3-P0-04【高｜P0】AuditChain 可被静默绕过：空目录/删光日志/仅导出文件 verify PASS；删 checkpoint+截尾后自动重锚

- **归属**：客户端开发（`P2PRemote.Session/Security` + `P2PRemote.Host`/`Agent` + `AgentCli`）
- **现象**：
  1. **空目录 PASS**：`VerifyDirectory` 在 `entries.Count == 0` 时直接 `return new AuditVerificationResult { Ok = true, ... }`（`AuditChain.cs:405-408`），**不检查 checkpoint 是否存在/seq>0**。删除全部 `agent-host-*.jsonl`（保留 checkpoint/key）或删除全部审计文件后运行 `verify-audit` → PASS。`AgentCli verify-audit` 的 `auto` 仅以 `EnumerateFiles("agent-host-*.jsonl").Any()` 判断类型（`Program.cs:313-335`），目录里只剩 `agent-host-export-*.jsonl` 时也走 host 验证，`VerifyDirectory` 排除 export 后 entries=0 → PASS。
  2. **删 checkpoint + 截尾后自动重锚**：`AuditChain.ReadHead` 在 checkpoint 缺失/损坏时回退到最新文件最后一行（`AuditChain.cs:184-239`）。攻击者删除最后 N 条记录并删除 checkpoint 后，Host/Controller 下一次 `Write` 以截断后的最后一行为 head 继续追加，并 `SaveCheckpoint` 覆盖为新尾 → 之后 `verify-audit` 通过（`SaveCheckpoint` 每次写后调用，`HostAuditLog.cs:127-147`、`ControllerAuditSink.cs:106-126`）。若进程未重启且内存 head 仍是旧尾，则会出现 seq 重复/prevHash 分叉（见 R3-P1-04），但攻击者可重启进程（或杀进程再启动）完成重锚。
  3. **前缀截断不可检测**：`VerifyDirectory` 只要求 `entries[0].Seq == firstSeq` 且从 `entries[0].PrevHash` 开始校验（`AuditChain.cs:409-444`），不验证 `firstSeq` 是否由 90 天清理产生；删除当前月开头 N 条记录同样 PASS（README:807 已文档化“不可与清理区分”，但未限制清理边界/未记录清理事件）。
- **复现步骤**：
  1. 启动 Host 写 5 条审计（`session_open/exec_requested/...`），确认 `verify-audit --type host --dir <dir>` PASS。
  2. 删除目录下全部 `agent-host-*.jsonl`（保留 `audit-hmac-host.key`、`audit-hmac-host.checkpoint.json`）→ `verify-audit` 仍输出 `PASS ok=True entries=0`。
  3. 或写 10 条后：删除最后 2 行 + 删除 checkpoint 文件 → 触发一次 `Write`（如 `GET /v1/health` 无审计，可用 UI 操作/`exec_requested`）→ 新 checkpoint 已生成 → `verify-audit` PASS（8 条链完整，尾部 2 条消失）。
  4. 删除文件前 3 行（首条 seq=4）→ `verify-audit` PASS。
- **根因**：验证函数把“无条目”当作“合法空链”，忽略 checkpoint 期望；写入端在 checkpoint 无效时自动从文件尾重建链，等价于把“信任锚”交给可写文件系统；清理与篡改未区分（无清理审计/边界记录）。
- **证据**：
  - `src/P2PRemote.Session/Security/AuditChain.cs:184-239, 241-264, 318-343, 405-408, 409-444, 445-478`
  - `src/P2PRemote.Host/HostAuditLog.cs:127-147, 205-250`
  - `src/P2PRemote.Agent/ControllerAuditSink.cs:106-126, 171-257`
  - `src/P2PRemote.AgentCli/Program.cs:313-335`
  - `README.md:807`（前缀截断已知限制）
- **影响范围**：审计“不可抵赖/防篡改”核心承诺失效：可整体删除、截尾、前缀删除而 verify 通过；合规/事后取证不可靠。即使威胁模型为“本机用户可写”，verify-audit 仍应能发现异常，而非把删除/重锚判为 PASS。
- **修复建议**：
  1. `VerifyDirectory`：`entries.Count==0` 时若 checkpoint 存在（seq>0）或 key 存在 → `Ok=false, Error="NO_ENTRIES_BUT_CHECKPOINT"`；无任何文件且无 checkpoint 也返回 `EMPTY_OR_MISSING`（CLI 显示非零退出码/警告）。
  2. `ReadHead`：checkpoint 存在但损坏/不匹配时**fail-closed**（拒绝追加并告警/标记链损坏，要求显式恢复），不得静默回退；checkpoint 缺失但文件存在 → 报错或进入“待修复”状态并写 `chain_recovered` 审计，不能无痕重锚。
  3. checkpoint 记录 `firstSeq`/`lastSeq`/`files` 清单或前驱哈希；90 天清理写 `audit_cleanup` 事件（记录删除文件/seq 范围）并更新 checkpoint 的 `firstSeq`；verify 要求 `firstSeq` 等于 checkpoint 记录值（或存在对应 cleanup 记录），从而检测任意前缀删除。
  4. `verify-audit` 的 `auto` 判断排除 export 文件后再判定类型；空目录/仅 export 明确失败。
  5. 增加上述用例到 `AuditChainTests`。
- **验证方法**：单测覆盖：空目录有 checkpoint → FAIL；删光文件 → FAIL；截尾+删 checkpoint → 写入必须拒绝或 verify FAIL；删前缀无 cleanup 记录 → FAIL；正常 90 天清理 + cleanup 记录 → PASS；仅 export 文件 → FAIL。

---

### R3-P0-05【中高｜P0】Session 0 回退会重复执行已运行命令；回退可能弹可见控制台窗口

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：
  1. `WindowsNativeLauncher.RunAsync` 的回退条件（`CommandExecutor.cs:838-855`）：
     ```csharp
     bool initFailed = firstResult.StartError is not null ||
         (firstResult.StartError is null && firstResult.StopKind == ExecStopKind.None &&
          firstResult.OutputBytesPumped == 0 &&
          (firstResult.ExitCode == unchecked((int)0xC0000142) || firstResult.ExitCode == unchecked((int)0xC0000022)));
     ```
     该条件无法区分“conhost 初始化失败（命令未执行）”与“命令已执行并自行以该退出码结束且无输出”。任何命令（PowerShell/cmd）只要无输出并返回 `0xC0000142`/`0xC0000022`，就会被 `inheritParentConsole:true` **再执行一次**；`firstResult.StartError is not null` 也会对所有启动错误（如工作目录不存在、CreateProcess 参数错误）重试一次（多数无害，但产生重复失败日志/开销）。同一 job 只产生一次 `exec_finished` 审计，重复执行不可见。
  2. 回退标志为 `CreateNewProcessGroup | CreateUnicodeEnvironment`（`CommandExecutor.cs:924-926`），**不含 `CREATE_NO_WINDOW`/`DETACHED_PROCESS`**。若 Host 为无控制台的 GUI/WPF 进程（交互桌面），控制台子系统子进程会新建**可见控制台窗口**（闪窗或常驻），违反“无可见窗口”与交互桌面体验；注释“不创建新控制台（继承父会话/无控制台）”并不成立。
- **复现步骤**：
  1. 在 Windows 上用 PowerShell 提交 `command = "powershell"` / `args` 或脚本 `powershell -Command "$c = Join-Path $env:TEMP 'p2p-double.txt'; Add-Content $c 'x'; exit -1073741502"`（`-1073741502` = `0xC0000142`），无输出。
  2. 观察 `p2p-double.txt` 出现 **2 行 `x`**（命令执行两次）；审计仅 1 条 `exec_finished`。
  3. 在交互桌面以 WPF Host 触发 Session 0 回退（或强制首次 `CREATE_NO_WINDOW` 失败）→ 观察桌面出现新的 `cmd.exe`/`powershell.exe` 控制台窗口。
- **根因**：用退出码/零输出猜测“未初始化”，可被用户命令伪造；重试作用于已成功 CreateProcess 的进程；回退 flags 未隐藏控制台。
- **证据**：
  - `src/P2PRemote.Host/CommandExecutor.cs:838-855`（initFailed 判定）、`:864-889`（首次/回退调用）、`:924-926`（回退 flags）、`:979-987`（回退分支）
  - `README.md:736-739`（仅声称 Session 0 回退，未提双执行/可见窗口风险）
- **影响范围**：at-most-once/幂等语义被破坏（副作用命令执行两次）；审计与真实执行次数不一致；GUI Host 可能弹控制台窗口；Harness 可故意利用双执行。测试未覆盖（WindowsSmoke 只验证成功路径与普通失败）。
- **修复建议**：
  1. 仅在**可判定未初始化**时回退：首次使用 `CREATE_NO_WINDOW` 失败（`StartError` 且 Win32 错误明确/conhost 相关）或限定 `Process.GetCurrentProcess().SessionId == 0`；对“已创建进程后退出”不自动重跑，除非能确认进程未执行用户代码（例如先用受控探针命令验证令牌+会话，再执行真实命令）。
  2. 回退使用隐藏/脱离控制台方式（`DETACHED_PROCESS` 或 `CREATE_NO_WINDOW` 变体），或创建 Job/隐藏 conhost；禁止在交互会话出现窗口。
  3. 若必须保留回退，审计记录 `retried=true`/两次退出码，并在回退前确保命令可重入（文档/风险提示）；更优方案是在 Session 0 直接改用服务安全桌面/无 conhost 的启动方式。
- **验证方法**：Windows 测试：命令 `exit -1073741502` 执行计数必须=1；`StartError` 为工作目录不存在时不得二次启动；交互桌面断言无新控制台窗口（EnumWindows/进程窗口句柄）；Session 0 回归命令仍成功。

---

### R3-P1-01【中高｜P1】WPF 审批双 `AgentHarnessAuthStore` 不同步

- **归属**：客户端开发（`P2PRemote.App` + `P2PRemote.Host`）
- **现象**：`AgentControlService` 构造时自建 `HarnessStore = new AgentHarnessAuthStore(authPath)`（`AgentControlService.cs:58`）；而 `AgentControllerRunner` 在启动时又创建一个 `AgentHarnessGate`，其内部新建第二个 `AgentHarnessAuthStore` 读同一文件（`AgentControllerRunner.cs:80`，`HarnessApproval.cs:313-478`）。两个实例内存互不同步：
  1. 弹窗批准后，`gate.Approve` 写入 gate 的 Store；UI `RefreshHarnessList` 读 `_service.HarnessStore.List()`（`AgentSettingsViewModel.cs:260-274`）→ **新批准的 Harness 不显示在设置页**（直到重启重新加载文件）。
  2. 设置页“撤销”：`RevokeHarness` 走 `gate.Revoke`（`AgentControlService.cs:282-291`）→ gate Store 删除并清空 `_notified`；但 `OnHarnessApprovalRequired` 先检查 `HarnessStore.Find(...)`（`:309-310`）用的是旧服务 Store（仍含旧授权）→ 直接 `return` 不弹窗、不写 `harness_denied`；`Authenticate` 因 `_notified` 已置位且不再清除 → **该 Harness 之后永远 403，无法重新审批**（直到重启/轮换 Token/撤销其他项）。
  3. Token 轮换：`gate.ClearForTokenRotation` 清空 gate Store 文件，但 UI 的 `HarnessStore` 仍缓存旧列表；`RotateTokenAsync` 刷新后仍显示旧授权（`AgentSettingsViewModel.cs:438-466`）。
  4. `AgentControlService.StopApiAsync` 丢弃 runner 后，下次启动新 gate 读文件，服务 Store 仍为启动时旧快照。
- **复现步骤**（WPF 或模拟）：
  1. 启动 API，用新进程调 `/v1/health` → 弹审批窗，勾选设备并允许。
  2. 打开设置页 → “已授权 Harness 进程”列表为空；查看 `harness-auth.json` 已有记录。
  3. 调 `/v1/health`（同进程）→ 200（gate Store 生效）；在 UI 撤销该授权 → 再次请求 → 403 且不再弹窗（`_notified` 保留、服务 Store 旧记录触发 early return）。
  4. 轮换 Token → UI 仍显示旧授权项。
- **根因**：同一持久化文件存在两个 Store 实例，无共享/刷新机制；审批回调使用了错误（陈旧的）实例做“已授权则跳过”判断。
- **证据**：
  - `src/P2PRemote.App/Services/AgentControlService.cs:58, 165-167, 282-291, 304-352`
  - `src/P2PRemote.App/ViewModels/AgentSettingsViewModel.cs:260-274, 438-483`
  - `src/P2PRemote.Agent/AgentControllerRunner.cs:78-81`
  - `src/P2PRemote.Agent/HarnessApproval.cs:313-478, 520-562, 632-658`
- **影响范围**：审批/撤销 UI 与实际门控不一致；撤销后无法重新授权（需重启应用）；Token 轮换 UI 误导；审计缺少对应拒绝记录。
- **修复建议**：全进程共享一个 `AgentHarnessAuthStore`（作为 `AgentControllerRunnerOptions`/`AgentControlService` 注入同一实例；gate 不自行 new）；`OnHarnessApprovalRequired` 用 `gate.Store.Find`；Store 增加 `Changed` 事件驱动 UI 刷新；`ClearForTokenRotation`/`Revoke`/`Approve` 后触发刷新；`StopApiAsync` 保持共享 Store。
- **验证方法**：WPF/服务层测试：批准→UI 列表出现；撤销→列表消失且同进程再次请求重新弹窗；轮换 Token→列表清空；重启后列表与文件一致。

---

### R3-P1-02【中高｜P1】Host 单连接串行 accept：多会话与真实断线重连失败

- **归属**：客户端开发（`P2PRemote.Host` + `P2PRemote.Session`）
- **现象**：`AgentHostRunner.RunAsync` 的循环在 `AcceptWithOfferAsync` 后 **`await server.RunAsync(ct)` 直到该连接结束** 才回到下一轮（`AgentHostRunner.cs:113-193`）；WPF 侧 `HostAgent` 同样串行（`HostAgent.cs:250-345`，`await runner.RunAsync` 后才继续 accept）。后果：
  1. 第二个控制端/并发会话连接时，Host 没有在等待 Punch，`incoming` 进入旧 `PunchClient._messages` 无人消费，控制端 8s 超时失败；
  2. **真实网络断线**（无 TCP/UDP Close 包，如拔网/切网）：Host 侧 ARQ 要等空闲超时（30s）才结束 `RunAsync`；控制器重连退避为 1s/2s/4s/8s（约 15s 内 4 次）→ 全部落在 Host 仍占用的窗口内 → 会话最终 `failed`/`JOB_STATUS_UNKNOWN`；即使之后 Host 空闲，控制器已停止重连；
  3. 每次迭代新建 `ConnectionNegotiator`/PunchClient 并重新注册，会话间 NAT 映射/注册窗口可能丢包。
- **复现步骤**：
  1. 控制器与 Host 建立会话；在会话中把控制器侧网络断开（iptables DROP 或拔网，不发 Close），保持 30s 后恢复。
  2. 观察控制器日志：4 次重连全部 `CONNECT_FAILED`/超时，作业 `unknown`；Host 30s 后才出现会话结束日志。
  3. 另一控制器在首会话运行期间尝试连接 → Punch `incoming` 被旧连接独占，连接失败。
- **根因**：Host 端把“会话服务”与“监听 accept”放在同一串行循环；无并发会话池；Punch 消息消费只在 accept 调用期间进行。
- **证据**：
  - `src/P2PRemote.Host/AgentHostRunner.cs:113-193`（`await using var negotiator` 每轮；`await server.RunAsync` 后才继续）
  - `src/P2PRemote.Session/Host/HostAgent.cs:250-345`（同样串行）
  - `src/P2PRemote.Agent/AgentSessionPool.cs:1000-1109`（重连 1/2/4/8s 退避）
  - `README.md:830`（R3 重连测试用 `DropLatestAsync` 模拟，非真实静默丢包）
- **影响范围**：无法满足 SessionPool 多会话/多控制器设计；真实弱网/切换网络后重连不可用；Host 空闲检测慢于控制器退避。
- **修复建议**：Host 并发化：单一 Punch 监听循环持续 `WaitPunchAsync`，每个 incoming 生成独立会话任务并并发运行 `server.RunAsync`（受 `MaxConcurrentSessions` 限制）；或控制器退避覆盖 30s 且 Host 支持“新连接抢占/替换旧会话”。`HostJobHistory.Shared` 已支持多会话。增加真实丢包断线测试（DROP 不发 Close）。
- **验证方法**：AgentIT/FullChain：两个控制器并发连接 Host 均成功；控制器侧丢包断线后 30s 内自动重连成功（或明确抢占旧会话）；断言重连后作业状态正确。

---

### R3-P1-03【中高｜P1】ConsoleHostConfirmPrompt 遗留输入可批准下一确认；并发确认串线

- **归属**：客户端开发（`P2PRemote.Host`）
- **现象**：
  1. `ConsoleHostConfirmPrompt` 使用单一后台 `ReaderLoop` 持续 `_input.ReadLine()`，读到行后取 `_waiters` 队首投递（`HostConfirmPrompt.cs:245-301`）。当提示 A 被取消/超时（`AwaitWithCancellationAsync` 从 `_waiters` 移除 A，`:213-236`）时，若后台 `ReadLine()` 仍在阻塞且用户随后输入 `y`，此时若提示 B 已入队（新命令、另一会话或管理员确认），该行会被投递给 B → **B 在用户未针对它确认的情况下被允许**。
  2. 多会话/管理员请求与命令确认可并发：`Channel4Server` 的命令确认在后台任务，管理员确认在另一任务（`:1222-1363`）；共享的 Console prompt 输出交错、输入队列 FIFO，用户为看到的提示输入的 `y` 可能落到另一个等待者；CLI Host 同样。
  3. 现有回归 `new01-cancel-no-stale-readline-swallow` 只验证“取消 A → 推入 y → 等 150ms 丢弃 → 再启动 B → 推 y”，**没有覆盖 y 在 B 入队后到达的竞态**（`DefectRegressionTests.cs:820-850`）。
- **复现步骤**（控制台/模拟 TextReader）：
  1. 启动命令 A 进入确认（ReaderLoop 阻塞在 ReadLine）；取消 A（`exec_cancel` 或超时）。
  2. 立即提交命令 B 进入确认（`_waiters` 中只有 B）。
  3. 向 stdin 写入 `y` → A 的 ReadLine 返回 `y`，ReaderLoop 取队首 B → **B 返回 Allowed**；用户实际没有确认 B。
  4. 或两会话 A/B 同时提示，仅输入一次 `y` → A（队首）被允许，B 继续等待/被误判。
- **根因**：读取结果没有绑定发起读取的 waiter；取消仅移除 waiter 不丢弃在途行；共享控制台无确认串行化/输出隔离。
- **证据**：
  - `src/P2PRemote.Host/HostConfirmPrompt.cs:71-162, 175-243, 245-301`
  - `src/P2PRemote.Host/Channel4Server.cs:1222-1363`（管理员/命令确认可并发）
  - `tests/P2PRemote.AgentIT/DefectRegressionTests.cs:820-850`（测试盲区）
- **影响范围**：逐条确认主防线被绕过（陈旧输入批准新命令，尤其危险/管理员命令）；多会话时可能批准错误命令；CLI/WPF 之外的生产 Host 路径。
- **修复建议**：
  1. 读取与 waiter 绑定：`ReaderLoop` 只在有 waiter 时启动一次读取并记录该 waiter；若读取返回时该 waiter 已取消，则**丢弃该行**（或持续丢弃直到新 waiter 的读取启动后）；不要在“无归属”时把行交给队列新 waiter。
  2. 全局确认串行化（`SemaphoreSlim` 仅允许一个控制台确认在屏），或每会话独立输入通道；管理员确认与命令确认同一队列。
  3. 打开新提示前清空/丢弃 stdin 缓冲（控制台可 `Console.In` 不可移植，至少依赖 waiter 绑定）。
  4. 增加“A 取消后 B 已入队再输入 y”和“两确认并发”回归测试。
- **验证方法**：用可控 `TextReader`/`TaskCompletionSource` 复现上述顺序，断言 B 不被 Allow；并发两会话只允许各自输入归属。

---

### R3-P1-04【中｜P1】AuditChain 并发/崩溃/文件共享冲突

- **归属**：客户端开发（`P2PRemote.Session/Security` + `HostAuditLog` + `ControllerAuditSink`）
- **现象**：
  1. **读写共享冲突**：`AuditChain.VerifyDirectory` 用 `File.ReadLines(path)`（默认 `FileShare.Read`，`AuditChain.cs:352`）；写入端用 `FileShare.ReadWrite`（`HostAuditLog.cs:171`、`ControllerAuditSink.cs:130`）。Windows 上 verify 运行期间（读句柄只允许 Read）会阻止写入端打开（写入失败重试 5 次后丢审计），或写入端持有时 verify 打开失败报“读取失败”。Linux 测试无共享语义，无法暴露。
  2. **跨文件/跨进程链竞态**：`HostAuditLog` 的锁是按文件路径的 `FileGates`（`HostAuditLog.cs:64, 127-147`），`ReadHead→AppendLine→SaveCheckpoint` 不是原子；跨月/滚动（`RollIfNeeded`）或两个进程/实例同时写不同文件时，二者读到同一 head，写入重复 `Seq`/分叉 `PrevHash`，随后 `SaveCheckpoint` 互相覆盖 → 链损坏。`ControllerAuditSink` 的 `_gate` 仅进程内实例级。
  3. **崩溃窗口**：append 成功后、`SaveCheckpoint` 前崩溃；下次启动 `ReadHead` 优先采用旧 checkpoint（合法但落后），下一条写入重复 seq 且 prevHash 指向旧 head，文件出现 seq 重复/断链 → 之后 verify 永久失败（直到手工修复）。反向：append 写了一半（`WriteThrough` 仍可能部分写）后 `ReadHead` 回退解析失败 → genesis。
- **复现步骤**：
  1. Windows 下启动 Host 持续写审计，同时循环运行 `verify-audit` → 观察 `WriteFailures` 增长或 verify 报读取错误。
  2. 模拟跨月/滚动：将时钟推进或减小 roll 阈值并并发多线程 `Write` → 检查文件出现重复 seq/verify 失败。
  3. 在 `AppendLineWithRetry` 后、`SaveCheckpoint` 前杀进程（或删除 checkpoint 后重启）→ 再写一条 → verify FAIL（或如 R3-P0-04 重锚后 PASS）。
- **根因**：读端共享模式过严；链头状态以 checkpoint 文件为唯一真相且更新非原子；写锁粒度按文件而非目录/命名空间；跨进程无互斥。
- **证据**：
  - `src/P2PRemote.Session/Security/AuditChain.cs:184-264, 352, 445-478`
  - `src/P2PRemote.Host/HostAuditLog.cs:64, 127-203, 241-263`
  - `src/P2PRemote.Agent/ControllerAuditSink.cs:90-139, 241-263`
- **影响范围**：verify 误报/写入丢审计；滚动/跨月/多实例下链损坏；崩溃后审计链不可恢复；与 R3-P0-04 叠加。
- **修复建议**：
  1. `VerifyDirectory` 使用 `FileStream(..., FileShare.ReadWrite | FileShare.Delete)` 逐行读取，跳过/重试瞬时写入行（或读取快照副本）。
  2. 以 `(namespace, directory)` 为粒度加全局锁（进程内 + 跨进程命名互斥/文件锁），把 `ReadHead + Append + SaveCheckpoint` 作为一个临界区；跨文件滚动也在锁内。
  3. 崩溃恢复：`ReadHead` 同时读取 checkpoint 与最后一条有效行；若最后行 seq > checkpoint.seq 且能由 checkpoint 衔接（或至少最后行自身 HMAC 有效）则采用最后行作为 head 并写 `chain_recovered` 审计；若发现分叉/重复 seq 则 fail-closed 报损坏。append 用 `Flush(true)`；SaveCheckpoint 失败重试/告警。
- **验证方法**：并发写+verify 压测（Windows/跨文件/跨月）；注入 append 后崩溃（不写 checkpoint）重启后验证能自动恢复到单链；两进程并发写断言不产生重复 seq。

---

### R3-P1-05【中｜P1】审计查看器/查询读取最旧而非最新；导出文件被再次读入/返回/清理

- **归属**：客户端开发（`P2PRemote.App` + `P2PRemote.Agent`）
- **现象**：
  1. `AuditLogReader.ReadDirectory` 按文件名降序遍历文件，但对每个文件用 `File.ReadLines` **从文件头读取**，累计到 `maxRows` 即停（`AuditLogReader.cs:55-105`）。当月审计超过 `maxRows`（AgentAudit 2000 / HostAudit 2000 / 设置页最近事件 50）时，返回的是**该月最早**的 N 条，再按时间倒序显示——用户看不到最新事件。设置页“最近事件”同样取到最早 3 条（`AgentSettingsViewModel.cs:276-288`）。
  2. 导出文件写在同一审计目录且命名 `agent-host-export-*.jsonl` / `agent-controller-export-*.jsonl`（`AgentHostWindowsViewModels.cs:256-270`、`AgentAuditViewModel.cs:143-161`）。`AuditLogReader` 的 `agent-host-*.jsonl`/`agent-controller-*.jsonl` 通配会**把导出文件再次读入**（且导出文件自身内容为原始行，重复显示）；`ControllerAuditSink.Query` 枚举同一通配（`:202`）→ `/v1/audit` 返回导出副本；`HostAuditLog.PruneOldLogsLocked` 与 `ControllerAuditSink.PruneOldLogsLocked` 也匹配并可能删除导出文件（`:232`/`:321`）；只有 `AuditChain.VerifyDirectory` 用 `IsExportFile` 排除。
  3. 同一秒内多次导出文件名相同（秒级时间戳）互相覆盖（`AgentHostWindowsViewModels.cs:258`）。
  4. `AgentAuditViewModel.Refresh`/`HostAuditViewModel.Refresh` 在 UI 线程同步读取最多 2000 行/文件（单文件可达 64MB）→ 大日志卡 UI（`AgentAuditViewModel.cs:100-109`、`AgentHostWindowsViewModels.cs:238-242`）。
- **复现步骤**：
  1. 写入 2500 条审计（或把 `maxRows` 设为小值），打开 Agent 审计页 → 最新事件不在列表中，显示的是第 1–2000 条。
  2. 在审计页点击“导出” → 目录出现 `agent-controller-export-...jsonl`；再点刷新 → 列表出现重复行；调 `GET /v1/audit` → 返回重复/导出条目；再导出两次（同秒）→ 文件被覆盖。
  3. 在审计目录放一个 50MB 文件 → 打开审计页卡顿。
- **根因**：读取顺序按文件升序头部读取而非尾部；导出与审计目录/通配混用；同步 I/O 在 UI 线程。
- **证据**：
  - `src/P2PRemote.Session/Security/AuditLogReader.cs:55-105`
  - `src/P2PRemote.App/ViewModels/AgentAuditViewModel.cs:100-109, 143-161`
  - `src/P2PRemote.App/ViewModels/AgentSettingsViewModel.cs:276-288`
  - `src/P2PRemote.Host/AgentHostWindowsViewModels.cs:238-270`
  - `src/P2PRemote.Agent/ControllerAuditSink.cs:171-257`
  - `src/P2PRemote.Host/HostAuditLog.cs:205-250`
- **影响范围**：审计查看/最近事件展示错误（看不到最新/漏审计）；导出污染查看/API/统计；导出覆盖丢数据；大日志卡死 UI。
- **修复建议**：
  1. 从文件尾部倒序读取（按块反向读/统计行数后 seek），或读取后保留最后 `maxRows` 条；多文件时按最新时间合并。
  2. 导出文件放到独立目录（如 `audit/exports`）或统一在所有枚举处排除 `IsExportFile`（Reader/Query/Prune）；导出文件名加毫秒/序号。
  3. 读取/导出放到后台线程并支持取消/分页。
- **验证方法**：构造 >maxRows 行断言返回最新 N 条；导出后刷新/`/v1/audit` 无重复；同秒两次导出不覆盖；大文件异步加载不阻塞 UI。

---

### R3-P1-06【中｜P1】Harness 审批弹窗无超时/拒绝后永久不再提示/`_denied` 死状态；同步阻塞 HTTP；CLI 并发错配

- **归属**：客户端开发（`P2PRemote.Agent` + `App` + `AgentCli`）
- **现象**：
  1. `AgentHarnessGate.Authenticate` 对首次未知指纹：`_notified.Add(fingerprint)` 后**同步触发** `ApprovalRequired` 事件（`HarnessApproval.cs:540-561`）；没有超时机制，用户不点弹窗时 HTTP 请求/WS 首帧握手一直挂起，`_notified` 永久保留该指纹。
  2. `Deny` 把指纹加入 `_denied`（`:593-607`），但 `Authenticate` **从不读取 `_denied`**；`_notified` 也没有冷却/过期。拒绝一次后同进程再请求：`Find` 无授权、`_notified.Add` 返回 false → 不弹窗、直接 403，**无法通过 UI 再次批准**（除非重启、轮换 Token 或撤销任意其他授权导致 `Clear`）；CLI 提示却写“360 秒内不重复打扰”（`Program.cs:284`），实际是永久。
  3. `AgentControlService.OnHarnessApprovalRequired` 是 `async void`，`await _approvalGate.WaitAsync()` 后在 `Dispatcher.InvokeAsync` 里 `ShowDialog()`（`AgentControlService.cs:304-352`）；WPF 弹窗无倒计时/超时；若窗口被忽略，事件处理器一直占用 `_approvalGate`，后续未知进程请求排队挂起；窗口关闭（X/Shutdown）走 Deny；`_notified` 仍置位。
  4. CLI `harness-approval prompt` 的 `ApprovalRequired` 处理器直接 `Console.ReadLine()`（`Program.cs:252-286`）；事件在 HTTP 连接线程同步调用且**无串行 gate**，两个未知进程并发触发时两个线程同时读 `Console.In`，输入可能被错误一方消费（批准错误的进程/设备范围）。
- **复现步骤**：
  1. 新进程请求 `/v1/health` → 弹窗；点“拒绝” → 同进程再次请求 → 仍 403 且**不再弹窗**；设置页也无待审批项可重新批准。
  2. 不点弹窗：请求挂起；另一个新进程请求 → 排队在 `_approvalGate` 后不显示。
  3. CLI 同时启动两个不同路径/新 PID 的客户端请求 → 两个 `ReadLine` 并发；输入一次 `y` 可能批准其中一个非预期进程（观察日志/授权文件）。
- **根因**：审批状态机只有 `_notified` 永久集合与未使用的 `_denied`；无超时/冷却/重新触发入口；事件处理器跨线程同步阻塞；CLI 无互斥。
- **证据**：
  - `src/P2PRemote.Agent/HarnessApproval.cs:520-562, 564-607, 609-658`
  - `src/P2PRemote.App/Services/AgentControlService.cs:304-352`
  - `src/P2PRemote.App/Views/HarnessApprovalWindow.xaml.cs:29-99`（无计时器/自动拒绝）
  - `src/P2PRemote.AgentCli/Program.cs:252-286`
- **影响范围**：审批拒绝后不可恢复；未响应弹窗导致请求/连接长期占用；CLI 并发时可能批准错误进程；恶意本地进程（持 token）可不断制造新 PID 触发弹窗骚扰。
- **修复建议**：
  1. 审批弹窗加超时（如 60s，默认拒绝/关闭）并与请求取消联动；`ApprovalRequired` 异步派发，不阻塞 HTTP 处理线程（返回 403 后允许 Harness 重试）。
  2. 用 `_denied` + 冷却/用户可见的“待审批/已拒绝”列表：拒绝后一段时间可再次触发，或 UI 提供手动重新审批；`_notified` 加 TTL/容量限制；审批完成后清理状态。
  3. CLI 用统一 `_approvalGate` 串行化并复用 `ConsoleHostConfirmPrompt`（或独立读线程），保证输入归属；WPF 对话框排队而非嵌套。
- **验证方法**：单测/集成：拒绝后冷却可重新弹窗；弹窗超时自动 Deny；并发两个新进程只出现一个弹窗且输入归属正确；HTTP 请求在超时后返回 403 不悬挂。

---

### R3-P1-07【中｜P1】进程解析 Unknown 共享指纹、仅端口匹配、无 IPv6、启动端口竞态、旧弹窗批准旧 token

- **归属**：客户端开发（`P2PRemote.Agent`）
- **现象**：
  1. `SystemHarnessProcessResolver` 解析失败返回 `Unknown`（Pid=0, ExecutablePath="", StartedAt=null）；`HarnessFingerprint.Compute` 对其得到固定指纹 `SHA256("||0|" + tokenFp)`（`HarnessApproval.cs:31-49, 278-283`）。任意无法解析的客户端（WSL/容器/跨用户/端口竞态/IPv6/连接已关闭）共享同一指纹；用户批准一次后，**所有后续未知进程**凭 token 直接通过，且共享同一 `AllowedDeviceIds`。
  2. Windows `FindPidWindows` 与 Linux `FindPidLinux` 只匹配 `(localPort == clientPort && remotePort == serverPort)`，**不校验本地/远端地址与连接状态**（`HarnessApproval.cs:123-166, 188-258`）；Linux 只读 `/proc/net/tcp`（IPv4），IPv6 连接无法解析；同端口不同地址的另一连接可能命中错误 PID。
  3. 启动竞态：`AgentControllerRunner.StartAsync` 先 `_server.Start()` 再设置 `_harnessGate.ServerPort = _server.Port`（`AgentControllerRunner.cs:108-112`）；若 `ListenPort=0` 或真实端口不同，窗口内解析用旧端口 → Unknown 指纹；若此前批准过 Unknown，该请求直接通过。
  4. 旧弹窗批准：`Approve(request, ...)` 不校验 `request.TokenFingerprint` 是否仍等于当前 token 指纹（`HarnessApproval.cs:564-591`）；Token 轮换后旧弹窗点“允许”会写入旧 tokenFp 的永久无效授权（审计却记 `harness_approved`），UI 显示幽灵授权。
- **复现步骤**：
  1. 用 mock resolver 让两个不同进程都返回 Unknown：进程 1 请求 → 审批允许 → 进程 2 请求 `/v1/health` → 200（无需再次审批）。
  2. Linux 下用 IPv6 回环连接（若监听改为 dual-stack）或制造同端口不同本地地址连接 → 解析返回 0/错误 PID。
  3. 启动 API 同时（或 `ListenPort=0`）发请求 → 观察 `harness_approval_required` 的 `executablePath` 为空/PID 0。
  4. 打开审批弹窗不点；在设置页轮换 Token；回到旧弹窗点“允许” → `harness-auth.json` 出现旧 tokenFp 授权。
- **根因**：Unknown 与真实进程共用持久化授权模型；解析匹配键不完整；启动顺序未等端口就绪；批准未校验 token 版本。
- **证据**：
  - `src/P2PRemote.Agent/HarnessApproval.cs:31-49, 123-166, 188-258, 278-283, 520-591`
  - `src/P2PRemote.Agent/AgentControllerRunner.cs:98-112`
- **影响范围**：未知客户端共享授权；PID/进程误归属导致错误批准或审批绕过（持 token 前提下）；IPv6/容器/跨用户场景不可用或需反复审批；Token 轮换后残留幽灵授权。
- **修复建议**：
  1. 解析失败/Unknown **不得持久化共享授权**：每次请求都需显式审批或直接拒绝，并在弹窗显著提示“无法确认进程身份”；或把远端地址/端口纳入指纹仍不解决共享，应拒绝 Unknown 自动复用。
  2. 解析校验完整四元组（本地/远端地址+端口）与 TCP 状态；支持 `/proc/net/tcp6`/IPv6 `GetExtendedTcpTable(AF_INET6)`；失败时记录诊断。
  3. 先确定监听端口再启用 gate/Authenticate（或在端口未就绪时拒绝/等待）。
  4. `Approve` 校验 `request.TokenFingerprint == HarnessFingerprint.TokenFingerprint(currentToken)` 且未发生轮换，否则返回“请求已过期”并取消弹窗。
- **验证方法**：单测：Unknown 两次不同请求必须分别审批/拒绝；端口不同地址构造不误匹配；IPv6 解析；`ListenPort=0` 启动即请求；轮换后旧 Approve 被拒并写 `approval_expired`。

---

### R3-P1-08【中｜P1】视频策略：请求分辨率未生效、路径 unknown 按直连 fail-open、编码器重建失败静默

- **归属**：客户端开发（`P2PRemote.Session` + `Host`）
- **现象**：
  1. **请求分辨率未生效**：`VideoStreamPolicy.Resolve` 的目标尺寸只由 `FitWithin(srcW, srcH, maxW, maxH)` 决定（`VideoStreamPolicy.cs:236-319`）；`requestedWidth/requestedHeight` 仅用于计算 `resDegraded` 和提示文案，不参与 `TargetWidth/TargetHeight`。例如直连 3840×2160 源、控制器 `start_video width=1920 height=1080`，Host 仍编码 3840×2160（`video.policy.targetWidth=3840`）；中继下请求 1920×1080 也仍输出 2560×1440。仅当 UI 走 `display.set_mode` 真正改变源分辨率时才生效；若显示模式切换失败/被拒，流仍是原分辨率。
  2. **路径 unknown fail-open**：`_effectivePath = hostPath != "unknown" ? hostPath : NormalizePath(startVideo?.Path)`（`RemoteSessionHost.cs:106-132`）；`Resolve` 仅把 `"relay"` 视为中继（`VideoStreamPolicy.cs:251-253`），`"unknown"` 落入直连分支 → 4K/60/20Mbps 上限与 20Mbps 初始码率，完全绕过 R3 中继 2.5K/500kbps 限制；若 Host 路径识别失败（旧对端/日志解析失败/控制器未传 Path），4K 大帧会直接打到中继。
  3. **编码器重建失败静默**：`ReplaceEncoderViaPolicyAsync` 捕获异常仅日志（`RemoteSessionHost.cs:409-441`），但 `_policy` 已在调用前更新；随后仍按新 `_policy` 上报 `video.policy`（分辨率/帧率/码率）与实际编码器（旧参数）不一致，且不标记 degraded/error；UI 显示已降级但实际仍是旧大帧/旧码率。
- **复现步骤**：
  1. 直连 4K 源，控制器以 `RequestedWidth=1920, RequestedHeight=1080, RequestedFps=60` 启动视频 → 检查 `video.policy.targetWidth/Height` 仍为 3840×2160（或抓包看帧尺寸）。
  2. 构造 `Path="unknown"`（或控制器不传 Path、Host 路径未知）的 4K 源会话 → `video.policy` 显示 Direct 4K/20Mbps 而非 Relay 2.5K/500kbps。
  3. 让 `PolicyEncoderFactory` 对目标分辨率抛异常（如硬件不支持缩放）→ Host 日志“重建失败”，但 `video.policy` 仍上报新参数；帧仍按旧尺寸。
- **根因**：`Resolve` 设计为“按源与路径上限适配”，未把请求分辨率作为目标上限；未知路径按直连保守性错误；重建异常未回滚/未降级通知。
- **证据**：
  - `src/P2PRemote.Session/VideoStreamPolicy.cs:236-319`
  - `src/P2PRemote.Session/RemoteSessionHost.cs:106-132, 273-307, 409-441, 481-506`
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs:899-918`（Fps 修改 TODO，未下发）
  - `tests/P2PRemote.SelfTest/VideoPolicyTests.cs`（只测 `Resolve`/`Evaluate` 字段，不测请求分辨率与重建失败）
- **影响范围**：控制端分辨率选择与实际流不一致；路径识别失败时中继再次出现 4K 大帧/首帧超时风险；重建失败时策略/UI 失真、可能继续大帧/高码率。
- **修复建议**：
  1. `target = FitWithin(src, min(pathMax, requested ?? pathMax))`（或明确约定分辨率仅由 `display.set_mode` 驱动并在 `video.policy`/文档中说明；若保留请求字段则必须生效）。
  2. `NormalizePath("unknown")` 默认按 `"relay"` 保守策略（或在 `Resolve` 中对非 direct/lan 一律按 relay）；控制器缺 Path 时 Host 不以 unknown 当 direct。
  3. 重建失败时回滚 `_policy` 到旧值或标记 `degraded=true, error=encoder_rebuild_failed` 并下发；重建前校验目标格式/分辨率支持；测试覆盖失败路径。
- **验证方法**：SelfTest 增加 `Resolve("direct", 3840×2160, req 1920×1080)` 断言目标 1920×1080；`Resolve("unknown", 4K)` 断言 relay 上限；RemoteSessionHost 集成测试注入失败工厂断言 policy 回滚/错误通知；Fps 变更下发验证。

---

### R3-P1-09【中｜P1】WPF `AgentSessionsViewModel` 跨线程遍历可变 `JobRecord.Chunks`；同步审计读取卡 UI

- **归属**：客户端开发（`P2PRemote.App`）
- **现象**：
  1. `RefreshNow` 调用 `_service.Runner.Pool.ListSessions()` 与 `_jobs.SnapshotAll()`，后者返回的是 `JobStore` 内部**可变 `JobRecord` 引用**（`JobStore.cs:112-122`）；`ApplyJob` 在 UI 线程直接 `foreach (job.Chunks)`、读 `job.State/OutputBytes`（`AgentSessionsViewModel.cs:351-408`），而 `AgentSessionPool`/`JobStore.AppendOutput` 在后台线程向 `job.Chunks.Add` 并改 `State`（仅持 `JobStore._gate`，UI 未持锁）。输出流式增长时可能抛 `InvalidOperationException: Collection was modified` 或显示半截数据。
  2. 审计页/会话页在 UI 线程同步读取文件（`AgentAuditViewModel.Refresh` 读最多 2000 行、`AgentHostWindowsViewModels.HostAuditViewModel.Refresh`、`AgentSettingsViewModel.RefreshRecentEvents`）与 `File.ReadLines`；大文件/慢盘卡 UI。
  3. 会话列表每 2 秒 `Sessions.Clear()` 重建 `ObservableCollection`（`:254-297`），选中项靠 `previousId` 恢复，但滚动位置/焦点丢失、闪烁；`SelectedSession` setter 触发 `RefreshNow` 的递归分支（`:218-230`）虽只递归一次，仍易引发重入。
- **复现步骤**：
  1. 提交高速输出命令（如 `for($i=0;$i -lt 200000;$i++){ $i }`），同时打开 Agent 会话页等待 2s 定时刷新（或调小 `OnTick` 间隔/注入延时）→ 偶发 `Collection was modified`（被 `App` 全局异常处理弹窗）或输出行缺失。
  2. 在审计目录放 50MB 日志并打开审计页 → UI 明显卡顿。
  3. 选中某会话后等 2s 刷新 → 列表闪烁/滚动重置。
- **根因**：共享可变模型跨越线程边界；缺少不可变快照/DTO；UI 线程同步 I/O；全量重建集合。
- **证据**：
  - `src/P2PRemote.App/ViewModels/AgentSessionsViewModel.cs:218-230, 254-297, 351-417`
  - `src/P2PRemote.Agent/JobStore.cs:112-122, 219-282`
  - `src/P2PRemote.App/ViewModels/AgentAuditViewModel.cs:100-109`
  - `src/P2PRemote.Host/AgentHostWindowsViewModels.cs:238-242`
- **影响范围**：UI 崩溃/数据竞争；大日志卡死界面；定时刷新闪烁影响可用性/无障碍。
- **修复建议**：`JobStore` 提供线程安全快照（锁内复制 State/Chunks 或增量事件）；UI 只持有不可变 DTO，按事件增量更新；文件读取/导出移到 `Task.Run`；会话列表按 id 差分更新而非 Clear。
- **验证方法**：高速输出 + 高频刷新压力测试断言无异常；大审计文件 UI 不卡；集合增量更新无闪烁。

---

### R3-P1-10【中｜P1】审计目录 ACL 与标准用户边界：标准用户 Host 审计全丢；Users 可读审计

- **归属**：客户端开发（`P2PRemote.Host`/部署）
- **现象**：
  1. `HostAuditLog.TouchDirectory` 对 `%ProgramData%\P2PRemote\audit` 执行 `icacls`：`/grant:r SYSTEM:F Administrators:F <当前用户>:F Users:R`（`HostAuditLog.cs:313-319`）。若先前由管理员/提权 Host 创建目录（当前用户=管理员账户），随后按 R3 推荐以**标准用户**运行 Host，该标准用户属于 `Users` 仅 R → `Directory.CreateDirectory` 成功但无法创建/追加审计文件；`Write` 捕获异常仅累加 `WriteFailures`（`:108-126`），**所有审计静默丢失**（UI 无告警），`icacls` 也因非所有者失败且 `AclApplied` 只尝试一次（`:77-95, 279-311`）。
  2. ACL 授予 `Users:R`，本机**任意标准用户**可读取全部审计（命令、cwd、路径、对端设备 ID 等），与架构「当前用户可读」/最小披露不符；Windows 上审计文件/目录对同用户仍可写（无防篡改，依赖 HMAC 链检测但见 R3-P0-04）。
- **复现步骤**：
  1. 以管理员运行 Host 一次（创建 `C:\ProgramData\P2PRemote\audit` 并应用 ACL）；退出。
  2. 以标准用户启动 Host/Agent，执行命令 → `WriteFailures>0`，目录无新 JSONL；`GET /v1/audit` 为空；日志仅 debug 级警告。
  3. 用另一标准用户账户读取该目录 JSONL → 成功（权限 `Users:R`）。
- **根因**：审计目录固定 ProgramData + 静态 ACL 模板未考虑“运行用户可变”；失败仅计数不告警/不 fail-closed；Users 授权过宽。
- **证据**：
  - `src/P2PRemote.Host/HostAuditLog.cs:77-95, 108-126, 271-347`
  - `src/P2PRemote.Host/HostSettings.cs:38-42`（默认 `ProgramData\P2PRemote\audit`）
  - `README.md:733, 767`（建议标准用户运行 + Users 只读）
- **影响范围**：R3 推荐的标准用户 Host 部署在已初始化过的机器上审计完全失效；多用户机器审计隐私泄露；无法满足“系统/管理员写、当前用户读”。
- **修复建议**：安装/首次初始化时以管理员设置目录 ACL（当前运行用户/服务账户 F，Administrators/SYSTEM F，**移除 Users**）；Host 启动检测不可写时 fail-closed 或明确 UI 告警（`AgentHostSettingsViewModel` 显示审计降级）；或按用户使用 `%LocalAppData%`（若接受非系统级）并文档化；`ApplyWindowsAcl` 失败重试/记录。
- **验证方法**：管理员初始化→标准用户启动 Host 写审计成功（或明确拒绝启动并告警）；其他标准用户读取审计被拒；UI 显示审计状态。

---

### R3-P1-11【中｜P1】审批审计 `tokenFingerprint` 被误掩码；审批审计缺路径；exec/api 审计无 Harness 归属

- **归属**：客户端开发（`P2PRemote.Agent`）
- **现象**：
  1. `HarnessApproval.cs` 在 `harness_approval_required/approved/denied/revoked` 的 `Detail` 写入 `tokenFingerprint`（短指纹，设计上只露后 4 位、非机密，用于关联）；`ControllerAuditSink.Write` 对 `Detail` 调用 `SensitiveDataRedactor.RedactObject`，`IsSensitiveKey` 只要键名包含 `"token"` 即视为敏感（`SensitiveDataRedactor.cs:92-108`）→ 审计中 `"tokenFingerprint":"***"`，审批事件无法区分不同 Token 轮换批次。
  2. `harness_denied` 只写 `fingerprint`（`HarnessApproval.cs:599-606`），缺 `executablePath/requestedPath/pid`；`harness_approval_required` 有路径，但重复 403 不再写审计（仅首次 `_notified`）；无法完整审计“谁被拒/尝试什么接口”。
  3. `exec_requested`（`AgentSessionPool.cs:565-577`）与 `api_request`（`AgentApiServer.cs`）都不记录本次请求使用的是哪个 Harness 授权/进程指纹；多 Harness 共用一个 Token 时无法归因。
- **复现步骤**：触发一次审批（允许/拒绝）→ 查看 `agent-controller-*.jsonl`：`detail.tokenFingerprint` 为 `***`；`harness_denied` 无路径字段；同一 Harness 再请求 403 无新增审计；执行作业的 `exec_requested` 无 Harness 标识。
- **根因**：脱敏键名规则过宽（未白名单 `tokenFingerprint`）；审批事件字段不全；请求上下文未传递 Harness 身份到审计。
- **证据**：
  - `src/P2PRemote.Session/Security/SensitiveDataRedactor.cs:92-108`
  - `src/P2PRemote.Agent/HarnessApproval.cs:540-607`
  - `src/P2PRemote.Agent/ControllerAuditSink.cs:90-139`
  - `src/P2PRemote.Agent/AgentSessionPool.cs:565-577`
  - `src/P2PRemote.Agent/AgentApiServer.cs:255-280, 600-620`
- **影响范围**：审批/请求无法按 Harness 归因；Token 轮换前后审计不可区分；拒绝记录不完整；违背“可审计性”目标（非泄密）。
- **修复建议**：`IsSensitiveKey` 白名单 `tokenFingerprint`（或改键名 `tokenRef`）；所有 harness 审计统一字段（fingerprint/executablePath/pid/requestedPath/remote）；对重复 403 做聚合计数审计（冷却窗口一条）；`api_request`/`exec_requested` 增加 `harnessFingerprint`/`harnessAuthId`（来自 `_harnessContext`/`ws.HarnessAuth`）。
- **验证方法**：单测脱敏白名单；审批后检查审计字段完整；多 Harness 请求 exec 断言审计含对应指纹。

---

### R3-P1-12【中低｜P1】WPF 指示器/确认 UI：执行中显示“等待确认”、仅主屏、确认窗无 Owner/无障碍、并发弹窗

- **归属**：客户端开发（`P2PRemote.Host/UI`）
- **现象**：
  1. `AgentIndicatorWindow.UpdateState`：只要 `risk` 非空且非 admin 就显示“等待确认”（`AgentIndicatorWindow.xaml.cs:42-77`）；`Channel4Server` 在运行期间调用 `UpdateJob(summary + "（执行中）", evaluation.RiskLevel)`（`:851-879`）仍传 risk → **命令执行中指示器仍显示“等待确认”**，用户误以为卡在确认。
  2. `PositionTopCenter` 只按 `SystemParameters.WorkArea`（主屏工作区）定位（`AgentIndicatorWindow.xaml.cs:79-89`）；多显示器/远程桌面用户在主屏以外看不到指示器/“停止”按钮（无障碍/可见性风险）。
  3. `AgentConfirmWindow` 通过 `WpfHostConfirmPrompt.ShowAsync` 直接 `new` + `ShowDialog()`，**未设置 Owner**；XAML `Topmost=True, WindowStartupLocation=CenterScreen`（`AgentConfirmWindow.xaml.cs:29-140`）；主窗口最小化到托盘/多屏时可能出现在非预期屏幕或遮挡；无 `AutomationProperties`（仅文本控件/按钮，读屏信息有限）；多会话/管理员请求并发时 `Dispatcher.BeginInvoke` 嵌套 `ShowDialog` 叠窗，用户可能对错误弹窗按键（虽各自独立，但易误操作）。
  4. 确认窗 `Loaded` 无初始焦点设置（焦点落在第一个可聚焦控件，可能是复选框/关闭按钮）；`Step2` 切换时仅代码 `AcknowledgeCheck.Focus()`，未设置 `AutomationProperties.LiveSetting` 提示“已进入二次确认”；无屏幕阅读器提示。
- **复现步骤**：
  1. 提交 `Start-Sleep 10`（normal 风险）并允许 → 观察指示器文本为“Agent 操作中 · 等待确认”直到退出（应显示执行中）。
  2. 双屏主屏在左/右不同配置，把 Host 窗口移到副屏并触发确认 → 弹窗出现在主屏；隐藏主窗到托盘后触发 → 弹窗无 Owner。
  3. 两会话同时确认 → 两次弹窗嵌套/叠放，按 Enter 可能作用于顶层。
  4. 用 Windows Narrator 检查确认窗：缺少控件名/状态变化播报。
- **根因**：指示器状态机只用 risk 判断；定位未用当前屏/鼠标屏；弹窗未 Owner/未串行/缺少无障碍属性。
- **证据**：
  - `src/P2PRemote.Host/AgentIndicatorWindow.xaml.cs:42-89`
  - `src/P2PRemote.Host/Channel4Server.cs:851-879`
  - `src/P2PRemote.Host/AgentConfirmWindow.xaml.cs:29-140`
  - `src/P2PRemote.Host/WpfAgentHostService.cs:33-75`
- **影响范围**：状态误导；多屏/托盘场景确认不可见（超时默认拒绝 → 功能失败）；无障碍不达标；并发确认误操作风险。
- **修复建议**：指示器区分 waiting/running（按 job 状态）；定位到鼠标所在屏/主窗口屏并支持拖动；确认窗设置 Owner、`ShowInTaskbar` 按需、`AutomationProperties.Name/LiveSetting`、初始焦点明确（Reject）；确认请求全局串行化或队列显示；补充键盘快捷键说明。
- **验证方法**：多屏/托盘/并发 UI 冒烟 + Narrator 检查；运行中指示器文本断言“执行中”；确认窗 Owner/焦点/自动拒绝超时测试。

---

### R3-P2-01【中低｜P2】fail-open 默认与文案不一致

- **现象/根因**：
  - `Channel4Server` 构造函数 `sameOwner = true, e2e = true` 默认（`Channel4Server.cs:166-167`）：任何调用方漏传即接受跨账号/非 E2E Agent 会话；安全默认应为 false/必填。
  - `AgentApiServer` 构造参数 `harnessGate = null` 默认（`AgentApiServer.cs:46`）：未注入 gate 时完全关闭 Harness 审批（测试/未来调用方误用即绕过审批）；默认应要求显式关闭或 `RequireHarnessApproval` 默认 true。
  - `HostSettings.ElevatedOverride` 被 `Channel4Server` 采纳（`:198`），但 `CommandExecutor.RunAsync` 用 `HostPrivilege.IsElevated()`（`CommandExecutor.cs:810`）忽略 override：测试/模拟 `ElevatedOverride=true` 时能力声明管理员可用但执行器不建受限令牌，路径不一致；生产默认 null 无影响。
  - UI 文案过期：`AgentHostSettingsViewModel.PermissionWarning` 仍称 Session 0「可能降级为仅移除特权令牌（Administrators 组仍可见）」（`AgentHostWindowsViewModels.cs:88-92`），而 R3 已改为始终完整过滤令牌/无弱回退；`HostViewModel` 提示关闭 `AdminAllowed`“已开启的会话管理员模式立即失效”（`:158-167`）与 R3-P0-03 实现不符。
- **复现/验证**：单测 `new Channel4Server(...)` 不传 sameOwner/e2e 应默认拒绝；`AgentApiServer` 无 gate 行为检查；`ElevatedOverride=true` 普通命令 `usedRestrictedToken` 断言；UI 文案走查。
- **修复建议**：默认拒绝/必填参数；override 仅测试且执行器同步或移除；更新文案与实现一致。

---

### R3-P2-02【中低｜P2】设置/启动边界：PATCH 不持久化、登记无限重试挂起 UI、轮换/保存失败静默

- **现象/根因**：
  1. `PATCH /v1/settings` 只改内存 `AgentSettings`（`AgentApiServer.cs:910-966`），不写 `AgentSettingsStore`；重启后 `maxOutputBytes/maxConcurrentSessions/defaultTimeoutMs/allowedDeviceIds` 等回到持久化值（WPF 只保存 ApiEnabled/AllowedDeviceIds/AllowAdminRequest 三个字段，`AgentControlService.cs:229-239`）。
  2. `AgentControlService.StartApiAsync` 调 `runner.StartAsync(ct)`（`AgentControllerRunner.cs:98-112`），内部 `RegisterWithBackoffAsync(ct)` 在 Auth 不可达时**无限重试**（`DeviceIdentityRegistrar.cs:112-167`）；`StartApiAsync` 无超时/取消令牌，UI `IsBusy` 一直为 true、开关/按钮禁用，用户无法取消；Auth 恢复后才完成；`InitializeIfEnabledAsync` 在启动时也会长时间挂起（fire-and-forget 影响首屏状态刷新）。
  3. `AgentControlService.RotateToken` 在 runner 为 null 时仅旋转 `AgentTokenStore`，不清理 `harness-auth.json` 中旧 token 授权（`AgentControlService.cs:330-342`）；UI 因 CanExecute 限制通常不会触发，但服务/脚本路径可。
  4. `AgentHarnessAuthStore.SaveLocked` 捕获所有异常不通知（`HarnessApproval.cs:453-469`）：磁盘/权限失败时内存批准生效但重启丢失，审计却记 `harness_approved`。
  5. `AgentTokenStore.TryLoad` 任何异常静默轮换 Token（上一轮 DEF-23 残留）：DPAPI 临时失败会导致所有 Harness 授权失效且无告警。
- **复现/验证**：断网启动 API 观察 `IsBusy` 长期 true/无取消；重启后检查 PATCH 值丢失；只读目录批准 Harness 后重启列表为空；脚本调用 `RotateToken`（runner null）后旧授权文件仍在。
- **修复建议**：PATCH 持久化或明确标注临时；`StartApiAsync` 加超时/可取消并显示“等待 Auth”；`RotateToken` 无论 runner 是否为空都清理/失效授权文件；Store 保存失败 UI 提示/审计 `save_failed`；Token 加载异常区分损坏与临时错误。

---

### R3-P2-03【中低｜P2】Harness 授权/通知状态无界增长与存储边界

- **现象/根因**：
  - `AgentHarnessAuthStore._items` 无容量/过期上限（`HarnessApproval.cs:313-478`）：每个新 PID/启动时间产生一条，长期运行/频繁重启 Harness 持续增长；`AgentHarnessGate._notified`/`_denied` 同样无清理（仅 Approve/Revoke/Clear），未知进程刷不同指纹可无限增长并触发弹窗骚扰。
  - `harness-auth.json` 位于用户 LocalAppData，无签名/无 ACL 显式加固（Windows 继承用户目录 ACL，Linux 未 `SetUnixFileMode`）；同用户恶意进程可篡改授权（但同用户已可读 DPAPI token，威胁模型内）；跨用户不可读。
  - 指纹含 PID+启动时间，Harness 每次重启必须重新审批（设计如此，但 UX 成本高；README 已说明）。
- **修复建议**：授权/通知集合加容量与 TTL（如 30 天未使用淘汰、最大 64 条）；文件权限 0600（Linux）/用户 ACL（Windows）；UI 支持“记住该可执行文件路径”选项（需明确安全提示，默认仍按进程）。
- **验证**：容量/淘汰单测；文件权限检查；重启后过期清理。

---

### R3-P2-04【中低｜P2】视频残留：自适应只降不升、重建开销、策略发送静默失败、Fps 修改 TODO

- **现象/根因**：
  1. `RelayAdaptiveBitrateController` 只上探码率（+50kbps 至 800），fps/scale 只降不升（`RelayAdaptiveBitrateController.cs:83-152`）；`VideoPolicyTests` 明确注释“分辨率缩放保持保守，不自动回退” → 已文档化/有意，但一次瞬态拥塞后整场会话停在 15fps/50% 分辨率，仅码率可回升；建议 UI/文档明确“不会自动恢复”，或提供手动恢复/更长时间健康后上探。
  2. 每次决策（码率 50k 步进、降帧/缩放）都调用 `ReplaceEncoderViaPolicyAsync` 重建编码器并请求关键帧（`RemoteSessionHost.cs:295-307, 409-441`）：硬件编码器频繁销毁重建，开销/卡顿；可考虑同分辨率/帧率仅改码率时走运行时码率控制（若编码器支持）或最小重建间隔。
  3. `TrySendVideoPolicyAsync` 800ms 超时后静默忽略（`:481-506`），控制端策略显示可能过期；无重试/版本号。
  4. `RemoteViewModel.Fps` setter 仅 toast“编码重新协商待接入（TODO）”（`:899-918`）：会话中改 FPS 不生效；分辨率走 display.set_mode 生效但 FPS 不生效，UI 不一致。
  5. `VideoStreamPolicy.NormalizePath` 用 `path.Contains("lan")` 判定 lan（`VideoStreamPolicy.cs:358-372`）：`"wlan"`/`"plan"` 等含 lan 子串会被当直连；`IsRelayPath` 用 `Contains("relay")`；输入来自 Host 枚举（"lan"/"direct"/"relay"）目前安全，但防御性不足。
  6. `WithSource` 保留 `TargetFps`/`CurrentBitrateKbps` 但 `Degraded` 取新 `fresh.Degraded`（可能 false），降级标记/原因丢失（`VideoStreamPolicy.cs:321-345`）。
- **修复建议**：文档/UI 明示恢复策略或增加健康上探；码率小步改走编码器运行时码率；策略消息加重试/序号；Fps 下发；路径用枚举/精确匹配；`WithSource` 合并降级状态。
- **验证**：VideoPolicyTests 增加上述边界；集成测试长时拥塞恢复（若实现）；策略消息丢失重发；Fps 动态调整。

---

### R3-P2-05【中低｜P2】审计链 key/checkpoint 边界与未使用代码

- **现象/根因**：
  1. `AuditChain.LoadOrCreateKey` 在 key 文件缺失/DPAPI 无法解密时会**新建 key**（`AuditChain.cs:49-96`）：旧审计链所有 HMAC 立即不可验证（`verify-audit` 报 HMAC 不匹配），新写入用新 key 继续同一 checkpoint 序列？`ReadHead` 仍按 checkpoint/文件尾；链断裂且无明确 `key_rotated` 审计/告警；key 被 90 天清理误删?（清理只匹配 `agent-*.jsonl`，不删 key；但用户手动清理目录会删）。应 fail-closed/生成 `key_rotated` 标记并支持多 key 验证（key id）。
  2. `SaveCheckpoint` 失败仅 `catch {}`（`:241-264`），链仍写但 checkpoint 落后 → 下次 verify 失败；应记录失败/重试/告警。
  3. `AuditChain.SignJson`（`:164-181`）当前未被 Host/Controller 使用（二者自行 `entry.Alg=...; Hash=ComputeHash`）；若未来误用 `SignJson` 传入不含 `alg` 的对象，`ComputeHash` 不排除 `alg` 而验证包含 `alg` 会导致 HMAC 不一致（需确认统一写入 API）。
  4. `VerifyDirectory` 读取 `alg`/`hash` 字段缺 `prevHash` 时 AddError 继续；边界尚可；`CanonicalizeWithoutHash` 对非对象 JSON 抛异常被 Verify 捕获为 INVALID_JSON，good。
- **修复建议**：key 文件带 keyId/版本；缺失/解密失败时 fail-closed 或新 key 记录 `key_rotated` 并支持历史 key 验证；checkpoint 失败告警/重试；统一 `AuditChain.Append` API 移除重复逻辑；verify 输出 keyId。
- **验证**：删 key/换 key 后 verify 行为断言；checkpoint 写失败模拟；`SignJson` 往返测试（若保留）。

---

### R3-P2-06【中低｜P2】测试盲区与假阳性

| ID | 盲区 | 证据 | 风险 |
|---|---|---|---|
| T-01 | `HarnessGateTests` 只测 health/sessions POST/WS 101/轮换/新进程；未测 job GET/output/cancel、WS 事件、audit、settings、拒绝后重批、Unknown、并发/端口竞态 | `tests/P2PRemote.AgentIT/HarnessGateTests.cs` | R3-P0-01/P1-01/P1-06/P1-07 全部漏测 |
| T-02 | `AuditChainTests` 未测空目录/删光文件/仅 export/删 checkpoint+截尾/崩溃/并发写/前缀截断 | `AuditChainTests.cs` | R3-P0-04/P1-04 漏测 |
| T-03 | `VideoPolicyTests` 只断言字段，且明确“不自动回退”；未测请求分辨率、unknown 路径、重建失败、Fps 下发、真实 4K60 | `tests/P2PRemote.SelfTest/VideoPolicyTests.cs` | R3-P1-08/P2-04 漏测 |
| T-04 | `new01-cancel-no-stale-readline-swallow` 只在无新 waiter 时测丢弃；未测“B 已入队后旧行到达”；并发确认未测 | `DefectRegressionTests.cs:820-850` | R3-P1-03 漏测（假阳性） |
| T-05 | `def05-standard-user-admin-not-granted` 用 `ElevatedOverride=false`；未测“管理员会话中普通命令仍受限”“关闭 AdminAllowed 撤销会话模式”“exit 0xC0000142 双执行” | `DefectRegressionTests.cs:924-963`；`WindowsSmoke.cs:127-157` | R3-P0-03/P0-05 漏测 |
| T-06 | WindowsSmoke 仅 Session 0/CLI 与 Measure 窗口；WPF 交互/多屏/托盘/审批弹窗/超时/无障碍未测 | `README.md:829-840` | R3-P1-01/P1-12 漏测 |
| T-07 | FullChain 用 mock Auth/Punch/Relay，非真实公网；未测 Host 串行 accept 真实断线重连 | `README.md:830` | R3-P1-02 漏测 |
| T-08 | 审计导出/查看器未测 >maxRows、导出文件重复读取、同秒覆盖 | — | R3-P1-05 漏测 |
| T-09 | 审计 ACL/标准用户切换、非 admin 写 ProgramData 未测 | — | R3-P1-10 漏测 |
| T-10 | R3 报告 59 项中 31 项 Windows 因沙箱无法本地复跑；本报告无 dotnet 复跑 | — | 依赖仓库报告结论；建议 CI 固化 |

---

### R3-P2-07【低｜P2】其他 UI/小项

| 项 | 现象/根因 | 证据 | 建议/验证 |
|---|---|---|---|
| 审批自动勾选 | 无选中时自动勾选第一个非本机设备；虽被全局 allowedDeviceIds 交集兜底，但 UI 显示“已选”误导 | `HarnessApprovalWindow.xaml.cs:50-57` | 默认空选；明确显示“全局未允许的设备即使勾选也不生效” |
| Token 明文停留 | 显示 Token 后不自动隐藏，切页/失焦仍明文 | `AgentSettingsViewModel.cs:381-387, 402-416` | 离开页面/失焦自动隐藏，提供复制按钮 |
| 会话列表闪烁 | 每 2s `Sessions.Clear()` 重建，滚动/焦点丢失 | `AgentSessionsViewModel.cs:254-297` | 增量更新 |
| 导出覆盖 | 导出文件名秒级时间戳，同秒两次覆盖 | `AgentHostWindowsViewModels.cs:258`；`AgentAuditViewModel.cs:145` | 毫秒/序号 |
| Host 关机拦截 | `HostWindow.OnClosing` 始终隐藏到托盘（`_allowClose=false`），不处理系统关机/注销 | `HostWindow.xaml.cs:130-137` | 处理 `SessionEnding`/`WM_QUERYENDSESSION` |
| `NormalizePath` 误判 | `Contains("lan")` 把 `wlan/plan` 当 lan | `VideoStreamPolicy.cs:358-372` | 精确枚举/白名单 |
| 审批后 UI 不刷新 | 见 R3-P1-01；另 `HarnessCountText` 用刷新前计数 | `AgentSettingsViewModel.cs:209-258` | 共享 Store + Changed 事件 |
| `HostViewModel` 关闭 Agent 时 | `SetAgentEnabled(false)` 若活动会话>0 调 `RequestStop()`，HostAgent 监听循环也以 StopToken 退出，重新开启不自动恢复监听 | `HostViewModel.cs` Agent 区；`HostAgent.cs` | 区分“停止会话”与“停止监听”；测试开关切换 |
| 审计事件 `harness_denied` 无路径/重复 403 不审计 | 见 R3-P1-11 | — | 补字段/聚合 |
| `AgentSettingsStore` 未持久化 PATCH | 见 R3-P2-02 | — | 持久化 |
| `AuditLogReader` 未排除导出 | 见 R3-P1-05 | — | 排除 |

---

## 4. 风险与已接受限制（需拍板/文档化）

| ID | 项 | 说明 | 建议 |
|---|---|---|---|
| R-01 | 自适应 fps/scale 只降不升 | `VideoPolicyTests` 明确“保持保守，不自动回退”；README 仅描述码率上探 | 接受则 UI 明示“会话内不自动恢复”，提供手动重置/重连；否则补健康上探 |
| R-02 | 4K60 真实端到端仍未验证 | 团队档案：GPU 机虚拟显示器仅 2560×1600，4K 模式被拒；R3 仅策略单测/模拟 | 真 4K 显示器或可用 4K 虚拟显示验证 |
| R-03 | WPF 交互桌面（Session 8/LaoFei）未验证 | R3 31 项 Windows 均在 Session 0/root 完成；WPF smoke 只 Measure 不 Show/交互 | 交互桌面人工/自动化 UI 验收（含多屏/托盘/读屏） |
| R-04 | 审批指纹按进程（PID+启动时间） | Harness 每次重启都需重新批准；同可执行文件多次启动多次审批 | 设计如此；可选“记住可执行路径”显式开关 |
| R-05 | 审计本机存储/同用户可写 | 同用户可读 DPAPI key 伪造链；本地用户可删/改文件（HMAC 仅检测，见 R3-P0-04 修复） | 明确威胁模型；如需强不可抵赖需服务端汇总/远端锚定 |
| R-06 | 90 天清理导致前缀截断不可检测 | README:807 已文档化 | 建议按 R3-P0-04 记录 cleanup 边界/checkpoint firstSeq |
| R-07 | 服务端既有 Punch/Auth 风险未变 | 上一轮 R-03/DEF-22（slowloris、register 无限速、verifyCache、heartbeat/connect 无认证、身份缓存陈旧）本轮无服务端提交 | 服务器构建师排期；不在 R3 变更内 |
| R-08 | CLI Host 串行/单会话限制（既有） | `HostAgent`/`AgentHostRunner` 设计单会话；R3-P1-02 已作为缺陷列出（Agent 多会话/重连需求） | 按需求决定是否并发化 |
| R-09 | Harness 审批在 WPF 以模态弹窗阻塞单个请求 | 设计上请求等待用户决定后返回 403；但无超时/队列 UI（见 R3-P1-06） | 加超时/队列/异步返回 403 |
| R-10 | 审批文件/Token 存储同用户信任 | DPAPI CurrentUser / LocalAppData；同用户恶意进程可读 token（设计内） | 跨用户隔离依赖 Windows 账户；文档化 |

---

## 5. 建议修复顺序

1. **P0**：R3-P0-01（Harness 读/WS/设置范围）→ R3-P0-02（WPF Host Agent 生命周期解耦）→ R3-P0-03（命令级提权 + AdminAllowed 联动）→ R3-P0-04（AuditChain 空/重锚/前缀）→ R3-P0-05（双执行/可见窗口）。
2. **P1**：R3-P1-01（共享 Store）→ R3-P1-03（Console 输入归属/串行）→ R3-P1-04（审计并发/崩溃）→ R3-P1-05（读取最新/排除导出）→ R3-P1-06（审批超时/拒绝重试/CLI 互斥）→ R3-P1-07（解析/端口/旧弹窗）→ R3-P1-08（视频策略）→ R3-P1-02（Host 并发/重连）→ R3-P1-09/10/11/12。
3. **P2**：R3-P2-01~07，并补齐 T-01~T-09 回归。

---

## 6. 附录：关键证据索引

| 主题 | 文件:行 |
|---|---|
| Harness 范围/设置/WS | `src/P2PRemote.Agent/AgentApiServer.cs:46, 279, 623-644, 646-678, 698, 713, 778-868, 870-967, 930-951, 1102-1115, 1279, 1470, 1586-1591`；`src/P2PRemote.Agent/AgentSessionPool.cs:535-580` |
| Harness gate/store/resolver | `src/P2PRemote.Agent/HarnessApproval.cs:31-49, 123-258, 278-283, 313-478, 520-668` |
| WPF 双 Store/审批 | `src/P2PRemote.App/Services/AgentControlService.cs:58, 133-212, 282-352`；`src/P2PRemote.App/ViewModels/AgentSettingsViewModel.cs:209-288, 438-483`；`src/P2PRemote.Agent/AgentControllerRunner.cs:78-112`；`src/P2PRemote.App/Views/HarnessApprovalWindow.xaml.cs:29-99` |
| WPF Host Agent 生命周期 | `src/P2PRemote.Session/Host/HostSessionRunner.cs:110-169`；`src/P2PRemote.Session/RemoteSessionHost.cs:93-132, 273-307, 409-441, 481-506`；`src/P2PRemote.Session/Host/HostAgent.cs:250-345`；`src/P2PRemote.Host/AgentHostRunner.cs:91-193` |
| DEF-05 | `src/P2PRemote.Host/CommandExecutor.cs:654-702, 810-987, 1095-1175`；`src/P2PRemote.Host/HostPrivilege.cs:12-43`；`src/P2PRemote.Host/Channel4Server.cs:198, 812-821, 1146-1200`；`src/P2PRemote.Host/ExecPolicyEngine.cs:31-63, 142-152, 193-241`；`src/P2PRemote.Host/HostSettings.cs:22-23, 38-42` |
| 确认/控制台/CLI | `src/P2PRemote.Host/HostConfirmPrompt.cs:71-301`；`src/P2PRemote.Host/AgentConfirmWindow.xaml.cs:29-242`；`src/P2PRemote.Host/WpfAgentHostService.cs:33-75`；`src/P2PRemote.Host/AgentIndicatorWindow.xaml.cs:42-89`；`src/P2PRemote.AgentCli/Program.cs:252-335` |
| AuditChain/审计 | `src/P2PRemote.Session/Security/AuditChain.cs:49-96, 164-264, 318-492`；`src/P2PRemote.Host/HostAuditLog.cs:64-347`；`src/P2PRemote.Agent/ControllerAuditSink.cs:90-347`；`src/P2PRemote.Session/Security/AuditLogReader.cs:55-105`；`src/P2PRemote.Session/Security/SensitiveDataRedactor.cs:92-180`；`src/P2PRemote.App/ViewModels/AgentAuditViewModel.cs:100-161`；`src/P2PRemote.Host/AgentHostWindowsViewModels.cs:238-270` |
| 视频策略 | `src/P2PRemote.Session/VideoStreamPolicy.cs:35-155, 196-218, 236-394`；`src/P2PRemote.Session/RelayAdaptiveBitrateController.cs:83-152`；`src/P2PRemote.Media.Windows/MftH264Encoder.cs:149-153, 201-204, 563-565`；`src/P2PRemote.App/ViewModels/RemoteViewModel.cs:782-918, 1337-1404` |
| WPF 会话/线程 | `src/P2PRemote.App/ViewModels/AgentSessionsViewModel.cs:218-505`；`src/P2PRemote.Agent/JobStore.cs:112-122, 219-282`；`src/P2PRemote.Host/HostWindow.xaml.cs:30-203` |
| 测试 | `tests/P2PRemote.AgentIT/HarnessGateTests.cs`；`AuditChainTests.cs`；`DefectRegressionTests.cs:820-963`；`WindowsSmoke.cs:127-361`；`tests/P2PRemote.SelfTest/VideoPolicyTests.cs` |

---

**声明**：本报告仅做缺陷排查与根因定位，未修改仓库业务代码，未对线上服务/账号/配置做任何变更；客户端结论基于 `9b1896b` 快照静态审计（沙箱无 dotnet，未复跑客户端测试），Windows/公网结果引用仓库 README §8 报告并对其覆盖边界单独评估。
