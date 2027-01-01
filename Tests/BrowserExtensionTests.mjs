import assert from "node:assert/strict";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import vm from "node:vm";
import { fileURLToPath } from "node:url";

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const extDir = path.join(repoRoot, "BrowserExtension");

function loadScript(relPath, sandbox) {
  const code = fs.readFileSync(path.join(extDir, relPath), "utf8");
  vm.runInNewContext(code, sandbox, { filename: relPath });
}

const flushAsync = () => new Promise((resolve) => setImmediate(resolve));

// ---------------------------------------------------------------------------
// 1. background.js: delay range 2000ms + /status latency timeline contract
// ---------------------------------------------------------------------------
{
  let storageData = {
    enabled: true,
    autoFollow: true,
    manualOffsetMs: 0,
    manualDelayMs: 200,
    disabledHosts: {}
  };
  let messageListener = null;
  let badgeText = "";
  let fetchImpl = async () => ({
    ok: true,
    json: async () => ({
      active: true,
      status: "正在播放",
      device: "Test HomePod",
      latency_ms: 1200,
      calibrated_offset_ms: 1200,
      effective_delay_ms: 1200
    })
  });
  const sandbox = {
    console,
    Number,
    Math,
    Object,
    Boolean,
    String,
    Map,
    Set,
    JSON,
    AbortController,
    setTimeout,
    clearTimeout,
    setInterval: () => 1,
    clearInterval: () => {},
    fetch: (...args) => fetchImpl(...args),
    chrome: {
      storage: {
        local: {
          get: async (defaults) => ({ ...defaults, ...storageData }),
          set: async (next) => { storageData = { ...storageData, ...next }; }
        }
      },
      action: {
        setBadgeText: ({ text }) => { badgeText = text; },
        setBadgeBackgroundColor: () => {}
      },
      runtime: {
        onInstalled: { addListener: () => {} },
        onStartup: { addListener: () => {} },
        onConnect: { addListener: () => {} },
        onMessage: { addListener: (fn) => { messageListener = fn; } }
      }
    }
  };

  loadScript("background.js", sandbox);

  const sendMsg = (msg) => new Promise((resolve) => messageListener(msg, {}, resolve));

  const state1200 = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(state1200.delayMs, 1200, "autoFollow should preserve legacy 1200 ms");
  assert.equal(badgeText, "1200");
  assert.equal(state1200.airtoss.estimateQuality, "estimated");

  const m1200 = await sendMsg({ type: "update-prefs", prefs: { autoFollow: false, manualDelayMs: 1200 }, host: "www.youtube.com" });
  assert.equal(m1200.delayMs, 1200);
  const m2000 = await sendMsg({ type: "update-prefs", prefs: { manualDelayMs: 2000 }, host: "www.youtube.com" });
  assert.equal(m2000.delayMs, 2000);
  assert.equal(badgeText, "2000");
  const m2500 = await sendMsg({ type: "update-prefs", prefs: { manualDelayMs: 2500 }, host: "www.youtube.com" });
  assert.equal(m2500.delayMs, 2000);
  const nudged = await sendMsg({ type: "nudge-offset", delta: 10, host: "www.youtube.com" });
  assert.equal(nudged.delayMs, 2000);

  await sendMsg({ type: "update-prefs", prefs: { autoFollow: true, manualOffsetMs: 500 }, host: "www.bilibili.com" });
  const state1700 = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(state1700.delayMs, 1700);

  // New contract: nested latency.effectiveDelayMs (327) wins over targetMs / latency_ms (500).
  await sendMsg({ type: "update-prefs", prefs: { manualOffsetMs: 50 }, host: "www.bilibili.com" });
  fetchImpl = async () => ({
    ok: true,
    json: async () => ({
      app: "AirToss",
      active: true,
      status: "正在播放",
      device: "Test HomePod",
      latency_ms: 500,
      target_latency_ms: 500,
      calibrated_offset_ms: 500,
      effective_delay_ms: 327,
      last_stable_effective_ms: 240,
      estimate_quality: "estimated",
      transition_id: "tr-1",
      session_id: "s-1",
      state_revision: 7,
      latency: {
        targetMs: 500,
        effectiveDelayMs: 327,
        lastStableEffectiveMs: 240,
        estimateQuality: "estimated",
        transitionId: "tr-1",
        state: "Transitioning",
        progress: 0.4,
        sessionId: "s-1",
        stateRevision: 7
      }
    })
  });
  const estState = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(estState.delayMs, 377, "autoFollow must use effectiveDelayMs=327 (+50 offset), not target 500");
  assert.equal(estState.airtoss.effective_delay_ms, 327);
  assert.equal(estState.airtoss.estimate_quality, "estimated");
  assert.equal(estState.airtoss.estimateQuality, "estimated");
  assert.equal(estState.airtoss.latency.effectiveDelayMs, 327);
  assert.equal(estState.airtoss.latency.state, "Transitioning");

  // Stale quality with null effective_delay_ms falls back to last_stable_effective_ms (240).
  await sendMsg({ type: "update-prefs", prefs: { manualOffsetMs: 0 }, host: "www.bilibili.com" });
  const stalePayload = () => ({
    app: "AirToss",
    active: true,
    status: "正在播放",
    latency_ms: 500,
    target_latency_ms: 500,
    effective_delay_ms: null,
    last_stable_effective_ms: 240,
    estimate_quality: "stale",
    transition_id: "tr-1",
    session_id: "s-1",
    state_revision: 8,
    latency: {
      targetMs: 500,
      effectiveDelayMs: null,
      lastStableEffectiveMs: 240,
      estimateQuality: "stale",
      transitionId: "tr-1",
      state: "Recovering",
      progress: 0.6,
      sessionId: "s-1",
      stateRevision: 8
    }
  });
  fetchImpl = async () => ({ ok: true, json: async () => stalePayload() });
  const staleState = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(staleState.delayMs, 240, "stale estimate must fall back to last stable 240, never 0");
  assert.equal(staleState.airtoss.effective_delay_ms, null, "null effective_delay_ms must stay null");
  assert.equal(staleState.airtoss.estimateQuality, "stale");

  // Unknown quality without lastStable keeps last effective estimate within the same session.
  const unknownNoStable = stalePayload();
  unknownNoStable.estimate_quality = "unknown";
  unknownNoStable.last_stable_effective_ms = null;
  unknownNoStable.latency.estimateQuality = "unknown";
  unknownNoStable.latency.lastStableEffectiveMs = null;
  // Same session s-1: lastGoodEffectiveMs was 327 from the earlier estimated snapshot.
  fetchImpl = async () => ({ ok: true, json: async () => unknownNoStable });
  const fallbackState = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(fallbackState.delayMs, 327, "unknown without lastStable must keep previous effective delay");

  // New session id resets stale local fallback from previous session.
  const newSessionUnknown = JSON.parse(JSON.stringify(unknownNoStable));
  newSessionUnknown.session_id = "s-2";
  newSessionUnknown.transition_id = null;
  newSessionUnknown.latency.sessionId = "s-2";
  newSessionUnknown.latency.transitionId = null;
  fetchImpl = async () => ({ ok: true, json: async () => newSessionUnknown });
  const newSessionState = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(newSessionState.delayMs, 0, "new session must not reuse previous session's cached fallback");

  // Fetch failure (disconnect): autoFollow delay returns to 0 and transitionId is cleared.
  fetchImpl = async () => ({ ok: true, json: async () => stalePayload() });
  await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  fetchImpl = async () => { throw new Error("connection refused"); };
  const offlineState = await sendMsg({ type: "get-state", host: "www.bilibili.com" });
  assert.equal(offlineState.delayMs, 0);
  assert.equal(offlineState.airtoss.online, false);
  assert.equal(offlineState.airtoss.active, false);
  assert.equal(offlineState.airtoss.transition_id, null);
  assert.equal(offlineState.airtoss.transitionId, null);
  assert.equal(offlineState.airtoss.latency.transitionId, null);
  assert.equal(offlineState.airtoss.estimateQuality, "unknown");

  // Unknown message type responds synchronously and returns falsy.
  let unknownResp = null;
  const unknownRet = messageListener({ type: "bogus-type" }, {}, (r) => { unknownResp = r; });
  assert.equal(Boolean(unknownRet), false, "unknown message must return falsy");
  assert.equal(unknownResp?.error, "unknown_message");
  assert.equal(Object.keys(unknownResp).length, 1);

  // disabledHosts prototype safety and hostname sanitization.
  await sendMsg({ type: "update-prefs", prefs: { autoFollow: false, manualDelayMs: 200, disabledHosts: {} } });
  assert.equal((await sendMsg({ type: "get-state", host: "constructor" })).delayMs, 200, "constructor not disabled by default");
  assert.equal((await sendMsg({ type: "get-state", host: "toString" })).delayMs, 200, "toString not disabled by default");
  assert.equal((await sendMsg({ type: "get-state", host: "example.com" })).delayMs, 200);

  const protoPayload = JSON.parse('{"constructor": true, "toString": true, "__proto__": true, "bad host": true, "": true, "-bad": true, "example.com": "yes"}');
  const protoState = await sendMsg({ type: "update-prefs", prefs: { disabledHosts: protoPayload }, host: "__proto__" });
  assert.equal(protoState.delayMs, 0, "own __proto__ key must disable __proto__ host");
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "__proto__"), true);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "constructor"), true);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "toString"), true);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "bad host"), false);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, ""), false);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "-bad"), false);
  assert.equal(Object.hasOwn(protoState.prefs.disabledHosts, "example.com"), false);
  assert.equal((await sendMsg({ type: "get-state", host: "constructor" })).delayMs, 0);
  assert.equal((await sendMsg({ type: "get-state", host: "toString" })).delayMs, 0);
  assert.equal((await sendMsg({ type: "get-state", host: "bad host" })).delayMs, 200);

  await sendMsg({ type: "update-prefs", prefs: { disabledHosts: {} } });
  assert.equal((await sendMsg({ type: "get-state", host: "constructor" })).delayMs, 200);
  assert.equal((await sendMsg({ type: "get-state", host: "toString" })).delayMs, 200);

  const origSet = sandbox.chrome.storage.local.set;
  let responseCalls = 0;
  sandbox.chrome.storage.local.set = async () => { throw new Error("quota exceeded"); };
  const setErrorResp = await new Promise((resolve) => {
    messageListener({ type: "update-prefs", prefs: { nudge: 1, manualDelayMs: 333 } }, {}, (r) => {
      responseCalls++;
      resolve(r);
    });
  });
  await flushAsync();
  assert.equal(responseCalls, 1, "sendResponse called exactly once on storage error");
  assert.match(String(setErrorResp?.error), /quota exceeded/);
  sandbox.chrome.storage.local.set = origSet;

}

