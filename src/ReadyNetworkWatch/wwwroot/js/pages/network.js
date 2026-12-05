// Network: speed tests (internet, Wi-Fi/Ethernet to the router, PC to PC), the PC's network adapters,
// this month's data usage against an optional allowance, and traffic split by network (Wi-Fi by name, Ethernet, VPN).
import { api, live, pc, isRemote, pcLabel } from '../api.js';
import { esc, icon, fmtBytes, fmtDec, fmtBits, fmtTime, netIcon, toast, cssVar } from '../util.js';
import { barList, columns } from '../charts.js';
import { openExternal } from '../details.js';
import { speed, consentDialog, resultRow, latest, progressHtml } from '../speedtest.js';

let st = null;

const RANGES = [['today', 'Today'], ['week', '7 days'], ['month', '30 days']];

export async function mount(el, { setTitle }) {
  setTitle('Network', 'Speed tests, your connections, data usage and traffic by network');
  st = { el, range: 'week', testsKey: '', nets: null };
  el.innerHTML = `
    <div class="page-pad network">
      <div class="tiles" id="tiles"></div>
      <section class="card" id="sec-speed">
        <div class="card-h"><h2>${icon('gauge', 16)} Speed test</h2><span class="sub" id="st-sub"></span><span class="grow"></span><span class="muted" id="st-quota"></span></div>
        <div class="st-grid">
          <div class="st-tests" id="st-tests"></div>
          <div class="st-side"><div id="st-live"></div><h4 class="st-h4">Latest results</h4><div id="st-latest"></div></div>
        </div>
      </section>
      <section class="card">
        <div class="card-h"><h2>${icon('network', 16)} Your connections</h2><span class="sub">network adapters that are up</span></div>
        <div class="adapters" id="adapters"></div>
      </section>
      <div class="grid2">
        <section class="card" id="sec-usage">
          <div class="card-h"><h2>${icon('pie', 16)} Data used this month</h2><span class="sub" id="u-sub"></span><span class="grow"></span>
            <a class="btn sm ghost" href="#/settings?focus=usage">${icon('sliders', 13)} Allowance</a></div>
          <div id="u-chart"></div>
          <p class="dim note">Internet traffic only (to and from public addresses), counted as providers do: 1 GB = 1000 MB.</p>
        </section>
        <section class="card">
          <div class="card-h"><h2>${icon('wifi', 16)} Traffic by network</h2><span class="grow"></span>
            <div class="seg-ctl" id="range">${RANGES.map(([k, l]) => `<button data-k="${k}">${l}</button>`).join('')}</div></div>
          <div id="nets"></div>
          <h4 class="st-h4" style="margin-top:16px">Per day, last 30 days</h4>
          <div id="nets-chart"></div>
        </section>
      </div>
      <section class="card">
        <div class="card-h"><h2>${icon('clock', 16)} Speed test history</h2><span class="sub">the last 60 tests</span></div>
        <div id="st-history"></div>
      </section>
    </div>`;
  const range = el.querySelector('#range');
  const mark = () => range.querySelectorAll('button').forEach(b => b.classList.toggle('on', b.dataset.k === st.range));
  mark();
  range.onclick = e => { const k = e.target.closest('button')?.dataset.k; if (k) { st.range = k; mark(); renderNets(); } };

  renderUsage();
  st.unsubLive = live.subscribe(() => { if (st && live.usage !== st.usage) renderUsage(); });
  st.unsubSpeed = speed.subscribe(s => st && renderSpeed(s));
  await loadNets();
  st.netTimer = setInterval(loadNets, 60_000);
  st.ro = new ResizeObserver(() => { if (!st) return; renderUsage(true); renderNetsChart(); });
  st.ro.observe(el.querySelector('#u-chart'));
}

export function unmount() {
  st?.unsubLive?.(); st?.unsubSpeed?.(); clearInterval(st?.netTimer); st?.ro?.disconnect();
  st = null;
}

// ---------------------------------------------------------------- monthly usage

