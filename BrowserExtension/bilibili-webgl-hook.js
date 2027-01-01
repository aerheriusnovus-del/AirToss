(() => {
  if (window.__airtossWebglHooked) return;
  window.__airtossWebglHooked = true;

  const STATE_EVENT = "airtoss-webgl-hook-state";
  const LEGACY_STORAGE_KEY = "__airtoss_sync_webgl_active";
  const origGetContext = HTMLCanvasElement.prototype.getContext;
  let hookActive = false;
  let lastGeneration = 0;

  try {
    window.localStorage?.removeItem?.(LEGACY_STORAGE_KEY);
  } catch {}

  function patchedGetContext(type, attrs) {
    if (hookActive && (type === "webgl" || type === "webgl2" || type === "experimental-webgl")) {
      const merged = attrs && typeof attrs === "object"
        ? { ...attrs, preserveDrawingBuffer: true }
        : { preserveDrawingBuffer: true };
      return origGetContext.call(this, type, merged);
    }
    return origGetContext.call(this, type, attrs);
  }

  function applyHookState(active) {
    hookActive = active === true;
    if (hookActive) {
      if (HTMLCanvasElement.prototype.getContext === origGetContext) {
        HTMLCanvasElement.prototype.getContext = patchedGetContext;
      }
    } else if (HTMLCanvasElement.prototype.getContext === patchedGetContext) {
      HTMLCanvasElement.prototype.getContext = origGetContext;
    }
  }

  applyHookState(false);

  window.addEventListener(STATE_EVENT, (ev) => {
    const detail = ev && ev.detail ? ev.detail : {};
    let generation = lastGeneration;
    if (detail.generation !== undefined) {
      if (typeof detail.generation !== "number" || !Number.isFinite(detail.generation)) return;
      generation = detail.generation;
      if (generation < lastGeneration) return;
    }
    lastGeneration = generation;
    applyHookState(detail.active === true);
  });
})();
