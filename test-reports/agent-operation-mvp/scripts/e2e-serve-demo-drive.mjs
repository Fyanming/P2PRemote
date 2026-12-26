import { spawn, execSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const REPO = '/workspace/P2PRemote-6gvpfihd';
const EXE = path.join(REPO, 'tests/P2PRemote.AgentIT/bin/Release/net10.0/P2PRemote.AgentIT');
const PORT = 47841;
const FIFO = `/tmp/p2p-demo-fifo-${process.pid}`;

let pass = 0, fail = 0;
function check(name, ok, detail = '') {
  if (ok) pass++; else fail++;
  console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name} :: ${detail}`);
}

execSync(`rm -f ${FIFO} && mkfifo ${FIFO}`);
const rwFd = fs.openSync(FIFO, fs.constants.O_RDWR);

const child = spawn(EXE, ['serve-demo', '--port', String(PORT)], {
  cwd: REPO,
  stdio: [rwFd, 'pipe', 'pipe'],
  env: { ...process.env, DOTNET_ROOT: '/home/trae/dotnet' },
});
let log = '';
let promptCount = 0;
child.stdout.on('data', d => {
  const s = d.toString();
  log += s;
  const c = (log.match(/允许执行？输入 y 确认/g) || []).length;
  promptCount = c;
  process.stdout.write('[demo] ' + s);
});
child.stderr.on('data', d => process.stderr.write('[demo-err] ' + d.toString()));

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }
async function waitFor(fn, timeoutMs = 10000, interval = 50) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) {
    const v = await fn();
    if (v) return v;
    await sleep(interval);
  }
  throw new Error('waitFor timeout');
}

// 等待 AGENT_API_READY
const readyMatch = await waitFor(() => log.match(/AGENT_API_READY url=(http:\/\/127\.0\.0\.1:\d+) token=([0-9a-f]{64})/), 20000).catch(() => null);
if (!readyMatch) {
  console.error('serve-demo 未就绪，日志：', log);
  process.exit(1);
}
const base = readyMatch[1];
const token = readyMatch[2];
console.log(`READY base=${base} tokenLen=${token.length}`);

async function api(method, p, body, tok = token) {
  const headers = {};
  if (tok) headers['Authorization'] = `Bearer ${tok}`;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(base + p, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null;
  try { json = JSON.parse(text); } catch { }
  return { status: res.status, json, text };
}

// WS 连接（首帧 auth）
const ws = new WebSocket(`ws://127.0.0.1:${PORT}/v1/events`);
const events = [];
let authOk = false;
await new Promise((resolve, reject) => {
  const t = setTimeout(() => reject(new Error('ws connect timeout')), 5000);
  ws.onopen = () => { ws.send(JSON.stringify({ type: 'auth', token })); };
  ws.onmessage = ev => {
    let m; try { m = JSON.parse(ev.data); } catch { return; }
    if (m.type === 'auth_ok') { authOk = true; clearTimeout(t); resolve(); }
    else if (m.type === 'event') events.push(m);
  };
  ws.onerror = e => { clearTimeout(t); reject(new Error('ws error')); };
});
check('ws-auth-first-frame', authOk, `authOk=${authOk}`);
ws.send(JSON.stringify({ type: 'subscribe' }));

function waitEvent(pred, timeoutMs = 10000, fromIdx = 0) {
  return waitFor(() => {
    for (let i = fromIdx; i < events.length; i++) if (pred(events[i])) return events[i];
    return null;
  }, timeoutMs, 30);
}
function eventIdx() { return events.length; }
async function waitPrompt(before, timeoutMs = 10000) {
  await waitFor(() => promptCount > before, timeoutMs, 30);
}
function answer(text) {
  fs.writeSync(rwFd, text + '\n');
}

// 1) 基础
let r = await api('GET', '/v1/health');
check('health', r.status === 200 && r.json?.ok === true, `http=${r.status} ${r.text.slice(0, 120)}`);
r = await api('GET', '/v1/health', undefined, null);
check('health-no-token-401', r.status === 401, `http=${r.status}`);
r = await api('GET', '/v1/devices');
check('devices-list', r.status === 200 && Array.isArray(r.json?.devices) && r.json.devices.some(d => d.deviceId === '222222222'), `http=${r.status} count=${r.json?.devices?.length}`);

// 2) 会话建立
r = await api('POST', '/v1/sessions', { deviceId: '222222222', waitMs: 10000 });
check('session-open-same-account', (r.status === 201 || r.status === 200) && r.json?.state === 'connected', `http=${r.status} state=${r.json?.state}`);
let sid = r.json?.sessionId;
check('session-id-format', typeof sid === 'string' && sid.startsWith('ses_'), `sid=${sid}`);

// 3) Harness CLI 端到端（允许）
const promptBefore = promptCount;
const harness = spawn(EXE, ['harness', '--url', base, '--token', token, '--device', '222222222', '--command', 'echo harness-e2e-ok', '--wait-timeout', '15000'], {
  cwd: REPO, env: { ...process.env, DOTNET_ROOT: '/home/trae/dotnet' },
});
let harnessOut = '';
harness.stdout.on('data', d => harnessOut += d.toString());
harness.stderr.on('data', d => harnessOut += d.toString());
await waitPrompt(promptBefore, 15000);
answer('y');
const harnessExit = await new Promise(res => harness.on('close', res));
check('harness-cli-e2e-allow', harnessExit === 0 && harnessOut.includes('HARNESS_RESULT PASS') && harnessOut.includes('harness-e2e-ok'), `exit=${harnessExit} tail=${harnessOut.trim().split('\n').slice(-3).join(' | ')}`);

// harness CLI 结束时关闭了会话；重新建立同账号会话继续 API 用例
r = await api('POST', '/v1/sessions', { deviceId: '222222222', waitMs: 10000 });
check('session-reopen-after-harness', (r.status === 201 || r.status === 200) && r.json?.state === 'connected', `http=${r.status} state=${r.json?.state}`);
sid = r.json?.sessionId;

// 4) API exec 允许（含敏感口令，验证输出/审计）
let idx = eventIdx();
const pbAllow = promptCount;
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: "echo allow-ok password=topsecret123; printf '%s\\n' \"OUT_$(echo MARKER)_9\"; echo err-ok 1>&2", shell: 'powershell', timeoutMs: 5000, idempotencyKey: 'idem-allow-1', reason: 'e2e allow' });
check('exec-submit-202', r.status === 202 && r.json?.jobId, `http=${r.status} job=${r.json?.jobId}`);
const allowJob = r.json?.jobId;
const waitEv = await waitEvent(e => e.event === 'job.waiting_confirm' && e.jobId === allowJob, 8000, idx);
check('allow-waiting-confirm-event', waitEv?.data?.riskLevel === 'normal' && typeof waitEv?.data?.summary === 'string' && waitEv.data.summary.includes('allow-ok'), `risk=${waitEv?.data?.riskLevel} summary=${waitEv?.data?.summary}`);
await waitPrompt(pbAllow, 5000);
answer('y');
const finAllow = await waitEvent(e => (e.event === 'job.finished' || e.event === 'job.denied') && e.jobId === allowJob, 8000, idx);
check('allow-job-finished', finAllow?.event === 'job.finished' && finAllow?.data?.state === 'exited' && finAllow?.data?.exitCode === 0, `${finAllow?.event} state=${finAllow?.data?.state} exit=${finAllow?.data?.exitCode}`);
r = await api('GET', `/v1/jobs/${allowJob}/output?afterSeq=0`);
const chunks = r.json?.chunks || [];
const outText = chunks.map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
check('allow-output-stdout-stderr', outText.includes('allow-ok password=topsecret123') && outText.includes('OUT_MARKER_9') && outText.includes('err-ok'), `chunks=${chunks.length} enc=${[...new Set(chunks.map(c => c.encoding))].join(',')} out=${JSON.stringify(outText)}`);
r = await api('GET', `/v1/jobs/${allowJob}`);
const allowJobObj = r.json?.job;
check('allow-job-confirm-allowed', allowJobObj?.state === 'exited' && allowJobObj?.confirm?.result === 'allowed' && !!allowJobObj?.hostAuditId, `state=${allowJobObj?.state} confirm=${allowJobObj?.confirm?.result} hostAuditId=${allowJobObj?.hostAuditId}`);

