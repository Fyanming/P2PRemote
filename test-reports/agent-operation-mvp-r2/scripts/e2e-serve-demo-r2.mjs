import { spawn, execSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const REPO = '/workspace/P2PRemote-6gvpfihd';
const EXE = path.join(REPO, 'tests/P2PRemote.AgentIT/bin/Release/net10.0/P2PRemote.AgentIT');
const PORT = 47861;
const FIFO = `/tmp/p2p-r2-fifo-${process.pid}`;
let pass = 0, fail = 0;
function check(name, ok, detail = '') {
  if (ok) pass++; else fail++;
  console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name} :: ${detail}`);
}
execSync(`rm -f ${FIFO} && mkfifo ${FIFO}`);
const rwFd = fs.openSync(FIFO, fs.constants.O_RDWR);
const child = spawn(EXE, ['serve-demo', '--port', String(PORT)], { cwd: REPO, stdio: [rwFd, 'pipe', 'pipe'], env: { ...process.env, DOTNET_ROOT: '/home/trae/dotnet' } });
let log = '';
let step1Count = 0, step2Count = 0, normalPromptCount = 0;
child.stdout.on('data', d => {
  const s = d.toString();
  log += s;
  step1Count = (log.match(/步骤 ①\/② 阅读风险/g) || []).length;
  step2Count = (log.match(/步骤 ②\/② 这是二次确认/g) || []).length;
  normalPromptCount = (log.match(/允许执行？输入 y 确认/g) || []).length;
});
child.stderr.on('data', d => { log += d.toString(); });
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, t = 10000) { const end = Date.now() + t; while (Date.now() < end) { const v = await fn(); if (v) return v; await sleep(30); } throw new Error('timeout'); }
const m = await waitFor(() => log.match(/AGENT_API_READY url=(http:\/\/127\.0\.0\.1:\d+) token=([0-9a-f]{64})/), 20000);
const base = m[1], token = m[2];
async function api(method, p, body) {
  const headers = { Authorization: `Bearer ${token}` };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(base + p, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let json = null; try { json = JSON.parse(text); } catch { }
  return { status: res.status, json, text };
}
function answer(line) { fs.writeSync(rwFd, line + '\n'); }
async function submit(sid, command, extra = {}) {
  const r = await api('POST', `/v1/sessions/${sid}/exec`, { command, shell: 'powershell', timeoutMs: 8000, ...extra });
  return r.json?.jobId;
}
async function waitState(jobId, states, timeoutMs = 10000) {
  return waitFor(async () => {
    const g = await api('GET', `/v1/jobs/${jobId}`);
    const st = g.json?.job?.state;
    return states.includes(st) ? g.json.job : null;
  }, timeoutMs, 50);
}
async function outputOf(jobId) {
  const o = await api('GET', `/v1/jobs/${jobId}/output?afterSeq=0`);
  return (o.json?.chunks || []).map(c => c.encoding === 'base64' ? Buffer.from(c.data, 'base64').toString('utf8') : c.data).join('');
}

const r0 = await api('POST', '/v1/sessions', { deviceId: '222222222', waitMs: 10000 });
check('session-open', r0.status === 201 && r0.json?.state === 'connected', `http=${r0.status} state=${r0.json?.state}`);
const sid = r0.json.sessionId;

// 1) 普通命令单步 y
let p1 = normalPromptCount;
let job = await submit(sid, 'echo normal-ok');
await waitFor(() => normalPromptCount > p1, 5000);
answer('y');
let fin = await waitState(job, ['exited', 'denied', 'failed', 'cancelled', 'timeout']);
let out = await outputOf(job);
check('normal-single-y-allowed', fin.state === 'exited' && fin.exitCode === 0 && out.includes('normal-ok'), `state=${fin.state} exit=${fin.exitCode} out=${JSON.stringify(out)}`);

// 2) 危险命令：第一步 n → 拒绝，且不进入第二步
let s1 = step1Count, s2 = step2Count;
job = await submit(sid, "echo 'DANGER'+'OK'");
await waitFor(() => step1Count > s1, 5000);
answer('n');
fin = await waitState(job, ['exited', 'denied', 'failed', 'cancelled', 'timeout']);
check('danger-step1-n-rejected-no-step2', fin.state === 'denied' && fin.error?.code === 'USER_REJECTED' && step2Count === s2, `state=${fin.state} code=${fin.error?.code} step2Delta=${step2Count - s2}`);

// 3) 危险命令：y + 错误词 → 拒绝
s1 = step1Count; s2 = step2Count;
job = await submit(sid, "echo 'DANGER'+'OK'");
await waitFor(() => step1Count > s1, 5000);
answer('y');
await waitFor(() => step2Count > s2, 5000);
answer('yes');
fin = await waitState(job, ['exited', 'denied', 'failed', 'cancelled', 'timeout']);
check('danger-y-wrong-word-rejected', fin.state === 'denied' && fin.error?.code === 'USER_REJECTED', `state=${fin.state} code=${fin.error?.code}`);

// 4) 危险命令：y + b 返回上一步 → 再 y + CONFIRM → 允许执行
s1 = step1Count; s2 = step2Count;
job = await submit(sid, "echo 'DANGER'+'OK'");
await waitFor(() => step1Count > s1, 5000);
answer('y');
await waitFor(() => step2Count > s2, 5000);
answer('b');
await waitFor(() => step1Count > s1 + 1, 5000);
answer('y');
await waitFor(() => step2Count > s2 + 1, 5000);
answer('CONFIRM');
fin = await waitState(job, ['exited', 'denied', 'failed', 'cancelled', 'timeout']);
out = await outputOf(job);
check('danger-back-then-y-confirm-allowed', fin.state === 'exited' && fin.exitCode === 0 && out.includes('DANGER+OK'), `state=${fin.state} exit=${fin.exitCode} out=${JSON.stringify(out)}`);

// 5) NEW-01：取消等待确认后，下一普通命令单次 y 即允许
let pN = normalPromptCount;
job = await submit(sid, 'echo cancel-me');
await waitFor(() => normalPromptCount > pN, 5000);
let cancelResp = await api('POST', `/v1/jobs/${job}/cancel`, { reason: 'r2' });
fin = await waitState(job, ['cancelled', 'denied', 'exited', 'failed', 'timeout']);
check('cancel-waiting-confirm', fin.state === 'cancelled', `http=${cancelResp.status} state=${fin.state}`);
// 取消后可能有遗留读取；等待一小会再提交下一普通命令
await sleep(200);
pN = normalPromptCount;
job = await submit(sid, 'echo after-cancel-ok');
await waitFor(() => normalPromptCount > pN, 5000);
answer('y');
fin = await waitState(job, ['exited', 'denied', 'failed', 'cancelled', 'timeout'], 6000);
out = await outputOf(job);
check('new01-single-y-after-cancel-e2e', fin.state === 'exited' && fin.exitCode === 0 && out.includes('after-cancel-ok'), `state=${fin.state} exit=${fin.exitCode} out=${JSON.stringify(out)}`);

// 6) 审计检查：Host 审计存在 confirm_result 等，且危险命令有记录
const dirs = fs.readdirSync('/tmp').filter(d => d.startsWith('p2prm-demo-')).map(d => path.join('/tmp', d, 'host-audit')).filter(d => fs.existsSync(d));
dirs.sort((a, b) => fs.statSync(b).mtimeMs - fs.statSync(a).mtimeMs);
const hostAuditText = fs.readdirSync(dirs[0]).filter(f => f.endsWith('.jsonl')).map(f => fs.readFileSync(path.join(dirs[0], f), 'utf8')).join('\n');
check('host-audit-has-danger-and-confirm', hostAuditText.includes('confirm_result') && hostAuditText.includes('exec_finished') && hostAuditText.includes('exec_denied'), `auditLen=${hostAuditText.length}`);

console.log(`E2E_R2_RESULT pass=${pass} fail=${fail}`);
child.kill('SIGKILL');
try { fs.closeSync(rwFd); fs.unlinkSync(FIFO); } catch { }
process.exit(fail === 0 ? 0 : 1);
