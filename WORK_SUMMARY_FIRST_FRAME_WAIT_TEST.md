# 远控窗口首帧等待画面 — 测试验收工作总结（2026-12-26）

## 1. 任务与结论

| 项目 | 结果 |
| --- | --- |
| 被测提交 | `db79820b5363f2beaf5d836c9f759a28a0445ffbb3d5dc6c9d187047323be7a6`（main；父 `ef6fc7e`，初版 `fc43419`，基线 `941455d`） |
| 测试代码提交 | `ef584081cd874fd6d4324699027119924787dde31f91ca7924e3bac45c28ef23`（分支 `trae/agent-760c591a2feba2bd`，仅 `tests/` 变更） |
| 总判定 | **不可发布（验证阻塞，非功能缺陷）**：不通过 0 项；交互桌面实机视觉/端到端未完成（环境限制） |
| 逐条计数 | 45 项：通过 37 / 不通过 0 / 未验证 8；整体通过率 82.2%，已判定项通过率 100% |
| 报告 | `/home/trae/p2premote/first-frame-wait/05-test.md`（副本 `05-test.md`） |

## 2. 完成的工作

1. 通读基准文档 `01-arch.md` / `03-ui.md` / `04-bugs.md`，逐项核对 db79820 源码（Session 状态机/进度/协商器/控制器、App VM/覆盖层/RemoteWindow/渲染回调/Token）。
2. 补充自动化测试（提交 `ef58408`，未改任何产品实现与服务端）：
   - `tests/P2PRemote.SelfTest/FirstFrameWaitTests.cs` + `Program.cs`：新增状态机边界/竞态/防重触发用例（8s/15s 精确边界、自定义阈值、首帧/超时/失败竞态、防重入、确认后不再超时、进度/hello 边界、Start 重置、路径映射）。
   - `tests/P2PRemote.ProtocolIT/`：本地桩增加 `AuthorizeSuccessCount`；新增进度序号/无敏感信息/断开重连重新取票 3 项断言。
   - `tests/P2PRemote.AppTests/`（新增 WPF 契约测试，Windows 离屏运行）：11 项，覆盖状态→文案/命令、慢网/继续等待/Fading 保内容、按秒通知、无百分比、Token/对比度/无障碍/减少动效布局、壁纸隐私、FFW-01 离屏真实 `Closing` 转发、`RemoteWindow` 覆盖层跟随/最小化/Fading/重建、后台线程亲和性。
3. 运行验证：
   - Linux：App Release（win-x64 交叉）0 警告 0 错误；SelfTest 30/30 PASS；ProtocolIT `cross-account` 30/30 PASS、`agent-e2e` 18/18 PASS。
   - Windows `8.163.29.60:22266`（SSH Session 0，经代理，未触碰 Session 1、不弹窗、不接管键鼠）：解决方案构建 0 警告 0 错误；SelfTest 30/30 PASS；`--smoke-test` `SMOKE_EXIT=0 / SMOKE PASS`；AppTests 11/11 PASS。
   - 范围核对：`git diff 941455d..db79820` 只改客户端/测试/设计/总结，`server/` 零改动。

## 3. 未通过 / 未验证

- **不通过：0 项**（无需回退项）。
- **未验证 8 项（环境限制，需交互桌面补测）**：
  1. 240ms 淡出不闪黑/不闪白与真实 DXGI 首帧呈现（D4）；
  2. 真实端到端 8s 慢网 / 15s 超时→继续等待/断开重试/取消、跨账号重试重新取票、中继 2560×1600 大帧（D8）；
  3. 等待期间真实输入/文件/剪贴板/端口映射与分辨率切换回归（D8）；
  4. 键盘可达性（Esc/Tab/Enter/Space/焦点环）真机（C1）；
  5. 超时最小化恢复焦点/播报、继续等待/失败重试后焦点迁移（B2b、B6）；
  6. 超时不抢前台/不闪任务栏（B10）；
  7. 读屏真机播报（B11 / C5 实际朗读）；
  8. 多屏/混合 DPI/全屏/最大化/Popup z-order/长稳/弱网断线（D9）。

## 4. 残余风险

- `RemoteVideoRenderer.Dispose()` 无 disposed 标志（04-bugs §5.5 遗留），清理超时压测需关注；
- 超时正文固定「已等待 15 秒」，实际耗时更长时仅摘要 chip 为真实值；
- `ReducedMotion` 构造时读取一次；全局按钮 hover/press 位移未随减少动效降级（既有全局 `Controls.xaml`）；
- 壁纸 45% 裁切锚点未实现、仍为演示壁纸。

## 5. 环境与清理

- Linux 构建机 .NET 10.0.100；Windows 联调机 `8.163.29.60:22266` .NET 10.0.403（Session 0，SSH 经 `127.0.0.1:18080` HTTP CONNECT）。
- Windows 临时目录 `C:\tmp\p2p-ffwait-test` 与 `C:\tmp\p2p-src.tgz` 验证后已清理；未修改服务进程、计划任务、防火墙、显示设置；未触碰用户 Session 1 键鼠。
