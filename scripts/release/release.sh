#!/usr/bin/env bash
# P2PRemote 发布脚本：构建单一 win-x64 单文件自包含 exe → 输出 SHA-256 → 打 tag v<Version> →
# 按 git 变更生成 Release 说明 → 上传 GitHub Release（也支持 --build-only 仅本地发布基线包）。
#
# 版本号唯一来源：src/P2PRemote.App/P2PRemote.App.csproj 的 <Version>（dotnet msbuild -getProperty:Version）。
# 上传凭据：需要 GH_TOKEN 或 GITHUB_TOKEN（GitHub repo / contents:write 权限）；缺失时明确失败并列出所需环境变量，
# 不会伪装上传成功。tag 推送优先使用部署密钥 ~/.ssh/p2premote_deploy（P2P_RELEASE_SSH_KEY 可覆盖），脚本不打印密钥内容。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
APP_PROJECT="$ROOT/src/P2PRemote.App/P2PRemote.App.csproj"
RID="win-x64"
REPO_SLUG="${P2P_RELEASE_REPO:-Fyanming/P2PRemote}"
SSH_KEY="${P2P_RELEASE_SSH_KEY:-${HOME:-}/.ssh/p2premote_deploy}"
SSH_PROXY="${P2P_RELEASE_SSH_PROXY:-}"

SKIP_BUILD=0
SKIP_TAG=0
SKIP_UPLOAD=0
ALLOW_DIRTY=0
FROM_TAG=""

