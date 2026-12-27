// Connections page: every flow (app ↔ remote endpoint) with live state, volumes and sorting.
import { api, live, logError } from '../api.js';
import { esc, icon, appIcon, fmtBytes, fmtRate, fmtDur, fmtAgo, placeLabel, debounce } from '../util.js';
import { openHost, appName } from '../details.js';

let st = null;

const COLS = [
  { k: 'app', label: 'App', get: f => appName(f.app).toLowerCase() },
  { k: 'host', label: 'Remote host', get: f => (hostOf(f)?.host || f.ip).toLowerCase() },
  { k: 'loc', label: 'Location', get: f => placeLabel(hostOf(f)).toLowerCase() },
  { k: 'org', label: 'Organization', get: f => (hostOf(f)?.org || '').toLowerCase() },
  { k: 'svc', label: 'Service', get: f => f.svc },
  { k: 'state', label: 'State', get: f => (f.closed ? 1 : 0) + f.state },
  { k: 'data', label: 'Data ↓ / ↑', get: f => f.r + f.s, num: true },
  { k: 'rate', label: 'Speed', get: f => f.ru + f.rd, num: true },
  { k: 'dur', label: 'Open for', get: f => (f.end || live.now || Date.now()) - f.f, num: true },
];

const hostOf = f => live.hosts.get(f.ip);

export async function mount(el, { params, setTitle }) {
  setTitle('Connections', 'Which app is talking to which server, right now');
  st = { el, scope: params.get('scope') || 'active', proto: 'all', dir: 'all', hideLan: false, q: params.get('q') || '', app: params.get('app') || '', sort: 'rate', asc: false, flows: [] };
  el.innerHTML = `
    <div class="page-pad">
      <div class="filters">
        <div class="seg-ctl" id="scope"><button data-k="active">Open now</button><button data-k="all">Recent (15 min)</button></div>
        <div class="search">${icon('search', 14)}<input class="input" id="q" placeholder="Filter by app, host, IP, country, port…" value="${esc(st.q)}"></div>
        <select class="input" id="proto"><option value="all">TCP + UDP</option><option value="TCP">TCP only</option><option value="UDP">UDP only</option></select>
        <select class="input" id="dir"><option value="all">Both directions</option><option value="out">Outgoing</option><option value="in">Incoming</option></select>
        <label class="chk"><span class="switch"><input type="checkbox" id="hidelan"><span></span></span>Hide local network</label>
        <span class="grow" style="flex:1"></span>
        <span class="muted" id="count"></span>
      </div>
      ${st.app ? `<div class="muted">Showing connections of <b>${esc(appName(st.app))}</b> · <a href="#/live">show all</a></div>` : ''}
      <div class="table-wrap"><table class="tbl dense" id="tbl"><thead><tr>${COLS.map(c => `<th class="sort ${c.num ? 'num' : ''}" data-k="${c.k}">${esc(c.label)}</th>`).join('')}</tr></thead><tbody></tbody></table></div>
      <div class="dim" style="font-size:11.5px">${live.meta.mode === 'polling' ? 'Limited mode: byte counts and speeds need administrator rights; connections, apps and states are still accurate. ' : ''}Click a row for the full picture of that server. Inbound connections (someone connecting to you) are marked <span class="dir in">IN</span>.</div>
    </div>`;
  const scope = el.querySelector('#scope');
  const mark = () => scope.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.scope));
  mark();
  scope.onclick = e => { const k = e.target.closest('button')?.dataset.k; if (k) { st.scope = k; mark(); load(); } };
  el.querySelector('#q').oninput = debounce(e => { st.q = e.target.value.trim().toLowerCase(); render(); }, 120);
  el.querySelector('#proto').onchange = e => { st.proto = e.target.value; render(); };
  el.querySelector('#dir').onchange = e => { st.dir = e.target.value; render(); };
  el.querySelector('#hidelan').onchange = e => { st.hideLan = e.target.checked; render(); };
  el.querySelectorAll('th.sort').forEach(th => th.onclick = () => {
    if (st.sort === th.dataset.k) st.asc = !st.asc; else { st.sort = th.dataset.k; st.asc = false; }
    render();
  });
  await load();
  st.timer = setInterval(load, 2000);
}

export function unmount() { clearInterval(st?.timer); st = null; }

async function load() {
  if (!st) return;
  try {
    const q = new URLSearchParams({ scope: st.scope, limit: '2000' });
    if (st.app) q.set('app', st.app);
    st.flows = await api('/api/flows?' + q);
    render();
  } catch (e) { logError(e); }
}

