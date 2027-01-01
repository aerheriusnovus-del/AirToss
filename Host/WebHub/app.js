(function (root) {
  'use strict';

  function canShowLiveLatency(sender) {
    return Boolean(sender && sender.capabilities && sender.capabilities.liveLatency === true);
  }

  function canShowMixer(sender) {
    return Boolean(sender && sender.capabilities && sender.capabilities.mixer === true);
  }

  function canTakeover(principal) {
    // 已取消角色权限划分：所有已配对浏览器统一为管理员。
    return Boolean(principal);
  }

  function jobIsTerminal(state) {
    return state === 'Succeeded' || state === 'Failed' || state === 'Cancelled' || state === 'Superseded';
  }

  function jobIsActive(state) {
    return state === 'Queued' || state === 'Running';
  }

  function upsertBy(list, item, key) {
    var next = (list || []).slice();
    var idx = next.findIndex(function (x) { return x && x[key] === item[key]; });
    if (idx < 0) next.push(item);
    else {
      var previous = next[idx];
      if (previous.revision > item.revision ||
          (key === 'jobId' && (jobIsTerminal(previous.state) ||
            (previous.state === 'Running' && item.state === 'Queued')))) return list;
      next[idx] = item;
    }
    return next;
  }

  function applyHubEvent(snapshot, message) {
    if (!snapshot || !message || typeof message.type !== 'string') {
      return { snapshot: snapshot, resyncRequired: false };
    }
    if (message.type === 'resync_required') return { snapshot: snapshot, resyncRequired: true };
    var eventId = typeof message.eventId === 'number' ? message.eventId : 0;
    if (eventId > 0 && eventId <= (snapshot.lastEventId || 0)) return { snapshot: snapshot, resyncRequired: false };

    var payload = message.payload || {};
    var next = Object.assign({}, snapshot, { lastEventId: Math.max(snapshot.lastEventId || 0, eventId) });
    switch (message.type) {
      case 'sender.updated':
        if (payload.sender) next.senders = upsertBy(snapshot.senders, payload.sender, 'senderId');
        break;
      case 'receiver.updated':
        if (payload.receiver) next.receivers = upsertBy(snapshot.receivers, payload.receiver, 'receiverKey');
        break;
      case 'mixer.updated':
        if (payload.mixer) next.mixers = upsertBy(snapshot.mixers, payload.mixer, 'senderId');
        break;
      case 'job.queued':
      case 'job.state':
      case 'job.terminal':
        if (payload.job) {
          next.jobs = upsertBy(snapshot.jobs, payload.job, 'jobId');
        }
        break;
      case 'job.progress':
        if (payload.jobId && Array.isArray(snapshot.jobs)) {
          next.jobs = snapshot.jobs.map(function (j) {
            return j.jobId === payload.jobId && !jobIsTerminal(j.state) ? Object.assign({}, j, { progress: payload.progress }) : j;
          });
        }
        break;
      default:
        break;
    }
    return { snapshot: next, resyncRequired: false, conflictFromJob: extractOccupiedConflict(message) };
  }

  function extractOccupiedConflict(message) {
    if (message.type !== 'job.terminal' || !message.payload || !message.payload.job) return null;
    var job = message.payload.job;
    if (job.state !== 'Failed' || !job.error || job.error.code !== 'OccupiedConflict') return null;
    return {
      code: 'OccupiedConflict',
      title: '音箱被占用，接管未执行',
      message: job.error.message || '音箱正被占用。',
      ownerSenderId: null,
      receiverKey: job.target || null,
      newSenderId: job.senderId || null,
      retryAction: 'sender.connect',
      retrySenderId: job.senderId || null,
      retryReceiverKey: job.target || null,
      retryPayload: { receiverKey: job.target || '' }
    };
  }

  function buildRetryPlan(conflict, freshRevision) {
    if (!conflict) return null;
    var action = conflict.retryAction === 'receiver.takeover' ? 'sender.connect' : conflict.retryAction;
    var payload = Object.assign({}, conflict.retryPayload || {});
    delete payload.force;
    if (conflict.retryReceiverKey && !payload.receiverKey) payload.receiverKey = conflict.retryReceiverKey;
    return {
      action: action,
      senderId: conflict.retrySenderId || null,
      receiverKey: conflict.retryReceiverKey || null,
      payload: payload,
      expectedRevision: typeof freshRevision === 'number' ? freshRevision : undefined
    };
  }

  function MixerCoalescer(send, options) {
    options = options || {};
    this.send = send;
    this.delayMs = typeof options.delayMs === 'number' ? options.delayMs : 140;
    this.onPreview = options.onPreview || function () {};
    this.onSettled = options.onSettled || function () {};
    this.onError = options.onError || function () {};
    this.entries = new Map();
  }

  MixerCoalescer.prototype.preview = function (channelId, value) {
    var entry = this.entries.get(channelId);
    if (!entry) {
      entry = { latest: value, desiredVersion: 0, sentVersion: 0, inFlight: false, timer: null, scheduledAt: null };
      this.entries.set(channelId, entry);
    }
    entry.latest = value;
    entry.desiredVersion += 1;
    if (entry.timer !== null) clearTimeout(entry.timer);
    var self = this;
    entry.scheduledAt = Date.now();
    entry.timer = setTimeout(function () {
      entry.timer = null;
      self._pump(channelId);
    }, this.delayMs);
    this.onPreview(channelId, value);
  };

  MixerCoalescer.prototype.commit = function (channelId, value) {
    var entry = this.entries.get(channelId);
    if (!entry) {
      entry = { latest: value, desiredVersion: 0, sentVersion: 0, inFlight: false, timer: null };
      this.entries.set(channelId, entry);
    }
    if (typeof value === 'number') {
      entry.latest = value;
      entry.desiredVersion += 1;
    }
    if (entry.timer !== null) {
      clearTimeout(entry.timer);
      entry.timer = null;
    }
    return this._pump(channelId);
  };

  MixerCoalescer.prototype._pump = function (channelId) {
    var self = this;
    var entry = this.entries.get(channelId);
    if (!entry) return Promise.resolve();
    if (entry.inFlight) return entry.currentPromise || Promise.resolve();
    if (entry.desiredVersion === entry.sentVersion) return Promise.resolve();
    var value = entry.latest;
    entry.inFlight = true;
    entry.sentVersion = entry.desiredVersion;
    entry.currentPromise = Promise.resolve()
      .then(function () { return self.send(channelId, value); })
      .then(function () { finish(); }, finish);
    return entry.currentPromise;

    function finish(err) {
      entry.inFlight = false;
      if (self.entries.get(channelId) !== entry) return;
      if (entry.desiredVersion !== entry.sentVersion) {
        if (entry.timer === null) self._pump(channelId);
      } else {
        self.entries.delete(channelId);
        if (err) self.onError(err, channelId, value);
        else self.onSettled(channelId, value);
      }
    }
  };

  MixerCoalescer.prototype.hasPending = function (channelId) {
    var entry = this.entries.get(channelId);
    if (!entry) return false;
    return entry.inFlight || entry.timer !== null || entry.desiredVersion !== entry.sentVersion;
  };

  MixerCoalescer.prototype.idle = function () {
    var self = this;
    return new Promise(function (resolve) {
      function check() {
        var busy = false;
        self.entries.forEach(function (e) {
          if (e.inFlight || e.timer !== null || e.desiredVersion !== e.sentVersion) busy = true;
        });
        if (busy) setTimeout(check, 10);
        else resolve();
      }
      check();
    });
  };

  MixerCoalescer.prototype.dispose = function () {
    this.entries.forEach(function (entry) { if (entry.timer !== null) clearTimeout(entry.timer); });
    this.entries.clear();
  };

  var AirTossHub = {
    canShowLiveLatency: canShowLiveLatency,
    canShowMixer: canShowMixer,
    canTakeover: canTakeover,
    jobIsTerminal: jobIsTerminal,
    jobIsActive: jobIsActive,
    applyHubEvent: applyHubEvent,
    buildRetryPlan: buildRetryPlan,
    MixerCoalescer: MixerCoalescer
  };

  root.AirTossHub = AirTossHub;
  if (typeof module !== 'undefined' && module.exports) module.exports = AirTossHub;

  if (typeof document === 'undefined' || typeof window === 'undefined' || typeof window.fetch !== 'function') return;

  var ACTION_LABELS = {
    'sender.connect': '连接音箱',
    'sender.disconnect': '断开连接',
    'sender.set_volume': '调节音量',
    'mixer.set_gain': '混音器增益',
    'mixer.set_muted': '混音器静音',
    'receiver.takeover': '强制接管',
    'job.cancel': '取消任务'
  };
  var JOB_STATE_LABELS = {
    Queued: '排队中', Running: '执行中', Succeeded: '已完成',
    Failed: '失败', Cancelled: '已取消', Superseded: '已被新任务替代'
  };
  var CAP_LABELS = {
    connect: '连接', disconnect: '断开', volume: '音量', mixer: '混音器',
    takeover: '接管', liveLatency: '平滑延迟'
  };
  var ROLE_LABEL = '管理员';

  var ui = {
    snapshot: null,
    csrfToken: null,
    principal: null,
    selectedSenderId: null,
    mixerSenderId: null,
    activeTab: 'overview',
    jobFilter: 'active',
    eventSource: null,
    sseConnected: false,
    sseReconnecting: false,
    pairing: null,
    conflict: null,
    banner: null,
    receiverSelection: new Map(),
    mixerQueues: new Map(),
    editingControl: null,
    sessionGeneration: 0,
    audit: null,
    clientId: null
  };

  function $(id) { return document.getElementById(id); }

  function el(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function clear(node) {
    if (node) node.replaceChildren();
    return node;
  }

  function pill(text, kind) {
    return el('span', 'pill ' + (kind || 'pill-neutral'), text);
  }

  function formatTime(value) {
    if (!value) return '从未';
    var d = new Date(value);
    return Number.isNaN(d.getTime()) ? String(value) : d.toLocaleString('zh-CN', { hour12: false });
  }

  function getClientId() {
    if (ui.clientId) return ui.clientId;
    try {
      var saved = window.sessionStorage.getItem('airtoss.clientId');
      if (saved) { ui.clientId = saved; return saved; }
      var created = newRequestId();
      window.sessionStorage.setItem('airtoss.clientId', created);
      ui.clientId = created;
      return created;
    } catch (_) {
      ui.clientId = newRequestId();
      return ui.clientId;
    }
  }

  function newRequestId() {
    if (window.crypto && typeof window.crypto.randomUUID === 'function') return window.crypto.randomUUID();
    return 'req-' + Date.now().toString(36) + '-' + Math.random().toString(36).slice(2, 12);
  }

  function api(path, options) {
    options = options || {};
    var method = options.method || 'GET';
    var headers = { Accept: 'application/json' };
    if (options.body !== undefined) headers['Content-Type'] = 'application/json';
    if (method !== 'GET' && ui.csrfToken) headers['X-CSRF-Token'] = ui.csrfToken;
    if (options.headers) Object.keys(options.headers).forEach(function (k) { headers[k] = options.headers[k]; });
    var init = {
      method: method,
      headers: headers,
      credentials: 'same-origin',
      cache: 'no-store'
    };
    if (options.body !== undefined) init.body = typeof options.body === 'string' ? options.body : JSON.stringify(options.body);
    var controller = options.signal ? null : new AbortController();
    var timeout = controller ? setTimeout(function () { controller.abort(); }, 15000) : null;
    init.signal = options.signal || controller.signal;
    return window.fetch(path, init).then(function (response) {
      return response.text().then(function (text) {
        var body = null;
        try { body = text ? JSON.parse(text) : null; } catch (_) { body = null; }
        return { status: response.status, ok: response.ok, body: body };
      });
    }).finally(function () { clearTimeout(timeout); });
  }

  function showBanner(title, message, isError) {
    ui.banner = { title: title, message: message, isError: isError !== false };
    renderBanner();
  }

  function renderBanner() {
    var box = $('globalAlert');
    if (!ui.banner && ui.snapshot && !ui.sseConnected) {
      box.hidden = false;
      box.className = 'alert alert-info';
      $('globalAlertTitle').textContent = '实时订阅暂不可用';
      $('globalAlertText').textContent = '网页会定期获取状态，并尝试恢复实时订阅。';
      $('globalAlertRetry').hidden = false;
      $('globalAlertRetry').textContent = '刷新快照';
      $('globalAlertRetry').onclick = function () { refreshSnapshot(true); };
      return;
    }
    if (!ui.banner) { box.hidden = true; return; }
    box.hidden = false;
    box.className = ui.banner.isError ? 'alert alert-danger' : 'alert alert-info';
    $('globalAlertTitle').textContent = ui.banner.title;
    $('globalAlertText').textContent = ui.banner.message;
    $('globalAlertRetry').hidden = !ui.banner.connectionError && !ui.banner.jobId;
    $('globalAlertRetry').textContent = ui.banner.jobId ? '查看任务' : '重试连接';
    $('globalAlertRetry').onclick = ui.banner.jobId ? function () {
      ui.jobFilter = 'all';
      switchTab('overview');
      $('jobsList').scrollIntoView({ block: 'nearest' });
    } : loadSnapshotAndConnect;
  }

  function updateConnectionPill() {
    var node = $('connectionPill');
    if (!ui.snapshot) {
      node.className = 'pill pill-neutral';
      node.textContent = '未连接中枢';
      return;
    }
    if (!ui.sseConnected && ui.sseReconnecting) {
      node.className = 'pill pill-warn';
      node.textContent = '实时重连中';
    } else if (ui.sseConnected) {
      node.className = 'pill pill-ok';
      node.textContent = '实时已连接';
    } else {
      node.className = 'pill pill-warn';
      node.textContent = '定期同步';
    }
  }

  function showPairing(message) {
    closeEvents();
    ui.sessionGeneration += 1;
    ui.snapshot = null;
    ui.banner = null;
    ui.conflict = null;
    ui.audit = null;
    ui.receiverSelection.clear();
    ui.mixerQueues.forEach(function (queue) { queue.coalescer.dispose(); });
    ui.mixerQueues.clear();
    ui.editingControl = null;
    renderBanner();
    ui.csrfToken = null;
    ui.principal = null;
    $('loadingView').hidden = true;
    $('pairingView').hidden = false;
    $('tabBar').hidden = true;
    $('workspace').hidden = true;
    $('principalPill').hidden = true;
    if (message) {
      var p = $('pairingMessage');
      p.hidden = false;
      p.textContent = message;
    }
    updateConnectionPill();
  }

  function showWorkspace() {
    $('loadingView').hidden = true;
    $('pairingView').hidden = true;
    $('tabBar').hidden = false;
    $('workspace').hidden = false;
    if (ui.principal) {
      var p = $('principalPill');
      p.hidden = false;
      p.textContent = ROLE_LABEL + (ui.principal.name ? ' · ' + ui.principal.name : '');
    }
  }

  function loadSnapshotAndConnect() {
    if (!ui.snapshot) {
      $('loadingView').hidden = false;
      $('pairingView').hidden = true;
      $('loadingText').textContent = '正在读取控制快照…';
    }
    return refreshSnapshot(false, true);
  }

  function applyFullSnapshot(snapshot) {
    if (ui.snapshot && snapshot.serverEpoch === ui.snapshot.serverEpoch &&
        snapshot.lastEventId < ui.snapshot.lastEventId) return false;
    ui.snapshot = snapshot;
    if (snapshot.csrfToken) ui.csrfToken = snapshot.csrfToken;
    if (snapshot.principal) ui.principal = snapshot.principal;
    var senders = snapshot.senders || [];
    if (!ui.selectedSenderId || !senders.some(function (s) { return s.senderId === ui.selectedSenderId; })) {
      ui.selectedSenderId = senders.length ? senders[0].senderId : null;
    }
    var mixerSenders = senders.filter(canShowMixer);
    if (!ui.mixerSenderId || !mixerSenders.some(function (s) { return s.senderId === ui.mixerSenderId; })) {
      ui.mixerSenderId = mixerSenders.length ? mixerSenders[0].senderId : null;
    }
    return true;
  }

  var snapshotRequest = 0;
  var appliedSnapshotRequest = 0;
  function refreshSnapshot(forceRefresh, reconnect) {
    var request = ++snapshotRequest;
    var generation = ui.sessionGeneration;
    var path = forceRefresh ? '/api/v1/refresh' : '/api/v1/snapshot';
    var opts = forceRefresh ? { method: 'POST', body: {} } : {};
    return api(path, opts).then(function (res) {
      if (generation !== ui.sessionGeneration || request < appliedSnapshotRequest) return false;
      if (res.status === 401) {
        var revoked = res.body && res.body.code === 'device_revoked';
        showPairing(revoked ? '此设备凭据已被吊销，请重新发起配对。' : '尚未配对或会话已失效，请发起设备配对。');
        return false;
      }
      if (!res.ok || !res.body || !Array.isArray(res.body.senders)) {
        throw new Error((res.body && res.body.message) || 'HTTP ' + res.status);
      }
      var previousEpoch = ui.snapshot && ui.snapshot.serverEpoch;
      var changedEpoch = previousEpoch && previousEpoch !== res.body.serverEpoch;
      if (changedEpoch) ui.conflict = null;
      if (applyFullSnapshot(res.body)) appliedSnapshotRequest = request;
      if (ui.banner && ui.banner.connectionError) ui.banner = null;
      showWorkspace();
      if (reconnect || !ui.eventSource || changedEpoch) {
        connectEvents(ui.snapshot.lastEventId, ui.snapshot.serverEpoch);
      }
      renderAll();
      return true;
    }).catch(function (err) {
      if (generation !== ui.sessionGeneration || request < appliedSnapshotRequest) return false;
      if (!ui.snapshot) $('loadingText').textContent = '读取快照失败：' + err.message;
      ui.banner = { title: '未能同步中枢状态', message: err.message, isError: true, connectionError: true };
      renderBanner();
      if (ui.snapshot || reconnect) startPollingFallback();
      return false;
    });
  }

  function connectEvents(afterId, epoch) {
    closeEvents();
    if (typeof window.EventSource !== 'function') {
      ui.sseReconnecting = false;
      updateConnectionPill();
      startPollingFallback();
      return;
    }
    var url = '/api/v1/events?lastEventId=' + encodeURIComponent(String(afterId || 0)) +
      '&epoch=' + encodeURIComponent(epoch || (ui.snapshot && ui.snapshot.serverEpoch) || '');
    var es = new window.EventSource(url);
    ui.eventSource = es;
    es.onopen = function () {
      if (ui.eventSource !== es) return;
      stopPollingFallback();
      ui.sseConnected = true;
      ui.sseReconnecting = false;
      renderBanner();
      updateConnectionPill();
    };
    es.onerror = function () {
      if (ui.eventSource !== es) return;
      ui.sseConnected = false;
      ui.sseReconnecting = true;
      updateConnectionPill();
      if (es.readyState === window.EventSource.CLOSED) {
        closeEvents();
      }
      startPollingFallback();
      renderBanner();
    };
    es.onmessage = function (event) {
      if (ui.eventSource !== es) return;
      var msg;
      try { msg = JSON.parse(event.data); } catch (_) { return; }
      if (msg.type === 'resync_required') {
        resyncFromServer();
        return;
      }
      if (!ui.snapshot) return;
      var result = applyHubEvent(ui.snapshot, msg);
      if (result.resyncRequired) { resyncFromServer(); return; }
      ui.snapshot = result.snapshot;
      if (result.conflictFromJob) {
        ui.conflict = result.conflictFromJob;
        ui.conflict.newSenderId = ui.conflict.newSenderId || ui.selectedSenderId;
      }
      if (msg.type === 'device.revoked' || msg.type === 'sender.offline' || msg.type === 'device.paired') {
        refreshSnapshot(false);
        return;
      }
      renderAll();
    };
  }

  var pollTimer = null;
  function startPollingFallback() {
    if (pollTimer) return;
    pollTimer = setInterval(function () {
      if (document.visibilityState !== 'hidden') refreshSnapshot(false);
    }, 5000);
  }

  function stopPollingFallback() {
    clearInterval(pollTimer);
    pollTimer = null;
  }

  function closeEvents() {
    stopPollingFallback();
    if (ui.eventSource) {
      var old = ui.eventSource;
      ui.eventSource = null;
      try { old.close(); } catch (_) {}
    }
    ui.sseConnected = false;
    ui.sseReconnecting = false;
  }

  function resyncFromServer() {
    closeEvents();
    refreshSnapshot(false, true);
  }

  function buildEnvelope(params) {
    var payload = Object.assign({}, params.payload || {});
    if (params.senderId && !payload.senderId) payload.senderId = params.senderId;
    if (params.receiverKey && !payload.receiverKey && params.action !== 'sender.set_volume') payload.receiverKey = params.receiverKey;
    return {
      protocolVersion: 1,
      requestId: newRequestId(),
      clientId: getClientId(),
      deviceId: ui.principal.deviceId,
      senderId: params.senderId || undefined,
      receiverKey: params.receiverKey || undefined,
      action: params.action,
      expectedRevision: typeof params.expectedRevision === 'number' ? params.expectedRevision : undefined,
      fencingToken: typeof params.fencingToken === 'number' ? params.fencingToken : undefined,
      payload: payload,
      deadline: new Date(Date.now() + 45000).toISOString()
    };
  }

  function executeCommand(params) {
    if (!ui.principal || !ui.snapshot) return Promise.resolve();
    var env = buildEnvelope(params);
    var label = ACTION_LABELS[params.action] || params.action;
    var generation = ui.sessionGeneration;
    showBanner('正在发送命令', label + ' 已提交请求；长任务在发送端确认后才会显示成功。', false);

    var controller = new AbortController();
    var timer = setTimeout(function () { controller.abort(); }, 25000);
    return api('/api/v1/commands', { method: 'POST', body: env, signal: controller.signal })
      .then(function (res) {
        clearTimeout(timer);
        if (generation !== ui.sessionGeneration) return;
        var body = res.body || {};
        if (res.status === 401) {
          showPairing('凭据已失效，请重新配对。');
          return body;
        }
        if (res.status === 202) {
          ui.banner = { title: label, message: '已加入队列，等待发送端确认。', isError: false, jobId: body.jobId };
          if (body.job && ui.snapshot) ui.snapshot.jobs = upsertBy(ui.snapshot.jobs, body.job, 'jobId');
          if (ui.conflict && ui.conflict.retrySenderId === params.senderId &&
              ui.conflict.retryReceiverKey === params.receiverKey) ui.conflict = null;
          renderAll();
          setTimeout(function () { refreshSnapshot(false); }, 500);
          return body;
        }
        if (res.ok && res.status === 200) {
          if (body.sender) ui.snapshot.senders = upsertBy(ui.snapshot.senders, body.sender, 'senderId');
          if (body.mixer) ui.snapshot.mixers = upsertBy(ui.snapshot.mixers, body.mixer, 'senderId');
          ui.banner = null;
          renderBanner();
          renderAll();
          setTimeout(function () { refreshSnapshot(false); }, 300);
          return body;
        }
        if (res.status === 409) {
          handleConflict(res, params, body);
          return body;
        }
        var code = (body.error && body.error.code) || body.code || ('http_' + res.status);
        var msg = (body.error && body.error.message) || body.message || ('操作失败（HTTP ' + res.status + '）');
        showBanner(code === 'forbidden' ? '请求被拒绝' : '操作未完成（' + code + '）', msg, true);
        refreshSnapshot(false);
        return body;
      })
      .catch(function (err) {
        clearTimeout(timer);
        if (generation !== ui.sessionGeneration) return;
        showBanner('网络超时或中断，正在核对结果', '请求未确认返回不代表未执行。正在通过 requestId 查询并刷新快照…', true);
        renderAll();
        return reconcileAfterTimeout(env.requestId);
      });
  }

  function handleConflict(res, params, body) {
    if (body.snapshot && (!ui.snapshot || body.snapshot.serverEpoch === ui.snapshot.serverEpoch)) {
      var csrf = ui.csrfToken;
      var principal = ui.principal;
      applyFullSnapshot(body.snapshot);
      ui.csrfToken = csrf;
      ui.principal = principal;
    }
    var code = (body.error && body.error.code) || body.code || 'conflict';
    var msg = (body.error && body.error.message) || body.message || '命令发生冲突。';
    if (!['OccupiedConflict', 'revision_conflict', 'stale_fencing_token'].includes(code)) {
      showBanner('操作未完成', msg, true);
      renderAll();
      return;
    }
    var details = (body.error && body.error.details) || {};
    var retryAction = params.action === 'receiver.takeover' ? 'sender.connect' : params.action;
    var retryPayload = Object.assign({}, params.payload || {});
    delete retryPayload.force;
    var receiver = findReceiver((body.error && body.error.details && body.error.details.receiverKey) || params.receiverKey);
    ui.conflict = {
      code: code,
      title: code === 'OccupiedConflict' ? '播放占用冲突' : code === 'revision_conflict' ? '状态版本冲突' : '状态已变化',
      message: msg,
      ownerSenderId: details.ownerSenderId || (receiver && receiver.ownerSenderId) || null,
      receiverKey: details.receiverKey || params.receiverKey || null,
      newSenderId: params.action === 'receiver.takeover' ? params.senderId : (params.senderId || ui.selectedSenderId),
      retryAction: retryAction,
      retrySenderId: params.action === 'receiver.takeover' ? (params.payload && params.payload.senderId) || params.senderId : params.senderId,
      retryReceiverKey: details.receiverKey || params.receiverKey || (params.payload && params.payload.receiverKey) || null,
      retryPayload: retryPayload,
      fencingToken: details.fencingToken
    };
    showBanner('命令未执行：' + code, msg, true);
    renderAll();
  }

  function reconcileAfterTimeout(requestId) {
    var query = '/api/v1/requests/' + encodeURIComponent(requestId);
    var generation = ui.sessionGeneration;
    return api(query).then(function (res) {
      if (generation !== ui.sessionGeneration) return;
      if (res.status === 401) { showPairing('凭据已失效，请重新配对。'); return; }
      if (res.ok && res.body && res.body.jobId) {
        showBanner('已找回原命令', '可在总览查看该任务的状态。', false);
      }
      return refreshSnapshot(false);
    }).catch(function () {
      showBanner('暂时无法核对', '请手动点击「刷新全部状态」确认音箱状态后再重试。', true);
    });
  }

  function findReceiver(key) {
    if (!key || !ui.snapshot || !ui.snapshot.receivers) return null;
    return ui.snapshot.receivers.find(function (r) { return r.receiverKey === key; }) || null;
  }

  function getSender(id) {
    if (!ui.snapshot || !ui.snapshot.senders) return null;
    return ui.snapshot.senders.find(function (s) { return s.senderId === id; }) || null;
  }

  function getMixer(senderId) {
    if (!ui.snapshot || !ui.snapshot.mixers || !senderId) return null;
    return ui.snapshot.mixers.find(function (m) { return m.senderId === senderId; }) || null;
  }

  function switchTab(name) {
    if (ui.activeTab !== name) ui.editingControl = null;
    ui.activeTab = name;
    var buttons = document.querySelectorAll('.tab-btn[data-tab]');
    Array.prototype.forEach.call(buttons, function (b) {
      var active = b.getAttribute('data-tab') === name;
      b.classList.toggle('is-active', active);
      b.setAttribute('aria-selected', active ? 'true' : 'false');
    });
    ['overview', 'senders', 'mixer', 'devices'].forEach(function (key) {
      $('tab-' + key).hidden = key !== name;
    });
    renderAll();
    if (name === 'devices') loadAudit();
  }

  function renderAll() {
    if (ui.banner && ui.banner.jobId && ui.snapshot) {
      var job = (ui.snapshot.jobs || []).find(function (j) { return j.jobId === ui.banner.jobId; });
      if (job && jobIsTerminal(job.state)) {
        ui.banner.message = (job.error && job.error.message) || (JOB_STATE_LABELS[job.state] || job.state);
        ui.banner.isError = job.state === 'Failed';
      }
    }
    renderBanner();
    updateConnectionPill();
    if (!ui.snapshot) return;
    renderConflict();
    renderTabVisibility();
    if (ui.activeTab === 'overview') renderOverview();
    if (ui.activeTab === 'senders' && !ui.editingControl) renderSenderDetail();
    if (ui.activeTab === 'mixer' && !ui.editingControl) renderMixer();
    if (ui.activeTab === 'devices') renderDevices();
  }

  function renderTabVisibility() {
    ['overview', 'senders', 'mixer', 'devices'].forEach(function (key) {
      $('tab-' + key).hidden = ui.activeTab !== key;
    });
  }

  function renderConflict() {
    var box = $('conflictPanel');
    if (!ui.conflict) { box.hidden = true; return; }
    box.hidden = false;
    var c = ui.conflict;
    $('conflictTitle').textContent = c.title || '控制冲突';
    $('conflictMessage').textContent = c.message || '';
    $('conflictOwner').hidden = c.code !== 'OccupiedConflict';
    $('conflictOwner').textContent = '当前占用者 / ownerSenderId：' + (c.ownerSenderId || '未知或未接入中枢的第三方') +
      (c.receiverKey ? ' · 接收端：' + c.receiverKey : '');
    var retryPlan = buildRetryPlan(c, null);
    var retryBtn = $('conflictRetryBtn');
    retryBtn.hidden = !retryPlan || !retryPlan.action || retryPlan.action === 'receiver.takeover';
    var sender = getSender(c.newSenderId);
    var canTake = c.code === 'OccupiedConflict' && canTakeover(ui.principal) && Boolean(c.receiverKey) &&
      sender && sender.online && sender.capabilities && sender.capabilities.takeover;
    var takeBtn = $('conflictTakeoverBtn');
    takeBtn.hidden = !canTake;
    takeBtn.title = canTake ? '明确确认后强制接管该音箱' : '缺少明确的目标音箱';
    takeBtn.textContent = '申请强制接管';
  }

  function renderOverview() {
    var s = ui.snapshot;
    var senders = s.senders || [];
    var winCount = senders.filter(function (x) { return x.platform === 'windows'; }).length;
    var androidCount = senders.filter(function (x) { return x.platform === 'android'; }).length;
    var onlineCount = senders.filter(function (x) { return x.online; }).length;
    var activeJobs = (s.jobs || []).filter(function (j) { return jobIsActive(j.state); });

    var stats = clear($('overviewStats'));
    stats.appendChild(makeStat(String(winCount), 'Windows 发送端'));
    stats.appendChild(makeStat(String(androidCount), '安卓发送端'));
    stats.appendChild(makeStat(onlineCount + ' / ' + senders.length, '在线发送端'));
    stats.appendChild(makeStat(String(activeJobs.length), '进行中的任务'));

    var grid = clear($('senderGrid'));
    if (senders.length === 0) {
      grid.appendChild(el('div', 'empty-state', '尚未发现或注册发送端。Windows 本机启动后自动接入；安卓端请先在原生「本机中枢」页完成局域网配对。'));
    }
    senders.forEach(function (sender) {
      var card = el('article', 'sender-card');
      var head = el('div', 'sender-head');
      var titleWrap = el('div');
      titleWrap.appendChild(el('div', 'sender-name', sender.displayName));
      titleWrap.appendChild(el('div', 'muted small', sender.platform === 'android' ? 'Android 发送端' : 'Windows 发送端'));
      head.appendChild(titleWrap);
      head.appendChild(pill(sender.online ? '在线' : '离线', sender.online ? 'pill-ok' : 'pill-muted'));
      card.appendChild(head);

      var badges = el('div', 'badge-row');
      badges.appendChild(pill(sender.connectionState || 'Idle', 'pill-accent'));
      if (sender.capabilities && sender.capabilities.mixer) badges.appendChild(pill('混音器', 'pill-neutral'));
      if (sender.capabilities && sender.capabilities.liveLatency) badges.appendChild(pill('支持平滑延迟', 'pill-neutral'));
      card.appendChild(badges);

      var leaseOwner = ownerForReceiver(s, sender.currentReceiver);
      var kv = el('dl', 'kv');
      addKv(kv, '当前 HomePod', sender.currentReceiverName || sender.currentReceiver || '未连接');
      addKv(kv, '当前控制者', leaseOwner || sender.controlOwner || sender.ownerSenderId || '无（中枢租约未指定）');
      addKv(kv, '音量', sender.volume === null || sender.volume === undefined ? '--' : sender.volume + '%');
      addKv(kv, '状态版本', String(sender.revision));
      card.appendChild(kv);

      if (sender.lastError) card.appendChild(el('div', 'job-error', sender.lastError));
      var senderJobs = (s.jobs || []).filter(function (j) { return j.senderId === sender.senderId && jobIsActive(j.state); });
      if (senderJobs.length) card.appendChild(el('div', 'small muted', '执行中：' + (ACTION_LABELS[senderJobs[0].action] || senderJobs[0].action) + '（' + senderJobs[0].state + '）'));

      var row = el('div', 'button-row');
      var detailBtn = el('button', 'btn btn-sm', '详情与控制');
      detailBtn.type = 'button';
      detailBtn.addEventListener('click', function () { ui.selectedSenderId = sender.senderId; switchTab('senders'); });
      row.appendChild(detailBtn);
      if (canShowMixer(sender)) {
        var mixBtn = el('button', 'btn btn-sm', '混音器');
        mixBtn.type = 'button';
        mixBtn.addEventListener('click', function () { ui.mixerSenderId = sender.senderId; switchTab('mixer'); });
        row.appendChild(mixBtn);
      }
      card.appendChild(row);
      grid.appendChild(card);
    });

    renderJobs();
    renderReceiversTable();
  }

  function makeStat(value, label) {
    var card = el('div', 'stat-card');
    card.appendChild(el('div', 'stat-value', value));
    card.appendChild(el('div', 'stat-label', label));
    return card;
  }

  function addKv(dl, key, value) {
    dl.appendChild(el('dt', null, key));
    dl.appendChild(el('dd', null, value));
  }

  function ownerForReceiver(snapshot, receiverKey) {
    if (!receiverKey || !snapshot.receivers) return null;
    var r = snapshot.receivers.find(function (x) { return x.receiverKey === receiverKey; });
    return r ? r.ownerSenderId : null;
  }

  function renderJobs() {
    var rootNode = clear($('jobsList'));
    var jobs = (ui.snapshot.jobs || []).filter(function (j) {
      return ui.jobFilter === 'active' ? jobIsActive(j.state) : true;
    });
    document.querySelectorAll('[data-job-filter]').forEach(function (b) {
      b.classList.toggle('is-active', b.getAttribute('data-job-filter') === ui.jobFilter);
    });
    if (!jobs.length) {
      rootNode.appendChild(el('div', 'empty-state', ui.jobFilter === 'active' ? '当前没有正在执行的任务。' : '暂无任务记录。'));
      return;
    }
    jobs.slice(0, 30).forEach(function (job) {
      var row = el('div', 'job-row');
      var main = el('div', 'job-main');
      var title = el('div', 'job-title');
      title.appendChild(el('span', null, ACTION_LABELS[job.action] || job.action));
      var kind = job.state === 'Succeeded' ? 'pill-ok' : job.state === 'Failed' ? 'pill-danger' : job.state === 'Running' ? 'pill-accent' : 'pill-neutral';
      title.appendChild(pill(JOB_STATE_LABELS[job.state] || job.state, kind));
      if (job.state === 'Superseded' && job.supersededBy) title.appendChild(el('span', 'small muted', '替代任务 ' + job.supersededBy.slice(-6)));
      main.appendChild(title);
      var meta = job.target || job.senderId || '';
      main.appendChild(el('div', 'small muted', meta + ' · 更新于 ' + formatTime(job.updatedAt)));
      if (typeof job.progress === 'number' && !jobIsTerminal(job.state)) {
        var bar = el('progress');
        bar.max = 1;
        bar.value = Math.max(0, Math.min(1, job.progress));
        main.appendChild(bar);
      }
      if (job.error) main.appendChild(el('div', 'job-error', '[' + job.error.code + '] ' + job.error.message));
      row.appendChild(main);

      if (jobIsActive(job.state)) {
        var cancelBtn = el('button', 'btn btn-sm', '取消任务');
        cancelBtn.type = 'button';
        cancelBtn.addEventListener('click', function () { cancelJob(job.jobId); });
        row.appendChild(cancelBtn);
      } else if (job.state === 'Failed' && job.error && job.error.code === 'OccupiedConflict') {
        var conflictBtn = el('button', 'btn btn-sm', '处理冲突');
        conflictBtn.type = 'button';
        conflictBtn.addEventListener('click', function () {
          ui.conflict = extractOccupiedConflict({ type: 'job.terminal', payload: { job: job } });
          ui.conflict.newSenderId = job.senderId || ui.selectedSenderId;
          renderConflict();
          window.scrollTo({ top: 0, behavior: 'smooth' });
        });
        row.appendChild(conflictBtn);
      }
      rootNode.appendChild(row);
    });
  }

  function renderReceiversTable() {
    var body = clear($('receiversTableBody'));
    var senders = ui.snapshot.senders || [];
    var receivers = (ui.snapshot.receivers || []).filter(function (r) {
      return senders.some(function (sender) {
        return !sender.receiverKeys || sender.receiverKeys.includes(r.receiverKey);
      });
    });
    if (!receivers.length) {
      var tr0 = el('tr');
      var td0 = el('td', 'muted', '未发现接收端');
      td0.colSpan = 4;
      tr0.appendChild(td0);
      body.appendChild(tr0);
      return;
    }
    receivers.forEach(function (r) {
      var tr = el('tr');
      var nameTd = el('td');
      nameTd.appendChild(el('div', null, r.displayName));
      if (r.stereoGroupId) nameTd.appendChild(el('div', 'small muted', '立体声组：' + r.stereoGroupId));
      tr.appendChild(nameTd);
      tr.appendChild(el('td', null, r.occupied ? (r.busy ? '占用（Busy）' : '播放占用中') : '空闲'));
      tr.appendChild(el('td', null, r.ownerSenderId || '未由中枢记录所有者'));
      var leaseInfo = r.fencingToken !== null && r.fencingToken !== undefined
        ? 'token ' + r.fencingToken + (r.expiresAt ? ' · 至 ' + formatTime(r.expiresAt) : '')
        : '--';
      tr.appendChild(el('td', 'small', leaseInfo));
      body.appendChild(tr);
    });
  }

  function renderSenderDetail() {
    var rootNode = clear($('senderDetailRoot'));
    var senders = (ui.snapshot && ui.snapshot.senders) || [];
    if (!senders.length) {
      rootNode.appendChild(el('div', 'empty-state', '暂无发送端。请确认 Windows 发送端已启动，安卓端已在原生中枢页配对并上线。'));
      return;
    }
    var picker = el('div', 'chip-row');
    senders.forEach(function (s) {
      var b = el('button', 'chip' + (s.senderId === ui.selectedSenderId ? ' is-active' : ''), s.displayName + (s.online ? '' : '（离线）'));
      b.type = 'button';
      b.addEventListener('click', function () { ui.selectedSenderId = s.senderId; renderSenderDetail(); });
      picker.appendChild(b);
    });
    rootNode.appendChild(picker);

    var sender = getSender(ui.selectedSenderId) || senders[0];
    ui.selectedSenderId = sender.senderId;
    var card = el('div', 'detail-card');
    var head = el('div', 'sender-head');
    head.appendChild(el('h3', null, sender.displayName + '（' + sender.platform + '）'));
    head.appendChild(pill(sender.online ? '在线' : '离线', sender.online ? 'pill-ok' : 'pill-muted'));
    card.appendChild(head);

    var caps = el('div', 'badge-row');
    Object.keys(CAP_LABELS).forEach(function (k) {
      var supported = sender.capabilities && sender.capabilities[k] === true;
      caps.appendChild(pill(CAP_LABELS[k] + '：' + (supported ? '支持' : '不支持'), supported ? 'pill-ok' : 'pill-muted'));
    });
    card.appendChild(caps);

    var kv = el('dl', 'kv');
    addKv(kv, '当前状态', sender.connectionState);
    addKv(kv, '当前 HomePod', sender.currentReceiverName || sender.currentReceiver || '未连接');
    addKv(kv, '会话 ID', sender.currentSessionId || '--');
    addKv(kv, '状态 revision', String(sender.revision));
    addKv(kv, 'senderId', sender.senderId);
    card.appendChild(kv);
    if (sender.lastError) card.appendChild(el('div', 'job-error', '最近错误：' + sender.lastError));

    var canControl = Boolean(ui.principal);

    var grid = el('div', 'control-grid');
    var connBox = el('div', 'control-box');
    connBox.appendChild(el('h3', null, '连接与断开'));
    var select = el('select');
    select.id = 'connectReceiverSelect';
    var receivers = (ui.snapshot.receivers || []).filter(function (r) {
      return !sender.receiverKeys || sender.receiverKeys.includes(r.receiverKey);
    });
    if (!receivers.length) {
      var opt0 = el('option', null, '暂无可用接收端');
      opt0.value = '';
      select.appendChild(opt0);
      select.disabled = true;
    } else {
      receivers.forEach(function (r) {
        var opt = el('option', null, r.displayName + (r.occupied ? '（占用中）' : '') + (r.stereoGroupId ? ' · 立体声' : ''));
        opt.value = r.receiverKey;
        select.appendChild(opt);
      });
      var preferred = ui.receiverSelection.get(sender.senderId) || sender.currentReceiver;
      if (receivers.some(function (r) { return r.receiverKey === preferred; })) select.value = preferred;
      select.addEventListener('change', function () { ui.receiverSelection.set(sender.senderId, select.value); });
      select.addEventListener('focus', function () { ui.editingControl = select; });
      select.addEventListener('blur', function () {
        if (ui.editingControl === select) ui.editingControl = null;
      });
    }
    var receiverLabel = el('label', 'field-label', '目标 HomePod / 立体声组');
    receiverLabel.htmlFor = select.id;
    connBox.appendChild(receiverLabel);
    connBox.appendChild(select);
    var cRow = el('div', 'button-row');
    var connectBtn = el('button', 'btn btn-primary', '连接');
    connectBtn.type = 'button';
    connectBtn.disabled = !canControl || !sender.online || !sender.capabilities || !sender.capabilities.connect || select.disabled;
    connectBtn.addEventListener('click', function () {
      var current = getSender(sender.senderId);
      var r = findReceiver(select.value);
      if (!r || !current || !current.online ||
          (current.receiverKeys && !current.receiverKeys.includes(r.receiverKey))) {
        showBanner('目标音箱已变化', '请重新选择当前发送端可用的音箱。', true);
        return;
      }
      executeCommand({
        action: 'sender.connect',
        senderId: sender.senderId,
        receiverKey: select.value,
        payload: { receiverKey: select.value },
        expectedRevision: current.revision,
        fencingToken: r && r.fencingToken
      });
    });
    var disconnectBtn = el('button', 'btn', '断开');
    disconnectBtn.type = 'button';
    disconnectBtn.disabled = !canControl || !sender.online || !sender.capabilities || !sender.capabilities.disconnect ||
      ['Idle', 'Disconnected', 'Offline'].includes(sender.connectionState);
    disconnectBtn.addEventListener('click', function () {
      var current = getSender(sender.senderId);
      if (current) executeCommand({ action: 'sender.disconnect', senderId: sender.senderId, expectedRevision: current.revision });
    });
    cRow.appendChild(connectBtn);
    cRow.appendChild(disconnectBtn);
    connBox.appendChild(cRow);
    grid.appendChild(connBox);

    var volBox = el('div', 'control-box');
    volBox.appendChild(el('h3', null, '输出音量'));
    var volValue = sender.volume === null || sender.volume === undefined ? 50 : sender.volume;
    var volLabel = el('div', 'channel-values');
    volLabel.appendChild(el('span', null, '已确认音量'));
    var volSpan = el('strong', null, sender.volume === null || sender.volume === undefined ? '--' : sender.volume + '%');
    volLabel.appendChild(volSpan);
    volBox.appendChild(volLabel);
    var volInput = el('input');
    volInput.type = 'range'; volInput.min = '0'; volInput.max = '100'; volInput.value = String(volValue);
    var previewText = el('div', 'small muted', '拖动预览，松开后发送至发送端确认。');
    volInput.setAttribute('aria-label', '输出音量');
    protectControl(volInput, 'pointerdown', ['pointerup', 'pointercancel', 'lostpointercapture']);
    volInput.addEventListener('input', function () { previewText.textContent = '本地预览：' + volInput.value + '%（尚未确认）'; });
    volInput.addEventListener('change', function () {
      var v = parseInt(volInput.value, 10);
      previewText.textContent = '已提交 ' + v + '%，等待发送端确认…';
      var current = getSender(sender.senderId);
      if (current) executeCommand({ action: 'sender.set_volume', senderId: sender.senderId, payload: { value: v }, expectedRevision: current.revision });
    });
    volInput.disabled = !canControl || !sender.online || !sender.capabilities || !sender.capabilities.volume ||
      (sender.platform === 'android' && sender.connectionState !== 'Streaming');
    volBox.appendChild(volInput);
    volBox.appendChild(previewText);
    grid.appendChild(volBox);

    if (canShowLiveLatency(sender)) {
      var latBox = el('div', 'control-box latency-control');
      latBox.appendChild(el('h3', null, '平滑延迟能力'));
      latBox.appendChild(el('p', 'small muted', '该 Windows 发送端报告当前支持平滑延迟。为避免绕过原生平滑调度器，网页端不直接下发延迟参数，请在 AirToss 原生面板调整。'));
      grid.appendChild(latBox);
    }

    card.appendChild(grid);
    rootNode.appendChild(card);
  }

  function protectControl(control, start, endEvents) {
    control.addEventListener(start, function () { ui.editingControl = control; });
    endEvents.forEach(function (event) {
      control.addEventListener(event, function () {
        setTimeout(function () {
          if (ui.editingControl !== control) return;
          ui.editingControl = null;
          if (ui.snapshot) renderAll();
        }, 0);
      });
    });
  }

  function mixerQueue(senderId) {
    var existing = ui.mixerQueues.get(senderId);
    if (existing) return existing;

    var drafts = new Map();
    var generation = ui.sessionGeneration;
    var pending = Promise.resolve();
    var queue = new MixerCoalescer(function (channelId, value) {
      return send('mixer.set_gain', { channelId: channelId, gain: value });
    }, { onSettled: clearDraft, onError: function (_, channelId) { clearDraft(channelId); } });

    function send(action, payload) {
      pending = pending.then(function () {
        if (generation !== ui.sessionGeneration) return;
        var mixer = getMixer(senderId);
        return executeCommand({ action: action, senderId: senderId, payload: payload, expectedRevision: mixer && mixer.revision });
      });
      return pending;
    }

    function clearDraft(channelId) {
      drafts.delete(channelId);
      if (ui.activeTab === 'mixer' && ui.mixerSenderId === senderId && !ui.editingControl) renderMixer();
    }

    var result = { coalescer: queue, drafts: drafts, send: send };
    ui.mixerQueues.set(senderId, result);
    return result;
  }

  function renderMixer() {
    var picker = clear($('mixerSenderPicker'));
    var rootNode = clear($('mixerRoot'));
    if (!ui.snapshot) return;
    var mixerSenders = (ui.snapshot.senders || []).filter(canShowMixer);
    if (!mixerSenders.length) {
      rootNode.appendChild(el('div', 'empty-state', '当前没有 capabilities.mixer = true 的发送端。安卓端不提供网页远程混音，因此不会显示混音控制。'));
      return;
    }
    mixerSenders.forEach(function (s) {
      var b = el('button', 'chip' + (s.senderId === ui.mixerSenderId ? ' is-active' : ''), s.displayName);
      b.type = 'button';
      b.addEventListener('click', function () { ui.mixerSenderId = s.senderId; renderMixer(); });
      picker.appendChild(b);
    });
    var sender = getSender(ui.mixerSenderId);
    if (!sender || !canShowMixer(sender)) {
      rootNode.appendChild(el('div', 'empty-state', '所选发送端不支持混音器。'));
      return;
    }
    var mixer = getMixer(sender.senderId);
    var card = el('div', 'mixer-card');
    var head = el('div', 'section-head');
    head.appendChild(el('h3', null, sender.displayName + ' · 通道混音'));
    head.appendChild(el('span', 'small muted', mixer ? '已确认 revision：' + mixer.revision : '等待混音器状态'));
    card.appendChild(head);
    var canControl = Boolean(ui.principal);

    var channelsWrap = el('div', 'mixer-channels');
    var channels = mixer ? mixer.channels : [];
    if (!channels.length) {
      channelsWrap.appendChild(el('div', 'empty-state', '当前没有混音通道。在 Windows 上打开正在输出音频的应用后，通道会出现在这里。'));
    }
    var queue = mixerQueue(sender.senderId);
    channels.forEach(function (ch) {
      var box = el('div', 'channel-card' + (ch.available ? '' : ' is-unavailable'));
      var chHead = el('div', 'channel-head');
      chHead.appendChild(el('strong', null, ch.displayName));
      chHead.appendChild(pill(ch.available ? '可用' : '不可用', ch.available ? 'pill-ok' : 'pill-warn'));
      box.appendChild(chHead);

      var values = el('div', 'channel-values');
      var hasDraft = queue.drafts.has(ch.channelId);
      var displayVal = Math.round(hasDraft ? queue.drafts.get(ch.channelId) : ch.gain);
      values.appendChild(el('span', null, '已确认 ' + Math.round(ch.gain) + '%'));
      var pendingValue = el('strong', null, (hasDraft ? '待确认 ' : '') + displayVal + '%');
      values.appendChild(pendingValue);
      box.appendChild(values);

      var range = el('input');
      range.type = 'range'; range.min = '0'; range.max = '100'; range.step = '1'; range.value = String(displayVal);
      range.setAttribute('aria-label', ch.displayName + ' 增益');
      range.disabled = !canControl || !ch.available || !sender.online;
      protectControl(range, 'pointerdown', ['pointerup', 'pointercancel', 'lostpointercapture']);
      range.addEventListener('input', function () {
        pendingValue.textContent = '预览 ' + range.value + '%';
      });
      range.addEventListener('change', function () {
        var value = Number(range.value);
        queue.drafts.set(ch.channelId, value);
        pendingValue.textContent = '待确认 ' + value + '%';
        checkbox.disabled = true;
        queue.coalescer.commit(ch.channelId, value);
      });
      box.appendChild(range);

      var label = el('label', 'mute-toggle');
      var checkbox = el('input');
      checkbox.type = 'checkbox';
      checkbox.checked = Boolean(ch.muted);
      checkbox.disabled = hasDraft || !canControl || !ch.available || !sender.online || !ch.supportedOperations.includes('mute');
      checkbox.addEventListener('change', function () {
        checkbox.disabled = true;
        queue.send('mixer.set_muted', { channelId: ch.channelId, muted: checkbox.checked });
      });
      label.appendChild(checkbox);
      label.appendChild(el('span', null, ch.supportedOperations.includes('mute') ? '静音此通道' : '不支持静音操作'));
      box.appendChild(label);

      if (!ch.available) box.appendChild(el('p', 'small muted', '通道不可用：应用未运行、未输出音频或已断开。'));
      channelsWrap.appendChild(box);
    });
    card.appendChild(channelsWrap);
    rootNode.appendChild(card);
  }

  function renderDevices() {
    if (!ui.snapshot) return;
    var isAdmin = canTakeover(ui.principal);
    $('devicePermissionNote').textContent = '所有已配对浏览器统一为管理员：可执行全部控制、强制接管、吊销任意设备凭据与查看审计。吊销立即生效，设备原始令牌从未写入数据库。';
    $('refreshAuditBtn').disabled = !isAdmin;
    $('refreshAuditBtn').title = '读取主机审计日志';

    var body = clear($('devicesTableBody'));
    var devices = ui.snapshot.devices || [];
    if (!devices.length) {
      var tr0 = el('tr');
      var td0 = el('td', 'muted', '暂无已配对设备记录');
      td0.colSpan = 4;
      tr0.appendChild(td0);
      body.appendChild(tr0);
    }
    devices.forEach(function (d) {
      var tr = el('tr');
      var devCell = el('td');
      devCell.appendChild(el('div', null, d.name + (ui.principal && d.deviceId === ui.principal.deviceId ? '（本机当前）' : '')));
      devCell.appendChild(el('div', 'mono muted', d.deviceId));
      tr.appendChild(devCell);
      tr.appendChild(el('td', null, formatTime(d.lastActivityAt)));
      tr.appendChild(el('td', null, d.revoked ? '已吊销' : '正常'));
      var opCell = el('td');
      if (isAdmin && !d.revoked) {
        var revokeBtn = el('button', 'btn btn-sm btn-danger', '吊销');
        revokeBtn.type = 'button';
        revokeBtn.addEventListener('click', function () {
          var warn = '确定吊销设备「' + d.name + '」的网页控制凭据？该设备将立即失去访问权限。';
          if (ui.principal && d.deviceId === ui.principal.deviceId) warn += '\n这是当前浏览器自身，吊销后你需要重新配对。';
          if (window.confirm(warn)) revokeDevice(d.deviceId);
        });
        opCell.appendChild(revokeBtn);
      } else {
        opCell.appendChild(el('span', 'small muted', '—'));
      }
      tr.appendChild(opCell);
      body.appendChild(tr);
    });

    var auditRoot = clear($('auditRoot'));
    if (!ui.audit) {
      auditRoot.appendChild(el('div', 'empty-state', '尚未加载审计记录，点击「刷新审计」读取。'));
    } else if (!ui.audit.length) {
      auditRoot.appendChild(el('div', 'empty-state', '暂无审计记录。'));
    } else {
      var wrap = el('div', 'table-wrap');
      var table = el('table', 'data-table audit-list');
      var tbody = el('tbody');
      ui.audit.forEach(function (a) {
        var tr = el('tr');
        tr.appendChild(el('td', 'small', formatTime(a.time)));
        tr.appendChild(el('td', 'mono small', a.deviceId));
        tr.appendChild(el('td', null, a.action));
        tr.appendChild(el('td', 'small', a.target));
        tr.appendChild(el('td', null, a.result + (a.errorCode ? ' / ' + a.errorCode : '')));
        tbody.appendChild(tr);
      });
      table.appendChild(tbody);
      wrap.appendChild(table);
      auditRoot.appendChild(wrap);
    }
  }

  function revokeDevice(deviceId) {
    return api('/api/v1/devices/' + encodeURIComponent(deviceId) + '/revoke', { method: 'POST', body: { confirm: true } })
      .then(function (res) {
        if (res.ok) {
          showBanner('凭据已吊销', '设备凭据已立即失效。', false);
          if (ui.principal && deviceId === ui.principal.deviceId) showPairing('本机凭据已吊销，请重新配对。');
          else refreshSnapshot(false);
        } else {
          var msg = (res.body && (res.body.message || (res.body.error && res.body.error.message))) || '吊销失败';
          showBanner('吊销失败', msg, true);
        }
      });
  }

  function cancelJob(jobId) {
    api('/api/v1/jobs/' + encodeURIComponent(jobId) + '/cancel', { method: 'POST', body: {} })
      .then(function (res) {
        if (!res.ok) {
          var msg = (res.body && (res.body.message || (res.body.error && res.body.error.message))) || '取消失败';
          showBanner('取消任务失败', msg, true);
        }
        refreshSnapshot(false);
      });
  }

  function loadAudit() {
    if (!canTakeover(ui.principal)) return;
    api('/api/v1/audit').then(function (res) {
      if (res.ok && res.body) { ui.audit = res.body.audit || []; if (ui.activeTab === 'devices') renderDevices(); }
    });
  }

  function requestPairing() {
    $('requestPairingBtn').disabled = true;
    var isMobile = /Mobile|Android/i.test(navigator.userAgent || '');
    return api('/api/v1/pairing/request', { method: 'POST', body: { deviceName: (isMobile ? '手机浏览器 ' : '电脑浏览器 ') + new Date().toLocaleDateString('zh-CN') } })
      .then(function (res) {
        $('requestPairingBtn').disabled = false;
        if (!res.ok) {
          var msg = (res.body && (res.body.message || (res.body.error && res.body.error.message))) || '配对请求失败';
          $('pairingMessage').hidden = false;
          $('pairingMessage').textContent = msg;
          return;
        }
        ui.pairing = res.body;
        $('pairingTicket').hidden = false;
        $('pairingIdText').textContent = res.body.pairingId;
        $('pairingCodeText').textContent = res.body.code;
        $('pairingExpiryText').textContent = '有效期至：' + formatTime(res.body.expiresAt) + '（过期后需重新发起请求）';
        $('pairingMessage').hidden = false;
        $('pairingMessage').textContent = '配对请求已创建，等待 Windows 主机确认。';
      })
      .catch(function () {
        $('requestPairingBtn').disabled = false;
        $('pairingMessage').hidden = false;
        $('pairingMessage').textContent = '网络请求失败，请确认 Wi-Fi 与中枢地址后重试。';
      });
  }

  function confirmPairing(pairingId, code) {
    var p = $('pairingMessage');
    p.hidden = false;
    if (!pairingId || !code) {
      p.textContent = '请输入配对请求编号和配对码。';
      return;
    }
    var buttons = ['confirmPairingBtn', 'manualConfirmPairingBtn', 'requestPairingBtn'].map($);
    if (buttons.some(function (button) { return button.disabled; })) return;
    buttons.forEach(function (button) { button.disabled = true; });
    return api('/api/v1/pairing/confirm', { method: 'POST', body: { pairingId: pairingId, code: code } })
      .then(function (res) {
        var body = res.body || {};
        if (res.status === 200 && body.csrfToken) {
          ui.csrfToken = body.csrfToken;
          ui.principal = { deviceId: body.deviceId, role: body.role, name: '' };
          $('pairingCodeText').textContent = '';
          $('pairingTicket').hidden = true;
          ui.pairing = null;
          $('manualPairingId').value = '';
          $('manualPairingCode').value = '';
          p.hidden = true;
          return loadSnapshotAndConnect();
        }
        var errorCode = body.code || (body.error && body.error.code);
        if (errorCode === 'pairing_pending_confirmation') {
          p.textContent = '配对码正确，但 Windows 主机尚未批准。请在「中枢 → 网页中枢配对确认」点击批准后重试。';
        } else {
          p.textContent = body.message || (body.error && body.error.message) || '配对失败，请核对配对码与有效期。';
        }
      })
      .catch(function () {
        p.textContent = '网络错误，配对确认未完成。';
      }).finally(function () {
        buttons.forEach(function (button) { button.disabled = false; });
      });
  }

  function bindStatic() {
    document.querySelectorAll('.tab-btn[data-tab]').forEach(function (b) {
      b.addEventListener('click', function () { switchTab(b.getAttribute('data-tab')); });
    });
    document.querySelectorAll('[data-job-filter]').forEach(function (b) {
      b.addEventListener('click', function () { ui.jobFilter = b.getAttribute('data-job-filter'); renderJobs(); });
    });
    $('globalAlertDismiss').addEventListener('click', function () { ui.banner = null; $('globalAlert').hidden = true; });
    $('refreshSnapshotBtn').addEventListener('click', function () { refreshSnapshot(true); });
    $('refreshDevicesBtn').addEventListener('click', function () { refreshSnapshot(false); });
    $('refreshAuditBtn').addEventListener('click', function () { loadAudit(); });

    $('requestPairingBtn').addEventListener('click', requestPairing);
    $('confirmPairingBtn').addEventListener('click', function () {
      if (!ui.pairing) return;
      confirmPairing(ui.pairing.pairingId, ui.pairing.code);
    });
    $('manualConfirmPairingBtn').addEventListener('click', function () {
      confirmPairing($('manualPairingId').value.trim(), $('manualPairingCode').value.trim().toUpperCase());
    });

    $('conflictDismissBtn').addEventListener('click', function () { ui.conflict = null; renderConflict(); });
    $('conflictRefreshBtn').addEventListener('click', function () { refreshSnapshot(true); });
    $('conflictRetryBtn').addEventListener('click', function () {
      if (!ui.conflict || !ui.snapshot) return;
      var freshSender = getSender(ui.conflict.retrySenderId);
      var entity = ui.conflict.retryAction && ui.conflict.retryAction.startsWith('mixer.')
        ? getMixer(ui.conflict.retrySenderId) : freshSender;
      var plan = buildRetryPlan(ui.conflict, entity && entity.revision);
      var receiver = plan && findReceiver(plan.receiverKey);
      if (receiver && plan.action === 'sender.connect') plan.fencingToken = receiver.fencingToken;
      if (!plan || !plan.senderId) { showBanner('无法重试', '缺少目标发送端，请先在发送端详情选择发送端。', true); return; }
      ui.conflict = null;
      renderConflict();
      executeCommand(plan);
    });
    $('conflictTakeoverBtn').addEventListener('click', function () {
      if (!ui.conflict) return;
      var senderId = ui.conflict.newSenderId || ui.selectedSenderId;
      if (!senderId) { showBanner('缺少发送端', '请先选择执行接管的发送端。', true); return; }
      var receiverKey = ui.conflict.receiverKey;
      var target = findReceiver(receiverKey);
      var label = target ? target.displayName : ui.conflict.receiverKey;
      if (!window.confirm('确定让发送端「' + senderId + '」强制接管「' + label + '」？当前播放可能被中断。')) return;
      ui.conflict = null;
      renderConflict();
      executeCommand({
        action: 'receiver.takeover',
        senderId: senderId,
        receiverKey: receiverKey,
        expectedRevision: target && target.revision
      });
    });

    window.addEventListener('pagehide', function () { closeEvents(); });
    window.addEventListener('pageshow', function (event) { if (event.persisted) loadSnapshotAndConnect(); });
    window.addEventListener('online', function () { if (ui.snapshot || $('pairingView').hidden) refreshSnapshot(false, true); });
    window.addEventListener('offline', function () {
      ui.banner = { title: '浏览器处于离线状态', message: '网络恢复后会重新同步。', isError: true, connectionError: true };
      renderBanner();
    });
  }

  bindStatic();
  loadSnapshotAndConnect();
})(typeof globalThis !== 'undefined' ? globalThis : this);
