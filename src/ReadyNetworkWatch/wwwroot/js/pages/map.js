// World map page: live (or historical) endpoints as dots with hover details, zoom/cluster, arcs from home.
import { live, api, getMeta, action, logError } from '../api.js';
import { WorldMap } from '../worldmap.js';
import { MirrorChart } from '../charts.js';
import { h, esc, icon, fmtBytes, fmtRate, fmtNum, fmtAgo, placeLabel, regDomain, tip, hideTip, toast, debounce, cssVar, appIcon } from '../util.js';
import { hostTooltip, histTooltip, clusterTooltip, hostDetail, openHost, appName } from '../details.js';

const WINDOWS = [
  ['live', 'Live', 60_000], ['15m', '15 min', 900_000], ['1h', '1 hour', 3_600_000], ['session', 'Session', 0],
  ['today', 'Today', -1], ['7d', '7 days', -7], ['30d', '30 days', -30],
];

let state = null;

export async function mount(el, { params, setTitle }) {
  setTitle('World map', 'Every remote server your PC talks to, placed where it is');
  const saved = JSON.parse(localStorage.getItem('ta-map') || '{}');
  state = {
    win: saved.win || 'session', colorBy: saved.colorBy || 'activity', arcs: saved.arcs ?? true, particles: saved.particles ?? true,
    labels: saved.labels ?? true, tab: 'now', search: '', hist: null, histAt: 0, hoverIp: null, focusIp: params.get('ip'),
    unsub: null, timer: null, el,
  };
  const save = () => localStorage.setItem('ta-map', JSON.stringify({ win: state.win, colorBy: state.colorBy, arcs: state.arcs, particles: state.particles, labels: state.labels }));

  el.innerHTML = `
    <div class="map-page">
      <div class="wm" id="wm"></div>
      <div class="float panel map-tools no-print">
        <div class="seg-ctl" id="win">${WINDOWS.map(([k, l]) => `<button data-k="${k}">${l}</button>`).join('')}</div>
        <select class="input" id="colorby" title="Dot colors">
          <option value="activity">Color: activity</option>
          <option value="direction">Color: upload vs download</option>
          <option value="app">Color: top 3 apps</option>
        </select>
        <label class="chk filters" title="Lines from your location"><span class="switch"><input type="checkbox" id="t-arcs"><span></span></span>Arcs</label>
        <label class="chk filters" title="Moving dots show data flowing: blue in, orange out"><span class="switch"><input type="checkbox" id="t-flow"><span></span></span>Flow</label>
        <label class="chk filters"><span class="switch"><input type="checkbox" id="t-labels"><span></span></span>Labels</label>
        <div class="search">${icon('search', 14)}<input class="input" id="q" placeholder="Find host, app, country…" autocomplete="off"></div>
      </div>
      <div class="float panel map-legend" id="legend"></div>
      <div class="float map-zoom no-print">
        <button class="btn icon" id="z-in" title="Zoom in (+)">${icon('plus')}</button>
        <button class="btn icon" id="z-out" title="Zoom out (−)">${icon('minus')}</button>
        <button class="btn icon" id="z-fit" title="Whole world (0)">${icon('fit')}</button>
        <button class="btn icon" id="z-home" title="Zoom to your location">${icon('home')}</button>
      </div>
      <div class="float panel map-side" id="side">
        <div class="side-h"><h3 id="side-title">Active now</h3><span class="grow" style="flex:1"></span>
          <button class="btn icon ghost sm" id="side-toggle" title="Collapse">${icon('minus', 14)}</button></div>
        <div class="tabs" id="tabs">
          <button data-t="now">Active</button><button data-t="data">Most data</button><button data-t="countries">Countries</button><button data-t="lan">Local network</button>
        </div>
        <div class="side-body" id="side-body"></div>
      </div>
      <div class="float panel map-time" id="timestrip">
        <div class="lbl">Last 5 minutes<br><span style="color:var(--down)">↓</span> <b id="ts-d">—</b><br><span style="color:var(--up)">↑</span> <b id="ts-u">—</b></div>
        <div class="mchart" id="ts-chart"></div>
      </div>
    </div>`;

  const meta = await getMeta();
  state.meta = meta;
  const map = new WorldMap(el.querySelector('#wm'), {
    colorBy: state.colorBy, arcs: state.arcs, particles: state.particles, labels: state.labels,
    onHover: onHover, onSelect: onSelect, onContext: onContext,
    // keep the world clear of the side panel and the time strip
    pad: () => {
      const side = el.querySelector('#side'), ts = el.querySelector('#timestrip');
      const r = side && !side.classList.contains('collapsed') ? side.offsetWidth + 24 : 0;
      return { r, b: ts ? ts.offsetHeight + 16 : 0 };
    },
  });
  state.map = map;
  map.setHome(meta.home);

  // controls
  const winEl = el.querySelector('#win');
  const markWin = () => winEl.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === state.win));
  markWin();
  winEl.onclick = e => {
    const k = e.target.closest('button')?.dataset.k; if (!k) return;
    state.win = k; state.hist = null; save(); markWin(); refresh(true);
  };
  const cb = el.querySelector('#colorby');
  cb.value = state.colorBy;
  cb.onchange = () => { state.colorBy = cb.value; map.opts.colorBy = cb.value; save(); refresh(); };
  for (const [id, prop] of [['#t-arcs', 'arcs'], ['#t-flow', 'particles'], ['#t-labels', 'labels']]) {
    const inp = el.querySelector(id);
    inp.checked = state[prop];
    inp.onchange = () => { state[prop] = inp.checked; map.opts[prop] = inp.checked; save(); };
  }
  const q = el.querySelector('#q');
  q.oninput = debounce(() => { state.search = q.value.trim().toLowerCase(); refresh(); }, 150);
  q.onkeydown = e => {
    if (e.key === 'Enter' && state.points?.length) {
      const p = state.points[0];
      map.flyTo(p.lon, p.lat, 8);
      map.highlight(p.id);
    }
    if (e.key === 'Escape') { q.value = ''; state.search = ''; refresh(); }
  };
  el.querySelector('#z-in').onclick = () => map.zoomAt(map.w / 2, map.h / 2, 1.8, true);
  el.querySelector('#z-out').onclick = () => map.zoomAt(map.w / 2, map.h / 2, 1 / 1.8, true);
  el.querySelector('#z-fit').onclick = () => map.fit();
  el.querySelector('#z-home').onclick = () => map.home && map.flyTo(map.home.lon, map.home.lat, 4);
  const tabs = el.querySelector('#tabs');
  const markTab = () => tabs.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.t === state.tab));
  markTab();
  tabs.onclick = e => { const t = e.target.closest('button')?.dataset.t; if (t) { state.tab = t; markTab(); renderSide(); } };
  el.querySelector('#side-toggle').onclick = () => { el.querySelector('#side').classList.toggle('collapsed'); map.fit(true); };

  state.chart = new MirrorChart(el.querySelector('#ts-chart'), { height: 56, compact: true, rate: true });
  state.unsub = live.subscribe(() => refresh());
  state.timer = setInterval(() => { if (isHistorical()) refresh(); }, 60_000);
  state.onTheme = () => { map.readColors(); refresh(); };
  window.addEventListener('ta-theme', state.onTheme);
  refresh(true);
}

