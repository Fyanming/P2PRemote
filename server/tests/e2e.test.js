// P2PRemote 服务端 E2E 扩展测试（仅 Node.js 标准库）
// 覆盖：设备身份公钥登记/查询、Auth HTTPS 双栈与证书指纹、版本门控 426、
//       Punch 签名串与兼容矩阵、Auth 回调 fail-closed。
// 运行：node --test server/tests/e2e.test.js
const test = require('node:test');
const assert = require('node:assert/strict');
const http = require('node:http');
const https = require('node:https');
const net = require('node:net');
const tls = require('node:tls');
const dgram = require('node:dgram');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawn } = require('node:child_process');

const SERVER_DIR = path.resolve(__dirname, '..');
const AUTH_SCRIPT = path.join(SERVER_DIR, 'auth', 'auth-server.js');
const PUNCH_SCRIPT = path.join(SERVER_DIR, 'punch', 'punch-server.js');
const FIXTURE_CERT = path.join(__dirname, 'fixtures', 'auth-test-cert.pem');
const FIXTURE_KEY = path.join(__dirname, 'fixtures', 'auth-test-key.pem');
const CERT_PEM = fs.readFileSync(FIXTURE_CERT);
const CERT_PIN = crypto.createHash('sha256')
  .update(new crypto.X509Certificate(CERT_PEM).raw).digest('hex');
const NEW_HEADERS = { 'X-P2P-Client-Version': '0.3.0', 'X-P2P-Client-Protocol': '2' };

function makeTmp() {
  return fs.mkdtempSync(path.join(os.tmpdir(), 'p2p-e2e-'));
}

function freeTcpPort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer();
    s.on('error', reject);
    s.listen(0, '127.0.0.1', () => {
      const p = s.address().port;
      s.close(() => resolve(p));
    });
  });
}

function freeUdpPort() {
  return new Promise((resolve, reject) => {
    const s = dgram.createSocket('udp4');
    s.on('error', reject);
    s.bind(0, '127.0.0.1', () => {
      const p = s.address().port;
      s.close(() => resolve(p));
    });
  });
}

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

async function waitUntil(fn, timeoutMs, label, getLogs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (fn()) return;
    await sleep(25);
  }
  const logs = getLogs ? '\n--- logs ---\n' + getLogs().join('') : '';
  throw new Error('timeout waiting for ' + label + logs);
}

function stopProc(proc) {
  return new Promise(resolve => {
    if (!proc || proc.exitCode !== null || proc.signalCode) return resolve();
    let done = false;
    const finish = () => { if (!done) { done = true; resolve(); } };
    proc.once('exit', finish);
    try { proc.kill('SIGKILL'); } catch (e) {}
    setTimeout(finish, 1500).unref();
  });
}

async function startAuth(opts = {}) {
  const tmp = opts.tmp || makeTmp();
  const certDir = path.join(tmp, 'certs');
  fs.mkdirSync(certDir, { recursive: true });
  const certPath = path.join(certDir, 'auth-cert.pem');
  const keyPath = path.join(certDir, 'auth-key.pem');
  fs.copyFileSync(FIXTURE_CERT, certPath);
  fs.copyFileSync(FIXTURE_KEY, keyPath);
  const port = opts.port || await freeTcpPort();
  const env = Object.assign({}, process.env, {
    P2P_AUTH_PORT: String(port),
    P2P_AUTH_DATA: path.join(tmp, 'data.json'),
    P2P_AUTH_AUDIT: path.join(tmp, 'logs', 'auth-audit.log'),
    P2P_AUTH_TLS_CERT: certPath,
    P2P_AUTH_TLS_KEY: keyPath,
    P2P_AUTH_ALLOW_HTTP: '1',
    P2P_MIN_CLIENT_VERSION: '',
    P2P_E2E_MIN_CLIENT_VERSION: '0.3.0'
  }, opts.env || {});
  const proc = spawn(process.execPath, [AUTH_SCRIPT], { env, stdio: ['ignore', 'pipe', 'pipe'] });
  const logs = [];
  proc.stdout.on('data', d => logs.push(d.toString()));
  proc.stderr.on('data', d => logs.push(d.toString()));
  await waitUntil(() => logs.join('').includes('[AuthServer] listening'), 8000, 'AuthServer listen', () => logs);
  return {
    port, tmp, proc, logs,
    auditPath: env.P2P_AUTH_AUDIT,
    dataPath: env.P2P_AUTH_DATA,
    stop: () => stopProc(proc)
  };
}

async function startPunch(opts = {}) {
  const port = await freeUdpPort();
  const env = Object.assign({}, process.env, {
    P2P_PUNCH_PORT: String(port),
    P2P_AUTH_PUBLIC_HOST: '127.0.0.1',
    P2P_AUTH_PUBLIC_PORT: String(opts.authPort),
    P2P_AUTH_USE_TLS: '1',
    P2P_AUTH_TLS_PIN_SHA256: CERT_PIN,
    P2P_PUNCH_SIGNING_KEY: opts.keyPath,
    P2P_PUNCH_SIGNING_KEY_ID: 'k1',
    P2P_MIN_CLIENT_VERSION: '',
    P2P_E2E_MIN_CLIENT_VERSION: '0.3.0',
    P2P_RELAY_PUBLIC_HOST: '8.163.29.60',
    P2P_RELAY_PUBLIC_PORT: '63187'
  }, opts.env || {});
  const proc = spawn(process.execPath, [PUNCH_SCRIPT], { env, stdio: ['ignore', 'pipe', 'pipe'] });
  const logs = [];
  proc.stdout.on('data', d => logs.push(d.toString()));
  proc.stderr.on('data', d => logs.push(d.toString()));
  await waitUntil(() => logs.join('').includes('[PunchServer] listening'), 8000, 'PunchServer listen', () => logs);
  return { port, proc, logs, stop: () => stopProc(proc) };
}

async function startStack(authEnv = {}, punchEnv = {}) {
  const auth = await startAuth({ env: authEnv });
  const key = crypto.generateKeyPairSync('ed25519');
  const keyPath = path.join(auth.tmp, 'punch-signing-key.pem');
  fs.writeFileSync(keyPath, key.privateKey.export({ type: 'pkcs8', format: 'pem' }));
  const punch = await startPunch({
    authPort: auth.port,
    keyPath,
    env: punchEnv.env || {}
  });
  return {
    auth, punch,
    signing: {
      privateKey: key.privateKey,
      publicKey: key.publicKey,
      pubB64: key.publicKey.export({ type: 'spki', format: 'der' }).subarray(-32).toString('base64url')
    },
    stop: async () => { await punch.stop(); await auth.stop(); }
  };
}

function httpRequest(opts) {
  return new Promise((resolve, reject) => {
    const protocol = opts.protocol || 'https';
    const payload = opts.body === null || opts.body === undefined
      ? null
      : Buffer.from(typeof opts.body === 'string' ? opts.body : JSON.stringify(opts.body));
    const headers = Object.assign({}, opts.headers || {});
    if (payload) {
      if (!headers['Content-Type']) headers['Content-Type'] = 'application/json';
      headers['Content-Length'] = payload.length;
    }
    const reqOpts = {
      host: opts.host || '127.0.0.1',
      port: opts.port,
      path: opts.path || '/',
      method: opts.method || 'GET',
      headers,
      timeout: opts.timeout || 5000,
      agent: false
    };
    let req;
    const onResponse = res => {
      let data = '';
      res.setEncoding('utf8');
      res.on('data', c => { data += c; });
      res.on('end', () => {
        let json = null;
        try { json = JSON.parse(data); } catch (e) {}
        resolve({ status: res.statusCode, body: data, json });
      });
    };
    if (protocol === 'https') {
      if (opts.pin) reqOpts.rejectUnauthorized = false;
      else if (opts.ca) { reqOpts.ca = opts.ca; }
      else reqOpts.rejectUnauthorized = false;
      req = https.request(reqOpts, onResponse);
      if (opts.pin) {
        req.on('socket', socket => {
          socket.once('secureConnect', () => {
            try {
              const cert = socket.getPeerCertificate(true);
              const fp = crypto.createHash('sha256').update(cert.raw).digest('hex');
              if (fp !== opts.pin) req.destroy(new Error('pin mismatch'));
            } catch (e) { req.destroy(e); }
          });
        });
      }
    } else {
      req = http.request(reqOpts, onResponse);
    }
    req.on('timeout', () => req.destroy(new Error('timeout')));
    req.on('error', reject);
    if (payload) req.end(payload); else req.end();
  });
}

