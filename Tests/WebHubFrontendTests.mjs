import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const here = path.dirname(fileURLToPath(import.meta.url));
const webRoot = path.resolve(here, '..', 'Host', 'WebHub');
const require = createRequire(import.meta.url);
const hub = require('../Host/WebHub/app.js');

const read = (name) => readFileSync(path.join(webRoot, name), 'utf8');

test('capability gates hide live latency and mixer for Android senders', () => {
  const android = {
    platform: 'android',
    capabilities: { connect: true, disconnect: true, volume: true, mixer: false, takeover: false, liveLatency: false },
    liveLatency: true,
    mixer: { channels: [] }
  };
  assert.equal(hub.canShowLiveLatency(android), false);
  assert.equal(hub.canShowMixer(android), false);
  // 即使原始字段缺失或为真，也只认 capabilities
  assert.equal(hub.canShowLiveLatency({ platform: 'android', capabilities: { liveLatency: false } }), false);
  assert.equal(hub.canShowMixer({ platform: 'android', capabilities: { mixer: false } }), false);
  assert.equal(hub.canShowLiveLatency(null), false);
  assert.equal(hub.canShowMixer(undefined), false);

  const windows = {
    platform: 'windows',
    capabilities: { connect: true, disconnect: true, volume: true, mixer: true, takeover: true, liveLatency: true }
  };
  assert.equal(hub.canShowLiveLatency(windows), true);
  assert.equal(hub.canShowMixer(windows), true);
  assert.equal(hub.canTakeover({ role: 'admin' }), true);
  // 权限已统一为管理员：任何已配对角色都能接管，未登录才拒绝
  assert.equal(hub.canTakeover({ role: 'controller' }), true);
  assert.equal(hub.canTakeover({ role: 'viewer' }), true);
  assert.equal(hub.canTakeover({}), true);
  assert.equal(hub.canTakeover(null), false);
});

test('applyHubEvent updates confirmed state, dedupes old ids and flags resync', () => {
  const base = {
    lastEventId: 5,
    senders: [{ senderId: 'windows-local', online: false, volume: 10 }],
    receivers: [{ receiverKey: 'r1', occupied: false, ownerSenderId: null }],
    mixers: [],
    jobs: [{ jobId: 'job-1', state: 'Running', progress: 0.1 }]
  };

  const senderEvent = {
    eventId: 6,
    type: 'sender.updated',
    payload: { sender: { senderId: 'windows-local', online: true, volume: 42 } }
  };
  const updated = hub.applyHubEvent(base, senderEvent);
  assert.equal(updated.resyncRequired, false);
  assert.equal(updated.snapshot.lastEventId, 6);
  assert.equal(updated.snapshot.senders.length, 1);
  assert.equal(updated.snapshot.senders[0].online, true);
  assert.equal(updated.snapshot.senders[0].volume, 42);
  // 原快照不被就地修改
  assert.equal(base.senders[0].online, false);
  assert.equal(base.lastEventId, 5);

  // 重复或更旧的 eventId 必须去重（返回原快照引用）
  const duplicate = hub.applyHubEvent(updated.snapshot, senderEvent);
  assert.equal(duplicate.snapshot, updated.snapshot);
  assert.equal(duplicate.resyncRequired, false);
  const older = hub.applyHubEvent(updated.snapshot, { eventId: 4, type: 'sender.updated', payload: { sender: { senderId: 'windows-local', online: false } } });
  assert.equal(older.snapshot, updated.snapshot);

  const receiverEvent = hub.applyHubEvent(updated.snapshot, {
    eventId: 7,
    type: 'receiver.updated',
    payload: { receiver: { receiverKey: 'r1', occupied: true, ownerSenderId: 'windows-local', fencingToken: 3 } }
  });
  assert.equal(receiverEvent.snapshot.receivers[0].ownerSenderId, 'windows-local');
  assert.equal(receiverEvent.snapshot.receivers[0].fencingToken, 3);
  assert.equal(receiverEvent.snapshot.lastEventId, 7);

  const mixerEvent = hub.applyHubEvent(receiverEvent.snapshot, {
    eventId: 8,
    type: 'mixer.updated',
    payload: { mixer: { senderId: 'windows-local', revision: 2, channels: [{ channelId: 'ch1', gain: 65, muted: false }] } }
  });
  assert.equal(mixerEvent.snapshot.mixers.length, 1);
  assert.equal(mixerEvent.snapshot.mixers[0].channels[0].gain, 65);

  const progressEvent = hub.applyHubEvent(mixerEvent.snapshot, {
    eventId: 9,
    type: 'job.progress',
    payload: { jobId: 'job-1', progress: 0.5 }
  });
  assert.equal(progressEvent.snapshot.jobs[0].progress, 0.5);
  assert.equal(progressEvent.snapshot.jobs[0].state, 'Running');

  const queued = hub.applyHubEvent(progressEvent.snapshot, {
    eventId: 10,
    type: 'job.queued',
    payload: { job: { jobId: 'job-2', state: 'Queued', action: 'sender.connect' } }
  });
  assert.equal(queued.snapshot.jobs.length, 2);
  assert.equal(queued.snapshot.jobs.some((j) => j.jobId === 'job-2'), true);

  const resync = hub.applyHubEvent(queued.snapshot, { eventId: 11, type: 'resync_required', payload: { reason: 'event_gap' } });
  assert.equal(resync.resyncRequired, true);

  assert.equal(hub.applyHubEvent(base, null).resyncRequired, false);
});

