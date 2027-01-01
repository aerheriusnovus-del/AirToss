(function () {
  'use strict';

  const I18N = window.AirTossI18n;
  const $ = (sel, root) => (root || document).querySelector(sel);
  const $$ = (sel, root) => Array.from((root || document).querySelectorAll(sel));
  const reduceMotionMQ = window.matchMedia('(prefers-reduced-motion: reduce)');
  const finePointerMQ = window.matchMedia('(hover: hover) and (pointer: fine)');

  document.addEventListener('airtoss:langchange', () => {});

  // Mobile navigation
  const menuBtn = $('#menuToggle');
  const mobileNav = $('#mobileNav');
  function setMenuOpen(open) {
    if (!menuBtn || !mobileNav) return;
    mobileNav.hidden = !open;
    menuBtn.setAttribute('aria-expanded', String(open));
    menuBtn.setAttribute('aria-label', open ? I18N.t('a11y.menuClose') : I18N.t('a11y.menu'));
  }
  if (menuBtn && mobileNav) {
    menuBtn.addEventListener('click', () => setMenuOpen(mobileNav.hidden));
    mobileNav.addEventListener('click', (e) => {
      if (e.target.closest('a')) setMenuOpen(false);
    });
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && !mobileNav.hidden) {
        setMenuOpen(false);
        menuBtn.focus();
      }
    });
    window.addEventListener('resize', () => {
      if (window.innerWidth >= 1024 && !mobileNav.hidden) setMenuOpen(false);
    });
  }

  const langToggle = $('#langToggle');
  if (langToggle) {
    langToggle.addEventListener('click', () => {
      I18N.applyLang(I18N.lang === 'zh-CN' ? 'en' : 'zh-CN');
    });
  }

  // Section 2: capture source explorer
  let currentSource = 'win-system';
  const sourceButtons = $$('.source-btn[data-source]');
  const sourceTitle = $('#sourceTitle');
  const sourceDesc = $('#sourceDesc');
  const sourceNote = $('#sourceNote');
  const pipeSrcTitle = $('#pipeSrcTitle');
  const pipeSrcSub = $('#pipeSrcSub');

  function renderSource(animate) {
    const data = I18N.sources()[currentSource];
    if (!data) return;
    if (sourceTitle) sourceTitle.textContent = data.title;
    if (sourceDesc) sourceDesc.textContent = data.desc;
    if (sourceNote) sourceNote.textContent = data.note;
    if (pipeSrcTitle) pipeSrcTitle.textContent = data.pipe || data.top;
    if (pipeSrcSub) pipeSrcSub.textContent = data.sub;
    if (animate && window.gsap && !reduceMotionMQ.matches) {
      window.gsap.fromTo('.source-readout', { opacity: 0.35, y: 6 }, { opacity: 1, y: 0, duration: 0.26, ease: 'power2.out', overwrite: true });
    }
  }
  sourceButtons.forEach((btn) => {
    btn.addEventListener('click', () => {
      currentSource = btn.getAttribute('data-source');
      sourceButtons.forEach((b) => b.setAttribute('aria-pressed', String(b === btn)));
      renderSource(true);
    });
  });
  document.addEventListener('airtoss:langchange', () => renderSource(false));

  // Section 3: per-app routing bench
  const DEFAULT_APPS = [
    { vol: 90, route: 'airplay', muted: false },
    { vol: 65, route: 'airplay', muted: false },
    { vol: 80, route: 'local', muted: false },
    { vol: 75, route: 'local', muted: false }
  ];
  let apps = DEFAULT_APPS.map((a) => ({ ...a }));
  const SRC_Y = [47, 119, 191, 263];
  const DST_Y_AIRPLAY = [70, 94, 110, 124];
  const DST_Y_LOCAL = [244, 262, 282, 298];

  const rangeInputs = $$('input[data-vol-idx]');
  const routeSelects = $$('select[data-route-idx]');
  const muteButtons = $$('.mute-btn[data-mute-idx]');

  function curveD(sy, dy) {
    return `M 156 ${sy} C 272 ${sy}, 280 ${dy}, 396 ${dy}`;
  }

  function renderMixer() {
    let airCount = 0;
    apps.forEach((app, i) => {
      const active = app.route === 'airplay' && !app.muted && app.vol > 0;
      if (active) airCount += 1;
      const targetY = app.route === 'airplay' ? DST_Y_AIRPLAY[i] : DST_Y_LOCAL[i];
      const d = curveD(SRC_Y[i], targetY);
      const path = $(`[data-route-path="${i}"]`);
      const flow = $(`[data-route-flow="${i}"]`);
      const box = $(`[data-route-box="${i}"]`);
      const sub = $(`[data-route-sub="${i}"]`);
      const out = $(`[data-vol-out="${i}"]`);
      const input = rangeInputs.find((el) => Number(el.getAttribute('data-vol-idx')) === i);
      const select = routeSelects.find((el) => Number(el.getAttribute('data-route-idx')) === i);
      const muteBtn = muteButtons.find((el) => Number(el.getAttribute('data-mute-idx')) === i);

      if (input && Number(input.value) !== app.vol) input.value = String(app.vol);
      if (select && select.value !== app.route) select.value = app.route;
      if (out) out.textContent = `${app.vol}%`;
      if (sub) sub.textContent = app.muted || app.vol === 0 ? I18N.t('s3.mute') : `${app.vol}%`;
      if (muteBtn) {
        muteBtn.setAttribute('aria-pressed', String(app.muted));
        muteBtn.textContent = app.muted ? I18N.t('s3.unmute') : I18N.t('s3.mute');
      }
      if (path) {
        path.setAttribute('d', d);
        path.setAttribute('stroke-width', (active ? 2 + (app.vol / 100) * 5.5 : 2).toFixed(2));
        path.style.strokeOpacity = active ? '0.88' : '0.14';
        path.classList.toggle('route-path-local', app.route !== 'airplay');
      }
      if (flow) {
        flow.setAttribute('d', d);
        flow.classList.toggle('is-flowing', active);
      }
      if (box) box.classList.toggle('route-node-active', active);
    });
    const summary = $('#mixerSummary');
    if (summary) {
      summary.textContent = I18N.t('s3.sumTemplate')
        .replace('{n}', String(airCount))
        .replace('{m}', String(apps.length - airCount));
    }
  }

  rangeInputs.forEach((input) => {
    input.addEventListener('input', () => {
      const i = Number(input.getAttribute('data-vol-idx'));
      apps[i].vol = Number(input.value);
      if (apps[i].vol > 0) apps[i].muted = false;
      renderMixer();
    });
  });
  routeSelects.forEach((select) => {
    select.addEventListener('change', () => {
      const i = Number(select.getAttribute('data-route-idx'));
      apps[i].route = select.value;
      renderMixer();
    });
  });
  muteButtons.forEach((btn) => {
    btn.addEventListener('click', () => {
      const i = Number(btn.getAttribute('data-mute-idx'));
      apps[i].muted = !apps[i].muted;
      renderMixer();
    });
  });
  const mixerReset = $('#mixerReset');
  if (mixerReset) {
    mixerReset.addEventListener('click', () => {
      apps = DEFAULT_APPS.map((a) => ({ ...a }));
      renderMixer();
    });
  }
  document.addEventListener('airtoss:langchange', renderMixer);

  // Section 4: live latency transition model
  const FLOOR_MS = 120;
  const CEIL_MS = 320;
  const X0 = 52;
  const X1 = 704;
  const latencySlider = $('#latencySlider');
  const targetValEl = $('#latencyTargetVal');
  const estValEl = $('#latencyEstVal');
  const effLine = $('#chartEffectiveLine');
  const queueArea = $('#chartQueueArea');
  const targetLine = $('#chartTargetLine');
  const statusPill = $('#latencyStatusPill');
  const modeNote = $('#latencyModeNote');
  const reconfigBand = $('#reconfigBand');
  const presetBtns = $$('[data-latency-preset]');
  const algoBtns = $$('[data-algo]');
  const labPanel = $('.latency-lab');

  const model = {
    target: 240,
    current: 240,
    algo: 'wsola',
    mode: 'stable',
    lastWasReconfig: false,
    samples: [],
    reconfigPhase: 'none',
    reconfigStart: 0,
    reconfigTime: null,
    settleTimer: 0,
    lastFrame: 0,
    rafId: 0,
    inView: false
  };

  function yOf(ms) { return 232 - (ms - 100) * 0.56; }
  function xOf(t, now) { return X0 + ((t - (now - 8000)) / 8000) * (X1 - X0); }

  function initSamples() {
    const now = performance.now();
    model.samples = [];
    for (let i = 140; i >= 0; i -= 1) {
      const t = now - i * 56;
      model.samples.push({ t, v: 240 + Math.sin(i * 0.11) * 0.9 });
    }
  }

  function drawLatencyChart(now) {
    const N = 140;
    const pts = [];
    let si = 0;
    for (let i = 0; i <= N; i += 1) {
      const t = now - 8000 + (i / N) * 8000;
      while (si < model.samples.length - 2 && model.samples[si + 1].t < t) si += 1;
      const a = model.samples[si];
      const b = model.samples[Math.min(si + 1, model.samples.length - 1)];
      const span = b.t - a.t || 1;
      const k = Math.max(0, Math.min(1, (t - a.t) / span));
      let v = a.v + (b.v - a.v) * k;
      if (model.mode === 'wsola') v += Math.sin(i * 0.5) * 0.65;
      pts.push([X0 + (i / N) * (X1 - X0), yOf(v)]);
    }
    const lineD = pts.map((p, idx) => `${idx === 0 ? 'M' : 'L'} ${p[0].toFixed(1)} ${p[1].toFixed(1)}`).join(' ');
    if (effLine) effLine.setAttribute('d', lineD);
    if (queueArea) {
      const bottom = [...pts].reverse().map((p) => `${p[0].toFixed(1)} ${(p[1] + 24).toFixed(1)}`).join(' L ');
      queueArea.setAttribute('d', `M ${lineD.slice(2)} L ${bottom} Z`);
    }
    const ty = yOf(model.target).toFixed(1);
    if (targetLine) {
      targetLine.setAttribute('y1', ty);
      targetLine.setAttribute('y2', ty);
    }
    if (reconfigBand) {
      if (model.reconfigTime && now - model.reconfigTime < 8000) {
        reconfigBand.setAttribute('x', xOf(model.reconfigTime, now).toFixed(1));
        reconfigBand.setAttribute('visibility', 'visible');
      } else {
        reconfigBand.setAttribute('visibility', 'hidden');
      }
    }
    if (estValEl) estValEl.textContent = String(Math.round(model.current));
  }

  function setStatusUI() {
    if (!statusPill || !modeNote) return;
    statusPill.classList.remove('status-pill-warn', 'status-pill-ok');
    if (model.mode === 'wsola') {
      statusPill.textContent = I18N.t('s4.stateWsola');
      modeNote.textContent = I18N.t('s4.wsolaNote');
    } else if (model.mode === 'resample') {
      statusPill.textContent = I18N.t('s4.stateResample');
      modeNote.textContent = I18N.t('s4.resampleNote');
    } else if (model.mode === 'reconfig') {
      statusPill.classList.add('status-pill-warn');
      statusPill.textContent = I18N.t('s4.stateReconfig');
      modeNote.textContent = I18N.t('s4.reconfigNote');
    } else {
      statusPill.classList.add('status-pill-ok');
      statusPill.textContent = I18N.t('s4.stateStable');
      modeNote.textContent = model.lastWasReconfig ? I18N.t('s4.settledReconfigNote') : I18N.t('s4.stableNote');
    }
  }

  function pushSample(now, value) {
    model.samples.push({ t: now, v: value });
    while (model.samples.length > 2 && model.samples[0].t < now - 8200) model.samples.shift();
  }

  function tickLatency(now) {
    model.rafId = 0;
    const dt = Math.min(0.05, Math.max(0.001, (now - (model.lastFrame || now - 16)) / 1000));
    model.lastFrame = now;

    if (model.mode === 'reconfig') {
      const elapsed = (now - model.reconfigStart) / 1000;
      if (elapsed < 0.32) {
        model.current = model.current - Math.sin((elapsed / 0.32) * Math.PI) * 10 * dt * 6;
      } else {
        model.current = model.target;
        model.reconfigPhase = 'done';
      }
      if (elapsed > 1.25) {
        model.mode = 'stable';
        model.lastWasReconfig = true;
        setStatusUI();
      }
    } else if (model.mode === 'wsola' || model.mode === 'resample') {
      const diff = model.target - model.current;
      const rate = model.algo === 'wsola' ? 3.4 : 2.1;
      const maxSlew = model.algo === 'wsola' ? 165 : 98;
      const step = Math.sign(diff) * Math.min(Math.abs(diff), Math.min(Math.abs(diff) * rate * dt, maxSlew * dt));
      model.current += step;
      if (Math.abs(model.target - model.current) < 0.5) {
        model.current = model.target;
        model.mode = 'stable';
        model.lastWasReconfig = false;
        setStatusUI();
      }
    }

    pushSample(now, model.current);
    drawLatencyChart(now);
    if (model.inView && !document.hidden && !reduceMotionMQ.matches) {
      model.rafId = window.requestAnimationFrame(tickLatency);
    }
  }

  function ensureLoop() {
    if (reduceMotionMQ.matches || !model.inView || document.hidden) return;
    if (!model.rafId) {
      model.lastFrame = performance.now();
      model.rafId = window.requestAnimationFrame(tickLatency);
    }
  }

  function setLatencyTarget(val, fromSlider) {
    const v = Math.max(120, Math.min(480, Math.round(Number(val) / 5) * 5));
    model.target = v;
    if (targetValEl) targetValEl.textContent = String(v);
    if (latencySlider && !fromSlider) latencySlider.value = String(v);
    presetBtns.forEach((b) => b.setAttribute('aria-pressed', String(Number(b.getAttribute('data-latency-preset')) === v)));

    if (reduceMotionMQ.matches) {
      model.current = v;
      model.mode = 'stable';
      model.lastWasReconfig = v > CEIL_MS || v < FLOOR_MS;
      model.reconfigTime = model.lastWasReconfig ? performance.now() : null;
      pushSample(performance.now(), model.current);
      drawLatencyChart(performance.now());
      setStatusUI();
      return;
    }

    if (v > CEIL_MS || v < FLOOR_MS) {
      model.mode = 'reconfig';
      model.reconfigStart = performance.now();
      model.reconfigTime = model.reconfigStart;
    } else {
      model.mode = model.algo === 'wsola' ? 'wsola' : 'resample';
    }
    setStatusUI();
    ensureLoop();
  }

  if (latencySlider) {
    latencySlider.addEventListener('input', () => setLatencyTarget(latencySlider.value, true));
  }
  presetBtns.forEach((btn) => {
    btn.addEventListener('click', () => setLatencyTarget(Number(btn.getAttribute('data-latency-preset')), false));
  });
  algoBtns.forEach((btn) => {
    btn.addEventListener('click', () => {
      model.algo = btn.getAttribute('data-algo');
      algoBtns.forEach((b) => b.setAttribute('aria-pressed', String(b === btn)));
      if (model.target <= CEIL_MS && model.target >= FLOOR_MS && Math.abs(model.target - model.current) > 0.5) {
        model.mode = model.algo === 'wsola' ? 'wsola' : 'resample';
        setStatusUI();
        ensureLoop();
      }
    });
  });
  document.addEventListener('airtoss:langchange', setStatusUI);
  reduceMotionMQ.addEventListener('change', () => {
    if (reduceMotionMQ.matches && model.rafId) {
      window.cancelAnimationFrame(model.rafId);
      model.rafId = 0;
      model.current = model.target;
      model.mode = 'stable';
      setStatusUI();
      drawLatencyChart(performance.now());
    } else {
      ensureLoop();
    }
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden && model.rafId) {
      window.cancelAnimationFrame(model.rafId);
      model.rafId = 0;
    } else {
      ensureLoop();
    }
  });
  if (labPanel && 'IntersectionObserver' in window) {
    new IntersectionObserver((entries) => {
      model.inView = entries[0].isIntersecting;
      if (model.inView) ensureLoop();
      else if (model.rafId) {
        window.cancelAnimationFrame(model.rafId);
        model.rafId = 0;
      }
    }, { threshold: 0.12 }).observe(labPanel);
  } else {
    model.inView = true;
  }
  initSamples();
  drawLatencyChart(performance.now());

  // Section 5: Handoff choreography
  let handoffStep = 0;
  let handoffMode = 'step';
  let handoffTimers = [];
  const stepBtns = $$('[data-handoff-step]');
  const arcWin = $('#relayArcWin');
  const arcAnd = $('#relayArcAnd');
  const flowWin = $('#relayFlowWin');
  const flowAnd = $('#relayFlowAnd');
  const winBox = $('#relayWinBox');
  const andBox = $('#relayAndBox');
  const winSub = $('#relayWinSub');
  const andSub = $('#relayAndSub');
  const handoffStatus = $('#handoffStatus');
  const handoffDesc = $('#handoffDesc');
  const handoffProgress = $('#handoffProgress');

  function clearHandoffTimers() {
    handoffTimers.forEach((id) => window.clearTimeout(id));
    handoffTimers = [];
  }

  function renderHandoff(updateProgress) {
    const rt = I18N.runtime();
    stepBtns.forEach((b) => b.setAttribute('aria-pressed', String(handoffMode === 'step' && Number(b.getAttribute('data-handoff-step')) === handoffStep)));
    [arcWin, arcAnd, winBox, andBox].forEach((el) => {
      if (!el) return;
      el.classList.remove('relay-arc-live', 'relay-arc-prep', 'relay-node-on');
    });
    if (flowWin) flowWin.classList.remove('is-flowing');
    if (flowAnd) flowAnd.classList.remove('is-flowing');

    if (handoffMode === 'fail') {
      const failCopy = I18N.handoffFail();
      arcWin.classList.add('relay-arc-live');
      arcAnd.classList.add('relay-arc-prep');
      flowWin.classList.add('is-flowing');
      winBox.classList.add('relay-node-on');
      if (winSub) winSub.textContent = rt.winKeep;
      if (andSub) andSub.textContent = rt.andFail;
      if (handoffStatus) handoffStatus.textContent = failCopy.status;
      if (handoffDesc) handoffDesc.textContent = failCopy.desc;
      if (updateProgress && handoffProgress) handoffProgress.style.transform = 'scaleX(0.25)';
      return;
    }

    const copy = I18N.handoffStates()[handoffStep];
    if (winSub) winSub.textContent = handoffStep === 2 ? rt.winReleased : handoffStep === 1 ? rt.winIdle : rt.winPlay;
    if (andSub) andSub.textContent = handoffStep === 0 ? rt.andReady : handoffStep === 1 ? rt.andLive : rt.andPlaying;
    if (handoffStatus) handoffStatus.textContent = copy.status;
    if (handoffDesc) handoffDesc.textContent = copy.desc;

    if (handoffStep < 2) {
      arcWin.classList.add('relay-arc-live');
      winBox.classList.add('relay-node-on');
      flowWin.classList.add('is-flowing');
    }
    if (handoffStep === 0) {
      arcAnd.classList.add('relay-arc-prep');
    } else {
      arcAnd.classList.add('relay-arc-live');
      andBox.classList.add('relay-node-on');
      flowAnd.classList.add('is-flowing');
    }
    if (updateProgress && handoffProgress) {
      handoffProgress.style.transform = `scaleX(${((handoffStep + 1) / 3).toFixed(3)})`;
    }
  }

  stepBtns.forEach((btn) => {
    btn.addEventListener('click', () => {
      clearHandoffTimers();
      handoffMode = 'step';
      handoffStep = Number(btn.getAttribute('data-handoff-step'));
      renderHandoff(true);
    });
  });
  const handoffPlay = $('#handoffPlay');
  if (handoffPlay) {
    handoffPlay.addEventListener('click', () => {
      clearHandoffTimers();
      handoffMode = 'step';
      handoffStep = 0;
      renderHandoff(false);
      if (handoffProgress) handoffProgress.style.transform = 'scaleX(0)';
      if (reduceMotionMQ.matches) {
        handoffStep = 2;
        renderHandoff(true);
        return;
      }
      handoffTimers.push(window.setTimeout(() => {
        handoffStep = 1;
        renderHandoff(true);
      }, 1500));
      handoffTimers.push(window.setTimeout(() => {
        handoffStep = 2;
        renderHandoff(true);
      }, 3000));
      handoffTimers.push(window.setTimeout(clearHandoffTimers, 4400));
    });
  }
  const handoffFail = $('#handoffFail');
  if (handoffFail) {
    handoffFail.addEventListener('click', () => {
      clearHandoffTimers();
      handoffMode = 'fail';
      renderHandoff(true);
    });
  }
  const handoffReset = $('#handoffReset');
  if (handoffReset) {
    handoffReset.addEventListener('click', () => {
      clearHandoffTimers();
      handoffMode = 'step';
      handoffStep = 0;
      renderHandoff(false);
      if (handoffProgress) handoffProgress.style.transform = 'scaleX(0)';
    });
  }
  document.addEventListener('airtoss:langchange', () => { renderHandoff(false); layoutRelay(); });
  renderHandoff(false);

  // Responsive relay diagram geometry: horizontal fan on wide screens, vertical fan on phones
  const relayMobileMQ = window.matchMedia('(max-width: 44rem)');
  const relaySvg = $('#relaySvg');
  const iconWin = $('#iconWin');
  const iconAnd = $('#iconAnd');
  const iconSink = $('#iconSink');
  function setAttrs(el, attrs) {
    if (el) Object.entries(attrs).forEach(([k, v]) => el.setAttribute(k, String(v)));
  }
  function layoutRelay() {
    if (!relaySvg) return;
    const mobile = relayMobileMQ.matches;
    relaySvg.classList.toggle('is-mobile', mobile);
    const winD = mobile
      ? 'M 138 228 C 148 172, 166 144, 174 102'
      : 'M 228 75 C 370 75, 380 120, 532 128';
    const andD = mobile
      ? 'M 222 228 C 212 172, 194 144, 186 102'
      : 'M 228 221 C 370 221, 380 170, 532 160';
    ['#relayArcWin', '#relayFlowWin'].forEach((s) => setAttrs($(s), { d: winD }));
    ['#relayArcAnd', '#relayFlowAnd'].forEach((s) => setAttrs($(s), { d: andD }));

    if (mobile) {
      relaySvg.setAttribute('viewBox', '0 0 360 348');
      setAttrs($('#relayWinBox'), { x: 6, y: 228, width: 168, height: 108 });
      setAttrs($('#relayAndBox'), { x: 186, y: 228, width: 168, height: 108 });
      setAttrs($('#relaySinkBox'), { x: 98, y: 10, width: 164, height: 92 });
      if (iconWin) iconWin.setAttribute('transform', 'translate(90, 254)');
      if (iconAnd) iconAnd.setAttribute('transform', 'translate(270, 254)');
      if (iconSink) iconSink.setAttribute('transform', 'translate(180, 34)');
      setAttrs($('#relayWinLabel'), { x: 90, y: 286 });
      setAttrs($('#relayWinSub'), { x: 90, y: 312 });
      setAttrs($('#relayAndLabel'), { x: 270, y: 286 });
      setAttrs($('#relayAndSub'), { x: 270, y: 312 });
      setAttrs($('#relaySinkLabel'), { x: 180, y: 64 });
      setAttrs($('#relaySinkSub'), { x: 180, y: 86 });
    } else {
      relaySvg.setAttribute('viewBox', '0 0 760 290');
      setAttrs($('#relayWinBox'), { x: 24, y: 26, width: 204, height: 98 });
      setAttrs($('#relayAndBox'), { x: 24, y: 172, width: 204, height: 98 });
      setAttrs($('#relaySinkBox'), { x: 532, y: 92, width: 204, height: 104 });
      if (iconWin) iconWin.setAttribute('transform', 'translate(126, 50)');
      if (iconAnd) iconAnd.setAttribute('transform', 'translate(126, 196)');
      if (iconSink) iconSink.setAttribute('transform', 'translate(634, 116)');
      setAttrs($('#relayWinLabel'), { x: 126, y: 86 });
      setAttrs($('#relayWinSub'), { x: 126, y: 108 });
      setAttrs($('#relayAndLabel'), { x: 126, y: 230 });
      setAttrs($('#relayAndSub'), { x: 126, y: 252 });
      setAttrs($('#relaySinkLabel'), { x: 634, y: 148 });
      setAttrs($('#relaySinkSub'), { x: 634, y: 172 });
    }
  }
  layoutRelay();
  relayMobileMQ.addEventListener('change', layoutRelay);

  // Smooth in-page navigation on user activation only (programmatic jumps stay instant)
  document.addEventListener('click', (e) => {
    const link = e.target.closest('a[href^="#"]');
    if (!link || e.defaultPrevented || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
    const href = link.getAttribute('href');
    if (!href || href === '#') return;
    let target = null;
    try { target = document.querySelector(href); } catch (_) { return; }
    if (!target) return;
    e.preventDefault();
    setMenuOpen(false);
    target.scrollIntoView({ behavior: reduceMotionMQ.matches ? 'auto' : 'smooth', block: 'start' });
    try { window.history.pushState(null, '', href); } catch (_) {}
    if (e.detail === 0 && target.hasAttribute('tabindex')) target.focus({ preventScroll: true });
  });

  // Section 6: Web Hub tabs with keyboard navigation
  const hubTabs = $$('[data-hub-tab]');
  function selectHubTab(index, focusTab) {
    hubTabs.forEach((tab, i) => {
      const active = i === index;
      tab.setAttribute('aria-selected', String(active));
      tab.setAttribute('tabindex', active ? '0' : '-1');
      const panel = document.getElementById(tab.getAttribute('aria-controls'));
      if (panel) panel.hidden = !active;
      if (active && focusTab) tab.focus();
    });
    if (window.ScrollTrigger && typeof window.ScrollTrigger.refresh === 'function') {
      window.ScrollTrigger.refresh();
    }
  }
  hubTabs.forEach((tab, i) => {
    tab.addEventListener('click', () => selectHubTab(i, false));
    tab.addEventListener('keydown', (e) => {
      let next = null;
      if (e.key === 'ArrowRight') next = (i + 1) % hubTabs.length;
      else if (e.key === 'ArrowLeft') next = (i - 1 + hubTabs.length) % hubTabs.length;
      else if (e.key === 'Home') next = 0;
      else if (e.key === 'End') next = hubTabs.length - 1;
      if (next !== null) {
        e.preventDefault();
        selectHubTab(next, true);
      }
    });
  });

  // SHA-256 copy buttons and toast
  const toast = $('#toast');
  let toastTimer = 0;
  function showToast(message) {
    if (!toast) return;
    window.clearTimeout(toastTimer);
    toast.textContent = message;
    toast.classList.add('is-visible');
    toastTimer = window.setTimeout(() => toast.classList.remove('is-visible'), 2400);
  }
  async function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return true;
    }
    try {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.setAttribute('readonly', '');
      ta.className = 'sr-only';
      document.body.appendChild(ta);
      ta.select();
      const ok = document.execCommand('copy');
      document.body.removeChild(ta);
      return ok;
    } catch (_) {
      return false;
    }
  }
  $$('.copy-hash-btn').forEach((btn) => {
    let btnTimer = 0;
    btn.addEventListener('click', async () => {
      const hash = btn.getAttribute('data-copy-hash') || '';
      const ok = await copyText(hash);
      if (ok) {
        window.clearTimeout(btnTimer);
        btn.textContent = I18N.t('dl.copied');
        btnTimer = window.setTimeout(() => { btn.textContent = I18N.t('dl.copy'); }, 1800);
        showToast(I18N.t('toast.copied'));
      } else {
        showToast(I18N.runtime().copyFail);
      }
    });
  });
  document.addEventListener('airtoss:langchange', () => {
    $$('.copy-hash-btn').forEach((btn) => {
      if (btn.textContent === 'Copied' || btn.textContent === '已复制') btn.textContent = I18N.t('dl.copy');
    });
  });


  // Swap Windows UI screenshots between real Chinese and English app captures per language
  function updateLocalizedShots() {
    const isEn = I18N.lang === 'en';
    document.querySelectorAll('img[data-en-src]').forEach((img) => {
      if (!img.hasAttribute('data-zh-src')) img.setAttribute('data-zh-src', img.getAttribute('src') || '');
      const next = isEn ? img.getAttribute('data-en-src') : img.getAttribute('data-zh-src');
      if (next && img.getAttribute('src') !== next) img.setAttribute('src', next);
    });
    document.querySelectorAll('source[data-en-srcset]').forEach((src) => {
      if (!src.hasAttribute('data-zh-srcset')) src.setAttribute('data-zh-srcset', src.getAttribute('srcset') || '');
      const next = isEn ? src.getAttribute('data-en-srcset') : src.getAttribute('data-zh-srcset');
      if (next && src.getAttribute('srcset') !== next) src.setAttribute('srcset', next);
    });
  }
  document.addEventListener('airtoss:langchange', updateLocalizedShots);

  // Apply initial language and refresh dynamic views
  renderSource(false);
  renderMixer();
  setStatusUI();
  renderHandoff(false);
  I18N.init();
  updateLocalizedShots();

  // Motion: one orchestrated hero entrance and a restrained single scroll reveal
  if (window.gsap) {
    window.gsap.registerPlugin(window.ScrollTrigger);
    const mm = window.gsap.matchMedia();
    mm.add({
      reduce: '(prefers-reduced-motion: reduce)',
      isDesktop: '(min-width: 1024px)'
    }, (context) => {
      const { reduce, isDesktop } = context.conditions;
      if (reduce) return undefined;

      const tl = window.gsap.timeline({ defaults: { ease: 'power3.out' } });
      tl.from('.display-title', { y: 20, autoAlpha: 0, duration: 0.62 }, 0)
        .from('.hero-lead', { y: 14, autoAlpha: 0, duration: 0.55 }, 0.08)
        .from('.hero-actions', { y: 12, autoAlpha: 0, duration: 0.5 }, 0.15)
        .from('.hero-meta', { y: 8, autoAlpha: 0, duration: 0.45 }, 0.2)
        .from('.hero-main-shot', { y: 26, scale: 0.985, autoAlpha: 0, duration: 0.85 }, 0.1)
        .from('.hero-phone', { y: 30, autoAlpha: 0, duration: 0.7 }, 0.32)
        .from('.ring-a, .ring-b, .ring-c', { scale: 0.88, transformOrigin: '50% 50%', autoAlpha: 0, duration: 0.9, stagger: 0.07 }, 0.05);

      if (isDesktop) {
        window.gsap.to('.hero-rings', {
          rotation: 14,
          y: 48,
          ease: 'none',
          scrollTrigger: { trigger: '.hero', start: 'top top', end: 'bottom top', scrub: true }
        });
      }

      return undefined;
    });

    window.addEventListener('load', () => {
      if (window.ScrollTrigger) window.ScrollTrigger.refresh();
    });
    if (document.fonts && document.fonts.ready) {
      document.fonts.ready.then(() => { if (window.ScrollTrigger) window.ScrollTrigger.refresh(); });
    }
  }

  // Hover micro-lift only on fine pointers (CSS transition handles timing)
  if (finePointerMQ.matches) {
    document.body.classList.add('has-fine-pointer');
  }
})();
