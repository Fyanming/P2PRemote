// 打洞服务端 (PunchServer)
// 运行在打洞服务器上，UDP 3478
// 职责：
//   1. 设备上线登记：验证设备凭证（调用 AuthServer，HTTPS + 证书指纹固定），记录 NAT 映射后的公网端点
//   2. 心跳保活：维持客户端 NAT 映射，维护在线列表
//   3. 连接协调：A 请求连接 B 时，校验授权（同账号免密；跨账号需目标设备密码换取的短时票据，
//      调用 AuthServer /api/ticket/verify 校验），通过后向双方下发对方公网端点 + session，客户端据此互相打洞
//   4. E2E 身份绑定：双方均为支持 E2E 的新客户端且已登记身份公钥时，追加 peer 身份字段并用 Ed25519 私钥签名下发
//   5. 下发中继地址作为兜底
//
// 控制面消息全部为 JSON 文本，每包一条，带 type 字段：
//   client -> server:
//     {type:"register", device_id, device_secret[, client_version, caps]}
//     {type:"heartbeat", device_id}
//     {type:"connect", device_id, dst_id[, ticket]}   // 跨账号必须携带 ticket；同账号可省略
//   server -> client:
//     {type:"registered", your_ip, your_port, server_protocol, e2e_available, e2e_min_client_version}
//     {type:"heartbeat_ack", online_devices:n[, need_register:true]}
//     {type:"punch",  session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:true, e2e, ...e2e fields}   (发给发起方)
//     {type:"incoming", session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:false, e2e, ...e2e fields} (发给接收方)
//     {type:"error", error[, code][, min_client_version]}
const dgram = require('dgram');
const http = require('http');
const https = require('https');
const net = require('net');
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

function envInt(name, def) {
  const v = Number(process.env[name]);
  return Number.isFinite(v) && v > 0 ? Math.floor(v) : def;
}

// ---------- 配置 ----------
const PORT = Number(process.env.P2P_PUNCH_PORT || 3478);
const AUTH_HOST = process.env.P2P_AUTH_PUBLIC_HOST || '8.163.29.60'; // AuthServer 公网地址
const AUTH_PORT = Number(process.env.P2P_AUTH_PUBLIC_PORT || 10163); // AuthServer 对外端口
const RELAY_HOST = process.env.P2P_RELAY_PUBLIC_HOST || '8.163.29.60'; // RelayServer 地址
const RELAY_PORT = Number(process.env.P2P_RELAY_PUBLIC_PORT || 63187); // RelayServer 对外端口（下发给客户端）
const STALE_MS = 30 * 1000; // 设备超过 30 秒无心跳视为离线
const CONNECT_WINDOW_MS = 60 * 1000;
const CONNECT_RATE_MAX_IP = Number(process.env.P2P_CONNECT_RATE_MAX_IP || 60);       // 每来源 IP 每分钟 connect 上限
const CONNECT_RATE_MAX_DEVICE = Number(process.env.P2P_CONNECT_RATE_MAX_DEVICE || 30); // 每设备每分钟 connect 上限
const REGISTER_RATE_MAX_IP = envInt('P2P_REGISTER_RATE_MAX_IP', 120);       // 每来源 IP 每分钟 register 上限
const REGISTER_RATE_MAX_DEVICE = envInt('P2P_REGISTER_RATE_MAX_DEVICE', 30); // 每设备每分钟 register 上限
const VERIFY_CACHE_TTL_MS = envInt('P2P_VERIFY_CACHE_TTL_MS', 300 * 1000); // 凭证校验缓存 TTL
const VERIFY_CACHE_MAX = envInt('P2P_VERIFY_CACHE_MAX', 4096);             // 凭证校验缓存容量上限
const AUTH_MAX_CONCURRENCY = envInt('P2P_AUTH_MAX_CONCURRENCY', 64);       // Auth 回调并发上限
const BIND_SOURCE = process.env.P2P_PUNCH_BIND_SOURCE === '1';             // 默认关闭：heartbeat/connect 来源绑定（协议行为变更，待批准后启用）