// ---------------------------------------------------------------------------
// 1b. background.js: dynamic polling interval (500ms transition / 1500ms stable)
// ---------------------------------------------------------------------------
{
  let nextTimerId = 1;
  const timers = new Map();
  const fakeSetTimeout = (fn, ms) => {
    const id = nextTimerId++;
    timers.set(id, { id, fn, ms });
    return id;
  };
  const fakeClearTimeout = (id) => { timers.delete(id); };
  const pollTimers = () => [...timers.values()].filter((t) => t.ms === 500 || t.ms === 1500);

  let messageListener = null;
  let connectListener = null;
  let fetchCalls = 0;
  let holdFetch = false;
  const pendingResolvers = [];
  const statusRef = {
    data: {
      app: "AirToss",
      active: true,
      status: "正在播放",
      latency_ms: 240,
      effective_delay_ms: 240,
      estimate_quality: "estimated",
      session_id: "s-poll",
      latency: {
        targetMs: 240,
        effectiveDelayMs: 240,
        lastStableEffectiveMs: 240,
        estimateQuality: "estimated",
        transitionId: null,
        state: "Stable",
        progress: 1,
        sessionId: "s-poll",
        stateRevision: 1
      }
    }
  };
  const makeResponse = () => ({ ok: true, json: async () => statusRef.data });

  const sandbox = {
    console,
    Number,
    Math,
    Object,
    Boolean,
    String,
    Map,
    Set,
    JSON,
    AbortController,
    setTimeout: fakeSetTimeout,
    clearTimeout: fakeClearTimeout,
    setInterval: () => { throw new Error("setInterval must not be used for polling"); },
    clearInterval: () => {},
    fetch: async () => {
      fetchCalls++;
      if (holdFetch) {
        return new Promise((resolve) => pendingResolvers.push(() => resolve(makeResponse())));
      }
      return makeResponse();
    },
    chrome: {
      storage: {
        local: {
          get: async (defaults) => ({ ...defaults }),
          set: async () => {}
        }
      },
      action: {
        setBadgeText: () => {},
        setBadgeBackgroundColor: () => {}
      },
      runtime: {
        onInstalled: { addListener: () => {} },
        onStartup: { addListener: () => {} },
        onConnect: { addListener: (fn) => { connectListener = fn; } },
        onMessage: { addListener: (fn) => { messageListener = fn; } }
      }
    }
  };

  loadScript("background.js", sandbox);

  let disconnectListener = null;
  const port = {
    name: "airtoss-video",
    postMessage: () => {},
    onMessage: { addListener: () => {} },
    onDisconnect: { addListener: (fn) => { disconnectListener = fn; } },
    sender: { tab: { id: 1 } }
  };
  connectListener(port);
  await flushAsync();
  assert.equal(pollTimers().length, 1, "exactly one polling timer scheduled");
  assert.equal(pollTimers()[0].ms, 1500, "Stable state polls at 1500ms");

  // Transitioning state -> 500ms after next poll completes.
  statusRef.data.latency.state = "Transitioning";
  statusRef.data.latency.transitionId = "tr-poll";
  statusRef.data.transition_id = "tr-poll";
  const t1 = pollTimers()[0];
  timers.delete(t1.id);
  await t1.fn();
  await flushAsync();
  assert.equal(pollTimers().length, 1, "still a single polling timer after interval switch");
  assert.equal(pollTimers()[0].ms, 500, "Transitioning state polls at 500ms");

  // Concurrent polls while fetch is pending must share one Promise/fetch.
  holdFetch = true;
  fetchCalls = 0;
  const t2 = pollTimers()[0];
  timers.delete(t2.id);
  const timerRun = t2.fn();
  messageListener({ type: "get-state", host: "www.bilibili.com" }, {}, () => {});
  messageListener({ type: "get-state", host: "www.bilibili.com" }, {}, () => {});
  await flushAsync();
  assert.equal(fetchCalls, 1, "concurrent pollAirToss calls must dedupe to a single fetch");
  for (const resolvePending of pendingResolvers.splice(0)) resolvePending();
  await timerRun;
  await flushAsync();
  assert.equal(fetchCalls, 1);
  assert.equal(pollTimers().length, 1);
  assert.equal(pollTimers()[0].ms, 500);

  // Back to Stable -> 1500ms, and no leftover timers besides the single poll timer.
  holdFetch = false;
  statusRef.data.latency.state = "Stable";
  const t3 = pollTimers()[0];
  timers.delete(t3.id);
  await t3.fn();
  await flushAsync();
  assert.equal(pollTimers().length, 1);
  assert.equal(pollTimers()[0].ms, 1500);
  assert.equal(timers.size, 1, "no stale timer handles left behind");

  // Last port disconnect stops polling and clears the timer.
  disconnectListener();
  assert.equal(timers.size, 0, "polling timer cleared when all ports disconnect");
  assert.ok(messageListener);
}