test('failed takeover job surfaces an OccupiedConflict and retry is never forced', () => {
  const base = { lastEventId: 1, senders: [], receivers: [], mixers: [], jobs: [] };
  const terminal = hub.applyHubEvent(base, {
    eventId: 2,
    type: 'job.terminal',
    payload: {
      job: {
        jobId: 'job-takeover',
        state: 'Failed',
        action: 'receiver.takeover',
        senderId: 'windows-local',
        target: 'r1',
        error: { code: 'OccupiedConflict', message: '音箱正被占用' }
      }
    }
  });
  const conflict = terminal.conflictFromJob;
  assert.ok(conflict);
  assert.equal(conflict.code, 'OccupiedConflict');
  assert.equal(conflict.receiverKey, 'r1');
  assert.equal(conflict.retryAction, 'sender.connect');
  assert.equal(conflict.retrySenderId, 'windows-local');
  assert.equal(terminal.snapshot.jobs[0].state, 'Failed');

  // 失败的 receiver.takeover 重试必须降级为普通 sender.connect 且不带 force
  const takeoverConflict = {
    retryAction: 'receiver.takeover',
    retrySenderId: 'windows-local',
    retryReceiverKey: 'r1',
    retryPayload: { receiverKey: 'r1', force: true }
  };
  const plan = hub.buildRetryPlan(takeoverConflict, 7);
  assert.equal(plan.action, 'sender.connect');
  assert.equal(plan.payload.force, undefined);
  assert.equal('force' in plan.payload, false);
  assert.equal(plan.payload.receiverKey, 'r1');
  assert.equal(plan.expectedRevision, 7);
  // 不改写原始冲突对象
  assert.equal(takeoverConflict.retryPayload.force, true);
  assert.equal(hub.buildRetryPlan(null, 1), null);

  // 普通 connect 冲突的重试同样不带 force
  const connectPlan = hub.buildRetryPlan({
    retryAction: 'sender.connect',
    retrySenderId: 'windows-second',
    retryReceiverKey: 'r2',
    retryPayload: { receiverKey: 'r2', force: true }
  }, undefined);
  assert.equal(connectPlan.action, 'sender.connect');
  assert.equal(connectPlan.payload.force, undefined);
  assert.equal(connectPlan.expectedRevision, undefined);

  // 非占用类失败不会弹占用面板
  const other = hub.applyHubEvent(base, {
    eventId: 3,
    type: 'job.terminal',
    payload: { job: { jobId: 'job-x', state: 'Failed', action: 'sender.connect', error: { code: 'command_timeout', message: '超时' } } }
  });
  assert.equal(other.conflictFromJob, null);
});

test('MixerCoalescer collapses rapid previews into one final send', async () => {
  const sent = [];
  const previews = [];
  let settled = [];
  const coalescer = new hub.MixerCoalescer(async (channelId, value) => {
    sent.push([channelId, value]);
    return { ok: true };
  }, {
    delayMs: 15,
    onPreview: (channelId, value) => previews.push([channelId, value]),
    onSettled: (channelId, value) => settled.push([channelId, value])
  });

  for (let i = 1; i <= 20; i += 1) coalescer.preview('ch1', i);
  assert.equal(previews.length, 20);
  assert.equal(sent.length, 0);
  await coalescer.idle();

  assert.deepEqual(sent, [['ch1', 20]]);
  assert.deepEqual(settled, [['ch1', 20]]);
  assert.equal(coalescer.hasPending('ch1'), false);
  coalescer.dispose();
});

