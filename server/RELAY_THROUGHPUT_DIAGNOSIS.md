# 中继链路吞吐异常对照排查报告（2026-12-28）

排查时间：2026-12-28 19:36–20:17（CST）
范围：8.163.29.60 公网 frp UDP 63187 → 内网 Relay 3479；47.114.87.165（外部客户端视角/打洞机）；未改动 Auth/Relay/Punch 生产配置与云安全组，未重启 32322 机器。所有临时测试密钥/脚本/大文件已清理，服务状态已复核。

## 0. 结论摘要

1. **实际拓扑与文档/口头描述不一致**：`8.163.29.60` 不是运行 Auth/Relay 的主机，而是第三方 frp 面板节点（frps 监听 `8.163.29.60:1210`，配置注释为“节点1：特惠 广州IEP-v1”）。真正的 AuthServer/RelayServer 运行在一台 MacBook Air 上（主机名 `DESKTOP-N24G7E3`，内网 `192.168.1.195`，公网出口 `39.186.46.183`，Wi-Fi 5GHz），通过 frpc 出站到 `8.163.29.60:1210`，再由 frps 公开 `22266/10163/63187`。
2. **瓶颈段是 frp 隧道（frpc ↔ frps 8.163.29.60），不是 Relay 实现、不是 MTU、不是本地缓冲区**：
   - 经 frp 的 UDP 转发：单流有效吞吐封顶 **约 0.5–0.6 Mbps**；报 1 Mbps 时丢包 23–35%，报 5 Mbps 时丢包 **82–83%**；两条流并发总吞吐仍约 **0.45 Mbps**（共享上限）；反向（Relay→frp→公网客户端）0.5 Mbps 报速下包全部到达但排队延迟最高 **13.5 s**、有效仅 **0.214 Mbps**。
   - 同一 frp 隧道上的 **TCP**（SSH/SCP 经 22266 映射）同样只有 **≤0.27–0.59 Mbps** 且传输中断（Connection reset / Broken pipe），说明并非 frp UDP 代理独有问题。
   - frpc 日志在测试窗口出现 `udp work write error: connection write timeout`（19:52:04）与 `heartbeat timeout` 后重连（19:53:17–18），与吞吐崩塌时间吻合。
   - 内核级 ICMP 限速/丢包对照：MacBook→`8.163.29.60` 在仅 0.32 Mbps / 33 pps 时丢包 3.6%，0.61 Mbps / 62.5 pps 时丢包 10.2% 且 RTT 升高（33→39.5 ms）；而同一 MacBook→`47.114.87.165` 在 2.31 Mbps / 235 pps 时丢包仅 1.4%。从阿里云打洞机→`8.163.29.60` 甚至在 0.14 Mbps / 14 pps 就丢包 13.4%（8 线程 28.7%），指向 **frps 节点自身/其入口链路在亚 Mbps 级就出现丢包或限速**（frps 侧无法登录，疑为服务商 QoS/节点过载；与“200Mbps 独享”说法不符，需向服务商核实或换节点）。
   - 绕过 frp 的本机/内网 Relay 实测：`127.0.0.1:3479` 5/10/20 Mbps 全部 **0% 丢包**（p95 1.5/1.58/2.5 ms），`192.168.1.195:3479` 10 Mbps **0% 丢包**（p95 3.07 ms）。Relay 当前已启用 4MB 收/1MB 发缓冲（部署版日志确认 `recvBuf=4194304 sendBuf=1048576`）。
   - 非 frp 的直连参考路径：MacBook→打洞机 TCP SCP 上传 **9.12 Mbps**、下载 3.32 Mbps；MacBook→Cloudflare HTTP 下载 **32.3 Mbps**。证明 MacBook 的 Wi-Fi/宽带本身不是 0.5 Mbps 上限。
3. **次要问题/加重因素**：
   - 承载 Relay 的 MacBook（i5-5350U，2 核 4 线程，8GB，Wi-Fi）同时被用作构建/诊断机：测试期间 `C:\tmp\p2p-diag` 下反复执行 `dotnet build/publish` 与 `P2PRemote.App` 诊断，`VBCSCompiler` 单进程占 3.74 核、`MsMpEng` 占 0.9–1.3 核，整机负载 55–100%；frpmgr(5556) 在隧道流量下自身占 0.7–1.2 核。将 frpmgr 临时提到 High 优先级仅把 0.5 Mbps 下丢包从 5.0% 降到 2.69%，**未抬高 0.5–0.6 Mbps 吞吐上限**，故 CPU 争抢是运维风险与丢包波动来源，不是主因。
   - frp 配置对三个代理均开启 `useCompression = true`、`useEncryption = true`，且 `transport.tcpMux = true`（所有代理/UDP workConn 复用同一条 TCP 连接，丢包时相互队头阻塞）；`C:\p2p-relay\conf1.toml` 不是服务实际加载的配置，服务加载的是 `C:\Program Files\FRP\profiles\95f60e9f30f6d2f5221dbbb1181cb2a9.conf`。
   - 仓库 `server/relay/relay-server.js` 缺少线上已部署的 4MB/1MB 缓冲补丁（本次已同步回仓库，避免二次部署回退）。
   - 另有 12-21 遗留的空闲 GUI 进程 `frpmgr.exe` PID 7832（无 1210 连接），服务实例为 PID 5556。

## 1. 实测拓扑与配置

