'use strict';
const $ = (s, el = document) => el.querySelector(s);
const esc = s => String(s).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
const nice = x => String(x).replace(/_/g, ' ');
/** Current value of a theme colour, for canvas drawing. */
const col = name => getComputedStyle(document.documentElement).getPropertyValue(name).trim();

// Refreshes pause while the window can't be seen (minimised, or behind a full-screen game) and catch up when it's back.
let onShow = null;
const every = (fn, ms) => { onShow = fn; return setInterval(() => { if (!document.hidden) fn(); }, ms); };
document.addEventListener('visibilitychange', () => { if (!document.hidden && onShow) onShow(); });

async function api(path, opts = {}) {
  const r = await fetch(path, { ...opts, headers: { 'X-Pilot': '1', ...(opts.headers || {}) } });
  if (!r.ok) throw new Error((await r.text()) || r.status);
  return (r.headers.get('content-type') || '').includes('json') ? r.json() : r.text();
}
const send = (path, body) => api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) });

/** In-app question box. Resolves to false if cancelled, otherwise true (or the typed text when `input` is given). */
function ask({ title, body = '', ok = 'OK', cancel = 'Cancel', input = null }) {
  const box = $('#ask'), field = $('#ask-i');
  $('#ask-t').textContent = title; $('#ask-b').textContent = body; $('#ask-ok').textContent = ok;
  $('#ask-no').textContent = cancel || ''; $('#ask-no').classList.toggle('hide', !cancel);
  field.classList.toggle('hide', input == null); field.value = input ?? '';
  box.returnValue = 'no';
  box.showModal();
  if (input != null) field.select(); else $('#ask-ok').focus();
  field.onkeydown = e => { if (e.key === 'Enter') { e.preventDefault(); box.close('yes'); } };
  return new Promise(done => { box.onclose = () => done(box.returnValue === 'yes' && (input == null || field.value.trim())); });
}
const tell = (title, body) => ask({ title, body, cancel: null });

// formatting
const dur = s => {
  s = Math.max(0, Math.round(s));
  const h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60), x = s % 60;
  return h ? `${h}h ${m}m` : m ? `${m}m ${String(x).padStart(2, '0')}s` : `${x}s`;
};
const clock = s => { s = Math.round(s); const m = Math.floor(s / 60); return m >= 60 ? `${Math.floor(m / 60)}:${String(m % 60).padStart(2, '0')}h` : `${m}:${String(s % 60).padStart(2, '0')}`; };
const when = iso => new Date(iso).toLocaleString([], { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
const tempClass = (v, warn, bad) => v == null ? '' : v >= bad ? 't-bad' : v >= warn ? 't-warn' : '';
const FLAGS = [[1,'Idle'],[2,'App clocks'],[4,'Power cap'],[8,'HW slowdown'],[16,'Sync boost'],[32,'Thermal (SW)'],[64,'Thermal (HW)'],[128,'Power brake'],[256,'Display clock']];
const flagText = v => FLAGS.filter(([b]) => v & b).map(([, n]) => n).join(', ') || 'none';

// line chart (canvas, no libraries)
function niceStep(range, n) {
  const raw = range / n, p = Math.pow(10, Math.floor(Math.log10(raw))), f = raw / p;
  return (f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10) * p;
}
const charts = new Set();
const redrawCharts = () => charts.forEach(c => c.redraw());
function LineChart(host, cfg) {
  const wrap = document.createElement('div');
  wrap.className = 'chart';
  wrap.innerHTML = `<div class="chart-head"><span class="chart-title">${cfg.title}</span>
    <span class="legend">${cfg.series.map(s => `<span><i style="background:var(${s.color})"></i>${s.name}</span>`).join('')}</span></div>
    <div class="cv"><canvas></canvas><div class="tip"></div></div>`;
  host.appendChild(wrap);
  const canvas = $('canvas', wrap), tip = $('.tip', wrap), ctx = canvas.getContext('2d');
  const pad = { l: 50, r: 12, t: 8, b: 22 };
  let data = null, events = [], hover = null;

  function geometry() {
    const dpr = window.devicePixelRatio || 1, w = canvas.clientWidth, h = canvas.clientHeight;
    if (canvas.width !== Math.round(w * dpr) || canvas.height !== Math.round(h * dpr)) {
      canvas.width = Math.round(w * dpr); canvas.height = Math.round(h * dpr);
    }
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    return { w, h, pw: w - pad.l - pad.r, ph: h - pad.t - pad.b };
  }
  function yRange() {
    let lo = Infinity, hi = -Infinity;
    for (const s of cfg.series) for (const v of data[s.key] || []) if (v != null) { lo = Math.min(lo, v); hi = Math.max(hi, v); }
    for (const r of cfg.refs || []) { lo = Math.min(lo, r.y); hi = Math.max(hi, r.y); }
    if (!isFinite(lo)) { lo = 0; hi = 1; }
    if (cfg.min != null) lo = cfg.min; if (cfg.max != null) hi = cfg.max;
    if (hi - lo < 1) hi = lo + 1;
    const padv = (hi - lo) * 0.06;
    if (cfg.min == null) lo -= padv; if (cfg.max == null) hi += padv;
    const step = niceStep(hi - lo, 4);
    return { lo: Math.floor(lo / step) * step, hi: Math.ceil(hi / step) * step, step };
  }
  function draw() {
    const g = geometry();
    ctx.clearRect(0, 0, g.w, g.h);
    const hasData = data && data.t.length && cfg.series.some(s => (data[s.key] || []).some(v => v != null));
    if (!hasData) {
      ctx.fillStyle = col('--ink2'); ctx.font = '13px "Segoe UI", system-ui'; ctx.textAlign = 'center';
      ctx.fillText(cfg.empty || 'No data yet', g.w / 2, g.h / 2); return;
    }
    const t0 = data.t[0], t1 = Math.max(data.t[data.t.length - 1], t0 + 1);
    const { lo, hi, step } = yRange();
    const X = t => pad.l + (t - t0) / (t1 - t0) * g.pw;
    const Y = v => pad.t + (1 - (v - lo) / (hi - lo)) * g.ph;

    ctx.font = '12px "Segoe UI", system-ui'; ctx.textBaseline = 'middle';
    for (let v = lo; v <= hi + 1e-9; v += step) {
      ctx.strokeStyle = col('--edge'); ctx.lineWidth = 1; ctx.beginPath(); ctx.moveTo(pad.l, Y(v)); ctx.lineTo(g.w - pad.r, Y(v)); ctx.stroke();
      ctx.fillStyle = col('--ink2'); ctx.textAlign = 'right'; ctx.fillText(Math.round(v * 10) / 10, pad.l - 7, Y(v));
    }
    const span = t1 - t0, steps = [10, 30, 60, 120, 300, 600, 1800, 3600, 7200];
    const tstep = steps.find(s => span / s <= 6) || 7200;
    ctx.textAlign = 'center'; ctx.textBaseline = 'top';
    for (let t = Math.ceil(t0 / tstep) * tstep; t <= t1; t += tstep) {
      ctx.fillStyle = col('--ink2'); ctx.fillText(clock(t), X(t), g.h - pad.b + 6);
    }
    for (const r of cfg.refs || []) {
      ctx.strokeStyle = col(r.color || '--warn'); ctx.setLineDash([5, 5]); ctx.lineWidth = 1;
      ctx.beginPath(); ctx.moveTo(pad.l, Y(r.y)); ctx.lineTo(g.w - pad.r, Y(r.y)); ctx.stroke(); ctx.setLineDash([]);
      ctx.fillStyle = col(r.color || '--warn'); ctx.textAlign = 'left'; ctx.textBaseline = 'bottom'; ctx.fillText(r.label, pad.l + 4, Y(r.y) - 2);
    }
    for (const e of events) {
      if (e.severity === 'info' || e.t < t0 || e.t > t1) continue;
      ctx.strokeStyle = e.severity === 'critical' ? col('--hot') : col('--warn'); ctx.globalAlpha = .55; ctx.lineWidth = 1.5;
      ctx.beginPath(); ctx.moveTo(X(e.t), pad.t); ctx.lineTo(X(e.t), pad.t + g.ph); ctx.stroke(); ctx.globalAlpha = 1;
    }
    for (const s of cfg.series) {
      const vals = data[s.key]; if (!vals) continue;
      ctx.strokeStyle = col(s.color); ctx.lineWidth = s.dash ? 1.4 : 2; ctx.lineJoin = 'round';
      ctx.setLineDash(s.dash ? [4, 4] : []);
      ctx.beginPath(); let pen = false;
      for (let i = 0; i < vals.length; i++) {
        if (vals[i] == null) { pen = false; continue; }
        const x = X(data.t[i]), y = Y(vals[i]);
        pen ? ctx.lineTo(x, y) : ctx.moveTo(x, y); pen = true;
      }
      ctx.stroke(); ctx.setLineDash([]);
    }
    if (hover != null) {
      const i = nearest(hover - 0);
      const x = X(data.t[i]);
      ctx.strokeStyle = col('--ink2'); ctx.globalAlpha = .5; ctx.lineWidth = 1;
      ctx.beginPath(); ctx.moveTo(x, pad.t); ctx.lineTo(x, pad.t + g.ph); ctx.stroke(); ctx.globalAlpha = 1;
      for (const s of cfg.series) {
        const v = (data[s.key] || [])[i]; if (v == null) continue;
        ctx.fillStyle = col(s.color); ctx.beginPath(); ctx.arc(x, Y(v), 3.5, 0, 7); ctx.fill();
      }
    }
    draw.geo = { X, t0, t1, g };
  }
  function nearest(px) {
    const { t0, t1, g } = draw.geo;
    const t = t0 + (px - pad.l) / g.pw * (t1 - t0);
    let lo = 0, hi = data.t.length - 1;
    while (lo < hi) { const m = (lo + hi) >> 1; data.t[m] < t ? lo = m + 1 : hi = m; }
    if (lo > 0 && Math.abs(data.t[lo - 1] - t) < Math.abs(data.t[lo] - t)) lo--;
    return lo;
  }
  canvas.addEventListener('mousemove', e => {
    if (!data || !data.t.length || !draw.geo) return;
    const rect = canvas.getBoundingClientRect(), px = e.clientX - rect.left;
    hover = Math.min(Math.max(px, pad.l), rect.width - pad.r);
    draw();
    const i = nearest(hover), t = data.t[i];
    const near = events.find(ev => ev.severity !== 'info' && Math.abs(draw.geo.X(ev.t) - hover) < 7);
    const rows = cfg.series.map(s => {
      const v = (data[s.key] || [])[i];
      return `<div><i style="display:inline-block;width:8px;height:8px;border-radius:2px;background:var(${s.color});margin-right:6px"></i>${s.name}: <b>${v == null ? '–' : (cfg.dec ? Number(v).toFixed(cfg.dec) : v)}${cfg.unit || ''}</b></div>`;
    }).join('');
    const thr = cfg.throttle && data.gpuThrottle ? `<div class="muted">GPU flags: ${flagText(data.gpuThrottle[i])}</div>` : '';
    tip.innerHTML = `<div class="muted">${clock(t)} into session</div>${rows}${thr}${near ? `<div class="ev">${esc(near.rule)}: ${esc(near.message)}</div>` : ''}`;
    tip.style.display = 'block';
    const tw = tip.offsetWidth;
    tip.style.left = (hover + 14 + tw > rect.width ? hover - tw - 14 : hover + 14) + 'px';
    tip.style.top = '10px';
  });
  canvas.addEventListener('mouseleave', () => { hover = null; tip.style.display = 'none'; draw(); });
  new ResizeObserver(() => draw()).observe(canvas);
  const me = { set(d, ev) { data = d; events = ev || []; draw(); }, redraw: draw };
  charts.add(me);
  return me;
}

const CHARTS = [
  { title: 'Temperatures', unit: '°C', min: 30, series: [
      { key: 'cpuTemp', name: 'CPU', color: '--s-cpu' }, { key: 'gpuTemp', name: 'GPU', color: '--s-gpu' }],
    refs: [{ y: 93, label: 'CPU limit ~93°C', color: '--warn' }] },
  { title: 'Fan speed', unit: ' RPM', min: 0, series: [
      { key: 'cpuFan', name: 'CPU fan', color: '--s-cpu' }, { key: 'gpuFan', name: 'GPU fan', color: '--s-gpu' }] },
  { title: 'CPU clock', unit: ' MHz', series: [{ key: 'cpuClock', name: 'CPU', color: '--s-cpu' }] },
  { title: 'GPU clock', unit: ' MHz', throttle: true, series: [{ key: 'gpuClock', name: 'GPU', color: '--s-gpu' }] },
  { title: 'GPU power', unit: ' W', min: 0, dec: 1, series: [
      { key: 'gpuPower', name: 'Draw', color: '--s-gpu' }, { key: 'gpuLimit', name: 'Limit', color: '--s-lim', dash: true }] },
  { title: 'CPU power limit set for this game', unit: ' W', min: 0, empty: 'Not changed (normal limit)', series: [{ key: 'cpuLimit', name: 'Limit', color: '--s-lim' }] },
  { title: 'Load', unit: '%', min: 0, max: 100, series: [
      { key: 'cpuUtil', name: 'CPU', color: '--s-cpu' }, { key: 'gpuUtil', name: 'GPU', color: '--s-gpu' }] },
];
function mountCharts(host) {
  const grid = document.createElement('div'); grid.className = 'grid2'; host.appendChild(grid);
  return CHARTS.map(c => LineChart(grid, c));
}

// shared pieces
let timer = null, view = 0;
const app = $('#app');

function findingsHtml(list) {
  if (!list.length) return '<div class="empty">Nothing to report. No throttling detected.</div>';
  return list.map(f => `<div class="finding ${f.severity}"><div class="when">${clock(f.t)}</div>
    <div class="rule">${esc(f.rule)}</div><div class="msg">${esc(f.message)}</div></div>`).join('');
}

function suggestionsHtml(list) {
  if (!list.length) return '';
  return `<div class="section-title">What to try</div>` + list.map(x =>
    `<div class="sugg ${x.severity}"><b>${esc(x.title)}</b><span>${esc(x.detail)}</span></div>`).join('');
}
function settingsTable(list) {
  if (!list || !list.length) return '<div class="muted" style="padding:6px 0">The ASUS driver isn\'t available, so firmware settings can\'t be read.</div>';
  return `<table class="kv"><tbody>${list.map(x => `<tr><td>${esc(x.name)}</td>
    <td class="${x.supported ? '' : 'na'}">${x.supported ? x.raw : 'not supported on this model'}</td><td><code>${esc(x.id)}</code></td></tr>`).join('')}</tbody></table>`;
}

// Half dials: a gradient fill for the reading, stripes for what's left. Heat colours only appear once a reading is worth a look.
const STATE = { good: 'Healthy', warn: 'Worth watching', bad: 'Limited', idle: 'Idle' };
function halfDial(d, { state = STATE[d.zone], cls = d.zone, marks = false } = {}) {
  const part = v => Math.max(0, Math.min(1, (v - d.min) / (d.max - d.min)));
  const f = d.value == null ? 0 : part(d.value), arc = 'M28 124A92 92 0 0 1 212 124';
  const tick = v => {
    if (v == null) return '';
    const a = Math.PI * (1 - part(v)), x = r => (120 + r * Math.cos(a)).toFixed(1), y = r => (124 - r * Math.sin(a)).toFixed(1);
    return `<path d="M${x(110)} ${y(110)}L${x(117)} ${y(117)}" stroke="var(--ink)" stroke-width="3" stroke-linecap="round"/>`;
  };
  const note = marks ? [d.avg != null ? `average ${Math.round(d.avg)}` : '', d.worst != null && ['warn', 'bad'].includes(d.worstZone) ? `${d.mode === 'high-bad' ? 'peak' : 'lowest'} ${Math.round(d.worst)}` : ''].filter(Boolean).join(', ') : '';
  return `<svg viewBox="0 0 240 134" role="img" aria-label="${esc(d.label)}: ${d.value == null ? 'no reading' : Math.round(d.value) + ' ' + esc(d.unit)}">
      <path d="${arc}" fill="none" stroke="url(#hatch)" stroke-width="30"/>
      <path class="fill" d="${arc}" fill="none" stroke="url(#${d.zone === 'warn' || d.zone === 'bad' ? 'heat' : 'calm'})" stroke-width="30" pathLength="100" stroke-dasharray="100 200" stroke-dashoffset="${(100 - f * 100).toFixed(1)}"/>
      ${marks ? tick(d.avg) : ''}
      <text x="120" y="108" text-anchor="middle" font-size="44" font-weight="600">${d.value == null ? '–' : Math.round(d.value)}</text>
      <text class="u" x="120" y="128" text-anchor="middle" font-size="14">${esc(d.unit)}</text></svg>
    <div class="name">${esc(d.label)}</div><div class="st ${cls}">${esc(state)}</div>${marks ? `<div class="marks">${note}</div>` : ''}`;
}
/** Draws a dial, or just moves it if it's already there, so the fill glides instead of jumping. */
function setDial(host, d, opts) {
  const html = halfDial(d, opts);
  if (!host.firstElementChild) { host.innerHTML = html; return; }
  const next = document.createElement('div'); next.innerHTML = html;
  const a = $('.fill', host), b = $('.fill', next);
  a.setAttribute('stroke', b.getAttribute('stroke')); a.setAttribute('stroke-dashoffset', b.getAttribute('stroke-dashoffset'));
  $('svg', host).setAttribute('aria-label', $('svg', next).getAttribute('aria-label'));
  $('text', host).textContent = $('text', next).textContent;
  for (const s of ['.st', '.marks']) if ($(s, host)) { $(s, host).textContent = $(s, next).textContent; $(s, host).className = $(s, next).className; }
}
function tempDial(key, value) {
  const cpu = key === 'cpu', warn = cpu ? 88 : 80, bad = cpu ? 95 : 87;
  value = value > 0 ? value : null;
  return { label: cpu ? 'CPU' : 'GPU', unit: '°C', value, min: 30, max: 100, mode: 'high-bad', zone: value == null ? 'idle' : value >= bad ? 'bad' : value >= warn ? 'warn' : 'good' };
}
const lastOf = a => { for (let i = (a || []).length - 1; i >= 0; i--) if (a[i] != null) return a[i]; return null; };

// power tuning
const KIND = { cpu: 'limited by the CPU', gpu: 'limited by the GPU', balanced: 'balanced' };
const PILL = { live: 'Live', paused: 'Paused', off: 'Off', 'needs-test': 'Needs self-test', unavailable: 'Unavailable', blocked: 'Paused (Valorant)' };
function actionsHtml(list) {
  if (!list || !list.length) return '';
  return list.map(a => `<div class="finding"><div class="when">${clock(a.t)}</div>
    <div class="kind ${esc(a.kind)}">${esc(a.kind)}</div>
    <div class="msg">${['lowered', 'raised', 'restored'].includes(a.kind) && a.fromW > 0 && a.toW > 0 ? `${a.fromW} → ${a.toW} W. ` : ''}${esc(a.reason)}</div></div>`).join('');
}
function ctlBuild(host, c, onChange) {
  host.innerHTML = `<h2>Power tuning <span class="pill" id="cpill"></span></h2>
    <p class="lead">Sets each game’s CPU power once while it loads, and learns from every session. <b>Off by default.</b></p>
    <details class="how"><summary>How it works</summary><p class="muted" style="margin:0 0 6px">Optional. The moment a game is detected, Sonos picks that game's settings from its profile and what earlier sessions taught it,
    then applies them <b>once, at the first quiet moment while the game loads</b>. It never writes a voltage or power change while the CPU is flat out, and it never changes anything while you play.
    When the game closes your normal settings come back, and the session is used to nudge the next one a small step, so each game settles into a good balance over a few sessions
    (see <a href="#/profiles">Profiles</a>). It never touches the kernel driver while Valorant is running.
    If the PC ever restarts during a session, that game's undervolt is reset and capped. <b>Off by default.</b></p></details>
    <div id="cbackend" class="muted" style="font-size:13px;margin-bottom:8px"></div>
    <div id="cnotice"></div><div id="cmsg" class="muted" style="margin-bottom:10px"></div>
    <div class="row-actions">
      <button id="ctest">Run self-test</button>
      <button id="con" class="primary">Turn it on</button>
      <button id="crest" class="danger">Restore normal limits now</button>
      <span id="cres" class="muted"></span></div>
    <details><summary>Settings</summary>
      <div class="ctl-grid">
        <label>Aim for CPU temperature (°C)<input id="c-target" type="number" min="80" max="94"></label>
        <label>Never go below (W)<input id="c-min" type="number" min="25" max="100"></label>
        <label class="chk"><span><input id="c-learn" type="checkbox"> Learn each game's CPU power limit</span></label>
        <label class="c-co chk"><span><input id="c-learnuv" type="checkbox"> Also learn an undervolt (2 steps at a time, only after clean sessions). <b>Off by default: it's the one setting that can crash a PC.</b></span></label>
        <label class="c-co">Learned undervolt never goes beyond (0 to -25)<input id="c-maxuv" type="number" min="-25" max="0"></label>
        <label class="chk"><span><input id="c-keep" type="checkbox"> Keep limits applied during the game (advanced: re-writes the power limit every 30 s; only if the limit doesn't stick)</span></label>
        <label><span id="c-normal-label">Your normal limit (W, 0 = what the laptop has now)</span><input id="c-normal" type="number" min="0" max="120"></label>
        <label class="c-co">Fixed undervolt for every game (0 = off; leave 0 to let it learn)<input id="c-co" type="number" min="-25" max="0"></label>
        <label class="c-co">Undervolt to restore after a game (set this if you already run one in G-Helper)<input id="c-baseco" type="number" min="-40" max="0"></label>
        <label class="c-temp">Default CPU temperature limit (°C, 0 = off)<input id="c-temp" type="number" min="0" max="95"></label>
      </div><button id="csave">Save settings</button></details>
    <div id="clog" style="margin-top:12px"></div>`;
  $('#c-target').value = c.config.targetC; $('#c-min').value = c.config.minW; $('#c-normal').value = c.config.normalW;
  $('#c-co').value = c.config.coOffset; $('#c-baseco').value = c.config.baselineCo; $('#c-temp').value = c.config.tempLimitC;
  $('#c-learn').checked = c.config.learning; $('#c-learnuv').checked = c.config.learnUndervolt;
  $('#c-maxuv').value = c.config.maxUndervolt; $('#c-keep').checked = c.config.keepLimits;
  const form = () => ({ mode: c.mode, targetC: +$('#c-target').value, minW: +$('#c-min').value, normalW: +$('#c-normal').value,
    coOffset: +$('#c-co').value, baselineCo: +$('#c-baseco').value, tempLimitC: +$('#c-temp').value,
    learning: $('#c-learn').checked, learnUndervolt: $('#c-learnuv').checked, maxUndervolt: +$('#c-maxuv').value, keepLimits: $('#c-keep').checked,
    learnMinSec: c.config.learnMinSec, stepDownW: c.config.stepDownW, reapplySec: c.config.reapplySec });
  const post = async (path, body) => api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: body == null ? '' : JSON.stringify(body) });
  $('#ctest').onclick = async () => {
    $('#cres').textContent = 'Testing…'; $('#ctest').disabled = true;
    try { const r = await post('/api/control/selftest'); $('#cres').textContent = (r.ok ? 'Passed. ' : 'Problem: ') + r.message; } catch (e) { $('#cres').textContent = 'Problem: ' + e.message; }
    onChange();
  };
  $('#crest').onclick = async () => { const r = await post('/api/control/restore'); $('#cres').textContent = r.message; onChange(); };
  $('#csave').onclick = async () => {
    const r = await post('/api/control', { ...form(), mode: host._mode });
    $('#cres').textContent = r.ok ? 'Saved.' : 'Problem: ' + r.error; onChange();
  };
  $('#con').onclick = async () => {
    if (host._mode === 'live') { const r = await post('/api/control', { ...form(), mode: 'off' }); $('#cres').textContent = r.ok ? 'Power tuning is off. Your normal limits are back.' : 'Problem: ' + r.error; return onChange(); }
    if (!await ask({ title: 'Turn on power tuning?', ok: 'Turn it on', body: 'Each game’s settings are applied once when it starts, then left alone until it closes.\n\nThe Ryzen driver is used only for those moments, and never while Valorant is running.\n\nIf G-Helper has "Apply Power Limits" ticked, untick it first or it will overwrite the limit.' })) return;
    const r = await post('/api/control', { ...form(), mode: 'live' });
    $('#cres').textContent = r.ok ? 'Power tuning is on.' : 'Problem: ' + r.error; onChange();
  };
}
function ctlUpdate(host, c, running, onChange) {
  if (!host._built) { host._built = true; ctlBuild(host, c, onChange); }
  host._mode = c.mode;
  const pill = $('#cpill', host); pill.textContent = PILL[c.effective] || c.effective; pill.className = 'pill ' + c.effective;
  $('#cnotice', host).innerHTML = c.notice ? `<div class="notice">${esc(c.notice)}</div>` : '';
  $('#cbackend', host).textContent = `Route: ${c.backend}${c.capable ? '' : ' (not usable)'} · running as administrator: ${c.elevated ? 'yes' : 'no'}${c.activeProfile ? ' · now applying: ' + c.activeProfile : ''}`;
  host.querySelectorAll('.c-co').forEach(x => x.style.display = c.supportsCo ? '' : 'none');
  host.querySelectorAll('.c-temp').forEach(x => x.style.display = c.supportsTemp ? '' : 'none');
  $('#cmsg', host).textContent = c.message + (c.effective === 'live' && c.limitW > 0 ? ` Limit set for this game: ${c.limitW} W (normal ${c.capW} W).` : '');
  $('#crest', host).disabled = !c.capable;
  $('#ctest', host).disabled = !c.capable || running;
  $('#ctest', host).title = running ? 'Run this from the desktop, before the game starts' : '';
  const on = c.mode === 'live';
  $('#con', host).textContent = on ? 'Turn it off' : 'Turn it on';
  $('#con', host).className = on ? '' : 'primary';
  $('#con', host).disabled = !c.capable || (!on && !c.verified);
  $('#con', host).title = !c.capable ? 'Not available on this laptop' : (!on && !c.verified ? 'Run the self-test first' : '');
  $('#c-normal-label', host).textContent = `Your normal limit (W, 0 = what the laptop has now${c.baselineSplW > 0 ? ': ' + c.baselineSplW + ' W' : ''})`;
  const recent = c.recent.slice().reverse().slice(0, 8);
  $('#clog', host).innerHTML = recent.length ? `<div class="muted" style="font-size:12px;margin-bottom:4px">Recent</div>` + recent.map(a =>
    `<div class="finding"><div class="when">${new Date(a.time).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' })}</div>
     <div class="kind ${esc(a.kind)}">${esc(a.kind)}</div><div class="msg">${['lowered', 'raised', 'restored'].includes(a.kind) && a.fromW > 0 && a.toW > 0 ? `${a.fromW} → ${a.toW} W. ` : ''}${esc(a.reason)}</div></div>`).join('') : '';
}

