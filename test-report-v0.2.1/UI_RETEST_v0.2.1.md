# P2PRemote v0.2.1 Windows UI 修复独立复测与回归报告

| 项目 | 内容 |
| --- | --- |
| 复测对象 | `main` 提交 `b282afb0834f38fc9e5c463c9caa4d9fc46826c05ce1f499f9682870431d82ef`（v0.2.1） |
| 被测产物 | `P2PRemote.App.exe`，77,731,467 字节，SHA-256 `7474af324392ea73b087d8d556f42ce4f87303580ca26ff33a242b9bdd4cbd98` |
| 复测日期 | 2026-12-27 |
| 测试环境 | Windows GPU 机 `8.163.29.60:22266`，交互会话 **Session 1**（console，`DESKTOP-N24G7E3\laofei`，`UserInteractive=True`，`explorerSession=1`，桌面 `Default`，屏幕 1920×1080，DPI 96 / 缩放 1.00），OS `Microsoft Windows 10.0.26200`，.NET 10.0.14 |
| 执行方式 | 通过计划任务以 `DESKTOP-N24G7E3\laofei` + `Interactive` 登录类型在 Session 1 运行；WPF 窗口全部 `Left=-4000, Top=-4000` 离屏、`ShowActivated=False`、`ShowInTaskbar=False`；实际 exe 的 UIA 测试启动后立即 `SetWindowPos(..., -4000, -4000, SWP_NOACTIVATE)` 移出屏幕；**未注入键鼠、未弹长时间前台窗口、未重启、未改显示设置** |
| 范围约束 | 未修改服务端、未修改产品代码、未提交 Git；验证完成后已清理 Windows 临时目录与计划任务，并删除实际 exe 首次启动生成的默认未配置 `host.json`，还原 `laofei` 的 AppData 状态 |

## 0. 结论

**复测通过，可以发布 v0.2.1。**

- 4 个用户报告的 UI 缺陷（密码框占位重叠/不消失、眼睛图标切明文内容丢失、相同密码误报不一致、「使用设备码连接」文字与「跨账号」徽标遮挡）在**发布产物实际 exe** 与 **b282afb 源码构建的离屏渲染**两个层面均未复现，全部通过。
- 设备页本机连接密码框、跨账号弹窗临时密码框的占位/显隐/眼睛切换全部通过。
- 回归全绿：发布 exe `--smoke-test` 退出码 0、`host --smoke-test` 退出码 0、`P2PRemote.AppTests` 14/14 PASS、独立 UI 复测 119/119 PASS、发布 exe UIA 实测 27/27 PASS。
- 未发现新增缺陷、无回归、无需回退。

### 验证分层（互相独立）

| 层 | 对象 | 方法 | 结果 |
| --- | --- | --- | --- |
| L1 | 发布 exe（SHA-256 已核对） | `P2PRemote.App.exe --smoke-test`、`host --smoke-test`（Session 1） | 均 EXIT 0，`SMOKE PASS` / `HOST_SMOKE PASS` |
| L2 | 发布 exe（SHA-256 已核对） | 独立 UIA 程序启动实际 exe，离屏后读 UIA 树，`ValuePattern` 输入、`InvokePattern` 点击、读取占位/控件/文字/徽标矩形 | **27/27 PASS** |
| L3 | b282afb 源码构建 | 仓库自带 `P2PRemote.AppTests` 全量（含新增 3 项 UI 用例） | **14/14 PASS**，`APP_TESTS PASS` |
| L4 | b282afb 源码构建 | 独立 `UiVerify`：真实 `LoginView`/`DevicesView` 离屏实例化，控件几何 + `RenderTargetBitmap` 实际渲染像素测量 + 18 张 PNG 截图 | **119/119 PASS**，`UI_VERIFY PASS` |

> 说明：L2 直接验证发布二进制；L3/L4 由 `git archive HEAD`（b282afb）在 Windows 现场构建，用于覆盖发布 exe 需登录后才能进入的设备页弹窗，以及像素级取证。

## 1. 产物与 SHA-256 核对

