# P2PRemote 客户端功能实现 — 工作总结（2026-12-26）

## 1. 范围与完成情况

| 任务项 | 状态 | 说明 |
|---|---|---|
| 信道编号对齐 | 完成 | `MuxChannelIds` 对齐已批准信道表：3 剪贴板 / 4 终端 / 5 文件传输 / 6 音频（保留）/ 7 端口映射；旧编号（4 文件、5 终端）已修正，README / PROTOCOL / UI 文案同步 |
| 剪贴板同步 | 完成 | 双向文本/PNG；文本≤1MiB、PNG≤8MiB/1600 万像素/单边 8192；64KiB 分片、最多 2 并发重组、10 秒超时；clipboardId+SHA-256+sourceDeviceId 去重（LRU 256/10 分钟）；主机策略 Off/Ask/Allow（同账号默认 Allow、跨账号默认 Ask）；敏感内容默认不自动发送；仅内存、不落盘、不记内容日志 |
| 文件传输 | 完成 | 双向文件/目录浏览与选择、上传/下载/目录递归、64KiB 分片 + 2MiB 窗口、ARQ 重传、`.p2premote-part` 断点续传、进度/取消、覆盖确认、SHA-256 校验、路径安全（防穿越/符号链接逃逸/绝对路径/盘符）、大小/数量/并发限额、权限开关 |
| 端口映射 | 完成 | 控制端本地 TCP 监听→信道 7 隧道→被控端连接目标；多映射新增/启用/停用/删除/状态/流量；两端默认 127.0.0.1，非回环需显式授权+白名单；16 映射/会话、16 流/映射、64 流/会话、16KiB 分片、256KiB 流窗口、目标连接超时 5 秒 |
| WPF 接线 | 完成 | 远控控制中心：工具→文件传输面板（浏览/进入/上一级/下载/上传文件/上传目录/取消/进度/覆盖确认）、工具→端口映射面板（新增/启停/删除/状态/统计）、安全→剪贴板同步开关；设置页：文件传输开关、剪贴板同步开关/接收策略/敏感自动发送、端口映射非回环与白名单；远程命令行/截屏/隐私屏/锁键鼠等未实现处保留 TODO 占位，不伪造成功状态 |
| 构建与回归 | 完成 | Linux App 交叉编译 0 警告、Windows 完整解决方案 0 警告 0 错误；SelfTest 16/16（原 10 + 新 6）Linux/Windows 通过；ProtocolIT cross-account 27/27 Linux/Windows 通过 |
| Windows 功能验证 | 完成 | 8.163.29.60:22266（交互 Session 1 / laofei，临时计划任务）SelfTest 16/16、WPF `--smoke-test` SMOKE PASS、正常启动存活；已清理临时任务/目录，未动服务/显示设置 |
| 文档与推送 | 完成 | README、根 `PROTOCOL.md`、`server/PROTOCOL.md` 指针、本总结；推送 origin/main |

## 2. 新增/修改文件

```text
src/P2PRemote.Transport/
├── TransportConstants.cs          MuxChannelIds 对齐：Clipboard=3, Terminal=4, FileTransfer=5, Audio=6, PortMapping=7
└── ArqConnection.cs               SendMessageAsync 按信道串行化整条消息（并发发送分片不交错）

src/P2PRemote.Session/
├── AsyncPulse.cs                  轻量可重复唤醒信号（窗口/背压等待）
├── AssemblyInfo.cs                InternalsVisibleTo("P2PRemote.SelfTest") 供协议边界测试
├── ConnectionNegotiator.cs        记录 LastSameOwner（同账号/跨账号判定，供剪贴板默认策略与 UI 使用）
├── Clipboard/
│   ├── ClipboardModels.cs         ClipboardLimits/Payload/Offer/Policy/校验/敏感识别/去重 LRU
│   ├── ClipboardProtocol.cs       CL 帧头 + Offer/Chunk/Ack/Complete/Cancel 编解码
│   └── ClipboardSession.cs        收发、分片/2 并发重组/超时、策略、敏感跳过、去重
├── FileTransfer/
│   ├── FileTransferModels.cs      限额/选项/条目/进度/异常/路径组合
│   ├── FileTransferPathSafety.cs  安全解析、逐段符号链接检查、根目录前缀校验
│   ├── FileTransferProtocol.cs    控制 JSON + 数据帧（transferId/offset/≤64KiB）
│   ├── FileTransferHost.cs        被控端：list/mkdir/download/upload/commit/ack/cancel，part/校验/限额
│   └── FileTransferClient.cs      控制端：浏览/上传/下载/目录递归/断点/取消/覆盖确认
└── PortMapping/
    ├── PortMappingModels.cs       限额/定义/状态/选项/地址与白名单工具
    ├── PortMappingProtocol.cs     控制 JSON + 数据帧（streamId/≤16KiB）
    ├── TunnelStream.cs            单流：16KiB 分片、256KiB 窗口、EOF 半关闭/错误关闭
    ├── PortMappingHost.cs         被控端：映射登记/授权/白名单、目标 TCP 连接（5s 超时）、流限额
    └── PortMappingClient.cs       控制端：本地 TCP 监听、多映射管理、流限额/窗口、统计

tests/P2PRemote.SelfTest/
├── Program.cs                     新增 6 项测试入口
└── FeatureTests.cs                信道表并发、剪贴板、文件传输、端口映射全量自测

src/P2PRemote.App/
├── Models/AppSettings.cs          新增剪贴板策略/敏感自动发送/端口映射非回环与白名单设置
├── Services/ClipboardSyncService.cs 本机剪贴板↔ClipboardSession（600ms 轮询、Windows 敏感标记、应用远端）
├── ViewModels/RemoteViewModel.cs  功能模块生命周期、剪贴板开关、文件面板/端口映射面板状态与命令
├── ViewModels/RemoteFileEntryModel.cs RemoteFileEntryModel / PortMappingRow
├── Views/RemoteWindow.xaml(.cs)   信道 3/5/7 文案、文件传输 Popup、端口映射 Popup、双击进入目录
├── Views/SettingsView.xaml        文件/剪贴板/端口映射设置与策略接线
└── ViewModels/SettingsViewModel.cs 设置属性绑定保存

README.md                          信道表、模块树、2.4-2.6 协议与安全、SelfTest 覆盖、4.8 验证记录、限制
PROTOCOL.md                        新增：客户端 mux 信道表与 3 个功能信道完整协议
server/PROTOCOL.md                 增加指向根 PROTOCOL.md 的客户端协议说明
WORK_SUMMARY_UI.md                 旧“端口映射（信道 6）”更正为信道 7
WORK_SUMMARY_CLIENT_FEATURES.md    本总结
```

