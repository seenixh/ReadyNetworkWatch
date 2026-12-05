// Desktop widget: a compact world map of active servers, live speeds under it, this month's data use, and up to
// three top-5 lists (busiest open connections, most data sent, most data received). Each section can be turned off
// (right-click menu or Settings); the window is resized by dragging an edge. Right-clicking a server offers to
// exclude it. The gauge button beside the pin swaps the map for speed tests (and becomes a globe) until it is pressed again.
// The PC button shows another monitored PC in the widget instead of this one (remembered until changed back).
import { live, getMeta, hostMessage, inHost, pc, isRemote, selectPc, loadDevices, localSettings, onPcChange } from './api.js';
import { $, esc, icon, appIcon, fmtRate, fmtBytes, fmtDec, fmtBits, fmtNum, fmtAgo, fmtTime, placeLabel, prefs, tip, hideTip, regDomain, netIcon } from './util.js';
import { WorldMap } from './worldmap.js';
import { appName } from './details.js';
import { speed, consentDialog, latest, progressHtml, resultFigures, adapterLabel } from './speedtest.js';

const params = new URLSearchParams(location.search);
let show = { map: true, speed: true, conns: true, sent: false, recv: false, usage: true };
let speedMode = localStorage.getItem('rnw-widget-speedtest') === '1';
let unsubSpeed = null;
let pinned = true;
let map = null;
let meta = null;

$('#open').innerHTML = icon('external', 14);
$('#menu').innerHTML = icon('sliders', 14);
$('#pcbtn').innerHTML = icon('pc', 14);

/** Opens the dashboard on a page of the PC the widget shows (or the PC given: '' = this one). */
function open(route = '#/map', id = pc.id) {
  sendTip(null);
  const target = id || pc.selfId;
  if (target) route += `${route.includes('?') ? '&' : '?'}pc=${encodeURIComponent(target)}`;
  if (inHost) hostMessage({ cmd: 'open', route });
  else window.open('index.html' + route, '_blank');
}
/** The native menu needs to know which PC the widget shows (exclusions and "open" go to that PC). */
const menuMsg = target => ({ cmd: 'menu', target, pc: pc.id || pc.selfId || null, remote: isRemote() });

// ---------------------------------------------------------------- window behaviour (drag, resize, pin, menu, open)

$('#hdr').addEventListener('mousedown', e => {
  if (e.button !== 0 || e.target.closest('button')) return;
  if (e.detail >= 2) return;               // let dblclick through
  if (inHost) { e.preventDefault(); hostMessage({ cmd: 'drag' }); }
});
$('#hdr').addEventListener('dblclick', e => { if (!e.target.closest('button')) open(); });
for (const z of document.querySelectorAll('.rz')) {
  z.addEventListener('mousedown', e => {
    if (e.button !== 0 || !inHost) return;
    e.preventDefault(); e.stopPropagation();
    hostMessage({ cmd: 'resize', edge: z.dataset.edge });
  });
}
$('#pin').onclick = () => { if (inHost) hostMessage({ cmd: 'pin' }); };
$('#stbtn').onclick = () => {
  speedMode = !speedMode;
  localStorage.setItem('rnw-widget-speedtest', speedMode ? '1' : '0');
  applyLayout(show);
};
$('#usage').addEventListener('dblclick', () => open('#/network'));
$('#open').onclick = () => open();
$('#menu').onclick = () => { closePcMenu(); hostMessage(menuMsg(null)); };
$('#pcbtn').onclick = () => togglePcMenu();
document.addEventListener('contextmenu', e => {
  e.preventDefault();
  if (!inHost) return;
  // On a list row or a map dot, the menu also offers to exclude that server or its app.
  const row = e.target.closest('.w-row[data-ip]');
  const ip = row?.dataset.ip || (e.target.closest('#map') && map?.hoverItem?.kind === 'point' ? map.hoverItem.p.data.ip : null);
  sendTip(null);
  closePcMenu();
  hostMessage(menuMsg(ip ? menuTarget(ip) : null));
});
$('#sent').addEventListener('dblclick', () => open('#/reports'));
$('#recv').addEventListener('dblclick', () => open('#/reports'));

