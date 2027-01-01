// 注册/登录服务器 (AuthServer)
// 运行在中继服务器上，TCP 8080，HTTP JSON API
// 数据存储：JSON 文件（默认同目录 data.json，可用环境变量 P2P_AUTH_DATA 覆盖）
// 依赖：仅 Node.js 标准库
const http = require('http');
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

// ---------- 配置 ----------
const PORT = Number(process.env.P2P_AUTH_PORT || 8080);
const DATA_FILE = process.env.P2P_AUTH_DATA || path.join(__dirname, 'data.json');
const AUDIT_FILE = process.env.P2P_AUTH_AUDIT || path.join(__dirname, 'logs', 'auth-audit.log');
const TRUST_PROXY = process.env.P2P_TRUST_PROXY === '1'; // frp 后默认所有来源为 127.0.0.1，按需开启
const TOKEN_TTL_MS = 30 * 24 * 3600 * 1000; // 账号 token 有效期 30 天
const TICKET_TTL_MS = Number(process.env.P2P_TICKET_TTL_MS || 120 * 1000); // 连接授权票据有效期 120 秒
const PASSWORD_MIN_LEN = 6;
const PASSWORD_MAX_LEN = 128;
const MAX_FAILURES = Number(process.env.P2P_PASSWORD_MAX_FAILURES || 5); // 单设备失败次数阈值
const FAILURE_WINDOW_MS = Number(process.env.P2P_PASSWORD_FAILURE_WINDOW_MS || 10 * 60 * 1000);
const LOCK_MS = Number(process.env.P2P_PASSWORD_LOCK_MS || 5 * 60 * 1000); // 锁定时长
const AUTHORIZE_RATE_WINDOW_MS = 60 * 1000;
const AUTHORIZE_RATE_MAX = Number(process.env.P2P_AUTHORIZE_RATE_MAX || 120); // 每来源每分钟授权请求上限
const DUMMY_SALT = '00000000000000000000000000000000';

// ---------- 扩展 API 配置（2026-12-31：设备管理/历史/通知/密码重置/壁纸） ----------
const WALLPAPER_DIR = process.env.P2P_WALLPAPER_DIR || path.join(__dirname, 'wallpapers');
const WALLPAPER_MAX_BYTES = Number(process.env.P2P_WALLPAPER_MAX_BYTES || 300 * 1024); // 单张壁纸 300KB 上限
const WALLPAPER_PER_ACCOUNT = Number(process.env.P2P_WALLPAPER_PER_ACCOUNT || 20); // 每账号壁纸配额
const HISTORY_MAX_PER_USER = Number(process.env.P2P_HISTORY_MAX || 500); // 每账号连接历史保留条数
const NOTIF_MAX_PER_USER = Number(process.env.P2P_NOTIF_MAX || 200); // 每账号通知保留条数
const NAME_MAX_CODEPOINTS = 32; // 设备名称最大字符数（按 Unicode 码点计）
const RESET_TTL_MS = Number(process.env.P2P_RESET_TTL_MS || 10 * 60 * 1000); // 重置令牌 10 分钟有效
const RESET_REQ_MAX_ACCOUNT = Number(process.env.P2P_RESET_REQ_MAX_ACCOUNT || 5); // 每账号每小时申请次数
const RESET_REQ_MAX_IP = Number(process.env.P2P_RESET_REQ_MAX_IP || 20); // 每来源每小时申请次数
const RESET_CONFIRM_MAX = Number(process.env.P2P_RESET_CONFIRM_MAX || 10); // 每账号每小时确认尝试上限
const RESET_RATE_WINDOW_MS = 60 * 60 * 1000;
const RESET_FAIL_MAX = Number(process.env.P2P_RESET_FAIL_MAX || 5); // 确认失败次数阈值
const RESET_FAIL_LOCK_MS = Number(process.env.P2P_RESET_FAIL_LOCK_MS || 15 * 60 * 1000); // 确认失败锁定时长
const RESET_DELIVERY_FILE = process.env.P2P_RESET_DELIVERY_LOG || path.join(__dirname, 'logs', 'reset-delivery.log');
const HISTORY_ACTIONS = ['connect', 'disconnect', 'fail'];

// ---------- 萝卜芽开放接口（邮箱验证码代发代验；2027-01-01 接入） ----------
// 上游验证码服务商文档不随仓库分发；上游地址仅经环境变量 P2P_LUOBYA_* 配置。
// 约束（萝卜芽侧确认）：验证码校验只能通过 action=code 完成，要求邮箱已绑定萝卜芽账号，
// 否则返回 2003。没有独立的"只验码"接口。本服务因此只对"绑定了邮箱的 P2PRemote 账号"
// 提供邮箱找回，未绑定邮箱的账号仍走旧的账号名+日志令牌 DEV 通道（生产应关闭）。
const LUOBYA_LOGIN_URL = process.env.P2P_LUOBYA_LOGIN_URL || '';
const LUOBYA_TIMEOUT_MS = Number(process.env.P2P_LUOBYA_TIMEOUT_MS || 15000);
const LUOBYA_ENABLED = process.env.P2P_LUOBYA_ENABLED !== '0' && !!LUOBYA_LOGIN_URL;
const LUOBYA_TYPE_BY_PURPOSE = { bind: 'bind', reset: 'forgot' };
const EMAIL_RE = /^[A-Za-z0-9._%+\-]{1,64}@[A-Za-z0-9.\-]{1,253}\.[A-Za-z]{2,24}$/;
const EMAIL_MAX_PER_HOUR = Number(process.env.P2P_EMAIL_REQ_MAX || 5); // 每邮箱每小时发码上限