// Sonos and settings panels
function clockPanel(host, c) {
  if (!host._built) {
    host._built = true;
    host.innerHTML = `<h2>Steady clock <span class="pill" id="clkpill"></span></h2>
      <p class="lead">Stops the CPU jumping between fast and slow in games that overheat it.</p>
    <details class="how"><summary>How it works</summary><p class="muted" style="margin:0 0 8px">A CPU that boosts to 3800 MHz, overheats, drops to 1800 and climbs again feels worse than one that holds 3000. Sonos watches each game; if it sees that pattern while the CPU is hot,
      it remembers a steady clock the cooling can hold and caps the CPU there <b>once, when that game starts</b> (never mid-game). After each session it nudges the cap a little: down if the clock still swings,
      up if it stayed steady and cool, until it finds the fastest steady speed. It uses Windows’ own power-plan setting (no driver), puts everything back when the game closes, and stays out of Valorant.
      Nothing to configure: just this switch.</p></details>
      <label class="switch-row"><input type="checkbox" id="clk-on"> Let Sonos hold a steady CPU clock in games that boost and fall</label>
      <div id="clkmsg" class="muted" style="margin-bottom:8px"></div><div id="clktab"></div>
      <div class="row-actions"><button id="clk-reset">Forget everything it learned about clocks</button></div>`;
    $('#clk-on', host).onchange = async e => { await send('/api/clock', { enabled: e.target.checked }); };
    $('#clk-reset', host).onclick = async () => { if (!await ask({ title: 'Forget all clock learning?', body: 'Every game starts from scratch, and the check for whether this PC obeys the cap runs again.', ok: 'Forget' })) return; await send('/api/clock/reset', {}); };
  }
  if (!c) { $('#clkpill', host).textContent = 'Unavailable'; $('#clkpill', host).className = 'pill unavailable'; return; }
  const cb = $('#clk-on', host); if (document.activeElement !== cb) cb.checked = c.enabled;
  const pill = $('#clkpill', host);
  const state = !c.available ? 'unavailable' : c.ignored ? 'unavailable' : !c.enabled ? 'off' : c.phase === 'holding' ? 'live' : 'live';
  pill.className = 'pill ' + state;
  pill.textContent = !c.available ? 'Unavailable' : c.ignored ? 'Not supported here' : !c.enabled ? 'Off' : c.phase === 'holding' ? `Holding ${c.capMhz} MHz` : c.phase === 'watching' ? 'Watching' : 'Ready';
  $('#clkmsg', host).textContent = !c.available ? (c.problem || 'Not available on this PC.') : c.ignored ? c.ignoredWhy + ' Reset below to try again.' :
    c.phase === 'holding' ? `${c.game.replace(/_/g, ' ')}: CPU held at ${c.capMhz} MHz.` + (c.swing ? ` Clock swing so far ${c.swing} MHz.` : '') :
    c.phase === 'watching' ? `Watching ${c.game.replace(/_/g, ' ')}. ` + (c.throttling ? `The clock is being held back (down ${c.loss}% from its best${c.dips ? ', ' + c.dips + ' sudden drops in 10 min' : ''}).` : c.swing >= 600 ? `The clock is swinging ${c.swing} MHz.` : 'The clock looks steady.') :
    c.phase === 'blocked' ? 'Skipped for this game (hands-off profile or anti-cheat guard).' : 'Waiting for a game.';
  const g = c.games || [];
  $('#clktab', host).innerHTML = g.length ? `<div style="overflow-x:auto"><table ><thead><tr><th>Game</th><th>Held at</th><th>Last clocks</th><th>CPU temp</th><th>What Sonos decided</th><th></th></tr></thead><tbody>${g.map(x =>
    `<tr><td>${esc(x.game.replace(/_/g, ' '))}</td><td>${x.capMhz > 0 ? x.capMhz + ' MHz' : '<span class="muted">not capped</span>'}</td>
     <td>${x.lastMedian ? x.lastMedian + ' MHz <span class="muted">(swing ' + x.lastSwing + ')</span>' : '<span class="muted">–</span>'}</td><td>${x.lastTempP90 ? x.lastTempP90 + '°C' : '–'}</td>
     <td style="max-width:420px">${x.coolingLimited ? '<b style="color:var(--warn)">Cooling limited.</b> ' : ''}${esc(x.note)}</td>
     <td><button class="clk-del" data-g="${esc(x.game)}">Reset</button></td></tr>`).join('')}</tbody></table></div>`
    : '<div class="muted">Nothing learned yet. Play a game for 10+ minutes and Sonos will note how steady its clocks were.</div>';
  host.querySelectorAll('.clk-del').forEach(b => b.onclick = async () => { await send('/api/clock/reset', { game: b.dataset.g }); });
}

function fpsPanel(host, f) {
  if (!host._built) {
    host._built = true;
    host.innerHTML = `<h2>Frame rate <span class="pill" id="fpspill"></span></h2>
      <p class="lead">Shows fps, 1% lows and stutters, and saves them with each session. Off in Valorant.</p>
    <details class="how"><summary>How it works</summary><p class="muted" style="margin:0 0 8px">While a game runs, G14 Pilot reads its frame times with Intel’s open-source PresentMon (the frame events Windows already records; nothing is injected into the game).
      It shows average fps, 1% lows and stutters live, and saves them with each session so changes can be judged on real numbers. Off while Valorant runs.</p></details>
      <label class="switch-row"><input type="checkbox" id="fps-on"> Capture frame rate in games</label>
      <div id="fpsmsg" class="muted" style="margin-top:8px"></div>`;
    $('#fps-on', host).onchange = async e => { await send('/api/fps', { enabled: e.target.checked }); };
  }
  const pill = $('#fpspill', host);
  if (!f) { pill.textContent = 'Unavailable'; pill.className = 'pill unavailable'; return; }
  const cb = $('#fps-on', host); if (document.activeElement !== cb) cb.checked = f.state !== 'off';
  pill.className = 'pill ' + (f.state === 'unavailable' ? 'unavailable' : f.state === 'off' ? 'off' : 'live');
  pill.textContent = { capturing: 'Capturing', waiting: 'Ready', off: 'Off', unavailable: 'Unavailable', guarded: 'Paused' }[f.state] || f.state;
  $('#fpsmsg', host).textContent = f.why ? f.why : f.state === 'capturing' && f.frames ? `Now ${Math.round(f.avgFps)} fps, 1% low ${Math.round(f.low1Fps)}. This session so far: ${Math.round(f.sessionAvgFps)} average, ${Math.round(f.sessionLow1Fps)} 1% low, ${f.sessionStutters} stutters.` : f.state === 'capturing' ? 'Waiting for the first frames…' : '';
}

