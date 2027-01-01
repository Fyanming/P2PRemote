#!/usr/bin/env node
/**
 * P2PRemote 更新服务 — 新版本一键发布 + 版本轮换
 *
 * 用法（在更新服务器 8.163.29.60 上，管理员权限不需要，node 直接跑）：
 *   node apply-new-release.js \
 *     --channel stable --platform win-x64 --version 0.2.8 \
 *     --file C:\path\to\P2PRemote.App-0.2.8-win-x64.exe \
 *     --notes-file notes.md            # 或 --notes "文本"
 *
 * 行为（发布契约：服务器只保留最新版 + 上一版回退）：
 *   1. 备份 update-config.json 到 backup\update-config-<ts>.json
 *   2. 计算 sha256/size，复制 exe 到 packages\<release_id>\
 *   3. 新版本条目插入 channels[c].releases 头部（active=true, percent 灰度，默认 100）
 *   4. 该 channel 只保留两个条目：新版本（active）+ 上一版（自动置 active=false 作为回退）
 *   5. 物理删除被移除条目的 packages 目录（严格白名单：目录名必须来自被移除条目的 file 字段）
 *   6. 校验 config（结构自检）后写回；服务约 1 秒热加载，无需重启
 *
 * 退出码：0 成功；非 0 失败（失败时不动现有 config）。
 */
'use strict';
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

const ROOT = process.env.P2P_UPDATE_ROOT || 'C:\\p2p-update';
const CONFIG = path.join(ROOT, 'update-config.json');
const PACKAGES = path.join(ROOT, 'packages');
const BACKUP = path.join(ROOT, 'backup');

function parseArgs(argv) {
  const a = { percent: 100, keep: 2, mandatory: false };
  for (let i = 2; i < argv.length; i++) {
    const k = argv[i];
    if (k === '--channel') a.channel = argv[++i];
    else if (k === '--platform') a.platform = argv[++i];
    else if (k === '--version') a.version = argv[++i];
    else if (k === '--file') a.file = argv[++i];
    else if (k === '--notes') a.notes = argv[++i];
    else if (k === '--notes-file') a.notesFile = argv[++i];
    else if (k === '--percent') a.percent = Number(argv[++i]);
    else if (k === '--keep') a.keep = Number(argv[++i]);
    else if (k === '--mandatory') a.mandatory = argv[++i] === '1' || argv[++i] === 'true';
    else if (k === '--help' || k === '-h') a.help = true;
    else { console.error('未知参数: ' + k); process.exit(2); }
  }
  return a;
}

const args = parseArgs(process.argv);
if (args.help || !args.channel || !args.platform || !args.version || !args.file) {
  console.error('用法: node apply-new-release.js --channel stable --platform win-x64 --version 0.2.8 --file <exe路径> [--notes-file f.md | --notes "文本"] [--percent 100] [--keep 2] [--mandatory 0]');
  process.exit(args.help ? 0 : 2);
}
const SEMVER = /^\d+\.\d+\.\d+$/;
if (!SEMVER.test(args.version)) { console.error('版本号必须是 SemVer: ' + args.version); process.exit(2); }
if (!fs.existsSync(args.file)) { console.error('发布文件不存在: ' + args.file); process.exit(2); }

const releaseId = `${args.platform}-${args.channel}-${args.version}`;
const fileName = `P2PRemote.App-${args.version}-${args.platform}.exe`;
const destDir = path.join(PACKAGES, releaseId);
const destFile = path.join(destDir, fileName);

const log = (m) => console.log('[apply-release] ' + m);

// ---------- 1. 备份 config ----------
fs.mkdirSync(BACKUP, { recursive: true });
const ts = new Date().toISOString().replace(/[:.]/g, '-');
const backupPath = path.join(BACKUP, `update-config-${ts}.json`);
if (fs.existsSync(CONFIG)) fs.copyFileSync(CONFIG, backupPath);
log('config 已备份: ' + backupPath);

