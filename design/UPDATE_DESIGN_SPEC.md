# P2PRemote 客户端自动更新 · 视觉与交互规范

| 项目 | 内容 |
| --- | --- |
| 版本 | v1.1（增量规范，向后兼容 v1.0 基线） |
| 日期 | 2026-12-28 |
| 适用 | P2PRemote 桌面客户端（WPF / .NET 10 自包含，Windows 优先） |
| 对齐实现 | commit `2756bc3`（分支 `trae/agent-cd2b71290659e64d`）的 `SettingsView.xaml`、`SettingsViewModel.cs`、`RemoteWindow.xaml`、`RemoteViewModel.cs` |
| 设计基线 | `design/DESIGN_SPEC.md` v1.0、`design/assets/css/tokens.css`、`design/update.html`、`design/remote-update.html` |
| 视觉参照 | 网易 UU 远程（冷调浅灰蓝底、墨黑主行动、蓝色聚焦、琥珀警示、玻璃胶囊） |
| 交付人 | UI 设计师（远控开发团队） |
| 状态 | 可落地规范 + 高保真原型 + XAML 片段；未改动任何业务逻辑代码 |

> 范围说明：本规范只定义**界面视觉、交互状态、动效参数与落地映射**。协议、状态机、升级流程、灰度/强制判定、远控暂停/重连逻辑均以现有实现与 `design/CLIENT_AUTO_UPDATE_ARCH.md` 为准，本文件不新增或修改业务语义。文中涉及的新增只读属性仅用于 UI 阶段展示（见 §4.3）。

---

## 0. 交付物与阅读顺序

| 文件 | 作用 | 读者 |
| --- | --- | --- |
| `design/UPDATE_DESIGN_SPEC.md` | 本文件：更新页 9 状态、按钮动效、远控横幅 3 形态、层级关系、落地映射与自检 | 全员 |
| `design/update.html` | 高保真可交互原型：设置第 5 Tab「软件更新」，底部可切换 9 种状态并模拟检查 / 下载 / 校验 / 就绪 / 安装 / 跳过 / 重试 | 客户端、产品、评审 |
| `design/remote-update.html` | 高保真可交互原型：远控窗口三形态横幅 + 恢复成功 + 与断线错误卡片对照 | 客户端、产品、评审 |
| `design/assets/css/update.css` | 更新页与横幅的成品样式（只消费 `tokens.css` 与 `app.css` 共享组件） | 前端 / 客户端对照 |
| `design/assets/js/update.js` | 原型状态切换与流程模拟（仅原型用，不进入产品） | 评审 / 客户端对照 |
| `design/assets/css/tokens.css` | 仅追加 11 个更新专用变量 + `--z-update-banner: 56`（向后兼容） | 开发直接复用 |
| `design/xaml/UpdatePage.xaml` | **可直接合并**的 WPF ResourceDictionary：`UpdateTabTemplate`（双栏更新页）+ 进度条 / 步骤条 / 徽标样式 | 客户端开发 |
| `design/xaml/RemoteUpdateBanner.xaml` | **可直接合并**的 WPF ResourceDictionary：`RemoteUpdateBannerTemplate`（三形态横幅 + 进出场 Storyboard） | 客户端开发 |

**阅读顺序**：本文件 §1 → §2（更新页）→ §3（远控横幅）→ §4（XAML 落地）→ §5（一致性与影响）→ 打开两个 HTML 原型逐状态走查。

**原型使用说明**：
- `update.html` 默认展示「可更新」，也可用 `?state=` 直达：`checking / uptodate / available / downloading / verifying / ready / installing / failed / forced / graymiss / skipped`。
- `remote-update.html` 默认展示「被控端更新 · 下载 68%」，可用 `?state=` 直达：`none / local-download / local-verify / local-restart / peer-download / peer-restart / reconnect / success / error`。
- 两个页面底部深色「原型状态」条**仅用于设计评审，不属于产品 UI**，落地时不要实现。
- 原型中的版本号、更新说明、下载大小（75.0 MB / 78.2 MB）、时间、设备名为演示数据；正式版全部来自真实绑定（见各状态绑定列）。

---

## 1. 设计定位与基线承接

### 1.1 UU 远程视觉语言的延续

| 维度 | 基线做法（DESIGN_SPEC v1.0） | 更新功能的落法 |
| --- | --- | --- |
| 页面底色 | 冷调浅灰蓝窗口底 `#F0F5F8` + 近白内容面板 `#F8FBFD` | 不新增背景色；更新页直接复用设置页内容面板与卡片白底 `#FFFFFF` |
| 主行动 | 墨黑 `#242424` 圆角按钮，hover 上浮 1px、press `scale(.975)` | 检查 / 立即更新 / 重试统一用 `.btn--ink`；「跳过 / 检查更新」用次级按钮，不抢主行动 |
| 蓝色语义 | `#3A7BFC` 仅给焦点、选中、开关、链接、进度 | 仅用于进度条、步骤当前态、当前版本徽标、聚焦环；不做大面积底色 |
| 绿色语义 | `#2ED63B / #18B92A` 仅给在线与完成态 | 仅用于「已是最新 / 已就绪 / 校验通过 / 恢复成功」 |
| 琥珀语义 | `#FFB200 / #B27B00 / #FFF6DE` 提醒与警示 | **强制更新**专用（顶部 3px 强调条 + 琥珀徽标 + 锁图标 + 说明条）；普通提醒不使用 |
| 红色语义 | `#E5484D / #CC3B40 / #FDECEC` 错误与危险 | 仅用于更新失败重试、断线错误卡片 |
| 玻璃材质 | 只用于覆盖在内容 / 壁纸之上的层 | 远控更新横幅是覆盖在视频之上的胶囊，使用深色玻璃 `rgba(12,19,31,.76)` + `blur(20px)`，与网络胶囊同族 |
| 动效 | 只动 `transform / opacity`；hover -1px、press .975、面板 240ms；遵循 `prefers-reduced-motion` | 完全沿用；新增的只有进度条 width 过渡、不确定态扫光、旋转指示与检查环 |

### 1.2 四条约束（更新场景专属）

1. **更新页是正式设置页，不是弹窗/提示框**：与第 1/2 Tab 相同的双栏设置页结构、标题、Tab 行、白色分组卡；不做居中 Modal、不用 MessageBox、不铺半透明遮罩。
2. **强制更新与可选更新一眼可分，但不制造恐慌**：强制更新用琥珀顶部条 + 锁 + 徽标 + 不可跳过说明 + 不出现「跳过」；错误才用红色。
3. **远控横幅只报状态、不遮挡操作、不冒充断线**：顶部居中悬浮胶囊，避开左上会话胶囊；更新/暂停/重连期间绝不显示断线错误卡片；超时后才让位给错误卡片。
4. **文本状态优先于动效**：所有状态都有明确的标题 + 描述 + 徽标文本；动画停止（reduced-motion / 渲染降级）时信息不丢失。

---

## 2. 更新页规范（设置 › 第 5 Tab「软件更新」）

### 2.1 布局结构

**位置**：设置页第 5 个 Tab（顺序：显示与画质 / 远控与安全 / 快捷键 / 关于 / **软件更新**），使用现有 `DesignTabItem`，选中态底部 22×2.5px 蓝条不变。

