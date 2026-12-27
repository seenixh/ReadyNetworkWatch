// Reports: the history, sliced every useful way — over time, by app, by place, by company, by service.
import { api, getMeta, logError } from '../api.js';
import { esc, icon, appIcon, fmtBytes, fmtNum, fmtTime, fmtAgo, cssVar, sevBadge, tip, hideTip, regDomain, netIcon, pcParam } from '../util.js';
import { MirrorChart, barList, heatmap, segmented, sankey } from '../charts.js';
import { WorldMap } from '../worldmap.js';
import { openHost, appName } from '../details.js';

let st = null;

const PRESETS = [
  ['1h', 'Last hour'], ['today', 'Today'], ['24h', '24 hours'], ['7d', '7 days'], ['30d', '30 days'], ['custom', 'Custom'],
];

function presetRange(k) {
  const now = Date.now();
  switch (k) {
    case '1h': return [now - 3_600_000, now];
    case 'today': { const d = new Date(); d.setHours(0, 0, 0, 0); return [d.getTime(), now]; }
    case '7d': return [now - 7 * 86_400_000, now];
    case '30d': return [now - 30 * 86_400_000, now];
    default: return [now - 86_400_000, now];
  }
}

const toLocalInput = t => { const d = new Date(t); d.setMinutes(d.getMinutes() - d.getTimezoneOffset()); return d.toISOString().slice(0, 16); };