export function update(arg, params) {
  if (!state) return;
  const ip = params.get('ip');
  if (ip) { state.focusIp = ip; refresh(); }
}

export function unmount() {
  if (!state) return;
  state.unsub?.();
  clearInterval(state.timer);
  window.removeEventListener('ta-theme', state.onTheme);
  state.map?.destroy();
  state.chart?.destroy();
  hideTip();
  state = null;
}

const isHistorical = () => ['today', '7d', '30d'].includes(state.win);
const limited = () => live.meta.mode === 'polling';

async function loadHist(force) {
  if (!force && state.hist && Date.now() - state.histAt < 55_000) return state.hist;
  const now = Date.now();
  let from;
  if (state.win === 'today') { const d = new Date(); d.setHours(0, 0, 0, 0); from = d.getTime(); }
  else from = now + (+WINDOWS.find(w => w[0] === state.win)[2]) * 86_400_000;
  const rep = await api(`/api/report?from=${from}&to=${now}`);
  state.hist = rep.hosts;
  state.histAt = Date.now();
  return state.hist;
}

function matches(hst) {
  const s = state.search;
  if (!s) return true;
  return [hst.host, hst.ip, hst.org, hst.country, hst.city, hst.cc, hst.svc, hst.cat, ...(hst.apps || []).map(appName), ...(hst.apps || [])]
    .some(v => v && String(v).toLowerCase().includes(s));
}

