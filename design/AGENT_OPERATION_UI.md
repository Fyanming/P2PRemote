# P2PRemote「Agent 操作」界面与交互设计规范

| 项目 | 内容 |
| --- | --- |
| 版本 | v1.0 |
| 日期 | 2026-12-26 |
| 范围 | Agent 操作的控制端设置/会话、被控端设置/确认/可见性/审计、状态与异常；**仅设计，不含客户端实现代码** |
| 视觉基准 | 沿用 `design/DESIGN_SPEC.md` v1.0 与 `design/assets/css/tokens.css`（网易 UU 远程视觉语言：冷调浅灰蓝底、墨黑主行动、蓝色只给焦点、绿色只给在线、红色只给危险） |
| 输入依据 | `AGENT_OPERATION_ARCH.md` §4/§5/§7（含 D1–D14）、`design/DESIGN_SPEC.md`、设计基线 `/home/trae/p2premote-design-baseline/`、客户端实现分支 `feat/agent-operation-client`（`940bfcef`）的 API 与状态机 |
| 交付物 | 本文件；高保真原型 `design/agent-operation.html`（样式 `assets/css/agent.css`、交互 `assets/js/agent.js`，复用 `tokens.css` / `app.css` / `app.js`） |
| 原型入口 | 浏览器打开 `design/agent-operation.html`；支持深链 `#场景/状态`，如 `#c-sessions/running`、`#h-confirm/danger`、`#h-settings/admin` |
| 状态 | 设计定稿 + 可交互高保真原型；待客户端开发评审 WPF 落地成本与「首次接入授权门控」的最小实现语义 |

> 本文所有新增界面均为 **MVP 设计**；原型中的命令输出、设备在线状态、Harness 进程信息等为演示数据。实现分支中已存在的接口、状态机、错误码与本文对齐；尚不存在的 UI 能力（如 WPF 确认弹窗、托盘指示器、首次接入授权门控）在文中明确标注「待实现 / 需确认」，不写成已实现。

---

## 0. 交付物、场景索引与阅读顺序

**阅读顺序**：本文件 §1–§3（目标/原则/信息架构）→ §4–§6（逐界面规范）→ §7（异常矩阵）→ §8–§10（组件/动效/WPF 落地）→ 打开 `design/agent-operation.html` 逐场景核对。

### 0.1 原型场景索引

| 场景 ID | 原型导航名 | 覆盖状态（`#场景/状态`） | 对应章节 |
| --- | --- | --- | --- |
| `c-settings` | 设置 · Agent 接入 | `off` 未启用 / `on` 已启用 / `rotated` Token 已轮换 / `v426` 426 门控 | §4 |
| `c-sessions` | Agent 会话 | `waiting` / `running` / `done` / `cancelled` / `denied` / `unknown` / `e2e` / `offline` / `token` / `v426` | §5、§7 |
| `c-auth` | 首次接入授权 | 弹窗默认态；允许 / 拒绝 / 重置 | §5.6 |
| `c-audit` | 控制端审计 | 列表 / 过滤 / 搜索 / 详情 | §5.5 |
| `h-settings` | Agent 操作设置 | `off` 默认关闭 / `on` 已开启 / `admin` 已允许管理员；总开关/管理员开关确认弹窗 | §6.1 |
| `h-confirm` | 逐条确认 | `normal` 普通 / `danger` 危险二次确认 / `admin-request` 管理员模式请求 / `admin-cmd` 管理员命令 / `timeout` 超时拒绝 | §6.2 |
| `h-indicator` | 可见指示器 / 托盘 | `waiting` 等待确认 / `running` 执行中 / `stopped` 已停止；托盘菜单、一键停止 | §6.3 |
| `h-audit` | 审计查看器 | 列表 / 筛选 / 搜索 / 行详情 / 导出 | §6.4 |
| `overview` | 状态与异常矩阵 | 6 个必须异常卡片 + 其他错误码表，可跳转对应场景/状态 | §7 |

原型内交互（均可点击）：状态切换 chips、开关、Token 显示/隐藏/复制/轮换、设备勾选计数、Harness 授权允许/拒绝/撤销、会话取消与流式输出、等待确认倒计时、确认弹窗倒计时与拒绝/允许一次、危险二次确认（勾选启用红色按钮）、托盘菜单、一键停止、审计过滤/搜索/行详情、异常总览跳转。

---

## 1. 设计目标与边界

### 1.1 目标

1. **安全默认可见**：用户在任何时刻都能清楚看到「是否有 AI 智能体正在操作我的电脑、来自哪台设备、正在执行什么、如何立刻停止」。
2. **控制端只观测、被控端才授权**：控制端界面不提供「允许执行」按钮；唯一授权点是用户在被控电脑上逐条点击「允许一次」。
3. **无内置 AI**：不提供对话面板、输入框、模型配置；Harness 由用户自行选择与运行，P2PRemote 只提供本机接口与必要的接入/授权/审计界面。
4. **沿用现有视觉语言**：全部颜色/字号/圆角/阴影/动效复用 `tokens.css` 与 `DESIGN_SPEC.md`；不新增品牌色，不引入深色主题；远控窗口等既有页面不回归。
5. **状态诚实**：不伪造在线状态（服务端 `presence` 固定 `unknown`）、不伪造能力（未实现项不显示可点入口）、不把超时/拒绝/未知结果包装成成功。

### 1.2 范围边界（对应架构 D1–D14）

| 做 | 不做 |
| --- | --- |
| 控制端设置「Agent 接入」Tab、Harness 首次接入授权、Agent 会话监控、取消、控制端审计 | 内置模型 / 内置 AI 面板 / 对话输入 / 自然语言解析 |
| 被控端 Agent 操作设置、逐条确认弹窗、危险命令二次确认、管理员请求确认、常驻可见指示器/托盘、本机审计查看器 | 无人值守 / 自动批准 / 「本会话全部允许」/「记住命令」/ 隐藏或静默执行 |
| 仅同账号设备（跨账号设备码+密码不开放给 Agent） | 跨账号 Agent、服务端审计汇总、远程拉取被控端审计 |
| 仅 Windows 被控端 | 远程终端 PTY UI（`pty_*` 预留，MVP 不提供界面）、文件传输/剪贴板/端口映射 UI |

### 1.3 关键交互决策（评审重点）

| # | 决策 | 理由 |
| --- | --- | --- |
| K1 | 控制端设置新增**独立 Tab「Agent 接入」**（排在「远控与安全」之后），会话与审计作为侧栏分组「Agent 操作」下的独立入口；**不新增 AI 对话入口** | 设置项较多（Token/设备范围/Harness/高级约束），独立 Tab 避免撑爆「远控与安全」；侧栏入口让会话与审计可长期停留 |
| K2 | 等待确认时控制端**只展示状态与倒计时**，无「允许」按钮，并写明「控制端无法代为确认」 | 被控端是唯一授权点；避免用户误以为可在控制端放行 |
| K3 | 确认弹窗**默认焦点在「拒绝」**，Esc / 关闭 / 失焦 / 超时均视为拒绝；主按钮为墨黑「允许一次」，无任何「记住/全部允许」 | 默认拒绝（D5）；防止误触 Enter 放行 |
| K4 | 危险命令与管理员命令采用**同一弹窗内两步二次确认**：第一步「允许一次…」→ 第二步勾选核对项后启用红色确认按钮；**倒计时不重置**，可「返回上一步」 | 不叠加多层弹窗造成焦点丢失；倒计时连续保持压力；二次确认必须显式动作 |
| K5 | 管理员权限四道门：控制端「允许管理员请求」默认关 → 被控端「允许管理员权限请求」默认关 → 每次会话 `admin_mode_request` 本机确认 → 每条管理员命令仍逐条确认 + 二次确认；会话结束即失效 | 对应架构 §7.1 L5 与 `ExecPolicyEngine`；UI 不提供任何远程修改被控端开关的入口 |
| K6 | Token 默认**掩码仅露后 4 位**；轮换需二次确认，旧 Token 立即失效、清空 Harness 授权、**保留允许设备范围** | 降低肩窥/截图泄露；轮换后必须重新确认 Harness 但无需重配设备 |
| K7 | 允许设备**空选 = 全部拒绝**；首次 Harness 接入弹窗把「进程来源 + 设备范围」一次确认；关闭/Esc = 拒绝 | 保守默认（D7）；避免「有 Token 就默认可操作所有设备」 |
| K8 | 异常采用**就地横幅 + 状态卡片 + 明确动作**（重试 / 前往设置 / 查看审计），不弹全局错误框；`job unknown` 用琥珀中性色、不自动重跑；426 用**禁用而非隐藏** | 异常需可恢复、可解释；`unknown` 不是失败也不是成功；隐藏功能会让人以为消失 |
| K9 | 被控端悬浮指示器**不可隐藏**，提供一键「立即停止并断开」且**无需二次确认**；托盘常驻高亮 | 停止是安全方向，应立即生效（D5/§7.3） |
| K10 | 审计默认脱敏命令、保留 SHA-256、不记输出全文；控制端/被控端通过 `hostAuditId` 关联；双端均保留 90 天 | 对应 §7.4 与 `AuditRedactor`；避免审计成为二次泄露源 |

---

## 2. 设计原则（延续 DESIGN_SPEC）

1. **清透留白，冷调底**：`--bg-window #F0F5F8` / `--bg-panel #F8FBFD` / `--bg-card #FFFFFF`；新增的确认弹窗与审计页沿用白色卡片 + 1px `--line` 描边 + `--shadow-card`。
2. **墨黑承担主行动**：控制端/被控端的主按钮（启用并生成 Token、允许一次、允许接入、检查更新）用 `.btn--ink`；危险确认用 `.btn--danger`；「拒绝」用 `.btn--secondary`。
3. **蓝色只给焦点，绿色只给在线/完成，琥珀只给等待/管理员，红色只给危险/拒绝**：
   - 普通风险：`--brand-50 / --brand-700`；
   - 危险命令：`--danger-soft / --danger-600`；
   - 管理员：`--warn-soft / #986800`；
   - 等待确认：`--warn-soft` 底 + `--warn` 进度；
   - 运行中：`--brand-50 / --brand-600`；
   - 完成：`--online-soft / #129b22`；
   - 结果未知：`--warn-soft` + 灰/琥珀（不红不绿）。
4. **来源自报必须标注**：`requester`、`reason` 来自 Harness，属不可信输入；界面在值后加小字「自报，仅供参考」，与「对端身份（E2E 已验证）」视觉区分。
5. **动效克制、可打断**：只动 `transform / opacity`；倒计时/进度用宽度线性过渡；`prefers-reduced-motion` 下停止脉冲与缩放。
6. **一句话说清后果**：每个开关/危险操作都在描述里写明「会发生什么、不会发生什么、如何撤销」。

---

## 3. 信息架构与入口

### 3.1 控制端（P2PRemote.App）

| 位置 | 内容 | 说明 |
| --- | --- | --- |
| 设置 › Agent 接入（新增第 3 个 Tab） | 接入开关、监听 127.0.0.1:47821、Token 生成/复制/轮换、允许设备、Harness 授权、高级约束（允许管理员请求 + 只读限制）、接入信息、最近接入事件、426 横幅 | Tab 顺序：显示与画质 / 远控与安全 / **Agent 接入** / 快捷键 / 关于 |
| 侧栏 › Agent 操作（新增分组） | 「Agent 会话」（带活跃会话计数）、「审计记录」 | 分组图标沿用蓝色圆角方形图标体系；不出现「AI 助手」「对话」字样 |
| Agent 会话页 | 会话列表、当前作业、流式输出、取消作业、最近作业、审计入口、接入设置入口、异常横幅 | 仅观测与取消；无输入框、无聊天记录 |
| 首次接入授权弹窗 | 新 Harness 进程信息、Token 指纹、设备范围勾选、权限说明、拒绝/允许接入 | 模态覆盖在会话页之上 |
| 审计记录页 | 控制端审计列表、过滤/搜索、详情、导出 JSONL | 与 `GET /v1/audit` 同源；保留 90 天 |

**入口原则**：不新增一级导航「AI」；Agent 操作是远控能力的一部分，放在设置与侧栏「Agent 操作」分组中。设备列表/远控窗口/控制中心不新增 Agent 入口（避免扩大范围）。

### 3.2 被控端（P2PRemote.Host，Windows）

| 位置 | 内容 | 说明 |
| --- | --- | --- |
| Host 窗口 › Agent 操作 | 总开关、权限与确认（命令范围/危险策略/管理员/无人值守说明/确认超时）、审计、状态、可见性保证、本机限制 | 仅本机可改；控制端与 API 只读 |
| 逐条确认弹窗 | 普通命令 / 危险命令二次确认 / 管理员命令二次确认 / 管理员模式请求 | 系统级置顶模态，默认拒绝 |
| 常驻可见指示器 | 屏幕顶部居中悬浮条 + 托盘图标/菜单 + 开始/结束 Toast | 会话期间不可隐藏；一键停止 |
| 审计记录窗口 | 本机权威审计查看、过滤、详情、导出、打开目录 | 读取 `%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl` |
| 托盘菜单 | 打开 Agent 操作设置 / 查看审计记录 / 立即停止并断开 / 退出 P2PRemote Host | 关闭 Host 窗口不退出进程；指示器不消失 |

