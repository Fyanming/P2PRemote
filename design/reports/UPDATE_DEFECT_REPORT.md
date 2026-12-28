# P2PRemote 自动更新 + 服务端下发更新 缺陷查找报告

- 审查对象：客户端自动更新（`P2PRemote.Update` / `UpdateCoordinator` / 单文件自替换 / 远控中暂停恢复 / UI / 发布脚本）+ 服务端清单服务 `server/update`
- 工作区：`/workspace/P2PRemote-42vt6unw`（HEAD `e2522ff`，分支 `trae/agent-9ac468ad462a9af3`）
- 服务端审查基线：`server/update` 不在当前工作区 HEAD 中，仅存在于 `origin/trae/agent-87fc44f9733f5ea4` 的提交 `15253fa`；本次按 `git show 15253fa:server/update/...` 审查（见 C-03）
- 审查方式：代码走查 + 现有 SelfTest + 最小复现程序（`/tmp/p2p-audit`，结果见附录 A）+ Node 脚本核对服务端函数
- 约束遵守：未修改 `src/` 与 `server/` 任何业务代码；只新增本报告

## 快照与已修复项（2026-12-28 复核）

> 本报告正文基于较早快照审查：客户端 `e2522ff`（诊断版合并基线）+ 服务端 `15253fa`（当时 `server/update` 尚未合入 `main`）。正文问题清单保留为当时的证据记录；其中三项 P0 阻断项已在最新 `main` 修复：
>
> - **C-01 已修复**：服务端提交 `839b861` 已为清单（及 health）响应补齐 `expires_at`（纳入 Ed25519 签名覆盖），并在 `verify-response.js` 增加对应校验。
> - **C-02 已修复**：提交 `bb5b26d` 已将真实 SPKI 指纹、`key_id` 与 Ed25519 公钥写入 `UpdateTrust.cs`。**待办**：`scripts/release/release.sh` 目前仍未检查 `UpdateTrustConfig` 是否残留 `REPLACE_WITH` 占位值，是否在发布脚本中加入占位值检查保留为待办（建议加入）。
> - **C-03 已修复**：提交 `839b861` 已将 `server/update` 合入 `main`（并补充 `download_url` 同源校验）；公网 `10443` 的 frp/安全组映射仍需按最新部署与运维状态确认。
>
> 其余 H/M/L 项未在本次复核中逐一重测，建议按最新 `main` 代码逐项确认修复状态。

## 0. 结论摘要

> 以下为快照时结论；C-01/C-02/C-03 已在最新 `main` 修复，详见开头“快照与已修复项”。

当前版本**无法完成一次真实更新**，存在两个各自独立即可导致 100% 失败的阻断项：

1. **服务端 `15253fa` 清单响应没有 `expires_at` 字段（只有 `issued_at`），客户端强制要求 `expires_at` 并 fail closed**（C-01）。
2. **客户端内置信任锚仍是 `REPLACE_WITH_ACTUAL_*` 占位值，`FetchManifestAsync` 在发请求前直接抛异常**（C-02）。

此外，`server/update` 未合入当前工作区分支，且公网 `10443` 尚未打通（C-03）；单文件自替换缺少更新锁、崩溃恢复与可靠的健康/回滚闭环（H-01/H-02/H-03）；远控中更新存在恢复凭证 TTL 过期、单次重连、暂停回执复用、输入卡键、错误卡片与更新横幅并列等竞态/功能缺陷（H-04~H-07、H-13）；发布脚本存在脏工作区/跳过 tag 绕过校验、清单与产物未联动等问题（H-10）。

现有 SelfTest 全部更新用例通过，但用例本身存在盲区：测试清单都自带了 `expires_at`、测试显式断言默认信任配置为占位值、暂停协议只测一次、未断言 `session.resume` 后 `HostUpdating` 复位；因此未发现上述跨端契约与状态机问题。

## 1. 严重级别定义

| 级别 | 含义 |
|---|---|
| P0 致命/阻断 | 功能完全不可用、上线即失败、或可导致无法启动/信任失效 |
| P1 高 | 数据/文件损坏、回滚失效、远控会话异常、安全边界绕过、发布产物不可信 |
| P2 中 | 协议/状态不一致、可恢复但用户可见错误、运维风险、隐私泄露 |
| P3 低 | 健壮性/文案/清理/次要加固问题 |

## 2. 问题清单（按严重度排序）

### 2.1 P0 致命/阻断

#### C-01 服务端清单缺少 `expires_at`，客户端强制校验导致所有更新检查失败

- **状态更新（最新 main）**：已由服务端提交 `839b861` 修复（清单/health 响应补 `expires_at` 并纳入签名覆盖，`verify-response.js` 增加校验）。以下为快照时证据记录。
- **严重级别**：P0（阻断）
- **现象**：真实服务端 `GET /api/update/manifest` 返回的 200 响应体只有 `issued_at`，没有 `expires_at`。客户端 `FetchManifestAsync` 在验签通过后调用 `ValidateExpiresAt`，因缺少 `expires_at` 抛 `UpdateSecurityException("更新清单缺少 expires_at（防重放校验失败，fail closed）")`，任何版本都无法进入解析/下载阶段。
- **根因**：客户端 commit（26bd9fb 合入后的当前工作区）新增了“必须带有效 `expires_at`”的硬校验；服务端 `15253fa` 的 `bodyObj` 只生成 `issued_at`，`verify-response.js` 也没有校验 `expires_at`，两端契约没有对齐。现有 SelfTest 的签名测试夹具全部手写了 `expires_at`，掩盖了该问题。
- **证据**：
  - 服务端：`server/update/update-server.js`（`15253fa`）第 711–726 行 `bodyObj` 仅 `issued_at: new Date().toISOString()`，无 `expires_at`；第 592–597 行 ETag 也仅删除 `issued_at`。
  - 客户端：`src/P2PRemote.Update/UpdateClient.cs` 第 99–101 行先验签再 `ValidateExpiresAt(body)`；第 213–263 行缺少 `expires_at` 直接抛 `UpdateSecurityException`。
  - 工具：`server/update/tools/verify-response.js` 第 92–120 行只检查 `schema_version/reason/release` 等字段，不检查 `expires_at`，因此服务端自验通过。
  - 最小复现（附录 A 第 2 项）：使用与 `15253fa` 完全同构、带合法 Ed25519 签名的响应体调用 `FetchManifestAsync`，输出 `UpdateSecurityException: 更新清单缺少 expires_at（防重放校验失败，fail closed）`。
- **影响范围**：所有客户端（GUI + `host --headless`）自动/手动检查更新 100% 失败；无法下载、无法安装、无法验证灰度/强制更新。
- **建议修复归属**：**服务器构建师**（在清单响应中加入 `expires_at`，例如 `now + 300s`，并同步排除出 ETag 计算；`verify-response.js` 强制校验 `expires_at` 未过期）。客户端无需放宽 fail-closed 校验；修复后双方联调一次真实响应。

#### C-02 客户端内置信任锚仍为占位值，`FetchManifestAsync` 在联网前即失败

- **状态更新（最新 main）**：真实信任锚已由提交 `bb5b26d` 写入 `UpdateTrust.cs`。**待办**：`scripts/release/release.sh` 目前仍未检查 `UpdateTrustConfig` 是否残留 `REPLACE_WITH` 占位值（`HasPlaceholderValues()`）；发布脚本是否加入“禁止占位值”检查保留为待办（建议加入）。以下为快照时证据记录。
- **严重级别**：P0（阻断）
- **现象**：发布构建中 `UpdateTrustConfig.Default` 的 SPKI 指纹、`key_id`、Ed25519 公钥均为 `REPLACE_WITH_ACTUAL_*` 占位值；`FetchManifestAsync` 首先检查 `HasPlaceholderValues()` 并抛 `UpdateSecurityException("更新信任配置未内置真实值…")`，任何环境下都无法检查更新。
- **根因**：服务端 `15253fa` 的 `README.md`/`DEPLOY_REPORT_2026-12-28.md` 已给出实际信任锚（`key_id=p2p-update-20261228`、SPKI `F0fYgUd1l1+/qO7zyq+q4yH3+u/Gf2s06CiejT5cWKY=`、Ed25519 公钥 `05doTgqhWO0ugFz+Ex3PrMWBIgl1zlyapQ/Cf0pRIXU=`），但客户端 `UpdateTrust.cs` 未接入；`scripts/release/release.sh` 也没有替换或拒绝占位值的步骤；`UpdateTrustTests.cs` 第 308–320 行反而断言默认配置为占位值。
- **证据**：
  - `src/P2PRemote.Update/UpdateTrust.cs` 第 22–25 行三个 `REPLACE_WITH_ACTUAL_*` 常量；第 50–60 行 `HasPlaceholderValues()`；第 29–34 行默认信任集引用占位值。
  - `src/P2PRemote.Update/UpdateClient.cs` 第 62–65 行命中占位值直接抛异常。
  - `src/P2PRemote.App/App.xaml.cs` 第 99–107 行、`HostHeadlessRunner.cs` 第 92–98 行均使用 `UpdateTrustConfig.Default.WithManifestBaseUri(...)`，没有外部注入真实信任锚。
  - 服务端真实值：`server/update/README.md`（`15253fa`）第 75–91 行；`DEPLOY_REPORT_2026-12-28.md` 第 27–38 行。
  - 最小复现（附录 A 第 1 项）：输出 `UpdateSecurityException: 更新信任配置未内置真实值…`。
