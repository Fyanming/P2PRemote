// 注册/登录服务器 (AuthServer)
// 运行在中继服务器上，TCP 8080，HTTP/HTTPS 双栈 JSON API
// 数据存储：JSON 文件（默认同目录 data.json，可用环境变量 P2P_AUTH_DATA 覆盖）
// 依赖：仅 Node.js 标准库
const http = require('http');
const https = require('https');
const net = require('net');
const fs = require('fs');
const fsp = fs.promises;
const path = require('path');
const crypto = require('crypto');

function envInt(name, def) {
  const v = Number(process.env[name]);
  return Number.isFinite(v) && v > 0 ? Math.floor(v) : def;
}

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
const IDENTITY_RATE_WINDOW_MS = 60 * 1000;
const IDENTITY_RATE_MAX = Number(process.env.P2P_IDENTITY_RATE_MAX || 60); // 每来源每分钟公钥登记上限
const DUMMY_SALT = '00000000000000000000000000000000';

// ---------- E2E / HTTPS 配置（架构文档 §9.1） ----------
const TLS_CERT_PATH = process.env.P2P_AUTH_TLS_CERT || path.join(__dirname, 'certs', 'auth-cert.pem');
const TLS_KEY_PATH = process.env.P2P_AUTH_TLS_KEY || path.join(__dirname, 'certs', 'auth-key.pem');
const ALLOW_HTTP = process.env.P2P_AUTH_ALLOW_HTTP !== '0';
const TLS_MIN_VERSION = process.env.P2P_AUTH_TLS_MIN_VERSION || 'TLSv1.2';
const MIN_CLIENT_VERSION = (process.env.P2P_MIN_CLIENT_VERSION || '').trim(); // 空=不强制升级
const E2E_MIN_CLIENT_VERSION = (process.env.P2P_E2E_MIN_CLIENT_VERSION || '0.3.0').trim();
// 抗 slowloris / 连接耗尽（DEF-22）：首字节超时、请求头/请求体超时、最大并发连接数
const FIRST_BYTE_TIMEOUT_MS = envInt('P2P_AUTH_FIRST_BYTE_TIMEOUT_MS', 3000);
const HEADERS_TIMEOUT_MS = envInt('P2P_AUTH_HEADERS_TIMEOUT_MS', 10000);
const REQUEST_TIMEOUT_MS = envInt('P2P_AUTH_REQUEST_TIMEOUT_MS', 15000);
const MAX_CONNECTIONS = envInt('P2P_AUTH_MAX_CONNECTIONS', 1024);

// ---------- 存储层 ----------
let db = { users: {}, tokens: {}, devices: {} }; // users: name->{salt,hash,created}; tokens: token->{user,expire}; devices: id->{secret,owner,created,password?,identity_pub?,identity_updated?}
try { db = JSON.parse(fs.readFileSync(DATA_FILE, 'utf8')); } catch (e) {}
db.users = db.users || {};
db.tokens = db.tokens || {};
db.devices = db.devices || {};
db.connectTickets = db.connectTickets || {}; // sha256(ticket)->{device_id,requester_device_id,created,expires}

// 异步原子写盘（串行队列）：避免 writeFileSync/renameSync 阻塞事件循环；每次调用快照按调用顺序落盘
let saveChain = Promise.resolve();
function saveDb() {
  const payload = JSON.stringify(db);
  const task = saveChain.then(async () => {
    const tmp = DATA_FILE + '.tmp';
    await fsp.writeFile(tmp, payload);
    await fsp.rename(tmp, DATA_FILE);
  });
  saveChain = task.catch(() => {});
  return task;
}

// ---------- 内存安全状态（限速/失败锁定；重启后重置，票据仍持久化） ----------
const passwordFailures = new Map(); // device_id -> { failures:[ts], lockedUntil }
const authorizeRate = new Map();    // source -> [ts]
const identityRate = new Map();     // source -> [ts]
const socketDeadlines = new Map();  // socket -> { headersAt, requestAt }（手工分流下自行执行 HTTP 读超时）