function vanguardPanel(host) {
  host.innerHTML = `<h2>Valorant / Vanguard check</h2>
    <p class="lead">If Valorant says it needs a restart, this tells you why. It only reads, it changes nothing.</p>
    <details class="how"><summary>How it works</summary><p class="muted" style="margin:0 0 8px">While the Riot Client is open or Valorant is running, Sonos keeps its hands off the Ryzen kernel driver (and restores anything it had changed first), so it can’t get in Vanguard’s way.
    If Valorant says <i>“your game requires a system restart”</i>, press the button: it reads (without changing anything) whether Vanguard’s own driver is running.</p></details>
    <div class="row-actions"><button id="vg-go">Check Vanguard now</button></div><div id="vg-out" style="margin-top:10px"></div>`;
  const run = async () => {
    $('#vg-out', host).textContent = 'Checking…';
    try {
      const r = await api('/api/vanguard');
      $('#vg-out', host).innerHTML = `<div class="notice" style="margin-bottom:8px"><b>${esc(r.verdict)}</b></div>
        <div class="muted" style="font-size:13px;margin-bottom:6px">Vanguard driver (vgk): <b>${esc(r.vgk)}</b> · Vanguard service (vgc): <b>${esc(r.vgc)}</b> · PawnIO driver: <b>${esc(r.pawnIo)}</b> · Riot Client open: <b>${r.riotClientOpen ? 'yes' : 'no'}</b> · Valorant running: <b>${r.valorantRunning ? 'yes' : 'no'}</b></div>
        <ul style="margin:0;padding-left:18px">${(r.advice || []).map(a => `<li style="margin:4px 0">${esc(a)}</li>`).join('')}</ul>`;
    } catch (e) { $('#vg-out', host).textContent = 'Couldn’t check: ' + e.message; }
  };
  $('#vg-go', host).onclick = run;
}

function diagnosticsPanel(host) {
  host.innerHTML = `<h2>Diagnostics</h2><p class="muted" style="margin:0 0 8px">Saves one zip to your Desktop with G14 Pilot’s settings, what Sonos learned, your last 5 sessions, Windows’ unexpected-shutdown records and the Vanguard check. Nothing is sent anywhere: you choose who to give it to.</p>
    <div class="row-actions"><button id="dg-go">Create diagnostics file</button></div><div id="dg-out" class="muted" style="margin-top:8px"></div>`;
  $('#dg-go', host).onclick = async () => {
    $('#dg-out', host).textContent = 'Collecting…';
    try { const r = await api('/api/diagnostics', { method: 'POST' }); $('#dg-out', host).textContent = r.ok ? 'Saved: ' + r.file : 'Couldn’t create it: ' + r.error; }
    catch (e) { $('#dg-out', host).textContent = 'Couldn’t create it: ' + e.message; }
  };
}

function reportHtml(r) {
  const led = { better: 'on', same: 'on', worse: 'warn' }[r.verdict] || '';
  return `<div class="rh"><i class="led ${led}"></i>${esc(r.headline)}<span class="when">${esc(nice(r.game))}, ${Math.round(r.minutes)} min</span></div>
    <div class="rd">${esc(r.detail)}</div>
    ${r.rows.map(x => `<div class="rrow"><span>${x.label}</span><b>${esc(x.value)}</b><span class="${x.trend}">${esc(x.change)}</span></div>`).join('')}
    <div class="did">${r.did.length ? 'Sonos: ' + r.did.map(esc).join(', ') + '.' : 'Sonos changed nothing this time.'}${r.sonosEffect ? '<br>' + esc(r.sonosEffect) : ''}${r.background ? '<br>' + esc(r.background) : ''}</div>`;
}

/** Starts the update, then waits for the new version to answer and reloads the page into it. */
async function installUpdate() {
  const from = (await api('/api/update')).current;
  await send('/api/update/install');
  const wait = setInterval(async () => {
    try {
      const u = await api('/api/update');
      if (u.current !== from) { clearInterval(wait); location.reload(); }
      else if (u.state === 'failed') { clearInterval(wait); tell('The update didn’t install', u.message); }
    } catch { /* it's restarting */ }
  }, 2000);
}

function updatePanel(host, u) {
  if (!u) { host.innerHTML = '<h2>Updates</h2><p class="lead">Not available in this build.</p>'; return; }
  if (!host._built) {
    host._built = true;
    host.innerHTML = `<h2>Updates <span class="pill" id="uppill"></span></h2>
      <p class="lead">Looks on GitHub twice a day. Nothing installs while you're in a game, and your settings are kept.</p>
      <label class="switch-row"><input type="checkbox" id="up-auto"> Install updates by itself between games</label>
      <div id="upmsg" class="muted" style="margin-bottom:10px"></div>
      <div class="row-actions"><button id="up-check">Check now</button><button id="up-go" class="primary">Update</button></div>
      <details class="how" id="upnotes"><summary>What's new</summary><pre></pre></details>`;
    $('#up-auto', host).onchange = e => send('/api/update/auto', { enabled: e.target.checked });
    $('#up-check', host).onclick = async e => { e.target.disabled = true; try { updatePanel(host, await send('/api/update/check')); } finally { e.target.disabled = false; } };
    $('#up-go', host).onclick = installUpdate;
  }
  const can = u.state === 'available';
  $('#uppill', host).textContent = can ? 'v' + u.latest + ' ready' : 'v' + u.current; $('#uppill', host).className = 'pill ' + (can ? 'live' : '');
  if (document.activeElement !== $('#up-auto', host)) $('#up-auto', host).checked = u.autoInstall;
  $('#upmsg', host).textContent = (u.message || 'Not checked yet.') + (u.state === 'downloading' ? ` ${u.percent}%` : '');
  $('#up-go', host).style.display = can ? '' : 'none'; $('#up-go', host).textContent = 'Update to v' + u.latest;
  $('#upnotes', host).style.display = u.notes ? '' : 'none'; $('#upnotes pre', host).textContent = u.notes || '';
}

function batteryPanel(host, b) {
  if (!host._built) {
    host._built = true;
    host.innerHTML = `<h2>Battery mode <span class="pill" id="batpill"></span></h2>
      <p class="lead">Unplugged, the CPU is held to 2800 MHz, and fans set to Auto run Silent outside games. It never kicks in mid-game, and battery sessions don't count towards learning.</p>
      <label class="switch-row"><input type="checkbox" id="bat-on"> Keep it quiet and cool on battery</label>`;
    $('#bat-on', host).onchange = e => send('/api/battery', { enabled: e.target.checked });
  }
  if (!b) return;
  if (document.activeElement !== $('#bat-on', host)) $('#bat-on', host).checked = b.enabled;
  const p = $('#batpill', host); p.textContent = b.active ? 'Active' : b.onBattery ? 'On battery' : 'Plugged in'; p.className = 'pill ' + (b.active ? 'live' : '');
}

function gpuPanel(host, g) {
  if (!host._built) {
    host._built = true;
    host.innerHTML = `<h2>GPU easing <span class="pill" id="gpupill"></span></h2>
      <p class="lead">For games where the CPU is hot but the GPU is loafing: slows the GPU a little so the CPU gets more of the cooling. <b>Off by default.</b></p>
      <details class="how"><summary>How it works</summary><p class="muted">The CPU and GPU share the same heatpipes. Sonos first measures the game's normal frame rate, then lowers the GPU's top clock by 10% at the next start.
        If no frames are lost it tries one step more; if the frame rate drops by 3% it goes back up and remembers. It's set once at game start with NVIDIA's own tool, and handed back mid-game only if the game suddenly needs the whole GPU.
        Needs frame rate capture on. Never used in Valorant.</p></details>
      <label class="switch-row"><input type="checkbox" id="gpu-on"> Let Sonos ease the GPU to cool the CPU</label>
      <div id="gpumsg" class="muted"></div>`;
    $('#gpu-on', host).onchange = e => send('/api/gpu', { enabled: e.target.checked });
  }
  if (!g) return;
  if (document.activeElement !== $('#gpu-on', host)) $('#gpu-on', host).checked = g.enabled;
  $('#gpu-on', host).disabled = !g.available;
  const p = $('#gpupill', host); p.textContent = !g.available ? 'Unavailable' : !g.enabled ? 'Off' : g.capMhz ? `Holding ${g.capMhz} MHz` : 'Ready'; p.className = 'pill ' + (!g.available || !g.enabled ? 'off' : 'live');
  const html = g.problem ? esc(g.problem) : g.games.map(x => `<div style="margin-top:6px"><b>${esc(nice(x.game))}</b>: ${esc(x.note)} <button class="gpu-del" data-g="${esc(x.game)}" style="padding:3px 9px">Reset</button></div>`).join('');
  if ($('#gpumsg', host)._h !== html) { $('#gpumsg', host)._h = html; $('#gpumsg', host).innerHTML = html; host.querySelectorAll('.gpu-del').forEach(b => b.onclick = () => send('/api/gpu/reset', { game: b.dataset.g })); }
}

// home
const SONOS_TEXT = { waiting: 'waiting for a game', watching: 'watching', acting: 'adjusting', warn: 'needs attention' };
const FANNAME = { firmware: 'laptop’s own curve', silent: 'Silent', normal: 'Normal', gaming: 'Gaming' };
const FANMODES = [['auto', 'Auto'], ['silent', 'Silent'], ['normal', 'Normal'], ['gaming', 'Gaming'], ['off', 'Stock']];
const home = { typed: '', typing: null, data: null, report: '', last: null };

function typeThought(text) {
  if (text === home.typed) return;
  home.typed = text; clearInterval(home.typing);
  const el = $('#think');
  if (matchMedia('(prefers-reduced-motion: reduce)').matches) { el.textContent = text; return; }
  let i = 0;
  home.typing = setInterval(() => { i += 3; el.textContent = text.slice(0, i); if (i >= text.length) clearInterval(home.typing); }, 18);
}
const statCard = (k, v, unit = '', cls = '') => `<div class="stat"><div class="k">${esc(k)}</div><div class="v ${cls}">${esc(v)}${unit ? `<small>${esc(unit)}</small>` : ''}</div></div>`;

/** During a game: the live numbers. Otherwise: how the last game went. */
function homeStats(d) {
  const s = d.series || {}, f = d.fps, dash = v => v == null ? '–' : Math.round(v);
  if (d.running) {
    const live = f && f.state === 'capturing' && f.avgFps > 0;
    return statCard('Frames per second', live ? dash(f.avgFps) : '–') + statCard('1% low', live ? dash(f.low1Fps) : '–', '', live && f.low1Fps < f.avgFps * .5 ? 'warn' : '')
      + statCard('Stutters', live ? f.stuttersPer10Min : '–', 'in 10 min', live && f.stuttersPer10Min >= 10 ? 'warn' : '')
      + statCard('CPU clock', dash(lastOf(s.cpuClock)), 'MHz') + statCard('GPU clock', dash(lastOf(s.gpuClock)), 'MHz');
  }
  const r = home.last;
  if (!r) return statCard('Last game', 'None yet') + ['Average fps', '1% low', 'CPU temp', 'GPU temp'].map(k => statCard(k, '–')).join('');
  const row = k => (r.rows.find(x => x.label === k) || {}).value || '–';
  return `<div class="stat"><div class="k">Last game</div><div class="v" style="font-size:20px;line-height:1.3">${esc(nice(r.game))}</div><div class="k">${esc(r.headline)}</div></div>`
    + ['Average fps', '1% low', 'CPU temp', 'GPU temp'].map(k => statCard(k, row(k))).join('');
}

function trendSvg(s, W, H) {
  const L = 34, B = 24, lo = 40, hi = 100, t = s.t || [];
  const y = v => 8 + (1 - (Math.max(lo, Math.min(hi, v)) - lo) / (hi - lo)) * (H - B - 8);
  const grid = [40, 60, 80, 100].map(v => `<path d="M${L} ${y(v)}H${W}" stroke="var(--edge)"/><text x="${L - 8}" y="${y(v) + 4}" text-anchor="end">${v}</text>`).join('');
  if (t.length < 2) return grid + `<text x="${(W + L) / 2}" y="${H / 2 - 4}" text-anchor="middle" style="font-size:14px">Starts drawing when a game does</text>`;
  const t1 = t[t.length - 1], t0 = Math.max(t[0], t1 - 300), x = v => L + (v - t0) / Math.max(1, t1 - t0) * (W - L - 6);
  const pts = a => t.map((v, i) => v >= t0 && a[i] != null ? `${x(v).toFixed(1)} ${y(a[i]).toFixed(1)}` : null).filter(Boolean);
  const c = pts(s.cpuTemp), g = pts(s.gpuTemp), end = p => p.length ? `<circle cx="${p[p.length - 1].split(' ')[0]}" cy="${p[p.length - 1].split(' ')[1]}" r="4"` : '';
  const ago = Math.round((t1 - t0) / 60);
  return grid + (c.length > 1 ? `<path d="M${c.join('L')}L${c[c.length - 1].split(' ')[0]} ${H - B}L${c[0].split(' ')[0]} ${H - B}Z" fill="var(--s-cpu)" opacity=".18"/>` : '')
    + `<path d="M${g.join('L')}" fill="none" stroke="var(--s-gpu)" stroke-width="2.5"/><path d="M${c.join('L')}" fill="none" stroke="var(--s-cpu)" stroke-width="2.5"/>${end(g)} fill="var(--s-gpu)"/>${end(c)} fill="var(--s-cpu)"/>`
    + `<text x="${L}" y="${H - 4}">${ago > 0 ? ago + ' min ago' : 'just started'}</text><text x="${W - 6}" y="${H - 4}" text-anchor="end">now</text>`;
}

/** The one line worth reading right now, and whether it's a warning. */
function headline(d, cpuT) {
  const ck = d.clock, list = d.insights || [], ins = list.find(x => x.severity !== 'info') || list[0];
  if (d.stock) return ['Everything is at stock. Sonos is off.', false];
  if (ins && ins.severity !== 'info') return [`${ins.title}. ${ins.detail}`, true];
  if (d.running && ck && ck.throttling) return ['The CPU is hot and its clock is being held back.', true];
  if (d.running && cpuT >= 95) return ['The CPU is at its temperature limit, but holding its clock.', false];
  if (d.running && cpuT >= 88) return [`The CPU is running hot, ${Math.round(95 - cpuT)}°C below its limit.`, false];
  if (ins) return [`${ins.title}. ${ins.detail}`, false];
  if (d.running) return ['Running fine.', false];
  if (d.battery && d.battery.active) return [`On battery${d.battery.percent >= 0 ? ` (${d.battery.percent}%)` : ''}, keeping it quiet and cool.`, false];
  return ['Start a game and it’s picked up by itself.', false];
}