function renderUsage(force = false) {
  const u = live.usage;
  if (!force && u === st.usage) return;
  st.usage = u;
  const tiles = st.el.querySelector('#tiles');
  if (!u) { tiles.innerHTML = `<div class="tile"><div class="label">${icon('pie', 14)} This month</div><div class="value dim">…</div></div>`; return; }
  const end = new Date(u.end), start = new Date(u.start);
  // Paired PCs share the internet connection: the total and the allowance count them all.
  const others = u.others?.length ? u.others : null;
  const total = others ? u.all : u.used;
  const projected = others ? u.allProjected : u.projected;
  const pct = u.cap ? total / u.cap : 0;
  const cls = u.cap && pct >= 1 ? 'crit' : u.cap && pct >= 0.8 ? 'warn' : '';
  const today = u.days.find(([t]) => new Date(t).toDateString() === new Date().toDateString())?.[1] || 0;
  const nets = (st.nets?.month || []).length;
  tiles.innerHTML = `
    <div class="tile hero"><div class="label">${icon('pie', 14)} Used this month${others ? ' · all PCs' : isRemote() ? ` · ${esc(pcLabel())}` : ''}</div>
      <div class="value">${fmtDec(total)}${u.cap ? `<small class="dim" style="font-size:15px;font-weight:500"> of ${fmtDec(u.cap)}</small>` : ''}</div>
      ${u.cap ? `<div class="usage-bar ${cls}"><i style="width:${Math.min(100, pct * 100)}%"></i></div>` : ''}
      <div class="hint">${u.cap ? `${Math.round(pct * 100)}% of your allowance · ` : 'No allowance set · '}resets ${end.toLocaleDateString(undefined, { month: 'short', day: 'numeric' })}</div>
      ${others ? `<div class="u-pcs">${[{ name: `${pc.selfName || 'This PC'} (this PC)`, used: u.used, online: true }, ...others].map(o => `
        <span title="${o.online ? '' : 'Offline: as last reported'}"><i class="pc-dot ${o.online ? 'on' : 'off'}"></i>${esc(o.name)} <b>${fmtDec(o.used)}</b></span>`).join('')}</div>` : ''}</div>
    <div class="tile"><div class="label">${icon('chart', 14)} On track for</div><div class="value">${projected ? fmtDec(projected) : '—'}</div>
      <div class="hint">${projected ? `by ${end.toLocaleDateString(undefined, { month: 'short', day: 'numeric' })}${u.cap && projected > u.cap ? ' · over your allowance' : ''}` : 'after the first day of the month'}</div></div>
    <div class="tile"><div class="label">${icon('clock', 14)} Today</div><div class="value">${fmtDec(today)}</div><div class="hint">${u.daysLeft} day${u.daysLeft === 1 ? '' : 's'} left in this month</div></div>
    <div class="tile"><div class="label">${icon('wifi', 14)} Networks</div><div class="value">${nets || '—'}</div><div class="hint">used in the last 30 days</div></div>`;
  st.el.querySelector('#u-sub').textContent = `${start.toLocaleDateString(undefined, { month: 'short', day: 'numeric' })} – ${new Date(u.end - 86_400_000).toLocaleDateString(undefined, { month: 'short', day: 'numeric' })}`
    + (others ? ` · days: ${pc.selfName || 'this PC'} only` : '');
  const todayIdx = u.days.findIndex(([t]) => new Date(t).toDateString() === new Date().toDateString());
  columns(st.el.querySelector('#u-chart'), u.days.map(([t, b]) => ({
    t, label: String(new Date(t).getDate()), tip: new Date(t).toLocaleDateString(undefined, { weekday: 'long', month: 'long', day: 'numeric' }), parts: { v: b },
  })), {
    series: [{ key: 'v', label: 'used that day', color: cssVar('--series-1') }], fmt: fmtDec, height: 190, mark: todayIdx >= 0 ? todayIdx : undefined,
    ref: u.cap ? { value: u.cap / u.days.length, label: `Daily budget ${fmtDec(u.cap / u.days.length)}` } : null,
    empty: 'No internet traffic recorded this month yet.',
  });
}

// ---------------------------------------------------------------- traffic by network

async function loadNets() {
  const d = await api('/api/network').catch(() => null);
  if (!st || !d) return;
  st.nets = d;
  renderNets();
  renderNetsChart();
  renderUsage(true);
}

