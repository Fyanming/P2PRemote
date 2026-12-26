# P2PRemote 客户端 WPF UI 落地 — 工作总结（2026-12-26）

## 1. 完成范围

| 任务项 | 状态 | 产出/说明 |
|---|---|---|
| 设计基线入仓 | 完成 | 完整复制 `/home/trae/p2premote-design-baseline/design/` 到仓库 `design/`（DESIGN_SPEC.md、5 个 HTML、tokens/app/doc CSS、app.js、壁纸与预览图），作为实现与评审依据 |
| 新建 WPF 工程 `src/P2PRemote.App` | 完成 | .NET 10 (`net10.0-windows`)、`UseWPF`、自包含 win-x64；已加入 `P2PRemote.sln` |
| Token / 控件资源字典 | 完成 | `Resources/Tokens.xaml`（对照 tokens.css 的色板/字体/圆角/阴影/时长）、`Resources/Icons.xaml`（1.7px 线性图标）、`Resources/Controls.xaml`（按钮状态机、输入框、开关、分段/胶囊/比例卡、TabItem、卡片） |
| 登录/注册页 | 完成 | 左右分栏视觉、壁纸叠卡、账号/密码校验与错误抖动、密码显示切换、30 天免登录、注册模式、跨账号入口（登录后自动打开设备码弹窗）；真实调用 `AuthClient.LoginAsync` / `RegisterAsync`，登录后自动创建/绑定本机设备并拉取设备列表 |
| 设备列表页 | 完成 | 侧栏设备/全部设备/远程协助/设置；主卡壁纸 + 进入桌面 CTA + 六项功能条；本机设备码展示/复制 + 同账号其他设备卡片 + 筛选 + 空态；真实调用刷新设备列表；跨账号「设备码 + 密码」弹窗（9 位自动分组、模式控制/观看、校验、错误提示，密码交给 `ConnectionNegotiator` 取票鉴权） |
| 远控窗口 | 完成（最小闭环） | 独立沉浸窗口；真实发起 `ConnectionNegotiator.ConnectAsync`（同账号免密 / 跨账号密码自动取票、打洞→中继回退）；成功后在原生子窗口创建 `D3D11VideoRenderer` 接收并渲染 `RemoteSessionController` 解码帧，实时显示 RTT/帧率，失败按 `ConnectionAuthorizationException` 分类给出中文提示与重试；顶部工具栏：控制/观看切换、控制中心、固定、全屏、最小化、关闭；控制中心一级菜单 + 右侧子菜单（显示屏/画质/声音/安全/外设/工具/更多），画质子菜单含分辨率、缩放、帧率（4K 禁 120）、画质模式；沉浸自动隐藏（2.2s，顶部 28px 唤出）；会话胶囊/网络胶囊/Toast/占位面板使用独立 Popup，避免原生视频子窗口 airspace 遮挡 |
| 设置页 | 完成 | 四个 Tab：显示与画质（分辨率比例卡、缩放、帧率、画质、硬件加速 + 实时预览联动）、远控与安全（连接与协助、远控体验开关、网络卡片展示认证/打洞/中继端点与选路策略）、快捷键、关于；设置持久化到 `%LocalAppData%\P2PRemote\settings.json` |
| 动效 | 完成 | 按钮 hover 上浮 1px / press scale .975、壁纸 CTA hover 变白底上浮 2px、图标按钮 press .92、卡片 hover 上浮 4px + 壁纸 1.055 缓慢放大、主卡壁纸 hover 1.018、弹窗/抽屉/控制中心/Toast 入场动画、侧栏激活条、页面切换淡入位移、登录错误抖动 |
| 构建验证 | 完成 | Linux 本地编译 App（`-r win-x64`）0 警告 0 错误；Windows 工具链（8.163.29.60）构建完整解决方案 0 警告 0 错误；`--smoke-test` 运行时冒烟通过（全部视图 + 4 个设置 Tab + 连接弹窗 + 远控窗口/控制中心/占位面板）；正常启动存活验证通过；`P2PRemote.SelfTest` 全部通过 |
| 后端未实现能力 | 按约定占位并标注 TODO | 见第 4 节；均不伪造成功状态，点击展示明确占位说明或 TODO 提示 |

## 2. 主要文件