**内容容器**：与 Tab 1 相同的双栏设置栅格，最大宽 1220，左列主内容、右列信息卡（sticky）。

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│ 设置                                                     ⓘ 设置说明           │
│ 偏好会自动保存并同步到当前账号，下次远控自动生效。                                │
│ 显示与画质   远控与安全   快捷键   关于   [软件更新]           ← 22×2.5 蓝条     │
│ ──────────────────────────────────────────────────────────────────────────── │
│ ┌─────────────────────────────────────────────────────┐  ┌──────────────────┐ │
│ │ [48]  徽标行                                         │  │  Logo P2PRemote  │ │
│ │ 图标  20px 状态标题                       [主按钮]    │  │  当前版本 v0.2.4 │ │
│ │       12.5px 状态描述                     [次按钮]    │  │ ──────────────── │ │
│ │       [当前版本][渠道 stable] 上次检查 …             │  │ 当前版本 / 最新版 │ │
│ │ ─────────────────────────────────────────────────── │  │ 渠道 / 上次检查   │ │
│ │ 提示条（强制 / 失败 / 就绪 / 灰度，按状态出现）        │  │ 更新服务 URL      │ │
│ │ ─────────────────────────────────────────────────── │  │ 最低兼容（强制时） │ │
│ │ 步骤条 ①下载 ─ ②校验 ─ ③安装                         │  │ HTTPS 安全说明条  │ │
│ │ 大号进度 42% / 状态文字        明细 / 速度             │  └──────────────────┘ │
│ │ ████████████░░░░░░░░░░ 8px 进度条                     │  ┌──────────────────┐ │
│ └─────────────────────────────────────────────────────┘  │ 更新前须知         │ │
│ ┌─────────────────────────────────────────────────────┐  │ 远控不中断         │ │
│ │ 📄 更新说明                       [v0.2.5] [版本徽标]  │  │ 校验后安装         │ │
│ │ ┌ BgSubtle r10 正文区（最大高 264，可滚动）─────────┐ │  │ 失败可回滚         │ │
│ │ │ 更新内容 / 兼容性 ……                              │ │  └──────────────────┘ │
│ │ └──────────────────────────────────────────────────┘ │                        │
│ │ 🔒 安全说明                                          │                        │
│ └─────────────────────────────────────────────────────┘                        │
└──────────────────────────────────────────────────────────────────────────────┘
```

**栅格与尺寸**

| 项 | 取值（DIP） | 说明 |
| --- | --- | --- |
| 内容最大宽 | 1220 | 与 Tab 1/3/4 一致 |
| 栅格列 | `minmax(0, 1.56fr) / 16px / minmax(300px, .94fr)` | WPF：`1.56* / 16 / 0.94* MinWidth=300`；1280 窗口下约 609 / 367 |
| 列内间距 | 14 | 卡片纵向间隔 |
| 顶部距 Tab 行 | 18 | `TabControl` 内容上边距（现有 `DesignTabContent` 18） |
| 卡片内边距 | 主状态卡 `22,20,22,20`（顶部含 3px 强制条时内容再下移 14）；更新说明卡 `18,16,18,18`；侧栏卡 `16,16,18,18` | 比 Tab 1 的设置卡（14,12）稍宽松，强化「正式页面」感 |
| 响应式 | ≤1180px 单列，侧栏卡下移并取消 sticky | 与设置页断点一致 |
| 最小内容宽 | 主列 ≥ 420 时保持按钮与标题同行；更窄时操作区换行至标题下方 | 见 `update.css` `@media (max-width:760px)` |

### 2.2 设计取值表

#### 色彩

| 用途 | 值 / Token |
| --- | --- |
| 卡片底 / 描边 / 分割 | `#FFFFFF` / `--line #E4EBF0` / `--line #E4EBF0` |
| 卡片阴影 | `0 1px 2px rgba(20,41,68,.04), 0 6px 18px rgba(20,41,68,.05)` |
| 标题 / 正文 / 次级 / 辅助 | `--ink-900 #18181A` / `--text-2 #5A6672` / `--text-3 #6E7A86` / `--text-4 #9AA5AF` |
| 主按钮 | 底 `--ink-800 #242424`，hover `#131416`，press `#0C0D0E`，字 `#FFFFFF` |
| 次级按钮 | 底 `#FFFFFF`，描边 `--line-2 #D8E0E7`，hover 描边 `--line-3 #C8D2DC` + 底 `#FBFDFE`，press 底 `#F4F8FB` |
| 品牌（进度 / 当前版本 / 聚焦） | `--brand-500 #3A7BFC`、`--brand-600 #2C6BF2`、`--brand-700 #0B55CC`、`--brand-50 #EDF4FF` |
| 进度条资源 | 轨道 `#EAF0F5`（`--update-track`）、填充 `#3A7BFC → #5D93FF`（`--update-fill → --update-fill-end`） |
| 成功（已最新 / 已就绪 / 校验通过） | 底 `--online-soft #E8FAEB`，图标/字 `--online-600 #18B92A`，徽标字 `#129B22` |
| 强制更新（警示） | 底 `--warn-soft #FFF6DE`，字/图标 `--warn-ink #B27B00`，顶部条 `#FFB200 → #FFD166`，描边 `rgba(255,178,0,.34)` |
| 失败 | 底 `--danger-soft #FDECEC`，图标 `--danger #E5484D`，标题/重点字 `--danger-600 #CC3B40`，描边 `rgba(229,72,77,.30)` |
| 中性提示条 | 底 `--bg-subtle #F3F7FA`，描边 `--line`，字 `--text-2`，图标 `--text-3` |
| 就绪 / 信息提示条 | 底 `--brand-50 #EDF4FF`，描边 `rgba(58,123,252,.16)`，字 `#47649C` |
| 侧栏安全条 | 底 `--brand-50`，图标 `--brand-500`，字 `#47649C` |

#### 字体与字号

| 角色 | 字号 / 行高 | 字重 | 字距 / 字体 | 示例 |
| --- | --- | --- | --- | --- |
| 状态主标题 | 20 / 28 | 700 | -0.015em，`--font-display` | 发现新版本 v0.2.5 / 更新失败 |
| 卡片标题 | 14 / 22 | 680 | -0.005em | 更新说明 / 更新前须知 |
| 状态描述 | 12.5 / 20 | 450 | 0 | 新版本 v0.2.5 可用，大小 75.0 MB。 |
| 提示条正文 | 11.5 / 17 | 450–550（强调 620） | 0 | 强制更新不可跳过…… |
| 徽标 / 胶囊 | 11 / 14 | 650 | 0 | v0.2.4 / 渠道 stable / 强制更新 · 不可跳过 |
| 正文（更新说明） | 12.5 / 20 | 450（小标题 13 / 680） | 0 | 更新内容列表、兼容性 |
| 说明脚注 | 11 / 16 | 450 | 0 | 更新说明来自 HTTPS 清单…… |
| 侧栏信息行 | 标签 12 / 值 12 | 标签 450 / 值 550–650 | 值右对齐，`tabular-nums` | 当前版本 / v0.2.4 |
| 大号进度 | 28 / 32 | 700 | -0.03em，`--font-mono`，`tabular-nums` | 42% |
| 进度明细 | 11.5 / 16 | 500 | `--font-mono`，`tabular-nums` | 31.5 / 75.0 MB · 4.8 MB/s |
| 步骤标签 | 12 / 16 | 600–660 | 0 | 下载 / 校验 / 安装 |
| 按钮 | 13 / 18 | 600 | 0 | 立即更新 / 跳过本次 / 重试 |
| 导航 / Tab / 页面标题 | 沿用基线：设置标题 24/730、Tab 13.5/550–680 | — | — | 设置 |

> 数字（版本号、百分比、体积、速度、时间）一律 `tabular-nums`；版本号与 URL 用等宽字体。

#### 间距（4pt 栅格）

`4 / 6 / 8 / 10 / 12 / 14 / 16 / 18 / 20 / 22 / 24`。关键取值：图标块与文字 14；图标块与标题垂直对齐（顶部 1–2px 视觉校正）；徽标行与标题 7；标题与描述 4；描述与元信息 11；提示条上边距 14、内边距 `10,8`（信息条）或 `9,11`；进度区上边距 18 + 分割线上内边距 16；进度数值与进度条 10；更新说明卡正文内边距 `14,16`；侧栏行高 34（行内上下 6）；按钮间距 8（主次）、6（次次）。

#### 圆角

| 元素 | 圆角 |
| --- | --- |
| 卡片 / 主状态卡 | 14 |
| 图标块 48×48 | 14 |
| 更新说明正文框 / 提示条 | 10 / 9 |
| 进度条 / 进度轨道 | 999（可见高度 8 → 4） |
| 徽标 / 版本胶囊 / 渠道胶囊 | 6 |
| 按钮（38 高） | 10 |
| 侧栏 Logo 38×38 | 11 |
| 侧栏版本胶囊 26 高 | 8 |

#### 阴影

| 元素 | 阴影 |
| --- | --- |
| 卡片静置 | `0 1px 2px rgba(20,41,68,.04), 0 6px 18px rgba(20,41,68,.05)` |
| 强制卡 | 上述 + 琥珀柔光 `0 8px 22px rgba(178,123,0,.08)`，描边 `rgba(255,178,0,.34)` |
| 失败卡 | 上述 + 红色柔光 `0 8px 22px rgba(229,72,77,.07)`，描边 `rgba(229,72,77,.30)` |
| 主按钮 | `0 1px 2px rgba(13,16,20,.24)`，hover `0 10px 24px rgba(20,20,22,.24)`（沿用基线） |
| 次级按钮 | `0 1px 2px rgba(16,38,64,.04)`，hover `0 8px 18px rgba(16,38,64,.09)`（沿用基线） |
| 焦点环 | `0 0 0 3px rgba(58,123,252,.28)` |

### 2.3 组件规格

#### A. 主状态卡（Hero）

- 结构：`[48×48 状态图标块] [徽标行 + 20px 标题 + 12.5px 描述 + 元信息行] [操作按钮组]`。
- 图标块按状态切换底色/图标（见 §2.4）；图标 22px、线宽 1.8、圆角端点；加载态用 20px 环 / 2.5px 线 / 0.68s linear 旋转（`StrokeDashArray` 近似 3/4 弧）。
- 元信息行固定包含：当前版本胶囊（Brand50 底、Brand600 字、等宽 11px）、渠道胶囊（BgSubtle 底、Text2 字，`渠道 stable`）、上次检查（11.5px Text3）。强制更新时可在右侧卡片追加「最低兼容版本」与「更新类型」两行（琥珀字）。
- 操作按钮组：
  - 主按钮 38 高 / r10 / padding `0 18` / 13px 600；箭头图标 15px，hover 右移 4px。
  - 次按钮 38 高 / r10 / padding `0 14`。
  - 进度类状态（下载中 / 校验中 / 安装中）**不显示按钮**，焦点交给进度区；检查中显示墨黑 loading 按钮（保留宽度 ≥104，避免布局跳动）。
- 内联提示条（位于操作行下方，上边距 14）：
  - 强制：WarnSoft + 锁图标 + 「强制更新不可跳过；安装时会自动暂停远控会话并在完成后重连，未完成更新前无法发起新的远控。」
  - 失败：DangerSoft + 盾牌图标 + 「当前版本未被替换，可安全重试；哈希或大小校验失败时会自动丢弃不可信更新包。」
  - 就绪（非强制）：Brand50 + 信息图标 + 「更新包已校验通过并暂存；安装时会暂停远控会话，完成后自动重连。」
  - 可选更新：Brand50 + 信息图标 + 「安装时自动暂停远控会话；重启完成后自动重连。可跳过本次，下次启动仍会提示。」
  - 灰度未命中：BgSubtle + 信息图标 + 「本次未命中服务端灰度发布范围；灰度属于正常的渐进发布策略，当前版本已是最新可用版本，后续扩大灰度后再次检查即可获取。」
  - 已跳过：BgSubtle + 信息图标 + 「下次启动会自动再次检查；若该版本被服务端标记为强制更新，将不会保留跳过状态。」

#### B. 步骤条 + 进度条（下载 / 校验 / 安装）