usage() {
  cat <<'EOF'
用法: scripts/release/release.sh [选项]

选项:
  --build-only          仅构建本地发布基线包并生成说明/SHA-256（等价 --skip-tag --skip-upload）
  --skip-build          跳过构建，复用已有 artifacts/release/v<Version>/win-x64 产物
  --skip-tag            不创建/推送 git tag
  --skip-upload         不上传 GitHub Release
  --from-tag <tag>      指定生成 Release 说明的起始 tag（默认取 HEAD 可达的最近 v* tag，排除当前版本 tag）
  --allow-dirty         允许工作区不干净时打 tag（默认拒绝；--build-only 不禁用脏工作区）
  -h, --help            显示帮助

环境变量:
  GH_TOKEN / GITHUB_TOKEN   GitHub Release 上传凭据（需 repo / contents:write 权限）
  P2P_RELEASE_REPO          仓库 slug（默认 Fyanming/P2PRemote）
  P2P_RELEASE_SSH_KEY       tag 推送部署密钥路径（默认 ~/.ssh/p2premote_deploy）
  P2P_RELEASE_SSH_PROXY     可选 SSH ProxyCommand（如 "python3 /path/connect-proxy.py %h %p"）
  P2P_RELEASE_GIT_URL       可选 tag 推送地址（默认用部署密钥时 ssh://git@github.com/<repo>.git，否则 git push origin）
  P2P_RELEASE_TARGET_BRANCH Release 目标分支（默认 main）
  P2P_RELEASE_PUSH_BRANCH  是否同时推送目标分支（默认 1；设为 0 仅推 tag）

产物固定命名:
  artifacts/release/v<Version>/win-x64/P2PRemote.App-<Version>-win-x64.exe
  artifacts/release/v<Version>/win-x64/P2PRemote.App-<Version>-win-x64.exe.sha256
  artifacts/release/v<Version>/win-x64/release-notes.md
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --build-only) SKIP_TAG=1; SKIP_UPLOAD=1 ;;
    --skip-build) SKIP_BUILD=1 ;;
    --skip-tag) SKIP_TAG=1 ;;
    --skip-upload) SKIP_UPLOAD=1 ;;
    --allow-dirty) ALLOW_DIRTY=1 ;;
    --from-tag)
      [[ $# -ge 2 ]] || { echo "错误: --from-tag 需要参数" >&2; exit 2; }
      FROM_TAG="$2"; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "错误: 未知参数 $1" >&2; usage >&2; exit 2 ;;
  esac
  shift
done

fail() {
  echo "错误: $*" >&2
  exit 1
}

require_cmd() {
  command -v "$1" >/dev/null 2>&1 || fail "缺少命令 $1"
}

require_cmd dotnet
require_cmd git

# 版本号只从 App csproj 读取；同时拒绝 Directory.Build.props 再次定义 Version
if grep -Eq '<Version>[^<]+</Version>' "$ROOT/Directory.Build.props" 2>/dev/null; then
  fail "Directory.Build.props 不允许再定义 <Version>；版本号唯一来源必须是 src/P2PRemote.App/P2PRemote.App.csproj"
fi
VERSION="$(dotnet msbuild "$APP_PROJECT" -getProperty:Version -nologo | tr -d '\r' | tail -n1 | tr -d '[:space:]')"
[[ -n "$VERSION" ]] || fail "无法从 App csproj 读取 Version"
if ! [[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$ ]]; then
  fail "App csproj Version 非 SemVer: $VERSION"
fi
if grep -q 'P2PRemote.App.Version' "$APP_PROJECT"; then
  :
else
  fail "App csproj 缺少 AssemblyMetadata P2PRemote.App.Version 注入（更新器版本读取依赖）"
fi

TAG="v${VERSION}"
TARGET_BRANCH="${P2P_RELEASE_TARGET_BRANCH:-main}"
PUSH_BRANCH="${P2P_RELEASE_PUSH_BRANCH:-1}"
OUT_DIR="$ROOT/artifacts/release/v${VERSION}/${RID}"
PUBLISH_TMP="$OUT_DIR/.publish-tmp"
ARTIFACT_NAME="P2PRemote.App-${VERSION}-${RID}.exe"
ARTIFACT="$OUT_DIR/$ARTIFACT_NAME"
SHA_FILE="$OUT_DIR/${ARTIFACT_NAME}.sha256"
NOTES_FILE="$OUT_DIR/release-notes.md"

echo "==> 版本号(来自 App csproj): $VERSION"
echo "==> Tag: $TAG"
echo "==> 产物目录: $OUT_DIR"

if [[ "$SKIP_BUILD" -eq 0 ]]; then
  mkdir -p "$OUT_DIR"
  rm -rf "$PUBLISH_TMP"
  echo "==> dotnet publish（win-x64 自包含单文件 PublishSingleFile=true，压缩、无 pdb）"
  dotnet publish "$APP_PROJECT" -c Release -r "$RID" --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -o "$PUBLISH_TMP"
  [[ -f "$PUBLISH_TMP/P2PRemote.App.exe" ]] || fail "发布输出缺少 P2PRemote.App.exe（单文件发布失败）"
  shopt -s nullglob
  extra_files=()
  for f in "$PUBLISH_TMP"/*; do
    base="$(basename "$f")"
    if [[ "$base" != "P2PRemote.App.exe" ]]; then
      extra_files+=("$base")
    fi
  done
  if [[ ${#extra_files[@]} -gt 0 ]]; then
    fail "单文件发布输出包含额外文件: ${extra_files[*]}（期望仅 P2PRemote.App.exe）"
  fi
  rm -f "$ARTIFACT" "$SHA_FILE"
  mv "$PUBLISH_TMP/P2PRemote.App.exe" "$ARTIFACT"
  rm -rf "$PUBLISH_TMP"
else
  echo "==> 跳过构建（--skip-build）"
  [[ -f "$ARTIFACT" ]] || fail "缺少已有产物: $ARTIFACT"
fi

[[ -f "$ARTIFACT" ]] || fail "产物不存在: $ARTIFACT"
SIZE_BYTES="$(wc -c < "$ARTIFACT" | tr -d '[:space:]')"
if command -v sha256sum >/dev/null 2>&1; then
  SHA256="$(sha256sum "$ARTIFACT" | awk '{print $1}')"
else
  SHA256="$(shasum -a 256 "$ARTIFACT" | awk '{print $1}')"
fi
printf '%s  %s\n' "$SHA256" "$ARTIFACT_NAME" > "$SHA_FILE"
echo "==> 产物: $ARTIFACT"
echo "==> 大小: ${SIZE_BYTES} bytes"
echo "==> SHA-256: ${SHA256}"
echo "==> 校验文件: $SHA_FILE"

# ===== Release 说明（按提交类型分组） =====
HEAD_COMMIT="$(git -C "$ROOT" rev-parse HEAD)"
RESOLVED_FROM_TAG="$FROM_TAG"
if [[ -z "$RESOLVED_FROM_TAG" ]]; then
  while IFS= read -r candidate; do
    [[ -n "$candidate" ]] || continue
    if [[ "$candidate" == "$TAG" ]]; then
      continue
    fi
    if git -C "$ROOT" merge-base --is-ancestor "$candidate" HEAD 2>/dev/null; then
      RESOLVED_FROM_TAG="$candidate"
      break
    fi
  done < <(git -C "$ROOT" tag --list 'v*' --sort=-version:refname)
fi
if [[ -n "$RESOLVED_FROM_TAG" ]]; then
  LOG_RANGE="${RESOLVED_FROM_TAG}..HEAD"
  COMPARE_URL="https://github.com/${REPO_SLUG}/compare/${RESOLVED_FROM_TAG}...${TAG}"
else
  LOG_RANGE="HEAD"
  COMPARE_URL="https://github.com/${REPO_SLUG}/commits/${TAG}"
fi

declare -a FEAT=() FIX=() PERF=() REFACTOR=() DOCS=() OTHER=()
while IFS=$'\t' read -r short_hash subject; do
  [[ -n "${subject:-}" ]] || continue
  entry="- ${subject} (${short_hash})"
  case "$subject" in
    feat:*|feat\(*\)*:*|feat\(*\)!*:*) FEAT+=("$entry") ;;
    fix:*|fix\(*\)*:*|fix\(*\)!*:*) FIX+=("$entry") ;;
    perf:*|perf\(*\)*:*|perf\(*\)!*:*) PERF+=("$entry") ;;
    refactor:*|refactor\(*\)*:*|refactor\(*\)!*:*) REFACTOR+=("$entry") ;;
    docs:*|docs\(*\)*:*|docs\(*\)!*:*) DOCS+=("$entry") ;;
    *) OTHER+=("$entry") ;;
  esac
done < <(git -C "$ROOT" log --no-merges --format='%h%x09%s' "$LOG_RANGE" 2>/dev/null || true)

{
  echo "# P2PRemote ${TAG}"
  echo
  echo "- 版本: \`${VERSION}\`"
  echo "- 平台: \`${RID}\`（自包含单文件 exe，PublishSingleFile + IncludeNativeLibrariesForSelfExtract + EnableCompressionInSingleFile）"
  echo "- 提交: \`${HEAD_COMMIT}\`"
  echo "- 对比: ${COMPARE_URL}"
  echo
  echo "## 变更说明"
  echo
  emit_group() {
    local title="$1"; shift
    local items=("$@")
    if [[ ${#items[@]} -eq 0 ]]; then return; fi
    echo "### ${title}"
    echo
    for item in "${items[@]}"; do echo "${item}"; done
    echo
  }
  emit_group "新功能" "${FEAT[@]}"
  emit_group "修复" "${FIX[@]}"
  emit_group "性能" "${PERF[@]}"
  emit_group "重构" "${REFACTOR[@]}"
  emit_group "文档" "${DOCS[@]}"
  emit_group "其他" "${OTHER[@]}"
  echo "## 发布产物"
  echo
  echo "- 文件名: \`${ARTIFACT_NAME}\`"
  echo "- 大小: \`${SIZE_BYTES}\` bytes"
  echo "- SHA-256: \`${SHA256}\`"
  echo "- 说明: 更新器按此 SHA-256 校验安装包；清单需另附 Ed25519 签名与 \`expires_at\`。"
} > "$NOTES_FILE"
echo "==> Release 说明: $NOTES_FILE"

# ===== 打 tag 并推送 =====
push_tag() {
  local push_url="${P2P_RELEASE_GIT_URL:-}"
  local push_remote_url=""
  if [[ -n "$push_url" ]]; then
    push_remote_url="$push_url"
  elif [[ -f "$SSH_KEY" ]]; then
    push_remote_url="ssh://git@github.com/${REPO_SLUG}.git"
    local ssh_cmd="ssh -i ${SSH_KEY} -o IdentitiesOnly=yes -o StrictHostKeyChecking=accept-new"
    if [[ -n "$SSH_PROXY" ]]; then
      ssh_cmd+=" -o ProxyCommand='${SSH_PROXY}'"
    fi
    export GIT_SSH_COMMAND="$ssh_cmd"
  else
    push_remote_url="origin"
  fi
  local refspecs=()
  if [[ "$PUSH_BRANCH" == "1" ]]; then
    refspecs+=("HEAD:refs/heads/${TARGET_BRANCH}")
  fi
  refspecs+=("refs/tags/${TAG}")
  echo "==> 推送 ${refspecs[*]}（仓库 ${REPO_SLUG}；部署密钥内容不输出）"
  if ! git -C "$ROOT" push "$push_remote_url" "${refspecs[@]}"; then
    fail "推送 ${refspecs[*]} 失败（如远端有更新请先 pull --rebase）；请检查部署密钥 ${SSH_KEY} / 网络代理（P2P_RELEASE_SSH_PROXY）/ 仓库权限"
  fi
}

if [[ "$SKIP_TAG" -eq 0 ]]; then
  if [[ -n "$(git -C "$ROOT" status --porcelain)" && "$ALLOW_DIRTY" -eq 0 ]]; then
    fail "工作区不干净，拒绝打发布 tag（请先提交；或显式 --allow-dirty / --skip-tag）"
  fi
  if git -C "$ROOT" rev-parse -q --verify "refs/tags/${TAG}" >/dev/null; then
    existing_tag_commit="$(git -C "$ROOT" rev-list -n1 "$TAG")"
    if [[ "$existing_tag_commit" != "$HEAD_COMMIT" ]]; then
      fail "tag ${TAG} 已存在且指向 ${existing_tag_commit} != HEAD ${HEAD_COMMIT}；禁止移动已发布 tag，请提升版本号"
    fi
    echo "==> 本地 tag ${TAG} 已存在且指向 HEAD，跳过创建"
  else
    git -C "$ROOT" tag -a "$TAG" -m "P2PRemote ${TAG}"
    echo "==> 已创建 annotated tag ${TAG}"
  fi
  push_tag
else
  echo "==> 跳过 tag 创建/推送（--skip-tag / --build-only）"
fi

# ===== 上传 GitHub Release =====
if [[ "$SKIP_UPLOAD" -eq 1 ]]; then
  echo "==> 跳过 GitHub Release 上传（--skip-upload / --build-only）；未上传任何资产"
  exit 0
fi

TOKEN="${GH_TOKEN:-${GITHUB_TOKEN:-}}"
if [[ -z "$TOKEN" ]]; then
  cat >&2 <<'EOF'
缺少 GitHub Release 上传凭据，未执行上传（未伪造上传成功）。
请设置以下环境变量之一后重试：
  GH_TOKEN=<GitHub token，需 repo / contents:write 权限>
  GITHUB_TOKEN=<同上>
可选环境变量：
  P2P_RELEASE_REPO=<owner/repo>（默认 Fyanming/P2PRemote）
  P2P_RELEASE_SSH_KEY=<部署密钥路径>（默认 ~/.ssh/p2premote_deploy）
  P2P_RELEASE_SSH_PROXY=<ssh ProxyCommand>（如需代理）
  P2P_RELEASE_TARGET_BRANCH=<Release 目标分支>（默认 main）
  P2P_RELEASE_PUSH_BRANCH=0|1（默认 1：同时推送目标分支）
EOF
  exit 1
fi

PRERELEASE_ARGS=()
if [[ "$VERSION" == *-* ]]; then
  PRERELEASE_ARGS+=(--prerelease)
fi

if command -v gh >/dev/null 2>&1; then
  echo "==> 使用 gh 上传 GitHub Release ${TAG}"
  GH_TOKEN="$TOKEN" gh release create "$TAG" "$ARTIFACT" \
    --repo "$REPO_SLUG" \
    --title "P2PRemote ${TAG}" \
    --notes-file "$NOTES_FILE" \
    --verify-tag \
    "${PRERELEASE_ARGS[@]}"
  # 以 GitHub API 返回为准校验资产存在且大小一致（不伪造成功）
  asset_info="$(GH_TOKEN="$TOKEN" gh release view "$TAG" --repo "$REPO_SLUG" --json assets,url --jq '.url as $u | .assets[] | select(.name == "'"$ARTIFACT_NAME"'") | [$u, .name, .size] | @tsv')"
  [[ -n "$asset_info" ]] || fail "上传后未在 GitHub Release 中找到资产 ${ARTIFACT_NAME}"
  IFS=$'\t' read -r release_url uploaded_name uploaded_size <<< "$asset_info"
  [[ "$uploaded_name" == "$ARTIFACT_NAME" ]] || fail "上传资产名不符: $uploaded_name"
  [[ "$uploaded_size" == "$SIZE_BYTES" ]] || fail "上传资产大小不符: 远端 $uploaded_size != 本地 $SIZE_BYTES"
  echo "==> GitHub Release 上传成功: ${release_url}"
  echo "==> 已确认远端资产: ${uploaded_name} (${uploaded_size} bytes)"
else
  require_cmd curl
  require_cmd python3
  echo "==> 未找到 gh，使用 GitHub REST API 上传 Release ${TAG}"
  notes_body="$(cat "$NOTES_FILE")"
  payload="$(NOTES_BODY="$notes_body" TAG="$TAG" TARGET="$TARGET_BRANCH" PRERELEASE="$([[ ${#PRERELEASE_ARGS[@]} -gt 0 ]] && echo true || echo false)" python3 - <<'PY'
import json, os
print(json.dumps({
    "tag_name": os.environ["TAG"],
    "target_commitish": os.environ["TARGET"],
    "name": "P2PRemote " + os.environ["TAG"],
    "body": os.environ["NOTES_BODY"],
    "draft": False,
    "prerelease": os.environ["PRERELEASE"] == "true",
}))
PY
)"
  response_file="$(mktemp)"
  trap 'rm -f "$response_file"' EXIT
  http_code="$(curl -sS -o "$response_file" -w '%{http_code}' \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Accept: application/vnd.github+json" \
    -H "X-GitHub-Api-Version: 2022-11-28" \
    -X POST "https://api.github.com/repos/${REPO_SLUG}/releases" \
    -d "$payload")"
  [[ "$http_code" == "201" ]] || fail "创建 GitHub Release 失败 HTTP ${http_code}: $(cat "$response_file")"
  read -r release_url upload_url < <(python3 - "$response_file" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
print(d.get("html_url", ""), d.get("upload_url", ""))
PY
)
  [[ -n "$upload_url" ]] || fail "GitHub Release 响应缺少 upload_url"
  upload_url="${upload_url%%\{*}"
  upload_resp="$(mktemp)"
  upload_code="$(curl -sS -o "$upload_resp" -w '%{http_code}' \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Accept: application/vnd.github+json" \
    -H "Content-Type: application/octet-stream" \
    -X POST "${upload_url}?name=${ARTIFACT_NAME}" \
    --data-binary @"$ARTIFACT")"
  if [[ "$upload_code" != "201" ]]; then
    rm -f "$upload_resp"
    fail "上传资产失败 HTTP ${upload_code}: $(cat "$upload_resp")"
  fi
  uploaded_size="$(python3 - "$upload_resp" <<'PY'
import json, sys
print(json.load(open(sys.argv[1])).get("size", ""))
PY
)"
  rm -f "$upload_resp"
  [[ "$uploaded_size" == "$SIZE_BYTES" ]] || fail "上传资产大小不符: 远端 $uploaded_size != 本地 $SIZE_BYTES"
  echo "==> GitHub Release 上传成功: ${release_url}"
  echo "==> 已确认远端资产: ${ARTIFACT_NAME} (${uploaded_size} bytes)"
fi