// ---------------------------------------------------------------------------
// 1c. manifest fixed key -> extension ID binding
// ---------------------------------------------------------------------------
{
  const manifest = JSON.parse(fs.readFileSync(path.join(extDir, "manifest.json"), "utf8"));
  assert.equal(typeof manifest.key, "string");
  const der = Buffer.from(manifest.key, "base64");
  const hex = crypto.createHash("sha256").update(der).digest("hex");
  const derivedId = hex.slice(0, 32).split("").map((c) => String.fromCharCode(97 + parseInt(c, 16))).join("");
  assert.equal(derivedId, "dfhohheepehnemlemlpkilmjmihdndem", "manifest key must derive fixed extension ID");
  assert.ok(!manifest.permissions.includes("scripting"));
  assert.ok(!manifest.host_permissions.includes("<all_urls>"));
  const mainCs = manifest.content_scripts.find((cs) => cs.world === "MAIN");
  assert.equal(mainCs.js.length, 1);
  assert.equal(mainCs.js[0], "bilibili-webgl-hook.js");
}

// ---------------------------------------------------------------------------
// 1d. background.js: prefs load failure resets prefsLoadPromise for retry
// ---------------------------------------------------------------------------
{
  let getCalls = 0;
  let messageListener = null;
  const sandbox = {
    console, Number, Math, Object, Boolean, String, Map, Set, JSON, AbortController,
    setTimeout, clearTimeout, setInterval: () => 1, clearInterval: () => {},
    fetch: async () => ({ ok: false, status: 500, json: async () => ({}) }),
    chrome: {
      storage: {
        local: {
          get: async (defaults) => {
            getCalls++;
            if (getFirstFails(getCalls)) throw new Error("transient storage failure");
            return { ...defaults };
          },
          set: async () => {}
        }
      },
      action: { setBadgeText: () => {}, setBadgeBackgroundColor: () => {} },
      runtime: {
        onInstalled: { addListener: () => {} },
        onStartup: { addListener: () => {} },
        onConnect: { addListener: () => {} },
        onMessage: { addListener: (fn) => { messageListener = fn; } }
      }
    }
  };
  function getFirstFails(n) { return n === 1; }
  loadScript("background.js", sandbox);
  const callMsg = (msg) => new Promise((resolve) => messageListener(msg, {}, resolve));
  const first = await callMsg({ type: "get-state", host: "example.com" });
  assert.match(String(first?.error), /transient storage failure/);
  const second = await callMsg({ type: "get-state", host: "example.com" });
  assert.equal(second?.error, undefined, "retry after prefs load failure must succeed");
  assert.ok(second?.prefs);
  assert.equal(getCalls, 2, "storage.local.get retried after failure");
}