// ---------- 工具 ----------
// 异步 scrypt（libuv 线程池，默认参数与 scryptSync 一致，哈希兼容）：不阻塞事件循环
function scryptHash(password, salt) {
  return new Promise((resolve, reject) => {
    crypto.scrypt(String(password), String(salt), 32, (err, derivedKey) => {
      if (err) reject(err);
      else resolve(derivedKey.toString('hex'));
    });
  });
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

// semver 逐段数字比较；无法解析返回 null（视为低于已配置门控）
function parseVersion(v) {
  if (typeof v !== 'string') return null;
  const m = /^(\d+)\.(\d+)\.(\d+)$/.exec(v.trim());
  if (!m) return null;
  return [Number(m[1]), Number(m[2]), Number(m[3])];
}

function compareVersion(a, b) {
  const pa = parseVersion(a);
  const pb = parseVersion(b);
  if (!pa || !pb) return null;
  for (let i = 0; i < 3; i++) {
    if (pa[i] !== pb[i]) return pa[i] < pb[i] ? -1 : 1;
  }
  return 0;
}

function versionBelow(version, min) {
  if (!min) return false;
  const c = compareVersion(version, min);
  return c === null || c < 0;
}

function isValidIdentityPub(s) {
  if (typeof s !== 'string') return false;
  if (!/^[A-Za-z0-9_-]{43}$/.test(s)) return false;
  let buf;
  try { buf = Buffer.from(s, 'base64url'); } catch (e) { return false; }
  if (buf.length !== 32) return false;
  return buf.toString('base64url') === s;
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
    let tooLarge = false;
    req.on('data', c => {
      if (tooLarge) return;
      size += c.length;
      if (size > 64 * 1024) {
        tooLarge = true;
        chunks = [];
        const err = new Error('body too large');
        err.code = 'BODY_TOO_LARGE';
        reject(err);
        return;
      }
      chunks.push(c);
    });
    req.on('end', () => {
      if (tooLarge) return;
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

// ---------- 审计（只记录事件与元数据，绝不记录密码/票据/公钥明文） ----------
// 异步串行追加：避免 appendFileSync 阻塞事件循环；失败不抛异常（沿用原静默容错）
let auditDirReady = false;
let auditChain = Promise.resolve();
function audit(event, fields) {
  const rec = Object.assign({ time: new Date().toISOString(), event }, fields || {});
  const line = JSON.stringify(rec) + '\n';
  const task = auditChain.then(async () => {
    if (!auditDirReady) {
      await fsp.mkdir(path.dirname(AUDIT_FILE), { recursive: true });
      auditDirReady = true;
    }
    await fsp.appendFile(AUDIT_FILE, line);
  }).catch(() => {});
  auditChain = task;
  return task;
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

function checkIdentityRate(source, now) {
  const winStart = now - IDENTITY_RATE_WINDOW_MS;
  let arr = identityRate.get(source) || [];
  arr = arr.filter(t => t > winStart);
  if (arr.length >= IDENTITY_RATE_MAX) {
    identityRate.set(source, arr);
    return { ok: false, retryAfter: Math.ceil((arr[0] + IDENTITY_RATE_WINDOW_MS - now) / 1000) };
  }
  arr.push(now);
  identityRate.set(source, arr);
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

// ---------- HTTPS 证书加载 ----------
let tlsOptions = null;
let certSha256 = null;
try {
  const certPem = fs.readFileSync(TLS_CERT_PATH);
  const keyPem = fs.readFileSync(TLS_KEY_PATH);
  const x509 = new crypto.X509Certificate(certPem);
  certSha256 = crypto.createHash('sha256').update(x509.raw).digest('hex');
  tlsOptions = { cert: certPem, key: keyPem, minVersion: TLS_MIN_VERSION };
} catch (e) {
  if (!ALLOW_HTTP) {
    console.error('[AuthServer] TLS 证书/私钥不可用且 P2P_AUTH_ALLOW_HTTP=0，拒绝启动: ' + e.message);
    process.exit(1);
  }
  console.warn('[AuthServer] TLS 证书/私钥不可用，仅以 HTTP 运行: ' + e.message);
}

// 定期清理过期 token 并落盘
setInterval(() => {
  let changed = false;
  const now = Date.now();
  for (const [tk, t] of Object.entries(db.tokens)) {
    if (now > t.expire) { delete db.tokens[tk]; changed = true; }
  }
  if (changed) saveDb().catch(() => {});
}, 3600 * 1000);

// 定期清理过期票据与内存状态
setInterval(() => {
  const now = Date.now();
  if (pruneTickets(now)) saveDb().catch(() => {});
  for (const [source, arr] of authorizeRate) {
    const kept = arr.filter(t => t > now - AUTHORIZE_RATE_WINDOW_MS);
    if (kept.length) authorizeRate.set(source, kept); else authorizeRate.delete(source);
  }
  for (const [source, arr] of identityRate) {
    const kept = arr.filter(t => t > now - IDENTITY_RATE_WINDOW_MS);
    if (kept.length) identityRate.set(source, kept); else identityRate.delete(source);
  }
  for (const [deviceId, g] of passwordFailures) {
    const active = (g.lockedUntil && g.lockedUntil > now) || g.failures.some(t => t > now - FAILURE_WINDOW_MS);
    if (!active) passwordFailures.delete(deviceId);
  }
}, 60 * 1000);

// ---------- 版本门控辅助 ----------
function isMinVersionExempt(method, pathname) {
  if (pathname === '/api/meta' && method === 'GET') return true;
  if (pathname === '/api/device/verify' && method === 'POST') return true;
  if (pathname === '/api/ticket/verify' && method === 'POST') return true;
  if (pathname === '/api/device/identity' && method === 'GET') return true;
  return false;
}

// ---------- 路由 ----------
async function handleRequest(req, res) {
  const sock = req.socket;
  // HTTPS 的 req.socket 是 TLSSocket，超时表记录在底层 net.Socket 上
  const rawSock = sock && !socketDeadlines.has(sock) && sock._parent ? sock._parent : sock;
  const deadline = rawSock ? socketDeadlines.get(rawSock) : null;
  if (deadline) {
    deadline.headersAt = 0;
    deadline.requestAt = Date.now() + REQUEST_TIMEOUT_MS;
  }
  if (res && res.once) {
    res.once('finish', () => {
      const e = rawSock && socketDeadlines.get(rawSock);
      if (e) {
        e.requestAt = 0;
        e.headersAt = Date.now() + HEADERS_TIMEOUT_MS; // keep-alive 下一请求头超时
      }
    });
  }
  let pathname;
  try { pathname = new URL(req.url, 'http://localhost').pathname; }
  catch (e) { pathname = req.url.split('?')[0]; }
  const clientVersion = typeof req.headers['x-p2p-client-version'] === 'string'
    ? req.headers['x-p2p-client-version'].trim() : null;
  const source = clientSource(req);
  try {
    // 硬性最低版本门控（P2P_MIN_CLIENT_VERSION 为空时禁用）
    if (MIN_CLIENT_VERSION && pathname.startsWith('/api/') && !isMinVersionExempt(req.method, pathname)) {
      if (versionBelow(clientVersion, MIN_CLIENT_VERSION)) {
        await audit('client_version_rejected', {
          source, path: pathname, client_version: clientVersion, reason: 'min_client_version'
        });
        return json(res, 426, {
          ok: false, code: 'CLIENT_VERSION_TOO_OLD', error: '客户端版本过低，请升级',
          min_client_version: MIN_CLIENT_VERSION
        });
      }
    }

    // 元数据（无鉴权，不受版本门控影响）
    if (req.method === 'GET' && pathname === '/api/meta') {
      return json(res, 200, {
        ok: true,
        protocol: 2,
        min_client_version: MIN_CLIENT_VERSION || null,
        e2e_min_client_version: E2E_MIN_CLIENT_VERSION || null,
        features: { e2e: true, device_identity: true, ticket: true, password: true },
        auth_tls: { https: !!tlsOptions, cert_sha256: certSha256 }
      });
    }

    // 用户注册
    if (req.method === 'POST' && pathname === '/api/register') {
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
      db.users[name] = { salt, hash: await scryptHash(pwd, salt), created: Date.now() };
      await saveDb();
      return json(res, 200, { ok: true });
    }

    // 用户登录
    if (req.method === 'POST' && pathname === '/api/login') {
      const body = await readBody(req);
      if (!body || !body.username || !body.password)
        return json(res, 400, { ok: false, error: '需要 username 和 password' });
      const u = db.users[String(body.username)];
      if (!u) return json(res, 401, { ok: false, error: '用户名或密码错误' });
      const hash = await scryptHash(String(body.password), u.salt);
      if (hash !== u.hash) return json(res, 401, { ok: false, error: '用户名或密码错误' });
      const token = crypto.randomBytes(24).toString('hex');
      db.tokens[token] = { user: String(body.username), expire: Date.now() + TOKEN_TTL_MS };
      await saveDb();
      // 顺便返回该用户名下已有的设备列表
      const devices = Object.entries(db.devices)
        .filter(([, d]) => d.owner === String(body.username))
        .map(([id, d]) => ({ device_id: id, created: d.created }));
      return json(res, 200, { ok: true, token, devices });
    }

    // 申请/绑定设备（需登录 token）
    if (req.method === 'POST' && pathname === '/api/device') {
      const token = getAuth(req);
      const user = checkToken(token);
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      // 生成 9 位设备 ID（不与现有冲突）
      let deviceId;
      do { deviceId = String(100000000 + Math.floor(Math.random() * 900000000)); }
      while (db.devices[deviceId]);
      const deviceSecret = crypto.randomBytes(24).toString('hex');
      db.devices[deviceId] = { secret: deviceSecret, owner: user, created: Date.now() };
      await saveDb();
      return json(res, 200, { ok: true, device_id: deviceId, device_secret: deviceSecret });
    }

    // 查询自己的设备列表（需登录 token）
    if (req.method === 'GET' && pathname === '/api/device') {
      const token = getAuth(req);
      const user = checkToken(token);
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      const devices = Object.entries(db.devices)
        .filter(([, d]) => d.owner === user)
        .map(([id, d]) => ({ device_id: id, created: d.created }));
      return json(res, 200, { ok: true, devices });
    }

    // 设备凭证校验（供打洞服务器调用）
    if (req.method === 'POST' && pathname === '/api/device/verify') {
      const body = await readBody(req);
      if (!body || !body.device_id || !body.device_secret)
        return json(res, 400, { ok: false, error: '需要 device_id 和 device_secret' });
      const d = db.devices[String(body.device_id)];
      if (!d) return json(res, 200, { ok: false, error: '设备不存在' });
      const ok = safeEqualHex(d.secret, body.device_secret);
      if (!ok) return json(res, 200, { ok: false });
      return json(res, 200, {
        ok: true,
        owner: d.owner,
        identity_pub: (typeof d.identity_pub === 'string' && d.identity_pub) ? d.identity_pub : null
      });
    }

    // 设备身份公钥登记/轮换（设备凭证放 body；需 E2E 版本门控）
    if (req.method === 'POST' && pathname === '/api/device/identity') {
      const body = await readBody(req);
      if (!body || !body.device_id || !body.device_secret || !body.identity_pub)
        return json(res, 400, { ok: false, error: '需要 device_id、device_secret 和 identity_pub' });
      const alg = (body.alg === undefined || body.alg === null || body.alg === '')
        ? 'ed25519' : String(body.alg);
      if (alg !== 'ed25519')
        return json(res, 400, { ok: false, error: '不支持的算法' });
      if (!isValidIdentityPub(body.identity_pub))
        return json(res, 400, { ok: false, error: 'identity_pub 必须为 32 字节 Ed25519 公钥' });
      if (versionBelow(clientVersion, E2E_MIN_CLIENT_VERSION)) {
        await audit('client_version_rejected', {
          source, path: pathname, client_version: clientVersion, reason: 'e2e_min_client_version'
        });
        return json(res, 426, {
          ok: false, code: 'E2E_CLIENT_VERSION_REQUIRED',
          error: '当前客户端版本不支持端到端认证，请升级',
          e2e_min_client_version: E2E_MIN_CLIENT_VERSION
        });
      }
      const deviceId = String(body.device_id);
      const d = db.devices[deviceId];
      if (!d || !safeEqualHex(d.secret, body.device_secret))
        return json(res, 401, { ok: false, error: '设备凭证无效' });
      const now = Date.now();
      const rate = checkIdentityRate(source, now);
      if (!rate.ok)
        return json(res, 429, { ok: false, error: '请求过于频繁，请稍后再试' });
      const hadPub = typeof d.identity_pub === 'string' && d.identity_pub.length > 0;
      const updated = hadPub && d.identity_pub !== body.identity_pub;
      if (!hadPub || updated) {
        d.identity_pub = body.identity_pub;
        d.identity_updated = now;
        await saveDb();
      }
      await audit('device_identity_set', {
        device_id: deviceId, owner: d.owner, updated, source
      });
      return json(res, 200, {
        ok: true, device_id: deviceId, identity_pub: body.identity_pub, updated
      });
    }

    // 设备身份公钥查询（供打洞服务器调用；只返回公钥）
    if (req.method === 'GET' && pathname === '/api/device/identity') {
      let deviceId = '';
      try { deviceId = new URL(req.url, 'http://localhost').searchParams.get('device_id') || ''; }
      catch (e) { deviceId = ''; }
      if (!/^[0-9]{9}$/.test(deviceId))
        return json(res, 400, { ok: false, error: '需要 9 位 device_id' });
      const d = db.devices[deviceId];
      if (!d) return json(res, 200, { ok: false, error: '设备不存在' });
      if (typeof d.identity_pub === 'string' && d.identity_pub) {
        return json(res, 200, {
          ok: true, device_id: deviceId, identity_pub: d.identity_pub,
          updated: d.identity_updated || null
        });
      }
      return json(res, 200, { ok: true, device_id: deviceId, identity_pub: null });
    }

    // 设置/更新设备连接密码（被控端用 device_id + device_secret 认证）
    if (req.method === 'POST' && pathname === '/api/device/password') {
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
      d.password = { salt, hash: await scryptHash(body.password, salt), updated: Date.now() };
      pruneTickets(Date.now());
      revokeTicketsForDevice(deviceId);
      await saveDb();
      clearPasswordFailures(deviceId);
      await audit('device_password_set', {
        device_id: deviceId, owner: d.owner, updated: hadPassword, source
      });
      return json(res, 200, { ok: true, device_id: deviceId, updated: hadPassword });
    }

    // 控制端凭设备码 + 连接密码申请短时授权票据
    if (req.method === 'POST' && pathname === '/api/device/authorize') {
      const now = Date.now();
      const rate = checkAuthorizeRate(source, now);
      if (!rate.ok) {
        await audit('authorize_fail', { device_id: null, source, reason: 'rate_limited' });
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
        await audit('authorize_fail', { device_id: deviceId, requester_device_id: requesterId, source, reason: 'locked' });
        return json(res, 429, { ok: false, error: '尝试过于频繁，请稍后再试', retry_after: lockSec }, { 'Retry-After': String(lockSec) });
      }
      const d = db.devices[deviceId];
      // 设备不存在或未设置密码时也执行一次 scrypt，降低时序侧信道差异
      const salt = (d && d.password && d.password.salt) ? d.password.salt : DUMMY_SALT;
      const calc = await scryptHash(body.password, salt);
      const ok = !!(d && d.password && d.password.hash && safeEqualHex(calc, d.password.hash));
      if (!ok) {
        const fr = recordPasswordFailure(deviceId, now);
        await audit('authorize_fail', {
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
      await saveDb();
      await audit('authorize_ok', { device_id: deviceId, requester_device_id: requesterId, source });
      return json(res, 200, {
        ok: true,
        ticket,
        expires_in: Math.floor(TICKET_TTL_MS / 1000),
        device_id: deviceId
      });
    }

    // 授权票据校验（供打洞服务器调用；一次性，校验成功即销毁）
    if (req.method === 'POST' && pathname === '/api/ticket/verify') {
      const body = await readBody(req);
      if (!body || !body.ticket || !body.device_id)
        return json(res, 400, { ok: false, error: '需要 ticket 和 device_id' });
      const now = Date.now();
      const key = sha256Hex(body.ticket);
      const rec = db.connectTickets[key];
      if (!rec) {
        await audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'not_found' });
        return json(res, 200, { ok: false, error: '票据无效或已过期' });
      }
      if (now > rec.expires) {
        delete db.connectTickets[key];
        await saveDb();
        await audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'expired' });
        return json(res, 200, { ok: false, error: '票据无效或已过期' });
      }
      if (String(body.device_id) !== rec.device_id) {
        await audit('ticket_verify_fail', { device_id: String(body.device_id), reason: 'target_mismatch' });
        return json(res, 200, { ok: false, error: '票据与目标设备不匹配' });
      }
      const requesterId = body.requester_device_id ? String(body.requester_device_id) : null;
      if (rec.requester_device_id && rec.requester_device_id !== requesterId) {
        await audit('ticket_verify_fail', { device_id: rec.device_id, requester_device_id: requesterId, reason: 'requester_mismatch' });
        return json(res, 200, { ok: false, error: '票据与发起设备不匹配' });
      }
      delete db.connectTickets[key];
      await saveDb();
      await audit('ticket_verify_ok', { device_id: rec.device_id, requester_device_id: rec.requester_device_id || requesterId });
      return json(res, 200, { ok: true, device_id: rec.device_id, requester_device_id: rec.requester_device_id || requesterId });
    }

    // token 校验（供其他服务调用）
    if (req.method === 'POST' && pathname === '/api/verify') {
      const user = checkToken(getAuth(req));
      if (!user) return json(res, 401, { ok: false, error: 'token 无效或过期' });
      return json(res, 200, { ok: true, user });
    }

    return json(res, 404, { ok: false, error: '未知接口' });
  } catch (e) {
    if (e && e.code === 'BODY_TOO_LARGE')
      return json(res, 413, { ok: false, error: '请求体过大' });
    return json(res, 500, { ok: false, error: '服务器内部错误' });
  }
}

// ---------- 双栈监听：同端口按首字节分流 TLS(0x16) 与明文 HTTP ----------
const httpOptions = {
  headersTimeout: HEADERS_TIMEOUT_MS,
  requestTimeout: REQUEST_TIMEOUT_MS
};
const httpServer = http.createServer(httpOptions, handleRequest);
let httpsServer = null;
if (tlsOptions) httpsServer = https.createServer(Object.assign({}, tlsOptions, httpOptions), handleRequest);
httpServer.headersTimeout = HEADERS_TIMEOUT_MS;
httpServer.requestTimeout = REQUEST_TIMEOUT_MS;
if (httpsServer) {
  httpsServer.headersTimeout = HEADERS_TIMEOUT_MS;
  httpsServer.requestTimeout = REQUEST_TIMEOUT_MS;
}

function armHttpTimeouts(socket) {
  const now = Date.now();
  socketDeadlines.set(socket, {
    headersAt: now + HEADERS_TIMEOUT_MS,
    requestAt: now + REQUEST_TIMEOUT_MS
  });
  socket.once('close', () => socketDeadlines.delete(socket));
}

// 手工分流下 http/https server 未 listen，Node 内置 connectionsCheckingInterval 不生效；
// 由本定时器执行请求头/请求体超时销毁（抗 slowloris）
const timeoutSweep = setInterval(() => {
  const now = Date.now();
  for (const [socket, e] of socketDeadlines) {
    if ((e.headersAt && now > e.headersAt) || (e.requestAt && now > e.requestAt)) {
      socketDeadlines.delete(socket);
      try { socket.destroy(); } catch (err) {}
    }
  }
}, Math.max(50, Math.min(500, HEADERS_TIMEOUT_MS, REQUEST_TIMEOUT_MS)));
timeoutSweep.unref();

const tcpServer = net.createServer({ pauseOnConnect: true }, socket => {
  socket.on('error', () => {});
  // 首字节阶段读超时：防止 slowloris 建连后不发数据长期占用连接
  let firstByteTimer = setTimeout(() => {
    try { socket.destroy(); } catch (e) {}
  }, FIRST_BYTE_TIMEOUT_MS);
  const clearFirstByteTimer = () => {
    if (firstByteTimer) { clearTimeout(firstByteTimer); firstByteTimer = null; }
  };
  socket.once('close', clearFirstByteTimer);
  const onReadable = () => {
    let first;
    try { first = socket.read(1); } catch (e) { socket.destroy(); return; }
    if (!first) {
      if (socket.readableEnded) socket.destroy();
      else socket.once('readable', onReadable); // 尚无数据：继续等待，超时由 firstByteTimer 兜底
      return;
    }
    clearFirstByteTimer();
    socket.unshift(first);
    armHttpTimeouts(socket);
    try {
      if (first[0] === 0x16 && httpsServer) {
        httpsServer.emit('connection', socket);
      } else if (ALLOW_HTTP) {
        httpServer.emit('connection', socket);
      } else {
        socket.destroy();
        return;
      }
      socket.resume();
    } catch (e) {
      socket.destroy();
    }
  };
  socket.once('readable', onReadable);
});

tcpServer.maxConnections = MAX_CONNECTIONS;
tcpServer.on('error', e => console.error('[AuthServer] server error:', e.message));
tcpServer.listen(PORT, '0.0.0.0', () => {
  console.log(`[AuthServer] listening on 0.0.0.0:${PORT} (https=${!!httpsServer}, http=${ALLOW_HTTP})`);
  if (certSha256) console.log(`[AuthServer] cert_sha256=${certSha256}`);
});