async function homeView(token) {
  document.body.classList.add('at-home');
  home.typed = ''; home.report = '';
  app.innerHTML = `<div class="home">
    <section class="stats" id="stats" aria-label="Key numbers"></section>
    <section class="panel mid"><h2>Temperatures</h2><div class="pair"><div class="dial" id="d-cpu"></div><div class="dial" id="d-gpu"></div></div></section>
    <section class="panel mid"><h2>What Sonos is doing</h2><p class="think" id="think"></p><ul class="prev" id="prev"></ul>
      <div class="sws">
        <div class="sw"><span id="l-clock">Steady clock</span><button class="tog" role="switch" id="t-clock" aria-labelledby="l-clock"></button></div>
        <div class="sw"><span id="l-fps">Frame rate</span><button class="tog" role="switch" id="t-fps" aria-labelledby="l-fps"></button></div>
        <div class="sw"><span id="l-opt">Quiet background apps</span><button class="tog" role="switch" id="t-opt" aria-labelledby="l-opt"></button></div>
      </div></section>
    <section class="panel mid trend"><div class="head"><h2>Last 5 minutes</h2><div class="key"><span><i style="background:var(--s-cpu)"></i>CPU °C</span><span><i style="background:var(--s-gpu)"></i>GPU °C</span></div></div>
      <svg id="trend" role="img" aria-label="CPU and GPU temperature over the last 5 minutes"></svg></section>
    <section class="panel mid fans"><h2>Fans</h2><div class="seg" id="fanseg">${FANMODES.map(([m, t]) => `<button data-m="${m}">${t}</button>`).join('')}</div>
      <p class="muted small" id="fanwhy" style="margin:10px 0 4px"></p><div id="fanrows" style="margin-top:auto"></div></section>
    <section class="panel report hide" id="report"></section></div>`;

  const oops = e => { $('#sub').textContent = 'That didn’t work: ' + e.message; };
  $('#fanseg').onclick = async e => { const b = e.target.closest('button'); if (!b) return; try { await send('/api/fans/mode', { mode: b.dataset.m }); tick(); } catch (x) { oops(x); } };
  const flip = (id, save) => { $(id).onclick = async e => { const on = e.currentTarget.getAttribute('aria-checked') !== 'true'; setSwitch(id, on); try { await save(on); } catch (x) { oops(x); } }; };
  const setSwitch = (id, on, off) => { const b = $(id); b.classList.toggle('on', !!on); b.setAttribute('aria-checked', String(!!on)); b.disabled = !!off; };
  let opt = null;
  flip('#t-clock', on => send('/api/clock', { enabled: on }));
  flip('#t-fps', on => send('/api/fps', { enabled: on }));
  flip('#t-opt', async on => { opt = on; const o = await api('/api/optimiser'); await send('/api/optimiser', { ...o.config, enabled: on }); });
  const readOpt = () => api('/api/optimiser').then(o => { opt = !!o.enabled; }).catch(() => {});
  const readLast = () => api('/api/reports').then(r => { home.last = r[0] || null; }).catch(() => {});
  await Promise.all([readOpt(), readLast()]);
  let wasRunning = false, wasStock = null;

  async function tick() {
    if (token !== view) return;
    let d; try { d = await api('/api/live?window=300&lite=1'); } catch { lost(); return; }
    if (token !== view) return;
    if (wasRunning && !d.running) await readLast();
    if (wasStock !== null && wasStock !== d.stock) await readOpt();
    if (token !== view) return;
    wasRunning = d.running; wasStock = d.stock; home.data = d;
    const s = d.series || {}, idle = d.idle || {}, ck = d.clock, fps = d.fps, f = d.fans;
    const cpuT = d.running ? lastOf(s.cpuTemp) : idle.cpuTemp, gpuT = d.running ? lastOf(s.gpuTemp) : idle.gpuTemp;
    const [msg, warn] = headline(d, cpuT);
    setTop(d, d.running ? `${nice(d.game || 'Game')}, ${dur(d.elapsedSec)}` : 'Waiting for a game', msg, warn);
    $('#stats').innerHTML = homeStats(d);

    const c = tempDial('cpu', cpuT), spare = 95 - cpuT;
    setDial($('#d-cpu'), c, { state: c.value == null ? 'No reading' : d.running && ck && ck.throttling ? 'Being held back by heat' : spare <= 0 ? 'At its limit' : `${Math.round(spare)}°C to spare` });
    const g = tempDial('gpu', gpuT);
    setDial($('#d-gpu'), g, { state: g.value == null ? 'No reading' : g.value >= 87 ? 'At its limit' : `${Math.round(87 - g.value)}°C to spare` });

    const tl = d.thoughts || [], th = tl[tl.length - 1];
    $('#think').className = 'think ' + (th && th.kind === 'warn' ? 'warn' : '');
    typeThought(th ? th.text : 'Waiting for a game. When one starts I’ll load what I’ve learned about it.');
    $('#prev').innerHTML = tl.slice(-3, -1).reverse().map(t => `<li><span>${esc(t.time)}</span><span title="${esc(t.text)}">${esc(t.text)}</span></li>`).join('');
    setSwitch('#t-clock', ck && ck.enabled, !ck || !ck.available || ck.ignored);
    setSwitch('#t-fps', fps && fps.state !== 'off', !fps || fps.state === 'unavailable');
    if (opt !== null) setSwitch('#t-opt', opt);
    const box = $('#trend'), W = Math.max(200, box.clientWidth), H = Math.max(110, box.clientHeight);
    box.setAttribute('viewBox', `0 0 ${W} ${H}`);
    box.innerHTML = trendSvg(d.running ? s : {}, W, H);

    if (f) {
      $('#fanseg').querySelectorAll('button').forEach(b => { const on = b.dataset.m === f.mode; b.classList.toggle('on', on); b.setAttribute('aria-pressed', String(on)); b.disabled = !f.available; });
      $('#fanwhy').textContent = !f.available ? 'Fan control isn’t available: the ASUS driver wasn’t found.' : f.mode === 'off' ? 'The laptop’s own curve is in charge.' : `Now ${FANNAME[f.applied] || f.applied}. ${f.why}`;
    }
    const rpm = (n, v) => `<div class="fanrow"><span>${n}</span><div class="bar"><i style="width:${v > 0 ? Math.min(100, v / 65).toFixed(0) : 0}%"></i></div><span class="num">${v > 0 ? v + ' rpm' : 'stopped'}</span></div>`;
    $('#fanrows').innerHTML = rpm('CPU fan', d.running ? lastOf(s.cpuFan) : idle.cpuRpm) + rpm('GPU fan', d.running ? lastOf(s.gpuFan) : idle.gpuRpm);

    const rep = $('#report'), key = d.report ? d.report.game + d.report.date : '';
    rep.classList.toggle('hide', !d.report);
    if (key && home.report !== key) {
      rep.innerHTML = reportHtml(d.report) + '<div class="acts"><button class="primary" id="rp-ok">Done</button><button id="rp-all">See all report cards</button></div>';
      $('#rp-ok').onclick = async () => { rep.classList.add('hide'); await send('/api/reports'); };
      $('#rp-all').onclick = async () => { await send('/api/reports'); location.hash = '#/sessions'; };
    }
    home.report = key;
  }
  await tick();
  timer = every(tick, 1000);
}

// live details
async function liveView(token) {
  setTitle('Live details', 'Every sensor, and what they add up to.');
  app.innerHTML = `<div id="insights"></div><div id="banner"></div>
    <div class="dials4" id="dials"></div>
    <div class="panel"><div class="facts" id="facts"></div></div>
    <div id="sugg"></div>
    <div class="section-title">Charts</div><div id="charts"></div>
    <div class="panel"><h2>What was found this session</h2><div id="finds"></div></div>
    <div class="panel hide" id="actspanel"><h2>What G14 Pilot did</h2><div id="acts"></div></div>
    <details class="panel" id="hw"><summary>Laptop firmware settings (read only)</summary><div id="hwbody" style="margin-top:10px"></div></details>
    <details class="panel"><summary>Which sensors work</summary><pre id="sensors"></pre></details>
    <div class="row-actions"><button id="watch"></button><button id="demo">Create demo sessions</button></div>`;
  const charts = mountCharts($('#charts'));
  $('#hw').addEventListener('toggle', async e => { if (e.target.open) $('#hwbody').innerHTML = settingsTable(await api('/api/settings').catch(() => [])); });
  $('#demo').onclick = async () => { const r = await api('/api/demo', { method: 'POST' }); location.hash = '#/session/' + r.id; };
  let running = false;
  $('#watch').onclick = async () => {
    if (running) await api('/api/monitor/stop', { method: 'POST' });
    else {
      const name = await ask({ title: 'Watch without a game', body: 'Records sensors until you stop it. Give the session a name.', ok: 'Start', input: 'Manual' });
      if (name) await api('/api/monitor/start?label=' + encodeURIComponent(name), { method: 'POST' });
    }
    setTimeout(tick, 400);
  };
  const KEYS = ['cpuTemp', 'gpuTemp', 'cpuClock', 'gpuClock'], LABEL = { cpuTemp: 'CPU temperature', gpuTemp: 'GPU temperature', cpuClock: 'CPU clock', gpuClock: 'GPU clock' };
  $('#dials').innerHTML = KEYS.map(k => `<div class="panel dial" id="x-${k}"></div>`).join('');

  async function tick() {
    if (token !== view) return;
    let d; try { d = await api('/api/live?window=300'); } catch { lost(); return; }
    if (token !== view) return;
    running = d.running;
    setTop(d, 'Live details', d.running ? `${nice(d.game)}, ${dur(d.elapsedSec)}` : 'No game running. Temperatures and fans still update.');
    $('#watch').textContent = d.running ? 'Stop watching' : 'Watch without a game';
    $('#sensors').textContent = d.sensors;
    const s = d.series, last = k => lastOf(s[k]), idle = d.idle || {}, sc = d.control, ck = d.clock;
    $('#insights').innerHTML = (d.insights || []).map(insightHtml).join('');
    if ($('#cr-ok')) $('#cr-ok').onclick = async () => { await send('/api/crash'); tick(); };
    for (const k of KEYS) {
      const live = d.dials.find(x => x.key === k);
      const x = live || (k.endsWith('Temp') ? { ...tempDial(k.slice(0, 3), idle[k]), max: 105 } : { unit: 'MHz', value: null, min: 0, max: 1, zone: 'idle' });
      setDial($('#x-' + k), { ...x, label: LABEL[k] }, { marks: true, state: live && live.info.length && live.zone !== 'good' ? live.info[0].message : STATE[x.zone] });
    }
    const fact = (k, v, u = '') => v == null || v === '' ? '' : `<div><div class="k">${k}</div><div class="v">${esc(v)}${u ? `<small>${u}</small>` : ''}</div></div>`;
    $('#facts').innerHTML = fact('CPU load', last('cpuUtil'), '%') + fact('GPU load', last('gpuUtil'), '%') + fact('GPU power', last('gpuPower') == null ? null : Math.round(last('gpuPower')), 'W')
      + fact('CPU power limit', d.running ? (sc.effective === 'live' && sc.limitW > 0 ? sc.limitW + ' W' : 'normal') : null)
      + fact('CPU fan', d.running ? last('cpuFan') : idle.cpuRpm, 'rpm') + fact('GPU fan', d.running ? last('gpuFan') : idle.gpuRpm, 'rpm')
      + fact('Clock', !d.running || !ck ? null : ck.phase === 'holding' ? `held at ${ck.capMhz} MHz` : ck.throttling ? (ck.loss > 0 ? `held back ${ck.loss}%` : `${ck.dips} drops in 10 min`) : ck.swing >= 600 ? `swinging ${ck.swing} MHz` : 'steady')
      + (d.running && d.fps && d.fps.avgFps > 0 ? fact('Fps', Math.round(d.fps.avgFps)) + fact('1% low', Math.round(d.fps.low1Fps)) : '');
    $('#actspanel').classList.toggle('hide', !d.actions.length);
    $('#acts').innerHTML = actionsHtml(d.actions.slice().reverse());
    $('#sugg').innerHTML = suggestionsHtml(d.suggestions.filter(x => x.severity !== 'ok'));
    $('#banner').innerHTML = d.running && d.active.length ? `<div class="banner warn"><i class="led warn"></i><div><b>Something is limiting performance</b><ul>${d.active.map(a => `<li>${esc(a.message)}</li>`).join('')}</ul></div></div>` : '';
    $('#finds').innerHTML = d.running ? findingsHtml(d.findings.slice().reverse()) : '<div class="empty">Findings appear here while a game runs.</div>';
    charts.forEach(c => d.running ? c.set(s, d.findings) : c.set(null));
  }
  await tick();
  timer = every(tick, 1000);
}
const insightHtml = i => `<div class="insight ${i.severity === 'info' ? 'info' : 'warn'}"><i class="led ${i.severity === 'info' ? 'on' : 'warn'}"></i>
  <div><b>${esc(i.title)}</b><p>${esc(i.detail)}</p>${i.id === 'crash' ? '<button id="cr-ok" style="margin-top:8px">Got it</button>' : ''}</div></div>`;

// report cards
async function sessionsView(token) {
  setTitle('Report cards', 'How each game ran against your usual, and every session behind it.');
  app.innerHTML = '<div class="empty">Loading sessions…</div>';
  const [d, reports] = await Promise.all([api('/api/sessions'), api('/api/reports').catch(() => [])]);
  if (token !== view) return;
  if (!d.sessions.length) {
    app.innerHTML = `<div class="panel empty">No sessions yet. They appear automatically when a game starts.<br><br>
      <button id="demo" class="primary">Create a demo session</button></div>`;
    $('#demo').onclick = async () => { const r = await api('/api/demo', { method: 'POST' }); location.hash = '#/session/' + r.id; };
    return;
  }
  app.innerHTML = `<div class="panel" id="prove"></div>${reports.length ? `<div class="reports">${reports.map(r => `<div class="panel report">${reportHtml(r)}</div>`).join('')}</div>` : ''}<div class="section-title">All sessions</div><div class="panel" style="padding:8px 10px;overflow-x:auto"><table>
    <thead><tr><th>When</th><th>Game</th><th>Length</th><th>CPU max</th><th>GPU max</th><th>Issues</th><th>Note</th></tr></thead>
    <tbody>${d.sessions.map(s => `<tr class="row" data-id="${s.id}">
      <td>${when(s.start)}</td>
      <td>${esc(nice(s.game))} ${s.id === d.active ? '<span class="badge live">live</span>' : ''}</td>
      <td>${dur(s.durationSec)}</td>
      <td class="${tempClass(s.cpuMaxC, 88, 93)}">${s.cpuMaxC > 0 ? s.cpuMaxC + '°C' : '–'}</td>
      <td class="${tempClass(s.gpuMaxC, 82, 86)}">${s.gpuMaxC > 0 ? s.gpuMaxC + '°C' : '–'}</td>
      <td>${s.findings ? `<span class="badge warn">${s.findings}</span>` : '<span class="badge">0</span>'}</td>
      <td class="muted">${s.note ? esc(s.note) : ''}</td></tr>`).join('')}</tbody></table></div>`;
  provePanel($('#prove'), token).catch(() => $('#prove').remove());
  app.querySelectorAll('tr.row').forEach(r => {
    const open = () => { location.hash = '#/session/' + r.dataset.id; };
    r.onclick = open;
    if (prefs.get('keyboard') === 'on') { r.tabIndex = 0; r.onkeydown = e => { if (e.key === 'Enter') open(); }; }
  });
}

async function sessionView(token, id) {
  setTitle('Session');
  app.innerHTML = '<div class="empty">Loading the session…</div>';
  let d;
  try { d = await api('/api/session/' + encodeURIComponent(id)); }
  catch { app.innerHTML = '<div class="panel empty">That session no longer exists. <a href="#/sessions">Back to sessions</a></div>'; return; }
  if (token !== view) return;
  const m = d.meta;
  setTitle(nice(m.game), `${when(m.start)}, ${dur(m.durationSec)}`);
  app.innerHTML = `<div class="row-actions"><button id="back">All sessions</button>
      <span class="spacer"></span><button id="del" class="danger">Delete</button></div>
    <div class="panel" style="margin-top:0"><label class="sr" for="note">Note</label><textarea id="note" rows="2" placeholder="Add a note, e.g. 'SPL 50W, fan curve v2' to compare sessions later"></textarea></div>
    <div class="panel"><h2>Summary</h2><pre class="summary">${esc(d.summary)}</pre></div>
    ${suggestionsHtml(d.suggestions)}
    <div class="section-title">Charts</div>
    <div id="charts"></div>
    <div class="panel"><h2>What happened</h2>${findingsHtml(d.findings)}</div>
    ${d.actions && d.actions.length ? `<div class="panel"><h2>What G14 Pilot did</h2>${actionsHtml(d.actions)}</div>` : ''}
    <details class="panel"><summary>Hardware settings when this session started</summary><div style="margin-top:10px">${d.settings ? settingsTable(d.settings) : '<div class="muted">Not recorded for this session.</div>'}</div></details>`;
  $('#note').value = m.note || '';
  $('#note').onblur = () => api(`/api/session/${encodeURIComponent(id)}/note`, { method: 'POST', body: $('#note').value });
  $('#back').onclick = () => location.hash = '#/sessions';
  $('#del').onclick = async () => {
    if (!await ask({ title: 'Delete this session?', body: 'Its log files go too.', ok: 'Delete' })) return;
    try { await api('/api/session/' + encodeURIComponent(id), { method: 'DELETE' }); location.hash = '#/sessions'; }
    catch (e) { tell('Couldn’t delete it', e.message); }
  };
  mountCharts($('#charts')).forEach(c => c.set(d.series, d.findings));
}

