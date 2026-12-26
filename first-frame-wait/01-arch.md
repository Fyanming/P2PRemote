# 远控窗口首帧等待画面 — 客户端架构设计（01-arch）

| 项目 | 内容 |
| --- | --- |
| 阶段 | 架构梳理（不修改代码） |
| 仓库基线 | P2PRemote `main` / `941455d`（含 Host Agent、输入注入、LAN/显示控制） |
| 范围 | 客户端 WPF + 会话状态；**不改服务端、不改 Auth/Punch/Relay/Control/Video 线协议** |
| 目标 | 首帧到达前显示完整等待画面；8s 慢网提示；15s 超时态（继续等待 / 断开重试）；首帧淡出无闪黑；失败可重试；不阻塞 UI；不影响输入/文件/剪贴板/端口映射 |
| 参考 | `design/DESIGN_SPEC.md`、`design/assets/css/tokens.css`、仓库 `PROTOCOL.md`、现有 `P2PRemote.App` / `P2PRemote.Session` 实现 |

---

## 0. 结论摘要（TL;DR）

1. **协议零变更**：等待画面所需的阶段、路径、耗时、首帧信息全部来自客户端已有事实（`ConnectionNegotiator` 的 LAN/WAN 选路过程、`hello`、`start_video`、信道 1 首帧）。**不新增服务端消息、字段、端口或控制消息类型**；不改 Auth/Punch/Relay/Control/Video 线格式。
2. **新增的只是客户端内部接口**：`ConnectionNegotiator` 增加类型化的 `ConnectionProgress` 进度回调（保留原日志与 `LastPath`）；`RemoteSessionController` 增加可选 `helloTimeout` 与 `HostHelloReceived` 事件；`RemoteVideoRenderer` 把「首帧」与「尺寸变化」拆成两个回调；新增纯状态机 `FirstFrameWaitStateMachine`。
3. **等待状态机**：`Connecting → WaitingFirstFrame → (Fading) → Streaming`；`8s` 派生 `IsSlow`，`15s` 进入 `TimedOut`（**不取消底层连接**）；`ContinueWaiting` 仅恢复 UI 等待、不重连；`断开重试` 完整清理后新开一次尝试；`取消` 中止并关闭远控窗口；失败进入 `Failed`。
4. **首帧定义**：**解码成功且 D3D11 首次 `Present` 成功**（`D3D11VideoRenderer.Render` 返回成功），不是收到首包、不是 `hello`、不是仅解码。首帧到达后 `Fading` 240ms 淡出遮罩，再进入 `Streaming`。
5. **WPF 关键约束（必须提前决策）**：远控画面是原生 Win32 子窗口（`static` + `SsBlackRect`），WPF 内容无法覆盖在其上（airspace）。因此**不能在 `VideoArea` 内直接对原生视频子窗口做 WPF 淡出**。推荐用**独立的 owned 透明 WPF 覆盖窗口**覆盖 `VideoArea`，原生视频子窗口在其下方显示，覆盖窗口 `Opacity 1→0` 淡出；不改现有 D3D11 渲染器。
6. **当前代码的三个直接冲突点**：
   - `RemoteSessionController` 硬编码 15s 等待 `hello` 超时并抛异常（`RemoteSessionController.cs:62-90`），会与「15s 超时后继续等待」冲突；WPF 路径需改为由尝试取消令牌驱动（CLI/probe 默认保持 15s）。
   - `RemoteVideoRenderer` 的 `onFirstFrame` 实际在**每次尺寸变化**时触发（`RemoteVideoRenderer.cs:67-72`），必须拆分一次性首帧与尺寸变化，否则分辨率切换会再次触发等待/淡出逻辑。
   - `RemoteViewModel` 通过日志字符串推断路径（`RemoteViewModel.cs:1527-1554`），且 `ShowWaitingVideoOverlay` 仅由 `IsConnected && !HasVideoFrame` 推导；需改为类型化进度 + 状态机快照。
7. **不伪造进度**：只展示真实阶段、真实路径、真实已等待时间与不定量旋转指示；不显示百分比/ETA。`#2ED63B` 在线绿仅用于真实在线点，不用于进度；`#3A7BFC` 用于当前阶段/焦点/旋转；`#242424` 用于主按钮。

---

## 1. 范围与非目标

### 1.1 范围内

- 客户端 WPF 远控窗口（`P2PRemote.App`）的等待画面、淡出切换、超时态、失败态与重试。
- 客户端会话状态（`P2PRemote.Session`）的进度事件、首帧等待状态机、`hello` 等待策略。
- 客户端视频渲染回调拆分（`RemoteVideoRenderer`），确保「首帧」语义准确。
- 与现有输入（信道 2）、剪贴板（信道 3）、文件传输（信道 5）、端口映射（信道 7）的隔离与回归约束。

### 1.2 非目标（本环节不扩大范围）

- 不修改服务端（Auth / Punch / Relay）、不修改 `server/` 下任何代码与部署。
- 不修改 Auth HTTP API、Punch UDP 消息、Relay `0x01/0x02/0x03`、Control JSON 消息字段、Video 帧格式。
- 不优化中继大帧吞吐、不改 ARQ 拥塞/重传策略、不实现 4K60 调优。
- 不新增「百分比进度」「预计剩余时间」或伪造阶段完成度。
- 不实现壁纸服务端上传/拉取（本功能只复用已有 `DeviceModel.WallpaperUri` / 缓存图 / 品牌渐变兜底）。
- 不改变远程命令行、虚拟屏、关闭显示器、分辨率/缩放等已有功能的语义。
- 不修改 Host Agent 的采集/编码逻辑；Host 的 `start_video` 15s 超时保持不变（见风险）。

---

## 2. 现状与差距（基于 main `941455d`）

### 2.1 现有连接/首帧时序

```text
用户进入 RemoteWindow
  └─ RemoteWindow.OnLoaded
       ├─ 创建原生视频子窗口 _videoHwnd（隐藏；WS_CHILD | SS_BLACKRECT）
       ├─ 设置 VM.VideoHwnd
       └─ VM.StartAsync()
            └─ StartCoreAsync
                 ├─ ResetTransientState(); IsConnecting = true
                 ├─ ConnectionNegotiator.ConnectAsync(...)   [仅日志回调，阻塞到 ARQ 建立]
                 │    ├─ LAN 发现/建链（800ms/1200ms）→ 成功 path=lan
                 │    ├─ 否则 Punch：register → authorize(跨账号) → connect → probe(3s)
                 │    ├─ 直连 ARQ（3s）→ 成功 path=direct
                 │    └─ 否则 Relay：WaitReady(10s) → ARQ → path=relay
                 ├─ IsConnecting = false; IsConnected = true
                 ├─ 启动剪贴板(3)/文件(5)/端口映射(7)、输入控制器(2)
                 ├─ 创建 MftH264Decoder、RemoteVideoRenderer、RemoteSessionController
                 └─ Task.Run(RemoteSessionController.RunAsync)
                      ├─ 发送 start_video
                      ├─ 等 hello（硬编码 15s CancelAfter；超时抛 TimeoutException）
                      └─ 循环：信道 1 收帧 → 解码 → renderer.Render
                           └─ RemoteVideoRenderer 首次 Render 成功
                                └─ onFirstFrame → VM.OnFirstVideoFrame
                                     ├─ HasVideoFrame = true
                                     ├─ ShowVideoSurface = true → ShowWindow(_videoHwnd)
                                     └─ 等待遮罩消失（当前为瞬时切换，无淡出）
```

关键事实：

- 当前等待画面是 `RemoteWindow.xaml:291-310` 的两个静态遮罩（`ShowConnectingOverlay` / `ShowWaitingVideoOverlay`），只有「正在建立 P2P 直连…」「已建立连接，等待视频流…」等固定文案，**没有设备码、已等待时间、阶段、路径、慢网提示、超时操作、取消按钮、淡出**。
- 连接阶段只在 `ConnectionNegotiator` 内部通过 `_log` 字符串输出，`LastPath` 只在最终成功时赋值（`ConnectionNegotiator.cs:79-80, 144-149, 551-553, 593`）。
- `RemoteViewModel.HandleLog` 通过匹配中文日志更新 `ConnectionTypeText`（`RemoteViewModel.cs:1527-1554`），不是可靠的状态源。
- `RemoteSessionController` 在 `start_video` 后硬编码 15s 等 `hello`（`RemoteSessionController.cs:62-90`），超时抛 `TimeoutException`，最终走 `OnSessionEnded` → `IsFailed`；这与新需求「15s 进入超时态，可继续等待」直接冲突。
- `RemoteVideoRenderer` 的 `_onFirstFrame` 在 `frame.Width/Height` 变化时触发（`RemoteVideoRenderer.cs:67-72`），并非一次性首帧。
- `RemoteWindow.xaml.cs` 用 `ShowVideoSurface` 控制 `ShowWindow(_videoHwnd)`（`RemoteWindow.xaml.cs:211-227`）；子窗口是原生 HWND，覆盖在 WPF `VideoArea` 之上。

### 2.2 差距清单

| 需求 | 现状 | 架构动作 |
| --- | --- | --- |
| 完整等待画面（设备名/码、阶段、耗时、路径、取消） | 只有两行静态文案；无路径/耗时/取消 | 新覆盖层 + 状态机快照绑定 |
| 连接阶段（打洞/直连/中继/等待首帧） | 无类型化阶段；仅日志 | `ConnectionProgress` + 映射表 |
| 当前路径（LAN Direct / WAN Direct / Relay） | 成功后才有 `LastPath`，UI 靠日志推断 | 类型化 `ConnectionPath` + 候选/确认分离 |
| 8s 慢网提示 | 无 | 状态机 `IsSlow` 派生 + 琥珀提示 |
| 15s 超时态 + 继续等待/断开重试 | 无；`hello` 15s 直接失败 | `TimedOut` 状态 + 继续等待/完整重试 |
| 首帧淡出、不闪黑 | 瞬时显示子窗口，无淡出；存在 airspace 限制 | 独立覆盖窗口 + 首帧前预显示子窗口 + 240ms 淡出 |
| 超时/失败明确错误态可重试 | 失败态已有；超时无 | 复用失败态样式 + 新增超时态 |
| 不阻塞 UI | 连接/渲染已异步；`RetryAsync` 清理有等待 | 保持异步；状态机/计时器轻量；清理串行化 |
| 不伪造百分比 | 无进度条 | 明确禁止百分比/ETA；仅不定量旋转 + 真实数据 |
| 视觉按设计规范 | 现有遮罩未使用完整规范 | 复用 Tokens/按钮模板/壁纸遮罩 |
| 不影响输入/文件/剪贴板/端口映射 | 已有模块 | 等待层只读观察；输入首帧门控；功能模块生命周期不变 |

---

## 3. 总体架构与模块位置

### 3.1 分层与数据流

