# 客户端自动更新 + 服务端可下发更新：架构设计

> 状态：**架构结论（拟实施，尚未实现）**。本文只定义模块边界、协议契约、状态机与风险，不把任何新能力描述为已上线。
>
> 依据：仓库当前代码（`src/`、`server/`、`PROTOCOL.md`、`server/PROTOCOL.md`、`README.md`、`scripts/`）与 `v0.2.4` 现状；服务端改造由服务器构建师按第 3 节契约实施。

## 0. 结论摘要

1. **更新器位置**：新增独立类库 `P2PRemote.Update`（`net10.0`，不依赖 WPF）；`P2PRemote.App` 是唯一分发产物，更新协调器内嵌在 App 进程中，GUI 与 `host --headless` 共用。
2. **单文件自替换**：推荐 **“同 exe 复制的辅助进程 + 重命名原子换位”**：把当前 `P2PRemote.App.exe` 复制到更新目录，用 `--update-helper <plan>` 启动为无窗口辅助进程，等待主进程退出后换位、启动新版本、做健康确认，失败自动恢复旧版。**不新增分发文件、不安装 Windows 服务、不原地覆盖运行中的 exe、不自动提权**。
3. **版本清单服务**：作为独立 HTTPS 服务放在 `server/update/`，建议部署到 8.163.29.60；**不得复用现有明文 HTTP Auth 的 10163 作为清单入口**。灰度命中由**服务端**判定，客户端只上报匿名 `install_id`、渠道、平台、当前版本并执行服务端返回的决议。
4. **远控中更新**：**不新增 mux 信道**，复用信道 0 的 JSON 控制消息（能力协商 `session.update.v1`），新增 `session.pause / session.paused / session.resume / session.updating`，并给 `bye`、`hello`、`error` 增加可选字段。暂停期间保留 ARQ 连接（5s Ping / 30s Idle），暂停视频、输入、剪贴板、文件传输、端口映射；真正切换 exe 时才发 `bye(reason=updating)` 并进入“可恢复暂停”，重启后自动重连。
5. **当前阻塞项**：现有服务端只有 `http://8.163.29.60:10163`，仓库没有 HTTPS 域名、证书与部署位置，也没有发现 `.github/workflows` 或发布上传脚本；“沿用自动上传约定”无法从仓库核实。需要用户确认的问题集中在第 8 节，其中 **HTTPS 域名/证书** 与 **发布上传约定** 是实施前必须确认的阻塞项。

---

## 1. 现状核对（设计约束）

| 维度 | 仓库现状 | 对更新的约束 |
|---|---|---|
| 产物形态 | `P2PRemote.App` 为 WPF 统一桌面端（控制端 + 被控端），`win-x64` 自包含、可单文件发布；`P2PRemote.Client` 是调试工具 | 只更新 `P2PRemote.App.exe`；不分发第二个常驻 exe |
| Host 形态 | Host 已合并进 `P2PRemote.App`，`P2PRemote.App.exe host --headless` 运行 `HostAgent`，GUI 与 Host 同进程（`App.xaml.cs`、`HostHeadlessRunner.cs`） | 更新重启会同时重启控制端与被控端角色，必须统一协调 |
| 版本号 | `Directory.Build.props` 与 `P2PRemote.App.csproj` 各写了一份 `0.2.4`；设置页从程序集版本读取 | 必须收敛为单源，否则 exe、清单、tag 会漂移；建议以 App csproj 为准 |
| 服务端传输 | Auth 为明文 HTTP（公网 10163 → 内网 8080）；Punch/Relay 为 UDP；现有源码零第三方依赖 | 清单必须另走 HTTPS；不能把下载地址或清单降级到 HTTP |
| mux 信道 | 0 控制 JSON / 1 视频 / 2 输入 / 3 剪贴板 / 4 终端（未实现）/ 5 文件传输 / 6 音频（保留）/ 7 端口映射（`MuxChannelIds`、`PROTOCOL.md`） | 任务描述中的“1/4/5/6”与仓库实际编号不同；更新控制复用一个已有 JSON 信道，不动 1/4/5/6 |
| 远控会话 | `RemoteViewModel.StartCoreAsync` 建连；`RemoteSessionController` 控制循环只处理 `display.result`；`RemoteSessionHost` 的视频/控制循环在 `RunAsync`/`ControlLoopAsync`；`RemoteViewModel.OnSessionEnded` 无条件进入错误卡片 | 需要显式“计划内暂停/更新中”路径，不能复用错误流 |
| 现有更新入口 | 设置页“检查更新”按钮已存在，`SettingsViewModel.CheckUpdateAsync` 仅弹占位 Toast | UI 只替换该入口，不需要重做设置页结构 |
| 单实例/锁 | `NamedMutexLock` 按 `host.json + 数据目录` 防 App 双开，Host 另持 `host.json` 占用锁 | 更新需要一个独立的、按 exe 安装路径的更新锁 |
| 连接/输入/LAN | 单 UDP socket 统一承载 LAN/Punch/Relay；输入闸门已有 `SetPaused`/`ReleaseAll`；ARQ 5s Ping、30s Idle（`TransportOptions`） | 更新走独立 HTTPS TCP，不碰 UDP socket；暂停必须复用输入闸门，不改发现/选路/协议语义 |
| 发布现状 | `main` 上有 `chore(release): v0.2.4`，tag `v0.2.4`；单文件发布命令在 `README.md` 4.3 节；仓库无 CI workflow、无 release 脚本 | 需要把“改版本 → 构建 → 打 tag → 上传 → 写清单”固化为契约；自动上传细节待确认 |

参考位置：`src/P2PRemote.App/P2PRemote.App.csproj`（版本、`PublishSingleFile`、运行时）、`Directory.Build.props`（版本重复）、`src/P2PRemote.App/Program.cs`（入口）、`src/P2PRemote.App/Host/HostHeadlessRunner.cs`、`src/P2PRemote.Transport/TransportConstants.cs`（`MuxChannelIds`）、`src/P2PRemote.Session/ControlChannel.cs`、`src/P2PRemote.Session/RemoteSessionHost.cs`、`src/P2PRemote.Session/RemoteSessionController.cs`、`src/P2PRemote.App/ViewModels/RemoteViewModel.cs`、`src/P2PRemote.App/ViewModels/SettingsViewModel.cs`、`server/auth/auth-server.js`、`server/PROTOCOL.md`。

---

## 2. 客户端架构中的位置

### 2.1 分层与依赖

```text
P2PRemote.App（WinExe，WPF + host headless 入口，单文件发布）
 ├─ 入口分流 Program.Main：--update-helper → UpdateHelperRunner（无 WPF / 无控制台窗口）
 ├─ App.xaml.cs：实例锁 → 启动 AppUpdateService → 主窗口/托盘
 ├─ 更新呈现：UpdateViewModel / UpdatePage（UI 阶段设计）；SettingsViewModel；“关于”页入口；RemoteViewModel 内的远控更新覆盖层
 ├─ AppUpdateService：协调 UpdateCoordinator ↔ 活跃远控会话 ↔ Host ↔ 退出/重启
 ├─ Host：HostViewModel / HostHeadlessRunner / HostAgent（与主进程同生命周期）
 ├─ SettingsService / SessionStore / TrayService（沿用）
 └─ P2PRemote.Update（新增类库）
      ├─ UpdateManifestClient（HTTPS + ETag）
      ├─ SemVersion / UpdatePolicy
      ├─ UpdateDownloader（Range 续传 + SHA-256）
      ├─ UpdateStateStore / UpdateJournal / UpdateRecovery
      ├─ UpdateCoordinator（检查/下载/校验/调度状态机）
      └─ UpdateHelperRunner（替换进程逻辑，可独立单测）
P2PRemote.Session
 ├─ ControlChannel / ControlMessage：信道 0 的更新协调消息（可选字段）
 ├─ RemoteSessionController / RemoteSessionHost：发送/接收暂停与更新状态
 ├─ Host/HostAgent、HostSessionRunner：被控端更新前收尾与重连监听
 └─ Input / Clipboard / FileTransfer / PortMapping：暂停适配（不改线协议）
P2PRemote.Transport：ARQ / MuxChannel（不改）
P2PRemote.Video / Media.Windows：不改
```

### 2.2 新增模块与职责

