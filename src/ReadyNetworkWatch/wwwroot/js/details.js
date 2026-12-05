// Shared host/app detail rendering: map tooltips and the side drawer.
import { api, action, live } from './api.js';
import { esc, icon, appIcon, fmtBytes, fmtRate, fmtAgo, fmtTime, fmtDur, fmtNum, placeLabel, sparkline, copyText, toast, confirmBox, chooseBox, sigBadge } from './util.js';

export function appName(key) {
  const a = live.apps.get(key);
  return a?.desc || a?.name || key;
}

const hostCache = new Map();   // ip → {t, data} for tooltip enrichment

export async function hostDetail(ip, maxAge = 1500) {
  const c = hostCache.get(ip);
  if (c && Date.now() - c.t < maxAge) return c.data;
  const data = await api(`/api/host?ip=${encodeURIComponent(ip)}`).catch(() => null);
  hostCache.set(ip, { t: Date.now(), data });
  return data;
}

const limited = () => live.meta.mode === 'polling';

/** Rich tooltip for a single endpoint. `extra` = detail payload (spark, per-app) when already fetched. */
export function hostTooltip(hst, extra) {
  if (!hst) return '';
  const now = live.now || Date.now();
  const rateNow = (hst.ru || 0) + (hst.rd || 0);
  const apps = (hst.apps || []).slice(0, 6);
  const ports = (hst.ports || []).slice(0, 6).join(', ');
  const title = hst.host || hst.ip;
  const vol = limited() && !(hst.s + hst.r)
    ? `<dt>Data</dt><dd class="dim">Run as administrator to measure</dd>`
    : `<dt>Downloaded</dt><dd><b>${fmtBytes(hst.r)}</b></dd><dt>Uploaded</dt><dd><b>${fmtBytes(hst.s)}</b></dd>`;
  const byApp = extra?.byApp?.length > 1
    ? `<ul class="tt-list">${extra.byApp.slice(0, 4).map(a => `<li><span>${esc(appName(a.app))}</span><span>${limited() && !(a.s + a.r) ? `${a.c} conn.` : fmtBytes(a.s + a.r)}</span></li>`).join('')}</ul>` : '';
  return `
    <div class="tt-title">${esc(title)}</div>
    <div class="tt-sub">${esc(hst.svc || hst.org || '')}${hst.cat && hst.cat !== 'Other' ? ` · ${esc(hst.cat)}` : ''}</div>
    <dl class="tt-grid">
      <dt>Location</dt><dd>${hst.cc ? `<span class="cc">${esc(hst.cc)}</span> ` : ''}${esc(placeLabel(hst))}${hst.region && hst.region !== hst.city ? `, ${esc(hst.region)}` : ''}</dd>
      <dt>IP address</dt><dd class="mono">${esc(hst.ip)}</dd>
      ${hst.org ? `<dt>Network</dt><dd>${esc(hst.org)}${hst.asn ? ` <span class="dim">AS${esc(hst.asn)}</span>` : ''}</dd>` : ''}
      ${vol}
      <dt>Right now</dt><dd>${rateNow > 0 ? `<b>${fmtRate(rateNow)}</b> <span class="dim">↓${fmtRate(hst.rd)} ↑${fmtRate(hst.ru)}</span>` : `<span class="dim">idle · last ${fmtAgo(hst.l, now)}</span>`}</dd>
      <dt>Connections</dt><dd>${fmtNum(hst.ac)} open · ${fmtNum(hst.c)} total</dd>
      <dt>Protocols</dt><dd>${esc((hst.pr || []).join(', '))}${ports ? ` · port ${esc(ports)}` : ''}</dd>
      <dt>First seen</dt><dd>${esc(fmtTime(hst.f, true))} <span class="dim">(${fmtDur(now - hst.f)} ago)</span></dd>
      <dt>Last active</dt><dd>${esc(fmtTime(hst.l, true))}</dd>
    </dl>
    <div class="tt-apps">${apps.map(a => `<span>${appIcon(a, 14)}${esc(appName(a))}</span>`).join('')}</div>
    ${byApp}
    ${extra?.spark ? `<div class="tt-spark">${sparkline(extra.spark, 300, 28)}<div class="tt-foot">Last 60 seconds</div></div>` : ''}
    ${hst.inb ? `<div class="tt-foot" style="color:var(--serious)">${icon('warn', 12)} Received an inbound connection</div>` : ''}
    ${hst.thr ? `<div class="tt-foot" style="color:var(--critical-text)">${icon('shieldAlert', 12)} On a blocklist: ${esc(hst.thr)}</div>` : ''}
    <div class="tt-foot">Click for details</div>`;
}

