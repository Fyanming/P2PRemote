// 中继服务器 (RelayServer)
// 运行在中继服务器上，UDP 3479 + TCP 3480（双协议并行，共享同一 sessions 表）
// 打洞失败时按 session 双向转发客户端数据
//
// UDP 协议（不变，二进制数据报）：
//   0x01 + JSON  -> 注册: {"session":"...","device":"123456789"}  回复 0x03+JSON {"ok":true,"ready":n}
//   0x02 + [2字节session长度][session utf8][payload] -> 数据帧，转发原始 payload 给对端
//   服务器 -> 客户端: 0x03+JSON 状态；转发的数据帧不带任何头（原始 payload）
//
// TCP 协议（新增，长度前缀分帧，保留数据报边界）：
//   帧格式（双向统一）：[u16 BE 帧长][帧体]，帧体上限 65535 字节
//   客户端 -> 服务器帧体：
//     0x01 + JSON                     注册/保活，语义与 UDP 相同
//     0x02 + [u16 session长度][session utf8][payload]  数据帧，语义与 UDP 相同
//   服务器 -> 客户端帧体：
//     0x03 + JSON                     注册响应，语义与 UDP 相同
//     0x04 + payload                  转发数据（新增类型，避免与 0x03 状态帧歧义）
//   TCP 断开即注销对应端点；未在 REG_TIMEOUT_MS 内注册的连接被断开
const dgram = require('dgram');
const net = require('net');

const UDP_PORT = parseInt(process.env.RELAY_UDP_PORT || '3479', 10);
const SESSION_IDLE_MS = 120 * 1000; // session 空闲超时

// TCP 中继配置（环境变量可覆盖）
const TCP_PORT = parseInt(process.env.RELAY_TCP_PORT || '3480', 10);
const TCP_HOST = process.env.RELAY_TCP_HOST || '127.0.0.1';
const TCP_MAX_CONNS = parseInt(process.env.RELAY_TCP_MAX_CONNS || '64', 10);       // 总连接上限
const TCP_MAX_PER_IP = parseInt(process.env.RELAY_TCP_MAX_PER_IP || '2', 10);      // 每 IP 连接上限
const TCP_REG_TIMEOUT_MS = parseInt(process.env.RELAY_TCP_REG_TIMEOUT_MS || '10000', 10); // 注册超时

const sock = dgram.createSocket('udp4');
// sessions: session -> { a:endpoint, b:endpoint, created }
// endpoint: { addr, port, transport:'udp'|'tcp', conn?(TCP socket), lastSeen }
// endpointIndex 反查: "transport://ip:port" -> { session, side }
const sessions = new Map();
const endpointIndex = new Map();

function keyOf(ep) { return ep.transport + '://' + ep.addr + ':' + ep.port; }

// 统一注册逻辑（UDP/TCP 共用）：分配 a/b 侧别，返回 { s, side, ready }
function registerEndpoint(session, ep) {
  let s = sessions.get(session);
  if (!s) { s = { a: null, b: null, created: Date.now() }; sessions.set(session, s); }
  const epKey = keyOf(ep);
  // 该端点已经在其他 session 中注册过 -> 清除旧关联
  const old = endpointIndex.get(epKey);
  if (old && old.session !== session) {
    const os = sessions.get(old.session);
    if (os) os[old.side] = null;
  }
  let side;
  if (s.a && keyOf(s.a) === epKey) side = 'a';
  else if (s.b && keyOf(s.b) === epKey) side = 'b';
  else if (!s.a) side = 'a';
  else if (!s.b) side = 'b';
  else side = 'b'; // a/b 均被其他端点占用时覆盖 b 侧
  s[side] = { addr: ep.addr, port: ep.port, transport: ep.transport, conn: ep.conn || null, lastSeen: Date.now() };
  endpointIndex.set(epKey, { session, side });
  const ready = (s.a ? 1 : 0) + (s.b ? 1 : 0);
  console.log(`[Relay] register session=${session.slice(0, 8)}... side=${side} ep=${epKey} ready=${ready}`);
  return { s, side, ready };
}

function handleRegister(buf, ep, reply) {
  let msg;
  try { msg = JSON.parse(buf.slice(1).toString('utf8')); } catch (e) { return false; }
  if (!msg || !msg.session) return false;
  const { s, side, ready } = registerEndpoint(String(msg.session), ep);
  reply(Buffer.concat([Buffer.from([0x03]), Buffer.from(JSON.stringify({
    ok: true, ready, initiator: side === 'a'
  }))]));
  return true;
}

// 按 session 找出发送者与目标端点；非本 session 成员的数据丢弃
function findTarget(session, senderEp) {
  const s = sessions.get(session);
  if (!s || !s.a || !s.b) return null;
  const senderKey = keyOf(senderEp);
  let target = null;
  if (keyOf(s.a) === senderKey) target = s.b;
  else if (keyOf(s.b) === senderKey) target = s.a;
  if (!target) return null;
  s.a.lastSeen = Date.now(); s.b.lastSeen = Date.now();
  return target;
}

// 把 payload 投递到目标端点（UDP 走数据报，TCP 走 0x04 帧）
function deliver(payload, target) {
  if (target.transport === 'tcp') {
    if (!target.conn || target.conn.destroyed) return;
    const body = Buffer.allocUnsafe(1 + payload.length);
    body[0] = 0x04;
    payload.copy(body, 1);
    const head = Buffer.alloc(2);
    head.writeUInt16BE(body.length);
    target.conn.write(Buffer.concat([head, body]));
  } else {
    sock.send(payload, target.port, target.addr);
  }
}