| 模块/类（拟新增） | 归属 | 职责 |
|---|---|---|
| `UpdateContracts.cs` | `P2PRemote.Update` | 清单请求/响应 DTO、`UpdateState`、`UpdateErrorCode`、`ReleaseInfo`；只做解析与合法性校验 |
| `SemVersion.cs` | `P2PRemote.Update` | SemVer 2.0 解析与比较（含预发布号）；与 `System.Version` 区分，防止 `0.2.10 < 0.2.9` 类错误 |
| `UpdateManifestClient.cs` | `P2PRemote.Update` | `GET` 清单、查询参数、`If-None-Match`/304、超时、大小上限、TLS/HTTPS 校验、错误映射；测试可注入 `HttpMessageHandler` |
| `UpdateDownloader.cs` | `P2PRemote.Update` | 流式下载到同卷 `.part`、Range 续传、进度回调、大小/超时上限、SHA-256 校验；不执行下载文件 |
| `UpdateStateStore.cs` | `P2PRemote.Update` | `install_id`、缓存清单、staged 产物、`apply.json`/`resume.bin`/`result.json` 的路径与原子读写；根目录可注入（测试用临时目录） |
| `UpdateCoordinator.cs` | `P2PRemote.Update` | 检查（启动/定时/手动）、下载、校验、调度安装、退避、单飞锁；暴露状态与事件，不直接依赖 WPF/Session |
| `UpdateJournal.cs` / `UpdateRecovery.cs` | `P2PRemote.Update` | 替换前写日志、启动时对账（清理 `.old`/`.failed`、读取 helper 结果、恢复未完成状态） |
| `UpdateHelperRunner.cs` | `P2PRemote.Update` | 辅助进程：校验计划 → 等父进程退出 → 重命名换位 → 启动新版 → 等就绪 → 失败恢复旧版；写结果文件与日志 |
| `UpdateEndpoints` | `P2PRemote.Session` 或 App | 清单 HTTPS 基址/主机白名单（实施前由用户确认域名）；**无 HTTP 回退** |
| `AppUpdateService.cs` | `P2PRemote.App` | 应用层编排：把 `UpdateCoordinator` 与 `RemoteSessionRegistry`、`HostAgent`、`RequestExit`、`UpdateResumeStore` 串起来 |
| `UpdateResumeStore.cs` | `P2PRemote.App` | 控制端自更新后的恢复上下文：DPAPI（CurrentUser）加密、短 TTL、一次性读取；不落明文密码/票据 |
| `IUpdatePausableSession` / `UpdateSessionRegistry` | `P2PRemote.App` + Session | 注册所有活跃远控会话（控制端窗口 + Host 当前入站会话），统一暂停/恢复/告别 |
| `UpdateViewModel` / 更新页 | `P2PRemote.App`（UI 阶段） | 版本、更新说明、下载进度、校验/安装状态、错误与重试；不弹 `MessageBox` |
| `ControlMessage` 扩展 | `P2PRemote.Session` | 更新协调消息与能力字段；只加可选 JSON 字段 |
| `ISessionPauseGate` 适配 | `P2PRemote.Session` | 视频采集循环暂停、输入暂停、剪贴板/文件/端口映射暂停；不改各自线协议 |

> 依赖方向：`App → Update`、`App → Session`、`Session` 不引用 `Update`；远控暂停协议留在 `Session` 内，更新器不需要知道 ARQ。

### 2.3 进程角色与生命周期

| 角色 | 启动方式 | 生命周期 | 约束 |
|---|---|---|---|
| 主 App 进程（GUI / 托盘） | 用户启动、登录自启任务 | 常驻；拥有 `UpdateCoordinator`、`HostAgent`、所有远控窗口 | 定时/手动检查；安装时通知所有会话并退出 |
| 主 App 进程（`host --headless`） | 计划任务/CLI | 常驻无 UI；同时拥有 Host 与更新协调器 | 日志写 host/update 日志；无弹窗；可选更新默认等空闲会话再装，强制更新走暂停协议 |
| 更新辅助进程 | 主进程把**当前 exe 复制**到 `<安装目录>\.p2premote-update\helper\<version>\P2PRemote.App.exe` 后，以 `--update-helper <plan>` 启动 | 一次性、秒级；只做替换/回滚，不联网、不加载 WPF、不监听端口、不创建前台窗口 | WinExe 子系统 + `CreateNoWindow`；等待父 PID 退出；日志写 update 日志；不自我更新 |
| 新版本 App 进程 | helper 用原参数 + 内部环境变量启动 | 与主 App 相同 | 启动后发“就绪”信号；读取 `result.json`/`resume`，恢复主窗口隐藏状态与远控会话 |

要点：

- **没有新的常驻服务/守护进程**。辅助进程只在替换瞬间存在；不注册 Windows 服务，避免 Session 0 无法抓屏的问题（现有 Host 依赖交互桌面，见 `README.md`）。
- 不新增分发文件。辅助进程就是同一单文件 exe 的复制体；更新完成后由新进程清理旧副本。
- GUI 主窗口被隐藏/最小化到托盘时，不自动更新后重新弹出主窗口：helper 启动参数沿用原参数；隐式启动时追加 `--minimized`，仅恢复之前存在的远控窗口（不抢焦点）。

### 2.4 数据目录、锁与设置

建议目录（`AppContext.BaseDirectory` 为 exe 所在目录；状态目录用现有 `%LocalAppData%\P2PRemote`）：

```text
<exe 目录>\P2PRemote.App.exe                          # 被替换目标
<exe 目录>\.p2premote-update\                         # 与 exe 同卷，保证 rename 原子性；仅存放临时更新物
  ├─ downloads\<version>\P2PRemote.App.exe.part
  ├─ staged\<version>\<sha256>\P2PRemote.App.exe
  ├─ helper\<version>\P2PRemote.App.exe
  ├─ apply.json                                       # 给 helper 的计划（不含密码）
  ├─ P2PRemote.App.exe.old / .failed                  # 仅替换瞬间存在
  └─ helper.log

%LocalAppData%\P2PRemote\
  ├─ session.json / settings.json / host.json / lan_identity.json / data.json（服务端不在客户端）
  ├─ install_id                                       # 首次运行生成的随机 UUID，不是设备码/硬件指纹
  ├─ update\
  │   ├─ state.json                                   # 上次检查、上次结果、退避时间
  │   ├─ preferences.json                             # channel（默认 stable）、auto_check、auto_install_idle；GUI/headless 共用
  │   ├─ manifest-cache.json                          # 响应 + ETag + fetched_at
  │   ├─ resume.bin                                   # 仅控制端自更新且需要恢复凭证时，DPAPI 加密，短 TTL
  │   └─ result.json                                  # helper 写，新/旧主进程读
  └─ logs\update.log                                  # 轮转；不记密码、票据、完整 install_id
```

> 更新偏好单独放 `update/preferences.json`（GUI 设置页读写，headless 读取同一文件），不塞进 Host 共享配置；避免更新设置与 Host/控制端配置互相影响。

- 若 exe 目录不可写：**不自动提权**，返回 `install_dir_not_writable`，UI 提供“手动下载”入口。推荐安装到 `%LocalAppData%\P2PRemote\app\P2PRemote.App.exe` 或用户可写的便携目录；当前自启脚本指向构建输出目录（`scripts/windows/install-host-autostart.ps1`），安装路径需用户确认。
- 锁：
  - 更新互斥锁按**安装目录绝对路径**命名（`P2PRemote.Update.<hash>`），与现有按 `host.json` 的 App/Host 锁分离；
  - 安装前检查同一 exe 路径的其他进程；有则记录 `other_instances_running` 并延后，不强制杀进程；
  - 更新流程不改动 `host.json`、`settings.json`、`session.json`、LAN 信任文件；新旧版本必须能互读这些文件。

### 2.5 与现有入口/UI 的接线点

- `Program.Main`：最优先识别 `--update-helper <plan>`（在 `DpiAwareness.EnsurePerMonitorV2()` 和 `AppStartupOptions.Parse` 之前即可），直接调用 `UpdateHelperRunner.Run`；不进入 WPF、不初始化 `Application`。
- `App.OnStartup`：在实例锁获取后创建 `AppUpdateService`（注入 `SessionStore` 数据目录与 `HostViewModel`），加入 `SessionRegistry`；`OnStartup` 末尾延迟启动首次检查（建议 5–10s，加随机抖动）。
- `App.RequestExit`：增加 `ExitReason.UpdateApply`；按“会话暂停/告别 → 停止重复检查与下载 → 释放 Host/托盘/连接 → 启动 helper → Shutdown”顺序执行，不弹确认框、不显示错误。
- `HostHeadlessRunner`：创建同一个 `UpdateCoordinator`/`AppUpdateService`（无 UI 适配器，日志输出到 host 日志）；退出前停止 `HostAgent` 并启动 helper。
- `MainViewModel` → `ShellViewModel` → `SettingsViewModel`：共享同一个更新服务/ViewModel；替换 `SettingsViewModel.CheckUpdateAsync` 的占位实现；`SettingsView.xaml` 的“检查更新”按钮改为打开更新页或触发检查；设置页“当前版本”改读统一版本源。
- `RemoteViewModel`：新增计划内暂停/对端更新状态与自动重连；`OnSessionEnded`、`HandleConnectError` 中区分更新原因；新增字段见第 5 节。
- `HostViewModel`：展示“被控端正在更新/控制端正在更新，等待重连”；`HostAgent` 增加 `PrepareForUpdateAsync` 与“更新期间拒绝新入站”的状态。
- 托盘：只更新状态文本；后台检查失败不弹气泡、不抢焦点。
- 更新页视觉/动效由 UI 设计阶段按 `design/DESIGN_SPEC.md` 的 UU 远程风格实现（独立页或 Shell 内页面，不使用丑陋弹窗）；本阶段只约束数据/状态：`UpdateViewModel` 必须覆盖 `Idle/Checking/UpToDate/Available/Downloading/Verifying/Staged/Applying/Succeeded/Failed/RolledBack` 及错误码、重试、取消、强制标记，并有可访问的文本状态供无动画/减少动效模式使用。

---

## 3. 服务端版本清单接口契约（供服务器构建师实现）

### 3.1 服务边界与部署前提