| 位置 | 大小 | SHA-256 |
| --- | --- | --- |
| `/home/trae/p2p-release/P2PRemote.App.exe`（原始产物） | 77,731,467 | `7474af324392ea73b087d8d556f42ce4f87303580ca26ff33a242b9bdd4cbd98` |
| `C:\tmp\p2p-verify\P2PRemote.App.exe`（上传到 Windows 实测，已在 Session 1 内再次计算） | 77,731,467 | `7474AF324392EA73B087D8D556F42CE4F87303580CA26FF33A242B9BDD4CBD98` |
| `/workspace/P2PRemote.App.exe`（按要求复制交付） | 77,731,467 | `7474af324392ea73b087d8d556f42ce4f87303580ca26ff33a242b9bdd4cbd98` |
| `test-report-v0.2.1/deliverable/P2PRemote.App.exe`（工作区内同文件副本） | 77,731,467 | `7474af324392ea73b087d8d556f42ce4f87303580ca26ff33a242b9bdd4cbd98` |

四处哈希一致；Windows 端核对命令：`(Get-FileHash C:\tmp\p2p-verify\P2PRemote.App.exe -Algorithm SHA256).Hash`，输出见 `windows-out/session1-summary.txt`。

## 2. 逐项复测结果

### 2.1 缺陷 ①：密码框占位与掩码圆点重叠、有输入仍显示（登录/注册/确认）

根因核对（源码）：`PasswordBoxHelper.BoundPasswordProperty` 默认值改为 `null` 哨兵并在回调中统一归一化为 `""`，确保初始空值时也建立 `PasswordChanged` 订阅；`InputBox`/`InputPassword` 模板的 `PART_ContentHost` 不再绑定 `Margin=Padding`（避免 Padding 叠加两次），占位 `Margin` 与 `Padding` 一致。

| 检查项 | 判定 | 实测证据（Session 1，96 DPI，1 DIP = 1 px） |
| --- | --- | --- |
| 登录密码框空值占位可见、对齐 | 通过 | 控件 `(759,448) 366×46`，`Padding=40,0,44,0`，占位 `Margin=40,0,44,0`；渲染像素：占位色像素 317 个，bbox `(40,18)-(108,29)`，起始 x=40（双倍 Padding 会≈80），垂直中心 23.5 vs 控件 23.0 |
| 登录密码框有输入占位消失、不与圆点重叠 | 通过 | 逐字符输入 `abc`，VM/控件实时同步；占位 `Visibility=Collapsed`；渲染像素：墨色圆点 96 个，bbox `(45,21)-(68,27)`，**占位色像素 = 0**；圆点起始 x=45（圆点字形侧留白，同属 Padding.Left=40 起始格；明文 `abc` 起始 x=44，差 1px） |
| 清空后占位恢复 | 通过 | 清空后 VM/明文框为空，占位 `Visible`；渲染像素：占位色 317 个、墨色 0 个，与空态基线 **diff = 0 像素** |
| 模板 Padding 单次应用 | 通过 | `PasswordBox PART_ContentHost.Margin=0,0,0,0`；`TextBox PART_ContentHost.Margin=0,0,0,0`；TextBox 模板 `Placeholder.Margin == Padding` |
| 注册密码框（同控件，注册模式） | 通过 | 注册模式下空值占位可见；输入 `Passw0rd!` 后占位折叠；切回登录模式清空后占位恢复 |
| 注册确认密码框占位/输入/清空 | 通过 | `Padding=40,0,14,0`，占位 `Margin=40,0,14,0`，`PART_ContentHost.Margin=0`；空态占位像素 438 个 bbox `(40,18)-(136,29)`；输入 10 位后圆点像素 288 个 bbox `(45,21)-(122,27)`、**占位色像素 = 0**；清空后恢复 |
| 实际 exe（UIA） | 通过 | 空值占位「请输入密码」存在，`leftOffset=40.0dip`、`centerOffset=0.0dip`；`ValuePattern` 输入 `abc` 后占位从可见树消失；注册模式确认密码占位「请再次输入密码」`leftOffset=40.0dip`，两框输入后占位均消失 |

### 2.2 缺陷 ②：眼睛图标切明文内容消失只剩占位