let refreshing = false;
async function refresh(force = false) {
  if (!state || refreshing) return;
  refreshing = true;
  try {
    const now = live.now || Date.now();
    let hosts;
    if (isHistorical()) hosts = (await loadHist(force)).filter(x => x.lat != null && x.kind === 'public');
    else {
      const w = WINDOWS.find(x => x[0] === state.win)[2];
      hosts = live.geoHosts(w);
    }
    if (!state) return;
    hosts = hosts.filter(matches);

    // colours for "top apps" mode: fixed slots by session/period volume (identity never follows rank changes within a view)
    const appTotals = new Map();
    for (const x of hosts) for (const a of x.apps || []) appTotals.set(a, (appTotals.get(a) || 0) + (x.s + x.r) / Math.max(1, x.apps.length));
    const topApps = [...appTotals.entries()].sort((a, b) => b[1] - a[1]).slice(0, 3).map(e => e[0]);
    const slot = [cssVar('--series-1'), cssVar('--series-2'), cssVar('--series-3')];
    state.topApps = topApps;

    const pts = hosts.map(x => {
      const rate = (x.ru || 0) + (x.rd || 0);
      const age = now - (x.l || 0);
      const active = isHistorical() ? 0.4 : rate > 0 ? 1 : limited() && x.ac > 0 ? 0.8 : age < 15_000 ? 0.7 : age < 120_000 ? 0.3 : 0;
      const weight = limited() && !(x.s + x.r) ? (x.c || 1) * 40_000 + (x.ac || 0) * 80_000 : (x.s || 0) + (x.r || 0);
      const dom = (x.apps || [])[0];
      return {
        id: x.ip, lat: +x.lat, lon: +x.lon, weight, rate, up: x.ru || 0, down: x.rd || 0, active,
        color: state.colorBy === 'app' ? (topApps.includes(dom) ? slot[topApps.indexOf(dom)] : cssVar('--neutral')) : null,
        label: regDomain(x.host) || (x.org ? x.org.split(/[ ,]/)[0] : null), data: x,
      };
    });
    state.points = pts.sort((a, b) => b.weight - a.weight);
    state.map.opts.allArcs = isHistorical() || state.win !== 'live';
    state.map.setPoints(pts, isHistorical() ? null : new Set([...live.fresh]));
    if (state.focusIp) {
      const p = pts.find(pp => pp.id === state.focusIp);
      if (p) { state.map.flyTo(p.lon, p.lat, 10); state.map.highlight(p.id); openHost(p.id, { fallback: p.data }); state.focusIp = null; }
    }
    renderLegend();
    renderSide();
    renderEmpty(pts.length);
    // time strip
    const ser = live.series.slice(-300);
    state.chart.set({ t: ser.map(p => p[0]), down: ser.map(p => p[2]), up: ser.map(p => p[1]) });
    state.el.querySelector('#ts-d').textContent = fmtRate(live.rate.down);
    state.el.querySelector('#ts-u').textContent = fmtRate(live.rate.up);
    if (state.hoverIp && state.lastHoverEvt) onHover(state.map.hoverItem, state.lastHoverEvt, true);
  } catch (e) { logError(e); }
  finally { refreshing = false; }
}