- 新增源码目录 `server/update/`，建议独立进程（例如 `update-server.js`，Node 标准库即可），**不改** `auth-server.js` 的监听与 `data.json`，**不改** Punch/Relay 协议。
- 外网只暴露 HTTPS；建议内网监听回环端口，由 TLS 终止层（反向代理或 Node `https` + PEM 证书）对外。证书必须由公共 CA 签发、客户端使用系统信任根校验；TLS 1.2+，启用 HSTS。
- 基址与端口：**待确认域名/端口/证书**（见第 8 节）。在确认前客户端使用占位配置，不写死 HTTP，不允许自签名绕过校验。
- 部署到 8.163.29.60，建议独立目录（如 `C:\p2p-update\`，与现有 `C:\p2p-relay\` 隔离），独立计划任务与日志；备份/回滚见 3.7。新增 frp/防火墙规则需另行审批，不改现有隧道和云安全组默认策略。

### 3.2 接口与请求

#### `GET /api/update/manifest`

无账号鉴权（未登录、无账号的 Host 也必须能检查更新）；只读、公开；不接收任何设备密钥或 token。

查询参数：

| 参数 | 必填 | 说明 |
|---|---|---|
| `platform` | 是 | 当前仅 `win-x64`；其他值返回 400 `unsupported_platform` |
| `channel` | 是 | `stable` / `beta`；其他值 400 `unknown_channel` |
| `current_version` | 是 | 客户端当前版本，SemVer（如 `0.2.4`）；非法 400 `invalid_version` |
| `install_id` | 是 | 首次运行生成的匿名 UUIDv4（小写、连字符或 32 位 hex）；仅用于稳定分桶，不是设备码/账号/硬件标识；服务端不得原样写审计日志 |

请求头：`Accept: application/json`、`User-Agent: P2PRemote/<version> (win-x64; <channel>)`、可选 `If-None-Match: "<etag>"`。

#### `GET /api/update/health`

无鉴权、无缓存；返回 `200 {"ok":true,"service":"update","schema_version":1}`，用于巡检与看门狗。

### 3.3 响应 JSON

成功（有可用更新）：

```json
{
  "ok": true,
  "schema_version": 1,
  "checked_at": "2026-12-28T12:00:00Z",
  "channel": "stable",
  "platform": "win-x64",
  "current_version": "0.2.4",
  "latest_version": "0.2.5",
  "min_compatible_version": "0.2.0",
  "update_available": true,
  "mandatory": false,
  "forced_reason": null,
  "reason": "update_available",
  "rollout": {
    "eligible": true,
    "mode": "percent",
    "percent": 20,
    "bucket": 17,
    "salt_version": 1
  },
  "release": {
    "release_id": "win-x64-stable-0.2.5",
    "version": "0.2.5",
    "published_at": "2026-12-28T10:00:00Z",
    "download_url": "https://github.com/Fyanming/P2PRemote/releases/download/v0.2.5/P2PRemote.App-0.2.5-win-x64.exe",
    "size_bytes": 78643200,
    "sha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
    "notes": "## v0.2.5\n- 修复……\n- 新增……",
    "mandatory": false
  }
}
```

灰度未命中（仍返回 200，客户端视为“无更新”）：

```json
{
  "ok": true,
  "schema_version": 1,
  "checked_at": "2026-12-28T12:00:00Z",
  "channel": "stable",
  "platform": "win-x64",
  "current_version": "0.2.4",
  "latest_version": "0.2.5",
  "min_compatible_version": "0.2.0",
  "update_available": false,
  "mandatory": false,
  "forced_reason": null,
  "reason": "not_in_rollout",
  "rollout": { "eligible": false, "mode": "percent", "percent": 20, "bucket": 73, "salt_version": 1 },
  "release": null
}
```

字段约束：

| 字段 | 类型 | 约束/含义 |
|---|---|---|
| `ok` | bool | 失败时为 `false` |
| `schema_version` | int | 固定 `1`；客户端遇到更大版本只按兼容字段处理或显示“需升级客户端”，不盲信未知字段 |
| `checked_at` | string | ISO-8601 UTC；**不参与 ETag** |
| `channel` / `platform` | string | 回显请求值 |
| `current_version` | string | 回显请求值 |
| `latest_version` | string\|null | 该渠道/平台最高有效版本；无发布时为 `null` |
| `min_compatible_version` | string | 渠道/平台最低兼容版本；`current_version <` 它即强制更新 |
| `update_available` | bool | 仅当 `release != null` 时为 `true` |
| `mandatory` | bool | 本次决议是否强制；等于 `release.mandatory || current_version < min_compatible_version` |
| `forced_reason` | string\|null | `release_mandatory` / `below_min_compatible` / `null` |
| `reason` | string | `update_available` / `up_to_date` / `not_in_rollout` / `no_release` |
| `rollout` | object | 仅诊断用，UI 不展示百分比；`mode`: `all` / `percent` / `allowlist` / `none`；`eligible`、`bucket`、`percent`、`salt_version` 按服务端规则填写 |
| `release` | object\|null | 仅返回**最终选中且可下载**的版本；未命中/已最新时为 `null` |
| `release.release_id` | string | 稳定唯一 ID（建议 `<platform>-<channel>-<version>`） |
| `release.version` | string | SemVer；必须 `>` `current_version` |
| `release.published_at` | string | ISO-8601 UTC |
| `release.download_url` | string | 必须 `https://`、无 userinfo、长度 ≤ 2048；域名须在客户端允许列表内（见 3.5） |
| `release.size_bytes` | int | 1..536870912（512 MiB）；客户端会校验实际长度 |
| `release.sha256` | string | 64 位小写 hex；对**完整 exe 文件字节**做 SHA-256 |
| `release.notes` | string | Markdown，≤ 16 KiB；禁止原始 HTML；客户端按安全方式渲染/转义 |
| `release.mandatory` | bool | 该发布本身是否强制（安全发布可置 true） |

多版本与灰度回退规则（**服务端必须实现**，客户端不重算）：

1. 取该 `channel + platform` 下所有 `active=true` 的发布，按 SemVer 降序。
2. 若 `current_version < min_compatible_version`：`mandatory=true`、`forced_reason=below_min_compatible`，**忽略灰度**，选最高有效发布（且其版本必须 ≥ `min_compatible_version`）；若无满足条件的发布，返回 503 `release_unavailable`，不得返回“已最新”。
3. 否则遍历 `version > current_version` 的候选：
   - 该发布 `mandatory=true` → 选中（忽略灰度）；
   - 否则若灰度命中（`percent`、`allow_install_ids`/`deny_install_ids` 等，deny 优先）→ 选中；
   - 否则继续看下一个更低候选（例如 0.2.6 未命中灰度时，仍可下发 0.2.5）。
4. 全部候选都未命中：`update_available=false`、`reason=not_in_rollout`、`release=null`；没有比当前更新的有效发布则为 `up_to_date`。
5. 发布记录不可变：同一版本不得替换 exe 或改 `sha256`；需要修复就升版本号。`min_compatible_version` 与 `latest_version` 必须满足配置校验：`min_compatible_version <= 最新有效发布.version`。

### 3.4 灰度判定：服务端还是客户端？

**结论：服务端判定，客户端只上报匿名 `install_id` 并执行结果。**

理由：

- 灰度必须支持“高版本未命中则回退到低版本可下发版本”、`mandatory`/`min_compatible_version` 覆盖灰度、紧急撤回，这些规则需要全局发布目录与即时策略变更；放客户端意味着策略下发给旧客户端后难以修正，且撤下已泄露的下载地址不可能。
- 规则不下发可避免把 allowlist/percent 逻辑暴露给客户端（虽然不是安全边界，但减少探测与误用）。
- 客户端保持简单：只做版本比较（防降级）、校验和安装；服务端可独立改规则，无需发客户端版本。
- 代价是响应无法做纯 CDN 公共缓存，需要按 `install_id+参数` 生成 `ETag`；清单只有几 KB，短缓存 + 条件请求足够，下载大文件仍走 GitHub/静态对象存储。

分桶建议：`bucket = 前 4 字节(SHA-256("p2pupdate:" + channel_salt + ":" + install_id)) mod 100`；同一渠道保持盐与 `salt_version` 稳定，百分比只扩大命中集合；变更盐即重新洗牌。`install_id` 首次运行生成后持久化，更新后保持不变。

### 3.5 鉴权、防篡改与信任根

- **无鉴权**：清单是公开只读信息；不接收 `device_id`、账号 token 或设备密钥，减少隐私面。登录态不是检查更新的前提。
- **传输信任**：只允许 HTTPS；客户端使用系统 CA 与主机名校验，不得设置全局证书回调绕过，不接受 `http://`、`file://`、UNC。客户端对 `download_url` 与每次重定向都要求 HTTPS；最多 5 次重定向；建议限制主机在 `UpdateEndpoints` 的允许列表（更新服务域名 + `github.com` / `*.githubusercontent.com`；更换下载源时随客户端配置更新）。
- **内容信任**：下载文件必须与清单 `sha256`、`size_bytes` 完全一致后才允许落为 staged；校验失败删除 `.part`，绝不执行。ETag/缓存只影响“是否需要重新拉清单”，不替代哈希校验。
- **防降级**：清单版本不高于当前版本时一律不安装（除非未来显式加入运营批准的降级通道，本期不做）。
- **可选的更强信任**：客户端可额外校验 exe 的 Authenticode 发布者（若提供代码签名证书）；清单签名（内嵌公钥 + Ed25519/ECDSA）可作为 schema v2，本期不定义为必需，避免在证书/密钥未就绪时阻塞。**仅 HTTPS+哈希**的边界是：保护传输与下载完整性，但不能防止清单服务端本身被攻破；若安全要求覆盖服务端失陷，应增加代码签名或清单签名。
- **强制标记的边界**：`mandatory` / `min_compatible_version` 是客户端 UX 与准入控制；被修改的客户端可以绕过。若需要服务端硬阻断旧版本连接，需在 Punch `connect` 增加版本字段并校验（会改服务端协议，另行评审，本期不做）。

### 3.6 缓存、ETag 与错误码