| 检查项 | 判定 | 实测证据 |
| --- | --- | --- |
| 登录密码框切明文显示实际内容 | 通过 | 通过 `ButtonAutomationPeer` 点击真实眼睛按钮：`IsPasswordVisible=True`，明文 TextBox 可见、PasswordBox 折叠；`TextBox.Text='abc'`、`VM.Password='abc'`；明文框模板占位折叠；渲染像素：文字像素 58 个 bbox `(44,18)-(65,28)`、占位色 0 个，首字符与掩码圆点像素差异 34 个；眼睛图标两 Path 可见性由 `[Collapsed,Visible]` 切为 `[Visible,Collapsed]` |
| 切回掩码内容不丢 | 通过 | 再次点击眼睛：`PasswordBox.Password='abc'`、`VM.Password='abc'`、`TextBox.Text='abc'`；渲染像素与切换前 **diff = 0 像素**，圆点 96 个、占位色 0 个 |
| 跨账号弹窗临时密码框显隐 | 通过 | 输入 `Temp#2026` 后点击眼睛：明文 TextBox 显示 `Temp#2026`（VM 同步），渲染文字像素 195 个 bbox `(18,18)-(94,31)`、占位色 0 个，首字符与圆点差异 33 个；切回掩码 `PasswordBox.Password='Temp#2026'`，渲染与切换前 **diff = 0 像素** |
| 实际 exe（UIA） | 通过 | 点击眼睛后出现非密码 Edit 且 `ValuePattern.Value='abc'`（显示实际内容），占位不显示；再次点击恢复为 1 个密码框，明文框消失，占位仍隐藏（内容未丢） |

### 2.3 缺陷 ③：两次输入相同密码却提示不一致

| 场景 | 判定 | 实测证据 |
| --- | --- | --- |
| 注册模式：两次逐字符输入相同密码 `Passw0rd!` | 通过 | 两个 PasswordBox 均逐字符实时写回 VM（`Password`/`ConfirmPassword` 一致）；占位均折叠；两框渲染均无占位色像素（288 圆点像素） |
| 相同密码提交 | 通过 | 点击真实提交按钮：`HasConfirmPasswordError=False`、`ConfirmPasswordError=''`；不一致文案未显示（`ActualWidth=0`/不可见）。为防止真实网络请求，用户名使用非法值 `ab`，同时验证出现账号校验错误「用户名只能是 3-32 位字母/数字/下划线/横线」证明提交校验已执行 |
| 改为不同密码 `Passw0rd?` 提交 | 通过 | 修改确认密码后错误状态先清除；提交后 `HasConfirmPasswordError=True`，`ConfirmPasswordError='两次输入的密码不一致'`；错误文案可见且宽 120.0；渲染错误行 `(753,563) 364×17` 含红色警示像素 546 个 |
| 改回相同密码再提交 | 通过 | 错误文案立即清除；再次提交 `HasConfirmPasswordError=False`；截图确认无错误行 |
| 实际 exe（UIA） | 通过 | 相同密码提交：不出现「两次输入的密码不一致」（同时出现「请输入账号」证明校验执行）；改为不同密码提交：出现「两次输入的密码不一致」文本（矩形 120×17）；改回相同密码再提交：文本消失 |

### 2.4 缺陷 ④：「使用设备码连接」按钮文字与「跨账号」徽标遮挡/裁切

> 说明：用户描述为「设备页『使用设备』按钮 + 右侧『跨账号』徽标」。源码中唯一带「跨账号」徽标的按钮位于登录页（`LoginView.xaml` 的「使用设备码连接」次级按钮）；设备页（`DevicesView.xaml`）的「设备码连接」按钮无该徽标。两者本次均已验证。

| 检查项 | 判定 | 实测证据 |
| --- | --- | --- |
| 按钮内容横向拉伸 | 通过 | `HorizontalContentAlignment=Stretch`；按钮 `(759,638) 366×46`，`Padding=18,0`，内容区 `contentGrid=(19,12) 328×22`（= 366−18−18−2 内） |
| 文字与徽标不重叠 | 通过 | 文字 `label=(148,14) 91×19`，右边界 239；徽标 `badge=(303,12) 44×22`，左边界 303；**水平间距 64.0 px**；图标 `(127,16) 14×14` |
| 不被裁切 | 通过 | label `(148,14)-(239,33)`、badge `(303,12)-(347,34)` 均完整位于按钮 `366×46` 内 |
| 像素级无遮挡 | 通过 | 按钮渲染 366×46：墨色文字/图标像素 470 个，bbox `(128,17)-(238,29)`，最右 x=238 < 徽标左边界 303；**徽标区域内墨色文字像素 = 0**；「跨账号」蓝色文字像素 133 个；label 区域墨色像素 434 个 |
| 最小窗口尺寸 1000×640 | 通过 | 窗口缩至 1000×640 后重新测量：按钮 `(568,593) 366×46`，间距仍 64.0 px，像素 bbox `(128,17)-(238,29)`，徽标内墨色 0，无裁切 |
| 实际 exe（UIA） | 通过 | 按钮 `(-3241,-3362) 366×46`；文字 `(-3093,-3348) 91×19` 右边界 −3002；徽标 `(-2931,-3347) 30×16` 左边界 −2931；**间距 71.0 dip**；文字与徽标均在按钮边界内 |