/** Tooltip for a historical (report) host record. */
export function histTooltip(hst) {
  return `
    <div class="tt-title">${esc(hst.host || hst.ip)}</div>
    <div class="tt-sub">${esc(hst.svc || hst.org || '')}${hst.cat && hst.cat !== 'Other' ? ` · ${esc(hst.cat)}` : ''}</div>
    <dl class="tt-grid">
      <dt>Location</dt><dd>${hst.cc ? `<span class="cc">${esc(hst.cc)}</span> ` : ''}${esc(placeLabel(hst))}</dd>
      <dt>IP address</dt><dd class="mono">${esc(hst.ip)}</dd>
      ${hst.org ? `<dt>Network</dt><dd>${esc(hst.org)}${hst.asn ? ` <span class="dim">AS${esc(hst.asn)}</span>` : ''}</dd>` : ''}
      <dt>Downloaded</dt><dd><b>${fmtBytes(hst.r)}</b></dd>
      <dt>Uploaded</dt><dd><b>${fmtBytes(hst.s)}</b></dd>
      <dt>Connections</dt><dd>${fmtNum(hst.c)}</dd>
      ${hst.f ? `<dt>First seen</dt><dd>${esc(fmtTime(hst.f, true))}</dd>` : ''}
      ${hst.l ? `<dt>Last seen</dt><dd>${esc(fmtTime(hst.l, true))}</dd>` : ''}
    </dl>
    <div class="tt-apps">${(hst.apps || []).slice(0, 6).map(a => `<span>${appIcon(a, 14)}${esc(appName(a))}</span>`).join('')}</div>`;
}

export function clusterTooltip(members, hist = false) {
  const total = members.reduce((s, m) => s + (m.data.s || 0) + (m.data.r || 0), 0);
  const rate = members.reduce((s, m) => s + (m.data.ru || 0) + (m.data.rd || 0), 0);
  const places = new Map();
  for (const m of members) { const k = placeLabel(m.data); places.set(k, (places.get(k) || 0) + 1); }
  const top = [...members].sort((a, b) => (b.data.s + b.data.r) - (a.data.s + a.data.r)).slice(0, 7);
  const where = [...places.entries()].sort((a, b) => b[1] - a[1]).slice(0, 3).map(([k, n]) => `${esc(k)}${places.size > 1 ? ` (${n})` : ''}`).join(' · ');
  return `
    <div class="tt-title">${members.length} endpoints</div>
    <div class="tt-sub">${where}</div>
    ${!total && limited() && !hist
      ? `<div class="tt-row"><b>${fmtNum(members.reduce((s, m) => s + (m.data.ac || 0), 0))}</b><span>open connections</span></div>`
      : `<div class="tt-row"><b>${fmtBytes(total)}</b><span>total data</span>${!hist && rate > 0 ? `<b style="margin-left:8px">${fmtRate(rate)}</b><span>now</span>` : ''}</div>`}
    <ul class="tt-list">${top.map(m => `<li><span>${esc(m.data.host || m.data.ip)}</span><span>${!total && limited() && !hist ? esc((m.data.apps || []).map(appName)[0] || '') : fmtBytes((m.data.s || 0) + (m.data.r || 0))}</span></li>`).join('')}</ul>
    ${members.length > top.length ? `<div class="tt-foot">+ ${members.length - top.length} more</div>` : ''}
    <div class="tt-foot">Click to zoom in${members.length > 1 ? ' or fan out' : ''}</div>`;
}

// ---------------------------------------------------------------- drawer

const drawer = () => document.getElementById('drawer');
export function closeDrawer() { drawer().classList.remove('open'); drawer().dataset.ip = ''; }
document.addEventListener('keydown', e => { if (e.key === 'Escape') closeDrawer(); });