```text
design/                                          设计基线（自 /home/trae/p2premote-design-baseline/design 复制）
src/P2PRemote.App/P2PRemote.App.csproj           WPF 工程（net10.0-windows，SelfContained，win-x64，Version 0.2.0）
src/P2PRemote.App/App.xaml(.cs)                  应用入口、资源合并、会话恢复、--smoke-test 冒烟入口
src/P2PRemote.App/Resources/Tokens.xaml          颜色/画笔/渐变/字体/圆角/阴影/时长 tokens
src/P2PRemote.App/Resources/Icons.xaml           线性图标 Geometry 与 IconPath 样式
src/P2PRemote.App/Resources/Controls.xaml        按钮/输入框/开关/分段控件/比例卡/TabItem/卡片/复选框样式与动效
src/P2PRemote.App/Infrastructure/                ObservableObject、RelayCommand/AsyncRelayCommand、Converters、PasswordBox/TextBox 附加属性、NativeScreen
src/P2PRemote.App/Models/                        AppSettings、AccountSession、DeviceModel
src/P2PRemote.App/Services/                      SessionStore、SettingsService、AuthService、ToastService、RemoteVideoRenderer
src/P2PRemote.App/ViewModels/                    MainViewModel、LoginViewModel、ShellViewModel、DevicesViewModel、SettingsViewModel、RemoteViewModel、RemoteRequest
src/P2PRemote.App/Views/                         MainWindow、LoginView、ShellView、DevicesView、SettingsView、RemoteWindow
src/P2PRemote.App/Controls/                      ToastHost、WindowButtons
src/P2PRemote.App/Assets/Wallpapers/             设计基线演示壁纸（卡片/登录/晨曦预览占位）
```

## 3. 关键实现说明

- **MVVM**：View 仅做布局与少量视图级行为（窗口拖拽、动画、远程原生子窗口定位），业务状态/命令均在 ViewModel；服务层封装 Auth、会话存储、设置、Toast、视频渲染。
- **登录→设备列表→发起远控→远控主界面闭环**：
  - 登录成功后调用 `AuthService.RefreshDevicesAsync()` 获取设备并进入 Shell；`AuthService` 在登录/恢复时用 `CreateDeviceAsync` 保证本机设备身份（`device_id/device_secret`）并持久化会话。
  - 同账号卡片/功能条「远程控制 / 远程观看」直接打开 `RemoteWindow`；跨账号弹窗校验 9 位设备码与 6–128 位密码后打开 `RemoteWindow` 并携带密码，远端通过 `ConnectionNegotiator.ConnectAsync(..., connectionPassword)` 取票、携带 ticket、被拒自动重取重试。
  - `RemoteViewModel` 建立 ARQ 后创建 `MftH264Decoder`（按设置硬解优先/回退）与 `RemoteSessionController`，用 `RemoteVideoRenderer` 在 `RemoteWindow` 的原生子窗口中懒创建 `D3D11VideoRenderer` 呈现 NV12 帧；首帧成功后显示视频并隐藏占位；失败/断流展示错误卡片与重试。
  - 连接类型（P2P 直连 / 中继转发）从 `ConnectionNegotiator` 日志解析；延迟取自 `ArqConnection.Stats.RttMs`；帧率取自渲染器统计；不伪造码率（网络胶囊暂不显示 Mbps）。
- **设计还原**：颜色、圆角、阴影、渐变、字体全部走 `Tokens.xaml`；按钮统一状态机；壁纸卡片 `Stretch=UniformToFill` + 顶部/底部渐变遮罩；页面切换与弹层按规范时长/缓动。
- **设备卡片壁纸**：当前服务端暂无壁纸上报接口，按设备码确定性映射到 `Assets/Wallpapers/wallpaper-*.jpg` 内置占位（设置页开关关闭时回退品牌渐变）；代码中标注 `TODO(壁纸服务)`，待服务端壁纸接口就绪后替换为真实被控端壁纸缓存。
- **在线状态**：服务端未暴露设备在线查询接口，非本机设备初始显示「同账号」（不伪造在线），发起连接成功标记在线、网络/打洞失败标记离线；跨账号协助在连接建立前不展示对方壁纸/设备信息。
- **窗口**：自绘标题栏 + `WindowChrome`（ResizeBorderThickness 6，Win11 DWM 圆角）；登录 1240×790、主窗口 1280×860；远控窗口 1280×800 独立沉浸式。

## 4. 占位 / 待接入（均标注 TODO，不伪造功能）