### 2.5 设备页本机连接密码框与跨账号弹窗临时密码框

| 检查项 | 判定 | 实测证据 |
| --- | --- | --- |
| 本机连接密码框空值占位 | 通过 | 控件 `(936,467) 200×40`，`Padding=12,0,12,0`，占位 `Margin=12,0,12,0`，`PART_ContentHost.Margin=0`，可用；占位可见；渲染占位像素 584 个 bbox `(12,14)-(162,26)`，起始 x=12，墨色 0 |
| 本机连接密码框输入/清空 | 通过 | 逐字符输入 `Local#9` 实时写回 `LocalPasswordInput`；占位折叠；渲染圆点像素 196 个 bbox `(16,18)-(69,23)`、**占位色像素 = 0**，圆点起始 x=16；清空后占位恢复，与空态基线 **diff = 0 像素** |
| 打开跨账号弹窗 | 通过 | 通过自动化点击页头真实「设备码连接」按钮：`IsConnectDialogOpen=True`，`ConnectOverlay/ConnectDialog` 可见；弹窗 `(417,188) 446×483` |
| 弹窗临时密码框空值占位 | 通过 | 控件 `(442,495) 396×46`，`Padding=14,0,44,0`，占位 `Margin=14,0,44,0`，`PART_ContentHost.Margin=0`；占位像素 750 个 bbox `(14,18)-(180,29)`，起始 x=14，墨色 0 |
| 弹窗临时密码框输入/显隐/清空 | 通过 | 逐字符输入 `Temp#2026` 同步到 VM 与明文框；占位折叠；掩码渲染圆点 288 个 bbox `(19,21)-(96,27)`、占位色 0；眼睛切明文显示 `Temp#2026`（文字像素 195 个、占位色 0、首字符差异 33）；切回掩码内容不丢且渲染 diff=0；清空后占位恢复且与空态基线 diff=0 |
| 弹窗设备码输入框（InputBox 模板回归） | 通过 | 空值模板占位 `000 000 000` 可见；输入 `123456789` 后格式化为 `123 456 789`，占位折叠 |

## 3. 回归结果

| 回归项 | 命令/对象 | 结果 |
| --- | --- | --- |
| 发布 exe `--smoke-test` | `P2PRemote.App.exe --smoke-test smoke.log`（Session 1，实际 exe） | **EXIT 0**；日志依次 `HostView OK`、`ApprovalWindow OK`、`LoginView OK`、`ShellView/DevicesView OK`、`SettingsView tab 0..3 OK`、`HostView in Shell OK`、`ConnectDialog OK`、`RemoteWindow OK`、`FirstFrameWaitOverlay OK`、`FirstFrameWaitRegression OK`、`SMOKE PASS`（4136 ms） |
| 发布 exe `host --smoke-test` | `P2PRemote.App.exe host --smoke-test host-smoke.log`（Session 1，实际 exe） | **EXIT 0**；`HOST_SMOKE PASS` + `SMOKE PASS`（3862 ms） |
| `P2PRemote.AppTests` 全量 | b282afb 源码构建（Windows `dotnet build`，0 警告 0 错误），Session 1 运行 | **14/14 PASS**，`APP_TESTS PASS`，EXIT 0（8472 ms）；含原 11 项 + 新增「登录/注册密码框双向绑定、占位、显隐与一致性校验」「设备页本机密码与跨账号临时密码框绑定、占位、显隐」「输入框模板单次 Padding 与设备码连接按钮布局」 |
| 独立 UI 复测 `UiVerify` | b282afb 源码构建，Session 1 离屏渲染 | **119/119 PASS**，`UI_VERIFY PASS`，EXIT 0（16.9 s） |
| 发布 exe UIA 实测 | 实际 exe，Session 1 离屏 + UIA | **27/27 PASS**，`RELEASE_EXE_UIA PASS`，EXIT 0（11.8 s）；测试后残留 `P2PRemote.App` 进程数 0 |
| 其他页面影响 | 由 smoke 覆盖 HostView、ApprovalWindow、LoginView、ShellView/DevicesView、Settings 四个 Tab、HostView in Shell、ConnectDialog、RemoteWindow、首帧等待覆盖层与回归 | 全部 OK，无回归 |