- 成功响应头：
  - `Content-Type: application/json; charset=utf-8`
  - `Cache-Control: private, max-age=60, must-revalidate`
  - `ETag: "u1-<sha256 前 32 hex>"`，对**去除 `checked_at` 后的规范化决议 JSON** 计算（包含最终 `release`、`update_available`、`mandatory`、`reason`、`rollout`、`min_compatible_version` 等）。
  - 客户端带 `If-None-Match` 且仍匹配 → `304 Not Modified`，无响应体，头同 200。客户端保留缓存清单并更新本地校验时间；若缓存缺失则去掉 `If-None-Match` 重新拉取。
- 离线缓存：仅用于 UI/诊断；离线且缓存超过 24h 不自动安装，手动重试需联网；已下载的 staged 文件仍以哈希校验为准。
- 响应大小上限：清单 ≤ 64 KiB（客户端与服务器都限制）。
- 失败统一体：`{"ok":false,"error":"<可读信息>","error_code":"<稳定码>","retry_after":30}`；`Cache-Control: no-store`。

| HTTP | `error_code` | 触发 | 客户端行为 |
|---|---|---|---|
| 400 | `invalid_query` / `invalid_version` / `unsupported_platform` / `unknown_channel` | 参数非法 | 不自动重试，记录错误；升级客户端后才能恢复（渠道错误可由设置重置） |
| 404 | `not_found` | 路径错误 | 视为服务端配置错误，退避重试并提示 |
| 405 | `method_not_allowed` | 非 GET | 同上（仅运维探测） |
| 429 | `rate_limited` | 每 IP 限速（默认建议 60 次/分，可配） | 读取 `Retry-After`/`retry_after`，至少等待该秒数；自动检查退避 |
| 500 | `internal_error` | 未捕获异常/配置损坏 | 保留当前版本，退避重试 |
| 503 | `release_unavailable` / `service_unavailable` | 低于最低兼容版本但无可用发布，或维护中 | 强制场景下提示“更新服务暂不可用，请重试”；不影响已有连接/本地功能（新会话是否阻断由客户端强制状态决定，见 4.1） |

服务器算术/比较一律使用 SemVer；配置在加载时做完整校验（版本递增、`sha256` 64 位 hex、URL HTTPS、`size_bytes > 0`、`min_compatible_version <= latest`），校验失败拒绝热加载并保留旧配置。

### 3.7 运营配置、备份与回滚（服务器构建师实施要求）

- 发布记录存于更新服务自己的配置文件（如 `C:\p2p-update\update-config.json`），**不写入 Auth 的 `data.json`**。写入采用临时文件 + 原子 rename；保留时间戳备份到 `C:\p2p-update\backup\`。
- 发布/撤回/调百分比通过服务器本地运维手段（改配置 + 重载/重启任务，或受保护的本地管理脚本），**不要暴露无鉴权的写接口**。
- 回滚：恢复上一份 `update-config.json` 并重启更新服务；客户端请求是无状态的，回滚只改变后续清单决议。已经升级的客户端不会自动降级；出问题应撤回清单并发布更高修复版本。
- 备份范围：旧 `update-server.js`、`start-update.bat`、`update-config.json`（若同目录已有其他配置也一并备份）；不触碰 `p2p-relay`、`p2p-punch` 的数据与任务。
- 巡检：更新服务健康检查（`/api/update/health`）与公网 HTTPS 清单探活；证书到期监控需纳入运维。新增计划任务/防火墙/frp 隧道不得修改现有 Auth/Relay/Punch/frpmgr 的行为。

---

## 4. 客户端更新时序与状态机

### 4.1 触发与策略

| 触发 | 行为 |
|---|---|
| 启动 | `OnStartup` 完成且主界面可用后延迟 5–10s（加抖动）自动检查一次；`host --headless` 启动完成后延迟检查；不阻塞启动、不弹前台窗口 |
| 定时 | 默认每 6 小时 ±10% 抖动（可配置）；休眠唤醒后若超过间隔也检查；同一进程单飞，不并发检查/下载 |
| 手动 | 设置页“检查更新”或更新页“检查更新”；忽略自动退避，显示检查中/结果/错误 |
| `--smoke-test` / 测试 | 默认禁用网络更新（`P2PRemote_UPDATE_DISABLED=1` 或注入假 handler），保证测试确定性与无前台弹窗 |

默认安装策略（建议值，可在设置中收敛）：

- **非强制更新**：后台检查后显示“发现新版本”入口；**无活跃远控会话**时自动下载并在空闲/下一次启动时安装；**远控进行中不后台抢占带宽、不自动暂停**，仅提示；用户点击“立即更新”后走第 5 节“先暂停、再下载/校验、安装、重连”。
- **强制更新**（`mandatory=true`）：不可跳过；空闲时自动下载并安装；远控中自动进入第 5 节“暂停 → 下载/校验 → 安装 → 自动重连”（先暂停再下载）。下载/校验失败时发送 `session.resume` 恢复远控，保留重试入口，不把用户直接踢出。安装成功前处于“强制待更新”：UI 不可关闭/跳过，阻止发起新的远控连接，Host 拒绝新入站（返回 `errorCode:"host_updating"`/强制更新提示）；已有远控按上述暂停流程处理。该强制仅是客户端准入层约束，不是服务端安全硬阻断（见 3.5）。
- **headless host**：无 UI；非强制更新只在无入站会话且空闲时自动下载/安装；强制更新即使有会话也走暂停协议后下载/安装（先暂停再下载，日志记录）；安装前不发前台弹窗。
- 频道默认 `stable`；`beta` 可通过设置或测试环境变量切换；频道随清单请求上报，客户端不自行判断灰度。

### 4.2 状态机

```text
Idle ──Check──▶ Checking ──┬─ 无更新 ─▶ UpToDate ─▶ Idle
                           ├─ 可更新 ─▶ Available
                           └─ 失败 ───▶ Failed(check) ─(退避/手动)─▶ Checking
Available ─(用户忽略/非强制且远控中)─▶ Idle / Available（不下载、不暂停）
Available ─(开始安装)─▶ [若远控中: PausingSessions → Paused] ─▶ Downloading
Downloading ─(完成)─▶ Verifying ─(哈希/大小通过)─▶ Staged
     │                    │
     ├─(可续传错误)─▶ Downloading(退避重试)
     ├─(取消)───────▶ Cancelled ─▶ [已暂停: ResumingSessions] ─▶ Idle（保留/清理 .part 按策略）
     └─(不可恢复)───▶ Failed(download) ─(已暂停则 ResumingSessions) ─▶ 重试入口