export async function mount(el, { params, setTitle }) {
  setTitle('Reports', 'Your traffic history, sliced every useful way');
  const saved = localStorage.getItem('ta-rep-range') || '24h';
  st = { el, preset: params.get('range') || saved, app: params.get('app') || '', table: false };
  [st.from, st.to] = presetRange(st.preset === 'custom' ? '24h' : st.preset);
  el.innerHTML = `
    <div class="page-pad report">
      <div class="filters no-print">
        <div class="seg-ctl" id="preset">${PRESETS.map(([k, l]) => `<button data-k="${k}">${l}</button>`).join('')}</div>
        <span id="custom" style="display:none;gap:6px;align-items:center">
          <input class="input" type="datetime-local" id="from"> <span class="muted">to</span> <input class="input" type="datetime-local" id="to">
          <button class="btn sm" id="apply">Apply</button>
        </span>
        <select class="input" id="appsel" title="Limit the report to one app"><option value="">All apps</option></select>
        <span style="flex:1"></span>
        <a class="btn" id="csv" download>${icon('download', 14)} Export CSV</a>
        <button class="btn" id="print">${icon('print', 14)} Print / PDF</button>
      </div>
      <div class="muted" id="range-note"></div>
      <div id="limited"></div>
      <div class="tiles" id="tiles"></div>
      <div class="card">
        <div class="card-h"><h2>Bandwidth over time</h2><span class="sub" id="tl-sub"></span><span class="grow"></span>
          <div class="legend"><span><i style="background:var(--down)"></i>Downloaded</span><span><i style="background:var(--up)"></i>Uploaded</span></div>
          <button class="btn sm ghost no-print" id="tbl-toggle" title="Show the numbers as a table">${icon('table', 14)} Table</button></div>
        <div id="timeline"></div><div id="timeline-tbl" class="table-wrap" style="display:none;max-height:320px;overflow:auto"></div>
      </div>
      <div class="grid2">
        <div class="card"><div class="card-h"><h2>Top apps</h2><span class="sub">click for details</span></div><div id="apps"></div>
          <div class="card-h" style="margin-top:18px"><h2>By network</h2><span class="sub">Wi-Fi, Ethernet and VPN connections</span><span class="grow"></span><a class="btn sm ghost" href="#/network">Network page</a></div><div id="nets"></div></div>
        <div class="card"><div class="card-h"><h2>What kind of services</h2><span class="sub">by destination category</span></div><div id="cats"></div>
          <div class="card-h" style="margin-top:18px"><h2>Protocols</h2></div><div id="protos"></div></div>
      </div>
      <div class="card" style="padding:0;overflow:hidden">
        <div class="card-h" style="padding:14px 16px 0"><h2>Data by country</h2><span class="sub">darker = more data · hover a country</span></div>
        <div class="rep-geo">
          <div class="wm" id="choro" style="height:380px"></div>
          <div id="countries" style="padding:6px 16px 14px;max-height:380px;overflow:auto"></div>
        </div>
      </div>
      <div class="card"><div class="card-h"><h2>Which apps send data where</h2><span class="sub">top apps → top countries, band width = data volume</span></div><div id="sankey"></div></div>
      <div class="grid2">
        <div class="card"><div class="card-h"><h2>Companies & networks</h2><span class="sub">who owns the servers</span></div><div id="orgs"></div></div>
        <div class="card"><div class="card-h"><h2>Websites & domains</h2></div><div id="domains"></div></div>
      </div>
      <div class="grid2">
        <div class="card"><div class="card-h"><h2>When is this PC busiest?</h2><span class="sub">total traffic by weekday and hour</span></div><div id="heat"></div></div>
        <div class="card"><div class="card-h"><h2>Services & ports</h2></div><div id="services"></div></div>
      </div>
      <div class="grid3">
        <div class="card"><div class="card-h"><h2>First-time apps</h2><span class="sub">first seen in this period</span></div><div id="newapps"></div></div>
        <div class="card"><div class="card-h"><h2>New servers</h2><span class="sub">first contacted in this period</span></div><div id="newhosts"></div></div>
        <div class="card"><div class="card-h"><h2>Alerts</h2></div><div id="alerts"></div></div>
      </div>
      <div class="card"><div class="card-h"><h2>Top servers</h2><span class="sub">click a row for details</span></div><div class="table-wrap" id="hosts"></div></div>
    </div>`;

  const presetEl = el.querySelector('#preset');
  const mark = () => {
    presetEl.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.preset));
    el.querySelector('#custom').style.display = st.preset === 'custom' ? 'inline-flex' : 'none';
  };
  mark();
  el.querySelector('#from').value = toLocalInput(st.from);
  el.querySelector('#to').value = toLocalInput(st.to);
  presetEl.onclick = e => {
    const k = e.target.closest('button')?.dataset.k; if (!k) return;
    st.preset = k; mark();
    if (k !== 'custom') { localStorage.setItem('ta-rep-range', k); [st.from, st.to] = presetRange(k); load(); }
  };
  el.querySelector('#apply').onclick = () => {
    const f = new Date(el.querySelector('#from').value).getTime(), t = new Date(el.querySelector('#to').value).getTime();
    if (!(f < t)) return;
    st.from = f; st.to = t; load();
  };
  el.querySelector('#appsel').onchange = e => { st.app = e.target.value; load(); };
  el.querySelector('#print').onclick = () => window.print();
  el.querySelector('#tbl-toggle').onclick = () => {
    st.table = !st.table;
    el.querySelector('#timeline').style.display = st.table ? 'none' : '';
    el.querySelector('#timeline-tbl').style.display = st.table ? '' : 'none';
    if (st.table) el.querySelector('#timeline-tbl').innerHTML = st.chart.tableHtml();
  };

  st.chart = new MirrorChart(el.querySelector('#timeline'), { height: 240 });
  st.map = new WorldMap(el.querySelector('#choro'), {
    mode: 'choropleth', arcs: false, particles: false, labels: false, maxZoom: 12,
    onHover: (it, e) => {
      if (it?.kind !== 'country') return hideTip();
      tip(countryTip(it.iso, it.name), e.clientX, e.clientY);
    },
    onSelect: it => { if (it?.kind === 'country') highlightCountry(it.iso); },
  });
  getMeta().then(m => st?.map.setHome(m.home)).catch(() => {});
  st.onTheme = () => { st.map?.readColors(); if (st.rep) render(st.rep); };
  window.addEventListener('ta-theme', st.onTheme);
  await load();
  // Keep "Last hour" / "Today" fresh while the page is open.
  st.timer = setInterval(() => { if (['1h', 'today'].includes(st.preset)) { [st.from, st.to] = presetRange(st.preset); load(true); } }, 60_000);
}