// game profiles: one game at a time
async function profilesView(token, pick) {
  setTitle('Game profiles', 'Most games need nothing here. Blank means automatic.');
  const [d, learned, reports] = await Promise.all([api('/api/profiles'), api('/api/learned'), api('/api/reports').catch(() => [])]);
  if (token !== view) return;
  const def = d.defaults, know = new Map(learned.map(x => [x.game, x])), key = x => x.replace(/[^a-z0-9]/gi, '').toLowerCase(), played = new Set(reports.map(r => key(r.game)));
  const mine = d.games.filter(g => g.profile || know.has(g.label) || played.has(key(g.label)) || !g.inCatalog), rest = d.games.filter(g => !mine.includes(g));
  let sel = pick || (mine[0] || rest[0] || {}).label;
  app.innerHTML = `<div class="games narrow"><div class="panel glist"><button id="g-new" style="width:100%">Add a game</button>
      <label class="sr" for="g-find">Find a game</label><input id="g-find" placeholder="Find a game"><div id="g-names"></div></div><div id="g-one"></div></div>`;

  const list = () => {
    const q = $('#g-find').value.trim().toLowerCase(), hit = g => nice(g.label).toLowerCase().includes(q);
    const part = (title, games) => { const a = games.filter(hit); return a.length ? `<div class="group">${title}</div>` + a.map(g => `<button class="g ${g.label === sel ? 'on' : ''}" data-g="${esc(g.label)}">${esc(nice(g.label))}</button>`).join('') : ''; };
    $('#g-names').innerHTML = part('Yours', mine) + part('Recognised', rest) || '<p class="muted small" style="padding:10px">No game by that name. Use Add a game.</p>';
    $('#g-names').querySelectorAll('.g').forEach(b => b.onclick = () => { sel = b.dataset.g; list(); show(); });
  };

  function learnedHtml(g) {
    if (!g) return '<p class="muted">Nothing learned yet. With power tuning on, it learns a little from every session over 8 minutes.</p>';
    const state = g.disabled ? '<span class="badtext">Tuning is off: the PC restarted twice.</span>' : g.safeMode ? '<span class="warntext">Careful mode: power limit only.</span>' : g.crashes ? '<span class="warntext">Restarted during a session, so it’s being careful.</span>' : 'Going well.';
    const facts = [g.observedKind ? KIND[g.observedKind] : '', g.observedKind ? `usually CPU ${g.p90CpuC}°C and GPU ${g.p90GpuC}°C` : '', g.splW > 0 ? `starts at ${g.splW} W` : 'normal power limit', g.co < 0 ? `undervolt ${g.co}` : 'no undervolt', `${g.goodSessions} of ${g.sessions} sessions used`].filter(Boolean);
    return `<p>${state} <span class="muted">${esc(facts.join(', '))}.</span></p>${g.note ? `<p class="muted" style="margin-top:6px">${esc(g.note)}</p>` : ''}<div class="row-actions" style="margin-top:12px"><button id="g-forget">Forget what it learned</button></div>`;
  }

  function show() {
    const g = d.games.find(x => x.label === sel), host = $('#g-one');
    if (!g) { host.innerHTML = '<div class="panel empty">Pick a game on the left.</div>'; return; }
    const p = g.profile || {}, e = g.effective;
    const pickOne = (id, name, help, opts, cur) => `<div class="field"><label for="${id}">${name}<small>${help}</small></label><select id="${id}">${opts.map(([v, t]) => `<option value="${v}" ${String(cur ?? '') === v ? 'selected' : ''}>${t}</option>`).join('')}</select></div>`;
    const number = (id, name, help, v, auto) => `<div class="field"><label for="${id}">${name}<small>${help}</small></label><input id="${id}" type="number" value="${v ?? ''}" placeholder="${auto}"></div>`;
    host.innerHTML = `<div class="panel"><h2>${esc(nice(g.label))}</h2>
        <p class="muted">${esc(g.processes.map(x => x + '.exe').join(', '))}${g.catalogNote ? '. ' + esc(g.catalogNote) : ''}</p>
        <div style="margin-top:12px">
        ${pickOne('f-kind', 'What limits it', `Seen as ${KIND[e.kind] || e.kind} (${esc(e.kindSource)})`, [['', 'Automatic'], ['cpu', 'The CPU'], ['balanced', 'Both'], ['gpu', 'The GPU']], p.kind)}
        ${pickOne('f-governor', 'CPU power', 'Learn the best limit, or leave it alone', [['', 'Automatic'], ['true', 'Learn'], ['false', 'Leave alone']], p.governor)}
        ${pickOne('f-optimiser', 'Quiet background apps', 'Give this game priority while it runs', [['', 'Automatic'], ['true', 'On'], ['false', 'Off']], p.optimiser)}
        </div>
        <details style="margin-top:8px"><summary>Advanced</summary><div style="margin-top:8px">
        ${number('f-targetC', 'Aim for (°C)', 'CPU temperature to settle at', p.targetC, e.targetC)}
        ${number('f-minW', 'Never below (W)', 'Lowest CPU power it may learn', p.minW, def.minW)}
        ${number('f-normalW', 'Normal power (W)', 'What the laptop uses without tuning', p.normalW, def.normalW || 'automatic')}
        ${d.supportsCo ? number('f-coOffset', 'Fixed undervolt', 'Too much can crash the PC. Resets on reboot', p.coOffset, def.coOffset) : ''}
        ${d.supportsTemp ? number('f-tempLimitC', 'CPU temperature limit (°C)', 'The CPU slows itself smoothly at this point', p.tempLimitC, def.tempLimitC || 'off') : ''}
        ${pickOne('f-allowKernel', 'Ryzen driver', 'Never keeps this game clear of it. Valorant is set that way', [['', e.allowKernel ? 'Automatic (allowed)' : 'Automatic (never)'], ['true', 'Allowed'], ['false', 'Never']], p.allowKernel)}
        </div></details>
        <div class="row-actions" style="margin-top:16px"><button class="primary" id="g-save">Save</button><button id="g-reset">Back to automatic</button><span class="muted" id="g-said" role="status"></span></div></div>
      <div class="panel"><h2>What Sonos has learned</h2>${learnedHtml(know.get(g.label))}
        <p class="muted small" style="margin-top:10px">Profiles only act while power tuning is on (<a href="#/sonos">Sonos page</a>). It’s ${d.effective === 'live' ? 'on' : 'off'} now.</p></div>`;
    const val = id => { const x = $(id); return x && x.value !== '' ? x.value : undefined; }, n = id => { const v = val(id); return v === undefined ? undefined : +v; }, b = id => { const v = val(id); return v === undefined ? undefined : v === 'true'; };
    const url = '/api/profiles/' + encodeURIComponent(g.label);
    $('#g-save').onclick = async () => {
      try {
        await send(url, { kind: val('#f-kind'), governor: b('#f-governor'), optimiser: b('#f-optimiser'), targetC: n('#f-targetC'), minW: n('#f-minW'), normalW: n('#f-normalW'), coOffset: n('#f-coOffset'), tempLimitC: n('#f-tempLimitC'), allowKernel: b('#f-allowKernel') });
        $('#g-said').textContent = 'Saved. Used from the next start of this game.';
      } catch (x) { $('#g-said').textContent = 'Not saved: ' + x.message; }
    };
    $('#g-reset').onclick = async () => { await api(url, { method: 'DELETE' }); profilesView(token, g.label); };
    if ($('#g-forget')) $('#g-forget').onclick = async () => {
      if (!await ask({ title: `Forget what it learned about ${nice(g.label)}?`, body: 'The next session starts from the starter profile again.', ok: 'Forget' })) return;
      await api('/api/learned/' + encodeURIComponent(g.label), { method: 'DELETE' }); profilesView(token, g.label);
    };
  }

  async function add() {
    sel = null; list();
    $('#g-one').innerHTML = `<div class="panel"><h2>Add a game</h2><p class="lead">Choose the game’s .exe, or pick it from what’s running now. It gets a starter profile and is tuned from its own sessions.</p>
      <div class="row-actions"><button id="a-pick">Choose the .exe</button><input type="file" id="a-file" accept=".exe" hidden aria-label="Game .exe">
        <label class="sr" for="a-run">Running programs</label><select id="a-run" style="max-width:320px"><option value="">Running programs</option></select></div>
      <div class="add-game" style="margin-top:14px"><label>File name, without .exe<br><input id="a-proc" placeholder="cs2"></label><label>Name (optional)<br><input id="a-label"></label><button class="primary" id="a-add">Add</button></div>
      <p class="muted" id="a-said" role="status" style="margin-top:10px"></p></div>`;
    $('#a-pick').onclick = () => $('#a-file').click();
    $('#a-file').onchange = e => { const f = e.target.files[0]; if (f) { $('#a-proc').value = f.name.replace(/\.exe$/i, ''); $('#a-label').value = ''; } };
    $('#a-run').onchange = e => { const o = e.target.selectedOptions[0]; if (o && o.value) { $('#a-proc').value = o.value; $('#a-label').value = o.dataset.label || ''; } };
    $('#a-add').onclick = async () => {
      const r = await send('/api/games', { process: $('#a-proc').value, label: $('#a-label').value });
      if (r.ok) profilesView(token, r.label); else $('#a-said').textContent = r.error;
    };
    const run = await api('/api/processes').catch(() => []);
    if ($('#a-run')) $('#a-run').innerHTML += run.map(x => `<option value="${esc(x.process)}" data-label="${esc(x.known || '')}">${esc(x.process)}${x.known ? ` (${esc(nice(x.known))})` : ''}: ${esc(x.title.slice(0, 40))}</option>`).join('');
  }
  $('#g-find').oninput = list; $('#g-new').onclick = add;
  list(); show();
}

// Sonos
async function sonosView(token) {
  setTitle('Sonos System', 'Tunes each game once as it loads, learns from every session, and puts everything back after.');
  app.innerHTML = `<div class="panel" id="log"></div>
    <div class="panel" id="ctl"></div>
    <div class="panel" id="clockp"></div>
    <div class="grid2"><div class="panel" id="gpup"></div><div class="panel" id="fpsp"></div></div>
    <div class="panel" id="opt"><div class="empty">Loading…</div></div>`;
  let optBuilt = false;
  async function tick() {
    if (token !== view) return;
    let d;
    try { d = await api('/api/live?window=30&lite=1'); } catch { lost(); return; }
    if (token !== view) return;
    setTop(d);
    const tl = (d.thoughts || []).slice(-6).reverse();
    $('#log').innerHTML = '<h2>What it’s been doing</h2>' + (tl.length ? `<ul class="prev">${tl.map(t => `<li><span>${esc(t.time)}</span><span title="${esc(t.text)}">${esc(t.text)}</span></li>`).join('')}</ul>` : '<p class="muted">Nothing yet. It wakes up when a game starts.</p>');
    clockPanel($('#clockp'), d.clock);
    fpsPanel($('#fpsp'), d.fps); gpuPanel($('#gpup'), d.gpu);
    ctlUpdate($('#ctl'), d.control, d.running, () => setTimeout(tick, 300));
    const o = await api('/api/optimiser');
    if (token !== view) return;
    if (!optBuilt) { optBuilt = true; optBuild($('#opt'), o); }
    optStatus($('#opt'), o);
  }
  await tick();
  timer = every(tick, 3000);
}

function optBuild(host, o) {
  const c = o.config;
  host.innerHTML = `<h2>Quiet background apps <span class="pill" id="opill"></span></h2>
    <p class="lead">Lowers the priority of background apps while you play. Spotify, Discord and Bluetooth are never touched. <b>Off by default.</b></p>
    <details class="how"><summary>How it works</summary><p class="muted" style="margin:0 0 6px">While a game runs, Sonos can give it more of the CPU by lowering the priority of background apps that don't need to be fast (OneDrive syncing, updaters, Teams and similar).
      Nothing is closed, paused or stopped, no driver is used, and <b>Spotify, Discord, Bluetooth, audio, antivirus and anti-cheat are never touched</b>.
      Honest expectation: a few percent and smoother 1% lows when something is busy in the background, nothing dramatic. <b>Off by default.</b></p></details>
    <div id="ostate" class="muted" style="margin-bottom:8px"></div>
    <div class="ctl-grid">
      <label class="chk"><span><input id="o-bg" type="checkbox"> Lower background apps while a game runs</span></label>
      <label>How hard<select id="o-lvl"><option value="belownormal">Gentle (below normal)</option><option value="idle">Strong (idle: only gets CPU the game doesn't want)</option></select></label>
      <label class="chk"><span><input id="o-game" type="checkbox"> Raise the game's own priority to High (skipped for games set to "never touch the driver")</span></label>
      <label class="chk"><span><input id="o-toast" type="checkbox"> Mute notification pop-ups while a game runs</span></label>
    </div>
    <div class="row-actions"><button id="o-on" class="primary"></button><button id="o-save">Save</button><span id="o-res" class="muted"></span></div>

    <h3>Apps lowered during games</h3>
    <div id="o-list" class="muted" style="font-size:13px"></div>
    <div class="row-actions" style="margin-top:8px"><button id="o-scan">Find what's busy right now</button><span id="o-scanres" class="muted"></span></div>
    <div id="o-scantable"></div>

    <h3>One-time tweak</h3>
    <div class="row-actions"><span id="o-gb" class="muted" style="flex:1;min-width:240px"></span><button id="o-gbbtn"></button></div>`;

  $('#o-bg').checked = c.lowerBackground; $('#o-lvl').value = c.backgroundLevel;
  $('#o-game').checked = c.raiseGamePriority; $('#o-toast').checked = c.silenceNotifications;
  const post = (path, body) => api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: body == null ? '' : JSON.stringify(body) });
  const form = on => ({ enabled: on, lowerBackground: $('#o-bg').checked, backgroundLevel: $('#o-lvl').value, raiseGamePriority: $('#o-game').checked,
    silenceNotifications: $('#o-toast').checked, extraBackground: host._extra || [] });
  host._extra = [...c.extraBackground];
  host._enabled = c.enabled;
  $('#o-save').onclick = async () => { const r = await post('/api/optimiser', form(host._enabled)); $('#o-res').textContent = r.ok ? 'Saved.' : 'Problem: ' + (r.error || 'failed'); };
  $('#o-on').onclick = async () => {
    const r = await post('/api/optimiser', form(!host._enabled));
    $('#o-res').textContent = r.ok ? (host._enabled ? 'It’s off.' : 'It’s on, from your next game.') : 'Problem: ' + (r.error || 'failed');
  };
  $('#o-gbbtn').onclick = async () => {
    const r = await post('/api/optimiser/gamebar?off=' + (host._gbOff ? '0' : '1'));
    $('#o-res').textContent = r.message || '';
  };
  $('#o-scan').onclick = async () => {
    $('#o-scanres').textContent = 'Looking… (a couple of seconds)'; $('#o-scan').disabled = true;
    let list = [];
    try { list = await api('/api/optimiser/scan'); } catch {}
    $('#o-scan').disabled = false;
    $('#o-scanres').textContent = list.length ? 'Busiest apps now. "Add" lowers them during games from the next game on.' : 'Nothing notable is busy.';
    $('#o-scantable').innerHTML = list.length ? `<table ><thead><tr><th>App</th><th>CPU</th><th>Memory</th><th></th></tr></thead><tbody>${list.map(i =>
      `<tr><td><b>${esc(i.name)}</b></td><td>${i.cpuPct}%</td><td>${i.memMb} MB</td><td>${i.protected ? '<span class="muted">never touched</span>'
        : i.inList ? '<span class="muted">already on the list</span>' : `<button class="o-add" data-n="${esc(i.name)}">Add</button>`}</td></tr>`).join('')}</tbody></table>` : '';
    host.querySelectorAll('.o-add').forEach(b => b.onclick = async () => {
      host._extra = [...new Set([...host._extra, b.dataset.n])];
      const r = await post('/api/optimiser', form(host._enabled));
      b.outerHTML = r.ok ? '<span class="muted">added</span>' : '<span class="muted">not added</span>';
    });
  };
}

function optStatus(host, o) {
  host._enabled = o.enabled; host._gbOff = o.gameBarCaptureOff;
  const pill = $('#opill', host); pill.textContent = o.enabled ? 'On' : 'Off'; pill.className = 'pill ' + (o.enabled ? 'live' : 'off');
  $('#o-on', host).textContent = o.enabled ? 'Turn it off' : 'Turn it on';
  $('#ostate', host).innerHTML = (o.message ? `<div class="notice">${esc(o.message)}</div>` : '') +
    (o.active ? `Right now for <b>${esc(o.game)}</b>: lowered ${o.loweredCount} background app${o.loweredCount === 1 ? '' : 's'}${o.loweredNames.length ? ' (' + esc(o.loweredNames.join(', ')) + ')' : ''}` +
      `${o.gamePriorityRaised ? ', game on high priority' : ''}${o.notificationsSilenced ? ', notifications muted' : ''}.` : 'Nothing is changed right now.');
  $('#o-list', host).innerHTML = 'Built in: ' + o.builtIn.map(esc).join(', ') + '.' +
    (host._extra.length ? '<br>Yours: ' + host._extra.map(n => `<span class="chip">${esc(n)} <button class="o-rm" data-n="${esc(n)}" aria-label="Remove ${esc(n)}">×</button></span>`).join(' ') : '');
  host.querySelectorAll('.o-rm').forEach(a => a.onclick = async e => {
    host._extra = host._extra.filter(x => x !== a.dataset.n);
    await send('/api/optimiser', { enabled: host._enabled, lowerBackground: $('#o-bg').checked,
      backgroundLevel: $('#o-lvl').value, raiseGamePriority: $('#o-game').checked, silenceNotifications: $('#o-toast').checked, extraBackground: host._extra });
  });
  $('#o-gb', host).textContent = o.gameBarCaptureOff
    ? 'Xbox Game Bar background recording is OFF (it costs a little performance in every game while on).'
    : 'Xbox Game Bar background recording is on. Turning it off saves a little performance in every game and can be undone here.';
  $('#o-gbbtn', host).textContent = o.gameBarCaptureOff ? 'Undo: turn it back on' : 'Turn Game Bar recording off';
}