const netLabel = n => `${netIcon(n.kind, 14)} ${esc(n.name)} <span class="dim">${esc(n.kindLabel)}</span>`;

function renderNets() {
  const rows = st.nets?.[st.range] || [];
  barList(st.el.querySelector('#nets'), rows.map(n => ({
    label: netLabel(n), tipTitle: esc(`${n.name} (${n.kindLabel})`), down: n.r, up: n.s, key: n.key,
  })), { empty: 'Nothing recorded in this range yet. Traffic is split by network from version 1.3 on.' });
}

/** Colours follow each network, in the order it was first used, so they don't change with the range. */
function netColors(daily) {
  const order = [];
  for (const x of daily) if (!order.includes(x.net)) order.push(x.net);
  const map = new Map();
  order.forEach((k, i) => map.set(k, i < 7 ? cssVar(`--series-${i + 1}`) : cssVar('--neutral')));
  return { order, map };
}

function renderNetsChart() {
  const el = st.el.querySelector('#nets-chart');
  const daily = st.nets?.daily || [];
  const { order, map } = netColors(daily);
  const keyOf = k => order.indexOf(k) < 7 ? k : '__other';
  const series = order.slice(0, 7).map(k => {
    const [kind, ...rest] = k.split('|');
    return { key: k, label: `${rest.join('|')} (${({ wifi: 'Wi-Fi', ethernet: 'Ethernet', vpn: 'VPN', cellular: 'Mobile' })[kind] || kind})`, color: map.get(k) };
  });
  if (order.length > 7) series.push({ key: '__other', label: 'Other networks', color: cssVar('--neutral') });
  const days = [];
  const t0 = new Date(); t0.setHours(0, 0, 0, 0);
  for (let i = 29; i >= 0; i--) { const d = new Date(t0); d.setDate(d.getDate() - i); days.push({ t: d.getTime(), parts: {} }); }
  const byT = new Map(days.map(d => [d.t, d]));
  for (const x of daily) {
    const d = byT.get(x.d); if (!d) continue;
    const k = keyOf(x.net);
    d.parts[k] = (d.parts[k] || 0) + x.b;
  }
  columns(el, days.map(d => ({
    t: d.t, parts: d.parts, label: new Date(d.t).toLocaleDateString(undefined, { month: 'short', day: 'numeric' }),
    tip: new Date(d.t).toLocaleDateString(undefined, { weekday: 'long', month: 'long', day: 'numeric' }),
  })), { series, height: 170, empty: 'Nothing recorded per network yet.' });
}

// ---------------------------------------------------------------- speed tests

function renderSpeed(s) {
  const el = st.el;
  el.querySelector('#st-sub').textContent = s.demo ? 'demo mode: results are simulated' : '';
  el.querySelector('#st-quota').textContent = `${s.internetToday} of ${s.internetLimit} internet tests used in the last 24 hours`;

  // The test cards hold inputs, so they are only redrawn when something they show changes.
  const usable = s.adapters.filter(a => a.ipv4?.length || a.ipv6?.length);
  // Paired PCs that can be tested without typing a code (only from this PC's own view).
  const peers = isRemote() ? [] : pc.devices.filter(d => d.online && !d.revoked).map(d => ({ id: d.id, name: d.name }));
  const key = JSON.stringify([s.running, s.consent, s.receiver, usable.map(a => [a.id, a.name, a.network]), peers]);
  if (key !== st.testsKey) { st.testsKey = key; renderTests(s, usable, peers); }

  const cur = s.current;
  el.querySelector('#st-live').innerHTML = cur
    ? progressHtml(cur) + (s.running ? `<div class="st-actions"><button class="btn sm" id="st-cancel">${icon('x', 13)} Stop</button></div>` : '')
    : `<div class="st-idle">${icon('gauge', 30)}<span>Run a test to see live results here.</span></div>`;
  el.querySelector('#st-cancel')?.addEventListener('click', () => speed.cancel());
  const now = Date.now();
  const last = latest(s.history).slice(0, 5);
  el.querySelector('#st-latest').innerHTML = last.length ? last.map(r => resultRow(r, now)).join('') : '<div class="empty">No tests yet.</div>';
  el.querySelector('#st-history').innerHTML = s.history.length ? s.history.map(r => resultRow(r, now)).join('') : '<div class="empty">No tests yet.</div>';
  renderAdapters(s.adapters);
}