function renderLegend() {
  const lg = state.el.querySelector('#legend');
  const c = n => cssVar(n);
  let rows = '';
  if (state.colorBy === 'activity') {
    rows = `<div class="row"><i style="width:9px;height:9px;background:${c('--down')}"></i>Sending / receiving now</div>
      <div class="row"><i style="width:9px;height:9px;background:${c('--idle')}"></i>Idle</div>`;
  } else if (state.colorBy === 'direction') {
    rows = `<div class="row"><i style="width:9px;height:9px;background:${c('--down')}"></i>Mostly download</div>
      <div class="row"><i style="width:9px;height:9px;background:${c('--neutral')}"></i>Balanced</div>
      <div class="row"><i style="width:9px;height:9px;background:${c('--up')}"></i>Mostly upload</div>`;
  } else {
    rows = (state.topApps || []).map((a, i) => `<div class="row"><i style="width:9px;height:9px;background:${c('--series-' + (i + 1))}"></i>${esc(appName(a))}</div>`).join('')
      + `<div class="row"><i style="width:9px;height:9px;background:${c('--neutral')}"></i>Other apps</div>`;
  }
  rows += `<div class="row"><i style="width:5px;height:5px;background:${c('--text-2')};margin:0 2px"></i><i style="width:11px;height:11px;background:${c('--text-2')}"></i>Dot size = data volume${limited() ? ' (connections in limited mode)' : ''}</div>`;
  if (state.particles && !isHistorical()) rows += `<div class="row"><i style="width:5px;height:5px;background:${c('--down')}"></i>in <i style="width:5px;height:5px;background:${c('--up')};margin-left:6px"></i>out — moving dots show live flow</div>`;
  rows += `<div class="row dim">${state.points?.length || 0} endpoints · scroll to zoom · drag to pan</div>`;
  lg.innerHTML = rows;
}

function renderEmpty(n) {
  let box = state.el.querySelector('.map-empty');
  const meta = state.meta;
  let html = '';
  if (!live.meta.demo && meta?.geo && !meta.geo.city) {
    html = `<h3>Connections can't be placed yet</h3><p>Ready Network Watch uses a free offline database (DB-IP Lite) to look up where each IP address is. Nothing is sent to an online service.</p>
      <button class="btn primary" id="go-geo">${icon('download', 14)} Install the geolocation database</button>`;
  } else if (n === 0 && !state.search) {
    html = isHistorical() ? `<h3>No history for this period</h3><p>Traffic is recorded while Ready Network Watch runs.</p>`
      : `<h3>Waiting for internet traffic…</h3><p>Endpoints appear here as soon as apps connect. Try “Session” or a longer time range.</p>`;
  }
  if (!html) { box?.remove(); return; }
  if (!box) { box = h('div', { class: 'float panel map-empty' }); state.el.querySelector('.map-page').append(box); }
  if (box.dataset.html !== html) {
    box.innerHTML = html; box.dataset.html = html;
    box.querySelector('#go-geo')?.addEventListener('click', () => { location.hash = '#/settings?focus=geo'; });
  }
}

