# 局域网直连（LAN Direct）与显示控制 — 工作总结（2026-12-26）

## 1. 任务范围与结论

| 任务项 | 状态 | 结论 / 产出 |
|---|---|---|
| 单 UDP socket 统一承载协调心跳/打洞/LAN 发现/直连/中继数据 | 完成 | `UnifiedUdpTransport`：LAN 模式绑定 UDP 47820，开启广播 + 组播 239.255.42.99（TTL=1），按来源/类型分流 JSON（Punch/LAN）、ARQ（直连/中继）与中继 0x03；Punch、LAN、ARQ、Relay 全流程共用同一 socket |
| LAN 发现/建链协议 lan.query/lan.reply/lan.connect | 完成 | 发现窗口 800ms、LAN ARQ 建链 1200ms、发现缓存 10 分钟；广播 + 组播 + 定向广播（单机测试可加单播目标）；`lan.accept`/`lan.reject` 回执 |
| 选路 LAN Direct > WAN Direct > Relay；被拒/忙不回退 | 完成 | `ConnectionNegotiator` 先尝试 LAN；无响应/建链超时回退 WAN 打洞/中继；`lan.reject`（busy/policy/auth_failed/replay 等）或公钥不一致直接抛错，不回退 |
| LAN 不可信：Ed25519 公钥校验（服务端值或 TOFU）后再发 token/密码 | 完成 | 纯托管 RFC 8032 Ed25519（通过 RFC 向量）；`lan.reply` 自签名，控制端 TOFU 固定公钥（可注入服务端注册值查询）后才构造/发送携带 token 或密码的 `lan.connect`；被控端校验控制端签名/时间戳/nonce 防重放并 TOFU 固定控制端公钥 |
| 准入策略 Off / SameAccountOnly / SameAccountAndDeviceCode | 完成 | Off 不响应；SameAccountOnly 仅接受同账号 token（Auth `/api/verify`）；SameAccountAndDeviceCode 支持同账号 token 或设备码+密码（Auth `/api/device/authorize`，沿用服务端限速/失败锁定）；被控端忙返回 busy |
| 专用网络默认开、公用网络默认关；防火墙仅专用网络放行 UDP 47820 | 完成 | `LanNetworkProfile`（Windows 读取 Get-NetConnectionProfile，缓存 60s）；App 默认 auto 按网络位置开关；`scripts/windows/install-lan-firewall.ps1` 仅创建 Private 配置文件入站 UDP 47820 规则（未在服务器执行） |
| 虚拟屏（优先 IddCx；受限给可验证替代或明确阻塞点） | 部分完成（如实标注） | 检测现有虚拟显示适配器/输出（EnumDisplayDevices + DXGI）；服务器活动输出即 GameViewer 虚拟显示适配器（`\\.\DISPLAY4` 2560x1600），可提供可用画面；**创建/启用新虚拟屏需 IddCx 驱动专用控制接口（当前未实现，且无 WDK/签名驱动安装条件，属明确阻塞点）**；DXGI 无输出时实现 GDI 抓屏回退（可验证替代） |
| 关闭被控显示器但远控画面不变 | 完成（有环境差异说明） | 控制信道 `monitor_off` → `WM_SYSCOMMAND/SC_MONITORPOWER` 关闭物理输出，不影响显示拓扑；会话结束/断开自动点亮；服务器实测关闭后 DXGI duplication 重建 1 次并继续出帧（非黑屏），驱动同时将模式恢复到原 2560x1600@144 |
| 分辨率与缩放设置：控制端选择/适配，被控端应用并回执；临时模式应用并恢复 | 完成（缩放按设计规范本机应用） | 控制信道 `display.request/display.result` 回执；被控端用 `ChangeDisplaySettingsEx(..., CDS_FULLSCREEN)` 临时切模式（不写注册表，保存原模式，会话结束/恢复请求还原）；实测 2560x1600@144 ↔ 1920x1080@60 应用与恢复成功；缩放按设计基线「仅影响本机显示比例」在控制端原生视频子窗口放大 + 裁剪区立即生效，被控端明确回执不修改系统 DPI（不伪造成功） |
| 构建 0 警告；SelfTest/ProtocolIT 不退化；推送 main；工作总结 | 完成 | 见第 4/5 节 |

