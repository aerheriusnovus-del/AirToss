const STATUS_URL = "http://127.0.0.1:47891/status";
const POLL_MS = 1500;
const ACTIVE_POLL_MS = 500;
const MIN_POLL_MS = 400;
const MAX_DELAY_MS = 2000;
const ACTIVE_TRANSITION_STATES = new Set([
  "Transitioning",
  "Prefilling",
  "Reconfiguring",
  "Recovering",
  "Preparing",
  "Ramping",
  "Settling"
]);

const DEFAULT_PREFS = {
  enabled: true,
  autoFollow: true,
  manualOffsetMs: 0,
  manualDelayMs: 200,
  disabledHosts: {}
};

function createOfflineStatus(statusText = "未运行 AirToss") {
  return {
    online: false,
    active: false,
    status: statusText,
    device: "",
    latency_ms: 0,
    target_latency_ms: 0,
    calibrated_offset_ms: null,
    effective_delay_ms: null,
    last_stable_effective_ms: null,
    estimate_quality: "unknown",
    estimateQuality: "unknown",
    transition_id: null,
    transitionId: null,
    session_id: null,
    sessionId: null,
    state_revision: 0,
    latency: {
      targetMs: 0,
      effectiveDelayMs: null,
      lastStableEffectiveMs: null,
      estimateQuality: "unknown",
      transitionId: null,
      state: "Idle",
      progress: 0,
      sessionId: null,
      stateRevision: 0
    }
  };
}

const HOSTNAME_PATTERN = /^[a-z0-9_]([a-z0-9._-]*[a-z0-9_])?$/i;
const KNOWN_MESSAGE_TYPES = new Set(["get-state", "update-prefs", "nudge-offset"]);

let prefs = { ...DEFAULT_PREFS, disabledHosts: Object.create(null) };
let airtossStatus = createOfflineStatus("未检测到 AirToss");
let lastSessionId = null;
let lastGoodEffectiveMs = null;

const ports = new Map();
let pollTimer = null;
let currentPollPromise = null;
let hasPolled = false;
let prefsLoadPromise = null;

function isValidDisabledHostKey(value) {
  return typeof value === "string" &&
    value.length >= 1 &&
    value.length <= 253 &&
    !/[\s\u0000-\u001f\u007f]/.test(value) &&
    HOSTNAME_PATTERN.test(value);
}

function sanitizeDisabledHosts(input) {
  const clean = Object.create(null);
  if (!input || typeof input !== "object") return clean;
  for (const key of Object.keys(input)) {
    if (isValidDisabledHostKey(key) && input[key] === true) {
      clean[key] = true;
    }
  }
  return clean;
}

function isHostDisabled(disabledHosts, host) {
  return Boolean(
    disabledHosts &&
    typeof disabledHosts === "object" &&
    Object.hasOwn(disabledHosts, host) &&
    disabledHosts[host]
  );
}

function ensurePrefsLoaded() {
  if (!prefsLoadPromise) {
    prefsLoadPromise = (async () => {
      const saved = await chrome.storage.local.get(DEFAULT_PREFS);
      prefs = {
        enabled: Boolean(saved.enabled),
        autoFollow: Boolean(saved.autoFollow),
        manualOffsetMs: Number.isFinite(saved.manualOffsetMs) ? saved.manualOffsetMs : 0,
        manualDelayMs: Number.isFinite(saved.manualDelayMs) ? saved.manualDelayMs : 200,
        disabledHosts: sanitizeDisabledHosts(saved.disabledHosts)
      };
    })().catch((err) => {
      prefsLoadPromise = null;
      throw err;
    });
  }
  return prefsLoadPromise;
}

function clamp(v, min, max) {
  return Math.max(min, Math.min(max, Math.round(v)));
}

function finiteNumberOrNull(v) {
  if (v === null || v === undefined || v === "" || typeof v === "boolean") return null;
  const n = Number(v);
  return Number.isFinite(n) ? n : null;
}

function normalizeQuality(value) {
  return value === "estimated" || value === "stale" || value === "unknown" ? value : null;
}

