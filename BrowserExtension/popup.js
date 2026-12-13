const statusPill = document.getElementById("statusPill");
const deviceLine = document.getElementById("deviceLine");
const effectiveDelay = document.getElementById("effectiveDelay");
const drmWarn = document.getElementById("drmWarn");
const enabledToggle = document.getElementById("enabledToggle");
const autoFollowToggle = document.getElementById("autoFollowToggle");
const siteRow = document.getElementById("siteRow");
const siteLabel = document.getElementById("siteLabel");
const siteToggle = document.getElementById("siteToggle");
const sliderTitle = document.getElementById("sliderTitle");
const sliderValue = document.getElementById("sliderValue");
const delaySlider = document.getElementById("delaySlider");

let currentHost = "";
let currentTabId = null;
let state = null;

function send(message) {
  return new Promise((resolve) => {
    chrome.runtime.sendMessage(message, (resp) => resolve(resp));
  });
}

function render(resp) {
  if (!resp) return;
  state = resp;
  const { prefs, winpod, delayMs, drmBlocked } = resp;

  if (winpod.online && winpod.active) {
    statusPill.textContent = "已连接";
    statusPill.className = "pill on";
    const calText = winpod.calibrated_offset_ms != null ? `已校准 ${winpod.calibrated_offset_ms} ms` : `目标 ${winpod.latency_ms} ms`;
    deviceLine.textContent = `${winpod.device || "HomePod"} · ${calText}`;
  } else if (winpod.online) {
    statusPill.textContent = winpod.status || "未连接";
    statusPill.className = "pill";
    deviceLine.textContent = "WinPod 待机中（未输出到 HomePod）";
  } else {
    statusPill.textContent = "离线";
    statusPill.className = "pill";
    deviceLine.textContent = "未检测到本机 WinPod，可在下方手动设置延迟";
  }

  effectiveDelay.textContent = `${delayMs} ms`;
  drmWarn.style.display = drmBlocked ? "block" : "none";

  enabledToggle.checked = prefs.enabled;
  autoFollowToggle.checked = prefs.autoFollow;

  if (currentHost) {
    siteRow.style.display = "flex";
    siteLabel.textContent = `在 ${currentHost} 启用`;
    siteToggle.checked = !prefs.disabledHosts?.[currentHost];
  }

  if (prefs.autoFollow) {
    sliderTitle.textContent = "网页额外微调偏移";
    delaySlider.min = "-150";
    delaySlider.max = "200";
    delaySlider.value = String(prefs.manualOffsetMs);
    sliderValue.textContent = `${prefs.manualOffsetMs >= 0 ? "+" : ""}${prefs.manualOffsetMs} ms`;
  } else {
    sliderTitle.textContent = "手动固定画面延迟";
    delaySlider.min = "0";
    delaySlider.max = "500";
    delaySlider.value = String(prefs.manualDelayMs);
    sliderValue.textContent = `${prefs.manualDelayMs} ms`;
  }
}

async function savePatch(patch) {
  const resp = await send({ type: "update-prefs", prefs: patch, host: currentHost });
  render({ ...state, ...resp });
}

enabledToggle.addEventListener("change", () => savePatch({ enabled: enabledToggle.checked }));
autoFollowToggle.addEventListener("change", () => savePatch({ autoFollow: autoFollowToggle.checked }));

siteToggle.addEventListener("change", () => {
  if (!currentHost) return;
  const nextHosts = { ...(state?.prefs?.disabledHosts || {}) };
  if (siteToggle.checked) delete nextHosts[currentHost];
  else nextHosts[currentHost] = true;
  savePatch({ disabledHosts: nextHosts });
});

delaySlider.addEventListener("input", () => {
  const v = Number(delaySlider.value);
  if (state?.prefs?.autoFollow) {
    sliderValue.textContent = `${v >= 0 ? "+" : ""}${v} ms`;
    savePatch({ manualOffsetMs: v });
  } else {
    sliderValue.textContent = `${v} ms`;
    savePatch({ manualDelayMs: v });
  }
});

document.getElementById("minus10").addEventListener("click", async () => {
  const resp = await send({ type: "nudge-offset", delta: -10, host: currentHost });
  render({ ...state, ...resp });
});

document.getElementById("plus10").addEventListener("click", async () => {
  const resp = await send({ type: "nudge-offset", delta: 10, host: currentHost });
  render({ ...state, ...resp });
});

document.getElementById("resetOffset").addEventListener("click", () => {
  if (state?.prefs?.autoFollow) savePatch({ manualOffsetMs: 0 });
  else savePatch({ manualDelayMs: 200 });
});

(async () => {
  const tabs = await chrome.tabs.query({ active: true, currentWindow: true });
  const tab = tabs?.[0];
  currentTabId = tab?.id ?? null;
  try {
    currentHost = tab?.url && tab.url.startsWith("http") ? new URL(tab.url).hostname : "";
  } catch {
    currentHost = "";
  }
  const resp = await send({ type: "get-state", host: currentHost, tabId: currentTabId });
  render(resp);
})();