function api(port, method, p, body, opts = {}) {
  const headers = Object.assign({}, opts.headers || {});
  if (opts.version !== undefined && opts.version !== null) {
    headers['X-P2P-Client-Version'] = opts.version;
    headers['X-P2P-Client-Protocol'] = '2';
  }
  return httpRequest({
    protocol: opts.http ? 'http' : 'https',
    port, method, path: p, headers, body,
    ca: opts.pin ? undefined : CERT_PEM,
    pin: opts.pin
  });
}

function newApi(port, method, p, body, opts = {}) {
  return api(port, method, p, body, Object.assign({ version: '0.3.0' }, opts));
}

async function createDevice(port, username, password = 'passw0rd!') {
  await newApi(port, 'POST', '/api/register', { username, password });
  const login = await newApi(port, 'POST', '/api/login', { username, password });
  assert.equal(login.status, 200);
  assert.equal(login.json.ok, true);
  const token = login.json.token;
  const dev = await newApi(port, 'POST', '/api/device', null, { headers: { Authorization: 'Bearer ' + token } });
  assert.equal(dev.status, 200);
  assert.equal(dev.json.ok, true);
  return { username, token, device_id: dev.json.device_id, device_secret: dev.json.device_secret };
}

function newIdentityPub() {
  return crypto.generateKeyPairSync('ed25519').publicKey
    .export({ type: 'spki', format: 'der' }).subarray(-32).toString('base64url');
}

class UdpPeer {
  constructor(serverPort) {
    this.serverPort = serverPort;
    this.queue = [];
    this.waiters = [];
    this.socket = dgram.createSocket('udp4');
    this.socket.on('message', buf => {
      let msg;
      try { msg = JSON.parse(buf.toString('utf8')); } catch (e) { msg = { raw: buf.toString('utf8') }; }
      const w = this.waiters.shift();
      if (w) w(msg); else this.queue.push(msg);
    });
    this.socket.on('error', () => {});
  }
  async bind() {
    await new Promise((resolve, reject) => {
      this.socket.once('error', reject);
      this.socket.bind(0, '127.0.0.1', resolve);
    });
    this.port = this.socket.address().port;
    return this;
  }
  send(obj) {
    const buf = Buffer.from(JSON.stringify(obj));
    this.socket.send(buf, this.serverPort, '127.0.0.1');
  }
  next(timeoutMs = 3000) {
    if (this.queue.length) return Promise.resolve(this.queue.shift());
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        const i = this.waiters.indexOf(waiter);
        if (i >= 0) this.waiters.splice(i, 1);
        reject(new Error('udp message timeout'));
      }, timeoutMs);
      const waiter = msg => { clearTimeout(timer); resolve(msg); };
      this.waiters.push(waiter);
    });
  }
  async request(obj, timeoutMs = 3000) {
    this.send(obj);
    return this.next(timeoutMs);
  }
  close() { try { this.socket.close(); } catch (e) {} }
}

async function registerPeer(peer, device, extra = {}) {
  const msg = Object.assign({
    type: 'register', device_id: device.device_id, device_secret: device.device_secret
  }, extra);
  return peer.request(msg);
}

async function registerIdentity(port, device, pub, version = '0.3.0') {
  const res = await api(port, 'POST', '/api/device/identity', {
    device_id: device.device_id,
    device_secret: device.device_secret,
    identity_pub: pub,
    alg: 'ed25519'
  }, { version });
  assert.equal(res.status, 200, JSON.stringify(res.json));
  assert.equal(res.json.ok, true);
  return res.json;
}

function canonicalOffer(msg, ctx) {
  return [
    'PPE1', 'v1', msg.type, msg.session,
    ctx.srcId, ctx.dstId, ctx.srcPub, ctx.dstPub,
    msg.same_owner ? '1' : '0',
    msg.peer_device_id, msg.peer_identity,
    String(msg.peer_ip), String(msg.peer_port),
    String(msg.relay_host), String(msg.relay_port),
    msg.initiator ? 'true' : 'false',
    msg.e2e ? 'true' : 'false',
    String(msg.expires)
  ].join('|');
}

function verifyOfferSignature(msg, ctx, publicKey) {
  const canonical = canonicalOffer(msg, ctx);
  return crypto.verify(
    null, Buffer.from(canonical, 'utf8'), publicKey,
    Buffer.from(msg.server_sig, 'base64url')
  );
}

function readAudit(auditPath) {
  if (!fs.existsSync(auditPath)) return [];
  return fs.readFileSync(auditPath, 'utf8').trim().split('\n').filter(Boolean).map(l => JSON.parse(l));
}

// ===================== AuthServer 测试 =====================

test('Auth: HTTPS 双栈、/api/meta、证书指纹与旧 HTTP 客户端兼容', async () => {
  const auth = await startAuth();
  try {
    // HTTPS 使用 CA 校验
    const metaHttps = await api(auth.port, 'GET', '/api/meta');
    assert.equal(metaHttps.status, 200);
    assert.equal(metaHttps.json.ok, true);
    assert.equal(metaHttps.json.protocol, 2);
    assert.equal(metaHttps.json.min_client_version, null);
    assert.equal(metaHttps.json.e2e_min_client_version, '0.3.0');
    assert.deepEqual(metaHttps.json.features, {
      e2e: true, device_identity: true, ticket: true, password: true
    });
    assert.equal(metaHttps.json.auth_tls.https, true);
    assert.equal(metaHttps.json.auth_tls.cert_sha256, CERT_PIN);

    // 客户端固定指纹校验通过
    const metaPin = await api(auth.port, 'GET', '/api/meta', null, { pin: CERT_PIN });
    assert.equal(metaPin.status, 200);
    assert.equal(metaPin.json.auth_tls.cert_sha256, CERT_PIN);

    // 错误指纹拒绝（客户端固定指纹不匹配）
    await assert.rejects(
      () => api(auth.port, 'GET', '/api/meta', null, { pin: '0'.repeat(64) }),
      /pin mismatch/
    );

    // 同端口明文 HTTP 仍可用（兼容旧客户端）
    const metaHttp = await api(auth.port, 'GET', '/api/meta', null, { http: true });
    assert.equal(metaHttp.status, 200);
    assert.equal(metaHttp.json.auth_tls.cert_sha256, CERT_PIN);

    // 旧客户端（无版本头）走明文 HTTP 完成注册/登录/设备/凭证校验
    const reg = await api(auth.port, 'POST', '/api/register', { username: 'olduser', password: 'passw0rd!' }, { http: true });
    assert.equal(reg.status, 200);
    const login = await api(auth.port, 'POST', '/api/login', { username: 'olduser', password: 'passw0rd!' }, { http: true });
    assert.equal(login.status, 200);
    const dev = await api(auth.port, 'POST', '/api/device', null, {
      http: true, headers: { Authorization: 'Bearer ' + login.json.token }
    });
    assert.equal(dev.status, 200);
    const verify = await api(auth.port, 'POST', '/api/device/verify', {
      device_id: dev.json.device_id, device_secret: dev.json.device_secret
    }, { http: true });
    assert.equal(verify.status, 200);
    assert.equal(verify.json.ok, true);
    assert.equal(verify.json.owner, 'olduser');
    assert.equal(verify.json.identity_pub, null);
  } finally {
    await auth.stop();
  }
});

test('Auth: P2P_AUTH_ALLOW_HTTP=0 时仅 HTTPS；证书缺失且禁止 HTTP 时启动失败', async () => {
  const auth = await startAuth({ env: { P2P_AUTH_ALLOW_HTTP: '0' } });
  try {
    const meta = await api(auth.port, 'GET', '/api/meta');
    assert.equal(meta.status, 200);
    await assert.rejects(() => api(auth.port, 'GET', '/api/meta', null, { http: true }));
  } finally {
    await auth.stop();
  }

  // 证书缺失 + ALLOW_HTTP=0 -> 启动失败（非 0 退出）
  const tmp = makeTmp();
  const port = await freeTcpPort();
  const proc = spawn(process.execPath, [AUTH_SCRIPT], {
    env: Object.assign({}, process.env, {
      P2P_AUTH_PORT: String(port),
      P2P_AUTH_DATA: path.join(tmp, 'data.json'),
      P2P_AUTH_AUDIT: path.join(tmp, 'logs', 'auth-audit.log'),
      P2P_AUTH_TLS_CERT: path.join(tmp, 'missing-cert.pem'),
      P2P_AUTH_TLS_KEY: path.join(tmp, 'missing-key.pem'),
      P2P_AUTH_ALLOW_HTTP: '0'
    }),
    stdio: ['ignore', 'pipe', 'pipe']
  });
  const code = await new Promise(resolve => proc.once('exit', resolve));
  assert.notEqual(code, 0);
});