function renderSide() {
  const body = state.el.querySelector('#side-body');
  const title = state.el.querySelector('#side-title');
  const now = live.now || Date.now();
  const dotColor = p => p.color || (p.active > 0.66 ? cssVar('--down') : p.active > 0.2 ? cssVar('--down') + 'a0' : cssVar('--idle'));
  let html = '';
  if (state.tab === 'now' || state.tab === 'data') {
    let list = [...(state.points || [])];
    if (state.tab === 'now') {
      title.textContent = isHistorical() ? 'Endpoints' : 'Active now';
      list.sort((a, b) => (b.rate - a.rate) || (b.active - a.active) || ((b.data.l || 0) - (a.data.l || 0)));
    } else { title.textContent = 'Most data'; list.sort((a, b) => b.weight - a.weight); }
    list = list.slice(0, 60);
    html = list.map(p => {
      const x = p.data;
      const val = !isHistorical() && p.rate > 0 ? `${fmtRate(p.rate)}<small>${fmtBytes(x.s + x.r)} total</small>`
        : limited() && !(x.s + x.r) ? `${fmtNum(x.ac || 0)} open<small>${fmtAgo(x.l, now)}</small>` : `${fmtBytes(x.s + x.r)}<small>${isHistorical() ? fmtNum(x.c) + ' conn' : fmtAgo(x.l, now)}</small>`;
      return `<div class="ep" data-ip="${esc(x.ip)}"><span class="dotc" style="background:${dotColor(p)}"></span>
        <span class="nm" title="${esc(x.host || x.ip)}">${esc(x.host || x.ip)}</span><span class="val">${val}</span>
        <span class="meta">${x.cc ? `<span class="cc">${esc(x.cc)}</span> ` : ''}${esc(x.city || x.country || '')} · ${esc((x.apps || []).map(appName).slice(0, 2).join(', '))}</span></div>`;
    }).join('') || `<div class="empty">${state.search ? 'No matches' : 'Nothing yet'}</div>`;
  } else if (state.tab === 'countries') {
    title.textContent = 'Countries';
    const m = new Map();
    for (const p of state.points || []) {
      const k = p.data.cc || '??';
      const e = m.get(k) || { cc: k, name: p.data.country || 'Unknown', v: 0, n: 0, rate: 0, lat: 0, lon: 0 };
      e.v += (p.data.s || 0) + (p.data.r || 0); e.n++; e.rate += p.rate; e.lat += p.lat; e.lon += p.lon;
      m.set(k, e);
    }
    html = [...m.values()].sort((a, b) => b.v - a.v || b.n - a.n).map(e =>
      `<div class="ep" data-cc="${esc(e.cc)}" data-lat="${e.lat / e.n}" data-lon="${e.lon / e.n}"><span class="cc" style="grid-row:span 2">${esc(e.cc)}</span>
        <span class="nm">${esc(e.name)}</span><span class="val">${limited() && !e.v ? '' : fmtBytes(e.v)}<small>${e.n} endpoint${e.n > 1 ? 's' : ''}</small></span>
        <span class="meta">${e.rate > 0 ? 'Active now · ' + fmtRate(e.rate) : ''}</span></div>`).join('') || '<div class="empty">Nothing yet</div>';
  } else {
    title.textContent = 'Local network';
    const lan = [...live.hosts.values()].filter(x => x.kind === 'lan' || x.kind === 'multicast').filter(matches)
      .sort((a, b) => (b.s + b.r) - (a.s + a.r) || b.l - a.l);
    html = lan.map(x => `<div class="ep" data-ip="${esc(x.ip)}"><span class="dotc" style="background:${cssVar('--series-3')}"></span>
      <span class="nm">${esc(x.host || x.ip)}</span><span class="val">${limited() && !(x.s + x.r) ? `${fmtNum(x.ac)} open` : fmtBytes(x.s + x.r)}<small>${fmtAgo(x.l, now)}</small></span>
      <span class="meta mono">${esc(x.ip)} · ${esc((x.apps || []).map(appName).slice(0, 2).join(', '))}</span></div>`).join('')
      || '<div class="empty">No local-network devices contacted in this session. Devices like routers, printers and NAS boxes appear here (they have no map location).</div>';
  }
  body.innerHTML = html;
  body.querySelectorAll('.ep[data-ip]').forEach(row => {
    const ip = row.dataset.ip;
    row.onmouseenter = () => state.map.highlight(ip);
    row.onmouseleave = () => state.map.highlight(null);
    row.onclick = () => {
      const p = state.points.find(pp => pp.id === ip);
      if (p) state.map.flyTo(p.lon, p.lat, Math.max(state.map.zoom, 6));
      openHost(ip, { fallback: p?.data || live.hosts.get(ip) });
    };
  });
  body.querySelectorAll('.ep[data-cc]').forEach(row => {
    row.onclick = () => state.map.flyTo(+row.dataset.lon, +row.dataset.lat, 4);
  });
}

