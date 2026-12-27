# BLK-02 Session 9 正式复测准备：自动化脚本与检查清单

> 状态：**仅准备，未启动测试**（未创建临时用户、未启动 App/Host、未改动 GPU 机）。
> 前置条件：客户端推送 **WPF DeviceIdentity P0 修复**（Host `HostAgent` 与 App `RemoteViewModel` 传入 `DeviceIdentity` 并登记公钥，WAN 直连/中继可用）后再执行。
> 约束：不重启、不改永久显示设置；不创建/删除 LaoFei/root；临时标准用户验收后必须删除；尽量不抢前台（截图一律 PrintWindow，UIA Invoke/Select 不聚焦，仅键盘登录时短暂置前）；测试后清理 GPU 临时目录/进程/计划任务/截图上传，并还原 LaoFei 配置目录。

## 0. 准备文件（本目录，位于 `test-reports/agent-operation-final-r2/session9/prep/`）

| 文件 | 用途 |
|---|---|
| `std-user-create.ps1` | 创建临时本地标准用户 `P2PRmStd`（仅 Users，确保不在 Administrators，输出 `C:\tmp\p2prm-s9\std-user.json`） |
| `std-user-delete.ps1` | 幂等删除 `P2PRmStd`（杀其进程→删其计划任务→删 Profile/用户→删目录→校验 `VERIFY userExists=0 profileCount=0 dirExists=False`）；仅允许 `P2PRmStd*` |
| `s9-uia-lib.ps1` | Session 9 公共库：EnumWindows 列窗口（含弹窗/指示器/覆盖层）、PrintWindow 截图、UIA 按钮/标签页/编辑框、SendKeys 转义、短暂置前 |
| `app-login-keyboard.ps1` | **键盘输入**登录自动化（替代 UIA PasswordBox SetValue——WPF 绑定不生效）：聚焦账号框→SendKeys 账号→聚焦密码框→SendKeys 密码→Enter；等待标题变为 `P2PRemote` 并截图 Shell |
| `session9-shots.ps1` | 一键枚举 Host/App 全部可见窗口并按标题截图（不抢前台），输出 `shots-out.txt` |