| 项目 | 实测值 |
|---|---|
| 对外入口 | `8.163.29.60`：TCP 10163（frp→MacBook 8080）、UDP 63187（frp→MacBook 3479）、TCP 22266（frp→MacBook 22） |
| frps 节点 | `8.163.29.60:1210`（第三方 frp 面板节点；frpc 出站连接 `192.168.1.195:55051 → 8.163.29.60:1210`，PID 5556） |
| 实际 Relay/Auth 主机 | `DESKTOP-N24G7E3`，Windows 11 Pro 26200；Intel i5-5350U 2C4T @1.80GHz；8GB RAM（可用约 1.4–1.9GB）；Node v22.23.4 |
| 实际主机网络 | WLAN `192.168.1.195/24`，Broadcom 802.11ac，SSID `2506-5G`，5GHz，866.5/400 Mbps，MTU 1500；默认网关 `192.168.1.1`（WAN MTU 1492）；公网出口 `39.186.46.183`；Tailscale `100.66.88.2` |
| 打洞机 | `47.114.87.165`（Windows Server 2022，Xeon Platinum 1C2T，公网直连，Node v26.13.1，Punch PID 5084） |
| 监听/防火墙 | Relay `0.0.0.0:3479/udp`（PID 16868）；Auth `0.0.0.0:8080/tcp`（PID 860）；Windows 防火墙 `P2P-Auth`/`P2P-Relay` 启用；云安全组未改动 |
| frpc 配置（实际生效 profile） | 三个代理：TCP 22266→127.0.0.1:22、TCP 10163→127.0.0.1:8080、UDP 63187→127.0.0.1:3479；三者均 `useCompression=true`、`useEncryption=true`；`transport.tcpMux=true`；TLS `enable=true`；heartbeat 10s/60s |
| Relay 缓冲（线上） | 部署版 `relay-server.js` 4341B（SHA256 `B656A392…1FEE`）：`recvBuf=4194304`、`sendBuf=1048576`（启动日志确认）；仓库已同步该补丁 |
| 客户端缓冲 | `TransportOptions`：`SocketReceiveBufferBytes=4MB`、`SocketSendBufferBytes=1MB`；单包上限 `MaxPacketSize=1200` |
| 关键 frp 日志 | 19:52:04 `[E] udp work write error: connection write timeout`；19:53:17 `incoming a new work connection` + `read from workConn ... EOF`；19:53:18 `heartbeat timeout` 后重连成功；此前 09:51:06 EOF 重连、03:14–03:17 连续 `connectex: unreachable host` 后由看门狗/自愈恢复 |

## 2. 实测数据表

### 2.1 公网客户端（47.114.87.165）→ 8.163.29.60:63187 → frp → Relay 3479 → 本机接收端（经 frp 正向）

测试载荷 1200B（除注明外）、不可压缩随机内容、每包带 seq/时间戳；接收端注册到 `127.0.0.1:3479`，发送端注册到 `8.163.29.60:63187`，Relay 转发原始 payload。丢包率按“发送−收到)/发送”计算。

| # | 报速 Mbps | 包长 B | 发送包 | 收到包 | 丢包率 | 有效吞吐 Mbps | 条件/备注 |
|---|---:|---:|---:|---:|---:|---:|---|
| 1 | 0.5 | 1200 | 520 | 479 | 7.88% | 0.396 | 接收缓冲 64KB（工具初版） |
| 2 | 0.5 | 1200 | 416 | 340 | 18.27% | 0.410 | 接收缓冲 64KB；采样期整机负载 83–100%，frpmgr 0.7–1.2 核 |
| 3 | 0.5 | 1200 | 520 | 469 | 9.81% | 0.396 | 接收缓冲 64KB |
| 4 | 0.5 | 1200 | 520 | 494 | 5.00% | 0.476 | 接收缓冲改为 4MB |
| 5 | 0.5 | 1200 | 520 | 506 | 2.69% | 0.485 | 4MB + frpmgr 临时 High 优先级（测后已恢复 Normal） |
| 6 | 1.0 | 1200 | 1041 | 676 | 35.06% | 0.600 | |
| 7 | 1.0 | 1200 | 832 | 637 | 23.44% | 0.539 | |
| 8 | 5.0 | 1200 | 5202 | 863 | 83.4% | 0.582 | 报速提高 10 倍，有效吞吐基本不变 |
| 9 | 5.0 | 1200 | 4162 | 755 | 81.9% | 0.606 | |
| 10 | 1.0 | 200 | 4999 | 3020 | 39.6% | 0.349* | 接收跨度 13.84s（发送 8s），存在排队延迟；按发送时长折算约 0.60 Mbps |
| 11 | 1.0 | 600 | 1666 | 1263 | 24.2% | 0.525 | |
| 12 | 0.5×2 流并发 | 1200 | A:416 / B:416 | A:350 / B:366 | 15.9% / 12.0% | A:0.215 / B:0.234（合计 **0.449**） | 两条独立 session 并发，总吞吐仍约 0.45 Mbps |
| 13 | 0.5（反向） | 1200 | 520 | 520 | 0% | 0.214 | 反向：Relay 本机→frp→打洞机接收；发送 10s，包全部送达但跨度为 **23.31s**，相对最小延迟 p50=**2013ms**、p95=**11809ms**、p99=**13441ms**、max=**13507ms** |

\* 第 10 行吞吐按实际收到字节/接收跨度计算；该轮工具未传递包长参数给接收端，报告内的 `mbpsUnique` 以 1200B 估算偏大，已剔除，采用实际字节数重算。

### 2.2 绕过 frp：本机/内网直连 Relay 3479（对照基线）

| 目标 | 报速 Mbps | 发送/收到 | 丢包率 | 有效吞吐 Mbps | 延迟（p50/p95/p99/max） |
|---|---:|---:|---:|---:|---|
| 127.0.0.1:47900 原始 UDP 回环 | 5 | 2597/2597 | 0% | 5.006 | 0.31 / 0.64 / 1.55 / 6.8 ms |
| 127.0.0.1:3479 Relay 回环 | 5 | 2596/2596 | 0% | 5.011 | 0.31 / 1.50 / 4.47 / 20.55 ms |
| 127.0.0.1:3479 Relay 回环 | 10 | 5191/5191 | 0% | 10.038 | 0.75 / 1.58 / 2.88 / 4.66 ms |
| 127.0.0.1:3479 Relay 回环 | 20 | 10394/10394 | 0% | 20.038 | 1.43 / 2.50 / 3.10 / 7.16 ms |
| 192.168.1.195:3479 Relay（LAN IP） | 10 | 5194/5194 | 0% | 10.017 | 1.08 / 3.07 / 4.22 / 20.23 ms |