- 步骤：`① 下载 ── ② 校验 ── ③ 安装`，圆点 20×20（边框 1.5），连线 2px 高、可伸缩，步骤间左右 8。
  - 已完成：Brand500 实心圆 + 白色对勾（对勾进入 `scale(.4) → 1` 160ms spring，`cubic-bezier(.34,1.56,.64,1)`）。
  - 当前：Brand50 底 + Brand500 描边 + Brand700 数字 + 外圈 `0 0 0 3px rgba(58,123,252,.12)`，标签 Brand700 660。
  - 未开始：白底 + Line2 描边 + Text3 数字，标签 Text3。
  - 连线：已完成段 Brand500，未开始段 Line。
- 进度区上边：分割线 1px Line，上 18 / 下 14。
- 下载中：
  - 左：大号百分比 28px mono 700（数字 + 12px `%`，基线下沉 5px）；右：明细 11.5px mono `31.5 / 75.0 MB · 4.8 MB/s`。
  - 进度条：高 8、圆角 999、轨道 `#EAF0F5`；填充 Brand500→Brand400 渐变；`width` 过渡 360ms `cubic-bezier(.22,1,.36,1)`；表面 1.6s linear 循环的 32% 白高光扫过（透明度峰值 .32）。进度刷新频率跟随实现 ≤4 次/秒（CLIENT_AUTO_UPDATE_ARCH §4.3），不做逐帧数字跳动。
- 校验中：
  - 左：盾牌图标 16px Brand500 + 「正在校验 SHA-256…」13px 650 Brand700；右：「请勿关闭客户端」11.5px mono Text3。
  - 进度条切换为不确定态：34% 宽填充在轨道内 `-110% → 330%` 平移，1.4s linear 无限循环；不显示虚假百分比。
- 安装中：
  - 左：「正在准备重启…」+ 右侧「即将自动重启」；进度条不确定态同校验中；步骤 1、2 完成，步骤 3 当前。
  - 提示条：Brand50 信息条「如存在活跃远控会话，将自动暂停并在重启完成后重连；请勿强制结束进程或关机。」
- 就绪（Ready，非强制下载完成等待用户点击）：
  - 步骤 1、2 完成，步骤 3 未开始；不显示进度条；左：「下载并校验完成」（带对勾）/ 右：「SHA-256 已校验」；主按钮「立即更新」+ 次按钮「稍后（跳过本次）」。

#### C. 更新说明卡

- 头部：历史/文档图标 16px Brand500 + 「更新说明」14px 680；右侧 `[v0.2.5]` 版本胶囊 + 元信息 `75.0 MB · 2026-12-28`；强制态追加琥珀徽标「强制更新 · 安全更新」。
- 正文：BgSubtle 底 + Line 描边 + r10 + padding `14,16`，最大高 264、纵向滚动（滚动条沿用基线 8px 细条）。排版：`h4` 13px/680 ink900 下边距 8；列表项 12.5/20 Text2、左 13 缩进、4px Brand500 圆点位于 top 8；强调词 650 ink800；`code` 等宽 11.5 浅灰蓝底。
- 脚注：锁图标 13px Text4 + 「更新说明来自 HTTPS 清单，按纯文本 / 受控 Markdown 渲染，不执行原始 HTML；校验失败不会替换当前版本。」11px Text3。
- 实现注意：当前 `SettingsViewModel.ReleaseNotesText` 为原始 Markdown 文本；若暂不接 Markdown 渲染，至少保留换行与列表符号的纯文本展示，并禁止插入原始 HTML。强制/普通版本共享此卡，仅头部徽标与右侧元信息不同。

#### D. 右侧信息卡

1. **版本信息卡**：
   - 头部：38×38 r11 品牌渐变 Logo（白色 Logo 19px）+ 「P2PRemote 客户端」13.5/680 + 「Windows x64 · .NET 10 自包含」11 Text3；右侧版本胶囊 26 高 r8 Brand50/Brand600 等宽 12px。
   - 行（高 34，12px，上分隔线 Line 72%）：当前版本（Brand600 mono）→ 更新渠道 → 上次检查 → 更新服务（等宽 11px，截断）；强制态追加「更新类型 = 强制更新 · 不可跳过」（WarnInk）与可选「最低兼容版本」（若暴露该属性）。
   - 底部安全条：Brand50 底 + `rgba(58,123,252,.16)` 描边 + r9 + padding `10,8`，盾牌图标 + 「仅信任 HTTPS 清单与 HTTPS 下载地址；下载完成校验 SHA-256 与文件大小，校验失败不会替换当前版本。」
2. **更新前须知卡**：静态 3 条（图标 26×26 r8 BgSubtle 底 + 14px 线性图标；标题 12.5/620；描述 11/16.5 Text3）：
   - 远控不中断：安装时自动暂停远控会话，重启完成后自动重连。
   - 校验后安装：下载完成校验 SHA-256 与文件大小，不一致不会执行或替换。
   - 失败可回滚：新版本启动健康检查失败会自动恢复上一版本并提示重试。

### 2.4 状态矩阵（9 个必选状态 + 3 个补充状态）

> 「绑定」列均对应 `SettingsViewModel` 现有属性；标注 ★ 的为建议新增的 2 个只读派生属性（见 §4.3）。所有状态均满足：标题 + 描述 + 徽标文本同时存在，不依赖颜色或动画单独表达。

| # | 状态 | 触发 / 绑定 | 标题 / 描述（以原型文案为准） | 视觉要点 | 操作 | 动效 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | **检查中** Checking | `IsCheckingUpdate`；`IsUpdateBusy` | 「正在检查更新…」/「正在向更新服务查询 stable 渠道的版本清单…」 | 图标块 Brand50 + 20px 旋转环；中性徽标「检查中」；元信息仅当前版本 + 渠道；下方显示更新说明骨架卡（3 条 `shimmer` 1.2s 占位，不显示假数据） | 主按钮变为墨黑 loading（文字隐藏 16px 白环 0.68s，宽 ≥104，不可重复点击）；不显示其他按钮 | 图标环 0.68s linear；骨架 1.2s linear shimmer；按钮 loading 环 0.68s linear；卡片内容切换 220ms ease-out（§2.6） |
| 2 | **已是最新** UpToDate | `ShowUpdateUpToDate && !IsGrayMiss`（`_update.Phase == UpToDate`） | 「已是最新版本」/「当前版本 v0.2.4 已是 stable 渠道最新版本，无需更新。」 | 图标块 OnlineSoft + 绿色对勾 22px；绿色徽标「已是最新」；卡片描边可带极淡绿 `rgba(24,185,42,.22)`（可选）；不显示更新说明卡 | 次按钮「重新检查」（刷新图标）→ `CheckUpdateCommand`；不显示立即更新 / 跳过 | 进入 220ms 位移淡入；无循环动画 |
| 3 | **可更新** Available（非强制，可选） | `ShowUpdateAvailableCard && !IsForcedUpdate`；`IsUpdateBusy==false`；一般为 `AutoDownload=false` 或检查刚返回的瞬时态 | 「发现新版本 v0.2.5」/「新版本 v0.2.5 可用，大小 75.0 MB。」 | 图标块 Brand50 + 下载箭头 Brand600；蓝色徽标「可选更新」；元信息 `v0.2.4 → v0.2.5`、渠道；信息提示条；更新说明卡 | 主按钮「立即更新 →」→ `InstallUpdateCommand`；次按钮「跳过本次」→ `SkipUpdateCommand`（`CanSkipUpdate`） | 按钮状态机；箭头 hover 右移 4px；无循环动画 |
| 4 | **下载中（带进度）** Downloading | `ShowUpdateAvailableCard && IsUpdateDownloading`（`Phase == Downloading`）；★`IsDownloadingUpdate`；`UpdateProgress` 0–100；`UpdateProgressText` | 「正在下载 v0.2.5」/「更新包下载完成后会自动进行 SHA-256 校验。」 | 图标块 Brand50 + 下载图标；蓝色徽标「正在下载」；进度区：步骤 1 当前、大号百分比 + 明细 + 8px 渐变进度条（带高光扫过）；更新说明卡保留可见 | 无按钮 | 进度 width 360ms ease-out；进度条高光 1.6s linear；步骤/连线 160ms/360ms |
| 5 | **校验中** Verifying | `Phase == Verifying`；`IsUpdateDownloading` 为真且 ★`IsVerifyingUpdate`；`UpdateProgressText` 为「正在校验安装包 SHA-256…」 | 「正在校验 v0.2.5」*/「正在校验更新包完整性，校验通过后才会安装；失败不会替换当前版本。」 | 图标块 Brand50 + 盾牌 Brand600；蓝色徽标「正在校验」；步骤 1 完成、步骤 2 当前；状态文字「正在校验 SHA-256…」+ 右侧「请勿关闭客户端」；8px 不确定进度条（34% 扫光 1.4s） | 无按钮 | 不确定扫光 1.4s linear；步骤对勾 160ms spring；无百分比数字 |
| 6 | **安装中** Installing | `IsInstallingUpdate`（`Phase == Installing`） | 「正在更新…」/「正在暂停远控会话并启动辅助替换进程，应用将自动重启…」 | 图标块 Brand50 + 旋转环；蓝色徽标「正在安装」；步骤 1、2 完成、步骤 3 当前；「正在准备重启…」+「即将自动重启」；不确定进度条；Brand50 信息提示条；隐藏更新说明卡减少滚动 | 无按钮 | 不确定扫光 1.4s；图标环 0.68s；应用即将退出重启，状态文字必须始终可见 |
| 7 | **失败可重试** Failed | `HasUpdateError`（`Phase == Failed`，`UpdateErrorText` 非空）；`IsForcedUpdate` 可能并存，但错误样式优先 | 「更新失败」/ `UpdateErrorText`，如「下载中断：连接超时（已保留已下载部分，可重试续传）。」；回滚场景如「上次更新到 v0.2.5 失败：……（已回滚到当前版本，可重试）」 | 卡片描边 `rgba(229,72,77,.30)` + 红色轻阴影；图标块 DangerSoft + 红色警告三角；红色徽标「更新失败」+ 中性徽标「未替换当前版本」；DangerSoft 安全提示条；若 manifest 仍在则更新说明卡保留在下方 | 主按钮「重试」（刷新图标）→ `RetryUpdateCommand`；上方错误/安全提示条提供上下文；不显示跳过 / 安装 | 进入 220ms 位移淡入；无抖动动画（错误第一次出现时文字已足够显眼，避免增加焦虑） |
| 8 | **强制更新** Forced | `IsForcedUpdate`（`manifest.Force == true`；含 `below_min_compatible` 或 `release_mandatory`） | 「需要更新到 v0.3.0」/「当前版本 v0.2.4 低于最低兼容版本 v0.2.5，更新后才能继续发起或接受远控连接。」（`forced_reason` 为 `release_mandatory` 时改为「此版本包含安全修复，属于强制更新，需更新后继续使用。」） | **区分强制**：卡片顶部 3px 琥珀渐变条 + 琥珀描边 `rgba(255,178,0,.34)` + 琥珀柔光；图标块 WarnSoft + 锁图标 WarnInk；琥珀徽标「强制更新 · 不可跳过」+「安全更新」；琥珀说明条（锁图标 + 不可跳过说明）；更新说明卡头部追加琥珀「强制更新」徽标；右侧卡追加「最低兼容版本」「更新类型=强制更新·不可跳过」，上次结果=强制更新（WarnInk） | 仅主按钮「立即更新 →」；**不显示「跳过本次」**；`CanSkipUpdate` 为 false（VM 已有）；强制下载/校验完成后自动进入安装（`AutoInstallForced=true`） | 同可更新/下载；无闪烁、无脉冲；强制感由静态琥珀层级传达，不靠闪烁 |
| 9 | **灰度未命中** GrayMiss | `IsGrayMiss`（`Phase == UpToDate && manifest.GrayMiss`） | 「已是最新版本」/「当前版本 v0.2.4 已是当前渠道最新可用版本。」 | 绿色对勾图标块 + 绿色徽标「已是最新」+ 中性徽标「灰度未命中」；**中性** BgSubtle 提示条解释灰度（不使用黄色/红色，不制造「更新失败」误解）；不显示更新说明卡；右侧「最新版本」行显示 `v0.2.5 · 未命中灰度`，上次结果=已是最新（灰度未命中） | 次按钮「重新检查」 | 同已是最新 |
| + | **已就绪** Ready（非强制补充） | `IsUpdateDownloadedReady`（`Phase == Ready` 且非强制）；`ShowUpdateAvailableCard` 仍为真 | 「更新已就绪」/「更新包已下载并通过 SHA-256 校验，点击「立即更新」安装并重启。」 | 蓝色徽标「已就绪」+ 绿色徽标「已校验」；图标块 Brand50 + 对勾 Brand600；步骤 1、2 完成（无进度条）；信息提示条；更新说明卡 | 主按钮「立即更新 →」+ 次按钮「稍后（跳过本次）」 | 同可更新 |
| + | **已跳过** Skipped（补充） | `ShowUpdateSkippedCard`（`IsUpdateSkipped`，仅非强制） | 「已跳过 v0.2.5」/「本次更新已跳过，可随时重新检查，或在下次启动时再次获取。」 | 图标块 `#EDF2F6` + 跳过图标 Text3；中性徽标「已跳过本次更新」；中性说明条；不显示说明卡 | 次按钮「重新检查」→ `CheckUpdateCommand`（会清除跳过记录） | 同可更新 |
| + | **服务未启用** Idle（补充） | `_update == null`（预览/测试环境） | 「尚未检查更新」/「更新服务未启用（当前为预览/测试环境）。」 | 图标块中性 + 信息图标；无可用更新相关操作；现有「检查更新」点击仅 Toast 提示 | 次按钮禁用或隐藏 | 无 |