// ---------- 2. 校验 config 结构 ----------
const cfg = JSON.parse(fs.readFileSync(CONFIG, 'utf8'));
if (!cfg.channels || !cfg.channels[args.channel]) {
  console.error(`config 缺少 channel: ${args.channel}`); process.exit(1);
}
const channel = cfg.channels[args.channel];
if (!Array.isArray(channel.releases)) { console.error('releases 不是数组'); process.exit(1); }
if (typeof channel.salt !== 'string' || !channel.salt) { console.error('channel.salt 缺失'); process.exit(1); }

// ---------- 3. 复制发布文件 ----------
fs.mkdirSync(destDir, { recursive: true });
fs.copyFileSync(args.file, destFile);
const stat = fs.statSync(destFile);
const sha256 = crypto.createHash('sha256').update(fs.readFileSync(destFile)).digest('hex');
log(`发布文件就绪: ${destFile} (${stat.size} bytes)`);

// ---------- 4. 组装新条目 ----------
let notes = args.notes || '';
if (args.notesFile) notes = fs.readFileSync(args.notesFile, 'utf8');
const entry = {
  release_id: releaseId,
  platform: args.platform,
  version: args.version,
  published_at: new Date().toISOString().replace(/\.\d+Z$/, 'Z'),
  download_url: `${cfg.service.public_base_url}/download/${releaseId}/${fileName}`,
  file: `${releaseId}/${fileName}`,
  size_bytes: stat.size,
  sha256: sha256,
  notes: notes,
  mandatory: !!args.mandatory,
  active: true,
  rollout: { mode: 'percent', deny_install_ids: [], percent: args.percent },
};

// 新版本原位更新或头部插入
const idx = channel.releases.findIndex((r) => r.release_id === releaseId);
if (idx >= 0) {
  channel.releases[idx] = entry;
  log(`同版本条目已存在，原位更新: ${releaseId}`);
} else {
  channel.releases.unshift(entry);
  log('新版本条目已插入头部');
}

// ---------- 5. 版本轮换：保留新版本 + (keep-1) 个旧版本作为回退 ----------
const removed = [];
if (channel.releases.length > args.keep) {
  const removedEntries = channel.releases.splice(args.keep);
  for (const r of removedEntries) {
    if (r.file) {
      const dir = String(r.file).split('/')[0];
      // 白名单校验：目录名必须与 release_id 命名规则一致，且绝不等于保留条目的目录
      const keepDirs = channel.releases.map((x) => String(x.file || '').split('/')[0]);
      if (/^[A-Za-z0-9._-]+$/.test(dir) && dir && !keepDirs.includes(dir) && dir !== releaseId) {
        removed.push(dir);
      }
    }
  }
  log(`版本轮换: 保留 ${channel.releases.map((r) => r.version).join(', ')}；移除条目 ${removedEntries.map((r) => r.release_id).join(', ') || '无'}`);
}

// 上一版（第二个条目）自动置 active=false，作为回退目标
for (let i = 1; i < channel.releases.length; i++) {
  if (channel.releases[i].active !== false) {
    channel.releases[i].active = false;
    log(`回退版本置停用: ${channel.releases[i].release_id}`);
  }
}

// ---------- 6. 物理删除被移除的包目录 ----------
for (const dir of removed) {
  const full = path.join(PACKAGES, dir);
  if (fs.existsSync(full)) {
    fs.rmSync(full, { recursive: true, force: true });
    log('已删除包目录: ' + dir);
  }
}

// ---------- 7. 结构自检后写回 ----------
for (const ch of Object.keys(cfg.channels)) {
  for (const r of cfg.channels[ch].releases) {
    if (!SEMVER.test(r.version)) { console.error('自检失败: 非法版本号 ' + r.version); process.exit(1); }
    if (!/^[a-f0-9]{64}$/.test(r.sha256)) { console.error('自检失败: 非法 sha256 ' + r.release_id); process.exit(1); }
  }
}
fs.writeFileSync(CONFIG, JSON.stringify(cfg, null, 2) + '\n', 'utf8');
log('config 已写回，服务热加载约 1 秒生效');

console.log('\n=== 发布完成 ===');
console.log(`最新版本: ${args.version} (${releaseId}) 灰度 ${args.percent}%`);
console.log(`保留条目: ${channel.releases.map((r) => `${r.version}(active=${r.active})`).join(', ')}`);
