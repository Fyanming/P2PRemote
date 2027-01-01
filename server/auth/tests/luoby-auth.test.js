// 运行：node --test server/auth/tests/luoby-auth.test.js
// 覆盖 2027-01-01 全面接入萝卜芽：手机号注册 / 密码登录代验与自动建号 / 验证码登录 / 本地降级同步。
// 萝卜芽接口用本地 mock 顶替（login + register 两个 URL 都指向 mock），不依赖外网。
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { spawn } = require('child_process');
const http = require('http');
const fs = require('fs');
const os = require('os');
const path = require('path');

const SERVER = path.join(__dirname, '..', 'auth-server.js');
const PORT = 29456 + Math.floor(Math.random() * 2000);
const LBY_PORT = 31456 + Math.floor(Math.random() * 2000);
const BASE = `http://127.0.0.1:${PORT}`;
const LBY_BASE = `http://127.0.0.1:${LBY_PORT}/<upstream-hidden>/`;
const LBY_REG = `http://127.0.0.1:${LBY_PORT}/<upstream-hidden>/`;
const TMP = fs.mkdtempSync(path.join(os.tmpdir(), 'p2p-lby-test-'));

// ---------- 萝卜芽 mock（login + register 双端点，共享存储） ----------
const mockCodes = new Map();   // contact -> code
const mockAccounts = new Map(); // username -> {password, phone, email}
let mockDown = false;