## 3. 关键设计与实现要点

### 3.1 剪贴板（信道 3）

- 协议：`CL` 21B 头 + Offer/Chunk/Ack/Complete/Cancel；Offer 携带来源设备、类型、长度、分片数、SHA-256、PNG 宽高、敏感标志；接收方先校验限制与策略回 Ack，再接收分片，收齐校验 SHA-256 并发事件。
- 并发与超时：最多 2 个重组槽（第 3 个回 `busy`），每 10 秒无活动清理并回 `Complete(timeout)`；超 64KiB 分片解析直接拒绝。
- 去重：`(clipboardId, sha256, sourceDeviceId)` LRU 256 / TTL 10 分钟；接收完记录并在重复 Offer 时短路回 `duplicate`。
- 策略与隐私：`Policy` 默认由 `SameAccount` 推导（Allow/Ask）；`Ask` 必须显式回调确认，未配置回调一律拒绝；自动发送敏感内容默认跳过，手动可发；未写任何磁盘/日志。

### 3.2 文件传输（信道 5）

- 协议：控制 JSON（list/mkdir/download_open/upload_open/upload_commit/ack/cancel 及结果）+ 数据帧（transferId/offset/≤64KiB）。
- 发送窗口 2MiB：下载端/上传端每 ≥1MiB 回 `ack` 绝对偏移；接收循环与发送循环分离，按 transferId 多路复用。
- 断点：接收/发送侧使用 `.p2premote-part`；下载按本地 part 长度请求 offset，上传由被控端返回已有 part 长度；显式取消清理 part（Windows 下先关闭句柄再删除），连接断开保留 part。
- 覆盖确认：目标存在且 `overwrite=false` 返回 `exists`，客户端 UI 弹覆盖确认后以 `overwrite=true` 重试；上传 commit 再次检查并原子 `Move(overwrite:true)`。
- 路径安全：拒绝绝对路径/盘符/ADS/`:`/`.`/`..`/非法字符/超长/超深；逐段 `FileInfo/DirectoryInfo.LinkTarget` + `ReparsePoint` 检查；最终 `GetFullPath` 前缀复核；列表跳过符号链接。
- 权限/限额：`Enabled/AllowUpload/AllowDownload/AllowMkdir/MaxFileSizeBytes/MaxListingEntries/MaxConcurrentTransfers/MaxPathDepth`；批量目录为客户端递归（逐文件校验）。

### 3.3 端口映射（信道 7）

- 协议：控制 JSON（map_register/result/update/unregister、stream_open/result/window/close）+ 数据帧（streamId/≤16KiB）。
- 数据流：`TunnelStream` 本地 TCP 读→预留发送窗口→发数据帧；收数据→写本地 TCP→回 `stream_window` 额度；窗口上限 256KiB；EOF 发 `stream_close(eof)` 并半关闭，错误/停用/删除主动关闭两侧。
- 限额：16 映射/会话、16 流/映射、64 流/会话两端校验；映射停用/删除关闭监听与活动流。
- 安全：默认回环；非回环监听需客户端 `AllowNonLoopbackListen + AllowedListenHosts + 映射显式授权`；非回环目标需被控端 `AllowNonLoopbackTargets + AllowedTargetHosts + 显式授权`；目标连接 5 秒超时。

