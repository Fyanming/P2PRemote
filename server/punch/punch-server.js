// 打洞服务端 (PunchServer)
// 运行在打洞服务器上，UDP 3478
// 职责：
//   1. 设备上线登记：验证设备凭证（调用 AuthServer），记录 NAT 映射后的公网端点
//   2. 心跳保活：维持客户端 NAT 映射，维护在线列表
//   3. 连接协调：A 请求连接 B 时，校验授权（同账号免密；跨账号需目标设备密码换取的短时票据，
//      调用 AuthServer /api/ticket/verify 校验），通过后向双方下发对方公网端点 + session，客户端据此互相打洞
//   4. 下发中继地址作为兜底
//
// 控制面消息全部为 JSON 文本，每包一条，带 type 字段：
//   client -> server:
//     {type:"register", device_id, device_secret}
//     {type:"heartbeat", device_id}
//     {type:"connect", device_id, dst_id[, ticket]}   // 跨账号必须携带 ticket；同账号可省略
//   server -> client:
//     {type:"registered", your_ip, your_port}
//     {type:"heartbeat_ack", online_devices:n[, need_register:true]}
//     {type:"punch",  session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:true}   (发给发起方)
//     {type:"incoming", session, same_owner, peer_ip, peer_port, relay_host, relay_port, initiator:false} (发给接收方)
//     {type:"error", error}
const dgram = require('dgram');
const http = require('http');
const crypto = require('crypto');

// ---------- 配置 ----------
const PORT = Number(process.env.P2P_PUNCH_PORT || 3478);
const AUTH_HOST = process.env.P2P_AUTH_PUBLIC_HOST || '8.163.29.60'; // AuthServer 公网地址
const AUTH_PORT = Number(process.env.P2P_AUTH_PUBLIC_PORT || 10163); // AuthServer 对外端口
const RELAY_HOST = process.env.P2P_RELAY_PUBLIC_HOST || '47.114.87.165'; // RelayServer 地址（8.163.29.60 经 frp 的旧中继已停用，勿再默认下发）
const RELAY_PORT = Number(process.env.P2P_RELAY_PUBLIC_PORT || 63187); // RelayServer 对外端口（下发给客户端）
const STALE_MS = 30 * 1000; // 设备超过 30 秒无心跳视为离线
const CONNECT_WINDOW_MS = 60 * 1000;
const CONNECT_RATE_MAX_IP = Number(process.env.P2P_CONNECT_RATE_MAX_IP || 60);       // 每来源 IP 每分钟 connect 上限
const CONNECT_RATE_MAX_DEVICE = Number(process.env.P2P_CONNECT_RATE_MAX_DEVICE || 30); // 每设备每分钟 connect 上限

const sock = dgram.createSocket('udp4');
// devices: device_id -> { addr, port, lastSeen, owner }
const devices = new Map();
// verifyCache: "id|secret" -> { ok, owner, time }
const verifyCache = new Map();
// connectRate: key -> [ts]
const connectRateIp = new Map();
const connectRateDevice = new Map();

function send(obj, rinfo) {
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

function verifyDevice(deviceId, deviceSecret) {
  return new Promise(resolve => {
    const cacheKey = deviceId + '|' + deviceSecret;
    const cached = verifyCache.get(cacheKey);
    if (cached && Date.now() - cached.time < 300 * 1000) return resolve(cached);
    const body = JSON.stringify({ device_id: deviceId, device_secret: deviceSecret });
    const req = http.request({
      host: AUTH_HOST, port: AUTH_PORT, path: '/api/device/verify', method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body) },
      timeout: 5000
    }, res => {
      let data = '';
      res.on('data', c => data += c);
      res.on('end', () => {
        let result = { ok: false };
        try { const r = JSON.parse(data); result = { ok: !!r.ok, owner: r.owner }; } catch (e) {}
        result.time = Date.now();
        verifyCache.set(cacheKey, result);
        resolve(result);
      });
    });
    req.on('timeout', () => { req.destroy(); resolve({ ok: false }); });
    req.on('error', () => resolve({ ok: false }));
    req.end(body);
  });
}

