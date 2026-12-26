import { spawn, execSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const REPO = '/workspace/P2PRemote-6gvpfihd';
const EXE = path.join(REPO, 'tests/P2PRemote.AgentIT/bin/Release/net10.0/P2PRemote.AgentIT');
const PORT = 47852;
const FIFO = `/tmp/p2p-orphan-fifo-${process.pid}`;
execSync(`rm -f ${FIFO} && mkfifo ${FIFO}`);
const rwFd = fs.openSync(FIFO, fs.constants.O_RDWR);
const child = spawn(EXE, ['serve-demo', '--port', String(PORT)], { cwd: REPO, stdio: [rwFd, 'pipe', 'pipe'], env: { ...process.env, DOTNET_ROOT: '/home/trae/dotnet' } });
let log = '';
let promptCount = 0;
child.stdout.on('data', d => { log += d.toString(); promptCount = (log.match(/允许执行？输入 y 确认/g) || []).length; });
child.stderr.on('data', d => { log += d.toString(); });
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, t = 8000) { const end = Date.now() + t; while (Date.now() < end) { const v = await fn(); if (v) return v; await sleep(30); } throw new Error('timeout'); }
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
let r = await api('POST', '/v1/sessions', { deviceId: '222222222', waitMs: 10000 });
const sid = r.json.sessionId;
// 1) 等待确认 → 取消（ConsoleHostConfirmPrompt 的 ReadLine 任务被遗留）
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'echo job-A', timeoutMs: 5000 });
const jobA = r.json.jobId;
await waitFor(() => promptCount >= 1, 5000);
await api('POST', `/v1/jobs/${jobA}/cancel`, { reason: 'orphan-test' });
// 等待 A 终态
let stateA = '';
for (let i = 0; i < 100; i++) {
  const g = await api('GET', `/v1/jobs/${jobA}`);
  stateA = g.json?.job?.state;
  if (['cancelled', 'denied', 'exited', 'timeout', 'failed'].includes(stateA)) break;
  await sleep(50);
}
// 2) 新作业 B：等待确认 → 输入 y
r = await api('POST', `/v1/sessions/${sid}/exec`, { command: 'echo job-B-ok', timeoutMs: 5000 });
const jobB = r.json.jobId; console.log("EXEC_B", r.status, r.text);
await waitFor(() => promptCount >= 2, 5000);
const t0 = Date.now();
fs.writeSync(rwFd, 'y\n');
await sleep(1500);
fs.writeSync(rwFd, 'y\n');
let stateB = '';
for (let i = 0; i < 80; i++) {
  const g = await api('GET', `/v1/jobs/${jobB}`);
  stateB = g.json?.job?.state; if (i < 3) console.log("GET_B", g.status, g.text);
  if (['cancelled', 'denied', 'exited', 'timeout', 'failed'].includes(stateB)) break;
  await sleep(100);
}
const elapsed = Date.now() - t0;
let outB = '';
try { const o = await api('GET', `/v1/jobs/${jobB}/output?afterSeq=0`); outB = (o.json?.chunks || []).map(c => c.data).join(''); } catch { }
console.log(`ORPHAN_RESULT stateA=${stateA} stateB=${stateB} elapsed=${elapsed}ms outB=${JSON.stringify(outB)}`);
child.kill('SIGKILL');
try { fs.closeSync(rwFd); fs.unlinkSync(FIFO); } catch { }
process.exit(0);