\* 文案建议：现有 `SettingsViewModel.UpdateStatusTitle` 在 `Verifying` 时返回「正在下载 vX」，建议改为「正在校验 vX」（仅只读文案）；同时 `GrayMiss` 描述中避免重复「已是最新版本（未命中灰度…）」，标题已表达已最新，描述只作解释。两者均为文案优化，不改变状态机。

**错误场景文案映射（`UpdateErrorText` 已由 `UpdateCoordinator` 给出，UI 不重写）：**

| 场景 | 原型/建议展示（以 `UpdateErrorText` 为准） | 辅助提示 |
| --- | --- | --- |
| 清单网络/TLS/格式失败 | 例：更新检查失败：无法连接更新服务（请检查网络后重试） | 保留当前版本；自动退避；不降级 HTTP |
| 429 限速 | 例：更新服务限流，请 N 秒后重试 | 显示等待秒数；不显示假进度 |
| 磁盘不足 / 安装目录不可写 | 例：安装目录不可写或磁盘空间不足 | 提示可清理空间或手动下载（若后续接入手动下载入口） |
| 下载中断 | 例：下载中断：连接超时（已保留已下载部分，可重试续传） | 可重试续传；`RetryUpdateCommand` 重新检查并下载 |
| 哈希/大小不一致 | 例：更新包校验失败：SHA-256 不匹配（已丢弃，未替换当前版本，可重试） | 红色提示条强调未替换当前版本 |
| helper 换位/健康检查失败并回滚 | 例：上次更新到 v0.2.5 失败：……（已回滚到当前版本，可重试） | 徽标可切换为「已回滚到 v0.2.4」+ 中性/红色；仍可重试 |
| 同 exe 其他实例运行 | 例：检测到其他 P2PRemote 实例正在运行，已延后更新 | 提示关闭其他实例后重试 |

**状态切换顺序说明（对齐现有实现，不改动）**：
- `AutoDownload` 默认 `true`：`Checking → Available` 后立即自动进入 `Downloading → Verifying → Ready`（可选）或 `Installing`（强制，`AutoInstallForced=true`）。因此「可更新」通常是瞬时态（或 `AutoDownload=false` 时停留）；UI 仍须完整定义。
- 非强制更新在 `Ready` 停留，等待用户点「立即更新」或「跳过本次」；`AutoInstallOptional=false`（GUI 默认）。
- 强制更新在 `Ready` 自动进入 `Installing`，无跳过入口。
- 失败后点「重试」→ `CheckNowAsync`（重新拉清单并下载）；点「检查更新」→ 同样重新检查并清除跳过记录；点「跳过本次」→ 仅非强制，展示「已跳过」。

### 2.5 强制更新 vs 可跳过更新：区分清单

| 维度 | 可跳过更新（默认） | 强制更新（`mandatory` / 低于最低兼容版本） |
| --- | --- | --- |
| 卡片强调 | 白卡 + Line 描边 + Brand 蓝图标 | 顶部 3px 琥珀渐变条（`#FFB200 → #FFD166`）+ 琥珀描边 `rgba(255,178,0,.34)` + 琥珀柔光 |
| 图标 | Brand50 底 + 下载箭头 / 对勾 / 盾牌 | WarnSoft 底 + **锁** `WarnInk`（覆盖下层的下载/就绪图标） |
| 徽标 | 蓝色「可选更新」/ 绿色「已就绪」 | 琥珀「强制更新 · 不可跳过」+ 琥珀「安全更新」（说明卡头部再有琥珀「强制更新」） |
| 说明条 | Brand50 信息条（安装暂停会话并重连） | WarnSoft + 锁图标：「强制更新不可跳过；安装时会自动暂停远控会话并在完成后重连，未完成更新前无法发起新的远控。」 |
| 按钮 | 主「立即更新 →」+ 次「跳过本次」/「稍后（跳过本次）」 | 仅主「立即更新 →」；**无跳过**；`CanSkipUpdate=false` |
| 右侧信息卡 | 当前版本 / 最新版本 / 渠道 / 上次检查 / 更新服务 | 追加「最低兼容版本」（WarnInk）与「更新类型 = 强制更新 · 不可跳过」（WarnInk） |
| 可忽略性 | 点「跳过本次」后当前版本继续可用；下次启动重新提示 | 不可跳过；未更新前阻止发起新的远控（实现层准入约束） |
| 远控进行中 | 不后台抢占；用户点「立即更新」才暂停会话；对端不支持暂停协议时放弃并保持会话 | 自动暂停 → 下载/校验 → 安装 → 重启 → 自动重连；对端不支持协议时 best-effort 告别后重连 |
| 动效 | 同通用按钮/进度动效 | 无额外闪烁或脉冲；用静态琥珀层级 + 锁图标表达强制 |

### 2.6 按钮与动效参数

#### 通用按钮状态机（与 DESIGN_SPEC §3.1 一致，更新页全部复用）

| 状态 | 背景 / 描边 | 变换 | 阴影 | 时长 / 缓动 |
| --- | --- | --- | --- | --- |
| 默认（墨黑） | `#242424` / 同色 | 无 | `0 1px 2px rgba(13,16,20,.24)` | — |
| Hover | `#131416` | `translateY(-1px)` | `0 10px 24px rgba(20,20,22,.24)` | transform 200ms `cubic-bezier(.2,.8,.2,1)`；颜色 160ms `ease-out` |
| Active | `#0C0D0E` | `translateY(0) scale(.975)` | `0 2px 6px rgba(20,20,22,.22)` | 90ms `cubic-bezier(.2,.8,.2,1)` |
| Focus-visible | 不变 | 无 | `0 0 0 3px rgba(58,123,252,.28)` | 即时 |
| Disabled | `#EEF2F6` / 透明 | 无 | 无 | 颜色 160ms |
| Loading | 保持底色，内容透明；16px 环 2px 边框 `rgba(255,255,255,.35)` + 顶边白色，宽 ≥104 | 无 | 保持 | 0.68s linear 旋转；阻止重复点击 |
| 默认（次级） | `#FFFFFF` / `#D8E0E7` | 无 | `0 1px 2px rgba(16,38,64,.04)` | — |
| Hover（次级） | `#FBFDFE` / `#C8D2DC` | `translateY(-1px)` | `0 8px 18px rgba(16,38,64,.09)` | 200ms / 160ms |
| Active（次级） | `#F4F8FB` / 不变 | `translateY(0) scale(.975)` | 无 | 90ms |
| 箭头 | 跟随文字 | hover `translateX(4px)` | — | 200ms `cubic-bezier(.22,1,.36,1)` |

