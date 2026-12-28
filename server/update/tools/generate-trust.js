#!/usr/bin/env node
// 生成更新服务信任材料（自签名 TLS 证书 + Ed25519 清单签名密钥），输出客户端固定校验所需公开值。
// 私钥仅写入 --out-dir（服务器 keys 目录），脚本不打印私钥。需要本机安装 openssl 命令行。
// 用法示例：
//   node generate-trust.js --out-dir ./keys --common-name "P2PRemote Update Server" \
//     --san "IP:8.163.29.60,DNS:update.p2premote.local,DNS:localhost,IP:127.0.0.1" \
//     --days 3650 --key-id p2p-update-20261228
'use strict';

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { execFileSync } = require('child_process');

function parseArgs(argv) {
  const out = {
    outDir: path.join(__dirname, '..', 'keys'),
    commonName: 'P2PRemote Update Server',
    san: 'IP:8.163.29.60,DNS:update.p2premote.local,DNS:localhost,IP:127.0.0.1',
    days: 3650,
    keyId: 'p2p-update-20261228',
    certName: 'server-cert.pem',
    keyName: 'server-key.pem',
    signKeyName: 'manifest-ed25519.key.pem',
  };
  for (let i = 2; i < argv.length; i++) {
    const a = argv[i];
    const next = () => {
      if (i + 1 >= argv.length) throw new Error(`missing value for ${a}`);
      return argv[++i];
    };
    if (a === '--out-dir') out.outDir = next();
    else if (a === '--common-name') out.commonName = next();
    else if (a === '--san') out.san = next();
    else if (a === '--days') out.days = Number(next());
    else if (a === '--key-id') out.keyId = next();
    else if (a === '--cert-name') out.certName = next();
    else if (a === '--key-name') out.keyName = next();
    else if (a === '--sign-key-name') out.signKeyName = next();
    else if (a === '--help' || a === '-h') {
      console.log('usage: node generate-trust.js [--out-dir DIR] [--san ...] [--days N] [--key-id ID]');
      process.exit(0);
    } else {
      throw new Error(`unknown argument: ${a}`);
    }
  }
  if (!Number.isInteger(out.days) || out.days < 1 || out.days > 36500) throw new Error('--days 必须是 1..36500 整数');
  if (!/^[A-Za-z0-9._-]{1,64}$/.test(out.keyId)) throw new Error('--key-id 非法');
  return out;
}

function main() {
  const opts = parseArgs(process.argv);
  fs.mkdirSync(opts.outDir, { recursive: true });
  const certPath = path.join(opts.outDir, opts.certName);
  const keyPath = path.join(opts.outDir, opts.keyName);
  const signKeyPath = path.join(opts.outDir, opts.signKeyName);
  const extPath = path.join(opts.outDir, 'openssl.cnf');

  // 用 openssl 生成 ECDSA P-256 自签名证书；SAN 必须包含 IP 与后续域名。
  const opensslCnf = [
    '[req]',
    'distinguished_name = dn',
    'x509_extensions = v3_req',
    'prompt = no',
    '[dn]',
    `CN = ${opts.commonName}`,
    '[v3_req]',
    'basicConstraints = critical,CA:FALSE',
    'keyUsage = critical,digitalSignature,keyEncipherment',
    'extendedKeyUsage = serverAuth',
    `subjectAltName = ${opts.san}`,
    '',
  ].join('\n');
  fs.writeFileSync(extPath, opensslCnf, { mode: 0o600 });

  execFileSync('openssl', ['ecparam', '-name', 'prime256v1', '-genkey', '-noout', '-out', keyPath], { stdio: ['ignore', 'ignore', 'inherit'] });
  execFileSync('openssl', [
    'req', '-new', '-x509', '-sha256',
    '-key', keyPath,
    '-out', certPath,
    '-days', String(opts.days),
    '-config', extPath,
  ], { stdio: ['ignore', 'ignore', 'inherit'] });
  try { fs.unlinkSync(extPath); } catch (e) {}

  const certPem = fs.readFileSync(certPath, 'utf8');
  const x509 = new crypto.X509Certificate(certPem);
  const spkiDer = x509.publicKey.export({ type: 'spki', format: 'der' });
  const spkiHash = crypto.createHash('sha256').update(spkiDer).digest();

  // 生成 Ed25519 清单签名密钥对（PKCS8 私钥仅留服务器；公开裸公钥 32 字节 base64 给客户端）
  const { publicKey, privateKey } = crypto.generateKeyPairSync('ed25519');
  const privPem = privateKey.export({ type: 'pkcs8', format: 'pem' });
  fs.writeFileSync(signKeyPath, privPem, { mode: 0o600 });
  const pubJwk = publicKey.export({ format: 'jwk' });
  const pubRaw = Buffer.from(pubJwk.x, 'base64url');
  if (pubRaw.length !== 32) throw new Error('Ed25519 公钥长度异常');

  try { fs.chmodSync(certPath, 0o644); } catch (e) {}
  try { fs.chmodSync(keyPath, 0o600); } catch (e) {}
  try { fs.chmodSync(signKeyPath, 0o600); } catch (e) {}

  const result = {
    key_id: opts.keyId,
    spki_sha256_base64: spkiHash.toString('base64'),
    spki_sha256_hex: spkiHash.toString('hex'),
    ed25519_public_key_base64: pubRaw.toString('base64'),
    ed25519_public_key_hex: pubRaw.toString('hex'),
    cert_subject: x509.subject,
    cert_san: x509.subjectAltName,
    cert_valid_from: x509.validFrom,
    cert_valid_to: x509.validTo,
    cert_sha256_hex: crypto.createHash('sha256').update(Buffer.from(x509.raw)).digest('hex'),
    files: {
      cert: certPath,
      tls_key: keyPath,
      sign_key: signKeyPath,
    },
  };
  console.log(JSON.stringify(result, null, 2));
}

try {
  main();
} catch (e) {
  console.error('generate-trust failed: ' + (e && e.message ? e.message : e));
  process.exit(1);
}