## 2. 主要新增/修改文件

```text
src/P2PRemote.Session/
├── Lan/
│   ├── Ed25519.cs                RFC 8032 Ed25519 签名/验签/公钥派生（BigInteger 实现，无第三方依赖）
│   ├── LanProtocol.cs            LAN 常量、消息模型、签名载荷、异常类型
│   ├── LanIdentity.cs            本机 Ed25519 身份与持久化（lan_identity.json）
│   ├── LanTrustStore.cs          TOFU 公钥固定 + 服务端注册公钥查询钩子（lan_trust.json）
│   ├── LanPeerCache.cs           发现结果缓存（默认 10 分钟）
│   ├── UnifiedUdpTransport.cs    单 UDP socket 多路复用（Punch/LAN/直连 ARQ/Relay）
│   ├── LanAdmission.cs           LAN 选项、准入接口、Auth 准入校验器（/api/verify、/api/device/authorize）
│   ├── LanSession.cs             LanHostListener（query/reply/connect/accept/reject）+ LanDiscoveryClient
│   └── LanNetworkProfile.cs      专用/公用网络位置检测与默认开关
├── Display/DisplayControl.cs     显示状态/操作结果/IHostDisplayController
├── ConnectionNegotiator.cs       单 socket + LAN Direct 优先选路；被拒/忙不回退；同 socket 中继回退
├── ControlChannel.cs             新增 display.request / display.result 字段
├── RemoteSessionHost.cs          显示控制请求处理、临时模式/显示器自动恢复、分辨率变化重建编码器工厂
└── RemoteSessionController.cs    后台控制循环、显示请求/回执匹配与便捷方法
src/P2PRemote.Session/Auth/AuthClient.cs     新增 VerifyTokenAsync / VerifyDeviceAsync
src/P2PRemote.Media.Windows/
├── WindowsDisplayController.cs   临时分辨率（CDS_FULLSCREEN）、SC_MONITORPOWER、虚拟屏检测/回执、DPI 说明
├── VirtualDisplayDetector.cs     EnumDisplayDevices + DXGI 识别活动虚拟显示输出
├── GdiDesktopCapture.cs          GDI 桌面抓屏回退 + 抓屏工厂 DesktopCaptureFactory
├── DxgiDesktopCapture.cs         ACCESS_LOST 保留上一帧、重建计数、静态桌面/初始帧 GDI 补帧
└── DxgiOutputEnumerator.cs       新增适配器枚举
src/P2PRemote.Client/Program.cs  新增 display-test（临时模式/关闭显示器/虚拟屏/恢复实测）、profile；--gdi
src/P2PRemote.App/
├── Models/AppSettings.cs         LAN 模式（auto/on/off）与准入策略
├── Services/AuthService.cs       按设备码加载/创建 LAN Ed25519 身份
├── ViewModels/SettingsViewModel.cs / Views/SettingsView.xaml  LAN 设置卡片与策略分段
├── ViewModels/RemoteViewModel.cs LAN 优先连接、LAN 错误分类、分辨率/显示器/虚拟屏控制回执、本机缩放
├── Services/RemoteVideoRenderer.cs 分辨率变化回调
└── Views/RemoteWindow.xaml.cs    本机缩放（子窗口放大 + SetWindowRgn 裁剪到视频区）
scripts/windows/install-lan-firewall.ps1  仅专用网络放行 UDP 47820（支持 -Remove）
tests/P2PRemote.SelfTest/Program.cs       新增 Ed25519/LAN/显示控制测试
tests/P2PRemote.ProtocolIT/Program.cs     host/guest 新增 --lan* 选项（可双进程 LAN 验证）
README.md / WORK_SUMMARY_LAN_DISPLAY.md   文档与总结
```