**层级顺序（高 → 低）**：确认弹窗（系统置顶）> 悬浮指示器（Topmost，不抢焦点）> Host 设置窗口 > 托盘菜单 > 系统任务栏。

### 3.3 角色与流程总览

```text
Harness（用户自行运行）
   │ ① 首次携带 Token 连接 ──▶ 控制端弹出「新的 Harness 请求接入」→ 允许并勾选设备范围
   │ ② POST /v1/sessions ─────▶ 控制端建立同账号 E2E 会话（失败见 §7）
   │ ③ POST /v1/sessions/{id}/exec
   ▼
控制端会话页：等待被控端确认（仅展示倒计时，不可代确认）
   │
   ▼  exec_request（信道 4）
被控端逐条确认弹窗（60s 倒计时，默认拒绝）
   ├─ 拒绝 / 关闭 / 超时 ──▶ exec_denied（USER_REJECTED / CONFIRM_TIMEOUT）──▶ 控制端「已拒绝 / 超时拒绝」
   └─ 允许一次 ──▶ [危险/管理员：二次确认] ──▶ exec_accepted → running
                                        ├─ 流式输出 exec_output ──▶ 控制端终端
                                        ├─ 控制端取消 exec_cancel ──▶ cancelled
                                        └─ exec_exit ──▶ 控制端「已完成 / 超时 / 失败」
```

---

## 4. 控制端设置 › Agent 接入

原型：`#c-settings/off`、`#c-settings/on`、`#c-settings/rotated`、`#c-settings/v426`。

### 4.1 布局

- 复用设置页外壳（侧栏 232 / 标题栏 56 / 内容面板左上 18 圆角 / 内容内边距 `20 28 28`）。
- 页头：H1「设置」24/730 + 副标题「偏好会自动保存到当前账号；Agent 接入相关设置仅保存在本机。」+ 右侧「设置说明」幽灵按钮。
- Tab 行新增「Agent 接入」（选中蓝条 22×2.5，spring 展开）。
- 内容双栏：`minmax(0, 1.58fr) minmax(292px, .92fr)`，间距 14；卡片为既有 `.settings-card`（白底、1px `--line`、圆角 14、内边距 15/17）。
- 顶部可选横幅（信息/成功/警告/危险，见 §8.2）横跨双栏。

### 4.2 状态机

```text
            ┌──────────── 关闭/停用（确认）────────────┐
            ▼                                          │
       [未启用 off] ──启用（确认，生成 Token）──▶ [已启用 on] ──轮换（确认）──▶ [已轮换 rotated]
            ▲                                          │                          │
            └──────────── 停用（确认）──────────────────┴──────────────────────────┘
任意状态 ── Auth/Punch 返回 426──▶ [版本门控 v426]（只读禁用态；升级后回到启用前状态）
```

| 状态 | 横幅 | 接入开关 | Token 卡 | 设备范围 | Harness 授权 |
| --- | --- | --- | --- | --- | --- |
| `off` 未启用 | 蓝色说明：默认关闭、无内置模型 | 关；点击弹「启用 Agent 接入？」确认 | 空态「尚未生成 Token」；复制/轮换禁用 | 可见但禁用（`.agent-disabled`），提示启用后配置 | 不显示或空 |
| `on` 已启用 | 绿色成功：已启用 · 监听 127.0.0.1:47821 · N 个 Harness 已授权 | 开；点击弹「停用 Agent 接入？」确认 | 掩码 `••…9f2c`；眼睛/复制/轮换可用 | 可勾选同账号设备，底部「已选 N / 4 台」 | 列出已授权 Harness + 撤销 |
| `rotated` 已轮换 | 琥珀警告：旧 Token 立即失效（401 TOKEN_INVALID），已连接 Harness 已断开 | 开 | 新掩码 `••…4c7a`，标注「刚刚轮换 · 旧 Token 已失效」 | 只读展示「范围保持不变」 | 空态：需重新授权 |
| `v426` 版本门控 | 红色危险：426 Upgrade Required + 最低版本 + 检查更新 | 禁用关 | 禁用空态「版本门控生效期间不可用」 | 禁用 | — |

### 4.3 卡片与字段规格

**左列 1 · 接入开关**

| 项 | 规格 / 文案 |
| --- | --- |
| 开关行 | 标题「启用 Agent 接入（本机 HTTP + WebSocket API）」；描述「仅监听本机回环地址 **127.0.0.1:47821**，拒绝非回环来源并校验 Host 头；不返回 CORS 通配头。启用时自动生成 Token。」；右侧 `.switch` 38×22 |
| 元信息 chips | `监听 127.0.0.1:47821` / `仅本机回环` / `协议版本 1` / `限流 120 req/min`（启用后追加 `1 个 Harness 已授权`、`0 个活跃会话`） |
| 启用确认弹窗 | 标题「启用 Agent 接入？」；列表：仅监听 127.0.0.1:47821 / 自动生成 64 位 hex Token / 允许设备默认为空 / 每条命令仍需被控端逐条确认；主按钮「启用并生成 Token」 |
| 停用确认弹窗 | 标题「停用 Agent 接入？」；说明将断开 Harness 并取消运行中作业、Token 保留；主按钮「停用接入」 |
| 禁用规则 | 426 下开关 `disabled` 且整组 `.agent-disabled`；仅设置页可改，API `PATCH /v1/settings` 不可改 `apiEnabled`/`listen`/`tokenConfigured`/`allowAdminRequest` |

**左列 2 · API Token**

| 项 | 规格 / 文案 |
| --- | --- |
| 标题行 | 图标 +「API Token」；右侧 hint「64 位 hex · 创建于 16:02」/「DPAPI 本机存储」 |
| Token 框 | 高 46、圆角 11、`#F4F8FB` 底、1px `--line-2`；等宽 12.5/600；**默认掩码** `•…9f2c`（仅露后 4 位）；右侧眼睛（显示/隐藏）+ 复制图标按钮；显示后为 64 位 hex，等宽可选中 |
| 操作行 | 次级「复制 Token」+ 幽灵「轮换 Token」；右侧小字警示「轮换后旧 Token 立即失效」 |
| 安全提示 | 「Token 等同本机接入凭据：不要发到聊天、截图或提交到仓库；只通过请求头 **Authorization: Bearer** 传递，不放在 URL query。」 |
| 轮换确认 | 标题「轮换 Token？」；列表：旧 Token 立即失效无法恢复 / 已授权 Harness 需重新确认 / 允许设备范围保持不变 / 审计只记轮换与 401 事件不记内容；主按钮「轮换 Token」；确认后切 `rotated` 并 Toast 警告「Token 已轮换，旧 Token 立即失效」 |
| 实现对齐 | 对应 `AgentTokenStore`：32 字节随机 → 64 位 hex；DPAPI(CurrentUser)；`%LocalAppData%\P2PRemote\agent\api-token.dat`；常量时间比较；日志不记录 |

**左列 3 · 允许操作的设备**

| 项 | 规格 / 文案 |
| --- | --- |
| 标题行 | 「允许操作的设备」；hint「仅同账号 · 跨账号不开放」/「空选 = 不允许任何设备」 |
| 行结构 | 44px 行：复选 16px（圆角 5，选中 `--brand-500` 白勾）+ 设备名（12.5/620）+ 可选徽标（`常用` 绿）+ 副行 `设备码 · 系统 · 分辨率`（11 等宽数字） |
| 底部 | 左说明「仅同账号设备可被操作；未勾选的设备返回 403 DEVICE_NOT_ALLOWED。」；右计数「已选 2 / 4 台」；选 0 时说明变琥珀加粗「当前未允许任何设备（空选 = 全部拒绝，返回 403 DEVICE_NOT_ALLOWED）」 |
| 数据契约 | 勾选直接对应 `PATCH /v1/settings { allowedDeviceIds }`；仅同账号设备来自 `GET /v1/devices`；空数组即不允许任何设备 |
| 跨账号说明 | 固定说明「跨账号「设备码 + 密码」连接不开放给 Agent 操作」（对应 D13） |

**左列 4 · Harness 授权**

| 项 | 规格 / 文案 |
| --- | --- |
| 行结构 | 30px 蓝色图标底 + 进程名 `claude-code.exe` + 绿徽标「已授权」+ 副行「允许设备：家里电脑、工作室主机 · 首次接入 16:21 · Token 指纹 …9f2c」+ 幽灵按钮「撤销」 |
| 撤销确认 | 标题「撤销 Harness 授权？」；说明立即断开、下次连接需重新授权、Token 仍有效；确认后行替换为空态 |
| 说明 | 「新 Harness 首次携带有效 Token 连接时，会在本机弹出「新的 Harness 请求接入」并确认设备范围；撤销后下次连接需重新授权。」 |

**左列 5 · 高级约束**

| 项 | 规格 / 文案 |
| --- | --- |
| 允许管理员请求 | 开关（默认关，34×20）；描述「允许 Harness 为单个会话请求管理员模式；仍需被控端本机允许（且被控端已开启管理员权限），每条管理员命令仍逐条确认。默认关闭，API 无法开启。」；对应 `allowAdminRequest`（只读字段，仅设置页可改） |
| 只读限制 chips | `并发会话上限 4` / `默认超时 60s` / `输出上限 1 MiB` / `请求体 ≤ 64 KiB` / `限流 120 req/min`（对应 `AgentSettings` 默认值） |

**右列（3 张卡）**

| 卡片 | 内容 |
| --- | --- |
| 接入信息 | 接口地址 `http://127.0.0.1:47821` + 复制；键值：鉴权 `Authorization: Bearer`、事件流 `WS /v1/events`、协议版本 `v1`、健康检查 `GET /v1/health` |
| 最近接入事件 | 最近 3 条（时间 + 状态点 + 文本），如「16:21 Harness 接入授权通过 · claude-code.exe · 设备范围 2 台」「16:24 401 TOKEN_INVALID · 旧 Token 请求被拒绝」；右上「审计记录 →」跳转 `c-audit` |
| 工作方式 / 安全边界 / 提醒 | 按状态显示：未启用显示「工作方式 + 安全边界」；已启用显示「接入信息 + 最近接入事件 + 提醒」；轮换显示「最近接入事件（含 401）+ 接入信息」；426 显示「为什么会看到这个提示 + 升级提示」 |

### 4.4 426 版本门控提示

- **触发**：Auth / Punch 返回 `426 Upgrade Required`，`code=CLIENT_VERSION_TOO_OLD` 且带 `min_client_version`（实现分支：`AuthApiException.ClientVersionRequired` / `HttpStatus==426`）；或 E2E 能力门控 `426 E2E_CLIENT_VERSION_REQUIRED`（低于 E2E 最低版本，≥ 0.3.0）。
- **位置**：设置 › Agent 接入顶部危险横幅；Agent 会话页顶部同款横幅；会话页空态卡片。
- **文案**：
  - 标题：「客户端版本过低，无法使用 Agent 操作（426 Upgrade Required）」
  - 描述：「服务端要求客户端版本 **≥ v0.4.0**（当前 v0.2.0，code `CLIENT_VERSION_TOO_OLD`）。请升级客户端后重启；现有设置不会丢失。旧版本仍可进行普通远控（legacy），但 Agent 操作依赖 E2E 与版本门控，不会降级明文。」
  - 右侧主按钮「检查更新」→ Toast「当前版本 v0.2.0，需 v0.4.0：请从发布页下载新版客户端（原型演示）」。
- **禁用范围**：接入开关 disabled、Token 卡与设备卡 `.agent-disabled`、高级约束不可用；**不隐藏**任何区块，保留位置让用户知道升级后会回来。
- **E2E 门控变体**：说明「若服务端返回 `E2E_CLIENT_VERSION_REQUIRED`，表示当前版本低于 E2E 最低版本（≥ 0.3.0），同样需要升级。」（复用同一横幅样式与位置）。

### 4.5 控制端设置 · WPF 落地要点

