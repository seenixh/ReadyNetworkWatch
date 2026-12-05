// Apps: list of every program using the network, and a per-app drill-down.
import { api, live, action } from '../api.js';
import { esc, icon, appIcon, fmtBytes, fmtRate, fmtNum, fmtTime, fmtAgo, sigBadge, sparkline, placeLabel, toast, confirmBox, regDomain } from '../util.js';
import { MirrorChart, barList } from '../charts.js';
import { WorldMap } from '../worldmap.js';
import { openHost, histTooltip, clusterTooltip, appName } from '../details.js';
import { tip, hideTip } from '../util.js';

let st = null;
const RANGES = [['session', 'This session', 0], ['24h', '24 hours', 1], ['7d', '7 days', 7], ['30d', '30 days', 30]];

export async function mount(el, ctx) {
  if (ctx.name === 'app' && ctx.arg) return mountDetail(el, ctx);
  ctx.setTitle('Apps', 'Every program that used the network, and how much');
  st = { el, range: localStorage.getItem('ta-apps-range') || 'session', sort: 'total', rows: [] };
  el.innerHTML = `
    <div class="page-pad">
      <div class="filters">
        <div class="seg-ctl" id="range">${RANGES.map(([k, l]) => `<button data-k="${k}">${l}</button>`).join('')}</div>
        <span class="grow" style="flex:1"></span>
        <div class="legend"><span><i style="background:var(--down)"></i>Downloaded</span><span><i style="background:var(--up)"></i>Uploaded</span></div>
      </div>
      <div class="table-wrap"><table class="tbl" id="tbl"><thead><tr>
        <th class="sort" data-k="name">App</th><th>Publisher</th><th class="sort num" data-k="r">↓ Received</th><th class="sort num" data-k="s">↑ Sent</th>
        <th style="width:22%">Share of traffic</th><th class="sort num" data-k="rate">Speed now</th><th class="sort num" data-k="hosts">Servers</th>
        <th class="sort num" data-k="c">Connections</th><th class="sort num" data-k="first">First seen</th></tr></thead><tbody></tbody></table></div>
    </div>`;
  const rangeEl = el.querySelector('#range');
  const mark = () => rangeEl.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.range));
  mark();
  rangeEl.onclick = e => { const k = e.target.closest('button')?.dataset.k; if (k) { st.range = k; localStorage.setItem('ta-apps-range', k); mark(); load(); } };
  el.querySelectorAll('th.sort').forEach(th => th.onclick = () => { st.sort = th.dataset.k; render(); });
  await load();
  st.unsub = live.subscribe(() => { if (st?.range === 'session') load(); });
  st.timer = setInterval(() => { if (st?.range !== 'session') load(); }, 60_000);
}

export function unmount() {
  st?.unsub?.(); clearInterval(st?.timer); st?.map?.destroy(); st?.chart?.destroy(); hideTip(); st = null;
}

async function load() {
  if (!st) return;
  if (st.range === 'session') {
    st.rows = [...live.apps.values()].map(a => ({ key: a.key, label: a.desc || a.name, name: a.name, pub: a.pub, sig: a.sig, company: a.company, s: a.s, r: a.r, rate: a.ru + a.rd, hosts: a.hosts, c: a.c, first: a.f, countries: a.countries?.length || 0 }));
  } else {
    const days = RANGES.find(r => r[0] === st.range)[2];
    const now = Date.now();
    const rep = await api(`/api/report?from=${now - days * 86_400_000}&to=${now}`);
    if (!st) return;
    st.rows = rep.apps.map(a => ({ ...a, rate: (live.apps.get(a.key)?.ru || 0) + (live.apps.get(a.key)?.rd || 0) }));
  }
  render();
}