function lbyRequest(payload) {
  return new Promise((resolve) => {
    let u;
    try { u = new URL(LUOBYA_LOGIN_URL); } catch (e) { return resolve({ ok: false, code: 'LBY_UNAVAILABLE', error: '萝卜芽接口地址无效' }); }
    const body = Buffer.from(JSON.stringify(payload), 'utf8');
    const mod = u.protocol === 'http:' ? require('http') : require('https');
    const req = mod.request(u, { method: 'POST', timeout: LUOBYA_TIMEOUT_MS, headers: {
      'Content-Type': 'application/json', 'Content-Length': body.length, Accept: 'application/json',
    } }, (rsp) => {
      const chunks = [];
      rsp.on('data', (c) => chunks.push(c));
      rsp.on('end', () => {
        let data = null;
        try { data = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch (e) {}
        if (!data || typeof data.code !== 'number')
          return resolve({ ok: false, code: 'LBY_UNAVAILABLE', error: '萝卜芽接口响应异常' });
        resolve({ ok: data.code === 0, lbyCode: data.code, message: String(data.message || ''), data: data.data || null });
      });
    });
    req.on('timeout', () => { req.destroy(new Error('timeout')); });
    req.on('error', () => resolve({ ok: false, code: 'LBY_UNAVAILABLE', error: '萝卜芽接口不可达' }));
    req.write(body);
    req.end();
  });
}

// 发码：purpose 'bind'（绑定邮箱）| 'reset'（找回密码），映射萝卜芽模板 bind/forgot
async function lbySendCode(email, purpose) {
  const r = await lbyRequest({ action: 'sendCode', account: email, type: LUOBYA_TYPE_BY_PURPOSE[purpose] || 'login' });
  if (!r.ok) {
    // 2003 在发码阶段不报（萝卜芽发码不查绑定），此处主要透传 1005 短信/邮件服务未配置与限流
    if (r.lbyCode === 1005) return { ok: false, code: 'LBY_SEND_FAILED', error: '验证码发送失败：' + r.message };
    return { ok: false, code: 'LBY_UNAVAILABLE', error: '验证码发送失败：' + (r.message || '萝卜芽接口不可用') };
  }
  return { ok: true, expireIn: (r.data && r.data.expireIn) || 600, resendAfter: (r.data && r.data.resendAfter) || 60 };
}

// 验码：经萝卜芽 action=code 代验。code=0 即证明该邮箱所有权（验证码一次性，验后作废）。
// lbyCode 2003 = 邮箱未绑定萝卜芽账号；1004 = 验证码错误或过期。
async function lbyVerifyCode(email, code) {
  const r = await lbyRequest({ action: 'code', account: email, code: String(code) });
  if (r.ok) return { ok: true };
  if (r.lbyCode === 2003) return { ok: false, code: 'LBY_EMAIL_NOT_BOUND', error: '该邮箱未绑定萝卜芽账号，无法通过邮箱验证（需先在萝卜芽绑定该邮箱）' };
  if (r.lbyCode === 1004) return { ok: false, code: 'LBY_CODE_INVALID', error: '验证码错误或已过期' };
  return { ok: false, code: 'LBY_UNAVAILABLE', error: '验证失败：' + (r.message || '萝卜芽接口不可用') };
}

function normalizeEmail(e) { return String(e || '').trim().toLowerCase(); }
function findByEmail(email) {
  const norm = normalizeEmail(email);
  for (const [name, u] of Object.entries(db.users)) {
    if (u.email && String(u.email).toLowerCase() === norm) return name;
  }
  return null;
}

// ---------- 存储层 ----------
let db = { users: {}, tokens: {}, devices: {} }; // users: name->{salt,hash,created}; tokens: token->{user,expire}; devices: id->{secret,owner,created,password?}
try { db = JSON.parse(fs.readFileSync(DATA_FILE, 'utf8')); } catch (e) {}
db.users = db.users || {};
db.tokens = db.tokens || {};
db.devices = db.devices || {};
db.connectTickets = db.connectTickets || {}; // sha256(ticket)->{device_id,requester_device_id,created,expires}
db.history = db.history || {};        // user -> [{device_id,action,ts}]（最新在前）
db.notifications = db.notifications || {}; // user -> [{id,title,body,ts,read}]
db.resets = db.resets || {};          // sha256(resetToken) -> {user,created,expires}（令牌本身不落明文）

function saveDb() {
  const tmp = DATA_FILE + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify(db));
  fs.renameSync(tmp, DATA_FILE);
}

// ---------- 内存安全状态（限速/失败锁定；重启后重置，票据仍持久化） ----------
const passwordFailures = new Map(); // device_id -> { failures:[ts], lockedUntil }
const authorizeRate = new Map();    // source -> [ts]

// ---------- 工具 ----------
function scryptHash(password, salt) {
  return crypto.scryptSync(password, salt, 32).toString('hex');
}

function sha256Hex(text) {
  return crypto.createHash('sha256').update(String(text)).digest('hex');
}

function safeEqualHex(aHex, bHex) {
  try {
    const a = Buffer.from(String(aHex), 'hex');
    const b = Buffer.from(String(bHex), 'hex');
    return a.length > 0 && a.length === b.length && crypto.timingSafeEqual(a, b);
  } catch (e) {
    return false;
  }
}

function json(res, code, obj, headers) {
  const body = JSON.stringify(obj);
  const h = { 'Content-Type': 'application/json; charset=utf-8' };
  if (headers) Object.assign(h, headers);
  res.writeHead(code, h);
  res.end(body);
}