function menuTarget(ip) {
  const h = live.hosts.get(ip) || { ip };
  const app = h.apps?.[0] || null;
  // Reverse-DNS names describe the provider's machine, so only offer to exclude names the apps asked for.
  const pub = h.kind === 'public';
  return {
    ip, host: h.host || null, hostRule: h.host && h.hs !== 'ptr' ? h.host : null, app, appName: app ? appName(app) : null,
    org: pub ? h.org || null : null, cc: pub ? h.cc || null : null, country: pub ? h.country || null : null,
    device: pc.id || null, deviceName: pc.id ? pcName() : null,
  };
}

// ---------------------------------------------------------------- which PC the widget shows

const PC_KEY = 'rnw-widget-pc';
let pcMenuOpen = false;
let offline = false;           // the monitored PC shown can't be reached

function pcName() {
  return pc.id ? (pc.devices.find(d => d.id === pc.id)?.name || pc.name || 'Monitored PC') : (pc.selfName || 'This PC');
}

function renderPcHeader() {
  const remote = isRemote(), name = pcName();
  const n = $('#wname');
  n.textContent = remote ? name : 'Ready Network Watch';
  n.classList.toggle('remote', remote);
  n.title = remote ? `The widget shows ${name}, a monitored PC` : '';
  const b = $('#pcbtn');
  b.classList.toggle('on', remote);
  b.setAttribute('aria-expanded', String(pcMenuOpen));
  b.title = remote ? `Showing ${name}. Click to show another PC.`
    : pc.devices.length ? 'Show another monitored PC in the widget' : 'Monitored PCs: show another PC in the widget (none added yet)';
}

function renderPcMenu() {
  const rows = [
    { id: '', name: pc.selfName || 'This PC', sub: 'this PC', online: true },
    ...pc.devices.map(d => ({ id: d.id, name: d.name, sub: d.revoked ? 'pairing removed' : !d.online ? 'offline' : d.readOnly ? 'view only' : '', online: d.online && !d.revoked })),
  ];
  const m = $('#pcmenu');
  m.innerHTML = `<div class="w-pcm-h">Show in the widget</div>
    ${rows.map(r => `<button class="w-pci${r.id === pc.id ? ' on' : ''}" data-id="${esc(r.id)}" role="menuitemradio" aria-checked="${r.id === pc.id}">
      <i class="pc-dot${r.online ? ' on' : ''}"></i><span class="nm">${esc(r.name)}</span>${r.sub ? `<span class="sub">${esc(r.sub)}</span>` : ''}${r.id === pc.id ? icon('check', 13) : ''}</button>`).join('')}
    ${pc.devices.length ? '' : '<div class="w-pcm-note">No other PCs yet. Install Ready Network Watch Companion on another PC, then pair it from the dashboard.</div>'}
    <button class="w-pci add" data-add>${icon('plus', 13)}<span class="nm">Add a PC…</span></button>`;
  m.querySelectorAll('[data-id]').forEach(b => b.onclick = () => { closePcMenu(); choosePc(b.dataset.id); });
  m.querySelector('[data-add]').onclick = () => { closePcMenu(); open('#/settings?focus=pcs', ''); };
}

async function togglePcMenu() {
  if (pcMenuOpen) return closePcMenu();
  sendTip(null);
  await loadDevices().catch(() => { });
  pcMenuOpen = true;
  renderPcMenu();
  $('#pcmenu').hidden = false;
  renderPcHeader();
}

function closePcMenu() {
  if (!pcMenuOpen) return;
  pcMenuOpen = false;
  $('#pcmenu').hidden = true;
  renderPcHeader();
}
document.addEventListener('mousedown', e => { if (pcMenuOpen && !e.target.closest('#pcmenu, #pcbtn')) closePcMenu(); });
document.addEventListener('keydown', e => { if (e.key === 'Escape') closePcMenu(); });
window.addEventListener('blur', () => closePcMenu());

function choosePc(id) {
  localStorage.setItem(PC_KEY, id);
  selectPc(id);              // the listener below redraws for that PC
}

onPcChange(() => {
  meta = null; offline = false;
  renderPcHeader();
  map?.setPoints([]);
  refreshMeta();
  wstKey = '';
  if (unsubSpeed) { speed.state = null; speed.poll(); }
  render();
});

/** At start: show the PC the widget showed last time, if it is still paired. */
async function restorePc() {
  const loaded = await loadDevices().then(() => true, () => false);
  const saved = localStorage.getItem(PC_KEY) || '';
  const id = saved && pc.devices.some(d => d.id === saved) ? saved : '';
  if (loaded && saved && !id) localStorage.removeItem(PC_KEY);
  if (id !== pc.id) { pc.id = id; prefs.pc = id; sessionStorage.setItem('rnw-pc', id); }
  pc.name = pcName();
  renderPcHeader();
}