test('Auth: 设备公钥登记/查询（幂等、轮换、错误码、审计）', async () => {
  const auth = await startAuth();
  try {
    const dev = await createDevice(auth.port, 'iduser1');
    const pub1 = newIdentityPub();
    const pub2 = newIdentityPub();

    // 查询：已登记但未设置公钥
    let q = await api(auth.port, 'GET', '/api/device/identity?device_id=' + dev.device_id);
    assert.equal(q.status, 200);
    assert.deepEqual(q.json, { ok: true, device_id: dev.device_id, identity_pub: null });

    // 缺字段 / 算法 / 公钥格式
    let r = await newApi(auth.port, 'POST', '/api/device/identity', { device_id: dev.device_id });
    assert.equal(r.status, 400);
    assert.equal(r.json.error, '需要 device_id、device_secret 和 identity_pub');

    r = await newApi(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.device_id, device_secret: dev.device_secret, identity_pub: pub1, alg: 'rsa'
    });
    assert.equal(r.status, 400);
    assert.equal(r.json.error, '不支持的算法');

    for (const bad of ['abc', pub1 + '=', Buffer.alloc(31).toString('base64url')]) {
      r = await newApi(auth.port, 'POST', '/api/device/identity', {
        device_id: dev.device_id, device_secret: dev.device_secret, identity_pub: bad
      });
      assert.equal(r.status, 400);
      assert.equal(r.json.error, 'identity_pub 必须为 32 字节 Ed25519 公钥');
    }

    // 版本门控（E2E 功能门控）
    r = await api(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.device_id, device_secret: dev.device_secret, identity_pub: pub1
    });
    assert.equal(r.status, 426);
    assert.equal(r.json.code, 'E2E_CLIENT_VERSION_REQUIRED');
    assert.equal(r.json.e2e_min_client_version, '0.3.0');
    assert.equal(r.json.error, '当前客户端版本不支持端到端认证，请升级');

    r = await api(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.device_id, device_secret: dev.device_secret, identity_pub: pub1
    }, { version: '0.2.9' });
    assert.equal(r.status, 426);

    // 错误凭证
    r = await newApi(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.device_id, device_secret: '0'.repeat(48), identity_pub: pub1
    });
    assert.equal(r.status, 401);
    assert.equal(r.json.error, '设备凭证无效');

    // 首次登记 -> updated:false
    r = await registerIdentity(auth.port, dev, pub1);
    assert.equal(r.updated, false);
    assert.equal(r.identity_pub, pub1);

    // 幂等
    r = await registerIdentity(auth.port, dev, pub1);
    assert.equal(r.updated, false);

    // 查询已登记
    q = await api(auth.port, 'GET', '/api/device/identity?device_id=' + dev.device_id);
    assert.equal(q.json.ok, true);
    assert.equal(q.json.identity_pub, pub1);
    assert.equal(typeof q.json.updated, 'number');

    // verify 附带 identity_pub
    let v = await api(auth.port, 'POST', '/api/device/verify', {
      device_id: dev.device_id, device_secret: dev.device_secret
    });
    assert.equal(v.json.ok, true);
    assert.equal(v.json.identity_pub, pub1);

    // 轮换 -> updated:true，旧公钥立即失效
    r = await registerIdentity(auth.port, dev, pub2);
    assert.equal(r.updated, true);
    q = await api(auth.port, 'GET', '/api/device/identity?device_id=' + dev.device_id);
    assert.equal(q.json.identity_pub, pub2);
    v = await api(auth.port, 'POST', '/api/device/verify', {
      device_id: dev.device_id, device_secret: dev.device_secret
    });
    assert.equal(v.json.identity_pub, pub2);

    // GET identity 错误码
    q = await api(auth.port, 'GET', '/api/device/identity?device_id=12345');
    assert.equal(q.status, 400);
    assert.equal(q.json.error, '需要 9 位 device_id');
    q = await api(auth.port, 'GET', '/api/device/identity');
    assert.equal(q.status, 400);
    q = await api(auth.port, 'GET', '/api/device/identity?device_id=999999999');
    assert.equal(q.status, 200);
    assert.deepEqual(q.json, { ok: false, error: '设备不存在' });

    // 请求体 > 64 KiB -> 413
    const huge = JSON.stringify({
      device_id: dev.device_id, device_secret: dev.device_secret,
      identity_pub: pub2, padding: 'x'.repeat(70 * 1024)
    });
    r = await newApi(auth.port, 'POST', '/api/device/identity', huge);
    assert.equal(r.status, 413);
    assert.equal(r.json.error, '请求体过大');

    // 审计：device_identity_set / client_version_rejected，不含密钥与公钥
    const events = readAudit(auth.auditPath);
    const setEvents = events.filter(e => e.event === 'device_identity_set');
    assert.equal(setEvents.length, 3); // pub1 首次 + pub1 幂等 + pub2 轮换
    assert.equal(setEvents[0].updated, false);
    assert.equal(setEvents[1].updated, false);
    assert.equal(setEvents[2].updated, true);
    for (const e of setEvents) {
      assert.equal(e.device_id, dev.device_id);
      assert.equal(e.owner, 'iduser1');
      assert.equal(typeof e.source, 'string');
      assert.equal(e.identity_pub, undefined);
      assert.equal(e.device_secret, undefined);
    }
    const rejected = events.filter(e => e.event === 'client_version_rejected');
    assert.ok(rejected.length >= 2);
    assert.ok(rejected.every(e => e.reason === 'e2e_min_client_version' && e.path === '/api/device/identity'));
    const rawAudit = fs.readFileSync(auth.auditPath, 'utf8');
    assert.equal(rawAudit.includes(dev.device_secret), false);
    assert.equal(rawAudit.includes(pub1), false);
    assert.equal(rawAudit.includes(pub2), false);
  } finally {
    await auth.stop();
  }
});

test('Auth: 版本门控（硬性下限 426、豁免接口与审计）', async () => {
  const auth = await startAuth({ env: { P2P_MIN_CLIENT_VERSION: '0.4.0' } });
  try {
    // /api/meta 豁免
    let r = await api(auth.port, 'GET', '/api/meta');
    assert.equal(r.status, 200);
    assert.equal(r.json.min_client_version, '0.4.0');

    // 旧版本/缺失版本访问普通接口 -> 426
    r = await api(auth.port, 'POST', '/api/register', { username: 'gated', password: 'passw0rd!' });
    assert.equal(r.status, 426);
    assert.equal(r.json.code, 'CLIENT_VERSION_TOO_OLD');
    assert.equal(r.json.min_client_version, '0.4.0');
    assert.equal(r.json.error, '客户端版本过低，请升级');

    r = await api(auth.port, 'POST', '/api/register', { username: 'gated', password: 'passw0rd!' }, { version: '0.3.9' });
    assert.equal(r.status, 426);

    r = await api(auth.port, 'POST', '/api/register', { username: 'gated', password: 'passw0rd!' }, { version: '0.4.0' });
    assert.equal(r.status, 200);

    const login = await api(auth.port, 'POST', '/api/login', { username: 'gated', password: 'passw0rd!' }, { version: '0.4.0' });
    assert.equal(login.status, 200);
    const dev = await api(auth.port, 'POST', '/api/device', null, {
      version: '0.4.0', headers: { Authorization: 'Bearer ' + login.json.token }
    });
    assert.equal(dev.status, 200);

    // 内部接口豁免硬性门控
    r = await api(auth.port, 'POST', '/api/device/verify', {
      device_id: dev.json.device_id, device_secret: dev.json.device_secret
    });
    assert.equal(r.status, 200);
    assert.equal(r.json.ok, true);

    r = await api(auth.port, 'GET', '/api/device/identity?device_id=' + dev.json.device_id);
    assert.equal(r.status, 200);
    assert.equal(r.json.ok, true);

    r = await api(auth.port, 'POST', '/api/ticket/verify', {});
    assert.equal(r.status, 400); // 已豁免版本门控，进入参数校验
    assert.equal(r.json.error, '需要 ticket 和 device_id');

    // POST identity 低于硬性下限 -> CLIENT_VERSION_TOO_OLD（硬性下限优先）
    const pub = newIdentityPub();
    r = await api(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.json.device_id, device_secret: dev.json.device_secret, identity_pub: pub
    }, { version: '0.3.0' });
    assert.equal(r.status, 426);
    assert.equal(r.json.code, 'CLIENT_VERSION_TOO_OLD');

    r = await api(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.json.device_id, device_secret: dev.json.device_secret, identity_pub: pub
    }, { version: '0.4.0' });
    assert.equal(r.status, 200);
    assert.equal(r.json.ok, true);

    // 审计
    const events = readAudit(auth.auditPath).filter(e => e.event === 'client_version_rejected');
    assert.ok(events.length >= 3);
    assert.ok(events.every(e => e.reason === 'min_client_version'));
    assert.ok(events.some(e => e.path === '/api/register' && e.client_version === null));
    assert.ok(events.some(e => e.path === '/api/device/identity' && e.client_version === '0.3.0'));
    const rawAudit = fs.readFileSync(auth.auditPath, 'utf8');
    assert.equal(rawAudit.includes('passw0rd!'), false);
  } finally {
    await auth.stop();
  }
});