## 3. 关键设计说明

- **单 socket 复用**：`UnifiedUdpTransport` 一个 IPv4 UDP socket 承载所有流量：
  - JSON `lan.*` → LAN 通道；其他 JSON（Punch registered/heartbeat/punch/incoming/error）与 PPRB 探测 → Punch 通道；
  - `PR`（ARQ 包头魔数）且来源为已登记中继端点 → 中继通道；其他 `PR` → 直连 ARQ 通道；
  - 中继 `0x03` 状态 → 中继通道；直连/中继通道可按连接重建，避免失败尝试的残留包混入。
  - LAN 模式 socket 绑定 `0.0.0.0:47820`，`EnableBroadcast=true`，组播 `239.255.42.99` 加入各接口且 `MulticastTimeToLive=1`、`MulticastLoopback=true`；发现查询同时发往组播、`255.255.255.255` 与各接口定向广播。
  - 实测双进程 LAN 连接日志显示 Punch `register` 观察到的端口与 LAN/ARQ 同为 47820，证明单 socket 生效。
- **LAN 发现与建链**：`lan.query`（nonce/requester/target）→ 800ms 窗口收集 `lan.reply`（含被控端公钥、策略、busy、签名）；控制端校验自签名 + TOFU/服务端公钥后才发送 `lan.connect`（含控制端公钥、签名、时间戳、auth_mode、token/password）；被控端校验签名/时间戳/nonce 防重放/TOFU/准入后回 `lan.accept`（签名）或 `lan.reject(reason)`，随后双方在 1200ms 内于同一 socket 完成 ARQ 握手。发现结果缓存 10 分钟。
- **选路与不回退**：`ConnectAsync` 先 LAN（发现 + 建链），返回 null 才进入 Punch 打洞/中继；`LanRejectedException`/`LanSecurityException`（busy、policy、auth_failed、replay、trust_mismatch、accept_signature）直接抛出，App 展示明确错误且不回退；被控端 `AcceptAsync` 先启动 LAN 监听再并发 Punch 注册，离线局域网不依赖 Punch 注册成功；忙状态返回答复/拒绝。
- **显示控制**：
  - 控制信道 `display.request {requestId, action, width/height/refreshHz/scalePercent/enabled/monitorOff}`；被控端 `display.result {requestId, action, ok, error, display{...}}`；`RemoteSessionController` 后台读取控制消息并按 requestId 匹配回执（10s 超时）。
  - `WindowsDisplayController` 用 `EnumDisplaySettingsEx` 枚举 44 个模式，`ChangeDisplaySettingsEx(设备名, CDS_FULLSCREEN)` 临时切换（无 `CDS_UPDATEREGISTRY`），保存原模式并在 `RestoreAsync`/会话结束/Dispose 恢复；失败返回明确错误，不伪造成功。
  - 关闭显示器：`SendMessageTimeout(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2/-1)`；画面源保持，`DxgiDesktopCapture` 在 ACCESS_LOST 后保留上一帧并在无新帧时用 GDI 补初始帧；会话结束自动恢复。
  - 虚拟屏：`VirtualDisplayDetector` 通过 `EnumDisplayDevices` + DXGI 识别已安装/活动虚拟适配器（GameViewer、Luminal、RustDeskIddDriver 等）；无活动虚拟输出时返回明确阻塞点，不伪称创建；DXGI 无输出时 `DesktopCaptureFactory` 自动回退 GDI 抓屏。
  - 缩放：按 `design/` 基线（缩放仅影响本机显示比例）在 `RemoteWindow` 中放大原生子窗口并用窗口区域裁剪到视频区；被控端 `set_scale` 明确回执不修改系统 DPI，避免永久/用户显示设置变化。

## 4. 验证结果

