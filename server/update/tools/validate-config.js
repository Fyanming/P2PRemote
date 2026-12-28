#!/usr/bin/env node
// 校验 update-config.json、私钥、发布文件是否存在且满足契约约束；仅读取，不启动服务。
// 用法：
//   P2P_UPDATE_CONFIG=C:\p2p-update\update-config.json node validate-config.js
//   P2P_UPDATE_CONFIG=C:\p2p-update\update-config.json node validate-config.js --production
// --production：阻断仍有 active=true 的 placeholder（非生产占位包）发布，退出码 1。
'use strict';

const path = require('path');
const server = require(path.join(__dirname, '..', 'update-server.js'));

const production = process.argv.includes('--production');

try {
  const state = server.loadState();
  const activePlaceholders = [];
  console.log('CONFIG_VALID');
  console.log('key_id=' + state.keyId);
  console.log('ed25519_public_key_base64=' + state.signPublicBase64);
  console.log('rate_limit_per_min=' + state.config.service.rate_limit_per_min +
    ' device_rate_limit_per_min=' + state.config.service.device_rate_limit_per_min +
    ' manifest_ttl_seconds=' + state.config.service.manifest_ttl_seconds +
    ' trust_proxy=' + state.config.service.trust_proxy);
  for (const [name, ch] of state.channels) {
    console.log(`channel=${name} min_compatible_version=${ch.min_compatible_version} salt=${ch.salt} salt_version=${ch.salt_version} releases=${ch.releases.length}`);
    for (const r of ch.releases) {
      if (r.active && r.placeholder) activePlaceholders.push(`${name}/${r.release_id}`);
      console.log(`  - ${r.release_id} platform=${r.platform} version=${r.version} active=${r.active} mandatory=${r.mandatory} placeholder=${r.placeholder} rollout=${r.rollout.mode}${r.rollout.mode === 'percent' ? ':' + r.rollout.percent : ''} size=${r.size_bytes} sha256=${r.sha256.slice(0, 12)}...`);
    }
  }
  if (production) {
    if (activePlaceholders.length > 0) {
      console.error('CONFIG_INVALID_PRODUCTION: active placeholder releases are not allowed for production: ' + activePlaceholders.join(', '));
      process.exit(1);
    }
    console.log('CONFIG_VALID_PRODUCTION');
  } else if (activePlaceholders.length > 0) {
    console.log('WARN_PLACEHOLDER_ACTIVE=' + activePlaceholders.join(','));
  }
} catch (e) {
  console.error('CONFIG_INVALID: ' + (e && e.message ? e.message : e));
  process.exit(1);
}
