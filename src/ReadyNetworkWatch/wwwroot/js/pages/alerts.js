// Alerts: things worth a second look — new apps, new countries, upload spikes, inbound connections, unsigned programs.
import { api, live, action, pc, pcLabel } from '../api.js';
import { esc, icon, appIcon, fmtTime, fmtAgo, sevBadge, debounce, toast, confirmBox } from '../util.js';
import { openHost, appName } from '../details.js';
import { seenKey } from '../pcs.js';

let st = null;

const KINDS = {
  'new-app': ['apps', 'New app', 'A program used the network for the first time.', 'New apps'],
  'new-country': ['globe', 'New country', 'Your PC talked to a server in a country it had never contacted before.', 'New countries'],
  upload: ['up', 'Upload spike', 'An app uploaded more than your threshold in one minute.', 'Upload spikes'],
  inbound: ['down', 'Inbound connection', 'A computer on the internet connected to a program on this PC.', 'Inbound connections'],
  unsigned: ['shield', 'Unsigned program', 'A program without a valid digital signature used the network.', 'Unsigned programs'],
  threat: ['shieldAlert', 'Blocklisted server', 'An app connected to a server on one of your threat lists.', 'Blocklisted servers', true],
  watch: ['eye', 'Watched company or country', 'An app connected to a company or country on your watch list.', 'Watched connections', true],
  usage: ['pie', 'Data usage', 'Your monthly internet use passed 80% or 100% of your data allowance.', 'Data usage', true],
  update: ['download', 'Update', 'An automatic update, like a new location database.', 'Updates', true],
  info: ['info', 'Info', '', 'Info'],
};
// Kinds marked true above only get a summary tile once they have happened.
const tileKinds = counts => Object.entries(KINDS).filter(([k, v]) => k !== 'info' && (!v[4] || counts[k] || st.kind === k));

const seenId = (id = pc.id) => +localStorage.getItem(seenKey(id)) || 0;

/** Every PC there is to show: this one and the paired ones ('' = this PC). */
const allPcs = () => [{ id: '', name: pc.selfName || 'This PC', self: true }, ...pc.devices.map(d => ({ id: d.id, name: d.name, online: d.online }))];

export async function mount(el, { params, setTitle }) {
  setTitle('Alerts', 'Things worth a second look');
  const multi = pc.devices.length > 0;
  st = { el, sev: params.get('sev') || 'all', kind: 'all', q: '', items: [], all: multi && sessionStorage.getItem('rnw-alerts-all') === '1', seenAtOpen: {}, missing: [] };
  for (const p of allPcs()) st.seenAtOpen[p.id] = seenId(p.id);
  el.innerHTML = `
    <div class="page-pad">
      <div class="filters">
        <div class="seg-ctl" id="sev"><button data-k="all">All</button><button data-k="attn">Needs attention</button><button data-k="info">Info only</button></div>
        ${multi ? `<select class="input" id="which" title="Whose alerts to show"><option value="one">${esc(pcLabel(pc.selfName || 'This PC'))}</option><option value="all" ${st.all ? 'selected' : ''}>All PCs</option></select>` : ''}
        <select class="input" id="kind"><option value="all">All kinds</option>${Object.entries(KINDS).filter(([k]) => k !== 'info').map(([k, v]) => `<option value="${k}">${v[1]}</option>`).join('')}</select>
        <div class="search">${icon('search', 14)}<input class="input" id="q" placeholder="Filter alerts…"></div>
        <span style="flex:1"></span>
        <span class="muted" id="count"></span>
        <a class="btn" href="#/settings?focus=alerts">${icon('sliders', 14)} Alert settings</a>
      </div>
      <div class="grid-kinds" id="kinds"></div>
      <div class="card" style="padding:0" id="list"></div>
    </div>`;
  const sev = el.querySelector('#sev');
  const mark = () => sev.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.sev));
  mark();
  sev.onclick = e => { const k = e.target.closest('button')?.dataset.k; if (k) { st.sev = k; mark(); render(); } };
  el.querySelector('#kind').onchange = e => { st.kind = e.target.value; render(); };
  el.querySelector('#q').oninput = debounce(e => { st.q = e.target.value.trim().toLowerCase(); render(); }, 120);
  const which = el.querySelector('#which');
  if (which) which.onchange = () => { st.all = which.value === 'all'; sessionStorage.setItem('rnw-alerts-all', st.all ? '1' : '0'); load(); };
  await load();
  st.lastLive = Math.max(0, ...live.alerts.map(a => a.id));
  st.unsub = live.subscribe(() => {
    const top = Math.max(0, ...live.alerts.map(a => a.id));
    if (top > st.lastLive) { st.lastLive = top; load(); }
  });
}