使用方式（正式复测时）：`scp` 到 `C:\tmp\p2prm-s9\prep\`；在 Session 9 以 LaoFei 通过临时计划任务（`LogonType Interactive`）运行；所有脚本只写 `C:\tmp\p2prm-s9\`。

## 1. 前置检查（不改配置）

1. 32322 SSH 可达；`Get-Process explorer` 确认交互会话（上次为 **Session 9**，以实际为准）；Session 9 探针输出 `SESSION/USER=LaoFei/SCREEN`。
2. `Get-LocalUser` 记录现有账号；确认 `P2PRmStd` 不存在；`Get-ScheduledTask -TaskName 'P2PRm*'` 无残留。
3. 确认 LaoFei `%LocalAppData%\P2PRemote` 是否存在：存在则先备份到 `C:\tmp\p2prm-s9\profile-backup`，测试后还原；不存在则记录 `PROFILE_ABSENT`，测试后删除新建目录。
4. Linux 侧从修复 commit 重新构建/发布 App/Host/AgentCli/AgentIT/ProtocolIT（win-x64 框架依赖），校验 MD5 后传输解压；**不在 Windows 编译**。
5. 创建验收测试账号（2 台设备：Host 设备、Controller 设备）；确认两设备身份公钥已登记（Host/App 启动后日志 `设备身份公钥已登记 updated=...`）。
6. 确认 P0 已修复的快速门：Host WPF 日志出现身份登记与 `PPE1 握手成功`；AgentCli 控制器 `POST /v1/sessions` 返回 201（非 502 `PeerE2eUnavailableException`）。

## 2. Session 9 截图与检查清单

截图统一存 `C:\tmp\p2prm-s9\shots\`，命名 `HHmmss_<tag>_<序号>_<窗口标题>.png`，最后回传工作区 `session9/`。

### A. Host WPF（Session 9，LaoFei，临时 `--config` 指向 `C:\tmp\p2prm-s9\host.json`）
- [ ] Host 主窗口（标题「P2PRemote 被控端 Host」）：状态/设备码/策略显示正常（`host-main.png`）
- [ ] 「Agent 操作…」设置窗口：总开关、管理员请求开关（开启需二次确认）、确认超时、权限状态、审计入口（用 `EnumWindows` 找 owned window，非仅 UIA 顶层）
- [ ] Host 审计查看器窗口（托盘菜单或设置窗口入口）：条目列表/详情/刷新/打开目录
- [ ] 常驻悬浮指示条：等待确认（显示命令摘要/风险/倒计时）与执行中状态；「一键停止」按钮可见
- [ ] 托盘图标与右键菜单（显示主界面 / Agent 操作设置 / 查看 Agent 审计记录 / 立即停止并断开 Agent 会话）；可截托盘区域或菜单截图
- [ ] 普通命令确认弹窗（单步：允许一次 / 拒绝）
- [ ] **危险命令两步确认**：步骤①（风险说明 + 勾选核对 + 允许按钮禁用直到勾选）→ 步骤②（输入 `CONFIRM`）；截图两步；`b` 返回上一步不重置倒计时
- [ ] 管理员命令请求弹窗（开启管理员模式/AdminAllowed 时的单步请求；未开启时策略拒绝 `ADMIN_REQUIRED` 或 `host_not_elevated`）
- [ ] 超时自动拒绝（倒计时结束弹窗关闭、作业 `USER_TIMEOUT`/`denied`）

### B. App WPF（Session 9，LaoFei；键盘登录）
- [ ] 登录页（`app-login.png`）→ `app-login-keyboard.ps1` 登录成功，Shell 页（`app-shell.png`）
- [ ] 设置 › **Agent 接入** Tab：总开关、Token（掩码/显示/复制/轮换）、允许设备、Harness 授权撤销、管理员请求开关、426 门控、安全边界/接入信息/最近事件
- [ ] 侧栏 **Agent 会话**：会话列表、等待确认倒计时、流式输出/取消、最近作业、API 状态（有真实会话时）
- [ ] 侧栏 **审计记录**：搜索/分类/详情/导出/打开目录（有真实事件时）
- [ ] **Harness 审批弹窗**：外部 Harness（AgentCli run/独立脚本）首次请求本机 API → 403 `HARNESS_APPROVAL_REQUIRED` → 弹窗显示进程来源/设备范围（默认空选、默认焦点拒绝）→ 选择设备并允许 → 重试 200；拒绝后 5s 冷却可再次弹窗（各截一张）
- [ ] **首帧等待画面**（连接被控端视频）：`连接中` → `等待首帧`（慢网提示/重试详情）→ `低带宽重试/降级提示`（路径、实际分辨率/码率、`degraded` 可读文案）→ 首帧到达淡出；若同机直连首帧极快，可通过中继限速/强制中继复现
- [ ] 远控窗口顶部栏/网络胶囊显示路径/分辨率/帧率/码率/降级提示

### C. 真实 2.5K60 中继（项 4；P0 修复后）
- [ ] Host 在 Session 9 抓 2560×1600（确认 DXGI 输出与编码器日志；不改显示设置）
- [ ] Controller 强制中继：**注明测试形态**（同机经公网映射/回环 ≠ 真实跨网络公网；如无强制中继开关，记录采用的方法，如临时阻断直连 UDP 或使用既定 relay 模式，不改永久防火墙规则）
- [ ] 验证降到 1280×720@15 或更低；首帧等待/关键帧重试；`degraded` 提示；实际 fps/码率；无断连
- [ ] 记录：首帧耗时、稳定 fps、稳定码率（目标约 100kbps 初始/64-800 自适应）、Host/Controller CPU、GPU 占用（`Get-Counter` / `Get-Process` / GPU Engine 计数器）、降档轨迹
- [ ] 直连 4K60 不降级仅能策略/单测验证（虚拟显示不支持 4K），注明

### D. 标准用户路径（临时 `P2PRmStd`，验收后删除）
- [ ] `std-user-create.ps1`：`CREATED P2PRmStd ENABLED=True IN_USERS=True IS_ADMIN=False`
- [ ] 以 `P2PRmStd` 运行 Host（**推荐计划任务 `LogonType Password` + 受限权限、Session 0 无窗口**，避免切换 LaoFei 控制台；`AgentCli host` 或 `Host --headless --config ... --log-file ...`，身份/审计/配置均在 `C:\Users\P2PRmStd\AppData\Local\P2PRemote` 或临时目录）：
  - [ ] 普通命令可执行（`whoami /groups` 显示 Administrators 为 deny-only/中等完整性；`HARNESS_RESULT PASS`）
  - [ ] 管理员请求被拒：`ADMIN_REQUIRED` 或 `host_not_elevated`；显式开启管理员模式仍不能提权（`host_not_elevated`）
  - [ ] 审计可写：审计文件生成、`verify-audit` PASS、ACL（`icacls`）符合预期（Users 只读/无 Users）；若配置目录不可写回退 `%LocalAppData%\P2PRemote\audit` 并在 UI/日志显示
  - [ ] 交互桌面 WPF（标准用户）需切换控制台，**不做**（避免影响 LaoFei）；在报告中明确未验证
- [ ] `std-user-delete.ps1`：`VERIFY userExists=0 profileCount=0 dirExists=False`；确认 `Get-LocalUser` 无 `P2PRmStd`、`C:\Users\P2PRmStd` 不存在、其计划任务已删

### E. 关键回归
- [ ] `AgentIT winsmoke`（Session 0，root）：期望全绿（以修复后用例数为准）
- [ ] `ProtocolIT live`（Session 0，root）：期望 29/29，记录 200KB 中继耗时
- [ ] `AgentIT` 全量：期望全绿
- [ ] 审计链 `verify-audit`：基线 PASS；篡改/截尾/删 checkpoint/删光/前缀删除 FAIL（沿用上轮独立 harness）
- [ ] 独立 E2E（Linux/Windows 可选）：两步确认、审批三模式、WS/curl 边界

## 3. 清理清单（结束必做）

- [ ] 停止 `P2PRemote.Host`/`P2PRemote.App`/`P2PRemote.AgentCli` 测试进程（不杀用户日常进程；若用户已有 P2PRemote 进程，测试前记录并避免误杀）
- [ ] 删除临时计划任务 `P2PRm*`
- [ ] 删除临时标准用户（`std-user-delete.ps1` 校验通过）
- [ ] 还原/清理 LaoFei `%LocalAppData%\P2PRemote`（有备份则还原，无则删除测试生成目录）
- [ ] 删除 `C:\tmp\p2prm-s9`；删除本地上传的测试账号凭据文件；确认无残留进程/任务/目录
- [ ] 线上测试账号/设备残留记录，交服务器构建师清理
- [ ] 报告逐项标注：已验证（附截图/日志）/ 未验证（原因）/ 阻塞（缺陷编号），不把未验证写成通过