Verifying ─(不一致/哈希失败)─▶ 删除 .part ─(重试一次)─▶ Downloading / Failed(hash_mismatch)（已暂停则恢复远控）
Staged（提前下载的场景）─(安装时远控中)─▶ PausingSessions → Paused
Staged（无远控/已暂停）─(安装)─▶ Applying ─▶ Exiting ─▶ [helper] Swapping
已暂停期间失败/取消 ─▶ ResumingSessions ─▶ Active（沿用原 ARQ，不退出、不发错误卡片）
helper 成功 ─▶ 新进程启动 ─▶ Ready ─▶ Succeeded ─▶ Idle
helper 失败/新进程健康检查失败 ─▶ Rollback(恢复旧 exe 并重启) ─▶ RolledBack ─▶ Idle(可重试)
```

跨进程持久化只需三种：`Staged`（有可校验产物）、`Applying`（有 `apply.json`/journal）、`result.json`（成功/回滚）；其余状态可进程内重建。启动时 `UpdateRecovery` 先于检查对账：清理孤儿 `.part`/`.old`/`.failed`，读取 `result.json` 供 UI 展示“已更新/更新失败已回滚”，读取并消费 `resume.bin`。

### 4.3 检查、下载、校验细节

- 检查：`UpdateManifestClient` 校验状态码、`schema_version`、`ok`、SemVer、HTTPS URL、sha256 格式、`size_bytes` 上限、notes 长度；任何结构异常按 `invalid_manifest` 处理，不执行任何下载。网络/TLS/超时失败按 `network`/`tls` 分类，**绝不降级到 HTTP**。
- 重试：自动检查失败退避 5m → 15m → 1h → 6h（上限）；手动检查立即重试；429 优先遵守 `Retry-After`。
- 下载前检查：安装目录可写（写探测文件后删除）、同卷可用空间 ≥ `size_bytes + 64MiB`；不满足分别返回 `install_dir_not_writable` / `disk_full`。
- 下载：独立 `HttpClient`，`ResponseHeadersRead` 流式写 `.part`；连接超时 10s、读取空闲超时 30s、总超时 20 分钟；进度回调限频（≤ 4 次/秒）；响应长度与 `size_bytes` 一致性检查。支持 `Range` 续传（`206` 且 `Content-Range` 从本地 part 长度继续）；服务端不支持或 `416` 时删 part 完整重下。下载期间可取消，取消后删除 part 或保留由策略决定（建议保留，方便手动重试）。
- 校验：流式 SHA-256 + 精确字节数；必须与清单一致；不一致删除 part，自动重下一次，仍失败进入 `Failed(hash_mismatch)`，UI 提示哈希校验失败并提供重试。校验通过后把 `.part` 原子改名为 staged 文件并写 `staged.json`（版本、sha、大小、缓存清单时间）；**校验通过前不执行、不替换**。
- **不修改任何连接/LAN/输入状态**：检查、下载、校验全部在独立 HTTPS TCP 上进行；不共享 `LocalDeviceEndpoint` 的 UDP socket，不修改发现缓存、LAN 信任、输入闸门（除第 5 节显式暂停）。

### 4.4 自替换方案取舍与推荐

| 方案 | 做法 | 优点 | 风险/缺点 |
|---|---|---|---|
| A. 原地覆盖 | 下载后直接写 `P2PRemote.App.exe` | 实现少 | Windows 下运行中的 exe 被占用，通常直接失败；单文件自解压/杀软会加重占用；不可用 |
| B. 纯重命名 + 重启 | 主进程把自身改名 `.old`，新文件移入，启动新进程后退出/删除 | 不需要辅助进程 | 依赖运行中 exe 可被重命名（受启动器/杀软/共享删除标志影响）；新进程起不来时缺少独立回滚执行者；与 WPF/Host 清理耦合 |
| C. **同 exe 复制辅助进程 + 重命名换位（推荐）** | 主进程复制自身到更新目录，以 `--update-helper` 启动；helper 等父进程退出后 `old→backup`、`staged→target`，启动新版并做就绪/健康确认，失败恢复 | 保持“只分发一个 exe”；替换/回滚逻辑与 UI/Host 解耦；父进程可完整走正常退出清理；能重试杀软短暂占用 | 需要多一次 exe 复制（约 75MB，秒级）；helper 需严格校验计划与路径；父进程退出后到新进程就绪之间仍有短暂停机；杀软可能扫描复制体 |

**推荐 C**，并把“重命名”仅作为 helper 内部的换位原语。关键约束：

- helper 只接受 `--update-helper <planPath>`；`apply.json` 内含 `targetPath/newFilePath/backupPath/expectedNewSha256/expectedOldSha256/parentPid/launchArgs/launchWorkingDirectory/resultPath/logPath/createdAt`，**不含密码/票据**。helper 校验路径为绝对路径、new/staged 与 target 同卷、target 文件名与计划一致、new 文件 SHA-256 正确；不信任命令行里的任意路径。
- 退出等待：helper 轮询父 PID 退出，最多 30s；超时则放弃替换、写结果、退出，不强行杀父进程。
- 换位：`target → target.old`（重试 5 次，每次 200ms 应对杀软扫描）；成功后再 `new → target`；第二歩失败立即把 `.old` 移回。两歩之间是极短窗口，靠 journal + `.old` 可恢复；断电落在两步之间的残余风险见第 7 节。
- 启动新进程：原参数、原工作目录；附加环境变量 `P2PREMOTE_UPDATE_READY_EVENT=<name>`、`P2PREMOTE_UPDATE_PLAN=<path>`；隐藏启动的窗口场景加 `--minimized`，不激活窗口。
- 就绪与健康：新进程 `Program.Main` 在实例锁/设置/核心服务初始化成功后 `EventWaitHandle.Set()`；helper 最多等 60s，并确认进程仍存活且文件版本为期望版本。成功则把 `.old` 留作 `last-good.exe`（下次成功启动后清理，或立即删除，二选一；建议保留到下次启动）并退出；失败则结束新进程（仅限自己启动的 PID）、把失败文件移为 `.failed`、恢复 `.old → target`、启动旧版并写 `result.json`（含失败原因）。
- 回滚触发：helper 换位失败、新进程启动失败/超时、健康信号超时、版本不符。旧版启动后读取 `result.json`，在可用的 UI（若原窗口可见）显示“更新失败，已回滚到 vX”与重试；后台/隐藏启动只写日志，不弹窗。若旧版支持更新协议，仍可用 `resume.bin` 自动重连该版本能理解的会话。
- **UAC/权限**：不请求管理员权限、不触发 UAC。exe 目录不可写则更新失败并给出手动下载入口；若未来改为 Program Files 安装，必须另行设计提权更新器或安装器（本期不支持）。
- **文件占用**：不覆盖运行中的 exe；helper 只在父进程退出后操作；同 exe 其他实例存在时延后；`.old`/`.failed` 在下次启动清理，不影响 Host 锁与配置读取。
- **进程一致性**：主进程启动 helper 后必须真正退出（`RequestExit(UpdateApply)` 完成 Host/托盘/连接清理再 `Shutdown`），不要只隐藏窗口。

### 4.5 失败分支与用户可见状态

| 失败点 | 客户端状态/错误码 | 处理 |
|---|---|---|
| 清单网络失败/TLS 失败/格式非法 | `check_failed`（`network`/`tls`/`invalid_manifest`） | 保持当前版本；退避；不降级 HTTP；手动可重试 |
| 429 限速 | `rate_limited` | 显示等待秒数；按 Retry-After 退避 |
| 安装目录不可写/磁盘不足 | `install_dir_not_writable` / `disk_full` | 不下载或中止；提供手动下载；已暂停远控则恢复 |
| 下载中断 | `download_failed` | 保留 part，自动退避续传（最多 3 次），失败后手动重试 |
| 哈希/大小不符 | `hash_mismatch` | 删除不可信文件；自动重下一次；仍失败显示错误，不执行 |
| 暂停握手失败/超时 | `pause_failed` | 非强制：放弃本次安装并恢复会话；强制：可继续走正常告别/重连（旧对端不支持时接受降级），或延后到会话结束 |
| 其他实例占用 exe | `other_instances_running` | 延后，不杀进程；空闲后重试 |
| helper 换位失败 | `helper_failed` | helper 恢复旧 exe；`result.json` 记录原因；旧进程重启后展示回滚结果 |
| 新进程健康检查失败 | `health_check_failed` | helper 自动回滚并重启旧版；显示回滚提示 |
| 用户取消 | `cancelled` | 下载阶段取消保留 part；暂停阶段取消发送 `session.resume` 并恢复远控 |
| 断电/崩溃于换位窗口 | 下次启动 `UpdateRecovery` 对账 | 有 `.old` 且 target 缺失时需人工/恢复脚本恢复（残余风险，见第 7 节） |

---

## 5. 远控中更新的会话保持设计

### 5.1 总体原则与真实信道表

- **复用信道 0（Control，UTF-8 JSON）** 做更新协调；不占用新信道，不改信道 1/2/3/4/5/6/7 的帧格式。
- 先协商能力：`hello` / `start_video` 增加可选 `agentVersion`、`capabilities: ["session.update.v1"]`。只有双方都声明 `session.update.v1` 才发更新协调消息；旧对端忽略未知 JSON 字段与未知 `type`（`RemoteSessionController.ControlLoopAsync` 对未知 type 仅记日志，`RemoteSessionHost.ControlLoopAsync` 的 `switch` 直接忽略），不会破坏既有通信。
- 保持 `ControlChannel.ProtocolVersion = 1`；不提升版本号，避免旧客户端误判不兼容。

仓库当前实际信道（以此为准）：

| 信道 | 当前用途 | 更新时暂停策略 | 恢复/重连 |
|---|---|---|---|
| 0 | Control（JSON） | **不暂停**；用于 `session.pause/paused/resume/updating`、`bye`、保活；下载期间可每秒发进度 | 继续 |
| 1 | Video | Host 暂停抓屏/编码/发送，Controller 冻结最后一帧（保留解码器/渲染器） | 恢复时 Host 强制关键帧（复用 `request_keyframe`） |
| 2 | Input | Controller `SetEnabled(false)+SetPaused(true)+ReleaseAll()`；Host `InputHostSession.Paused=true` | 重新启用闸门；不重放暂停期间事件 |
| 3 | Clipboard | 暂停本地轮询/Offer/Chunk；拒绝新 Offer，处理中会话取消 | 恢复后重新挂接 |
| 4 | Terminal / AgentExec | 当前**未实现**（占位）；预留 `IUpdatePausable`，将来实现时必须暂停命令/PTY | 不适用 |
| 5 | FileTransfer | 拒绝新的 `list/mkdir/download_open/upload_open`（错误码 `session_paused`）；进行中传输取消并保留 `.p2premote-part` | 重连/恢复后可续传；不保证自动续传，用户可重新发起 |
| 6 | Audio | 保留，未实现；不得复用为更新信道 | 不适用 |
| 7 | PortMapping | 拒绝新 `stream_open`；活动流发 `stream_close(reason="session_paused")`；映射注册可保留 | 恢复后重新打开流；跨重启由用户/客户端重建 |
| （未用） | 8+ | 若未来更新数据需要独立信道，只能使用 ≥8，禁止复用 6 | — |

> 任务描述中的“现有信道 1/4/5/6”与仓库实际不一致：当前 4=Terminal、5=FileTransfer、6=Audio（保留）、7=PortMapping。本设计**不新增任何信道**，因此对 1/4/5/6 的线格式零改动；若后续要把更新数据放到独立信道，建议 8，避免与 4/5/6 冲突。

### 5.2 信道 0 新增控制消息（拟新增，未实现）

`ControlMessage` 扩展可选字段：`agentVersion`、`capabilities`、`updateState`、`updateRole`、`updateVersion`、`updateProgress`、`resumeId`、`retryAfterMs`、`errorCode`、`byeReason`。新增 `ControlMessageTypes`：

| type | 方向 | 语义 |
|---|---|---|
| `session.pause` | 发起更新方 → 对端 | 请求暂停远控，携带 `resumeId`、`version`、`graceMs` |
| `session.paused` | 对端 → 发起方 | 已停止输入/视频/功能信道并释放按键 |
| `session.resume` | 发起更新方 → 对端 | 取消更新或安装前失败，恢复原会话，不中断 ARQ |
| `session.updating` | 发起更新方 → 对端 | 进度/状态通知（`downloading`、`applying`、`failed`），对端展示“正在更新” |
| `bye`（扩展） | 更新方 → 对端 | 退出前告别：`byeReason:"updating"`、`updateRole:"controller"|"host"`、`version`、`resumeId`、`retryAfterMs` |
| `error`（扩展） | Host → Controller | 更新期间拒绝新入站：`errorCode:"host_updating"`、`retryAfterMs`、`message` |

消息示例：

```jsonl
{"type":"session.pause","reason":"update","version":"0.2.5","resumeId":"7f3c...","graceMs":2000}
{"type":"session.paused","accepted":true,"reason":"update","resumeId":"7f3c..."}
{"type":"session.updating","updateRole":"host","updateState":"downloading","updateVersion":"0.2.5","updateProgress":42,"resumeId":"7f3c..."}
{"type":"session.updating","updateRole":"host","updateState":"applying","updateVersion":"0.2.5","resumeId":"7f3c...","retryAfterMs":4000}
{"type":"bye","byeReason":"updating","updateRole":"host","version":"0.2.5","resumeId":"7f3c...","retryAfterMs":4000}
{"type":"session.resume","reason":"update_failed","resumeId":"7f3c..."}
{"type":"error","message":"被控端正在更新，请稍后重连","errorCode":"host_updating","retryAfterMs":5000}
```

约定：

- `resumeId` 每次更新尝试生成一个 GUID，仅用于日志/状态关联和恢复上下文，不是鉴权凭据。
- 更新方发 `session.pause` 后最多等 `graceMs`（默认 2000ms）收 `session.paused`；对端不支持能力时不会回包：**非强制安装必须放弃并保持原会话**；强制安装可走“best-effort 告别 + 重启重连”，不能把旧对端的普通断线伪装成成功。
- 收到 `session.pause` 的对端立即停输入并释放所有按下的键鼠（复用 `InputController.ReleaseAll`），然后回 `session.paused`，再暂停视频/其他信道。
- 收到 `session.resume` 后恢复各信道；Host 强制关键帧；Controller 请求关键帧并忽略暂停期间积压的输入（输入闸门关闭时 `InputController` 已丢弃）。
- `bye(byeReason=updating)` 是**计划内告别**：接收方必须计入“对端更新”，不得走 `OnSessionEnded` 的错误卡片/错误日志；旧对端不认识 `byeReason`，会按普通 `bye` 结束（兼容但无“正在更新”呈现）。

### 5.3 暂停顺序、保活与超时

暂停流程（发起更新方为 A，对端为 B）：

1. A 停止发起新的本地操作（新的输入/文件/端口映射请求），生成 `resumeId`。
2. A 向 B 发 `session.pause`；B 立即关闭输入闸门并释放按键 → 回 `session.paused` → 暂停视频采集/发送与其他功能；A 收到回执（或 2s 超时，仅强制流程继续）后暂停自己的对应模块。
3. 双方保持信道 0 与 ARQ 存活：**不停止 ARQ Ping/Pong**（当前 `PingIntervalMs=5000`、`IdleTimeoutMs=30000`，`ArqConnection` 泵持续运行）；`RemoteSessionHost` 必须把“采集/编码循环暂停”与“控制循环”解耦，不能整体 `return` 导致控制消息无人处理、Ping 无应答。
4. A 在下载/校验期间通过 `session.updating` 推送进度（≤ 1 次/秒）；B 的 Controller 覆盖层显示“对方正在更新 xx%”，Host 状态区/托盘显示“控制端正在更新”。
5. 若下载/校验失败或用户取消：A 发 `session.resume`，双方恢复，不重启进程、不产生错误卡片。
6. 若进入安装：A 发 `session.updating(updateState="applying", retryAfterMs=...)`，随后发 `bye(byeReason="updating", ...)`，在 500ms 内优雅关闭连接并退出；helper 完成换位后新进程启动并自动重连。

保活边界：

- 暂停可覆盖 75MB 下载时间（取决于带宽）；ARQ 心跳保证 30s 空闲不判死；控制循环不被阻塞。
- 进度/状态不是必须可靠送达的独立事务，丢了由下一次更新或超时兜底；暂停确认依赖 ARQ 可靠有序。
- 若暂停期间连接真的断开（网络故障/对端崩溃），更新继续或取消由本地策略决定；重连阶段按普通建连失败处理，但在 `PeerUpdating` 宽限期内不显示“连接异常”，直到宽限期结束。

### 5.4 控制端更新 vs 被控端更新

#### A. 控制端（本机）更新

1. 控制端决定安装（强制自动或用户点“立即更新”）；若正在远控，先走 5.3 暂停流程，把本机所有活跃远控窗口和 Host 入站会话都纳入 `UpdateSessionRegistry`（当前 `MainViewModel.OpenRemoteWindow` 可开多个远控窗口，`HostAgent` 只有一个当前入站会话，全部要通知）。
2. 对每个出站会话：发 `session.pause` → 收到 `session.paused` 后保持暂停；本地 `RemoteViewModel` 显示“正在更新”，暂停渲染更新与输入捕获。对每个入站会话：Host 侧发 `session.pause`（本机作为被控端也要通知控制端），等待对端暂停。
3. 下载、校验、写 `resume.bin`（仅当需要跨重启恢复凭证）、启动 helper、发 `bye(byeReason="updating", updateRole="controller")`、`App.RequestExit(UpdateApply)` 退出。Host 会看到 `bye` 并结束该次会话，回到监听状态；Host 本机 UI/托盘在宽限期显示“控制端正在更新，等待重连”。
4. 新进程启动后消费 `resume.bin`，按原会话信息自动重连目标设备。若 Host 准入策略为 `Allow` 且凭据有效，恢复原远控窗口；若为 `Ask`，Host 仍按安全策略弹本机确认（不绕过准入），控制端覆盖层显示“等待对方确认重连”而非失败；用户拒绝或超时才显示可重试错误。
5. 若更新在退出前失败/取消：发 `session.resume` 恢复会话；若 helper 回滚并重启旧版，旧版读取 `result.json` 与 `resume.bin` 后同样尝试重连，显示“更新失败，已回滚，正在恢复会话”。

#### B. 被控端（对端 Host）更新

1. Host 决定安装；当前控制端会话存在时，Host 通过本会话的信道 0 发 `session.pause`（或被控制端本地协调器触发后置 `HostAgent` 为“更新中”），等待控制端 `session.paused`。
2. Host 发 `session.updating(updateRole="host", updateState="downloading", updateProgress=...)`；控制端 `RemoteSessionController.ControlLoopAsync` 解析后触发事件 → `RemoteViewModel` 显示“被控端正在更新”覆盖层，保持窗口与最后一帧、停止输入并释放按键；不调用 `SetFailed`。
3. Host 完成准备后发 `session.updating(state="applying", retryAfterMs=...)` 与 `bye(byeReason="updating", updateRole="host", retryAfterMs=...)`，退出并重启；期间 `HostAgent` 不监听新连接；控制端进入 `PeerUpdating`，**不显示断线错误**。
4. 控制端自动重连：延后 `retryAfterMs` 后按 1s→2s→4s→8s→10s 退避尝试，最长 180s；Host 重启注册 Punch 前可能出现“目标设备不在线”，在 `PeerUpdating` 宽限期内视为可重试，不标记设备离线、不弹错误卡片。Host 完成注册并可准入后，新 ARQ 会话建立。
5. Host 侧重启后，若 Host 准入为 `Ask`，仍需按策略确认（可由用户本机接受；若要求“完全无感”，需要额外的短时重连授权机制，见第 8 节，本期不默认绕过）。控制端在等待确认期间继续显示“被控端正在更新，等待确认”，不发错误。
6. 新会话 `hello` 带 `agentVersion`；控制端若从覆盖层恢复，提示“被控端已更新至 vX，会话已恢复”。旧版 Host 不发能力字段：新控制端不发送更新消息，按普通断线处理并受旧版行为限制。

#### C. 被控端更新时控制端状态的数据通路

```text
Host UpdateCoordinator
  → HostAgent / RemoteSessionHost（当前会话）
  → ControlChannel(信道 0) JSON: session.updating / bye(byeReason=updating)
  → ARQ（可靠有序，已存在）
  → RemoteSessionController.ControlLoopAsync（新增事件：UpdateStateReceived / ByeReceived）
  → RemoteViewModel（Dispatcher）设置 RemoteUpdate* 状态
  → RemoteWindow 覆盖层（UI 阶段实现视觉与动效）