function render() {
  if (!st) return;
  const now = live.now || Date.now();
  const lim = live.meta.mode === 'polling';
  let rows = st.flows.filter(f => {
    const hst = hostOf(f);
    if (st.proto !== 'all' && f.proto !== st.proto) return false;
    if (st.dir === 'in' && !f.inb) return false;
    if (st.dir === 'out' && f.inb) return false;
    if (st.hideLan && hst && hst.kind !== 'public') return false;
    if (st.q) {
      const hay = [f.app, appName(f.app), f.ip, f.port, f.svc, f.state, hst?.host, hst?.org, hst?.country, hst?.city, hst?.cc, hst?.cat].join(' ').toLowerCase();
      if (!hay.includes(st.q)) return false;
    }
    return true;
  });
  const col = COLS.find(c => c.k === st.sort) || COLS.find(c => c.k === 'rate');
  rows.sort((a, b) => {
    const va = col.get(a), vb = col.get(b);
    const r = va < vb ? -1 : va > vb ? 1 : 0;
    return st.asc ? r : -r;
  });
  st.el.querySelectorAll('th.sort').forEach(th => { th.classList.toggle('sorted', th.dataset.k === st.sort); th.classList.toggle('asc', st.asc); });
  const apps = new Set(rows.map(f => f.app)), hosts = new Set(rows.map(f => f.ip));
  st.el.querySelector('#count').textContent = `${rows.length} connection${rows.length === 1 ? '' : 's'} · ${apps.size} apps · ${hosts.size} hosts`;
  const shown = rows.slice(0, 800);
  st.el.querySelector('#tbl tbody').innerHTML = shown.map(f => {
    const hst = hostOf(f);
    const rate = f.ru + f.rd;
    const stCls = f.closed ? '' : f.state === 'Established' || f.state === 'Active' ? 'on' : 'wait';
    return `<tr class="click ${f.closed ? 'closed' : ''}" data-ip="${esc(f.ip)}">
      <td><div class="cell-app" style="max-width:170px">${appIcon(f.app, 18)}<span class="trunc" title="${esc(appName(f.app))} — ${esc(f.app)} (PID ${f.pid})">${esc(appName(f.app))}</span></div></td>
      <td class="cell-host">${hst?.thr ? `<span class="badge critical thr" title="On ${esc(hst.thr)}">${icon('shieldAlert', 12)} Blocklisted</span>` : ''}<span class="trunc" style="display:block;max-width:210px" title="${esc(hst?.host || '')}">${esc(hst?.host || f.ip)}</span><span class="sub mono" style="max-width:210px">${esc(f.ip)}:${f.port}</span></td>
      <td><div class="cell-app" style="max-width:170px;gap:6px">${hst?.cc ? `<span class="cc">${esc(hst.cc)}</span>` : ''}<span class="trunc" title="${esc(placeLabel(hst) || '')}">${esc(placeLabel(hst) || '')}</span></div></td>
      <td><span class="trunc" style="display:block;max-width:160px" title="${esc(hst?.org || '')}">${esc(hst?.svc || hst?.org || '—')}</span></td>
      <td><div class="cell-app" style="max-width:150px;gap:5px"><span class="trunc" title="${esc(f.svc)} (${f.proto} port ${f.port})">${esc(f.svc)}</span><span class="dir ${f.inb ? 'in' : ''}">${f.inb ? 'IN' : f.proto}</span></div></td>
      <td class="nowrap"><span class="state ${stCls}"><i></i>${esc(f.closed ? 'Closed' : f.state)}</span></td>
      <td class="num nowrap">${lim && !f.r && !f.s ? '<span class="dim">—</span>' : `<span class="v-d">↓ ${fmtBytes(f.r)}</span><span class="sub">↑ ${fmtBytes(f.s)}</span>`}</td>
      <td class="num nowrap">${rate > 0 ? fmtRate(rate) : '<span class="dim">—</span>'}</td>
      <td class="num nowrap">${fmtDur((f.end || now) - f.f)}<span class="sub">${f.closed ? 'closed' : 'active'} ${esc(fmtAgo(f.l, now))}</span></td>
    </tr>`;
  }).join('') + (rows.length > shown.length ? `<tr><td colspan="${COLS.length}" class="dim">${rows.length - shown.length} more — refine the filter to see them</td></tr>` : '')
    + (rows.length === 0 ? `<tr><td colspan="${COLS.length}" class="empty">No connections match.</td></tr>` : '');
  st.el.querySelectorAll('#tbl tbody tr[data-ip]').forEach(tr => tr.onclick = () => openHost(tr.dataset.ip));
}
