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

// ---------- 存储层 ----------
let db = { users: {}, tokens: {}, devices: {} }; // users: name->{salt,hash,created}; tokens: token->{user,expire}; devices: id->{secret,owner,created,password?}
try { db = JSON.parse(fs.readFileSync(DATA_FILE, 'utf8')); } catch (e) {}
db.users = db.users || {};
db.tokens = db.tokens || {};
db.devices = db.devices || {};
db.connectTickets = db.connectTickets || {}; // sha256(ticket)->{device_id,requester_device_id,created,expires}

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

// 定期清理过期票据与内存状态
setInterval(() => {
  const now = Date.now();
  if (pruneTickets(now)) saveDb();
  for (const [source, arr] of authorizeRate) {
    const kept = arr.filter(t => t > now - AUTHORIZE_RATE_WINDOW_MS);
    if (kept.length) authorizeRate.set(source, kept); else authorizeRate.delete(source);
  }
  for (const [deviceId, g] of passwordFailures) {
    const active = (g.lockedUntil && g.lockedUntil > now) || g.failures.some(t => t > now - FAILURE_WINDOW_MS);
    if (!active) passwordFailures.delete(deviceId);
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
        .map(([id, d]) => ({ device_id: id, created: d.created }));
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
        .map(([id, d]) => ({ device_id: id, created: d.created }));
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

    return json(res, 404, { ok: false, error: '未知接口' });
  } catch (e) {
    return json(res, 500, { ok: false, error: '服务器内部错误' });
  }
});

server.listen(PORT, '0.0.0.0', () => {
  console.log(`[AuthServer] listening on 0.0.0.0:${PORT}`);
});