```text
┌──────────────────────────────────────────────────────────────────────┐
│ WPF 表现层（P2PRemote.App）                                           │
│  RemoteWindow.xaml / .xaml.cs                                        │
│    ├─ 原生视频子窗口 _videoHwnd（D3D11 SwapChain 呈现）               │
│    ├─ 现有失败/渲染错误遮罩（保留）                                    │
│    └─ FirstFrameWaitOverlayWindow（owned 透明覆盖窗口，覆盖 VideoArea）│
│         └─ FirstFrameWaitView（绑定 RemoteViewModel.Wait 快照/命令）   │
│  RemoteVideoRenderer（首帧一次性回调 + 尺寸变化回调 + 错误回调）        │
├──────────────────────────────────────────────────────────────────────┤
│ 应用编排层（P2PRemote.App/ViewModels）                                 │
│  RemoteViewModel                                                     │
│    ├─ 持有当前 FirstFrameWaitStateMachine（每次尝试一个实例）           │
│    ├─ 驱动 DispatcherTimer（200ms）→ machine.Tick(now)               │
│    ├─ 订阅 ConnectionProgress / HostHelloReceived / FirstFrame       │
│    ├─ 编排 Start / ContinueWaiting / Retry / Cancel / Cleanup        │
│    └─ 尝试代次（AttemptId）+ 单飞门控，过滤旧回调                        │
├──────────────────────────────────────────────────────────────────────┤
│ 会话层（P2PRemote.Session，无 WPF 依赖）                               │
│  ConnectionNegotiator（新增类型化进度回调，保留日志/LastPath）          │
│  RemoteSessionController（可选 helloTimeout + HostHelloReceived 事件） │
│  FirstFrameWaitStateMachine（纯状态机，可注入时钟，可跨平台单测）        │
│  ConnectionProgress / ConnectionStage / ConnectionPath（新模型）       │
├──────────────────────────────────────────────────────────────────────┤
│ 传输/视频/媒体层（不变）                                               │
│  ArqConnection / VideoFrameChannel / ControlChannel / MFT / D3D11     │
└──────────────────────────────────────────────────────────────────────┘
```

**归属原则**：

- **事实产生在 Session**：阶段/路径/连接结果/`hello`/首帧由 `ConnectionNegotiator`、`RemoteSessionController`、`RemoteVideoRenderer` 产生；等待层不猜测、不伪造。
- **策略在纯状态机**：8s/15s 阈值、超时确认、继续等待、状态迁移集中在 `FirstFrameWaitStateMachine`，不依赖 WPF，可用假时钟单测。
- **UI 与窗口生命周期在 App**：计时器、绑定、覆盖窗口、淡出动画、焦点、原生子窗口显隐只在 `RemoteViewModel` / `RemoteWindow`。
- **协议层零改动**：以上全部是客户端进程内接口；不进入线协议。

### 3.2 涉及模块与职责

| 模块/文件 | 变更类型 | 职责 |
| --- | --- | --- |
| `src/P2PRemote.Session/ConnectionProgress.cs`（建议新增） | 新增 | `ConnectionStage`、`ConnectionPath`、`ConnectionProgress` 记录（含顺序号/候选路径/确认路径/详情） |
| `src/P2PRemote.Session/ConnectionNegotiator.cs` | 内部增强 | 在 LAN 发现/建链、授权取票、Punch 登记/请求/探测、直连 ARQ、中继等待/ARQ 等节点发出进度；保留 `_log` 与 `LastPath`，新增 `LastPathKind` |
| `src/P2PRemote.Session/RemoteSessionController.cs` | 内部增强 | `hello` 等待超时改为可选参数（默认 15s 兼容 CLI/probe；WPF 传无限/由取消令牌控制）；新增 `HostHelloReceived` 事件；不改消息 |
| `src/P2PRemote.Session/FirstFrameWaitStateMachine.cs`（建议新增） | 新增 | 等待状态机、阈值、快照；无 I/O、无定时器、无线程 |
| `src/P2PRemote.App/Services/RemoteVideoRenderer.cs` | 内部改造 | 拆出一次性 `onFirstFramePresented` 与 `onFrameSizeChanged`；仅在 `_inner.Render` 成功后触发首帧 |
| `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` | 主要接入 | 持有状态机与计时器；接进度/hello/首帧；实现继续等待/重试/取消；尝试代次与清理串行化；类型化路径 |
| `src/P2PRemote.App/ViewModels/FirstFrameWaitViewModel.cs`（可选，薄适配） | 新增/可选 | 将状态机快照映射为可绑定属性（`StageText`、`PathText`、`ElapsedText`、`IsSlow`、`IsTimedOut` 等）与命令；不含业务规则 |
| `src/P2PRemote.App/Views/FirstFrameWaitOverlayWindow.xaml(.cs)`（建议新增） | 新增 | owned、透明、无任务栏、覆盖 `VideoArea` 的覆盖窗口；承载等待画面、淡出、位置跟踪 |
| `src/P2PRemote.App/Views/RemoteWindow.xaml(.cs)` | 接入 | 移除/替换旧静态等待遮罩；管理覆盖窗口与原生子窗口显隐顺序；首帧淡出；焦点；生命周期 |
| `src/P2PRemote.App/Resources/Tokens.xaml` / `Controls.xaml` | 复用为主 | 复用颜色/圆角/阴影/按钮模板；不新增或尽量少新增 Token；补齐新覆盖层焦点环 |
| `tests/P2PRemote.SelfTest` | 测试补充（后续） | 状态机假时钟单测：8s/15s、继续等待、重试重置、失败/首帧竞态 |
| `tests/P2PRemote.ProtocolIT` / 服务端 | 不变 | 无协议变更，无需新增服务端用例；回归既有协议测试即可 |

### 3.3 建议接口（客户端内部，非线协议）

#### 3.3.1 连接进度（Session）

```csharp
public enum ConnectionStage
{
    Preparing,          // 本地准备/凭证校验；UI 占位“连接中”，不属于四个主阶段
    Punching,           // WAN 打洞：登记、授权取票、请求、探测
    Direct,             // LAN 发现/建链 或 WAN 直连 ARQ 握手
    Relay,              // 中继会话就绪 + 中继 ARQ 握手
    WaitingFirstFrame   // ARQ 已建立，等待 start_video/hello/首帧
}

public enum ConnectionPath
{
    Unknown,
    LanDirect,          // UI: "LAN Direct"
    WanDirect,          // UI: "WAN Direct"
    Relay               // UI: "Relay"
}

public sealed record ConnectionProgress(
    long Sequence,                 // 单调递增，防异步投递乱序
    ConnectionStage Stage,
    ConnectionPath CandidatePath,  // 正在尝试的路径；未知为 Unknown
    ConnectionPath? ConfirmedPath, // 仅在 ARQ 建立后非空
    string Detail);                // 用户可读的短说明（不暴露 IP/凭证/票据）
```

- `ConnectionNegotiator` 构造增加可选回调（或新重载）：`Action<ConnectionProgress>? onProgress = null`，保持现有所有构造调用兼容。
- 回调在协商线程**同步**触发；实现方必须快速返回、不得抛异常、不得阻塞；状态机/VM 负责切回 UI 线程。
- 回调异常在 `ConnectionNegotiator` 内部吞掉（仅日志），**不能影响建连**。
- 保留 `LastPath` 字符串（`lan/direct/relay`）与现有日志；新增 `LastPathKind`（`ConnectionPath`）供 UI 使用。兼容性：现有测试与 CLI 读取 `LastPath` 不受影响。
- `ConnectionProgress` 不包含 `deviceSecret`、ticket、密码、IP 等敏感信息；仅本地展示。

#### 3.3.2 首帧等待状态机（Session）

```csharp
public enum FirstFrameWaitState
{
    Idle,
    Connecting,        // 已开始尝试，ARQ 尚未建立
    WaitingFirstFrame, // ARQ 已建立，等待首帧
    TimedOut,          // 已等待 ≥15s，超时面板显示中；底层继续
    Fading,            // 首帧已 Present，覆盖层淡出中
    Streaming,         // 淡出完成，正常远控
    Failed,            // 连接/授权/渲染/会话在首帧前失败
    Cancelled          // 用户取消/窗口关闭
}

public sealed record FirstFrameWaitOptions(
    TimeSpan SlowThreshold,      // 默认 8s
    TimeSpan TimeoutThreshold);  // 默认 15s

public sealed record FirstFrameWaitSnapshot(
    FirstFrameWaitState State,
    ConnectionStage Stage,
    ConnectionPath CandidatePath,
    ConnectionPath? ConfirmedPath,
    string Detail,
    TimeSpan Elapsed,
    bool IsSlow,
    bool TimeoutAcknowledged,
    string? ErrorTitle,
    string? ErrorMessage,
    string? ErrorHint);
```

建议状态机方法（每次尝试一个实例，`RemoteViewModel` 重试时替换）：

```csharp
void Start(TimeSpan now);
void ReportProgress(ConnectionProgress progress);          // 仅 Connecting/TimedOut 期间接受
void TransportConnected(ConnectionPath path, bool sameAccount, string? authMode, TimeSpan now);
void HostHelloReceived(int? width, int? height, int? fps, string? encoder, bool? hardware, string? reason);
void Tick(TimeSpan now);                                   // 更新耗时、IsSlow、TimedOut
void FirstFramePresented(TimeSpan now);                    // → Fading
void FadeCompleted();                                      // → Streaming
void ContinueWaiting();                                    // TimedOut → Connecting/WaitingFirstFrame
void Fail(string title, string message, string hint);      // → Failed
void Cancel();                                             // → Cancelled
FirstFrameWaitSnapshot Snapshot { get; }
```

- 状态机不持有 `DispatcherTimer`；`now` 由调用方传入（生产用 `Stopwatch` 单调时钟，测试用假时钟）。
- 状态机不直接调用清理/网络/渲染；这些由 `RemoteViewModel` 根据命令编排。
- 每次尝试一个实例，天然隔离旧尝试；`RemoteViewModel` 另外保存 `AttemptId` 用于异步回调过滤。

#### 3.3.3 会话控制器接口调整

```csharp
// 兼容旧调用：默认仍为 15s；WPF 显式传 Timeout.InfiniteTimeSpan
public RemoteSessionController(
    ArqConnection connection,
    IVideoDecoder decoder,
    IVideoRenderer renderer,
    Action<string>? log = null,
    TimeSpan? helloTimeout = null);

public event Action<ControlMessage>? HostHelloReceived; // 收到 hello 时触发（控制器线程）
```

- `helloTimeout == null`：保持当前 15s 行为（CLI `RemoteSessionProbe`、SelfTest 不变）。
- `helloTimeout == Timeout.InfiniteTimeSpan`（或显式关闭）：只受 `runCts`（取消/连接关闭/`error` 消息）控制；WPF 使用此模式，由等待状态机负责 15s UX 超时。
- `ControlMessageTypes.Error` 仍立即抛出 → `Failed`；`ConnectionClosedException` 仍结束会话 → `Failed`（若首帧前）。
- 不新增控制消息；`hello` 字段全部可选兼容。

#### 3.3.4 渲染器回调调整

```csharp
public RemoteVideoRenderer(
    Func<IntPtr> hwndProvider,
    Action<int, int> onFirstFramePresented, // 仅首次成功 Present 后触发一次
    Action<int, int> onFrameSizeChanged,    // 首帧及后续分辨率变化都触发
    Action<string> onError);
```

