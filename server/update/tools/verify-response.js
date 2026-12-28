#!/usr/bin/env node
// 校验更新清单响应（与客户端相同的校验方式）：
// 1) X-P2P-Signature: ed25519:<base64> 对「原样响应体字节」验签；
// 2) X-P2P-Key-Id 等于预期 key_id；
// 3) 可选：证书 SPKI SHA-256 固定指纹匹配；
// 4) 清单字段契约与约束校验。
// 用法：
//   node verify-response.js --body manifest.json --headers manifest.headers \
//     --public-key <base64> --key-id <key_id> [--cert server-cert.pem --spki-sha256 <base64>]
'use strict';

const fs = require('fs');
const crypto = require('crypto');

function parseArgs(argv) {
  const out = {};
  for (let i = 2; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--help' || a === '-h') {
      console.log('usage: node verify-response.js --body FILE --headers FILE --public-key B64 --key-id ID [--cert PEM --spki-sha256 B64]');
      process.exit(0);
    }
    const next = () => {
      if (i + 1 >= argv.length) throw new Error(`missing value for ${a}`);
      return argv[++i];
    };
    if (a === '--body') out.body = next();
    else if (a === '--headers') out.headers = next();
    else if (a === '--public-key') out.publicKey = next();
    else if (a === '--key-id') out.keyId = next();
    else if (a === '--cert') out.cert = next();
    else if (a === '--spki-sha256') out.spkiPin = next();
    else throw new Error(`unknown argument: ${a}`);
  }
  if (!out.body || !out.headers || !out.publicKey || !out.keyId) {
    throw new Error('缺少必填参数 --body --headers --public-key --key-id');
  }
  return out;
}

function parseHeaderFile(text) {
  const headers = {};
  const lines = text.split(/\r?\n/);
  for (const line of lines) {
    const idx = line.indexOf(':');
    if (idx <= 0) continue;
    const name = line.slice(0, idx).trim().toLowerCase();
    const value = line.slice(idx + 1).trim();
    if (!name) continue;
    headers[name] = headers[name] ? headers[name] + ', ' + value : value;
  }
  return headers;
}

function assert(cond, msg) {
  if (!cond) throw new Error('VERIFY_FAIL: ' + msg);
}