// 5) 拒绝
idx = eventIdx();
const pbReject = promptCount;
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'echo reject-should-not-run', shell: 'powershell', timeoutMs: 5000 });
const rejectJob = r.json?.jobId;
await waitEvent(e => e.event === 'job.waiting_confirm' && e.jobId === rejectJob, 8000, idx);
await waitPrompt(pbReject, 5000);
answer('n');
const finReject = await waitEvent(e => (e.event === 'job.finished' || e.event === 'job.denied') && e.jobId === rejectJob, 8000, idx);
check('reject-user-rejected', finReject?.event === 'job.denied' && finReject?.data?.code === 'USER_REJECTED', `${finReject?.event} code=${finReject?.data?.code}`);

// 6) 危险命令：risk=dangerous + 仍需本机逐条确认（两步：识别+确认）
idx = eventIdx();
const pbDanger = promptCount;
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'Remove-Item C:\\temp -Recurse -Force', shell: 'powershell', timeoutMs: 5000 });
const dangerJob = r.json?.jobId;
const waitDanger = await waitEvent(e => e.event === 'job.waiting_confirm' && e.jobId === dangerJob, 8000, idx);
check('dangerous-requires-confirm-and-flagged', waitDanger?.data?.riskLevel === 'dangerous', `risk=${waitDanger?.data?.riskLevel} summary=${waitDanger?.data?.summary}`);
await waitPrompt(pbDanger, 5000);
answer('n');
const finDanger = await waitEvent(e => (e.event === 'job.finished' || e.event === 'job.denied') && e.jobId === dangerJob, 8000, idx);
check('dangerous-reject-stops', finDanger?.event === 'job.denied' && finDanger?.data?.code === 'USER_REJECTED', `${finDanger?.event} code=${finDanger?.data?.code}`);