统一过渡声明：`transition: transform 90ms var(--ease-std), background/border/color 160ms var(--ease-out), box-shadow 200ms var(--ease-out)`。不使用「按下变蓝/变绿」等额外反馈。

#### 更新页专属动效

| 交互 | 时长 | 缓动 | 属性 / 幅度 | 说明 |
| --- | --- | --- | --- | --- |
| 状态卡切换（同一页内状态变化） | 220ms | `cubic-bezier(.22,1,.36,1)` | `opacity 0→1` + `translateY(4px→0)` | 不改变高度时可叠加；避免整页跳动 |
| 下载进度填充 | 360ms | `ease-out` | `width` 变化；数据 ≤4 次/秒 | 不逐帧刷新，避免数字高频跳动 |
| 进度高光 | 1.6s linear 循环 | linear | 32% 宽白色渐变横移 | 仅确定态；reduced-motion 关闭 |
| 不确定进度扫光 | 1.4s linear 循环 | linear | 34% 宽填充 `-110% → 330%` | 校验 / 安装；reduced-motion 改为静态 100% 填充、透明度 .45 |
| 图标旋转环 | 0.68s linear 循环 | linear | 旋转 360° | 检查 / 安装；reduced-motion 停止并保留静态弧 + 状态文字 |
| 检查骨架 | 1.2s linear 循环 | linear | 背景渐变横移（shimmer） | 仅检查中；reduced-motion 取消 |
| 步骤对勾 | 160ms | `cubic-bezier(.34,1.56,.64,1)` | `scale(.4) → 1` + 淡入 | 步骤完成瞬间 |
| 步骤圆点 / 连线 | 160ms / 360ms | ease-out | 背景 / 边框 / 宽度 | — |
| 提示条出现 | 220ms | ease-out | 与状态卡同步淡入上移 4px | 不单独弹跳 |
| 强制琥珀条 | 静态 | — | 3px 高 | 不做脉冲/呼吸，避免干扰阅读 |
| 骨架 / 卡片 hover | 不适用（设置卡非可点击） | — | — | 更新页卡片不做抬升 hover（区别于设备卡） |

**`prefers-reduced-motion: reduce`**：上述所有过渡/动画降为 1ms 或 `none`；进度条保留静态填充；旋转指示环改为静态弧；所有状态仍由标题、徽标文本、描述完整表达。WPF 侧对应：`SystemParameters.ClientAreaAnimation` 为 false 时不启动循环 Storyboard，直接呈现终态颜色与文字。

### 2.7 交互流程

```text
                    ┌──────────── 手动「检查更新 / 重新检查」────────────┐
                    ▼                                                   │
Idle ──自动(启动+6h)──▶ Checking ──无更新/灰度未命中──▶ UpToDate / GrayMiss ─┘
                           │
                           ├─可更新（AutoDownload=true 立即继续）─▶ Available ──▶ Downloading
                           │                                          │              │
                           │                                     用户点「跳过本次」    ▼
                           │                                          │          Verifying
                           │                                          ▼              │
                           │                                      Skipped      ┌───┴───┐
                           │                                                   │通过   │失败
                           │                                                   ▼       ▼
                           │                                     非强制 ───▶ Ready    Failed
                           │                                     强制 ───▶ Installing   │
                           │                                                   │      重试→Checking
                           │                                                   ▼
                           │                                      暂停远控会话 → 启动 helper → 退出重启
                           │                                                   │
                           └──(对端不支持暂停协议且非强制：放弃安装，保持会话，Toast 提示)
```

**交互规则**：
- 检查中：检查按钮 loading 不可点；`IsUpdateBusy` 期间所有更新操作禁用（由现有命令 CanExecute 保证）。
- 可更新 / 就绪：点「立即更新」触发 `InstallUpdateCommand`；点「跳过本次」触发 `SkipUpdateCommand`，当前版本与远控功能不受影响，Toast「已跳过本次更新 vX；可随时重新检查或下次启动再更新」。
- 失败：点「重试」触发 `RetryUpdateCommand`（清空跳过、重新检查并下载）；错误文案来自 `UpdateErrorText`，不另造成功假象。
- 强制更新：不渲染「跳过本次」；强制更新安装时自动暂停活跃远控并在重启后重连；对端不支持更新协议时按 best-effort 告别（由现有 `PrepareForUpdateAsync` 处理）。
- 灰度未命中：只更新展示文案与中性提示，不出现黄色/红色告警；用户可点「重新检查」。
- 安装中：窗口即将退出；不弹确认框；状态文字明确「正在暂停远控会话并启动辅助替换进程，应用将自动重启…」。
- Toast：沿用基线底部居中深色胶囊（高 ≥40、圆角 999、`rgba(22,25,31,.93)`，280ms spring 进入 / 200ms 退出 / 停留 2.4–3.2s），用于「发现新版本」「已跳过」「更新已就绪」等瞬态反馈；**不替代页面内的持久状态**。

### 2.8 可访问性

- 状态标题 `AutomationProperties.LiveSetting="Polite"`（原型 `aria-live="polite"`），状态切换时读屏播报标题；进度区 `role="progressbar"` + `aria-valuenow`（确定态）。
- 不仅靠颜色：强制/失败/灰度/已最新均同时有徽标文字 + 图标 + 描边/底色；进度不仅靠百分比条，还有文字与百分比数字。
- 键盘：Tab 顺序 主按钮 → 次按钮 → 更新说明滚动区 → 侧栏；所有按钮 focus-visible 3px 蓝环；Enter/Space 触发；无键盘陷阱。
- 最小点击热区：38px 高按钮（≥32 达标）；文本对比度：正文在 `#FFFFFF` 上 ≥ 4.5:1；WarnInk 对 WarnSoft 3.40:1（仅用于 11.5px+ SemiBold 警示，满足大号/粗体要求）；Danger600 对 DangerSoft ≥ 4.5:1。
- 长文案（更新说明、错误信息）自动换行；更新说明区域可滚动且 `MaxHeight` 限制避免页面无限拉长。

---

## 3. 远控窗口更新横幅规范

### 3.1 三种形态定义与判定（不改业务代码）

| 形态 | 语义 | 判定（现有 `RemoteViewModel` 公开属性） | 原型示例 | 进入时机（现有实现） |
| --- | --- | --- | --- | --- |
| **A. 控制端自身更新** | 本机客户端正在下载 / 校验 / 准备重启，远控会话已暂停 | `ShowUpdateBanner == true` 且 `IsPeerUpdating == false`（即 `_isUpdatingLocal`） | `?state=local-download / local-verify / local-restart` | `RefreshLocalUpdateBanner`（下载/校验/强制就绪/安装）或 `PrepareForUpdateAsync`（已暂停会话 / 正在重启） |
| **B. 被控端正在更新** | 对端 Host 通知正在更新，会话保持但已暂停输入 | `ShowUpdateBanner == true` 且 `IsPeerUpdating == true` 且 `IsConnected == true` | `?state=peer-download / peer-restart` | `OnHostUpdating`、`OnHostPausedByPeer`（对端发 `session.pause/updating`） |
| **C. 恢复连接中** | 被控端已告别并重启，控制端在 180s 宽限期内自动重连 | `ShowUpdateBanner == true` 且 `IsPeerUpdating == true` 且 `IsConnected == false` | `?state=reconnect` | `OnPeerUpdateDisconnected` 设置 `IsConnected=false` 后进入 `PeerReconnectLoopAsync` |
| （瞬态）恢复成功 | 自动重连成功，提示已更新到新版本 | 建议由重连成功分支触发瞬态反馈；当前实现仅隐藏横幅 | `?state=success` | 可选增强（见 §3.5）；不阻塞验收 |

> 判定全部可由 XAML 的 `MultiDataTrigger` 用现有属性组合完成（见 `RemoteUpdateBanner.xaml`）；无需新增业务状态。

**文案矩阵（直接复用现有 `UpdateBannerText`，不另造一套）**

| 形态 | 阶段 | 现有 `UpdateBannerText` | 副标 / chip |
| --- | --- | --- | --- |
| A 本机更新 | 下载 | 正在更新 v0.2.5 · 下载 42% | 本机 |
| A 本机更新 | 校验 | 正在更新 v0.2.5 · 校验安装包… | 本机 |
| A 本机更新 | 准备安装（强制）/ 重启 | 正在更新 v0.2.5 · 准备重启…；`PrepareForUpdateAsync` 阶段：正在更新到 v0.2.5，已暂停远控会话… / 正在更新到 v0.2.5 · 正在重启客户端… | 本机 / 会话已暂停 |
| B 被控端更新 | 下载 | 被控端正在更新 v0.2.5 · 68% | 被控端 |
| B 被控端更新 | 准备重启 / 告别 | 被控端正在更新 v0.2.5 · 正在重启…；被控端正在更新，已暂停远控会话… | 被控端 |
| C 恢复连接中 | 等待重连 | 被控端正在更新，等待自动重连… | ● 自动重连中（5px 脉冲点） |
| （瞬态）恢复成功 | 成功 | 已重新连接 · 被控端已更新至 v0.2.5（建议） | 无 |

> 现有超时提示文案「被控端更新后未在预期时间内恢复连接。」不受影响；仅当 `_isPeerUpdating=false` 后由既有 `OnSessionEnded` 错误卡片展示。