- `Render(frame)`：`_inner.Render(frame)` 成功后，`Interlocked` 置位首帧标记并触发 `onFirstFramePresented`；尺寸变化时触发 `onFrameSizeChanged`（首帧两者都会触发；VM 幂等处理）。
- 失败时走 `onError`，不触发首帧。
- 保留 `FramesRendered` / `CurrentFps` / `Dispose` 语义。

---

## 4. 协议位置与兼容性

### 4.1 结论

**本功能不新增、不修改任何服务端协议或客户端线协议。**

- Auth HTTP JSON、Punch UDP 3478、Relay UDP 63187、Control JSON（mux 信道 0）、Video 帧（mux 信道 1）的字段、消息类型、时序、端口全部不变。
- 等待画面的阶段/路径是客户端对自身选路过程的观察；耗时/慢网/超时是本地 UI 状态；首帧是本地解码+呈现结果。**这些都不需要被控端或服务端知晓**。
- 因此无需协议版本升级、无需服务端灰度、无需兼容性开关；新客户端可直连现有三台服务器与现有 Host。

### 4.2 与现有协议的触点

| 协议/环节 | 现有实现 | 本功能如何使用 | 是否改动 |
| --- | --- | --- | --- |
| Auth `POST /api/device/authorize` | `ConnectionNegotiator.RequestPunchWithAuthorizationAsync`（跨账号取票，`ConnectionNegotiator.cs:189-271`） | 阶段=打洞，详情「正在获取连接授权…」；失败仍走现有 `ConnectionAuthorizationException` 映射 | 否 |
| Punch UDP 3478：`register` / `connect` / `punch` / `incoming` | `PunchClient` / `ConnectionNegotiator.ConnectAsync`（`:165-178`） | 阶段=打洞；登记/请求/探测分别更新详情；8s 请求超时、3s 探测超时保持 | 否 |
| Relay UDP 63187：`0x01/0x02/0x03` | `RelayDatagramLink` / `EstablishAsync`（`:579-601`） | 回退中继时阶段=中继，路径候选 `Relay`；`WaitReadyAsync(10s)` 保持 | 否 |
| ARQ 握手 | `ArqConnection.ConnectAsync/AcceptAsync` | 成功即 `TransportConnected`，确认路径并进入等待首帧 | 否 |
| Control 信道 0：`start_video` | `RemoteSessionController.RunAsync` 开头发送（`:60`） | 发送后阶段进入等待首帧，详情「等待被控端响应…」 | 否 |
| Control 信道 0：`hello` | `RemoteSessionHost` 发送（`RemoteSessionHost.cs:81-107`），控制器等待（`:62-90`） | 收到后更新详情（编码器/分辨率可选展示）；WPF 将 15s 硬超时改为状态机 UX 超时 | 否（仅客户端等待策略） |
| Control 信道 0：`error` / `bye` | 现有 | `error`/断连 → 首帧前失败态；不新增消息 | 否 |
| Control 信道 0：`request_keyframe` | 解码失败时控制器限流请求（`:348-366`） | 首帧前解码失败仍请求关键帧；等待画面不干预、不显示伪造进度 | 否 |
| Video 信道 1：帧消息 | `VideoFrameChannel` / `VideoFrameProtocol` | 本地解码 + D3D11 Present 成功才算首帧 | 否 |

### 4.3 兼容性矩阵

| 组合 | 影响 | 说明 |
| --- | --- | --- |
| 新客户端 ↔ 现有服务端（Auth/Punch/Relay） | 无影响 | 不发送任何新字段/消息；仅本地多调用几次进度回调 |
| 新客户端 ↔ 现有 Host | 无影响 | 仍用 `start_video`/`hello`/视频帧；`hello` 字段可选；无新字段要求 |
| 旧客户端 ↔ 新 Host | 无影响 | Host 不变 |
| 新客户端 ↔ 旧 Host（`hello` 字段缺失/编码器未知） | 降级展示 | 详情退化为「已收到被控端信息，等待视频首帧…」；不影响超时/重试 |
| CLI `RemoteSessionProbe` / SelfTest | 不变 | `RemoteSessionController` 默认 `helloTimeout` 仍 15s；`RemoteSessionProbe` 自身 15s 等待逻辑不变 |
| 现有 `LastPath` 调用方 | 不变 | 保留字符串值 `lan/direct/relay`；新增 `LastPathKind` 仅增不改 |
| 控制信道 `ProtocolVersion` | 不变 | 仍为 1；无字段变更 |

### 4.4 为什么不需要新增协议消息

- 阶段/路径由控制端自己经历：LAN 发现、Punch、直连、Relay、ARQ 握手均发生在控制端本地，服务端无需回报。
- 首帧是否到达由控制端解码/呈现决定；被控端无法更早知道「控制端已看到画面」，也不需要。
- 耗时/慢网/超时是纯 UI 策略；若让被控端参与，反而引入时钟同步、隐私、协议兼容成本，且不能改变大帧传输本身。
- 后续若要做「服务端队列深度/首帧 ETA」才需要协议扩展，**不在本功能范围**。

---

## 5. 等待状态机

### 5.1 状态定义

| 状态 | 含义 | 覆盖层 | 底层连接/视频管线 | 计时器 |
| --- | --- | --- | --- | --- |
| `Idle` | 未开始尝试 | 隐藏 | 无 | 停止 |
| `Connecting` | 已发起连接，ARQ 尚未建立 | 显示（连接阶段/路径/耗时/取消） | 协商中 | 运行 |
| `WaitingFirstFrame` | ARQ 已建立，首帧未呈现 | 显示（等待首帧/路径/耗时/取消） | 控制/视频/功能模块运行中 | 运行 |
| `TimedOut` | 已等待 ≥15s，超时面板显示；未确认 | 显示超时面板（继续等待/断开重试） | **继续运行，不取消** | 运行（继续计时） |
| `Fading` | 首帧已 Present，覆盖层 240ms 淡出 | 淡出中（不可交互） | 视频继续渲染 | 停止 |
| `Streaming` | 淡出完成，正常远控 | 隐藏 | 正常运行 | 停止 |
| `Failed` | 首帧前连接/授权/会话/渲染失败 | 隐藏等待层，显示错误态 | 取消/清理中或已清理 | 停止 |
| `Cancelled` | 用户取消/窗口关闭 | 隐藏/关闭 | 取消/清理中 | 停止 |

> `Fading` 是成功路径的过渡态：首帧已到，但覆盖层尚未完全消失；此时输入不启用、命令不可用（窗口关闭除外），淡出完成才进入 `Streaming`。

### 5.2 事件

| 事件 | 来源 | 说明 |
| --- | --- | --- |
| `StartAttempt` | 窗口 Loaded / 重试 | 新尝试，重置时钟/阶段/路径/慢网/超时确认 |
| `ConnectionProgress` | `ConnectionNegotiator` | 阶段/候选路径/详情；带 `Sequence` |
| `TransportConnected` | `ConnectionNegotiator` 返回后 | 确认路径，阶段→等待首帧 |
| `HostHelloReceived` | `RemoteSessionController` | 更新详情/编码器信息；不改变连接状态 |
| `FirstFramePresented` | `RemoteVideoRenderer` | 首帧已成功 Present；→ `Fading` |
| `FadeCompleted` | WPF 动画完成 | → `Streaming` |
| `Tick(now)` | UI 计时器（200ms） | 更新耗时；检查 8s/15s |
| `ContinueWaiting` | 用户 | 仅 `TimedOut` 有效 |
| `Retry` | 用户（超时/失败） | VM 清理旧尝试并启动新尝试；状态机以新实例 `Start` |
| `Cancel` / `WindowClosed` | 用户/窗口 | → `Cancelled`，清理 |
| `Failure` | 协商/会话/渲染/授权 | → `Failed`；错误文案复用现有分类 |
| `RenderError` | `RemoteVideoRenderer` | 首帧前 → `Failed`（渲染错误）；首帧后走现有错误处理 |

### 5.3 迁移表

| 当前状态 | 事件 | 下一状态 | 动作/副作用 |
| --- | --- | --- | --- |
| `Idle` | `StartAttempt(t0)` | `Connecting` | 记录 `t0`；清空路径/慢网/超时确认；阶段 `Preparing`；启动 200ms 计时器 |
| `Connecting` | `ConnectionProgress` | `Connecting` | 更新阶段/候选路径/详情；`Elapsed` 不重置；忽略过期 `Sequence` |
| `Connecting` | `TransportConnected(path)` | `WaitingFirstFrame` | 确认路径；阶段 `WaitingFirstFrame`；详情「连接已建立，等待被控端响应…」 |
| `Connecting` | `Tick(now)`，`Elapsed ≥ 8s` | `Connecting` | `IsSlow = true`（锁存） |
| `Connecting` | `Tick(now)`，`Elapsed ≥ 15s` 且未确认 | `TimedOut` | 记录进入超时；**不取消任何任务** |
| `WaitingFirstFrame` | `HostHelloReceived` | `WaitingFirstFrame` | 详情「已收到被控端信息，等待视频首帧…」；可记录编码器/分辨率 |
| `WaitingFirstFrame` | `ConnectionProgress`（迟到的连接阶段事件） | `WaitingFirstFrame` | **忽略阶段回退**（只接受 `Sequence` 更新且不改变已确认路径） |
| `WaitingFirstFrame` | `Tick(now)`，`Elapsed ≥ 8s` | `WaitingFirstFrame` | `IsSlow = true` |
| `WaitingFirstFrame` | `Tick(now)`，`Elapsed ≥ 15s` 且未确认 | `TimedOut` | 不取消任务；超时面板显示 |
| `TimedOut` | `ConnectionProgress` / `HostHelloReceived` | `TimedOut` | 更新底层阶段/路径/详情，但保持超时面板 |
| `TimedOut` | `Tick(now)` | `TimedOut` | 继续累计耗时；不再重复触发超时 |
| `TimedOut` | `ContinueWaiting` | `WaitingFirstFrame`（已连接）或 `Connecting`（未连接） | `TimeoutAcknowledged = true`；不清理、不重连；慢网提示保留；本尝试不再自动超时 |
| `Connecting` / `WaitingFirstFrame` / `TimedOut` | `FirstFramePresented(now)` | `Fading` | 记录首帧耗时；停止阈值检查；通知窗口显示视频子窗口并开始 240ms 淡出；不取消底层 |
| `Fading` | `FadeCompleted` | `Streaming` | 关闭覆盖窗口；启用输入门控/聚焦视频子窗口；启动工具栏自动隐藏计时（按现有 2.2s 规则） |
| `Fading` | 重复 `FirstFramePresented` | `Fading` | 忽略 |
| `Connecting` / `WaitingFirstFrame` / `TimedOut` / `Fading` | `Failure` / `RenderError` | `Failed` | 停止计时；取消/清理；显示错误态；释放输入 |
| `Connecting` / `WaitingFirstFrame` / `TimedOut` / `Fading` | `Cancel` / `WindowClosed` | `Cancelled` | 停止计时；取消 CTS；释放输入；关闭覆盖层/窗口；清理 |
| `Failed` / `TimedOut` | `Retry`（VM 新尝试） | `Connecting`（新实例/新 `t0`） | 旧实例终止；清理旧任务/连接后重新协商；重置路径/慢网/超时/耗时 |
| `Failed` | `Cancel` / `WindowClosed` | `Cancelled` | 关闭/清理 |
| `Streaming` | 后续错误 | 不经过等待状态机 | 走现有会话结束/渲染错误处理；不再显示首帧等待层 |

