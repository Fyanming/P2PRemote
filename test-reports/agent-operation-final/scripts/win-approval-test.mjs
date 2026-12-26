import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const CLI = 'C:/tmp/p2prm-final-win/agentcli/P2PRemote.AgentCli.exe';
const acc = JSON.parse(fs.readFileSync('C:/tmp/final-account.json', 'utf8'));
const mode = process.argv[2] || 'auto';
const dir = `C:/tmp/p2prm-appr-${Math.floor(Math.random() * 1e9)}`;
fs.mkdirSync(dir, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));
let log = '';
const ctrl = spawn(CLI, ['controller', '--device', acc.controller.id, '--secret', acc.controller.secret,
  '--allowed', acc.host.id, '--user', acc.username, '--password', acc.password,
  '--harness-approval', mode, '--identity', path.join(dir, 'ctrl.key'), '--token-file', path.join(dir, 'token.dat'),
  '--audit-dir', path.join(dir, 'ctrl-audit'), '--port', '47843'], { cwd: dir, windowsHide: true });
ctrl.stdout.on('data', d => { log += d.toString(); if (log.includes('允许该 Harness 接入')) { ctrl.stdin.write('y\n'); console.log('WROTE_Y'); } });
ctrl.stderr.on('data', d => { log += d.toString(); });
let ok = false;
try {
  for (let i = 0; i < 100; i++) { const m = log.match(/AGENT_API_READY url=(\S+) token=([0-9a-f]{64})/); if (m) { globalThis.base = m[1]; globalThis.tok = m[2]; ok = true; break; } await sleep(300); }
  if (!ok) throw new Error('not ready');
  const h = { Authorization: 'Bearer ' + globalThis.tok };
  let r = await fetch(globalThis.base + '/v1/health', { headers: h });
  console.log('FIRST', r.status, await r.text());
  await sleep(1500);
  r = await fetch(globalThis.base + '/v1/health', { headers: h });
  console.log('SECOND', r.status, (await r.text()).slice(0, 120));
  console.log('LOG>>>' + log);
} catch (e) {
  console.log('ERR', e.message, 'LOG>>>' + log);
} finally {
  try { ctrl.kill(); } catch { }
  await sleep(500);
  try { fs.rmSync(dir, { recursive: true, force: true }); } catch { }
  process.exit(0);
}