function renderTests(s, usable, peers = []) {
  const box = st.el.querySelector('#st-tests');
  const keep = { peer: box.querySelector('#st-peer')?.value || '', code: box.querySelector('#st-code')?.value || '', ad: box.querySelector('#st-ad')?.value || '' };
  const rx = s.receiver?.on ? s.receiver : null;
  const dis = s.running ? 'disabled' : '';
  box.innerHTML = `
    <div class="st-test">
      <div class="st-t-h">${icon('globe', 16)}<b>Internet</b><span class="dim">about 25 seconds</span></div>
      <p>Download and upload speed, and latency idle and under load, to a nearby Measurement Lab server.${s.consent ? '' : ' Asks first, because M-Lab publishes results with your public IP address.'}</p>
      <div class="st-t-a">
        <select class="input" id="st-ad" title="Which connection to test"><option value="">Default connection</option>${usable.map(a => `<option value="${esc(a.id)}">${esc(a.name)}${a.network ? ` · ${esc(a.network)}` : ''}</option>`).join('')}</select>
        <button class="btn primary" data-run="internet" ${dis}>${icon('play', 13)} Run</button>
      </div>
    </div>
    <div class="st-test">
      <div class="st-t-h">${icon('wifi', 16)}<b>Wi-Fi and Ethernet</b><span class="dim">a few seconds each</span></div>
      <p>Latency, jitter and packet loss from this PC to your router on each Wi-Fi and Ethernet connection, with link speed and Wi-Fi signal. Nothing leaves your network.</p>
      <div class="st-t-a"><button class="btn primary" data-run="local" ${dis}>${icon('play', 13)} Run</button></div>
    </div>
    <div class="st-test">
      <div class="st-t-h">${icon('pc', 16)}<b>To another PC</b><span class="dim">about 15 seconds</span></div>
      <p>Real transfer speed across your network to another PC running Ready Network Watch.${peers.length ? ' Paired PCs need no code.' : ''} On another PC, open this page and choose <b>Let another PC test this one</b> to get a code.</p>
      ${peers.length ? `<div class="st-t-a st-peers">${peers.map(p => `<button class="btn primary" data-device="${esc(p.id)}" ${dis}>${icon('play', 13)} To ${esc(p.name)}</button>`).join('')}</div>` : ''}
      <div class="st-t-a">
        <input class="input" id="st-peer" style="width:150px" placeholder="PC name or IP" autocomplete="off" value="${esc(keep.peer)}">
        <input class="input" id="st-code" style="width:84px" placeholder="Code" maxlength="7" inputmode="numeric" autocomplete="off" value="${esc(keep.code)}">
        <button class="btn primary" data-run="peer" ${dis}>${icon('play', 13)} Run</button>
      </div>
      <div class="st-rx">${rx
        ? `<div class="st-rx-on">${icon('pc', 15)}<div><b>Waiting for a test: code <span class="mono">${esc(rx.code.slice(0, 3))} ${esc(rx.code.slice(3))}</span></b>
            <span>On the other PC enter ${rx.ips?.length ? rx.ips.map(i => `<span class="mono">${esc(i)}</span>`).join(' or ') : 'this PC’s name'} and this code. Stops at ${esc(fmtTime(rx.until))}.</span>
            ${rx.firewall ? `<span class="dim">${esc(rx.firewall)}</span>` : ''}</div>
            <button class="btn sm" data-rx="off">Stop</button></div>`
        : `<button class="btn sm" data-rx="on">${icon('pc', 13)} Let another PC test this one</button>`}</div>
    </div>`;
  if (keep.ad) box.querySelector('#st-ad').value = keep.ad;
  box.querySelectorAll('[data-run]').forEach(b => b.onclick = () => run(b.dataset.run));
  box.querySelectorAll('[data-device]').forEach(b => b.onclick = () => run('peer', b.dataset.device));
  box.querySelector('#st-code').addEventListener('keydown', e => { if (e.key === 'Enter') run('peer'); });
  box.querySelector('[data-rx]')?.addEventListener('click', async e => {
    const on = e.currentTarget.dataset.rx === 'on';
    const r = await speed.receiver(on);
    if (r.message) toast(r.message, r.ok ? 'ok' : 'error', 6000);
  });
}