test('MixerCoalescer keeps at most one in-flight request and delivers the final value last', async () => {
  const sent = [];
  let active = 0;
  let maxConcurrent = 0;
  const pendingResolvers = [];
  const coalescer = new hub.MixerCoalescer((channelId, value) => {
    sent.push([channelId, value]);
    active += 1;
    maxConcurrent = Math.max(maxConcurrent, active);
    return new Promise((resolve) => {
      pendingResolvers.push((result) => {
        active -= 1;
        resolve(result);
      });
    });
  }, { delayMs: 10 });

  coalescer.preview('ch1', 1);
  await new Promise((r) => setTimeout(r, 30));
  assert.deepEqual(sent, [['ch1', 1]]);
  assert.equal(coalescer.hasPending('ch1'), true);

  // 慢响应在途期间继续拖动，并松手提交最终值
  for (let v = 2; v <= 5; v += 1) coalescer.preview('ch1', v);
  coalescer.commit('ch1', 5);
  await new Promise((r) => setTimeout(r, 30));
  assert.deepEqual(sent, [['ch1', 1]], 'in-flight 期间不得并发发送第二个请求');
  assert.equal(maxConcurrent, 1);

  pendingResolvers.shift()({ ok: true });
  while (sent.length < 2) await new Promise((r) => setTimeout(r, 5));
  assert.equal(maxConcurrent, 1);
  assert.deepEqual(sent, [['ch1', 1], ['ch1', 5]]);
  assert.equal(sent[sent.length - 1][1], 5);
  pendingResolvers.shift()({ ok: true });
  await coalescer.idle();
  assert.equal(maxConcurrent, 1);
  assert.equal(coalescer.hasPending('ch1'), false);
  coalescer.dispose();
});

test('MixerCoalescer sends a newer gain after an earlier request fails', async () => {
  const sent = [];
  let failFirst;
  const coalescer = new hub.MixerCoalescer(async (channelId, value) => {
    sent.push([channelId, value]);
    if (value === 10) await new Promise((_, reject) => { failFirst = reject; });
  });
  coalescer.commit('music', 10);
  await Promise.resolve();
  coalescer.commit('music', 75);
  failFirst(new Error('temporary failure'));
  await coalescer.idle();
  assert.deepEqual(sent, [['music', 10], ['music', 75]]);
  assert.equal(coalescer.hasPending('music'), false);
});

test('static frontend assets contain no inline script/style/event handlers or HTML sinks', () => {
  const html = read('index.html');
  const js = read('app.js');
  const css = read('styles.css');

  assert.equal(/<script(?![^>]*\bsrc\s*=)[^>]*>/i.test(html), false, 'index.html 不得包含内联 <script>');
  assert.equal(/<style[\s>]/i.test(html), false, 'index.html 不得包含内联 <style>');
  assert.equal(/\son[a-z]+\s*=/i.test(html), false, 'index.html 不得包含内联事件处理器');
  assert.equal(/\sstyle\s*=/i.test(html), false, 'index.html 不得包含内联 style 属性');
  assert.equal(/<script[^>]*\bsrc\s*=\s*["']\/app\.js["']/i.test(html), true);
  assert.equal(/<link[^>]*href\s*=\s*["']\/styles\.css["']/i.test(html), true);

  assert.equal(js.includes('innerHTML'), false, 'app.js 不得使用 innerHTML');
  assert.equal(js.includes('outerHTML'), false, 'app.js 不得使用 outerHTML');
  assert.equal(js.includes('document.write'), false, 'app.js 不得使用 document.write');
  assert.equal(/\beval\s*\(/.test(js), false, 'app.js 不得使用 eval');
  assert.equal(/new\s+Function\s*\(/.test(js), false, 'app.js 不得使用 new Function');
  assert.equal(/\.insertAdjacentHTML\s*\(/.test(js), false, 'app.js 不得使用 insertAdjacentHTML');

  assert.match(css, /@media\s*\(\s*max-width\s*:\s*760px\s*\)/, 'styles.css 需要手机断点');
  assert.match(css, /env\(safe-area-inset-bottom\)/, 'styles.css 需要底部安全区适配');

  // 权限划分已取消：页面不再出现只读/角色权限不足提示
  assert.equal(js.includes('只读访客'), false, 'app.js 不应再有只读访客权限划分');
  assert.equal(js.includes('权限不足'), false, 'app.js 不应再有角色权限不足提示');
  assert.equal(js.includes('仅管理员可操作'), false, 'app.js 不应再限制吊销设备');
  assert.equal(html.includes('选择角色'), false, 'index.html 配对说明不应再要求选择角色');
});