### 3.2 几何与配色

| 项 | 取值 | 说明 |
| --- | --- | --- |
| 定位 | 顶部居中：`top: 60px`（WPF：外层 ContentControl `VerticalAlignment=Top` `Margin="230,60,230,0"` `HorizontalAlignment=Center`） | 工具栏底 48 + 12 间距；两侧各让 230px 给左上会话胶囊（宽约 190–210） |
| 尺寸 | 高 **44**；宽随内容，min 236，max `min(520, 窗口宽 - 460)` | 920 最小窗口宽下可用 460；长文案单行截断（`TextTrimming=CharacterEllipsis`，`title`/ToolTip 可给全量） |
| 圆角 | 999（胶囊；44 高视觉上等同 22） | 与网络胶囊、Toast 同族；比旧实现 r18 更轻、更不遮挡画面 |
| 内边距 | `0 15px 0 13px`；元素间距 9px；chip 左距 9px | 图标 18×18 容器（图形 14–16） |
| 背景 | `rgba(12,19,31,.76)` + `backdrop-filter: blur(20px) saturate(1.3)` | WPF 不支持背景模糊时退化为 `#C20C131F`（不透明 76% 深底，保证白字对比度；不得降透明到看不清） |
| 描边 | `1px rgba(255,255,255,.16)` | 顶部高光由内阴影近似 |
| 阴影 | `0 14px 34px rgba(0,0,0,.30), 0 2px 8px rgba(0,0,0,.22)` | 让横幅浮在画面之上但不刺眼 |
| 主文案 | 白色 `#FFFFFF`，13px / 600，字距 .005em，`tabular-nums` | `AutomationProperties.LiveSetting=Polite` |
| 图标 / 指示色 | `--brand-300 #7BA7FF`；本机为 14px 旋转环（2px 线，0.68s linear）；被控端为 16px `Icon.Monitor`；重连为 15px 旋转 `Icon.Refresh`（1.15s linear） | 三形态图形不同，色系统一在 Brand300，避免引入新色相 |
| Trailing chip | 高 20 / r6 / padding 0 7 / 10.5px 650；底 `rgba(255,255,255,.12)`，字 `rgba(255,255,255,.82)`；本机「本机」/ 被控端「被控端」/ 重连「● 自动重连中」（5px Brand300 点，1.6s 呼吸） | chip 提供第二重辨识（不依赖颜色） |
| 底部进度线 | 高 2px，左右 inset 14，轨道 `rgba(255,255,255,.10)`，填充 `linear-gradient(90deg, #5D93FF, #7BA7FF)` | 确定态（本机下载）宽 = 百分比，过渡 360ms ease-out；不确定态 30% 宽扫光 1.4s linear；重连 1.9s linear；成功形态隐藏 |
| 成功瞬态 | 背景 `rgba(12,46,28,.82)`，描边 `rgba(106,226,121,.34)`，图标 `#6AE279`，无 chip、无进度线；文案「已重新连接 · 被控端已更新至 v0.2.5」；停留 2.4s 后 200ms 淡出 | 可选增强；需要在重连成功时由 ViewModel 暴露瞬态或触发 Toast；当前实现可直接淡出横幅 |
| 对比度 | 白字对 `rgba(12,19,31,.76)` 叠加任意画面上 ≥ 7:1（即使画面全白：合成底约 `#444B55`，白字约 8:1） | 深底 + 半透明上限 .76 保证可读；不得改成浅底玻璃白字 |

### 3.3 层级关系（z-index / 互斥规则）

| 层级 | 元素 | 数值 | 与更新横幅的关系 |
| --- | --- | --- | --- |
| 画面底层 | 视频帧 / 壁纸 / 桌面图标 | 0–10（WPF `VideoArea Panel.ZIndex=10`） | 横幅在其上，不裁剪、不改变 VideoArea 布局尺寸 |
| 重连暗化层 | `.remote-reconnect-dim` | 12（原型）；WPF 可省略或置于视频之上、工具栏下 | 仅在形态 C 出现；遮罩画面但不遮工具栏/横幅，传递「暂停而非报错」 |
| 网络胶囊 / 会话胶囊 | 左下网络、左上会话 + 断开 | 30（Popup 独立层） | 位于横幅之下；横幅居中且两侧留 230，1280/920 宽度均不重叠 |
| 顶部工具栏 | 自动隐藏 / 固定 | 40 | 更新期间保持可见（VM 置 `IsChromeVisible=true`；建议更新期禁止自动隐藏）；横幅 top 60 在其下 12px |
| 控制中心 / 子菜单 | 面板 50 | 50 | **更新期间收起/禁用**（VM 在暂停时关闭面板；建议 `ToggleControlCenter` 在 `IsUpdating` 时忽略）；即使打开也在横幅之下 |
| 顶部唤出热区 | 28px 高 | 55 | 仅顶部 0–28，与横幅（top 60）无几何重叠；横幅数值 56 高于热区，防止误触遮挡 |
| **更新横幅** | 三形态胶囊 | **56**（`--z-update-banner`） | 主状态层；不随时间自动隐藏，不依赖 `IsChromeVisible` |
| 抽屉 / 模态 | 文件传输、命令行、端口映射等 | 90 / 100 | 更新暂停时 VM 已关闭文件/端口面板；Modal 出现时覆盖横幅（如未来有确认框） |
| Toast | 底部居中 | 120 | 可在横幅之上（底部不重叠）；不用于替代横幅持续状态 |
| 断线错误卡片 | 456 宽 r20 白卡 + 遮罩（`ShowFailedOverlay`） | 与横幅**互斥** | 仅在 `!IsUpdating && IsFailed` 显示；`ShowUpdateBanner` 为 false 后 160ms 横幅淡出，错误卡片 280ms 进入；绝不并列 |
| 渲染错误卡片 / 首帧等待覆盖层 | 独立 owned 窗口 / 画面内卡片 | — | 首帧等待与更新不并存（更新发生在已连接/已首帧后）；渲染错误出现时同样不与横幅并列 |

**关键互斥约束（必须保持）**：
- 更新期间 `IsFailed` 必须保持 `false`；`OnSessionEnded` 不进入错误卡片（现有实现已区分 `_isPeerUpdating` / `_silentReconnect`；本设计只在视觉上承接，不改该逻辑）。
- 形态 B（被控端更新、连接尚在）与形态 C（已断开重连）之间切换时，横幅**不卸载/不重新播放入场**：文字更新，图标由显示器变为旋转同步箭头，chip 由「被控端」变为「● 自动重连中」，底部进度扫光继续；仅颜色/透明度 160ms 过渡，避免闪烁。
- 形态 C 宽限期（180s）内连接尝试失败不弹错误卡片；宽限期结束才切换为错误卡片（现有 `PeerReconnectLoopAsync` 末尾逻辑）。
- 更新期间收起控制中心、文件传输、端口映射、快捷键等浮层（现有 `PrepareForUpdateAsync` 已关闭 `IsControlCenterOpen/IsFileTransferOpen/IsPortMapOpen/...`）；被控端更新（形态 B）时 `OnHostPausedByPeer` 也应保持同样收起策略（建议在 `NotifyUpdatingChanged` 或调用处确保；原型中控制中心入口置灰不可点）。

### 3.4 进出与切换动效

| 触发 | 时长 | 缓动 | 属性 / 幅度 | 说明 |
| --- | --- | --- | --- | --- |
| 横幅进入（ShowUpdateBanner false→true） | 240ms（位移/缩放）；180ms（透明度） | `cubic-bezier(.22,1,.36,1)` ease-out | `opacity 0→1`；`translateY(-8px→0)`；`scale(.98→1)` | 自工具栏下方向下滑出，类似面板进入；WPF 片段实现位移 + 透明度，缩放可选 |
| 横幅退出（ShowUpdateBanner true→false） | 160ms | `ease-in` / WPF `CubicEase EaseIn` | `opacity 1→0`；`translateY(0→-4px)`；`scale(1→.99)` | 短促收回，不挡住紧接着出现的错误卡片 |
| 同形态文案更新（下载百分比 / 阶段切换） | 160ms | ease-out | 文本原地替换；底部进度线 360ms ease-out | 不重播入场；百分比数字等宽避免抖动 |
| 形态 B → 形态 C（连接断开） | 200ms | ease-out | 图标交叉切换（显示器→旋转同步）；chip 文本切换；画面暗化 240ms | 不卸载横幅；不触发错误卡片 |
| 进度线（确定态） | 360ms | `cubic-bezier(.22,1,.36,1)` | `width` | 数据更新 ≤1 次/秒（架构约定 `session.updating` ≤1/s） |
| 进度线（不确定态） | 1.4s linear 循环（重连 1.9s） | linear | 30% 宽平移 `-110% → 360%` | 不显示虚假百分比；reduced-motion 关闭扫光，保留静态 10% 轨道 |
| 旋转指示 | 0.68s linear 循环（本机环）；1.15s linear（重连箭头） | linear | 360° | 状态文字始终存在，不依赖旋转传达信息 |
| chip 脉冲点 | 1.6s ease-in-out 循环 AutoReverse | ease-in-out | `scale 1→0.62`，`opacity 1→0.5` | 仅重连 chip；幅度小，不闪烁（<3Hz） |
| 成功瞬态（可选） | 背景/描边 200ms；对勾 `scale(.4→1)` 160ms spring；停留 2.4s；退出 200ms | spring / ease-out | 绿色底 → 淡出 | 与现有 Toast 时长接近；若只做 Toast 也可接受（见 §3.5） |

**`prefers-reduced-motion`**：横幅进入/退出改为**仅 120ms 透明度**或直接显示；扫光、旋转、脉冲点停止；文案与 chip 完整保留。

### 3.5 交互行为与禁止事项