function handleData(buf, senderEp) {
  if (buf.length < 3) return;
  const sLen = buf.readUInt16BE(1);
  if (buf.length < 3 + sLen) return;
  const session = buf.slice(3, 3 + sLen).toString('utf8');
  const payload = buf.slice(3 + sLen);
  const target = findTarget(session, senderEp);
  if (target) deliver(payload, target);
}

sock.on('message', (buf, rinfo) => {
  if (!buf.length) return;
  const ep = { addr: rinfo.address, port: rinfo.port, transport: 'udp' };
  const type = buf[0];
  if (type === 0x01) handleRegister(buf, ep, reply => sock.send(reply, rinfo.port, rinfo.address));
  else if (type === 0x02) handleData(buf, ep);
  // 其他类型忽略
});

sock.on('error', e => console.error('[Relay] socket error:', e.message));

sock.bind(UDP_PORT, '0.0.0.0', () => console.log(`[RelayServer] listening on 0.0.0.0:${UDP_PORT}/udp`));

// ---- TCP 中继监听 ----
let tcpConns = 0;
const tcpPerIp = new Map(); // ip -> 当前连接数
const tcpServer = net.createServer(socket => {
  socket.setNoDelay(true);
  const ip = socket.remoteAddress || 'unknown';
  const ep = { addr: ip, port: socket.remotePort, transport: 'tcp', conn: socket };
  const epKey = keyOf(ep);

  // 连接数限流：超限直接断开
  const perIpNow = tcpPerIp.get(ip) || 0;
  if (tcpConns >= TCP_MAX_CONNS || perIpNow >= TCP_MAX_PER_IP) {
    console.log(`[Relay][TCP] reject conn from ${ip} (total=${tcpConns}/${TCP_MAX_CONNS} perIp=${perIpNow}/${TCP_MAX_PER_IP})`);
    socket.destroy();
    return;
  }
  tcpConns++;
  tcpPerIp.set(ip, perIpNow + 1);

  // 注册超时：未发 0x01 的连接到时断开
  const regTimer = setTimeout(() => {
    if (!socket._registered) {
      console.log(`[Relay][TCP] reg timeout, drop ${epKey}`);
      socket.destroy();
    }
  }, TCP_REG_TIMEOUT_MS);

  // 注销：连接关闭时立即释放端点（比 120s 空闲更快回收）
  function unregister() {
    clearTimeout(regTimer);
    tcpConns--;
    const n = (tcpPerIp.get(ip) || 1) - 1;
    if (n <= 0) tcpPerIp.delete(ip); else tcpPerIp.set(ip, n);
    const old = endpointIndex.get(epKey);
    if (old) {
      const s = sessions.get(old.session);
      if (s) s[old.side] = null;
      endpointIndex.delete(epKey);
      console.log(`[Relay][TCP] closed ${epKey}, unregistered session=${old.session.slice(0, 8)}... side=${old.side}`);
    }
  }
  socket.on('close', unregister);
  socket.on('error', e => console.error(`[Relay][TCP] ${epKey} error:`, e.message));

  // 长度前缀分帧解析：[u16 BE 帧长][帧体]
  let buf = Buffer.alloc(0);
  socket.on('data', chunk => {
    buf = buf.length ? Buffer.concat([buf, chunk]) : chunk;
    while (buf.length >= 2) {
      const frameLen = buf.readUInt16BE(0);
      if (frameLen < 1) { socket.destroy(); return; } // 非法帧长
      if (buf.length < 2 + frameLen) break;          // 半包，继续缓冲
      const body = buf.slice(2, 2 + frameLen);
      buf = buf.slice(2 + frameLen);
      if (!body.length) continue;
      const type = body[0];
      if (type === 0x01) {
        const ok = handleRegister(body, ep, reply => {
          const head = Buffer.alloc(2);
          head.writeUInt16BE(reply.length);
          socket.write(Buffer.concat([head, reply]));
        });
        if (ok) socket._registered = true;
      } else if (type === 0x02) {
        handleData(body, ep);
      }
      // 其他类型忽略
    }
  });
});
tcpServer.on('error', e => console.error('[Relay][TCP] server error:', e.message));
tcpServer.listen(TCP_PORT, TCP_HOST, () =>
  console.log(`[RelayServer] listening on ${TCP_HOST}:${TCP_PORT}/tcp (maxConns=${TCP_MAX_CONNS}, maxPerIp=${TCP_MAX_PER_IP})`));

// 清理空闲 session（UDP/TCP 共用）
setInterval(() => {
  const now = Date.now();
  for (const [session, s] of sessions) {
    const last = Math.max(s.a ? s.a.lastSeen : 0, s.b ? s.b.lastSeen : 0, s.created);
    if (now - last > SESSION_IDLE_MS) {
      for (const side of ['a', 'b']) {
        const ep = s[side];
        if (!ep) continue;
        endpointIndex.delete(keyOf(ep));
        if (ep.conn && !ep.conn.destroyed) ep.conn.destroy(); // TCP 端点随 session 一并断开
      }
      sessions.delete(session);
      console.log(`[Relay] session ${session.slice(0, 8)}... timeout, removed`);
    }
  }
}, 30 * 1000);
