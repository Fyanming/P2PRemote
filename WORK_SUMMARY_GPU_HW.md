# GPU 机硬编硬解与 2560x1600@60 验证工作总结（2026-12-26）

## 1. 任务与结论摘要

目标：在 Windows GPU 验证机（8.163.29.60:32322，Ryzen 7 8845H + Radeon 780M，Windows 11 家庭版 10.0.26300，GameViewer 虚拟显示器）上重新验证 P2PRemote 的硬编硬解与 4K60，修掉暴露的问题，并如实记录结果。

结论：

- **硬编已验证通过**：编码器实际选用 `AMDh264Encoder`（HW Async，NV12→H264，`hardware=True`，无回退，DXGI 表面零拷贝输入）。
- **硬解已验证通过（D3D11 DXVA 路径）**：AMD 驱动未注册独立的 H.264 硬件解码 MFT；改为把 D3D11 Device Manager 绑定到 `Microsoft H264 Video Decoder MFT`，其输出 2560x1600 NV12 **DXGI 纹理数组（array=9）**，判定 D3D11 DXVA 硬解生效（`hardware=True`，后端 `D3D11 DXVA`，无回退）。GPU 引擎采样显示 `Video` 引擎均值 33.4%（峰值 40%）、`Compute` 40.4%、进程 CPU 仅约 1.56%（16 逻辑核），佐证硬件执行。
- **2560x1600@60 全链路已验证通过**：硬编+硬解无窗口 10s：**59.4 fps / 39.68 Mbps / 解码均值 4.49 ms / 解码错误 0 / ARQ retrans=0**；窗口预览 10s：**58.1 fps / 38.83 Mbps / 解码均值 4.81 ms / 渲染均值 1.65 ms / 解码错误 0**。
- **4K60 未验证（受限，不写成通过）**：GameViewer 虚拟显示器共 65 个模式，最高 2560x1600（48/60/75/100/120Hz），无 3840x2160；`ChangeDisplaySettingsEx(CDS_TEST)` 对 3840x2160@60/@30 返回 `-2 (DISP_CHANGE_BADMODE)`；未改任何永久显示设置。
- 测完已清理：删除临时计划任务 `P2P-HWTest2`（及历史残留 `P2P-HWTest`）与临时目录 `C:\tmp\p2p-hwtest2`、`C:\tmp\p2p-hwtest`；未重启、未改显示设置、未安装软件；显示保持 2560x1600@120。

## 2. 机器与环境

- 系统：Windows 11 家庭版 10.0.26300；.NET SDK 10.0.405 / 运行时 10.0.16。
- GPU：AMD Radeon 780M Graphics（驱动 32.0.32031.5009，VRAM 4001 MB）；GameViewer Virtual Display Adapter 15.6.5.199。
- 桌面：`\\.\DISPLAY11`，2560x1600@120，缩放 150%。
- 交互会话：**Session 8（用户 LaoFei）**（SSH 为 Session 0 无 DXGI，不符合任务描述的 Session 1；通过临时计划任务 Interactive/LaoFei 在 Session 8 执行）。
- 网络：SSH 经 127.0.0.1:18080 HTTP CONNECT 隧道到 8.163.29.60:32322；无 TTY 密码认证用 `SSH_ASKPASS` + `setsid`。
- 源码在 GPU 机 `C:\tmp\p2p-hwtest2\src` 用本机 SDK + 缓存 NuGet 发布（`C:\tmp\p2p-hwtest2\pub`），已随清理删除。

## 3. 探测结果（probe / probe --types）

- HW 编码器：`AMDh264Encoder`（HW Async，NV12→H264；注册输入 NV12，输出 H264）。
- SW 编码器：`H264 Encoder MFT`（SW Sync）。
- HW 解码器（H264→NV12）：**无独立 MFT**。全部 HW 解码器仅：
  - `AMD MFT MJPEG Decoder`（仅 MJPEG）
  - `AMD D3D11 Hardware MFT Playback Decoder`（注册输入为 MPEG-4 Part 2：MP4S/M4S2/MP4V/DIVX/XVID；激活返回 `REGDB_E_CLASSNOTREG 0x80040154`）
- SW 解码器：`Microsoft H264 Video Decoder MFT`（SW Sync；绑定 D3D11 Device Manager 后 `providesSamples=True`，输出 DXGI NV12 表面）。
- D3D11：`Level_11_1`，DeviceManager 可用；`ID3D11VideoDevice` 20 个解码 profile，含 `H264_VLD_NOFGT`（NV12 支持）。