function readBody(req) {
  return new Promise((resolve, reject) => {
    let chunks = [];
    let size = 0;
    req.on('data', c => {
      size += c.length;
      if (size > 64 * 1024) { reject(new Error('body too large')); req.destroy(); return; }
      chunks.push(c);
    });
    req.on('end', () => {
      try { resolve(JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}')); }
      catch (e) { resolve(null); }
    });
    req.on('error', reject);
  });
}

function getAuth(req) {
  const h = req.headers['authorization'] || '';
  if (h.startsWith('Bearer ')) return h.slice(7).trim();
  return null;
}

function checkToken(token) {
  if (!token) return null;
  const t = db.tokens[token];
  if (!t) return null;
  if (Date.now() > t.expire) { delete db.tokens[token]; return null; }
  return t.user;
}

function clientSource(req) {
  if (TRUST_PROXY) {
    const xff = req.headers['x-forwarded-for'];
    if (xff) return String(xff).split(',')[0].trim();
  }
  return req.socket.remoteAddress || 'unknown';
}

// ---------- 审计（只记录事件与元数据，绝不记录密码/票据明文） ----------
function audit(event, fields) {
  try {
    fs.mkdirSync(path.dirname(AUDIT_FILE), { recursive: true });
    const rec = Object.assign({ time: new Date().toISOString(), event }, fields || {});
    fs.appendFileSync(AUDIT_FILE, JSON.stringify(rec) + '\n');
  } catch (e) {}
}

// ---------- 扩展：通用限速 / 通知 / 密码重置 / 壁纸工具 ----------
const rateBuckets = new Map(); // 通用限速桶：key -> [ts]
const resetFailures = new Map(); // 'reset-fail:'+account -> {failures:[ts], lockedUntil}

function rateLimit(key, max, windowMs, now) {
  const t = now || Date.now();
  let arr = rateBuckets.get(key) || [];
  arr = arr.filter(x => x > t - windowMs);
  if (arr.length >= max) {
    rateBuckets.set(key, arr);
    return { ok: false, retryAfter: Math.max(1, Math.ceil((arr[0] + windowMs - t) / 1000)) };
  }
  arr.push(t);
  rateBuckets.set(key, arr);
  return { ok: true, retryAfter: 0 };
}

function validDeviceId(id) {
  // 设备 ID 固定 9 位数字（见 /api/device 生成逻辑），同时天然阻断路径穿越
  return /^[0-9]{9}$/.test(String(id));
}

function codepointLen(s) { return [...String(s)].length; }

function isJpeg(buf) {
  return buf && buf.length >= 4 &&
    buf[0] === 0xFF && buf[1] === 0xD8 && buf[2] === 0xFF &&
    buf[buf.length - 2] === 0xFF && buf[buf.length - 1] === 0xD9;
}

// 扫描 JPEG SOF 标记取宽高（仅用于拒绝超大尺寸，不完整解码）
function parseJpegSize(buf) {
  try {
    let pos = 2;
    while (pos + 4 <= buf.length) {
      if (buf[pos] !== 0xFF) return null;
      const marker = buf[pos + 1];
      if (marker === 0xD8 || marker === 0x01 || marker === 0xFF) { pos += 2; continue; }
      const len = buf.readUInt16BE(pos + 2);
      if (marker >= 0xC0 && marker <= 0xCF && marker !== 0xC4 && marker !== 0xC8 && marker !== 0xCC) {
        return { height: buf.readUInt16BE(pos + 5), width: buf.readUInt16BE(pos + 7) };
      }
      if (len < 2) return null;
      pos += 2 + len;
    }
  } catch (e) {}
  return null;
}

function readRawBody(req, maxBytes) {
  return new Promise((resolve) => {
    const chunks = [];
    let size = 0, tooLarge = false, done = false;
    const finish = (v) => { if (!done) { done = true; resolve(v); } };
    req.on('data', c => {
      if (tooLarge) return; // 继续排空，等待路由回 413
      size += c.length;
      if (size > maxBytes) {
        tooLarge = true;
        chunks.length = 0;
        req.resume(); // 排空剩余请求体，保证客户端能收到 413 响应
        finish({ ok: false, tooLarge: true, buf: null });
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => finish({ ok: !tooLarge, tooLarge, buf: tooLarge ? null : Buffer.concat(chunks) }));
    req.on('error', () => finish({ ok: false, tooLarge, buf: null }));
  });
}

function ownedDevice(user, deviceId) {
  const d = db.devices[deviceId];
  return (d && d.owner === user) ? d : null;
}

function countWallpapers(user) {
  let n = 0;
  for (const d of Object.values(db.devices)) if (d.owner === user && d.wallpaper) n++;
  return n;
}

function deleteWallpaperFile(deviceId) {
  try { fs.unlinkSync(path.join(WALLPAPER_DIR, deviceId + '.jpg')); } catch (e) {}
}

function pushNotification(user, title, body) {
  const arr = db.notifications[user] || (db.notifications[user] = []);
  arr.unshift({ id: crypto.randomUUID(), title: String(title), body: String(body), ts: Date.now(), read: false });
  if (arr.length > NOTIF_MAX_PER_USER) arr.length = NOTIF_MAX_PER_USER;
}

// ---------- 密码重置令牌投递通道（transport 注入点） ----------
// ⚠️ 安全红线（生产启用前必须处理）：
// 当前环境没有邮件/短信服务。deliverResetToken 是唯一的投递注入点，默认实现把重置
// 令牌写入 logs/reset-delivery.log 并打印到服务端控制台——任何能读取服务器日志的
// 人都可以借此重置任意账号的密码。生产启用密码重置前，必须把本函数替换为真实
// 邮件/短信服务（SMTP/网关），否则必须在网关层关闭这两个 reset 接口。
async function deliverResetToken(account, token, source) {
  try {
    fs.mkdirSync(path.dirname(RESET_DELIVERY_FILE), { recursive: true });
    fs.appendFileSync(RESET_DELIVERY_FILE, JSON.stringify({
      time: new Date().toISOString(), account, token, source,
      note: 'DEV-ONLY：生产启用前必须接入邮件/短信服务'
    }) + '\n');
  } catch (e) {}
  console.log(`[PasswordReset] DEV-ONLY 生产启用前必须接入邮件/短信服务 account=${account} token=${token}`);
}

// ---------- 扩展：密码重置失败锁定 ----------
function getResetLock(account, now) {
  const g = resetFailures.get('reset-fail:' + account);
  if (!g) return 0;
  if (g.lockedUntil && g.lockedUntil > now) return Math.ceil((g.lockedUntil - now) / 1000);
  if (g.lockedUntil && g.lockedUntil <= now) { resetFailures.delete('reset-fail:' + account); return 0; }
  return 0;
}

function recordResetFailure(account, now) {
  const key = 'reset-fail:' + account;
  let g = resetFailures.get(key);
  if (!g) { g = { failures: [], lockedUntil: 0 }; resetFailures.set(key, g); }
  g.failures = g.failures.filter(t => t > now - RESET_RATE_WINDOW_MS);
  g.failures.push(now);
  if (g.failures.length >= RESET_FAIL_MAX) {
    g.lockedUntil = now + RESET_FAIL_LOCK_MS;
    return { locked: true, retryAfter: Math.ceil(RESET_FAIL_LOCK_MS / 1000) };
  }
  return { locked: false, retryAfter: 0 };
}

// ---------- 限速与失败锁定 ----------
function checkAuthorizeRate(source, now) {
  const winStart = now - AUTHORIZE_RATE_WINDOW_MS;
  let arr = authorizeRate.get(source) || [];
  arr = arr.filter(t => t > winStart);
  if (arr.length >= AUTHORIZE_RATE_MAX) {
    authorizeRate.set(source, arr);
    return { ok: false, retryAfter: Math.ceil((arr[0] + AUTHORIZE_RATE_WINDOW_MS - now) / 1000) };
  }
  arr.push(now);
  authorizeRate.set(source, arr);
  return { ok: true, retryAfter: 0 };
}

function getDeviceLock(deviceId, now) {
  const g = passwordFailures.get(deviceId);
  if (!g) return 0;
  if (g.lockedUntil && g.lockedUntil > now) return Math.ceil((g.lockedUntil - now) / 1000);
  if (g.lockedUntil && g.lockedUntil <= now) {
    passwordFailures.delete(deviceId);
    return 0;
  }
  return 0;
}

function recordPasswordFailure(deviceId, now) {
  let g = passwordFailures.get(deviceId);
  if (!g) { g = { failures: [], lockedUntil: 0 }; passwordFailures.set(deviceId, g); }
  g.failures = g.failures.filter(t => t > now - FAILURE_WINDOW_MS);
  g.failures.push(now);
  let locked = false;
  if (g.failures.length >= MAX_FAILURES) {
    g.lockedUntil = now + LOCK_MS;
    locked = true;
  }
  return { failures: g.failures.length, locked, retryAfter: locked ? Math.ceil(LOCK_MS / 1000) : 0 };
}

function clearPasswordFailures(deviceId) {
  passwordFailures.delete(deviceId);
}

// ---------- 连接密码票据 ----------
function pruneTickets(now) {
  let changed = false;
  for (const [k, t] of Object.entries(db.connectTickets)) {
    if (now > t.expires) { delete db.connectTickets[k]; changed = true; }
  }
  return changed;
}

function revokeTicketsForDevice(deviceId) {
  let changed = false;
  for (const [k, t] of Object.entries(db.connectTickets)) {
    if (t.device_id === deviceId) { delete db.connectTickets[k]; changed = true; }
  }
  return changed;
}

// 定期清理过期 token 并落盘
setInterval(() => {
  let changed = false;
  const now = Date.now();
  for (const [tk, t] of Object.entries(db.tokens)) {
    if (now > t.expire) { delete db.tokens[tk]; changed = true; }
  }
  if (changed) saveDb();
}, 3600 * 1000);

// 定期清理过期票据、重置令牌与内存状态
setInterval(() => {
  const now = Date.now();
  if (pruneTickets(now)) saveDb();
  let resetsChanged = false;
  for (const [k, t] of Object.entries(db.resets)) {
    if (now > t.expires) { delete db.resets[k]; resetsChanged = true; }
  }
  if (resetsChanged) saveDb();
  for (const [source, arr] of authorizeRate) {
    const kept = arr.filter(t => t > now - AUTHORIZE_RATE_WINDOW_MS);
    if (kept.length) authorizeRate.set(source, kept); else authorizeRate.delete(source);
  }
  for (const [key, arr] of rateBuckets) {
    const kept = arr.filter(t => t > now - RESET_RATE_WINDOW_MS);
    if (kept.length) rateBuckets.set(key, kept); else rateBuckets.delete(key);
  }
  for (const [deviceId, g] of passwordFailures) {
    const active = (g.lockedUntil && g.lockedUntil > now) || g.failures.some(t => t > now - FAILURE_WINDOW_MS);
    if (!active) passwordFailures.delete(deviceId);
  }
  for (const [key, g] of resetFailures) {
    const active = (g.lockedUntil && g.lockedUntil > now) || g.failures.some(t => t > now - RESET_RATE_WINDOW_MS);
    if (!active) resetFailures.delete(key);
  }
}, 60 * 1000);

// ---------- 路由 ----------
const server = http.createServer(async (req, res) => {
  const url = req.url.split('?')[0];
  try {
    // 用户注册
    if (req.method === 'POST' && url === '/api/register') {
      const body = await readBody(req);
      if (!body || !body.username || !body.password)
        return json(res, 400, { ok: false, error: '需要 username 和 password' });
      const name = String(body.username);
      if (!/^[a-zA-Z0-9_\-]{3,32}$/.test(name))
        return json(res, 400, { ok: false, error: '用户名只能是 3-32 位字母/数字/下划线/横线' });
      const pwd = String(body.password);
      if (pwd.length < 6) return json(res, 400, { ok: false, error: '密码至少 6 位' });
      if (db.users[name]) return json(res, 409, { ok: false, error: '用户已存在' });
      const salt = crypto.randomBytes(16).toString('hex');
      db.users[name] = { salt, hash: scryptHash(pwd, salt), created: Date.now() };
      saveDb();
      return json(res, 200, { ok: true });
    }

    // 用户登录
    if (req.method === 'POST' && url === '/api/login') {
      const body = await readBody(req);
      if (!body || !body.username || !body.password)
        return json(res, 400, { ok: false, error: '需要 username 和 password' });
      const u = db.users[String(body.username)];
      if (!u) return json(res, 401, { ok: false, error: '用户名或密码错误' });
      const hash = scryptHash(String(body.password), u.salt);
      if (hash !== u.hash) return json(res, 401, { ok: false, error: '用户名或密码错误' });
      const token = crypto.randomBytes(24).toString('hex');
      db.tokens[token] = { user: String(body.username), expire: Date.now() + TOKEN_TTL_MS };
      saveDb();
      // 顺便返回该用户名下已有的设备列表
      const devices = Object.entries(db.devices)
        .filter(([, d]) => d.owner === String(body.username))
        .map(([id, d]) => ({ device_id: id, created: d.created, name: d.name, favorite: !!d.favorite, has_wallpaper: !!d.wallpaper }));
      return json(res, 200, { ok: true, token, devices });
    }

    // 申请/绑定设备（需登录 token）
    if (req.method === 'POST' && url === '/api/device') {
      const token = getAuth(req);
      const user = checkToken(token);
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      // 生成 9 位设备 ID（不与现有冲突）
      let deviceId;
      do { deviceId = String(100000000 + Math.floor(Math.random() * 900000000)); }
      while (db.devices[deviceId]);
      const deviceSecret = crypto.randomBytes(24).toString('hex');
      db.devices[deviceId] = { secret: deviceSecret, owner: user, created: Date.now() };
      saveDb();
      return json(res, 200, { ok: true, device_id: deviceId, device_secret: deviceSecret });
    }

    // 查询自己的设备列表（需登录 token）
    if (req.method === 'GET' && url === '/api/device') {
      const token = getAuth(req);
      const user = checkToken(token);
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      const devices = Object.entries(db.devices)
        .filter(([, d]) => d.owner === user)
        .map(([id, d]) => ({ device_id: id, created: d.created, name: d.name, favorite: !!d.favorite, has_wallpaper: !!d.wallpaper }));
      return json(res, 200, { ok: true, devices });
    }

    // 设备凭证校验（供打洞服务器调用）
    if (req.method === 'POST' && url === '/api/device/verify') {
      const body = await readBody(req);
      if (!body || !body.device_id || !body.device_secret)
        return json(res, 400, { ok: false, error: '需要 device_id 和 device_secret' });
      const d = db.devices[String(body.device_id)];
      if (!d) return json(res, 200, { ok: false, error: '设备不存在' });
      const ok = safeEqualHex(d.secret, body.device_secret);
      return json(res, 200, { ok, owner: ok ? d.owner : undefined });
    }

    // 设置/更新设备连接密码（被控端用 device_id + device_secret 认证）
    if (req.method === 'POST' && url === '/api/device/password') {
      const body = await readBody(req);
      if (!body || !body.device_id || !body.device_secret)
        return json(res, 400, { ok: false, error: '需要 device_id 和 device_secret' });
      if (typeof body.password !== 'string' || body.password.length < PASSWORD_MIN_LEN || body.password.length > PASSWORD_MAX_LEN)
        return json(res, 400, { ok: false, error: `连接密码需为 ${PASSWORD_MIN_LEN}-${PASSWORD_MAX_LEN} 位` });
      const deviceId = String(body.device_id);
      const d = db.devices[deviceId];
      if (!d || !safeEqualHex(d.secret, body.device_secret))
        return json(res, 401, { ok: false, error: '设备凭证无效' });
      const salt = crypto.randomBytes(16).toString('hex');
      const hadPassword = !!(d.password && d.password.hash);
      d.password = { salt, hash: scryptHash(body.password, salt), updated: Date.now() };
      pruneTickets(Date.now());
      revokeTicketsForDevice(deviceId);
      saveDb();
      clearPasswordFailures(deviceId);
      audit('device_password_set', {
        device_id: deviceId, owner: d.owner, updated: hadPassword, source: clientSource(req)
      });
      return json(res, 200, { ok: true, device_id: deviceId, updated: hadPassword });
    }

    // 控制端凭设备码 + 连接密码申请短时授权票据
    if (req.method === 'POST' && url === '/api/device/authorize') {
      const now = Date.now();
      const source = clientSource(req);
      const rate = checkAuthorizeRate(source, now);
      if (!rate.ok) {
        audit('authorize_fail', { device_id: null, source, reason: 'rate_limited' });
        return json(res, 429, { ok: false, error: '请求过于频繁，请稍后再试', retry_after: rate.retryAfter }, { 'Retry-After': String(rate.retryAfter) });
      }
      const body = await readBody(req);
      if (!body || !body.device_id || !body.password || typeof body.password !== 'string')
        return json(res, 400, { ok: false, error: '需要 device_id 和 password' });
      const deviceId = String(body.device_id);
      let requesterId = null;
      if (body.requester_device_id !== undefined && body.requester_device_id !== null && body.requester_device_id !== '') {
        requesterId = String(body.requester_device_id);
        if (!/^[0-9]{9}$/.test(requesterId))
          return json(res, 400, { ok: false, error: 'requester_device_id 必须为 9 位数字' });
      }
      const lockSec = getDeviceLock(deviceId, now);
      if (lockSec > 0) {
        audit('authorize_fail', { device_id: deviceId, requester_device_id: requesterId, source, reason: 'locked' });
        return json(res, 429, { ok: false, error: '尝试过于频繁，请稍后再试', retry_after: lockSec }, { 'Retry-After': String(lockSec) });
      }
      const d = db.devices[deviceId];
      // 设备不存在或未设置密码时也执行一次 scrypt，降低时序侧信道差异
      const salt = (d && d.password && d.password.salt) ? d.password.salt : DUMMY_SALT;
      const calc = scryptHash(body.password, salt);
      const ok = !!(d && d.password && d.password.hash && safeEqualHex(calc, d.password.hash));
      if (!ok) {
        const fr = recordPasswordFailure(deviceId, now);
        audit('authorize_fail', {
          device_id: deviceId, requester_device_id: requesterId, source,
          reason: !d ? 'unknown_device' : !d.password ? 'no_password' : 'bad_password',
          failures: fr.failures, locked: fr.locked
        });
        if (fr.locked) {
          return json(res, 429, { ok: false, error: '尝试过于频繁，请稍后再试', retry_after: fr.retryAfter }, { 'Retry-After': String(fr.retryAfter) });
        }
        return json(res, 401, { ok: false, error: '设备码或密码错误' });
      }
      clearPasswordFailures(deviceId);
      pruneTickets(now);
      const ticket = crypto.randomBytes(32).toString('hex');
      const expires = now + TICKET_TTL_MS;
      db.connectTickets[sha256Hex(ticket)] = {
        device_id: deviceId,
        requester_device_id: requesterId,
        created: now,
        expires
      };
      saveDb();
      audit('authorize_ok', { device_id: deviceId, requester_device_id: requesterId, source });
      return json(res, 200, {
        ok: true,
        ticket,
        expires_in: Math.floor(TICKET_TTL_MS / 1000),
        device_id: deviceId
      });
    }

    // 授权票据校验（供打洞服务器调用；一次性，校验成功即销毁）
    if (req.method === 'POST' && url === '/api/ticket/verify') {
      const body = await readBody(req);
      if (!body || !body.ticket || !body.device_id)
        return json(res, 400, { ok: false, error: '需要 ticket 和 device_id' });
      const now = Date.now();
      const key = sha256Hex(body.ticket);
      const rec = db.connectTickets[key];
      if (!rec) {
        audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'not_found' });
        return json(res, 200, { ok: false, error: '票据无效或已过期' });
      }
      if (now > rec.expires) {
        delete db.connectTickets[key];
        saveDb();
        audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'expired' });
        return json(res, 200, { ok: false, error: '票据无效或已过期' });
      }
      if (String(body.device_id) !== rec.device_id) {
        audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'target_mismatch' });
        return json(res, 200, { ok: false, error: '票据与目标设备不匹配' });
      }
      const requesterId = body.requester_device_id ? String(body.requester_device_id) : null;
      if (rec.requester_device_id && rec.requester_device_id !== requesterId) {
        audit('ticket_verify_fail', { device_id: rec.device_id, requester_device_id: requesterId, reason: 'requester_mismatch' });
        return json(res, 200, { ok: false, error: '票据与发起设备不匹配' });
      }
      delete db.connectTickets[key];
      saveDb();
      audit('ticket_verify_ok', { device_id: rec.device_id, requester_device_id: rec.requester_device_id || requesterId });
      return json(res, 200, { ok: true, device_id: rec.device_id, requester_device_id: rec.requester_device_id || requesterId });
    }

    // token 校验（供其他服务调用）
    if (req.method === 'POST' && url === '/api/verify') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      return json(res, 200, { ok: true, user });
    }

    // ========== 扩展 API（2026-12-31：设备管理 / 历史 / 通知 / 密码重置 / 壁纸） ==========
    // 形如 /api/device/{deviceId}/{rename|remove|favorite|wallpaper}
    const mDev = url.match(/^\/api\/device\/([^/]+)\/(rename|remove|favorite|wallpaper)$/);
    if (mDev) {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const [, rawId, action] = mDev;
      if (!validDeviceId(rawId))
        return json(res, 400, { ok: false, code: 'INVALID_DEVICE_ID', error: 'deviceId 格式无效' });
      const deviceId = rawId;
      const d = db.devices[deviceId];

      if (action === 'rename' && req.method === 'POST') {
        if (!d) return json(res, 404, { ok: false, code: 'DEVICE_NOT_FOUND', error: '设备不存在' });
        if (d.owner !== user) return json(res, 403, { ok: false, code: 'DEVICE_NOT_OWNED', error: '设备不属于当前账号' });
        const body = await readBody(req);
        if (!body || typeof body.name !== 'string')
          return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 name 字符串字段' });
        const name = body.name.trim();
        const n = codepointLen(name);
        if (n < 1 || n > NAME_MAX_CODEPOINTS)
          return json(res, 400, { ok: false, code: 'INVALID_NAME', error: `设备名称需 1-${NAME_MAX_CODEPOINTS} 个字符` });
        d.name = name;
        saveDb();
        audit('device_renamed', { device_id: deviceId, owner: user });
        return json(res, 200, { ok: true, device_id: deviceId, name });
      }

      if (action === 'remove' && req.method === 'POST') {
        if (!d) return json(res, 404, { ok: false, code: 'DEVICE_NOT_FOUND', error: '设备不存在' });
        if (d.owner !== user) return json(res, 403, { ok: false, code: 'DEVICE_NOT_OWNED', error: '设备不属于当前账号' });
        delete db.devices[deviceId];
        revokeTicketsForDevice(deviceId);
        deleteWallpaperFile(deviceId);
        saveDb();
        audit('device_removed', { device_id: deviceId, owner: user, source: clientSource(req) });
        return json(res, 200, { ok: true });
      }

      if (action === 'favorite' && req.method === 'POST') {
        if (!d) return json(res, 404, { ok: false, code: 'DEVICE_NOT_FOUND', error: '设备不存在' });
        if (d.owner !== user) return json(res, 403, { ok: false, code: 'DEVICE_NOT_OWNED', error: '设备不属于当前账号' });
        const body = await readBody(req);
        if (!body || typeof body.on !== 'boolean')
          return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 on 布尔字段' });
        d.favorite = body.on;
        saveDb();
        return json(res, 200, { ok: true, device_id: deviceId, favorite: d.favorite });
      }

      if (action === 'wallpaper' && req.method === 'POST') {
        if (!d) return json(res, 404, { ok: false, code: 'DEVICE_NOT_FOUND', error: '设备不存在' });
        if (d.owner !== user) return json(res, 403, { ok: false, code: 'DEVICE_NOT_OWNED', error: '设备不属于当前账号' });
        const rl = rateLimit('wallpaper:' + user, 30, 60 * 1000);
        if (!rl.ok)
          return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '请求过于频繁，请稍后再试', retry_after: rl.retryAfter }, { 'Retry-After': String(rl.retryAfter) });
        if (!d.wallpaper && countWallpapers(user) >= WALLPAPER_PER_ACCOUNT)
          return json(res, 403, { ok: false, code: 'WALLPAPER_QUOTA', error: `每账号最多 ${WALLPAPER_PER_ACCOUNT} 张壁纸` });
        const ct = String(req.headers['content-type'] || '');
        if (!ct.toLowerCase().startsWith('image/jpeg'))
          return json(res, 400, { ok: false, code: 'NOT_JPEG', error: '壁纸必须为 image/jpeg' });
        const r = await readRawBody(req, WALLPAPER_MAX_BYTES);
        if (r.tooLarge)
          return json(res, 413, { ok: false, code: 'BODY_TOO_LARGE', error: `壁纸不能超过 ${Math.floor(WALLPAPER_MAX_BYTES / 1024)}KB` });
        if (!r.ok || !isJpeg(r.buf))
          return json(res, 400, { ok: false, code: 'NOT_JPEG', error: '壁纸内容不是有效的 JPEG' });
        const dims = parseJpegSize(r.buf);
        if (dims && (dims.width > 8192 || dims.height > 8192))
          return json(res, 400, { ok: false, code: 'IMAGE_TOO_LARGE', error: '壁纸尺寸过大（建议 1600x900，上限 8192）' });
        fs.mkdirSync(WALLPAPER_DIR, { recursive: true });
        const target = path.join(WALLPAPER_DIR, deviceId + '.jpg');
        const tmp = target + '.tmp';
        fs.writeFileSync(tmp, r.buf);
        fs.renameSync(tmp, target);
        d.wallpaper = { size: r.buf.length, updated: Date.now() };
        saveDb();
        pushNotification(user, '壁纸已更新', `设备 ${deviceId} 的壁纸已更新`);
        saveDb();
        audit('wallpaper_uploaded', { device_id: deviceId, owner: user, size: r.buf.length });
        return json(res, 200, { ok: true, device_id: deviceId, size: r.buf.length });
      }

      return json(res, 404, { ok: false, code: 'NOT_FOUND', error: '未知接口' });
    }

    // 壁纸静态访问（公开读；deviceId 严格 9 位数字，无路径穿越风险）
    const mWp = url.match(/^\/wallpaper\/([^/]+)$/);
    if (mWp && req.method === 'GET') {
      const id = mWp[1];
      if (!validDeviceId(id))
        return json(res, 400, { ok: false, code: 'INVALID_DEVICE_ID', error: 'deviceId 格式无效' });
      try {
        const buf = fs.readFileSync(path.join(WALLPAPER_DIR, id + '.jpg'));
        res.writeHead(200, { 'Content-Type': 'image/jpeg', 'Content-Length': buf.length, 'Cache-Control': 'public, max-age=600' });
        return res.end(buf);
      } catch (e) {
        return json(res, 404, { ok: false, code: 'NOT_FOUND', error: '壁纸不存在' });
      }
    }

    // 收藏设备列表
    if (req.method === 'GET' && url === '/api/device/favorites') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const devices = Object.entries(db.devices)
        .filter(([, d]) => d.owner === user && d.favorite)
        .map(([id, d]) => ({ device_id: id, name: d.name, created: d.created, has_wallpaper: !!d.wallpaper }));
      return json(res, 200, { ok: true, devices });
    }

    // 记录连接历史
    if (req.method === 'POST' && url === '/api/device/history') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const body = await readBody(req);
      if (!body || !validDeviceId(body.deviceId))
        return json(res, 400, { ok: false, code: 'INVALID_DEVICE_ID', error: 'deviceId 格式无效' });
      if (!HISTORY_ACTIONS.includes(body.action))
        return json(res, 400, { ok: false, code: 'INVALID_ACTION', error: 'action 只能是 connect/disconnect/fail' });
      let ts = body.ts === undefined || body.ts === null ? Date.now() : Number(body.ts);
      if (!Number.isFinite(ts))
        return json(res, 400, { ok: false, code: 'INVALID_TS', error: 'ts 必须是毫秒时间戳数字' });
      const arr = db.history[user] || (db.history[user] = []);
      arr.unshift({ device_id: String(body.deviceId), action: String(body.action), ts: Math.floor(ts) });
      if (arr.length > HISTORY_MAX_PER_USER) arr.length = HISTORY_MAX_PER_USER;
      saveDb();
      return json(res, 200, { ok: true });
    }

    // 查询连接历史（按账号倒序，limit 分页）
    if (req.method === 'GET' && url === '/api/device/history') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const query = new URL(req.url, 'http://localhost').searchParams;
      let limit = Number(query.get('limit') || 50);
      if (!Number.isFinite(limit)) limit = 50;
      limit = Math.max(1, Math.min(200, Math.floor(limit)));
      const all = db.history[user] || [];
      return json(res, 200, { ok: true, items: all.slice(0, limit), total: all.length });
    }

    // 通知列表
    if (req.method === 'GET' && url === '/api/notifications') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const items = db.notifications[user] || [];
      return json(res, 200, { ok: true, items, unread: items.filter(n => !n.read).length });
    }

    // 标记通知已读
    if (req.method === 'POST' && url === '/api/notifications/read') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const body = await readBody(req);
      if (!body || !Array.isArray(body.ids) || body.ids.some(x => typeof x !== 'string') || body.ids.length > 500)
        return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 ids 字符串数组（≤500）' });
      const set = new Set(body.ids);
      let updated = 0;
      for (const n of db.notifications[user] || []) {
        if (set.has(n.id) && !n.read) { n.read = true; updated++; }
      }
      if (updated) saveDb();
      return json(res, 200, { ok: true, updated });
    }

    // 申请密码重置（限速：账号+来源 IP 双维度；令牌只存 SHA-256 摘要）
    // account 支持两种形态：用户名（走旧 DEV 日志通道）或邮箱（走萝卜芽代发，2027-01-01）。
    if (req.method === 'POST' && url === '/api/account/password-reset-request') {
      const now = Date.now();
      const source = clientSource(req);
      const body = await readBody(req);
      const account = body && typeof body.account === 'string' ? body.account.trim() : '';
      if (!account)
        return json(res, 400, { ok: false, code: 'INVALID_ACCOUNT', error: '账号格式无效' });
      // —— 邮箱路径：防枚举，无论是否绑定 P2PRemote 账号都统一响应"已发送"（真实门槛在验码）——
      if (account.includes('@')) {
        if (!LUOBYA_ENABLED)
          return json(res, 503, { ok: false, code: 'EMAIL_CHANNEL_DISABLED', error: '邮箱验证码通道未启用' });
        const email = normalizeEmail(account);
        if (!EMAIL_RE.test(email))
          return json(res, 400, { ok: false, code: 'INVALID_EMAIL', error: '邮箱格式无效' });
        const byEmail = rateLimit('reset-req:email:' + email, RESET_REQ_MAX_ACCOUNT, RESET_RATE_WINDOW_MS, now);
        const byIp = rateLimit('reset-req:ip:' + source, RESET_REQ_MAX_IP, RESET_RATE_WINDOW_MS, now);
        if (!byEmail.ok || !byIp.ok) {
          const retryAfter = Math.max(byEmail.retryAfter, byIp.retryAfter);
          audit('password_reset_request_rate_limited', { email, source });
          return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '请求过于频繁，请稍后再试', retry_after: retryAfter }, { 'Retry-After': String(retryAfter) });
        }
        const r = await lbySendCode(email, 'reset');
        if (!r.ok) {
          audit('password_reset_email_send_fail', { email, source, reason: r.code });
          return json(res, 502, { ok: false, code: r.code, error: r.error });
        }
        audit('password_reset_request_email', { email, source });
        return json(res, 200, { ok: true, resetTokenSent: true, viaEmail: true, expireIn: r.expireIn, resendAfter: r.resendAfter });
      }
      if (!/^[a-zA-Z0-9_\-]{3,32}$/.test(account))
        return json(res, 400, { ok: false, code: 'INVALID_ACCOUNT', error: '账号格式无效' });
      const byAccount = rateLimit('reset-req:acct:' + account, RESET_REQ_MAX_ACCOUNT, RESET_RATE_WINDOW_MS, now);
      const byIp = rateLimit('reset-req:ip:' + source, RESET_REQ_MAX_IP, RESET_RATE_WINDOW_MS, now);
      if (!byAccount.ok || !byIp.ok) {
        const retryAfter = Math.max(byAccount.retryAfter, byIp.retryAfter);
        audit('password_reset_request_rate_limited', { account, source });
        return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '请求过于频繁，请稍后再试', retry_after: retryAfter }, { 'Retry-After': String(retryAfter) });
      }
      const exists = !!db.users[account];
      if (exists) {
        const token = crypto.randomBytes(32).toString('hex');
        const key = sha256Hex(token);
        // 同一账号只保留最新一张重置令牌，防止堆积
        for (const [k, t] of Object.entries(db.resets)) {
          if (t.user === account) delete db.resets[k];
        }
        db.resets[key] = { user: account, created: now, expires: now + RESET_TTL_MS };
        saveDb();
        // ⚠️ 当前为开发投递通道（服务端日志输出令牌），生产启用前必须接入邮件/短信服务
        await deliverResetToken(account, token, source);
        pushNotification(account, '密码重置申请', '收到密码重置申请，如非本人操作请及时检查账号安全。');
        saveDb();
        audit('password_reset_request', { account, source });
      } else {
        audit('password_reset_request_unknown_account', { account, source });
      }
      // resetTokenSent 仅在账号存在时为 true（便于客户端提示；如需防枚举可在网关统一改写）
      return json(res, 200, { ok: true, resetTokenSent: exists });
    }

    // 确认密码重置（令牌单次有效、10 分钟过期、失败次数限制+锁定）
    // account 支持邮箱：先解析为对应 P2PRemote 用户名，其余逻辑不变。
    if (req.method === 'POST' && url === '/api/account/password-reset-confirm') {
      const now = Date.now();
      const source = clientSource(req);
      const body = await readBody(req);
      let account = body && typeof body.account === 'string' ? body.account.trim() : '';
      if (account.includes('@')) {
        if (!EMAIL_RE.test(normalizeEmail(account)))
          return json(res, 400, { ok: false, code: 'INVALID_EMAIL', error: '邮箱格式无效' });
        const resolved = findByEmail(account);
        if (!resolved)
          return json(res, 400, { ok: false, code: 'EMAIL_NOT_BOUND_P2P', error: '该邮箱未绑定任何 P2PRemote 账号' });
        account = resolved;
      }
      if (!/^[a-zA-Z0-9_\-]{3,32}$/.test(account))
        return json(res, 400, { ok: false, code: 'INVALID_ACCOUNT', error: '账号格式无效' });
      if (!body || typeof body.token !== 'string' || !body.token)
        return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 token 字段' });
      if (typeof body.newPassword !== 'string' || body.newPassword.length < PASSWORD_MIN_LEN || body.newPassword.length > PASSWORD_MAX_LEN)
        return json(res, 400, { ok: false, code: 'INVALID_PASSWORD', error: `密码需为 ${PASSWORD_MIN_LEN}-${PASSWORD_MAX_LEN} 位` });
      const rl = rateLimit('reset-confirm:acct:' + account, RESET_CONFIRM_MAX, RESET_RATE_WINDOW_MS, now);
      if (!rl.ok)
        return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '请求过于频繁，请稍后再试', retry_after: rl.retryAfter }, { 'Retry-After': String(rl.retryAfter) });
      const lockSec = getResetLock(account, now);
      if (lockSec > 0)
        return json(res, 429, { ok: false, code: 'LOCKED', error: '尝试过于频繁，请稍后再试', retry_after: lockSec }, { 'Retry-After': String(lockSec) });
      const key = sha256Hex(body.token);
      const rec = db.resets[key];
      const valid = !!(rec && rec.user === account && now <= rec.expires);
      if (!valid) {
        if (rec && rec.user === account && now > rec.expires) delete db.resets[key]; // 过期即清理
        const fr = recordResetFailure(account, now);
        audit('password_reset_confirm_fail', { account, source, reason: !rec ? 'not_found' : rec.user !== account ? 'account_mismatch' : 'expired', locked: fr.locked });
        if (fr.locked)
          return json(res, 429, { ok: false, code: 'LOCKED', error: '尝试过于频繁，请稍后再试', retry_after: fr.retryAfter }, { 'Retry-After': String(fr.retryAfter) });
        return json(res, 400, { ok: false, code: 'RESET_TOKEN_INVALID', error: '重置令牌无效或已过期' });
      }
      // 令牌单次使用：立即销毁，并清理该账号其他未用令牌
      delete db.resets[key];
      for (const [k, t] of Object.entries(db.resets)) {
        if (t.user === account) delete db.resets[k];
      }
      const salt = crypto.randomBytes(16).toString('hex');
      db.users[account] = { salt, hash: scryptHash(body.newPassword, salt), created: db.users[account].created, email: db.users[account].email };
      // 密码已变更：吊销该账号全部登录 token
      for (const [tk, t] of Object.entries(db.tokens)) {
        if (t.user === account) delete db.tokens[tk];
      }
      resetFailures.delete('reset-fail:' + account);
      saveDb();
      pushNotification(account, '密码已重置', '账号密码刚刚被重置，如非本人操作请立即联系管理员。');
      saveDb();
      audit('password_reset_ok', { account, source });
      return json(res, 200, { ok: true });
    }
    // 邮箱发码（萝卜芽代发）。purpose=bind 需登录；purpose=reset 公开（防枚举：统一响应）。
    if (req.method === 'POST' && url === '/api/account/email/send-code') {
      if (!LUOBYA_ENABLED)
        return json(res, 503, { ok: false, code: 'EMAIL_CHANNEL_DISABLED', error: '邮箱验证码通道未启用' });
      const source = clientSource(req);
      const body = await readBody(req);
      const email = normalizeEmail(body && body.email);
      const purpose = body && body.purpose === 'reset' ? 'reset' : body && body.purpose === 'bind' ? 'bind' : '';
      if (!EMAIL_RE.test(email))
        return json(res, 400, { ok: false, code: 'INVALID_EMAIL', error: '邮箱格式无效' });
      if (!purpose)
        return json(res, 400, { ok: false, code: 'INVALID_PURPOSE', error: 'purpose 只能是 bind/reset' });
      if (purpose === 'bind') {
        const user = checkToken(getAuth(req));
        if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      }
      const byEmail = rateLimit('email-code:' + email, EMAIL_MAX_PER_HOUR, RESET_RATE_WINDOW_MS, Date.now());
      const byIp = rateLimit('email-code:ip:' + source, RESET_REQ_MAX_IP, RESET_RATE_WINDOW_MS, Date.now());
      if (!byEmail.ok || !byIp.ok) {
        const retryAfter = Math.max(byEmail.retryAfter, byIp.retryAfter);
        audit('email_send_code_rate_limited', { email, purpose, source });
        return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '发送过于频繁，请稍后再试', retry_after: retryAfter }, { 'Retry-After': String(retryAfter) });
      }
      const r = await lbySendCode(email, purpose);
      if (!r.ok) {
        audit('email_send_code_fail', { email, purpose, source, reason: r.code });
        return json(res, 502, { ok: false, code: r.code, error: r.error });
      }
      audit('email_send_code', { email, purpose, source });
      return json(res, 200, { ok: true, expireIn: r.expireIn, resendAfter: r.resendAfter });
    }

    // 绑定邮箱确认（需登录）：萝卜芽验码通过即证明邮箱所有权，写入 P2PRemote 账号。
    if (req.method === 'POST' && url === '/api/account/email/bind-confirm') {
      if (!LUOBYA_ENABLED)
        return json(res, 503, { ok: false, code: 'EMAIL_CHANNEL_DISABLED', error: '邮箱验证码通道未启用' });
      const source = clientSource(req);
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      const body = await readBody(req);
      const email = normalizeEmail(body && body.email);
      const code = body && typeof body.code === 'string' ? body.code.trim() : '';
      if (!EMAIL_RE.test(email))
        return json(res, 400, { ok: false, code: 'INVALID_EMAIL', error: '邮箱格式无效' });
      if (!code || code.length > 12)
        return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 code 字段' });
      const rl = rateLimit('email-bind:' + user, RESET_CONFIRM_MAX, RESET_RATE_WINDOW_MS, Date.now());
      if (!rl.ok)
        return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '尝试过于频繁，请稍后再试', retry_after: rl.retryAfter }, { 'Retry-After': String(rl.retryAfter) });
      const v = await lbyVerifyCode(email, code);
      if (!v.ok) {
        audit('email_bind_fail', { user, email, source, reason: v.code });
        return json(res, 400, { ok: false, code: v.code, error: v.error });
      }
      const owner = findByEmail(email);
      if (owner && owner !== user) {
        audit('email_bind_conflict', { user, email, source, owner });
        return json(res, 409, { ok: false, code: 'EMAIL_TAKEN', error: '该邮箱已绑定其他 P2PRemote 账号' });
      }
      db.users[user] = db.users[user] || {};
      db.users[user].email = email;
      saveDb();
      pushNotification(user, '邮箱绑定成功', '账号已绑定邮箱 ' + email + '，可用于找回密码。');
      saveDb();
      audit('email_bind_ok', { user, email, source });
      return json(res, 200, { ok: true, email });
    }

    // 邮箱验证码验码换重置令牌（公开；萝卜芽代验通过 → 发放 P2PRemote 重置令牌）。
    // 令牌经 HTTPS 返回给"刚刚证明拥有该邮箱"的请求方，等价于邮件投递；令牌仍单次有效。
    if (req.method === 'POST' && url === '/api/account/password-reset-verify-code') {
      const now = Date.now();
      const source = clientSource(req);
      if (!LUOBYA_ENABLED)
        return json(res, 503, { ok: false, code: 'EMAIL_CHANNEL_DISABLED', error: '邮箱验证码通道未启用' });
      const body = await readBody(req);
      const email = normalizeEmail(body && body.email);
      const code = body && typeof body.code === 'string' ? body.code.trim() : '';
      if (!EMAIL_RE.test(email))
        return json(res, 400, { ok: false, code: 'INVALID_EMAIL', error: '邮箱格式无效' });
      if (!code || code.length > 12)
        return json(res, 400, { ok: false, code: 'INVALID_BODY', error: '需要 code 字段' });
      const rl = rateLimit('reset-verify:email:' + email, RESET_CONFIRM_MAX, RESET_RATE_WINDOW_MS, now);
      const rIp = rateLimit('reset-verify:ip:' + source, RESET_CONFIRM_MAX * 2, RESET_RATE_WINDOW_MS, now);
      if (!rl.ok || !rIp.ok) {
        const retryAfter = Math.max(rl.retryAfter, rIp.retryAfter);
        audit('password_reset_verify_rate_limited', { email, source });
        return json(res, 429, { ok: false, code: 'RATE_LIMITED', error: '尝试过于频繁，请稍后再试', retry_after: retryAfter }, { 'Retry-After': String(retryAfter) });
      }
      const lockSec = getResetLock('email:' + email, now);
      if (lockSec > 0)
        return json(res, 429, { ok: false, code: 'LOCKED', error: '尝试过于频繁，请稍后再试', retry_after: lockSec }, { 'Retry-After': String(lockSec) });
      const v = await lbyVerifyCode(email, code);
      if (!v.ok) {
        const fr = recordResetFailure('email:' + email, now);
        audit('password_reset_verify_fail', { email, source, reason: v.code, locked: fr.locked });
        if (fr.locked)
          return json(res, 429, { ok: false, code: 'LOCKED', error: '尝试过于频繁，请稍后再试', retry_after: fr.retryAfter }, { 'Retry-After': String(fr.retryAfter) });
        return json(res, 400, { ok: false, code: v.code, error: v.error });
      }
      const account = findByEmail(email);
      if (!account) {
        // 邮箱在萝卜芽真实存在但未绑定任何 P2PRemote 账号：不发放令牌
        audit('password_reset_verify_no_p2p_account', { email, source });
        return json(res, 400, { ok: false, code: 'EMAIL_NOT_BOUND_P2P', error: '该邮箱未绑定任何 P2PRemote 账号，请先登录后在设置中绑定邮箱' });
      }
      const token = crypto.randomBytes(32).toString('hex');
      const key = sha256Hex(token);
      for (const [k, t] of Object.entries(db.resets)) {
        if (t.user === account) delete db.resets[k];
      }
      db.resets[key] = { user: account, created: now, expires: now + RESET_TTL_MS };
      saveDb();
      pushNotification(account, '密码重置验证通过', '邮箱 ' + email + ' 刚刚通过验证码验证并申请了密码重置，如非本人操作请及时检查账号安全。');
      saveDb();
      audit('password_reset_verify_ok', { email, account, source });
      return json(res, 200, { ok: true, account, resetToken: token, expiresInMs: RESET_TTL_MS });
    }

    // 查询当前账号绑定的邮箱（需登录）
    if (req.method === 'GET' && url === '/api/account/email') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, code: 'AUTH_INVALID', error: 'token 无效或过期' });
      return json(res, 200, { ok: true, email: db.users[user] && db.users[user].email || null });
    }

    // ========== 扩展 API 结束 ==========

    return json(res, 404, { ok: false, error: '未知接口' });
  } catch (e) {
    return json(res, 500, { ok: false, error: '服务器内部错误' });
  }
});

server.listen(PORT, '0.0.0.0', () => {
  console.log(`[AuthServer] listening on 0.0.0.0:${PORT}`);
});
