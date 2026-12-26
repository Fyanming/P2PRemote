import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const ROOT = 'C:/tmp/p2prm-final-win';
const CLI = path.join(ROOT, 'agentcli', 'P2PRemote.AgentCli.exe');
const acc = JSON.parse(fs.readFileSync('C:/tmp/final-account.json', 'utf8'));
const HOST_ID = acc.host.id;
const PORT = 47845;
const dir = `C:/tmp/p2prm-final-e2e2-${Math.floor(Math.random() * 1e9)}`;
fs.mkdirSync(dir, { recursive: true });

let pass = 0, fail = 0;
function check(name, ok, detail = '') {
  if (ok) pass++; else fail++;
  console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name} :: ${detail}`);
}
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, timeoutMs = 20000, interval = 100) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) { const v = await fn(); if (v) return v; await sleep(interval); }
  throw new Error('waitFor timeout');
}
const count = (s, re) => (s.match(re) || []).length;
let hostLog = '', ctrlLog = '', step1 = 0, step2 = 0, normal = 0;

const host = spawn(CLI, ['host', '--device', acc.host.id, '--secret', acc.host.secret,
  '--identity', path.join(dir, 'host.key'), '--audit-dir', path.join(dir, 'host-audit'),
  '--confirm-timeout-sec', '60'], { cwd: dir, windowsHide: true });
const ctrl = spawn(CLI, ['controller', '--device', acc.controller.id, '--secret', acc.controller.secret,
  '--allowed', HOST_ID, '--user', acc.username, '--password', acc.password,
  '--harness-approval', 'off',
  '--identity', path.join(dir, 'ctrl.key'), '--token-file', path.join(dir, 'api-token.dat'),
  '--audit-dir', path.join(dir, 'ctrl-audit'), '--port', String(PORT)], { cwd: dir, windowsHide: true });

host.stdout.on('data', d => {
  hostLog += d.toString();
  const c1 = count(hostLog, /步骤 ①\/②/g); while (step1 < c1) { step1++; host.stdin.write('y\n'); }
  const c2 = count(hostLog, /步骤 ②\/②/g); while (step2 < c2) { step2++; host.stdin.write('CONFIRM\n'); }
  const cn = count(hostLog, /允许执行？输入 y 确认/g); while (normal < cn) { normal++; host.stdin.write('y\n'); }
});
ctrl.stdout.on('data', d => ctrlLog += d.toString());
host.stderr.on('data', d => hostLog += d.toString());
ctrl.stderr.on('data', d => ctrlLog += d.toString());

try {
  await waitFor(() => /\[host-agent\][^\n]*punch=/.test(hostLog), 40000);
  check('host-ready', true, 'punch registered');
  const m = await waitFor(() => ctrlLog.match(/AGENT_API_READY url=(http:\/\/127\.0\.0\.1:\d+) token=([0-9a-f]{64})/), 45000);
  const base = m[1], token = m[2];
  check('controller-ready', true, `url=${base}`);
  async function api(method, p, body) {
    const headers = { Authorization: `Bearer ${token}` };
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    const res = await fetch(base + p, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await res.text();
    let json = null; try { json = JSON.parse(text); } catch { }
    return { status: res.status, json, text };
  }
  let r = await api('GET', '/v1/health');
  check('health-200', r.status === 200 && r.json?.ok === true, `http=${r.status}`);
  r = await api('POST', '/v1/sessions', { deviceId: HOST_ID, waitMs: 25000 });
  check('real-session-direct', (r.status === 201 || r.status === 200) && r.json?.state === 'connected', `http=${r.status} state=${r.json?.state} code=${r.json?.code}`);
  const sid = r.json?.sessionId;

  let r1 = await api('POST', `/v1/sessions/${sid}/exec`, { command: "Write-Output 'normal-ok'", shell: 'powershell', timeoutMs: 10000 });
  const jobN = r1.json?.jobId;
  const jobNInfo = await waitFor(async () => { const g = await api('GET', `/v1/jobs/${jobN}`); return ['exited','denied','failed','cancelled','timeout'].includes(g.json?.job?.state) ? g.json.job : null; }, 20000);
  let outN = await api('GET', `/v1/jobs/${jobN}/output?afterSeq=0`);
  let outNText = (outN.json?.chunks || []).map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
  check('normal-command-single-y', jobNInfo.state === 'exited' && jobNInfo.exitCode === 0 && outNText.includes('normal-ok'), `state=${jobNInfo.state} exit=${jobNInfo.exitCode} out=${JSON.stringify(outNText)}`);

  let r2 = await api('POST', `/v1/sessions/${sid}/exec`, { command: "Write-Output ('full-'+'chain-ok') token=hostchainsecret", shell: 'powershell', timeoutMs: 10000 });
  const jobD = r2.json?.jobId;
  const jobDInfo = await waitFor(async () => { const g = await api('GET', `/v1/jobs/${jobD}`); return ['exited','denied','failed','cancelled','timeout'].includes(g.json?.job?.state) ? g.json.job : null; }, 20000);
  let outD = await api('GET', `/v1/jobs/${jobD}/output?afterSeq=0`);
  let outDText = (outD.json?.chunks || []).map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
  check('dangerous-two-step-y-confirm', jobDInfo.state === 'exited' && jobDInfo.exitCode === 0 && outDText.includes('full-chain-ok') && step1 >= 1 && step2 >= 1, `state=${jobDInfo.state} exit=${jobDInfo.exitCode} out=${JSON.stringify(outDText)} step1=${step1} step2=${step2}`);
  check('host-log-two-step', hostLog.includes('步骤 ①/②') && hostLog.includes('步骤 ②/②') && hostLog.includes('CONFIRM'), `logLen=${hostLog.length}`);
  check('log-ppe1-direct', hostLog.includes('PPE1') && hostLog.includes('sameOwner=True') && hostLog.includes('e2e=True') && hostLog.includes('path=direct'), 'host markers');
  check('log-controller-ppe1', ctrlLog.includes('PPE1'), 'ctrl markers');
  let au = await api('GET', `/v1/audit?jobId=${encodeURIComponent(jobN)}&limit=100`);
  const auText = JSON.stringify(au.json?.items ?? []);
  check('controller-audit-no-plaintext', !auText.includes('hostchainsecret') && auText.includes('exec_requested') && auText.includes('exec_finished'), `len=${auText.length}`);
  await api('DELETE', `/v1/sessions/${sid}`);
  await sleep(500);

  function verifyAudit(auditDir, type) {
    try { return { code: 0, out: execFileSync(CLI, ['verify-audit', '--dir', auditDir, '--type', type], { encoding: 'utf8', timeout: 30000 }) }; }
    catch (e) { return { code: e.status ?? -1, out: (e.stdout || '') + (e.stderr || '') }; }
  }
  const hostAuditDir = path.join(dir, 'host-audit');
  const ctrlAuditDir = path.join(dir, 'ctrl-audit');
  let vHost = verifyAudit(hostAuditDir, 'host');
  let vCtrl = verifyAudit(ctrlAuditDir, 'controller');
  check('audit-chain-host-baseline-pass', vHost.code === 0 && vHost.out.includes('AUDIT_VERIFY PASS'), `code=${vHost.code} out=${vHost.out.trim().split('\n').slice(-1)[0]}`);
  check('audit-chain-controller-baseline-pass', vCtrl.code === 0 && vCtrl.out.includes('AUDIT_VERIFY PASS'), `code=${vCtrl.code} out=${vCtrl.out.trim().split('\n').slice(-1)[0]}`);

  function copyDir(src, dst) { fs.cpSync(src, dst, { recursive: true }); }
  function hostFiles(d) { return fs.readdirSync(d).filter(f => f.startsWith('agent-host-') && f.endsWith('.jsonl') && !f.includes('-export-')); }
  const t1 = path.join(dir, 'tamper-content'); copyDir(hostAuditDir, t1);
  { const f = path.join(t1, hostFiles(t1)[0]); fs.writeFileSync(f, fs.readFileSync(f, 'utf8').replace('"session_open"', '"session_openX"')); }
  let v1 = verifyAudit(t1, 'host');
  check('p0-04-tamper-content-fails', v1.code !== 0 && v1.out.includes('AUDIT_VERIFY FAIL'), `code=${v1.code} out=${v1.out.trim().split('\n').slice(-1)[0]}`);

  const t2 = path.join(dir, 'tamper-truncate'); copyDir(hostAuditDir, t2);
  { const f = path.join(t2, hostFiles(t2)[0]); const lines = fs.readFileSync(f, 'utf8').trimEnd().split('\n'); lines.pop(); fs.writeFileSync(f, lines.join('\n') + '\n'); }
  let v2 = verifyAudit(t2, 'host');
  check('p0-04-truncate-tail-fails', v2.code !== 0 && v2.out.includes('AUDIT_VERIFY FAIL'), `code=${v2.code} out=${v2.out.trim().split('\n').slice(-1)[0]}`);

  const t3 = path.join(dir, 'tamper-delete-all'); copyDir(hostAuditDir, t3);
  for (const f of hostFiles(t3)) fs.unlinkSync(path.join(t3, f));
  let v3 = verifyAudit(t3, 'host');
  check('p0-04-delete-all-fails', v3.code !== 0 && v3.out.includes('AUDIT_VERIFY FAIL'), `code=${v3.code} out=${v3.out.trim().split('\n').slice(-1)[0]}`);

  const t4 = path.join(dir, 'tamper-delete-checkpoint'); copyDir(hostAuditDir, t4);
  { const f = path.join(t4, hostFiles(t4)[0]); const lines = fs.readFileSync(f, 'utf8').trimEnd().split('\n'); lines.pop(); fs.writeFileSync(f, lines.join('\n') + '\n');
    for (const cf of fs.readdirSync(t4).filter(x => x.includes('checkpoint'))) fs.unlinkSync(path.join(t4, cf)); }
  let v4 = verifyAudit(t4, 'host');
  check('p0-04-delete-checkpoint-truncate-fails', v4.code !== 0 && v4.out.includes('AUDIT_VERIFY FAIL'), `code=${v4.code} out=${v4.out.trim().split('\n').slice(-1)[0]}`);

  const t5 = path.join(dir, 'tamper-export-only'); copyDir(hostAuditDir, t5);
  { const f = path.join(t5, hostFiles(t5)[0]); fs.copyFileSync(f, path.join(t5, 'agent-host-export-20261226-000001-abc.jsonl')); for (const x of hostFiles(t5)) fs.unlinkSync(path.join(t5, x)); }
  let v5 = verifyAudit(t5, 'host');
  check('p0-04-export-only-fails', v5.code !== 0 && v5.out.includes('AUDIT_VERIFY FAIL'), `code=${v5.code} out=${v5.out.trim().split('\n').slice(-1)[0]}`);

  let acl = '';
  try { acl = execFileSync('icacls', [hostAuditDir], { encoding: 'utf8' }); } catch (e) { acl = String(e.stdout || e.message); }
  check('p1-10-audit-acl-no-users', !/BUILTIN\\Users/.test(acl) && /SYSTEM/.test(acl) && /Administrators/.test(acl), acl.replace(/\r?\n/g, ' | '));

  console.log(`E2E2_RESULT pass=${pass} fail=${fail}`);
  console.log('HOST_LOG_TAIL=' + hostLog.split('\n').slice(-18).join('\n'));
  console.log('CTRL_LOG_TAIL=' + ctrlLog.split('\n').slice(-12).join('\n'));
} catch (e) {
  console.log('E2E2_ERROR ' + (e && e.stack ? e.stack : e));
  console.log('HOST_LOG=' + hostLog.slice(-3000));
  console.log('CTRL_LOG=' + ctrlLog.slice(-2000));
  fail++;
} finally {
  try { host.kill(); } catch { }
  try { ctrl.kill(); } catch { }
  await sleep(800);
  try { execFileSync('taskkill', ['/F', '/IM', 'P2PRemote.AgentCli.exe'], { stdio: 'ignore' }); } catch { }
  await sleep(400);
  try { fs.rmSync(dir, { recursive: true, force: true }); } catch { }
}
process.exit(fail === 0 ? 0 : 1);
