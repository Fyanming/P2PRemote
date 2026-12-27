#!/usr/bin/env bash
# 需要已登录 gh（gh auth login）或设置 GH_TOKEN；当前环境无 GitHub CLI 登录凭据，未执行。
set -euo pipefail
cd "$(dirname "$0")"
gh release create v0.2.4 P2PRemote.App-v0.2.4.exe \
  --repo Fyanming/P2PRemote \
  --title "v0.2.4" \
  --notes-file RELEASE_NOTES_v0.2.4.md \
  --verify-tag