// fans
async function fansView(token) {
  setTitle('Fans', 'Three curves you can shape, and Auto to switch between them.');
  app.innerHTML = '<div class="empty">Loading fan curves…</div>';
  let P = await api('/api/fans');
  if (token !== view) return;
  if (P.available === false) { app.innerHTML = '<div class="panel empty">Fan control isn’t available in this build.</div>'; return; }
  const E = { preset: 'gaming', fan: 'cpu', dirty: false, work: JSON.parse(JSON.stringify(P.config)), saveMsg: '' };
  const lim = P.limits, floorAt = t => {
    const f = P.floor; if (t <= f[0][0]) return f[0][1];
    for (let i = 1; i < f.length; i++) if (t <= f[i][0]) return Math.ceil(f[i - 1][1] + (t - f[i - 1][0]) / (f[i][0] - f[i - 1][0]) * (f[i][1] - f[i - 1][1]));
    return 100;
  };
  const post = (path, body) => api(path, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: body == null ? '' : JSON.stringify(body) });
  const curve = () => E.work[E.preset][E.fan];

  app.innerHTML = `    <div id="fnotice"></div>
    <div class="modes" id="modes"></div>
    <div id="fwhy" class="muted" style="margin-bottom:6px"></div>
    <div id="fperf" class="muted" style="margin-bottom:6px;font-size:13px"></div>
    <div class="fanlive" id="fanlive"></div>

    <div class="panel"><h2 style="margin-bottom:6px">Curve editor</h2>
      <div class="row-actions" style="margin-bottom:8px">
        <span class="seg" id="ptabs"><button data-p="silent">Silent</button><button data-p="normal">Normal</button><button data-p="gaming">Gaming</button></span>
        <span class="seg" id="ftabs"><button data-f="cpu">CPU fan</button><button data-f="gpu">GPU fan</button></span>
        <button id="copy" title="Use this fan’s curve for the other fan too">Copy to the other fan</button>
        <span class="spacer"></span><span class="muted" id="emsg"></span>
        <button id="revert">Revert</button><button id="save" class="primary">Save curves</button>
      </div>
      <div class="editor"><svg id="ed" viewBox="0 0 760 350"></svg></div>
      <div class="muted" style="font-size:12.5px;margin-top:6px">Drag the dots (or click one and use the arrow keys). The red area is below the safety line and can’t be used, so it gets pushed up automatically.
        The last point is always 100%, so anything hotter than the curve runs flat out. The dashed line is the curve the laptop was using when Sonos took over.</div>
    </div>

    <div class="panel"><h2>Automatic switching</h2>
      <div class="ctl-grid">
        <label class="chk"><span><input id="s-on" type="checkbox"> In <b>Auto</b>, use Silent late at night when no game is running</span></label>
        <label>From (hour)<select id="s-from"></select></label><label>Until (hour)<select id="s-to"></select></label>
        <label class="chk"><span><input id="s-soak" type="checkbox"> Tell me about heat soak (long stretches hot with the fans flat out)</span></label>
        <label>Counts as hot from (°C CPU)<input id="s-soakc" type="number" min="80" max="95"></label>
      </div>
      <div class="ctl-grid" style="margin-top:6px">
        <label class="chk"><span><input id="s-turbo" type="checkbox"> Switch the laptop to <b>Turbo</b> while fan control is on (and put it back after)</span></label>
      </div>
      <div class="muted" style="font-size:13px;margin-bottom:6px">The laptop’s firmware caps how fast the fans can spin in Balanced and Silent modes, which is why G-Helper’s Turbo mode reaches higher RPM. Turbo also raises the laptop’s own power budget, same as G-Helper’s Turbo does.</div>
      <div class="muted" style="font-size:13px">Auto = <b>Gaming</b> whenever a game is running, <b>Silent</b> inside the late-night window, <b>Normal</b> the rest of the time. Changes between presets wait at least 30 s (except going to Gaming, which is instant).</div>
    </div>

    <div class="panel"><h2>Health &amp; heat</h2><div id="ins" class="muted">Loading…</div>
      <div class="faq"><b>Is running the fans flat out bad for them?</b> Not by itself. Laptop fans are built to run at full speed for hours; what wears them is total running time, and dust (which makes them work hardest). The thing that really shortens a laptop’s life is <i>heat</i>, so using full speed when it’s hot is the right trade. What Sonos avoids is pegging 100% when 85–95% cools almost as well, and running flat out when it isn’t needed.</div>
      <div class="faq"><b>Heat soak</b> means the whole chassis (keyboard, heatsink, battery area) has warmed through, so temperatures stop recovering between spikes. Pausing for a few minutes, raising the back of the laptop or cooling the room resets it far faster than it built up.</div>
      <div class="faq"><b>Dust:</b> the laptop has no airflow sensor, so nothing can measure it directly. Sonos watches two indirect signs across your sessions (a fan turning slower than it used to for the same command, and the CPU running hotter than it used to at the same load with the fans maxed) and tells you when either shows up. Compressed air through the vents every 6–12 months is the usual fix.</div>
      <div class="row-actions"><span class="muted" id="inscount"></span><button class="danger" id="insclear">Forget fan history</button></div></div>`;

  // static pieces
  const hours = Array.from({ length: 24 }, (_, h) => `<option value="${h}">${String(h).padStart(2, '0')}:00</option>`).join('');
  $('#s-from').innerHTML = hours; $('#s-to').innerHTML = hours;
  const fillSchedule = () => { const c = E.work; $('#s-turbo').checked = c.perfMode === 'turbo'; $('#s-on').checked = c.autoSilentSchedule; $('#s-from').value = c.silentFromHour; $('#s-to').value = c.silentToHour; $('#s-soak').checked = c.heatSoakAdvice; $('#s-soakc').value = c.heatSoakCpuC; };
  const readSchedule = () => { const c = E.work; c.perfMode = $('#s-turbo').checked ? 'turbo' : 'keep'; c.autoSilentSchedule = $('#s-on').checked; c.silentFromHour = +$('#s-from').value; c.silentToHour = +$('#s-to').value; c.heatSoakAdvice = $('#s-soak').checked; c.heatSoakCpuC = +$('#s-soakc').value; E.dirty = true; $('#save').disabled = false; };
  fillSchedule();
  ['#s-turbo', '#s-on', '#s-from', '#s-to', '#s-soak', '#s-soakc'].forEach(s => $(s).onchange = readSchedule);

  // editor
  const W = 760, H = 350, m = { l: 46, r: 16, t: 30, b: 34 }, TMIN = 25, TMAX = 100;
  const X = t => m.l + (t - TMIN) / (TMAX - TMIN) * (W - m.l - m.r), Y = p => m.t + (1 - p / 100) * (H - m.t - m.b);
  const unX = x => TMIN + (x - m.l) / (W - m.l - m.r) * (TMAX - TMIN), unY = y => (1 - (y - m.t) / (H - m.t - m.b)) * 100;
  let live = { cpuTemp: -1, gpuTemp: -1 };

  let drag = -1;
  const edEl = $('#ed');
  edEl.onpointermove = ev => {
    if (drag < 0) return;
    const r = edEl.getBoundingClientRect(), k = W / r.width;
    move(drag, Math.round(unX((ev.clientX - r.left) * k)), Math.round(unY((ev.clientY - r.top) * k)));
  };
  edEl.onpointerup = edEl.onpointercancel = () => { drag = -1; };
  function drawEditor() {
    const c = curve(), fw = P.status[E.fan === 'cpu' ? 'firmwareCpu' : 'firmwareGpu'];
    let s = '';
    for (let p = 0; p <= 100; p += 20) s += `<line x1="${m.l}" x2="${W - m.r}" y1="${Y(p)}" y2="${Y(p)}" stroke="var(--edge)"/><text x="${m.l - 8}" y="${Y(p) + 4}" text-anchor="end" font-size="12" fill="var(--ink2)">${p}%</text>`;
    for (let t = 30; t <= 100; t += 10) s += `<line y1="${m.t}" y2="${H - m.b}" x1="${X(t)}" x2="${X(t)}" stroke="var(--edge)"/><text x="${X(t)}" y="${H - m.b + 18}" text-anchor="middle" font-size="12" fill="var(--ink2)">${t}°</text>`;
    // unsafe area (below the floor line)
    const fl = [[TMIN, 0], ...P.floor, [TMAX, 100]];
    s += `<polygon points="${fl.map(([t, p]) => `${X(t)},${Y(p)}`).join(' ')} ${X(TMAX)},${Y(0)} ${X(TMIN)},${Y(0)}" fill="var(--heat2)" fill-opacity=".14"/>`;
    s += `<polyline points="${fl.map(([t, p]) => `${X(t)},${Y(p)}`).join(' ')}" fill="none" stroke="var(--hot)" stroke-opacity=".7" stroke-dasharray="5 4"/>`;
    s += `<text x="${X(62)}" y="${Y(7)}" font-size="12" fill="var(--hot)" opacity=".85">below the safety line</text>`;
    if (fw) s += `<polyline points="${fw.temps.map((t, i) => `${X(t)},${Y(fw.speeds[i])}`).join(' ')}" fill="none" stroke="var(--ink2)" stroke-dasharray="4 4" stroke-width="1.6"/>`;
    s += '<g id="nowg"></g>';
    // curve (extends flat to the right from the last point)
    const pts = c.temps.map((t, i) => [X(t), Y(c.speeds[i])]);
    const last = pts[pts.length - 1];
    s += `<polyline points="${pts.map(p => p.join(',')).join(' ')} ${X(TMAX)},${last[1]}" fill="none" stroke="var(--s-cpu)" stroke-width="3" stroke-linejoin="round"/>`;
    s += pts.map((p, i) => `<g class="handle" tabindex="0" data-i="${i}"><circle cx="${p[0]}" cy="${p[1]}" r="16" fill="transparent"/><circle class="h" cx="${p[0]}" cy="${p[1]}" r="7.5" fill="${i === 7 ? 'var(--s-cpu)' : 'var(--fill)'}" stroke="var(--card)" stroke-width="2"/>
      <text x="${p[0]}" y="${p[1] - 13}" text-anchor="middle" font-size="11.5" fill="var(--ink)">${c.temps[i]}° · ${c.speeds[i]}%</text></g>`).join('');
    $('#ed').innerHTML = s;
    drawNow();
    $('#ed').querySelectorAll('.handle').forEach(g => {
      const i = +g.dataset.i;
      g.onpointerdown = ev => { drag = i; $('#ed').setPointerCapture(ev.pointerId); ev.preventDefault(); };
      g.onkeydown = ev => {
        const c = curve(), d = { ArrowUp: [0, 1], ArrowDown: [0, -1], ArrowLeft: [-1, 0], ArrowRight: [1, 0] }[ev.key];
        if (!d) return; ev.preventDefault();
        const step = ev.shiftKey ? 5 : 1;
        move(i, c.temps[i] + d[0] * step, c.speeds[i] + d[1] * step, true);
      };
    });
  }
  function drawNow() {
    const g = $('#nowg'); if (!g) return;
    const tnow = E.fan === 'cpu' ? live.cpuTemp : live.gpuTemp;
    g.innerHTML = tnow > 0 ? `<line x1="${X(tnow)}" x2="${X(tnow)}" y1="${m.t}" y2="${H - m.b}" stroke="var(--s-cpu)" stroke-opacity=".7"/><text x="${X(tnow) + 5}" y="${m.t + 12}" font-size="12" fill="var(--s-cpu)">now ${tnow}°</text>` : '';
  }
  function move(i, t, p, keepFocus) {
    const c = curve(), n = 8;
    const tLo = i === 0 ? TMIN : c.temps[i - 1] + lim.minGap;
    const tHi = i === n - 1 ? lim.maxLastTemp : c.temps[i + 1] - lim.minGap;
    t = Math.max(tLo, Math.min(tHi, t));
    if (i === n - 1) p = 100;
    const pLo = Math.max(floorAt(t), i === 0 ? 0 : c.speeds[i - 1]), pHi = i === n - 1 ? 100 : c.speeds[i + 1];
    p = Math.max(pLo, Math.min(Math.max(pLo, pHi), p));
    c.temps[i] = t; c.speeds[i] = p; E.dirty = true; $('#save').disabled = false; $('#emsg').textContent = 'Unsaved changes';
    drawEditor();
    if (keepFocus) $('#ed').querySelector(`.handle[data-i="${i}"]`)?.focus();
  }
  const syncTabs = () => {
    $('#ptabs').querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.p === E.preset));
    $('#ftabs').querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.f === E.fan));
  };
  $('#ptabs').onclick = e => { const b = e.target.closest('button'); if (b) { E.preset = b.dataset.p; syncTabs(); drawEditor(); } };
  $('#ftabs').onclick = e => { const b = e.target.closest('button'); if (b) { E.fan = b.dataset.f; syncTabs(); drawEditor(); } };
  $('#copy').onclick = () => { const o = E.fan === 'cpu' ? 'gpu' : 'cpu'; E.work[E.preset][o] = JSON.parse(JSON.stringify(curve())); E.dirty = true; $('#save').disabled = false; $('#emsg').textContent = `Copied to the ${o.toUpperCase()} fan (unsaved)`; };
  $('#revert').onclick = () => { E.work = JSON.parse(JSON.stringify(P.config)); E.dirty = false; fillSchedule(); drawEditor(); $('#save').disabled = true; $('#emsg').textContent = ''; };
  $('#save').onclick = async () => {
    const r = await post('/api/fans', E.work);
    if (!r.ok) { $('#emsg').textContent = 'Not saved: ' + r.error; return; }
    P = r.fans; E.work = JSON.parse(JSON.stringify(P.config)); E.dirty = false; $('#save').disabled = true;
    $('#emsg').textContent = r.changes.length ? 'Saved. Adjusted for safety: ' + r.changes.join(' ') : 'Saved';
    drawEditor();
  };
  $('#save').disabled = true;
  syncTabs(); drawEditor();

  // modes / live
  const MODES = [['auto', 'Auto', 'Gaming in games, Silent at night, Normal otherwise'], ['silent', 'Silent', 'Quietest safe curve'], ['normal', 'Normal', 'Everyday'], ['gaming', 'Gaming', 'Maximum cooling'], ['off', 'Stock', 'Laptop’s own curve']];
  function paintStatus() {
    const st = P.status;
    $('#modes').innerHTML = MODES.map(([m, t, sub]) => `<button class="mode ${st.mode === m ? 'sel' : ''} ${m !== 'auto' && m !== 'off' && st.applied === m ? 'now' : ''}" data-m="${m}"><b>${t}</b><span>${sub}</span></button>`).join('');
    $('#modes').querySelectorAll('.mode').forEach(el => el.onclick = async () => { const r = await post('/api/fans/mode', { mode: el.dataset.m }); if (r.fans) { P = { ...P, status: r.fans.status, config: P.config }; paintStatus(); } });
    $('#fwhy').innerHTML = !st.available ? esc(st.problem || 'The ASUS driver isn’t available.') : `Now: <b>${FANNAME[st.applied] || st.applied}</b>. ${esc(st.why)}`;
    $('#fperf').innerHTML = st.perfMode >= 0 ? `Laptop performance mode: <b>${['Balanced', 'Turbo', 'Silent'][st.perfMode] || st.perfMode}</b> (the firmware limits fan speed in Balanced and Silent).` : '';
    let n = '';
    if (st.tripped) n += `<div class="notice"><b>Watchdog:</b> ${esc(st.tripReason || '')} The laptop’s own curve is in charge for another ${Math.ceil(st.holdLeftSec / 60)} min. <button id="retry">Try custom curves again now</button></div>`;
    for (const w of st.warnings || []) n += `<div class="notice">${esc(w)}</div>`;
    if (st.mode !== 'off' && !(st.warnings || []).length && !st.tripped) n += `<div class="muted" style="font-size:13px;margin-bottom:6px">Tip: if you also use G-Helper, untick <b>Apply Fan Curve</b> in it, otherwise the two will fight over the fans.</div>`;
    $('#fnotice').innerHTML = n;
    if ($('#retry')) $('#retry').onclick = async () => { await post('/api/fans/clear-trip'); poll(); };
    live = { cpuTemp: st.cpuTemp, gpuTemp: st.gpuTemp };
    const fl = (name, rpm, pct, peak) => `<div class="panel"><div class="muted">${name}</div>
      <div class="n num">${rpm > 0 ? rpm : 'Stopped'}${rpm > 0 ? '<small> rpm</small>' : ''}</div><div class="bar" style="margin:8px 0"><i style="width:${pct >= 0 ? pct : (rpm > 0 ? Math.min(100, rpm / 65) : 0)}%"></i></div>
      <div class="muted small">${pct >= 0 ? `The curve asks for ${pct}%. ` : ''}${peak > 0 ? `Highest since start: ${peak} rpm.` : ''}</div></div>`;
    $('#fanlive').innerHTML = fl('CPU fan' + (st.cpuTemp > 0 ? `, ${st.cpuTemp}°C` : ''), st.cpuRpm, st.cpuPct, st.peakCpuRpm) + fl('GPU fan' + (st.gpuTemp > 0 ? `, ${st.gpuTemp}°C` : ''), st.gpuRpm, st.gpuPct, st.peakGpuRpm);
  }
  async function poll() {
    if (token !== view) return;
    try {
      const f = await api('/api/fans'); if (token !== view) return;
      P.status = f.status; paintStatus();
      drawNow();
    } catch {}
  }
  paintStatus();
  timer = every(poll, 1500);
  // insights
  try {
    const i = await api('/api/insights');
    $('#ins').innerHTML = i.current.length ? i.current.map(x => `<p><b>${esc(x.title)}.</b> ${esc(x.detail)}</p>`).join('')
      : '<p>Nothing to report: no heat soak, and no sign of a slowing fan.</p>';
    $('#inscount').textContent = `${i.sessionsRecorded} session${i.sessionsRecorded === 1 ? '' : 's'} recorded for comparison (needs about 5 long sessions on custom curves before trends mean anything).`;
  } catch {}
  $('#insclear').onclick = async () => { if (await ask({ title: 'Forget the fan history?', body: 'The checks for dust and a slowing fan start again from scratch.', ok: 'Forget' })) { await post('/api/insights/clear'); fansView(token); } };
}

// my laptop
const LIDMODES = [['off', 'Off'], ['clock', 'Clock'], ['temps', 'Temps'], ['text', 'Text'], ['picture', 'Picture'], ['builtin', 'Animation']];
const segHtml = (id, items, cur, label) => `<div class="seg wrap" id="${id}" role="group" aria-label="${esc(label)}">${items.map(([v, t]) => `<button data-v="${esc(v)}" class="${String(v) === String(cur) ? 'on' : ''}" aria-pressed="${String(v) === String(cur)}">${esc(t)}</button>`).join('')}</div>`;
const segSet = (el, cur) => el.querySelectorAll('button').forEach(b => { const on = b.dataset.v === String(cur); b.classList.toggle('on', on); b.setAttribute('aria-pressed', String(on)); });