- **影响范围**：即使 C-01 修复，所有发布客户端仍 100% 无法检查更新；且若未来有人仅替换 SPKI 而漏改 key_id/公钥，会继续 fail closed。
- **建议修复归属**：**客户端开发**（把 `15253fa` 的真实 `key_id`/SPKI/Ed25519 公钥写入 `UpdateTrustConfig`，保留多指纹/多 key 结构以便轮换；更新测试为“真实锚可解析 + 占位值仍 fail closed”）；**发布/服务器构建师**（`release.sh` 增加“禁止占位值”检查；每次发布前用真实服务端响应做一次验签冒烟）。

#### C-03 `server/update` 未合入当前分支，且公网 10443 未打通

- **状态更新（最新 main）**：`server/update` 代码已由提交 `839b861` 合入 `main`；公网 `10443` 映射需按最新部署与运维状态确认。以下为快照时证据记录。
- **严重级别**：P0（交付/部署阻断）
- **现象**：
  1. 当前工作区 `HEAD e2522ff` 的 `server/` 下没有 `update/` 目录（只有 auth/punch/relay），`server/update` 及配套 `.gitignore` 排除项只存在于 `origin/trae/agent-87fc44f9733f5ea4` 的 `15253fa`；当前分支也没有 `.gitignore` 中 `server/update/keys/`、`packages/`、`update-config.json`、`*.pem` 等排除项。
  2. 服务端部署报告明确记录：`8.163.29.60:10443` 公网未发布（frpmgr 仅映射 `10163/63187/22266`），外部访问 `curl` exit 7；客户端默认基址是 `https://8.163.29.60:10443/`，因此公网客户端在 TCP/TLS 阶段就失败，不会降级 HTTP。
- **根因**：服务端更新服务与客户端更新能力在不同分支/不同交付节奏，未合并到统一发布分支；frp 隧道需用户在 frp 控制台新增 TCP 隧道 `127.0.0.1:10443 -> 远程 10443` 后应用配置，当前未执行。
- **证据**：
  - `git ls-tree -r HEAD --name-only | grep '^server/'` 无 `server/update`；`git branch -r --contains 15253fa` 仅 `origin/trae/agent-87fc44f9733f5ea4`。
  - `server/update/README.md`（`15253fa`）第 202–218 行、`DEPLOY_REPORT_2026-12-28.md` 第 57–74 行：公网 10443 不可达，需用户操作 frp/安全组。
  - `UpdateTrust.cs` 第 18 行默认基址 `https://8.163.29.60:10443/`。
  - `.gitignore`（当前 HEAD）无 `server/update/keys/` 等排除项；`15253fa:.gitignore` 才有（若手工拷贝服务端文件到当前分支，存在误提交私钥/配置/安装包的风险）。
- **影响范围**：生产环境无法检查更新；分支集成时可能误提交 `keys/`、`update-config.json`、`packages/`。
- **建议修复归属**：**服务器构建师/集成负责人**（将 `15253fa` 合入发布分支并核对 `.gitignore`）；**运维/用户**（frp 控制台新增 10443 TCP 隧道或放行安全组；维护窗口重载 frpmgr）；**客户端开发**（联调真实公网/SSH 转发响应）。

### 2.2 P1 高

#### H-01 无跨进程更新锁/多实例检查，固定辅助进程路径存在竞争

