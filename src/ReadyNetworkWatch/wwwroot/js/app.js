// Dashboard shell: navigation, live header, banners, routing.
import { api, live, getMeta, action, inHost, pc, isRemote, remoteInfo, selectPc, onPcChange, localSettings, pcLabel } from './api.js';
import { renderPcs, renderChip, refreshPcs, seenKey } from './pcs.js';
import { $, $$, icon, fmtRate, fmtBytes, fmtDec, sparkline, esc, prefs } from './util.js';
import { closeDrawer } from './details.js';
import * as mapPage from './pages/map.js';
import * as livePage from './pages/live.js';
import * as appsPage from './pages/apps.js';
import * as reportsPage from './pages/reports.js';
import * as alertsPage from './pages/alerts.js';
import * as settingsPage from './pages/settings.js';
import * as networkPage from './pages/network.js';
import * as searchPage from './pages/search.js';
import * as threatsPage from './pages/threats.js';

const routes = {
  map: mapPage, live: livePage, apps: appsPage, app: appsPage, reports: reportsPage, alerts: alertsPage, settings: settingsPage,
  network: networkPage, search: searchPage, threats: threatsPage,
};

let current = null, currentName = '';
const pageEl = $('#page');

$$('[data-ic]').forEach(s => { s.outerHTML = icon(s.dataset.ic, 18); });

export function setTitle(title, sub = '') {
  // Another PC is shown: its name instead of "your PC" in the subtitle, and in the window title.
  if (isRemote()) {
    const n = pcLabel();
    sub = sub.replace(/\byour PC\b/g, n).replace(/\bthis PC\b/g, n).replace(/\byour traffic\b/gi, `${n}'s traffic`);
  }
  $('#title').textContent = title;
  $('#subtitle').textContent = sub;
  document.title = isRemote() ? `${title} — ${pcLabel()} — Ready Network Watch` : `${title} — Ready Network Watch`;
}