async function run(kind, device) {
  const box = st.el.querySelector('#st-tests');
  const opts = {};
  if (kind === 'internet') opts.adapter = box.querySelector('#st-ad').value;
  if (kind === 'peer' && device) opts.device = device;
  else if (kind === 'peer') { opts.peer = box.querySelector('#st-peer').value.trim(); opts.code = box.querySelector('#st-code').value.replace(/\D/g, ''); }
  let r = await speed.start(kind, opts);
  if (r.consent) {
    if (!await consentDialog()) return;
    await speed.consent(true);
    r = await speed.start(kind, opts);
  }
  if (r && !r.ok && r.message) toast(r.message, 'error', 7000);
}

// ---------------------------------------------------------------- adapters

function signalBars(q) {
  const n = q >= 80 ? 4 : q >= 55 ? 3 : q >= 30 ? 2 : q > 0 ? 1 : 0;
  return `<span class="sig" title="Signal ${q}%">${[1, 2, 3, 4].map(i => `<i class="${i <= n ? 'on' : ''}"></i>`).join('')}</span>`;
}

function renderAdapters(list) {
  const box = st.el.querySelector('#adapters');
  const key = JSON.stringify(list);
  if (key === st.adaptersKey) return;
  st.adaptersKey = key;
  if (!list.length) { box.innerHTML = '<div class="empty">No network adapter is connected.</div>'; return; }
  box.innerHTML = list.map(a => {
    const w = a.wifi;
    const title = a.network || w?.ssid || a.name;
    const lines = [];
    if (w && w.access === 'denied') {
      lines.push(`<div class="ad-warn">${icon('info', 13)}<span>Windows hides Wi-Fi names and signal from apps while location access is off. <a href="#" data-loc>Location settings</a></span></div>`);
    } else if (w) {
      lines.push(`<div>${signalBars(w.signal)} <b>${w.signal}%</b>${w.rssi ? ` <span class="dim">(${w.rssi} dBm)</span>` : ''}${w.phy ? ` · ${esc(w.phy)}` : ''}${w.band ? ` · ${esc(w.band)}` : ''}${w.channel ? ` · channel ${w.channel}` : ''}</div>`);
      if (w.rx || w.tx) lines.push(`<div><span class="dim">Link</span> ${fmtBits(w.rx)} receive · ${fmtBits(w.tx)} send</div>`);
    } else if (a.link) lines.push(`<div><span class="dim">Link</span> ${fmtBits(a.link)}</div>`);
    const addr = [...(a.ipv4 || []), ...(a.ipv6 || [])].slice(0, 2);
    // One address per line: an IPv6 address is too long to share a line in a narrow card.
    const kv = (label, list) => `<div class="ad-kv"><span class="dim">${label}</span><span class="mono">${list.map(x => `<span>${esc(x)}</span>`).join('')}</span></div>`;
    if (addr.length) lines.push(kv('Address', addr));
    if (a.gateway) lines.push(kv('Router', [a.gateway]));
    if (a.dns?.length) lines.push(kv('DNS', a.dns.slice(0, 2)));
    return `<div class="adapter">
      <div class="ad-h">${netIcon(a.kind, 18)}<div><b>${esc(title)}</b><span class="dim">${esc(a.kindLabel)}${title !== a.name && a.name !== a.kindLabel ? ` · ${esc(a.name)}` : ''}</span></div></div>
      <div class="ad-d dim" title="${esc(a.desc)}">${esc(a.desc)}</div>
      ${lines.join('')}
    </div>`;
  }).join('');
  box.querySelectorAll('[data-loc]').forEach(x => x.onclick = e => { e.preventDefault(); openExternal('ms-settings:privacy-location'); });
}