**允许**
- 用户仍可移动鼠标唤出/固定工具栏（更新期间建议工具栏固定可见）；可查看会话胶囊「林知远 · 正在更新」与顶部输入状态「更新中」；可点击「断开 / 关闭窗口」结束远控（是否允许由产品决定，UI 不禁用断开）。
- 形态 C 重连成功：横幅隐藏；建议追加一条 2.4s 的成功反馈（原型为绿色横幅形态「已重新连接 · 被控端已更新至 v0.2.5」；若不加瞬态状态，至少保留现有 Toast 能力或静默恢复，不做「假失败」提示）。
- 形态 A 重启回来后（`UpdateRecovery` 消费 `resume.bin`）按原窗口可见性自动重连；新窗口/恢复中的 UI 由既有首帧等待覆盖层承接，不显示更新横幅。
- 被控端更新时（形态 B/C）不向用户弹出错误 Toast；不把「目标设备不在线」显示为错误。

**禁止**
- ❌ 更新或重连期间显示红色「连接失败 / 被控端暂时离线」卡片、红色状态点、错误 Toast（现实现已避免；视觉不得再加红色元素）。
- ❌ 横幅遮挡左上会话胶囊或顶部工具栏按钮；使用 `max-width` 与两侧 230 预留；窗口最小宽 920 时必须保持不重叠。
- ❌ 横幅居中在画面正中或全屏遮罩；画面应继续呈现最后一帧（形态 A/B）或暗化占位（形态 C），不打断操作感知。
- ❌ 用闪烁/高频脉冲吸引注意（>3Hz）；强制更新在远控横幅中不使用红/黄闪烁（强制状态由更新页承接）。
- ❌ 要求用户在远控窗口内确认更新或跳过更新；远控横幅只做状态告知与自动重连反馈。
- ❌ 修改或抢占 `VideoArea` 布局（WPF 原生视频子窗口重排会导致闪烁/黑屏）；横幅必须作为叠加层，不改变视频区域尺寸。

**与现有控件的一致性**
- 顶部工具栏输入 chip：`InputStatusText` 在 `IsUpdating` 时返回「更新中」，配合灰色状态点（不是绿色「控制中」、不是红色「未连接」）。
- 会话胶囊：`ModeShortLabel` 在 `IsUpdating` 时返回「正在更新」，胶囊文本变为「林知远 · 正在更新」；形态 C 因 `IsStreaming=false` 按现有 `ShowSessionCapsule` 逻辑自动隐藏（原型一致）。
- 网络胶囊：形态 A/B 可保持显示（信道 0 与 ARQ 仍存活），形态 C 随 `ShowNetworkCapsule` 条件隐藏；不在胶囊中伪造新指标。
- 控制中心按钮与「暂停控制」：更新期间禁用（原型置灰 + `pointer-events:none`；WPF 可用 `IsEnabled` 绑定 `InverseBool IsUpdating` / `CanPauseControl`），避免暂停状态被误解。
- 顶部状态点：更新期间由绿色改为灰色（`IsConnected && IsStreaming` 条件在形态 A/B 可能仍满足；建议视觉上在 `IsUpdating` 时显示灰色「暂停」点，或至少不显示错误红；原型采用灰色）。

---

## 4. XAML 落地说明

### 4.1 更新页

- 合并资源：`<ResourceDictionary Source="Resources/UpdatePage.xaml"/>`（放在 `Tokens.xaml / Icons.xaml / Controls.xaml` 之后）。
- 在 `SettingsView.xaml` 第 5 个 `TabItem Header="软件更新"` 内：
  ```xml
  <TabItem Style="{StaticResource DesignTabItem}" Header="软件更新">
      <ContentControl Content="{Binding}" ContentTemplate="{StaticResource UpdateTabTemplate}"/>
  </TabItem>
  ```
- 片段已包含：双栏栅格、Hero 状态卡（9 状态图标/徽标/描边切换）、4 个互斥操作按钮（检查 loading / 立即更新 / 跳过本次 / 重试）、强制/失败/灰度/就绪提示条、步骤条、8px 自定义 `ProgressBar`（确定 + 不确定扫光）、更新说明卡、版本信息卡、更新前须知卡。
- 局部资源 `Upd.*`（卡片、胶囊、进度条模板、步骤样式、旋转环、行标签等）可直接被其他页面复用；与 `Tokens.xaml` 现有键无冲突。

### 4.2 远控横幅

- 合并资源：`<ResourceDictionary Source="Resources/RemoteUpdateBanner.xaml"/>`。
- 删除 `RemoteWindow.xaml` 现有更新横幅 `<Border ... Panel.ZIndex="56">`，替换为：
  ```xml
  <ContentControl Content="{Binding}"
                  ContentTemplate="{StaticResource RemoteUpdateBannerTemplate}"
                  Panel.ZIndex="56" HorizontalAlignment="Center" VerticalAlignment="Top"
                  Margin="230,60,230,0" IsHitTestVisible="False" Focusable="False"/>
  ```
- 片段已包含：三形态判定（现有 `ShowUpdateBanner / IsPeerUpdating / IsConnected`）、44px 胶囊、底部 2px 扫光、chip、旋转环/显示器/同步箭头、进出场 Storyboard（DataTrigger EnterActions / ExitActions）。
- 成功瞬态：片段未绑定（当前 VM 无对应状态）；若实现，可增加只读属性（如 `UpdateBannerSucceeded`）或由 `RemoteViewModel` 在重连成功调用 `_toast.Show("已重新连接 · 被控端已更新至 vX", ToastKind.Success)`；不影响主验收。

### 4.3 建议新增的只读派生属性（仅 UI 适配，不改业务逻辑）

| 位置 | 属性 | 用途 | 是否必须 |
| --- | --- | --- | --- |
| `SettingsViewModel` | `bool IsDownloadingUpdate => _update?.Phase == UpdatePhase.Downloading;` | 区分下载中图标/步骤与校验中 | 必须（XAML 片段已绑定，1 行） |
| `SettingsViewModel` | `bool IsVerifyingUpdate => _update?.Phase == UpdatePhase.Verifying;` | 校验中图标/步骤/不确定进度 | 必须（1 行） |
| `SettingsViewModel` | `string UpdateMinCompatibleVersionText => _update?.Manifest?.MinCompatibleVersion ?? "—";` | 强制更新时右侧「最低兼容版本」行 | 可选 |
| `RemoteViewModel` | `double? UpdateBannerProgress => _updateCoordinator?.Phase == UpdatePhase.Downloading ? _updateCoordinator.DownloadProgress : null;` | 横幅底部确定进度（本机下载） | 可选（默认扫光即可；文案已含百分比） |
| `RemoteViewModel` | 成功瞬态（或 Toast） | 重连成功反馈 | 可选 |

其余所有绑定均使用现有属性（`UpdateStatusTitle/Description`、`VersionText`、`UpdateChannelText`、`LastUpdateCheckText`、`AvailableVersionText`、`ReleaseNotesText`、`UpdateProgress`、`UpdateProgressText`、`HasUpdateError`、`UpdateErrorText`、`IsForcedUpdate`、`CanSkipUpdate`、`ShowUpdateAvailableCard`、`ShowUpdateUpToDate`、`IsGrayMiss`、`ShowUpdateSkippedCard`、`IsCheckingUpdate`、`IsUpdateBusy`、`IsUpdateDownloading`、`IsInstallingUpdate`、`IsUpdateDownloadedReady`、`CheckUpdateCommand`、`InstallUpdateCommand`、`RetryUpdateCommand`、`SkipUpdateCommand`；远控 `ShowUpdateBanner`、`UpdateBannerText`、`IsPeerUpdating`、`IsConnected`、`IsUpdating`）。

**文案微调建议（仅只读文案，可选）**：
- `UpdateStatusTitle`：`Verifying` 返回「正在校验 vX」（现为「正在下载 vX」）。
- `UpdateStatusTitle`：`Ready` 非强制为「更新已就绪」（现有），强制为「强制更新已就绪」（现有）。
- `UpdateStatusDescription`：`GrayMiss` 改为「当前版本 vX 已是当前渠道最新可用版本。」（与中性提示条配合，避免重复「未命中灰度」）。
- `UpdateStatusDescription`：`Available` 可补充「点击「立即更新」安装并重启」（现有描述只给大小，主按钮已表达）。

---

## 5. 与现有 design/ 基线一致性说明与改动影响范围

### 5.1 一致性对照

| 基线项（DESIGN_SPEC v1.0） | 本规范承接方式 |
| --- | --- |
| §2.1 色彩 Token | 全部复用既有变量；仅新增 11 个更新/横幅专用变量（`--update-*`、`--z-update-banner`）与 1 个层级变量；未修改任何既有色值 |
| §2.2 字体字号 | 沿用 `--font-sans / --font-display / --font-mono` 与基线字阶；新增 20px Hero 标题（介于 H2 19 与 H1 25）、28px 大号进度（数字场景） |
| §2.3 圆角/阴影/模糊 | 卡片 14 / 按钮 10 / 胶囊 6 / 进度 999 与基线一致；强制卡与失败卡仅叠加语义描边与柔光；玻璃仅用于覆盖在视频上的横幅 |
| §2.4 间距/层级 | 4pt 栅格；内容最大宽 1220 与设置页一致；新增 `--z-update-banner: 56`，明确高于工具栏 40 / 控制中心 50 / 热区 55、低于抽屉 90 / 弹窗 100 / Toast 120 |
| §3.1 按钮规范 | 完全沿用 `.btn--ink / .btn--secondary / .btn--ghost` 状态机（hover -1px、press scale .975、focus 3px 环、loading 0.68s 环、箭头右移 4px）；仅固定更新页高度 38 / r10 |
| §3.3 状态与标签 | 沿用胶囊/徽标形状与字号；新增语义组合：绿色「已是最新/已就绪」、琥珀「强制更新」、红色「更新失败」、中性「灰度未命中/已跳过」 |
| §3.4 悬浮层 / §4.3 远控窗口 | 横幅与网络胶囊同族深色玻璃；位置参照会话胶囊（top 60），避让规则与层级表延续 §2.4；不改变工具栏、控制中心、断线卡片既有规格 |
| §4.4 设置页 | 第 5 Tab 使用同一 Tab 行、标题、双栏栅格、白卡、按钮与表单视觉语言；不引入弹窗式更新界面 |
| §7 动效规范 | 全部沿用既有 `--ease-out / --ease-std / --ease-spring` 与时长 token；新增循环动效均为低速（≥0.68s/周期，<3Hz）；完整支持 `prefers-reduced-motion` |
| §8.2 WPF 映射 | 资源均映射为 `SolidColorBrush / CornerRadius / CubicEase / Storyboard`；玻璃在 WPF 退化为 76% 深色纯色，不降低对比度；XAML 片段直接消费 `Tokens.xaml / Icons.xaml / Controls.xaml` 现有资源键 |