export function unmount() {
  if (!st) return;
  clearInterval(st.timer); window.removeEventListener('ta-theme', st.onTheme);
  st.chart?.destroy(); st.map?.destroy(); hideTip(); st = null;
}

async function load(quiet) {
  if (!st) return;
  const q = new URLSearchParams({ from: st.from, to: st.to });
  if (st.app) q.set('app', st.app);
  st.el.querySelector('#csv').href = `/api/export.csv?from=${st.from}&to=${st.to}${pcParam()}`;
  if (!quiet) st.el.querySelector('.report').style.opacity = 0.55;
  try {
    const rep = await api('/api/report?' + q);
    if (!st) return;
    st.rep = rep;
    render(rep);
  } catch (e) {
    logError(e);
  } finally {
    if (st) st.el.querySelector('.report').style.opacity = '';
  }
}

function render(rep) {
  const el = st.el;
  const t = rep.totals;
  const bytes = t.sent + t.recv;
  const countMode = bytes === 0 && t.conns > 0;   // limited mode history: connections, no volumes
  const span = rep.range.to - rep.range.from;

  el.querySelector('#range-note').innerHTML = `${esc(fmtTime(rep.range.from, true))} – ${esc(fmtTime(rep.range.to, true))}
    · ${rep.range.table === 'traffic_min' ? 'minute' : 'hourly'} detail${st.app ? ` · only <b>${esc(appName(st.app))}</b>` : ''}`;
  el.querySelector('#limited').innerHTML = countMode
    ? `<div class="banner show" style="border-radius:8px">${icon('info')}<span>This period was recorded in <b>limited mode</b>, so data volumes are unknown. Lists below are ranked by number of connections instead.</span></div>` : '';

  // App filter options (only rebuilt when unfiltered, so the list doesn't shrink to one entry).
  const sel = el.querySelector('#appsel');
  if (!st.app) {
    sel.innerHTML = '<option value="">All apps</option>' + rep.apps.slice(0, 80).map(a => `<option value="${esc(a.key)}">${esc(a.label || a.key)}</option>`).join('');
  }
  sel.value = st.app;

  // KPI tiles
  const avg = span > 0 ? bytes / (span / 1000) : 0;
  el.querySelector('#tiles').innerHTML = `
    <div class="tile hero"><div class="label">Total data</div><div class="value">${countMode ? '—' : fmtBytes(bytes)}</div><div class="hint">${countMode ? 'volumes need admin mode' : `avg ${fmtBytes(avg)}/s`}</div></div>
    <div class="tile"><div class="label"><i class="k down"></i>Downloaded</div><div class="value">${countMode ? '—' : fmtBytes(t.recv)}</div><div class="hint">${bytes ? Math.round((t.recv / bytes) * 100) + '% of all data' : ''}</div></div>
    <div class="tile"><div class="label"><i class="k up"></i>Uploaded</div><div class="value">${countMode ? '—' : fmtBytes(t.sent)}</div><div class="hint">${bytes ? Math.round((t.sent / bytes) * 100) + '% of all data' : ''}</div></div>
    <div class="tile"><div class="label">Apps</div><div class="value">${fmtNum(t.apps)}</div><div class="hint">${rep.newApps.length ? `${rep.newApps.length} new` : ''}</div></div>
    <div class="tile"><div class="label">Servers</div><div class="value">${fmtNum(t.hosts)}</div><div class="hint">${rep.newHosts.length ? `${rep.newHosts.length}${rep.newHosts.length >= 30 ? '+' : ''} new` : ''}</div></div>
    <div class="tile"><div class="label">Countries</div><div class="value">${fmtNum(t.countries)}</div></div>
    <div class="tile"><div class="label">Connections</div><div class="value">${fmtNum(t.conns)}</div></div>`;

  // Timeline
  const tl = rep.timeline;
  st.chart.opts.bucketMs = rep.range.bucket;
  st.chart.set({ t: tl.map(x => x[0]), down: tl.map(x => x[2]), up: tl.map(x => x[1]) });
  el.querySelector('#tl-sub').textContent = `per ${bucketLabel(rep.range.bucket)}`;
  if (st.table) el.querySelector('#timeline-tbl').innerHTML = st.chart.tableHtml();

  const listOpts = countMode
    ? { total: t.conns, fmt: (v, r) => `${fmtNum(r.c)} conn.`, count: true }
    : { total: bytes };
  const rowVals = x => countMode ? { down: x.c, up: 0, c: x.c } : { down: x.r, up: x.s, c: x.c };

  // Apps
  barList(el.querySelector('#apps'), rep.apps.slice(0, 10).map(a => ({
    label: `${appIcon(a.key, 18)}<span class="trunc">${esc(a.label || a.key)}</span>`, tipTitle: esc(a.label || a.key),
    sub: `${a.hosts} server${a.hosts === 1 ? '' : 's'}`, key: a.key, ...rowVals(a),
    extra: `${fmtNum(a.c)} connections · ${a.hosts} servers`,
  })), { ...listOpts, onClick: r => { location.hash = `#/app/${encodeURIComponent(r.key)}`; } });

  // Categories (as a ranked list: there are too many to give each a stable colour)
  barList(el.querySelector('#cats'), rep.categories.slice(0, 9).map(c => ({
    label: `<span>${esc(c.cat || 'Other')}</span>`, sub: `${c.hosts} server${c.hosts === 1 ? '' : 's'}`, ...rowVals(c), tipTitle: esc(c.cat),
  })), listOpts);

  // Protocols: two fixed entities → fixed colours.
  const pr = ['TCP', 'UDP'].map((p, i) => {
    const x = rep.protocols.find(y => y.proto === p) || { s: 0, r: 0, c: 0 };
    return { label: p === 'TCP' ? 'TCP (web, apps)' : 'UDP (video calls, games, QUIC, DNS)', value: countMode ? x.c : x.s + x.r, color: cssVar(`--series-${i + 1}`) };
  });
  segmented(el.querySelector('#protos'), pr, countMode ? { fmt: v => `${fmtNum(v)} conn.` } : {});

  // Countries + choropleth
  const real = rep.countries.filter(c => c.cc.length === 2);
  st.countries = new Map(rep.countries.map(c => [c.cc, c]));
  st.map.setChoropleth(new Map(real.map(c => [c.cc, countMode ? c.c : c.s + c.r])), { log: true });
  barList(el.querySelector('#countries'), rep.countries.slice(0, 40).map(c => ({
    label: `<span class="cc">${esc(c.cc.length === 2 ? c.cc : c.cc === 'LAN' ? 'LAN' : '??')}</span><span class="trunc">${esc(c.name)}</span>`, tipTitle: esc(c.name),
    cc: c.cc, ...rowVals(c), extra: `${c.hosts} server${c.hosts === 1 ? '' : 's'}${topAppsFor(c.cc) ? ' · ' + topAppsFor(c.cc) : ''}`,
  })), { ...listOpts, onClick: r => highlightCountry(r.cc) });

  // Sankey apps → countries
  sankey(el.querySelector('#sankey'), rep.flows.map(f => ({ left: f.app, leftLabel: f.appLabel, right: f.cc, rightLabel: f.country || f.cc, v: f.v })), { height: 380 });

  // Networks (Wi-Fi by name, Ethernet, VPN)
  barList(el.querySelector('#nets'), (rep.networks || []).map(n => ({
    label: `${netIcon(n.kind, 14)}<span class="trunc">${esc(n.name)}</span>`, sub: esc(n.kindLabel), tipTitle: esc(`${n.name} (${n.kindLabel})`), down: n.r, up: n.s,
  })), { total: rep.networks?.reduce((a, n) => a + n.s + n.r, 0), empty: 'Nothing recorded per network in this period. Traffic is split by network from version 1.3 on.' });

  // Orgs / domains / services (click to search the whole history for one)
  const find = q => { location.hash = `#/search?q=${encodeURIComponent(q)}`; };
  barList(el.querySelector('#orgs'), rep.orgs.slice(0, 12).map(o => ({
    label: `<span class="trunc">${esc(o.org || 'Unknown network')}</span>`, tipTitle: esc(o.org), ...rowVals(o), q: o.raw,
    extra: `${o.asn ? `Network AS${esc(o.asn)} · ` : ''}${o.hosts} server${o.hosts === 1 ? '' : 's'} · click to search`,
  })), { ...listOpts, onClick: r => r.q && find(r.q) });
  barList(el.querySelector('#domains'), rep.domains.slice(0, 12).map(d => ({
    label: `<span class="trunc">${esc(d.domain)}</span>`, tipTitle: esc(d.domain), sub: esc(d.cat || ''), ...rowVals(d), q: d.domain, extra: 'Click to search',
  })), { ...listOpts, onClick: r => find(r.q), empty: 'No host names known yet. Names come from DNS lookups, which need administrator mode or reverse DNS.' });
  barList(el.querySelector('#services'), rep.services.slice(0, 12).map(s => ({
    label: `<span>${esc(s.name)}</span>`, tipTitle: esc(s.name), sub: `${s.proto} ${s.port}`, ...rowVals(s), extra: `${fmtNum(s.c)} connections`,
  })), listOpts);

  heatmap(el.querySelector('#heat'), rep.heatmap);

  // New things + alerts
  el.querySelector('#newapps').innerHTML = rep.newApps.length ? rep.newApps.map(a => `
    <a class="mini-row" href="#/app/${encodeURIComponent(a.key)}">${appIcon(a.key, 18)}<span class="trunc">${esc(a.label)}</span><span class="dim nowrap">${esc(fmtAgo(a.first))}</span></a>`).join('')
    : '<div class="empty">No new apps.</div>';
  el.querySelector('#newhosts').innerHTML = rep.newHosts.length ? rep.newHosts.map(h => `
    <div class="mini-row click" data-ip="${esc(h.ip)}"><span class="trunc" title="${esc(h.host || h.ip)}">${esc(h.host || h.ip)}<span class="sub">${esc([h.org, h.country].filter(Boolean).join(' · '))}</span></span><span class="dim nowrap">${esc(fmtAgo(h.first))}</span></div>`).join('')
    : '<div class="empty">No new servers.</div>';
  el.querySelectorAll('#newhosts [data-ip]').forEach(r => r.onclick = () => openHost(r.dataset.ip));
  el.querySelector('#alerts').innerHTML = rep.alerts.length ? rep.alerts.slice(0, 12).map(a => `
    <a class="mini-row" href="#/alerts">${sevBadge(a.severity)}<span class="trunc" title="${esc(a.detail)}">${esc(a.title)}</span><span class="dim nowrap">${esc(fmtAgo(a.time))}</span></a>`).join('')
    + (rep.alerts.length > 12 ? `<a class="mini-row" href="#/alerts">and ${rep.alerts.length - 12} more…</a>` : '')
    : '<div class="empty">No alerts. </div>';

  // Top servers table
  const hostRows = rep.hosts.slice(0, 50);
  el.querySelector('#hosts').innerHTML = `<table class="tbl compact"><thead><tr><th>Server</th><th>Organization</th><th>Location</th><th>Apps</th>
    <th class="num">↓ Received</th><th class="num">↑ Sent</th><th class="num">Connections</th><th class="num">Last seen</th></tr></thead><tbody>
    ${hostRows.map(h => `<tr class="click" data-ip="${esc(h.ip)}">
      <td><span class="trunc" style="display:block;max-width:240px" title="${esc(h.host || '')}">${esc(h.host || h.ip)}</span>${h.host ? `<span class="sub mono">${esc(h.ip)}</span>` : ''}</td>
      <td><span class="trunc" style="display:block;max-width:170px" title="${esc(h.org || '')}">${esc(h.svc || h.org || (h.kind === 'lan' ? 'Local network' : '—'))}</span></td>
      <td><div class="cell-app" style="max-width:170px;gap:6px">${h.cc ? `<span class="cc">${esc(h.cc)}</span>` : ''}<span class="trunc">${esc([h.city, h.country].filter(Boolean).join(', ') || (h.kind === 'lan' ? 'Your network' : ''))}</span></div></td>
      <td><span class="trunc" style="display:block;max-width:170px" title="${esc(h.apps.map(appName).join(', '))}">${esc(h.apps.map(appName).join(', '))}</span></td>
      <td class="num">${countMode ? '—' : fmtBytes(h.r)}</td><td class="num">${countMode ? '—' : fmtBytes(h.s)}</td><td class="num">${fmtNum(h.c)}</td>
      <td class="num dim">${h.l ? esc(fmtAgo(h.l)) : '—'}</td></tr>`).join('') || `<tr><td colspan="8" class="empty">Nothing recorded in this range.</td></tr>`}
    </tbody></table>`;
  el.querySelectorAll('#hosts tr[data-ip]').forEach(tr => tr.onclick = () => {
    const h = rep.hosts.find(x => x.ip === tr.dataset.ip);
    openHost(tr.dataset.ip, { fallback: h });
  });
}