test('Auth: 设备公钥登记来源限速 60 次/分', async () => {
  const auth = await startAuth();
  try {
    const dev = await createDevice(auth.port, 'rateuser');
    const pub = newIdentityPub();
    for (let i = 0; i < 60; i++) {
      const r = await registerIdentity(auth.port, dev, pub);
      assert.equal(r.updated, false);
    }
    const r = await newApi(auth.port, 'POST', '/api/device/identity', {
      device_id: dev.device_id, device_secret: dev.device_secret, identity_pub: pub
    });
    assert.equal(r.status, 429);
    assert.deepEqual(r.json, { ok: false, error: '请求过于频繁，请稍后再试' });
  } finally {
    await auth.stop();
  }
});

// ===================== PunchServer 测试 =====================

test('Punch: legacy 注册/心跳/同账号连接与跨账号票据回归（e2e:false 无身份字段）', async () => {
  const stack = await startStack();
  const peers = [];
  try {
    const a = await createDevice(stack.auth.port, 'user_a');
    const b = await createDevice(stack.auth.port, 'user_a');
    const c = await createDevice(stack.auth.port, 'user_b');

    const pa = await new UdpPeer(stack.punch.port).bind();
    const pb = await new UdpPeer(stack.punch.port).bind();
    const pc = await new UdpPeer(stack.punch.port).bind();
    peers.push(pa, pb, pc);

    // 旧客户端不传 client_version/caps
    let reg = await registerPeer(pa, a);
    assert.equal(reg.type, 'registered');
    assert.equal(reg.your_port, pa.port);
    assert.equal(reg.server_protocol, 2);
    assert.equal(reg.e2e_available, true);
    assert.equal(reg.e2e_min_client_version, '0.3.0');
    reg = await registerPeer(pb, b);
    assert.equal(reg.type, 'registered');
    reg = await registerPeer(pc, c);
    assert.equal(reg.type, 'registered');

    const hb = await pa.request({ type: 'heartbeat', device_id: a.device_id });
    assert.equal(hb.type, 'heartbeat_ack');
    assert.ok(hb.online_devices >= 3);
    assert.equal(hb.need_register, undefined);

    // 同账号 legacy connect
    pa.send({ type: 'connect', device_id: a.device_id, dst_id: b.device_id });
    const punch = await pa.next();
    const incoming = await pb.next();
    assert.equal(punch.type, 'punch');
    assert.equal(incoming.type, 'incoming');
    for (const m of [punch, incoming]) {
      assert.equal(m.e2e, false);
      assert.match(m.session, /^[0-9a-f]{32}$/);
      assert.equal(m.same_owner, true);
      assert.equal(m.relay_host, '8.163.29.60');
      assert.equal(m.relay_port, 63187);
      for (const k of ['peer_device_id', 'peer_identity', 'expires', 'sig_alg', 'sig_key_id', 'server_sig']) {
        assert.equal(k in m, false, 'legacy 消息不应包含 ' + k);
      }
    }
    assert.equal(punch.initiator, true);
    assert.equal(punch.peer_port, pb.port);
    assert.equal(incoming.initiator, false);
    assert.equal(incoming.peer_port, pa.port);

    // 跨账号：无票据
    pa.send({ type: 'connect', device_id: a.device_id, dst_id: c.device_id });
    let err = await pa.next();
    assert.equal(err.type, 'error');
    assert.equal(err.error, '跨账号连接需要设备密码授权票据');

    // 设置密码 + 取票
    let r = await newApi(stack.auth.port, 'POST', '/api/device/password', {
      device_id: c.device_id, device_secret: c.device_secret, password: 'secret123'
    });
    assert.equal(r.status, 200);
    const authz = await newApi(stack.auth.port, 'POST', '/api/device/authorize', {
      device_id: c.device_id, password: 'secret123', requester_device_id: a.device_id
    });
    assert.equal(authz.status, 200);
    const ticket = authz.json.ticket;

    // 错票据
    pa.send({ type: 'connect', device_id: a.device_id, dst_id: c.device_id, ticket: 'f'.repeat(64) });
    err = await pa.next();
    assert.equal(err.type, 'error');
    assert.equal(err.error, '连接授权无效或已过期');

    // 有效票据
    pa.send({ type: 'connect', device_id: a.device_id, dst_id: c.device_id, ticket });
    const punch2 = await pa.next();
    const incoming2 = await pc.next();
    assert.equal(punch2.type, 'punch');
    assert.equal(incoming2.type, 'incoming');
    assert.equal(punch2.same_owner, false);
    assert.equal(incoming2.same_owner, false);
    assert.equal(punch2.e2e, false);
    assert.equal(incoming2.e2e, false);

    // 重放同一票据被拒
    pa.send({ type: 'connect', device_id: a.device_id, dst_id: c.device_id, ticket });
    err = await pa.next();
    assert.equal(err.type, 'error');
    assert.equal(err.error, '连接授权无效或已过期');
  } finally {
    for (const p of peers) p.close();
    await stack.stop();
  }
});

test('Punch: E2E 签名下发、独立验签与兼容矩阵', async () => {
  const stack = await startStack();
  const peers = [];
  try {
    const d1 = await createDevice(stack.auth.port, 'e2e_user');
    const d2 = await createDevice(stack.auth.port, 'e2e_user');
    const d3 = await createDevice(stack.auth.port, 'e2e_user');
    const d4 = await createDevice(stack.auth.port, 'e2e_user');
    const pub1 = newIdentityPub();
    const pub2 = newIdentityPub();
    await registerIdentity(stack.auth.port, d1, pub1);
    await registerIdentity(stack.auth.port, d2, pub2);
    // d3 为 legacy（不登记身份、不带版本/caps）；d4 带 e2e 能力但未登记身份公钥

    const p1 = await new UdpPeer(stack.punch.port).bind();
    const p2 = await new UdpPeer(stack.punch.port).bind();
    const p3 = await new UdpPeer(stack.punch.port).bind();
    const p4 = await new UdpPeer(stack.punch.port).bind();
    peers.push(p1, p2, p3, p4);

    let r = await registerPeer(p1, d1, { client_version: '0.3.0', caps: ['e2e', 'unknown-cap', 'e2e'] });
    assert.equal(r.type, 'registered');
    r = await registerPeer(p2, d2, { client_version: '0.3.0', caps: ['e2e'] });
    assert.equal(r.type, 'registered');
    r = await registerPeer(p3, d3);
    assert.equal(r.type, 'registered');
    r = await registerPeer(p4, d4, { client_version: '0.3.0', caps: ['e2e'] });
    assert.equal(r.type, 'registered');

    // 新↔新：e2e:true + 签名
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    const punch = await p1.next();
    const incoming = await p2.next();
    assert.equal(punch.type, 'punch');
    assert.equal(incoming.type, 'incoming');
    const ctx = { srcId: d1.device_id, dstId: d2.device_id, srcPub: pub1, dstPub: pub2 };
    const now = Date.now();
    for (const m of [punch, incoming]) {
      assert.equal(m.e2e, true);
      assert.equal(m.same_owner, true);
      assert.match(m.session, /^[0-9a-f]{32}$/);
      assert.equal(m.sig_alg, 'ed25519');
      assert.equal(m.sig_key_id, 'k1');
      assert.ok(Number.isInteger(m.expires));
      assert.ok(m.expires >= now + 110 * 1000 && m.expires <= now + 130 * 1000);
      assert.equal(Buffer.from(m.server_sig, 'base64url').length, 64);
      assert.equal(m.server_sig.includes('='), false);
      assert.equal(verifyOfferSignature(m, ctx, stack.signing.publicKey), true);
    }
    assert.equal(punch.peer_device_id, d2.device_id);
    assert.equal(punch.peer_identity, pub2);
    assert.equal(punch.initiator, true);
    assert.equal(incoming.peer_device_id, d1.device_id);
    assert.equal(incoming.peer_identity, pub1);
    assert.equal(incoming.initiator, false);
    assert.notEqual(punch.server_sig, incoming.server_sig);

    // 篡改任一字段后原签名验签失败
    const tampered = Object.assign({}, punch, { peer_identity: newIdentityPub() });
    assert.equal(verifyOfferSignature(tampered, ctx, stack.signing.publicKey), false);
    const tampered2 = Object.assign({}, incoming, { same_owner: false });
    assert.equal(verifyOfferSignature(tampered2, ctx, stack.signing.publicKey), false);

    // 心跳后保留 caps/identity，仍可 e2e
    const hb = await p1.request({ type: 'heartbeat', device_id: d1.device_id });
    assert.equal(hb.type, 'heartbeat_ack');
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    const punchAgain = await p1.next();
    const incomingAgain = await p2.next();
    assert.equal(punchAgain.e2e, true);
    assert.equal(incomingAgain.e2e, true);
    assert.equal(verifyOfferSignature(punchAgain, ctx, stack.signing.publicKey), true);

    // 新↔旧：e2e:false 无身份字段（新端自行 fail-closed）
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d3.device_id });
    const pNewOld = await p1.next();
    const iOld = await p3.next();
    for (const m of [pNewOld, iOld]) {
      assert.equal(m.e2e, false);
      for (const k of ['peer_device_id', 'peer_identity', 'expires', 'sig_alg', 'sig_key_id', 'server_sig']) {
        assert.equal(k in m, false);
      }
    }

    // 新↔新（未登记身份公钥）：e2e:false
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d4.device_id });
    const pNoId = await p1.next();
    const iNoId = await p4.next();
    assert.equal(pNoId.e2e, false);
    assert.equal(iNoId.e2e, false);
    assert.equal('peer_identity' in pNoId, false);
    assert.equal('server_sig' in pNoId, false);

    // 事后登记公钥：connect 通过 GET /api/device/identity 补查成功 -> e2e:true
    const pub4 = newIdentityPub();
    await registerIdentity(stack.auth.port, d4, pub4);
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d4.device_id });
    const punch4 = await p1.next();
    const incoming4 = await p4.next();
    assert.equal(punch4.e2e, true);
    assert.equal(incoming4.e2e, true);
    assert.equal(punch4.peer_identity, pub4);
    assert.equal(incoming4.peer_identity, pub1);
    const ctx4 = { srcId: d1.device_id, dstId: d4.device_id, srcPub: pub1, dstPub: pub4 };
    assert.equal(verifyOfferSignature(punch4, ctx4, stack.signing.publicKey), true);
    assert.equal(verifyOfferSignature(incoming4, ctx4, stack.signing.publicKey), true);
  } finally {
    for (const p of peers) p.close();
    await stack.stop();
  }
});