### 3.1 关于首轮 `UiVerify` 的 1 项失败（透明记录）

首轮运行 `UiVerify` 为 117 通过 / 1 失败：`T1.15 圆点与占位起始对齐: 圆点 x=45，占位 x=40`。复核确认**不是产品缺陷**：

- 掩码态占位 `Visibility=Collapsed` 且渲染占位色像素 = 0，不存在重叠；
- 占位与输入共用 `Padding.Left=40` 起始格；圆点字形 `●` 自带约 2 px 侧留白，且墨色阈值（亮度 <100）只统计圆点深色核心，故圆点墨色像素起点为 45；明文 `abc` 墨色起点为 44（与圆点差 1 px）；若模板重复应用 Padding，起点会≈80；
- 首轮断言容差写成 `[占位−2, 占位+4]` 过严，未计入圆点字形留白。已将容差修正为字形留白 ≤6 px，并新增 `T1.25b` 校验「明文与圆点起始差 ≤2 px」；复跑 **119/119 PASS**。首轮结果（117 通过 / 1 失败，仅 T1.15）记录于本节；复跑后的完整报告见 `windows-out/ui-verify-report.txt`，其中 T1.15 与 T1.25b 均 PASS。

## 4. 证据与复现

### 4.1 交付物

| 内容 | 路径 |
| --- | --- |
| 本报告 | `/workspace/P2PRemote-d3h9dhzq/test-report-v0.2.1/UI_RETEST_v0.2.1.md` |
| 验证用 exe（按要求复制） | `/workspace/P2PRemote.App.exe`（SHA-256 `7474af324392ea73b087d8d556f42ce4f87303580ca26ff33a242b9bdd4cbd98`，77,731,467 字节） |
| 工作区内同文件副本（可预览） | `/workspace/P2PRemote-d3h9dhzq/test-report-v0.2.1/deliverable/P2PRemote.App.exe` |
| Session 1 汇总日志（身份/Session/哈希/各步骤退出码/完整日志） | `windows-out/session1-summary.txt` |
| 独立 UI 复测报告（119 项 + 几何/像素测量） | `windows-out/ui-verify-report.txt` |
| 发布 exe UIA 实测报告（27 项） | `windows-out/release-exe-uia-report.txt` |
| 发布 exe smoke / host smoke 日志 | `windows-out/smoke.log`、`windows-out/host-smoke.log` |
| AppTests 输出 | `windows-out/apptests-out.txt`、`windows-out/apptests-err.txt` |
| 18 张渲染截图 + 2 张按钮标注截图（红框=文字区域，绿框=徽标区域） | `windows-out/screenshots/`（`01-login-empty.png` … `18-devices-connect-cleared.png`、`T3.A/T3.B-assist-button-annotated.png`） |
| 独立测试程序与脚本源码（未入库、未修改产品代码） | `scripts/UiVerify-Program.cs`、`scripts/UiVerify.csproj`、`scripts/ReleaseExeUia-Program.cs`、`scripts/ReleaseExeUia.csproj`、`scripts/run-session1.ps1`、`scripts/schedule-run.ps1` |
| Git 状态与哈希记录 | `logs/git-and-hash.txt`（HEAD=b282afb…，分支 `trae/agent-efcac65531595a5e`，仅新增未跟踪目录 `test-report-v0.2.1/`，未提交） |

### 4.2 关键截图