```

反向（控制端更新时 Host 状态）：`RemoteViewModel/ControlChannel session.pause/updating/bye` → `RemoteSessionHost.ControlLoopAsync` → `HostSessionRunner` 暂停/结束 → `HostViewModel` 状态属性 → HostView/托盘文本。两条通路都不经过服务端，不新增服务器依赖。

### 5.5 自动重连与恢复凭证

- **识别计划内中断**：`RemoteViewModel` 增加 `PlannedInterruption`（`LocalUpdating` / `PeerUpdating` / `ReconnectingAfterUpdate`）；收到 `bye(byeReason=updating)`、本机主动 apply、或连接在已收到更新通知后关闭时，进入该路径而不是 `OnSessionEnded` 错误路径。`HandleConnectError` 在重连宽限期内对 `PunchException("目标设备不在线")`、超时、网络错误只重试，不 `SetFailed`、不标记设备离线。
- **恢复上下文**：仅控制端自更新且存在远控会话时写 `%LocalAppData%\P2PRemote\update\resume.bin`：
  - 内容：`resumeId`、目标设备码、观看/控制模式、`IsAssist`（如适用）、原窗口是否可见、旧/新版本；若需要认证，另含用 **DPAPI CurrentUser** 保护的 `connection_password` 或账号会话引用，**不含明文**；TTL 180s、一次性（读取即删）、绝不写日志/参数。
  - 同账号会话通常不需要额外密码（账号会话已在 `session.json`，受现有机制保护）；跨账号 WAN 用受保护密码重新走现有 `AuthClient.AuthorizeAsync` 取新票（不复用旧一次性票据）；跨账号 LAN 用受保护密码重新走 LAN 准入。若安全评审不允许任何短期凭据落盘，则跨账号会话重启后改为提示重新输入密码，同账号仍全自动。
  - Host 自身重启不需要恢复凭证；Host 设备身份、`host.json`、LAN 身份和信任文件均保留，重启后 `HostAgent` 自动注册 Punch/恢复 LAN 监听（沿用现有逻辑）。
- **重连实现**：新 App 启动时 `UpdateRecovery` 消费 `resume.bin` 并通知 `AppUpdateService`；待 `HostAgent`/`LocalDeviceEndpoint` 就绪后，为每个恢复会话创建新的 `RemoteViewModel`（沿用原 `RemoteRequest` 与目标设备），走正常 LAN Direct > WAN Direct > Relay 选路；恢复窗口按原可见性显示（不抢焦点）。持续失败到宽限期结束才转为可重试错误，并明确文案“更新后自动重连失败，可手动重试”。
- **被控端更新的控制端重连**：控制端进程未退出，`_request.ConnectionPassword` 仍在内存，可直接走正常 `ConnectionNegotiator.ConnectOnEndpointAsync` 重新取票/准入；不需要落盘凭据。
- 不自动恢复的内容：进行中的文件传输（`.p2premote-part` 保留，用户可续传）、已关闭的端口映射流（重新打开映射）、暂停期间丢失的输入事件（按设计丢弃）。视频/输入/剪贴板在新会话建立后恢复。

---

## 6. 发布流程契约

### 6.1 版本号来源（单源）

- 权威来源：`src/P2PRemote.App/P2PRemote.App.csproj` 的 `<Version>`（SemVer 2.0，如 `0.2.5`、`0.3.0-beta.1`）。
- **必须消除当前重复**：`Directory.Build.props` 也写有 `<Version>0.2.4</Version>`，且 App csproj 再写一遍；建议从 `Directory.Build.props` 移除 `Version`，只保留 App csproj 的版本。`AssemblyVersion`/`FileVersion` 从 `<Version>` 派生（预发布号需单独给数字段，或由流水线生成）。
- 客户端运行时版本读取 `AssemblyInformationalVersion`/`FileVersionInfo` 的 `Version` 字段（建议新增 `AppVersion.Current` 统一解析），不再使用 `SettingsViewModel.VersionText` 的硬编码格式回退；`SettingsViewModel.VersionText` 与清单请求的 `current_version` 必须同源。
- 构建流水线用 `dotnet msbuild src/P2PRemote.App/P2PRemote.App.csproj -getProperty:Version`（或解析 csproj）取值，禁止从 tag 或文件名反推；构建后校验 exe 的版本元数据等于该值。

### 6.2 构建产物

沿用 `README.md` 4.3 节 7b 的单文件发布参数（输出到 `artifacts/release/v<Version>/win-x64`，不入库）：

```powershell
dotnet publish src\P2PRemote.App\P2PRemote.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None -p:DebugSymbols=false -o artifacts\release\v<Version>\win-x64
```

- 产物：唯一分发的 `P2PRemote.App.exe`（当前约 75MB）；pdb 不上传/不随 Release 分发。
- 发布前必须跑：构建、SelfTest、ProtocolIT、AppTests/`--smoke-test`（测试模式下禁用更新网络/替换）；在隔离目录用单文件产物做启动冒烟（不安装到真实目录、不触碰正在运行的实例）。
- 生成发布元信息：`version`、`size_bytes`、`sha256`（对上传的同一文件计算）；`sha256` 同时写入 Release 说明与清单。

### 6.3 GitHub main/tag 与 Release 上传约定

仓库可核实的既有事实：`main` 上有 `chore(release): v0.2.4`，tag 为 `v0.2.4`；远端 `https://github.com/Fyanming/P2PRemote.git`；仓库内没有 `.github/workflows`、发布脚本或上传说明。因此以下为**建议固化**的约定，需与用户确认“沿用约定”的细节：