**非单调说明**：连接阶段允许回退（LAN 直连失败 → WAN 打洞；WAN 直连失败 → 中继）。状态机不得假设阶段单调，也不得在 `WaitingFirstFrame` 接受连接阶段回退覆盖已确认路径。

### 5.4 连接阶段与路径呈现映射

UI 主阶段标签严格使用四个：**打洞 / 直连 / 中继 / 等待首帧**。`Preparing` 只作为开始瞬间的占位，显示为「连接中」+ 详情「正在准备连接…」，不新增第五个主阶段。

| 内部进度点 | 状态机状态 | UI 阶段标签 | 路径展示 | 详情示例 |
| --- | --- | --- | --- | --- |
| `StartAttempt` / 本地凭证准备 | `Connecting` | 连接中（占位） | 链路选择中 | 正在准备连接… |
| LAN 发现（800ms 窗口） | `Connecting` | 直连 | `LAN Direct · 连接中` | 正在发现局域网设备… |
| LAN ARQ 握手（1200ms 超时） | `Connecting` | 直连 | `LAN Direct · 连接中` | 正在建立局域网直连… |
| LAN 成功 → `TransportConnected(LanDirect)` | `WaitingFirstFrame` | 等待首帧 | `LAN Direct` | 连接已建立，等待被控端响应… |
| LAN 未发现/超时 → 回退 WAN | `Connecting` | 打洞 | 链路选择中 | 局域网未发现目标，切换 WAN 打洞… |
| Punch 登记（register） | `Connecting` | 打洞 | 链路选择中 | 正在向打洞服务器登记… |
| 跨账号授权取票（`/api/device/authorize`） | `Connecting` | 打洞 | 链路选择中 | 正在获取连接授权… |
| Punch 请求（connect/punch，8s 超时） | `Connecting` | 打洞 | 链路选择中 | 正在请求打洞信息… |
| Punch 探测（probe，3s 超时） | `Connecting` | 打洞 | 链路选择中 | 正在打洞探测… |
| 直连 ARQ 握手（3s 超时） | `Connecting` | 直连 | `WAN Direct · 连接中` | 正在建立直连… |
| 直连失败 → 回退中继 | `Connecting` | 中继 | `Relay · 连接中` | 直连不可用，切换中继… |
| Relay 就绪（`WaitReadyAsync` 10s）+ 中继 ARQ | `Connecting` | 中继 | `Relay · 连接中` | 正在建立中继会话… |
| Relay 成功 → `TransportConnected(Relay)` | `WaitingFirstFrame` | 等待首帧 | `Relay` | 连接已建立，等待被控端响应… |
| `start_video` 已发，等 `hello` | `WaitingFirstFrame` | 等待首帧 | 已确认路径 | 连接已建立，等待被控端响应… |
| 收到 `hello`，等首帧 | `WaitingFirstFrame` | 等待首帧 | 已确认路径 | 已收到被控端信息，等待视频首帧… |
| 首帧 Present | `Fading` → `Streaming` | 覆盖层淡出 | 已确认路径 | —（240ms 淡出） |
| 15s 无首帧 | `TimedOut` | 保持当前阶段（连接中/等待首帧） | 保持当前路径展示 | 超时面板显示；底层阶段仍可更新 |
| 首帧前失败 | `Failed` | — | — | 复用现有错误标题/说明/提示 |

**路径展示规则**：

- 选路优先级沿用现有 `ConnectionNegotiator`：`LAN Direct > WAN Direct > Relay`；LAN 被拒/忙/公钥不一致不回退（直接失败），LAN 未发现/建链超时才回退 WAN；WAN 直连探测/ARQ 失败回退 Relay。
- 已确认（ARQ 建立后）：严格显示 `LAN Direct` / `WAN Direct` / `Relay`。
- 尝试中（ARQ 未建立）：显示候选路径 + ` · 连接中`（如 `LAN Direct · 连接中`、`WAN Direct · 连接中`、`Relay · 连接中`），避免把「尝试」伪装成「已连上」。
- 尚在选择（Punch 阶段）：显示「链路选择中」；不猜路径、不提前写 `WAN Direct` 或 `Relay`。
- 顶层工具栏的 `ConnectionTypeText` 也改为从同一 `ConnectionPath` 映射，避免与等待层不一致；日志仍保留用于诊断。
- 不展示 IP、端口、session id、ticket、设备 secret。

### 5.5 8s 慢网提示与 15s 超时契约

#### 计时起点（本设计采用）

- **每次尝试一个单调时钟**，`t0 = StartAttempt` 时刻（用户进入远控窗口/发起连接，等待画面首次出现）。
- `Elapsed = now - t0`；**不因阶段切换、路径回退、`hello` 到达、继续等待而重置**；仅在 `Retry` 新尝试或重新打开窗口时重置。
- 使用 `Stopwatch.GetTimestamp()`/`Stopwatch.GetElapsedTime()`（单调时钟），不使用 `DateTime.Now`；UI 每 200ms `Tick`，阈值判断按真实耗时，不按 tick 次数；最小化/卡顿后恢复时直接进入正确状态。

#### 8s 慢网提示

- 条件：`Elapsed ≥ 8s` 且首帧尚未 Present 且状态 ∈ `{Connecting, WaitingFirstFrame, TimedOut}`；进入后锁存（同一尝试不闪烁）。
- 展示：琥珀色提示条（`Brush.Warn` / `Brush.WarnSoft`），文案随阶段：
  - 连接阶段：`网络较慢，仍在建立连接…`（副文：`可继续等待，或取消后重试`）
  - 等待首帧：`网络较慢，仍在等待首帧…`（副文：`中继/大帧传输可能需要更久`）
  - 超时确认后继续等待：保留慢网提示，文案 `仍在等待首帧，网络较慢…`
- 不阻塞取消/继续等待/断开重试；不改变底层行为；不显示百分比/ETA。
- 进入 `TimedOut` 时，超时面板为主；慢网提示可作为次要说明保留或合并进超时说明（视觉上不叠加两层大卡片）。

#### 15s 超时

- 条件：`Elapsed ≥ 15s`，首帧尚未 Present，状态 ∈ `{Connecting, WaitingFirstFrame}`，且 `TimeoutAcknowledged == false` → 进入 `TimedOut`。
- **超时不等于失败、不取消连接**：不取消 CTS、不 dispose 连接/解码器/渲染器、不发协议消息、不释放功能模块；底层 LAN/Punch/Relay/ARQ/hello/首帧继续推进。
- 超时面板：标题「等待首帧超时」；说明「已等待 15 秒仍未收到视频画面，网络可能较慢或当前路径拥塞。」；保留设备名/设备码、当前阶段/路径、已等待时间（继续计时）；按钮：
  - **继续等待**（主按钮，`BtnInk`）：`ContinueWaiting`。
  - **断开重试**（次按钮，`BtnSecondary`）：完整清理 + 新尝试。
  - 取消仍可通过顶栏关闭/等待层取消语义完成；超时面板本身只放这两个主操作，避免三个同级按钮。
- 超时期间若底层阶段/路径更新：只更新展示，不离开 `TimedOut`。
- 超时期间若首帧到达：`FirstFramePresented` 优先 → `Fading` → `Streaming`，超时面板随覆盖层淡出；无需用户点击。
- 超时期间若连接/渲染失败：`Failure` 优先 → `Failed`，显示错误态与重试。
- 每次尝试只自动进入一次 `TimedOut`；点击「继续等待」后 `TimeoutAcknowledged = true`，本尝试不再自动弹超时（慢网提示保留），直到首帧/失败/取消/重试。
- 与 `ConnectionNegotiator` 内部超时的区别：Punch 8s、probe 3s、直连 ARQ 3s、Relay 10s、LAN 800ms/1200ms 是**建连子步骤超时**，失败会抛错或回退；它们是连接逻辑，不是 15s UX 超时。`RemoteSessionController` 的 15s `hello` 超时是客户端硬失败，需按 §3.3.3 改造，不能与「继续等待」冲突。

### 5.6 状态机不变量与竞态规则

1. **单一事实来源**：覆盖层可见性由状态机快照决定，不再用 `ShowWaitingVideoOverlay => IsConnected && !HasVideoFrame` 之类的组合推导；`IsConnecting`/`IsConnected`/`HasVideoFrame` 保留给工具栏/输入等既有逻辑。
2. **首帧只发生一次**：每个尝试只接受一次 `FirstFramePresented`；重复/迟到事件忽略。分辨率变化不再触发首帧逻辑。
3. **旧尝试事件隔离**：`RemoteViewModel` 为每次尝试分配递增 `AttemptId`；所有异步回调（进度、hello、首帧、错误、计时器）先检查 `!disposed && attemptId == _attemptId`，再切 UI 线程应用。重试/取消后旧回调不得改变新状态。
4. **UI 线程串行**：状态机只在 UI 线程被调用（或由 UI 线程排队的回调调用）；后台线程通过 `Dispatcher.BeginInvoke` 投递，不用同步 `Invoke`（避免清理/连接线程死锁）。
5. **进度顺序**：`ConnectionProgress.Sequence` 单调递增；状态机记录最后应用序号；`WaitingFirstFrame` 之后忽略连接阶段回退。即使 `Progress<T>` 异步投递乱序，也不会把已确认路径改回「连接中」。
6. **事件优先级**：`Failure` > `FirstFramePresented` > `Timeout`（同一 UI 帧内先到先处理；若已 `TimedOut` 后首帧到达，允许直接转 `Fading`；若首帧后失败，转 `Failed`）。
7. **命令幂等/单飞**：`ContinueWaiting` 仅在 `TimedOut` 有效；`Retry` 在清理/新尝试期间禁用；`Cancel` 始终可关闭窗口；重复点击无副作用。
8. **首帧前不启用输入**：`Fading` 完成前不聚焦视频子窗口、不发送输入；覆盖层接收鼠标/键盘（见 §7.6）。

---

## 6. 关键交互语义与清理边界

### 6.1 继续等待（ContinueWaiting）

| 维度 | 语义 |
| --- | --- |
| 触发 | 仅 `TimedOut` 状态的「继续等待」按钮 |
| 状态迁移 | `TimedOut → WaitingFirstFrame`（已连接）或 `TimedOut → Connecting`（尚未连接） |
| 时钟 | 不重置，继续累计 `Elapsed` |
| 超时策略 | `TimeoutAcknowledged = true`；本尝试不再自动进入 `TimedOut`；慢网提示保留 |
| 连接/任务 | **完全不动**：不取消 CTS、不重启协商、不重建控制器/解码器/渲染器、不重发 `start_video`、不重新取票 |
| 协议 | 无任何消息 |
| UI | 隐藏超时面板，回到等待画面；取消按钮仍可用；若底层阶段变化继续更新 |
| 后续 | 首帧到达 → 正常淡出；失败 → 错误态；用户取消/断开重试 → 走对应清理 |
| 清理边界 | **无清理** |