/** Every 30 s: names, online state; back to this PC if the shown one was removed. */
async function refreshPcs() {
  if (!await loadDevices().then(() => true, () => false)) return;
  if (pc.id && !pc.devices.some(d => d.id === pc.id)) choosePc('');
  renderPcHeader();
  if (pcMenuOpen) renderPcMenu();
}
$('#stats').addEventListener('dblclick', () => open('#/live'));
$('#speed').addEventListener('dblclick', () => open('#/reports'));
document.addEventListener('mouseleave', () => sendTip(null));

window.chrome?.webview?.addEventListener('message', e => {
  const m = e.data;
  if (m?.cmd === 'settings') applyLayout({ map: m.showMap, speed: m.showSpeed, conns: m.showConnections, sent: m.showSent, recv: m.showReceived, usage: m.showUsage }, m.pinned);
});

// ---------------------------------------------------------------- layout

function renderPin() {
  const b = $('#pin');
  b.innerHTML = icon(pinned ? 'pinned' : 'unpinned', 14);
  b.classList.toggle('on', pinned);
  b.setAttribute('aria-pressed', String(pinned));
  b.title = pinned ? 'Pinned: stays on top of other windows. Click to unpin.' : 'Not pinned: other windows can cover it. Click to keep it on top.';
}

function applyLayout(s, pin) {
  show = { map: s.map !== false, speed: s.speed !== false, conns: s.conns !== false, sent: !!s.sent, recv: !!s.recv, usage: s.usage !== false };
  if (pin !== undefined) pinned = !!pin;
  renderPin();
  document.body.classList.toggle('no-map', !show.map);
  document.body.classList.toggle('no-speed', !show.speed);
  document.body.classList.toggle('no-conns', !show.conns);
  document.body.classList.toggle('no-sent', !show.sent);
  document.body.classList.toggle('no-recv', !show.recv);
  document.body.classList.toggle('no-usage', !show.usage);
  document.body.classList.toggle('st-mode', speedMode);
  const b = $('#stbtn');
  b.classList.toggle('on', speedMode);
  b.setAttribute('aria-pressed', String(speedMode));
  // The button shows where a click takes you: a globe (back to the map) while the tests show.
  b.innerHTML = icon(speedMode ? 'globe' : 'gauge', 15);
  b.title = speedMode ? 'Show the map again' : 'Speed tests: show them in place of the map until you click again';
  if (!show.map || speedMode) { map?.destroy(); map = null; sendTip(null); }
  else if (!map) createMap();
  if (speedMode && !unsubSpeed) unsubSpeed = speed.subscribe(renderSpeedTests);
  else if (!speedMode && unsubSpeed) { unsubSpeed(); unsubSpeed = null; }
  render();
}

// ---------------------------------------------------------------- speed tests (in place of the map)

const WST_KIND = { internet: 'Internet', peer: 'Other PC' };

function wstRow(r) {
  const name = r.kind === 'local' ? adapterLabel(r) || r.adapter : r.kind === 'peer' ? `PC ${r.server || ''}` : WST_KIND.internet;
  const ic = r.kind === 'internet' ? icon('globe', 14) : r.kind === 'peer' ? icon('pc', 14) : netIcon(r.adapterKind, 14);
  return `<div class="wst-row" title="${esc(`${new Date(r.t).toLocaleString()}${r.server ? ` · ${r.server}` : ''}${r.detail ? `\n${r.detail}` : ''}`)}">
    <span class="ic">${ic}</span><span class="nm">${esc(name)}</span><span class="fig">${resultFigures(r)}</span><span class="ago">${esc(fmtAgo(r.t))}</span></div>`;
}

