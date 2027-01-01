// 运行：node --test server/auth/tests/api-ext.test.js
// 覆盖 2026-12-31 扩展 API：设备重命名/移除/收藏/历史/通知/密码重置/壁纸。
// 启动独立 AuthServer 子进程（临时 data.json 与壁纸目录），用 fetch 真实请求断言。
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

const SERVER = path.join(__dirname, '..', 'auth-server.js');
const PORT = 23456 + Math.floor(Math.random() * 2000);
const BASE = `http://127.0.0.1:${PORT}`;
const TMP = fs.mkdtempSync(path.join(os.tmpdir(), 'p2p-auth-test-'));

let child = null;
let stdoutBuf = '';

function waitListening() {
  return new Promise((resolve, reject) => {
    const t0 = Date.now();
    const poll = async () => {
      try {
        const r = await fetch(BASE + '/api/verify', { method: 'POST' });
        if (r.status === 401) return resolve();
      } catch (e) {}
      if (Date.now() - t0 > 8000) return reject(new Error('服务器启动超时'));
      setTimeout(poll, 100);
    };
    poll();
  });
}

function seenTokens() {
  return [...stdoutBuf.matchAll(/token=([0-9a-f]{64})/g)].map(m => m[1]);
}

// 申请重置并捕获本次请求新产出的令牌（服务端同账号只保留最新令牌，不能按序号取）
async function requestReset(account) {
  const before = new Set(seenTokens());
  const r = await api('POST', '/api/account/password-reset-request', { json: { account } });
  const fresh = seenTokens().filter(t => !before.has(t));
  return { r, token: fresh[0] || null };
}

async function api(method, p, opts = {}) {
  const headers = Object.assign({}, opts.headers);
  if (opts.token) headers['authorization'] = 'Bearer ' + opts.token;
  let body;
  if (opts.json !== undefined) {
    headers['content-type'] = 'application/json';
    body = JSON.stringify(opts.json);
  } else if (opts.raw) {
    body = opts.raw;
  }
  const res = await fetch(BASE + p, { method, headers, body });
  const buf = Buffer.from(await res.arrayBuffer());
  let json = null;
  try { json = JSON.parse(buf.toString('utf8')); } catch (e) {}
  return { status: res.status, headers: res.headers, json, buf };
}

