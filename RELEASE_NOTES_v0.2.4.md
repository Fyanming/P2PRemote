# v0.2.4

修复 v0.2.3 LAN 直连回归；WAN/Relay 行为与 v0.2.2 一致；真机双机 LAN 因 GPU 机不可达待补验

## 修复内容

- `a3a54ee` fix(client): restore same-account LAN direct on shared endpoint (v0.2.3 regression)
  - 修复 v0.2.3 常驻端点复用后同账号免密 LAN 直连丢失 `AccountToken` 的回归。
  - 范围仅客户端 Session 模块与测试，未改服务端、未改 UI。
- `ee55334` docs: add v0.2.3 LAN direct regression fix work summary
- `7be215e` chore(release): v0.2.4（版本号统一为 0.2.4）

## 测试结论

- LAN 三版对照通过（v0.2.2 / v0.2.3 / v0.2.4 修复）。
- WAN / Relay 行为与 v0.2.2 一致，无新回归。
- 真机双机 LAN 因 GPU 机不可达未验收，待补验。
- 既有中继大帧限制未变：同 NAT 强制中继 2560×1600 大帧首帧超时属既有吞吐/首帧限制，不在本次修复范围内。

## 安装包

- 文件：`P2PRemote.App-v0.2.4.exe`（Windows x64 单文件自包含）
- 大小：77,774,476 字节
- SHA-256：`5c47e5edb2c4ad29372fe1913491a593217f8889258296ab59fe4cfd3bf35f18`
- 构建参数：`-c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false`

## 冒烟验证

Windows `8.163.29.60:22266` Session 1（laofei），隐藏窗口后台运行，未接管桌面：

- `P2PRemote.App.exe --smoke-test <log>`：退出码 0，日志含 `SMOKE PASS`
- `P2PRemote.App.exe host --smoke-test <log>`：退出码 0，日志含 `HOST_SMOKE PASS` 与 `SMOKE PASS`