function render() {
  const lim = live.meta.mode === 'polling' && st.range === 'session';
  const total = st.rows.reduce((s, r) => s + r.s + r.r, 0) || 1;
  const max = Math.max(1, ...st.rows.map(r => r.s + r.r));
  const sorters = { name: r => (r.label || '').toLowerCase(), r: r => -r.r, s: r => -r.s, rate: r => -r.rate, hosts: r => -r.hosts, c: r => -r.c, first: r => -(r.first || 0), total: r => -(r.s + r.r) || -r.c };
  const f = sorters[st.sort] || sorters.total;
  const rows = [...st.rows].sort((a, b) => { const x = f(a), y = f(b); return x < y ? -1 : x > y ? 1 : 0; });
  st.el.querySelectorAll('th.sort').forEach(th => th.classList.toggle('sorted', th.dataset.k === st.sort));
  st.el.querySelector('tbody').innerHTML = rows.map(r => {
    const v = r.s + r.r;
    return `<tr class="click" data-key="${esc(r.key)}">
      <td><div class="cell-app" style="max-width:320px">${appIcon(r.key, 24)}<div style="min-width:0"><span class="trunc" style="display:block;font-weight:500">${esc(r.label || r.key)}</span><span class="sub">${esc(r.key)}</span></div></div></td>
      <td><div style="display:flex;gap:6px;align-items:center;flex-wrap:wrap"><span class="trunc" style="max-width:160px">${esc(r.pub || r.company || '—')}</span>${sigBadge(r.sig, r.pub)}</div></td>
      <td class="num">${lim ? '—' : fmtBytes(r.r)}</td><td class="num">${lim ? '—' : fmtBytes(r.s)}</td>
      <td>${lim ? '<span class="dim">—</span>' : `<div class="bl-bar"><span class="seg down" style="width:${(r.r / max) * 100}%"></span><span class="seg up" style="width:${(r.s / max) * 100}%"></span></div><span class="dim" style="font-size:11px">${((v / total) * 100).toFixed(1)}%</span>`}</td>
      <td class="num">${r.rate > 0 ? fmtRate(r.rate) : '<span class="dim">—</span>'}</td>
      <td class="num">${fmtNum(r.hosts)}</td><td class="num">${fmtNum(r.c)}</td>
      <td class="num dim">${r.first ? fmtAgo(r.first) : '—'}</td></tr>`;
  }).join('') || `<tr><td colspan="9" class="empty">No apps have used the network in this period.</td></tr>`;
  st.el.querySelectorAll('tbody tr[data-key]').forEach(tr => tr.onclick = () => { location.hash = `#/app/${encodeURIComponent(tr.dataset.key)}`; });
}

// ---------------------------------------------------------------- app detail

async function mountDetail(el, { arg, setTitle }) {
  const key = arg;
  st = { el, key, days: +(localStorage.getItem('ta-app-days') || 7) };
  setTitle(appName(key), 'App details');
  el.innerHTML = `
    <div class="page-pad">
      <div class="card"><div class="app-head" id="head"></div></div>
      <div class="filters">
        <div class="seg-ctl" id="range"><button data-d="1">24 hours</button><button data-d="7">7 days</button><button data-d="30">30 days</button></div>
        <span class="grow" style="flex:1"></span>
        <a class="btn" href="#/live?app=${encodeURIComponent(key)}">${icon('list', 14)} Live connections</a>
      </div>
      <div class="tiles" id="tiles"></div>
      <div class="card"><div class="card-h"><h2>Traffic over time</h2><span class="sub" id="tl-sub"></span></div><div id="timeline"></div></div>
      <div class="grid2">
        <div class="card" style="padding:0;overflow:hidden"><div class="card-h" style="padding:14px 16px 0"><h2>Where it connects</h2><span class="sub">hover a dot for details</span></div><div class="wm" id="appmap" style="height:340px;margin-top:10px"></div></div>
        <div class="card"><div class="card-h"><h2>Top servers</h2></div><div id="hosts"></div></div>
      </div>
      <div class="grid2">
        <div class="card"><div class="card-h"><h2>Countries</h2></div><div id="countries"></div></div>
        <div class="card"><div class="card-h"><h2>Services & ports</h2></div><div id="services"></div></div>
      </div>
    </div>`;
  const rangeEl = el.querySelector('#range');
  const mark = () => rangeEl.querySelectorAll('button').forEach(b => b.classList.toggle('on', +b.dataset.d === st.days));
  mark();
  rangeEl.onclick = e => { const d = e.target.closest('button')?.dataset.d; if (d) { st.days = +d; localStorage.setItem('ta-app-days', d); mark(); loadDetail(); } };
  st.chart = new MirrorChart(el.querySelector('#timeline'), { height: 220 });
  st.map = new WorldMap(el.querySelector('#appmap'), {
    allArcs: true, particles: false, labels: true, maxZoom: 30,
    onHover: (it, e) => {
      if (!it) return hideTip();
      if (it.kind === 'point') tip(histTooltip(it.p.data), e.clientX, e.clientY);
      else if (it.kind === 'cluster') tip(clusterTooltip(it.members, true), e.clientX, e.clientY);
      else hideTip();
    },
    onSelect: it => it?.kind === 'point' && openHost(it.p.data.ip, { fallback: it.p.data }),
  });
  const meta = await api('/api/meta');
  st.map.setHome(meta.home);
  st.map.opts.allArcs = true;
  await loadDetail();
  st.unsub = live.subscribe(() => renderHead());
}