## 4. 代码改动（工作区 `src/`，已推 main）

| 文件 | 改动 |
|---|---|
| `src/P2PRemote.Media.Windows/MftH264Encoder.cs` | 修复 `MF_MT_FRAME_SIZE` 位布局（高 32 位宽、低 32 位高）；新增 ICodecAPI 码率/GOP/强制关键帧设置；异步硬编输入样本延迟到输出完成后释放；记录各码率模式尝试与失败原因 |
| `src/P2PRemote.Media.Windows/MftH264Decoder.cs` | 修复 `MF_MT_FRAME_SIZE`；硬解两级路径（独立 HW MFT → 系统 MFT + D3D11 Device Manager 的 DXVA 路径，检测 DXGI 表面输出）；保留运行时失败自动回退软件；缓存 DXGI 纹理包装修复 `amdxx64.dll` 访问冲突；`Backend` 属性与日志 |
| `src/P2PRemote.Media.Windows/CodecApi.cs`（新增） | 最小 `ICodecAPI` COM 互操作：IsSupported/IsModifiable/SetValue/GetValue（UInt32/Int32/Bool） |
| `src/P2PRemote.Media.Windows/DpiAwareness.cs`（新增） | 进程 Per-Monitor V2 DPI 感知（避免 150% 缩放下 DXGI 输出被虚拟化为 1707x1067） |
| `src/P2PRemote.Media.Windows/DxgiDesktopCapture.cs` | 构造前调用 `DpiAwareness.EnsurePerMonitorAware()` |
| `src/P2PRemote.Media.Windows/MftProbe.cs` | `--types` 诊断：逐个激活 MFT 打印可用输入/输出类型、注册类型、硬件 URL、D3D 属性；枚举 D3D11 解码 profile 与 NV12 支持；DPI 感知 |
| `src/P2PRemote.Session/RemoteSessionHost.cs` | 按目标 fps 节流（1ms 短等待 + 末尾自旋），避免 120Hz 桌面下无限制超频（90~100fps）导致过载与 60fps 指标失真；修复与硬解并发时的驱动崩溃触发条件 |
| `src/P2PRemote.Client/Program.cs` | `probe --types`；启动调用 DPI 感知；loopback 新增 `--software-encode` / `--software-decode`；回环重复帧 `AcquireTimeoutMs=2ms`；打印解码 `Backend`；capture-test 打印第 1/2/30 帧 BGRA 回读 |
| `README.md` | 新增 4.7 节 GPU 机实测记录，更新顶部验证状态、4.3 步骤、4.4 矩阵与第 5 节限制说明，明确区分已验证与未验证 |

暴露并修复的核心问题：

1. **`MF_MT_FRAME_SIZE` 宽高写反**：此前 2560x1600 被声明为 1600x2560，导致编码器 DXGI 表面输入 `E_FAIL`、解码输出 1600x2560 转置表面并引发 `amdxx64.dll` 崩溃；修复后编码器 DXGI 零拷贝输入成功、解码输出 2560x1600。
2. **AMD 无独立 H.264 硬解 MFT**：新增 D3D11 Device Manager 绑定系统 H.264 解码 MFT 的 DXVA 路径，并以 DXGI 表面输出作为硬解生效判据，保持失败自动回退软件。
3. **DXGI 解码表面包装生命周期**：修复运行数秒后 `amdxx64.dll` 偏移 `0x12478b` 的 `0xC0000005` 访问冲突。
4. **异步硬编输入样本生命周期**：`ProcessInput` 后延迟到输出完成再释放输入样本，避免驱动异步读取已释放的 DXGI 表面。
5. **DPI 感知缺失**：150% 缩放下曾出现 DXGI 输出报告为 1707x1067/1706x1066。
6. **帧率节流与 60fps 稳定**：原先 120Hz 桌面下无限超频到 80~100fps；调整节流与重复帧超时后稳定在 58~59.5 fps。

## 5. 实测数据（Session 8）