// ---------------------------------------------------------------- map interaction

const fetchDetail = debounce(async (ip) => {
  if (!state || state.hoverIp !== ip || isHistorical()) return;
  const d = await hostDetail(ip);
  if (state && state.hoverIp === ip && state.lastHoverEvt) {
    state.hoverDetail = d;
    const hst = live.hosts.get(ip);
    if (hst) tip(hostTooltip(hst, d), state.lastHoverEvt.clientX, state.lastHoverEvt.clientY);
  }
}, 220);

function onHover(it, e, fromRefresh = false) {
  if (!state) return;
  if (!it) { state.hoverIp = null; hideTip(); return; }
  state.lastHoverEvt = { clientX: e.clientX, clientY: e.clientY };
  if (it.kind === 'point') {
    const x = it.p.data;
    if (isHistorical()) { tip(histTooltip(x), e.clientX, e.clientY); return; }
    const fresh = live.hosts.get(x.ip) || x;
    const changed = state.hoverIp !== x.ip;
    state.hoverIp = x.ip;
    if (changed) state.hoverDetail = null;
    tip(hostTooltip(fresh, state.hoverDetail), e.clientX, e.clientY);
    if (changed || fromRefresh) fetchDetail(x.ip);
  } else if (it.kind === 'cluster') {
    state.hoverIp = null;
    tip(clusterTooltip(it.members, isHistorical()), e.clientX, e.clientY);
  } else if (it.kind === 'home') {
    state.hoverIp = null;
    tip(`<div class="tt-title">Your location</div><div class="tt-sub">${esc(it.home.label || '')}${state.meta?.home?.guessed ? ' (estimated from your time zone)' : ''}</div><div class="tt-foot">Right-click anywhere on the map to change it.</div>`, e.clientX, e.clientY);
  } else hideTip();
}

function onSelect(it) {
  if (!it || it.kind !== 'point') return;
  hideTip();
  openHost(it.p.data.ip, { fallback: it.p.data });
}

function onContext({ lon, lat, clientX, clientY }) {
  document.querySelector('.ctx-menu')?.remove();
  const menu = h('div', { class: 'panel ctx-menu', style: { left: clientX + 'px', top: clientY + 'px' } });
  menu.innerHTML = `<button data-a="home">${icon('home', 14)} Set my location here</button><button data-a="zoom">${icon('plus', 14)} Zoom in here</button>
    <div class="dim" style="font-size:11px;padding:4px 10px">${lat.toFixed(2)}, ${lon.toFixed(2)}</div>`;
  document.body.append(menu);
  const close = () => { menu.remove(); document.removeEventListener('pointerdown', outside, true); };
  const outside = ev => { if (!menu.contains(ev.target)) close(); };
  setTimeout(() => document.addEventListener('pointerdown', outside, true));
  menu.querySelector('[data-a=home]').onclick = async () => {
    await action('setHome', { lat, lon, label: 'Set on map' });
    const meta = await getMeta(true);
    state?.map.setHome(meta.home);
    if (state) state.meta = meta;
    toast('Your location was updated', 'ok');
    close();
  };
  menu.querySelector('[data-a=zoom]').onclick = () => {
    const r = state.map.over.getBoundingClientRect();
    state.map.zoomAt(clientX - r.left, clientY - r.top, 2.5, true);
    close();
  };
}