| 截图 | 内容 |
| --- | --- |
| `01-login-empty.png` | 登录页空态：密码框占位「请输入密码」可见 |
| `02-login-masked-abc.png` | 输入 `abc` 后：仅 3 个圆点，无占位残留/重叠 |
| `03-login-password-visible.png` | 点击眼睛：显示明文 `abc`，图标切换为 EyeOff |
| `04-login-masked-back.png` / `05-login-password-cleared.png` | 切回掩码内容不丢；清空后占位恢复 |
| `06-register-empty.png` / `07-register-both-typed.png` | 注册模式确认密码占位与输入后掩码 |
| `08-register-same-password.png` / `09-register-mismatch-error.png` / `10-register-mismatch-fixed.png` | 相同密码无错误；不同密码红色「两次输入的密码不一致」；改回后清除 |
| `11-devices-local-empty.png` / `12-devices-local-typed.png` / `13-devices-local-cleared.png` | 设备页本机连接密码框占位/输入/清空 |
| `14-devices-connect-empty.png` … `18-devices-connect-cleared.png` | 跨账号弹窗临时密码框占位/掩码/明文/切回/清空 |
| `T3.A-assist-button-annotated.png` / `T3.B-assist-button-annotated.png` | 默认 1240×790 与最小 1000×640 下按钮文字与徽标区域标注（间距 64 px） |

### 4.3 复现步骤（可重跑）

1. 在 Windows GPU 机确认无 `P2PRemote.App` 进程；`C:\tmp\p2p-verify\P2PRemote.App.exe` 的 SHA-256 应为 `7474af32…cbd98`。
2. 将本仓库 `git archive HEAD`（b282afb）解压为 `C:\tmp\p2p-verify\repo`，并将 `scripts/UiVerify*`、`scripts/ReleaseExeUia*`、`scripts/*.ps1` 放到 `C:\tmp\p2p-verify\` 对应目录。
3. 以管理员 SSH 执行：
   - `dotnet build repo\tests\P2PRemote.AppTests\P2PRemote.AppTests.csproj -c Release`
   - `dotnet build UiVerify\UiVerify.csproj -c Release`
   - `dotnet build ReleaseExeUia\ReleaseExeUia.csproj -c Release`
4. 以 `DESKTOP-N24G7E3\laofei`、`Interactive` 计划任务运行 `powershell -NoProfile -ExecutionPolicy Bypass -File C:\tmp\p2p-verify\scripts\schedule-run.ps1`；脚本会在 Session 1 顺序执行 smoke、host smoke、AppTests、UiVerify、ReleaseExeUia，并输出 `C:\tmp\p2p-verify\out\` 下日志与截图。
5. 核对 `out\session1-summary.txt` 中 `session=1`、`whoami=desktop-n24g7e3\laofei`、`exeSha256`，以及各步骤 `EXIT 0`、`UI_VERIFY PASS`、`RELEASE_EXE_UIA PASS`、`postAppProcesses=0`。

## 5. 风险与说明

1. **实际 exe 与源码构建的一致性**：发布 exe SHA-256 与交付要求一致；UIA 层直接验证实际 exe 的登录/注册/按钮布局；设备页本机密码框与跨账号弹窗由同一提交 b282afb 源码构建的 `UiVerify` 离屏渲染验证（发布 exe 需登录后才能进入设备页，为避免在测试账号/服务端产生副作用未执行真实登录）。两者源码一致，判定有效。
2. **DPI/缩放**：本机为 96 DPI / 100% 缩放；布局以 DIP 为单位，UIA 物理矩形按 1.0 缩放核对。高 DPI（125%/150%）下未单独测量，属既有布局体系，不在本次 4 项修复范围。
3. **离屏渲染与真实桌面合成**：`UiVerify` 使用 `RenderTargetBitmap`（96 DPI、灰度抗锯齿）做像素取证，几何/可见性/颜色与真实显示一致；未对屏幕做录屏。UIA 实测在真实交互会话中驱动实际 exe 窗口（离屏位置），已验证真实二进制行为。
4. **测试副作用清理**：实际 exe 首次启动会在 `laofei` 的 `%LocalAppData%\P2PRemote\` 生成默认未配置的 `host.json`（未登录、未注册设备、无网络请求），已删除并恢复原状；临时目录 `C:\tmp\p2p-verify` 与计划任务 `P2PVerifyV021` 已清理，残留进程 0。
5. **判定**：4 项缺陷全部修复且回归通过，**建议发布 v0.2.1**。