// 校验跨账号连接授权票据（不缓存；票据一次性，校验成功后由 AuthServer 销毁）
function verifyTicket(ticket, targetDeviceId, requesterDeviceId) {
  return new Promise(resolve => {
    const body = JSON.stringify({
      ticket,
      device_id: targetDeviceId,
      requester_device_id: requesterDeviceId
    });
    const req = http.request({
      host: AUTH_HOST, port: AUTH_PORT, path: '/api/ticket/verify', method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body) },
      timeout: 3000
    }, res => {
      let data = '';
      res.on('data', c => data += c);
      res.on('end', () => {
        try {
          const r = JSON.parse(data);
          resolve({ ok: !!r.ok });
        } catch (e) {
          resolve({ ok: false });
        }
      });
    });
    req.on('timeout', () => { req.destroy(); resolve({ ok: false, unavailable: true }); });
    req.on('error', () => resolve({ ok: false, unavailable: true }));
    req.end(body);
  });
}

sock.on('message', async (buf, rinfo) => {
  let msg;
  try { msg = JSON.parse(buf.toString('utf8')); } catch (e) { return; }
  if (!msg || !msg.type) return;

  // 心跳：刷新 NAT 映射记录
  if (msg.type === 'heartbeat') {
    const d = devices.get(String(msg.device_id));
    if (!d) return send({ type: 'heartbeat_ack', online_devices: 0, need_register: true }, rinfo);
    d.addr = rinfo.address; d.port = rinfo.port; d.lastSeen = Date.now();
    return send({ type: 'heartbeat_ack', online_devices: devices.size }, rinfo);
  }

  // 注册：验证设备凭证后记录公网端点
  if (msg.type === 'register') {
    const deviceId = String(msg.device_id || '');
    const deviceSecret = String(msg.device_secret || '');
    if (!deviceId || !deviceSecret) return send({ type: 'error', error: '缺少 device_id/device_secret' }, rinfo);
    const v = await verifyDevice(deviceId, deviceSecret);
    if (!v.ok) return send({ type: 'error', error: '设备凭证校验失败' }, rinfo);
    devices.set(deviceId, { addr: rinfo.address, port: rinfo.port, lastSeen: Date.now(), owner: v.owner });
    return send({ type: 'registered', your_ip: rinfo.address, your_port: rinfo.port }, rinfo);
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
        return send({ type: 'error', error: v.unavailable ? '授权服务暂不可用' : '连接授权无效或已过期' }, rinfo);
      }
    }
    const session = crypto.randomBytes(16).toString('hex');
    send({
      type: 'punch', session, same_owner: sameOwner,
      peer_ip: dst.addr, peer_port: dst.port,
      relay_host: RELAY_HOST, relay_port: RELAY_PORT,
      initiator: true
    }, rinfo);
    send({
      type: 'incoming', session, same_owner: sameOwner,
      peer_ip: rinfo.address, peer_port: rinfo.port,
      relay_host: RELAY_HOST, relay_port: RELAY_PORT,
      initiator: false
    }, { address: dst.addr, port: dst.port });
    console.log(`[Punch] connect session=${session.slice(0, 8)}... src=${srcId}(${src.addr}:${src.port}) dst=${dstId}(${dst.addr}:${dst.port}) auth=${sameOwner ? 'same_owner' : 'ticket'}`);
    return;
  }
});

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
  for (const map of [connectRateIp, connectRateDevice]) {
    for (const [key, arr] of map) {
      const kept = arr.filter(t => t > now - CONNECT_WINDOW_MS);
      if (kept.length) map.set(key, kept); else map.delete(key);
    }
  }
}, 10 * 1000);

// 在线状态日志
setInterval(() => console.log(`[Punch] online devices: ${devices.size}`), 60 * 1000);