test('Punch: 签名规范单元测试（canonicalOfferString / signOffer）', () => {
  const mod = require(PUNCH_SCRIPT);
  const key = crypto.generateKeyPairSync('ed25519');
  const o = {
    type: 'punch',
    session: 'a1b2c3d4e5f60718293a4b5c6d7e8f90',
    initiator_device_id: '123456789',
    responder_device_id: '987654321',
    initiator_identity: 'A'.repeat(43),
    responder_identity: 'B'.repeat(43),
    same_owner: true,
    peer_device_id: '987654321',
    peer_identity: 'B'.repeat(43),
    peer_ip: '1.2.3.4',
    peer_port: 12345,
    relay_host: '8.163.29.60',
    relay_port: 63187,
    initiator: true,
    e2e: true,
    expires: 1798300120000
  };
  const expected = 'PPE1|v1|punch|a1b2c3d4e5f60718293a4b5c6d7e8f90|123456789|987654321|' +
    'A'.repeat(43) + '|' + 'B'.repeat(43) + '|1|987654321|' + 'B'.repeat(43) +
    '|1.2.3.4|12345|8.163.29.60|63187|true|true|1798300120000';
  assert.equal(mod.canonicalOfferString(o), expected);
  const { canonical, server_sig } = mod.signOffer(o, key.privateKey);
  assert.equal(canonical, expected);
  assert.equal(Buffer.from(server_sig, 'base64url').length, 64);
  assert.equal(crypto.verify(null, Buffer.from(canonical, 'utf8'), key.publicKey, Buffer.from(server_sig, 'base64url')), true);
  assert.equal(mod.versionBelow('0.2.9', '0.3.0'), true);
  assert.equal(mod.versionBelow('0.3.0', '0.3.0'), false);
  assert.equal(mod.versionBelow(null, '0.3.0'), true);
  assert.deepEqual(mod.normalizeCaps(['e2e', 'x', 'e2e', 123, 'y'.repeat(40)]), ['e2e']);
});