| 能力 | UI 入口 | 当前行为 |
|---|---|---|
| 输入注入（键鼠/快捷键/鼠标模式） | 远控 外设 子菜单、控制模式切换 | 可切换控制/仅观看会话标记；注入信令未接入，切换时 Toast 明确提示 TODO |
| 文件传输 | 设备页功能条/抽屉、远控 工具→文件传输 | 打开占位抽屉/面板（说明需要 ARQ 文件流、分块、断点续传），不创建队列、不读写文件 |
| 远程命令行 | 设备页功能条/终端弹窗、远控 工具→远程命令行 | 打开占位终端说明面板，输入禁用，不执行命令、不伪造回显 |
| 剪贴板同步 | 远控 安全→剪贴板同步 | 开关点击提示 TODO 并保持关闭 |
| 端口映射（信道 7） | 远控 工具→端口映射 | 打开占位面板（后续客户端功能任务已接线真实信道 7 面板） |
| 虚拟屏 / 关闭被控显示器 | 设备页功能条、远控 显示屏 子菜单、设置页策略开关 | 点击提示 TODO；不会伪造开启角标或假成功 |
| 声音传输 / 静音 / 隐私屏 / 锁定键鼠 | 远控 声音 / 安全 子菜单 | 开关点击提示 TODO 并保持关闭 |
| 分辨率 / 帧率 / 画质码流重新协商 | 远控 画质子菜单、设置页应用 | 本地/会话偏好记录并更新顶部信息，Toast 说明重新协商待控制信道接入 |
| 缩放实际视频画面缩放 | 远控 画质子菜单、设置页 | 记录偏好；原生视频表面缩放待接入 |
| 截取远程屏幕 | 远控 工具 | 占位面板（当前未保留可导出 RGB 帧缓冲） |
| 快捷键录制 / 通知 / 收藏 / 连接记录 / 重命名设备 / 找回密码 / 更新服务 | 对应入口 | Toast 或占位面板明确 TODO |
| 壁纸服务端同步 / 壁纸接口 | 设备卡片、设置页开关 | 内置演示壁纸占位，关闭开关回退品牌渐变 |
| 设置账号级同步 | 设置页 | 目前仅本机 `settings.json` 持久化，账号同步待服务端支持 |

## 5. 构建与验证结果

环境：Linux 沙箱本地 .NET SDK 10.0.100（`/home/trae/dotnet/dotnet`）；Windows 构建机 `8.163.29.60`（SSH 22266，经 127.0.0.1:18080 HTTP CONNECT 代理；.NET SDK 10.0.403）。

- Linux：`dotnet build src/P2PRemote.App/P2PRemote.App.csproj -c Release -r win-x64` → **0 警告 0 错误**。
- Windows：`dotnet build P2PRemote.sln -c Release` → **0 警告 0 错误**（Transport/Video/Media.Windows/Session/Client/App/SelfTest/ProtocolIT 全部通过）。
- Linux：`dotnet run --project tests/P2PRemote.SelfTest -c Release` → 全部自测通过（与改动前一致）。
- Windows 运行时冒烟（`P2PRemote.App.exe --smoke-test C:\tmp\smoke.log`）→ **SMOKE PASS**：LoginView、ShellView/DevicesView、SettingsView 4 个 Tab、ConnectDialog、RemoteWindow（含控制中心/占位面板/模式切换）全部实例化并完成布局，未出现缺失资源或绑定/模板异常。
- Windows 正常启动验证：启动 App 5 秒进程仍存活（`APP_ALIVE_OK`），无启动崩溃。

> 说明：Windows 构建机为 Session 0 无交互桌面，无法做真实桌面视觉验收与真实鼠标/GPU 渲染验收；已通过冒烟测试覆盖 XAML 解析/资源/布局。视觉核对需在交互桌面会话中人工确认。

## 6. 已知问题与后续

1. **真实视频渲染未与真实被控端联调**：远控窗口会真实发起打洞/中继连接，但当前 App 尚未内置被控端 Agent，因此端到端视频画面需配合后续 Host 客户端/Agent 验证；`RemoteVideoRenderer` 的 D3D11 原生子窗口方案在冒烟中未进入渲染路径，需在交互桌面 + 被控端在线时回归首帧显示、窗口缩放、全屏、4K60 性能。
2. **在线状态与设备信息**：服务端 GET /api/device 只返回 device_id/created；在线状态、系统/分辨率信息需服务端/被控端上报能力；当前用「同账号」胶囊标识，连接后更新在线/离线。
3. **壁纸来源**：待服务端提供壁纸同步接口后，按 DESIGN_SPEC §5 实现 1600×900 JPEG 上传/缓存/本地 LRU，并移除内置演示壁纸映射。
4. **占位功能接入顺序建议**：输入注入（配合 Host Agent）→ 控制信道扩展（分辨率/帧率/画质/剪贴板/虚拟屏/关闭显示器）→ 文件流 → shell → 端口映射 → 壁纸服务。
5. **WPF 缩放**：画质缩放目前为偏好记录；原生子窗口不支持 WPF 变换，后续可用 D3D11 viewport/swapchain 缩放或切换到 D3DImage 合成实现。
6. **会话恢复与设置联动**：登录后设备列表通过额外一次 `GET /api/device` 拉取；设置修改仅在下次发起远控/应用时生效，账号同步待服务端。
7. **未改动服务端**；未改动现有 Transport/Video/Session 行为（仅新增 App 工程并接入既有 API）。
