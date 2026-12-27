# BLK-02 复测报告：GPU 32322 交互桌面（Session 9）与标准用户路径

- **日期**：2026-12-27（UTC 02:00–02:15）
- **范围**：BLK-02 实机复测（Session 9 WPF 视觉、标准用户、真实 2.5K60 中继、关键回归、清理）
- **约束遵守**：未重启、未改永久显示设置、未创建/删除本地用户；GPU 机仅运行 Linux 发布产物（未在 Windows 编译）；进程/计划任务/临时目录/截图上传已清理（`PROCS=0 TASKS=0 DIR=False`）；未修改业务代码与线上服务。

## 1. 结论：**不通过**

BLK-02 复测**未通过**，且发现 1 个新的 P0 级产品缺陷：
- **NEW-R5-01（P0，WPF Host/App WAN E2E 身份缺失）**：`P2PRemote.Host`（`HostAgent.cs:242`）与 `P2PRemote.App` 远控（`RemoteViewModel.cs:1336`）创建 `ConnectionNegotiator` 时均未传入 `DeviceIdentity`（仅 `AgentHostRunner`/`AgentTransport`/`ProtocolIT` 传了身份）。结果 Punch offer `e2e:false`，而 `RequireE2E` 默认 true → **WPF Host 无法接受任何 WAN 直连/中继会话，App WPF 远控 WAN 同样失败**；仅 LAN 直连可能可用（未验证）。实机证据：Session 9 Host WPF 已 `打洞注册成功`（LAN=off），AgentCli 控制器（带身份）发起会话 → HTTP **502** `CONNECT_FAILED`；Host 日志：`[host] 监听异常: PeerE2eUnavailableException: 对端不支持端到端认证（旧客户端），已拒绝连接`（`s9-wan-test2.log`）。
- 因上述缺陷，Session 9 下 **Host 确认弹窗/两步确认/指示器/首帧等待/2.5K60 强制中继均无法以真实 WPF Host 触发**，相关项**未验证**（不写成通过）。
- 标准用户实机路径：**无法验证**（本机仅 LaoFei、root 属 Administrators，Administrator/Guest/DefaultAccount/WDAGUtilityAccount 禁用；按要求未创建用户）。

## 2. 环境确认

| 项 | 实测 |
|---|---|
| GPU 32322 | ✅ SSH 恢复可达（root） |
| 交互会话 | **Session 9**（非 8）：`explorer` 两个进程 SessionId=9；Session 9 内探针：`SESSION=9 USER=LaoFei SCREEN=1707x1067`（2560×1600 @150% 缩放） |
| 本地用户 | `LaoFei`(启用, Administrators)、`root`(启用, Administrators)、Administrator/Guest/DefaultAccount/WDAGUtilityAccount 禁用 → 无标准用户 |
| 运行时 | .NET 10.0.16（WindowsDesktop 10.0.16），Node v26.15.1 |

## 3. Session 9 WPF 视觉验收（部分完成，未完成项明确未验证）

| 验收点 | 结果 | 证据 |
|---|---|---|
| Host 主窗口（Linux 产物，Session 9，LaoFei） | ✅ 已截图（880×720，标题「P2PRemote 被控端 Host」） | `session9/host-main.png` |
| Host「Agent 操作…」设置窗口 | ⚠️ UIA 成功触发按钮（`HOST_INVOKE_AGENT_SETTINGS=True`），但窗口枚举未捕获到独立顶层窗口（`HOST_WIN2=none`）→ **未完成视觉核对** | `session9/s9-visual.ps1`、visual-out |
| App 登录页 | ✅ 已截图（1860×1185），布局/配色正常；UIA 因 WPF PasswordBox 不接受 ValuePattern 绑定（提示「请输入密码」）未能登录 → 非产品缺陷 | `session9/app-login.png`、`app-shell.png` |
| App 设置 › Agent 接入 / Agent 会话 / 审计记录 / Harness 审批弹窗 / 首帧等待画面 | ❌ **未验证**（登录自动化受限；且 Host WAN 会话被 NEW-R5-01 阻断，无法触发确认/首帧/低带宽重试/降级提示） | 未取得截图 |
| Host 危险命令两步确认、常驻指示器/托盘 | ❌ **未验证**（无可用 WAN 会话触发；托盘仅代码核对） | — |

