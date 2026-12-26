# P2PRemote Windows 自包含测试包（TEST_NOW）

- 构建提交：`2f7d1f8a3e2c358595b08e8b0fa357e7de7b8eb150f84ec49d1eeb9b5520bf0d`（`main`，提交信息 `feat(client): implement input injection over channel 2`）
- 与上一版差异：旧包基于 `018745d`（不含输入注入），**已作废、不作为交付**；本包基于 `2f7d1f8`，新增 mux 信道 2 输入注入端到端（控制端捕获/坐标映射/闸门、被控端 Windows `SendInput` 注入、最小 Host 入口 `agent`）。
- 构建方式：`dotnet publish -c Release -r win-x64 --self-contained true`（.NET SDK 10.0.100，Linux 交叉发布 Windows 产物，源为 `2f7d1f8` 的干净归档，未改动任何代码）
- 目标平台：Windows 10/11 x64；包内自带 .NET 10 运行时，目标机无需安装 SDK / 运行时
- 包内目录：
  - `P2PRemote.App\`：WPF 控制端（`P2PRemote.App.exe`）
  - `P2PRemote.Client\`：CLI 验证工具 + 最小 Host 入口（`P2PRemote.Client.exe`）
- 说明：本包**仍不含完整常驻被控端 Host Agent**，只提供 CLI 的最小 Host 入口（`agent`），详见「未实现 / 已知限制」。

---

## 1. 启动方式

### 1.1 WPF 控制端

双击或在终端运行：

```powershell
.\P2PRemote.App\P2PRemote.App.exe
```

- 必须在**交互式桌面会话**中运行（已登录的 Windows 桌面；SSH / 服务 Session 0 无法正常显示、抓屏或注入输入）。
- 首次运行如遇 SmartScreen 提示，选择「更多信息 → 仍要运行」。
- 可选冒烟模式（不登录，自动实例化登录页 / 主壳 / 设备页 / 设置 4 个 Tab / 连接弹窗 / 远控窗口 / 输入相关命令并写日志）：

```powershell
.\P2PRemote.App\P2PRemote.App.exe --smoke-test C:\Temp\p2premote-smoke.log
# 日志末尾应出现 SMOKE PASS
```

### 1.2 CLI 验证工具

在 `P2PRemote.Client` 目录运行（PowerShell）：

```powershell
cd .\P2PRemote.Client
.\P2PRemote.Client.exe --help

# 能力探测：进程 SessionId、HW/SW H.264 编解码 MFT、DXGI 适配器与输出
.\P2PRemote.Client.exe probe
.\P2PRemote.Client.exe probe --types

# DXGI Desktop Duplication 抓屏测试（移动鼠标/窗口可产生新帧）
.\P2PRemote.Client.exe capture-test --frames 60 --seconds 6

# 本机端到端回环（无需 Host Agent）：DXGI 抓屏 → GPU BGRA→NV12 → H.264 编解码 → ARQ 可靠 UDP → 解码渲染
.\P2PRemote.Client.exe loopback --no-window --seconds 10
.\P2PRemote.Client.exe loopback --seconds 15
.\P2PRemote.Client.exe loopback --no-window --software-only --seconds 10
.\P2PRemote.Client.exe loopback --no-window --software-encode --seconds 10
.\P2PRemote.Client.exe loopback --no-window --software-decode --seconds 10

# D3D11 VideoProcessor BGRA↔NV12 自检
.\P2PRemote.Client.exe vp-test

# 显示控制实测（列出模式 / 临时切分辨率 / 关闭显示器后验证抓屏 / 恢复原状）
.\P2PRemote.Client.exe display-test --list-modes
.\P2PRemote.Client.exe display-test --monitor-seconds 2

# 当前网络位置检测（专用网络默认启用 LAN，公用网络默认关闭）
.\P2PRemote.Client.exe profile

# ===== 输入注入（2f7d1f8 新增）=====