- 在 `SettingsView.xaml` 的 `TabControl`（`DesignTabControl`）新增第 3 个 `TabItem Header="Agent 接入"`，内容建议拆为 `Views/AgentSettingsView.xaml`（UserControl），绑定 `AgentSettingsViewModel`。
- 复用 `Resources/Controls.xaml`：`Card`、`ToggleSwitch`、`BtnInk`、`BtnSecondary`、`BtnGhost`、`BtnSmall`、`IconButton`、`InputBox`（Token 只读显示用只读 `TextBox` + `IsReadOnly`，不绑定日志）；颜色全部用 `Tokens.xaml` 的 `Brush.*`。
- Token 掩码：ViewModel 暴露 `TokenMaskedText`（`••…` + 后 4 位）与 `TokenPlainText`，`RevealToken` 命令切换；复制用 `Clipboard.SetText`；不要把 Token 放进 `ToolTip`、日志、异常消息。
- 轮换/停用/启用/撤销确认弹窗：复用现有 `Overlay` 风格的模态（遮罩 `rgba(12,21,35,.44)` + blur 8；面板 430px、圆角 20、`modalIn` 280ms）。
- 426：`AuthClient` 解析出的 `ClientVersionRequired`/`min_client_version` 存入 `AppState`/`AgentSettingsViewModel.VersionGate`，设置页与会话页绑定同一属性显示横幅；`IsEnabled` 绑定 `!VersionGate.Active`。
- 设备勾选：`ObservableCollection<DeviceItem>` + `CheckBoxDesign`；变更后调用 `PATCH /v1/settings` 或直接更新 `AgentSettings.AllowedDeviceIds`（实现分支已有该模型与 `Snapshot()`）。
- 426/版本信息来自服务端；本地设置不因 426 清空。

---

## 5. 控制端 Agent 会话

原型：`#c-sessions/<state>`、`#c-auth`、`#c-audit`。

### 5.1 布局

- 页头：H1「Agent 会话」+ 副标题「由你的 Harness 通过本机接口 http://127.0.0.1:47821 驱动；P2PRemote 不内置模型，也不提供对话面板。」；右侧：API 状态 chip（`API 运行中 · 127.0.0.1:47821`）、「审计记录」次级按钮、「Agent 接入设置」幽灵按钮（可换行，`flex-wrap` 右对齐）。
- 双栏：会话列表 `286px` + 主区 `minmax(0, 1fr)`，间距 14。
- 主区：异常横幅（按状态）→ 当前作业卡（头 / 命令块 / 步骤条 / 等待横幅或终端 / 说明）→ 最近作业卡。
- 顶部状态 chips（原型演示用，真实实现无此条）：等待确认 / 运行中 / 已完成 / 已取消 / 确认超时拒绝 / job unknown / E2E 失败 / 对端离线 / Token 无效 / 426。

### 5.2 会话列表

| 元素 | 规格 |
| --- | --- |
| 标题 | 「会话」+ 绿色徽标「1 活跃」/ 灰色「0 活跃」/ 琥珀「重连对账」 |
| 会话行 | 高约 58；32px 蓝色图标底（设备）；设备名 12.5/650 + 状态徽标；设备码 10.5 等宽；副行「当前作业 job_xxx · 刚刚活动」；选中态 `--brand-50` 底 + 蓝色 24% 描边 + 柔和投影 |
| 失败行 | 图标底变灰、设备名旁红/琥珀徽标（失败 / 离线不可达）；副行显示错误码与「未建立会话」 |
| 底部说明 | 「仅同账号设备可建立 Agent 会话；跨账号返回 403 CROSS_ACCOUNT_NOT_ALLOWED。同一设备命令串行排队。」（重连态改为重连语义说明） |

### 5.3 当前作业卡

**头部**：标题「当前作业」/「作业」+ 等宽 `jobId` + 状态徽标；右侧动作随状态变化：

| 状态 | 徽标 | 右侧动作 |
| --- | --- | --- |
| `waiting_confirm` | 琥珀「等待被控端确认」 | 「取消作业」次级 |
| `running` | 蓝「运行中」 | 「取消作业」次级（带停止图标） |
| `exited` | 绿「已完成」+ 灰「退出码 0」 | 「查看审计」幽灵 +「复制输出」次级 |
| `cancelled` | 灰「已取消」 | 「查看审计」幽灵 |
| `denied` | 红「已拒绝」 | 「被控端确认视图」幽灵（跳到 `h-confirm/timeout`） |
| `unknown` | 琥珀「结果未知 · 需人工核查」 | 「查看审计」幽灵 +「取消并断开会话」次级 |
| 连接失败（E2E/离线） | 红/琥珀错误码 | 顶部横幅「重试连接」 |

**命令块**：圆角 11、`#FBFDFE` 底；头行 chips：Shell（PowerShell/cmd）、cwd（等宽）、可选「Harness 自报：Claude Code · run-42-step-3」、右侧复制命令图标按钮；代码区等宽 12.5、`PS> ` 提示符弱化。

**步骤条**（4 步）：已提交 → 等待被控端确认 / 已确认（被控端本机）→ 运行中 → 完成。
- 完成步：绿软底 + 绿勾；当前步：蓝描边 + 蓝点 + 3px 蓝色柔环；拒绝/失败：红点红字（`.is-danger`）；连接线完成段绿色 45%。
- 等待确认时第二步文案为「等待被控端确认」；运行中第二步为「已确认（被控端本机）」。

**等待确认横幅**（`.job-wait`）：琥珀软底 + 32% 琥珀描边；左侧 34px 脉冲图标（外圈 1.8s 呼吸）；标题「等待被控端本机用户确认」；说明「只有被控端本机可以点击「允许一次」；拒绝、关闭或超时都会终止本次作业。控制端无法代为确认。」；4px 进度条（宽度按剩余秒数/60 线性过渡）；右侧大号倒计时数字（tabular，20/730）+「秒后自动拒绝」。倒计时归零：标题变「确认已超时，自动拒绝」并 Toast 警告，随后自动切到 `denied` 状态（真实实现以 `job.denied` 事件为准）。

**流式输出终端**（`.agent-term`）：
- 深色 `#0F141B`、圆角 12、头部 `#131922` 带三色圆点 + 标题「作业输出」+ 右侧 `stdout` / 字节数 / 耗时；主体高 232、等宽 12/1.62、可滚动；底部信息条 `job.output · seq 0…` / `自动滚动` / `上限 1 MiB`。
- 输出行 `.agent-term__line`（`is-muted` 灰、`is-ok` 绿、`is-warn` 琥珀、`is-err` 红）；新行 0.2s 淡入上移 6px；光标 7×14 蓝色闪烁（`blink` 1s steps）。
- 空态（等待确认）：「命令尚未执行 · 等待被控端确认后开始输出 · 流式事件 job.output」。
- 已完成/取消：保留输出；取消尾部追加 `^C 已请求取消，正在终止进程树…` 与 `进程已终止（cancelled）`。
- 输出淘汰（`410 OUTPUT_EVICTED`）：终端区域替换为「输出已淘汰 · 仅剩审计摘要」+「查看审计」，不显示空白终端。
- 截断：`truncated=true` 时在底栏显示琥珀徽标「已截断（达到 maxOutputBytes）」。

**说明条**：运行中显示「取消作业：控制端发送 `exec_cancel`，先优雅中断，3 秒后强杀进程树；终态事件 `job.finished(cancelled)`。」；unknown 显示幂等键说明。

**最近作业**：卡片标题「最近作业」+ 右侧「全部审计 →」；行四列：命令（等宽省略）/ 状态徽标 / 退出码或错误码 / 时间；示例：`Get-Content .\build.log -Tail 20` 已完成 退出码 0；`npm run build` 已拒绝 CONFIRM_TIMEOUT；`Stop-Process -Name node` 已取消 cancelled。

### 5.4 作业状态映射（API/WS → UI）

| `job.state` / 事件 | 徽标与颜色 | 终端/横幅 | 说明 |
| --- | --- | --- | --- |
| `queued` | 灰「排队中」 | 空态「等待前一条命令完成」 | 同设备串行队列；`maxConcurrentJobs=1` |
| `waiting_confirm`（`job.waiting_confirm` 事件带 `confirmId/riskLevel/summary/expiresAt`） | 琥珀「等待被控端确认」 | 等待横幅 + 倒计时 | 倒计时以 `expiresAt` 与 Host 为准，UI 仅展示 |
| `running`（`exec_accepted` → `job.state`） | 蓝「运行中」 | 流式终端；`job.output` 按 `seq` 追加 | 单块 ≤ 32 KiB；按 `offset` 累计字节 |
| `exited`（`job.finished`） | 绿「已完成」+ 退出码 | 输出保留 + 底栏 `exited` | `durationMs/outputBytes/truncated/hostAuditId` |
| `cancelled`（`job.finished`） | 灰「已取消」 | 输出保留 + 蓝色说明横幅 | 取消按钮 loading「正在取消…」→ `cancelling` 文案 → 终态 |
| `timeout`（`job.finished`） | 琥珀「已超时」 | 输出保留 + 说明「达到 timeoutMs，Host 已终止进程树」 | 与确认超时不同：这是执行超时 |
| `failed`（`job.finished`） | 红「失败」 | 输出保留 + 错误信息 | `error.code=EXEC_FAILED` 等 |
| `denied`（`job.denied`） | 红「已拒绝」 | 无输出；红色横幅显示 `code` 与 `message` | `USER_REJECTED / CONFIRM_TIMEOUT / POLICY_DENIED / ADMIN_REQUIRED` 等 |
| `unknown`（重连 `job_status`） | 琥珀「结果未知 · 需人工核查」 | 输出标记「不完整 · 断线前」 | 不自动重跑；仅可取消并断开会话 |

**取消交互**：点击「取消作业」→ 按钮禁用并显示「正在取消…」→ Toast「已请求取消作业（exec_cancel），等待进程树终止」→ 收到终态后切 `cancelled` 并 Toast「作业已取消，进程树已终止」。控制端取消**不弹确认框**（安全方向、幂等、`POST /v1/jobs/{jobId}/cancel`）。

**流式性能**：输出按 32 KiB 分块；WPF 侧把 `job.output` 入队并在 UI 线程每 ~60ms 批量追加，避免每块触发一次布局；终端最大保留 ~2000 行/1 MiB（与 Host 上限一致），超出滚动淘汰旧行但保留字节计数；仅当用户位于底部时自动滚动（用户上滚后显示「回到底部」小按钮）；WS 断开后用 `GET /v1/jobs/{jobId}/output?afterSeq=` 补拉。

### 5.5 审计入口

- **入口**：会话页页头「审计记录」、侧栏「Agent 操作 › 审计记录」、最近作业「全部审计 →」、异常卡片「查看审计」、设置页「最近接入事件 › 审计记录」。
- **控制端审计页**（`#c-audit`）：页头「审计记录」+ 副标题「控制端本机审计 · /v1/audit 可查 · 保留 90 天 · 不记录 Token / 设备密钥 / 连接密码。」；统计 chips（记录/会话/作业/拒绝超时/401 错误）；工具栏（搜索 + 分类 chips：全部/会话/作业/确认/错误）；双栏：事件列表 + 详情面板（330px）。
- **事件行**：状态点（蓝=普通请求、绿=成功、琥珀=取消/重连、红=拒绝/错误）+ 事件名（等宽）+ 徽标 + 时间；副行摘要；第三行关联 ID（`ses_` / `job_` / `hostAuditId`）。
- **详情**：事件 + 徽标 + ISO 时间；详情文本；关联 ID（sessionId / jobId / confirmId / deviceId / hostAuditId）；说明（对应 WS 事件/接口）；来源文件 `agent-controller-YYYYMM.jsonl`。
- **覆盖事件**：`api_request`、`session_open`、`session_close`、`exec_requested`、`job_state`、`confirm_result`、`exec_finished`、`exec_denied`、`exec_cancelled`、`reconnect`、`error`（`audit.appended` 可选实时刷新）。
- **导出**：次级按钮「导出 JSONL」→ Toast 确认；不包含 Token/密钥/输出全文。

### 5.6 Harness 首次接入授权弹窗（`#c-auth`）

- **触发**：新的本机 Harness 进程首次携带有效 Token 调用 `/v1/*`（或建立 WS）时，控制端弹出本弹窗；确认前不建立会话、不发送命令。
- **最小实现语义（需客户端开发确认）**：本门控属于控制端本地授权层，不新增远端协议字段。建议 `AgentApiServer` 在 Token 校验通过后检查本地「Harness 授权记录」（按进程指纹：可执行文件路径 + 启动时间/PID + Token 指纹；不含 Token 明文）：未授权时返回 `403 HARNESS_APPROVAL_REQUIRED`（或挂起首个请求 ≤ 20s 等待弹窗结果，二选一，建议先做 403 + Harness 重试，成本低且不阻塞 HTTP 线程）。用户确认后写入授权记录与设备范围；拒绝/关闭写入「已拒绝」审计并继续返回 403。
- **弹窗规格**：宽 590、圆角 20、内边距 20/22；遮罩同现有弹窗；Esc / 右上角关闭 / 点击遮罩 = 拒绝。
- **内容结构**：
  1. 图标（链接）+ 标题「新的 Harness 请求接入」+ 描述「本机进程正在使用你的 API Token 连接 P2PRemote。允许前不会建立任何会话或执行任何命令。」
  2. 进程卡：`claude-code.exe` + 灰徽标「首次接入」+ 等宽路径 `C:\Users\lin\...\claude.exe · PID 18244`。
  3. 元信息 chips：请求时间 / Token 指纹 `…9f2c`（不显示完整 Token）/ `127.0.0.1:47821` / 来源：本机回环。
  4. 设备范围框：标题「允许操作的设备（仅同账号）」+ 计数「已选 1 / 4 台」；4 台设备复选（默认仅勾选全局允许列表中的常用设备或首台）；底部说明「未勾选的设备会返回 403 DEVICE_NOT_ALLOWED；跨账号「设备码 + 密码」不开放给 Agent 操作；空选表示不允许任何设备。」
  5. 权限说明 3 条：只能提交命令作业，不能读取账号 Token/设备密钥/连接密码；每条命令仍需被控端逐条确认，管理员默认关、无无人值守；可随时轮换 Token 或撤销此 Harness 授权。
  6. 底部按钮：「拒绝」次级（默认焦点）+「允许接入 →」墨黑主按钮；脚注「关闭弹窗或按 Esc 视为拒绝。拒绝后 Harness 收到 403 HARNESS_APPROVAL_REQUIRED，Token 保持有效但不建立会话。」
