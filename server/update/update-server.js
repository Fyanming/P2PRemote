// P2PRemote 更新清单服务 (UpdateServer)
// 独立 HTTPS 服务，纯 Node.js 标准库零依赖；不触碰 Auth/Relay/Punch。
// 端点：
//   GET /api/update/manifest?install_id=<uuid>&channel=<channel>&platform=win-x64&current_version=<ver>
//   GET /api/update/health
//   GET /download/<release_id>/<filename>
// 响应头 X-P2P-Signature 对「原样发送的响应体字节」做 Ed25519 签名，避免 canonical 化分歧。
// 配置默认同目录 update-config.json，可由环境变量 P2P_UPDATE_CONFIG 覆盖；变更后自动热加载，校验失败保留旧配置。
'use strict';

const https = require('https');
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

// ---------- 常量 ----------
const CONFIG_FILE = path.resolve(process.env.P2P_UPDATE_CONFIG || path.join(__dirname, 'update-config.json'));
const CONFIG_DIR = path.dirname(CONFIG_FILE);
const SCHEMA_VERSION = 1;
const MAX_SIZE_BYTES = 512 * 1024 * 1024;
const MAX_NOTES_BYTES = 16 * 1024;
const MAX_URL_LEN = 2048;
const RATE_WINDOW_MS = 60 * 1000;
const VALID_PLATFORMS = new Set(['win-x64']);

let state = null; // 当前生效配置（含解析后的密钥/发布索引）
let lastConfigSig = null;
let lastReloadErrorSig = null;
let rateMaxOverride = null;
if (process.env.P2P_UPDATE_RATE_MAX !== undefined) {
  const n = Number(process.env.P2P_UPDATE_RATE_MAX);
  if (Number.isInteger(n) && n > 0) rateMaxOverride = n;
}
let deviceRateMaxOverride = null;
if (process.env.P2P_UPDATE_DEVICE_RATE_MAX !== undefined) {
  const n = Number(process.env.P2P_UPDATE_DEVICE_RATE_MAX);
  if (Number.isInteger(n) && n > 0) deviceRateMaxOverride = n;
}

// ---------- 工具 ----------
function log(msg) {
  const line = `[${new Date().toISOString()}] ${msg}`;
  try { console.log(line); } catch (e) {}
  const logFile = process.env.P2P_UPDATE_LOG || path.join(__dirname, 'logs', 'update.log');
  try {
    fs.mkdirSync(path.dirname(logFile), { recursive: true });
    if (fs.existsSync(logFile) && fs.statSync(logFile).size > 5 * 1024 * 1024) {
      try { fs.renameSync(logFile, logFile + '.old'); } catch (e) {}
    }
    fs.appendFileSync(logFile, line + '\n');
  } catch (e) {}
}

function isPlainObject(v) {
  return v !== null && typeof v === 'object' && !Array.isArray(v);
}

function fail(message) {
  throw new Error(message);
}

