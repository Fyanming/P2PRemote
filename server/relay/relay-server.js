// 中继服务器 (RelayServer)
// 运行在中继服务器上，UDP 3479
// 打洞失败时按 session 双向转发客户端 UDP 数据
//
// 客户端协议（二进制帧）：
//   0x01 + JSON  -> 注册: {"session":"...","device":"123456789"}  回复 0x03+JSON {"ok":true,"ready":n}
//   0x02 + [2字节session长度][session utf8][payload] -> 数据帧，转发原始 payload 给对端
//   服务器 -> 客户端: 0x03+JSON 状态；转发的数据帧不带任何头（原始 payload）
const dgram = require('dgram');

const PORT = 3479;
const SESSION_IDLE_MS = 120 * 1000; // session 空闲超时
// UDP 收发缓冲：默认 64KB 在关键帧/ARQ 突发时易丢包；与客户端 4MB/1MB 对齐（可用环境变量覆盖）
const RECV_BUFFER_BYTES = Number(process.env.P2P_RELAY_RECV_BUFFER_BYTES || 4 * 1024 * 1024);
const SEND_BUFFER_BYTES = Number(process.env.P2P_RELAY_SEND_BUFFER_BYTES || 1024 * 1024);

const sock = dgram.createSocket('udp4');
// sessions: session -> { a:{addr,port,lastSeen}, b:{addr,port,lastSeen}, created }
// addrByEndpoint 反查: "ip:port" -> { session, side }
const sessions = new Map();
const endpointIndex = new Map();

function key(addr, port) { return addr + ':' + port; }

function handleRegister(buf, rinfo) {
  let msg;
  try { msg = JSON.parse(buf.slice(1).toString('utf8')); } catch (e) { return; }
  if (!msg || !msg.session) return;
  const session = String(msg.session);
  let s = sessions.get(session);
  if (!s) { s = { a: null, b: null, created: Date.now() }; sessions.set(session, s); }
  const ep = key(rinfo.address, rinfo.port);
  // 该端点已经在其他 session 中注册过 -> 清除旧关联
  const old = endpointIndex.get(ep);
  if (old && old.session !== session) {
    const os = sessions.get(old.session);
    if (os) os[old.side] = null;
  }
  let side;
  if (s.a && key(s.a.addr, s.a.port) === ep) side = 'a';
  else if (s.b && key(s.b.addr, s.b.port) === ep) side = 'b';
  else if (!s.a) side = 'a';
  else if (!s.b) side = 'b';
  else side = key(s.a.addr, s.a.port) === ep ? 'a' : 'b';
  s[side] = { addr: rinfo.address, port: rinfo.port, lastSeen: Date.now() };
  endpointIndex.set(ep, { session, side });
  const ready = (s.a ? 1 : 0) + (s.b ? 1 : 0);
  const reply = Buffer.concat([Buffer.from([0x03]), Buffer.from(JSON.stringify({
    ok: true, ready, initiator: side === 'a' ? true : false
  }))]);
  sock.send(reply, rinfo.port, rinfo.address);
  console.log(`[Relay] register session=${session.slice(0, 8)}... side=${side} ep=${ep} ready=${ready}`);
}

function handleData(buf, rinfo) {
  if (buf.length < 3) return;
  const sLen = buf.readUInt16BE(1);
  if (buf.length < 3 + sLen) return;
  const session = buf.slice(3, 3 + sLen).toString('utf8');
  const payload = buf.slice(3 + sLen);
  const s = sessions.get(session);
  if (!s || !s.a || !s.b) return;
  const ep = key(rinfo.address, rinfo.port);
  let target = null;
  if (key(s.a.addr, s.a.port) === ep) target = s.b;
  else if (key(s.b.addr, s.b.port) === ep) target = s.a;
  if (!target) return; // 非本 session 成员的数据丢弃
  s.a.lastSeen = Date.now(); s.b.lastSeen = Date.now();
  sock.send(payload, target.port, target.addr);
}

sock.on('message', (buf, rinfo) => {
  if (!buf.length) return;
  const type = buf[0];
  if (type === 0x01) handleRegister(buf, rinfo);
  else if (type === 0x02) handleData(buf, rinfo);
  // 其他类型忽略
});

sock.on('error', e => console.error('[Relay] socket error:', e.message));

sock.bind(PORT, '0.0.0.0', () => {
  try {
    sock.setRecvBufferSize(RECV_BUFFER_BYTES);
    sock.setSendBufferSize(SEND_BUFFER_BYTES);
  } catch (e) {
    console.error('[Relay] set socket buffer error:', e.message);
  }
  console.log(`[RelayServer] listening on 0.0.0.0:${PORT}/udp recvBuf=${sock.getRecvBufferSize()} sendBuf=${sock.getSendBufferSize()}`);
});

// 清理空闲 session
setInterval(() => {
  const now = Date.now();
  for (const [session, s] of sessions) {
    const last = Math.max(s.a ? s.a.lastSeen : 0, s.b ? s.b.lastSeen : 0, s.created);
    if (now - last > SESSION_IDLE_MS) {
      for (const side of ['a', 'b']) {
        if (s[side]) endpointIndex.delete(key(s[side].addr, s[side].port));
      }
      sessions.delete(session);
      console.log(`[Relay] session ${session.slice(0, 8)}... timeout, removed`);
    }
  }
}, 30 * 1000);