- **设备范围与全局允许列表的关系**：最终可操作设备 = `allowedDeviceIds`（设置页）∩ 该 Harness 授权范围；任一为空则拒绝（`DEVICE_NOT_ALLOWED`）。授权弹窗确认后不修改全局 `allowedDeviceIds`（避免弹窗扩大全局权限）；若全局列表为空，弹窗提示先去设置页配置或在此勾选后同步提示。
- **结果**：允许 → 弹窗关闭，Toast「已允许 Harness 接入 · 设备范围：家里电脑」；背景空态更新为「Harness 已授权 · 等待建立会话」。拒绝 → Toast 警告「已拒绝本次接入（Harness 收到 403 HARNESS_APPROVAL_REQUIRED）」，空态标题变「已拒绝本次 Harness 接入」。

### 5.7 控制端会话 · WPF 落地要点

- 新增 `Views/AgentSessionsView.xaml` + `ViewModels/AgentSessionsViewModel.cs`，挂到主窗口侧栏导航；列表用 `ListBox`/`ItemsControl`（设备数少，无需复杂虚拟化），作业输出用只读 `TextBox`（`IsReadOnly=True`、`AcceptsReturn=True`、`TextWrapping=Wrap`、`VerticalScrollBarVisibility=Auto`、`FontFamily` 用 Cascadia Mono/Consolas）或 `RichTextBox`（若需 stdout/stderr 分色，建议 `FlowDocument` + 固定段落样式）；**不要**用 WebView。
- 数据来源：`AgentSessionPool` 快照 + 事件（`job.state` / `job.waiting_confirm` / `job.output` / `job.finished` / `job.denied` / `session.state`）；建议 ViewModel 订阅本地事件流（与 WS 同源）而非轮询 HTTP；若只走本地 WS，则内置一个本机 WS 客户端订阅 `/v1/events`。
- 输出批处理：`ConcurrentQueue<OutputChunk>` + `DispatcherTimer`（60ms）批量追加；单次追加后若 `IsScrolledToEnd` 为真则 `ScrollToEnd()`；保留行数上限与 `truncated` 徽标。
- 等待确认倒计时：`DispatcherTimer` 1s，基于 `expiresAt` 重算剩余秒数（避免休眠/卡顿漂移）；到 0 不自行改状态，等 `job.denied` 事件（仅把标题置为「已超时」）。
- 首次接入授权弹窗：`Window` 或应用内 `Adorner/Overlay`；设备勾选 `CheckBoxDesign`；确认后调用本地授权存储（`AgentHarnessAuthStore`，DPAPI/本地 JSON）；`HARNESS_APPROVAL_REQUIRED` 处理需与 `AgentApiServer` 同步实现。
- 审计页：复用 `HostAuditViewerWindow` 的表格/详情布局（控制端版本读取 `ControllerAuditSink` 或 `GET /v1/audit`）；过滤/搜索在内存过滤（默认加载最近 200 条，支持 `cursor` 分页）。
- 异常横幅：抽成 `Controls/AgentBanner.xaml`（4 种 Tone），供设置页/会话页复用；按钮 `BtnSmall`/`BtnGhost`。

---

## 6. 被控端（Host，Windows）

原型：`#h-settings/*`、`#h-confirm/*`、`#h-indicator/*`、`#h-audit`。

### 6.1 Agent 操作设置（`#h-settings/off|on|admin`）

**页头**：H1「Agent 操作」+ 副标题「控制本机是否允许同账号设备上的 Harness 请求执行命令；所有策略仅本机可改，控制端与 API 只读。」；右侧 chips `Windows 11 · Host v0.3.0`、`策略版本 v1`。

**状态条**（`.host-statusbar`，白卡圆角 13）：
- 状态点：关=灰；开=绿带 3px 柔环；有活跃会话=蓝呼吸点（`.is-active`）。
- 主文案：`未开启 · 不接受任何 Agent 会话` / `已开启 · 等待连接` / `已开启 · 允许管理员请求（仍需每次会话确认）`；副文案随状态说明后果。
- 右侧徽标：`逐条确认强制开启`（锁图标）、`无无人值守`、`审计保留 90 天`。

**状态机**：

| 状态 | 总开关 | 权限区 | 管理员开关 | 状态条 | 关键提示 |
| --- | --- | --- | --- | --- | --- |
| `off`（默认） | 关 | `.agent-disabled` 禁用但可见 | 关 | 灰点 | 琥珀横幅「开启前请确认你了解以下约束」 |
| `on` | 开 | 可用 | 关 | 绿点 | 绿色横幅「Agent 操作已开启 · 等待连接」+「查看指示器」 |
| `admin` | 开 | 可用 | 开（带琥珀徽标「已允许 · 仍需每次会话确认」） | 绿点 | 绿色横幅 + 管理员说明 |

**总开关**：
- 标题「允许 Agent 操作」+ 状态徽标（未开启灰 / 已开启绿）；描述「开启后，仅同账号且在对方允许列表内的设备可建立 Agent 会话；跨账号设备码不开放。关闭时立即断开现有会话并终止运行中作业。」
- 点击关闭态开关 → 确认弹窗「开启「允许 Agent 操作」？」：列表（每条命令本机弹窗确认 / 无全部允许与无人值守 / 管理员默认关 / 悬浮条与托盘常驻可见可一键停止 / 不随系统启动自动开启）；主按钮「确认开启」。确认后切 `on` + Toast「已开启「允许 Agent 操作」· 等待连接」。
- 点击开启态开关 → 确认弹窗「关闭「允许 Agent 操作」？」：列表（断开活跃会话、终止作业杀进程树 / 管理员模式失效 / 策略与审计保留）；主按钮「确认关闭」。确认后切 `off`。

**权限与确认卡**：

| 行 | 控件 | 文案 / 规则 |
| --- | --- | --- |
| 逐条确认（强制） | 锁定开关（开、disabled）+ 锁图标「不可关闭」 | 「每条命令都必须在本机弹窗点击「允许一次」；默认拒绝、关闭/失焦不视为允许、60 秒超时自动拒绝。不提供「本会话全部允许」。」 |
| 命令范围（Shell） | 两个复选：PowerShell / 命令提示符 cmd（默认全选；取消最后一个时自动恢复并 Toast「至少保留一种 Shell」） | 「仅 Windows 被控端；至少保留一种 Shell。脚本文件内容无法完全预判，逐条确认是主防线。」；对应 `agent_hello.shells` |
| 危险命令策略 | 只读徽标「风险标注 + 二次确认」+ 规则 chips（危险 4 类红、管理员 3 类琥珀） | 规则来自 `ExecPolicyEngine`：危险=破坏性删除/格式化、递归强制删除、下载执行/编码命令/绕过执行策略、凭据读取/横向移动；管理员=服务/注册表/系统配置、账户/权限/提权、关机/重启/系统电源。说明「Host 本地规则权威判定；命中危险规则时弹窗标注风险并要求二次确认（默认聚焦拒绝）。规则只标注风险，不替代逐条确认。」 |
| 允许管理员权限请求 | 开关（默认关）；开启/关闭均弹确认 | 「默认关闭。开启后，Harness 可请求为单个会话开启管理员模式；需你在本机再次确认，仅当前会话有效，会话结束即失效，每条管理员命令仍逐条确认。API / 控制端无法修改此项。」；开启确认列表含风险项；开启后徽标「已允许 · 仍需每次会话确认」 |
| 锁定说明条 | 虚线框 + 锁图标 | 「无人值守：不提供（MVP 禁止）· 无自动批准、无「限时免确认」、无隐藏执行模式 · 确认倒计时 60 秒（超时自动拒绝）· 取消宽限 3 秒后强杀进程树」 |

**审计卡**：标题「审计」+ hint「本机权威 · 保留 90 天」；行标题「本机审计日志（JSONL，append-only）」；描述「默认记录命令并按敏感模式掩码（`password=***` 等），同时保留命令 SHA-256；不记录 stdout/stderr 全文；不记录连接密码、设备密钥、账号 Token、票据、E2E 私钥 / 会话密钥。仅本机查看 / 导出，清除需本机管理员。」；chips `%ProgramData%\P2PRemote\audit\agent-host-YYYYMM.jsonl`、`超过 90 天自动清理`；右侧「查看审计」次级 +「导出」幽灵。

**右栏**：
- 当前状态卡：Agent 操作（未开启/已开启）、活跃会话（无/来源）、本机设备码、Host 版本、允许 Shell、管理员模式（未允许/已允许（仍需每次会话确认））。
- 可见性保证卡：迷你悬浮条预览（深色玻璃 + 绿点 + 来源 + 红色「立即停止并断开」）+ 3 条说明（常驻悬浮条+托盘高亮与开始/结束 Toast；一键停止终止作业杀进程树；无隐藏/静默模式、不随系统启动自动开启、空闲超时断开）。
- 本机限制卡：`单会话并发作业 1` / `输出上限 1 MiB` / `命令超时上限 300s` / `命令长度 ≤ 16 KiB` / `仅 Windows` / `仅同账号`（对应 `HostSettings` 默认值）。

**WPF 落地要点（Host 设置）**：
- Host 进程使用独立窗口（`HostSettingsWindow`）或复用 `MainWindow` 外壳；沿用 `Tokens.xaml`/`Controls.xaml`（可把资源字典链接进 Host 项目，或复制同一 Token 资源）；复用 `ToggleSwitch`、`Card`、`CheckBoxDesign`。
- 绑定 `HostSettings`：`AgentEnabled`、`AdminAllowed`、`ConfirmTimeoutMs`、`MaxConcurrentJobs`、`MaxOutputBytes`、`MaxTimeoutMs`、`AuditRetentionDays`、`PolicyVersion`；`RequirePerCommandConfirm`/`UnattendedAllowed` 只读展示（代码中为只读属性）。修改后写入本机配置并递增 `PolicyVersion`（下次 `agent_hello` 下发）。
- 总开关/管理员开关确认弹窗：本机模态 `Window`（`Owner=HostSettingsWindow`），默认焦点在「取消」。
- 不提供任何来自 API/控制端的策略修改绑定；`GET /v1/devices/{id}/policy` 仅只读展示。

### 6.2 逐条确认弹窗（`#h-confirm/*`）

**通用结构**（宽 620、圆角 20、白底、`--shadow` 大投影；遮罩 `rgba(12,21,35,.46)` + blur 8；进入 `modalIn` 280ms；系统级置顶）：

| 区域 | 规格 / 文案 |
| --- | --- |
| 头部 | 42px 图标底（普通=蓝 / 危险=红 / 管理员=琥珀）+ 标题 17/720 + 风险徽标 + 副行「来自 家里电脑 · 924018573 · E2E 已验证 · 每次仅允许这一条」；右侧倒计时块（大号 24/740 数字 + 「秒后自动拒绝」）+ 关闭图标（aria-label「关闭（视为拒绝）」） |
| 进度条 | 4px 高，普通蓝 / 危险红 / 管理员琥珀；按剩余秒数线性收缩；剩余 ≤ 10s 时数字变红并 0.9s 脉冲、进度条变红 |
| 来源区 | 2×2 网格：来源设备 / 对端身份（E2E 已验证，等宽指纹 `ed25519:7f3c…9a12`）/ Harness（`Claude Code · run-42-step-3` + 小字「自报，仅供参考」）/ 原因（自报） |
| 完整命令区 | 标签「完整命令」+ Shell chip + cwd chip + 复制按钮；代码框等宽 12.5/1.65、`max-height 156` 可滚动、保留换行与空白；**必须显示完整命令与参数**（不省略、不截断、不脱敏；审计才脱敏） |
| 风险/提示条 | 普通：蓝色信息条「本次仅允许这一条命令，执行后立即失效；不提供「全部允许」或「记住命令」。」；危险：红色条「命中危险规则：递归强制删除。该命令会永久删除目录内容且不可恢复。请仔细核对路径；即使允许，也仅允许本次这一条。」；管理员：琥珀条说明规则与「每条管理员命令仍逐条确认」 |
| 底部提示 | 盾牌图标 +「关闭、Esc、失焦或超时均**不会**允许执行；默认拒绝。」 |
| 底部按钮 | 左「拒绝」`.btn--secondary`（**autofocus 默认焦点**）+ 右「允许一次」`.btn--ink`；高 42；两按钮间距 9；拒绝 flex .8 |
| 结果视图 | 操作后同一弹窗内切换（隐藏主体与底部）：46px 结果图标 + 标题 + 说明 + 「重新演示」按钮（原型）；真实实现允许后关闭弹窗并回写 `exec_accepted`，拒绝后关闭并回写 `exec_denied`，同时 Toast 提示 |