说明：以上测试与经 frp 测试处于同一时间段/同一台 MacBook（存在构建负载），Relay 仍可稳定跑满 20 Mbps 且 0% 丢包；Relay 不是 0.5 Mbps 限制点。

### 2.3 非 frp 路径与 TCP 对照

| 测试 | 结果 | 说明 |
|---|---|---|
| MacBook → 打洞机 47.114.87.165 TCP 22，SCP 10MB 上传 | 9.19s，**9.12 Mbps** | 直连，仅受 SSH/弱机 CPU 影响，远高于 0.5 Mbps |
| 打洞机 → MacBook TCP 22，SCP 10MB 下载 | 25.29s，**3.32 Mbps** | 同上，仍远高于 frp 隧道 |
| MacBook → Cloudflare HTTP `__down` 20MB | 4.96s，**32.3 Mbps** | 下行能力正常 |
| MacBook → Cloudflare HTTP `__up` 2.33MB | 4.00s，**4.64 Mbps** | 上行至少 4.6 Mbps（可能受远端/路由限制） |
| 打洞机 → MacBook 经 frp TCP 22266，SCP 2MB 上传 | 61.98s 后 **Connection reset**，按完成量折算 ≤0.27 Mbps | 未完成 2MB，实际更低 |
| 打洞机 → MacBook 经 frp TCP 22266，SCP 2MB 下载 | 28.42s 后 **Broken pipe**，折算 ≤0.59 Mbps | 未完成 2MB |
| 测试沙箱 → 打洞机 3MB SCP | 2.59s（约 9.7 Mbps） | 作为对照 |
| 测试沙箱 → MacBook 3MB SCP（经 frp 22266） | 60s 超时未完成（<0.4 Mbps） | 与打洞机视角一致 |
| TCP 重传（18s 窗口，含系统其他 TCP） | 发送 4001 段，重传 133 段 = **3.32%** | 同期测试仅 0.5 Mbps UDP |
| TCP 累计统计（自 12-16 开机） | 发送 11,395,946 段，重传 853,852 段 = **7.49%** | 长期重传偏高 |

### 2.4 内核 ICMP 速率/丢包对照（1200B、DF、多线程连续发）

| 源 → 目标 | 线程 | 达到 pps | 报速 Mbps | 丢包率 | RTT 平均（min/max） |
|---|---:|---:|---:|---:|---|
| MacBook → 8.163.29.60 | 2 | 33.0 | 0.32 | 3.6% | 34.1 ms（33/37） |
| MacBook → 8.163.29.60 | 4 | 38.8 | 0.38 | 8.6% | 35.6 ms（33/42） |
| MacBook → 8.163.29.60 | 8 | 62.5 | 0.61 | 10.2% | 39.5 ms（33/51） |
| MacBook → 47.114.87.165 | 4 | 192.8 | 1.89 | 0.3% | 16.8 ms（13/24） |
| MacBook → 47.114.87.165 | 8 | 234.8 | 2.31 | 1.4% | 24.0 ms（13/36） |
| 打洞机 → 8.163.29.60 | 2 | 14.0 | 0.14 | 13.4% | 28.0 ms（28/28） |
| 打洞机 → 8.163.29.60 | 4 | 19.4 | 0.19 | 18.1% | 28.0 ms（28/29） |
| 打洞机 → 8.163.29.60 | 8 | 27.0 | 0.27 | 28.7% | 28.0 ms（28/29） |
| 打洞机 → 47.114.87.165（自身公网 IP） | 4 | 167.9 | 1.65 | 2.4% | 3.8 ms |
| 打洞机 → 47.114.87.165（自身公网 IP） | 8 | 116.0 | 1.14 | 6.9% | 3.8 ms |

该测试不经过 frpc/frps 数据面、不经过 Relay，仅内核 ICMP：MacBook→打洞机在 2.3 Mbps 下近乎无丢包，而 MacBook→8.163.29.60 在 0.3–0.6 Mbps 即明显丢包；打洞机（阿里云）→8.163.29.60 在 0.14 Mbps 即丢包 13%+，说明问题集中在 `8.163.29.60` 节点侧/其入口路径。

### 2.5 MTU / 分片

| 测试 | 结果 |
|---|---|
| MacBook WLAN MTU | 1500 |
| 路由器 `192.168.1.1` WAN MTU | **1492**（`ping -f -l 1472` 返回 “Packet needs to be fragmented but DF set”，`-l 1464` 正常） |
| MacBook → 8.163.29.60，DF，包长 32–1464B，各 20 包 | 全部 **0% 丢包**（RTT 32–34.4 ms） |
| 打洞机 → 8.163.29.60，DF，32–1464B，各 20 包 | 0–5% 丢包（个别尺寸 1/20 超时） |
| 客户端实际报文中继封装 | 1200B payload + Relay 头（3+session 长度）+ frp/ARP 头，总长 < 1492B，不触发分片 |
| 包长扫描（经 frp，报速 1 Mbps） | 200B 有效 0.349 Mbps / 600B 0.525 Mbps / 1200B 0.600 Mbps，均出现 24–40% 丢包；吞吐随包长提升但都受同一 Mbps 级上限约束，无“超过某包长突变”的 MTU 断崖 |

结论：路径 MTU 1492，无 PMTU 黑洞；客户端载荷低于 MTU；MTU/分片不是根因。

### 2.6 CPU、缓冲与 frpc 配置

