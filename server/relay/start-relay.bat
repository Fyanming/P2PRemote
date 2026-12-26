@echo off
start "" /b /high /wait "C:\Program Files\nodejs\node.exe" C:\p2p-relay\relay-server.js >> C:\p2p-relay\logs\relay.log 2>&1