- 版本 tag：`v<Version>`（带注解）；Release 目标提交为 `main` 上的 `chore(release): v<Version>` 提交（与 `v0.2.4` 一致）。不强制推送已有 tag；错误发布用更高版本修复。
- 资产名：建议不可变命名 `P2PRemote.App-<Version>-win-x64.exe`（避免 GitHub 替换同名资产导致哈希漂移）；若既有上传约定要求固定名 `P2PRemote.App.exe`，则清单的 `download_url` 与哈希必须对应固定名，且仍禁止替换已发布资产。
- Release 标题/说明：`P2PRemote v<Version>`；说明由**上一 tag..当前 tag 的变更**自动生成（按 `feat/fix/perf/refactor/docs/chore` 分组，过滤纯内部提交），并追加：
  - 完整对比链接、资产生成时间、`SHA-256`、`size_bytes`；
  - 最低兼容版本与是否强制（与清单一致；若为安全强制发布必须在说明中显著标出）。
- 上传流程（CI 或受控发布机）：使用仓库外部保存的 GitHub token/`gh auth` 凭据（不得入库/打印）；`gh release create v<Version> <asset> --target main --title ... --notes-file ...`；随后用 `gh release view`/下载资产复核上传文件哈希。当前沙箱仓库是 grafted 单提交，变更日志生成必须使用完整 clone/CI 或 GitHub Compare API（`v<prev>...v<Version>`），不能依赖本地浅历史。
- 顺序：构建+测试 → 提交版本号并打 tag/推送 main 与 tag → 创建 Release 并上传资产 → 验证资产哈希 → 更新更新服务清单 → 公网 HTTPS 验证清单。清单上线前 Release 可先作为 draft；但清单中的 URL 必须指向已可下载的资产。
- **待确认**：现有“自动上传约定”的具体工具/脚本、资产命名、由谁执行、token 权限、Release 说明模板。确认后应把脚本/流程文档补入 `scripts/` 或仓库约定文件。

### 6.4 清单发布、渠道与灰度

- 渠道：`stable`（正式）与 `beta`（预发布）。同一版本号只对应同一份二进制与哈希；从 beta 转 stable = 在 stable 渠道发布同一 `version/sha256/download_url` 的发布记录，禁止重新打包。
- 灰度绑定在**发布记录**上，不绑定在 tag 上：`percent`（0–100）、可选 `allow_install_ids`/`deny_install_ids`、`salt_version`/渠道盐；`install_id` 更新后保持不变，百分比扩大时同一用户保持命中；换盐才重洗。
- 灰度仅作用于非强制发布；`mandatory=true` 或 `current_version < min_compatible_version` 时忽略灰度（确保安全更新可达）。
- 上线检查：清单 `sha256` == Release 资产 `sha256`；`version` == tag/csproj 版本；`download_url` 是 HTTPS 且可匿名 HEAD/GET；`notes` 与 Release 说明一致；`min_compatible_version` <= 最新发布版本；用模拟 `install_id` 验证命中/未命中/旧版本回退到低版本三分支。
- 撤回/回滚：将发布设为 `active=false` 或降 `percent`；已安装用户不回滚（客户端本地回滚只处理启动失败）；修复走更高版本。不要删除 Release 资产（已有客户端可能正在下载）；确需删除时先撤清单并确认无下载依赖。

---

## 7. 边界、风险与分阶段落地

### 7.1 硬边界（不得破坏）

1. **现有连接/LAN/输入链路**：更新器只用 HTTPS TCP；不改 `UnifiedUdpTransport`、`ConnectionNegotiator`、LAN 发现/信任、ARQ 选项、`MuxChannelIds` 现有值；暂停逻辑必须是显式状态，不能改默认建连/输入行为。回归 `SelfTest`、`ProtocolIT`（含 LAN、跨账号、agent-e2e）、AppTests/`--smoke-test`。
2. **无前台窗口**：更新检查、下载、helper、回滚均不显示 `MessageBox`/控制台/新窗口；托盘重启不弹出主窗口；只有用户可见的更新页与远控覆盖层按 UI 阶段设计呈现。helper 为 WinExe + `CreateNoWindow`，不创建 WPF `Application`；后台失败写日志与 `result.json`。
3. **信任根**：系统 CA 校验的 HTTPS + 清单 SHA-256 + 大小校验；不提供 HTTP 回退/跳过证书校验/运行未校验文件；下载 URL 白名单；不把 `device_id`/账号 token/密码发给清单服务；日志脱敏。
4. **配置兼容与回滚**：更新不改 `host.json`/`settings.json`/`session.json`/LAN 文件；新版本不提前做不可逆 schema 迁移，否则 helper 回滚旧版后无法启动；如需迁移必须向后兼容且延迟到健康确认后。
5. **不把强制标记当安全边界**：客户端强制可被修改；若需要服务端拒绝旧版本连接，单独立项改 Punch/Auth。

### 7.2 主要风险