| 检查项 | 实测 |
|---|---|
| CPU | i5-5350U 2 核 4 线程 @1.8GHz；空闲基线约 27%，排查窗口因 `C:\tmp\p2p-diag` 下 `dotnet build/publish` 与 `MsMpEng` 升至 55–100%；`VBCSCompiler` 单进程最高 3.74 核 |
| frpmgr CPU | PID 5556（服务实例）在经 frp 0.5 Mbps 流量下 0.7–1.2 核；提到 High 优先级后 0.5 Mbps 丢包 5.0%→2.69%，但 0.5 Mbps 上限未变 |
| Relay 缓冲 | 线上已设置 4MB 接收/1MB 发送（启动日志确认）；测试接收端从默认 64KB 改 4MB 后 0.5 Mbps 丢包约 8–18%→5%，但吞吐上限不变 |
| frpc UDP 代理配置 | local 127.0.0.1:3479 → remote 63187；`useCompression=true`、`useEncryption=true`；`tcpMux=true`；TLS enable；无自定义 `udpPacketSize` |
| frps 侧配置/conntrack | **不可访问**：`8.163.29.60` 只有 22266/10163/63187 映射到 MacBook，无 frps 管理入口/SSH；conntrack、frps CPU、网卡丢包无法直接读取，需服务商提供或改自建 frps |
| 本地 conntrack/NAT | MacBook 侧单流到打洞机 2.3 Mbps ICMP 丢包 1.4%、TCP 9 Mbps，未发现本地 NAT/连接跟踪问题 |
| 旧进程 | `frpmgr.exe` PID 7832（12-21 启动，无 frps 连接，空闲）；服务实例为 PID 5556（12-28 03:17 看门狗重启后） |

## 3. 根因判定

**主因：`8.163.29.60` 第三方 frp 节点/其入口链路在亚 Mbps 级即出现丢包或限速，导致 frpc↔frps 的隧道吞吐被压在约 0.5–0.6 Mbps（双向、TCP/UDP 共享），所有经 frp 映射的服务（Relay UDP、Auth/SSH TCP）随之崩塌。**

证据链：
1. 经 frp 的 UDP 与 TCP 吞吐处于同一量级（UDP 0.5–0.6 Mbps、TCP SCP ≤0.27–0.59 Mbps），不可能是 Relay 或 UDP 代理单独实现问题；
2. 经 frp 的两条并发 UDP 流总吞吐仍约 0.45 Mbps，说明是共享隧道/路径上限，而非单流处理；
3. 不经过 frp/Relay 的内核 ICMP 在 MacBook→8.163.29.60 于 0.3–0.6 Mbps 就丢包并抬高 RTT，而同一台 MacBook→47.114.87.165 在 2.3 Mbps 仍只有 1.4% 丢包；从阿里云打洞机→8.163.29.60 在 0.14 Mbps 即丢包 13.4%；
4. 绕过 frp 的 Relay 本机/内网直连 5/10/20 Mbps 均 0% 丢包；
5. 用户所述“8.163.29.60 是 200Mbps 独享”无法从实测得到：实际承载业务的是经 frp 接入的 MacBook（39.186.46.183），隧道实测上限仅约 0.5–0.6 Mbps，需要向 frp 服务商核实该“特惠 广州IEP-v1”节点的限速/共享策略或更换节点/直连。

**已排除/非主因**：
- Relay 实现：本机 20 Mbps 单流 0% 丢包；Node 单线程事件循环并非瓶颈。
- MTU/分片：WAN MTU 1492，DF 1464B 0% 丢包，客户端报文 <1492B；包长扫描无阈值断崖。
- 本地 UDP 缓冲：线上 Relay 已 4MB/1MB，客户端 4MB/1MB；增大测试接收缓冲只减少少量丢包，不改变吞吐上限。
- 单流处理：Relay 单流可跑 20 Mbps；frp `tcpMux=true` 把多流复用为一条 TCP 连接会放大丢包影响，但底层仍是节点/路径上限。
- 压缩/加密配置：未做线上 A/B（改动需重启 frpmgr，会中断同期正在该主机上跑的构建/诊断 SSH 会话，且证据已指向节点侧）；`frpmgr` 提优先级未解除上限。迁移到新节点后可顺手关闭 UDP 代理压缩再验证。
- CPU：共建负载很重（见 2.6），但同一负载下 MacBook→打洞机仍能 2.3 Mbps ICMP 1.4% 丢包、Relay 本机 20 Mbps 0% 丢包，故 CPU 不是 0.5 Mbps 上限的主因，但会造成丢包波动、会话超时，必须治理。

## 4. 修复方案（含回滚）

> 原则：先止损（不再把公网中继依赖在 0.5 Mbps 的 frp 节点上），再治理主机与配置；所有线上变更先备份、保留一键回滚。

### 方案 A（推荐，彻底）：Relay 去 frp，直接公网 UDP 暴露

目标：把 RelayServer 迁到有公网 IP、可直接入站 UDP 的服务器，Punch 下发新的 `relay_host/relay_port`；客户端不再经过 `8.163.29.60:63187`。

1. **选主机**：优先新购/复用公网云主机（建议 ≥2C4G、公网带宽 ≥50Mbps、与用户同运营商或就近）。临时验证可用打洞机 `47.114.87.165` 上的另一个端口/实例，但打洞机仅 1C2T，且需同时保 Punch，仅建议短测，不建议长期混部。
2. **备份/准备**：
   - 备份 `47.114.87.165`：`C:\p2p-punch\punch-server.js`、`data.json`（如有）、任务 XML/环境变量（记录 `P2P_RELAY_PUBLIC_HOST/PORT` 原值，默认 `8.163.29.60/63187`）。
   - 备份 `C:\p2p-relay\relay-server.js`（当前 4341B 带 4MB/1MB 缓冲）；仓库已同步。
3. **部署新 Relay**（按 `server/README.md` 4.1/4.2）：
   - 上传 `server/relay/relay-server.js`、`start-relay.bat`；创建计划任务 `P2P-RelayServer`（SYSTEM、开机启动、ExecutionTimeLimit=PT0S、失败重启、IgnoreNew）。
   - 防火墙放行 UDP 3479；云安全组仅放行新主机的 UDP 63187（客户端侧入口，可映射到 3479；如安全组只允许 3479 则让客户端直连 3479 并同步改 Punch 环境变量）。**不要改动现网安全组既有规则**。
   - 启动后检查日志：`[RelayServer] listening on 0.0.0.0:3479/udp recvBuf=4194304 sendBuf=1048576`。