// ---------------------------------------------------------------------------
// 2. bilibili-webgl-hook.js: default unhooked + strict event gate + restore
// ---------------------------------------------------------------------------
{
  function createHookEnv(initialStored) {
    const store = new Map();
    if (initialStored !== undefined) store.set("__airtoss_sync_webgl_active", initialStored);
    const listeners = new Map();
    const calls = [];
    const origGetContext = function (type, attrs) {
      calls.push({ type, attrs });
      return { type, attrs };
    };
    function HTMLCanvasElement() {}
    HTMLCanvasElement.prototype.getContext = origGetContext;
    const windowObj = {
      localStorage: {
        getItem: (k) => (store.has(k) ? store.get(k) : null),
        setItem: (k, v) => store.set(k, String(v)),
        removeItem: (k) => { store.delete(k); }
      },
      addEventListener: (name, fn) => {
        if (!listeners.has(name)) listeners.set(name, []);
        listeners.get(name).push(fn);
      },
      dispatchEvent: (ev) => {
        for (const fn of listeners.get(ev.type) || []) fn(ev);
      }
    };
    const sandbox = {
      window: windowObj,
      HTMLCanvasElement,
      CustomEvent: class CustomEvent { constructor(type, init) { this.type = type; this.detail = init?.detail; } }
    };
    loadScript("bilibili-webgl-hook.js", sandbox);
    return { windowObj, HTMLCanvasElement, origGetContext, calls, store };
  }

  // Default (unset localStorage): NOT patched on load.
  const env = createHookEnv();
  assert.equal(env.HTMLCanvasElement.prototype.getContext, env.origGetContext, "must not patch by default");
  const canvas = new env.HTMLCanvasElement();
  canvas.getContext("webgl", { alpha: true });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, undefined);

  // localStorage "1" must NOT pre-activate either; neither does "0".
  const preActiveEnv = createHookEnv("1");
  assert.equal(preActiveEnv.store.has("__airtoss_sync_webgl_active"), false, "legacy localStorage key removed on load");
  assert.equal(preActiveEnv.HTMLCanvasElement.prototype.getContext, preActiveEnv.origGetContext, "localStorage 1 must not pre-activate hook");
  const offEnv = createHookEnv("0");
  assert.equal(offEnv.HTMLCanvasElement.prototype.getContext, offEnv.origGetContext);

  // Non-boolean truthy values must NOT enable the hook.
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: "yes" } });
  assert.equal(env.HTMLCanvasElement.prototype.getContext, env.origGetContext, "{active:'yes'} must not enable");
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: 1 } });
  assert.equal(env.HTMLCanvasElement.prototype.getContext, env.origGetContext, "{active:1} must not enable");
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: {} });
  assert.equal(env.HTMLCanvasElement.prototype.getContext, env.origGetContext);

  // Strict { active: true } enables WebGL patching (preserving other attrs, ignoring 2d).
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: true } });
  assert.notEqual(env.HTMLCanvasElement.prototype.getContext, env.origGetContext);
  canvas.getContext("webgl", { alpha: true });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, true);
  assert.equal(env.calls.at(-1).attrs.alpha, true);
  canvas.getContext("2d", { alpha: false });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, undefined);

  // Even if localStorage was "1", {active:false} restores and non-boolean keeps disabled.
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: false } });
  assert.equal(env.HTMLCanvasElement.prototype.getContext, env.origGetContext, "getContext must be restored when disabled");
  canvas.getContext("webgl2", { preserveDrawingBuffer: false });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, false);

  // Re-enable works cleanly, and localStorage "1" env also only enables via event.
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: true } });
  assert.notEqual(env.HTMLCanvasElement.prototype.getContext, env.origGetContext);
  preActiveEnv.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: true } });
  assert.notEqual(preActiveEnv.HTMLCanvasElement.prototype.getContext, preActiveEnv.origGetContext);
  canvas.getContext("webgl2", { preserveDrawingBuffer: false });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, true);

  // Even if another script wrapped patchedGetContext, disabling stops overriding attrs.
  const prevFn = env.HTMLCanvasElement.prototype.getContext;
  env.HTMLCanvasElement.prototype.getContext = function (t, a) { return prevFn.call(this, t, a); };
  env.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail: { active: false } });
  canvas.getContext("webgl", { preserveDrawingBuffer: false });
  assert.equal(env.calls.at(-1).attrs.preserveDrawingBuffer, false, "third-party wrapper not overwritten, attrs not forced");

  const genEnv = createHookEnv("1");
  const gDispatch = (detail) => genEnv.windowObj.dispatchEvent({ type: "airtoss-webgl-hook-state", detail });
  gDispatch({ active: true, generation: 5 });
  assert.notEqual(genEnv.HTMLCanvasElement.prototype.getContext, genEnv.origGetContext, "gen 5 enables");
  gDispatch({ active: false, generation: 4 });
  assert.notEqual(genEnv.HTMLCanvasElement.prototype.getContext, genEnv.origGetContext, "stale gen 4 ignored");
  gDispatch({ active: false, generation: NaN });
  assert.equal(genEnv.HTMLCanvasElement.prototype.getContext === genEnv.origGetContext, false, "NaN ignored");
  gDispatch({ active: false, generation: Infinity });
  assert.equal(genEnv.HTMLCanvasElement.prototype.getContext === genEnv.origGetContext, false, "Infinity ignored");
  gDispatch({ active: false, generation: 6 });
  assert.equal(genEnv.HTMLCanvasElement.prototype.getContext, genEnv.origGetContext, "gen 6 disables");
  gDispatch({ active: true });
  assert.notEqual(genEnv.HTMLCanvasElement.prototype.getContext, genEnv.origGetContext, "missing generation accepted at lastGeneration");
}