let wstKey = '';
function renderSpeedTests(s) {
  if (!speedMode) return;
  const cur = s.current;
  const net = s.history.find(r => r.kind === 'internet' && !r.error);
  $('#wst-live').innerHTML = cur && (s.running || Date.now() - (cur.ended || 0) < 15_000)
    ? progressHtml(cur, true)
    : net ? `<div class="wst-head"><span class="big">↓ ${fmtBits(net.down)}</span><span class="big">↑ ${fmtBits(net.up)}</span>
        <span class="dim">${net.ping != null ? `${Math.round(net.ping)} ms ping · ` : ''}internet, ${esc(fmtAgo(net.t))}</span></div>`
      : `<div class="wst-note">Test your internet speed, or how well your Wi-Fi and Ethernet reach the router.</div>`;
  const key = JSON.stringify([s.running, s.consent]);
  if (key !== wstKey) {
    wstKey = key;
    $('#wst-btns').innerHTML = s.running
      ? `<button class="btn sm" data-stop>${icon('x', 12)} Stop</button>`
      : `<button class="btn sm primary" data-run="internet" title="Download, upload and latency to a nearby M-Lab server (about 25 seconds)">${icon('globe', 13)} Internet</button>
         <button class="btn sm" data-run="local" title="Latency, jitter and loss to your router on each Wi-Fi and Ethernet connection">${icon('wifi', 13)} Wi-Fi &amp; Ethernet</button>
         <button class="btn sm" data-more title="Test against another PC on the Network page">${icon('pc', 13)} Another PC…</button>`;
    $('#wst-btns').querySelectorAll('[data-run]').forEach(b => b.onclick = () => runTest(b.dataset.run));
    $('#wst-btns').querySelector('[data-stop]')?.addEventListener('click', () => speed.cancel());
    $('#wst-btns').querySelector('[data-more]')?.addEventListener('click', () => open('#/network'));
  }
  const rows = latest(s.history).slice(0, 5);
  $('#wst-list').innerHTML = rows.length ? rows.map(wstRow).join('') : '';
}

async function runTest(kind) {
  let r = await speed.start(kind);
  if (r.consent) {
    if (!await consentDialog()) return;
    await speed.consent(true);
    r = await speed.start(kind);
  }
  if (r && !r.ok && r.message) $('#wst-live').innerHTML = `<div class="wst-note st-err">${esc(r.message)}</div>`;
}

// ---------------------------------------------------------------- monthly usage strip

function renderUsage() {
  const u = live.usage;
  const bar = $('#usage .usage-bar');
  if (!u) { $('#u-val').textContent = '—'; bar.hidden = true; return; }
  // With paired PCs the allowance (set on this PC) covers them all. A monitored PC shown here: just its own use.
  const remote = isRemote();
  const cap = remote ? 0 : u.cap;
  const total = !remote && u.others?.length ? u.all : u.used;
  const pct = cap ? total / cap : 0;
  bar.hidden = !cap;
  bar.className = 'usage-bar' + (pct >= 1 ? ' crit' : pct >= 0.8 ? ' warn' : '');
  bar.querySelector('i').style.width = `${Math.min(100, pct * 100)}%`;
  $('#u-val').textContent = cap ? `${fmtDec(total)} of ${fmtDec(cap)}` : `${fmtDec(u.used)}`;
  $('#usage').title = `Internet data ${remote ? `${pcName()} used` : 'used'} since ${new Date(u.start).toLocaleDateString()}; resets ${new Date(u.end).toLocaleDateString()}`
    + `${cap ? ` (${Math.round(pct * 100)}% of your allowance)` : ''}. Double-click for details.`;
}

function createMap() {
  map = new WorldMap($('#map'), {
    compact: true, simple: true, arcs: false, particles: false, labels: false, fps: 24, maxZoom: 20,
    onHover: (it, e) => {
      if (!it) return sendTip(null);
      if (it.kind === 'point') sendTip(tipData(live.hosts.get(it.p.data.ip) || it.p.data), it, e);
      else if (it.kind === 'home') sendTip({ title: isRemote() ? `${pcName()}'s location` : 'Your location', sub: meta?.home?.label || '', rows: [] }, it, e);
      else sendTip(null);
    },
    onSelect: it => { if (it?.kind === 'point') open(`#/map?ip=${encodeURIComponent(it.p.data.ip)}`); },
  });
  if (meta) map.setHome(meta.home);
  render();
}

async function refreshMeta() {
  meta = await getMeta(true).catch(() => meta);
  if (map && meta) map.setHome(meta.home);
  renderBanner();
}