function normalizeStatusPayload(data) {
  const raw = data.latency && typeof data.latency === "object" ? data.latency : null;
  const effectiveDelayMs = finiteNumberOrNull(
    raw && raw.effectiveDelayMs !== undefined ? raw.effectiveDelayMs : data.effective_delay_ms
  );
  const lastStableEffectiveMs = finiteNumberOrNull(
    raw && raw.lastStableEffectiveMs !== undefined ? raw.lastStableEffectiveMs : data.last_stable_effective_ms
  );
  const explicitQuality = normalizeQuality((raw?.estimateQuality !== undefined ? raw.estimateQuality : undefined) ?? data.estimate_quality);
  const quality = explicitQuality || (effectiveDelayMs !== null ? "estimated" : "unknown");
  const targetMs = finiteNumberOrNull(raw?.targetMs)
    ?? finiteNumberOrNull(data.target_latency_ms)
    ?? finiteNumberOrNull(data.latency_ms)
    ?? 0;
  const transitionId = raw?.transitionId ?? data.transition_id ?? null;
  const sessionId = raw?.sessionId ?? data.session_id ?? null;
  const stateRevision = finiteNumberOrNull(raw?.stateRevision ?? data.state_revision) ?? 0;
  const state = typeof raw?.state === "string" && raw.state
    ? raw.state
    : (data.active ? "Stable" : "Idle");
  const progress = finiteNumberOrNull(raw?.progress) ?? 0;

  return {
    online: true,
    active: Boolean(data.active),
    status: data.status || "就绪",
    device: data.device || "",
    latency_ms: Number(data.latency_ms) || 0,
    target_latency_ms: targetMs,
    calibrated_offset_ms: data.calibrated_offset_ms ?? null,
    effective_delay_ms: effectiveDelayMs,
    last_stable_effective_ms: lastStableEffectiveMs,
    estimate_quality: quality,
    estimateQuality: quality,
    transition_id: transitionId != null ? String(transitionId) : null,
    transitionId: transitionId != null ? String(transitionId) : null,
    session_id: sessionId != null ? String(sessionId) : null,
    sessionId: sessionId != null ? String(sessionId) : null,
    state_revision: stateRevision,
    latency: {
      targetMs,
      effectiveDelayMs,
      lastStableEffectiveMs,
      estimateQuality: quality,
      transitionId: transitionId != null ? String(transitionId) : null,
      state,
      progress,
      sessionId: sessionId != null ? String(sessionId) : null,
      stateRevision
    }
  };
}

function computeAutoFollowBaseDelayMs() {
  const lat = airtossStatus.latency || {};
  const quality = airtossStatus.estimateQuality || airtossStatus.estimate_quality || lat.estimateQuality;
  const effective = finiteNumberOrNull(airtossStatus.effective_delay_ms ?? lat.effectiveDelayMs);
  const lastStable = finiteNumberOrNull(airtossStatus.last_stable_effective_ms ?? lat.lastStableEffectiveMs);
  if (quality === "estimated" && effective !== null) return effective;
  if (lastStable !== null) return lastStable;
  if (lastGoodEffectiveMs !== null) return lastGoodEffectiveMs;
  return null;
}

function computeDelayForHost(host) {
  if (!prefs.enabled) return 0;
  if (host && isHostDisabled(prefs.disabledHosts, host)) return 0;
  if (prefs.autoFollow) {
    if (!airtossStatus.online || !airtossStatus.active) return 0;
    const base = computeAutoFollowBaseDelayMs();
    if (base === null) return 0;
    return clamp(base + prefs.manualOffsetMs, 0, MAX_DELAY_MS);
  }
  return clamp(prefs.manualDelayMs, 0, MAX_DELAY_MS);
}

function updateBadge() {
  const badgeDelay = prefs.enabled ? computeDelayForHost("") : 0;
  const text = badgeDelay > 0 ? String(badgeDelay) : "";
  chrome.action.setBadgeText({ text });
  chrome.action.setBadgeBackgroundColor({ color: badgeDelay > 0 ? "#2FAE94" : "#6B7280" });
}