test('00 启动测试服务器', async () => {
  child = spawn(process.execPath, [SERVER], {
    env: Object.assign({}, process.env, {
      P2P_AUTH_PORT: String(PORT),
      P2P_AUTH_DATA: path.join(TMP, 'data.json'),
      P2P_WALLPAPER_DIR: path.join(TMP, 'wallpapers'),
      P2P_WALLPAPER_PER_ACCOUNT: '2',   // 压低配额便于测试
      P2P_RESET_REQ_MAX_ACCOUNT: '3',   // 压低申请限速便于测试 429
      P2P_RESET_REQ_MAX_IP: '10',
      P2P_RESET_FAIL_MAX: '5',
      P2P_LUOBYA_ENABLED: '0',   // 旧套件走本地注册/登录（萝卜芽关停降级模式）
    }),
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  child.stdout.on('data', d => { stdoutBuf += d.toString(); });
  child.stderr.on('data', d => { stdoutBuf += d.toString(); });
  await waitListening();
});

// 测试期间共享的账号/设备状态
const state = { u1: 'user_a', u2: 'user_b', token1: null, token2: null, d1: null, d2: null, d3: null };

test('01 注册登录与建设备（回归兼容）', async () => {
  let r = await api('POST', '/api/register', { json: { username: state.u1, password: 'pass1234' } });
  assert.equal(r.status, 200);
  r = await api('POST', '/api/register', { json: { username: state.u2, password: 'pass1234' } });
  assert.equal(r.status, 200);
  r = await api('POST', '/api/login', { json: { username: state.u1, password: 'pass1234' } });
  assert.equal(r.status, 200);
  assert.ok(r.json.token);
  state.token1 = r.json.token;
  r = await api('POST', '/api/login', { json: { username: state.u2, password: 'pass1234' } });
  state.token2 = r.json.token;
  for (const k of ['d1', 'd2', 'd3']) {
    r = await api('POST', '/api/device', { token: state.token1 });
    assert.equal(r.status, 200, `创建设备 ${k}`);
    state[k] = r.json.device_id;
  }
});

test('02 设备重命名：成功/校验/越权/不存在/穿越', async () => {
  let r = await api('POST', `/api/device/${state.d1}/rename`, { token: state.token1, json: { name: ' 我的Mac ' } });
  assert.equal(r.status, 200);
  assert.equal(r.json.name, '我的Mac');
  r = await api('GET', '/api/device', { token: state.token1 });
  const d1 = r.json.devices.find(x => x.device_id === state.d1);
  assert.equal(d1.name, '我的Mac');
  assert.equal(d1.favorite, false);

  r = await api('POST', `/api/device/${state.d1}/rename`, { token: state.token1, json: { name: '' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_NAME');
  r = await api('POST', `/api/device/${state.d1}/rename`, { token: state.token1, json: { name: 'x'.repeat(33) } });
  assert.equal(r.status, 400);
  r = await api('POST', `/api/device/${state.d1}/rename`, { token: state.token1, json: { name: 123 } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_BODY');

  r = await api('POST', `/api/device/${state.d1}/rename`, { token: state.token2, json: { name: 'hack' } });
  assert.equal(r.status, 403);
  assert.equal(r.json.code, 'DEVICE_NOT_OWNED');
  r = await api('POST', `/api/device/999999999/rename`, { token: state.token1, json: { name: 'x' } });
  assert.equal(r.status, 404);
  r = await api('POST', `/api/device/..%2Fetc%2Fpasswd/rename`, { token: state.token1, json: { name: 'x' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_DEVICE_ID');
  r = await api('POST', `/api/device/${state.d1}/rename`, {});
  assert.equal(r.status, 401);
});

test('03 收藏：开/关/列表/校验', async () => {
  let r = await api('POST', `/api/device/${state.d1}/favorite`, { token: state.token1, json: { on: true } });
  assert.equal(r.status, 200);
  assert.equal(r.json.favorite, true);
  r = await api('GET', '/api/device/favorites', { token: state.token1 });
  assert.equal(r.status, 200);
  assert.deepEqual(r.json.devices.map(x => x.device_id), [state.d1]);
  r = await api('POST', `/api/device/${state.d1}/favorite`, { token: state.token1, json: { on: 'yes' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_BODY');
  r = await api('POST', `/api/device/${state.d1}/favorite`, { token: state.token1, json: { on: false } });
  assert.equal(r.json.favorite, false);
  r = await api('GET', '/api/device/favorites', { token: state.token1 });
  assert.equal(r.json.devices.length, 0);
});

test('04 连接历史：写入/校验/倒序/limit', async () => {
  let r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: state.d1, action: 'connect' } });
  assert.equal(r.status, 200);
  r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: state.d1, action: 'disconnect' } });
  assert.equal(r.status, 200);
  r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: state.d1, action: 'bad' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_ACTION');
  r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: 'abc', action: 'connect' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_DEVICE_ID');
  r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: state.d2, action: 'fail', ts: 'x' } });
  assert.equal(r.status, 400);

  r = await api('GET', '/api/device/history?limit=2', { token: state.token1 });
  assert.equal(r.status, 200);
  assert.equal(r.json.items.length, 2);
  assert.equal(r.json.items[0].action, 'disconnect'); // 最新在前（ts:'x' 那条已被拒绝）
  assert.equal(r.json.total, 2);
  assert.ok(r.json.items[0].ts >= r.json.items[1].ts);
  // ts 缺省应使用服务器当前时间
  r = await api('POST', '/api/device/history', { token: state.token1, json: { deviceId: state.d2, action: 'connect' } });
  assert.equal(r.status, 200);
  r = await api('GET', '/api/device/history?limit=1', { token: state.token1 });
  assert.equal(r.json.items[0].action, 'connect');
  assert.ok(Math.abs(r.json.items[0].ts - Date.now()) < 60000);
});

test('05 壁纸：上传/静态访问/校验/配额/越权', async () => {
  // 合成最小"JPEG"（服务端校验 SOI/EOI 魔数与尺寸标记，不完整解码）
  const jpeg = Buffer.concat([
    Buffer.from([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00]),
    Buffer.alloc(64, 0x11),
    Buffer.from([0xFF, 0xD9]),
  ]);
  let r = await api('POST', `/api/device/${state.d2}/wallpaper`, {
    token: state.token1, raw: jpeg, headers: { 'content-type': 'image/jpeg' },
  });
  assert.equal(r.status, 200, `上传壁纸 d2: ${JSON.stringify(r.json)}`);
  assert.equal(r.json.size, jpeg.length);

  r = await fetch(`${BASE}/wallpaper/${state.d2}`);
  assert.equal(r.status, 200);
  assert.equal(r.headers.get('content-type'), 'image/jpeg');
  assert.match(r.headers.get('cache-control') || '', /max-age=\d+/);
  const got = Buffer.from(await r.arrayBuffer());
  assert.deepEqual(got, jpeg);
  // 未登录也可公开读取（静态资源）
  r = await fetch(`${BASE}/wallpaper/${state.d2}`, { headers: {} });
  assert.equal(r.status, 200);

  r = await fetch(`${BASE}/wallpaper/000000000`);
  assert.equal(r.status, 404);
  r = await fetch(`${BASE}/wallpaper/..%2Fetc%2Fpasswd`);
  assert.equal(r.status, 400);
  r = await api('POST', `/api/device/${state.d1}/wallpaper`, { token: state.token1, raw: Buffer.from('hello'), headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'NOT_JPEG');
  r = await api('POST', `/api/device/${state.d1}/wallpaper`, { token: state.token1, raw: jpeg, headers: { 'content-type': 'text/plain' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'NOT_JPEG');
  const big = Buffer.concat([Buffer.from([0xFF, 0xD8, 0xFF, 0xE0]), Buffer.alloc(300 * 1024, 0x22), Buffer.from([0xFF, 0xD9])]);
  r = await api('POST', `/api/device/${state.d1}/wallpaper`, { token: state.token1, raw: big, headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 413);
  assert.equal(r.json.code, 'BODY_TOO_LARGE');
  r = await api('POST', `/api/device/${state.d2}/wallpaper`, { token: state.token2, raw: jpeg, headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 403);

  // 配额：P2P_WALLPAPER_PER_ACCOUNT=2，d2 已占 1 张；再传 d3 达到 2 张，d1 应被拒
  r = await api('POST', `/api/device/${state.d3}/wallpaper`, { token: state.token1, raw: jpeg, headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 200);
  r = await api('POST', `/api/device/${state.d1}/wallpaper`, { token: state.token1, raw: jpeg, headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 403);
  assert.equal(r.json.code, 'WALLPAPER_QUOTA');
  // 覆盖已有设备壁纸不受配额限制
  r = await api('POST', `/api/device/${state.d2}/wallpaper`, { token: state.token1, raw: jpeg, headers: { 'content-type': 'image/jpeg' } });
  assert.equal(r.status, 200);
});

test('06 通知：生成/列表/已读', async () => {
  let r = await api('GET', '/api/notifications', { token: state.token1 });
  assert.equal(r.status, 200);
  assert.ok(r.json.items.length >= 2, '壁纸上传应产生通知');
  const unread0 = r.json.unread;
  assert.ok(unread0 >= 2);
  const ids = r.json.items.filter(n => !n.read).slice(0, 2).map(n => n.id);
  r = await api('POST', '/api/notifications/read', { token: state.token1, json: { ids } });
  assert.equal(r.status, 200);
  assert.equal(r.json.updated, 2);
  r = await api('GET', '/api/notifications', { token: state.token1 });
  assert.equal(r.json.unread, unread0 - 2);
  r = await api('POST', '/api/notifications/read', { token: state.token1, json: { ids: 'x' } });
  assert.equal(r.status, 400);
  r = await api('GET', '/api/notifications', {});
  assert.equal(r.status, 401);
});

test('07 密码重置：申请/限速/确认/单次有效/旧 token 吊销', async () => {
  let r;
  const { r: first, token } = await requestReset(state.u1);
  r = first;
  assert.equal(r.status, 200);
  assert.equal(r.json.resetTokenSent, true);
  assert.ok(token, '服务端日志应输出重置令牌（开发投递通道）');
  assert.ok(token, '服务端日志应输出重置令牌（开发投递通道）');

  let rr = await api('POST', '/api/account/password-reset-request', { json: { account: 'no_such_user' } });
  assert.equal(rr.status, 200);
  assert.equal(rr.json.resetTokenSent, false);
  rr = await api('POST', '/api/account/password-reset-request', { json: { account: '../etc' } });
  assert.equal(rr.status, 400);

  // 每账号 3 次/窗口（测试环境压低），用 u2 验证第 4 次应 429（不影响 u1 令牌）
  await requestReset(state.u2);
  await requestReset(state.u2);
  rr = await requestReset(state.u2);
  assert.equal(rr.r.status, 200);
  rr = await api('POST', '/api/account/password-reset-request', { json: { account: state.u2 } });
  assert.equal(rr.status, 429);
  assert.equal(rr.json.code, 'RATE_LIMITED');

  // 错误令牌
  r = await api('POST', '/api/account/password-reset-confirm', { json: { account: state.u1, token: 'f'.repeat(64), newPassword: 'newpass99' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'RESET_TOKEN_INVALID');
  // 弱密码
  r = await api('POST', '/api/account/password-reset-confirm', { json: { account: state.u1, token: token, newPassword: '12345' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_PASSWORD');

  // 正确令牌：重置成功，旧登录 token 全部吊销
  r = await api('POST', '/api/account/password-reset-confirm', { json: { account: state.u1, token: token, newPassword: 'newpass99' } });
  assert.equal(r.status, 200, `确认重置: ${JSON.stringify(r.json)}`);
  r = await api('POST', '/api/verify', { token: state.token1 });
  assert.equal(r.status, 401, '旧登录 token 应被吊销');
  r = await api('POST', '/api/login', { json: { username: state.u1, password: 'newpass99' } });
  assert.equal(r.status, 200);
  state.token1 = r.json.token;

  // 令牌单次使用
  r = await api('POST', '/api/account/password-reset-confirm', { json: { account: state.u1, token: token, newPassword: 'another1' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'RESET_TOKEN_INVALID');
});

test('08 设备移除：删除设备/壁纸/票据', async () => {
  let r = await api('POST', `/api/device/${state.d3}/remove`, { token: state.token2 });
  assert.equal(r.status, 403);
  r = await api('POST', `/api/device/${state.d3}/remove`, { token: state.token1 });
  assert.equal(r.status, 200);
  r = await api('GET', '/api/device', { token: state.token1 });
  assert.ok(!r.json.devices.some(x => x.device_id === state.d3));
  r = await fetch(`${BASE}/wallpaper/${state.d3}`);
  assert.equal(r.status, 404, '移除设备后壁纸文件应删除');
  r = await api('POST', `/api/device/${state.d3}/remove`, { token: state.token1 });
  assert.equal(r.status, 404);
});

test('99 关闭测试服务器', () => {
  if (child) child.kill();
  try { fs.rmSync(TMP, { recursive: true, force: true }); } catch (e) {}
});