# 1) 注入器短测：真实 SendInput 验证键盘/Ctrl 组合键/Shift+P/退格/点击/拖拽/滚轮并回读
.\P2PRemote.Client.exe input-selftest
# 通过标准：输出 INPUT_SELFTEST PASS；Session 0（SSH/服务）下应输出 non-interactive-refused（拒绝注入）

# 2) 本机双进程输入注入端到端（两个终端；均需交互桌面）
#    A 终端：被控端测试宿主（默认只绑 127.0.0.1，避免防火墙弹窗）
.\P2PRemote.Client.exe input-host --port 47830 --seconds 60
#    B 终端：控制端发送文本 / 点击 / 鼠标脚本
.\P2PRemote.Client.exe input-client --port 47830 --text "p2p remote input 2026"
.\P2PRemote.Client.exe input-client --port 47830 --mouse
#    A 终端结束时打印 INPUT_HOST_STATS（received/injected/ignored/malformed/errors）与 INPUT_HOST PASS/FAIL

# 3) 最小 Host 端入口（视频 + 输入注入）
.\P2PRemote.Client.exe agent --direct-port 47830 --direct-bind 127.0.0.1 --once
#    --no-video（仅输入）、--no-input（仅视频）、--fps 60、--bitrate 20000000、--output -1
#    --software-only / --software-encode、--seconds N；不带 --direct-port 时走打洞/中继
#    （需要 --device-id / --device-secret 及 --auth / --punch / --relay 地址）
.\P2PRemote.Client.exe --agent --no-input --direct-port 47830   # --agent / --service 等价于 agent 子命令
```

注意：

- `capture-test` / `loopback` / `display-test` / `input-selftest` / `input-host` / `input-client` / `agent` 里的抓屏与注入都依赖**交互桌面会话**；Session 0（SSH/服务）下抓屏会报「未找到 DXGI 输出」，注入器会拒绝注入并记录原因。
- `loopback` 通过标准（退出码 0）：渲染帧数 > 0、解码错误 = 0、解码帧数 = 渲染帧数且收到帧数 − 解码帧数 ≤ 4。日志会打印编码器/解码器 MFT 名称、是否硬件、回退原因、帧率、码率、解码/渲染耗时与 ARQ 统计。
- `display-test` 只做临时分辨率切换与关屏验证，结束时自动恢复原分辨率并点亮显示器，不写永久显示设置；验证期间桌面会短暂变化，勿在重要操作中运行。
- `input-selftest` / `input-client` 会**真实操作当前桌面**（移动光标、点击、打字），请先打开记事本等空白目标窗口，勿在重要文档或生产窗口上运行。
- `agent --direct-port` 为本地直连测试路径，不经过打洞/中继；`--once` 处理一次连接后退出。

---

## 2. 当前已实现能力

### 2.1 UI（仿 uu 远程风格）

- 登录 / 注册页：真实调用认证服务注册与登录；表单校验（账号、密码 ≥ 6 位、确认密码一致）；「设备码连接」入口；按钮动效与配色。
- 主壳与设备列表：本机 9 位设备码展示与复制；设置 / 修改本机连接密码（6–128 位）；同账号设备卡片；跨账号「设备码 + 密码」连接弹窗（9 位设备码、6–128 位密码校验）；设备卡片壁纸背景（当前为内置演示壁纸，服务端壁纸接口未接入）。
- 远控窗口：已接真实连接流程（先打洞、失败回退中继、跨账号自动取票并重试）、D3D11 解码渲染、RTT / 帧率显示；**顶栏输入状态（控制中 / 仅观看 / 已暂停 / 未连接）、暂停/恢复控制按钮、外设菜单「发送快捷键」开关与快捷键说明弹窗**；工具栏含文件传输、剪贴板同步、端口映射入口。
- 设置页 4 个 Tab：**显示与画质**、**远控与安全**、**快捷键**、**关于**；偏好保存并持久化。
- 未实现能力均显示 TODO 占位提示，不会伪造成功状态或命令回显。

### 2.2 账号与连接（控制端）

- 注册 / 登录 / 设备申领 / 设备列表：对接线上认证服务 `8.163.29.60:10163`（TCP）。
- 跨账号设备码 + 密码：设置连接密码、凭设备码 + 密码取一次性授权票据、过期自动重取并重试；失败分类提示（含连续失败锁定提示）。
- 选路：打洞优先（`47.114.87.165:3478` UDP）→ 失败自动回退中继（`8.163.29.60:63187` UDP）；LAN 直连优先级最高（UDP 47820，需专用网络且放行防火墙）。

### 2.3 输入注入（mux 信道 2，2f7d1f8 新增）

- **协议**：每条消息严格 20 字节（`type/button/flags/reserved/x/y/wheel/key`）；坐标归一化 [0,65535]，`VirtualDesktop` 标志覆盖多显示器虚拟桌面；`key` 低 16 位扫描码、高 16 位虚拟键码；非法长度/类型/字段一律丢弃并计数，不中断会话。
- **控制端**：`InputController` 控制/观看/暂停闸门、按下键鼠跟踪、失焦/切仅观看/暂停/断开时自动释放全部按下键鼠、快捷键开关；`InputSender` 把连续 `MouseMove` 合并为最新位置并约 8ms 限速，非移动事件先刷出待发移动保证顺序。
- **WPF 远控**：在原生视频子窗口子类化 WndProc 捕获鼠标（左/右/中/X1/X2、滚轮、拖拽 capture）与键盘（VK + 扫描码 + 扩展位），按子窗口客户区映射归一化坐标；本地保留 Ctrl+Alt+F 全屏。
- **被控端**：`InputHostSession` 接收、边界校验、暂停/权限开关、每秒限额，日志只记状态与计数、不记按键内容与坐标；`SendInputInjector` 仅交互桌面可用（校验用户交互、窗口站可见、`OpenInputDesktop`），鼠标按虚拟桌面绝对坐标注入，键盘优先扫描码（扩展键带 `EXTENDEDKEY`）否则虚拟键码，按钮/滚轮前先定位光标。
- **最小 Host 入口**：`P2PRemote.Client agent`（`--agent` / `--service` 等价）承载视频 + 输入注入，支持 `--no-video` / `--no-input` / `--direct-port` / `--direct-bind` / `--once` / `--seconds`。

### 2.4 视频管线（已在本机回环实测）

- 抓屏：DXGI Desktop Duplication（多适配器 / 虚拟显示器输出选择、ACCESS_LOST 重建、GDI 回退）。
- 转换：D3D11 VideoProcessor GPU BGRA→NV12（编码前）与 NV12→BGRA（渲染）。
- 编解码：Media Foundation H.264，硬件 MFT 优先、初始化/运行失败自动回退软件；解码支持独立硬件 MFT 与 D3D11 DXVA 路径。
- 渲染：D3D11 SwapChain 窗口渲染。
- 已验证基线：AMD Radeon 780M 环境 2560×1600@60 硬编（AMDh264Encoder）+ DXVA 硬解全链路回环通过（10s 无窗口约 59.4 fps，窗口约 58.1 fps，解码均值约 4.5 ms，错误 0）。

### 2.5 会话核心能力（模块已实现）

- 剪贴板同步（mux 信道 3）：文本 / PNG、分片、Off/Ask/Allow 策略、敏感内容启发式识别。
- 文件传输（mux 信道 5）：浏览 / 上传 / 下载 / 断点续传 / 取消 / 覆盖确认 / 路径安全。
- 端口映射（mux 信道 7）：TCP 隧穿、默认仅回环、非回环白名单授权。
- 显示控制：控制信道 `display.request/display.result` 回执；被控端临时分辨率应用与自动恢复；关闭/点亮显示器并保持抓屏；虚拟显示适配器检测；缩放本机即时生效。
- 说明：以上核心模块在 Session 层已实现，WPF 仅作为控制端接线；跨机真实使用需要完整常驻 Host Agent。

---

## 3. 未实现 / 已知限制

- **完整常驻 Host Agent 未接完**：本包只有 CLI 的最小 Host 入口 `agent`（`--direct-port` 本地直连可用于本机端到端视频 + 输入联调），**没有可注册上线、被其他机器按设备码远控的常驻被控端**；多信道宿主整合（剪贴板 / 文件传输 / 端口映射 / 显示控制统一宿主）与真正的双机端到端仍待完成。因此跨账号取票后真实建链、同账号免密跨机远控当前无法用本包完成。
- **双机真实远控视觉验收未做**：输入注入已在本机双进程（`input-host` ↔ `input-client`）与注入器短测（`input-selftest`）验证，但 **WPF 远控窗口的键鼠捕获与坐标映射尚未在两台真机间做真实远控视觉验收**，鼠标位置是否对齐、拖拽与滚轮手感、多屏边界映射均需后续双机联调确认。
- **Ctrl+Alt+Del 不支持**：键盘事件不传 Unicode，`Ctrl+Alt+Del` 属于 Secure Attention Sequence，无法通过 `SendInput` 注入；`Alt+Tab`、`Win` 等系统热键可能被被控端本机拦截或被本机占用。发送快捷键仅在 `AllowShortcuts` 开启时转发 Ctrl/Alt/Win 组合。
- **中文 IME 未专项验证**：被控端 IME 激活时字母会进入输入法组合（与物理键盘一致）；已验证禁用 IME 的字面字符输入，中文上屏未做专项验收。
- **鼠标模式占位**：本地 / 远程 / 触控三种鼠标模式（`MouseModeIndex`）仍为 TODO 占位，仅默认模式可用。
- **LAN 直连需要专用网络并放行 UDP 47820**：LAN 发现使用 UDP 47820 广播 + 组播 `239.255.42.99`（TTL=1）。Windows 公用网络默认关闭 LAN 发现；需将网络配置为「专用网络」并在防火墙放行 UDP 47820（仓库提供 `scripts/windows/install-lan-firewall.ps1`，仅专用网络放行；本包未附带该脚本，需从仓库获取或手动放行）。LAN 双机直连尚未在真机实测。
- **4K60 未验证**：当前仅验证 2560×1600@60；验证机虚拟显示器最高 2560×1600，3840×2160 被系统拒绝（`DISP_CHANGE_BADMODE`），4K60 全链路（抓屏 / 硬编 / 硬解 / 渲染）未实测，不应写成通过。
- **远程命令行未接入**：mux 信道 4 仅预留编号，界面为 TODO 占位，不会向被控端发送命令或伪造回显。
- **虚拟屏新建 / 激活未实现**：仅实现虚拟显示适配器 / 活动输出检测；新建或激活 IddCx 虚拟屏是明确阻塞点，UI 为 TODO 占位。
- **音频未接入**：mux 信道 6 保留，音频采集 / 回传 / 静音均为 TODO。
- **其他 TODO 占位**：隐私屏、截屏保存、快捷键录制（自定义）、找回密码、用户协议静态页、被控端壁纸同步（卡片使用内置演示壁纸）；远控窗口内分辨率 / 帧率 / 画质的码流重新协商尚未接入（仅记录本会话偏好并更新显示；本机临时分辨率切换可用 CLI `display-test` 验证）。
- **文件传输 / 剪贴板 / 端口映射跨机不可用**：核心协议与 WPF 面板已接线，但没有常驻被控端宿主，跨机无法完成真实传输；当前仅可验证 UI 入口、占位提示与本地交互。
- **其他已知问题**：
  - 同机经 frp 回环强制中继测试偶发超时（跨网络稳定），未完全根因。
  - 硬编实际码率约为目标的 1.7~2 倍，长稳（分钟/小时级）与弱网高丢包实时性未验证。
  - 硬件解码输出目前回读为系统内存 NV12 再上传渲染（非零拷贝直渲），4K60 前需优化。
  - 抓屏未合成硬件鼠标指针（Desktop Duplication 帧默认不含指针），远控画面中可能看不到对端鼠标指针。
  - 抓屏与输入注入均要求交互式桌面会话，Session 0 不可用。
  - 远程会话断开/切仅观看时依赖控制端主动释放按键，极端断网下被控端可能出现「按键残留」需按键一次复位，尚未做专项验证。

---

## 4. 现在可以测什么

### 4.1 UI 全部页面（视觉 / 交互 / 动效 / 配色）

- 登录 / 注册页：布局、输入框、密码显隐、按钮动效、错误提示、切换到注册模式、设备码连接入口。
- 主壳与设备列表：侧栏、账号菜单、本机设备码展示与复制、设置连接密码弹窗、同账号设备卡片（壁纸背景 / 在线状态 / 卡片动效）、跨账号「设备码连接」弹窗与校验。
- 远控窗口：无被控端时的失败提示与返回流程；工具栏各面板打开 / 关闭、TODO 占位提示；**顶栏输入状态与暂停/恢复按钮、外设菜单「发送快捷键」开关、快捷键说明弹窗**；布局在不同窗口尺寸下的缩放。
- 设置页 4 个 Tab：逐页检查控件、配色、开关、下拉、滑块、预览联动、保存与重启后保持。
- 退出登录 / 切换账号 / 未登录访问设备码连接的提示。
- 可配合 `--smoke-test` 先确认所有页面能实例化通过，再人工做视觉验收。

### 4.2 注册 / 登录（需能访问认证服务器）

- 网络要求：可访问 `8.163.29.60` TCP `10163`（认证）；若测连接流程还需 UDP `3478`（打洞，`47.114.87.165`）与 UDP `63187`（中继，`8.163.29.60`）。
- 用例：注册新账号 → 自动登录并绑定本机设备；退出后重新登录；错误密码 / 不存在账号 / 弱密码 / 两次密码不一致等校验提示；「记住我」；登录状态持久化。
- 注意：连接的是线上生产认证服务，请使用自建测试账号并记录，避免污染已有账号。

### 4.3 设备码

- 登录后查看本机 9 位设备码并复制。
- 在设备页 / 设置页设置或修改本机连接密码（6–128 位），检查状态文案与校验；修改后旧票据立即失效（需被控端在线才可完整验证，UI 侧可验证提示）。
- 跨账号「设备码连接」弹窗：设备码必须 9 位、密码 6–128 位；非法输入提示；连接失败时的分类提示（设备离线 / 需要连接密码 / 设备码或密码错误 / 锁定 5 分钟等）。

### 4.4 设置

- 4 个 Tab 全部浏览与交互；修改偏好后关闭重开确认持久化。
- 「显示与画质」：分辨率选项、画面缩放（本机即时生效）、帧率上限、画质模式、硬件加速开关、实时预览联动。
- 「远控与安全」：安全策略、剪贴板 / 文件传输 / 端口映射策略与白名单、LAN 准入与专用网络提示、本机连接密码状态等。
- 「快捷键」「关于」：检查展示与占位说明；点击未实现项应出现 TODO 提示，不出现伪造成功。

### 4.5 CLI：视频与显示（无需 Host Agent 即可自证）

- `probe` / `probe --types`：核对当前机器 SessionId、DXGI 输出、HW/SW H.264 MFT 列表。
- `capture-test --frames 60 --seconds 6`：确认 DXGI 抓屏出帧、首帧像素统计正常（部分 AMD 驱动首帧为空、第 2 帧起正常）。
- `loopback --no-window --seconds 10`：无窗口回环，检查退出码 0、解码错误 0、帧率 / 码率 / 解码耗时。
- `loopback --seconds 15`：窗口回环，肉眼确认预览窗口显示经 UDP 回环 + 解码后的桌面画面。
- `loopback --no-window --software-only --seconds 10`：强制软编软解；`--software-encode` / `--software-decode` 分别隔离硬编 / 硬解回退路径。
- `vp-test`：D3D11 BGRA↔NV12 转换自检。
- `display-test --list-modes`：列出当前显示器支持模式；`display-test --monitor-seconds 2`：临时切分辨率、关闭显示器后抓屏继续出帧、结束时恢复原状（需交互桌面，桌面会短暂变化）。
- `profile`：输出当前网络位置（专用 / 公用）与 LAN 默认开关。

### 4.6 CLI：输入注入（2f7d1f8 新增，重点）

- `input-selftest`：真实 `SendInput` 短测（键盘 `p2p`、Ctrl 组合键状态、Shift+P 大写、退格、点击 / 拖拽 / 滚轮），输出 `INPUT_SELFTEST PASS`；在 Session 0 运行应输出 `non-interactive-refused`，用于验证注入器拒绝策略。**运行时会真实操作当前桌面，请先打开记事本等空白目标窗口。**
- `input-host --port 47830` + `input-client --port 47830 --text "..."`：本机双进程信道 2 端到端文本注入；被控端结束打印 `INPUT_HOST_STATS received/injected/ignored/malformed/errors` 与 `INPUT_HOST PASS`；控制端打印 `INPUT_CLIENT_STATS posted/sent/coalesced/dropped`。
- `input-host` + `input-client --mouse`：鼠标脚本（移动合并、点击、拖拽、滚轮）端到端，核对 `coalesced` 反映移动合并生效、`sent` 小于 `posted`。
- `agent --direct-port 47830 --direct-bind 127.0.0.1 --once`：最小 Host 本机直连，验证「采集 + 编码 + 信道 1 视频 + 信道 2 输入」同进程承载；可用 `--no-video`（仅输入）与 `--no-input`（仅视频）做隔离验证。

### 4.7 当前无法验证（需等待后续版本）

- 两台真机之间的真实远控画面与输入控制（WPF 远控窗口键鼠映射的双机视觉验收）。
- 跨账号取票后真实建链、同账号免密跨机远控（无常驻被控端）。
- 文件传输、剪贴板同步、端口映射的跨机端到端（无常驻 Host 宿主）。
- 远程命令行、音频、虚拟屏新建、隐私屏、Ctrl+Alt+Del、4K60 全链路。
- LAN 双机直连（需两台机器均为专用网络并放行 UDP 47820）。

---

## 5. 环境要求与排障

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10/11 x64（交互式桌面会话） |
| 运行时 | 无需安装，包内自包含 .NET 10 |
| 显示 | 建议 2560×1600@60 或更高；4K60 未验证 |
| 认证 | 可访问 `8.163.29.60` TCP 10163 |
| 打洞 / 中继 | UDP 3478（`47.114.87.165`）、UDP 63187（`8.163.29.60`） |
| LAN 发现 | 专用网络 + 放行 UDP 47820（广播 + 组播 `239.255.42.99` TTL=1） |
| 图形 | 支持 DXGI Desktop Duplication 的显卡驱动；硬编/硬解不可用时自动回退软件 |
| 输入 | 仅交互桌面会话（非 Session 0）；测试程序默认只绑 127.0.0.1 以避免防火墙弹窗 |

排障要点：

- 抓屏 / 回环报「未找到 DXGI 输出」：确认在交互桌面运行，而非 SSH / 服务会话；`probe` 查看 SessionId 与 DXGI 输出。
- `input-selftest` 报 `non-interactive-refused` 或注入无效：确认在交互桌面会话、窗口站可见、未被 UAC 提权隔离（低权限进程无法向高权限窗口注入）。
- `input-client` 连不上 `input-host`：确认端口一致、双方都在同一台机器、`input-host` 未被防火墙拦截（默认回环不受影响）。
- 登录 / 连接失败：检查上述 TCP / UDP 端口是否被本机或网络防火墙拦截。
- 回环无画面或帧率为 0：先跑 `probe` 与 `vp-test`；检查显卡驱动；可加 `--software-only` 排除硬件 MFT 问题。
- 日志与复现信息请记录：执行命令、时间、Windows 版本、GPU / 驱动、`probe` 输出、`loopback` / `capture-test` / `input-*` 完整日志与退出码、截图。
