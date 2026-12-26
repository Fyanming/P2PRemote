// 契约夹具校验脚本（Node.js 标准库，无第三方依赖）：
// 1) 用 punch_offer_fixture.json 中的测试种子重新计算 canonical 字符串与 Ed25519 签名，逐字节比对；
// 2) 校验 api_contracts.json 错误码/必需字段结构，并与 punch 夹具字段互相引用检查。
// 用法: node tests/contracts/verify-contracts.mjs
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const fixture = JSON.parse(fs.readFileSync(path.join(here, 'punch_offer_fixture.json'), 'utf8'));
const api = JSON.parse(fs.readFileSync(path.join(here, 'api_contracts.json'), 'utf8'));

let failed = 0;
function check(name, ok, detail = '') {
  console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name}${detail ? ` (${detail})` : ''}`);
  if (!ok) failed++;
}

const b64u = (buf) => Buffer.from(buf).toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
function keyFromSeed(seedHex) {
  const der = Buffer.concat([
    Buffer.from('302e020100300506032b657004220420', 'hex'),
    Buffer.from(seedHex, 'hex'),
  ]);
  return crypto.createPrivateKey({ key: der, format: 'der', type: 'pkcs8' });
}
function pubFromSeed(seedHex) {
  const pub = crypto.createPublicKey(keyFromSeed(seedHex)).export({ format: 'der', type: 'spki' });
  return pub.subarray(pub.length - 32);
}

function canonical(f) {
  return [
    'PPE1', 'v1', f.messageType, f.session, f.initiatorDeviceId, f.responderDeviceId,
    f.initiatorIdentity, f.responderIdentity, f.sameOwner ? '1' : '0',
    f.peerDeviceId, f.peerIdentity, f.peerIp, String(f.peerPort),
    f.relayHost, String(f.relayPort), f.isInitiator ? 'true' : 'false',
    f.e2e ? 'true' : 'false', String(f.expires),
  ].join('|');
}

const signingKey = keyFromSeed(fixture.signingSeedHex);
const signingPub = b64u(pubFromSeed(fixture.signingSeedHex));
check('punch-fixture-signing-key', signingPub === fixture.signingPublicKeyBase64Url, signingPub);

for (const name of ['punch', 'incoming']) {
  const node = fixture[name];
  const f = node.fields;
  const recomputed = canonical(f);
  check(`punch-fixture-${name}-canonical`, recomputed === node.canonical);
  const sig = b64u(crypto.sign(null, Buffer.from(recomputed, 'utf8'), signingKey));
  check(`punch-fixture-${name}-signature-byte-exact`, sig === node.serverSigBase64Url);
  const verifyOk = crypto.verify(null, Buffer.from(recomputed, 'utf8'), crypto.createPublicKey(signingKey), Buffer.from(node.serverSigBase64Url.replace(/-/g, '+').replace(/_/g, '/') + '==', 'base64'));
  check(`punch-fixture-${name}-verify`, verifyOk);
}

// 字段完整性
const requiredPunchFields = [
  'messageType', 'session', 'initiatorDeviceId', 'responderDeviceId', 'initiatorIdentity', 'responderIdentity',
  'sameOwner', 'peerDeviceId', 'peerIdentity', 'peerIp', 'peerPort', 'relayHost', 'relayPort',
  'isInitiator', 'e2e', 'expires',
];
for (const name of ['punch', 'incoming']) {
  const f = fixture[name].fields;
  const missing = requiredPunchFields.filter((k) => !(k in f));
  check(`punch-fixture-${name}-fields-complete`, missing.length === 0, missing.join(','));
}
check('punch-fixture-perspectives',
  fixture.punch.fields.peerDeviceId === fixture.punch.fields.responderDeviceId &&
  fixture.incoming.fields.peerDeviceId === fixture.incoming.fields.initiatorDeviceId &&
  fixture.punch.fields.peerIdentity === fixture.punch.fields.responderIdentity &&
  fixture.incoming.fields.peerIdentity === fixture.incoming.fields.initiatorIdentity &&
  fixture.punch.fields.isInitiator === true && fixture.incoming.fields.isInitiator === false);

// API / 信道 4 夹具结构校验
check('api-contract-version', api.version === 1);
check('api-contract-error-codes',
  api.errorCodes.TOKEN_INVALID === 401 && api.errorCodes.PEER_E2E_UNAVAILABLE === 502 &&
  api.errorCodes.OUTPUT_EVICTED === 410 && api.errorCodes.RATE_LIMITED === 429);
for (const key of ['health', 'devices', 'session', 'execAccepted', 'job', 'output', 'audit', 'settings', 'error']) {
  check(`api-contract-response-${key}`, Array.isArray(api.responses[key]?.required) && api.responses[key].required.length > 0);
}
const requiredChannel4 = [
  'agent_hello', 'exec_request', 'exec_waiting_confirm', 'exec_accepted', 'exec_output',
  'exec_exit', 'exec_denied', 'exec_cancel', 'job_status_query', 'job_status',
  'admin_mode_request', 'admin_mode_result', 'agent_error',
];
for (const type of requiredChannel4) {
  const fields = api.channel4.messages[type];
  check(`channel4-contract-${type}`,
    Array.isArray(fields) && fields.includes('type') && fields.includes('protocolVersion'));
}
check('channel4-no-pty-in-mvp', !Object.keys(api.channel4.messages).some((k) => k.startsWith('pty_')));
check('api-contract-examples', api.examples.execRequest.shell === 'powershell' && api.examples.sessionOpenRequest.deviceId.length === 9);

console.log(`CONTRACTS_RESULT ${failed === 0 ? 'PASS' : 'FAIL'} (${failed} failed)`);
process.exit(failed === 0 ? 0 : 1);