4. **切换（仅在维护窗口执行，提前通知 Flow 停止该主机构建/诊断）**：
   - 在 `47.114.87.165` 修改 `P2P-PunchServer` 任务动作/包装脚本的环境变量：`P2P_RELAY_PUBLIC_HOST=<新公网IP>`、`P2P_RELAY_PUBLIC_PORT=63187`（或 3479）。
   - 重启 `P2P-PunchServer`（按 README 方式仅重启 Punch Node 进程，不动 frpmgr/云安全组）。
   - 客户端 `ServerEndpoints`/中继地址若硬编码，同步发版；已支持由 Punch `connect` 响应动态下发 `relay_host/relay_port` 的客户端无需改代码。
   - 旧 `8.163.29.60:63187` 保留 24–72h 观察，再清理 frp UDP 代理。
5. **验证清单**：见第 6 节。重点：新主机本机/公网 0.5/1/5/20 Mbps 吞吐（丢包 <1%）、双端经 Relay 连接成功、Punch 下发新地址、Auth（10163）与 Punch（3478）回归正常、客户端强制中继 E2E。
6. **回滚**：将 `P2P_RELAY_PUBLIC_HOST/PORT` 改回 `8.163.29.60/63187`，重启 `P2P-PunchServer`；旧 frp UDP 代理未删除，即恢复原链路；新主机计划任务可停用保留。

### 方案 B（若必须继续使用 frp）

1. **先向 frp 服务商核实/工单**：`8.163.29.60` 节点为何在 0.14–0.6 Mbps 即丢包/限速（要求提供节点 CPU、带宽利用率、单用户限速/QoS、丢包统计）；如为“特惠”共享节点限速，升级独享节点或更换节点。
2. 若可登录 frps 或自建 frps：检查 frps 主机 CPU/内存、`nf_conntrack_count` 与 `nf_conntrack_max`、网卡 `rx/tx drops`、`net.core.rmem_max/wmem_max`；确认 200Mbps 独享是否落到该机/该链路。
3. frpc 配置优化（需维护窗口，备份 profile `C:\Program Files\FRP\profiles\95f60e9f30f6d2f5221dbbb1181cb2a9.conf`）：
   - 对 UDP 代理关闭压缩：`[proxies.transport] useCompression = false`（保留或按需关闭 `useEncryption`），降低弱 CPU 负担；
   - 评估关闭 `transport.tcpMux`（或对关键 UDP 代理使用独立连接），避免单 TCP 队头阻塞；注意多连接下 QoS 可能仍共享；
   - 重启 `frpmgr_6e73acdbedc1054aaf63e94897ec04ac` 服务（watchdog 可在失败时自愈；重启会短暂中断所有 frp 映射，需避开其他任务窗口）。
4. 回滚：恢复 profile 备份并重启 frpmgr 服务，验证 10163/63187/22266 三个代理恢复。

### 方案 C（临时可用，不推荐长期）：MacBook 直曝 UDP

- 在路由器 `192.168.1.1` 将外部 UDP 63187 端口转发到 `192.168.1.195:3479`，Punch 环境变量改 `P2P_RELAY_PUBLIC_HOST=39.186.46.183`（宽带公网 IP 可能动态变化，需 DDNS/固定 IP），并确认运营商未封锁入站 UDP。
- 受家庭宽带、Wi-Fi、弱 CPU 与共享构建负载限制，仅作为过渡方案；回滚为删除端口映射并恢复 Punch 环境变量。

### 立即执行的运维治理（不改业务逻辑）

1. **把构建/诊断迁出中继主机**：`8.163.29.60:22266`（MacBook）目前同时作为 .NET 构建机/诊断机，测试期间 `dotnet build/publish` 占满 4 线程；应改用独立构建机或在非服务窗口执行，避免与 Relay/Auth/frpc 争抢 CPU。
2. 清理/停用 12-21 遗留空闲 GUI 进程 `frpmgr.exe` PID 7832（确认 frpmgr 面板状态后再处理；服务实例 PID 5556 保留）。
3. 统一配置来源：确认运维以 `C:\Program Files\FRP\profiles\95f60e9f30f6d2f5221dbbb1181cb2a9.conf` 为准，`C:\p2p-relay\conf1.toml` 标注为备份/示例，避免误改无效配置。
4. 已同步仓库 `server/relay/relay-server.js` 至线上 4MB/1MB 缓冲版本（本次仓库改动仅此文件 + 本报告与 README 拓扑说明），避免后续重部署回退缓冲。

## 5. 本次操作与清理记录（未改动生产业务）

| 项目 | 状态 |
|---|---|
| 生产配置/数据 | 未修改 `data.json`、`auth-server.js`、`relay-server.js`（线上）、`punch-server.js`、frp profile；`data.json` 大小/时间戳保持 8242B/12-27 21:31:42；profile 保持 863B/12-21 19:36:05 |
| frp/Punch/计划任务 | 未重启 frpmgr；未改云安全组；`P2P-AuthServer`/`P2P-RelayServer`/`P2P-PunchServer` 均 Running |
| 临时 SSH 测试密钥 | 已清理：MacBook `administrators_authorized_keys` 恢复为原备份（SHA256 `E92D5744…F886`，仅保留原 `zhifa-test` 行）；打洞机临时文件已删除（原不存在） |
| 临时文件/进程 | 两端 `C:\p2p-bench`、临时测试脚本、基准进程均已删除/结束；frpmgr 优先级已恢复 `Normal` |
| 32322 机器 | 未登录、未重启、未改动 |

### 清理后健康复核（20:15–20:17）

- Relay 主机：`P2P-AuthServer`/`P2P-RelayServer` Running；`127.0.0.1:8080` 返回 404；本机 UDP 3479 注册返回 `0x03 {"ok":true,"ready":1,...}`；看门狗最近记录 `svc/frpConn/auth8080/relay3479/public10163/tunnel/authHttps/publicHttps` 全 True，`failCount=0`。
- 打洞机：`P2P-PunchServer` Running；公网 `http://8.163.29.60:10163/` 返回 404；公网 UDP 63187 注册返回 `0x03 {"ok":true,"ready":1,...}`。
- 临时测试密钥/目录确认已移除（`C:\p2p-bench` 不存在，打洞机 `administrators_authorized_keys` 已恢复删除）。