**交互规则**：
- 每条 `exec_request` 都触发；不存在「本会话全部允许」「记住命令」「不再询问」。
- 默认拒绝：60s 倒计时（`HostSettings.ConfirmTimeoutMs`）；归零自动关闭并 `exec_denied(CONFIRM_TIMEOUT)`；关闭按钮、Esc、Alt+F4、失焦/关闭窗口均视为拒绝（`USER_REJECTED`）；**只有显式点击「允许一次」才允许**。
- 键盘：初始焦点「拒绝」；Tab 在拒绝/允许/复制/关闭间移动；Enter 触发焦点按钮（默认即拒绝）；Esc = 拒绝（危险第二步 Esc = 返回上一步）。
- 弹窗不显示任何「允许并记住」勾选；不提供「最小化到托盘后自动允许」。

**危险命令二次确认**（`#h-confirm/danger`）：
1. 第 1 步（阅读风险）：步骤条「① 阅读风险 — ② 二次确认」；风险条 + 完整命令；按钮「拒绝」+ 次级「允许一次…」（注意带省略号，表示还有下一步）。
2. 点击「允许一次…」→ 第 2 步：步骤条切到②；出现红色提示条「这是二次确认：请再次确认你已阅读完整命令与风险。确认后仍只允许本次这一条命令。」；出现复选项「我已核对完整命令与路径，确认执行」（默认不勾选）；按钮变为「返回上一步」（默认焦点）+ 红色「确认执行危险命令」（**未勾选时禁用**）；倒计时**继续**不重置；焦点移到「返回上一步」。
3. 勾选后红色按钮启用；点击 → 允许；返回上一步 → 回到第 1 步（复选重置、倒计时继续）。
4. 管理员命令（`#h-confirm/admin-cmd`）复用同一两步结构，标题「Agent 请求执行管理员命令」、徽标「管理员」、风险条命中管理员规则、第二步按钮「确认执行管理员命令」。

**管理员模式请求**（`#h-confirm/admin-request`）：
- 仅当被控端 `AdminAllowed=true` 且控制端 `allowAdminRequest=true` 时出现；单步确认（不要求二次确认，因为它本身不是命令）；标题「管理员模式请求」+ 琥珀徽标；来源区含原因（自报）；琥珀风险条说明「开启后本会话可执行管理员级命令，但每条管理员命令仍需逐条确认；会话结束或断开立即失效」；列表 3 条（仅当前会话有效 / 每条管理员命令逐条+二次确认 / 拒绝或超时通知控制端）；按钮「拒绝」（默认焦点）+ 墨黑「允许开启管理员模式」；倒计时同 60s。
- 允许后 Host 发送 `admin_mode_result { state:"enabled", expiresAt }`；拒绝/超时 `state:"denied"`；不持久化到 `HostSettings`。

**超时拒绝结果**（`#h-confirm/timeout`）：
- 倒计时归零后自动关闭并弹出结果态：标题「确认超时，已自动拒绝」+ 琥珀徽标 `CONFIRM_TIMEOUT` + 倒计时 `00 已超时`；结果说明「已超时，默认拒绝，未执行任何命令。弹窗已自动关闭；Host 已写入本机审计（`confirm_result = timeout` / `exec_denied CONFIRM_TIMEOUT`），控制端将收到 `job.denied` 并展示「本机确认超时，已自动拒绝」。」；动作「查看控制端视图」「重新演示」「查看审计」；底部显示 `hostAuditId` 与命令摘要。

**与实现分支对齐**：`HostConfirmRequest`（ConfirmId/JobId/SessionId/Shell/Command/Args/Cwd/Reason/Requester/RiskLevel/Summary/PeerDeviceId/ExpiresAt）与 `HostAdminConfirmRequest`（SessionId/PeerDeviceId/Reason/ExpiresAt）字段已覆盖弹窗所需；`IHostConfirmPrompt` 返回 `Allowed / Rejected / TimedOut`；当前实现为 `ConsoleHostConfirmPrompt`，WPF 落地时新增 `WpfHostConfirmPrompt : IHostConfirmPrompt`（通过 `Dispatcher.InvokeAsync` 在 UI 线程展示窗口，`TaskCompletionSource<HostConfirmDecision>` 回传；超时由 Channel4Server 的 CTS 取消 → 返回 `TimedOut`）。

**WPF 落地要点（确认弹窗）**：
- `HostConfirmWindow.xaml`：`WindowStyle=None`、`AllowsTransparency=False`（保留阴影用 `DropShadowEffect` 或系统阴影）、`ResizeMode=NoResize`、`ShowInTaskbar=False`、`Topmost=True`、`WindowStartupLocation=CenterScreen`（多屏时取鼠标所在屏工作区居中）；圆角用 `Border CornerRadius=20` + 透明外框；遮罩可用同窗口全屏透明层或单独 `Window`。
- 关闭语义：`Closing` 事件中若未显式选择允许，则 `e.Cancel=true` 并视为拒绝（先记录 `Rejected` 再允许关闭）；`Deactivated` **不**视为允许，也不自动关闭（防误触/防绕过），但可记录失焦时间用于审计；`Alt+F4` 走 `Closing` → 拒绝。
- 倒计时：`DispatcherTimer` 100ms 更新进度条与秒数（基于 `ExpiresAt` 计算剩余，避免漂移）；≤10s 切换 `Urgent` 视觉状态；归零时结果由 Channel4Server 的 CTS 决定（弹窗侧只展示超时结果态并关闭）。
- 键盘：`Loaded` 后 `RejectButton.Focus()`；`KeyDown` 处理 Esc（第 2 步→返回第 1 步；第 1 步→拒绝）；危险第二步 `CancelButton.Focus()`；`IsDefault` 不要设在「允许一次」上（避免 Enter 误放行），可设在「拒绝」或留空。
- 危险二次确认：同一窗口内两个 `Grid` 状态切换（`Step1Panel`/`Step2Panel`），`CheckBoxDesign` 绑定 `IsDangerAcknowledged`，确认按钮 `IsEnabled` 绑定该值；倒计时状态不重置；切换时 `FocusManager` 移到安全按钮。
- 长命令：只读 `TextBox`（`TextWrapping=Wrap`、`MaxHeight=156`、`VerticalScrollBarVisibility=Auto`）或 `ScrollViewer` + `TextBlock`；保留原始空白与换行；复制按钮写剪贴板。
- 多弹窗：MVP 并发作业上限 1，理论上最多 1 个命令确认 + 1 个管理员请求；若同时到达，排队依次展示（管理员请求优先），不要叠加多个置顶窗。
- 无障碍：`AutomationProperties.Name` 标注标题/风险/按钮；结果状态用 `AutomationProperties.LiveSetting=Polite`；颜色不是唯一线索（同时有文字徽标与图标）。

### 6.3 常驻可见指示器与托盘（`#h-indicator/*`）

**悬浮指示条**（屏幕顶部居中，top 16px，距左右至少 20px；`Topmost`；不可隐藏）：

| 属性 | 规格 |
| --- | --- |
| 容器 | 高 46、圆角 999、`rgba(13,20,32,.86)` + blur 20 + 1px `rgba(255,255,255,.16)` 描边 + 深投影；内边距 `7 8 7 14`；最大宽 `calc(100% - 40px)` |
| 状态点 | 10px 脉冲点（绿=执行中，琥珀=等待确认，灰=已停止）；外圈 1.8s 扩散动画；等待确认时外圈变琥珀 |
| 主文案 | 12.5/680 白字：「AI 智能体正在操作」/「等待本机确认」/「已停止并断开」 |
| 来源 | 分隔线 + 设备图标 +「家里电脑 · 924018573」（11.5 `#C9D6E6`） |
| 作业摘要 | 分隔线 + 等宽 11 `#B9C8DA`，单行省略（max-width 260）：「powershell: Get-ChildItem -Force」 |
| 倒计时（等待确认） | 琥珀 11.5/650：「等待确认 · 47s」，归零变「等待确认 · 已超时」 |
| 按钮 | 幽灵「查看」+ 红色「立即停止并断开」（`.agent-indicator__btn--stop`，高 32 圆角 999，danger 底 + 红色柔光；hover 上浮 1px，active scale .96） |
| 停止行为 | 点击**立即**调用 `HostVisibilityTracker.RequestStop()`：终止当前会话所有作业、杀进程树、结束会话；指示条切「已停止并断开」+ 底部 Toast「已停止并断开 Agent 会话，运行中作业已终止」；不弹二次确认 |

**状态**：

| 状态 | 指示条 | 托盘图标 | 托盘菜单头 |
| --- | --- | --- | --- |
| `waiting` 等待确认 | 琥珀点 +「等待本机确认」+ 摘要 + 倒计时 | 琥珀状态点 | 「等待本机确认 · 来源：家里电脑 · 924018573」 |
| `running` 执行中 | 绿点 +「AI 智能体正在操作」+ 来源 + 摘要 | 绿状态点 | 「AI 智能体正在操作 · 来源：家里电脑 · 924018573」 |
| `stopped` 已停止 | 灰点 +「已停止并断开」+「会话已结束 · 作业已终止」；显示结束 Toast | 灰点（无高亮） | 「无活跃会话 · Agent 操作已开启」 |

**托盘**：
- 图标常驻系统托盘；会话期间蓝色 Host 图标叠加状态点（绿/琥珀），tooltip「P2PRemote · AI 智能体正在操作（来源：家里电脑）」。
- 右键菜单（宽 274、圆角 14、玻璃白底、`popIn` 200ms）：头部标题 + 状态点 + 副文案；项「打开 Agent 操作设置」「查看审计记录」；分割线；红色「立即停止并断开」；「退出 P2PRemote Host」；底部小字「策略仅本机可改 · 无隐藏 / 静默执行模式」。
- 左键单击托盘图标：打开 Host 窗口（Agent 操作页）或弹出菜单（二选一，建议左键打开菜单以与 Windows 托盘习惯一致）。
- 开始/结束 Toast：会话开始「AI 智能体已连接 · 来源：家里电脑（924018573）」；会话结束「AI 智能体已断开 · 会话结束」；等待确认/停止使用对应 Toast。

**可见性规则**：
- 会话期间指示条始终可见；不提供隐藏/最小化/关闭按钮；关闭 Host 设置窗口不退出 Host，指示条与托盘不消失。
- 不随系统启动自动开启 Agent 操作；不提供「无提示执行」；空闲超时断开；断开会话终止运行中作业并杀进程树。
- 多显示器：默认显示在主显示器顶部居中；可跟随当前前台屏（实现二选一，需确认；建议主屏，避免找不到）。
- 全屏独占游戏/受保护内容：WPF 置顶窗口可能被遮挡；此时托盘图标与开始/结束 Toast 仍可见，文档中说明限制，不伪造「永远置顶」。

**WPF 落地要点（指示器/托盘）**：
- `HostIndicatorWindow.xaml`：`WindowStyle=None`、`AllowsTransparency=True`、`Background=Transparent`、`ShowInTaskbar=False`、`Topmost=True`、`ResizeMode=NoResize`、`Focusable=False`、`ShowActivated=False`；`SourceInitialized` 时设 `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST`（`GetWindowLong/SetWindowLong`）；位置用 `SystemParameters.WorkArea` + `VisualTreeHelper.GetDpi` 计算 DIP；按钮区域可点击，其余区域可 `WS_EX_TRANSPARENT` 或保持可点击但不抢焦点。
- 托盘：`System.Windows.Forms.NotifyIcon`（需 `<UseWindowsForms>true</UseWindowsForms>`）或 P/Invoke `Shell_NotifyIcon`；`ContextMenuStrip` 或 WPF `ContextMenu`（`AllowsTransparency` + 圆角 14 模板）；图标资源按状态切换（正常/绿点/琥珀点）；`Dispose` 时清理。
- 绑定 `HostVisibilityTracker`：`ShowSession/UpdateJob/HideSession/StopToken/StopRequested` 已存在；新增 `WpfHostVisibility : HostVisibilityTracker` 在 `OnChanged` 中 `Dispatcher.Invoke` 更新窗口与托盘；`RequestStop` 已触发 `StopToken` 与 `StopRequested`。
- 启动/结束 Toast：复用 Host 的 `ToastService` 或 `NotifyIcon.ShowBalloonTip`；Windows 11 下可走系统通知但需注意勿漏掉；开始/结束 Toast 与指示条状态同步。
- 退出/关闭：`HostIndicatorWindow.Closing` 阻止关闭（仅在 `HostVisibilityTracker.IsVisible=false` 且应用退出时允许）；`Application.Current.Shutdown` 前调用 `HideSession`。

