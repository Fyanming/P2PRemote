import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const ROOT = 'C:/tmp/p2prm-final-win';
const CLI = path.join(ROOT, 'agentcli', 'P2PRemote.AgentCli.exe');
const acc = JSON.parse(fs.readFileSync('C:/tmp/final-account.json', 'utf8'));
const HOST_ID = acc.host.id;
const OUT_ID = '999999999';
const PORT = 47841;
const dir = `C:/tmp/p2prm-final-e2e-${Math.floor(Math.random() * 1e9)}`;
fs.mkdirSync(dir, { recursive: true });

let pass = 0, fail = 0;
function check(name, ok, detail = '') {
  if (ok) pass++; else fail++;
  console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name} :: ${detail}`);
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, timeoutMs = 20000, interval = 100) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
    const v = await fn();
    if (v) return v;
    await sleep(interval);
  }
  throw new Error('waitFor timeout');
}
const count = (s, re) => (s.match(re) || []).length;

let hostLog = '', ctrlLog = '', hostErr = '', ctrlErr = '';
let step1 = 0, step2 = 0, normal = 0, approvals = 0;

const host = spawn(CLI, ['host', '--device', acc.host.id, '--secret', acc.host.secret,
  '--identity', path.join(dir, 'host.key'), '--audit-dir', path.join(dir, 'host-audit'),
  '--confirm-timeout-sec', '60'], { cwd: dir, windowsHide: true });
const ctrl = spawn(CLI, ['controller', '--device', acc.controller.id, '--secret', acc.controller.secret,
  '--allowed', HOST_ID, '--user', acc.username, '--password', acc.password,
  '--identity', path.join(dir, 'ctrl.key'), '--token-file', path.join(dir, 'api-token.dat'),
  '--audit-dir', path.join(dir, 'ctrl-audit'), '--port', String(PORT)], { cwd: dir, windowsHide: true });

host.stdout.on('data', d => {
  hostLog += d.toString();
  const c1 = count(hostLog, /步骤 ①\/②/g);
  while (step1 < c1) { step1++; host.stdin.write('y\n'); }
  const c2 = count(hostLog, /步骤 ②\/②/g);
  while (step2 < c2) { step2++; host.stdin.write('CONFIRM\n'); }
  const cn = count(hostLog, /允许执行？输入 y 确认/g);
  while (normal < cn) { normal++; host.stdin.write('y\n'); }
});
host.stderr.on('data', d => hostErr += d.toString());
ctrl.stdout.on('data', d => {
  ctrlLog += d.toString();
  const ca = count(ctrlLog, /允许该 Harness 接入/g);
  while (approvals < ca) { approvals++; ctrl.stdin.write('y\n'); }
});
ctrl.stderr.on('data', d => ctrlErr += d.toString());

let ws = null;
try {
  await waitFor(() => /\[host-agent\][^\n]*punch=/.test(hostLog), 40000);
  check('host-ready', true, 'punch registered');
  const m = await waitFor(() => ctrlLog.match(/AGENT_API_READY url=(http:\/\/127\.0\.0\.1:\d+) token=([0-9a-f]{64})/), 45000);
  const base = m[1], token = m[2];
  check('controller-ready', true, `url=${base} tokenLen=${token.length}`);

  async function api(method, p, body, tok = token) {
    const headers = {};
    if (tok) headers['Authorization'] = `Bearer ${tok}`;
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    const res = await fetch(base + p, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await res.text();
    let json = null; try { json = JSON.parse(text); } catch { }
    return { status: res.status, json, text };
  }

  // 1) 未审批 Harness 首次请求 → 403 HARNESS_APPROVAL_REQUIRED，审批后重试成功
  let r = await api('GET', '/v1/health');
  check('approval-required-first-403', r.status === 403 && r.json?.code === 'HARNESS_APPROVAL_REQUIRED', `http=${r.status} code=${r.json?.code}`);
  await waitFor(() => approvals >= 1, 8000);
  await waitFor(async () => (await api('GET', '/v1/health')).status === 200, 10000);
  r = await api('GET', '/v1/health');
  check('approval-approved-retry-200', r.status === 200 && r.json?.ok === true, `http=${r.status} approvals=${approvals}`);

  // 2) P0-01：Harness 对设置只读、范围过滤
  r = await api('GET', '/v1/settings');
  const settingsDevices = r.json?.settings?.allowedDeviceIds ?? r.json?.allowedDeviceIds ?? [];
  check('p0-01-settings-scoped-read', r.status === 200 && settingsDevices.length === 1 && settingsDevices[0] === HOST_ID, `http=${r.status} devices=${JSON.stringify(settingsDevices)}`);
  r = await api('PATCH', '/v1/settings', { allowedDeviceIds: [HOST_ID, OUT_ID], maxOutputBytes: 123456 });
  check('p0-01-settings-patch-403-readonly', r.status === 403 && r.json?.code === 'HARNESS_SETTINGS_READONLY', `http=${r.status} code=${r.json?.code}`);
  r = await api('GET', '/v1/settings');
  const settingsDevices2 = r.json?.settings?.allowedDeviceIds ?? r.json?.allowedDeviceIds ?? [];
  check('p0-01-settings-unchanged-after-patch', settingsDevices2.length === 1 && settingsDevices2[0] === HOST_ID, `devices=${JSON.stringify(settingsDevices2)}`);
  r = await api('GET', '/v1/devices');
  const devIds = (r.json?.devices ?? []).map(d => d.deviceId ?? d.DeviceId);
  check('p0-01-devices-filtered', r.status === 200 && devIds.length === 1 && devIds[0] === HOST_ID, `http=${r.status} devices=${JSON.stringify(devIds)}`);
  r = await api('GET', `/v1/audit?deviceId=${OUT_ID}&limit=50`);
  check('p0-01-audit-out-of-scope-403', r.status === 403, `http=${r.status} code=${r.json?.code}`);
  r = await api('GET', '/v1/audit?limit=50');
  check('p0-01-audit-scoped-ok', r.status === 200, `http=${r.status}`);
  r = await api('GET', `/v1/sessions/ses_doesnotexist`);
  check('p0-01-unknown-session-404', r.status === 404, `http=${r.status} code=${r.json?.code}`);

  // 3) 建立真实会话（Punch 直连 + PPE1）
  r = await api('POST', '/v1/sessions', { deviceId: HOST_ID, waitMs: 25000 });
  check('real-session-open', (r.status === 201 || r.status === 200) && r.json?.state === 'connected', `http=${r.status} state=${r.json?.state} code=${r.json?.code}`);
  const sid = r.json?.sessionId;

  // 4) WS：越权订阅被拒；合法会话订阅并收到事件
  const ws1 = new WebSocket(`ws://127.0.0.1:${PORT}/v1/events`);
  let ws1Msgs = [];
  await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error('ws1 timeout')), 8000);
    ws1.onopen = () => ws1.send(JSON.stringify({ type: 'auth', token }));
    ws1.onmessage = ev => {
      const s = ev.data.toString();
      ws1Msgs.push(s);
      if (s.includes('"auth_ok"')) { clearTimeout(t); resolve(); }
      if (s.includes('"error"')) { clearTimeout(t); resolve(); }
    };
    ws1.onerror = () => { clearTimeout(t); resolve(); };
  });
  const ws1Authed = ws1Msgs.some(x => x.includes('auth_ok'));
  check('ws-harness-auth-ok', ws1Authed, `msgs=${ws1Msgs.length}`);
  ws1.send(JSON.stringify({ type: 'subscribe', sessionId: 'ses_000000000000' }));
  await sleep(500);
  const ws1Denied = ws1Msgs.some(x => x.includes('DEVICE_NOT_ALLOWED'));
  check('p0-01-ws-out-of-scope-subscribe-denied', ws1Denied, `msgs=${ws1Msgs.slice(-2).join(' | ')}`);
  try { ws1.close(); } catch { }

  const ws2 = new WebSocket(`ws://127.0.0.1:${PORT}/v1/events`);
  let ws2Msgs = [];
  await new Promise((resolve, reject) => {
    const t = setTimeout(() => reject(new Error('ws2 timeout')), 8000);
    ws2.onopen = () => ws2.send(JSON.stringify({ type: 'auth', token }));
    ws2.onmessage = ev => {
      const s = ev.data.toString();
      ws2Msgs.push(s);
      if (s.includes('"auth_ok"')) { clearTimeout(t); resolve(); }
    };
    ws2.onerror = () => { clearTimeout(t); resolve(); };
  });
  ws2.send(JSON.stringify({ type: 'subscribe', sessionId: sid }));
  await sleep(200);

  // 5) 普通命令（单步 y）与危险命令（两步 y + CONFIRM）
  let r1 = await api('POST', `/v1/sessions/${sid}/exec`, { command: "Write-Output 'normal-ok'", shell: 'powershell', timeoutMs: 10000 });
  const jobN = r1.json?.jobId;
  let jobNInfo = await waitFor(async () => {
    const g = await api('GET', `/v1/jobs/${jobN}`);
    const st = g.json?.job?.state;
    return ['exited', 'denied', 'failed', 'cancelled', 'timeout'].includes(st) ? g.json.job : null;
  }, 20000);
  let outN = await api('GET', `/v1/jobs/${jobN}/output?afterSeq=0`);
  let outNText = (outN.json?.chunks || []).map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
  check('normal-command-single-y', jobNInfo.state === 'exited' && jobNInfo.exitCode === 0 && outNText.includes('normal-ok'), `state=${jobNInfo.state} exit=${jobNInfo.exitCode} out=${JSON.stringify(outNText)}`);

  let r2 = await api('POST', `/v1/sessions/${sid}/exec`, { command: "Write-Output ('full-'+'chain-ok') token=hostchainsecret", shell: 'powershell', timeoutMs: 10000 });
  const jobD = r2.json?.jobId;
  let jobDInfo = await waitFor(async () => {
    const g = await api('GET', `/v1/jobs/${jobD}`);
    const st = g.json?.job?.state;
    return ['exited', 'denied', 'failed', 'cancelled', 'timeout'].includes(st) ? g.json.job : null;
  }, 20000);
  let outD = await api('GET', `/v1/jobs/${jobD}/output?afterSeq=0`);
  let outDText = (outD.json?.chunks || []).map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
  check('dangerous-two-step-y-confirm', jobDInfo.state === 'exited' && jobDInfo.exitCode === 0 && outDText.includes('full-chain-ok') && step1 >= 1 && step2 >= 1, `state=${jobDInfo.state} exit=${jobDInfo.exitCode} out=${JSON.stringify(outDText)} step1=${step1} step2=${step2}`);
  check('host-log-two-step', hostLog.includes('步骤 ①/②') && hostLog.includes('步骤 ②/②') && hostLog.includes('CONFIRM'), `logLen=${hostLog.length}`);

  // WS 事件（允许设备）应收到 job 事件
  await sleep(300);
  const ws2GotJob = ws2Msgs.some(x => x.includes(jobN) || x.includes(jobD));
  check('p0-01-ws-allowed-device-events', ws2GotJob, `ws2Msgs=${ws2Msgs.length}`);
  try { ws2.close(); } catch { }

  // 6) 审计归属（P1-11）与日志
  let au = await api('GET', `/v1/audit?jobId=${encodeURIComponent(jobN)}&limit=100`);
  const auText = JSON.stringify(au.json?.items ?? []);
  check('p1-11-audit-harness-attribution', auText.includes('harnessFingerprint') && auText.includes('harnessGrantId'), `len=${auText.length}`);
  check('log-ppe1-direct', hostLog.includes('PPE1') && hostLog.includes('sameOwner=True') && hostLog.includes('e2e=True') && hostLog.includes('path=direct'), 'host log markers');
  check('ctrl-approval-audit', /harness_approval_required/.test(fs.readdirSync(path.join(dir, 'ctrl-audit')).filter(f => f.endsWith('.jsonl')).map(f => fs.readFileSync(path.join(dir, 'ctrl-audit', f), 'utf8')).join('\n')), 'approval audit present');

  // 7) 关闭会话
  await api('DELETE', `/v1/sessions/${sid}`);

  // 8) 审计链 verify + 篡改检测
  function verifyAudit(auditDir, type) {
    try {
      const out = execFileSync(CLI, ['verify-audit', '--dir', auditDir, '--type', type], { encoding: 'utf8', timeout: 30000 });
      return { code: 0, out };
    } catch (e) {
      return { code: e.status ?? -1, out: (e.stdout || '') + (e.stderr || '') };
    }
  }
  const hostAuditDir = path.join(dir, 'host-audit');
  const ctrlAuditDir = path.join(dir, 'ctrl-audit');
  let vHost = verifyAudit(hostAuditDir, 'host');
  let vCtrl = verifyAudit(ctrlAuditDir, 'controller');
  check('audit-chain-host-baseline-pass', vHost.code === 0 && vHost.out.includes('AUDIT_VERIFY PASS'), `code=${vHost.code} out=${vHost.out.trim().split('\n').slice(-2).join(' | ')}`);
  check('audit-chain-controller-baseline-pass', vCtrl.code === 0 && vCtrl.out.includes('AUDIT_VERIFY PASS'), `code=${vCtrl.code} out=${vCtrl.out.trim().split('\n').slice(-2).join(' | ')}`);

  function copyDir(src, dst) { fs.cpSync(src, dst, { recursive: true }); }
  function hostAuditFiles(d) { return fs.readdirSync(d).filter(f => f.startsWith('agent-host-') && f.endsWith('.jsonl') && !f.includes('-export-')); }
  const t1 = path.join(dir, 'tamper-content'); copyDir(hostAuditDir, t1);
  {
    const f = path.join(t1, hostAuditFiles(t1)[0]);
    let s = fs.readFileSync(f, 'utf8');
    s = s.replace('"session_open"', '"session_openX"');
    fs.writeFileSync(f, s);
  }
  let v1 = verifyAudit(t1, 'host');
  check('p0-04-tamper-content-fails', v1.code !== 0 && v1.out.includes('AUDIT_VERIFY FAIL'), `code=${v1.code} out=${v1.out.trim().split('\n').slice(-2).join(' | ')}`);

  const t2 = path.join(dir, 'tamper-truncate'); copyDir(hostAuditDir, t2);
  {
    const f = path.join(t2, hostAuditFiles(t2)[0]);
    const lines = fs.readFileSync(f, 'utf8').trimEnd().split('\n');
    lines.pop();
    fs.writeFileSync(f, lines.join('\n') + '\n');
  }
  let v2 = verifyAudit(t2, 'host');
  check('p0-04-truncate-tail-fails', v2.code !== 0 && v2.out.includes('AUDIT_VERIFY FAIL'), `code=${v2.code} out=${v2.out.trim().split('\n').slice(-2).join(' | ')}`);

  const t3 = path.join(dir, 'tamper-delete-all'); copyDir(hostAuditDir, t3);
  for (const f of hostAuditFiles(t3)) fs.unlinkSync(path.join(t3, f));
  let v3 = verifyAudit(t3, 'host');
  check('p0-04-delete-all-fails', v3.code !== 0 && v3.out.includes('AUDIT_VERIFY FAIL') && v3.out.includes('NO_ENTRIES_BUT_CHECKPOINT'), `code=${v3.code} out=${v3.out.trim().split('\n').slice(-2).join(' | ')}`);

  const t4 = path.join(dir, 'tamper-delete-checkpoint'); copyDir(hostAuditDir, t4);
  {
    const f = path.join(t4, hostAuditFiles(t4)[0]);
    const lines = fs.readFileSync(f, 'utf8').trimEnd().split('\n');
    lines.pop();
    fs.writeFileSync(f, lines.join('\n') + '\n');
    for (const cf of fs.readdirSync(t4).filter(x => x.includes('checkpoint'))) fs.unlinkSync(path.join(t4, cf));
  }
  let v4 = verifyAudit(t4, 'host');
  check('p0-04-delete-checkpoint-truncate-fails', v4.code !== 0 && v4.out.includes('AUDIT_VERIFY FAIL'), `code=${v4.code} out=${v4.out.trim().split('\n').slice(-2).join(' | ')}`);

  // 9) ACL：无 Users，SYSTEM/Administrators 完全控制
  let acl = '';
  try { acl = execFileSync('icacls', [hostAuditDir], { encoding: 'utf8' }); } catch (e) { acl = String(e.stdout || e.message); }
  const aclNoUsers = !/BUILTIN\\Users/.test(acl);
  const aclHasAdmin = /SYSTEM/.test(acl) && /Administrators/.test(acl);
  check('p1-10-audit-acl-no-users', aclNoUsers && aclHasAdmin, acl.replace(/\r?\n/g, ' | '));

  console.log(`E2E_FINAL_RESULT pass=${pass} fail=${fail}`);
  console.log('DIR=' + dir);
  console.log('HOST_LOG_TAIL=' + hostLog.split('\n').slice(-25).join('\n'));
  console.log('CTRL_LOG_TAIL=' + ctrlLog.split('\n').slice(-20).join('\n'));
} catch (e) {
  console.log('E2E_FINAL_ERROR ' + (e && e.stack ? e.stack : e));
  console.log('HOST_LOG=' + hostLog);
  console.log('CTRL_LOG=' + ctrlLog);
  console.log('HOST_ERR=' + hostErr);
  console.log('CTRL_ERR=' + ctrlErr);
  fail++;
} finally {
  try { if (ws) ws.close(); } catch { }
  try { host.kill(); } catch { }
  try { ctrl.kill(); } catch { }
  await sleep(800);
  try {
    execFileSync('taskkill', ['/F', '/IM', 'P2PRemote.AgentCli.exe'], { stdio: 'ignore' });
  } catch { }
  await sleep(500);
  try { fs.rmSync(dir, { recursive: true, force: true }); } catch { }
}
process.exit(fail === 0 ? 0 : 1);