## 6. 迁移后验证清单（方案 A 执行时逐项打勾）

1. 新 Relay 主机：计划任务 Running；日志显示 `recvBuf=4194304 sendBuf=1048576`；本机注册 `0x03`；本机/内网 1/5/20 Mbps 丢包 <1%。
2. 公网入口：外部主机 UDP 注册 `ready=1`，第二端注册 `ready=2`；0.5/1/5/20 Mbps 单向吞吐（1200B）丢包 <1%；双向 60s 长稳无 session 异常清理；并发 2 流总吞吐达到目标（不再共享 0.5 Mbps）。
3. Punch：`connect` 响应中 `relay_host/relay_port` 为新地址；同账号/跨账号票据流程回归通过；Punch 看门狗正常。
4. Auth：`http://<新/旧>/` 及登录/设备接口回归；若 Auth 仍走原 frp TCP 10163，确认其小流量可用并计划一并迁出。
5. 客户端：LAN Direct > WAN Direct > Relay 三路径回归；强制中继大帧/视频 60s 长稳（无首帧超时/卡顿）；SSH/管理通道恢复稳定。
6. 观察 24–72h：frp 日志无 `udp work write error/heartbeat timeout`；Relay 日志无异常 session 风暴；主机 CPU/内存不再被构建任务占满。

## 7. 给三路径连接排查 Flow 的同步摘要

- **Relay 服务实现与本机性能没问题**：绕过 frp 直连 `127.0.0.1/192.168.1.195:3479`，5/10/20 Mbps 均 0% 丢包（p95 ≤3.1 ms）；Relay 线上已配置 4MB/1MB 缓冲。三路径排查中“强制中继慢/大帧首帧超时”不要归因到 Relay 协议/ARQ 实现。
- **经公网 Relay 的路径当前实测上限约 0.5–0.6 Mbps（双向、共享）**：经 `8.163.29.60:63187` 的 1200B 测试，1 Mbps 报速丢包 23–35%、5 Mbps 丢包 82–83%；两条并发流合计约 0.45 Mbps；同一 frp 隧道上的 SSH/SCP TCP 也只有 ≤0.27–0.59 Mbps 并中断。根因指向 `8.163.29.60` frp 节点/入口链路（内核 ICMP 从 MacBook 0.32 Mbps 就丢包 3.6%、0.61 Mbps 丢包 10.2%；从打洞机 0.14 Mbps 丢包 13.4%），不是 MTU（1492 路径，DF 1464B 0% 丢包）、不是 Relay、不是本机缓冲。
- **重要干扰项**：排查期间（约 19:53–20:08）Relay 主机（实为 MacBook `39.186.46.183`，经 `8.163.29.60:22266` 接入）上运行了 `C:\tmp\p2p-diag` 下的 `dotnet build/publish` 与 `P2PRemote.App` 诊断，`VBCSCompiler` 占 3.74 核、整机负载 55–100%，同时这些 SSH/文件传输也共享同一条 frp 隧道（仅约 0.5 Mbps）。请尽量把构建/诊断迁到其他主机，或在做三路径/中继性能对比时避开该负载并记录窗口，否则结果会被 CPU 与 0.5 Mbps 隧道双重污染。
- **实际拓扑提醒**：`8.163.29.60` 是第三方 frp 节点，不是 200Mbps 的 Relay 宿主机；Auth/Relay 实际跑在 MacBook（内网 `192.168.1.195`、出口 `39.186.46.183`、Wi-Fi、i5-5350U 2C4T/8GB）。三路径中 Relay 路径的公网侧吞吐受此 frp 隧道制约；建议 Relay 迁到公网直连主机（方案 A），迁移后按第 6 节回归。

## 8. 补测 A：47.114.87.165 临时 Relay 直连验证（20:20–20:31）

目的：在打洞机 47.114.87.165 上临时起独立 UDP 端口 `47902` 的 Relay 测试实例（复用部署版 Relay 代码与 4MB/1MB 缓冲，不经 frp；不动生产 Punch 3478、不改任务/配置），从外部客户端（MacBook 39.186.46.183 直连公网）测 0.5/1/5/10/20 Mbps，评估 1C2T 能否做临时中继。

- 部署：`C:\p2p-relay-test\relay-test.js`（仅 PORT 改为 47902），启动日志 `[RelayServer] listening on 0.0.0.0:47902/udp recvBuf=4194304 sendBuf=1048576`；生产 Punch PID 5084 / UDP 3478 全程未动。
- 客户端：MacBook 上发送端/接收端分别注册到 `47.114.87.165:47902`；1200B 不可压缩载荷，每次 10s；延迟为同机时钟相对最小延迟。

| 报速 Mbps | 发送包 | 收到包 | 丢包率 | 有效吞吐 Mbps | 延迟 p50/p95/max（ms，相对） |
|---:|---:|---:|---:|---:|---|
| 0.5 | 520 | 520 | 0% | 0.501 | 1.45 / 2.99 / 6.57 |
| 1 | 1040 | 1040 | 0% | 1.001 | 0.87 / 2.19 / 4.90 |
| 5 | 5207 | 3843 | 26.17% | 3.698 | 1.43 / 3.23 / 12.61 |
| 10 | 10404 | 3824 | 63.21% | 3.680 | 0.92 / 3.12 / 11.24 |
| 20 | 20833 | 3827 | 81.61% | 3.680 | 1.14 / 4.45 / 10.68 |

方向隔离（20 Mbps 报速 10s）：
- 仅上行 MacBook→打洞机入站→打洞机本机接收：发送 20804，收到 11478，丢包 44.78%，有效 **11.041 Mbps**（相对 p50 1.74 / p95 3.17 / max 8.79 ms）。与 MacBook 上行能力（此前直连 SCP 9.12 Mbps）一致。
- 仅下行 打洞机本机发送→MacBook 接收：发送 20824，收到 3832，丢包 81.60%，有效 **3.686 Mbps**。