### 6.4 审计查看器（`#h-audit`）

**入口**：Host 窗口侧栏「审计记录」、设置页「查看审计」、托盘菜单「查看审计记录」、确认超时结果「查看审计」。

**布局**：
- 页头 H1「审计记录」+ 副标题「本机权威审计 · append-only JSONL · 保留 90 天 · 仅本机查看 / 导出。」；右侧「打开目录」「导出 JSONL」。
- 统计 chips：总记录 128 / 今日 12 / 拒绝·超时 3 / 管理员请求 1 / 保留期 90 天 / 路径 `%ProgramData%\P2PRemote\audit`。
- 工具栏：搜索框（占位「搜索命令 / hostAuditId / jobId（脱敏后内容）」）+ 分类 chips（全部/确认/执行/拒绝/管理员/会话）。
- 双栏：表格 `minmax(0, 1fr)` + 详情 `278px`（sticky）。
- 表格列：时间（等宽数字）、事件（徽标）、命令/摘要（等宽省略，max 156）、风险（普通/危险/管理员）、确认（允许一次/超时拒绝/用户拒绝/拒绝/—，nowrap）、退出（0/—）、`hostAuditId`（等宽省略）。行 hover `#F6FAFC`，选中 `--brand-50`；点击行右侧显示详情；空结果显示「没有匹配的审计记录」。
- 详情面板：事件 + 徽标 + 时间 + hostAuditId；关联 ID（jobId / sessionId / confirmId）；来源（对端设备 + E2E 指纹 + requester 自报）；命令（脱敏后，`***` 用琥珀软底高亮）+ commandSha256 + cwd + shell；风险与策略（riskLevel / policyDecision）；确认与执行（confirm / exitCode / durationMs / outputBytes / truncated）；版本（Host/策略）。未选中时显示空态「选择左侧一条记录查看详情」。
- 底部脱敏说明：「`password=***`、`token=***`、`Authorization: Bearer ***`、`-Password ***` 等；保留命令 SHA-256 以便比对。不记录 stdout/stderr 全文、连接密码、device_secret、账号 Token、票据、E2E 私钥 / 会话密钥。清除日志需本机管理员。」

**事件覆盖**（`HostAuditEntry` 字段）：`session_open`、`session_close`、`exec_requested`、`policy_decision`、`confirm_shown`、`confirm_result`、`exec_started`、`exec_finished`、`exec_denied`、`exec_cancelled`、`admin_mode_requested`、`admin_mode_result`、`reconnect`、`job_status_query`。表格示例覆盖：exec_finished、confirm_result(allowed)、exec_denied(CONFIRM_TIMEOUT)、confirm_result(timeout)、exec_denied(USER_REJECTED/危险)、admin_mode_requested、admin_mode_result(denied)、exec_cancelled、session_open。

**WPF 落地要点（审计查看器）**：
- `HostAuditViewerWindow.xaml`：`DataGrid`（`AutoGenerateColumns=False`、`IsReadOnly=True`、`SelectionUnit=FullRow`、`EnableRowVirtualization=True`、`EnableColumnVirtualization=True`、`VirtualizingPanel.ScrollUnit=Pixel`），列宽按上表；事件徽标用 `DataGridTemplateColumn` + `Border` 样式；命令列 `TextTrimming=CharacterEllipsis`。
- 数据读取：`HostAuditLog` 增加只读查询方法（按月份文件倒序读取 JSONL、流式逐行反序列化、支持时间范围/事件/关键字过滤、最多加载最近 N 条 + 分页游标）；文件可能被 SYSTEM/管理员写入，读取用 `FileShare.ReadWrite`；过滤/搜索在 ViewModel 做内存过滤（先取最近 200~500 条）。
- 详情面板用 `ScrollViewer` + 键值行；脱敏文本高亮可用 `TextBlock` + `Run` 分段（`***` 用 `WarnSoft` 背景），或只读 `RichTextBox`。
- 导出：`SaveFileDialog`（默认文件名 `agent-host-YYYYMM-export.jsonl`），复制原始 JSONL 行（已脱敏）；「打开目录」用 `Process.Start("explorer.exe", dir)`。
- 清除日志：仅本机管理员；UI 不提供普通用户清除按钮（可放在「高级」并由 UAC 提权，MVP 可不做，仅保留说明）。
- 保留 90 天：由 `HostAuditLog` 写入时轮转清理；UI 只展示当前保留期与文件列表。

---

## 7. 状态与异常矩阵

### 7.1 必须覆盖的 6 类异常（原型均有对应场景/状态）

| 异常 | 触发 / 错误码 | 展示位置 | 文案（标题 / 说明） | 动作 | 审计 |
| --- | --- | --- | --- | --- | --- |
| **Token 无效 / 已轮换** | 请求缺/错/旧 Token：`401 TOKEN_MISSING` / `401 TOKEN_INVALID`；WS 鉴权失败关闭码 4001；轮换后旧 Token 立即失效 | 设置页 `rotated` 警告横幅；会话页 `token` 顶部危险横幅 + 空态卡片 | 「Token 无效或已轮换（TOKEN_INVALID，HTTP 401）」/「Harness 使用了旧 Token 或错误 Token；已建立的连接被断开，未产生任何会话或命令。请在设置中复制当前 Token 更新到 Harness，或重新生成。」+ 恢复三步 | 「前往 Agent 接入设置」；设置页可复制新 Token / 再次轮换 | 控制端 `error`（401），不记录 token 内容 |
| **E2E 失败** | Punch 验签 / PPE1 握手失败：`PEER_AUTH_FAILED` 502；对端旧版：`PEER_E2E_UNAVAILABLE` 502；Auth TLS 指纹不符：`AUTH_TLS_PIN_MISMATCH`（登录/启动） | 会话页 `e2e` 顶部危险横幅 + 连接失败卡片（含旧对端黄色说明块） | 「对端身份验证失败（PEER_AUTH_FAILED，HTTP 502）」/「Punch 签名校验或 PPE1 握手未通过（身份不符 / 验签失败 / 会话绑定不一致）。已中止连接，未发送任何命令；不会降级为明文链路。」；旧对端：「对端版本过旧，不支持端到端加密（PEER_E2E_UNAVAILABLE）…请升级至 ≥ 0.3.0」 | 「重试连接」（重新 `connect` 取新 session）；「查看审计」 | 控制端 `error`；不建 ARQ、不发命令 |
| **对端离线 / 不可达** | 打洞探测 3s 超时 + 中继回退失败：`CONNECT_FAILED` 502；被控端未开启 Agent：`AGENT_DISABLED` 403 | 会话页 `offline` 顶部琥珀横幅 + 连接失败卡片；`AGENT_DISABLED` 用同类失败卡片 | 「无法连接 工作室主机（CONNECT_FAILED，HTTP 502）」/「设备离线或网络不可达；打洞与中继均失败，命令未发送。请确认被控端在线并已启动 P2PRemote Host。」；底部说明「服务端暂不提供单设备在线状态（presence 固定为 unknown）；以实际连接结果为准。」 | 「重试连接」「查看审计」 | 控制端 `error` / `session_open` 失败记录 |
| **job unknown** | 断线重连后 `job_status_query` → `job_status.state = unknown` | 会话页 `unknown` 琥珀横幅 + 作业卡片；会话行徽标「已重连」；终端标记「断线前 · 不完整」 | 「连接中断后无法确认命令是否执行（job_status = unknown）」/「重连对账时 Host 返回 unknown。**不会自动重跑同一 jobId**；请在被控端核查（任务管理器 / 文件变化 / 本机审计）后，再由 Harness 决定是否提交新作业。」 | 「查看审计」「取消并断开会话」；不提供自动重试 | 控制端 `reconnect` / `job_state`；Host `job_status_query` |
| **确认超时拒绝** | 60s 内未确认：`exec_denied(CONFIRM_TIMEOUT)`；控制端 `job.denied` + `job.state(denied)` | 被控端 `h-confirm/timeout` 结果态；控制端 `c-sessions/denied` 红色横幅 + 无输出终端 | 被控端：「确认超时，已自动拒绝（CONFIRM_TIMEOUT）」/「已超时，默认拒绝，未执行任何命令…」；控制端：「本机确认超时，已自动拒绝（CONFIRM_TIMEOUT）」/「60 秒内被控端用户未点击「允许一次」；默认拒绝，命令未执行。可由 Harness 重新提交（新 jobId）。」 | 被控端：查看控制端视图 / 查看审计 / 重新演示；控制端：查看被控端确认视图 / 查看审计 | 双端 `confirm_result=timeout` + `exec_denied(CONFIRM_TIMEOUT)` |
| **426 版本门控** | Auth/Punch 返回 `426`：`CLIENT_VERSION_TOO_OLD`（带 `min_client_version`）；`E2E_CLIENT_VERSION_REQUIRED`（低于 E2E 最低版本） | 设置页 `v426` + 会话页 `v426` 顶部危险横幅；禁用相关控件 | 「客户端版本过低，无法使用 Agent 操作（426 Upgrade Required）」/「服务端要求客户端版本 ≥ v0.4.0（当前 v0.2.0，code CLIENT_VERSION_TOO_OLD）。请升级客户端后重启；现有设置不会丢失。旧版本仍可进行普通远控（legacy），但 Agent 操作依赖 E2E 与版本门控，不会降级明文。」 | 「检查更新」「查看设置」 | Auth/Punch `client_version_rejected`；控制端 `error` |

### 7.2 其他错误码与界面落点

| code | HTTP | 触发 | 界面落点与文案要点 |
| --- | --- | --- | --- |
| `VALIDATION_ERROR` | 400 | 字段缺失/非法/超限（命令为空、shell 非法、请求体 > 64 KiB） | 会话页作业卡内联提示；不弹全局错误框 |
| `DEVICE_NOT_ALLOWED` | 403 | 目标不在 `allowedDeviceIds`（含空数组） | 设置页设备范围说明；会话创建失败卡片「设备不在允许列表」+ 前往设置 |
| `CROSS_ACCOUNT_NOT_ALLOWED` | 403 | 目标非本账号（MVP 不开放） | 设备范围/Harness 授权固定文案；不出现跨账号 Agent 入口 |
| `AGENT_DISABLED` | 403 | 被控端未开启「允许 Agent 操作」 | 会话失败卡片「被控端未开启 Agent 操作」+ 提示到被控端本机开启；控制端不提供修改入口 |
| `ADMIN_REQUEST_DISABLED` / `ADMIN_NOT_ALLOWED` | 403 | 控制端未允许管理员请求 / 被控端未允许管理员 | 控制端高级约束说明；被控端设置管理员开关；仅在双方允许时出现管理员请求弹窗 |
| `ADMIN_REQUIRED` | —（`exec_denied`） | 管理员命令但 `AdminAllowed=false` 或会话管理员模式未开 | 被控端策略直接拒绝（不弹确认）；控制端作业卡「需要管理员权限」+ hostAuditId |
| `USER_REJECTED` | —（`exec_denied`） | 被控端点击拒绝 / 关闭 / Esc | 控制端「被本机用户拒绝」；被控端结果页「已拒绝，未执行任何命令」 |
| `POLICY_DENIED` / `UNSUPPORTED` / `BUSY` / `INVALID_REQUEST` | —（`exec_denied`） | 策略拒绝 / 协议或 shell 不支持 / Host 并发满 / 请求非法 | 作业卡红色横幅显示 code + message；可重试或调整后由 Harness 重提 |
| `OUTPUT_EVICTED` | 410 | 输出缓冲淘汰，仅剩审计摘要 | 终端区替换为「输出已淘汰 · 仅剩审计摘要」+ 查看审计 |
| `SESSION_NOT_CONNECTED` | 409 | 会话未就绪/已关闭 | 作业卡内联提示 + 重试连接 |
| `RATE_LIMITED` / `BUSY` | 429 | 本地限流 / 队列满 | 内联提示（含 `retryAfterMs` 倒计时）+ 稍后重试；不弹全局框 |
| `AUTH_TLS_PIN_MISMATCH` | —（TLS） | Auth 证书指纹不符 | 启动/登录/设置顶部危险横幅：硬失败、不回退 HTTP、提示检查网络/版本 |
| `HARNESS_APPROVAL_REQUIRED`（UI 门控） | 403 | 新 Harness 首次接入未获本机授权 | 控制端弹「新的 Harness 请求接入」；拒绝/关闭 → Harness 收 403，Token 仍有效 |

---

## 8. 组件与 Token 增量

### 8.1 复用与新增

- **不新增主色**：全部使用 `tokens.css` 既有变量；新增的 `agent.css` 仅做布局/组件组合，硬编码仅用于终端深色底（`#0F141B` / `#131922`，沿用 `app.css` 终端弹窗色）与悬浮条深色玻璃（`rgba(13,20,32,.86)`，沿用网络胶囊深色玻璃体系）。
- 复用：`.btn`（ink/brand/secondary/ghost/danger/sm）、`.icon-btn`、`.switch`（38×22 / 34×20）、`.seg`、`.tabs`/`.tab`、`.settings-card`、`.pref-row`、`.pass-chip`、`.status-pill`、`.badge`、`.agent-meta-chip`（新增，但同 `pass-chip` 风格）、`.modal`/`.scene-overlay`（原型窗口内复用）、`.agent-term`（新增，参考 `.term-*`）。
- 新增组件（见 `agent.css`）：