function topAppsFor(cc) {
  const fl = (st.rep?.flows || []).filter(f => f.cc === cc).slice(0, 4);
  return fl.length ? 'Mostly: ' + fl.map(f => esc(f.appLabel)).join(', ') : '';
}

function countryTip(iso, name) {
  const c = st.countries?.get(iso);
  if (!c) return `<div class="tt-title">${esc(name)}</div><div class="tt-sub">No traffic in this period</div>`;
  const apps = (st.rep.flows || []).filter(f => f.cc === iso).slice(0, 5);
  return `<div class="tt-title"><span class="cc">${esc(iso)}</span> ${esc(c.name)}</div>
    <div class="tt-row"><i class="key down"></i><b>${esc(fmtBytes(c.r))}</b><span>Downloaded</span></div>
    <div class="tt-row"><i class="key up"></i><b>${esc(fmtBytes(c.s))}</b><span>Uploaded</span></div>
    <div class="tt-row"><b>${fmtNum(c.hosts)}</b><span>servers · ${fmtNum(c.c)} connections</span></div>
    ${apps.length ? `<div class="tt-foot">Top apps: ${apps.map(f => `${esc(f.appLabel)} (${esc(fmtBytes(f.v))})`).join(', ')}</div>` : ''}`;
}

function highlightCountry(cc) {
  // Jump to the matching row in the country list and flash it.
  const rows = [...st.el.querySelectorAll('#countries .bl-row')];
  const idx = (st.rep?.countries || []).slice(0, 40).findIndex(c => c.cc === cc);
  const row = rows[idx];
  if (!row) return;
  row.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  row.classList.add('flash');
  setTimeout(() => row.classList.remove('flash'), 1200);
}

function bucketLabel(ms) {
  if (ms >= 86_400_000) return 'day';
  if (ms >= 3_600_000) return ms === 3_600_000 ? 'hour' : `${ms / 3_600_000} hours`;
  return ms === 60_000 ? 'minute' : `${ms / 60_000} minutes`;
}