### 3.4 WPF 接线

- 远控连接建立后启动三个功能模块（共用连接取消令牌）：剪贴板会话 + 本机剪贴板桥接；文件传输客户端；端口映射客户端（Changed 事件刷新 UI）。
- 剪贴板开关：反映真实状态（默认随设置页开关与策略决定），连接后开启轮询本机文本/PNG 并自动发送（敏感跳过），接收远端内容应用到本机剪贴板；跨账号 Ask 时用本机 MessageBox 确认；关闭时将策略置 Off 停止轮询。
- 文件传输 Popup（避免被原生视频子窗口遮挡）：路径栏/上一级/前往/刷新、列表双击进入目录、下载选中（文件用保存对话框，目录用文件夹对话框并递归）、上传文件/目录（OpenFileDialog/OpenFolderDialog）、覆盖确认、进度条/状态、取消传输（取消令牌触发协议 cancel）。
- 端口映射 Popup：本地端口（0=自动）/目标主机/目标端口/显式非回环授权、添加、映射列表（端点/状态/流与流量统计/错误）、启用停用/删除；设置页可配非回环开关与白名单。
- 设置页新增：剪贴板接收策略（自动/始终允许/始终询问/关闭）、自动发送敏感剪贴板内容（默认关）、端口映射允许非回环与白名单；原有文件传输/剪贴板开关立即持久化并影响会话行为。
- 未实现项（远程命令行、截屏、虚拟屏、关闭显示器、隐私屏、锁键鼠、声音等）继续显示 TODO 占位，未伪造成功状态。

## 4. 构建与验证结果

| 验证 | 环境 | 结果 |
|---|---|---|
| App 交叉编译 | Linux .NET SDK 10.0.100 `dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64` | 0 警告 0 错误 |
| Windows 完整构建 | 8.163.29.60:22266 `.NET SDK 10.0.405` `dotnet build P2PRemote.sln -c Release` | 0 警告 0 错误 |
| SelfTest（Linux） | `dotnet run --project tests/P2PRemote.SelfTest -c Release` | 16/16 PASS（连续多次最终通过；ARQ 丢包用例偶发一次 30s 超时，重跑连续 3 次通过） |
| SelfTest（Windows Session 0） | 同上（--no-build） | 16/16 PASS |
| SelfTest（Windows 交互 Session 1 / laofei） | 临时计划任务运行 SelfTest.dll | 16/16 PASS，`SELFTEST_EXIT=0` |
| ProtocolIT（Linux / Windows） | `ProtocolIT cross-account`（进程内本地桩） | 27/27 PASS `CROSS_ACCOUNT_RESULT PASS` |
| WPF 冒烟（Windows 交互 Session 1） | `P2PRemote.App.exe --smoke-test` | `SMOKE PASS`（Login/Shell/Devices/Settings 4 Tab/ConnectDialog/RemoteWindow），`SMOKE_EXIT=0` |
| WPF 正常启动（Windows 交互 Session 1） | 启动 6 秒存活检查 | `NORMAL_ALIVE=True` |
| 现场清理 | 注销 `P2PFeatVerify`、删除 `C:\tmp\p2p-feat` 与压缩包 | 临时任务/目录/文件均不存在；`P2P-AuthServer`/`P2P-RelayServer`/`P2P-FrpWatchdog` 保持原样，未重启、未改显示设置 |

## 5. 已知问题与后续

1. WPF 端未内置被控端 Agent；真实双机 WPF 控制端 ↔ Host Agent 端到端需后续把 `ClipboardSession/FileTransferHost/PortMappingHost` 接入 Host 进程（策略、共享根目录、白名单/授权界面）。
2. 剪贴板桥接为 600ms 轮询而非 Windows 剪贴板监听链；图片经 WPF 重新编码与远端 PNG 字节不同，回声抑制使用一次性忽略标记；Windows 敏感格式标记读取、图片剪贴板跨端应用未在交互桌面人工验收。
3. 文件传输目录递归由客户端逐文件完成；WPF 暂无拖拽/多任务并发队列；异常断线保留 `.p2premote-part` 需用户后续续传或清理。
4. 端口映射当前仅 TCP；WPF 面板本端监听固定 127.0.0.1（非回环监听仅核心 API 支持）；非回环公网真实连通与高并发长稳未做专项测试。
5. SelfTest 中原有 ARQ 丢包/乱序/重复测试在 Linux 上偶发一次 30s 超时（重跑连续通过）；本次仅在 `ArqConnection` 增加按信道发送串行化（不改变重传/窗口逻辑），后续可进一步排查该测试的偶发不稳定。
6. Windows 联调机 8.163.29.60 硬件编码不可用，本次仅做功能验证，未涉及 DXGI/MFT 硬编硬解与 4K60；服务端 Auth/Relay/frp/看门狗未改动。