### 4.1 构建
- Linux：App `dotnet build src/P2PRemote.App -c Release -r win-x64` 及各工程 → **0 警告 0 错误**。
- Windows 服务器（8.163.29.60:22266，.NET SDK 10.0.403）：`dotnet build P2PRemote.sln -c Release` → **0 警告 0 错误**（已 rebase 到并行提交 `0b5bcda` 后重新验证，含并行功能与 LAN/显示控制合并构建）。

### 4.2 Linux 自测与协议联调
- `P2PRemote.SelfTest --quick`：合并并行提交（剪贴板/文件传输/端口映射）后共 21 项全部 PASS，含新增：
  - Ed25519 RFC 8032 两组长向量 + 篡改签名/消息/公钥拒绝；
  - LAN 单机回环（127.0.0.1/127.0.0.2 同时绑定 UDP 47820）：发现、TOFU、密码准入、ARQ 直连、控制信道收发、广播/组播端点配置、缓存；
  - LAN 被拒（SameAccountOnly 拒绝密码模式）、忙、公钥不一致（未发送凭据/未调用准入）、Off 策略（发现窗口超时）；
  - 缓存 9 分钟命中 / 11 分钟失效；
  - 控制信道显示控制请求/回执/失败模式/缩放说明/会话结束自动恢复。
- `P2PRemote.ProtocolIT cross-account`：27 项 PASS（不退化）。
- `ProtocolIT mock-server --direct-fail` + host/guest 双进程：**path=relay PASS**（单 socket 中继回退）。
- 双进程 LAN 直连（mock Auth，127.0.0.1/127.0.0.2:47820，双进程）：
  - 设备码+密码准入：**path=lan PASS**，被控端日志显示 `打洞注册成功 observed=127.0.0.1:47820`（与 LAN 同一 socket）；
  - 同账号 token 准入（SameAccountOnly）：**path=lan PASS**。
- 测试中发现 Linux 单机纯组播/广播发现未送达（回退 WAN），双进程 LAN 测试通过 `--lan-peer 127.0.0.1:<port>` 单播发现；跨主机广播/组播发现受限于下面的双机防火墙阻塞。

### 4.3 Windows 服务器交互桌面（Session 1 / 用户 laofei，临时计划任务执行，测后已清理）
- `P2PRemote.Client profile`：`network_profile=Public lan_default_enabled=False`（公用网络默认关，符合要求）。
- `P2PRemote.SelfTest --quick`（Windows，合并并行提交后）：全部 PASS（含 LAN 回环 UDP 47820、控制信道显示回执及并行剪贴板/文件传输/端口映射测试）。
- `P2PRemote.Client display-test`（DXGI）→ **DISPLAY_TEST PASS**：
  - 输出：Adapter[0] Intel HD Graphics 6000 / `\\.\DISPLAY4` 2560x1600；活动显示设备为 **GameViewer Virtual Display Adapter（虚拟显示，active=True）**；
  - 初始 2560x1600@144 → 临时应用 1920x1080@60（`apply ok=True`，校验一致）→ DXGI 抓屏 1920x1080（frames=5, lumaMean=33.5）；
  - 关闭显示器 `SC_MONITORPOWER` ok=True（state.monitorOff=True）；1s 后 DXGI duplication 重建 +1，继续出帧（frames=1, lumaMean=28.4，非黑屏；驱动同时把模式恢复为 2560x1600@144）；
  - 重新点亮成功；虚拟屏检查 ok=True active=True（活动虚拟输出 GameViewer `\\.\DISPLAY4`）；
  - 恢复原始模式 ok=True → 2560x1600@144 temporary=False，最终状态已恢复。