// ---------- E2E / Auth 回调配置（架构文档 §9.2） ----------
const AUTH_USE_TLS = process.env.P2P_AUTH_USE_TLS !== '0'; // 默认 1
const AUTH_TLS_PIN = (process.env.P2P_AUTH_TLS_PIN_SHA256 || '').trim().toLowerCase(); // 64 位小写 hex
const AUTH_TLS_CA = (process.env.P2P_AUTH_TLS_CA || '').trim(); // 备选：Auth 证书 PEM 路径
const SIGNING_KEY_PATH = process.env.P2P_PUNCH_SIGNING_KEY || path.join(__dirname, 'keys', 'punch-signing-key.pem');
const SIGNING_KEY_ID = process.env.P2P_PUNCH_SIGNING_KEY_ID || 'k1';
const MIN_CLIENT_VERSION = (process.env.P2P_MIN_CLIENT_VERSION || '').trim(); // 空=禁用
const E2E_MIN_CLIENT_VERSION = (process.env.P2P_E2E_MIN_CLIENT_VERSION || '0.3.0').trim();
const OFFER_TTL_MS = 120 * 1000;
const KNOWN_CAPS = new Set(['e2e']);

let sock = null;
// devices: device_id -> { addr, port, lastSeen, owner, clientVersion, caps, identityPub }
const devices = new Map();
// verifyCache: "id|secret" -> { ok, owner, identity_pub, time }
const verifyCache = new Map();
// connectRate / registerRate: key -> [ts]
const connectRateIp = new Map();
const connectRateDevice = new Map();
const registerRateIp = new Map();
const registerRateDevice = new Map();

if (net.isIP(RELAY_HOST) === 0) {
  console.warn(`[Punch] WARN: P2P_RELAY_PUBLIC_HOST is not an IP address: ${RELAY_HOST}`);
}

// 启动时加载 Punch 签名私钥（失败仅告警；e2e connect 时 fail-closed 返回 E2E_SIGNING_UNAVAILABLE）
let signingKey = null;
try {
  signingKey = crypto.createPrivateKey(fs.readFileSync(SIGNING_KEY_PATH));
  if (signingKey.asymmetricKeyType !== 'ed25519') throw new Error('not an ed25519 key');
} catch (e) {
  signingKey = null;
  console.warn('[Punch] 签名私钥不可用（e2e 连接将返回 E2E_SIGNING_UNAVAILABLE）: ' + e.message);
}

function send(obj, rinfo) {
  if (!sock) return;
  const buf = Buffer.from(JSON.stringify(obj));
  sock.send(buf, rinfo.port, rinfo.address);
}

function rateAllow(map, key, limit, now) {
  let arr = map.get(key) || [];
  arr = arr.filter(t => t > now - CONNECT_WINDOW_MS);
  if (arr.length >= limit) {
    map.set(key, arr);
    return false;
  }
  arr.push(now);
  map.set(key, arr);
  return true;
}

// ---------- 版本与能力 ----------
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

function normalizeCaps(caps) {
  if (!Array.isArray(caps)) return [];
  const out = [];
  for (const c of caps) {
    if (typeof c !== 'string') continue;
    const s = c.trim();
    if (!s || s.length > 32) continue;
    if (!KNOWN_CAPS.has(s)) continue;
    if (!out.includes(s)) out.push(s);
    if (out.length >= 16) break;
  }
  return out;
}

