# v0.2.4 发布与打包工作总结

- 日期：2026-12-27
- 角色：客户端开发
- 范围：仅版本发布与打包（版本号、提交、annotated tag、Windows 单文件 exe、隐藏窗口冒烟、Release 准备）；未改业务代码、未改服务端。

## 1. 版本与 Git

- 先 `git checkout main && git pull --rebase origin main`：本地 `main` 与 `origin/main` 一致（`ee55334`）。
- 版本统一（`chore(release): v0.2.4`）：
  - `Directory.Build.props`：`Version` 0.1.0 → 0.2.4
  - `src/P2PRemote.App/P2PRemote.App.csproj`：`Version` 0.2.3 → 0.2.4、`AssemblyVersion`/`FileVersion` 0.2.3.0 → 0.2.4.0
  - `src/P2PRemote.App/ViewModels/SettingsViewModel.cs`：关于页版本兜底 `0.2.2` → `0.2.4`（实际显示取程序集版本，为 `v0.2.4`）
  - 检查脚本/AssemblyInfo/其他版本引用：无其他需要更新的版本号（设计稿中的 0.2.0 为历史设计基线，未改）。
- 版本提交：`7be215e0cb06b0e3f39eb9ae6f694e0c6becde9eb78f5eb00b1c5823b7efa4b3`（`chore(release): v0.2.4`）
- 推送 `main`：`ee55334..7be215e main -> main`（未 force push）。
- Annotated tag：`v0.2.4`（tag 对象 `fb05103116d79dcc9705c7f855c1da851bf13c7133f9a56741df844863cea399`，指向 `7be215e0cb06b0e3f39eb9ae6f694e0c6becde9eb78f5eb00b1c5823b7efa4b3`），已推送。

## 2. 构建

- 发布参数：
  `-c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false`
- 输出目录仅 1 个文件：`P2PRemote.App.exe`（无 pdb/dll）。
- 最终交付产物（Linux 交叉发布，.NET SDK 10.0.100）：
  - 工作区：`/workspace/P2PRemote-ghvtdjcv/P2PRemote.App-v0.2.4.exe`
  - 发布目录副本：`/home/trae/p2p-release/P2PRemote.App-v0.2.4.exe`
  - 大小：`77,774,476` 字节
  - SHA-256：`5c47e5edb2c4ad29372fe1913491a593217f8889258296ab59fe4cfd3bf35f18`
- 另在 Windows 构建机（.NET SDK 10.0.403）用相同参数构建成功，输出仅 `P2PRemote.App.exe`（77,770,273 字节），并先完成一轮隐藏窗口冒烟通过。

## 3. Windows 隐藏窗口冒烟（最终交付产物）

- 环境：`8.163.29.60:22266`，Session 1（用户 `laofei`，`session=1`，Per-Monitor V2 DPI），临时计划任务 `laofei/Interactive` + `Start-Process -WindowStyle Hidden`，后台运行，未弹前台窗口、未接管桌面。
- 测试对象：最终交付 exe（Windows 下载后 SHA-256 校验为 `5C47E5EDB2C4AD29372FE1913491A593217F8889258296AB59FE4CFD3BF35F18`，与交付产物一致）。
- 结果：
  - `P2PRemote.App.exe --smoke-test <log>`：退出码 `0`，日志含 `SMOKE PASS`
  - `P2PRemote.App.exe host --smoke-test <log>`：退出码 `0`，日志含 `HOST_SMOKE PASS` 与 `SMOKE PASS`
- 证据文件：`release-evidence-v0.2.4/`（`smoke-v024.log`、`host-smoke-v024.log`、`final_smoke_exit.txt`、`final_host_smoke_exit.txt`、`done-final.txt`）。
- 测后清理：注销临时计划任务、删除临时防火墙规则、删除 `C:\tmp\p2p-v0.2.4`；删除临时 GitHub 中继分支 `tmp-v024-relay`。

## 4. GitHub Release

- 状态：**未上传**（环境无 GitHub CLI 登录，`gh auth status` 未登录；无 `GH_TOKEN`/`GITHUB_TOKEN`，不伪造上传成功）。
- 已准备：
  - 发布说明：`RELEASE_NOTES_v0.2.4.md`（包含原文：`修复 v0.2.3 LAN 直连回归；WAN/Relay 行为与 v0.2.2 一致；真机双机 LAN 因 GPU 机不可达待补验`）
  - 可直接执行命令（脚本 `publish-release-v0.2.4.sh`）：

```bash
gh release create v0.2.4 P2PRemote.App-v0.2.4.exe \
  --repo Fyanming/P2PRemote \
  --title "v0.2.4" \
  --notes-file RELEASE_NOTES_v0.2.4.md \
  --verify-tag
```

- 登录或设置 Token 后执行上述命令即可创建 Release 并上传资产；tag `v0.2.4` 已在远端。

## 5. 已知问题

- 真机双机 LAN 因 GPU 机不可达未验收，待补验。
- 既有中继大帧限制仍在（同 NAT 强制中继 2560×1600 大帧首帧超时），本次未改。
- Release 资产上传待有 GitHub 凭据后执行。