**未改变**：登录页、设备列表页、远控窗口（除横幅）、设置前 4 个 Tab、壁纸规则、壁纸裁切与卡片样式、控制中心结构、现有 `DESIGN_SPEC.md` v1.0 正文（建议后续合并为 v1.1 时把本文件 §2–§3 摘要并入，当前保持增量以便评审）。

### 5.2 文件改动清单

| 文件 | 动作 | 说明 |
| --- | --- | --- |
| `design/assets/css/tokens.css` | 修改（仅追加） | 追加 11 个 `--update-*` 变量 + `--z-update-banner: 56`；不修改既有值，不影响任何现有页面 |
| `design/assets/css/update.css` | 新增 | 更新页 + 远控横幅 + 原型状态条样式；全部消费 tokens 变量 |
| `design/assets/js/update.js` | 新增 | 原型状态切换/流程模拟/进入动效；不进入产品构建 |
| `design/update.html` | 新增 | 更新页高保真原型（11 个状态，默认「可更新」） |
| `design/remote-update.html` | 新增 | 远控横幅高保真原型（9 个演示形态，含断线卡片对照） |
| `design/xaml/UpdatePage.xaml` | 新增 | 可直接合并的 WPF 更新页模板与样式 |
| `design/xaml/RemoteUpdateBanner.xaml` | 新增 | 可直接合并的 WPF 远控横幅模板与动效 |
| `design/UPDATE_DESIGN_SPEC.md` | 新增 | 本规范 |
| `design/index.html / settings.html / remote.html / devices.html / login.html / design-system.html` | 未改 | 保持 v1.0 已验证状态；如需在首页增加「更新页」预览卡，建议后续统一并入 v1.1 交付首页 |

### 5.3 对客户端实现的预期改动（设计师未改 src/）

| 源码文件 | 预期改动 | 风险 / 备注 |
| --- | --- | --- |
| `src/P2PRemote.App/App.xaml` | 合并 `UpdatePage.xaml` / `RemoteUpdateBanner.xaml`（或写入 `Resources/`） | 合并顺序需在 Tokens/Icons/Controls 之后，否则 `StaticResource` 解析失败 |
| `src/P2PRemote.App/Views/SettingsView.xaml` | 第 5 Tab 内容替换为 `<ContentControl ContentTemplate="{StaticResource UpdateTabTemplate}"/>` | 原 Tab 5 的 590 行占位结构删除；其余 4 Tab 不变；需在交互桌面会话做真实视觉验收（构建机 Session 0 无法截图） |
| `src/P2PRemote.App/ViewModels/SettingsViewModel.cs` | 新增 2 个只读派生属性（`IsDownloadingUpdate` / `IsVerifyingUpdate`）；可选文案微调 | 不改状态机、命令、网络；`OnPropertyChanged` 需在 `RefreshUpdateProperties` 中同时通知这两个属性（否则 XAML 状态不刷新）⚠ |
| `src/P2PRemote.App/Views/RemoteWindow.xaml` | 替换更新横幅为 `ContentControl + RemoteUpdateBannerTemplate`，保持 `Panel.ZIndex=56` 与 `Margin="230,60,230,0"` | 不要修改 VideoArea 布局；不要绑定到视频子窗口；保留顶部热区 55 逻辑 |
| `src/P2PRemote.App/ViewModels/RemoteViewModel.cs` | 无需改动即可运行三形态；可选：全部提示状态时收起控制中心、暴露 `UpdateBannerProgress`、重连成功 Toast/瞬态 | 不要改 `OnSessionEnded` / `PeerReconnectLoopAsync` 的错误判定；保持 `IsFailed=false` |
| `src/P2PRemote.App/Resources/Tokens.xaml` | 可选：同步追加 `Upd.*` 画刷与 `Dur.*`（若希望与设计 Token 单一来源） | 片段内已本地定义，未同步也能编译运行 |
| `tests/*` / `server/*` | 无影响 | 本设计不涉及协议、服务端与自替换逻辑 |

### 5.4 已知取舍与后续建议

1. **Markdown 更新说明**：当前 `ReleaseNotesText` 为原始 Markdown 文本。若暂不做 Markdown 渲染，原型中的标题/列表排版退化为纯文本换行；建议后续接轻量受控渲染（禁止原始 HTML，限制 16 KiB，沿用清单约束）。
2. **成功瞬态**：当前 `UpdateCoordinator` 成功后仅日志记录，旧进程退出、新进程启动后不再有 `Succeeded` 阶段（页面显示 Idle/检查中）。更新页不设计「更新成功」持久卡；远控重连成功建议用 2.4s 瞬态横幅或 Toast（可选）。
3. **横幅进度数值**：现有 `UpdateBannerText` 已包含百分比；底部进度线默认使用不确定扫光。若暴露 `UpdateBannerProgress`，本机下载形态可改为确定进度（与 `update.css` 中 `data-progress` 确定态一致）。
4. **WPF 玻璃与圆角**：WPF 无 cross-window 背景模糊；横幅使用 `#C20C131F` 深底 + 阴影即可达到规范可读性，不必强上 `AcrylicBrush`（避免 Win10 兼容与性能问题）。横幅圆角 22 对 WPF `Border` 有效（非窗口）。
5. **自动隐藏**：更新期间应固定工具栏可见；现有 `IsChromeVisible=true` 在事件时刻设置，但若用户未固定且 2.2s 后自动隐藏逻辑触发，横幅独立于 chrome 不受影响（`ShowUpdateBanner` 不受 `IsChromeVisible` 控制，现有实现如此）。建议在 `CanAutoHide` 条件中加入 `!IsUpdating`（属行为小优化，可选）。
6. **设计稿预览图**：`design/assets/img/preview-*.jpg` 为 v1.0 截图，本次未更新预览图；如需首页预览卡，可在最终 UI 验收后补 `preview-update.jpg` / `preview-remote-update.jpg`。

---

## 6. 交付自检清单

- [x] 更新页覆盖 9 个必选状态：检查中、已是最新、可更新、下载中（带进度）、校验中、安装中、失败可重试、强制更新、灰度未命中；另含已就绪、已跳过、服务未启用补充状态。
- [x] 强制更新 vs 可跳过更新：琥珀顶部条 + 锁 + 徽标 + 说明条 + 无跳过按钮；可更新有「跳过本次 / 稍后」且可随时重新检查。
- [x] 灰度未命中：绿色「已是最新」+ 中性「灰度未命中」徽标 + 中性解释条，无警告色，不误报失败。
- [x] 更新页采用设置页双栏正式布局（非弹窗）：标题、Tab、白卡、边距、圆角、阴影、字号均给出具体数值与 XAML/HTML 对应实现。
- [x] 按钮动效参数完整：时长（90 / 160 / 200ms）、缓动（`cubic-bezier(.2,.8,.2,1)`、`(.22,1,.36,1)`、spring `(.34,1.56,.64,1)`）、hover -1px、press .975、阴影、焦点环、disabled、loading 环、箭头右移。
- [x] 远控横幅三形态定义清晰：控制端自身更新（旋转环 + 本机 chip + 进度线）、被控端更新（显示器图标 + 被控端 chip）、恢复连接中（同步箭头 + 自动重连中脉冲 chip + 画面暗化），位置 top 60 居中、高 44、两侧 230 预留、z-index 56。
- [x] 层级关系明确：视频 10 < 会话/网络 30 < 工具栏 40 < 控制中心 50 < 热区 55 < 横幅 56 < 抽屉 90 < 弹窗 100 < Toast 120；与断线错误卡片互斥；更新期间不出现断线错误。
- [x] 进出动效：进入 240ms `cubic-bezier(.22,1,.36,1)` translateY -8 → 0 / opacity 0→1；退出 160ms；同形态状态更新不重播入场；reduced-motion 降级。
- [x] 与现有 `tokens.css / DESIGN_SPEC.md / Controls.xaml / Tokens.xaml / Icons.xaml` 一致；新增 Token 均为追加，不破坏既有页面。
- [x] 直接落地物：`update.html`、`remote-update.html`（可在本地 HTTP 服务下直接打开，已验证渲染）；`xaml/UpdatePage.xaml`、`xaml/RemoteUpdateBanner.xaml`（XML 语法有效、绑定现有 VM 属性、含资源合并说明）。
- [x] 未改动任何业务逻辑代码；未改动 `src/` 文件。
- [x] 影响范围与需同步点已列明（尤其是 `RefreshUpdateProperties` 需通知新增的两个派生属性、App.xaml 资源合并顺序、更新期间控制中心禁用与自动隐藏）。

---

*交付自检：本规范与原型、XAML 片段、tokens 增量同源；后续若调整任何色值/尺寸/时长，请同步修改 `update.css`、`tokens.css`、`xaml/*.xaml` 与本文件对应表格，并在真实交互桌面（Windows 会话，非 Session 0）完成一次视觉验收。*