async function loadDetail() {
  const now = Date.now();
  const d = await api(`/api/app?key=${encodeURIComponent(st.key)}&from=${now - st.days * 86_400_000}&to=${now}`);
  if (!st) return;
  st.data = d;
  renderHead();
  const rep = d.report;
  const tl = rep.timeline;
  st.chart.opts.bucketMs = rep.range.bucket;
  st.chart.set({ t: tl.map(x => x[0]), down: tl.map(x => x[2]), up: tl.map(x => x[1]) });
  st.el.querySelector('#tl-sub').textContent = `per ${bucketLabel(rep.range.bucket)}`;
  const t = rep.totals;
  st.el.querySelector('#tiles').innerHTML = `
    <div class="tile hero"><div class="label">Total data</div><div class="value">${fmtBytes(t.sent + t.recv)}</div></div>
    <div class="tile"><div class="label"><i class="k down"></i>Downloaded</div><div class="value">${fmtBytes(t.recv)}</div></div>
    <div class="tile"><div class="label"><i class="k up"></i>Uploaded</div><div class="value">${fmtBytes(t.sent)}</div></div>
    <div class="tile"><div class="label">Servers</div><div class="value">${fmtNum(t.hosts)}</div></div>
    <div class="tile"><div class="label">Countries</div><div class="value">${fmtNum(t.countries)}</div></div>
    <div class="tile"><div class="label">Connections</div><div class="value">${fmtNum(t.conns)}</div></div>`;
  const pts = rep.hosts.filter(x => x.lat != null).map(x => ({ id: x.ip, lat: x.lat, lon: x.lon, weight: x.s + x.r, rate: 0, active: 0.4, label: regDomain(x.host) || x.org, data: x }));
  st.map.setPoints(pts);
  barList(st.el.querySelector('#hosts'), rep.hosts.slice(0, 12).map(x => ({
    label: `${x.cc ? `<span class="cc">${esc(x.cc)}</span>` : ''}<span class="trunc">${esc(x.host || x.ip)}</span>`, tipTitle: esc(x.host || x.ip),
    extra: esc([x.org, [x.city, x.country].filter(Boolean).join(', ')].filter(Boolean).join(' · ')), down: x.r, up: x.s, ip: x.ip, data: x,
  })), { onClick: r => openHost(r.ip, { fallback: r.data }), total: t.sent + t.recv });
  barList(st.el.querySelector('#countries'), rep.countries.slice(0, 12).map(c => ({
    label: `<span class="cc">${esc(c.cc.length === 2 ? c.cc : c.cc === 'LAN' ? 'LAN' : '??')}</span><span class="trunc">${esc(c.name)}</span>`, extra: `${c.hosts} server${c.hosts > 1 ? 's' : ''}`, down: c.r, up: c.s, tipTitle: esc(c.name),
  })), { total: t.sent + t.recv });
  barList(st.el.querySelector('#services'), rep.services.slice(0, 12).map(s => ({
    label: `<span>${esc(s.name)}</span>`, sub: `${esc(s.proto)} ${s.port}`, down: s.r, up: s.s, tipTitle: esc(s.name),
  })), { total: t.sent + t.recv });
}