### 6.2 断开重试（Retry / Disconnect and retry）

| 维度 | 语义 |
| --- | --- |
| 触发 | `TimedOut` 的「断开重试」；`Failed` 的「重试连接」 |
| 状态迁移 | 新尝试实例 `Start(t0)` → `Connecting`；旧状态终止（旧实例不再接收事件） |
| 清理范围 | 取消旧尝试 CTS（中断 LAN 发现/授权 HTTP/Punch/Relay/ARQ、控制器、监控、输入、功能模块）；释放已按下的键鼠；停止旧计时器；隐藏/关闭旧视频表面与覆盖层；`await` 清理任务；dispose renderer/decoder/connection；清空旧日志状态（保留诊断日志）；重置路径/阶段/慢网/超时/耗时/分辨率/显示状态 |
| 新尝试 | 重新 `ConnectionNegotiator.ConnectAsync`：重新 LAN 发现/建链、重新授权取票（跨账号）、重新 Punch/Relay 选路；不重用旧 ticket/session |
| 协议 | 不新增消息；旧连接关闭/取消，旧 Relay session 由服务端空闲清理（2 分钟）或 socket 关闭自然结束；不依赖服务端改动 |
| UI | 点击后立即显示等待画面（连接中/正在重试），按钮禁用防重复；新尝试的耗时从点击/新 `Start` 起算；清理期间不黑屏（覆盖层+壁纸/渐变） |
| 清理边界 | 旧尝试的全部任务/连接/渲染资源；**不动**新尝试；串行化/幂等；旧回调按 `AttemptId` 丢弃 |
| 失败处理 | 清理异常只记日志并继续新尝试；清理超时（现有 3s/1s 等上限）后强制 dispose 连接再继续；取消/关窗始终可用 |

**注意**：`断开重试` 不是「只请求关键帧」或「只重发 `start_video`」。后者是已有 `request_keyframe` 解码恢复逻辑，不能解决连接/中继卡死；需求明确是断开重试，故走完整重建。

### 6.3 取消（Cancel）与窗口关闭

| 维度 | 语义 |
| --- | --- |
| 触发 | 等待画面「取消」按钮；顶栏关闭按钮；超时/失败时关闭窗口；`DisconnectCommand` |
| 状态迁移 | 任意进行中状态 → `Cancelled`；停止计时 |
| 行为 | 立即关闭远控窗口返回设备列表；取消当前尝试 CTS；释放输入；隐藏/销毁原生视频子窗口；关闭覆盖窗口；`RemoteWindow.Closed` → `RemoteViewModel.DisposeAsync()` 异步清理 |
| 清理边界 | 与 `CleanupSessionAsync` 相同：输入释放+等待空闲（200ms 上限）、取消 `_cts`/`_fileCts`、dispose 剪贴板桥、退订端口映射事件、等待 run/monitor/feature 任务（现有上限）、dispose renderer/decoder/connection、销毁子窗口/覆盖窗口、停止计时器 |
| 协议 | 无新消息；连接关闭由现有 ARQ/Relay 释放；Host 侧按现有逻辑收尾（含恢复临时显示模式） |
| UI 线程 | 窗口关闭先发生；清理异步执行，不阻塞 UI；异常吞掉/记日志；`DisposeAsync` 幂等 |
| 重试 | 取消后不自动重试；用户从设备列表重新发起（新窗口/新尝试） |

### 6.4 失败与渲染错误

- **连接/授权/LAN/Punch/Relay/会话失败**：复用 `RemoteViewModel.HandleConnectError` 现有分类（密码错误/限流/授权被拒/服务不可用/LAN 校验/忙/连接超时/网络不可达/通用失败），进入 `Failed`；保留 `ErrorTitle/ErrorMessage/ErrorHint/FailureContextText`；停止计时；取消/清理旧尝试；释放输入；隐藏视频；错误态提供「返回设备列表」+「重试连接」。
- **首帧前渲染错误**：`RemoteVideoRenderer.onError` → `Failed`（渲染错误）；显示现有「视频渲染不可用」卡片（`RenderErrorText`）；不显示首帧、不淡出；重试走完整新尝试。
- **首帧前会话结束**：`RemoteSessionController.RunAsync` 返回/抛 `ConnectionClosedException` → `OnSessionEnded` → `Failed`；错误态提示可重试。
- **首帧后失败/渲染错误**：不属于等待状态机；沿用现有 `OnSessionEnded` / `OnRenderError` 行为，隐藏视频表面并显示错误/渲染错误遮罩；不要重新触发等待画面。
- **超时 vs 失败**：15s 是 `TimedOut`（非失败，继续等待可用）；任何真实错误是 `Failed`（必须重试/返回）；超时后底层失败立即转 `Failed`。

### 6.5 清理边界总表

| 操作 | 取消旧 CTS | 清理任务/连接 | 释放输入 | 关闭/隐藏视频 | 关闭覆盖层 | 计时器 | 协议消息 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 继续等待 | 否 | 否 | 否 | 否 | 否（回等待） | 继续 | 无 |
| 断开重试 | 是（旧） | 是（旧，await 有界） | 是 | 是（旧） | 旧关闭，新显示 | 重置/继续（新） | 无（仅现有连接关闭） |
| 取消/关窗 | 是 | 是 | 是 | 是 | 是 | 停止 | 无（仅现有连接关闭） |
| 失败 | 是 | 是（可后台） | 是 | 是 | 是（显示错误态） | 停止 | 无 |
| 首帧淡出 | 否 | 否 | 否（淡出完成后启用） | 显示（在覆盖层下） | 淡出后关闭 | 停止 | 无 |

### 6.6 重试/取消竞态

- **旧连接在取消后才返回**：`ConnectAsync` 返回后检查 `attemptId`/取消令牌；若已过期，立即 `DisposeAsync` 旧 `ArqConnection`，不启动控制器/功能模块（现有 `StartCoreAsync` 已有类似检查，保留并加强为 `AttemptId`）。
- **旧首帧在新等待层出现后到达**：旧回调捕获旧 `attemptId`，被丢弃；不会误关新覆盖层。
- **重试双击**：`IsRetrying`/`CanRetry` 门控；第二次点击忽略。
- **取消与清理同时发生**：`DisposeAsync` 与 `RetryAsync` 共享串行清理门（`SemaphoreSlim` 或单一 `_cleanupTask`），确保不重复 dispose、不并发操作 `_connection`。
- **覆盖层动画期间关闭窗口**：动画 `Completed` 回调检查 `_disposed`/窗口可见性；覆盖窗口随 owner 关闭，不访问已释放资源。

---

## 7. 视频管线与远控窗口接入点

### 7.1 首帧定义与事件链

**首帧 = 第一帧成功解码、并已由 `D3D11VideoRenderer.Render` 完成 `Present` 的帧。**

事件链：

```text
RemoteSessionController.RunAsync
  ├─ 发送 start_video（ARQ 建立后立即，不等待 UI/覆盖层动画）
  ├─ 收到 hello → HostHelloReceived → VM 更新等待详情（不结束等待）
  └─ 循环：
       VideoFrameChannel.ReceiveAsync → decoder.DecodeAsync
         ├─ 解码失败：请求关键帧（现有逻辑），等待层继续显示
         └─ 解码成功：renderer.Render(decodedFrame)
               └─ D3D11VideoRenderer.Render:
                    UploadNv12 → VideoProcessor.Blit → SwapChain.Present
                    └─ 返回成功
                         └─ RemoteVideoRenderer:
                              ├─ 首次成功 → onFirstFramePresented(w,h)
                              └─ 尺寸变化 → onFrameSizeChanged(w,h)
                                   └─ VM（UI 线程）:
                                        ├─ 更新分辨率 chip
                                        ├─ 状态机 FirstFramePresented → Fading
                                        ├─ 确保视频子窗口已显示/尺寸正确（推荐在 WaitingFirstFrame 预显示于覆盖层下方）
                                        └─ 覆盖窗口开始 240ms 淡出
```

- `hello` 到达 ≠ 首帧；首包到达 ≠ 首帧；仅解码成功 ≠ 首帧；必须 `Present` 返回成功。
- 解码首帧可能失败（非关键帧/缺参考帧）→ 控制器请求关键帧 → 等待层保持；不显示伪造进度。
- 首帧尺寸变化后，后续分辨率切换只更新 `ResolutionChipText`/`_hostWidth/_hostHeight`，**不再触发**等待/淡出。
- `RemoteSessionController` 的 `hello` 等待不再硬编码 15s（WPF 传无限，见 §3.3.3）；`start_video` 仍立即发送，避免 Host `RemoteSessionHost` 15s 等 `start_video` 超时（`RemoteSessionHost.cs:109-120`）。

### 7.2 `RemoteVideoRenderer` 改造点

当前（`RemoteVideoRenderer.cs:48-92`）：

```text
_inner.Render(frame)
count++
if (frame.Width != _lastWidth || frame.Height != _lastHeight) {
    _onFirstFrame(frame.Width, frame.Height); // 名字是首帧，实际每次尺寸变化都触发
}
```

问题：

1. 分辨率变化会再次触发 `OnFirstVideoFrame`；新逻辑若在此处启动淡出/状态迁移，会误触发。
2. 首帧回调在 `_inner.Render` 之后，顺序正确；但需保证只在首次成功时触发一次。

改造：

- 新增 `_firstFrameSignaled`（`Interlocked`/锁内）；`_inner.Render(frame)` 成功返回后：
  - 若未触发过：置位并调用 `onFirstFramePresented(frame.Width, frame.Height)`；
  - 若尺寸变化：调用 `onFrameSizeChanged(frame.Width, frame.Height)`（首帧也会调用，VM 幂等更新 chip）。
- `_failed` 后不再回调；异常走 `onError`。
- 保持渲染在控制器后台任务线程，回调切 UI 线程由 VM 负责；`Render` 内不等待 UI、不做同步 `Dispatcher.Invoke`。
- 现有 `CurrentFps`/`FramesRendered` 不变。

### 7.3 WPF airspace 与淡出方案（关键取舍）

**事实**：`RemoteWindow.xaml.cs:145-156` 创建原生子窗口 `_videoHwnd`（`static`，`WS_CHILD | WS_CLIPSIBLINGS | SS_BLACKRECT`），通过 `SetWindowPos` 定位在 `VideoArea` 上（`UpdateVideoBounds`，`:296-343`），`ShowVideoSurface` 时 `ShowWindow(SW_SHOW)`（`:211-227`）。WPF 与 Win32 子窗口存在 airspace：一旦子窗口显示，同一父窗口内的 WPF 元素（包括覆盖层）无法绘制在其上方。

