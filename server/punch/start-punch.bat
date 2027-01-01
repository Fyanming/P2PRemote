@echo off
rem 2027-01-02 修复：未设置 P2P_RELAY_PUBLIC_HOST 时默认下发已停用的 8.163.29.60 中继，
rem 导致跨网场景两侧在死中继上注册、永远无法会合（中继信令就绪超时）。
rem 新中继（打洞机本机直连公网，不经 frp）：47.114.87.165 UDP 63187。
set P2P_AUTH_USE_TLS=0
set P2P_RELAY_PUBLIC_HOST=47.114.87.165
set P2P_RELAY_PUBLIC_PORT=63187
"C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js
