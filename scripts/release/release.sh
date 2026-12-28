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
ALLOW_UNTAGGED=0
BUILD_ONLY=0
SAW_SKIP_TAG=0
FROM_TAG=""

usage() {
  cat <<'EOF'
用法: scripts/release/release.sh [选项]

选项:
  --build-only          仅构建本地发布基线包并生成说明/SHA-256（不创建 tag、不上传；不做发布一致性/远端校验）
  --skip-build          跳过构建，复用已有 artifacts/release/v<Version>/win-x64 产物（仍须通过 tag/产物/清单一致校验）
  --allow-untagged      显式允许不创建/推送 git tag（不能与上传同时使用；单独 --skip-tag 会被拒绝）
  --skip-upload         不上传 GitHub Release（仍会创建/推送 tag 并校验一致性）
  --from-tag <tag>      指定生成 Release 说明的起始 tag（默认取 HEAD 可达的最近 v* tag，排除当前版本 tag）
  --allow-dirty         允许工作区不干净时继续（默认拒绝脏工作区，包括 --build-only）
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
    --build-only) SKIP_TAG=1; SKIP_UPLOAD=1; BUILD_ONLY=1 ;;
    --skip-build) SKIP_BUILD=1 ;;
    --skip-tag) SKIP_TAG=1; SAW_SKIP_TAG=1 ;;
    --allow-untagged) SKIP_TAG=1; ALLOW_UNTAGGED=1 ;;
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

if [[ "$SAW_SKIP_TAG" -eq 1 && "$ALLOW_UNTAGGED" -eq 0 && "$BUILD_ONLY" -eq 0 ]]; then
  echo "错误: --skip-tag 不允许静默跳过 tag；仅本地构建请使用 --build-only，明确接受无 tag 必须显式传 --allow-untagged（且不能上传）" >&2
  exit 2
fi
if [[ "$SKIP_TAG" -eq 1 && "$SKIP_UPLOAD" -eq 0 ]]; then
  echo "错误: 不上传 tag 不能上传 GitHub Release（请去掉 --allow-untagged，或使用 --build-only）" >&2
  exit 2
fi

require_cmd dotnet
require_cmd git
WORK_TMP="$(mktemp -d)"
trap 'rm -rf "$WORK_TMP"' EXIT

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

# tag 与 HEAD 一致性：版本号对应 tag 已存在时必须指向当前 HEAD（禁止同版本重发/移动 tag）。
if git -C "$ROOT" rev-parse -q --verify "refs/tags/${TAG}" >/dev/null; then
  early_tag_commit="$(git -C "$ROOT" rev-list -n1 "$TAG")"
  early_head="$(git -C "$ROOT" rev-parse HEAD)"
  if [[ "$early_tag_commit" != "$early_head" ]]; then
    fail "tag ${TAG} 已存在且指向 ${early_tag_commit} != HEAD ${early_head}；禁止重发同版本，请先提升 App csproj 版本号"
  fi
fi

# 默认拒绝脏工作区（包括 --build-only）；必须显式 --allow-dirty。
if [[ "$ALLOW_DIRTY" -eq 0 ]] && [[ -n "$(git -C "$ROOT" status --porcelain)" ]]; then
  fail "工作区不干净，拒绝发布/构建（请先提交；或显式传 --allow-dirty）"
fi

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
sha256_of() {
  local file="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$file" | awk '{print $1}'
  else
    shasum -a 256 "$file" | awk '{print $1}'
  fi
}
SIZE_BYTES="$(wc -c < "$ARTIFACT" | tr -d '[:space:]')"
SHA256="$(sha256_of "$ARTIFACT")"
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