function parseHash() {
  const raw = location.hash.replace(/^#\/?/, '') || 'map';
  const [path, query] = raw.split('?');
  const parts = path.split('/').map(decodeURIComponent);
  return { name: parts[0] || 'map', arg: parts.slice(1).join('/'), params: new URLSearchParams(query || '') };
}

async function route() {
  const { name, arg, params } = parseHash();
  // "#/alerts?pc=…" (a paired PC's notification): show that PC, then drop the parameter so it doesn't stick.
  if (params.has('pc')) {
    const id = params.get('pc');
    params.delete('pc');
    const q = params.toString();
    history.replaceState(null, '', `${location.pathname}${location.search}#/${[name, arg].filter(Boolean).join('/')}${q ? '?' + q : ''}`);
    if (!pc.loaded) await refreshPcs();
    if (pc.devices.some(d => d.id === id) || id === pc.selfId) {
      if (selectPc(id)) return;            // the PC change re-mounts the page
    }
  }
  const mod = routes[name] || mapPage;
  const key = name === 'app' ? 'app' : name;
  $$('#nav a').forEach(a => a.classList.toggle('on', a.dataset.r === (name === 'app' ? 'apps' : name)));
  // Same page, new params (e.g. focus another host): let it handle that in place.
  if (current && currentName === key && current.update) { current.update(arg, params); return; }
  try { current?.unmount?.(); } catch (e) { console.error(e); }
  closeDrawer();
  pageEl.innerHTML = '';
  pageEl.scrollTop = 0;
  current = mod; currentName = key;
  try { await mod.mount(pageEl, { arg, params, name, setTitle }); }
  catch (e) { console.error(e); pageEl.innerHTML = `<div class="page-pad"><div class="card">Something went wrong: ${esc(e.message)}</div></div>`; }
}

// ---------------------------------------------------------------- header + side live readouts

function updateShell(store, info) {
  const m = store.meta;
  // No answer (a paired PC went offline): no speeds rather than the last ones.
  $('#r-down').textContent = info?.error ? '—' : fmtRate(store.rate.down);
  $('#r-up').textContent = info?.error ? '—' : fmtRate(store.rate.up);
  const pill = $('#modepill');
  const [cls, text] = info?.error ? ['off', isRemote() ? 'Offline' : 'Disconnected']
    : m.paused ? ['paused', 'Paused']
    : m.demo ? ['demo', 'Demo data']
    : m.mode === 'etw' ? ['', 'Full capture']
    : m.mode === 'polling' ? ['limited', 'Limited mode'] : ['', 'Starting…'];
  pill.className = 'modepill ' + cls;
  pill.querySelector('span').textContent = text;
  pill.title = m.modeDetail || '';
  const pts = store.series.slice(-90).map(p => p[1] + p[2]);
  $('#side-spark').innerHTML = sparkline(pts, 190, 34);
  $('#side-total').textContent = m.mode === 'polling' ? `${store.totals.active ?? 0} open` : `↓${fmtBytes(store.totals.recv)} ↑${fmtBytes(store.totals.sent)}`;
  $('#n-conns').textContent = store.totals.active ?? '';
  renderSideUsage(store.usage);
  $('#n-apps').textContent = store.totals.apps ?? '';
  const unseen = store.alerts.filter(a => a.id > (+localStorage.getItem(seenKey()) || 0) && a.severity !== 'info').length;
  const na = $('#n-alerts');
  na.textContent = unseen || '';
  na.classList.toggle('hot', unseen > 0);
  // Servers on a threat list that the PC shown talked to this session.
  let hits = 0;
  if (store.threats) for (const h of store.hosts.values()) if (h.thr) hits++;
  const nt = $('#n-threats');
  nt.textContent = hits || '';
  nt.classList.toggle('hot', hits > 0);
  nt.title = hits ? `${hits} blocklisted server${hits === 1 ? '' : 's'} this session` : '';
  $('#btn-pause').innerHTML = icon(m.paused ? 'play' : 'pause', 18);
  const r = remoteInfo();
  const viewOnly = !!r && (r.readOnly || !r.online);
  $('#btn-pause').disabled = viewOnly;
  $('#btn-pause').title = viewOnly ? `View only: changes on ${r.name} are turned off in its companion` : m.paused ? 'Resume capture' : 'Pause capture';
  renderPcs();
  renderBanner(m, info);
}

/** Sidebar meter: data used this month, against the allowance when one is set. */
function renderSideUsage(u) {
  const box = $('#side-usage');
  if (!u) { box.hidden = true; return; }
  box.hidden = false;
  // With paired PCs the allowance covers them all; without one, this is the shown PC's own use.
  const total = u.others?.length ? u.all : u.used;
  const pct = u.cap ? total / u.cap : 0;
  $('#side-usage-v').textContent = u.cap ? `${fmtDec(total)} / ${fmtDec(u.cap)}` : fmtDec(u.used);
  const bar = box.querySelector('.usage-bar');
  bar.hidden = !u.cap;
  bar.className = 'usage-bar' + (pct >= 1 ? ' crit' : pct >= 0.8 ? ' warn' : '');
  bar.querySelector('i').style.width = `${Math.min(100, pct * 100)}%`;
  box.title = `Internet data used since ${new Date(u.start).toLocaleDateString()}${u.others?.length ? ` by all PCs (this PC: ${fmtDec(u.used)})` : ''}`
    + `${u.cap ? ` (${Math.round(pct * 100)}% of your allowance)` : ''}. Click for details.`;
}

let bannerKey = '';
async function renderBanner(m, info) {
  const r = remoteInfo();
  const offline = !!r && (!r.online || !!info?.error);
  const meta = offline ? {} : await getMeta().catch(() => ({}));
  const geoMissing = !m.demo && meta.geo && !meta.geo.city;
  const key = [pc.id, offline, r?.revoked, r?.geoSending, m.mode, m.demo, geoMissing, meta.geo?.status].join('|');
  if (key === bannerKey) return;
  bannerKey = key;
  const b = $('#banner');
  b.className = 'banner';
  let html = '';
  const back = `<button class="btn sm" data-a="self">Show ${esc(pc.selfName || 'this PC')}</button>`;
  if (r?.revoked) {
    html = `${icon('alert')}<span><b>${esc(r.name)} no longer accepts this PC.</b> It was removed in its companion, or reinstalled. Remove it here and pair again to see its traffic.</span><span class="grow"></span>
      <button class="btn sm" data-a="remove">Remove ${esc(r.name)}</button>${back}`;
  } else if (offline) {
    html = `${icon('warn')}<span><b>${esc(r.name)} is offline.</b> ${r.lastSeen ? `Last data ${fmtAgoSafe(r.lastSeen)}. ` : ''}It keeps recording on its own; its traffic shows here again when it's back on the network.</span><span class="grow"></span>${back}`;
  } else if (r && geoMissing) {
    html = `${icon('globe')}<span><b>Locations unavailable on ${esc(r.name)}.</b> ${r.geoSending ? `Sending ${esc(r.name)} this PC's location database…`
      : `${esc(pc.selfName || 'This PC')} sends ${esc(r.name)} its location database automatically once it has one.`}</span>`;
  } else if (m.demo) {
    b.classList.add('demo');
    html = `${icon('info')}<span><b>Demo mode.</b> You're looking at generated sample traffic — nothing here is from your PC. Start Ready Network Watch without <span class="mono">--demo</span> to monitor for real.</span>`;
  } else if (m.mode === 'polling' && r) {
    html = `${icon('warn')}<span><b>${esc(r.name)} is in limited mode.</b> Without administrator rights there, Windows only reveals which apps connect where, not how much data they move. On ${esc(r.name)}, right-click the companion's tray icon and choose Restart as administrator.</span>`;
  } else if (m.mode === 'polling') {
    html = `${icon('warn')}<span><b>Limited mode.</b> Without administrator rights Windows only reveals which apps are connected where, not how much data each connection moves.</span><span class="grow"></span>
      <button class="btn sm primary" data-a="admin">${icon('shield', 14)} Restart as administrator</button>`;
  } else if (geoMissing) {
    html = `${icon('globe')}<span><b>Locations unavailable.</b> Install the free offline geolocation database (DB-IP Lite, about 130 MB) to place connections on the map.</span><span class="grow"></span>
      <button class="btn sm primary" data-a="geo">Set up in Settings</button>`;
  }
  if (!html) return;
  b.innerHTML = html;
  b.classList.add('show');
  b.querySelector('[data-a=admin]')?.addEventListener('click', () => action('restartAdmin'));
  b.querySelector('[data-a=geo]')?.addEventListener('click', () => { location.hash = '#/settings?focus=geo'; });
  b.querySelector('[data-a=self]')?.addEventListener('click', () => selectPc(''));
  b.querySelector('[data-a=remove]')?.addEventListener('click', () => import('./pcs.js').then(x => x.removePc(r)));
}

