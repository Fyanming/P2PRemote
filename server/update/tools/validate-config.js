#!/usr/bin/env node
// 校验 update-config.json、私钥、发布文件是否存在且满足契约约束；仅读取，不启动服务。
// 用法：P2P_UPDATE_CONFIG=C:\p2p-update\update-config.json node validate-config.js
'use strict';

const path = require('path');
const server = require(path.join(__dirname, '..', 'update-server.js'));

try {
  const state = server.loadState();
  console.log('CONFIG_VALID');
  console.log('key_id=' + state.keyId);
  console.log('ed25519_public_key_base64=' + state.signPublicBase64);
  for (const [name, ch] of state.channels) {
    console.log(`channel=${name} min_compatible_version=${ch.min_compatible_version} salt=${ch.salt} salt_version=${ch.salt_version} releases=${ch.releases.length}`);
    for (const r of ch.releases) {
      console.log(`  - ${r.release_id} platform=${r.platform} version=${r.version} active=${r.active} mandatory=${r.mandatory} rollout=${r.rollout.mode}${r.rollout.mode === 'percent' ? ':' + r.rollout.percent : ''} size=${r.size_bytes} sha256=${r.sha256.slice(0, 12)}...`);
    }
  }
} catch (e) {
  console.error('CONFIG_INVALID: ' + (e && e.message ? e.message : e));
  process.exit(1);
}