# ===== 一致性校验：版本/tag/产物/说明/SHA-256 清单必须互相一致 =====
verify_release_consistency() {
  local require_tag="$1"
  [[ "$TAG" == "v${VERSION}" ]] || fail "tag 与版本号不一致: $TAG != v$VERSION"
  [[ "$(basename "$ARTIFACT")" == "$ARTIFACT_NAME" ]] || fail "产物文件名与版本不一致: $(basename "$ARTIFACT") != $ARTIFACT_NAME"
  [[ -f "$ARTIFACT" ]] || fail "产物不存在: $ARTIFACT"
  local actual_size actual_sha
  actual_size="$(wc -c < "$ARTIFACT" | tr -d '[:space:]')"
  actual_sha="$(sha256_of "$ARTIFACT")"
  [[ "$actual_size" == "$SIZE_BYTES" ]] || fail "产物大小与记录不一致: $actual_size != $SIZE_BYTES"
  [[ "$actual_sha" == "$SHA256" ]] || fail "产物 SHA-256 与记录不一致: $actual_sha != $SHA256"
  [[ -f "$SHA_FILE" ]] || fail "缺少 SHA-256 清单: $SHA_FILE"
  local sha_line expected_line
  sha_line="$(tr -d '\r\n' < "$SHA_FILE")"
  expected_line="${SHA256}  ${ARTIFACT_NAME}"
  [[ "$sha_line" == "$expected_line" ]] || fail "SHA-256 清单内容不一致: '$sha_line' != '$expected_line'"
  [[ -f "$NOTES_FILE" ]] || fail "缺少 Release 说明: $NOTES_FILE"
  grep -Fq -- "# P2PRemote ${TAG}" "$NOTES_FILE" || fail "Release 说明版本标题不一致"
  grep -Fq -- '- 版本: `'"${VERSION}"'`' "$NOTES_FILE" || fail "Release 说明版本字段不一致"
  grep -Fq -- '- 提交: `'"${HEAD_COMMIT}"'`' "$NOTES_FILE" || fail "Release 说明提交字段与 HEAD 不一致"
  grep -Fq -- '- 文件名: `'"${ARTIFACT_NAME}"'`' "$NOTES_FILE" || fail "Release 说明产物名不一致"
  grep -Fq -- '- 大小: `'"${SIZE_BYTES}"'` bytes' "$NOTES_FILE" || fail "Release 说明大小字段不一致"
  grep -Fq -- '- SHA-256: `'"${SHA256}"'`' "$NOTES_FILE" || fail "Release 说明 SHA-256 字段不一致"
  if git -C "$ROOT" rev-parse -q --verify "refs/tags/${TAG}" >/dev/null; then
    local tag_commit
    tag_commit="$(git -C "$ROOT" rev-list -n1 "$TAG")"
    [[ "$tag_commit" == "$HEAD_COMMIT" ]] || fail "tag ${TAG} 指向 ${tag_commit} != HEAD ${HEAD_COMMIT}，禁止发布不一致产物"
  elif [[ "$require_tag" == "1" ]]; then
    fail "发布要求本地 tag ${TAG} 存在且指向 HEAD"
  fi
  echo "==> 一致性校验通过: tag=${TAG} version=${VERSION} artifact=${ARTIFACT_NAME} size=${SIZE_BYTES} sha256=${SHA256}"
}

# 上传后从 GitHub 下载远端资产并校验大小 + SHA-256（不只校验 size）。
verify_remote_asset() {
  local api_url="$1" digest="$2"
  require_cmd curl
  [[ -n "$api_url" ]] || fail "无法确定远端资产 API 地址，拒绝声明上传成功"
  if [[ -n "$digest" && "$digest" != "-" && "$digest" != "sha256:${SHA256}" ]]; then
    fail "远端资产 digest 与本地 SHA-256 不一致: $digest"
  fi
  local body="$WORK_TMP/remote-asset.bin" headers="$WORK_TMP/remote-asset.headers"
  local code location remote_size remote_sha
  code="$(curl -sS -D "$headers" -o "$body" -w '%{http_code}' \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Accept: application/octet-stream" \
    "$api_url")" || fail "下载远端资产失败（网络/凭据错误），无法校验 SHA-256"
  if [[ "$code" == "301" || "$code" == "302" || "$code" == "303" || "$code" == "307" || "$code" == "308" ]]; then
    location="$(tr -d '\r' < "$headers" | awk 'tolower($1)=="location:"{print $2; exit}')"
    [[ -n "$location" ]] || fail "远端资产重定向缺少 Location，无法校验 SHA-256"
    rm -f "$body"
    curl -fsSL -o "$body" "$location" || fail "下载远端资产重定向内容失败，无法校验 SHA-256"
  elif [[ "$code" != "200" ]]; then
    fail "下载远端资产失败 HTTP ${code}，无法校验 SHA-256"
  fi
  remote_size="$(wc -c < "$body" | tr -d '[:space:]')"
  [[ "$remote_size" == "$SIZE_BYTES" ]] || fail "远端资产大小不符: 远端 $remote_size != 本地 $SIZE_BYTES"
  remote_sha="$(sha256_of "$body")"
  [[ "$remote_sha" == "$SHA256" ]] || fail "远端资产 SHA-256 不符: 远端 $remote_sha != 本地 $SHA256"
  echo "==> 远端资产大小与 SHA-256 校验通过: ${remote_size} bytes ${remote_sha}"
}