| 组件 | 规格 |
| --- | --- |
| `.agent-badge` | 高 21、圆角 6、10.5/650；变体：normal（brand-50/brand-700）、danger（danger-soft/danger-600）、admin（warn-soft/#986800）、green、blue、amber、gray、red、neutral |
| `.agent-banner` | 圆角 12、padding 11/13、1px 描边 + 28px 图标底；变体 info/warn/danger/success；标题 13/660 + 描述 12/1.6 |
| `.agent-kv` | 2 列键值网格；键 10.5/600 `--text-4`；值 12.5/550；等宽变体 12/500 |
| `.agent-meta-chip` | 高 24、圆角 7、`#F2F6F9` 底 + `--line`；11/550；蓝色变体 brand-50/brand-700；等宽变体 |
| `.token-box` / `.token-empty` | 见 §4.3；Token 值等宽 12.5/600，掩码字距 .06em |
| `.agent-check` | 16px 方框圆角 5；选中 `--brand-500` + 白勾（spring 0.4→1）；focus ring；disabled 灰 |
| `.job-card` / `.job-command` / `.job-steps` / `.job-wait` | 见 §5.3；步骤点 18px，激活 3px 蓝色柔环；等待横幅脉冲 1.8s |
| `.agent-term` | 深色终端：头 8/11、体 232 高 12/1.62、底栏 7/11；行色 muted/ok/warn/err；光标 7×14 `blink` 1s |
| `.confirm-*` | 确认弹窗：头部 18/20/14、进度 4px、主体 15/20/16、底部 13/20/16；结果视图 46px 图标；危险/管理员头部色变体 |
| `.host-statusbar` / `.policy-rule` / `.host-lock-row` / `.mini-indicator` | 被控端设置组件；状态点 9px；规则 chips 高 24 圆角 7 |
| `.agent-indicator` / `.tray-menu` / `.host-toast` | 悬浮条高 46 圆角 999 深玻璃；托盘菜单宽 274 圆角 14；Toast 高 40 圆角 999 深色 |
| `.audit-table` / `.audit-detail` / `.audit-toolbar` / `.audit-chip` | 审计表格/详情/工具条；表头 10.5/650；行 11.5；详情 sticky |
| `.overview-card` | 仅原型总览用，非产品组件 |

### 8.2 动效参数（新增/关键）

| 交互 | 时长 | 缓动 | 属性 / 幅度 |
| --- | --- | --- | --- |
| 悬浮条/等待横幅脉冲 | 1.8s loop | ease-out | 外圈 scale .8→1.45，opacity .9→0 |
| 倒计时进度条 | 1s linear | linear | width 100%→0；≤10s 切红 + 数字脉冲 .9s |
| 流式输出新行 | 200ms | `--ease-out` | opacity 0→1，translateY 6px→0 |
| 弹窗进入 | 280ms | `--ease-out` | 上移 14px + scale .97→1（沿用） |
| 遮罩 | 180ms | ease | fadeIn + blur 8（沿用） |
| 按钮 hover/press | 200ms / 90ms | ease-out / ease-std | translateY(-1px) / scale(.975)（沿用） |
| 状态徽标切换 | 160ms | ease-out | 背景/描边/文字颜色（沿用） |
| 悬浮条停止 | 即时（≤90ms） | `--ease-std` | 状态点变灰、文案替换；无退出动画阻塞停止 |
| Toast | 280ms in / 200ms out | spring / ease | 上移 12px + scale .94（沿用） |
| `prefers-reduced-motion` | ≤1ms | — | 停止脉冲/闪烁/缩放，保留最终状态与颜色 |

---

## 9. 无障碍与键盘

- **焦点顺序**：设置页按「侧栏 → 标题栏 → 页头 → Tab → 主列卡片 → 右列」；确认弹窗初始焦点「拒绝」；危险第二步初始焦点「返回上一步」；结果视图焦点「重新演示」；首次接入弹窗初始焦点「拒绝」；确认类小弹窗初始焦点「取消」。
- **键盘**：Esc 在确认弹窗 = 拒绝（危险第二步 = 返回上一步）；在普通弹窗 = 关闭（取消）；在首次接入弹窗 = 拒绝；Enter 触发当前焦点按钮（默认即拒绝/取消，**不把允许设为默认按钮**）。
- **ARIA**（原型）：`role="switch" aria-checked`、`role="dialog" aria-modal="true" aria-labelledby`、倒计时 `aria-live="off"`（避免每秒播报）但剩余 10 秒与超时时通过 Toast/`role="status"` 播报一次；终端 `aria-live="polite"` 节流。
- **颜色非唯一线索**：风险同时有文字徽标 + 图标；状态同时有文字 + 圆点；倒计时同时有数字 + 进度条；禁用同时有 `disabled` + 文案「已停用/不可用」。
- **最小热区**：图标按钮 30×30（原型 28~30），主按钮高 40~42；触控不适用（桌面端）。
- **对比度**：深色终端文字 `#DBE4EE` 于 `#0F141B` > 12:1；悬浮条白字于 `rgba(13,20,32,.86)` > 10:1；琥珀横幅文字 `#7D5400` 于 `#FFF6DE` > 5:1；红色横幅 `#9D2227` 于 `#FDECEC` > 5:1。
- **WPF 无障碍**：`AutomationProperties.Name/HelpText` 覆盖所有图标按钮；确认弹窗标题用 `AutomationProperties.LiveSetting=Assertive`（仅弹窗出现时一次）；`KeyboardNavigation.TabNavigation=Cycle` 限制在弹窗内。

---

## 10. WPF 落地要点汇总

### 10.1 文件与模块映射（建议）

| 设计区域 | 建议 WPF 文件 | 数据/接口来源 |
| --- | --- | --- |
| 控制端设置 › Agent 接入 | `Views/AgentSettingsView.xaml`（嵌入 `SettingsView.xaml` 新 TabItem）+ `ViewModels/AgentSettingsViewModel.cs` | `AgentSettings`、`AgentTokenStore`、`AgentApiServer`、`AuthClient`（426） |
| 控制端会话 | `Views/AgentSessionsView.xaml` + `ViewModels/AgentSessionsViewModel.cs` | `AgentSessionPool` 快照 + 本地事件流（`job.*`/`session.*`）；`JobStore` 输出补拉 |
| 首次接入授权弹窗 | `Views/HarnessAuthDialog.xaml`（或 `AgentSessionsView` 内 Overlay） | 新增本地授权存储 `AgentHarnessAuthStore` + `AgentApiServer` 的 `HARNESS_APPROVAL_REQUIRED` 门控（待确认） |
| 控制端审计 | `Views/AgentAuditView.xaml`（或复用 Host 审计视图样式） | `ControllerAuditSink` / `GET /v1/audit` |
| 被控端设置 | `P2PRemote.Host/Views/HostSettingsWindow.xaml` | `HostSettings`（`AgentEnabled`、`AdminAllowed` 等） |
| 逐条确认弹窗 | `P2PRemote.Host/Views/HostConfirmWindow.xaml` + `WpfHostConfirmPrompt : IHostConfirmPrompt` | `HostConfirmRequest` / `HostAdminConfirmRequest`、`HostConfirmDecision` |
| 可见指示器/托盘 | `P2PRemote.Host/Views/HostIndicatorWindow.xaml` + `HostTrayIcon.cs` + `WpfHostVisibility : HostVisibilityTracker` | `HostVisibilityTracker`（`ShowSession/UpdateJob/HideSession/RequestStop`） |
| 被控端审计查看器 | `P2PRemote.Host/Views/HostAuditViewerWindow.xaml` | `HostAuditLog`（新增只读查询）+ `HostAuditEntry` |
| 共享样式 | 复用 `Resources/Tokens.xaml`、`Resources/Controls.xaml`；新增 `Resources/AgentControls.xaml`（Banner/Badge/Countdown/Terminal） | 与 `tokens.css`/`agent.css` 一一对应 |

### 10.2 线程、性能与状态

- **UI 线程**：所有事件回调（WS/本地事件）在后台线程收到后 `Dispatcher.InvokeAsync` 切回 UI 线程；输出流批量追加（60ms），禁止每块一次布局；大输出截断在 ViewModel 层（保留 1 MiB / 2000 行）。
- **状态单一来源**：作业状态以 Host 回执（`job.state`/`job.denied`/`job.finished`）为准；UI 倒计时仅展示，不驱动业务状态；连接状态以 `session.state` 为准。
- **弹窗与确认**：`WpfHostConfirmPrompt` 用 `TaskCompletionSource<HostConfirmDecision>`；窗口 `Closing` 时若未选择则写 `Rejected`；超时由 Channel4Server 取消 `ct` → 返回 `TimedOut`，窗口收到取消后展示超时结果并自动关闭（`DispatcherTimer` 驱动视觉倒计时，基于 `ExpiresAt` 重算）。
- **托盘/置顶**：`Topmost` + `WS_EX_NOACTIVATE` + `ShowActivated=False`；位置按 `SystemParameters.WorkArea` 与 DPI 计算；`Closing` 拦截不可关闭；退出应用时显式释放 `NotifyIcon`。
- **Token 安全**：只读 TextBox 显示掩码，明文仅在用户点击「显示」时绑定；复制后不写日志/不弹含 Token 的 Toast；`AgentTokenStore` 已有 DPAPI 存取；不要在异常消息或 `ToString()` 输出 Token。
- **426**：`AuthApiException.ClientVersionRequired`（`HttpStatus==426`）→ 全局 `VersionGate` 状态；`AgentSettingsViewModel.IsEnabled`、`AgentSessionsViewModel.IsEnabled` 绑定 `!VersionGate.Active`；横幅文案取 `min_client_version` 与 `code`。
- **动画**：`DoubleAnimation` + `CubicEase(EasingMode=EaseOut)` 对应 `--ease-out`；`BackEase(Amplitude≈0.56)` 对应 `--ease-spring`；`RenderTransform`（`TranslateTransform`/`ScaleTransform`）实现 hover -1px / press .975；`SystemParameters.ClientAreaAnimation` 为 false 时关闭非必要动画（对应 `prefers-reduced-motion`）。
- **图标**：沿用 1.7px 线性 SVG，导出为 `Geometry`/`PathIcon` 或 `DrawingImage` 资源；新增图标：终端/盾牌/链接/时钟/警告/停止/托盘/锁/眼睛/复制/轮换/搜索/导出/文件夹，均 24 视窗。

### 10.3 需要客户端开发确认的最小事项

| # | 事项 | 建议方案 | 影响 |
| --- | --- | --- | --- |
| Q1 | **Harness 首次接入授权门控**（UI 范围要求，但架构 §4 未定义） | 控制端本地授权层：`AgentApiServer` 在 Token 校验后检查本地授权记录（进程路径/启动时间/PID + Token 指纹，不存 Token）；未授权返回 `403 HARNESS_APPROVAL_REQUIRED`（或挂起首个请求 ≤20s）。设置页提供已授权列表/撤销。不新增远端协议字段。 | 需新增少量本地存储与 API 拦截；若暂不实现，原型中该弹窗降级为「复制 Token 后说明」，不影响其余界面 |
| Q2 | 426 状态如何进入 ViewModel | `AuthClient` 已有 `ClientVersionRequired` / `HttpStatus==426`；登录/启动/任意 API 失败时写入全局 `VersionGate`；设置页与会话页共用横幅组件 | 需 ViewModel 传递；纯 UI 工作 |
| Q3 | 被控端确认弹窗替换 Console 实现 | 新增 `WpfHostConfirmPrompt : IHostConfirmPrompt`；`Channel4Server` 通过接口调用，无需改协议 | 需 Host 进程 UI 线程与窗口管理 |
| Q4 | 可见性指示器替换 Console 实现 | 新增 `WpfHostVisibility : HostVisibilityTracker`；`HostIndicatorWindow` + `NotifyIcon`；`HostVisibilityTracker` 已有 `ShowSession/UpdateJob/HideSession/StopRequested/StopToken` | 需 Host 进程引入 WPF 窗口与托盘资源 |
| Q5 | 审计查看器的数据读取 | `HostAuditLog` 增加只读查询（按时间倒序、过滤、分页、导出）；控制端审计读 `ControllerAuditSink` 或 `/v1/audit` | 需新增只读方法；不影响写入格式 |
| Q6 | 多显示器指示器位置 | 默认主屏顶部居中（简单、稳定）；可选跟随前台屏 | 体验取舍，不影响安全要求 |
| Q7 | 控制端会话事件来源 | 订阅本地 WS `/v1/events` 或进程内事件总线；断线用 `GET /v1/jobs/{id}` 与 `output?afterSeq=` 对账 | 需确认 App 与 Agent 服务同进程还是跨进程；同进程可直接订阅事件 |
| Q8 | 确认弹窗失焦策略 | 失焦**不**自动关闭也不允许，仅保持倒计时；关闭/Alt+F4/Esc 视为拒绝 | 防误触；需确认与产品一致 |

