// Search: find a domain, IP address, company, country or app anywhere in the recorded history.
import { api, action, live } from '../api.js';
import { esc, icon, appIcon, fmtBytes, fmtTime, debounce, toast, confirmBox } from '../util.js';
import { openHost, appName } from '../details.js';

let st = null;

const RANGES = [['1', '24 hours'], ['7', '7 days'], ['30', '30 days'], ['all', 'All history']];

export async function mount(el, { params, setTitle }) {
  setTitle('Search', 'Find a domain, IP address, company, country or app in everything recorded');
  st = { el, q: params.get('q') || '', range: params.get('range') || 'all', seq: 0 };
  el.innerHTML = `
    <div class="page-pad search-page">
      <div class="filters">
        <div class="search big">${icon('search', 16)}<input class="input" id="q" placeholder="Try youtube.com, 142.250, Amazon, Germany or chrome.exe" autocomplete="off" spellcheck="false"></div>
        <div class="seg-ctl" id="range">${RANGES.map(([k, l]) => `<button data-k="${k}">${l}</button>`).join('')}</div>
      </div>
      <div id="results"></div>
    </div>`;
  const q = el.querySelector('#q');
  q.value = st.q;
  q.focus();
  const range = el.querySelector('#range');
  const mark = () => range.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.range));
  mark();
  range.onclick = e => { const k = e.target.closest('button')?.dataset.k; if (k) { st.range = k; mark(); search(); } };
  q.oninput = debounce(() => { st.q = q.value.trim(); search(); }, 250);
  q.onkeydown = e => { if (e.key === 'Enter') { st.q = q.value.trim(); search(); } };
  await search();
}

export function update(arg, params) {
  if (!st) return;
  const q = params.get('q');
  if (q != null && q !== st.q) { st.q = q; st.el.querySelector('#q').value = q; search(); }
}

export function unmount() { st = null; }

async function search() {
  const box = st.el.querySelector('#results');
  history.replaceState(null, '', `#/search${st.q ? `?q=${encodeURIComponent(st.q)}${st.range !== 'all' ? `&range=${st.range}` : ''}` : ''}`);
  if (st.q.length < 2) {
    box.innerHTML = `<div class="card empty search-help">${icon('search', 22)}<p>Type at least two characters. Search looks through every server, company, country and app in your history: host names, IP addresses (or the start of one), company names, countries and cities, and app names, descriptions and publishers.</p></div>`;
    return;
  }
  const seq = ++st.seq;
  const to = Date.now(), from = st.range === 'all' ? 0 : to - +st.range * 86_400_000;
  box.classList.add('loading');
  const d = await api(`/api/search?q=${encodeURIComponent(st.q)}&from=${from}&to=${to}`).catch(e => ({ error: e.message }));
  if (!st || seq !== st.seq) return;
  box.classList.remove('loading');
  if (d.error) { box.innerHTML = `<div class="card">Search failed: ${esc(d.error)}</div>`; return; }
  st.d = d;
  render(d);
}

const vol = x => `<td class="num"><span class="v-d">↓ ${fmtBytes(x.r)}</span></td><td class="num"><span class="v-u">↑ ${fmtBytes(x.s)}</span></td>`;
const seen = x => `<td class="nowrap dim">${esc(fmtTime(x.f, true))} – ${esc(fmtTime(x.l, true))}</td>`;