function fmtAgoSafe(t) {
  const s = Math.max(0, (Date.now() - t) / 1000);
  return s < 90 ? 'a minute ago' : s < 5400 ? `${Math.round(s / 60)} minutes ago` : s < 129600 ? `${Math.round(s / 3600)} hours ago` : `${Math.round(s / 86400)} days ago`;
}

$('#btn-pause').onclick = () => action(live.meta.paused ? 'resume' : 'pause').then(() => live.poll());
$('#btn-widget').innerHTML = icon('widget', 18);
$('#btn-widget').onclick = () => action('widget', {}, { local: true });   // the widget is always this PC's
if (!inHost) $('#btn-widget').title = 'Show or hide the desktop widget (on the PC running Ready Network Watch)';

// Messages from the native window (e.g. tray menu → navigate).
window.chrome?.webview?.addEventListener('message', e => {
  if (e.data?.cmd === 'route' && e.data.route) location.hash = e.data.route;
});

async function applyTheme() {
  const s = await localSettings(true).catch(() => ({}));
  let theme = s.theme || 'dark';
  if (theme === 'system') theme = matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
  document.documentElement.dataset.theme = theme;
  prefs.units = s.units || 'bytes';
}
export async function refreshTheme() {
  await applyTheme();
  window.dispatchEvent(new Event('ta-theme'));
  // Tell the widget (same origin, same browser profile) to pick up a new theme or units now, not at its next 30 s check.
  try { localStorage.setItem('rnw-look', String(Date.now())); } catch { }
}

window.addEventListener('ta-settings', () => refreshTheme());
matchMedia('(prefers-color-scheme: light)').addEventListener('change', () => refreshTheme());

// Another PC chosen in the sidebar: every page starts over with that PC's data.
onPcChange(() => {
  bannerKey = '';
  renderPcs(); renderChip();
  try { current?.unmount?.(); } catch (e) { console.error(e); }
  current = null; currentName = '';
  route();
});

/** Sidebar note when GitHub has a newer version of this PC's copy that isn't skipped (checked by the engine, a minute after start and daily). */
async function refreshUpdate() {
  const u = await api('/api/update', { local: true }).catch(() => null);
  const a = $('#side-update');
  const v = u?.available && !u.available.skipped ? u.available.version : null;
  a.hidden = !v;
  if (v) {
    a.innerHTML = `${icon('download', 14)}<span>Version ${esc(v)} is available</span>`;
    a.title = `You have ${u.current}. Click to see what's new and install it.`;
  }
}

await applyTheme();
await refreshPcs();
// A PC selected before a reload that has since been removed.
if (pc.id && !pc.devices.some(d => d.id === pc.id)) selectPc('');
live.subscribe(updateShell);
live.start(1000);
setInterval(refreshPcs, 5000);
refreshUpdate();
setInterval(refreshUpdate, 60_000);
window.addEventListener('hashchange', route);
route();