---

## 11. 与架构/实现分支对齐清单

| 界面元素 | 数据/字段 | 来源（架构 / 实现分支） |
| --- | --- | --- |
| 接入开关 | `apiEnabled`、`listen.host=127.0.0.1`、`listen.port=47821`、`tokenConfigured` | `AgentSettings`、`GET/PATCH /v1/settings`；只读字段 `apiEnabled/listen/tokenConfigured/allowAdminRequest` |
| Token 卡 | 64 位 hex、DPAPI、`api-token.dat`、轮换立即失效 | `AgentTokenStore`（`Rotate/CurrentToken/IsConfigured`） |
| 允许设备 | `allowedDeviceIds`（空=全部拒绝）；设备来自同账号 | `AgentSettings.AllowedDeviceIds`、`GET /v1/devices`（`presence=unknown`） |
| 高级约束 | `allowAdminRequest` 默认 false、`maxConcurrentSessions=4`、`defaultTimeoutMs=60000`、`maxOutputBytes=1048576`、限流 120/min | `AgentSettings` |
| 会话状态 | `connecting/negotiating/handshaking/connected/closing/closed/failed` | `AgentSessionPool` 快照、`session.state` |
| 作业状态 | `queued/waiting_confirm/running/exited/cancelled/timeout/failed/denied/unknown` | `Channel4JobStates`、`job.state`、`job.denied`、`job.finished` |
| 等待确认 | `confirmId/riskLevel/summary/expiresAt` | `job.waiting_confirm`、`ExecWaitingConfirm` |
| 取消 | `POST /v1/jobs/{jobId}/cancel` → `202 cancelling` → `job.finished(cancelled)`；`exec_cancel`；宽限 3s | `AgentApiServer`、`AgentSessionPool`、`HostSettings.CancelGraceMs=3000` |
| 流式输出 | `seq/stream/encoding/offset/data`（≤32 KiB）；`afterSeq` 补拉；`truncated`；`410 OUTPUT_EVICTED` | `job.output`、`ExecOutput`、`JobStore` |
| 重连 | 退避 1/2/4/8s，最多 4 次；`job_status_query`；`unknown` 不自动重跑 | `AgentSessionPool.ReconnectLoopAsync`、`AgentSettings.ReconnectBackoffMs` |
| 错误码 | 见 §7.2；`PEER_AUTH_FAILED` / `PEER_E2E_UNAVAILABLE` / `CONNECT_FAILED` / `TOKEN_INVALID` / `AGENT_DISABLED` 等 | `AgentApiServer`、`AgentSessionPool`、`tests/contracts/api_contracts.json` |
| 被控端开关 | `AgentEnabled`（默认 false）、`RequirePerCommandConfirm=>true`、`AdminAllowed`（默认 false）、`UnattendedAllowed=>false`、`ConfirmTimeoutMs=60000` | `HostSettings` |
| 确认弹窗字段 | `ConfirmId/JobId/SessionId/Shell/Command/Args/Cwd/Reason/Requester/RiskLevel/Summary/PeerDeviceId/ExpiresAt` | `HostConfirmRequest`、`HostConfirmPrompt.cs` |
| 管理员请求 | `AdminModeRequest(reason)` / `AdminModeResult(state, expiresAt)`；`admin_mode_request`/`admin_mode_result` | `Channel4Protocol`、`Channel4Server` |
| 危险/管理员规则 | 管理员 3 类、危险 4 类；`AdminAllowed`/会话管理员模式；`ADMIN_REQUIRED` | `ExecPolicyEngine` |
| 可见性 | `ShowSession/UpdateJob/HideSession/RequestStop/StopToken/StopRequested` | `HostVisibility.cs`（`HostVisibilityTracker` / `ConsoleHostVisibility`） |
| 被控端审计 | 事件 14 类 + 字段（commandSha256、confirmId/Result、hostAuditId、requester、policyDecision 等）；90 天；脱敏 | `HostAuditLog.cs`、`AuditRedactor` |
| 控制端审计 | 事件 11 类；`/v1/audit`；90 天 | `ControllerAuditSink`、`AgentApiServer` |
| 版本门控 | `426`、`CLIENT_VERSION_TOO_OLD`、`min_client_version`、`E2E_CLIENT_VERSION_REQUIRED` | `AGENT_OPERATION_ARCH §9.1.5`、`AuthClient`（`ClientVersionRequired`） |
| 首次接入授权 | `HARNESS_APPROVAL_REQUIRED`（UI 门控，待实现） | 本文 §5.6、§10.3 Q1 |

**状态文案一致性**：同一状态在控制端/被控端/审计中的名称固定——`USER_REJECTED`（用户拒绝）、`CONFIRM_TIMEOUT`（确认超时）、`ADMIN_REQUIRED`（需要管理员权限）、`POLICY_DENIED`（策略拒绝）、`PEER_AUTH_FAILED`（对端身份验证失败）、`PEER_E2E_UNAVAILABLE`（对端不支持端到端加密）、`CONNECT_FAILED`（无法连接/对端离线）、`TOKEN_INVALID`（Token 无效或已轮换）、`CLIENT_VERSION_TOO_OLD`（客户端版本过低）、`unknown`（结果未知·需人工核查）。

---

## 12. 原型自检与验证记录

### 12.1 原型覆盖自检

- [x] 控制端设置：未启用 / 已启用 / Token 已轮换 / 426 门控；开关、端口 47821、Token 生成（启用时）、掩码/显示/复制/轮换、允许设备（空选说明、计数、同账号说明）、Harness 授权/撤销、允许管理员请求、只读限制、接入信息、最近接入事件。
- [x] 控制端会话：会话列表（活跃/空闲/失败/重连）、等待确认（倒计时，不可代确认）、运行中流式输出、取消、已完成、已取消、确认超时拒绝、job unknown、E2E 失败、对端离线、Token 无效、426、审计入口、最近作业。
- [x] 首次接入授权：进程信息、Token 指纹、设备范围、权限说明、拒绝/关闭/Esc=拒绝、允许后更新空态、重置。
- [x] 控制端审计：列表、过滤（会话/作业/确认/错误）、搜索、详情（含 hostAuditId 关联）、导出。
- [x] 被控端设置：默认关闭/已开启/已允许管理员；总开关确认；逐条确认强制锁定；命令范围（至少一种 Shell）；危险策略规则列表；管理员显式开启确认；无人值守不提供；确认超时 60s；审计 90 天/路径/导出；可见性保证；本机限制。
- [x] 逐条确认：普通命令（来源/自报标注/完整命令/倒计时/默认焦点拒绝/Esc 拒绝）、危险命令二次确认（两步/勾选启用/倒计时继续/返回上一步）、管理员模式请求、管理员命令二次确认、确认超时拒绝结果。
- [x] 可见指示器/托盘：等待确认（琥珀+倒计时）/执行中/已停止；托盘菜单；一键停止（无二次确认）；结束 Toast；不可隐藏说明。
- [x] 被控端审计查看器：过滤（确认/执行/拒绝/管理员/会话）、搜索空态、行详情（脱敏命令/SHA-256/策略/确认/执行/版本）、导出/打开目录、90 天与脱敏说明。
- [x] 6 类必须异常（Token 无效、E2E 失败、对端离线、job unknown、确认超时拒绝、426）+ 其他错误码表。
- [x] 无内置 AI 对话面板/输入框；无「全部允许/记住命令」；无跨账号 Agent 入口；无远程修改被控端策略入口。

### 12.2 验证结果

- **渲染**：Chromium headless（1440×1050）逐场景截图核对 24 个关键状态截图（原型共 9 场景 29 状态）：无横向溢出、无布局错位；修复了 Harness 授权弹窗底部溢出（改为弹窗内滚动 + 紧凑间距）、审计表格列挤压（确认列 nowrap + 命令/ID 省略 + 详情栏 278px）、会话页头部操作区换行（`flex-wrap` + chip nowrap）。
- **交互自动化**（Chromium CDP，Node 脚本）：**35/35 通过，0 JS 运行时错误**。覆盖：初始态、启用确认弹窗、Token 显示/隐藏（64 位 hex）、设备勾选计数、轮换 Token、426 面板、运行中流式输出、取消作业、等待确认倒计时、E2E 面板、首次接入允许/拒绝/重置、被控端总开关开启、管理员允许、Shell 至少保留一种、普通确认倒计时与允许、危险二次确认（按钮禁用→勾选启用→允许）、管理员请求允许、超时静态面板、托盘菜单打开、一键停止、重新演示、被控端审计行详情/筛选/搜索空态、控制端审计行详情/筛选、总览深链跳转 job unknown。
- **降级**：`prefers-reduced-motion` 下脉冲/闪烁/行淡入停止；无 JS 时默认显示 `c-settings/off` 静态内容（状态切换不可用）。

### 12.3 原型局限（非产品承诺）

- 原型中的 Harness 进程信息、设备在线状态、命令输出、审计条数均为演示数据；真实在线状态由连接结果决定（服务端 `presence` 固定 `unknown`）。
- 原型用状态 chips 切换状态便于评审；真实实现由 API/WS/Host 事件驱动，无「状态切换器」。
- 原型中「重新演示」按钮仅用于原型复现，不进入产品。

---

## 13. 影响范围与变更记录

| 变更 | 影响文件 / 模块 | 影响说明 |
| --- | --- | --- |
| 新增 `design/AGENT_OPERATION_UI.md`、`design/agent-operation.html`、`design/assets/css/agent.css`、`design/assets/js/agent.js` | `design/`（新增 4 文件） | 不修改既有 `tokens.css` / `app.css` / `app.js` / 既有页面；`agent.css` 仅在 `agent-operation.html` 引入，作用域以 `.scene` 等新类为主 |
| 控制端设置新增 Tab「Agent 接入」 | `SettingsView.xaml`（或新增 `AgentSettingsView.xaml`）、`AgentSettingsViewModel` | 需新增 ViewModel 与绑定；现有 4 个 Tab 不变 |
| 侧栏新增「Agent 操作」分组（Agent 会话 / 审计记录） | 主窗口导航、`AgentSessionsView`、`AgentAuditView` | 新增两个页面；窄屏（≤1180）沿用侧栏折叠为图标栏 |
| 被控端新增设置/确认/指示器/审计 UI | `P2PRemote.Host` 新增 Views + `WpfHostConfirmPrompt` + `WpfHostVisibility` + 托盘 | Host 项目需启用 WPF/WinForms 托盘支持；不影响控制端 |
| 首次接入授权门控（Q1） | `AgentApiServer` + 本地授权存储 + `HarnessAuthDialog` | 新增最小本地拦截与存储；若不实现，授权弹窗降级为说明 |
| 426 横幅 | `AuthClient`（已有解析）→ 全局 `VersionGate` → 设置/会话 ViewModel | 仅 UI 绑定与状态传递 |
| 复用既有 Token/组件 | `tokens.css` 不变；`agent.css` 仅新增组件类 | 若后续调整 `tokens.css` 主色/圆角/动效，需同步本文件 §8 与 `design-system.html` |

**变更记录**：
- v1.0（2026-12-26）：首版；覆盖控制端设置/会话/首次授权/审计、被控端设置/逐条确认/危险二次确认/管理员/可见指示器/审计、6 类异常与 WPF 落地要点；高保真原型 9 场景 29 状态。

---

## 14. 参考

- `AGENT_OPERATION_ARCH.md`（`/home/trae/p2premote-agent-operation/`）：§4 本机接口、§5 信道 4、§7 权限/确认/审计、§9.1.5 版本门控、§9.5 兼容矩阵、§11 待确认点
- `design/DESIGN_SPEC.md`、`design/assets/css/tokens.css`、`design/assets/css/app.css`、`design/remote.html`、`design/settings.html`
- 设计基线：`/home/trae/p2premote-design-baseline/`（`design/` 与 `prototype/`）
- 客户端实现分支：`feat/agent-operation-client`（`940bfcef`）——`src/P2PRemote.Agent/*`（`AgentApiServer`、`AgentSessionPool`、`AgentSettings`、`AgentTokenStore`、`ControllerAuditSink`、`JobStore`）、`src/P2PRemote.Host/*`（`Channel4Server`、`ExecPolicyEngine`、`HostConfirmPrompt`、`HostVisibility`、`HostAuditLog`、`HostSettings`）、`src/P2PRemote.Session/Channel4/*`、`tests/contracts/api_contracts.json`
- 现有 WPF 资源：`src/P2PRemote.App/Resources/Tokens.xaml`、`Controls.xaml`、`Views/SettingsView.xaml`

---

*交付自检：原型全部状态与本文 §0.1、§7 一一对应；新增组件仅消费既有 Token；未扩大功能范围（无内置 AI、无对话、无无人值守、无跨账号 Agent）。*