资源与判定：
- 打洞机采样（1 秒粒度，覆盖全部测试）：Relay 测试进程 CPU 最高 **0.30 核**，整机利用率 2–16%，Punch 进程 0.00 核 → **1C2T CPU 不是瓶颈**，Node Relay 单线程开销很小。
- 下行封顶约 **3.3–3.7 Mbps**，与打洞机 ECS 公网出方向（eject/egress）带宽上限完全吻合（此前直连 SCP 下载 10MB 也仅 3.32 Mbps）；上行入站至少 11 Mbps，由 MacBook 上行限制。
- **结论**：打洞机 1C2T 的 CPU/Node 能力足够承载 Relay（本地观测 20 Mbps 级别 CPU 占用很低），但当前 ECS 公网**出方向带宽约 3.5 Mbps** 是硬限制。按现状**不能**承载 1080p60（约 8–15 Mbps）或 2.5K60（此前实测约 38–40 Mbps）视频中继，只能作为 ≤2–3 Mbps 低码率/控制信令的临时兜底；若要用作临时 Relay，需先升级 ECS 公网带宽/EIP（建议 ≥50 Mbps，且同时确认入方向与 CPU 余量）或改用高带宽公网宿主机。
- 清理：已停止临时 Relay 进程、采样进程并删除 `C:\p2p-relay-test`、两端 `C:\p2p-bench-test`；复核 UDP 47902 已关闭，Punch PID 5084/UDP 3478 与 `P2P-PunchServer` 正常。

## 9. 补测 B：Cloudflare 免费 quick tunnel 验证（20:33–20:53）

目的：在 MacBook（经 22266）临时验证 Cloudflare 账号免费 quick tunnel（trycloudflare.com）对临时 TCP/HTTP 吞吐与 HTTPS 的可行性；不动生产 frp/frpmgr/正式端口/既有生产 cloudflared（PID 12020）。

### 9.1 环境与隧道信息

- 版本：`cloudflared version 2026.12.2 (built 2026-12-17T05:15 UTC)`，Windows amd64，下载至 `C:\p2p-cf-test\cloudflared.exe`（56,006,800B，15.9s）。
- 本地服务：临时 Node HTTP 测试服务 `127.0.0.1:48080`（`/probe`、`/down` 限速流、`/up` 上传流，1200B 载荷）；未占用 8080/3478/3479/63187 等正式端口。
- 启动命令：`cloudflared tunnel --url http://127.0.0.1:48080 --no-autoupdate --edge-ip-version 4 --config C:\p2p-cf-test\empty.yml --metrics 127.0.0.1:47990`（空配置隔离，避免读取/修改既有 cloudflared 配置）。
- 隧道：`https://eminem-mark-doc-explicit.trycloudflare.com`；协议 **QUIC**，边缘节点 **lax07（洛杉矶）**，edge IP `198.41.192.107`；`ha_connections=1`、`readyConnections=1`。
- 创建过程不稳定：首次 `Requesting new quick Tunnel...` 后 `context deadline exceeded`；第二次 `quick tunnel provisioning failed with status 429`（`api.trycloudflare.com/tunnel` 返回 429、error code 1015）；重试循环第 3 次成功。MacBook 直连 `api.trycloudflare.com` 时 TLS/TCP 间歇 6s 超时，正常时约 0.2–0.6s；从打洞机/测试沙箱请求也均返回 429/1015。
- 连通性预检：UDP/QUIC PASS；TCP 7844 HTTP/2 显示 `blocked or unreachable`；Cloudflare API PASS；`degraded transport`，实际走 QUIC。首次连接 edge `198.41.200.13` QUIC 超时，重试到 `198.41.192.107` 成功。
- 稳定性：整个约 8 分钟测试窗口内同一连接（connection `262cf0d1-…`）未断线/重连，`Registered tunnel connection` 仅一次；日志仅出现：20/50 Mbps 下行测试客户端到 55s 主动 hard-timeout 导致的 `stream canceled by remote`，以及一次 `Failed to refresh DNS local resolver: lookup region1.v2.argotunnel.com: i/o timeout`。
- CPU（MacBook 4 线程，采样 420s）：整机利用率均值 22%、峰值 93%；cloudflared 均值 0.064 核、峰值 **1.17 核**；临时 Node HTTP 服务均值 0.025 核、峰值 0.45 核。

### 9.2 吞吐/延迟/丢包（从打洞机 47.114.87.165 发起，每档 30s，1200B 帧）

下行 = MacBook 源站→Cloudflare→打洞机；上行 = 打洞机→Cloudflare→MacBook 源站。TCP 可靠传输，**所有测试应用层序列号丢包均为 0%**、上传字节与帧数在源站全部收齐；下表中“错误”为客户端超时而非缺包。

| 档位 Mbps | 方向 | 有效吞吐 Mbps | 耗时 s | 传输字节 | probe RTT p50 / p95 / max（ms） | 结果/备注 |
|---:|---|---:|---:|---:|---|---|
| 1 | 下行 | 0.941 | 31.88 | 3.75 MB | 543 / 1420 / 1511 | 正常完成 |
| 5 | 下行 | 3.524 | 42.56 | 18.75 MB | 512 / 1440 / 1717 | 正常完成（受限于网络，慢于 30s） |
| 5（重测） | 下行 | 1.909 | 55.05 | 13.14 MB | 580 / 670 / 1329 | hard-timeout（吞吐波动大） |
| 10 | 下行 | 8.359 | 35.89 | 37.50 MB | 551 / 983 / 1107 | 正常完成，最佳档 |
| 20 | 下行 | 7.342 | 55.04 | 50.52 MB | 586 / 1084 / 2847 | hard-timeout（未发完 75MB） |
| 50 | 下行 | 7.864 | 55.04 | 54.11 MB | 589 / 1085 / 2132 | hard-timeout（未发完 187.5MB） |
| 1 | 上行 | 0.940 | 31.92 | 3.75 MB | 586 / 1173 / 2063 | 正常，源站全收 |
| 5 | 上行 | 2.059 | 33.03 | 8.50 MB | 501 / 904 / 1139 | 正常，源站全收 |
| 10 | 上行 | 2.718 | 32.74 | 11.12 MB | 496 / 568 / 836 | 正常，源站全收 |
| 20 | 上行 | 2.610 | 37.95 | 12.38 MB | 517 / 1124 / 1941 | 正常，源站全收 |
| 50 | 上行 | 2.519 | 32.54 | 10.25 MB | 535 / 970 / 1069 | 正常，源站全收 |

