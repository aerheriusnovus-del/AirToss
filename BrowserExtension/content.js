(() => {
  if (window.__winpodSyncInjected) return;
  window.__winpodSyncInjected = true;

  let port = null;
  let desiredDelayMs = 0;
  let hudTimer = null;
  const controllers = new Map();

  function showHud(text) {
    let hud = document.getElementById("winpod-sync-hud");
    if (!hud) {
      hud = document.createElement("div");
      hud.id = "winpod-sync-hud";
      Object.assign(hud.style, {
        position: "fixed",
        top: "20px",
        right: "20px",
        zIndex: "2147483647",
        padding: "8px 14px",
        borderRadius: "8px",
        background: "rgba(20, 22, 28, 0.86)",
        color: "#F4F6FA",
        fontSize: "13px",
        fontFamily: "Microsoft YaHei UI, Segoe UI, sans-serif",
        boxShadow: "0 4px 16px rgba(0, 0, 0, 0.35)",
        pointerEvents: "none",
        transition: "opacity 160ms ease"
      });
      document.documentElement.appendChild(hud);
    }
    hud.textContent = text;
    hud.style.opacity = "1";
    clearTimeout(hudTimer);
    hudTimer = setTimeout(() => {
      if (hud) hud.style.opacity = "0";
    }, 1300);
  }

  class VideoDelayer {
    constructor(video) {
      this.video = video;
      this.queue = [];
      this.canvas = null;
      this.ctx = null;
      this.delayMs = 0;
      this.active = false;
      this.drmBlocked = false;
      this.capturing = false;
      this.hiddenVideo = false;
      this.originalOpacity = null;
      this.lastDrawn = null;
      this.captureMode = null;
      this.captureHandle = null;
      this.rafHandle = null;
      this.resizeObserver = null;

      this.onStopEvent = () => this.resetStream();
      this.onPlayEvent = () => this.syncState();
      video.addEventListener("pause", this.onStopEvent);
      video.addEventListener("seeking", this.onStopEvent);
      video.addEventListener("ended", this.onStopEvent);
      video.addEventListener("emptied", this.onStopEvent);
      video.addEventListener("play", this.onPlayEvent);
      video.addEventListener("playing", this.onPlayEvent);
    }

    setDelay(ms) {
      this.delayMs = Math.max(0, ms | 0);
      if (this.delayMs === 0) {
        this.stop();
      } else {
        this.syncState();
      }
    }

    syncState() {
      if (this.drmBlocked || this.delayMs <= 0 || document.hidden || this.video.paused || this.video.ended || this.video.readyState < 2) {
        this.stop();
        return;
      }
      if (!this.active) {
        this.start();
      }
    }

    ensureCanvas() {
      if (this.canvas && this.canvas.isConnected) return;
      const parent = this.video.parentElement;
      if (!parent) return;

      const canvas = document.createElement("canvas");
      canvas.setAttribute("data-winpod-sync", "1");
      Object.assign(canvas.style, {
        position: "absolute",
        pointerEvents: "none",
        background: "transparent",
        display: "none"
      });
      this.video.insertAdjacentElement("afterend", canvas);
      this.canvas = canvas;
      this.ctx = canvas.getContext("2d", { alpha: false });
      this.resizeObserver = new ResizeObserver(() => this.syncCanvasBounds());
      this.resizeObserver.observe(this.video);
      this.syncCanvasBounds();
    }

    syncCanvasBounds() {
      if (!this.canvas || !this.video.parentElement) return;
      const vRect = this.video.getBoundingClientRect();
      const parent = this.canvas.offsetParent || this.video.parentElement;
      const pRect = parent.getBoundingClientRect();
      if (vRect.width <= 0 || vRect.height <= 0) return;

      const vStyle = getComputedStyle(this.video);
      this.canvas.style.left = `${vRect.left - pRect.left}px`;
      this.canvas.style.top = `${vRect.top - pRect.top}px`;
      this.canvas.style.width = `${vRect.width}px`;
      this.canvas.style.height = `${vRect.height}px`;
      this.canvas.style.zIndex = vStyle.zIndex === "auto" ? "1" : vStyle.zIndex;

      const dpr = Math.min(window.devicePixelRatio || 1, 2);
      const targetW = Math.max(2, Math.round(vRect.width * dpr));
      const targetH = Math.max(2, Math.round(vRect.height * dpr));
      if (this.canvas.width !== targetW || this.canvas.height !== targetH) {
        this.canvas.width = targetW;
        this.canvas.height = targetH;
      }
    }

    hideOriginalVideo() {
      if (this.hiddenVideo) return;
      this.originalOpacity = this.video.style.getPropertyValue("opacity");
      this.video.style.setProperty("opacity", "0", "important");
      this.hiddenVideo = true;
    }

    restoreOriginalVideo() {
      if (!this.hiddenVideo) return;
      if (this.originalOpacity) {
        this.video.style.setProperty("opacity", this.originalOpacity);
      } else {
        this.video.style.removeProperty("opacity");
      }
      this.hiddenVideo = false;
    }

    flushQueue() {
      while (this.queue.length > 0) {
        const entry = this.queue.shift();
        try { entry.bitmap.close(); } catch {}
      }
      this.lastDrawn = null;
    }

    resetStream() {
      this.flushQueue();
      if (this.canvas) this.canvas.style.display = "none";
      this.restoreOriginalVideo();
    }

    start() {
      if (this.active || this.drmBlocked) return;
      this.ensureCanvas();
      if (!this.canvas || !this.ctx) return;
      this.active = true;
      this.scheduleCapture();
      this.scheduleRender();
    }

    stop() {
      if (!this.active && this.queue.length === 0 && !this.hiddenVideo) return;
      this.active = false;
      if (this.captureHandle !== null) {
        if (this.captureMode === "vfc" && typeof this.video.cancelVideoFrameCallback === "function") {
          this.video.cancelVideoFrameCallback(this.captureHandle);
        } else {
          cancelAnimationFrame(this.captureHandle);
        }
        this.captureHandle = null;
      }
      if (this.rafHandle !== null) {
        cancelAnimationFrame(this.rafHandle);
        this.rafHandle = null;
      }
      this.resetStream();
    }

    destroy() {
      this.stop();
      this.video.removeEventListener("pause", this.onStopEvent);
      this.video.removeEventListener("seeking", this.onStopEvent);
      this.video.removeEventListener("ended", this.onStopEvent);
      this.video.removeEventListener("emptied", this.onStopEvent);
      this.video.removeEventListener("play", this.onPlayEvent);
      this.video.removeEventListener("playing", this.onPlayEvent);
      this.resizeObserver?.disconnect();
      this.canvas?.remove();
      this.canvas = null;
      this.ctx = null;
    }

    scheduleCapture() {
      if (!this.active) return;
      const step = async () => {
        if (!this.active) return;
        await this.captureFrame();
        if (this.active) this.scheduleCapture();
      };
      if (typeof this.video.requestVideoFrameCallback === "function") {
        this.captureMode = "vfc";
        this.captureHandle = this.video.requestVideoFrameCallback(step);
      } else {
        this.captureMode = "raf";
        this.captureHandle = requestAnimationFrame(step);
      }
    }

    async captureFrame() {
      if (this.capturing || this.video.readyState < 2 || this.video.videoWidth === 0 || this.video.videoHeight === 0) return;
      this.capturing = true;
      const capturedAt = performance.now();
      try {
        const vw = this.video.videoWidth;
        const vh = this.video.videoHeight;
        const bitmap = vw > 1920
          ? await createImageBitmap(this.video, {
              resizeWidth: 1920,
              resizeHeight: Math.max(2, Math.round((1920 * vh) / vw)),
              resizeQuality: "medium"
            })
          : await createImageBitmap(this.video);

        if (!this.active) {
          bitmap.close();
          return;
        }
        this.queue.push({ time: capturedAt, bitmap });
        while (this.queue.length > 48) {
          const evicted = this.queue.shift();
          try { evicted.bitmap.close(); } catch {}
        }
      } catch (err) {
        if (err && (err.name === "SecurityError" || err.name === "NotSupportedError")) {
          this.drmBlocked = true;
          notifyDrm(true);
          this.stop();
        }
      } finally {
        this.capturing = false;
      }
    }

    scheduleRender() {
      if (!this.active) return;
      this.rafHandle = requestAnimationFrame(() => {
        this.renderFrame();
        if (this.active) this.scheduleRender();
      });
    }

    renderFrame() {
      if (!this.active || !this.canvas || !this.ctx) return;
      if (this.queue.length === 0) return;

      const targetTime = performance.now() - this.delayMs;
      if (this.queue[0].time > targetTime) return;

      while (this.queue.length >= 2 && this.queue[1].time <= targetTime) {
        const obsolete = this.queue.shift();
        try { obsolete.bitmap.close(); } catch {}
      }

      const current = this.queue[0];
      if (!current || current === this.lastDrawn) return;
      this.lastDrawn = current;

      this.canvas.style.display = "block";
      this.syncCanvasBounds();
      const cw = this.canvas.width;
      const ch = this.canvas.height;
      const bw = current.bitmap.width;
      const bh = current.bitmap.height;
      if (cw <= 0 || ch <= 0 || bw <= 0 || bh <= 0) return;

      const fit = getComputedStyle(this.video).objectFit;
      const scale = fit === "cover" ? Math.max(cw / bw, ch / bh) : Math.min(cw / bw, ch / bh);
      const dw = bw * scale;
      const dh = bh * scale;
      const dx = (cw - dw) / 2;
      const dy = (ch - dh) / 2;

      this.ctx.fillStyle = "#000";
      this.ctx.fillRect(0, 0, cw, ch);
      this.ctx.drawImage(current.bitmap, dx, dy, dw, dh);
      this.hideOriginalVideo();
    }
  }

  function notifyDrm(blocked) {
    try {
      port?.postMessage({ type: "drm-status", blocked });
    } catch {}
  }

  function connectPort() {
    if (port) return;
    try {
      port = chrome.runtime.connect({ name: "winpod-video" });
      port.postMessage({ type: "hello", host: location.hostname });
      port.onMessage.addListener((msg) => {
        if (msg?.type === "state") {
          desiredDelayMs = Number(msg.delayMs) || 0;
          for (const ctrl of controllers.values()) {
            ctrl.setDelay(desiredDelayMs);
          }
        }
      });
      port.onDisconnect.addListener(() => {
        port = null;
      });
    } catch {
      port = null;
    }
  }

  function scanVideos() {
    const videos = new Set(document.querySelectorAll("video"));
    for (const [video, ctrl] of controllers.entries()) {
      if (!videos.has(video) || !video.isConnected) {
        ctrl.destroy();
        controllers.delete(video);
      }
    }
    for (const video of videos) {
      if (!controllers.has(video)) {
        const ctrl = new VideoDelayer(video);
        controllers.set(video, ctrl);
        ctrl.setDelay(desiredDelayMs);
      }
    }
    if (controllers.size > 0) {
      connectPort();
    }
  }

  document.addEventListener("visibilitychange", () => {
    for (const ctrl of controllers.values()) {
      ctrl.syncState();
    }
  });

  window.addEventListener("keydown", (e) => {
    if (!e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
    if (e.code !== "BracketLeft" && e.code !== "BracketRight") return;
    if (e.target && (/^(INPUT|TEXTAREA|SELECT)$/i.test(e.target.tagName) || e.target.isContentEditable)) return;
    if (controllers.size === 0) return;
    e.preventDefault();
    const delta = e.code === "BracketLeft" ? -10 : 10;
    try {
      chrome.runtime.sendMessage({ type: "nudge-offset", delta, host: location.hostname }, (resp) => {
        if (chrome.runtime.lastError || !resp) return;
        showHud(`WinPod 画面延迟：${resp.delayMs} ms`);
      });
    } catch {}
  });

  const observer = new MutationObserver(() => scanVideos());
  observer.observe(document.documentElement, { childList: true, subtree: true });
  scanVideos();
})();