export async function openHost(ip, opts = {}) {
  const d = drawer();
  d.dataset.ip = ip;
  d.classList.add('open');
  const render = async () => {
    if (d.dataset.ip !== ip) return;
    const det = await hostDetail(ip, 0);
    const hst = det?.host || live.hosts.get(ip) || opts.fallback;
    if (!hst) { d.innerHTML = `<div class="drawer-h"><h3>${esc(ip)}</h3></div><div class="drawer-b"><p class="muted">No live data for this address in the current session.</p></div>`; return; }
    const now = live.now || Date.now();
    d.innerHTML = `
      <div class="drawer-h">
        <div style="flex:1;min-width:0">
          <h3>${esc(hst.host || hst.ip)}</h3>
          <div class="sub">${esc(hst.svc || hst.org || '')}${hst.cat ? ` · ${esc(hst.cat)}` : ''}</div>
        </div>
        <button class="btn icon ghost" data-a="close" title="Close (Esc)">${icon('x')}</button>
      </div>
      <div class="drawer-b">
        ${hst.thr ? `<div class="threat-note">${icon('shieldAlert', 18)}<div><b>This server is on a blocklist: ${esc(hst.thr)}</b>
          <span>Lists like this name servers used for spam, malware or attacks. If you don't recognise the app talking to it, block the IP or the app. Lists can be wrong; you can turn them off on the <a href="#/threats">Threat lists</a> page.</span></div></div>` : ''}
        <div class="mini-tiles">
          <div><span><i class="k down"></i>Downloaded</span><b>${limited() && !hst.r ? '—' : fmtBytes(hst.r)}</b></div>
          <div><span><i class="k up"></i>Uploaded</span><b>${limited() && !hst.s ? '—' : fmtBytes(hst.s)}</b></div>
          <div><span>Speed now</span><b>${fmtRate((hst.ru || 0) + (hst.rd || 0))}</b></div>
          <div><span>Connections</span><b>${fmtNum(hst.ac)} <small class="dim">/ ${fmtNum(hst.c)}</small></b></div>
        </div>
        ${det?.spark ? `<div>${sparkline(det.spark, 400, 40)}<div class="dim" style="font-size:11px">Throughput, last 60 seconds</div></div>` : ''}
        <div><h4>Where</h4><dl class="kv">
          <dt>Location</dt><dd>${hst.cc ? `<span class="cc">${esc(hst.cc)}</span> ` : ''}${esc(placeLabel(hst))}${hst.region && hst.region !== hst.city ? `, ${esc(hst.region)}` : ''}</dd>
          <dt>IP address</dt><dd class="mono">${esc(hst.ip)}</dd>
          <dt>Hostname</dt><dd>${esc(hst.host || '—')}${hst.hs ? ` <span class="dim">(${hst.hs === 'dns' ? 'from DNS lookup' : hst.hs === 'ptr' ? 'reverse DNS' : esc(hst.hs)})</span>` : ''}</dd>
          <dt>Network (ASN)</dt><dd>${esc(hst.org || '—')}${hst.asn ? ` · AS${esc(hst.asn)}` : ''}</dd>
          <dt>Category</dt><dd>${esc(hst.cat || 'Other')}</dd>
          <dt>Coordinates</dt><dd>${hst.lat != null ? `${(+hst.lat).toFixed(2)}, ${(+hst.lon).toFixed(2)} <span class="dim">(approximate, city level)</span>` : '—'}</dd>
        </dl></div>
        <div><h4>When</h4><dl class="kv">
          <dt>First seen</dt><dd>${esc(fmtTime(hst.f, true))} (${fmtAgo(hst.f, now)})</dd>
          <dt>Last active</dt><dd>${esc(fmtTime(hst.l, true))} (${fmtAgo(hst.l, now)})</dd>
          <dt>Protocols</dt><dd>${esc((hst.pr || []).join(', ') || '—')}</dd>
          ${det?.retransmits ? `<dt>Retransmits</dt><dd>${fmtNum(det.retransmits)} <span class="dim">(packet loss / congestion)</span></dd>` : ''}
          ${hst.inb ? `<dt>Direction</dt><dd style="color:var(--serious)">${icon('warn', 13)} This host connected <b>to</b> your computer</dd>` : ''}
        </dl></div>
        ${det?.byApp?.length ? `<div><h4>Apps talking to it</h4><table class="tbl compact"><tbody>${det.byApp.map(a => `<tr class="click" data-app="${esc(a.app)}"><td><div class="cell-app">${appIcon(a.app, 18)}<span class="trunc">${esc(appName(a.app))}</span></div></td><td class="num">${limited() && !(a.s + a.r) ? '—' : fmtBytes(a.s + a.r)}</td><td class="num dim">${fmtNum(a.c)} conn</td></tr>`).join('')}</tbody></table></div>` : ''}
        ${det?.byPort?.length ? `<div><h4>Services</h4><table class="tbl compact"><tbody>${det.byPort.map(p => `<tr><td>${esc(p.svc)}</td><td class="dim">${esc(p.proto)} ${esc(p.port)}</td><td class="num">${limited() && !(p.s + p.r) ? '—' : fmtBytes(p.s + p.r)}</td></tr>`).join('')}</tbody></table></div>` : ''}
        <div class="actions">
          ${hst.lat != null ? `<button class="btn" data-a="map">${icon('pin')} Show on map</button>` : ''}
          <button class="btn" data-a="copy">${icon('copy')} Copy IP</button>
          <button class="btn" data-a="whois">${icon('external')} Look up owner</button>
          <button class="btn" data-a="exclude" title="Stop counting and showing traffic with this server">${icon('eyeOff')} Exclude…</button>
          ${hst.kind === 'public' && (hst.org || hst.cc) ? `<button class="btn" data-a="watch" title="Get an alert when an app connects to this company or country">${icon('eye')} Watch…</button>` : ''}
          <button class="btn" data-a="block">${icon('block')} Block this IP</button>
        </div>
        <p class="dim" style="font-size:11.5px;margin:0">Locations come from an offline database and are approximate. Large providers (Google, Cloudflare, Amazon) serve from many places, so the city shown may be a regional hub.</p>
      </div>`;
    d.querySelector('[data-a=close]').onclick = closeDrawer;
    d.querySelector('[data-a=copy]').onclick = () => copyText(hst.ip);
    d.querySelector('[data-a=whois]').onclick = () => openExternal(`https://bgp.he.net/ip/${encodeURIComponent(hst.ip)}`);
    d.querySelector('[data-a=map]')?.addEventListener('click', () => { location.hash = `#/map?ip=${encodeURIComponent(hst.ip)}`; });
    d.querySelector('[data-a=exclude]').onclick = async () => { if (await excludeHost(hst)) closeDrawer(); };
    d.querySelector('[data-a=watch]')?.addEventListener('click', () => watchHost(hst));
    d.querySelector('[data-a=block]').onclick = async () => {
      if (!await confirmBox(`Block ${hst.ip}?`, `Adds Windows Firewall rules that block all traffic to and from ${hst.host || hst.ip}. You can remove them later in Settings → Firewall rules.`, 'Block', true)) return;
      const r = await action('blockIp', { ip: hst.ip });
      toast(r.message || (r.ok ? 'Blocked' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
    };
    d.querySelectorAll('tr[data-app]').forEach(tr => tr.onclick = () => { closeDrawer(); location.hash = `#/app/${encodeURIComponent(tr.dataset.app)}`; });
  };
  await render();
  clearInterval(d._timer);
  d._timer = setInterval(() => { if (d.classList.contains('open') && d.dataset.ip === ip) render(); else clearInterval(d._timer); }, 3000);
}

/**
 * Asks whether to exclude a server by its address or by its name (which also covers its subdomains and every
 * address it moves to), then adds the rule. Resolves true when something was excluded.
 */
export async function excludeHost(hst) {
  // Reverse-DNS names describe the provider's machine (like 1-2-3-4.cdn.net), not what the app asked for.
  const name = hst.host && hst.hs !== 'ptr' ? hst.host : null;
  const choices = [{ value: 'ip', label: `This address (${hst.ip})`, primary: !name }];
  if (name) choices.push({ value: 'host', label: `${name} (any address)`, primary: true });
  if (hst.kind === 'public' && hst.org) choices.push({ value: 'org', label: `Everything from ${hst.org}` });
  if (hst.kind === 'public' && hst.cc) choices.push({ value: 'country', label: `Everything in ${hst.country || hst.cc}` });
  const kind = await chooseBox(`Exclude ${name || hst.ip}?`,
    'Its traffic will no longer be counted, mapped, recorded or alerted on, and reports leave out what was recorded before. It is not blocked. Undo this in Settings → Exclusions.'
    + (name ? ` Excluding the name also covers its subdomains and any address it moves to.` : '')
    + (hst.org || hst.cc ? ' A company or country covers every server it owns or that is located there.' : ''), choices);
  if (!kind) return false;
  const value = { ip: hst.ip, host: name, org: hst.org, country: hst.cc }[kind];
  const label = { org: hst.org, country: hst.country || hst.cc }[kind] || hst.host || '';
  const r = await action('exclude', { kind, value, label });
  toast(r.message || (r.ok ? 'Excluded' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  if (r.ok) live.poll();
  return !!r.ok;
}

/** Adds the server's company or country to the watch list (an alert whenever an app connects to it). */
export async function watchHost(hst) {
  const choices = [];
  if (hst.org) choices.push({ value: 'org', label: `${hst.org} (the company)`, primary: true });
  if (hst.cc) choices.push({ value: 'country', label: `${hst.country || hst.cc} (the country)`, primary: !hst.org });
  const kind = await chooseBox('Alert me about connections to…',
    'You will get an alert, at most once an hour per app, whenever an app connects to a server of this company or in this country. Manage the list in Settings → Watch list.', choices);
  if (!kind) return false;
  const r = await action('watch', kind === 'org' ? { kind, value: hst.org, label: hst.org } : { kind, value: hst.cc, label: hst.country || hst.cc });
  toast(r.message || (r.ok ? 'Watching' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  return !!r.ok;
}

export function openExternal(url) {
  if (window.chrome?.webview) window.chrome.webview.postMessage({ cmd: 'openUrl', url });
  else window.open(url, '_blank', 'noopener');
}

export function appSummaryHtml(a) {
  return `${appIcon(a.key, 18)}<span class="trunc">${esc(a.desc || a.name || a.key)}</span>${sigBadge(a.sig, a.pub)}`;
}