// ---------- Auth 回调（HTTPS + 证书指纹固定 / CA） ----------
let authInflight = 0;
function authRequest(pathname, bodyObj, timeoutMs) {
  return new Promise(resolve => {
    if (authInflight >= AUTH_MAX_CONCURRENCY) {
      console.warn('[Punch] Auth callback concurrency limit reached; failing closed');
      return resolve({ unavailable: true });
    }
    authInflight++;
    let settled = false;
    const finish = r => { if (!settled) { settled = true; authInflight--; resolve(r); } };
    const isGet = bodyObj === null || bodyObj === undefined;
    const payload = isGet ? null : Buffer.from(JSON.stringify(bodyObj));
    const headers = isGet ? {} : { 'Content-Type': 'application/json', 'Content-Length': payload.length };
    const baseOpts = {
      host: AUTH_HOST, port: AUTH_PORT, path: pathname,
      method: isGet ? 'GET' : 'POST', headers, timeout: timeoutMs,
      agent: false // 不复用连接，确保每次回调都执行证书指纹校验
    };
    const onResponse = res => {
      let data = '';
      res.setEncoding('utf8');
      res.on('data', c => { data += c; });
      res.on('end', () => {
        let parsed = null;
        try { parsed = JSON.parse(data); } catch (e) {}
        finish({ status: res.statusCode, json: parsed });
      });
      res.on('error', () => finish({ unavailable: true }));
    };
    let req;
    if (AUTH_USE_TLS) {
      if (!AUTH_TLS_PIN && !AUTH_TLS_CA) {
        console.warn('[Punch] Auth TLS 回调未配置 P2P_AUTH_TLS_PIN_SHA256 / P2P_AUTH_TLS_CA，按不可用处理');
        return finish({ unavailable: true });
      }
      const opts = Object.assign({}, baseOpts);
      if (AUTH_TLS_PIN) {
        opts.rejectUnauthorized = false; // 自签证书：改用证书 DER SHA-256 固定指纹校验
      } else {
        try { opts.ca = fs.readFileSync(AUTH_TLS_CA); } catch (e) { return finish({ unavailable: true }); }
        opts.rejectUnauthorized = true;
      }
      req = https.request(opts, onResponse);
      if (AUTH_TLS_PIN) {
        req.on('socket', socket => {
          socket.once('secureConnect', () => {
            try {
              const cert = socket.getPeerCertificate(true);
              const raw = cert && cert.raw;
              if (!raw) { finish({ unavailable: true }); socket.destroy(); return; }
              const fp = crypto.createHash('sha256').update(raw).digest('hex');
              if (fp !== AUTH_TLS_PIN) {
                finish({ unavailable: true });
                socket.destroy();
              }
            } catch (e) {
              finish({ unavailable: true });
              socket.destroy();
            }
          });
        });
      }
    } else {
      req = http.request(baseOpts, onResponse);
    }
    req.on('timeout', () => { req.destroy(new Error('timeout')); });
    req.on('error', () => finish({ unavailable: true }));
    if (payload) req.end(payload); else req.end();
  });
}

function pruneVerifyCache(now) {
  for (const [k, v] of verifyCache) {
    if (now - v.time > VERIFY_CACHE_TTL_MS) verifyCache.delete(k);
  }
  while (verifyCache.size > VERIFY_CACHE_MAX) {
    const oldest = verifyCache.keys().next().value;
    if (oldest === undefined) break;
    verifyCache.delete(oldest);
  }
}

function verifyDevice(deviceId, deviceSecret) {
  return new Promise(resolve => {
    const cacheKey = deviceId + '|' + deviceSecret;
    const now = Date.now();
    const cached = verifyCache.get(cacheKey);
    if (cached && now - cached.time < VERIFY_CACHE_TTL_MS) return resolve(cached);
    if (cached) verifyCache.delete(cacheKey);
    authRequest('/api/device/verify', { device_id: deviceId, device_secret: deviceSecret }, 5000).then(r => {
      if (r.unavailable) return resolve({ ok: false });
      const j = r.json || {};
      const result = {
        ok: !!j.ok,
        owner: j.owner,
        identity_pub: (typeof j.identity_pub === 'string' && j.identity_pub) ? j.identity_pub : null,
        time: Date.now()
      };
      verifyCache.delete(cacheKey);
      verifyCache.set(cacheKey, result);
      pruneVerifyCache(Date.now());
      resolve(result);
    });
  });
}

// 校验跨账号连接授权票据（不缓存；票据一次性，校验成功后由 AuthServer 销毁）
function verifyTicket(ticket, targetDeviceId, requesterDeviceId) {
  return authRequest('/api/ticket/verify', {
    ticket,
    device_id: targetDeviceId,
    requester_device_id: requesterDeviceId
  }, 3000).then(r => {
    if (r.unavailable) return { ok: false, unavailable: true };
    const j = r.json || {};
    return { ok: !!j.ok };
  });
}

// 查询设备身份公钥（仅公钥）；旧 Auth 无此接口(404)时视作未登记（identity_pub=null）
function getIdentity(deviceId) {
  return authRequest('/api/device/identity?device_id=' + encodeURIComponent(deviceId), null, 2000).then(r => {
    if (r.unavailable) return { unavailable: true };
    if (r.status === 404) return { unavailable: false, identity_pub: null };
    if (r.status !== 200 || !r.json) return { unavailable: true };
    const j = r.json;
    if (!j.ok) return { unavailable: false, identity_pub: null };
    const pub = (typeof j.identity_pub === 'string' && j.identity_pub) ? j.identity_pub : null;
    return { unavailable: false, identity_pub: pub };
  });
}

function identityFp(pub) {
  return pub ? crypto.createHash('sha256').update(pub).digest('hex').slice(0, 12) : 'none';
}