// 7) 管理员四道门（Host AdminAllowed=false 为第一道门）
idx = eventIdx();
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'Stop-Service wuauserv', shell: 'powershell', timeoutMs: 5000 });
const adminJob = r.json?.jobId;
const finAdmin = await waitEvent(e => (e.event === 'job.finished' || e.event === 'job.denied') && e.jobId === adminJob, 8000, idx);
check('admin-gate-host-not-allowed-denied', finAdmin?.event === 'job.denied' && finAdmin?.data?.code === 'ADMIN_REQUIRED', `${finAdmin?.event} code=${finAdmin?.data?.code} msg=${finAdmin?.data?.message}`);
const promptAfterAdmin = promptCount;
r = await api('POST', `/v1/sessions/${sid}/admin-request`, { reason: 'e2e admin gate' });
check('admin-gate-controller-request-disabled', r.status === 403 && r.json?.code === 'ADMIN_REQUEST_DISABLED', `http=${r.status} code=${r.json?.code}`);
check('admin-gate-no-host-prompt', promptCount === promptAfterAdmin, `promptCount=${promptCount}`);

// 8) 审计：控制端 API + 被控端 Host JSONL
r = await api('GET', `/v1/audit?jobId=${encodeURIComponent(allowJob)}&limit=200`);
const ctrlItems = r.json?.items || [];
const ctrlEvents = ctrlItems.map(i => i.event);
const ctrlText = JSON.stringify(ctrlItems);
check('controller-audit-events', r.status === 200 && ['exec_requested', 'confirm_result', 'exec_finished'].every(e => ctrlEvents.includes(e)), `events=${[...new Set(ctrlEvents)].join(',')}`);
check('controller-audit-no-plaintext', !ctrlText.includes('topsecret123') && !ctrlText.includes('OUT_MARKER_9'), `leakedPwd=${ctrlText.includes('topsecret123')} leakedOut=${ctrlText.includes('OUT_MARKER_9')}`);
r = await api('GET', `/v1/audit?jobId=${encodeURIComponent(adminJob)}&limit=200`);
const adminCtrlText = JSON.stringify(r.json?.items || []);
check('controller-audit-admin-denied-command', adminCtrlText.includes('Stop-Service wuauserv') && adminCtrlText.includes('ADMIN_REQUIRED'), `len=${adminCtrlText.length}`);