// ---------- SemVer 2.0 ----------
function parseSemVer(value) {
  if (typeof value !== 'string') return null;
  const s = value.trim().replace(/^v/i, '');
  const m = /^(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(s);
  if (!m) return null;
  if (m[4] !== undefined) {
    const parts = m[4].split('.');
    for (const p of parts) {
      if (!p || !/^[0-9A-Za-z-]+$/.test(p)) return null;
      if (/^\d+$/.test(p) && p.length > 1 && p[0] === '0') return null;
    }
  }
  return {
    major: Number(m[1]),
    minor: Number(m[2]),
    patch: m[3] !== undefined ? Number(m[3]) : 0,
    prerelease: m[4] !== undefined ? m[4].split('.') : [],
    raw: s,
  };
}

function compareSemVer(a, b) {
  if (a.major !== b.major) return a.major < b.major ? -1 : 1;
  if (a.minor !== b.minor) return a.minor < b.minor ? -1 : 1;
  if (a.patch !== b.patch) return a.patch < b.patch ? -1 : 1;
  const ap = a.prerelease;
  const bp = b.prerelease;
  if (ap.length === 0 && bp.length === 0) return 0;
  if (ap.length === 0) return 1; // 正式版 > 预发布版
  if (bp.length === 0) return -1;
  const len = Math.max(ap.length, bp.length);
  for (let i = 0; i < len; i++) {
    if (i >= ap.length) return -1;
    if (i >= bp.length) return 1;
    const x = ap[i];
    const y = bp[i];
    const xn = /^\d+$/.test(x);
    const yn = /^\d+$/.test(y);
    if (xn && yn) {
      const xv = Number(x);
      const yv = Number(y);
      if (xv !== yv) return xv < yv ? -1 : 1;
    } else if (xn !== yn) {
      return xn ? -1 : 1; // 数字标识符 < 字母标识符
    } else if (x !== y) {
      return x < y ? -1 : 1;
    }
  }
  return 0;
}

// ---------- 配置加载与校验 ----------
function resolveFromConfigDir(p) {
  return path.isAbsolute(p) ? p : path.resolve(CONFIG_DIR, p);
}

function normalizeRollout(raw, ctx) {
  if (raw === undefined || raw === null) {
    return { mode: 'all', percent: 100, allow_install_ids: [], deny_install_ids: [] };
  }
  if (!isPlainObject(raw)) fail(`${ctx}.rollout 必须是对象`);
  const mode = raw.mode === undefined ? 'all' : String(raw.mode).trim().toLowerCase();
  if (!['all', 'percent', 'allowlist', 'none'].includes(mode)) {
    fail(`${ctx}.rollout.mode 非法（允许 all/percent/allowlist/none）`);
  }
  let percent = 0;
  if (mode === 'percent') {
    percent = raw.percent;
    if (typeof percent !== 'number' || !Number.isFinite(percent) || percent < 0 || percent > 100) {
      fail(`${ctx}.rollout.percent 必须是 0..100 的数字`);
    }
  } else if (mode === 'all') {
    percent = 100;
  }
  const allow = raw.allow_install_ids === undefined ? [] : raw.allow_install_ids;
  const deny = raw.deny_install_ids === undefined ? [] : raw.deny_install_ids;
  for (const [name, arr] of [['allow_install_ids', allow], ['deny_install_ids', deny]]) {
    if (!Array.isArray(arr)) fail(`${ctx}.rollout.${name} 必须是数组`);
    for (let i = 0; i < arr.length; i++) {
      if (typeof arr[i] !== 'string' || !arr[i].trim()) fail(`${ctx}.rollout.${name}[${i}] 必须是非空字符串`);
    }
  }
  return {
    mode,
    percent,
    allow_install_ids: allow.map(s => s.trim().toLowerCase()),
    deny_install_ids: deny.map(s => s.trim().toLowerCase()),
  };
}

function loadState() {
  let rawText;
  try {
    rawText = fs.readFileSync(CONFIG_FILE, 'utf8');
  } catch (e) {
    fail(`无法读取配置文件 ${CONFIG_FILE}: ${e.message}`);
  }
  let raw;
  try {
    raw = JSON.parse(rawText);
  } catch (e) {
    fail(`配置文件不是合法 JSON: ${e.message}`);
  }
  if (!isPlainObject(raw)) fail('配置根节点必须是对象');
  if (raw.schema_version !== undefined && raw.schema_version !== 1) fail('配置 schema_version 仅支持 1');

  const svcRaw = raw.service;
  if (!isPlainObject(svcRaw)) fail('缺少 service 对象');
  const service = {
    listen_host: svcRaw.listen_host === undefined ? '0.0.0.0' : String(svcRaw.listen_host),
    port: svcRaw.port === undefined ? 10443 : svcRaw.port,
    public_base_url: svcRaw.public_base_url,
    tls_cert: svcRaw.tls_cert,
    tls_key: svcRaw.tls_key,
    sign_key: svcRaw.sign_key,
    key_id: svcRaw.key_id,
    packages_dir: svcRaw.packages_dir === undefined ? 'packages' : String(svcRaw.packages_dir),
    rate_limit_per_min: svcRaw.rate_limit_per_min === undefined ? 60 : svcRaw.rate_limit_per_min,
    device_rate_limit_per_min: svcRaw.device_rate_limit_per_min === undefined ? 30 : svcRaw.device_rate_limit_per_min,
    manifest_ttl_seconds: svcRaw.manifest_ttl_seconds === undefined ? 300 : svcRaw.manifest_ttl_seconds,
    trust_proxy: svcRaw.trust_proxy === true,
    allowed_platforms: svcRaw.allowed_platforms === undefined ? ['win-x64'] : svcRaw.allowed_platforms,
  };
  if (process.env.P2P_UPDATE_TTL_SECONDS) {
    const ttl = Number(process.env.P2P_UPDATE_TTL_SECONDS);
    if (Number.isInteger(ttl) && ttl > 0 && ttl <= 86400) service.manifest_ttl_seconds = ttl;
  }
  if (process.env.P2P_UPDATE_HOST) service.listen_host = process.env.P2P_UPDATE_HOST;
  if (process.env.P2P_UPDATE_PORT) {
    const p = Number(process.env.P2P_UPDATE_PORT);
    if (Number.isInteger(p) && p > 0 && p < 65536) service.port = p;
  }
  if (!service.listen_host) fail('service.listen_host 不能为空');
  if (!Number.isInteger(service.port) || service.port < 1 || service.port > 65535) fail('service.port 必须是 1..65535 整数');
  if (typeof service.public_base_url !== 'string' || !/^https:\/\//i.test(service.public_base_url)) {
    fail('service.public_base_url 必须为 https:// 地址');
  }
  try {
    const u = new URL(service.public_base_url);
    if (u.protocol !== 'https:' || u.username || u.password) fail('service.public_base_url 非法');
  } catch (e) {
    fail(`service.public_base_url 非法: ${e.message}`);
  }
  for (const field of ['tls_cert', 'tls_key', 'sign_key']) {
    if (typeof service[field] !== 'string' || !service[field].trim()) fail(`service.${field} 必须是非空路径`);
  }
  if (typeof service.key_id !== 'string' || !/^[A-Za-z0-9._-]{1,64}$/.test(service.key_id)) {
    fail('service.key_id 必须是 1..64 位字母/数字/._-');
  }
  if (!Array.isArray(service.allowed_platforms) || service.allowed_platforms.length === 0) {
    fail('service.allowed_platforms 必须是非空数组');
  }
  for (const p of service.allowed_platforms) {
    if (typeof p !== 'string' || !VALID_PLATFORMS.has(p)) fail(`service.allowed_platforms 含不支持的平台: ${p}`);
  }
  const rateMax = rateMaxOverride !== null ? rateMaxOverride : service.rate_limit_per_min;
  if (!Number.isInteger(rateMax) || rateMax < 1 || rateMax > 100000) fail('service.rate_limit_per_min 必须是 1..100000 整数');
  service.rate_limit_per_min = rateMax;
  const deviceRateMax = deviceRateMaxOverride !== null ? deviceRateMaxOverride : service.device_rate_limit_per_min;
  if (!Number.isInteger(deviceRateMax) || deviceRateMax < 1 || deviceRateMax > 100000) fail('service.device_rate_limit_per_min 必须是 1..100000 整数');
  service.device_rate_limit_per_min = deviceRateMax;
  if (!Number.isInteger(service.manifest_ttl_seconds) || service.manifest_ttl_seconds < 1 || service.manifest_ttl_seconds > 86400) {
    fail('service.manifest_ttl_seconds 必须是 1..86400 整数');
  }
  const publicOrigin = new URL(service.public_base_url).origin;

  const tlsCertPath = resolveFromConfigDir(service.tls_cert);
  const tlsKeyPath = resolveFromConfigDir(service.tls_key);
  const signKeyPath = resolveFromConfigDir(service.sign_key);
  const packagesDir = resolveFromConfigDir(service.packages_dir);

  // 读取并校验 Ed25519 私钥（仅服务器持有）
  let signKey;
  try {
    signKey = crypto.createPrivateKey(fs.readFileSync(signKeyPath));
  } catch (e) {
    fail(`无法读取签名私钥 ${signKeyPath}: ${e.message}`);
  }
  if (signKey.asymmetricKeyType !== 'ed25519') fail('service.sign_key 必须是 Ed25519 私钥');
  const publicJwk = crypto.createPublicKey(signKey).export({ format: 'jwk' });
  const signPublicRaw = Buffer.from(publicJwk.x, 'base64url');
  if (signPublicRaw.length !== 32) fail('Ed25519 公钥派生失败');
  const signPublicBase64 = signPublicRaw.toString('base64');

  if (!isPlainObject(raw.channels) || Object.keys(raw.channels).length === 0) {
    fail('channels 必须是非空对象');
  }
  const channels = new Map();
  const releasesById = new Map();
  let releaseCount = 0;

  for (const channelName of Object.keys(raw.channels)) {
    if (!/^[a-z0-9_-]{1,32}$/.test(channelName)) fail(`频道名非法: ${channelName}`);
    const chRaw = raw.channels[channelName];
    const ctx0 = `channels.${channelName}`;
    if (!isPlainObject(chRaw)) fail(`${ctx0} 必须是对象`);
    const minCompatStr = chRaw.min_compatible_version;
    const minCompat = typeof minCompatStr === 'string' ? parseSemVer(minCompatStr) : null;
    if (!minCompat) fail(`${ctx0}.min_compatible_version 不是合法 SemVer`);
    if (typeof chRaw.salt !== 'string' || !chRaw.salt.trim()) fail(`${ctx0}.salt 必须是非空字符串`);
    if (!Number.isInteger(chRaw.salt_version) || chRaw.salt_version < 1) fail(`${ctx0}.salt_version 必须是正整数`);
    if (!Array.isArray(chRaw.releases)) fail(`${ctx0}.releases 必须是数组`);

    const releases = [];
    const seenVersions = new Set();
    for (let i = 0; i < chRaw.releases.length; i++) {
      const rRaw = chRaw.releases[i];
      const ctx = `${ctx0}.releases[${i}]`;
      if (!isPlainObject(rRaw)) fail(`${ctx} 必须是对象`);
      const releaseId = rRaw.release_id;
      if (typeof releaseId !== 'string' || !/^[A-Za-z0-9._-]{1,128}$/.test(releaseId)) {
        fail(`${ctx}.release_id 必须是 1..128 位字母/数字/._-`);
      }
      if (releasesById.has(releaseId)) fail(`${ctx}.release_id 重复: ${releaseId}`);
      const platform = rRaw.platform;
      if (typeof platform !== 'string' || !service.allowed_platforms.includes(platform)) {
        fail(`${ctx}.platform 非法: ${platform}`);
      }
      const versionStr = rRaw.version;
      const parsedVersion = typeof versionStr === 'string' ? parseSemVer(versionStr) : null;
      if (!parsedVersion) fail(`${ctx}.version 不是合法 SemVer`);
      const vkey = `${platform}@${parsedVersion.raw}`;
      if (seenVersions.has(vkey)) fail(`${ctx}.version 在同一频道/平台重复: ${versionStr}`);
      seenVersions.add(vkey);
      if (typeof rRaw.published_at !== 'string' || Number.isNaN(Date.parse(rRaw.published_at))) {
        fail(`${ctx}.published_at 必须是 ISO-8601 时间字符串`);
      }
      const sizeBytes = rRaw.size_bytes;
      if (!Number.isInteger(sizeBytes) || sizeBytes < 1 || sizeBytes > MAX_SIZE_BYTES) {
        fail(`${ctx}.size_bytes 必须是 1..${MAX_SIZE_BYTES} 的整数`);
      }
      const sha256 = typeof rRaw.sha256 === 'string' ? rRaw.sha256.trim().toLowerCase() : '';
      if (!/^[0-9a-f]{64}$/.test(sha256)) fail(`${ctx}.sha256 必须是 64 位小写 hex`);
      const notes = rRaw.notes === undefined ? '' : rRaw.notes;
      if (typeof notes !== 'string') fail(`${ctx}.notes 必须是字符串`);
      if (Buffer.byteLength(notes, 'utf8') > MAX_NOTES_BYTES) fail(`${ctx}.notes 超过 16KiB 上限`);
      if (rRaw.mandatory !== undefined && typeof rRaw.mandatory !== 'boolean') fail(`${ctx}.mandatory 必须是布尔值`);
      if (rRaw.active !== undefined && typeof rRaw.active !== 'boolean') fail(`${ctx}.active 必须是布尔值`);
      if (rRaw.placeholder !== undefined && typeof rRaw.placeholder !== 'boolean') fail(`${ctx}.placeholder 必须是布尔值`);
      const mandatory = rRaw.mandatory === true;
      const active = rRaw.active !== false;
      const placeholder = rRaw.placeholder === true;

      let resolvedFile = null;
      let fileName = null;
      if (rRaw.file !== undefined && rRaw.file !== null) {
        if (typeof rRaw.file !== 'string' || !rRaw.file.trim()) fail(`${ctx}.file 必须是非空相对路径`);
        const file = rRaw.file.trim().replace(/\\/g, '/');
        if (path.isAbsolute(file) || file.split('/').includes('..')) fail(`${ctx}.file 不得为绝对路径或包含 ..`);
        resolvedFile = path.resolve(packagesDir, file);
        if (!resolvedFile.startsWith(packagesDir + path.sep)) fail(`${ctx}.file 越出 packages_dir`);
        fileName = path.basename(resolvedFile);
        let st;
        try {
          st = fs.statSync(resolvedFile);
        } catch (e) {
          fail(`${ctx}.file 不存在: ${rRaw.file}`);
        }
        if (!st.isFile()) fail(`${ctx}.file 不是普通文件: ${rRaw.file}`);
        if (st.size !== sizeBytes) fail(`${ctx}.file 实际大小 ${st.size} 与 size_bytes ${sizeBytes} 不一致`);
      }

      let downloadUrl = rRaw.download_url;
      if (downloadUrl === undefined || downloadUrl === null || downloadUrl === '') {
        if (!fileName) fail(`${ctx} 缺少 download_url（且未提供本地 file）`);
        downloadUrl = `${service.public_base_url.replace(/\/+$/, '')}/download/${releaseId}/${encodeURIComponent(fileName)}`;
      }
      if (typeof downloadUrl !== 'string' || downloadUrl.length > MAX_URL_LEN) fail(`${ctx}.download_url 非法或超过 2048 字符`);
      let durl;
      try {
        durl = new URL(downloadUrl);
      } catch (e) {
        fail(`${ctx}.download_url 不是合法 URL`);
      }
      if (durl.protocol !== 'https:') fail(`${ctx}.download_url 必须是 https://`);
      if (durl.username || durl.password) fail(`${ctx}.download_url 不允许携带 userinfo`);
      if (durl.origin !== publicOrigin) {
        fail(`${ctx}.download_url 必须与 service.public_base_url 同源（${publicOrigin}），避免客户端证书/公钥 pin 覆盖不到下载主机`);
      }

      const rollout = normalizeRollout(rRaw.rollout, ctx);
      if (placeholder && channelName === 'stable') {
        if (mandatory) fail(`${ctx}.placeholder=true 在 stable 渠道不得设置 mandatory=true（占位包不能强制下发）`);
        if (rollout.mode !== 'allowlist' || rollout.allow_install_ids.length === 0) {
          fail(`${ctx}.placeholder=true 在 stable 渠道仅允许 rollout.mode=allowlist 且 allow_install_ids 非空（防止占位包面向正式用户下发）`);
        }
      }
      const release = {
        release_id: releaseId,
        channel: channelName,
        platform,
        version: versionStr.trim(),
        parsedVersion,
        published_at: rRaw.published_at,
        download_url: downloadUrl,
        file: rRaw.file === undefined ? null : String(rRaw.file),
        resolvedFile,
        fileName,
        size_bytes: sizeBytes,
        sha256,
        notes,
        mandatory,
        active,
        placeholder,
        rollout,
      };
      releases.push(release);
      releasesById.set(releaseId, release);
      releaseCount++;
    }

    channels.set(channelName, {
      name: channelName,
      min_compatible_version: minCompatStr.trim(),
      parsedMinCompat: minCompat,
      salt: chRaw.salt.trim(),
      salt_version: chRaw.salt_version,
      releases,
    });
  }

  // min_compatible_version <= 该平台最高有效发布版本（有有效发布时）
  for (const ch of channels.values()) {
    const byPlatform = new Map();
    for (const r of ch.releases) {
      if (!r.active) continue;
      if (!byPlatform.has(r.platform)) byPlatform.set(r.platform, []);
      byPlatform.get(r.platform).push(r);
    }
    for (const [platform, list] of byPlatform) {
      list.sort((a, b) => compareSemVer(b.parsedVersion, a.parsedVersion));
      const latest = list[0];
      if (compareSemVer(latest.parsedVersion, ch.parsedMinCompat) < 0) {
        fail(`channels.${ch.name}(${platform}) min_compatible_version ${ch.min_compatible_version} 高于最高有效发布版本 ${latest.version}`);
      }
    }
  }

  return {
    config: { service, channels: raw.channels },
    configDir: CONFIG_DIR,
    keyId: service.key_id,
    signKey,
    signPublicBase64,
    tlsCertPath,
    tlsKeyPath,
    packagesDir,
    channels,
    releasesById,
    releaseCount,
  };
}

function fileSignature() {
  try {
    const st = fs.statSync(CONFIG_FILE);
    return `${st.mtimeMs}:${st.size}`;
  } catch (e) {
    return `ERR:${e.code || e.message}`;
  }
}

function maybeReloadConfig(force) {
  const sig = fileSignature();
  if (!force && sig === lastConfigSig) return;
  if (!force && sig === lastReloadErrorSig) return;
  try {
    const loaded = loadState();
    const previousKeyId = state ? state.keyId : null;
    state = loaded;
    lastConfigSig = sig;
    lastReloadErrorSig = null;
    log(`CONFIG loaded: channels=${[...loaded.channels.keys()].join(',')} releases=${loaded.releaseCount} key_id=${loaded.keyId}` +
      (previousKeyId && previousKeyId !== loaded.keyId ? ` (key_id changed from ${previousKeyId})` : ''));
    const activePlaceholders = [];
    for (const ch of loaded.channels.values()) {
      for (const r of ch.releases) {
        if (r.active && r.placeholder) activePlaceholders.push(`${ch.name}/${r.release_id}`);
      }
    }
    if (activePlaceholders.length > 0) {
      log(`WARN non-production placeholder release(s) active: ${activePlaceholders.join(', ')} (run validate-config.js --production before formal release)`);
    }
  } catch (e) {
    lastReloadErrorSig = sig;
    if (!state) throw e;
    log(`CONFIG reload rejected (keeping previous config): ${e.message}`);
  }
}

// ---------- 灰度判定 ----------
function computeBucket(salt, installId) {
  const digest = crypto.createHash('sha256').update(`p2pupdate:${salt}:${installId}`, 'utf8').digest();
  return digest.readUInt32BE(0) % 100;
}

function evaluateRollout(release, channel, installId) {
  const r = release.rollout;
  const bucket = computeBucket(channel.salt, installId);
  const allowlisted = r.allow_install_ids.includes(installId);
  const denied = r.deny_install_ids.includes(installId);
  let eligible;
  if (denied) eligible = false;
  else if (allowlisted) eligible = true;
  else if (r.mode === 'all') eligible = true;
  else if (r.mode === 'percent') eligible = bucket < r.percent;
  else eligible = false; // allowlist / none
  return {
    eligible,
    diag: {
      eligible,
      mode: r.mode,
      percent: r.percent,
      bucket,
      salt_version: channel.salt_version,
      allowlisted,
      denied,
    },
  };
}

// ---------- 清单决议（全部规则服务端判定） ----------
function decide(channel, platform, currentParsed, installId) {
  const minCompat = channel.parsedMinCompat;
  const active = channel.releases
    .filter(r => r.platform === platform && r.active)
    .sort((a, b) => compareSemVer(b.parsedVersion, a.parsedVersion));

  const belowMin = compareSemVer(currentParsed, minCompat) < 0;
  if (active.length === 0) {
    if (belowMin) {
      return {
        latest_version: null,
        min_compatible_version: channel.min_compatible_version,
        httpStatus: 503,
        error_code: 'release_unavailable',
        error: 'no release satisfies min_compatible_version',
      };
    }
    return {
      latest_version: null,
      min_compatible_version: channel.min_compatible_version,
      update_available: false,
      mandatory: false,
      forced_reason: null,
      reason: 'no_release',
      rollout: null,
      release: null,
      httpStatus: 200,
    };
  }

  const latest = active[0];
  const base = {
    latest_version: latest.version,
    min_compatible_version: channel.min_compatible_version,
  };

  // 低于最低兼容版本：强制更新并忽略灰度，选最高有效发布（必须 >= min_compatible_version）
  if (belowMin) {
    const candidate = active.find(r => compareSemVer(r.parsedVersion, minCompat) >= 0);
    if (!candidate) {
      return { httpStatus: 503, error_code: 'release_unavailable', error: 'no release satisfies min_compatible_version', ...base };
    }
    const ev = evaluateRollout(candidate, channel, installId);
    return {
      ...base,
      update_available: true,
      mandatory: true,
      forced_reason: 'below_min_compatible',
      reason: 'update_available',
      rollout: ev.diag,
      release: candidate,
      httpStatus: 200,
    };
  }

  const newer = active.filter(r => compareSemVer(r.parsedVersion, currentParsed) > 0);
  if (newer.length === 0) {
    return {
      ...base,
      update_available: false,
      mandatory: false,
      forced_reason: null,
      reason: 'up_to_date',
      rollout: null,
      release: null,
      httpStatus: 200,
    };
  }

  let firstMissDiag = null;
  for (const r of newer) {
    const ev = evaluateRollout(r, channel, installId);
    if (r.mandatory) {
      return {
        ...base,
        update_available: true,
        mandatory: true,
        forced_reason: 'release_mandatory',
        reason: 'update_available',
        rollout: ev.diag,
        release: r,
        httpStatus: 200,
      };
    }
    if (ev.eligible) {
      return {
        ...base,
        update_available: true,
        mandatory: false,
        forced_reason: null,
        reason: 'update_available',
        rollout: ev.diag,
        release: r,
        httpStatus: 200,
      };
    }
    if (!firstMissDiag) firstMissDiag = ev.diag;
  }

  return {
    ...base,
    update_available: false,
    mandatory: false,
    forced_reason: null,
    reason: 'not_in_rollout',
    rollout: firstMissDiag,
    release: null,
    httpStatus: 200,
  };
}

// ---------- 响应辅助 ----------
function baseSecurityHeaders() {
  return {
    'X-Content-Type-Options': 'nosniff',
    'Referrer-Policy': 'no-referrer',
  };
}

function sendJsonError(res, status, errorCode, message, extra) {
  const obj = { ok: false, error: message, error_code: errorCode };
  const headers = { ...baseSecurityHeaders(), 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' };
  if (extra && extra.retryAfterSec) {
    obj.retry_after = extra.retryAfterSec;
    headers['Retry-After'] = String(extra.retryAfterSec);
  }
  const raw = Buffer.from(JSON.stringify(obj), 'utf8');
  headers['Content-Length'] = raw.length;
  res.writeHead(status, headers);
  res.end(raw);
}

function sendSignedJson(res, raw, extraHeaders) {
  const signature = 'ed25519:' + crypto.sign(null, raw, state.signKey).toString('base64');
  const headers = {
    ...baseSecurityHeaders(),
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': raw.length,
    'X-P2P-Signature': signature,
    'X-P2P-Key-Id': state.keyId,
    ...extraHeaders,
  };
  res.writeHead(200, headers);
  res.end(raw);
}

function buildEtag(bodyObj) {
  // ETag 包含 issued_at/expires_at（即完整响应体）：304 命中意味着客户端缓存的响应体与本次
  // 字节完全一致（含未过期的 expires_at），避免客户端在 304 后继续用旧 expires_at 触发防重放 fail closed；
  // 代价是跨时间请求通常返回 200（清单仅约 1KB，客户端检查频率低）。
  const hash = crypto.createHash('sha256').update(JSON.stringify(bodyObj), 'utf8').digest('hex');
  return `"u1-${hash.slice(0, 32)}"`;
}

function etagMatches(ifNoneMatch, etag) {
  if (!ifNoneMatch) return false;
  const tokens = String(ifNoneMatch).split(',').map(s => s.trim());
  for (let token of tokens) {
    if (!token) continue;
    if (token === '*') return true;
    if (token.startsWith('W/')) token = token.slice(2);
    if (token === etag) return true;
  }
  return false;
}

// ---------- 限速 ----------
// 键选择：install_id 合法时按设备（每设备 30 次/分，互不影响）；缺省/非法时回退来源 IP（60 次/分）。
// 来源 IP 仅在 trust_proxy=true 时读取 X-Forwarded-For 首项；frp 后默认仍为 127.0.0.1，但不影响带 install_id 的正常清单请求。
const rateBuckets = new Map(); // key -> [timestamps]
let lastRatePrune = Date.now();

function clientSource(req, trustProxy) {
  if (trustProxy) {
    const xff = req.headers && req.headers['x-forwarded-for'];
    if (xff) {
      const first = String(xff).split(',')[0].trim();
      if (first) return first;
    }
  }
  return (req.socket && req.socket.remoteAddress) || 'unknown';
}

function resolveRateLimitTarget(service, installIdParam, req) {
  const installId = parseInstallId(installIdParam);
  if (installId) {
    return {
      keyType: 'device',
      key: 'device:' + installId,
      limit: service.device_rate_limit_per_min,
    };
  }
  const source = clientSource(req, service.trust_proxy === true);
  return {
    keyType: 'ip',
    key: 'ip:' + source,
    limit: service.rate_limit_per_min,
    source,
  };
}

function checkRateLimit(key, maxPerMin, now = Date.now()) {
  if (now - lastRatePrune > 60000) {
    lastRatePrune = now;
    for (const [k, arr] of rateBuckets) {
      const kept = arr.filter(t => now - t < RATE_WINDOW_MS);
      if (kept.length === 0) rateBuckets.delete(k);
      else rateBuckets.set(k, kept);
    }
  }
  let arr = rateBuckets.get(key) || [];
  arr = arr.filter(t => now - t < RATE_WINDOW_MS);
  if (arr.length >= maxPerMin) {
    rateBuckets.set(key, arr);
    const retryAfterSec = Math.max(1, Math.ceil((RATE_WINDOW_MS - (now - arr[0])) / 1000));
    return { allowed: false, retryAfterSec };
  }
  arr.push(now);
  rateBuckets.set(key, arr);
  return { allowed: true, retryAfterSec: 0 };
}

function resetRateLimits() {
  rateBuckets.clear();
  lastRatePrune = Date.now();
}

// ---------- 请求处理 ----------
function parseInstallId(value) {
  if (typeof value !== 'string') return null;
  const normalized = value.trim().toLowerCase();
  if (!/^(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$/.test(normalized)) {
    return null;
  }
  return normalized;
}

function handleManifest(req, res, url) {
  if (req.method !== 'GET') {
    res.setHeader('Allow', 'GET');
    return sendJsonError(res, 405, 'method_not_allowed', 'only GET is allowed');
  }
  const q = url.searchParams;
  const target = resolveRateLimitTarget(state.config.service, q.get('install_id'), req);
  const rate = checkRateLimit(target.key, target.limit);
  if (!rate.allowed) {
    log(`MANIFEST rate_limited key_type=${target.keyType} retry_after=${rate.retryAfterSec}`);
    return sendJsonError(res, 429, 'rate_limited', 'too many requests', { retryAfterSec: rate.retryAfterSec });
  }

  for (const name of ['install_id', 'channel', 'platform', 'current_version']) {
    if (!q.has(name) || !String(q.get(name) || '').trim()) {
      return sendJsonError(res, 400, 'invalid_query', `missing query parameter: ${name}`);
    }
  }
  const platform = q.get('platform').trim();
  if (!state.config.service.allowed_platforms.includes(platform)) {
    return sendJsonError(res, 400, 'unsupported_platform', `unsupported platform: ${platform}`);
  }
  const channelName = q.get('channel').trim().toLowerCase();
  const channel = state.channels.get(channelName);
  if (!channel) {
    return sendJsonError(res, 400, 'unknown_channel', `unknown channel: ${channelName}`);
  }
  const installId = parseInstallId(q.get('install_id'));
  if (!installId) {
    return sendJsonError(res, 400, 'invalid_query', 'install_id must be a UUID or 32-hex id');
  }
  const currentVersionRaw = q.get('current_version').trim();
  const currentParsed = parseSemVer(currentVersionRaw);
  if (!currentParsed) {
    return sendJsonError(res, 400, 'invalid_version', `invalid current_version: ${currentVersionRaw}`);
  }

  const decision = decide(channel, platform, currentParsed, installId);
  if (decision.httpStatus !== 200) {
    log(`MANIFEST channel=${channelName} platform=${platform} cur=${currentVersionRaw} -> ${decision.httpStatus} ${decision.error_code}`);
    const errExtra = decision.httpStatus === 503 ? { retryAfterSec: 30 } : undefined;
    return sendJsonError(res, decision.httpStatus, decision.error_code, decision.error, errExtra);
  }

  const releaseObj = decision.release ? {
    release_id: decision.release.release_id,
    version: decision.release.version,
    published_at: decision.release.published_at,
    download_url: decision.release.download_url,
    size_bytes: decision.release.size_bytes,
    sha256: decision.release.sha256,
    notes: decision.release.notes,
    mandatory: decision.release.mandatory,
    placeholder: decision.release.placeholder,
  } : null;

  const issuedAt = new Date();
  const expiresAt = new Date(issuedAt.getTime() + state.config.service.manifest_ttl_seconds * 1000);
  const bodyObj = {
    ok: true,
    schema_version: SCHEMA_VERSION,
    issued_at: issuedAt.toISOString(),
    expires_at: expiresAt.toISOString(),
    channel: channelName,
    platform,
    current_version: currentVersionRaw,
    latest_version: decision.latest_version,
    min_compatible_version: decision.min_compatible_version,
    update_available: decision.update_available,
    mandatory: decision.mandatory,
    forced_reason: decision.forced_reason,
    reason: decision.reason,
    rollout: decision.rollout,
    release: releaseObj,
  };
  const etag = buildEtag(bodyObj);
  const commonHeaders = {
    'Cache-Control': 'private, max-age=60, must-revalidate',
    ETag: etag,
    'X-P2P-Key-Id': state.keyId,
  };
  if (etagMatches(req.headers['if-none-match'], etag)) {
    res.writeHead(304, { ...baseSecurityHeaders(), ...commonHeaders });
    res.end();
    return;
  }
  const raw = Buffer.from(JSON.stringify(bodyObj), 'utf8');
  log(`MANIFEST channel=${channelName} platform=${platform} cur=${currentVersionRaw} latest=${decision.latest_version} reason=${decision.reason} release=${decision.release ? decision.release.release_id : '-'} mandatory=${decision.mandatory} forced=${decision.forced_reason || '-'} bucket=${decision.rollout ? decision.rollout.bucket : '-'}`);
  // 签名对「原样发送的响应体字节」计算；raw 直接写入，不二次序列化
  sendSignedJson(res, raw, commonHeaders);
}

function handleHealth(req, res) {
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.setHeader('Allow', 'GET, HEAD');
    return sendJsonError(res, 405, 'method_not_allowed', 'only GET is allowed');
  }
  const issuedAt = new Date();
  const expiresAt = new Date(issuedAt.getTime() + state.config.service.manifest_ttl_seconds * 1000);
  const bodyObj = {
    ok: true,
    service: 'update',
    schema_version: SCHEMA_VERSION,
    key_id: state.keyId,
    issued_at: issuedAt.toISOString(),
    expires_at: expiresAt.toISOString(),
  };
  const raw = Buffer.from(JSON.stringify(bodyObj), 'utf8');
  const signature = 'ed25519:' + crypto.sign(null, raw, state.signKey).toString('base64');
  res.writeHead(200, {
    ...baseSecurityHeaders(),
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': raw.length,
    'Cache-Control': 'no-store',
    'X-P2P-Signature': signature,
    'X-P2P-Key-Id': state.keyId,
  });
  res.end(req.method === 'HEAD' ? undefined : raw);
}

function parseRangeHeader(header, total) {
  if (!header) return null;
  const m = /^bytes=(\d*)-(\d*)$/.exec(String(header).trim());
  if (!m) return { invalid: true };
  const startStr = m[1];
  const endStr = m[2];
  if (!startStr && !endStr) return { invalid: true };
  let start;
  let end;
  if (!startStr) {
    // suffix range: last N bytes
    const suffix = Number(endStr);
    if (!Number.isInteger(suffix) || suffix <= 0) return { invalid: true };
    start = Math.max(0, total - suffix);
    end = total - 1;
  } else {
    start = Number(startStr);
    end = endStr === '' ? total - 1 : Number(endStr);
    if (!Number.isInteger(start) || !Number.isInteger(end) || start < 0 || start >= total || end < start) {
      return { unsatisfiable: true };
    }
    if (end >= total) end = total - 1;
  }
  if (total === 0) return { invalid: true };
  return { start, end };
}

function handleDownload(req, res, url) {
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    res.setHeader('Allow', 'GET, HEAD');
    return sendJsonError(res, 405, 'method_not_allowed', 'only GET is allowed');
  }
  const m = /^\/download\/([^/]+)\/([^/]+)$/.exec(url.pathname);
  if (!m) return sendJsonError(res, 404, 'not_found', 'not found');
  let releaseId;
  let filename;
  try {
    releaseId = decodeURIComponent(m[1]);
    filename = decodeURIComponent(m[2]);
  } catch (e) {
    return sendJsonError(res, 400, 'invalid_query', 'invalid path encoding');
  }
  const release = state.releasesById.get(releaseId);
  if (!release || !release.resolvedFile || !release.fileName) {
    return sendJsonError(res, 404, 'not_found', 'release asset not found');
  }
  if (filename !== release.fileName) {
    return sendJsonError(res, 404, 'not_found', 'asset filename mismatch');
  }
  fs.stat(release.resolvedFile, (err, st) => {
    if (err || !st.isFile()) {
      log(`DOWNLOAD missing file release=${releaseId} file=${release.resolvedFile} err=${err ? err.message : 'not a file'}`);
      return sendJsonError(res, 404, 'not_found', 'release asset missing on disk');
    }
    const total = st.size;
    const commonHeaders = {
      ...baseSecurityHeaders(),
      'Content-Type': 'application/octet-stream',
      'Accept-Ranges': 'bytes',
      'Cache-Control': 'public, max-age=3600',
      'Content-Disposition': `attachment; filename="${release.fileName.replace(/"/g, '')}"`,
      ETag: `"sha256-${release.sha256.slice(0, 32)}"`,
    };
    const rangeRaw = req.headers['range'];
    let range = null;
    if (rangeRaw) {
      range = parseRangeHeader(rangeRaw, total);
      if (range && (range.invalid || range.unsatisfiable)) {
        res.writeHead(416, {
          ...baseSecurityHeaders(),
          'Content-Range': `bytes */${total}`,
          'Content-Type': 'application/json; charset=utf-8',
          'Cache-Control': 'no-store',
          'Content-Length': Buffer.byteLength(JSON.stringify({ ok: false, error: 'range not satisfiable', error_code: 'invalid_range' })),
        });
        return res.end(req.method === 'HEAD' ? undefined : JSON.stringify({ ok: false, error: 'range not satisfiable', error_code: 'invalid_range' }));
      }
    }
    let status = 200;
    let start = 0;
    let end = total - 1;
    if (range) {
      status = 206;
      start = range.start;
      end = range.end;
      commonHeaders['Content-Range'] = `bytes ${start}-${end}/${total}`;
    }
    const length = total === 0 ? 0 : end - start + 1;
    commonHeaders['Content-Length'] = length;
    res.writeHead(status, commonHeaders);
    if (req.method === 'HEAD' || length === 0) {
      return res.end();
    }
    const stream = fs.createReadStream(release.resolvedFile, { start, end });
    stream.on('error', (e) => {
      log(`DOWNLOAD stream error release=${releaseId}: ${e.message}`);
      try { res.destroy(); } catch (err) {}
    });
    res.on('close', () => {
      if (!stream.destroyed) stream.destroy();
    });
    stream.pipe(res);
  });
}

function handleRequest(req, res) {
  try {
    maybeReloadConfig(false);
    if (!state) {
      return sendJsonError(res, 503, 'service_unavailable', 'service not ready');
    }
    if (!req.url) return sendJsonError(res, 400, 'invalid_query', 'missing url');
    let url;
    try {
      url = new URL(req.url, 'https://update.local');
    } catch (e) {
      return sendJsonError(res, 400, 'invalid_query', 'invalid url');
    }
    if (url.pathname === '/api/update/manifest') {
      return handleManifest(req, res, url);
    }
    if (url.pathname === '/api/update/health') {
      return handleHealth(req, res);
    }
    if (url.pathname.startsWith('/download/')) {
      return handleDownload(req, res, url);
    }
    return sendJsonError(res, 404, 'not_found', 'not found');
  } catch (e) {
    log(`ERROR unhandled: ${e && e.stack ? e.stack : e}`);
    try {
      if (!res.headersSent) {
        return sendJsonError(res, 500, 'internal_error', 'internal server error');
      }
      res.end();
    } catch (err) {}
  }
}

// ---------- 启动 ----------
function start() {
  maybeReloadConfig(true);
  let tlsCert;
  let tlsKey;
  try {
    tlsCert = fs.readFileSync(state.tlsCertPath);
    tlsKey = fs.readFileSync(state.tlsKeyPath);
  } catch (e) {
    throw new Error(`无法读取 TLS 证书/私钥: ${e.message}`);
  }
  const server = https.createServer({
    cert: tlsCert,
    key: tlsKey,
    minVersion: 'TLSv1.2',
  }, handleRequest);
  server.keepAliveTimeout = 5000;
  server.headersTimeout = 15000;
  server.on('tlsClientError', (err) => {
    // 客户端 TLS 指纹不符/握手失败：只记简短原因，避免日志刷屏
    try { log(`TLS client error: ${err.code || err.message}`); } catch (e) {}
  });
  server.listen(state.config.service.port, state.config.service.listen_host, () => {
    log(`UpdateServer listening https://${state.config.service.listen_host}:${state.config.service.port} key_id=${state.keyId} public_key=${state.signPublicBase64}`);
  });
  server.on('error', (e) => {
    log(`FATAL server error: ${e.message}`);
    process.exit(1);
  });

  // 轮询配置文件，实现修改后热加载（含私钥/key_id）；校验失败保留旧配置
  const pollMs = Math.max(500, Number(process.env.P2P_UPDATE_CONFIG_POLL_MS || 1000));
  setInterval(() => {
    try { maybeReloadConfig(false); } catch (e) { log(`CONFIG poll error: ${e.message}`); }
  }, pollMs).unref();

  const shutdown = (signal) => {
    log(`Received ${signal}, shutting down`);
    server.close(() => process.exit(0));
    setTimeout(() => process.exit(0), 3000).unref();
  };
  process.on('SIGINT', () => shutdown('SIGINT'));
  process.on('SIGTERM', () => shutdown('SIGTERM'));
  process.on('uncaughtException', (e) => {
    log(`FATAL uncaughtException: ${e && e.stack ? e.stack : e}`);
  });
  process.on('unhandledRejection', (e) => {
    log(`FATAL unhandledRejection: ${e && e.stack ? e.stack : e}`);
  });
}

if (require.main === module) {
  try {
    start();
  } catch (e) {
    try { console.error(`[${new Date().toISOString()}] FATAL ${e && e.stack ? e.stack : e}`); } catch (err) {}
    process.exit(1);
  }
}

module.exports = {
  parseSemVer,
  compareSemVer,
  computeBucket,
  decide,
  loadState,
  resolveRateLimitTarget,
  checkRateLimit,
  resetRateLimits,
};