/** Draws the lid's real dots and plays the frames the laptop would show. */
function lidPreview(canvas, shape) {
  let frames = [], i = 0, player = null;
  const px = 2.91, w = shape.columns * px + px / 2, h = shape.rows + 1;
  function draw() {
    const dpr = window.devicePixelRatio || 1, cw = canvas.clientWidth, s = cw / w;
    if (!cw) return;
    canvas.width = Math.round(cw * dpr); canvas.height = Math.round(h * s * dpr);
    const c = canvas.getContext('2d'); c.setTransform(s * dpr, 0, 0, s * dpr, 0, 0);
    const f = frames[i % (frames.length || 1)];
    shape.lights.forEach(([x, y], n) => {
      const v = f ? f[n] : 0;
      c.fillStyle = v > 20 ? `rgba(255,255,255,${(.35 + .65 * v / 255).toFixed(2)})` : 'rgba(255,255,255,.13)';
      c.beginPath(); c.ellipse((x + (y % 2) / 2 + .5) * px, y + .8, .82, .42, 0, 0, 7); c.fill();
    });
  }
  new ResizeObserver(draw).observe(canvas);
  return {
    set(list, delay) {
      clearInterval(player); frames = list.map(b => Uint8Array.from(atob(b), c => c.charCodeAt(0))); if (list.length < 2) i = 0; draw();
      if (frames.length > 1) player = setInterval(() => { if (!canvas.isConnected) return clearInterval(player); if (!document.hidden) { i = (i + 1) % frames.length; draw(); } }, Math.max(50, delay));
    },
  };
}
const toB64 = u => btoa(Array.from(u, b => String.fromCharCode(b)).join(''));

/** Picture or gif in, up to 150 frames of lid dots out. */
async function lidFrames(file, shape, zoom) {
  const W = shape.columns * 2, H = shape.rows, c = new OffscreenCanvas(W, H), g = c.getContext('2d', { willReadFrequently: true });
  const one = img => {
    const iw = img.displayWidth || img.width, ih = img.displayHeight || img.height, real = 96, k = Math.max(real / iw, H / ih) * zoom, sx = W / real;
    g.fillStyle = '#000'; g.fillRect(0, 0, W, H); g.imageSmoothingQuality = 'high';
    g.drawImage(img, (real / 2 - iw * k / 2) * sx, H / 2 - ih * k / 2, iw * k * sx, ih * k);
    const d = g.getImageData(0, 0, W, H).data;
    return toB64(shape.lights.map(([x, y]) => { const p = 4 * (y * W + 2 * x + y % 2), v = Math.round(.3 * d[p] + .59 * d[p + 1] + .11 * d[p + 2]); return v > 20 ? v : 0; }));
  };
  if (/gif|webp/.test(file.type) && window.ImageDecoder) {
    const dec = new ImageDecoder({ data: await file.arrayBuffer(), type: file.type });
    await dec.tracks.ready;
    const total = dec.tracks.selectedTrack.frameCount;
    if (total > 1) {
      const step = Math.ceil(total / 150), frames = []; let time = 0;
      for (let n = 0; n < total; n++) { const { image } = await dec.decode({ frameIndex: n }); time += (image.duration || 1e5) / 1000; if (n % step === 0) frames.push(one(image)); image.close(); }
      return { frames, delayMs: Math.round(time / frames.length) };
    }
  }
  const bmp = await createImageBitmap(file);
  return { frames: [one(bmp)], delayMs: 100 };
}