/** Over the map: a monitored PC that can't be reached, or no location database yet (goes away by itself). */
function renderBanner() {
  const em = $('#map-empty');
  if (offline) {
    em.innerHTML = `<div>${icon('pc', 20)}<br>Can’t reach ${esc(pcName())} right now.<br><span class="dim">It may be asleep, turned off or off the network.</span></div>`;
    em.classList.add('show');
  } else if (meta && !meta.demo && meta.geo && !meta.geo.city && isRemote()) {
    em.innerHTML = `<div>${icon('globe', 20)}<br>Locations appear once this PC has sent its location database to ${esc(pcName())}.</div>`;
    em.classList.add('show');
  } else if (meta && !meta.demo && meta.geo && !meta.geo.city) {
    em.innerHTML = `<div>${icon('globe', 20)}<br>${meta.geo.status === 'downloading' ? 'Installing the location database…'
      : 'Locations need the free offline database.<br><a id="setup-geo">Set it up in Settings</a>'}</div>`;
    em.classList.add('show');
    em.querySelector('#setup-geo')?.addEventListener('click', () => open('#/settings?focus=geo'));
  } else em.classList.remove('show');
}

// ---------------------------------------------------------------- hover card

/** The card is drawn by the host beside the widget (never over the map); in a browser it falls back to a tooltip. */
let tipShown = { key: null, t: 0 };
function sendTip(data, it, e) {
  if (!data) {
    if (tipShown.key === null) return;
    tipShown = { key: null, t: 0 };
    if (inHost) hostMessage({ cmd: 'tip', show: false }); else hideTip();
    return;
  }
  // The same dot: refresh the card at most once a second rather than on every mouse move.
  const key = it.kind === 'home' ? 'home' : it.id, now = performance.now();
  if (inHost && key === tipShown.key && now - tipShown.t < 1000) return;
  tipShown = { key, t: now };
  if (!inHost) {
    const html = `<div class="tt-title">${esc(data.title)}</div>${data.sub ? `<div class="tt-sub">${esc(data.sub)}</div>` : ''}
      ${data.rows.length ? `<dl class="tt-grid">${data.rows.map(([k, v]) => `<dt>${esc(k)}</dt><dd>${esc(v)}</dd>`).join('')}</dl>` : ''}
      ${data.warn ? `<div class="tt-foot" style="color:var(--serious)">${esc(data.warn)}</div>` : ''}${data.foot ? `<div class="tt-foot">${esc(data.foot)}</div>` : ''}`;
    return tip(html, e.clientX, e.clientY);
  }
  const r = $('#map').getBoundingClientRect();
  hostMessage({ cmd: 'tip', show: true, ...data, x: r.left + it.sx, y: r.top + it.sy, theme: tipTheme() });
}

let themeCache = null;
function tipTheme() {
  if (themeCache) return themeCache;
  const p = $('#probe');
  p.hidden = false;
  const col = v => { p.style.color = `var(${v})`; return getComputedStyle(p).color; };
  themeCache = { bg: col('--surface-2'), fg: col('--text-1'), dim: col('--text-2'), border: col('--border-strong'), warn: col('--serious') };
  p.hidden = true;
  return themeCache;
}

function tipData(h) {
  const now = live.now || Date.now();
  const lim = live.meta.mode === 'polling';
  const rate = (h.ru || 0) + (h.rd || 0);
  const place = [placeLabel(h), h.region && h.region !== h.city ? h.region : ''].filter(Boolean).join(', ');
  const rows = [
    ['Location', `${h.cc ? h.cc + '  ' : ''}${place}`],
    ['IP address', h.ip],
  ];
  if (h.org) rows.push(['Network', `${h.org}${h.asn ? `  AS${h.asn}` : ''}`]);
  if (lim && !(h.s + h.r)) rows.push(['Data', 'Run as administrator to measure']);
  else rows.push(['Downloaded', fmtBytes(h.r)], ['Uploaded', fmtBytes(h.s)]);
  rows.push(['Right now', rate > 0 ? `${fmtRate(rate)}   ↓ ${fmtRate(h.rd)}  ↑ ${fmtRate(h.ru)}` : `idle · last active ${fmtAgo(h.l, now)}`]);
  rows.push(['Connections', `${fmtNum(h.ac || 0)} open · ${fmtNum(h.c || 0)} total`]);
  if (h.apps?.length) rows.push([h.apps.length > 1 ? 'Apps' : 'App', h.apps.slice(0, 4).map(appName).join(', ') + (h.apps.length > 4 ? ` +${h.apps.length - 4}` : '')]);
  const ports = (h.ports || []).slice(0, 5).join(', ');
  rows.push(['Protocol', `${(h.pr || []).join(', ')}${ports ? ` · port ${ports}` : ''}`]);
  rows.push(['First seen', fmtTime(h.f, true)]);
  return {
    title: h.host || h.ip,
    sub: [h.svc || h.org, h.cat && h.cat !== 'Other' ? h.cat : ''].filter(Boolean).join(' · '),
    rows,
    warn: h.inb ? '⚠ Received an inbound connection' : '',
    foot: 'Click to open it in the dashboard',
  };
}