test('Punch: 签名私钥不可用 -> E2E_SIGNING_UNAVAILABLE（fail-closed）', async () => {
  const auth = await startAuth();
  let punch = null;
  try {
    const d1 = await createDevice(auth.port, 'sign_user');
    const d2 = await createDevice(auth.port, 'sign_user');
    const pub1 = newIdentityPub();
    const pub2 = newIdentityPub();
    await registerIdentity(auth.port, d1, pub1);
    await registerIdentity(auth.port, d2, pub2);
    const keyPath = path.join(auth.tmp, 'punch-signing-key.pem');
    fs.writeFileSync(keyPath, crypto.generateKeyPairSync('ed25519').privateKey.export({ type: 'pkcs8', format: 'pem' }));
    punch = await startPunch({
      authPort: auth.port, keyPath,
      env: { P2P_PUNCH_SIGNING_KEY: path.join(auth.tmp, 'no-such-key.pem') }
    });
    const p1 = await new UdpPeer(punch.port).bind();
    const p2 = await new UdpPeer(punch.port).bind();
    try {
      assert.equal((await registerPeer(p1, d1, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
      assert.equal((await registerPeer(p2, d2, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
      p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
      const err = await p1.next();
      assert.equal(err.type, 'error');
      assert.equal(err.code, 'E2E_SIGNING_UNAVAILABLE');
      assert.equal(err.error, '端到端认证服务暂不可用');
    } finally {
      p1.close(); p2.close();
    }
  } finally {
    if (punch) await punch.stop();
    await auth.stop();
  }
});

test('Punch: Auth 回调证书指纹不符 -> fail-closed；Auth 不可达 -> AUTH_UNAVAILABLE（legacy 不受影响）', async () => {
  // 指纹不符：register 的凭证校验失败
  {
    const auth = await startAuth();
    let punch = null;
    try {
      const d = await createDevice(auth.port, 'pin_user');
      const keyPath = path.join(auth.tmp, 'punch-signing-key.pem');
      fs.writeFileSync(keyPath, crypto.generateKeyPairSync('ed25519').privateKey.export({ type: 'pkcs8', format: 'pem' }));
      punch = await startPunch({
        authPort: auth.port, keyPath,
        env: { P2P_AUTH_TLS_PIN_SHA256: '0'.repeat(64) }
      });
      const p = await new UdpPeer(punch.port).bind();
      try {
        const r = await registerPeer(p, d);
        assert.equal(r.type, 'error');
        assert.equal(r.error, '设备凭证校验失败');
      } finally {
        p.close();
      }
    } finally {
      if (punch) await punch.stop();
      await auth.stop();
    }
  }

  // Auth 不可达：候选 E2E 连接查询公钥失败 -> AUTH_UNAVAILABLE；legacy↔legacy 仍可连接
  {
    const stack = await startStack();
    const peers = [];
    try {
      const n1 = await createDevice(stack.auth.port, 'down_user');
      const n2 = await createDevice(stack.auth.port, 'down_user');
      const l1 = await createDevice(stack.auth.port, 'down_user');
      const l2 = await createDevice(stack.auth.port, 'down_user');
      // 新设备先不登记身份公钥（register 后 devices.identityPub 为 null）
      const pn1 = await new UdpPeer(stack.punch.port).bind();
      const pn2 = await new UdpPeer(stack.punch.port).bind();
      const pl1 = await new UdpPeer(stack.punch.port).bind();
      const pl2 = await new UdpPeer(stack.punch.port).bind();
      peers.push(pn1, pn2, pl1, pl2);
      assert.equal((await registerPeer(pn1, n1, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
      assert.equal((await registerPeer(pn2, n2, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
      assert.equal((await registerPeer(pl1, l1)).type, 'registered');
      assert.equal((await registerPeer(pl2, l2)).type, 'registered');

      await stack.auth.stop();

      // 新↔新 需要查询身份公钥 -> Auth 不可达 -> AUTH_UNAVAILABLE
      pn1.send({ type: 'connect', device_id: n1.device_id, dst_id: n2.device_id });
      const err = await pn1.next();
      assert.equal(err.type, 'error');
      assert.equal(err.code, 'AUTH_UNAVAILABLE');
      assert.equal(err.error, '授权服务暂不可用');

      // legacy↔legacy 不查询身份 -> 仍可连接
      pl1.send({ type: 'connect', device_id: l1.device_id, dst_id: l2.device_id });
      const punch = await pl1.next();
      const incoming = await pl2.next();
      assert.equal(punch.type, 'punch');
      assert.equal(incoming.type, 'incoming');
      assert.equal(punch.e2e, false);
      assert.equal(incoming.e2e, false);
    } finally {
      for (const p of peers) p.close();
      await stack.stop();
    }
  }
});

test('Punch: 旧 Auth（identity 接口 404）回滚兼容 -> e2e:false', async () => {
  const FIXTURE_KEY_PEM = fs.readFileSync(FIXTURE_KEY);
  const seen = [];
  const mockAuth = https.createServer({ cert: CERT_PEM, key: FIXTURE_KEY_PEM }, (req, res) => {
    let body = '';
    req.on('data', c => { body += c; });
    req.on('end', () => {
      seen.push(req.method + ' ' + req.url);
      if (req.method === 'POST' && req.url === '/api/device/verify') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ ok: true, owner: 'legacy_owner' }));
      } else {
        // 模拟旧 Auth：无 /api/device/identity
        res.writeHead(404, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ ok: false, error: '未知接口' }));
      }
    });
  });
  await new Promise(r => mockAuth.listen(0, '127.0.0.1', r));
  const authPort = mockAuth.address().port;
  const tmp = makeTmp();
  const keyPath = path.join(tmp, 'punch-signing-key.pem');
  fs.writeFileSync(keyPath, crypto.generateKeyPairSync('ed25519').privateKey.export({ type: 'pkcs8', format: 'pem' }));
  let punch = null;
  const peers = [];
  try {
    punch = await startPunch({ authPort, keyPath });
    const p1 = await new UdpPeer(punch.port).bind();
    const p2 = await new UdpPeer(punch.port).bind();
    peers.push(p1, p2);
    const d1 = { device_id: '111111111', device_secret: 'a'.repeat(48) };
    const d2 = { device_id: '222222222', device_secret: 'b'.repeat(48) };
    assert.equal((await registerPeer(p1, d1, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
    assert.equal((await registerPeer(p2, d2, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    const punchMsg = await p1.next();
    const incoming = await p2.next();
    assert.equal(punchMsg.type, 'punch');
    assert.equal(incoming.type, 'incoming');
    assert.equal(punchMsg.e2e, false);
    assert.equal(incoming.e2e, false);
    assert.equal('server_sig' in punchMsg, false);
    assert.ok(seen.includes('GET /api/device/identity?device_id=111111111'));
    assert.ok(seen.includes('GET /api/device/identity?device_id=222222222'));
  } finally {
    for (const p of peers) p.close();
    if (punch) await punch.stop();
    await new Promise(r => mockAuth.close(r));
  }
});

test('Punch: 硬性版本门控与 e2e_min 门控（兼容矩阵）', async () => {
  // 硬性下限
  {
    const auth = await startAuth();
    let punch = null;
    try {
      const d = await createDevice(auth.port, 'ver_user');
      const keyPath = path.join(auth.tmp, 'punch-signing-key.pem');
      fs.writeFileSync(keyPath, crypto.generateKeyPairSync('ed25519').privateKey.export({ type: 'pkcs8', format: 'pem' }));
      punch = await startPunch({
        authPort: auth.port, keyPath,
        env: { P2P_MIN_CLIENT_VERSION: '0.4.0' }
      });
      const p = await new UdpPeer(punch.port).bind();
      try {
        let r = await registerPeer(p, d, { client_version: '0.3.0', caps: ['e2e'] });
        assert.equal(r.type, 'error');
        assert.equal(r.code, 'CLIENT_VERSION_TOO_OLD');
        assert.equal(r.min_client_version, '0.4.0');
        assert.equal(r.error, '客户端版本过低，请升级');
        r = await registerPeer(p, d);
        assert.equal(r.type, 'error');
        assert.equal(r.code, 'CLIENT_VERSION_TOO_OLD');
        r = await registerPeer(p, d, { client_version: '0.4.0', caps: ['e2e'] });
        assert.equal(r.type, 'registered');
      } finally {
        p.close();
      }
    } finally {
      if (punch) await punch.stop();
      await auth.stop();
    }
  }

  // 新客户端版本低于 e2e_min -> 不判定为 e2e（e2e:false）
  {
    const stack = await startStack({}, { env: { P2P_E2E_MIN_CLIENT_VERSION: '0.5.0' } });
    const peers = [];
    try {
      const d1 = await createDevice(stack.auth.port, 'e2emin_user');
      const d2 = await createDevice(stack.auth.port, 'e2emin_user');
      await registerIdentity(stack.auth.port, d1, newIdentityPub());
      await registerIdentity(stack.auth.port, d2, newIdentityPub());
      const p1 = await new UdpPeer(stack.punch.port).bind();
      const p2 = await new UdpPeer(stack.punch.port).bind();
      peers.push(p1, p2);
      assert.equal((await registerPeer(p1, d1, { client_version: '0.4.0', caps: ['e2e'] })).type, 'registered');
      assert.equal((await registerPeer(p2, d2, { client_version: '0.4.0', caps: ['e2e'] })).type, 'registered');
      p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
      const punch = await p1.next();
      const incoming = await p2.next();
      assert.equal(punch.type, 'punch');
      assert.equal(punch.e2e, false);
      assert.equal(incoming.e2e, false);
      assert.equal('server_sig' in punch, false);
      assert.equal('peer_identity' in incoming, false);
    } finally {
      for (const p of peers) p.close();
      await stack.stop();
    }
  }
});

// ===================== 缺陷修复回归（DEF-11 / DEF-22 / DEF-23） =====================

function writePunchKey(dir) {
  const keyPath = path.join(dir, 'punch-signing-key.pem');
  fs.writeFileSync(keyPath, crypto.generateKeyPairSync('ed25519').privateKey.export({ type: 'pkcs8', format: 'pem' }));
  return keyPath;
}

function rawConnect(port) {
  return new Promise((resolve, reject) => {
    const s = net.connect({ host: '127.0.0.1', port });
    s.once('connect', () => resolve(s));
    s.once('error', reject);
  });
}

function waitSocketClosed(socket, timeoutMs = 2000) {
  return new Promise((resolve, reject) => {
    if (socket.destroyed) return resolve();
    const timer = setTimeout(() => {
      try { socket.destroy(); } catch (e) {}
      reject(new Error('socket not closed within ' + timeoutMs + 'ms'));
    }, timeoutMs);
    const done = () => { clearTimeout(timer); resolve(); };
    socket.once('close', done);
    socket.once('error', done);
  });
}

function startMockAuth(opts = {}) {
  return new Promise(resolve => {
    const state = { verifyCalls: 0, delayMs: opts.delayMs || 0 };
    const server = https.createServer({
      cert: CERT_PEM, key: fs.readFileSync(FIXTURE_KEY)
    }, (req, res) => {
      let body = '';
      req.on('data', c => { body += c; });
      req.on('end', () => {
        const respond = (code, obj) => {
          res.writeHead(code, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify(obj));
        };
        if (req.method === 'POST' && req.url === '/api/device/verify') {
          state.verifyCalls++;
          const send = () => respond(200, { ok: true, owner: 'mock_owner', identity_pub: null });
          if (state.delayMs) setTimeout(send, state.delayMs); else send();
        } else if (req.method === 'GET' && req.url.startsWith('/api/device/identity')) {
          respond(200, { ok: true, device_id: '000000000', identity_pub: null });
        } else if (req.method === 'POST' && req.url === '/api/ticket/verify') {
          respond(200, { ok: true });
        } else {
          respond(404, { ok: false, error: '未知接口' });
        }
      });
    });
    server.listen(0, '127.0.0.1', () => {
      resolve({
        server, port: server.address().port, state,
        close: () => new Promise(r => server.close(r))
      });
    });
  });
}

test('DEF-11: Punch 身份公钥轮换后 connect 立即使用新公钥', async () => {
  const stack = await startStack();
  const peers = [];
  try {
    const d1 = await createDevice(stack.auth.port, 'rot_user');
    const d2 = await createDevice(stack.auth.port, 'rot_user');
    const pub1 = newIdentityPub();
    const pub1b = newIdentityPub();
    const pub2 = newIdentityPub();
    await registerIdentity(stack.auth.port, d1, pub1);
    await registerIdentity(stack.auth.port, d2, pub2);

    const p1 = await new UdpPeer(stack.punch.port).bind();
    const p2 = await new UdpPeer(stack.punch.port).bind();
    peers.push(p1, p2);
    assert.equal((await registerPeer(p1, d1, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
    assert.equal((await registerPeer(p2, d2, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');

    // 初始连接使用 pub1/pub2
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    let punch = await p1.next();
    let incoming = await p2.next();
    let ctx = { srcId: d1.device_id, dstId: d2.device_id, srcPub: pub1, dstPub: pub2 };
    assert.equal(incoming.peer_identity, pub1);
    assert.equal(verifyOfferSignature(punch, ctx, stack.signing.publicKey), true);
    assert.equal(verifyOfferSignature(incoming, ctx, stack.signing.publicKey), true);

    // 轮换 d1 公钥，不重新 register / 不心跳，立即 connect 必须使用 pub1b
    const rot = await registerIdentity(stack.auth.port, d1, pub1b);
    assert.equal(rot.updated, true);
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    punch = await p1.next();
    incoming = await p2.next();
    ctx = { srcId: d1.device_id, dstId: d2.device_id, srcPub: pub1b, dstPub: pub2 };
    assert.equal(punch.e2e, true);
    assert.equal(incoming.peer_identity, pub1b);
    assert.equal(verifyOfferSignature(punch, ctx, stack.signing.publicKey), true);
    assert.equal(verifyOfferSignature(incoming, ctx, stack.signing.publicKey), true);

    // 即使 verifyCache 仍可能命中旧值，重新 register 后 connect 也必须取最新公钥
    assert.equal((await registerPeer(p1, d1, { client_version: '0.3.0', caps: ['e2e'] })).type, 'registered');
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    punch = await p1.next();
    incoming = await p2.next();
    assert.equal(incoming.peer_identity, pub1b);
    assert.equal(verifyOfferSignature(punch, ctx, stack.signing.publicKey), true);
    assert.equal(verifyOfferSignature(incoming, ctx, stack.signing.publicKey), true);

    // 心跳后仍使用最新公钥
    assert.equal((await p1.request({ type: 'heartbeat', device_id: d1.device_id })).type, 'heartbeat_ack');
    p1.send({ type: 'connect', device_id: d1.device_id, dst_id: d2.device_id });
    punch = await p1.next();
    incoming = await p2.next();
    assert.equal(incoming.peer_identity, pub1b);
    assert.equal(verifyOfferSignature(punch, ctx, stack.signing.publicKey), true);
  } finally {
    for (const p of peers) p.close();
    await stack.stop();
  }
});

test('DEF-22: Auth 首字节/请求头/请求体读超时与连接上限', async () => {
  const auth = await startAuth({
    env: {
      P2P_AUTH_FIRST_BYTE_TIMEOUT_MS: '250',
      P2P_AUTH_HEADERS_TIMEOUT_MS: '350',
      P2P_AUTH_REQUEST_TIMEOUT_MS: '700'
    }
  });
  try {
    // 1) 首字节超时（建连后不发任何数据）
    let s = await rawConnect(auth.port);
    try { await waitSocketClosed(s, 1500); } finally { s.destroy(); }

    // 2) 请求头不完整（headersTimeout）
    s = await rawConnect(auth.port);
    try {
      s.write('GET /api/meta HTTP/1.1\r\nHost: 127.0.0.1\r\n');
      await waitSocketClosed(s, 1800);
    } finally { s.destroy(); }

    // 3) 请求体不完整（requestTimeout）
    s = await rawConnect(auth.port);
    try {
      s.write('POST /api/register HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n{');
      await waitSocketClosed(s, 1800);
    } finally { s.destroy(); }

    // 4) HTTPS 路径同样受请求头超时保护
    const tlsSock = await new Promise((resolve, reject) => {
      const ts = tls.connect({ host: '127.0.0.1', port: auth.port, rejectUnauthorized: false });
      ts.once('secureConnect', () => resolve(ts));
      ts.once('error', reject);
    });
    try {
      tlsSock.write('GET /api/meta HTTP/1.1\r\nHost: 127.0.0.1\r\n');
      await waitSocketClosed(tlsSock, 1800);
    } finally { tlsSock.destroy(); }

    // 正常请求不受影响
    const meta = await api(auth.port, 'GET', '/api/meta');
    assert.equal(meta.status, 200);
    const metaHttp = await api(auth.port, 'GET', '/api/meta', null, { http: true });
    assert.equal(metaHttp.status, 200);
  } finally {
    await auth.stop();
  }

  // 4) 并发连接上限：超过上限的新连接被快速关闭
  const auth2 = await startAuth({
    env: { P2P_AUTH_MAX_CONNECTIONS: '2', P2P_AUTH_FIRST_BYTE_TIMEOUT_MS: '5000' }
  });
  const held = [];
  try {
    held.push(await rawConnect(auth2.port));
    held.push(await rawConnect(auth2.port));
    await sleep(100);
    const thirdClosed = await new Promise(resolve => {
      const s3 = net.connect({ host: '127.0.0.1', port: auth2.port });
      let settled = false;
      const done = v => { if (!settled) { settled = true; try { s3.destroy(); } catch (e) {} resolve(v); } };
      s3.once('close', () => done(true));
      s3.once('error', () => done(true));
      setTimeout(() => done(false), 1500);
    });
    assert.equal(thirdClosed, true);
  } finally {
    for (const s of held) { try { s.destroy(); } catch (e) {} }
    await auth2.stop();
  }
});

test('DEF-22: Punch register 限速与 verifyCache TTL/容量清理', async () => {
  // register 按来源 IP 限速
  {
    const mock = await startMockAuth();
    const keyPath = writePunchKey(makeTmp());
    let punch = null;
    const peers = [];
    try {
      punch = await startPunch({
        authPort: mock.port, keyPath,
        env: { P2P_REGISTER_RATE_MAX_IP: '2', P2P_REGISTER_RATE_MAX_DEVICE: '10' }
      });
      const p = await new UdpPeer(punch.port).bind();
      peers.push(p);
      const reg = id => p.request({ type: 'register', device_id: id, device_secret: 'a'.repeat(48) });
      assert.equal((await reg('111111111')).type, 'registered');
      assert.equal((await reg('222222222')).type, 'registered');
      const limited = await reg('333333333');
      assert.equal(limited.type, 'error');
      assert.equal(limited.error, '请求过于频繁，请稍后再试');
      assert.equal(mock.state.verifyCalls, 2); // 被限速的请求不回调 Auth
    } finally {
      for (const p of peers) p.close();
      if (punch) await punch.stop();
      await mock.close();
    }
  }

  // register 按设备限速
  {
    const mock = await startMockAuth();
    const keyPath = writePunchKey(makeTmp());
    let punch = null;
    const peers = [];
    try {
      punch = await startPunch({
        authPort: mock.port, keyPath,
        env: { P2P_REGISTER_RATE_MAX_IP: '10', P2P_REGISTER_RATE_MAX_DEVICE: '1' }
      });
      const p = await new UdpPeer(punch.port).bind();
      peers.push(p);
      assert.equal((await p.request({ type: 'register', device_id: '444444444', device_secret: 'b'.repeat(48) })).type, 'registered');
      const limited = await p.request({ type: 'register', device_id: '444444444', device_secret: 'b'.repeat(48) });
      assert.equal(limited.type, 'error');
      assert.equal(limited.error, '请求过于频繁，请稍后再试');
      assert.equal(mock.state.verifyCalls, 1);
    } finally {
      for (const p of peers) p.close();
      if (punch) await punch.stop();
      await mock.close();
    }
  }

  // verifyCache TTL 与容量上限
  {
    const mock = await startMockAuth();
    const keyPath = writePunchKey(makeTmp());
    let punch = null;
    const peers = [];
    try {
      punch = await startPunch({
        authPort: mock.port, keyPath,
        env: {
          P2P_REGISTER_RATE_MAX_IP: '100', P2P_REGISTER_RATE_MAX_DEVICE: '100',
          P2P_VERIFY_CACHE_TTL_MS: '250', P2P_VERIFY_CACHE_MAX: '2'
        }
      });
      const p = await new UdpPeer(punch.port).bind();
      peers.push(p);
      const reg = id => p.request({ type: 'register', device_id: id, device_secret: 'c'.repeat(48) });
      assert.equal((await reg('555555555')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 1);
      assert.equal((await reg('555555555')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 1); // 缓存命中
      await sleep(400);
      assert.equal((await reg('555555555')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 2); // TTL 过期后重新校验
      assert.equal((await reg('666666666')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 3);
      assert.equal((await reg('777777777')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 4); // 容量 2，555 被淘汰
      assert.equal((await reg('555555555')).type, 'registered');
      assert.equal(mock.state.verifyCalls, 5);
    } finally {
      for (const p of peers) p.close();
      if (punch) await punch.stop();
      await mock.close();
    }
  }
});

test('DEF-22: Punch Auth 回调并发上限 fail-closed', async () => {
  const mock = await startMockAuth({ delayMs: 400 });
  const keyPath = writePunchKey(makeTmp());
  let punch = null;
  const peers = [];
  try {
    punch = await startPunch({
      authPort: mock.port, keyPath,
      env: {
        P2P_REGISTER_RATE_MAX_IP: '100', P2P_REGISTER_RATE_MAX_DEVICE: '100',
        P2P_AUTH_MAX_CONCURRENCY: '1'
      }
    });
    const p1 = await new UdpPeer(punch.port).bind();
    const p2 = await new UdpPeer(punch.port).bind();
    const p3 = await new UdpPeer(punch.port).bind();
    peers.push(p1, p2, p3);
    p1.send({ type: 'register', device_id: '811111111', device_secret: 'd'.repeat(48) });
    await waitUntil(() => mock.state.verifyCalls === 1, 2000, 'first verify call');
    p2.send({ type: 'register', device_id: '822222222', device_secret: 'd'.repeat(48) });
    const r2 = await p2.next();
    assert.equal(r2.type, 'error');
    assert.equal(r2.error, '设备凭证校验失败');
    const r1 = await p1.next();
    assert.equal(r1.type, 'registered');
    assert.equal(mock.state.verifyCalls, 1);
    // 第一个请求完成后并发槽位释放
    p3.send({ type: 'register', device_id: '833333333', device_secret: 'd'.repeat(48) });
    const r3 = await p3.next();
    assert.equal(r3.type, 'registered');
    assert.equal(mock.state.verifyCalls, 2);
  } finally {
    for (const p of peers) p.close();
    if (punch) await punch.stop();
    await mock.close();
  }
});

test('DEF-22: heartbeat/connect 来源绑定默认兼容旧客户端、启用后拒绝来源覆盖', async () => {
  // 默认关闭：旧客户端跨源（NAT 端口变化）heartbeat 仍更新端点并正常连接
  {
    const stack = await startStack();
    const peers = [];
    try {
      const a = await createDevice(stack.auth.port, 'bind_default');
      const b = await createDevice(stack.auth.port, 'bind_default');
      const p1 = await new UdpPeer(stack.punch.port).bind();
      const p2 = await new UdpPeer(stack.punch.port).bind();
      const p3 = await new UdpPeer(stack.punch.port).bind();
      peers.push(p1, p2, p3);
      assert.equal((await registerPeer(p1, a)).type, 'registered');
      assert.equal((await registerPeer(p2, b)).type, 'registered');
      const hb = await p3.request({ type: 'heartbeat', device_id: a.device_id });
      assert.equal(hb.type, 'heartbeat_ack');
      assert.equal(hb.need_register, undefined);
      p2.send({ type: 'connect', device_id: b.device_id, dst_id: a.device_id });
      const punch = await p2.next();
      const incoming = await p3.next();
      assert.equal(punch.type, 'punch');
      assert.equal(incoming.type, 'incoming');
      assert.equal(incoming.peer_port, p2.port);
    } finally {
      for (const p of peers) p.close();
      await stack.stop();
    }
  }

  // 启用 P2P_PUNCH_BIND_SOURCE=1
  {
    const stack = await startStack({}, { env: { P2P_PUNCH_BIND_SOURCE: '1' } });
    const peers = [];
    try {
      const a = await createDevice(stack.auth.port, 'bind_on');
      const b = await createDevice(stack.auth.port, 'bind_on');
      const p1 = await new UdpPeer(stack.punch.port).bind();
      const p2 = await new UdpPeer(stack.punch.port).bind();
      const p3 = await new UdpPeer(stack.punch.port).bind();
      const p4 = await new UdpPeer(stack.punch.port).bind();
      peers.push(p1, p2, p3, p4);
      assert.equal((await registerPeer(p1, a)).type, 'registered');
      assert.equal((await registerPeer(p2, b)).type, 'registered');

      // 异源 heartbeat 不更新端点，返回 need_register 让旧客户端重新 register（携带凭证）
      let r = await p3.request({ type: 'heartbeat', device_id: a.device_id });
      assert.equal(r.type, 'heartbeat_ack');
      assert.equal(r.need_register, true);
      // 错误凭证同样拒绝
      r = await p3.request({ type: 'heartbeat', device_id: a.device_id, device_secret: '0'.repeat(48) });
      assert.equal(r.type, 'heartbeat_ack');
      assert.equal(r.need_register, true);
      // 端点仍为 p1
      p2.send({ type: 'connect', device_id: b.device_id, dst_id: a.device_id });
      let punch = await p2.next();
      let incoming = await p1.next();
      assert.equal(incoming.type, 'incoming');
      assert.equal(incoming.peer_port, p2.port);
      await assert.rejects(() => p3.next(300));

      // 携带正确凭证的异源 heartbeat 可更新端点
      r = await p3.request({ type: 'heartbeat', device_id: a.device_id, device_secret: a.device_secret });
      assert.equal(r.type, 'heartbeat_ack');
      assert.equal(r.need_register, undefined);
      p2.send({ type: 'connect', device_id: b.device_id, dst_id: a.device_id });
      punch = await p2.next();
      incoming = await p3.next();
      assert.equal(incoming.type, 'incoming');

      // 异源 connect（无凭证）被拒，且不更新端点、不通知目标
      p4.send({ type: 'connect', device_id: a.device_id, dst_id: b.device_id });
      const err = await p4.next();
      assert.equal(err.type, 'error');
      assert.equal(err.code, 'SOURCE_MISMATCH');
      assert.equal(err.error, '本机未注册或已离线，请先 register');
      await assert.rejects(() => p2.next(300));

      // 携带正确凭证的异源 connect 放行并更新端点
      p4.send({ type: 'connect', device_id: a.device_id, dst_id: b.device_id, device_secret: a.device_secret });
      punch = await p4.next();
      incoming = await p2.next();
      assert.equal(punch.type, 'punch');
      assert.equal(incoming.type, 'incoming');
      assert.equal(incoming.peer_port, p4.port);
    } finally {
      for (const p of peers) p.close();
      await stack.stop();
    }
  }
});

test('DEF-23: Punch RELAY_PUBLIC_HOST 非 IP 启动告警', async () => {
  const keyPath = writePunchKey(makeTmp());
  const punch = await startPunch({
    authPort: 9, keyPath,
    env: { P2P_RELAY_PUBLIC_HOST: 'relay.example.com' }
  });
  try {
    await sleep(100);
    assert.ok(punch.logs.join('').includes('P2P_RELAY_PUBLIC_HOST is not an IP'));
  } finally {
    await punch.stop();
  }
});

test('事件循环：并发 scrypt 不阻塞 /api/meta（异步 scrypt）', async () => {
  const auth = await startAuth();
  try {
    await createDevice(auth.port, 'block_user');
    // 30 个并发错误密码登录，每个触发一次 scrypt（同步实现会串行阻塞事件循环）
    const burst = 30;
    const logins = [];
    for (let i = 0; i < burst; i++) {
      logins.push(api(auth.port, 'POST', '/api/login', {
        username: 'block_user', password: 'wrong-password'
      }, { version: '0.3.0' }));
    }
    await sleep(10);
    const t0 = Date.now();
    const meta = await api(auth.port, 'GET', '/api/meta');
    const latency = Date.now() - t0;
    assert.equal(meta.status, 200);
    const results = await Promise.all(logins);
    for (const r of results) assert.equal(r.status, 401);
    assert.ok(latency < 500, 'meta latency under concurrent scrypt too high: ' + latency + 'ms');
  } finally {
    await auth.stop();
  }
});

test('Auth: 并发注册写入持久化（异步 saveDb 队列）', async () => {
  const tmp = makeTmp();
  const auth = await startAuth({ tmp });
  try {
    const names = [];
    for (let i = 0; i < 8; i++) names.push('concur_' + i);
    const results = await Promise.all(names.map(n =>
      newApi(auth.port, 'POST', '/api/register', { username: n, password: 'passw0rd!' })
    ));
    for (const r of results) assert.equal(r.status, 200);
    // 响应返回时对应快照应已落盘
    const db = JSON.parse(fs.readFileSync(auth.dataPath, 'utf8'));
    for (const n of names) assert.ok(db.users[n], 'user not persisted: ' + n);
  } finally {
    await auth.stop();
  }
});