| 风险 | 影响 | 缓解/待决 |
|---|---|---|
| 现有服务端无 HTTPS 域名/证书 | 无法满足“只信任 HTTPS”，阻塞清单上线 | 用户确认域名、端口、证书与部署位置；不得回退 HTTP；自签名/固定证书需另行安全评审 |
| 自动上传约定缺失、仓库无 CI | 发布不可重复、版本/hash 漂移 | 先固化脚本/流水线与资产命名；用清单校验与发布前核对兜底；用户确认现有约定 |
| 版本号当前双写 | exe/清单/tag 不一致 | 收敛到 App csproj 单源；流水线断言 |
| 未签名 exe + 自替换复制体 | SmartScreen/杀软拦截、复制/换位失败 | 建议代码签名；helper 重试/回滚；不自动提权；手动下载兜底 |
| 安装目录只读/Program Files | 无法自替换 | 推荐 per-user 可写目录；失败给手动下载；本期不做提权器 |
| 断电/强杀落在两次 rename 之间 | 原路径无 exe | 极短窗口；journal + `.old` 保留；文档化残余风险，后续可加 RunOnce 恢复 |
| 同 exe 多实例（GUI + headless） | 替换时另一实例仍占用 | 按安装路径更新锁 + 进程枚举，延后而非强杀 |
| 远控暂停期间下载耗时长 | 对端长时间冻结 | 进度提示 + 取消恢复；可将“先预下载再暂停”作为后续优化，本期按需求在开始更新时暂停 |
| `Ask` 准入在重启后需再次确认 | 自动重连需人工点击 | 不绕过准入；覆盖层提示等待确认；若必须无感需服务端短时 resume 授权（另行评审） |
| 跨账号凭证恢复 | 控制端自更新后无法自动取票 | 短期 DPAPI 加密 `resume.bin`；安全评审不接受则提示重输密码 |
| 强制/灰度可被改客户端绕过 | 不能作为安全阻断 | 明确为 UX/运营能力；安全阻断另行服务端校验 |
| 清单服务不可用 | 不能检查/下载 | 保留当前版本、退避；不阻塞启动与已有功能；看门狗/证书到期监控 |
| 旧版对端不支持更新协议 | 旧控制端看不到“被控端更新” | 仅对协商能力的对端启用暂停协议；非强制跳过，强制走普通告别；在 Release 说明中说明需两端升级 |
| 当前克隆历史为 grafted 单提交 | 本地无法生成完整变更说明 | CI/完整 clone 或 GitHub Compare API 生成 |
| 下载带宽/磁盘 | 下载慢、低磁盘失败 | 流式、Range 续传、大小上限、磁盘预检、进度与取消 |

### 7.3 分阶段落地建议（最小可验证优先）

**P0 — 契约与可验证基础（不替换真实 exe）**

- 服务端：先以本地 HTTPS 桩实现 `GET /api/update/manifest` + ETag/304/429/错误码与配置校验；再按契约部署到 8.163.29.60（域名/证书确认后）。
- 客户端：`P2PRemote.Update` 的 DTO/SemVer/清单客户端/下载器/哈希校验/状态机；注入 `HttpMessageHandler` 的单元测试（更新/304/未命中灰度/强制/低版本回退/哈希篡改/429/断网/磁盘不足）。
- 版本单源与发布脚本演练：从 App csproj 取版本 → 单文件构建 → 计算 SHA → 模拟 Release 资产与清单；不发布真实更新、不触碰已安装实例。
- 验证：现有 SelfTest/ProtocolIT/AppTests 回归全过；`--smoke-test` 在更新网络禁用下通过。

**P1 — 自替换闭环（无远控联动）**

- `UpdateHelperRunner` + `apply.json` + `result.json` + `UpdateRecovery`；在临时目录用复制的 exe 做换位/回滚/健康失败测试（不替换正在运行的真实安装）。
- 启动/定时/手动检查、托盘隐藏重启（`--minimized`）、headless host 更新；更新页状态模型与入口（UI 视觉由 UI 设计阶段实现，但不得用弹窗）；失败重试与无前台验证。
- 发布：首个带更新能力的版本作为后续更新的基线（旧版本本身不检查清单）。

**P2 — 远控中更新与自动重连**

- 信道 0 能力协商与 `session.pause/paused/resume/updating`、`bye`/`error` 扩展；各功能模块暂停适配；`RemoteViewModel` 计划内暂停/覆盖层/重连状态；`HostAgent/HostViewModel` 被控端更新状态；`resume.bin` 与自动重连（同账号/LAN/跨账号）。
- 验证：ProtocolIT/agent-e2e 扩展本地桩：控制端更新、被控端更新、下载失败恢复、暂停期间 ARQ 保活、`Ask` 重确认、旧版对端回退；真机双端验证被控端更新时控制端显示与重连、控制端更新时 Host 状态与重连；LAN/输入/剪贴板/文件/端口映射无退化；全程无前台弹窗。
- 保持“开始更新即暂停、先暂停再下载”的语义（空闲时已下载完成的 Staged 产物除外）；若体验评估认为冻结过久，再评审优化为“后台预下载、只暂停切换瞬间”，属于策略调整，不改变协议。

**P3 — 运营与加固**

- 灰度/渠道运营面板或本地运维工具化、强制策略细化（新会话阻断范围）、跨账号恢复凭证安全评审、Authenticode 签名与清单签名（schema v2）、服务端旧版本硬阻断（如确需）、看门狗与证书到期监控、长稳/弱网/断电恢复测试。

---

## 8. 待用户确认的问题

1. **【阻塞】清单 HTTPS 入口**：现有服务端只有 `http://8.163.29.60:10163`。请确认清单服务的域名、公网端口、TLS 证书（签发/续期方式）与部署目录；是否允许新增 frp 隧道/防火墙规则。若没有域名，是否接受自签名证书 + 客户端固定公钥（需安全评审，和“只信任 HTTPS”表述有差异）。
2. **【阻塞】“自动上传约定”细节**：仓库无 CI/发布脚本，无法确认现有约定。请提供：发布由谁/什么工具执行、GitHub token 来源、Release 资产命名（`P2PRemote.App-<ver>-win-x64.exe` 还是固定 `P2PRemote.App.exe`）、是否更新 `main`/tag、Release 说明模板。当前观测到的只有 `chore(release): v0.2.4` 与 tag `v0.2.4`。
3. **安装位置与 UAC**：是否接受 per-user 可写目录（如 `%LocalAppData%\P2PRemote\app\P2PRemote.App.exe`）并在 exe 目录不可写时只提示手动下载？本期是否明确**不做** UAC 提权更新/安装器？现有自启脚本指向构建输出目录，是否随之调整？
4. **代码签名**：是否有 Authenticode 证书？没有时是否接受本期信任边界为“HTTPS + 清单 SHA-256”，仅靠哈希防传输/下载损坏，不防服务端失陷？
5. **版本号与 tag 规则**：是否确认把版本唯一来源收敛到 `src/P2PRemote.App/P2PRemote.App.csproj`，移除 `Directory.Build.props` 中的 `Version`？预发布版本（如 `0.3.0-beta.1`）是否走 `beta` 渠道、tag 是否仍为 `v0.3.0-beta.1`？
6. **自动更新默认策略**：非强制更新是否默认“后台下载、空闲/下一次启动安装”，远控中仅提示并等用户点“立即更新”，强制更新才自动暂停远控安装？headless 被控端是否按 4.1 的“非强制等空闲、强制可暂停会话”执行？设置中是否需要“仅检查不下载”开关？
7. **强制更新范围**：本期是否接受 `mandatory`/`min_compatible_version` 仅在客户端 UX/准入层面强制（可被修改客户端绕过），不要求服务端拒绝旧版本连接？若要求服务端硬阻断，需要改 Punch `connect` 校验，另行评审。
8. **恢复凭证**：控制端跨账号自更新时，是否允许用 DPAPI（CurrentUser）加密、180 秒 TTL、一次性的 `resume.bin` 暂存恢复所需连接密码/凭据？不接受则跨账号自更新后需用户重新输入连接密码（同账号仍自动重连）。
9. **`Ask` 准入下的自动重连**：被控端重启后若准入策略为 `Ask`，是否接受仍弹本机确认（自动重连不绕过安全策略，只是不报错）？若要求完全无感，需扩展 Punch `incoming` 携带发起设备 ID 或短时 resume 授权，属于服务端协议改动。
10. **信道命名确认**：仓库实际为 4=Terminal（未实现）、5=FileTransfer、6=Audio（保留）、7=PortMapping；本设计复用信道 0，不新增信道。请确认这与您说的“现有信道 1/4/5/6”一致；若您期望把更新消息放到独立新信道（如 8），请说明。

---

## 附：实施检查清单（开发直接使用）

- [ ] 版本单源：App csproj `Version`；`AppVersion.Current` 统一读取；移除重复版本。
- [ ] `P2PRemote.Update` 类库 + Linux 可运行单测（SemVer、清单解析、ETag/304、灰度未命中、强制、下载哈希篡改、Range 续传、429/断网）。
- [ ] 清单服务按第 3 节契约实现；独立 HTTPS；配置文件校验；备份/回滚；`/api/update/health`；现有 Auth/Punch/Relay 回归。
- [ ] `Program.Main` helper 早分支；`UpdateHelperRunner` 换位/回滚/就绪；`UpdateRecovery` 启动对账；临时目录副本测试。
- [ ] `AppUpdateService` 接入 `App.OnStartup`、`RequestExit`、`HostHeadlessRunner`、托盘/设置/更新页 ViewModel；`CheckUpdate` 占位替换。
- [ ] 发布脚本/CI：版本 → 构建 → 测试 → tag/main → Release 上传 → SHA/大小核对 → 清单发布；全程无明文 token。
- [ ] 信道 0 协议扩展与能力协商；不会发更新消息给旧对端；控制端/被控端暂停适配表逐项落实。
- [ ] `RemoteViewModel` 计划内暂停/重连路径；禁止将 `bye(updating)`/更新宽限期失败送入 `OnSessionEnded` 错误卡片或 `SetFailed`。
- [ ] 远控更新端到端验证：控制端更新、被控端更新、下载失败恢复、取消恢复、自动重连、`Ask` 确认、旧对端回退。
- [ ] 回归：SelfTest、ProtocolIT（LAN/跨账号/agent-e2e）、AppTests、单文件 `--smoke-test`；验证无前台窗口、LAN/输入/剪贴板/文件/端口映射不受影响。