// ---------------------------------------------------------------- rendering

function miniMirror(series, w, h) {
  // Download above the centre line, upload below; both on one shared scale so they compare honestly.
  if (series.length < 2) return '';
  const max = Math.max(1, ...series.map(p => Math.max(p[1], p[2])));
  const mid = h / 2, n = series.length;
  const x = i => (i / (n - 1)) * w;
  const yD = v => mid - (v / max) * (mid - 1);
  const yU = v => mid + (v / max) * (mid - 1);
  const line = (f, k) => series.map((p, i) => `${i ? 'L' : 'M'}${x(i).toFixed(1)},${f(p[k]).toFixed(1)}`).join('');
  const area = (f, k) => `${line(f, k)}L${w},${mid}L0,${mid}Z`;
  return `<svg viewBox="0 0 ${w} ${h}" preserveAspectRatio="none">
    <path d="${area(yD, 2)}" fill="var(--down)" fill-opacity=".14"/><path d="${line(yD, 2)}" fill="none" stroke="var(--down)" stroke-width="1.5" vector-effect="non-scaling-stroke"/>
    <path d="${area(yU, 1)}" fill="var(--up)" fill-opacity=".14"/><path d="${line(yU, 1)}" fill="none" stroke="var(--up)" stroke-width="1.5" vector-effect="non-scaling-stroke"/>
    <line x1="0" x2="${w}" y1="${mid}" y2="${mid}" stroke="var(--axis)" stroke-width="1" vector-effect="non-scaling-stroke"/></svg>`;
}

const ROWS = 5;

/** One list row per server: app icon, name, app and place, and a value. */
function rowHtml(h, value) {
  const app = h.apps?.[0];
  const name = h.host ? regDomain(h.host) || h.host : h.org || h.ip;
  const where = h.kind === 'lan' ? 'local network' : h.cc || '';
  return `<div class="w-row" data-ip="${esc(h.ip)}">
    ${app ? appIcon(app, 16) : '<span class="ph"></span>'}
    <span class="nm" title="${esc(h.host || h.ip)}">${esc(name)}</span>
    <span class="sub">${esc([app ? appName(app) : '', where].filter(Boolean).join(' · '))}</span>
    <span class="v">${value}</span></div>`;
}

/** Always exactly five rows, so nothing above or below moves when the list changes. */
function fillList(el, rows, emptyText) {
  if (!rows.length) rows.push(`<div class="w-row none">${esc(emptyText)}</div>`);
  while (rows.length < ROWS) rows.push('<div class="w-row empty"></div>');
  el.innerHTML = rows.join('');
  el.querySelectorAll('.w-row[data-ip]').forEach(r => r.onclick = () => open(`#/map?ip=${encodeURIComponent(r.dataset.ip)}`));
}

const listable = h => h.kind !== 'loopback';

/** The busiest open connections, grouped by server. */
function renderConnections(lim) {
  const t = live.totals || {};
  $('#stats').innerHTML = `<span><b>${fmtNum(t.active ?? 0)}</b> open connections</span><span><b>${fmtNum(t.apps ?? 0)}</b> apps</span><span><b>${fmtNum(t.countries ?? 0)}</b> ${t.countries === 1 ? 'country' : 'countries'}</span>`;
  const open = [...live.hosts.values()].filter(h => (h.ac || 0) > 0 && listable(h))
    .map(h => ({ h, rate: (h.ru || 0) + (h.rd || 0) }))
    .sort((a, b) => b.rate - a.rate || (b.h.ac || 0) - (a.h.ac || 0) || (b.h.l || 0) - (a.h.l || 0))
    .slice(0, ROWS);
  fillList($('#list'), open.map(({ h, rate }) => rowHtml(h, rate > 0 ? fmtRate(rate) : lim ? `${h.ac} open` : 'idle')), 'No open connections right now.');
}