function render(d) {
  const box = st.el.querySelector('#results');
  const n = d.servers.length + d.orgs.length + d.countries.length + d.apps.length;
  if (!n) {
    box.innerHTML = `<div class="card empty">Nothing in ${st.range === 'all' ? 'your history' : `the last ${RANGES.find(r => r[0] === st.range)[1]}`} matches “${esc(d.q)}”.</div>`;
    return;
  }
  let html = '';
  if (d.orgs.length) html += `<section class="card"><div class="card-h"><h2>${icon('network', 16)} Companies</h2><span class="sub">${d.orgs.length}</span></div>
    <table class="tbl compact"><thead><tr><th>Company</th><th class="num">Servers</th><th>Countries</th><th class="num">Received</th><th class="num">Sent</th><th></th></tr></thead><tbody>
    ${d.orgs.map((o, i) => `<tr><td><a href="#" data-org="${i}">${esc(o.org)}</a>${o.raw !== o.org ? ` <span class="dim">${esc(o.raw)}</span>` : ''}</td><td class="num">${o.hosts}</td>
      <td>${o.ccs.slice(0, 6).map(c => `<span class="cc">${esc(c)}</span>`).join(' ')}${o.ccs.length > 6 ? ` <span class="dim">+${o.ccs.length - 6}</span>` : ''}</td>${vol(o)}
      <td class="num nowrap"><button class="btn sm" data-watch-org="${i}" title="Alert me when an app connects to this company">${icon('eye', 13)} Watch</button> <button class="btn sm" data-ex-org="${i}" title="Stop counting and showing this company">${icon('eyeOff', 13)} Exclude</button></td></tr>`).join('')}
    </tbody></table></section>`;
  if (d.countries.length) html += `<section class="card"><div class="card-h"><h2>${icon('globe', 16)} Countries</h2><span class="sub">${d.countries.length}</span></div>
    <table class="tbl compact"><thead><tr><th>Country</th><th class="num">Servers</th><th class="num">Received</th><th class="num">Sent</th><th></th></tr></thead><tbody>
    ${d.countries.map((c, i) => `<tr><td><span class="cc">${esc(c.cc)}</span> <a href="#" data-cc="${i}">${esc(c.name)}</a></td><td class="num">${c.hosts}</td>${vol(c)}
      <td class="num nowrap"><button class="btn sm" data-watch-cc="${i}">${icon('eye', 13)} Watch</button> <button class="btn sm" data-ex-cc="${i}">${icon('eyeOff', 13)} Exclude</button></td></tr>`).join('')}
    </tbody></table></section>`;
  if (d.servers.length) html += `<section class="card" style="padding:0"><div class="card-h" style="padding:14px 16px 0"><h2>${icon('list', 16)} Servers</h2><span class="sub">${d.servers.length}${d.servers.length >= 300 ? ' (the busiest 300)' : ''}</span></div>
    <div class="tbl-wrap"><table class="tbl"><thead><tr><th>Server</th><th>Company</th><th>Location</th><th>Apps</th><th class="num">Received</th><th class="num">Sent</th><th>Seen</th></tr></thead><tbody>
    ${d.servers.map((x, i) => `<tr class="click" data-srv="${i}">
      <td class="cell-host">${x.thr ? `<span class="badge critical thr" title="On ${esc(x.thr)}">${icon('shieldAlert', 12)} Blocklisted</span>` : ''}<span class="trunc" style="display:block;max-width:260px">${esc(x.host || x.ip)}</span><span class="sub mono">${esc(x.ip)}</span></td>
      <td><span class="trunc" style="display:block;max-width:180px" title="${esc(x.rawOrg || '')}">${esc(x.org || x.svc || '—')}</span></td>
      <td class="nowrap">${x.cc ? `<span class="cc">${esc(x.cc)}</span> ` : ''}${esc(x.kind === 'lan' ? 'Local network' : [x.city, x.country].filter(Boolean).join(', ') || '—')}</td>
      <td><div class="app-stack">${x.apps.slice(0, 4).map(a => `<span title="${esc(appName(a))}">${appIcon(a, 16)}</span>`).join('')}${x.apps.length > 4 ? `<span class="dim">+${x.apps.length - 4}</span>` : ''}</div></td>
      ${vol(x)}${seen(x)}</tr>`).join('')}
    </tbody></table></div></section>`;
  if (d.apps.length) html += `<section class="card"><div class="card-h"><h2>${icon('apps', 16)} Apps</h2><span class="sub">${d.apps.length}</span></div>
    <table class="tbl compact"><thead><tr><th>App</th><th>Publisher</th><th class="num">Servers</th><th class="num">Received</th><th class="num">Sent</th><th>Seen</th></tr></thead><tbody>
    ${d.apps.map(a => `<tr class="click" data-app="${esc(a.key)}"><td><div class="cell-app">${appIcon(a.key, 18)}<span class="trunc">${esc(a.label)}</span> <span class="dim mono">${esc(a.key)}</span></div></td>
      <td class="dim">${esc(a.company || '')}</td><td class="num">${a.hosts}</td>${vol(a)}${seen(a)}</tr>`).join('')}
    </tbody></table></section>`;
  box.innerHTML = html;

  box.querySelectorAll('[data-org]').forEach(a => a.onclick = e => { e.preventDefault(); setQuery(d.orgs[+a.dataset.org].raw); });
  box.querySelectorAll('[data-cc]').forEach(a => a.onclick = e => { e.preventDefault(); setQuery(d.countries[+a.dataset.cc].cc); });
  box.querySelectorAll('tr[data-srv]').forEach(tr => tr.onclick = () => {
    const x = d.servers[+tr.dataset.srv];
    openHost(x.ip, { fallback: { ...x, org: x.rawOrg, svc: x.svc || x.org, ac: 0, pr: [] } });
  });
  box.querySelectorAll('tr[data-app]').forEach(tr => tr.onclick = () => { location.hash = `#/app/${encodeURIComponent(tr.dataset.app)}`; });
  box.querySelectorAll('[data-watch-org]').forEach(b => b.onclick = () => { const o = d.orgs[+b.dataset.watchOrg]; watch('org', o.raw, o.org); });
  box.querySelectorAll('[data-watch-cc]').forEach(b => b.onclick = () => { const c = d.countries[+b.dataset.watchCc]; watch('country', c.cc, c.name); });
  box.querySelectorAll('[data-ex-org]').forEach(b => b.onclick = () => { const o = d.orgs[+b.dataset.exOrg]; exclude('org', o.raw, o.org); });
  box.querySelectorAll('[data-ex-cc]').forEach(b => b.onclick = () => { const c = d.countries[+b.dataset.exCc]; exclude('country', c.cc, c.name); });
}

function setQuery(q) {
  st.q = q;
  st.el.querySelector('#q').value = q;
  search();
}

async function watch(kind, value, label) {
  const r = await action('watch', { kind, value, label });
  toast(r.message || (r.ok ? 'Watching' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
}

async function exclude(kind, value, label) {
  if (!await confirmBox(`Exclude ${label}?`, `Traffic with ${kind === 'org' ? 'this company’s servers' : 'servers in this country'} will no longer be counted, mapped, recorded or alerted on, and reports leave out what was recorded before. It is not blocked. Undo this in Settings → Exclusions.`, 'Exclude')) return;
  const r = await action('exclude', { kind, value, label });
  toast(r.message || (r.ok ? 'Excluded' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  if (r.ok) { live.poll(); search(); }
}
