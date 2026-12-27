// API access + the live store that every page reads from.
import { prefs, toast } from './util.js';

const qs = new URLSearchParams(location.search);
const TOKEN = qs.get('t') || sessionStorage.getItem('ta-token') || '';
if (TOKEN) sessionStorage.setItem('ta-token', TOKEN);
export const token = TOKEN;
/** Source code, releases (the updater installs from these) and problem reports. */
export const REPO = 'https://github.com/seenixh/ReadyNetworkWatch';

/**
 * The PC the dashboard shows: this one (id '') or a paired companion. Every request carries its id and this PC's
 * engine fetches the answer from that PC, so pages work the same either way.
 */
export const pc = { id: '', name: '', selfId: '', selfName: '', devices: [], loaded: false };
export const isRemote = () => !!pc.id;
/** The selected PC's entry from /api/devices (null for this PC). */
export const remoteInfo = () => pc.id ? pc.devices.find(d => d.id === pc.id) || null : null;
/** "your PC" for this PC, else the paired PC's name (for page subtitles). */
export const pcLabel = (own = 'your PC') => pc.id ? (remoteInfo()?.name || pc.name || 'this PC') : own;

/** device: a specific PC ('' = this one) instead of the selected one; local: always this PC. */
function headers(extra = {}, local = false, device = undefined) {
  const h = { 'X-TA-Token': TOKEN, ...extra };
  const id = local ? '' : device !== undefined ? device : pc.id;
  if (id) h['X-RNW-Device'] = id;
  return h;
}

async function failure(r) {
  let body = null;
  try { body = await r.json(); } catch { }
  const e = new Error(body?.message || `${r.status} ${r.statusText}`);
  e.status = r.status; e.body = body; e.offline = !!body?.offline || !!body?.revoked;
  return e;
}

/** GET from the selected PC (or always this PC with local=true: theme, units, the PC list). */
export async function api(path, { local = false, device } = {}) {
  const r = await fetch(path, { headers: headers({}, local, device), cache: 'no-store' });
  if (!r.ok) throw await failure(r);
  return r.json();
}

export async function post(path, body = {}, { local = false, device } = {}) {
  const r = await fetch(path, {
    method: 'POST', headers: headers({ 'Content-Type': 'application/json' }, local, device), body: JSON.stringify(body),
  });
  // A paired PC that is offline, or only lets this PC look: say why instead of failing quietly.
  if (r.status === 403 || r.status === 502) {
    const e = await failure(r);
    toast(e.message, 'error', 6000);
    return e.body || { ok: false, message: e.message };
  }
  if (!r.ok) throw await failure(r);
  return r.json();
}

export const action = (name, args = {}, opts = {}) => post('/api/action', { action: name, ...args }, opts);

/** Polls /api/live once a second and merges the deltas. */
class LiveStore {
  constructor() {
    this.hosts = new Map();
    this.apps = new Map();
    this.series = [];          // [t, up, down]
    this.alerts = [];
    this.totals = {};
    this.rate = { up: 0, down: 0 };
    this.meta = {};
    this.v = 0; this.st = 0; this.a = 0;
    this.fresh = new Set();    // hosts that appeared in the latest poll (for "new" pulses)
    this.listeners = new Set();
    this.connected = false;
    this.started = false;
  }

  subscribe(fn) { this.listeners.add(fn); return () => this.listeners.delete(fn); }

  start(interval = 1000) {
    if (this.started) return;
    this.started = true;
    const loop = async () => {
      await this.poll();
      setTimeout(loop, document.hidden ? interval * 3 : interval);
    };
    loop();
  }

  async poll() {
    try {
      const d = await api(`/api/live?v=${this.v}&st=${this.st}&a=${this.a}`);
      // The session was reset (or this page fell too far behind): the server sent everything again.
      if (d.reset) { this.hosts.clear(); this.apps.clear(); this.series = []; }
      const initial = this.v === 0 || !!d.reset;
      this.fresh = new Set();
      // Servers and apps taken out of the session (excluded).
      for (const ip of d.gone?.hosts || []) this.hosts.delete(ip);
      for (const k of d.gone?.apps || []) this.apps.delete(k);
      for (const hst of d.hosts) {
        if (!initial && !this.hosts.has(hst.ip)) this.fresh.add(hst.ip);
        this.hosts.set(hst.ip, hst);
      }
      for (const a of d.apps) this.apps.set(a.key, a);
      if (d.full && this.series.length && d.series.length && d.series[0][0] < this.st) this.series = [];
      for (const p of d.series) this.series.push(p);
      if (this.series.length > 3600) this.series.splice(0, this.series.length - 3600);
      if (d.series.length) this.st = d.series[d.series.length - 1][0];
      const newAlerts = d.alerts.filter(a => a.id > this.a);
      if (newAlerts.length) { this.alerts.push(...newAlerts); this.a = Math.max(...newAlerts.map(a => a.id)); }
      if (this.alerts.length > 500) this.alerts.splice(0, this.alerts.length - 500);
      this.totals = d.totals; this.rate = d.rate; this.now = d.now;
      if (d.usage) this.usage = d.usage;
      this.threats = !!d.threats;
      this.meta = { mode: d.mode, modeDetail: d.modeDetail, elevated: d.elevated, demo: d.demo, paused: d.paused, started: d.started };
      this.v = d.v;
      this.connected = true;
      for (const fn of this.listeners) { try { fn(this, { initial, newAlerts }); } catch (e) { logError(e); } }
    } catch (e) {
      this.connected = false;
      for (const fn of this.listeners) { try { fn(this, { error: e }); } catch { } }
    }
  }