async function laptopView(token) {
  setTitle('My laptop', 'Screens, lid, battery, graphics and drivers.');
  app.innerHTML = '<div class="empty">Looking at your laptop…</div>';
  let L = await api('/api/laptop?fresh=1');
  if (token !== view) return;
  app.innerHTML = `<div id="l-note"></div><p class="notice hide" id="l-said" role="status"></p><div class="bento">
    <div class="col"><section class="panel" id="l-screens"><h2>Screens</h2><div id="l-list"></div>
      <div class="sw" style="margin-top:auto"><span id="l-auto-t">60 Hz on battery, full speed plugged in<small class="muted">Laptop screen only</small></span><button class="tog" role="switch" id="l-auto" aria-labelledby="l-auto-t"></button></div></section>
    <div class="duo"><section class="panel"><h2>Battery</h2><div class="dial" id="l-bat"></div><p class="muted small" style="margin:12px 0 6px">Stop charging at</p>
      <div id="l-limit"></div><div class="row-actions" style="margin-top:10px"><button id="l-full"></button></div><p class="muted small" id="l-health" style="margin-top:auto"></p></section>
    <div class="col"><section class="panel"><h2>NVIDIA graphics</h2><div class="big" id="l-gpu"></div><p class="muted" id="l-gputext"></p><div class="row-actions" style="margin-top:auto;padding-top:14px"><button id="l-gpubtn"></button></div></section>
    <section class="panel"><h2>Keyboard and sound</h2><p class="muted small" style="margin-bottom:6px">Keyboard light</p><div id="l-keys"></div>
      <div style="margin-top:auto;padding-top:14px"><div class="sw" id="l-od-row"><span id="l-od-t">Faster screen response<small class="muted">Less blur, may leave faint trails</small></span><button class="tog" role="switch" id="l-od" aria-labelledby="l-od-t"></button></div>
      <div class="sw" id="l-bs-row"><span id="l-bs-t">Startup sound</span><button class="tog" role="switch" id="l-bs" aria-labelledby="l-bs-t"></button></div></div></section></div></div>
    <section class="panel" id="l-drivers"><h2>Drivers and BIOS</h2><div id="drv"></div></section></div>
    <div class="col"><section class="panel" id="l-lid"><h2>Lid display</h2><div id="lidbody"></div></section>
    <section class="panel"><h2>Check-up</h2><p class="lead">Settings that can hold games back. It only looks, and never changes them.</p><div id="chk"><p class="muted">Looking…</p></div></section></div></div>`;

  const said = m => { $('#l-said').textContent = m || ''; $('#l-said').classList.toggle('hide', !m); if (m) scrollTo(0, 0); };
  /** Posts a change; shows the reason if the laptop said no, then repaints from what's really set. */
  const act = async (what, body) => {
    said('');
    let r; try { r = await send('/api/laptop/' + what, body); } catch (e) { r = { ok: false, message: e.message }; }
    if (!r.ok) said(r.message || 'That didn’t work.');
    await refresh();
    return r.ok;
  };
  const tog = (id, on, off) => { const b = $(id); b.classList.toggle('on', !!on); b.setAttribute('aria-checked', String(!!on)); b.disabled = !!off; };

  // screens
  let shown = '';
  function screens() {
    const sig = JSON.stringify(L.displays) + L.inGame;
    if (sig === shown || app.querySelector('#l-list input:active')) return;
    shown = sig;
    $('#l-list').innerHTML = L.displays.map((d, n) => `<div class="screen" data-n="${n}"><div class="head"><b>${esc(d.name)}</b><span class="muted small">${d.width} × ${d.height}${d.main ? ', main screen' : ''}</span></div>
      ${d.rates.length > 6 ? `<select class="rate" aria-label="Refresh rate of ${esc(d.name)}">${d.rates.map(r => `<option ${r === d.hz ? 'selected' : ''} value="${r}">${r} Hz</option>`).join('')}</select>` : segHtml('rate' + n, d.rates.map(r => [r, r + ' Hz']), d.hz, 'Refresh rate of ' + d.name)}
      ${d.brightness == null ? `<p class="muted small" style="margin-top:8px">${d.builtIn ? 'Brightness isn’t available.' : 'Brightness: this screen doesn’t answer. Look for DDC/CI in its own menu.'}</p>` : `<label class="slide"><span>Brightness</span><input type="range" min="0" max="100" value="${d.brightness}"><output>${d.brightness}%</output></label>`}</div>`).join('')
      || '<p class="muted">No screens could be read.</p>';
    $('#l-list').querySelectorAll('.screen').forEach(el => {
      const d = L.displays[+el.dataset.n], range = $('input[type=range]', el);
      const pick = hz => { if (hz !== d.hz) changeRate(d, hz); };
      if ($('.seg', el)) $('.seg', el).onclick = e => { const b = e.target.closest('button'); if (b) pick(+b.dataset.v); };
      if ($('select', el)) $('select', el).onchange = e => pick(+e.target.value);
      if (range) { range.oninput = () => { $('output', el).textContent = range.value + '%'; }; range.onchange = () => act('brightness', { id: d.id, percent: +range.value }); }
    });
  }
  async function changeRate(d, hz) {
    shown = '';
    if (!await act('rate', { id: d.id, hz })) return;
    // It undoes itself on the laptop's side too, so a black screen always comes back.
    let left = (L.pending && L.pending.left) || 15;
    const text = () => `${d.name} goes back to ${d.hz} Hz in ${left} seconds unless you keep it.`;
    const answer = ask({ title: `Keep ${hz} Hz?`, body: text(), ok: 'Keep it', cancel: 'Undo' });
    const count = setInterval(() => { left--; $('#ask-b').textContent = text(); if (left <= 0) $('#ask').close('no'); }, 1000);
    const keep = await answer; clearInterval(count); shown = '';
    await act(keep ? 'keep' : 'undo');
    checkup().catch(() => {});
  }
  $('#l-auto').onclick = () => act('autorate', { on: !L.autoRate });

  // lid
  let lid = null, shape = null, pic = null, seen = 0;
  async function lidBuild() {
    if (!L.lid) { $('#lidbody').innerHTML = '<p class="muted">This works on the Zephyrus G14 (2020 to 2023) with the dot display on the lid. This laptop isn’t one of those.</p>'; return; }
    shape = await api('/api/laptop/lid'); lid = { ...L.lid.config };
    if (token !== view) return;
    $('#lidbody').innerHTML = `<div class="lidbox"><canvas id="lidc" role="img" aria-label="Preview of the lid"></canvas><p id="lidtext"></p></div>
      ${segHtml('lidmode', LIDMODES, lid.mode, 'What the lid shows')}<div id="lidmore"></div>
      <div class="row-actions" style="margin-top:12px"><span class="muted small">Brightness</span>${segHtml('lidlevel', [[1, 'Low'], [2, 'Medium'], [3, 'High']], lid.brightness, 'Lid brightness')}</div>
      <label class="switch-row" style="margin:0"><input type="checkbox" id="lidbat" ${lid.offOnBattery ? 'checked' : ''}> Off on battery</label>`;
    const player = lidPreview($('#lidc'), shape);
    const preview = async () => {
      const n = ++seen, note = !lid.mode ? 'Nothing picked yet, so the lid is left as it is.' : lid.mode === 'builtin' ? 'The lid plays its own animation, so there’s no preview.' : lid.mode === 'picture' && !L.lid.hasPicture ? 'Choose a picture or gif.' : '';
      const p = note || lid.mode === 'off' ? { frames: [], delay: 0, fits: true } : await send('/api/laptop/preview', lid);
      if (n !== seen || token !== view) return;
      player.set(p.frames, p.delay); $('#lidtext').textContent = note;
      const w = $('#lidlong'); if (w) w.classList.toggle('hide', p.fits);
    };
    lidBuild.preview = preview;
    const save = async () => { await preview(); await act('lid', lid); };
    function more() {
      const m = lid.mode, box = $('#lidmore');
      box.innerHTML = m === 'text' ? `<div class="lidform"><label for="lt1">Text</label><input id="lt1" maxlength="40" value="${esc(lid.text)}"><label for="lt2">Second line (optional)</label><input id="lt2" maxlength="40" value="${esc(lid.text2)}">
          <label class="switch-row" style="margin:4px 0 0"><input type="checkbox" id="lts" ${lid.scroll ? 'checked' : ''}> Scroll</label><p class="warntext small hide" id="lidlong">Too long to fit. Turn on Scroll to see all of it.</p><button class="primary" id="ltgo">Show it</button></div>`
        : m === 'picture' ? `<div class="lidform"><button id="lpick">${L.lid.hasPicture ? 'Choose another picture or gif' : 'Choose a picture or gif'}</button><input type="file" id="lfile" accept="image/*" hidden aria-label="Picture for the lid">
          <label class="slide ${pic ? '' : 'hide'}"><span>Size</span><input type="range" id="lzoom" min="40" max="250" value="100"><output>100%</output></label><p class="muted small">Bold shapes on a dark background work best.</p></div>`
        : m === 'builtin' ? `<div class="lidform">${segHtml('lanim', [[0, 'Binary scroll'], [1, 'ROG glitch']], lid.animation, 'Animation')}</div>` : '';
      if (m === 'text') {
        const read = () => { lid.text = $('#lt1').value; lid.text2 = $('#lt2').value; lid.scroll = $('#lts').checked; };
        for (const id of ['#lt1', '#lt2']) { $(id).oninput = () => { read(); preview(); }; $(id).onkeydown = e => { if (e.key === 'Enter') { read(); save(); } }; }
        $('#lts').onchange = () => { read(); save(); }; $('#ltgo').onclick = () => { read(); save(); };
      }
      if (m === 'picture') {
        const load = async () => {
          try {
            const p = await lidFrames(pic, shape, +$('#lzoom').value / 100);
            if (await act('picture', p)) await save();
          } catch { said('That picture couldn’t be opened. Try a PNG, JPG or GIF.'); }
        };
        $('#lpick').onclick = () => $('#lfile').click();
        $('#lfile').onchange = e => { pic = e.target.files[0]; if (pic) { $('#lzoom').closest('label').classList.remove('hide'); load(); } };
        $('#lzoom').oninput = e => { e.target.nextElementSibling.textContent = e.target.value + '%'; }; $('#lzoom').onchange = load;
      }
      if (m === 'builtin') $('#lanim').onclick = e => { const b = e.target.closest('button'); if (b) { lid.animation = +b.dataset.v; segSet($('#lanim'), lid.animation); save(); } };
    }
    $('#lidmode').onclick = e => { const b = e.target.closest('button'); if (!b) return; lid.mode = b.dataset.v; segSet($('#lidmode'), lid.mode); more(); save(); };
    $('#lidlevel').onclick = e => { const b = e.target.closest('button'); if (!b) return; lid.brightness = +b.dataset.v; segSet($('#lidlevel'), lid.brightness); if (lid.mode) save(); };
    $('#lidbat').onchange = e => { lid.offOnBattery = e.target.checked; if (lid.mode) save(); };
    more(); preview();
  }

  // battery, graphics, switches
  $('#l-limit').innerHTML = segHtml('lim', [[60, '60%'], [80, '80%'], [100, '100%']], L.battery.limit, 'Charge limit');
  $('#lim').onclick = e => { const b = e.target.closest('button'); if (b) act('charge', { percent: +b.dataset.v }); };
  $('#l-full').onclick = () => act('full', { on: !L.battery.fullOnce });
  $('#l-keys').innerHTML = segHtml('keys', [[0, 'Off'], [1, 'Low'], [2, 'Medium'], [3, 'High']], L.keyboard, 'Keyboard light');
  $('#keys').onclick = e => { const b = e.target.closest('button'); if (b) act('keyboard', { level: +b.dataset.v }); };
  $('#l-od').onclick = () => act('toggle', { what: 'overdrive', on: L.overdrive !== 1 });
  $('#l-bs').onclick = () => act('toggle', { what: 'bootsound', on: L.bootSound !== 1 });
  $('#l-gpubtn').onclick = async () => {
    const off = L.gpu.state === 'on';
    if (off && !await ask({ title: 'Switch NVIDIA graphics off?', body: 'The battery lasts longer and the laptop runs cooler, but games will be slow until you switch it back on.\n\nClose games and anything using the graphics chip first. The screen may flicker for a few seconds.', ok: 'Switch it off' })) return;
    L.gpu.busy = off ? 'Switching off…' : 'Switching on…'; paint();
    await act('gpu', { on: !off });
  };

  function paint() {
    const b = L.battery, lim = b.limit > 0 && !b.fullOnce ? b.limit : 100;
    $('#l-note').innerHTML = !L.available ? '<div class="notice">The ASUS driver wasn’t found, so battery, graphics and startup settings can’t be changed.</div>'
      : L.inGame ? '<div class="notice">A game is running. Refresh rate and graphics changes wait until it’s closed.</div>'
      : L.ghelper ? '<div class="notice">G-Helper is running too. It can undo what you set here, so use one or the other.</div>' : '';
    screens(); tog('#l-auto', L.autoRate);
    setDial($('#l-bat'), { label: b.unplugged ? 'On battery' : 'Plugged in', unit: '%', value: b.percent >= 0 ? b.percent : null, min: 0, max: 100, zone: 'good' }, { state: b.fullOnce ? 'Charging to 100% this once' : b.limit > 0 ? `Stops at ${lim}%` : 'No limit set here' });
    segSet($('#lim'), b.limit); $('#lim').querySelectorAll('button').forEach(x => x.disabled = !L.available);
    $('#l-full').classList.toggle('hide', !(b.limit > 0 && b.limit < 100)); $('#l-full').textContent = b.fullOnce ? `Go back to ${b.limit}%` : 'Charge to 100% once';
    const g = L.gpu, G = { on: ['On', 'Ready for games. Switching it off saves battery when you’re not playing.'], off: ['Off', 'Saving battery. Switch it on before you play.'], direct: ['Always on', 'The screen is wired straight to it, so it can’t be switched off without a restart.'], none: ['Not available', 'This laptop doesn’t offer a switch for it.'] }[g.state];
    $('#l-gpu').textContent = g.busy || G[0]; $('#l-gputext').textContent = g.busy ? 'This takes a few seconds.' : G[1];
    const gb = $('#l-gpubtn'); gb.classList.toggle('hide', !['on', 'off'].includes(g.state)); gb.textContent = g.state === 'on' ? 'Switch it off' : 'Switch it on'; gb.className = (g.state === 'off' ? 'primary' : '') + (['on', 'off'].includes(g.state) ? '' : ' hide'); gb.disabled = !!g.busy || L.inGame;
    segSet($('#keys'), L.keyboard);
    $('#l-od-row').classList.toggle('hide', L.overdrive < 0); tog('#l-od', L.overdrive === 1);
    $('#l-bs-row').classList.toggle('hide', L.bootSound < 0); tog('#l-bs', L.bootSound === 1);
    if (L.lid && L.lid.problem && lid && lid.mode) $('#lidtext').textContent = L.lid.problem;
  }
  async function refresh() { const next = await api('/api/laptop'); if (token !== view) return; L = next; paint(); }

  // drivers
  function drivers(d) {
    const r = d.result, host = $('#drv'), items = (r && r.items) || [], fresh = items.filter(i => i.state === 'new'), rest = items.filter(i => i.state !== 'new');
    const row = i => `<div class="drow"><div><b>${esc(i.title)}</b><small class="muted">${i.installed ? `You have ${esc(i.installed)}. ` : ''}${i.state === 'new' ? 'Newest' : 'Listed'}: ${esc(i.version)}${i.date ? `, ${esc(i.date.replace(/\//g, '-'))}` : ''}</small></div>
      <span class="${i.state === 'ok' ? 'oktext' : 'muted'} small">${{ ok: 'Up to date', new: '', unknown: 'Can’t tell' }[i.state]}</span>${i.url && i.state !== 'ok' ? `<a class="btn ${i.state === 'new' && i.kind !== 'bios' ? 'primary' : ''}" href="${esc(i.url)}" target="_blank" rel="noreferrer">Download</a>` : ''}</div>`;
    host.innerHTML = `<div class="row-actions"><button id="drv-go" ${d.busy ? 'disabled' : ''}>${d.busy ? 'Asking ASUS…' : r ? 'Check again' : 'Check for updates'}</button><span class="muted small">${esc(d.model || '')}${d.bios ? `, BIOS ${esc(d.bios)}` : ''}${r && !r.error ? `, checked ${when(r.checked)}` : ''}</span></div>
      ${r && r.error ? `<p class="notice">${esc(r.error)}</p>` : ''}
      ${!r ? '<p class="muted">Compares what’s installed with ASUS’s downloads for your exact model.</p>' : fresh.length ? fresh.map(row).join('') : items.length ? '<p class="oktext"><b>Nothing newer from ASUS.</b></p>' : ''}
      ${fresh.some(i => i.kind === 'bios') ? '<p class="muted small" style="margin-top:8px">BIOS: only update it if something’s wrong or ASUS recommends it. Stay plugged in and don’t switch off while it runs.</p>' : ''}
      ${rest.length ? `<details style="margin-top:10px"><summary>Everything else (${rest.length})</summary>${rest.map(row).join('')}</details>` : ''}`;
    $('#drv-go').onclick = async () => { drivers({ ...d, busy: true }); let x; try { x = await send('/api/laptop/drivers'); } catch (e) { x = { result: { ...(r || { items: [] }), error: e.message } }; } if (token === view) drivers({ ...d, busy: false, result: x.result }); };
  }
  async function checkup() {
    const list = await api('/api/laptop/checkup'); if (token !== view) return;
    const line = i => `<div class="crow ${i.state}"><i class="led ${{ look: 'warn', choice: 'act', ok: 'on' }[i.state]}"></i><div><b>${esc(i.title)}</b>${i.detail ? `<p>${esc(i.detail)}</p>` : ''}${i.link ? `<button data-l="${esc(i.link)}">${esc(i.linkText)}</button>` : ''}</div></div>`;
    const ok = list.filter(i => i.state === 'ok'), other = list.filter(i => i.state !== 'ok');
    $('#chk').innerHTML = (other.length ? other.map(line).join('') : '<p class="oktext"><b>Nothing to change.</b></p>') + (ok.length ? `<details style="margin-top:10px"><summary>Fine already (${ok.length})</summary>${ok.map(line).join('')}</details>` : '');
    $('#chk').querySelectorAll('button[data-l]').forEach(b => b.onclick = () => act('open', { page: b.dataset.l }));
  }

  paint();
  const quiet = p => p.catch(() => {});
  quiet(lidBuild()); quiet(checkup()); quiet(api('/api/laptop/drivers').then(d => { if (token === view) drivers(d); }));
  quiet(api('/api/laptop/health').then(({ health: h }) => { if (token === view && h) $('#l-health').textContent = `Holds ${Math.min(100, Math.round(h.fullMwh / h.designMwh * 100))}% of what it did when new${h.cycles > 0 ? `, after ${h.cycles} charges` : ''}.`; }));
  timer = every(async () => {
    try { setTop(await api('/api/live?window=30&lite=1')); await refresh(); } catch { lost(); return; }
    if (lid && ['clock', 'temps'].includes(lid.mode) && lidBuild.preview) quiet(lidBuild.preview());
  }, 3000);
}

// prove it
async function provePanel(host, token) {
  const [{ test: t }, prof] = await Promise.all([api('/api/prove'), api('/api/profiles')]);
  if (token !== view) return;
  const again = () => provePanel(host, token);
  if (!t) {
    const played = prof.games.map(g => g.label).filter(g => g !== 'Valorant');
    host.innerHTML = `<h2>Prove it</h2><p class="lead">Does Sonos really help? Play one game six times, three with Sonos and three without, and get a straight answer. Rounds need 8 minutes or more, plugged in.</p>
      <div class="row-actions"><label class="sr" for="pv-g">Game to test</label><select id="pv-g"><option value="">Pick a game</option>${played.map(g => `<option value="${esc(g)}">${esc(nice(g))}</option>`).join('')}</select><button class="primary" id="pv-go">Start the test</button><span class="muted" id="pv-said" role="status"></span></div>`;
    $('#pv-go', host).onclick = async () => { const r = await send('/api/prove/start', { game: $('#pv-g', host).value }); if (r.ok) again(); else $('#pv-said', host).textContent = r.message; };
    return;
  }
  const done = t.verdict !== 'running', n = v => v > 0 ? Math.round(v) : '–';
  host.innerHTML = `<h2>Prove it: ${esc(nice(t.game))}</h2><div class="pips">${t.order.map((on, i) => { const r = t.rounds[i]; return `<div class="pip ${r ? 'done' : i === t.rounds.length ? 'next' : ''}"><b>${r ? Math.round(r.low) : i + 1}</b><span>${r || i === t.rounds.length ? (on ? 'With' : 'Without') : 'Later'}</span></div>`; }).join('')}</div>
    <p class="big ${t.verdict === 'better' ? 'oktext' : t.verdict === 'worse' ? 'warntext' : ''}">${esc(t.headline)}</p>
    <p class="muted">${done ? esc(t.detail) : `Next time you play, it’s ${t.nextOn ? 'with' : 'without'} Sonos. Just play as normal, ideally the same map or mode each time.`}</p>
    ${t.note ? `<p class="notice" style="margin-top:10px">${esc(t.note)}</p>` : ''}
    ${done ? `<div class="rrow"><span>1% low</span><b>${n(t.onLow)}</b><span>${n(t.offLow)} without</span></div><div class="rrow"><span>Average fps</span><b>${n(t.onAvg)}</b><span>${n(t.offAvg)} without</span></div>` : ''}
    <div class="row-actions" style="margin-top:14px"><button id="pv-stop">${done ? 'Test another game' : 'Stop the test'}</button>${t.rounds.length ? '<span class="muted small">Numbers in the circles are each round’s 1% low.</span>' : ''}</div>`;
  $('#pv-stop', host).onclick = async () => { if (!done && !await ask({ title: 'Stop the test?', body: 'The rounds played so far are thrown away.', ok: 'Stop it' })) return; await send('/api/prove/stop'); again(); };
}

// settings
const prefs = {
  get: k => { try { return localStorage.getItem('pilot-' + k); } catch { return null; } },
  set: (k, v) => { try { localStorage.setItem('pilot-' + k, v); } catch { /* the choice just won't be remembered */ } },
};
function applyLook() {
  const t = prefs.get('theme') || 'auto', light = t === 'light' || (t === 'auto' && matchMedia('(prefers-color-scheme: light)').matches);
  const c = document.documentElement.classList;
  c.toggle('light', light); c.toggle('hc', prefs.get('contrast') === 'on'); c.toggle('kbd', prefs.get('keyboard') === 'on');
  let m = $('meta[name=theme-color]'); if (!m) { m = document.createElement('meta'); m.name = 'theme-color'; document.head.appendChild(m); }
  m.content = col('--desk');
  redrawCharts();
}
async function settingsView(token) {
  setTitle('Settings', 'Looks, battery, updates and help.');
  app.innerHTML = `<div class="narrow">
    <div class="panel"><h2>Appearance</h2><div class="seg" id="set-theme"><button data-t="dark">Dark</button><button data-t="light">Light</button><button data-t="auto">Match Windows</button></div></div>
    <div class="grid2"><div class="panel" id="updp"></div><div class="panel" id="batp"></div><div class="panel" id="vgp"></div><div class="panel" id="dgp"></div></div>
    <details class="panel" id="a11y"><summary>Accessibility</summary><div style="margin-top:14px">
      <label class="switch-row"><input type="checkbox" id="set-hc"> High contrast</label>
      <p class="muted small" style="margin:0 0 14px 52px">Black or white backgrounds, stronger text and outlines around everything.</p>
      <label class="switch-row"><input type="checkbox" id="set-kbd"> Keyboard help</label>
      <p class="muted small" style="margin:0 0 0 52px">A thicker outline on the selected control, sessions you can open with Enter, and Alt+1 to Alt+8 to jump between pages.</p></div></details>
    <div class="panel"><h2>Close G14 Pilot</h2><p class="lead">Stops watching and tuning until you start it again. The laptop’s own fans and limits go back.</p><button class="danger" id="quit">Quit G14 Pilot</button></div></div>`;
  const paint = () => $('#set-theme').querySelectorAll('button').forEach(b => { const on = b.dataset.t === (prefs.get('theme') || 'auto'); b.classList.toggle('on', on); b.setAttribute('aria-pressed', String(on)); });
  paint();
  $('#set-theme').onclick = e => { const b = e.target.closest('button'); if (b) { prefs.set('theme', b.dataset.t); applyLook(); paint(); } };
  for (const [id, key] of [['#set-hc', 'contrast'], ['#set-kbd', 'keyboard']]) {
    $(id).checked = prefs.get(key) === 'on';
    $(id).onchange = e => { prefs.set(key, e.target.checked ? 'on' : 'off'); applyLook(); };
  }
  $('#a11y').open = prefs.get('contrast') === 'on' || prefs.get('keyboard') === 'on';
  $('#quit').onclick = quit;
  vanguardPanel($('#vgp')); diagnosticsPanel($('#dgp'));
  async function tick() {
    if (token !== view) return;
    let d; try { d = await api('/api/live?window=30&lite=1'); } catch { lost(); return; }
    if (token !== view) return;
    setTop(d); batteryPanel($('#batp'), d.battery); updatePanel($('#updp'), d.update);
    if (!$('#theme').onfocus) paint();
  }
  await tick();
  timer = every(tick, 3000);
}
async function quit() {
  if (!await ask({ title: 'Quit G14 Pilot?', body: 'The laptop’s own fan curve and power limits go back.', ok: 'Quit' })) return;
  try { await api('/api/quit', { method: 'POST' }); } catch { /* it closed before answering */ }
  clearInterval(timer); view++;
  document.body.innerHTML = '<main style="padding:40px"><h1>G14 Pilot has stopped</h1><p>You can close this window.</p></main>';
}

// top bar and sidebar
const ICON = p => `<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linejoin="round" aria-hidden="true">${p}</svg>`;
const PAGES = [
  ['#/', 'Home', ICON('<path d="M4 18a9 9 0 1 1 16 0"/><path d="M12 15l4-5"/>'), homeView],
  ['#/sessions', 'Report cards', ICON('<path d="M5 20V12M12 20V5M19 20V9"/>'), sessionsView],
  ['#/fans', 'Fans', ICON('<circle cx="12" cy="12" r="2"/><path d="M12 10c-3-6 5-8 5-4 0 2-3 3-5 4zM14 12c6-3 8 5 4 5-2 0-3-3-4-5zM12 14c3 6-5 8-5 4 0-2 3-3 5-4zM10 12c-6 3-8-5-4-5 2 0 3 3 4 5z"/>'), fansView],
  ['#/laptop', 'My laptop', ICON('<rect x="5" y="5" width="14" height="10" rx="1.5"/><path d="M2 19h20"/>'), laptopView],
  ['#/profiles', 'Game profiles', ICON('<path d="M4 6h10M18 6h2M4 12h3M11 12h9M4 18h8M16 18h4"/><circle cx="16" cy="6" r="2"/><circle cx="9" cy="12" r="2"/><circle cx="14" cy="18" r="2"/>'), profilesView],
  ['#/sonos', 'Sonos', ICON('<path d="M3 12h3l3-7 5 14 3-7h4"/>'), sonosView],
  ['#/detail', 'Live details', ICON('<path d="M4 4v16h16"/><path d="M8 14l4-4 3 3 5-6"/>'), liveView],
  ['#/settings', 'Settings', ICON('<circle cx="12" cy="12" r="3"/><path d="M12 3v3M12 18v3M3 12h3M18 12h3M5.6 5.6l2.2 2.2M16.2 16.2l2.2 2.2M18.4 5.6l-2.2 2.2M7.8 16.2l-2.2 2.2"/>'), settingsView],
];
const SIMPLE = 4;    // pages above the "More" label
$('#nav').innerHTML = PAGES.map(([h, name, icon], i) => (i === SIMPLE ? '<div class="group">More</div>' : '') + `<a href="${h}" title="${name}">${icon}<span>${name}</span></a>`).join('');

const setTitle = (title, sub = '', warn = false) => { $('#title').textContent = title; $('#sub').textContent = sub; $('#sub').title = sub; $('#sub').className = 'sub' + (warn ? ' warn' : ''); };
let stocked = false;
/** Everything around the page that follows the live state. */
function setTop(d, title, sub, warn) {
  if (title) setTitle(title, sub, warn);
  const st = d.sonosState || 'waiting';
  $('#state i').className = 'led ' + (d.stock ? '' : { watching: 'on', acting: 'act', warn: 'warn' }[st] || '');
  $('#state span').textContent = d.stock ? 'Sonos off' : 'Sonos ' + SONOS_TEXT[st];
  stocked = !!d.stock;
  $('#stock').textContent = stocked ? 'Turn Sonos on' : 'Back to stock'; $('#stock').classList.toggle('primary', stocked);
  const u = d.update, on = u && ['available', 'downloading', 'installing'].includes(u.state) && !d.running && !d.stock;
  $('#upd').classList.toggle('hide', !on);
  if (on) { $('#upd').textContent = u.state === 'available' ? 'Update to v' + u.latest : u.state === 'downloading' ? `Downloading ${u.percent}%` : 'Installing…'; $('#upd').disabled = u.state !== 'available'; }
}
const lost = () => { setTitle('Lost connection', 'G14 Pilot may have been stopped. Start it from the Start menu.', true); };

$('#upd').onclick = installUpdate;
$('#theme').onclick = () => { prefs.set('theme', document.documentElement.classList.contains('light') ? 'dark' : 'light'); applyLook(); };
$('#stock').onclick = async () => {
  try {
    if (stocked) { const r = await send('/api/stock/undo'); if (!r.ok || /self-test/.test(r.message)) await tell('Sonos is back on', r.message); }
    else {
      if (!await ask({ title: 'Put everything back to stock?', body: 'Fans, power, clocks and background apps go back to normal. Sonos stays off until you turn it on again.', ok: 'Back to stock' })) return;
      const r = await send('/api/stock'); if (!r.ok) await tell('Check this', r.message);
    }
    setTop(await api('/api/live?window=30&lite=1'));
    if (onShow) onShow();
  } catch (e) { tell('That didn’t work', e.message); }
};

function route() {
  clearInterval(timer); clearInterval(home.typing); onShow = null;
  const token = ++view, h = location.hash || '#/';
  document.body.classList.remove('at-home');
  charts.clear();
  const page = h.startsWith('#/session/') ? PAGES[1] : PAGES.slice(1).find(p => h.startsWith(p[0])) || PAGES[0];
  $('#nav').querySelectorAll('a').forEach(a => a.getAttribute('href') === page[0] ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current'));
  scrollTo(0, 0);
  const shown = h.startsWith('#/session/') ? sessionView(token, decodeURIComponent(h.slice(10))) : page[3](token);
  shown.catch(e => { if (token === view) { setTitle(page[1]); app.innerHTML = `<div class="panel empty">This page couldn’t load. ${esc(e.message)}<br><br><button id="again">Try again</button></div>`; $('#again').onclick = route; } });
}
addEventListener('hashchange', route);
addEventListener('keydown', e => {
  if (!e.altKey || prefs.get('keyboard') !== 'on') return;
  const p = PAGES[+e.key - 1]; if (p) { e.preventDefault(); location.hash = p[0]; }
});
matchMedia('(prefers-color-scheme: light)').addEventListener('change', applyLook);
applyLook();
route();
// Pages that don't read the live state themselves still need the top bar kept fresh.
setInterval(async () => {
  if (document.hidden || !/^#\/(fans|session|profiles)/.test(location.hash)) return;
  try { setTop(await api('/api/live?window=30&lite=1')); } catch { /* the next try will do */ }
}, 4000);