// 找到最新 host-audit 目录
const dirs = fs.readdirSync('/tmp').filter(d => d.startsWith('p2prm-demo-')).map(d => path.join('/tmp', d, 'host-audit')).filter(d => fs.existsSync(d));
dirs.sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs);
const hostAuditDir = dirs[0];
const hostAuditFiles = fs.readdirSync(hostAuditDir).filter(f => f.endsWith('.jsonl'));
const hostAuditText = hostAuditFiles.map(f => fs.readFileSync(path.join(hostAuditDir, f), 'utf8')).join('\n');
const hostLines = hostAuditText.split('\n').filter(Boolean).map(l => { try { return JSON.parse(l); } catch { return null; } }).filter(Boolean);
const hostEvents = hostLines.map(l => l.event);
check('host-audit-events-complete', ['session_open', 'exec_requested', 'confirm_shown', 'confirm_result', 'exec_started', 'exec_finished', 'exec_denied'].every(e => hostEvents.includes(e)), `events=${[...new Set(hostEvents)].join(',')}`);
check('host-audit-no-plaintext', !hostAuditText.includes('topsecret123'), `leaked=${hostAuditText.includes('topsecret123')}`);
const allowReq = hostLines.find(l => l.event === 'exec_requested' && l.jobId === allowJob);
check('host-audit-command-sha256', !!allowReq?.commandSha256 && allowReq?.command?.includes('password=***') && allowReq?.sessionId === sid && allowReq?.confirmId?.startsWith('cf_'), `sha=${allowReq?.commandSha256?.slice(0, 12)} cmd=${allowReq?.command}`);
const adminDenied = hostLines.find(l => l.event === 'exec_denied' && l.jobId === adminJob);
const adminReq = hostLines.find(l => l.event === 'exec_requested' && l.jobId === adminJob);
check('host-audit-denied-has-command-and-sha', adminDenied?.command === 'Stop-Service wuauserv' && !!adminDenied?.commandSha256 && !!adminReq?.commandSha256 && adminDenied?.riskLevel === 'admin', `cmd=${adminDenied?.command} risk=${adminDenied?.riskLevel}`);
check('host-audit-no-output-fulltext', !hostAuditText.includes('OUT_MARKER_9') && !hostAuditText.includes('topsecret123'), `containsOutput=${hostAuditText.includes('OUT_MARKER_9')} containsPwd=${hostAuditText.includes('topsecret123')}`);
const hostSessions = hostLines.filter(l => l.event === 'session_open' || l.event === 'session_close').map(l => `${l.event}:${l.sessionId}`);
console.log('HOST_AUDIT_SESSIONS ' + JSON.stringify(hostSessions));

// 9) 当前设备拒绝
r = await api('POST', '/v1/sessions', { deviceId: '111111111', waitMs: 1000 });
check('reject-current-device', r.status === 403 && r.json?.code === 'DEVICE_NOT_ALLOWED', `http=${r.status} code=${r.json?.code}`);

// 10) 等待确认阶段取消：立即中断
idx = eventIdx();
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'echo never-runs', shell: 'powershell', timeoutMs: 10000 });
const cancelJob = r.json?.jobId;
await waitEvent(e => e.event === 'job.waiting_confirm' && e.jobId === cancelJob, 8000, idx);
const t0 = Date.now();
r = await api('POST', `/v1/jobs/${cancelJob}/cancel`, { reason: 'e2e cancel waiting' });
const finCancel = await waitEvent(e => (e.event === 'job.finished' || e.event === 'job.denied') && e.jobId === cancelJob, 5000, idx);
const cancelMs = Date.now() - t0;
check('cancel-during-waiting-confirm-fast', (r.status === 202 || r.status === 200) && finCancel?.event === 'job.finished' && finCancel?.data?.state === 'cancelled' && cancelMs < 1000, `http=${r.status} state=${finCancel?.data?.state} elapsed=${cancelMs}ms`);

// 11) 跨账号拒绝（API 层）：允许列表放入 444444444（不在当前账号设备目录）
r = await api('PATCH', '/v1/settings', { allowedDeviceIds: ['444444444'] });
check('settings-patch-allowed-devices', r.status === 200, `http=${r.status} ${r.text.slice(0, 120)}`);
r = await api('POST', '/v1/sessions', { deviceId: '444444444', waitMs: 1000 });
check('reject-cross-account-device', r.status === 403 && r.json?.code === 'CROSS_ACCOUNT_NOT_ALLOWED', `http=${r.status} code=${r.json?.code} msg=${r.json?.error}`);
r = await api('GET', `/v1/sessions/${sid}`);
check('removing-allowed-device-closes-session', r.json?.state === 'closed', `state=${r.json?.state}`);
r = await api('PATCH', '/v1/settings', { allowedDeviceIds: ['222222222'] });
check('settings-patch-restore', r.status === 200, `http=${r.status}`);

// 12) 错误语义
r = await api('GET', '/v1/jobs/job_not_exist');
check('job-not-found-404', r.status === 404, `http=${r.status} code=${r.json?.code}`);
r = await api('GET', '/v1/sessions/ses_not_exist');
check('session-not-found-404', r.status === 404, `http=${r.status} code=${r.json?.code}`);
r = await api('POST', '/v1/sessions', { deviceId: 'abc', waitMs: 100 });
check('invalid-deviceid-400', r.status === 400 && r.json?.code === 'VALIDATION_ERROR', `http=${r.status} code=${r.json?.code}`);

// 13) 关闭会话
r = await api('DELETE', `/v1/sessions/${sid}`);
check('session-delete', r.status === 200, `http=${r.status}`);

ws.close();
child.kill('SIGTERM');
await sleep(300);
try { child.kill('SIGKILL'); } catch { }
try { fs.closeSync(rwFd); fs.unlinkSync(FIFO); } catch { }

console.log(`E2E_RESULT pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