/** The five servers this PC sent the most to (key 's') or received the most from ('r') since the app started. */
function renderTop(key, sec, lim) {
  const started = live.meta.started;
  const since = started ? `since ${fmtTime(started, Date.now() - started > 20 * 3_600_000)}` : '';
  sec.querySelector('.w-since').textContent = since;
  sec.querySelector('.w-since').title = 'Totals for this session: since Ready Network Watch started';
  const top = [...live.hosts.values()].filter(h => (h[key] || 0) > 0 && listable(h))
    .sort((a, b) => b[key] - a[key]).slice(0, ROWS);
  fillList(sec.querySelector('.w-list'), top.map(h => rowHtml(h, fmtBytes(h[key]))),
    lim ? 'Data amounts need full capture (run as administrator).' : 'Nothing yet.');
}

function render(info) {
  const m = live.meta || {};
  const lim = m.mode === 'polling';
  const mode = $('#mode');
  if (info) {
    const off = !!info.error && isRemote();
    if (off !== offline) { offline = off; renderBanner(); }
  }
  const [cls, text] = info?.error ? ['off', isRemote() ? `Can’t reach ${pcName()}` : 'Disconnected from Ready Network Watch']
    : m.paused ? ['paused', 'Capture paused'] : m.demo ? ['demo', 'Demo data'] : lim ? ['limited', 'Limited mode (no per-app byte counts)'] : ['', 'Full capture'];
  mode.className = 'w-mode ' + cls; mode.title = text;

  if (show.speed) {
    $('#b-down').textContent = fmtRate(live.rate.down);
    $('#b-up').textContent = fmtRate(live.rate.up);
    const chart = $('#chart');
    chart.innerHTML = miniMirror(live.series.slice(-120), chart.clientWidth || 300, chart.clientHeight || 30);
  }
  if (show.usage) renderUsage();
  if (show.conns) renderConnections(lim);
  if (show.sent) renderTop('s', $('#sent'), lim);
  if (show.recv) renderTop('r', $('#recv'), lim);

  if (map) {
    const pts = live.geoHosts(10 * 60_000).map(x => {
      const rate = (x.ru || 0) + (x.rd || 0);
      const age = (live.now || Date.now()) - (x.l || 0);
      // Colour by which way most data went: right now if it is busy, else over the session.
      const dir = rate > 0 ? (x.ru > x.rd ? 'out' : 'in') : (x.s || 0) + (x.r || 0) > 0 ? ((x.s || 0) > (x.r || 0) ? 'out' : 'in') : null;
      return {
        id: x.ip, lat: +x.lat, lon: +x.lon, rate, up: x.ru || 0, down: x.rd || 0, dir,
        weight: (x.s || 0) + (x.r || 0),
        active: rate > 0 ? 1 : lim && x.ac > 0 ? 0.8 : age < 15_000 ? 0.7 : age < 120_000 ? 0.4 : 0.2,
        data: x,
      };
    });
    map.setPoints(pts);
  }
}

// ---------------------------------------------------------------- start

async function applyTheme() {
  // Theme and units belong to this PC, whichever PC the widget shows.
  const s = await localSettings(true).catch(() => ({}));
  let theme = s.theme || 'dark';
  if (theme === 'system') theme = matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
  if (document.documentElement.dataset.theme !== theme) { document.documentElement.dataset.theme = theme; themeCache = null; map?.readColors(); }
  prefs.units = s.units || 'bytes';
  return s;
}

async function refresh() {
  const s = await applyTheme();
  await refreshPcs();
  await refreshMeta();
  // In a normal browser there is no host to send the layout: read it from the settings (URL ?map=0 etc. overrides).
  if (!inHost && s.widget) {
    const p = k => params.has(k) ? params.get(k) !== '0' : undefined;
    applyLayout({
      map: p('map') ?? s.widget.showMap, speed: p('speed') ?? s.widget.showSpeed, conns: p('conns') ?? s.widget.showConnections,
      sent: p('sent') ?? s.widget.showSent, recv: p('recv') ?? s.widget.showReceived, usage: p('usage') ?? s.widget.showUsage,
    }, s.widget.mode === 'top');
  }
}

await restorePc();
await refresh();
setInterval(refresh, 30_000);                 // theme, units and location-database changes made elsewhere
addEventListener('storage', e => { if (e.key === 'rnw-look') refresh(); });   // the dashboard changed the theme or units
if (inHost) { renderPin(); applyLayout(show); }
live.subscribe((store, info) => render(info));
live.start(1000);
if (inHost) hostMessage({ cmd: 'ready' });