// ---------------------------------------------------------------------------
// 3. content.js: byte budget caps memory & downscales + emits hook state
// ---------------------------------------------------------------------------
{
  const MAX_TOTAL_BUFFER_BYTES = 256 * 1024 * 1024;
  let nowMs = 0;
  let portMsgListener = null;
  const hookEvents = [];
  const storage = new Map();
  let vfcCb = null;
  let rafCbs = [];
  let closedBitmaps = 0;
  let createdBitmaps = [];

  const videoEl = {
    tagName: "VIDEO",
    isConnected: true,
    paused: false,
    ended: false,
    readyState: 4,
    videoWidth: 1920,
    videoHeight: 1080,
    style: {
      getPropertyValue: () => "",
      getPropertyPriority: () => "",
      setProperty: () => {},
      removeProperty: () => {}
    },
    addEventListener: () => {},
    removeEventListener: () => {},
    insertAdjacentElement: () => {},
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 1280, height: 720 }),
    requestVideoFrameCallback: (cb) => { vfcCb = cb; return 1; },
    cancelVideoFrameCallback: () => { vfcCb = null; }
  };
  videoEl.parentElement = {
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 1280, height: 720 })
  };

  const canvasStub = {
    style: { setProperty: () => {} },
    isConnected: true,
    width: 1280,
    height: 720,
    setAttribute: () => {},
    remove: () => {},
    getContext: () => ({ fillStyle: "", fillRect: () => {}, drawImage: () => {} })
  };

  const windowObj = {
    devicePixelRatio: 1,
    localStorage: {
      getItem: (k) => storage.get(k) ?? null,
      setItem: (k, v) => { storage.set(k, String(v)); },
      removeItem: (k) => { storage.delete(k); }
    },
    addEventListener: () => {},
    dispatchEvent: (ev) => { hookEvents.push(ev); }
  };

  const sandbox = {
    console,
    Math,
    Number,
    Boolean,
    String,
    Object,
    Map,
    WeakSet,
    Array,
    performance: { now: () => nowMs },
    location: { hostname: "www.bilibili.com" },
    window: windowObj,
    document: {
      hidden: false,
      documentElement: { querySelectorAll: () => [], appendChild: () => {} },
      querySelectorAll: (sel) => (sel === "video" ? [videoEl] : []),
      addEventListener: () => {},
      createElement: () => canvasStub,
      getElementById: () => null
    },
    getComputedStyle: () => ({ objectFit: "contain", zIndex: "1" }),
    MutationObserver: class { observe() {} disconnect() {} },
    ResizeObserver: class { observe() {} disconnect() {} },
    CustomEvent: class CustomEvent { constructor(type, init) { this.type = type; this.detail = init?.detail; } },
    setTimeout,
    clearTimeout,
    setInterval: () => 1,
    clearInterval: () => {},
    requestAnimationFrame: (cb) => { rafCbs.push(cb); return rafCbs.length; },
    cancelAnimationFrame: () => {},
    createImageBitmap: async (el, opts) => {
      const w = opts?.resizeWidth ?? el.videoWidth;
      const h = opts?.resizeHeight ?? el.videoHeight;
      const bm = { width: w, height: h, closed: false, close() { if (!this.closed) { this.closed = true; closedBitmaps++; } } };
      createdBitmaps.push(bm);
      return bm;
    },
    chrome: {
      runtime: {
        id: "test-ext",
        connect: () => ({
          postMessage: () => {},
          onMessage: { addListener: (fn) => { portMsgListener = fn; } },
          onDisconnect: { addListener: () => {} },
          disconnect: () => {}
        })
      }
    }
  };

  let portDisconnectListener = null;
  sandbox.chrome.runtime.connect = () => ({
    postMessage: () => {},
    onMessage: { addListener: (fn) => { portMsgListener = fn; } },
    onDisconnect: { addListener: (fn) => { portDisconnectListener = fn; } },
    disconnect: () => {}
  });
  storage.set("__airtoss_sync_webgl_active", "1");
  loadScript("content.js", sandbox);
  assert.ok(portMsgListener, "content.js must connect to runtime port");
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false, "content init removes legacy storage key");

  portMsgListener({
    type: "state",
    delayMs: 2000,
    prefs: { enabled: true, autoFollow: true, disabledHosts: {} },
    airtoss: { online: true, active: true }
  });
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false, "hook state never written to localStorage");
  assert.equal(hookEvents.at(-1).detail.active, true);
  assert.ok(Number.isFinite(hookEvents.at(-1).detail.generation), "hook event carries generation");
  const firstGen = hookEvents.at(-1).detail.generation;

  for (let i = 0; i < 60; i++) {
    nowMs = i * 16.67;
    if (vfcCb) {
      const cb = vfcCb;
      vfcCb = null;
      await cb();
    }
  }
  const liveBitmaps = createdBitmaps.filter((b) => !b.closed);
  const liveBytes = liveBitmaps.reduce((sum, b) => sum + b.width * b.height * 4, 0);
  assert.ok(liveBytes <= MAX_TOTAL_BUFFER_BYTES, `liveBytes=${liveBytes} exceeded 256 MiB`);
  assert.ok(createdBitmaps.at(-1).width < 1920, `Expected downscale at 2000ms, got width=${createdBitmaps.at(-1).width}`);

  createdBitmaps = [];
  portMsgListener({
    type: "state",
    delayMs: 800,
    prefs: { enabled: true, autoFollow: true, disabledHosts: {} },
    airtoss: { online: true, active: true }
  });
  for (let i = 0; i < 200; i++) {
    nowMs += 4.16;
    if (vfcCb) {
      const cb = vfcCb;
      vfcCb = null;
      await cb();
    }
  }
  const live240 = createdBitmaps.filter((b) => !b.closed);
  const liveBytes240 = live240.reduce((sum, b) => sum + b.width * b.height * 4, 0);
  assert.ok(liveBytes240 <= MAX_TOTAL_BUFFER_BYTES, `240fps liveBytes=${liveBytes240} exceeded 256 MiB`);
  assert.ok(closedBitmaps > 0, "Expected obsolete/over-budget bitmaps to be closed");

  portMsgListener({
    type: "state",
    delayMs: 0,
    prefs: { enabled: false, autoFollow: true, disabledHosts: {} },
    airtoss: { online: true, active: true }
  });
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false);
  assert.equal(hookEvents.at(-1).detail.active, false);
  assert.ok(hookEvents.at(-1).detail.generation > firstGen, "generation increases monotonically");
  assert.equal(createdBitmaps.filter((b) => !b.closed).length, 0, "All bitmaps must close when sync disabled");

  createdBitmaps = [];
  portMsgListener({
    type: "state",
    delayMs: 240,
    prefs: { enabled: true, autoFollow: true, disabledHosts: {} },
    airtoss: { online: true, active: true }
  });
  for (let i = 0; i < 12; i++) {
    nowMs += 16.67;
    if (vfcCb) {
      const cb = vfcCb;
      vfcCb = null;
      await cb();
    }
  }
  assert.equal(createdBitmaps.at(-1).width, 1920, "240ms 1080p@60fps should stay native 1920 width");
  assert.equal(createdBitmaps.at(-1).height, 1080, "240ms 1080p@60fps should stay native 1080 height");

  // Hook gating: manual mode requires delayMs > 0; autoFollow requires online && active.
  portMsgListener({
    type: "state",
    delayMs: 150,
    prefs: { enabled: true, autoFollow: false, disabledHosts: {} },
    airtoss: { online: false, active: false }
  });
  assert.equal(hookEvents.at(-1).detail.active, true, "manual delay > 0 can enable hook even offline");
  portMsgListener({
    type: "state",
    delayMs: 0,
    prefs: { enabled: true, autoFollow: false, disabledHosts: {} },
    airtoss: { online: false, active: false }
  });
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false);
  assert.equal(hookEvents.at(-1).detail.active, false, "manual delay 0 must disable hook");
  portMsgListener({
    type: "state",
    delayMs: 300,
    prefs: { enabled: true, autoFollow: true, disabledHosts: {} },
    airtoss: { online: false, active: true }
  });
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false);
  assert.equal(hookEvents.at(-1).detail.active, false, "autoFollow offline must disable hook even if delayMs > 0");

  // Port disconnect immediately turns off the WebGL hook without writing localStorage.
  portMsgListener({
    type: "state",
    delayMs: 200,
    prefs: { enabled: true, autoFollow: false, disabledHosts: {} },
    airtoss: { online: false, active: false }
  });
  assert.equal(hookEvents.at(-1).detail.active, true);
  sandbox.chrome.runtime.id = "";
  portDisconnectListener();
  assert.equal(hookEvents.at(-1).detail.active, false, "hook disabled immediately on port disconnect");
  assert.equal(storage.has("__airtoss_sync_webgl_active"), false);
}