function pushStateToPort(port, meta) {
  try {
    port.postMessage({
      type: "state",
      delayMs: computeDelayForHost(meta.host),
      prefs,
      airtoss: airtossStatus
    });
  } catch {
    ports.delete(port);
  }
}

function broadcastState() {
  updateBadge();
  for (const [port, meta] of ports.entries()) {
    pushStateToPort(port, meta);
  }
}

async function pollAirToss() {
  if (currentPollPromise) return currentPollPromise;
  currentPollPromise = (async () => {
    try {
      await ensurePrefsLoaded();
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), 900);
      try {
        const resp = await fetch(STATUS_URL, { cache: "no-store", signal: controller.signal });
        if (!resp.ok) throw new Error("HTTP " + resp.status);
        const data = await resp.json();
        const next = normalizeStatusPayload(data);
        if (next.sessionId && next.sessionId !== lastSessionId) {
          lastGoodEffectiveMs = null;
        }
        if (next.sessionId) lastSessionId = next.sessionId;
        if (next.active && next.estimateQuality === "estimated" && next.latency.effectiveDelayMs !== null) {
          lastGoodEffectiveMs = next.latency.effectiveDelayMs;
        }
        airtossStatus = next;
      } finally {
        clearTimeout(timer);
      }
    } catch {
      airtossStatus = createOfflineStatus();
    } finally {
      hasPolled = true;
      currentPollPromise = null;
      broadcastState();
      if (ports.size > 0 && pollTimer !== null) {
        scheduleNextPoll();
      }
    }
  })();
  return currentPollPromise;
}

function getPollIntervalMs() {
  if (
    airtossStatus.online &&
    airtossStatus.active &&
    ACTIVE_TRANSITION_STATES.has(airtossStatus.latency?.state)
  ) {
    return Math.max(MIN_POLL_MS, ACTIVE_POLL_MS);
  }
  return POLL_MS;
}

function scheduleNextPoll() {
  if (pollTimer !== null) {
    clearTimeout(pollTimer);
    pollTimer = null;
  }
  if (ports.size === 0) return;
  pollTimer = setTimeout(async () => {
    pollTimer = null;
    if (ports.size === 0) return;
    await pollAirToss();
    if (ports.size > 0 && pollTimer === null) {
      scheduleNextPoll();
    }
  }, getPollIntervalMs());
}

function stopPolling() {
  if (pollTimer !== null) {
    clearTimeout(pollTimer);
    pollTimer = null;
  }
}

function ensurePolling() {
  if (ports.size === 0) {
    stopPolling();
    return;
  }
  if (pollTimer === null) {
    scheduleNextPoll();
  }
}

function summarizeTabTelemetry(tabId) {
  let pageConnected = false;
  let mediaCount = 0;
  let activeCount = 0;
  let framesDrawn = 0;
  let drmBlocked = false;
  let kind = "";

  for (const [port, meta] of ports.entries()) {
    if (Number.isInteger(tabId) && port.sender?.tab?.id !== tabId) continue;
    pageConnected = true;
    mediaCount += meta.mediaCount || 0;
    activeCount += meta.activeCount || 0;
    framesDrawn += meta.framesDrawn || 0;
    if (meta.drmBlocked) drmBlocked = true;
    if (!kind && meta.kind) kind = meta.kind;
  }

  return { pageConnected, mediaCount, activeCount, framesDrawn, drmBlocked, kind };
}

chrome.runtime.onInstalled.addListener(async () => {
  try {
    await ensurePrefsLoaded();
    await pollAirToss();
  } catch {}
});

chrome.runtime.onStartup.addListener(async () => {
  try {
    await ensurePrefsLoaded();
    await pollAirToss();
  } catch {}
});