- `P2PRemote.Client display-test --gdi` → **DISPLAY_TEST PASS**：GDI 桌面抓屏 1920x1080 回退路径出帧非黑屏，关闭/点亮与恢复同样通过（可验证替代抓屏源）。
- `P2PRemote.App.exe --smoke-test` → **SMOKE PASS**（含新增 LAN 设置卡片与远控显示控制绑定，全部视图/Tab/远控窗口实例化通过）。
- 虚拟屏创建阻塞点：服务器未安装 WDK、无签名 IddCx 驱动安装条件；已安装的虚拟适配器中 GameViewer 处于活动状态可直接提供无物理显示器画面，Luminal/RustDeskIddDriver 未激活，未实现驱动专用 IOCTL 创建/激活新虚拟屏；按要求未安装驱动、未重启、未改永久显示设置与服务器服务。

### 4.4 双机同局域网验证限制
- 服务器 8.163.29.60（192.168.1.195，WLAN Public）与 32322（192.168.1.182/122，Public）同属 192.168.1.0/24，但两台机器的网络位置均为 **Public**，Windows 防火墙默认拦截入站 UDP 47820。双向临时 UDP 47820 探针（32322→服务器、服务器→32322）均未收到报文；按要求**未修改防火墙/网络位置**，因此双机 LAN 发现/直连无法实测。32322 仅通过 SSH Session 0 后台运行临时 PowerShell UDP 探针（无窗口、无输入注入、无抓屏、无显示设置改动，测试脚本已删除），未影响用户操作。已用服务器单机（127.0.0.1/127.0.0.2 同时绑定 UDP 47820）和 Linux 双进程回环完成协议/鉴权/ARQ 验证；真实跨机广播/组播发现与防火墙规则需在两台机器均设为专用网络并运行 `scripts/windows/install-lan-firewall.ps1` 后复测。

## 5. 已知问题与后续

1. **双机 LAN 未实测**：受 Public 防火墙限制（见 4.4）；单机回环与双进程已验证协议与鉴权，跨机广播/组播发现待专用网络环境复测。
2. **新虚拟屏创建/激活**：依赖 IddCx 驱动控制接口与 WDK/签名驱动安装，当前仅检测已有虚拟显示输出并如实回执阻塞点；服务器现有 GameViewer 虚拟输出可直接作为无物理显示器画面源。GDI 回退在无交互桌面会话仍不可用（属 Windows 限制）。
3. **服务器关闭显示器行为**：`SC_MONITORPOWER` 使 GameViewer 虚拟显示重新协商回原分辨率（2560x1600@144），DXGI duplication 重建 1 次但持续出帧；物理显示器 DPMS 关闭下的行为需在真物理显示器复测。
4. **缩放**：按 `design/` 基线在控制端本机缩放（原生子窗口放大 + 裁剪），不修改被控端系统 DPI；被控端控制信道 `set_scale` 明确回执未应用（避免永久/用户显示设置变化）。若产品要求修改被控端 DPI，需另行评估 Windows 未公开 DPI 接口/驱动方案。
5. **App 内置被控端 Agent**：LAN/显示控制所需被控端能力已在 `ConnectionNegotiator.AcceptAsync + LanHostListener + RemoteSessionHost + WindowsDisplayController` 实现，并通过 ProtocolIT host 模式与 display-test 验证；WPF App 目前仍主要作为控制端，常驻被控端 Agent/托盘服务待后续接入。
6. **分辨率变化后的视频流**：`RemoteSessionHost` 支持通过 EncoderFactory 按新抓屏尺寸重建编码器，控制端渲染器支持尺寸变化；MFT 解码器对运行中分辨率切换的重初始化尚未专项实测。
7. **LAN 凭据传输**：按需求在 Ed25519 公钥校验（TOFU/服务端值）通过后才发送 token/密码，但 LAN 通道当前仍为明文 UDP（ARQ 无加密层）；后续可在传输层加加密。
8. **测试数据/清理**：服务器临时目录 `C:\tmp\p2p-lanverify`、临时计划任务与上传包已清理；32322 临时探测脚本已清理；未重启、未改动任何服务端服务/frp/看门狗/防火墙与永久显示设置。
