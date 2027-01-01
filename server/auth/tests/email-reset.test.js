// 运行：node --test server/auth/tests/email-reset.test.js
// 覆盖 2027-01-01 邮箱验证码（萝卜芽代发代验）：绑定邮箱 / 邮箱找回密码全链路。
// 萝卜芽接口用本地 mock 顶替（P2P_LUOBYA_LOGIN_URL 指向 mock），不依赖外网。
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('child_process');
const http = require('http');
const fs = require('fs');
const os = require('os');
const path = require('path');

const SERVER = path.join(__dirname, '..', 'auth-server.js');
const PORT = 25456 + Math.floor(Math.random() * 2000);
const LBY_PORT = 27456 + Math.floor(Math.random() * 2000);
const BASE = `http://127.0.0.1:${PORT}`;
const LBY_BASE = `http://127.0.0.1:${LBY_PORT}/<upstream-hidden>/`;
const TMP = fs.mkdtempSync(path.join(os.tmpdir(), 'p2p-email-test-'));

// ---------- 萝卜芽 mock ----------
// 行为对齐上游文档：统一响应 {code,success,message,data}；验证码一次性、错误 1004、未绑定 2003。
const mockCodes = new Map(); // email -> code
let mockDown = false; // 模拟萝卜芽不可达

const lby = http.createServer((req, res) => {
  if (req.method === 'GET' && req.url.startsWith('/__codes')) {
    const email = decodeURIComponent((req.url.split('email=')[1] || '').split('&')[0]);
    res.writeHead(200, { 'Content-Type': 'application/json' });
    return res.end(JSON.stringify({ code: mockCodes.get(email) || null }));
  }
  const chunks = [];
  req.on('data', c => chunks.push(c));
  req.on('end', () => {
    let body = {};
    try { body = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}'); } catch (e) {}
    const reply = (code, message, data) => {
      res.writeHead(200, { 'Content-Type': 'application/json;charset=UTF-8' });
      res.end(JSON.stringify({ code, success: code === 0, message, data: data || {}, timestamp: Date.now() }));
    };
    if (mockDown) { res.destroy(); return; }
    const email = String(body.account || '').toLowerCase();
    if (body.action === 'sendCode') {
      const target = String(body.phone || email || '');
      if (target.endsWith('@fail.test')) return reply(1005, '邮件服务未配置');
      if (target === '13900009999') return reply(1005, '短信服务未配置');
      const code = String(Math.floor(100000 + Math.random() * 900000));
      mockCodes.set(target, code);
      return reply(0, '验证码已发送至邮箱', { channel: 'email', expireIn: 600, resendAfter: 60 });
    }
    if (body.action === 'code') {
      if (email.endsWith('@nolby.test')) return reply(2003, '该邮箱未绑定任何账号，请先绑定邮箱');
      const expect = mockCodes.get(email);
      if (!expect || expect !== String(body.code)) return reply(1004, '验证码错误或已过期');
      mockCodes.delete(email); // 一次性
      return reply(0, '登录成功', { token: 'mock-token', user: { username: 'mockuser', phone: '13900001111', email } });
    }
    if (body.action === 'submit') {
      const phone = String(body.phone || '');
      const expect = mockCodes.get(phone);
      if (!expect || expect !== String(body.code)) return reply(1004, '验证码错误或已过期');
      mockCodes.delete(phone);
      return reply(0, '注册成功，请登录', { username: body.username, phone });
    }
    reply(1000, '请使用 POST 请求');
  });
});

let child = null;
function waitListening(url, expectStatus) {
  return new Promise((resolve, reject) => {
    const t0 = Date.now();
    const poll = async () => {
      try {
        const r = await fetch(url, { method: 'POST' });
        if (r.status === expectStatus) return resolve();
      } catch (e) {}
      if (Date.now() - t0 > 8000) return reject(new Error('服务器启动超时'));
      setTimeout(poll, 100);
    };
    poll();
  });
}

async function api(method, p, opts = {}) {
  const headers = Object.assign({}, opts.headers);
  if (opts.token) headers['authorization'] = 'Bearer ' + opts.token;
  let body;
  if (opts.json !== undefined) {
    headers['content-type'] = 'application/json';
    body = JSON.stringify(opts.json);
  }
  const res = await fetch(BASE + p, { method, headers, body });
  let json = null;
  try { json = JSON.parse(await res.text()); } catch (e) {}
  return { status: res.status, json };
}