chrome.runtime.onConnect.addListener((port) => {
  if (port.name !== "airtoss-video") return;

  const meta = {
    host: "",
    mediaCount: 0,
    activeCount: 0,
    framesDrawn: 0,
    kind: "",
    drmBlocked: false
  };
  ports.set(port, meta);

  // Attach listeners synchronously before any await so the initial "hello" message is never missed.
  port.onMessage.addListener((msg) => {
    if (msg?.type === "hello") {
      meta.host = typeof msg.host === "string" ? msg.host : "";
      meta.mediaCount = Number(msg.mediaCount) || 0;
      meta.activeCount = Number(msg.activeCount) || 0;
      meta.framesDrawn = Number(msg.framesDrawn) || 0;
      meta.kind = typeof msg.kind === "string" ? msg.kind : "";
      meta.drmBlocked = Boolean(msg.drmBlocked);
      ensurePrefsLoaded().then(async () => {
        if (!hasPolled) await pollAirToss();
        if (ports.has(port)) pushStateToPort(port, meta);
      }).catch(() => {});
    } else if (msg?.type === "telemetry") {
      meta.mediaCount = Number(msg.mediaCount) || 0;
      meta.activeCount = Number(msg.activeCount) || 0;
      meta.framesDrawn = Number(msg.framesDrawn) || 0;
      meta.kind = typeof msg.kind === "string" ? msg.kind : meta.kind;
      meta.drmBlocked = Boolean(msg.drmBlocked);
    } else if (msg?.type === "drm-status") {
      meta.drmBlocked = Boolean(msg.blocked);
    }
  });

  port.onDisconnect.addListener(() => {
    ports.delete(port);
    ensurePolling();
  });

  ensurePrefsLoaded().then(async () => {
    if (!hasPolled) await pollAirToss();
    if (ports.has(port)) {
      pushStateToPort(port, meta);
      ensurePolling();
    }
  }).catch(() => {});
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (!msg || typeof msg.type !== "string" || !KNOWN_MESSAGE_TYPES.has(msg.type)) {
    try {
      sendResponse({ error: "unknown_message" });
    } catch {}
    return false;
  }

  let responded = false;
  const respond = (payload) => {
    if (responded) return;
    responded = true;
    sendResponse(payload);
  };

  (async () => {
    await ensurePrefsLoaded();
    if (msg.type === "get-state") {
      await pollAirToss();
      const host = typeof msg.host === "string" ? msg.host : "";
      const telemetry = summarizeTabTelemetry(msg.tabId);
      respond({
        prefs,
        airtoss: airtossStatus,
        delayMs: computeDelayForHost(host),
        ...telemetry
      });
      return;
    }

    if (msg.type === "update-prefs") {
      const next = msg.prefs || {};
      if (typeof next.enabled === "boolean") prefs.enabled = next.enabled;
      if (typeof next.autoFollow === "boolean") prefs.autoFollow = next.autoFollow;
      if (Number.isFinite(next.manualOffsetMs)) prefs.manualOffsetMs = clamp(next.manualOffsetMs, -300, 500);
      if (Number.isFinite(next.manualDelayMs)) prefs.manualDelayMs = clamp(next.manualDelayMs, 0, MAX_DELAY_MS);
      if (next.disabledHosts && typeof next.disabledHosts === "object") {
        prefs.disabledHosts = sanitizeDisabledHosts(next.disabledHosts);
      }
      await chrome.storage.local.set(prefs);
      broadcastState();
      const host = typeof msg.host === "string" ? msg.host : "";
      respond({ prefs, airtoss: airtossStatus, delayMs: computeDelayForHost(host) });
      return;
    }

    if (msg.type === "nudge-offset") {
      const delta = Number(msg.delta) || 0;
      if (prefs.autoFollow) {
        prefs.manualOffsetMs = clamp(prefs.manualOffsetMs + delta, -300, 500);
      } else {
        prefs.manualDelayMs = clamp(prefs.manualDelayMs + delta, 0, MAX_DELAY_MS);
      }
      await chrome.storage.local.set(prefs);
      broadcastState();
      const host = typeof msg.host === "string" ? msg.host : "";
      respond({ delayMs: computeDelayForHost(host), prefs });
    }
  })().catch((err) => {
    try {
      respond({ error: String((err && err.message) || err) });
    } catch {}
  });
  return true;
});