- **严重级别**：P1
- **现象**：更新协调器只有进程内 `SemaphoreSlim _gate`；没有按安装目录的跨进程互斥锁，也不检查同一 exe 路径是否有其他 GUI/headless Host/自启动服务/桌面助手进程。两个实例同时更新会同时复制/换位同一目标 exe、共用固定的 `P2PRemote.App.updater.exe` 路径、争抢 `.new/.old` 和共享的 `result.json`；正在运行的其他实例仍持有旧 exe 映像，可能出现混合版本、替换失败或回滚互相覆盖。
- **根因**：设计（`CLIENT_AUTO_UPDATE_ARCH.md` §2.4/§4.4）要求的“按安装目录绝对路径命名更新锁 + 检查同 exe 其他进程 + 延后 `other_instances_running`”未实现；`LaunchHelperProcess` 直接覆盖 `targetDir/P2PRemote.App.updater.exe`。
- **证据**：
  - `src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 82 行仅 `_gate = new SemaphoreSlim(1,1)`（进程内）；第 831–861 行 `LaunchHelperProcess` 固定 helper 路径并 `File.Copy(..., overwrite:true)`，无锁/无进程枚举。
  - `src/P2PRemote.Update/SelfReplacement.cs` 第 177–231 行直接对 `target` 重命名换位，无锁、无其他实例检查。
  - `App.xaml.cs` 第 67–74 行实例锁仅针对同一 `host.json + 数据目录`；`HostHeadlessRunner.cs` 第 25 行使用 `CrossSessionHostLock`；不同配置/数据目录的实例可并存；自启动服务/桌面助手（`--service`/`--desktop-helper`）也由同一 exe 启动并可能仍运行。
  - `UpdatePaths.ResultFile`/`LogFile` 按数据目录共享，默认 GUI 与 headless 均用 `%LocalAppData%\P2PRemote`。
- **影响范围**：多实例/自启动服务场景下更新失败、目标 exe 被错误替换、回滚结果互相覆盖、残留 `.old/.updater.exe`；Windows 上被杀软/运行中映像占用概率增加。
- **建议修复归属**：**客户端开发**（增加按安装目录哈希命名的全局 Mutex + 进程枚举检查同路径 exe；辅助进程路径带 jobId 或独占；其他实例存在时返回 `other_instances_running` 延后；helper 退出后清理）。

#### H-02 单文件自替换无启动恢复/崩溃残留清理，断电落在换位窗口会导致 exe 丢失

- **严重级别**：P1
- **现象**：`SelfReplaceEngine` 先 `target -> target.old` 再 `new -> target`。若进程/helper 被强杀或断电落在两步之间，目标 `P2PRemote.App.exe` 不存在，只剩 `P2PRemote.App.exe.old`；下次启动没有 `UpdateRecovery` 把 `.old` 恢复为 target，应用无法启动。成功后 `.old` 删除失败、`.updater.exe`、`updates/jobs/*.json`、旧版本 staging 目录、健康文件也没有统一清理；helper 在换位前异常退出也不会写 `result.json`。
- **根因**：设计 §4.2/§4.5 要求的启动对账（`UpdateRecovery` 清理孤儿 `.part/.old/.failed`、读取 journal、恢复未完成换位）未实现；`UpdateCoordinator` 构造时只读 `result.json`。
- **证据**：
  - `src/P2PRemote.Update/SelfReplacement.cs` 第 177–260 行换位流程；第 254 行 `TryDelete(oldPath)` 失败被吞；第 455–467 行 `TryDelete` 吞异常；`UpdateHelper.cs` 第 25–49 行异常只写 `.error.log`，不写 `result.json`、不恢复旧版。
  - `src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 99–121 行构造仅 `TryReadInstallResult/DeleteInstallResult`，无 `.old/.new/.failed/.updater.exe/jobs/staging` 恢复或清理。
  - 全仓库搜索 `.old` 仅出现在 `SelfReplacement.cs`，无启动恢复逻辑。
- **影响范围**：断电/强杀/杀软中断后可出现应用无法启动（需人工改名恢复）；长期磁盘残留；`jobs` 与旧 staging 无限增长。
- **建议修复归属**：**客户端开发**（实现启动对账：target 缺失且有 `.old` 时恢复；清理 `.new/.failed`、旧 `.updater.exe`、旧 staging/jobs；写 journal/原子计划；helper 启动即写 result 骨架；恢复后给用户提示）。

#### H-03 健康确认与回滚链路不可靠：健康信号过早/过弱，回滚失败被吞且可能重启坏版本

- **严重级别**：P1
- **现象**：
  1. `host --headless` 启动后仅固定延时 400ms 就写健康文件，不确认 `HostAgent` 已监听/完成 Punch 注册；若 agent 启动失败或仍在注册，helper 仍可能判定健康并删除 `.old`。
  2. `IsHealthy` 在 `HealthToken` 为空时任意文件内容都算健康；即使 token 非空也只检查 `content.Contains(token)`，不检查新进程是否仍存活、是否为目标版本。
  3. 回滚时 `launched.Kill()` 后不等待进程退出；`TryDelete(target)` 吞异常；`RenameWithRetry` 总共只重试约 2 秒；若新进程/杀软短暂占用文件，回滚失败。更严重的是：第二步换位失败时内层 `catch` 调用 `TryRestore` 后无论成败都把 `backupCreated=false` 并重新抛出，外层 catch 因 `swapped=false && backupCreated=false` 不再尝试恢复，旧 exe 会留在 `.old`、target 缺失；若 `swapped=true` 回滚失败，后续 `if (parentExited && File.Exists(target))` 可能把健康检查失败的新 exe 再次拉起（不带健康参数），形成坏版本反复启动。
- **根因**：健康检查只做文件 token 轮询，未做“进程存活 + 版本元数据 + 核心服务就绪”确认；回滚状态机对 `TryRestore` 失败处理错误；`Kill` 后缺少 `WaitForExit`；`TryDelete` 静默失败。
- **证据**：
  - `src/P2PRemote.App/Host/HostHeadlessRunner.cs` 第 142–157 行 400ms 定时写健康；`src/P2PRemote.App/App.xaml.cs` 第 158–160 行在 `InitializeAsync` 后写健康。
  - `src/P2PRemote.Update/UpdateHealth.cs` 第 39–51 行；`SelfReplacement.cs` 第 339–378 行 `WaitForHealthAsync/IsHealthy`；第 249–260 行成功分支仅看健康。
  - `SelfReplacement.cs` 第 218–231 行内层换位失败分支（`TryRestore` 返回值被忽略、`backupCreated=false`）；第 262–321 行回滚/重启逻辑；第 403–414 行 `TryRestore` 失败仅返回 false；第 436–467 行重试与 `TryDelete`。
- **影响范围**：新版本实际不可用（Host 未监听/注册失败）却被判成功，`.old` 被删除失去回滚；回滚失败后应用不可启动或反复启动坏版本；杀软/慢退出环境更新失败率高。
- **建议修复归属**：**客户端开发**（headless 在 agent 确认 listening/Punch 注册后写健康；健康判定要求进程存活 + 版本元数据/核心服务就绪；回滚 `Kill` 后 `WaitForExit` 并重试，`TryRestore` 失败保留 `backupCreated` 让外层重试；回滚失败禁止重启 target 新版本；记录明确 `health_check_failed/helper_failed` 结果）。

#### H-04 `resume.bin` 在下载前写入且 TTL 180s 从写入起算，慢下载导致自动重连丢失；多远控窗口互相覆盖

- **严重级别**：P1
- **现象**：
  1. 控制端更新在 `PrepareForUpdateAsync`（暂停会话时、**下载开始前**）就写入 `resume.bin`；强制/手动更新是“先暂停 → 再下载/校验（约 75MB）→ 安装 → 重启”。若下载耗时超过 180 秒（慢网/限速/重试），新进程启动后 `UpdateResumeStore.TryTake` 判定过期并丢弃，更新完成后不会自动重连原远控会话。
  2. `UpdateResumeStore` 只有单个 `resume.bin`；`MainViewModel` 支持打开多个远控窗口，每个窗口的 `PrepareForUpdateAsync` 都 `Save` 同一文件，后写覆盖前写；重启后 `TryResumeAfterUpdate` 也只打开一个窗口，其余已暂停的远控会话全部丢失。
- **根因**：恢复凭证写入时机早于下载且 TTL 从写入时刻计算；单文件设计未考虑多会话。
- **证据**：
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` 第 2659–2674 行在发送 `session.pause`/下载前 `Save(new UpdateResumeInfo...)`；`UpdateCoordinator.cs` 第 399–426/657–694 行“先暂停再下载”。
  - `src/P2PRemote.App/Services/UpdateResumeStore.cs` 第 32 行 `DefaultTtl=180s`；第 42–68 行 `Save` 设置 `CreatedUnixMs`；第 70–91 行 `TryTake` 按 `CreatedUnixMs` 过期。
  - `src/P2PRemote.App/ViewModels/MainViewModel.cs` 第 178–210 行只读取一次、只打开一个 `RemoteViewModel`；`OpenRemoteWindow` 第 212–228 行可开多窗口。
- **影响范围**：慢网/强制更新后自动重连失效；多远控窗口只恢复最后一个；用户感知“更新后远控没恢复”。
- **建议修复归属**：**客户端开发**（在真正退出前（`Finalize`/启动 helper 之后）再写 resume，或 TTL 从退出时刻/启动时刻算并适当放宽；resume 存储改为目录/列表按会话保存，重启逐个恢复；保留 TTL/一次性语义）。

#### H-05 本地更新后的自动重连只有一次尝试，没有重试宽限期（双端同时更新必现失败）

- **严重级别**：P1
- **现象**：`MainViewModel.TryResumeAfterUpdate` 打开的新 `RemoteViewModel` 走普通 `StartAsync/StartCoreAsync`，`_silentReconnect=false`；只要重启后首次连接失败（目标设备尚未完成 Punch 注册、被控端也在重启、网络/端点尚未就绪、`Ask` 待确认超时等），`HandleConnectError` 直接 `SetFailed` 显示错误卡片，不会像“被控端更新 bye(updating)”路径那样进入 180s 自动重连循环。双端同时更新时控制端先重启而 Host 仍在切换，首次失败即终止。
- **根因**：只有 `OnPeerUpdateDisconnected` 会启动 `PeerReconnectLoopAsync`；`resume.bin` 恢复路径没有设置 `_silentReconnect`/重试宽限，也没有复用 `PeerReconnectLoopAsync`。
- **证据**：
  - `src/P2PRemote.App/ViewModels/MainViewModel.cs` 第 178–210 行 `TryResumeAfterUpdate` 仅 `OpenRemoteWindow`。
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` 第 1241–1249 行 `StartAsync` → `StartCoreAsync`；第 1910–1923 行 `HandleConnectError` 仅在 `_silentReconnect` 时忽略错误；第 2915–2952 行 `OnPeerUpdateDisconnected/EnsurePeerReconnectLoop` 仅由 peer updating 路径触发。
- **影响范围**：更新后首次重连失败即报“连接失败/目标不在线”，不会自动恢复；双端同时更新、慢启动、`Ask` 准入场景体验明显退化。
- **建议修复归属**：**客户端开发**（恢复会话进入与 peer updating 相同的重连宽限/退避状态机，宽限期内失败不 `SetFailed`/不标记离线；双端同时更新时双方都能在宽限期内重试）。

#### H-06 `session.pause` 回执 TCS 只创建一次，第二次暂停立即“假成功”；未校验 resumeId/Accepted

- **严重级别**：P1
- **现象**：`RemoteSessionController._pauseAck` 是构造时创建的只读 `TaskCompletionSource`，第一次 `SendSessionPauseAsync` 完成后永远不会重置。同一会话内再次暂停（强制更新重试、先下载失败后用户重试、取消后再更新、或对端多次请求）时，`await _pauseAck.Task` 立即返回旧回执，即使对端根本没有回复，也会把 `IsPaused=true` 并返回 true；同时 `session.paused` 不校验 `ResumeId`，对端返回 `Accepted=false` 时客户端也当作暂停成功。
- **根因**：回执状态未按每次暂停尝试重建/匹配；`Accepted` 字段未检查。
- **证据**：
  - `src/P2PRemote.Session/RemoteSessionController.cs` 第 29–30 行 `private readonly TaskCompletionSource<ControlMessage> _pauseAck = new(...)`；第 512–558 行发送后 `await _pauseAck.Task`，成功后仅 `IsPaused=true`；第 727–734 行 `SessionPaused` 无条件 `_pauseAck.TrySetResult(msg)`，不检查 `Accepted`、不匹配 `_resumeId`。
  - 最小复现（附录 A 第 7 项）：模拟对端只回第一次 `session.paused`、第二次不回包；第一次 pause=true，resume 后第二次 pause 在 **0ms** 返回 true，对端只收到 1 次 pause 消息（`first=True second=True elapsed=0ms pauseMsgs=1`）。
- **影响范围**：第二次及以后的暂停握手形同虚设，对端可能仍在传输视频/接受输入，或已拒绝暂停；更新流程误以为已安全暂停。
- **建议修复归属**：**客户端开发**（每次 `SendSessionPauseAsync` 新建 `TaskCompletionSource`，校验 `ResumeId` 匹配、`Accepted==true`；超时/拒绝返回 false 并保持未暂停状态；补充“连续两次 pause”用例）。

#### H-07 暂停期间输入残留/卡键：控制端异步发送 keyup，被控端暂停后丢弃事件且不释放已注入按键

- **严重级别**：P1
- **现象**：控制端 `SetPaused(true)`/`SetEnabled(false)` 通过 `InputController.ReleaseAllLocked()` 把 keyup/mouseup 异步 `Post` 到 `InputSender` 队列（信道 2），随后才在信道 0 发送 `session.pause`（或被控端发起 pause 时先回 `session.paused`，再触发本地暂停释放）。被控端收到 `session.pause`/`session.paused` 后立即把 `_pauseState`/`InputHostSession.Paused=true`，`InputHostSession` 在暂停期间直接 `continue` 丢弃所有输入事件（包括晚到的 keyup/mouseup），且 `Paused` setter 不释放已注入的按键。结果是远端系统可能保留按下的修饰键/鼠标键（卡 Ctrl/Alt/Shift/鼠标左键），尤其“被控端发起暂停”时 keyup 必然晚于被控端暂停。
- **根因**：暂停握手没有等待输入发送队列排空，也没有让被控端跟踪/释放已按下键鼠；被控端暂停时直接丢弃输入事件。
- **证据**：
  - `src/P2PRemote.Session/Input/InputController.cs` 第 51–85 行 `SetEnabled/SetPaused` 调用 `ReleaseAllLocked`；第 195–224 行 `ReleaseAllLocked` 只 `_sender.Post(keyup)` 异步入队。
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` 第 2675–2707 行先本地 `SetEnabled(false)/SetPaused(true)`，再 `await controller.SendSessionPauseAsync`；第 2859–2880 行 `OnHostPausedByPeer` 在收到 `session.pause` 后暂停并释放。
  - `src/P2PRemote.Session/RemoteSessionHost.cs` 第 816–843 行收到 `session.pause`/`session.paused` 立即 `_pauseState.SetPaused(true)`；第 1224–1250 行被控端发起暂停在收到 ack 后立即暂停；第 723–729 行 `UpdateInputPaused` 仅设置 `Paused`。
  - `src/P2PRemote.Session/Input/InputHostSession.cs` 第 87–99 行 `Paused` setter 只记日志；第 162–165 行 `if (!_enabled || _paused ...) { _ignored++; continue; }` 丢弃 keyup。
- **影响范围**：远控中更新/取消后远端出现卡键、选中/拖拽残留，用户需手动释放或断开；属于功能性缺陷。
- **建议修复归属**：**客户端开发**（Session/Input）：控制端在暂停前等待 `InputSender.WaitForIdleAsync` 或先发送释放并等待；被控端跟踪已注入按下键鼠，在 `Paused` 置真/会话暂停时主动注入 release；暂停期间不要丢弃 release 类事件（或至少在恢复前补发 release）；增加“按住键时暂停”的回归用例。

#### H-08 强制更新待更新期间仍可发起新远控/接受新入站（已知未实现），且 UI 文案暗示已强制

- **严重级别**：P1（安全/合规风险；需求已知未实现）
- **现象**：
  1. 客户端没有“强制待更新”准入状态：`DevicesViewModel/RemoteViewModel` 发起远控不检查 `UpdateCoordinator.IsForced`；`HostAgent/RemoteSessionHost` 接受入站也不检查强制更新/更新中状态。
  2. `ControlMessage` 仅定义了 `errorCode` 注释，控制端 `RemoteSessionController` 会解析 `host_updating`，但全仓库没有任何地方发送 `host_updating`，Host 也不会拒绝新入站。
  3. UI 文案 `SettingsViewModel.FormatForcedUpdateDescription` 写“需更新后继续使用”“不可跳过”，但实际旧客户端/强制待更新客户端仍可正常建连；设计 §4.1 要求的“未完成更新前无法发起新的远控，Host 拒绝新入站（host_updating）”未落地。
- **根因**：强制策略只实现了 UI 不可跳过 + 自动下载安装，没有实现客户端准入层拦截（设计 §7.1 也说明这不是服务端安全硬阻断，但客户端 UX 层应实现）。
- **证据**：
  - `src/P2PRemote.Session/RemoteSessionController.cs` 第 789–795 行仅解析 `host_updating`；全仓库 grep 无发送 `host_updating` 的代码。
  - `src/P2PRemote.App/ViewModels/DevicesViewModel.cs`/`RemoteViewModel.cs` 连接入口无 `IsForced` 判断；`src/P2PRemote.Session/Host/HostAgent.cs` 准入无强制更新状态。
  - `src/P2PRemote.App/ViewModels/SettingsViewModel.cs` 第 732–750 行文案；`src/P2PRemote.App/Resources/UpdatePage.xaml` 第 316/491/829 行“不可跳过”；`RemoteSessionHost` 无 `host_updating` 错误响应。
- **影响范围**：被服务端标记为强制/低于最低兼容版本的旧客户端仍可被远控或主动远控，安全更新可被绕过；同时强制下载失败/离线期间用户实际仍可正常使用，文案与行为不一致。
- **建议修复归属**：**客户端开发**（在 `UpdateCoordinator` 暴露强制待更新状态；`DevicesViewModel/RemoteViewModel` 发起连接前拦截并提示；`HostAgent` 在强制待更新/安装中拒绝新入站并返回 `error{code/errorCode:host_updating, retryAfterMs}`；现有会话走暂停/bye 流程）；**UI**（按实际准入行为调整强制更新说明，避免“需更新后继续使用”与实际不符）。

#### H-09 辅助替换进程信任任意 job 文件，可被用于任意文件替换/启动

- **严重级别**：P1（安全加固；本地同用户可触发）
- **现象**：`P2PRemote.App.exe --update-helper <job.json>` 直接反序列化 job 并执行：`TargetExe`、`StagedExe`、`ExpectedSha256`、`HealthFile`、`RestartArgs`、`RestartWorkingDir`、`ResultFile`、`LogFile` 全部由 job 自带且不做任何路径/来源/签名校验。任何能写一个 JSON 文件并以当前用户启动该 exe 的进程，都可以让 helper 把任意 `staged` 文件（SHA 自定）复制并换位到任意 `target` 路径，或指定任意 `RestartArgs` 启动。若 P2PRemote 以更高权限运行（服务/管理员）或安装目录可写，可被用于持久化/替换其他程序。
- **根因**：设计 §4.4 要求 helper 校验 job 路径、target 文件名/同卷/绝对路径、staged 路径与 SHA 来自可信计划；实现只校验 `staged` 的 SHA 等于 job 里的 `ExpectedSha256`（攻击者自洽），没有验证 job 来源、target 合法性、期望旧版本/旧哈希。
- **证据**：
  - `src/P2PRemote.App/Host/UpdateHelper.cs` 第 15–35 行直接 `JsonSerializer.Deserialize<UpdateJob>` 后调用 `SelfReplaceEngine.RunAsync`。
  - `src/P2PRemote.Update/SelfReplacement.cs` 第 177–216 行只检查 `staged` 存在、`ExpectedSha256` 格式及 `staged` 的 SHA；未校验 `target` 路径/文件名/是否当前安装 exe/是否同卷/是否预期旧版本；第 243–248 行将 job 中任意 `RestartArgs/WorkingDir/HealthFile/ResultFile/LogFile` 用于启动/写入。
  - 最小复现（附录 A 第 9 项）：构造 job 指向 `/tmp/.../victim.exe`（任意目标）与自造 `evil.bin`（自算 SHA），helper 返回 `ok=True` 且 `victim.exe` 被替换为 `EVIL`。
- **影响范围**：本地文件完整性/持久化边界；辅助进程无“只替换自身安装目录内目标”的约束；也放大了 C-02/H-02 等失败场景的破坏面。
- **建议修复归属**：**客户端开发**（job 放在仅当前用户可写且带随机名/权限的目录；helper 校验 target 必须是当前 exe 绝对路径/预期旧 SHA 或版本、staged 必须位于 `updates/staging` 且 SHA 来自可信清单/签名；限制 restart args 白名单、拒绝任意 `--update-helper` 嵌套；或让主进程把计划通过受限句柄/签名传递）。

#### H-10 发布脚本完整性缺口：脏工作区/跳过 tag 绕过、产物与 tag/清单不可复现

- **严重级别**：P1（发布产物不可信/易漂移）
- **现象与根因**：
  1. 脏工作区检查在 `dotnet publish` **之后**，且只在 `SKIP_TAG=0` 时执行：`--skip-tag`（仍会执行 `--skip-upload` 之外的上传）可在脏工作区构建并上传；`--allow-dirty` 时 tag 指向已提交的 HEAD，但产物包含未提交改动，tag 与二进制不一致。
  2. `--skip-build` 直接复用已有 `artifacts/release/v<Version>/...`，不校验该产物是否由当前 HEAD/当前版本构建、不核对内部版本元数据与 `VERSION`。
  3. 发布前不运行 SelfTest/ProtocolIT/AppTests/`--smoke-test`（设计 §6.2 要求“发布前必须跑”）。
  4. 上传后只校验远端资产 **size**，不校验 SHA-256/摘要；不检查本地 `.sha256` 与远端是否一致。
  5. 脚本到 GitHub Release 上传即结束，**不生成/签名清单，也不同步服务端 `update-config.json`**；服务端 README §4.1 要求人工把 `size_bytes/sha256/download_url/version` 抄进 `update-config.json`，极易出现产物 SHA 与清单不一致（客户端下载后哈希失败）或 `size_bytes` 与文件不一致（服务端热加载拒绝）。
  6. 不检查 `UpdateTrustConfig` 占位值是否已替换（C-02 可被发布出去）；不校验构建出的 exe 版本元数据等于 `VERSION`（只 grep csproj 字符串）。
  7. `--from-tag`/默认 notes 依赖本地 git 历史，grafted/shallow 仓库只生成不完整说明（设计已提示，但脚本无检测/告警）。
- **证据**：
  - `scripts/release/release.sh` 第 81–94 行版本/元数据检查；第 110–139 行先 build；第 252–269 行脏工作区检查仅在 `SKIP_TAG=0` 内；第 277–369 行上传与仅 size 校验；全文无 `update-config`/manifest/签名/测试调用。
  - 服务端 `README.md`（`15253fa`）§4.1 第 140–159 行手工录入清单步骤。
- **影响范围**：可发布与 tag 不对应的二进制、带占位信任锚的二进制、未测试的二进制；清单与产物哈希漂移导致客户端下载校验失败；发布不可复现。
- **建议修复归属**：**发布/服务器构建师**（把 build/test/tag/upload/manifest 生成+签名+服务端配置校验固化为一个流程；上传后校验远端 SHA-256；禁止脏工作区对任何上传路径生效；`--skip-build` 校验产物元数据/哈希；检查占位信任锚；检测 shallow/grafted 历史）；**客户端开发**（release 前检查 `UpdateTrust.cs` 非占位、产物版本元数据）。

#### H-11 服务端限速在 frp TCP 隧道后所有客户端共享 `127.0.0.1` 桶，60 次/分全局

- **严重级别**：P1（上线后可用性风险）
- **现象**：推荐部署方式是在 `8.163.29.60` 上通过 frp TCP 隧道将本地 `127.0.0.1:10443` 映射到远程 `10443`。frp TCP 代理连接本地服务时源地址是 `127.0.0.1`，且不会自动附加 `X-Forwarded-For`；服务端默认 `trust_proxy=false`，`clientSource` 返回 `req.socket.remoteAddress`，因此**所有公网客户端共享同一个 127.0.0.1 限速桶**（默认 60 次/分）。超过 60 次/分后所有客户端都收到 429；同时 `trust_proxy=true` 时客户端可伪造 `X-Forwarded-For` 绕过限速（客户端目前不发 XFF，仍是 127.0.0.1）。
- **根因**：限速按 TCP 源地址实现，未考虑 frp 四层隧道/代理场景；没有按 `install_id` 或可信代理头策略处理。
- **证据**：
  - `server/update/update-server.js`（`15253fa`）第 616–644 行 `clientSource/checkRateLimit`；第 661–666 行清单请求限速；`service.trust_proxy` 默认 false（第 176 行）。
  - `server/update/README.md` 第 202–218 行推荐 frp 本地 `127.0.0.1:10443` 隧道。
- **影响范围**：多客户端上线/灰度放大后集中 429，更新检查大面积失败；若开启 trust_proxy 则限速可被绕过。
- **建议修复归属**：**服务器构建师**（在 frp 四层隧道场景下不要依赖 socket IP 做全局桶：按 `install_id`+IP 限速、提高总限额/令牌桶、或让 frp/反向代理提供可信 PROXY protocol/XFF 且只信任代理来源；`trust_proxy` 仅允许可信代理连接时读取 XFF；补充 429 压测）。

#### H-12 暂停期间文件传输/端口映射/剪贴板只是阻塞接收循环，不拒绝新请求/不取消进行中传输/不关闭活动流

- **严重级别**：P1（协议行为与设计不符，易造成超时/陈旧操作）
- **现象**：设计要求暂停期间：文件传输拒绝新 `list/mkdir/download_open/upload_open`（错误码 `session_paused`）、进行中传输取消并保留 `.p2premote-part`；端口映射拒绝新 `stream_open`、活动流发 `stream_close(reason="session_paused")`；剪贴板拒绝新 Offer/取消处理中会话。实现是在各模块的 `RunAsync` 接收循环和部分 handler 开头 `await WaitWhilePausedAsync()`：暂停时整个信道停止接收，**不回复 `session_paused`**，新请求被静默挂起并在恢复后按陈旧状态执行；进行中的下载/上传/端口 TCP 流不被取消/关闭，只是卡住，可能触发对端/本机 TCP 超时或 UI 卡死；剪贴板发送同样被挂起（测试还显式断言“暂停期间发送未完成，恢复后继续发送”）。
- **根因**：用全局暂停闸门替代了各功能模块的显式暂停协议。
- **证据**：
  - `src/P2PRemote.Session/FileTransfer/FileTransferHost.cs` 第 55–70、121–127 行；`FileTransferClient.cs` 第 55–70 行；`PortMappingHost.cs` 第 40–56、121–127 行；`PortMappingClient.cs` 第 40–56 行；`ClipboardSession.cs` 第 74–75、121、174、221、256 行；`SessionPauseTests.cs` 第 274–281 行断言暂停期间发送未完成。
  - 设计 `CLIENT_AUTO_UPDATE_ARCH.md` §5.1 表格明确要求拒绝/取消/`session_paused`。
- **影响范围**：更新下载/等待期间文件传输、端口映射、剪贴板操作长时间冻结，恢复后执行过期请求；端口映射 TCP 流可能超时断开；`session_paused` 错误码从未产生。
- **建议修复归属**：**客户端开发**（Session 功能模块）：暂停时显式拒绝新请求并返回 `session_paused`；取消进行中文件传输/保留 part；关闭活动端口流并发送 `stream_close(reason=session_paused)`；剪贴板取消处理中会话；恢复后允许用户/客户端重新发起；补充对应协议测试。

#### H-13 远控/UI 状态竞态：`HostUpdating` 不复位、错误卡片与更新横幅并列、双端状态互相覆盖

- **严重级别**：P1（用户可见错误/错误分类）
- **现象与根因**：
  1. **`HostUpdating` 在 `session.resume` 后不复位**：控制端收到 `session.updating` 后 `HostUpdating=true`；被控端下载失败发送 `session.resume`，`ControlLoop` 只设 `IsPaused=false`，未清 `HostUpdating`/`HostRetryAfterMs`。之后任何正常断线/会话结束，`OnSessionEnded` 的 `_controller?.HostUpdating == true` 都会把它误判为“被控端更新中”，进入 180s 重连而不是错误卡片。
  2. **错误卡片与更新横幅同时显示**：本地更新已暂停远控并下载时，若连接断开/收到普通 bye，`RemoteViewModel` 的 `OnSessionEnded` 不区分 `_sessionPausedByUpdate/_isUpdatingLocal`，会 `SetFailed`（`IsFailed=true`）而 `IsUpdatingLocal` 仍为 true；`ShowFailedOverlay = IsFailed && RenderErrorText 为空`、`ShowUpdateBanner = IsUpdating`，二者可同时为 true，违反设计“更新期间不显示断线错误卡片/互斥”。`ShowFailedOverlay` 也未加 `!IsUpdating`。
  3. **双端同时更新/对端暂停时横幅文本互相覆盖**：`OnHostUpdating` 无条件写 `_updateBannerText`；`OnHostPausedByPeer` 无条件写“被控端正在更新…”并置 `_isPeerUpdating=true`；`OnHostResumed` 无条件清空 `_updateBannerText`（即使本地更新仍在进行、`_sessionPausedByUpdate=true`），导致本机更新横幅被清空/误标“被控端”；`RemoteUpdateBanner.xaml` 在 `IsPeerUpdating` 为真时优先显示被控端形态。
- **证据**：
  - `src/P2PRemote.Session/RemoteSessionController.cs` 第 758–762 行 `SessionResume` 未清 `HostUpdating`；最小复现（附录 A 第 8 项）输出 `IsPaused=False HostUpdating=True`。
  - `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` 第 2016–2046 行 `OnSessionEnded`；第 512 行 `ShowFailedOverlay`；第 297–300 行 `IsUpdating/ShowUpdateBanner`；第 2836–2900 行 `OnHostUpdating/OnHostPausedByPeer/OnHostResumed`；`src/P2PRemote.App/Views/RemoteWindow.xaml` 第 340、369–373 行。
- **影响范围**：更新失败恢复后正常断线被误当更新重连；本地更新期间断线 UI 同时出现错误卡片与更新横幅；双端更新时状态文案错误/空白。
- **建议修复归属**：**客户端开发**（Session/ViewModel）：`SessionResume` 清 `HostUpdating/HostRetryAfterMs`；`OnSessionEnded` 在 `_sessionPausedByUpdate/_isUpdatingLocal` 时走计划内暂停路径或先恢复本地状态；`ShowFailedOverlay` 增加 `!IsUpdating` 或保证 `IsFailed` 与 `IsUpdating` 互斥；`OnHost*` 更新横幅前判断本地更新状态，保留本地优先/合并状态；**UI** 核对横幅互斥条件。

### 2.3 P2 中

#### M-01 客户端 SemVer 预发布比较与服务器不一致，可能忽略合法更新

- **严重级别**：P2
- **现象**：客户端 `UpdateVersionUtil.Compare` 对预发布标识做 `string.Compare(..., OrdinalIgnoreCase)` 字典序比较，而服务端 `compareSemVer` 按 SemVer 规则“数字标识符按数值、数字 < 字母、区分大小写”比较。`0.2.5-beta.10` vs `0.2.5-beta.2`：服务端判定前者更新，客户端判定前者更旧（`Compare=-1`），`ParseManifest` 会把服务端 `update_available=true` 改回 `false`，忽略更新；大小写差异同样可能不一致。客户端还接受 4 段版本（`UpdateModels.cs` 第 218–233 行允许 2–4 段），而服务端 `parseSemVer` 正则只允许 `major.minor(.patch)` 最多 3 段，4 段会被服务端以 400 `invalid_version` 拒绝。
- **根因**：两端各自实现 SemVer 比较，未共享规范/测试向量。
- **证据**：`src/P2PRemote.Update/UpdateModels.cs` 第 170–192 行；`server/update/update-server.js`（`15253fa`）第 58–107 行；最小复现（附录 A 第 5 项）`Compare(beta.10,beta.2)=-1`，Node 输出 `server compareSemVer=1`。
- **影响范围**：beta/预发布渠道灰度与强制更新判断错误；4 段版本直接 400。
- **建议修复归属**：**客户端开发**（按 SemVer 2.0 完整实现数字/字母标识符比较、大小写敏感、3 段版本校验；与服务器共享测试向量）；**服务器构建师**（确认版本格式约定一致）。

#### M-02 主机白名单/重定向/下载域校验缺失，SPKI 固定仅按 Host 且忽略证书有效期/链错误

- **严重级别**：P2（安全加固/设计偏离）
- **现象**：
  1. 设计要求的 `UpdateEndpoints` 主机允许列表（清单服务域名 + `github.com`/`*.githubusercontent.com`）未实现；`ParseManifest` 只要求 `download_url` 为 `https://`、无 userinfo、≤2048，因此 `https://127.0.0.1:9/internal.exe` 也会被接受（最小复现第 4 项）。
  2. 清单/下载请求的重定向只检查 HTTPS，不检查目标主机；重定向到任意主机仍会跟随，并把原 query（含 `install_id`）带到重定向 URL（最小复现第 3 项：`updates.test -> evil.example` 被跟随且 `update=True`）。
  3. SPKI pin 只对 `uri.Host == ManifestBaseUri.Host` 生效（不限制端口/路径）；pin 命中时只拒绝 `RemoteCertificateNameMismatch`，**忽略证书过期、链不受信任等错误**（自签固定场景可接受，但过期证书仍被接受）。
  4. 由于清单仍需 Ed25519 验签，重定向到其他主机**不能直接伪造清单**；但下载 URL 只有哈希校验（来自已签名清单），若签名服务端/配置被攻破或未来允许未签名字段，可被指向任意内网 HTTPS 主机形成 SSRF；重定向会泄露匿名 `install_id`，并造成非预期出网。
- **根因**：未实现设计 §3.5/§3.3 的主机白名单与重定向约束；pin 回调未检查 `RemoteCertificateExpired`/链策略。
- **证据**：`src/P2PRemote.Update/UpdateClient.cs` 第 110–140 行重定向、第 436–445 行 URL 校验；`src/P2PRemote.Update/UpdateTrust.cs` 第 153–213 行回调；最小复现附录 A 第 3/4 项。
- **影响范围**：SSRF/信息泄露/供应链配置被利用时缺少第二道防线；证书过期不告警。
- **建议修复归属**：**客户端开发**（增加主机白名单并校验每次重定向/下载 URL；对清单主机 pin 同时校验有效期/明确文档化自签例外；重定向不携带 query 到新主机或拒绝跨主机重定向）。

#### M-03 下载无 Range 续传、无 body 读超时/总超时、无取消入口、失败即删 `.part`、不自动重试

- **严重级别**：P2
- **现象**：服务端已实现 `Accept-Ranges: bytes`/206/416，但客户端 `DownloadCoreAsync` 每次开头 `TryDelete(partPath)`、`FileMode.Create`，从不发送 `Range`/读取已有 part；失败/取消也删除 `.part`（`UpdateCoordinator` 同样删除）。`HttpClient.Timeout=30s` 经实测（附录 A 备注）**不覆盖 `ResponseHeadersRead` 后的响应体读取**，因此服务端/中间链路在响应体阶段停滞时下载可无限挂起（设计要求连接 10s/读空闲 30s/总 20 分钟）；UI 无取消按钮/命令；哈希校验失败不会自动重下一次；设计中的 3 次退避续传未实现。
- **根因**：下载器未实现 Range/超时/取消/重试状态机；`HttpClient.Timeout` 误用为全下载超时。
- **证据**：`src/P2PRemote.Update/UpdateClient.cs` 第 488–491、507–565 行；`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 579–601 行；服务端 `update-server.js` 第 769–871 行已支持 Range；实测 HttpClient 行为见附录 A 备注。
- **影响范围**：大文件/弱网下载中断后从零重下；下载停滞无超时/无法取消；磁盘/流量浪费。
- **建议修复归属**：**客户端开发**（支持 Range 续传与 `Content-Range` 校验、保留 `.part`、每读超时/总超时、取消命令、哈希失败自动重下一次、退避重试；UI 增加取消）。

#### M-04 429/`Retry-After` 与失败退避未实现

- **严重级别**：P2
- **现象**：客户端解析了 `Retry-After`，但只在错误文案里显示秒数；`RunLoop` 无论错误类型固定等待 `CheckInterval`（默认 6 小时），没有设计要求的 5m→15m→1h→6h 退避/±10% 抖动；手动重试忽略 Retry-After 立即再发，容易继续 429；503 的 `Retry-After:30` 未特殊处理；429 无冷却状态。结合 H-11 共享桶，用户手动点重试会反复 429。
- **根因**：退避/冷却状态机未实现。
- **证据**：`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 142–156 行、第 311–341 行、第 891–902 行；`UpdateClient.cs` 第 142–156 行。
- **影响范围**：服务端限流/维护时客户端行为不符合契约；自动恢复慢（6 小时）。
- **建议修复归属**：**客户端开发**（按错误分类退避、429 尊重 `Retry-After`/`retry_after` 并记录冷却截止时间、手动重试也提示等待、503 单独文案）。

#### M-05 安装目录不可写/磁盘不足无预检与错误分类，无手动下载入口

- **严重级别**：P2
- **现象**：设计 §4.3/§4.5 要求下载前检查安装目录可写、同卷剩余空间 ≥ size+64MiB，并返回 `install_dir_not_writable`/`disk_full`，UI 提供手动下载入口。实现没有预检/磁盘空间检查；`LaunchHelperProcess` 直接在 target 目录复制 `.updater.exe`，Program Files/只读目录会失败并被统一包装为“启动更新失败：…”，没有专门错误码/手动下载按钮；磁盘满时下载中途失败且删除 `.part`。
- **根因**：预检与错误分类未实现；helper 位置依赖安装目录可写。
- **证据**：`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 695–757、831–861 行；`UpdateCoordinator.cs` 第 594–600 行错误文案；`UpdatePage.xaml` 无手动下载按钮。
- **影响范围**：只读安装目录/磁盘不足场景用户无法理解失败原因，也没有兜底下载方式；部分写入/权限错误信息不明确。
- **建议修复归属**：**客户端开发**（预检目录可写/同卷空间并分类错误；helper 可放数据目录同卷/临时目录；失败保留手动下载链接/哈希）；**UI**（错误状态展示手动下载入口）。

#### M-06 下载/安装期间新发起的远控会话不纳入暂停，退出时被直接杀掉

- **严重级别**：P2
- **现象**：`PrepareHooksAsync` 在更新开始时对 `HooksSnapshot()` 做快照并调用每个 hook；下载/安装期间新打开的 `RemoteViewModel` 会注册新 hook，但 `InstallAsync` 复用已准备的 `_preparedHooks`，不会再调用 `Prepare`；新会话没有保存 resume、没有被 `session.pause`，应用退出时直接断开。强制更新期间同样不阻止新远控（见 H-08）。
- **根因**：安装前钩子只快照一次，且没有“更新中禁止新建会话/动态加入暂停”的机制。
- **证据**：`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 203–224 行快照、第 657–683 行复用 `_preparedHooks`；`RemoteViewModel` 构造函数第 171–177 行注册 hook；`MainViewModel.OpenRemoteWindow` 第 212–228 行无更新状态检查。
- **影响范围**：更新期间新开的远控会话被中断且不自动恢复；用户可绕过暂停流程。
- **建议修复归属**：**客户端开发**（更新下载/安装期间拒绝新建远控或对新会话立即执行暂停并写入 resume 列表；在 `InstallAsync` 前重新快照并补暂停未准备的活跃 hook）。

#### M-07 服务端 ETag/304 与客户端不匹配，304 响应无签名

- **严重级别**：P2（协议契约/缓存）
- **现象**：服务端实现 `ETag`/`If-None-Match` 304（`Cache-Control: private, max-age=60`），但客户端从不发送 `If-None-Match`、不缓存清单，且 `IsSuccessStatusCode` 对 304 为 false，若收到 304 会抛“更新服务返回 HTTP 304”；服务端 304 响应头只有 `ETag/Cache-Control/X-P2P-Key-Id`，没有 `X-P2P-Signature`。此外服务端 `buildEtag` 删除 `issued_at`，未来加入 `expires_at` 若每次变化也必须排除，否则 ETag 永不命中。
- **根因**：两端对条件请求/缓存实现不同步。
- **证据**：`server/update/update-server.js`（`15253fa`）第 592–610、727–737 行；`src/P2PRemote.Update/UpdateClient.cs` 第 90–93、110–140 行。
- **影响范围**：服务端 ETag 设计未发挥作用；未来启用缓存时 304 会被当错误；加入 `expires_at` 后可能破坏 ETag 稳定性。
- **建议修复归属**：**客户端开发**（实现清单缓存 + `If-None-Match` + 304 处理，304 沿用已验签缓存）；**服务器构建师**（确认 ETag 排除 `issued_at/expires_at`；文档化 304 无签名语义）。

#### M-08 服务端仍部署 1MiB 占位测试包与 beta 强制测试条目

- **严重级别**：P2（误发布/回滚风险）
- **现象**：`server/update/README.md` §7 与 `DEPLOY_REPORT` §6 明确记录线上 `packages/` 中为 1MiB 文本占位 `.exe`，stable 两个条目走 allowlist 测试 id，`beta` 的 `win-x64-beta-0.2.5` 为 `mandatory=true` 测试条目。任何把频道切到 beta（环境变量/`preferences.json`）的真实客户端会收到强制更新，下载占位文本通过 SHA 校验，helper 替换 exe 后新进程健康失败回滚；stable 若测试 install_id 命中也会下载占位包。
- **根因**：联调占位数据仍留在线上配置/包目录，发布前未替换为真实 `P2PRemote.App.exe` 并停用测试条目。
- **证据**：`server/update/README.md`（`15253fa`）第 220–231 行；`DEPLOY_REPORT_2026-12-28.md` 第 148–156 行；`update-config.example.json` 第 23–89 行。
- **影响范围**：测试渠道/误命中用户触发无效强制更新、健康失败回滚、日志噪音；真实发布前必须清理。
- **建议修复归属**：**服务器构建师/运维**（上线真实包前移除/停用占位 release，尤其 beta mandatory 测试条目；正式发布流程强制核对 sha/size/真实 exe；把测试条目放到独立 channel/allowlist 并默认关闭）。

#### M-09 `UpdateResumeStore` 边界问题：缺失时间戳绕过 TTL、DPAPI 失败静默、重启窗口可见性未恢复

- **严重级别**：P2
- **现象**：
  1. `TryTake` 的 TTL 判断为 `if (created > 0 && now - created > age)`：若 `resume.bin` 缺失/为 0 的 `CreatedUnixMs`（损坏、旧格式、手工写入），永不过期（最小复现附录 A 第 6 项）。
  2. DPAPI 解密失败（跨用户/跨机器/损坏）时静默把 `ConnectionPassword` 置 null 并仍返回 info，`MainViewModel` 会直接打开跨账号远控窗口，随后报“需要连接密码”，而不是提示用户重新输入密码。
  3. `Save` 吞掉所有异常；失败无日志。
  4. 恢复窗口总是 `window.Show()`，不恢复之前窗口可见性/最小化状态；重启时也未追加 `--minimized`，托盘隐藏启动更新后会弹出主窗口并可能抢焦点（设计 §2.3/§5.5 要求不抢焦点）。
- **根因**：TTL 条件/失败分支与窗口状态恢复未按设计实现。
- **证据**：`src/P2PRemote.App/Services/UpdateResumeStore.cs` 第 42–68、70–114 行；`src/P2PRemote.App/ViewModels/MainViewModel.cs` 第 178–210 行；`RemoteViewModel` 恢复后 `window.Show()` 第 227 行；`App.xaml.cs` 第 147–157 行启动最小化逻辑。
- **影响范围**：损坏/旧 resume 被长期重放；跨账号恢复失败体验差；隐藏启动变弹窗。
- **建议修复归属**：**客户端开发**（缺失/异常 `CreatedUnixMs` 视为过期；DPAPI 解密失败时返回明确“需要重新输入密码”状态或丢弃并提示；记录 Save 失败；保存/恢复窗口可见性并追加 `--minimized`）；**UI**（恢复等待/重输密码提示）。

#### M-10 完整 `install_id` 写入日志并进入诊断包

- **严重级别**：P2（隐私/设计约定）
- **现象**：`UpdateCoordinator` 每次检查日志写入完整 `install_id`：`install_id={_installId}`；GUI 写入 `%LocalAppData%\P2PRemote\update.log`，headless 写入 `host.log`（配置目录）。`DiagnosticsExporter` 会收集 `dataDir` 及 `configDir` 下 `*.log`，`DiagnosticMask.SanitizeLogLine` 只脱敏 password/token/device_id/9 位设备码/用户路径，不脱敏 `install_id`（UUID/32hex），因此诊断包会带出完整匿名安装标识。设计 §2.4 要求“日志不记完整 install_id”。
- **根因**：日志语句直接输出 `_installId`，脱敏规则未覆盖 `install_id`。
- **证据**：`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 359 行；`App.xaml.cs` 第 163–173 行；`HostHeadlessRunner.cs` 第 105 行；`DiagnosticsExporter.cs` 第 733–754 行；`DiagnosticLog.cs` 第 79–91 行。
- **影响范围**：日志/诊断包泄露完整 install_id（用于灰度分桶/稳定标识），违背匿名设计约定。
- **建议修复归属**：**客户端开发**（日志只记前缀/哈希或完全去掉；`SanitizeLogLine` 增加 `install_id`/UUID 脱敏；测试覆盖）。

#### M-11 清单 schema/错误细节与工具校验缺口

- **严重级别**：P2
- **现象**：
  1. 客户端完全不校验 `schema_version`（服务端固定 1）；未来服务端升 schema 2 时客户端仍按旧字段解析，违背设计“遇到更大版本按兼容字段处理或提示”。
  2. 服务端 `verify-response.js` 不校验 `expires_at`（导致 C-01 未被发现），也不校验 `release.version > current_version`、`mandatory` 与 `forced_reason` 一致性。
  3. 服务端 `reason=no_release`（`latest_version=null`）时客户端 `ParseManifest` 回退版本为当前版本，UI 显示“已是最新版本”，而非“暂无可用发布”；`503 release_unavailable` 被客户端映射为通用“更新服务返回 HTTP 503”，未按设计提示“更新服务暂不可用，请重试”；`503` 的 `Retry-After` 未利用。
  4. 服务端 `loadState` 允许同一版本在不同 channel 配置不同 sha/包（设计 §6.4 要求同一版本同一二进制）；`parseSemVer` 接受 major/minor/patch 前导零（客户端/规范不一致）。
- **根因**：两端字段/错误码校验与提示未逐项对齐。
- **证据**：`src/P2PRemote.Update/UpdateClient.cs` 第 278–452 行；`server/update/update-server.js` 第 58–107、229–342、446–555 行；`server/update/tools/verify-response.js` 第 92–120 行；`SettingsViewModel.cs` 第 687–720 行。
- **影响范围**：schema 演进不兼容、工具无法提前发现契约漂移、错误提示不准确。
- **建议修复归属**：**客户端开发 + 服务器构建师**（明确 `schema_version` 处理、`no_release` 文案、503 错误映射/Retry-After；`verify-response.js` 增加完整契约校验；服务端配置校验增加同版本跨频道 sha 一致性）。

#### M-12 UI 文案/入口与实现不一致（强制说明、远控不中断、Host 侧无更新状态）

- **严重级别**：P2（UI/产品一致性）
- **现象**：
  1. `UpdatePage.xaml` 第 863–864 行“远控不中断：安装时自动暂停远控会话，重启完成后自动重连”在当前实现下并不保证（H-04 TTL/多窗口、H-05 单次重连）；“失败可回滚：新版本健康检查失败会自动恢复上一版本并提示重试”在 H-03 回滚失败场景不成立。
  2. `SettingsViewModel` 强制更新描述“需更新后继续使用/不可跳过”（第 743/747/749 行）与 H-08 未实现准入拦截不一致；实际离线/下载失败时用户仍可继续使用与发起远控。
  3. 被控端 UI 没有“控制端正在更新”状态：`RemoteSessionHost.ControlLoop` 收到 `session.updating` 只记日志（第 854–856 行），`HostViewModel/HostView.xaml` 无对应属性/文案；设计 §5.4 要求 Host 状态区/托盘展示。
  4. 设置页无更新渠道切换、自动检查/仅检查不下载开关、手动下载入口；`UpdatePreferences.AutoInstallOptional` 未接入 GUI（`App.xaml.cs` 未读取），headless 硬编码 `true`。
- **根因**：UI 阶段按设计稿文案落地，但部分后端能力/准入/恢复路径尚未闭环。
- **证据**：`src/P2PRemote.App/Resources/UpdatePage.xaml` 第 863–886 行；`SettingsViewModel.cs` 第 732–750 行；`RemoteSessionHost.cs` 第 854–856 行；`HostView.xaml` 无更新绑定；`App.xaml.cs` 第 97–118 行；`HostHeadlessRunner.cs` 第 101 行；`UpdatePreferences.cs` 第 18–19 行。
- **影响范围**：用户预期与实际行为不一致；Host 侧用户不知道控制端在更新；无法从设置切换 beta/关闭自动检查。
- **建议修复归属**：**UI + 客户端开发**（按实际能力修正文案或补齐实现；Host 增加“控制端正在更新”状态；设置页接入 channel/auto_check/手动下载/取消；明确 AutoInstallOptional 策略）。

### 2.4 P3 低

#### L-01 `UpdateCoordinator.DownloadAsync` 失败仍返回 `true`

- **严重级别**：P3
- **现象/根因**：`DownloadAsync` 中 `DownloadCoreAsync` 返回 false 时设置 `preparedForResume`，但方法末尾无条件 `return true;`（第 513–548 行）。当前仓库无调用方（`SettingsViewModel` 直接 `InstallAsync`/`CheckNowAsync`），但一旦后续接入 UI/测试会误判成功。
- **证据**：`src/P2PRemote.App/Services/UpdateCoordinator.cs` 第 481–549 行。
- **建议修复归属**：**客户端开发**（返回实际 `ok` 结果并清理未使用路径）。

#### L-02 清理/健壮性/配置小问题

- **严重级别**：P3
- **现象**：
  1. 成功后健康文件（含 token）不删除（仅失败时 `AcquireHealthFileCleanup`）；`IsHealthy` 允许空 token；helper `.updater.exe`、`updates/jobs/*.json`、旧版本 staging、`.old` 删除失败残留无清理。
  2. `UpdateCoordinator.LastInstallResult` 只存属性未在 UI 使用；成功更新后无“已更新到 vX”反馈（可选）；`UpdatePreferences.AutoInstallOptional` 未接 GUI；无 `P2PREMOTE_UPDATE_DISABLED` 环境开关（设计 §4.1 提到测试禁用）；无清单本地缓存/离线展示；周期检查无 ±10% 抖动；下载进度回调每 0.5% 触发 `NotifyStateChanged`，高频时 UI 刷新超过设计 ≤4 次/秒。
  3. `UpdatePaths.LoadOrCreateInstallId` 非原子写且不校验已有内容格式；`UpdatePaths.TryReadInstallResult` 损坏时静默 null。
- **证据**：`SelfReplacement.cs` 第 254、339–378、380–392 行；`UpdateCoordinator.cs` 第 137、560–574 行；`UpdatePaths.cs` 第 44–73 行；`UpdateConfiguration.cs` 全文。
- **影响范围**：磁盘残留、测试确定性、UI 刷新频率、诊断可观测性。
- **建议修复归属**：**客户端开发**。

#### L-03 服务端/发布次要安全加固

- **严重级别**：P3
- **现象**：
  1. 服务端未发送 `Strict-Transport-Security`（设计 §3.1 要求启用 HSTS）。
  2. `trust_proxy=true` 时无来源校验，任意客户端可伪造 `X-Forwarded-For` 绕过限速；下载/健康端点无独立限速/带宽保护。
  3. `Content-Disposition` 仅去掉引号，配置中文件名含控制字符时存在头注入面（配置为管理员可控）。
  4. SPKI pin 命中时忽略证书过期/链错误（见 M-02）；Ed25519 `Verify` 未拒绝小阶公钥/R（当前公钥固定，风险低）；`UpdateTrustConfig` 支持多 pin/key，但服务端单密钥轮换需要先发布信任新 key 的客户端（流程已文档化）。
  5. 发布脚本 REST 上传使用 `curl -H "Authorization: Bearer ${TOKEN}"`，token 出现在进程 argv（同机其他用户可见）；SSH key 路径未引号转义；无 dry-run。
  6. 服务端 `update-server.js` `uncaughtException/unhandledRejection` 只记日志不退出，进程可能带病运行；看门狗只查 health。
- **证据**：`server/update/update-server.js`（`15253fa`）第 558–563、616–644、796–872、951–956 行；`scripts/release/release.sh` 第 233–236、334–355 行。
- **影响范围**：安全加固/运维可观测性；不影响主流程功能。
- **建议修复归属**：**服务器构建师/发布负责人**。

#### L-04 发布说明与版本读取细节

- **严重级别**：P3
- **现象**：`release.sh` 从 git 历史生成 notes，不检测 grafted/shallow 仓库（当前克隆即 grafted，notes 会不完整）；`BuildInfo.Version`（AssemblyMetadata）与 `AppVersionInfo.Display`（AssemblyInformationalVersion）是两套读取路径，若构建时单独覆盖 InformationalVersion 会出现设置页/诊断版本与更新请求版本不一致。
- **证据**：`scripts/release/release.sh` 第 154–190 行；`src/P2PRemote.App/Infrastructure/BuildInfo.cs` 第 10–22 行；`src/P2PRemote.App/Services/AppVersionInfo.cs` 第 8–30 行。
- **建议修复归属**：**发布/客户端开发**（检测 shallow/grafted 并报错/用 Compare API；统一版本读取源）。

## 3. 已核查未发现问题的点（供回归参考）

- Ed25519 清单验签使用**原样响应体字节**（`UpdateClient.cs` 第 94–101、158–211 行），签名先于 JSON 解析，篡改/未知 key/缺签名均 fail closed；服务端对定稿 `Buffer` 签名并直接写出（`update-server.js` 第 578–590、738–741 行）。
- 客户端支持多 `key_id`/多公钥/多 SPKI pin（`UpdateTrust.cs` 第 29–34、160–210 行；`UpdateTrustTests.cs` 覆盖轮换）；HTTPS 强制、拒绝 userinfo、拒绝 HTTP 下载地址、大小/SHA-256/notes 上限校验存在。
- 服务端 `/download/<release_id>/<filename>` 使用 `releasesById` 查找 + 文件名精确匹配；配置加载时对 `file` 做绝对路径/`..`/`packages_dir` 前缀校验（`update-server.js` 第 286–303、801–817 行），未发现下载路由路径穿越。
- 服务端配置热加载失败保留旧配置、密钥 ACL/部署脚本/看门狗/回滚文档较完整；服务端日志未记录 `install_id`（客户端日志问题见 M-10）。
- 下载后 SHA-256 与 `size_bytes` 校验、失败删除不可信文件、不执行未校验文件（`UpdateClient.cs` 第 547–558 行）；`SelfReplaceEngine` 换位前再次校验 staged SHA 与复制后 SHA。
- 现有 SelfTest 更新/信任/暂停用例均可运行通过；本次 quick 运行仅无关的“ARQ 丢包/乱序/重复”用例偶发超时（非更新功能）。

## 附录 A：最小复现证据

### A.1 审查环境与现有测试

- `dotnet`：`/home/trae/dotnet/dotnet`（SDK 10.0.100）。
- 运行 `dotnet run --project tests/P2PRemote.SelfTest/P2PRemote.SelfTest.csproj -c Release -- --quick`：
  - 所有更新相关用例（TLS 固定、Ed25519 签名/过期、清单解析、下载校验、协调器、强制失败恢复、自替换、健康参数、会话暂停/恢复、剪贴板暂停）均 `[PASS]`。
  - 唯一失败为无关用例 `ARQ 丢包/乱序/重复下可靠传输: TimeoutException`（非本次更新改动）。

### A.2 最小复现程序（临时工程 `/tmp/p2p-audit`，引用工作区 `P2PRemote.Update`/`Session`/`Transport`/`Video` 并链接 `UpdateResumeStore.cs`）

运行命令：

```bash
cd /tmp/p2p-audit && /home/trae/dotnet/dotnet run -c Release
```

实际输出：

```text
[REPRO] 默认信任占位值: UpdateSecurityException: 更新信任配置未内置真实值（需替换 SPKI SHA-256 指纹与 Ed25519 公钥，fail closed）
[REPRO] 服务端无 expires_at 清单: UpdateSecurityException: 更新清单缺少 expires_at（防重放校验失败，fail closed）
[REPRO] 重定向非白名单主机: 请求主机=updates.test,evil.example update=True
[REPRO] download_url 主机白名单: 接受 https://127.0.0.1:9/internal.exe（无主机白名单）
[REPRO] SemVer 预发布比较: Compare(beta.10, beta.2)=-1（应为 >0；IsNewer=False）
[REPRO] resume TTL 缺失时间戳: CreatedUnixMs=0 仍被接受 DeviceId=123456789
[REPRO] 第二次 session.pause 复用旧 ack: first=True second=True elapsed=0ms pauseMsgs=1（第二次对端未回包却立即成功）
[REPRO] session.resume 后 HostUpdating: IsPaused=False HostUpdating=True（resume 后仍为 true）
[REPRO] 辅助进程任意路径替换: ok=True 任意 target=/tmp/p2p-audit-selfrep-fef2ef8d2dab479396dca5893e61905e/victim.exe 被替换=True
```

> 说明：第 7、8 项输出前缀显示为 `[UNEXPECTED]` 仅因脚本把“符合预期复现”的布尔条件命名反了；详情字段即为缺陷证据（第二次 pause 0ms 返回 true、pauseMsgs=1；resume 后 `HostUpdating=True`）。

Node 核对服务端 SemVer：

```bash
cd /tmp/update-audit/server/update && node -e '
const s=require("./update-server.js");
console.log(s.compareSemVer(s.parseSemVer("0.2.5-beta.10"), s.parseSemVer("0.2.5-beta.2")));
'
# 输出: 1
```

### A.3 HttpClient.Timeout 实测备注（M-03）

用最小 .NET 10 程序（`/tmp/http-timeout-test`）设置 `HttpClient.Timeout=500ms`，使用 `HttpCompletionOption.ResponseHeadersRead`，服务端立即返回响应头后延迟 2.5s 才发 body：

```text
headers ok
body ok len=10
```

证明 `HttpClient.Timeout` 不覆盖 `ResponseHeadersRead` 后的响应体读取；客户端下载没有独立的读空闲/总超时。

### A.4 服务端文件位置说明

`server/update` 不在当前工作区 HEAD，已从 git 对象提取到 `/tmp/update-audit/server/update`（来源 `15253fa`）用于逐行核对；报告中的 `server/update/...` 行号均指该提交。

## 附录 B：建议修复优先级

1. **立即（阻断解除）**：C-01（服务端补 `expires_at` + 工具校验）、C-02（客户端写入真实信任锚 + 发布检查）、C-03（合入分支 + frp 10443 打通 + 真实响应联调）。
2. **上线前（稳定性/安全）**：H-01/H-02/H-03（更新锁、崩溃恢复、健康/回滚）、H-04/H-05（resume 时机/列表 + 重连宽限）、H-06/H-07（暂停回执/输入卡键）、H-09（helper job 校验）、H-10（发布脚本）、H-11（frp 限速）、M-08（清理占位测试包）。
3. **随后（协议/体验）**：H-08（强制准入，需求确认）、H-12（功能信道暂停协议）、H-13（状态互斥）、M-01~M-07、M-09~M-12、P3 项。
