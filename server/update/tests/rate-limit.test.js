// 运行：node --test server/update/tests/rate-limit.test.js
// 覆盖：限速键 install_id 优先、不同 install_id 互不影响、每设备 30 次/分、
// 缺省回退来源 IP、仅 trust_proxy=true 才使用 X-Forwarded-For。
'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const srv = require('../update-server.js');

const SERVICE = {
  trust_proxy: false,
  rate_limit_per_min: 60,
  device_rate_limit_per_min: 30,
};

function fakeReq(remoteAddress, headers = {}) {
  return { socket: { remoteAddress }, headers };
}

test('不同 install_id 互不影响，每设备 30 次/分', () => {
  srv.resetRateLimits();
  const idA = '11111111-1111-4111-8111-111111111111';
  const idB = '22222222-2222-4222-8222-222222222222';
  const targetA = srv.resolveRateLimitTarget(SERVICE, idA, fakeReq('127.0.0.1'));
  const targetB = srv.resolveRateLimitTarget(SERVICE, idB, fakeReq('127.0.0.1'));
  assert.equal(targetA.keyType, 'device');
  assert.equal(targetA.key, 'device:' + idA);
  assert.equal(targetA.limit, 30);
  assert.equal(targetB.keyType, 'device');
  assert.equal(targetB.key, 'device:' + idB);
  assert.notEqual(targetA.key, targetB.key);

  const base = 1_800_000_000_000;
  for (let i = 0; i < 30; i++) {
    const r = srv.checkRateLimit(targetA.key, targetA.limit, base + i);
    assert.equal(r.allowed, true, `device A 第 ${i + 1} 次请求应放行`);
  }
  const denied = srv.checkRateLimit(targetA.key, targetA.limit, base + 30);
  assert.equal(denied.allowed, false, 'device A 第 31 次请求应返回 429');
  assert.ok(denied.retryAfterSec >= 1 && denied.retryAfterSec <= 60);

  // 同一来源 IP（frp 后均为 127.0.0.1）下，另一个 install_id 不受 device A 限速影响
  const other = srv.checkRateLimit(targetB.key, targetB.limit, base + 31);
  assert.equal(other.allowed, true, '不同 install_id 应使用独立限速桶');
});

test('缺省 install_id 回退来源 IP；仅 trust_proxy=true 才使用 X-Forwarded-For', () => {
  srv.resetRateLimits();
  const req = fakeReq('127.0.0.1', { 'x-forwarded-for': '203.0.113.9, 10.0.0.1' });

  const noProxy = srv.resolveRateLimitTarget(SERVICE, 'not-a-uuid', req);
  assert.equal(noProxy.keyType, 'ip');
  assert.equal(noProxy.key, 'ip:127.0.0.1');
  assert.equal(noProxy.limit, 60);

  const proxy = srv.resolveRateLimitTarget({ ...SERVICE, trust_proxy: true }, '', req);
  assert.equal(proxy.keyType, 'ip');
  assert.equal(proxy.key, 'ip:203.0.113.9');
  assert.equal(proxy.limit, 60);

  // 32 位 hex install_id 也按设备桶，且大小写归一
  const hex = srv.resolveRateLimitTarget({ ...SERVICE, trust_proxy: true }, ' 11111111111141118111111111111111 ', req);
  assert.equal(hex.keyType, 'device');
  assert.equal(hex.key, 'device:11111111111141118111111111111111');
  assert.equal(hex.limit, 30);

  // IP 回退桶按 IP 独立计数；达到上限后 429
  const base = 1_800_000_100_000;
  for (let i = 0; i < 60; i++) {
    assert.equal(srv.checkRateLimit(noProxy.key, noProxy.limit, base + i).allowed, true);
  }
  assert.equal(srv.checkRateLimit(noProxy.key, noProxy.limit, base + 60).allowed, false);
});