- 基线延迟（打洞机 HTTPS `/probe`）：首次冷连接 2800 ms，随后 513–544 ms；负载下 p50 约 486–589 ms，p95 可达 1.0–1.44 s，最高 2.85 s。对比直连 MacBook→打洞机 ICMP 12 ms、现网 frp 路径 28–34 ms。
- 上限判定：
  - 下行（源站 MacBook 上行）最佳约 **7.3–8.4 Mbps**，且不稳定（同 5 Mbps 档重测仅 1.9 Mbps）；受 MacBook 上行（此前实测约 9–11 Mbps）与 Cloudflare/QUIC 跨境链路限制。
  - 上行封顶约 **2.5–2.7 Mbps**；打洞机 ECS 公网出方向此前已证实约 3.3 Mbps，属客户端侧 ECS 出带宽瓶颈叠加协议开销，不代表 Cloudflare 无限速能力，但从此侧测试得到的可用上限即为此值。
- UDP 验证：`cloudflared access --help` 仅支持 `tcp, rdp, ssh, smb`，无 UDP；quick tunnel 公共 hostname 仅提供 HTTP/HTTPS（443/80），`--url udp://127.0.0.1:48082` 不构成可用的公共 UDP 转发路径（且尝试时 quick tunnel 创建仍遇 429）。结论：**UDP 不能通过 quick tunnel**（符合预期）。
- 丢包口径：TCP 隧道下应用层无丢包/无数据缺失；拥塞/链路质量以吞吐下降、RTT 升高、连接流被取消与重传体现。客户端侧 wrapper 的 `netstat` TCP 计数解析未取到值（返回 0），不以此作为丢包依据。

### 9.3 HTTPS 证书与信任

- quick tunnel hostname 实际证书：Subject `CN=trycloudflare.com`，Issuer `C=US, O=Google Trust Services, CN=WE1`，SAN `trycloudflare.com, *.trycloudflare.com`，有效期 2026-12-03 → 2027-03-03。
- 打洞机 Windows 系统信任校验：`curl.exe`（Schannel）与 PowerShell `Invoke-WebRequest`（不加跳过证书校验）访问 `https://eminem-mark-doc-explicit.trycloudflare.com/` 与 `/probe` 均返回 HTTP 200 及正确 JSON，**证书被 Windows 系统信任**。

### 9.4 结论（TCP 中继备选 / HTTPS 域名方案）

1. **Cloudflare quick tunnel 作为 TCP 中继备选：不值得，不能承载视频中继**。
   - 可用吞吐上限：下行最佳约 8 Mbps（常见 2–8 Mbps 波动）、上行约 2.6 Mbps（受打洞机 ECS 出带宽限制）；远低于 2.5K60 实测约 38–40 Mbps，也无法稳定承载 1080p60 的 8–15 Mbps。
   - 延迟：RTT 约 **0.5–0.6 s（p50）**，p95 1–1.4 s，峰值 2.8 s；对远程控制交互、ARQ/首帧、输入回传不可接受。
   - 稳定性/可用性：quick tunnel 账号免费无 SLA、hostname 每次重启随机变化；创建 API 多次超时/429（error 1015）；边缘落到洛杉矶 lax07、TCP 7844 预检失败仅剩 QUIC 单路；期间未断线，但延迟吞吐波动大，且 MacBook 源站为 Wi-Fi/共享构建主机。
   - 适合场景：仅可做低流量控制/探测/临时演示；不适合作为媒体中继备选。
2. **Auth / 更新清单挂 Cloudflare 的可行性**：
   - **证书与 HTTPS 本身可行**：Cloudflare 公共证书受 Windows 信任，HTTPS 小请求正常。
   - **quick tunnel 不可用于生产**：随机域名、创建限流 429、无 SLA、约 500 ms 延迟、源站经由 MacBook 家宽；不能作为正式 Auth/更新域名。
   - **生产如需 Cloudflare，必须用命名隧道（named tunnel）+ 自定义域名**：证书自动签发且受信任、域名固定；但需 Cloudflare 账号/自有域名与 DNS 配置（现有生产 cloudflared 已是 token 命名隧道模式，可评估复用运维体系但需独立规划，不能复用其现有 token 做未授权变更）。同时需处理：Auth 看到的来源变为 cloudflared/Cloudflare 边缘（来源限速需基于 `CF-Connecting-IP` 并正确配置信任代理，否则限速失真）、WAF/Access 与安全暴露面、国内到 Cloudflare 边缘延迟（本次实测 ~500 ms）、Cloudflare 套餐/ToS 约束。
   - 结论建议：更新清单（小 JSON）可考虑命名隧道+自定义域名作为 HTTPS 备用源；**Auth 不建议长期挂 MacBook+Cloudflare quick tunnel**，若走 HTTPS 更建议迁到有公网 IP/自有域名证书的正式云主机；安装包等大文件应放 CDN/对象存储，不走 MacBook 隧道（上行仅 ~8 Mbps 且主机共享构建负载）。

### 9.5 清理与复核

- 已停止临时 cloudflared（`p2p-cf-test` 进程，含采样/重试脚本）、临时 Node HTTP 服务（48080）及全部测试进程；删除 MacBook 与打洞机的 `C:\p2p-cf-test` 临时目录；未触碰既有生产 cloudflared PID 12020、frpmgr PID 5556/7832、Punch PID 5084。
- 复核：`P2P-AuthServer`/`P2P-RelayServer`/`P2P-UpdateServer` Running，frpmgr 正常连接 8.163.29.60:1210；本地 Auth 404，看门狗 `public10163=True/tunnel=True`；打洞机 `P2P-PunchServer` Running、UDP 3478 仍为 PID 5084；临时端口 48080/47990/47902 已释放；未改 frp/frpmgr/正式端口/云安全组/计划任务。