// ---------- E2E 签名规范（§9.2.4，逐字节） ----------
function canonicalOfferString(o) {
  return [
    'PPE1',
    'v1',
    o.type,
    o.session,
    o.initiator_device_id,
    o.responder_device_id,
    o.initiator_identity,
    o.responder_identity,
    o.same_owner ? '1' : '0',
    o.peer_device_id,
    o.peer_identity,
    String(o.peer_ip),
    String(o.peer_port),
    String(o.relay_host),
    String(o.relay_port),
    o.initiator ? 'true' : 'false',
    o.e2e ? 'true' : 'false',
    String(o.expires)
  ].join('|');
}

function signOffer(o, privateKey) {
  const canonical = canonicalOfferString(o);
  const sig = crypto.sign(null, Buffer.from(canonical, 'utf8'), privateKey);
  return { canonical, server_sig: sig.toString('base64url') };
}

// ---------- 消息处理 ----------
async function handleMessage(buf, rinfo) {
  let msg;
  try { msg = JSON.parse(buf.toString('utf8')); } catch (e) { return; }
  if (!msg || !msg.type) return;

  try {
    // 心跳：刷新 NAT 映射记录（保留 clientVersion/caps/identityPub 等字段）
    if (msg.type === 'heartbeat') {
      const deviceId = String(msg.device_id);
      const d = devices.get(deviceId);
      if (!d) return send({ type: 'heartbeat_ack', online_devices: 0, need_register: true }, rinfo);
      const now = Date.now();
      if (BIND_SOURCE) {
        const sameSource = d.addr === rinfo.address && d.port === rinfo.port;
        if (!sameSource) {
          let authorized = false;
          if (typeof msg.device_secret === 'string' && msg.device_secret) {
            const v = await verifyDevice(deviceId, msg.device_secret);
            authorized = v.ok;
          }
          if (!authorized) {
            console.log(`[Punch] heartbeat source mismatch rejected device=${deviceId} ip=${rinfo.address} need_register`);
            return send({ type: 'heartbeat_ack', online_devices: devices.size, need_register: true }, rinfo);
          }
        }
      }
      d.addr = rinfo.address; d.port = rinfo.port; d.lastSeen = now;
      return send({ type: 'heartbeat_ack', online_devices: devices.size }, rinfo);
    }

    // 注册：验证设备凭证后记录公网端点
    if (msg.type === 'register') {
      const deviceId = String(msg.device_id || '');
      const deviceSecret = String(msg.device_secret || '');
      if (!deviceId || !deviceSecret) return send({ type: 'error', error: '缺少 device_id/device_secret' }, rinfo);
      const regNow = Date.now();
      if (!rateAllow(registerRateIp, rinfo.address, REGISTER_RATE_MAX_IP, regNow)) {
        console.log(`[Punch] register rate limited (ip) device=${deviceId} ip=${rinfo.address}`);
        return send({ type: 'error', error: '请求过于频繁，请稍后再试' }, rinfo);
      }
      if (!rateAllow(registerRateDevice, deviceId, REGISTER_RATE_MAX_DEVICE, regNow)) {
        console.log(`[Punch] register rate limited (device) device=${deviceId} ip=${rinfo.address}`);
        return send({ type: 'error', error: '请求过于频繁，请稍后再试' }, rinfo);
      }
      const clientVersion = typeof msg.client_version === 'string' ? msg.client_version.trim() : null;
      if (MIN_CLIENT_VERSION && versionBelow(clientVersion, MIN_CLIENT_VERSION)) {
        console.log(`[Punch] register rejected (version too old) device=${deviceId} version=${clientVersion || 'none'}`);
        return send({
          type: 'error', code: 'CLIENT_VERSION_TOO_OLD', error: '客户端版本过低，请升级',
          min_client_version: MIN_CLIENT_VERSION
        }, rinfo);
      }
      const caps = normalizeCaps(msg.caps);
      const v = await verifyDevice(deviceId, deviceSecret);
      if (!v.ok) return send({ type: 'error', error: '设备凭证校验失败' }, rinfo);
      devices.set(deviceId, {
        addr: rinfo.address, port: rinfo.port, lastSeen: Date.now(), owner: v.owner,
        clientVersion, caps, identityPub: v.identity_pub || null
      });
      return send({
        type: 'registered', your_ip: rinfo.address, your_port: rinfo.port,
        server_protocol: 2, e2e_available: true, e2e_min_client_version: E2E_MIN_CLIENT_VERSION
      }, rinfo);
    }

    // 发起连接：校验授权后协调双方打洞
    if (msg.type === 'connect') {
      const now = Date.now();
      const srcId = String(msg.device_id || '');
      const dstId = String(msg.dst_id || '');
      const ipOk = rateAllow(connectRateIp, rinfo.address, CONNECT_RATE_MAX_IP, now);
      const devOk = rateAllow(connectRateDevice, srcId, CONNECT_RATE_MAX_DEVICE, now);
      if (!ipOk || !devOk) {
        console.log(`[Punch] connect rate limited src=${srcId} ip=${rinfo.address}`);
        return send({ type: 'error', error: '请求过于频繁，请稍后再试' }, rinfo);
      }
      const src = devices.get(srcId);
      const dst = devices.get(dstId);
      if (!src || Date.now() - src.lastSeen > STALE_MS)
        return send({ type: 'error', error: '本机未注册或已离线，请先 register' }, rinfo);
      if (!dst || Date.now() - dst.lastSeen > STALE_MS)
        return send({ type: 'error', error: '目标设备不在线' }, rinfo);
      // 可选来源绑定（默认关闭；开启后异源 connect 需携带有效 device_secret，防止端点覆盖/配额冒用）
      if (BIND_SOURCE) {
        const sameSource = src.addr === rinfo.address && src.port === rinfo.port;
        if (!sameSource) {
          let authorized = false;
          if (typeof msg.device_secret === 'string' && msg.device_secret) {
            const v = await verifyDevice(srcId, msg.device_secret);
            authorized = v.ok;
          }
          if (!authorized) {
            console.log(`[Punch] connect rejected (source mismatch) src=${srcId} ip=${rinfo.address}`);
            return send({
              type: 'error', code: 'SOURCE_MISMATCH',
              error: '本机未注册或已离线，请先 register'
            }, rinfo);
          }
        }
      }
      // 确保使用最新的端点（发起方本次发包的映射可能已变化）
      src.addr = rinfo.address; src.port = rinfo.port; src.lastSeen = Date.now();
      const sameOwner = !!src.owner && src.owner === dst.owner;
      if (!sameOwner) {
        const ticket = typeof msg.ticket === 'string' ? msg.ticket.trim() : '';
        if (!ticket) {
          console.log(`[Punch] connect denied (ticket required) src=${srcId} dst=${dstId}`);
          return send({ type: 'error', error: '跨账号连接需要设备密码授权票据' }, rinfo);
        }
        const v = await verifyTicket(ticket, dstId, srcId);
        if (!v.ok) {
          console.log(`[Punch] connect denied (ticket ${v.unavailable ? 'check failed' : 'invalid'}) src=${srcId} dst=${dstId}`);
          if (v.unavailable) {
            return send({ type: 'error', code: 'AUTH_UNAVAILABLE', error: '授权服务暂不可用' }, rinfo);
          }
          return send({ type: 'error', error: '连接授权无效或已过期' }, rinfo);
        }
      }

      // E2E 判定（仅在双方均声明 e2e 能力且版本达标时才查询/要求身份公钥；legacy 路径不受影响）
      // 候选 E2E 连接每次都向 Auth 取最新公钥，避免设备轮换后 Punch 使用陈旧缓存（DEF-11）
      let e2e = false;
      let srcIdentity = null;
      let dstIdentity = null;
      const srcCaps = Array.isArray(src.caps) ? src.caps : [];
      const dstCaps = Array.isArray(dst.caps) ? dst.caps : [];
      const candidate = srcCaps.includes('e2e') && dstCaps.includes('e2e') &&
        !versionBelow(src.clientVersion, E2E_MIN_CLIENT_VERSION) &&
        !versionBelow(dst.clientVersion, E2E_MIN_CLIENT_VERSION);
      if (candidate) {
        const [rs, rd] = await Promise.all([getIdentity(srcId), getIdentity(dstId)]);
        if (rs.unavailable || rd.unavailable) {
          console.log(`[Punch] connect denied (identity lookup failed) src=${srcId} dst=${dstId}`);
          return send({ type: 'error', code: 'AUTH_UNAVAILABLE', error: '授权服务暂不可用' }, rinfo);
        }
        srcIdentity = rs.identity_pub || null;
        dstIdentity = rd.identity_pub || null;
        src.identityPub = srcIdentity;
        dst.identityPub = dstIdentity;
        e2e = !!(srcIdentity && dstIdentity);
      }

      const session = crypto.randomBytes(16).toString('hex');
      const expires = Date.now() + OFFER_TTL_MS;
      let punchMsg = {
        type: 'punch', session, same_owner: sameOwner,
        peer_ip: dst.addr, peer_port: dst.port,
        relay_host: RELAY_HOST, relay_port: RELAY_PORT,
        initiator: true,
        e2e: false
      };
      let incomingMsg = {
        type: 'incoming', session, same_owner: sameOwner,
        peer_ip: rinfo.address, peer_port: rinfo.port,
        relay_host: RELAY_HOST, relay_port: RELAY_PORT,
        initiator: false,
        e2e: false
      };
      if (e2e) {
        if (!signingKey) {
          console.log(`[Punch] connect denied (signing key unavailable) src=${srcId} dst=${dstId}`);
          return send({ type: 'error', code: 'E2E_SIGNING_UNAVAILABLE', error: '端到端认证服务暂不可用' }, rinfo);
        }
        try {
          const punchFields = {
            e2e: true,
            peer_device_id: dstId,
            peer_identity: dstIdentity,
            expires,
            sig_alg: 'ed25519',
            sig_key_id: SIGNING_KEY_ID
          };
          const pSigned = signOffer(Object.assign({}, punchMsg, punchFields, {
            initiator_device_id: srcId,
            responder_device_id: dstId,
            initiator_identity: srcIdentity,
            responder_identity: dstIdentity
          }), signingKey);
          punchMsg = Object.assign({}, punchMsg, punchFields, { server_sig: pSigned.server_sig });

          const incomingFields = {
            e2e: true,
            peer_device_id: srcId,
            peer_identity: srcIdentity,
            expires,
            sig_alg: 'ed25519',
            sig_key_id: SIGNING_KEY_ID
          };
          const iSigned = signOffer(Object.assign({}, incomingMsg, incomingFields, {
            initiator_device_id: srcId,
            responder_device_id: dstId,
            initiator_identity: srcIdentity,
            responder_identity: dstIdentity
          }), signingKey);
          incomingMsg = Object.assign({}, incomingMsg, incomingFields, { server_sig: iSigned.server_sig });
        } catch (e) {
          console.log(`[Punch] connect denied (sign failed: ${e.message}) src=${srcId} dst=${dstId}`);
          return send({ type: 'error', code: 'E2E_SIGNING_UNAVAILABLE', error: '端到端认证服务暂不可用' }, rinfo);
        }
      }

      send(punchMsg, rinfo);
      send(incomingMsg, { address: dst.addr, port: dst.port });
      const idInfo = e2e ? ` idfp=${identityFp(srcIdentity)}/${identityFp(dstIdentity)}` : '';
      console.log(`[Punch] connect session=${session.slice(0, 8)}... src=${srcId}(${src.addr}:${src.port}) dst=${dstId}(${dst.addr}:${dst.port}) auth=${sameOwner ? 'same_owner' : 'ticket'} e2e=${e2e}${idInfo}`);
      return;
    }
  } catch (e) {
    console.error('[Punch] handler error:', e.message);
  }
}

function start() {
  sock = dgram.createSocket('udp4');
  sock.on('message', handleMessage);
  sock.on('error', e => console.error('[Punch] socket error:', e.message));
  sock.bind(PORT, '0.0.0.0', () => console.log(`[PunchServer] listening on 0.0.0.0:${PORT}/udp`));

  // 清理离线设备与限速状态
  setInterval(() => {
    const now = Date.now();
    for (const [id, d] of devices) {
      if (now - d.lastSeen > STALE_MS) {
        devices.delete(id);
        console.log(`[Punch] device ${id} offline (timeout)`);
      }
    }
    for (const map of [connectRateIp, connectRateDevice, registerRateIp, registerRateDevice]) {
      for (const [key, arr] of map) {
        const kept = arr.filter(t => t > now - CONNECT_WINDOW_MS);
        if (kept.length) map.set(key, kept); else map.delete(key);
      }
    }
    pruneVerifyCache(now);
  }, 10 * 1000);

  // 在线状态日志
  setInterval(() => console.log(`[Punch] online devices: ${devices.size}`), 60 * 1000);
}

if (require.main === module) start();

module.exports = {
  canonicalOfferString,
  signOffer,
  parseVersion,
  compareVersion,
  versionBelow,
  normalizeCaps
};
