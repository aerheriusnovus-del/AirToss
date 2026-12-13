const STATUS_URL = "http://127.0.0.1:47891/status";
const POLL_MS = 1500;

const DEFAULT_PREFS = {
  enabled: true,
  autoFollow: true,
  manualOffsetMs: 0,
  manualDelayMs: 200,
  disabledHosts: {}
};

let prefs = { ...DEFAULT_PREFS, disabledHosts: {} };
let winpodStatus = {
  online: false,
  active: false,
  status: "未检测到 WinPod",
  device: "",
  latency_ms: 0,
  calibrated_offset_ms: null,
  effective_delay_ms: 0
};

const ports = new Map();
let pollTimer = null;
let pollInFlight = false;
let prefsLoaded = false;

async function loadPrefs() {
  if (prefsLoaded) return;
  const saved = await chrome.storage.local.get(DEFAULT_PREFS);
  prefs = {
    enabled: Boolean(saved.enabled),
    autoFollow: Boolean(saved.autoFollow),
    manualOffsetMs: Number.isFinite(saved.manualOffsetMs) ? saved.manualOffsetMs : 0,
    manualDelayMs: Number.isFinite(saved.manualDelayMs) ? saved.manualDelayMs : 200,
    disabledHosts: saved.disabledHosts && typeof saved.disabledHosts === "object" ? saved.disabledHosts : {}
  };
  prefsLoaded = true;
}

function clamp(v, min, max) {
  return Math.max(min, Math.min(max, Math.round(v)));
}

function computeDelayForHost(host) {
  if (!prefs.enabled) return 0;
  if (host && prefs.disabledHosts[host]) return 0;
  if (prefs.autoFollow) {
    if (!winpodStatus.online || !winpodStatus.active) return 0;
    const base = winpodStatus.effective_delay_ms ?? 0;
    return clamp(base + prefs.manualOffsetMs, 0, 800);
  }
  return clamp(prefs.manualDelayMs, 0, 800);
}

function updateBadge() {
  let badgeDelay = 0;
  if (prefs.enabled) {
    if (prefs.autoFollow) {
      badgeDelay = winpodStatus.online && winpodStatus.active
        ? clamp((winpodStatus.effective_delay_ms ?? 0) + prefs.manualOffsetMs, 0, 800)
        : 0;
    } else {
      badgeDelay = clamp(prefs.manualDelayMs, 0, 800);
    }
  }
  const text = badgeDelay > 0 ? String(badgeDelay) : "";
  chrome.action.setBadgeText({ text });
  chrome.action.setBadgeBackgroundColor({ color: badgeDelay > 0 ? "#2FAE94" : "#6B7280" });
}

function broadcastState() {
  updateBadge();
  for (const [port, meta] of ports.entries()) {
    try {
      port.postMessage({
        type: "state",
        delayMs: computeDelayForHost(meta.host),
        prefs,
        winpod: winpodStatus
      });
    } catch {
      ports.delete(port);
    }
  }
}

async function pollWinPod() {
  if (pollInFlight) return;
  pollInFlight = true;
  try {
    await loadPrefs();
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 900);
    try {
      const resp = await fetch(STATUS_URL, { cache: "no-store", signal: controller.signal });
      if (!resp.ok) throw new Error("HTTP " + resp.status);
      const data = await resp.json();
      winpodStatus = {
        online: true,
        active: Boolean(data.active),
        status: data.status || "就绪",
        device: data.device || "",
        latency_ms: Number(data.latency_ms) || 0,
        calibrated_offset_ms: data.calibrated_offset_ms ?? null,
        effective_delay_ms: Number(data.effective_delay_ms) || 0
      };
    } finally {
      clearTimeout(timer);
    }
  } catch {
    winpodStatus = {
      online: false,
      active: false,
      status: "未运行 WinPod",
      device: "",
      latency_ms: 0,
      calibrated_offset_ms: null,
      effective_delay_ms: 0
    };
  } finally {
    pollInFlight = false;
    broadcastState();
  }
}

function ensurePolling() {
  if (ports.size > 0 && !pollTimer) {
    pollWinPod();
    pollTimer = setInterval(pollWinPod, POLL_MS);
  } else if (ports.size === 0 && pollTimer) {
    clearInterval(pollTimer);
    pollTimer = null;
  }
}

chrome.runtime.onInstalled.addListener(async () => {
  await loadPrefs();
  await pollWinPod();
});

chrome.runtime.onStartup.addListener(async () => {
  await loadPrefs();
  await pollWinPod();
});

chrome.runtime.onConnect.addListener(async (port) => {
  if (port.name !== "winpod-video") return;
  await loadPrefs();
  const meta = { host: "" };
  ports.set(port, meta);

  port.onMessage.addListener((msg) => {
    if (msg?.type === "hello") {
      meta.host = typeof msg.host === "string" ? msg.host : "";
      port.postMessage({
        type: "state",
        delayMs: computeDelayForHost(meta.host),
        prefs,
        winpod: winpodStatus
      });
    } else if (msg?.type === "drm-status") {
      meta.drmBlocked = Boolean(msg.blocked);
    }
  });

  port.onDisconnect.addListener(() => {
    ports.delete(port);
    ensurePolling();
  });

  ensurePolling();
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  (async () => {
    await loadPrefs();
    if (msg?.type === "get-state") {
      await pollWinPod();
      const host = typeof msg.host === "string" ? msg.host : "";
      let drmBlocked = false;
      if (Number.isInteger(msg.tabId)) {
        for (const [port, meta] of ports.entries()) {
          if (port.sender?.tab?.id === msg.tabId && meta.drmBlocked) {
            drmBlocked = true;
            break;
          }
        }
      }
      sendResponse({
        prefs,
        winpod: winpodStatus,
        delayMs: computeDelayForHost(host),
        drmBlocked
      });
      return;
    }

    if (msg?.type === "update-prefs") {
      const next = msg.prefs || {};
      if (typeof next.enabled === "boolean") prefs.enabled = next.enabled;
      if (typeof next.autoFollow === "boolean") prefs.autoFollow = next.autoFollow;
      if (Number.isFinite(next.manualOffsetMs)) prefs.manualOffsetMs = clamp(next.manualOffsetMs, -250, 300);
      if (Number.isFinite(next.manualDelayMs)) prefs.manualDelayMs = clamp(next.manualDelayMs, 0, 800);
      if (next.disabledHosts && typeof next.disabledHosts === "object") prefs.disabledHosts = next.disabledHosts;
      await chrome.storage.local.set(prefs);
      broadcastState();
      const host = typeof msg.host === "string" ? msg.host : "";
      sendResponse({ prefs, winpod: winpodStatus, delayMs: computeDelayForHost(host) });
      return;
    }

    if (msg?.type === "nudge-offset") {
      const delta = Number(msg.delta) || 0;
      if (prefs.autoFollow) {
        prefs.manualOffsetMs = clamp(prefs.manualOffsetMs + delta, -250, 300);
      } else {
        prefs.manualDelayMs = clamp(prefs.manualDelayMs + delta, 0, 800);
      }
      await chrome.storage.local.set(prefs);
      broadcastState();
      const host = typeof msg.host === "string" ? msg.host : "";
      sendResponse({ delayMs: computeDelayForHost(host), prefs });
    }
  })();
  return true;
});
