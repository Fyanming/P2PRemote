// TCP 中继最小自测脚本（本地，不起公网/不部署）
// 用法：node server/relay/tests/tcp-relay.test.js
// 覆盖：注册/ready、双向转发（0x04 帧）、断开清理后重注册、每 IP 限流、注册超时
const { spawn } = require('child_process');
const net = require('net');
const path = require('path');

const PORT = 13480;
const HOST = '127.0.0.1';
const SESSION = 'a'.repeat(32); // 32 位 hex 形态的 session

let failures = 0;
function check(name, cond) {
  console.log((cond ? 'PASS' : 'FAIL') + ' - ' + name);
  if (!cond) failures++;
}
const sleep = ms => new Promise(r => setTimeout(r, ms));

function frame(body) {
  const head = Buffer.alloc(2);
  head.writeUInt16BE(body.length);
  return Buffer.concat([head, body]);
}

// 帧接收器：按 [u16 len][body] 切帧，回调 (body)
function pump(socket, onFrame) {
  let buf = Buffer.alloc(0);
  socket.on('data', chunk => {
    buf = Buffer.concat([buf, chunk]);
    while (buf.length >= 2) {
      const len = buf.readUInt16BE(0);
      if (buf.length < 2 + len) break;
      onFrame(buf.slice(2, 2 + len));
      buf = buf.slice(2 + len);
    }
  });
}

function connect() {
  return new Promise(resolve => {
    const s = net.connect(PORT, HOST, () => resolve(s));
  });
}

function sendRegister(socket) {
  socket.write(frame(Buffer.concat([Buffer.from([0x01]),
    Buffer.from(JSON.stringify({ session: SESSION, device: 'test' }))])));
}

function sendData(socket, payload) {
  const sessionBuf = Buffer.from(SESSION);
  const body = Buffer.alloc(3 + sessionBuf.length + payload.length);
  body[0] = 0x02;
  body.writeUInt16BE(sessionBuf.length, 1);
  sessionBuf.copy(body, 3);
  Buffer.from(payload).copy(body, 3 + sessionBuf.length);
  socket.write(frame(body));
}

// 等待某条件成立的帧（超时 reject）
function waitFor(socket, pred, ms = 3000, label = 'frame') {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { cleanup(); reject(new Error('timeout waiting ' + label)); }, ms);
    function cleanup() { clearTimeout(timer); socket.off('frame', onFrame); }
    function onFrame(body) { if (pred(body)) { cleanup(); resolve(body); } }
    socket.on('frame', onFrame);
  });
}

function waitClose(socket, ms = 5000) {
  return new Promise(resolve => {
    if (socket.destroyed) return resolve(true);
    const t = setTimeout(() => resolve(false), ms);
    socket.on('close', () => { clearTimeout(t); resolve(true); });
  });
}

function parseStatus(body) {
  return JSON.parse(body.slice(1).toString('utf8')); // 0x03 + JSON
}

(async () => {
  // 启动被测服务端
  const server = spawn(process.execPath, [path.join(__dirname, '..', 'relay-server.js')], {
    env: {
      ...process.env,
      RELAY_TCP_PORT: String(PORT),
      RELAY_TCP_HOST: HOST,
      RELAY_TCP_MAX_PER_IP: '2',
      RELAY_TCP_MAX_CONNS: '8',
      RELAY_TCP_REG_TIMEOUT_MS: '1500'
    },
    stdio: ['ignore', 'pipe', 'pipe']
  });
  server.stdout.on('data', d => process.stdout.write('[server] ' + d));
  server.stderr.on('data', d => process.stdout.write('[server:err] ' + d));
  await sleep(500);

  try {
    // 1. 客户端 A 注册 -> ready=1, initiator=true
    const a = await connect();
    pump(a, b => a.emit('frame', b));
    sendRegister(a);
    const stA = parseStatus(await waitFor(a, b => b[0] === 0x03, 3000, 'A reg'));
    check('A 注册 ready=1 initiator=true', stA.ready === 1 && stA.initiator === true);

    // 2. 客户端 B 注册 -> ready=2, initiator=false
    const b = await connect();
    pump(b, x => b.emit('frame', x));
    sendRegister(b);
    const stB = parseStatus(await waitFor(b, x => x[0] === 0x03, 3000, 'B reg'));
    check('B 注册 ready=2 initiator=false', stB.ready === 2 && stB.initiator === false);

    // 3. A -> B 转发（S->C 应为 0x04 帧，保留 payload）
    sendData(a, 'hello-from-A');
    const fwdB = await waitFor(b, x => x[0] === 0x04, 3000, 'A->B payload');
    check('A->B 转发 0x04 payload 正确', fwdB.slice(1).toString() === 'hello-from-A');

    // 4. B -> A 转发
    sendData(b, 'hello-from-B');
    const fwdA = await waitFor(a, x => x[0] === 0x04, 3000, 'B->A payload');
    check('B->A 转发 0x04 payload 正确', fwdA.slice(1).toString() === 'hello-from-B');

    // 5. 0x01 保活重注册（同一连接）-> ready=2
    sendRegister(a);
    const stA2 = parseStatus(await waitFor(a, x => x[0] === 0x03, 3000, 'A re-reg'));
    check('A 保活重注册 ready=2', stA2.ready === 2);

    // 6. 每 IP 限流：第 3 条连接（127.0.0.1）应被直接断开
    const c = await connect();
    const cClosed = await waitClose(c, 3000);
    check('第 3 条连接被限流断开', cClosed);

    // 7. A 断开 -> 端点即时注销；重连后可重新占回 a 侧
    a.destroy();
    await sleep(300);
    const a2 = await connect();
    pump(a2, x => a2.emit('frame', x));
    sendRegister(a2);
    const stA3 = parseStatus(await waitFor(a2, x => x[0] === 0x03, 3000, 'A2 re-reg'));
    check('A 断开后重连重新注册 ready=2 initiator=true', stA3.ready === 2 && stA3.initiator === true);

    // 8. 新 A2 连接仍可正常转发
    sendData(a2, 'hello-again');
    const fwdB2 = await waitFor(b, x => x[0] === 0x04, 3000, 'A2->B payload');
    check('重连后 A2->B 转发正常', fwdB2.slice(1).toString() === 'hello-again');

    // 9. 注册超时：不发 0x01 的连接应被断开（REG_TIMEOUT_MS=1500）
    // 先释放一条连接名额，避免被每 IP 限流拦截
    b.destroy();
    await sleep(300);
    const d = await connect();
    const dClosed = await waitClose(d, 4000);
    check('未注册连接超时断开', dClosed);
  } catch (e) {
    check('异常: ' + e.message, false);
  } finally {
    server.kill();
  }

  console.log(failures ? `\n${failures} 项失败` : '\n全部通过');
  process.exit(failures ? 1 : 0);
})();
