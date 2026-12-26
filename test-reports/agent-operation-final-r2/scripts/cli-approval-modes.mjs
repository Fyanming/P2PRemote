import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';

const cli = process.argv[2];
const accountPath = process.argv[3];
const extra = process.argv[4] === 'plaintext' ? ['--dev-plaintext-key'] : [];
const acc = JSON.parse(fs.readFileSync(accountPath, 'utf8'));
let pass = 0, fail = 0;
const check = (name, ok, detail = '') => { if (ok) pass++; else fail++; console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name} :: ${detail}`); };
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, timeoutMs = 10000, interval = 100) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) { const v = fn(); if (v) return v; await sleep(interval); }
  return null;
}

for (const mode of ['prompt', 'auto', 'deny']) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), `cli-appr-${mode}-`));
  let out = '', err = '', proc;
  try {
    const args = ['controller', '--device', acc.controller.id, '--secret', acc.controller.secret,
      '--allowed', acc.host.id, '--user', acc.username, '--password', acc.password,
      '--harness-approval', mode, '--port', '0', ...extra,
      '--identity', path.join(dir, 'identity.key'), '--token-file', path.join(dir, 'token.dat'),
      '--audit-dir', path.join(dir, 'audit')];
    proc = spawn(cli, args, { cwd: dir, env: { ...process.env, DOTNET_ROOT: process.env.DOTNET_ROOT || '/home/trae/dotnet' } });
    proc.stdout.on('data', d => out += d.toString());
    proc.stderr.on('data', d => err += d.toString());
    const ready = await waitFor(() => out.match(/AGENT_API_READY url=(\S+) token=([0-9a-f]{64})/), 25000);
    if (!ready) { check(`blk01-${mode}`, false, `not ready out=${out.slice(-300)} err=${err.slice(-300)}`); continue; }
    const base = ready[1], token = ready[2];
    const health = async () => {
      const r = await fetch(base + '/v1/health', { headers: { Authorization: 'Bearer ' + token } });
      const t = await r.text();
      let j = null; try { j = JSON.parse(t); } catch { }
      return { status: r.status, code: j?.code };
    };
    const first = await health();
    check(`blk01-${mode}-first-403`, first.status === 403 && first.code === 'HARNESS_APPROVAL_REQUIRED', `status=${first.status} code=${first.code}`);

    if (mode === 'prompt') {
      const prompt = await waitFor(() => out.includes('允许该 Harness 接入'), 8000);
      check('blk01-prompt-shown', !!prompt, `promptShown=${!!prompt}`);
      if (prompt) proc.stdin.write('y\n');
      const allowedText = await waitFor(() => out.includes('已允许 Harness 接入'), 8000);
      let ok200 = false;
      for (let i = 0; i < 60; i++) { const h = await health(); if (h.status === 200) { ok200 = true; break; } await sleep(100); }
      check('blk01-prompt-allow-200', !!allowedText && ok200, `allowedText=${!!allowedText} health200=${ok200}`);
    } else if (mode === 'auto') {
      const allowedText = await waitFor(() => out.includes('已允许 Harness 接入'), 8000);
      let ok200 = false;
      for (let i = 0; i < 60; i++) { const h = await health(); if (h.status === 200) { ok200 = true; break; } await sleep(100); }
      check('blk01-auto-allow-200', !!allowedText && ok200, `allowedText=${!!allowedText} health200=${ok200}`);
    } else {
      const eventLine = await waitFor(() => out.includes('HARNESS_APPROVAL_REQUIRED 进程='), 8000);
      const deniedText = await waitFor(() => out.includes('已拒绝本次 Harness 接入'), 8000);
      const after = await health();
      check('blk01-deny-still-403', !!eventLine && !!deniedText && after.status === 403 && after.code === 'HARNESS_APPROVAL_REQUIRED',
        `eventLine=${!!eventLine} denied=${!!deniedText} after=${after.status}/${after.code}`);
      // 冷却 5s 后再次请求应再次触发审批事件（重新拒绝），仍 403
      await sleep(6000);
      const second = await health();
      const reevent = await waitFor(() => (out.match(/HARNESS_APPROVAL_REQUIRED 进程=/g) || []).length >= 2, 8000);
      await waitFor(() => (out.match(/已拒绝本次 Harness 接入/g) || []).length >= 2, 5000);
      const after2 = await health();
      check('blk01-deny-cooldown-reevent', second.status === 403 && !!reevent && after2.status === 403,
        `second=${second.status} reevent=${!!reevent} after2=${after2.status}`);
    }
    check(`blk01-${mode}-no-disposed-exception`, !out.includes('ObjectDisposedException') && !err.includes('ObjectDisposedException') && !out.includes('Unhandled exception'),
      `outHasOde=${out.includes('ObjectDisposedException')} errHasOde=${err.includes('ObjectDisposedException')}`);
  } catch (e) {
    check(`blk01-${mode}`, false, String(e && e.stack || e));
  } finally {
    try { proc?.kill(); } catch { }
    await sleep(300);
    try { fs.rmSync(dir, { recursive: true, force: true }); } catch { }
  }
}
console.log(`CLI_APPROVAL_MODES_RESULT pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