| 测试 | 结果 |
|---|---|
| vp-test | 通过；BGRA/NV12 往返与 VideoProcessor 转换均值正常 |
| capture-test（60 帧/6s） | exit 0；2560x1600@60，60 帧/216~449 ms（无节流 ≈133~277 fps）；第 1 帧 BGRA 回读 `Y mean=0.0`（AMD 驱动 DuplicateOutput 后首帧空表面），第 2 帧 `Y mean=93.1`、第 30 帧 `91.3` |
| loopback 硬编+硬解 无窗口 10s | exit 0；收/解/渲=598/597/597，解码错误 0；**59.4 fps，39.68 Mbps，解码均值 4.49 ms**；编码器 `AMDh264Encoder`（硬件=True，回退=无）；解码器 `Microsoft H264 Video Decoder MFT [D3D11 DXVA]`（硬件=True，回退=无）；ARQ retrans=0/invalid=0 |
| loopback 硬编+硬解 窗口 10s | exit 0；收/解/渲=584/583/583，解码错误 0；**58.1 fps，38.83 Mbps，解码均值 4.81 ms，渲染均值 1.65 ms** |
| loopback 仅硬编（软解）12s | exit 0；61.2 fps，40.85 Mbps，解码均值 9.73 ms；编码器 AMDh264Encoder 硬编 |
| loopback 仅硬解（软编）12s | exit 0；101.1 fps（节流前版本），11.06 Mbps，解码均值 7.89 ms；解码器 `[D3D11 DXVA]` 硬解 |
| loopback 全软件 10s | exit 0；49.1 fps，5.03 Mbps，解码均值 9.91 ms |
| 码率 5 Mbps 目标 6s | 实测 8.49 Mbps；目标 20 Mbps 时实测 39.68 Mbps；AMD RateControlMode `IsModifiable=E_NOTIMPL`、`SetValue=0x80040314`，MeanBitRate/GOP 可设置但实际码率约为目标 1.7~2 倍 |
| GPU 引擎采样（12s） | GPU `Video` 引擎 avg 33.4%/max 40%，`Compute` 40.4%，`3D` 5.1%，`Copy` 1.5%；进程 CPU 1.56%（16 逻辑核） |
| SelfTest | Windows GPU 机重跑 10/10 通过（首次运行 1 项 ARQ 丢包/乱序/重复超时，重跑通过，未改 Transport）；Linux 本地 10/10 通过 |
| 4K60 | **未验证/受限**：虚拟显示器最高 2560x1600，无 3840x2160；CDS_TEST 3840x2160@60/@30 返回 -2（DISP_CHANGE_BADMODE） |

## 6. 已验证通过 / 未验证或受限

**已验证通过**

- 硬编：`AMDh264Encoder` 实际生效（非仅枚举），DXGI 表面零拷贝输入，无回退。
- 硬解：`Microsoft H264 Video Decoder MFT` + D3D11 Device Manager 的 DXVA 路径实际生效（输出 DXGI NV12 表面），无回退。
- 2560x1600@60 全链路（DXGI 抓屏 → GPU NV12 → 硬编 → ARQ 信道 1 UDP 回环 → DXVA 硬解 → D3D11 渲染）：无窗口 59.4 fps、窗口 58.1 fps，10s 多次运行通过，0 解码错误。
- GPU Video/Compute 引擎活跃，CPU 占比低；软件路径与 `/--software-encode`、`--software-decode` 隔离测试均通过。
- Linux/Windows SelfTest 通过；README 记录已如实区分。

**未验证 / 受限（不写成通过）**

- **4K60 全链路**：本机虚拟显示器无法设置 3840x2160；未做 4K 桌面实测。
- **长时间稳定性**：仅 10~12s 多次运行，未验证分钟/小时级；AMD 驱动 `amdxx64.dll` 崩溃在修复后未复现，但未做长稳测试。
- **真实网络/中继带宽**：2560x1600@60 与 4K 视频流经公网 Punch/Relay 的带宽与时延未测。
- **AMD 硬件编码码率控制**：实际码率约 1.7~2 倍目标值，RateControlMode 不可修改。
- **硬解表面零拷贝渲染**：当前仍回读 CPU NV12 再上传渲染（4.5ms 含回读）；4K60 前需改为零拷贝。
- **强制关键帧**：ICodecAPI ForceKeyFrame 已接线但未单独触发验证（使用默认 2s GOP）。
- **硬件失败自动回退**：本机硬件均成功，未自然触发回退；由 `--software-only` 与旧 Intel 机回退路径覆盖验证。
- **会话号差异**：任务说明为 Session 1，本机实际登录会话为 Session 8（LaoFei），测试在 Session 8 执行。

## 7. 清理与交付

- GPU 机：删除临时计划任务 `P2P-HWTest2`、历史残留 `P2P-HWTest`；删除临时目录 `C:\tmp\p2p-hwtest2` 与 `C:\tmp\p2p-hwtest`；无残留 `P2PRemote.Client` 进程；显示保持 `2560x1600@120`。
- 仓库：源码改动、`README.md`（4.7 节）与本文档；提交并推送 `main`。