const lby = http.createServer((req, res) => {
  if (req.method === 'GET' && req.url.startsWith('/__codes')) {
    const contact = decodeURIComponent((req.url.split('contact=')[1] || '').split('&')[0]);
    res.writeHead(200, { 'Content-Type': 'application/json' });
    return res.end(JSON.stringify({ code: mockCodes.get(contact) || null }));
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
    const byContact = (contact) => {
      for (const [uname, a] of mockAccounts) {
        if (a.phone === contact || a.email === contact || uname === contact) return [uname, a];
      }
      return null;
    };
    if (body.action === 'sendCode') {
      const target = String(body.phone || body.account || '');
      if (target === '13900009999') return reply(1005, '短信服务未配置');
      const code = String(Math.floor(100000 + Math.random() * 900000));
      mockCodes.set(target, code);
      return reply(0, '验证码已发送，请及时查收', { channel: 'sms', expireIn: 300, resendAfter: 60 });
    }
    if (body.action === 'code') {
      const contact = String(body.account || '');
      const hit = byContact(contact);
      if (!hit) return reply(2003, '该手机号未注册，请先绑定手机号');
      const expect = mockCodes.get(contact);
      if (!expect || expect !== String(body.code)) return reply(1004, '验证码错误或已过期');
      mockCodes.delete(contact);
      const [uname, a] = hit;
      return reply(0, '登录成功', { token: 'mock-lp-token', user: { username: uname, phone: a.phone, email: a.email } });
    }
    if (body.action === 'password') {
      const hit = byContact(String(body.username || ''));
      if (!hit || hit[1].password !== String(body.password)) return reply(2001, '用户名或密码错误');
      const [uname, a] = hit;
      return reply(0, '登录成功', { token: 'mock-lp-token', user: { username: uname, phone: a.phone, email: a.email, emailBound: !!a.email } });
    }
    if (body.action === 'submit') {
      const phone = String(body.phone || '');
      const uname = String(body.username || '');
      const expect = mockCodes.get(phone);
      if (!expect || expect !== String(body.code)) return reply(1004, '验证码错误或已过期');
      mockCodes.delete(phone);
      if (mockAccounts.has(uname)) return reply(1002, '用户名已存在');
      for (const a of mockAccounts.values()) if (a.phone === phone) return reply(1002, '该手机号已注册');
      mockAccounts.set(uname, { password: String(body.password), phone, email: '' });
      return reply(0, '注册成功，请登录', { username: uname, phone, autoLogin: false });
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

async function readMockCode(contact) {
  const r = await fetch(LBY_BASE.replace('/<upstream-hidden>/', '/__codes') + '?contact=' + encodeURIComponent(contact));
  return (await r.json()).code;
}

test('00 启动萝卜芽 mock 与 AuthServer', async () => {
  await new Promise((resolve, reject) => { lby.once('error', reject); lby.listen(LBY_PORT, () => resolve()); });
  child = spawn(process.execPath, [SERVER], {
    env: Object.assign({}, process.env, {
      P2P_AUTH_PORT: String(PORT),
      P2P_AUTH_DATA: path.join(TMP, 'data.json'),
      P2P_LUOBYA_LOGIN_URL: LBY_BASE,
      P2P_LUOBYA_REGISTER_URL: LBY_REG,
      P2P_LUOBYA_TIMEOUT_MS: '3000',
    }),
    stdio: ['ignore', 'ignore', 'pipe'],
  });
  child.stderr.on('data', d => process.stderr.write('[auth] ' + d));
  await waitListening(BASE + '/api/verify', 401);
});

test('01 注册发码：格式校验 / 萝芽限流透传', async () => {
  let r = await api('POST', '/api/register/send-code', { json: { phone: '12345' } });
  assert.equal(r.status, 400);
  r = await api('POST', '/api/register/send-code', { json: { phone: '13900009999' } });
  assert.equal(r.status, 502);
  assert.equal(r.json.code, 'LBY_SEND_FAILED');
  r = await api('POST', '/api/register/send-code', { json: { phone: '13900001111' } });
  assert.equal(r.status, 200);
  assert.ok(r.json.expireIn >= 300);
});

test('02 注册：错码 400 / 成功后本地建号带 phone / 重复手机号 409', async () => {
  let r = await api('POST', '/api/register/send-code', { json: { phone: '13900001111' } });
  let code = await readMockCode('13900001111');
  r = await api('POST', '/api/register', { json: { username: 'lby_user', password: 'pass1234', phone: '13900001111', code: '000000' } });
  assert.equal(r.status, 400);
  assert.equal(r.json.code, 'LBY_CODE_INVALID');
  r = await api('POST', '/api/register/send-code', { json: { phone: '13900001111' } });
  code = await readMockCode('13900001111');
  r = await api('POST', '/api/register', { json: { username: 'lby_user', password: 'pass1234', phone: '13900001111', code } });
  assert.equal(r.status, 200);
  assert.equal(r.json.phone, '13900001111');
  // mock 侧账号已建，模拟另一账号用同一手机号注册 → 萝芽 1002 → 409
  await api('POST', '/api/register/send-code', { json: { phone: '13900002222' } });
  const c2 = await readMockCode('13900002222');
  r = await api('POST', '/api/register', { json: { username: 'lby_user2', password: 'pass1234', phone: '13900002222', code: c2 } });
  assert.equal(r.status, 200);
  await api('POST', '/api/register/send-code', { json: { phone: '13900001111' } });
  const c3 = await readMockCode('13900001111');
  r = await api('POST', '/api/register', { json: { username: 'lby_user3', password: 'pass1234', phone: '13900001111', code: c3 } });
  assert.equal(r.status, 409);
});

test('03 密码登录：本地快路径 / 错密码经萝卜芽 401', async () => {
  let r = await api('POST', '/api/login', { json: { username: 'lby_user', password: 'pass1234' } });
  assert.equal(r.status, 200);
  assert.ok(r.json.token);
  r = await api('POST', '/api/login', { json: { username: 'lby_user', password: 'wrong-pass' } });
  assert.equal(r.status, 401);
});

test('04 萝芽账号直接登录 P2PRemote（自动建号）', async () => {
  // 在 mock 里直接造一个"萝卜芽侧已有"的账号（不经 P2PRemote 注册）
  mockAccounts.set('luoby_native', { password: 'native99!', phone: '13900003333', email: '' });
  const r = await api('POST', '/api/login', { json: { username: 'luoby_native', password: 'native99!' } });
  assert.equal(r.status, 200, '萝卜芽账号密码登录 → 自动建号并登录');
  assert.ok(r.json.token);
  // 数据库确认本地账号已建
  const data = JSON.parse(fs.readFileSync(path.join(TMP, 'data.json'), 'utf8'));
  assert.ok(data.users['luoby_native'], '本地已自动建号');
  assert.equal(data.users['luoby_native'].phone, '13900003333');
  // 再次登录走本地快路径
  const r2 = await api('POST', '/api/login', { json: { username: 'luoby_native', password: 'native99!' } });
  assert.equal(r2.status, 200);
});

test('05 密码修改同步：萝卜芽改密后新密码可登录且本地哈希同步', async () => {
  mockAccounts.get('lby_user').password = 'newpass99!';
  let r = await api('POST', '/api/login', { json: { username: 'lby_user', password: 'newpass99!' } });
  assert.equal(r.status, 200, '新密码经萝卜芽验证 → 本地哈希同步 → 登录成功');
  r = await api('POST', '/api/login', { json: { username: 'lby_user', password: 'pass1234' } });
  assert.equal(r.status, 401, '旧密码已失效（萝卜芽 2001）');
});

test('06 验证码登录：手机号+验证码 → 映射已有账号', async () => {
  let r = await api('POST', '/api/register/send-code', { json: { phone: '13900001111' } });
  assert.equal(r.status, 200);
  const code = await readMockCode('13900001111');
  r = await api('POST', '/api/login-code', { json: { account: '13900001111', code } });
  assert.equal(r.status, 200);
  assert.equal(r.json.user.username, 'lby_user', '映射到已有 P2PRemote 账号');
  assert.ok(r.json.token);
});

test('07 验证码登录：新手机号自动建号 / 错码 401 / 未注册 401', async () => {
  mockAccounts.set('fresh_user', { password: 'whatever1!', phone: '13900004444', email: '' });
  let r = await api('POST', '/api/register/send-code', { json: { phone: '13900004444' } });
  const code = await readMockCode('13900004444');
  r = await api('POST', '/api/login-code', { json: { account: '13900004444', code } });
  assert.equal(r.status, 200);
  assert.equal(r.json.user.username, 'fresh_user');
  r = await api('POST', '/api/login-code', { json: { account: '13900001111', code: '000000' } });
  assert.equal(r.status, 401);
  assert.equal(r.json.code, 'LBY_CODE_INVALID');
  r = await api('POST', '/api/login-code', { json: { account: '13999990000', code: '123456' } });
  assert.equal(r.status, 401);
  assert.equal(r.json.code, 'LBY_CONTACT_NOT_BOUND', '萝卜芽无此手机号 → 2003 映射');
});

test('08 手机号绑定/找回：send-code(bind) / bind-confirm / 手机号找回密码全链路', async () => {
  // 登录拿 token
  let r = await api('POST', '/api/login', { json: { username: 'lby_user2', password: 'pass1234' } });
  assert.equal(r.status, 200);
  const token = r.json.token;
  // 给 lby_user2 绑定一个"萝卜芽已有"但未被任何 P2PRemote 账号占用的手机号
  mockAccounts.set('bindonly_user', { password: 'bindonly1!', phone: '13900005555', email: '' });
  r = await api('POST', '/api/account/contact/send-code', { token, json: { contact: '13900005555', purpose: 'bind' } });
  assert.equal(r.status, 200, 'contact 通用发码端点（手机号）');
  const code = await readMockCode('13900005555');
  r = await api('POST', '/api/account/contact/bind-confirm', { token, json: { contact: '13900005555', code } });
  assert.equal(r.status, 200, '绑定手机号成功');
  // 手机号找回密码
  r = await api('POST', '/api/account/password-reset-request', { json: { account: '13900005555' } });
  assert.equal(r.status, 200);
  assert.equal(r.json.viaEmail, true, '防枚举统一响应');
  const resetCode = await readMockCode('13900005555');
  r = await api('POST', '/api/account/password-reset-verify-code', { json: { contact: '13900005555', code: resetCode } });
  assert.equal(r.status, 200);
  assert.equal(r.json.account, 'lby_user2');
  r = await api('POST', '/api/account/password-reset-confirm', { json: { account: '13900005555', token: r.json.resetToken, newPassword: 'phone99pass' } });
  assert.equal(r.status, 200);
  r = await api('POST', '/api/login', { json: { username: 'lby_user2', password: 'phone99pass' } });
  assert.equal(r.status, 200);
});

test('99 关闭服务器', async () => {
  child && child.kill();
  lby.close();
  fs.rmSync(TMP, { recursive: true, force: true });
  assert.ok(true);
});