function renderHead() {
  if (!st?.data) return;
  const la = live.apps.get(st.key) || st.data.live?.app;
  const ra = st.data.report.apps.find(a => a.key === st.key) || {};
  const a = { key: st.key, desc: la?.desc || ra.label, name: la?.name || ra.name || st.key, path: la?.path || ra.path, pub: la?.pub || ra.pub, sig: la?.sig || ra.sig, company: la?.company || ra.company, svcs: la?.svcs };
  const rate = la ? la.ru + la.rd : 0;
  const head = st.el.querySelector('#head');
  const html = `${appIcon(st.key, 44)}
    <div style="flex:1;min-width:0">
      <h2>${esc(a.desc || a.name)}</h2>
      <div class="meta"><span class="mono">${esc(a.name)}</span>${sigBadge(a.sig, a.pub)}${a.pub ? `<span>${esc(a.pub)}</span>` : a.company ? `<span>${esc(a.company)}</span>` : ''}
        ${la ? `<span>${rate > 0 ? `<b style="color:var(--text-1)">${fmtRate(rate)}</b> now` : 'idle now'} · ${la.ac} open connection${la.ac === 1 ? '' : 's'}</span>` : '<span>not active this session</span>'}</div>
      ${a.svcs ? `<div class="meta">Hosts Windows services: ${esc(a.svcs)}</div>` : ''}
      ${a.path ? `<div class="meta mono" style="font-size:11.5px">${esc(a.path)}</div>` : ''}
    </div>
    <div class="actions">
      ${a.path ? `<button class="btn" data-a="folder">${icon('folder', 14)} Open file location</button>` : ''}
      <button class="btn" data-a="exclude" title="Stop counting and showing this app's traffic">${icon('eyeOff', 14)} Exclude</button>
      <button class="btn" data-a="block">${icon('block', 14)} Block internet access</button>
    </div>
    <div style="width:180px">${la ? sparkline(st.data.live?.spark || [], 180, 40) : ''}</div>`;
  if (head.dataset.html === html) return;
  head.innerHTML = html; head.dataset.html = html;
  head.querySelector('[data-a=folder]')?.addEventListener('click', () => action('openPath', { app: st.key }));
  head.querySelector('[data-a=exclude]').onclick = async () => {
    if (!await confirmBox(`Exclude ${a.desc || a.name}?`, `Traffic from ${a.name} will no longer be counted, mapped, recorded or alerted on, and reports leave out what was recorded before. It is not blocked. Undo this in Settings → Exclusions.`, 'Exclude')) return;
    const r = await action('exclude', { kind: 'app', value: st.key, label: a.desc || a.name });
    toast(r.message || (r.ok ? 'Excluded' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
    if (r.ok) { live.poll(); location.hash = '#/apps'; }
  };
  head.querySelector('[data-a=block]').onclick = async () => {
    if (!await confirmBox(`Block ${a.desc || a.name}?`, 'Adds Windows Firewall rules that stop this program from sending or receiving anything over the network. Remove them any time in Settings → Firewall rules.', 'Block', true)) return;
    const r = await action('blockApp', { app: st.key });
    toast(r.message || (r.ok ? 'Blocked' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  };
}

function bucketLabel(ms) {
  if (ms >= 86_400_000) return 'day';
  if (ms >= 3_600_000) return `${ms / 3_600_000} hour${ms > 3_600_000 ? 's' : ''}`;
  return `${ms / 60_000} min`;
}