test('00 启动萝卜芽 mock 与 AuthServer', async () => {
  await new Promise((resolve, reject) => { lby.once('error', reject); lby.listen(LBY_PORT, () => resolve()); });
  child = spawn(process.execPath, [SERVER], {
    env: Object.assign({}, process.env, {
      P2P_AUTH_PORT: String(PORT),
      P2P_AUTH_DATA: path.join(TMP, 'data.json'),
      P2P_LUOBYA_LOGIN_URL: LBY_BASE,
      P2P_LUOBYA_REGISTER_URL: `http://127.0.0.1:${LBY_PORT}/<upstream-hidden>/`,
      P2P_LUOBYA_TIMEOUT_MS: '3000',
    }),
    stdio: ['ignore', 'ignore', 'pipe'],
  });
  child.stderr.on('data', d => process.stderr.write('[auth] ' + d));
  await waitListening(BASE + '/api/verify', 401);
});

const state = { u1: 'email_user', u2: 'other_user', token1: null, token2: null, code1: '' };

async function readMockCode(email) {
  // mock 不回传验证码；通过登录 action 触发失败次数无法取码——改为让 mock 把码放进 data？
  // 简化：mock 发码后把验证码记录到 /__codes 调试端点。
  const r = await fetch(LBY_BASE.replace('/<upstream-hidden>/', '/__codes') + '?email=' + encodeURIComponent(email));
  return (await r.json()).code;
}

async function registerWithPhone(username, phone, password) {
  let r = await api('POST', '/api/register/send-code', { json: { phone } });
  assert.equal(r.status, 200, `发码 ${phone}`);
  const code = await readMockCode(phone);
  r = await api('POST', '/api/register', { json: { username, password, phone, code } });
  assert.equal(r.status, 200, `注册 ${username}`);
  return r;
}

test('01 注册两个账号（手机号+短信验证码）', async () => {
  await registerWithPhone(state.u1, '13900001111', 'pass1234');
  await registerWithPhone(state.u2, '13900002222', 'pass1234');
  let r = await api('POST', '/api/login', { json: { username: state.u1, password: 'pass1234' } });
  state.token1 = r.json.token;
  r = await api('POST', '/api/login', { json: { username: state.u2, password: 'pass1234' } });
  state.token2 = r.json.token;
  assert.ok(state.token1 && state.token2);
});