**结论**：不能把等待覆盖层继续留在 `RemoteWindow` 的 `VideoArea` 里然后直接对已显示的原生子窗口做 `Opacity` 淡出——子窗口会盖住覆盖层，或出现闪烁/黑屏。

**推荐方案：独立 owned 透明 WPF 覆盖窗口**

- 新增 `FirstFrameWaitOverlayWindow`：
  - `WindowStyle=None`、`AllowsTransparency=True`、`Background=Transparent`、`ResizeMode=NoResize`、`ShowInTaskbar=False`、`ShowActivated=False`、`WindowStartupLocation=Manual`；
  - `Owner = RemoteWindow`（保证在 owner 及其原生子窗口之上，且不全局 topmost）；
  - 内容根使用不透明背景（壁纸 + 遮罩或品牌渐变），避免下方黑窗透出；
  - 覆盖范围 = `VideoArea` 的屏幕矩形（不是整个窗口；顶栏/关闭按钮仍可用）；
  - 等待期间可交互（取消/继续/重试按钮），淡出时设 `IsHitTestVisible=false`；
  - 淡出：`Opacity 1 → 0`，240ms，`CubicEase EaseOut`（对应 `--dur-panel` / `--ease-out`）；完成后关闭窗口。
- 原生视频子窗口在覆盖层下方显示：由于覆盖层是独立顶层窗口，它始终盖在 `_videoHwnd` 上，因此可以在首帧前/首帧时显示 `_videoHwnd` 而不遮挡等待画面；首帧 `Present` 完成后，覆盖层淡出即露出视频。
- 优点：不改 D3D11 SwapChain 渲染路径与性能；WPF 覆盖层可完整使用现有 Tokens/按钮/壁纸；淡出为真正的 alpha 合成，不闪黑。
- 代价/风险：覆盖窗口需跟随主窗口移动/缩放/全屏/DPI/最小化；分层窗口在 240ms 动画期间有少量合成开销；需在交互桌面验证 z-order/激活/多显示器。详见 §7.5、§10。

**备选（不推荐，除非产品/实现约束无法接受独立窗口）**：

1. **首帧快照交叉淡出**：在 `RemoteWindow` 内保留覆盖层；首帧时把首帧转成 WPF `BitmapSource`（NV12→BGRA 一次回读）作为背景图，覆盖层在其上淡出，然后显示原生子窗口并移除快照。缺点：额外 16–33MB 拷贝/内存、首帧延迟、切换瞬间可能有帧差；实现更复杂。
2. **改用 `D3DImage`/WPF 渲染**：彻底消除 airspace，但需重做 D3D11 渲染/共享表面，性能和兼容性风险大，**超出本功能范围**。
3. **`Popup` 承载覆盖层**：Popup 也是独立顶层窗口，可作简化版；但全区域尺寸/位置/多屏跟踪不如 owned Window 可控，作为次选。

### 7.4 首帧显示时序（不闪黑）

当前流程在 `_inner.Render` 后调用 `onFirstFrame` → VM 设置 `ShowVideoSurface=true` → `ShowWindow(_videoHwnd)`。若子窗口此前一直隐藏，SwapChain 在隐藏 HWND 上 `Present` 后再显示，存在显示瞬间黑帧/静态黑底风险（`SS_BLACKRECT`）。

推荐时序（覆盖窗口方案下）：

```text
1. 窗口 Loaded
   ├─ 创建 _videoHwnd（隐藏）
   ├─ 创建并显示 FirstFrameWaitOverlayWindow（覆盖 VideoArea，完全不透明）
   ├─ 状态机 StartAttempt → Connecting
   └─ 开始连接（UI 首帧即显示等待画面，不出现空白/黑屏）

2. ARQ 建立 → WaitingFirstFrame
   ├─ 状态机 TransportConnected(path)
   ├─ 准备视频表面：在覆盖层下方显示 _videoHwnd（SW_SHOWNOACTIVATE）
   │    （覆盖层不透明且在上方，用户看不到黑窗；首帧 Present 将面向可见 HWND）
   └─ 确保 RemoteSessionController 已启动且已发送 start_video；不得等待覆盖层/动画

3. 首帧成功 Present → onFirstFramePresented
   ├─ VM：HasVideoFrame=true；更新分辨率 chip
   ├─ 状态机 → Fading
   ├─ RemoteWindow：确保 _videoHwnd 已显示/尺寸正确（推荐第 2 步已预显示）
   └─ 覆盖窗口：动画 Opacity 1→0（240ms），期间 IsHitTestVisible=false

4. 淡出完成 → FadeCompleted
   ├─ 关闭/隐藏覆盖窗口
   ├─ 状态机 → Streaming
   ├─ 输入门控启用；聚焦 _videoHwnd；启动工具栏自动隐藏计时
   └─ 后续仅处理视频渲染/会话错误
```

- 第 2 步“预显示子窗口”要求覆盖层完全不透明（壁纸图 + 遮罩，或品牌渐变；无透明洞）。若壁纸未加载完，用不透明品牌渐变兜底，绝不出现透明区域。
- 若采用“不预显示”方案，则必须在 `ShowWindow` 后对首帧再 `Present` 一次（或重渲染当前帧）再开始淡出；否则隐藏 HWND 上的 `Present` 可能未进入 DWM 合成。推荐预显示方案，逻辑更直接。
- 失败/取消/重试：先隐藏 `_videoHwnd`、设置 `ShowVideoSurface=false`，再切换覆盖层/错误态；避免旧帧残留或黑窗露出。
- 首帧前渲染错误：若已预显示子窗口则隐藏并置 `ShowVideoSurface=false`；覆盖层关闭后显示现有渲染错误卡片；不出现半透明/黑屏过渡。

### 7.5 覆盖窗口与主窗口生命周期

- **创建时机**：`RemoteWindow.OnLoaded` 中，在创建 `_videoHwnd` 之后、`StartAsync()` 之前创建并显示覆盖窗口；确保第一帧可见内容就是等待画面。`SuppressAutoStart`（冒烟测试）时不自动显示/连接，避免测试环境弹出额外窗口（可通过 `SuppressAutoStart` 分支跳过）。
- **位置/尺寸**：使用 `VideoArea.PointToScreen(new Point(0,0))` 与 `VisualTreeHelper.GetDpi(this)` 计算屏幕坐标/DIP 尺寸；订阅 `RemoteWindow.LocationChanged`、`SizeChanged`、`StateChanged`、`DpiChanged`、`Root.SizeChanged`、`VideoArea.SizeChanged`、`IsChromeVisible` 变化，统一更新覆盖窗口 `Left/Top/Width/Height`。
- **顶栏显隐**：建议等待期间（`Connecting`/`WaitingFirstFrame`/`TimedOut`）不启动工具栏自动隐藏计时，保持顶栏关闭/控制中心可用；进入 `Streaming` 后再按现有 2.2s 规则自动隐藏。若产品要求等待时也隐藏顶栏，覆盖窗口需在 `TopRow.Height=0` 后覆盖 `VideoArea` 新位置（顶部 28px 热区会被覆盖，但等待层内有取消按钮）。
- **最小化**：`RemoteWindow.StateChanged` 为 `Minimized` 时隐藏覆盖窗口；恢复时若仍在等待态则重新显示并重定位。
- **全屏**：`ToggleFullscreen` 改变主窗口状态/尺寸，覆盖窗口跟随 `VideoArea` 重定位；不单独全屏。
- **多显示器/DPI**：每次重定位重新取 `PointToScreen`/DPI；避免缓存旧 DPI。
- **关闭**：`RemoteWindow.OnClosed` 先停止计时/取消状态机/关闭覆盖窗口，再销毁 `_videoHwnd`；owned 窗口随 owner 关闭但显式关闭更可控；事件退订防泄漏。
- **Alt+Tab/激活**：`ShowInTaskbar=False`、owned 窗口；点击覆盖层按钮可激活覆盖窗口（`ShowActivated=False` 仅初始不抢焦点）；淡出时 `IsHitTestVisible=false` 并归还焦点到视频子窗口。若需要避免覆盖窗口出现在 Alt+Tab，可加 `WS_EX_TOOLWINDOW`（实现细节）。
- **冒烟测试**：`--smoke-test` 可实例化覆盖窗口/控件并测量布局，不启动真实连接；验证资源/绑定/按钮模板不缺失。

### 7.6 输入焦点与门控

- **等待期间**：覆盖窗口覆盖 `VideoArea` 并接收鼠标/键盘；原生视频子窗口虽在下方（预显示），但被覆盖层挡住；`RemoteViewModel.CanSendInput` 应增加首帧条件（建议 `HasVideoFrame && State == Streaming` 或至少 `HasVideoFrame`），确保不会在看不到画面时盲注输入。
- **首帧淡出期间**：`Fading` 状态下仍不发送输入；淡出完成后 `Streaming` 才启用 `InputController` 并聚焦 `_videoHwnd`（沿用 `RemoteWindow.xaml.cs:245-263` 的聚焦逻辑，但条件改为首帧/Streaming）。
- **失败/取消/重试**：`UpdateInputGate` 禁用并 `ReleaseInput()` 释放按下的键鼠（现有 `CleanupSessionAsync` 已做，保留）；重试期间覆盖层接收输入，旧焦点不残留。
- **现有输入语义**：首帧后 `CanSendInput`、暂停/恢复、仅观看、快捷键等逻辑不变；仅把启用时点从「ARQ 建立」推迟到「首帧呈现」，避免等待层/隐藏子窗口期间误发输入。此变更需在回归中验证首帧后输入正常。
- **失焦**：覆盖窗口激活/主窗口失焦会触发 `RemoteWindow.Deactivated` → `ReleaseInput()`；此时尚未启用输入，无副作用；淡出关闭覆盖窗口后需显式将焦点还给 `_videoHwnd`/主窗口。

---

## 8. UI 与视觉实现规范

### 8.1 等待画面内容与布局

覆盖 `VideoArea` 的完整画面，背景与设备卡片同源：

```text
┌─────────────────────────────────────────────────────────────┐
│  被控端壁纸（同账号：BackdropWallpaperUri，UniformToFill）    │
│  叠加 ScrimCard/ScrimHero 暗色渐变；无壁纸/跨账号：品牌渐变    │
│                                                             │
│        ┌──────────────────────────────────────────┐         │
│        │  设备名（H1/25 或 19）                     │         │
│        │  设备码  987 654 321（mono chip）          │         │
│        │  ─────────────────────────────────────    │         │
│        │  ◌ 当前阶段：打洞（Brand500 旋转/高亮）     │         │
│        │     正在打洞探测…（Text2）                  │         │
│        │  [路径: LAN Direct · 连接中]  [已等待 00:12] │         │
│        │  ⚠ 网络较慢，仍在等待首帧…（>8s 才出现）     │         │
│        │                          [取消]（BtnSecondary）│      │
│        └──────────────────────────────────────────┘         │
│                                                             │
│  超时态（15s）：同卡片切换为警告态                           │
│        ⚠ 等待首帧超时                                       │
│        已等待 15 秒仍未收到视频画面…                         │
│        [继续等待 BtnInk]   [断开重试 BtnSecondary]           │
└─────────────────────────────────────────────────────────────┘
```

