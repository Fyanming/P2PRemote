@echo off
rem 现网版本（2027-01-02 已部署到打洞机 C:\p2p-punch\start-punch.bat）。
rem P2P_RELAY_PUBLIC_HOST：中继已迁至打洞机本机直连公网（47.114.87.165 UDP 63187）；
rem 未设置时 punch-server.js 默认下发已停用的 8.163.29.60，导致跨网场景两侧
%%都在死中继上注册、永远无法会合（中继信令就绪超时）。
set P2P_AUTH_USE_TLS=0
set P2P_AUTH_TLS_PIN_SHA256=08a92066276fc2f7a25e4a7bda687c664918a1cc73e493954c9db2465c392c9c
set P2P_PUNCH_BIND_SOURCE=1
set P2P_RELAY_PUBLIC_HOST=47.114.87.165
set P2P_RELAY_PUBLIC_PORT=63187
"C:\Program Files\nodejs\node.exe" C:\p2p-punch\punch-server.js >> C:\p2p-punch\logs\punch.log 2>&1