test('02 发码：bind 未登录 401 / 邮箱格式 400 / 成功', async () => {
  let r = await api('POST', '/api/account/email/send-code', { json: { email: 'a@test.com', purpose: 'bind' } });
  assert.equal(r.status, 401);
  r = await api('POST', '/api/account/email/send-code', { token: state.token1, json: { email: 'bad-email', purpose: 'bind' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'INVALID_CONTACT');
  r = await api('POST', '/api/account/email/send-code', { token: state.token1, json: { email: 'A@Test.Com', purpose: 'bind' } });
  assert.equal(r.status, 200);
  assert.ok(r.json.expireIn >= 300);
});

test('03 绑定：错码 / 萝卜芽未绑定邮箱 / 成功写入', async () => {
  let r = await api('POST', '/api/account/email/bind-confirm', { token: state.token1, json: { email: 'a@test.com', code: '000000' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'LBY_CODE_INVALID');
  r = await api('POST', '/api/account/email/bind-confirm', { token: state.token1, json: { email: 'x@nolby.test', code: '123456' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'LBY_CONTACT_NOT_BOUND');
  // 重新发码拿真码再绑定
  r = await api('POST', '/api/account/email/send-code', { token: state.token1, json: { email: 'a@test.com', purpose: 'bind' } });
  assert.equal(r.status, 200);
  const code = await readMockCode('a@test.com');
  r = await api('POST', '/api/account/email/bind-confirm', { token: state.token1, json: { email: 'a@test.com', code } });
  assert.equal(r.status, 200, '绑定成功');
  assert.equal(r.json.contact, 'a@test.com');
});

test('04 邮箱占用：另一账号绑定同邮箱 409', async () => {
  let r = await api('POST', '/api/account/email/send-code', { token: state.token2, json: { email: 'a@test.com', purpose: 'bind' } });
  assert.equal(r.status, 200);
  const code = await readMockCode('a@test.com');
  r = await api('POST', '/api/account/email/bind-confirm', { token: state.token2, json: { email: 'a@test.com', code } });
  assert.equal(r.status, 409);
  assert.equal(r.json.code, 'CONTACT_TAKEN');
});

test('05 邮箱找回：发码（含未绑定 P2PRemote 的邮箱也统一成功）/ 萝芽失败透传', async () => {
  let r = await api('POST', '/api/account/password-reset-request', { json: { account: 'someone@fail.test' } });
  assert.equal(r.status, 502);
  assert.equal(r.json.code, 'LBY_SEND_FAILED');
  r = await api('POST', '/api/account/password-reset-request', { json: { account: 'ghost@nowhere.test' } });
  assert.equal(r.status, 200);
  assert.equal(r.json.viaEmail, true, '防枚举：未绑定 P2PRemote 的邮箱也返回已发送');
});

test('06 验码换令牌：错码 / 未绑定 P2PRemote / 成功返回账号+令牌', async () => {
  let r = await api('POST', '/api/account/password-reset-verify-code', { json: { email: 'a@test.com', code: '999999' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'LBY_CODE_INVALID');
  r = await api('POST', '/api/account/password-reset-verify-code', { json: { email: 'ghost@nowhere.test', code: '123456' } });
  // ghost 没在 mock 里发过码 → 1004（mock 无记录）；先发码再验
  assert.equal(r.status, 400);
  await api('POST', '/api/account/password-reset-request', { json: { account: 'ghost@nowhere.test' } });
  const ghostCode = await readMockCode('ghost@nowhere.test');
  r = await api('POST', '/api/account/password-reset-verify-code', { json: { email: 'ghost@nowhere.test', code: ghostCode } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'CONTACT_NOT_BOUND_P2P', '萝卜芽真实邮箱但未绑定 P2PRemote 账号');
  // 正确链路
  r = await api('POST', '/api/account/password-reset-request', { json: { account: 'a@test.com' } });
  assert.equal(r.status, 200);
  const code = await readMockCode('a@test.com');
  r = await api('POST', '/api/account/password-reset-verify-code', { json: { email: 'a@test.com', code } });
  assert.equal(r.status, 200);
  assert.equal(r.json.account, state.u1);
  assert.ok(/^[0-9a-f]{64}$/.test(r.json.resetToken), '返回 64 位十六进制重置令牌');
  state.code1 = r.json.resetToken;
});

test('07 用令牌重置密码（confirm 支持 email 入参）→ 新密码可登录', async () => {
  let r = await api('POST', '/api/account/password-reset-confirm', { json: { account: 'a@test.com', token: state.code1, newPassword: 'newpass99' } });
  assert.equal(r.status, 200);
  assert.equal(r.json.ok, true);
  r = await api('POST', '/api/login', { json: { username: state.u1, password: 'newpass99' } });
  assert.equal(r.status, 200);
  assert.ok(r.json.token);
});

test('08 令牌单次有效：同一令牌二次使用失败', async () => {
  const r = await api('POST', '/api/account/password-reset-confirm', { json: { account: state.u1, token: state.code1, newPassword: 'again12345' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'RESET_TOKEN_INVALID');
});

test('09 重置后 email 字段保留（不被重建 users 记录抹掉）', async () => {
  const data = JSON.parse(fs.readFileSync(path.join(TMP, 'data.json'), 'utf8'));
  assert.equal(data.users[state.u1].email, 'a@test.com');
});

test('10 萝卜芽不可达：验码返回 LBY_UNAVAILABLE', async () => {
  mockDown = true;
  await api('POST', '/api/account/password-reset-request', { json: { account: 'a@test.com' } });
  // 发码也走外呼，会失败——此处只断言验码路径
  const r = await api('POST', '/api/account/password-reset-verify-code', { json: { email: 'a@test.com', code: '123456' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'LBY_UNAVAILABLE');
  mockDown = false;
});

test('99 关闭服务器', async () => {
  child && child.kill();
  lby.close();
  fs.rmSync(TMP, { recursive: true, force: true });
  assert.ok(true);
});