if [[ "$BUILD_ONLY" -eq 0 ]]; then
  verify_release_consistency 0
else
  # build-only 也校验已有 tag（若存在）与产物/说明一致，但允许尚未打 tag。
  verify_release_consistency 0
fi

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
  # 打/推 tag 后再次校验 tag 与产物/说明一致（防止并发移动 tag 或 HEAD 变化）。
  verify_release_consistency 1
else
  echo "==> 跳过 tag 创建/推送（--build-only / --allow-untagged）"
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
require_cmd python3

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
  # 以 GitHub API 为准：资产存在、名称/大小/摘要一致，并下载远端资产回读 SHA-256（不伪造成功）
  release_json="$(GH_TOKEN="$TOKEN" gh api "repos/${REPO_SLUG}/releases/tags/${TAG}")" || fail "无法查询 GitHub Release ${TAG}"
  release_url="$(printf '%s' "$release_json" | python3 -c 'import json,sys; print(json.load(sys.stdin).get("html_url",""))' 2>/dev/null || true)"
  asset_info="$(printf '%s' "$release_json" | python3 -c '
import json, sys
name = sys.argv[1]
d = json.load(sys.stdin)
for a in d.get("assets", []):
    if a.get("name") == name:
        print("\t".join([str(a.get("id", "")), a.get("name", ""), str(a.get("size", "")), a.get("digest") or "-", a.get("url") or ""]))
        break
' "$ARTIFACT_NAME")"
  [[ -n "$asset_info" ]] || fail "上传后未在 GitHub Release 中找到资产 ${ARTIFACT_NAME}"
  IFS=$'\t' read -r asset_id uploaded_name uploaded_size asset_digest asset_api_url <<< "$asset_info"
  [[ "$uploaded_name" == "$ARTIFACT_NAME" ]] || fail "上传资产名不符: $uploaded_name"
  [[ "$uploaded_size" == "$SIZE_BYTES" ]] || fail "上传资产大小不符: 远端 $uploaded_size != 本地 $SIZE_BYTES"
  # 优先用 API asset url；缺失时按 id 构造
  if [[ -z "$asset_api_url" && -n "$asset_id" ]]; then
    asset_api_url="https://api.github.com/repos/${REPO_SLUG}/releases/assets/${asset_id}"
  fi
  verify_remote_asset "$asset_api_url" "$asset_digest"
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
  response_file="$WORK_TMP/release-create.json"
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
  upload_resp="$WORK_TMP/upload-response.json"
  upload_code="$(curl -sS -o "$upload_resp" -w '%{http_code}' \
    -H "Authorization: Bearer ${TOKEN}" \
    -H "Accept: application/vnd.github+json" \
    -H "Content-Type: application/octet-stream" \
    -X POST "${upload_url}?name=${ARTIFACT_NAME}" \
    --data-binary @"$ARTIFACT")"
  if [[ "$upload_code" != "201" ]]; then
    fail "上传资产失败 HTTP ${upload_code}: $(cat "$upload_resp")"
  fi
  read -r uploaded_size asset_api_url asset_digest < <(python3 - "$upload_resp" <<'PY'
import json, sys
d = json.load(open(sys.argv[1]))
print(d.get("size", ""), d.get("url", ""), d.get("digest") or "-")
PY
)
  [[ "$uploaded_size" == "$SIZE_BYTES" ]] || fail "上传资产大小不符: 远端 $uploaded_size != 本地 $SIZE_BYTES"
  verify_remote_asset "$asset_api_url" "$asset_digest"
  echo "==> GitHub Release 上传成功: ${release_url}"
  echo "==> 已确认远端资产: ${ARTIFACT_NAME} (${uploaded_size} bytes)"
fi