- 内容块使用浅色卡片（`Brush.BgCard`/`Brush.PanelGlassGradient` 高不透明度，圆角 20，`Shadow.Pop`），保证文字对比度并直接复用 `BtnInk`/`BtnSecondary`；壁纸在卡片四周可见，延续设备卡片/远控窗口视觉。也可用深色玻璃卡，但需保证白字对比与按钮 token 一致；默认推荐浅色卡片 + 壁纸背景，与现有错误卡片风格统一。
- 设备名/设备码始终显示：`DeviceName`（空则 `设备 {设备码后4位}`）+ `DeviceCodeText`（`DeviceModel.FormatDeviceCode`，`xxx xxx xxx`）。
- 阶段：四主阶段「打洞 / 直连 / 中继 / 等待首帧」；`Preparing` 显示「连接中」占位；不显示五阶段 stepper 的“已完成”勾（因为 LAN→WAN、直连→中继会回退）。可显示当前阶段文字 + 不定量旋转环（或三点动画），**禁止百分比/进度条填充/ETA**。
- 路径 chip：确认后 `LAN Direct` / `WAN Direct` / `Relay`；尝试中加 `· 连接中`；未知「链路选择中」。
- 已等待时间：`已等待 00:12`，等宽/表格数字（`Font.Mono` 或 `Typography.NumeralAlignment=Tabular`）；200ms 计时但文本按秒更新；超时后继续计时。
- 取消按钮：等待态显示；`BtnSecondary`（白底墨字）或 `BtnGhost`；点击关闭远控窗口/返回设备列表（见 §6.3）。
- 慢网提示：>8s 出现，琥珀色 `Brush.Warn` 图标 + `Brush.WarnSoft` 底/文字；不遮挡取消。
- 超时态：15s 替换为超时卡片/区域（可复用同一卡片内容切换，避免布局跳动）；警告图标（超时用 `Brush.Warn` 琥珀；失败用 `Brush.Danger` 红）；按钮「继续等待」`BtnInk` +「断开重试」`BtnSecondary`。
- 失败态：复用现有白色错误卡片（`RemoteWindow.xaml:331-357`）与 `ErrorTitle/ErrorMessage/ErrorHint`；`BtnInk` 重试连接 + `BtnSecondary` 返回设备列表。
- 首帧淡出：覆盖窗口整体 `Opacity 1→0`，240ms；无黑帧、无白帧、无布局动画。
- 不显示伪造的在线状态：只有真实在线数据时才显示 `Brush.Online` 绿点；连接进度/阶段不得用绿色。

### 8.2 Design Token 映射

| 用途 | Token/资源 | 值/说明 |
| --- | --- | --- |
| 主聚焦/当前阶段/旋转/焦点环 | `Brush.Brand500` | `#3A7BFC`；`--ring` `0 0 0 3px rgba(58,123,252,.28)` |
| 品牌强调/链接/选中底 | `Brush.Brand600` / `Brush.Brand50` | `#2C6BF2` / `#EDF4FF` |
| 主按钮（继续等待/重试） | `BtnInk` / `Brush.Ink800` | 默认 `#242424`，hover `#131416`，press `#0C0D0E` |
| 次按钮（取消/断开重试/返回） | `BtnSecondary` / `Brush.Line2` | 白底、`#D8E0E7` 描边；hover/press 按 `Controls.xaml` |
| 标题/正文 | `Brush.Ink900` / `Brush.Ink800` / `Brush.Text2` / `Brush.Text3` | `#18181A` / `#242424` / `#5A6672` / `#6E7A86` |
| 在线绿（仅真实在线点） | `Brush.Online` | `#2ED63B`，不用于进度/成功大底 |
| 慢网提示 | `Brush.Warn` / `Brush.WarnSoft` | `#FFB200` / `#FFF6DE` |
| 失败/危险 | `Brush.Danger` / `Brush.DangerSoft` | `#E5484D` / `#FDECEC` |
| 卡片/阴影 | `Brush.BgCard`、`Brush.PanelGlassGradient`、`Shadow.Pop` | 圆角 20（设计弹窗/现有错误卡），或 `R.Window` 18 |
| 壁纸遮罩 | `Brush.ScrimCard` / `Brush.ScrimHero` | 保证壁纸上文字可读；不直接在壁纸放小号白字 |
| 无壁纸兜底 | `Brush.BrandGradient` | `#0B1E4A → #1F5BFF → #7BA7FF` + 设备名首字/设备图标 |
| 字体 | `Font.Sans` / `Font.Mono` | 微软雅黑 UI / Cascadia Mono；数字表格对齐 |
| 动效 | `--dur-panel` 240ms、`--dur-fast` 160ms、`--dur-press` 90ms、`--ease-out` | WPF `CubicEase EaseOut`；只动 `Opacity`/`Transform` |

- 复用 `Resources/Tokens.xaml` 与 `Resources/Controls.xaml`；若需新增 Token（如覆盖层专用遮罩），必须同步 `DESIGN_SPEC.md` 与 `tokens.css`（按设计规范变更流程），默认不新增。
- 现有 `BtnTemplate` 未实现 `focus-visible` 蓝环（`Controls.xaml:6-78` 无焦点触发器）；新覆盖层按钮需补焦点环（局部样式或全局修复，后者影响现有页面需回归）。键盘可达：Tab 顺序、Enter/Space 激活、Esc 关闭/取消（若产品要求）。

### 8.3 按钮与动效一致性

- 直接复用 `BtnInk` / `BtnSecondary` / `BtnGhost`（`Controls.xaml:94-157`）：hover 上浮 1px（200ms ease-out）、press `scale(.975)` + 位移复位（90ms ease-std）、颜色 160ms；disabled 无位移/阴影、文字 `#9AA5AF`。
- 覆盖层淡出：`Opacity 1→0` 240ms `CubicEase EaseOut`；慢网提示出现 160ms 淡入/上移 ≤4px；超时面板 240ms 淡入/上移 8px；不闪烁 >3Hz。
- 减少动效：WPF 可读取 `SystemParameters.ClientAreaAnimation`（或 `SystemParameters.MenuAnimation`）；关闭时将淡出/过渡时长设为 0/1ms，直接到达最终状态，保留信息与状态颜色。
- 不提供“按下变蓝/变绿”等额外反馈；颜色语义固定。

### 8.4 壁纸、隐私与占位

- 同账号：优先复用 `BackdropWallpaperUri`（设备卡片同一张 1600×900 缓存图），`Stretch=UniformToFill`，叠加 `ScrimCard`/`ScrimHero`；加载失败/缺失回退 `BrandGradient`，不出现破图/白屏/黑屏。
- 跨账号协助（`IsAssist`）：当前 `HasBackdropWallpaper` 在协助时为 false（`RemoteViewModel.cs:218-219`），且设计规范要求协助确认前不展示对方壁纸/设备信息；等待层默认沿用隐私安全策略：**不展示被控端壁纸，使用品牌渐变 + 设备码/名称**。若产品确认授权后允许展示，再单独放开（列入待确认）。
- 壁纸加载不得阻塞等待画面首帧：先用渐变/纯色遮罩立即显示，壁纸异步加载完成后 240ms 淡入；共享已冻结的 `ImageSource`，避免每次窗口重复解码 1600×900。
- 不在等待画面显示 IP/端口/session/ticket/密码；日志只记录阶段/路径/耗时/错误分类，不记录敏感信息。

### 8.5 可访问性

- 阶段、慢网提示、超时、失败使用 `AutomationProperties.LiveSetting=Polite` 通知屏幕阅读器；**已等待时间不要每 200ms 朗读**（仅视觉更新，或每 5s/阶段变化才播报）。
- 按钮有明确 `Content`/`AutomationProperties.Name`；焦点环可见；Tab 顺序：取消/继续等待/断开重试；`IsEnabled` 与单飞门控一致。
- 不只用颜色表达状态：阶段有文字、路径有文字、慢网有图标+文案、超时有标题+说明；对比度满足设计规范（浅色卡片上 `Text2`/`Text3` 合规；壁纸上文字必须在遮罩/卡片内）。

---

## 9. 与输入/文件/剪贴板/端口映射的隔离边界

| 模块 | 现有生命周期 | 等待层关系 | 架构约束 |
| --- | --- | --- | --- |
| 输入（信道 2） | ARQ 建立后创建 `InputController`，由 `CanSendInput` 门控（`RemoteViewModel.cs:228, 1168-1174`） | 等待/超时期间覆盖层接收输入；首帧淡出完成后才启用并聚焦视频子窗口 | `CanSendInput`/`InputController.SetEnabled` 增加首帧条件；`Fading` 完成前不聚焦 `_videoHwnd`；重试/取消/失败释放按键；首帧后现有输入行为不变 |
| 文件传输（信道 5） | ARQ 建立后启动 `FileTransferClient.RunAsync`，面板按需打开（`RemoteViewModel.cs:2030-2031`） | 不依赖首帧；等待层不启动/停止/阻塞它 | 不改其 CTS/任务/协议；重试/取消沿用 `_cts`/`CleanupSessionAsync`；等待层不覆盖顶栏/面板 Popup（覆盖 `VideoArea` 而非整窗） |
| 剪贴板（信道 3） | ARQ 建立后启动 `ClipboardSession`/`ClipboardSyncService`（`:2015-2028`） | 同上；等待层不读写剪贴板 | 不改策略/任务；`CleanupSessionAsync` 已处理 dispose/退订；等待层 UI 不弹剪贴板确认 |
| 端口映射（信道 7） | ARQ 建立后启动 `PortMappingClient.RunAsync`（`:2033-2042`） | 同上；等待层不监听/不隧道 | 不改端口/事件；重试/取消沿用清理；覆盖层不遮挡端口映射 Popup |
| 远程会话/视频 | ARQ 建立后启动 `RemoteSessionController` | 等待层观察首帧/hello/错误；不干预帧循环 | 不在帧循环加锁/等待 UI；首帧回调一次性；解码失败请求关键帧逻辑保留 |
| 连接协商 | `ConnectionNegotiator.ConnectAsync` | 等待层消费进度回调 | 回调不阻塞/不抛；不改 LAN/Punch/Relay 逻辑与超时；路径/阶段仅观察 |

**原则**：等待画面是**只读观察者 + 两个破坏性命令（取消、断开重试）**；除取消/重试外，不触碰任何功能模块的任务、CTS、连接或协议状态。功能模块不因首帧等待而延迟启动（保持现有 ARQ 后启动），也不因等待层显示而被阻塞。

---

## 10. 风险与未决问题

### 10.1 风险清单