## 4. 真实 2.5K60 中继（项 4）

❌ **未验证（被 NEW-R5-01 阻断）**：Host WPF 在 Session 9 启动并成功注册 Punch，但无法接受 WAN 会话（PeerE2eUnavailableException），因此无法完成「2560×1600 抓屏 → 强制中继 → 720p15/更低 → 首帧/重试/degraded → fps/码率/占用」实测；无首帧耗时、fps、码率、CPU/GPU 数据可报告（不编造）。另注：即使修复，同机经公网映射的测试仍属回环，不代表跨网络真实公网。

## 5. 关键回归（项 5）

- 本轮仅从工作区代码（README §8.7，与 `0e282b0` 修复一致）重新 `dotnet build -c Release`（0 错误）并发布 App/Host/AgentCli/AgentIT/ProtocolIT 至 GPU；**未在 GPU 机重跑 winsmoke/live/AgentIT/audit verify**（时间用于 Session 9 定位，如实记录）。
- 参考上一轮（同代码 `0e282b0`）独立结果：winsmoke 26/26、live 29/29（200KB 中继 16,102ms）、AgentIT 198/198、审计链基线 PASS + 5 类篡改 FAIL。本轮不将其冒充为 GPU 复跑结果。

## 6. 清理

- GPU：`Get-Process P2PRemote.Host,P2PRemote.App,P2PRemote.AgentCli` 已终止（`PROCS=0`）；计划任务 `P2PRmS9Host` 已删除（`TASKS=0`）；`C:\tmp\p2prm-s9` 已删除（`DIR=False`）；LaoFei 配置目录测试前不存在、测试后已还原（`PROFILE_ABSENT`，未污染用户数据）。
- 本地：测试账号凭据 `/tmp/s9-account.json` 已删除；线上新增测试账号 `s9_64bf6d34` 与设备 `864590150`/`375347448` 残留待服务器构建师清理。

## 7. 修复建议与复验准入

1. **修复 NEW-R5-01**：`HostAgent` 与 `RemoteViewModel`（及旧 `P2PRemote.Client`）构造 `ConnectionNegotiator` 时加载并传入 `DeviceIdentity`（`%LocalAppData%\P2PRemote\keys\device_identity.key`，DPAPI CurrentUser；与 AgentHostRunner 一致），并在启动时向 Auth 登记公钥；补 WAN 直连/中继 WPF 回归（winsmoke 或 Session 9 实测）。
2. 修复后重做 Session 9：App 登录 → Agent 设置/会话/审计页、Harness 审批弹窗、Host 危险命令两步确认、指示器/托盘、首帧等待（连接中/等待首帧/低带宽重试/降级提示）截图；2.5K60 强制中继实测（记录首帧/fps/码率/CPU/GPU，注明同机回环）。
3. 标准用户实机需由管理员提供/准备非管理员账号后复验（本次未创建用户）。
4. 修复并复验通过前，产品发布判定维持**不通过**（WPF Host 无法 WAN 远控为核心功能缺陷）。

## 8. 证据路径

- 工作区：`/workspace/P2PRemote-6gvpfihd/test-reports/agent-operation-final-r2/session9/`
  - `host-main.png`、`host-window-unconfigured.png`、`app-login.png`、`app-shell.png`
  - `s9-wan-test2.log`（Host `PeerE2eUnavailableException` + 502）、`s9-wan-test.ps1`、`s9-visual.ps1`、`s9-probe.ps1`、`s9-run-task.ps1`、`s9-host.json`
- 共享路径：`/home/trae/p2premote-agent-operation/test-report/final-r2/session9/`（同文件 + 本报告）