export function unmount() { st?.unsub?.(); st = null; }

async function load() {
  // One PC (the one selected), or every PC with each alert tagged with its PC. Offline PCs are listed as missing.
  const pcs = st.all ? allPcs() : [{ id: pc.id, name: pcLabel(pc.selfName || 'This PC') }];
  const results = await Promise.all(pcs.map(p => (p.online === false ? Promise.reject(new Error('offline')) : api('/api/alerts?limit=1000', { device: p.id }))
    .then(items => ({ p, items }), () => ({ p, items: null }))));
  if (!st) return;
  st.missing = results.filter(r => !r.items).map(r => r.p.name);
  st.items = results.flatMap(r => (r.items || []).map(a => ({ ...a, pc: r.p.id, pcName: r.p.name })))
    .sort((a, b) => b.time - a.time);
  render();
  // Opening the page counts as seeing them (the highlight stays until you leave).
  for (const r of results) {
    if (!r.items) continue;
    const max = Math.max(seenId(r.p.id), ...r.items.map(a => a.id));
    localStorage.setItem(seenKey(r.p.id), String(max));
  }
}

function render() {
  const el = st.el;
  // Summary tiles: how many of each kind, clickable as a filter.
  const counts = {};
  for (const a of st.items) counts[a.kind] = (counts[a.kind] || 0) + 1;
  el.querySelector('#kinds').innerHTML = tileKinds(counts).map(([k, [ic, label, desc, plural]]) => `
    <button class="kind-tile ${st.kind === k ? 'on' : ''}" data-k="${k}" title="${esc(desc)}">
      ${icon(ic, 18)}<span><b>${counts[k] || 0}</b>${esc((counts[k] || 0) === 1 ? label : plural)}</span>
    </button>`).join('');
  el.querySelectorAll('.kind-tile').forEach(b => b.onclick = () => {
    st.kind = st.kind === b.dataset.k ? 'all' : b.dataset.k;
    el.querySelector('#kind').value = st.kind;
    render();
  });

  const rows = st.items.filter(a => {
    if (st.sev === 'attn' && a.severity === 'info') return false;
    if (st.sev === 'info' && a.severity !== 'info') return false;
    if (st.kind !== 'all' && a.kind !== st.kind) return false;
    if (st.q && ![a.title, a.detail, a.app, a.ip, appName(a.app || '')].join(' ').toLowerCase().includes(st.q)) return false;
    return true;
  });
  el.querySelector('#count').textContent = `${rows.length} alert${rows.length === 1 ? '' : 's'}`
    + (st.missing.length ? ` · not shown: ${st.missing.join(', ')} (offline)` : '');
  if (!rows.length) {
    el.querySelector('#list').innerHTML = `<div class="empty" style="padding:40px">${st.items.length ? 'No alerts match this filter.' : `${icon('check', 18)}<br>No alerts yet. Ready Network Watch will flag new apps, new countries, upload spikes, inbound connections, unsigned programs, blocklisted servers and your data allowance here.`}</div>`;
    return;
  }
  let html = '', lastDay = '';
  for (const a of rows.slice(0, 600)) {
    const day = dayLabel(a.time);
    if (day !== lastDay) { html += `<div class="day-h">${esc(day)}</div>`; lastDay = day; }
    const [ic, kindLabel] = KINDS[a.kind] || KINDS.info;
    // An alert from a PC other than the one selected: its links switch to that PC.
    const other = a.pc !== pc.id;
    const pcq = other ? `pc=${encodeURIComponent(a.pc || pc.selfId)}` : '';
    const dev = esc(a.pc);
    html += `<div class="alert-row ${a.id > (st.seenAtOpen[a.pc] ?? 0) ? 'unseen' : ''}" data-id="${a.id}">
      <div class="t">${esc(fmtTime(a.time))}<br><span class="dim">${esc(fmtAgo(a.time))}</span></div>
      <div>
        <h4>${esc(a.title)}</h4>
        <p>${esc(a.detail)}</p>
        <div class="links">
          ${st.all ? `<span class="pc-tag${a.pc ? ' remote' : ''}">${icon('pc', 12)} ${esc(a.pcName)}</span>` : ''}
          ${sevBadge(a.severity)}<span class="badge cat">${icon(ic, 12)} ${esc(kindLabel)}</span>
          ${a.app ? `<a class="badge link" href="#/app/${encodeURIComponent(a.app)}${pcq ? '?' + pcq : ''}">${other ? '' : appIcon(a.app, 14)} ${esc(appName(a.app))}</a>` : ''}
          ${a.ip && !other ? `<button class="badge link" data-ip="${esc(a.ip)}">${icon('globe', 12)} ${esc(a.ip)}</button>` : ''}
          ${a.ip ? `<a class="badge link" href="#/map?ip=${encodeURIComponent(a.ip)}${pcq ? '&' + pcq : ''}">${icon('pin', 12)} Show on map</a>` : ''}
        </div>
      </div>
      <div class="actions">
        ${['inbound', 'threat', 'watch'].includes(a.kind) && a.ip ? `<button class="btn sm" data-block-ip="${esc(a.ip)}" data-dev="${dev}">${icon('block', 13)} Block IP</button>` : ''}
        ${a.kind === 'usage' ? `<a class="btn sm" href="#/network${pcq ? '?' + pcq : ''}">${icon('pie', 13)} See usage</a>` : ''}
        ${['unsigned', 'upload', 'threat'].includes(a.kind) && a.app ? `<button class="btn sm" data-block-app="${esc(a.app)}" data-dev="${dev}">${icon('block', 13)} Block app</button>` : ''}
      </div>
    </div>`;
  }
  if (rows.length > 600) html += `<div class="empty">${rows.length - 600} older alerts not shown.</div>`;
  const list = el.querySelector('#list');
  list.innerHTML = html;
  list.querySelectorAll('[data-ip]').forEach(x => x.onclick = () => openHost(x.dataset.ip));
  list.querySelectorAll('[data-block-ip]').forEach(b => b.onclick = async () => {
    const ip = b.dataset.blockIp, where = whereText(b.dataset.dev);
    if (!await confirmBox(`Block ${ip}${where}?`, 'Adds a Windows Firewall rule that blocks all traffic to and from this address. You can remove it in Settings → Firewall rules.', 'Block', true)) return;
    const r = await action('blockIp', { ip }, { device: b.dataset.dev });
    toast(r.message || (r.ok ? 'Blocked' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  });
  list.querySelectorAll('[data-block-app]').forEach(b => b.onclick = async () => {
    const app = b.dataset.blockApp, where = whereText(b.dataset.dev);
    if (!await confirmBox(`Block ${appName(app)}${where}?`, 'Adds Windows Firewall rules that stop this program from using the network. You can remove them in Settings → Firewall rules.', 'Block', true)) return;
    const r = await action('blockApp', { app }, { device: b.dataset.dev });
    toast(r.message || (r.ok ? 'Blocked' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  });
}

/** " on MEDIAPC" when blocking on a paired PC. */
function whereText(dev) {
  if (!dev) return pc.devices.length ? ` on ${pc.selfName || 'this PC'}` : '';
  return ` on ${pc.devices.find(d => d.id === dev)?.name || 'the paired PC'}`;
}

function dayLabel(t) {
  const d = new Date(t); d.setHours(0, 0, 0, 0);
  const today = new Date(); today.setHours(0, 0, 0, 0);
  const diff = Math.round((today - d) / 86_400_000);
  if (diff === 0) return 'Today';
  if (diff === 1) return 'Yesterday';
  return d.toLocaleDateString(undefined, { weekday: 'long', month: 'long', day: 'numeric' });
}
