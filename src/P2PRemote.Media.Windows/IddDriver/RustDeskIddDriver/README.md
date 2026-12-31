# RustDeskIddDriver（第三方驱动，随 P2PRemote 分发）

- 来源：https://github.com/rustdesk-org/RustDeskIddDriver
- 版本/标签：`build_github_ci_sign_off`（微软正式签名 Release，非 test-sign）
- 许可证：**MS-PL（Microsoft Public License）**，随仓库根 `LICENSE-RustDeskIddDriver` 附全文；允许再分发与修改，保留版权声明即可。
- 发布包 SHA-256：`b6eaf22c75eec71b3c92ddf4eb727a088566c6bb26236bcdc9ced4d2a0593d42`（`RustDeskIddDriver_x64.zip`）
- 本目录文件：`RustDeskIddDriver.inf` / `RustDeskIddDriver.dll` / `rustdeskidddriver.cat`（驱动本体与签名目录）
- P2PRemote 集成：
  - 协议常量/负载构造（纯逻辑）：`src/P2PRemote.Session/Display/RustDeskIddProtocol.cs`（对应上游 `Public.h` / `IddController.c`）
  - Windows 互操作控制层：`src/P2PRemote.Media.Windows/RustDeskIddController.cs`（对应上游 `IddController.c` 的 C# 移植）
  - 驱动安装：管理员权限下 `UpdateDriverForPlugAndPlayDevices`（或 `pnputil /add-driver RustDeskIddDriver.inf /install`）
- 用途：虚拟屏功能（远控独立屏幕 / 隐私增强），详见 `PROTOCOL.md` §7.4。