// ---------------------------------------------------------------------------
// 4. content.js: MediaDelayer smooths currentDelayMs toward target delayMs
// ---------------------------------------------------------------------------
{
  let nowMs = 1000;
  let portMsgListener = null;
  let vfcCb = null;
  let rafCbs = new Map();
  let nextRafId = 1;
  const drawnEvents = [];

  const videoEl = {
    tagName: "VIDEO",
    isConnected: true,
    paused: false,
    ended: false,
    readyState: 4,
    videoWidth: 640,
    videoHeight: 360,
    style: {
      getPropertyValue: () => "",
      getPropertyPriority: () => "",
      setProperty: () => {},
      removeProperty: () => {}
    },
    addEventListener: () => {},
    removeEventListener: () => {},
    insertAdjacentElement: () => {},
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 640, height: 360 }),
    requestVideoFrameCallback: (cb) => { vfcCb = cb; return 1; },
    cancelVideoFrameCallback: () => { vfcCb = null; }
  };
  videoEl.parentElement = {
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 640, height: 360 })
  };

  const ctxStub = {
    fillStyle: "",
    fillRect: () => {},
    drawImage: (bm) => { drawnEvents.push({ now: nowMs, capturedAt: bm.capturedAt }); }
  };
  const canvasStub = {
    style: { setProperty: () => {} },
    isConnected: true,
    width: 640,
    height: 360,
    setAttribute: () => {},
    remove: () => {},
    getContext: () => ctxStub
  };

  const sandbox = {
    console,
    Math,
    Number,
    Boolean,
    String,
    Object,
    Map,
    WeakSet,
    Array,
    performance: { now: () => nowMs },
    location: { hostname: "www.youtube.com" },
    window: {
      devicePixelRatio: 1,
      localStorage: { getItem: () => null, setItem: () => {} },
      addEventListener: () => {},
      dispatchEvent: () => {}
    },
    document: {
      hidden: false,
      documentElement: { querySelectorAll: () => [], appendChild: () => {} },
      querySelectorAll: (sel) => (sel === "video" ? [videoEl] : []),
      addEventListener: () => {},
      createElement: () => canvasStub,
      getElementById: () => null
    },
    getComputedStyle: () => ({ objectFit: "contain", zIndex: "1" }),
    MutationObserver: class { observe() {} disconnect() {} },
    ResizeObserver: class { observe() {} disconnect() {} },
    CustomEvent: class CustomEvent { constructor(type, init) { this.type = type; this.detail = init?.detail; } },
    setTimeout,
    clearTimeout,
    setInterval: () => 1,
    clearInterval: () => {},
    requestAnimationFrame: (cb) => { const id = nextRafId++; rafCbs.set(id, cb); return id; },
    cancelAnimationFrame: (id) => { rafCbs.delete(id); },
    createImageBitmap: async (el, opts) => {
      const w = opts?.resizeWidth ?? el.videoWidth;
      const h = opts?.resizeHeight ?? el.videoHeight;
      return { width: w, height: h, capturedAt: nowMs, close() {} };
    },
    chrome: {
      runtime: {
        id: "test-ext",
        connect: () => ({
          postMessage: () => {},
          onMessage: { addListener: (fn) => { portMsgListener = fn; } },
          onDisconnect: { addListener: () => {} },
          disconnect: () => {}
        })
      }
    }
  };

  loadScript("content.js", sandbox);

  const sendDelay = (delayMs) => portMsgListener({
    type: "state",
    delayMs,
    prefs: { enabled: true, autoFollow: true, disabledHosts: {} },
    airtoss: { online: true, active: true, effective_delay_ms: delayMs, latency: { effectiveDelayMs: delayMs, estimateQuality: "estimated", state: "Stable" } }
  });

  const stepFrames = async (ticks) => {
    for (let i = 0; i < ticks; i++) {
      nowMs += 16;
      if (vfcCb) {
        const cb = vfcCb;
        vfcCb = null;
        await cb();
      }
      const batch = [...rafCbs.values()];
      rafCbs.clear();
      for (const cb of batch) cb();
    }
  };

  // Initial 200ms delay: currentDelayMs initializes to target on start.
  sendDelay(200);
  await stepFrames(45);
  assert.ok(drawnEvents.length > 0, "frames should be drawn during warmup");
  const lastWarm = drawnEvents.at(-1);
  const warmDelay = lastWarm.now - lastWarm.capturedAt;
  assert.ok(warmDelay >= 180 && warmDelay <= 225, `warmup effective delay ${warmDelay} should be near 200`);

  // Increase target 200 -> 500: currentDelayMs ramps at exactly dtMs*0.2 per frame, never jumps to 500.
  sendDelay(500);
  const upStartIndex = drawnEvents.length;
  const upStartNow = nowMs;
  await stepFrames(132); // 2112ms total slew time (> 1500ms needed to go 200 -> 500)
  const upSeries = drawnEvents.slice(upStartIndex);
  assert.ok(upSeries.length > 60);
  for (const e of upSeries) {
    const elapsed = e.now - upStartNow;
    const expectedCurrent = Math.min(500, 200 + elapsed * 0.2);
    const d = e.now - e.capturedAt;
    assert.ok(
      d >= expectedCurrent - 1e-6 && d <= expectedCurrent + 16.001,
      `effective delay ${d} outside [currentDelayMs, currentDelayMs+16] at elapsed=${elapsed} (expected current ~${expectedCurrent})`
    );
  }
  assert.ok(upSeries[0].now - upSeries[0].capturedAt < 230, "currentDelayMs must not jump to 500 on first frame");
  const finalUpDelay = upSeries.at(-1).now - upSeries.at(-1).capturedAt;
  assert.ok(finalUpDelay >= 500 && finalUpDelay <= 516.001, `delay must converge to 500 (got ${finalUpDelay})`);
  for (let i = 1; i < upSeries.length; i++) {
    assert.ok(upSeries[i].capturedAt >= upSeries[i - 1].capturedAt, "drawn frame timestamps must not go backwards");
  }

  // Decrease target 500 -> 350: also smooth downward at dtMs*0.2, never instant (stays within queue margin).
  sendDelay(350);
  const downStartIndex = drawnEvents.length;
  const downStartNow = nowMs;
  await stepFrames(60); // 960ms slew time (> 1500ms? no, 150/0.2 = 750ms needed, so 960ms reaches 350)
  const downSeries = drawnEvents.slice(downStartIndex);
  assert.ok(downSeries.length > 20);
  for (const e of downSeries) {
    const elapsed = e.now - downStartNow;
    const expectedCurrent = Math.max(350, 500 - elapsed * 0.2);
    const d = e.now - e.capturedAt;
    assert.ok(
      d >= expectedCurrent - 1e-6 && d <= expectedCurrent + 16.001,
      `downward effective delay ${d} outside expected currentDelayMs envelope at elapsed=${elapsed} (expected ~${expectedCurrent})`
    );
  }
  assert.ok(downSeries[0].now - downSeries[0].capturedAt > 470, `downward target change must not jump immediately (got ${downSeries[0].now - downSeries[0].capturedAt})`);
  const finalDownDelay = downSeries.at(-1).now - downSeries.at(-1).capturedAt;
  assert.ok(finalDownDelay >= 350 && finalDownDelay <= 366.001, `delay must converge to 350 (got ${finalDownDelay})`);

  // Setting delay to 0 stops and restores cleanly (no lingering rAF loop).
  sendDelay(0);
  const countAtStop = drawnEvents.length;
  await stepFrames(10);
  assert.equal(drawnEvents.length, countAtStop, "rendering stops once delayMs becomes 0");
}

console.log("BrowserExtensionTests passed (range=2000ms, latency timeline/fallback, dynamic poll 500/1500ms, MediaDelayer smooth slew, WebGL strict gate/restore, 256MiB byte budget)");