| 风险 | 严重度 | 说明 | 缓解 |
| --- | --- | --- | --- |
| WPF airspace 导致淡出失败/闪黑 | 高 | 原生子窗口覆盖 WPF；同窗内淡出不可行 | 独立 owned 透明覆盖窗口；覆盖层不透明；交互桌面实测；备选首帧快照方案 |
| `RemoteSessionController` 15s `hello` 硬超时与「继续等待」冲突 | 高 | 当前 15s 抛 `TimeoutException` → 失败，用户无法继续等待 | WPF 传无限/由取消令牌控制；默认 15s 保留给 CLI/probe；`Failed` 仅真实错误/关闭 |
| 重试/取消后旧回调污染新尝试 | 高 | 旧进度/首帧/错误/计时器可能迟到 | 每次尝试新状态机实例 + `AttemptId` 过滤 + 清理串行化 + 单飞命令 |
| 中继 2560×1600 首帧 >15s（已知限制） | 高 | 等待层改善感知但不解决吞吐；继续等待可能仍需较久 | 明确超时非失败；保留继续等待；不承诺修复；后续单独做中继/ARQ 优化（不在本范围） |
| 覆盖窗口跟随/激活/多屏/DPI/全屏 | 中高 | 独立窗口需跟踪主窗口；分层窗口可能有合成/焦点问题 | 统一重定位方法；订阅 Location/Size/State/DPI；最小化隐藏；交互桌面验证；必要时 `Popup`/WS_EX_TOOLWINDOW |
| 首帧前隐藏 SwapChain Present 后显示黑帧 | 中高 | 隐藏 HWND 上 Present 后 ShowWindow 可能黑一瞬 | 覆盖层不透明前提下预显示子窗口，使首帧 Present 面向可见 HWND；或显示后重 Present |
| 首帧定义/尺寸回调误触发 | 中高 | 当前 `onFirstFrame` 每次尺寸变化触发；`hello`/首包≠首帧 | 拆一次性 `onFirstFramePresented` + `onFrameSizeChanged`；仅 `Present` 成功后触发；状态机幂等 |
| 计时起点/继续等待策略与产品预期不一致 | 中 | 8s/15s 从总等待起算 vs 仅 ARQ 后；继续等待是否再提醒 | 见 §10.2 待确认；状态机可配置阈值/策略，默认按本文档 |
| 阶段/路径展示不准确或回退造成闪烁 | 中 | LAN→WAN、直连→中继会回退；Punch 阶段路径未定 | 候选/确认分离；未知显示「链路选择中」；`Sequence` 防乱序；不伪造完成度 |
| 盲注输入/焦点错位 | 中 | ARQ 后输入即启用，但首帧前看不到画面 | `CanSendInput` 加首帧条件；覆盖层接收输入；淡出后聚焦子窗口；回归输入 |
| 跨账号壁纸隐私 | 中 | 设计规范要求协助确认前不展示壁纸；当前 assist 隐藏壁纸 | 默认渐变；产品确认后再放开；不阻塞等待 |
| 清理耗时/阻塞 UI | 中 | `CleanupSessionAsync` 有 3s/1s 等等待；重试/取消可能慢 | 清理异步/串行；UI 先反馈；按钮门控；取消始终可关窗；日志记录超时 |
| AMD DXGI 首帧空表面/黑帧 | 中 | 已知 AMD 驱动 `DuplicateOutput` 首帧可能为空（README 4.7） | 当前抓屏在编码器初始化后开始，首帧编码正常；仍需实机验证首帧非黑；本功能不伪造帧 |
| 焦点环缺失/无障碍 | 低中 | 现有 `BtnTemplate` 无 focus-visible 蓝环；计时朗读干扰 | 新覆盖层局部补焦点环；仅阶段/慢网/超时用 live region，计时不逐秒播报 |
| Host `start_video` 15s 超时 | 中 | 若控制器迟迟未发 `start_video`，Host 会结束会话 | 保持 ARQ 后立即启动控制器/发送 `start_video`，不等待覆盖层/动画/UI 准备 |
| 等待期间工具栏自动隐藏 | 低 | 现有 ARQ 后即启动 2.2s 隐藏；等待时顶栏可能消失 | 等待期间不启动自动隐藏；进入 `Streaming` 后恢复现有行为 |

### 10.2 需要确认的问题（关键歧义，不自行扩大范围）

1. **8s/15s 的计时起点**：本设计按「等待画面出现 / 发起连接」为 0 点，8s/15s 同一单调时钟。若产品希望 15s **只从 ARQ 建立（或发出 `start_video`）后**起算（避免连接本身耗时导致提前超时），请确认；状态机可配置，但文案/行为会不同。
2. **「继续等待」后是否再次提醒/硬上限**：本设计为每次尝试只自动超时一次，继续等待后不再自动弹超时（慢网提示保留），可无限等待直到首帧/失败/用户取消。是否需要 30s/60s 再次提醒，或客户端硬上限（如 60s/120s）？若需要硬上限，超时后如何处理（只能断开重试/取消）？
3. **「取消」语义**：本设计为中止当前尝试并关闭远控窗口返回设备列表（复用现有断开/关闭清理）。是否希望取消后停留在远控窗口，显示“已取消”并可重新连接？
4. **「断开重试」语义**：本设计为完整断开旧连接/任务并重新走 LAN/Punch/Relay（跨账号重新取票），不是仅重发 `start_video`/请求关键帧。确认按完整重建实现。
5. **跨账号等待画面的壁纸**：当前代码与设计规范在协助场景隐藏被控端壁纸。等待画面是否仍只显示品牌渐变+设备名/码，还是在授权完成后允许复用设备卡片壁纸？默认按隐私安全（不展示）实现。
6. **等待画面覆盖范围**：本设计覆盖 `VideoArea`（顶栏/关闭/控制中心仍可用），不是覆盖整个窗口。是否要求连顶栏一起遮住（全窗口等待画面）？
7. **首帧定义**：本设计以「解码成功且 D3D11 首次 Present 成功」为准。若产品期望更早（收到首帧/解码成功即淡出），会出现画面尚未真正显示就撤遮罩的风险；建议维持 Present 成功后。
8. **超时态视觉语义**：本设计超时用警告（琥珀）而非失败红，且底层不断开；是否接受超时与失败视觉区分？失败仍用危险红并必须重试/返回。

> 以上 1–6 若产品未特别指定，后续实现按本文档默认契约执行；7–8 为默认建议。

---

## 11. 建议实施顺序（供后续环节，不在本环节改代码）

1. **Session 层**：新增 `ConnectionProgress` 模型与 `ConnectionNegotiator` 进度发出点（保留日志/`LastPath`，新增 `LastPathKind`）；`RemoteSessionController` 增加可选 `helloTimeout` 与 `HostHelloReceived`；新增纯 `FirstFrameWaitStateMachine` + 假时钟单测（8s/15s、继续等待、失败/首帧竞态、路径回退）。
2. **App 编排**：`RemoteViewModel` 接入状态机、200ms 计时器、`AttemptId`、命令（继续/重试/取消）、类型化路径；`RetryAsync`/清理串行化；输入首帧门控；保持功能模块生命周期不变。
3. **视频回调**：拆分 `RemoteVideoRenderer` 首帧/尺寸回调；确保首帧只在 `Present` 成功后一次；保留分辨率 chip 更新。
4. **WPF 覆盖层**：新增 `FirstFrameWaitOverlayWindow` + 内容；位置跟踪；不透明背景；首帧前预显示子窗口；240ms 淡出；失败/取消/重试显隐顺序；焦点归还。
5. **验证**：
   - 单测：状态机全迁移、8s/15s 边界、继续等待不重连、重试重置、旧回调丢弃。
   - 冒烟：`P2PRemote.App --smoke-test` 覆盖窗口/控件/命令不报资源/绑定错误。
   - 交互桌面实测（Session 1+，非 Session 0）：正常首帧淡出无闪黑；8s 慢网提示；15s 超时→继续等待（首帧后自动淡出）/断开重试/取消；连接失败/授权失败/渲染错误重试；跨账号中继大帧等待；分辨率切换不重触发等待层；输入/文件/剪贴板/端口映射回归。

---

## 12. 参考文件与关键位置

| 文件 | 关键内容 |
| --- | --- |
| `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` | `StartCoreAsync`（1116-1215）、`ShowConnectingOverlay/ShowWaitingVideoOverlay/ShowFailedOverlay`（375-379）、`OnFirstVideoFrame`（1422-1440）、`OnRenderError`（1442-1457）、`HandleLog` 路径推断（1527-1554）、`RetryAsync`（1253-1265）、`CleanupSessionAsync`（1834-1977）、`CanSendInput`（228）、`StartFeatureModules`（2011-2044）、`OnSessionEnded`（1390-1404） |
| `src/P2PRemote.App/Views/RemoteWindow.xaml` | 旧等待/连接/失败/渲染错误遮罩（291-357）、`VideoArea`（285） |
| `src/P2PRemote.App/Views/RemoteWindow.xaml.cs` | 原生子窗口创建（145-156）、`ShowVideoSurface` 显隐（211-227）、聚焦逻辑（245-263）、`UpdateVideoBounds`（296-343）、`OnClosed`（183-203） |
| `src/P2PRemote.App/Services/RemoteVideoRenderer.cs` | `Render`（48-92）、尺寸变化触发 `_onFirstFrame`（67-72） |
| `src/P2PRemote.Session/ConnectionNegotiator.cs` | `LastPath`（79-80）、LAN 选路（132-163）、Punch 流程（165-178）、直连/中继建立（513-601）、跨账号授权（189-271） |
| `src/P2PRemote.Session/RemoteSessionController.cs` | `RunAsync`（48-189）、`hello` 15s 超时（62-90）、`HostHello`（43）、关键帧请求（348-366） |
| `src/P2PRemote.Session/RemoteSessionHost.cs` | `hello` 发送（81-107）、等待 `start_video` 15s（109-120） |
| `src/P2PRemote.Session/Host/RemoteSessionProbe.cs` | 现有 15s 等待 hello/首帧的 CLI 探针（118-148） |
| `src/P2PRemote.App/Resources/Tokens.xaml` | 颜色/圆角/阴影/时长 Token（8-178） |
| `src/P2PRemote.App/Resources/Controls.xaml` | `BtnTemplate`/`BtnInk`/`BtnSecondary`（6-157） |
| `design/DESIGN_SPEC.md` | Tokens §2（79-212）、按钮 §3.1（218-248）、状态/胶囊 §3.3（260-270）、设备卡 §3.5（281-299）、远控窗口 §4.3（342-358）、壁纸规则 §5（381-470）、动效 §7（534-554）、WPF 映射/无障碍 §8（579-596） |
| `PROTOCOL.md` | mux 信道与功能协议；本功能不修改 |
| `README.md` | 4.11 双机 E2E 与已知限制（590-620，含中继 2560×1600 首帧 15s 未通过记录） |

---

## 13. 一句话结论

把「等待首帧」做成**客户端会话状态机 + 独立 owned 覆盖窗口**：协议零改动，阶段/路径/耗时全部取自现有真实事件；8s 慢网、15s 超时只改变 UI 状态而不中断底层连接；「继续等待」只撤超时、「断开重试」完整重建、「取消」关闭并清理；首帧以 D3D11 `Present` 成功为准，覆盖层在原生视频子窗口之上 240ms 淡出，既满足视觉规范又不破坏现有输入/文件/剪贴板/端口映射链路。