  /** Hosts with coordinates, filtered to a time window (ms) or all. */
  geoHosts(windowMs = 0) {
    const now = this.now || Date.now();
    const out = [];
    for (const hst of this.hosts.values()) {
      if (hst.lat === null || hst.lat === undefined || hst.kind !== 'public') continue;
      if (windowMs && now - hst.l > windowMs && !(hst.ru + hst.rd > 0)) continue;
      out.push(hst);
    }
    return out;
  }

  reset() {
    this.hosts.clear(); this.apps.clear(); this.series = []; this.v = 0; this.st = 0;
  }

  /** Forget everything (another PC was selected); the next poll loads that PC's session. */
  clear() {
    this.reset();
    this.alerts = []; this.a = 0; this.totals = {}; this.rate = { up: 0, down: 0 }; this.usage = null; this.meta = {};
    this.fresh = new Set(); this.connected = false;
  }
}

export const live = new LiveStore();

// Settings: the selected PC's (capture, alerts, exclusions…). Look and units always come from this PC: see localSettings.
let settingsCache = null, ownSettings = null;
export async function getSettings(force = false) {
  if (!settingsCache || force) settingsCache = await api('/api/settings');
  if (!pc.id) { ownSettings = settingsCache; prefs.units = settingsCache.units || 'bytes'; }
  return settingsCache;
}

/** This PC's own settings (theme, units, widget), whichever PC is selected. */
export async function localSettings(force = false) {
  if (!ownSettings || force) ownSettings = await api('/api/settings', { local: true });
  prefs.units = ownSettings.units || 'bytes';
  return ownSettings;
}

export async function saveSettings(patch, { local = false } = {}) {
  const r = await post('/api/settings', patch, { local });
  if (r && r.ok === false) throw new Error(r.message || 'Not saved');
  if (local || !pc.id) { ownSettings = r; prefs.units = r.units || 'bytes'; }
  if (!local || !pc.id) settingsCache = r;
  return r;
}

let metaCache = null;
export async function getMeta(force = false) {
  if (!metaCache || force) metaCache = await api('/api/meta');
  return metaCache;
}

/** Shows another PC (id '' = this PC). Listeners re-render; the live store starts over with that PC's data. */
const pcListeners = new Set();
export const onPcChange = fn => { pcListeners.add(fn); return () => pcListeners.delete(fn); };
export function selectPc(id) {
  id = id && id !== pc.selfId ? id : '';
  if (id === pc.id) return false;
  pc.id = id;
  pc.name = id ? (pc.devices.find(d => d.id === id)?.name || '') : pc.selfName;
  prefs.pc = id;
  sessionStorage.setItem('rnw-pc', id);
  settingsCache = null; metaCache = null;
  live.clear();
  for (const fn of pcListeners) { try { fn(pc); } catch (e) { logError(e); } }
  live.poll();
  return true;
}

/** The paired PCs and their state (from this PC's engine). */
export async function loadDevices() {
  const d = await api('/api/devices', { local: true });
  pc.selfId = d.self?.id || ''; pc.selfName = d.self?.name || '';
  pc.devices = d.devices || [];
  pc.selfAlerts = d.self?.alerts || [];
  pc.loaded = true;
  if (!pc.id) pc.name = pc.selfName;
  return pc;
}
// Restore the selection after a reload (a new window always starts on this PC).
pc.id = sessionStorage.getItem('rnw-pc') || '';
prefs.pc = pc.id;

/** Messages to the native host (WebView2) when embedded; no-op in a normal browser. */
export function hostMessage(msg) {
  try { window.chrome?.webview?.postMessage(msg); } catch { }
}
export const inHost = !!window.chrome?.webview;

// ---------------------------------------------------------------- errors in the pages, for the log

const logged = new Set();
/** Puts an error in this PC's log (each one once, at most 20 a page). The engine masks personal details. */
export function logError(e) {
  console.error(e);
  const text = String(e?.stack || e?.message || e);
  // The engine not answering is in the log already, and can't be told anyway; the browser's note about resizing is harmless.
  if (/Failed to fetch|NetworkError|ResizeObserver loop/.test(text) || e?.offline || logged.has(text) || logged.size >= 20) return;
  logged.add(text);
  // Only the page's name: what follows can be an app or an address (#/app/name, #/search?q=...).
  const page = location.pathname.replace(/^\//, '') + location.hash.split('?')[0].split('/').slice(0, 2).join('/');
  fetch('/api/logs/page-error', { method: 'POST', headers: headers({ 'Content-Type': 'application/json' }, true), body: JSON.stringify({ page, error: text }) }).catch(() => { });
}
window.addEventListener('error', e => logError(e.error || `${e.message} (${e.filename}:${e.lineno})`));
window.addEventListener('unhandledrejection', e => logError(e.reason));

/** Save logs…: the app asks where. A dashboard open in a browser downloads the file instead. */
export function saveLogs() {
  if (inHost) { hostMessage({ cmd: 'saveLogs' }); return; }
  const a = Object.assign(document.createElement('a'), { href: '/api/logs', download: '' });
  document.body.append(a); a.click(); a.remove();
  toast('Your browser saves the logs, usually in your Downloads folder.', 'ok', 6000);
}
/** What Save logs… puts in the file, for the cards that offer it. */
export const LOGS_DESC = 'Puts the log, the app and Windows versions and a summary of the settings into one text file, in the place you choose. '
  + 'Personal details are masked: names, accounts, PC and network names, email and IP addresses, home folders and locations. '
  + 'Which servers and apps this PC’s traffic went to is not in it.';