function main() {
  const opts = parseArgs(process.argv);
  const body = fs.readFileSync(opts.body);
  const headers = parseHeaderFile(fs.readFileSync(opts.headers, 'utf8'));
  const sigHeader = headers['x-p2p-signature'];
  const keyIdHeader = headers['x-p2p-key-id'];
  assert(sigHeader, '缺少 X-P2P-Signature 响应头');
  assert(keyIdHeader, '缺少 X-P2P-Key-Id 响应头');
  assert(keyIdHeader === opts.keyId, `X-P2P-Key-Id 不匹配（期望 ${opts.keyId}，实际 ${keyIdHeader}）`);
  assert(sigHeader.startsWith('ed25519:'), 'X-P2P-Signature 前缀必须为 ed25519:');
  const sig = Buffer.from(sigHeader.slice('ed25519:'.length), 'base64');
  assert(sig.length === 64, `Ed25519 签名长度应为 64，实际 ${sig.length}`);
  const rawPub = Buffer.from(opts.publicKey, 'base64');
  assert(rawPub.length === 32, `Ed25519 公钥应为 32 字节，实际 ${rawPub.length}`);
  // Ed25519 SPKI DER 前缀 (30 2a 30 05 06 03 2b 65 70 03 21 00) + 裸公钥
  const spki = Buffer.concat([Buffer.from('302a300506032b6570032100', 'hex'), rawPub]);
  const pubKeyObj = crypto.createPublicKey({ key: spki, format: 'der', type: 'spki' });
  const okSig = crypto.verify(null, body, pubKeyObj, sig);
  assert(okSig, 'Ed25519 签名校验失败（响应体字节可能被改动或公钥不匹配）');
  console.log('SIGNATURE_OK');
  console.log('KEY_ID_OK=' + keyIdHeader);

  if (opts.cert) {
    const x509 = new crypto.X509Certificate(fs.readFileSync(opts.cert, 'utf8'));
    const der = x509.publicKey.export({ type: 'spki', format: 'der' });
    const pin = crypto.createHash('sha256').update(der).digest('base64');
    console.log('CERT_SPKI_SHA256_BASE64=' + pin);
    if (opts.spkiPin) {
      assert(pin === opts.spkiPin, `SPKI 指纹不匹配（期望 ${opts.spkiPin}，实际 ${pin}）`);
      console.log('SPKI_PIN_OK');
    }
  }

  const text = body.toString('utf8');
  assert(Buffer.byteLength(text, 'utf8') <= 64 * 1024, '清单超过 64KiB 上限');
  let obj;
  try { obj = JSON.parse(text); } catch (e) { throw new Error('VERIFY_FAIL: 响应体不是合法 JSON'); }
  assert(obj.ok === true, 'ok 必须为 true');
  assert(obj.schema_version === 1, 'schema_version 必须为 1');
  if (obj.service === 'update') {
    for (const f of ['key_id', 'issued_at', 'expires_at']) {
      assert(Object.prototype.hasOwnProperty.call(obj, f), `health 缺少字段 ${f}`);
    }
    const hIssued = Date.parse(obj.issued_at);
    const hExpires = Date.parse(obj.expires_at);
    assert(!Number.isNaN(hIssued), 'health issued_at 必须是 ISO-8601 时间');
    assert(!Number.isNaN(hExpires), 'health expires_at 必须是 ISO-8601 时间');
    assert(hExpires > hIssued, 'health expires_at 必须晚于 issued_at');
    console.log('HEALTH_CONTRACT_OK');
    console.log('RESPONSE_SUMMARY=' + JSON.stringify({ service: 'update', issued_at: obj.issued_at, expires_at: obj.expires_at }));
    return;
  }
  for (const f of ['issued_at', 'expires_at', 'latest_version', 'min_compatible_version', 'update_available', 'mandatory', 'forced_reason', 'reason', 'release']) {
    assert(Object.prototype.hasOwnProperty.call(obj, f), `缺少字段 ${f}`);
  }
  const issuedMs = Date.parse(obj.issued_at);
  const expiresMs = Date.parse(obj.expires_at);
  assert(!Number.isNaN(issuedMs), 'issued_at 必须是 ISO-8601 时间');
  assert(!Number.isNaN(expiresMs), 'expires_at 必须是 ISO-8601 时间');
  assert(expiresMs > issuedMs, 'expires_at 必须晚于 issued_at');
  assert(['not_in_rollout', 'up_to_date', 'no_release', 'update_available'].includes(obj.reason), `reason 非法: ${obj.reason}`);
  assert(typeof obj.update_available === 'boolean', 'update_available 必须为布尔值');
  assert(typeof obj.mandatory === 'boolean', 'mandatory 必须为布尔值');
  if (obj.update_available) {
    assert(obj.release && typeof obj.release === 'object', 'update_available=true 时 release 不能为空');
    const r = obj.release;
    for (const f of ['release_id', 'version', 'published_at', 'download_url', 'size_bytes', 'sha256', 'notes', 'mandatory']) {
      assert(Object.prototype.hasOwnProperty.call(r, f), `release 缺少字段 ${f}`);
    }
    assert(/^[0-9a-f]{64}$/.test(r.sha256), 'release.sha256 必须是 64 位小写 hex');
    if (Object.prototype.hasOwnProperty.call(r, 'placeholder')) {
      assert(typeof r.placeholder === 'boolean', 'release.placeholder 必须为布尔值');
    }
    assert(Number.isInteger(r.size_bytes) && r.size_bytes >= 1 && r.size_bytes <= 536870912, 'release.size_bytes 必须在 1..512MiB');
    assert(Buffer.byteLength(String(r.notes), 'utf8') <= 16 * 1024, 'release.notes 超过 16KiB');
    assert(/^https:\/\//.test(r.download_url) && r.download_url.length <= 2048, 'release.download_url 必须为 https 且 ≤2048');
    if (obj.reason === 'update_available') {
      assert(obj.reason === 'update_available', 'reason 应为 update_available');
    }
  } else {
    assert(obj.release === null, 'update_available=false 时 release 应为 null');
    assert(['up_to_date', 'not_in_rollout', 'no_release'].includes(obj.reason), '无更新时 reason 与 update_available 不一致');
  }
  console.log('CONTRACT_OK');
  console.log('RESPONSE_SUMMARY=' + JSON.stringify({
    reason: obj.reason,
    issued_at: obj.issued_at,
    expires_at: obj.expires_at,
    latest_version: obj.latest_version,
    min_compatible_version: obj.min_compatible_version,
    update_available: obj.update_available,
    mandatory: obj.mandatory,
    forced_reason: obj.forced_reason,
    release_id: obj.release ? obj.release.release_id : null,
    release_version: obj.release ? obj.release.version : null,
    placeholder: obj.release && Object.prototype.hasOwnProperty.call(obj.release, 'placeholder') ? obj.release.placeholder : null,
    rollout: obj.rollout || null,
  }));
}

try {
  main();
} catch (e) {
  console.error(e && e.message ? e.message : e);
  process.exit(1);
}
