// Settings: capture mode, location, geolocation database, alerts, widget, appearance, data & privacy, updates.
import { REPO, api, post, action, getSettings, saveSettings, getMeta, live, inHost, pc, isRemote, remoteInfo, pcLabel, selectPc } from '../api.js';
import { esc, icon, fmtBytes, fmtDec, fmtTime, fmtAgo, fmtNum, toast, confirmBox, h } from '../util.js';
import { openExternal } from '../details.js';
import { addPcDialog, renamePc, removePc, refreshPcs } from '../pcs.js';

let st = null;

const sw = (id, on) => `<label class="switch"><input type="checkbox" id="${id}" ${on ? 'checked' : ''}><span></span></label>`;
const row = (title, desc, ctl, id = '') => `<div class="set-row" ${id ? `id="${id}"` : ''}><div><div class="t">${title}</div>${desc ? `<div class="d">${desc}</div>` : ''}</div><div class="ctl">${ctl}</div></div>`;
const THEMES = [['dark', 'Dark'], ['dark-grey', 'Dark grey'], ['medium-grey', 'Medium grey'], ['light-grey', 'Light grey'], ['light', 'Light'], ['system', 'Match Windows (dark or light)']];
const seg = (id, opts, val) => `<div class="seg-ctl" id="${id}">${opts.map(([k, l]) => `<button data-k="${k}" class="${k === val ? 'on' : ''}">${l}</button>`).join('')}</div>`;

export async function mount(el, { params, setTitle }) {
  setTitle('Settings', 'How Ready Network Watch captures, stores and shows your traffic');
  st = { el, focus: params.get('focus') };
  await render();
  if (st.focus) focusSection(st.focus);
}

export function update(arg, params) {
  if (params.get('focus')) focusSection(params.get('focus'));
}

export function unmount() { clearInterval(st?.geoTimer); clearInterval(st?.pcsTimer); clearTimeout(st?.thrTimer); clearTimeout(st?.updTimer); st?.unsub?.(); st = null; }

// ---------------------------------------------------------------- countries and companies for the watch and exclusion forms

const regionNames = (() => { try { return new Intl.DisplayNames(['en'], { type: 'region' }); } catch { return null; } })();
export function countryName(cc) { try { return regionNames?.of(cc) || cc; } catch { return cc; } }
let countryIndex = null;
// Withdrawn, reserved and group codes the browser still names (DD is "Germany", SU "Soviet Union", EU "European Union"…).
const NOT_COUNTRIES = new Set(['AN', 'BU', 'CS', 'DD', 'DY', 'EU', 'EZ', 'FX', 'HV', 'NH', 'NT', 'QO', 'QU', 'RH', 'SU', 'TP', 'UK', 'UN', 'VD', 'YD', 'YU', 'ZR', 'ZZ']);
/** Every current ISO country code with its English name (from the browser's own data). */
function countries() {
  if (countryIndex) return countryIndex;
  countryIndex = [];
  const A = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ', names = new Set();
  for (const a of A) for (const b of A) {
    const cc = a + b;
    if (NOT_COUNTRIES.has(cc) || (cc.startsWith('X') && cc !== 'XK') || /^(AA|Q[M-Z])$/.test(cc)) continue;
    const name = countryName(cc);
    if (!name || name === cc || /unknown/i.test(name) || names.has(name)) continue;
    names.add(name);
    countryIndex.push([cc, name]);
  }
  countryIndex.sort((x, y) => x[1].localeCompare(y[1]));
  return countryIndex;
}
/** "de", "DE", "Germany" → "DE"; null when it isn't a country. */
function toCountryCode(text) {
  const t = text.trim();
  if (/^[a-z]{2}$/i.test(t)) return t.toUpperCase();
  const hit = countries().find(([, n]) => n.toLowerCase() === t.toLowerCase());
  return hit ? hit[0] : null;
}
/** Companies seen this session (as the location database names them). */
const seenOrgs = () => [...new Set([...live.hosts.values()].map(x => x.org).filter(Boolean))].sort((a, b) => a.localeCompare(b));

function fillList(dl, kind) {
  if (!dl) return;
  const opts = kind === 'country' ? countries().map(([cc, n]) => `<option value="${esc(n)}">${esc(cc)}</option>`)
    : kind === 'org' ? seenOrgs().map(o => `<option value="${esc(o)}">`)
    : kind === 'app' ? [...live.apps.keys()].sort().map(k => `<option value="${esc(k)}">`) : [];
  dl.innerHTML = opts.join('');
}

function focusSection(id) {
  const sec = st?.el.querySelector(`#sec-${id}`);
  if (!sec) return;
  sec.scrollIntoView({ behavior: 'smooth', block: 'start' });
  sec.classList.add('flash');
  setTimeout(() => sec.classList.remove('flash'), 1600);
}

async function render() {
  const [s, m] = await Promise.all([getSettings(true), getMeta(true)]);
  if (!st) return;
  st.s = s; st.m = m;
  const w = s.widget || {};
  const modeText = m.demo ? ['Demo data', 'Showing generated sample traffic. Nothing is being captured.']
    : m.mode === 'etw' ? ['Full capture', 'Running as administrator: every connection, with exact bytes sent and received per app, plus DNS names.']
    : ['Limited mode', 'Without administrator rights Windows shows which apps connect where, but not how many bytes each connection moves. ' + esc(m.modeDetail || '')];

  st.el.innerHTML = `
    <div class="page-pad settings">
      <section class="card" id="sec-capture">
        <div class="card-h"><h2>${icon('network', 16)} Capture</h2></div>
        ${row(`Mode: <span class="modepill ${m.demo ? 'demo' : m.mode === 'etw' ? '' : 'limited'}"><i></i><span>${modeText[0]}</span></span>`, modeText[1],
          !m.elevated && !m.demo ? `<button class="btn primary" data-a="admin">${icon('shield', 14)} Restart as administrator</button>` : `<span class="badge good">${icon('check', 12)} ${m.demo ? 'Demo' : 'Administrator'}</span>`)}
        ${row('Pause capture', 'Stops recording until you resume. The map and reports keep what was already captured.',
          `<button class="btn" data-a="pause">${icon(live.meta.paused ? 'play' : 'pause', 14)} ${live.meta.paused ? 'Resume' : 'Pause'}</button>`)}
        ${row('Show traffic to this PC itself (loopback)', 'Programs talking to other programs on this computer (127.0.0.1). Usually noise.', sw('showLoopback', !s.hideLoopback))}
      </section>

      ${isRemote() ? '' : `<section class="card" id="sec-pcs">
        <div class="card-h"><h2>${icon('pc', 16)} Monitored PCs</h2><span class="sub">other PCs whose traffic you can view here</span><span class="grow"></span>
          <button class="btn" data-a="pcAdd">${icon('plus', 14)} Add a PC</button></div>
        <div class="about"><p>Install Ready Network Watch on another PC and choose <b>Companion</b> in setup. It records that PC's traffic on that PC;
          after you pair it here with the one-time code it shows, pick it under <b>Monitored PCs</b> in the sidebar to see its map, apps, reports and alerts.
          This PC reads it over your local network through an encrypted connection (TCP port 47820; UDP 47821 to find companions), and sends it the location database.</p></div>
        <div id="pcs-card"></div>
      </section>`}

      <section class="card" id="sec-home">
        <div class="card-h"><h2>${icon('home', 16)} Your location</h2><span class="sub">where arcs on the map start from</span></div>
        ${row(`${esc(m.home?.label || 'Unknown')} <span class="dim mono" style="font-weight:400">${m.home ? `${m.home.lat.toFixed(2)}, ${m.home.lon.toFixed(2)}` : ''}</span>`,
          m.home?.guessed ? 'Estimated from your Windows time zone. Set it more precisely below.' : 'Set by you.',
          `<button class="btn" data-a="pick">${icon('pin', 14)} Pick on the map</button>`)}
        ${row('Detect automatically', 'Asks <span class="mono">api.ipify.org</span> once for your public IP address, then looks it up in the offline database. Needs the geolocation database.',
          `<button class="btn" data-a="detect" ${m.geo?.city ? '' : 'disabled'}>${icon('refresh', 14)} Detect</button>`)}
        ${row('Enter coordinates', 'Latitude and longitude in decimal degrees.',
          `<input class="input" id="lat" style="width:96px" placeholder="Latitude" value="${s.homeLat ?? ''}"><input class="input" id="lon" style="width:96px" placeholder="Longitude" value="${s.homeLon ?? ''}"><button class="btn" data-a="savehome">Save</button>`)}
      </section>

      <section class="card" id="sec-geo">
        <div class="card-h"><h2>${icon('globe', 16)} Geolocation database</h2><span class="sub">turns IP addresses into places and companies, offline</span></div>
        <div id="geo-body"></div>
        ${row('Update automatically', 'Twice a day, checks whether a new monthly edition is out and downloads it from download.db-ip.com (about 70 MB a month). Off until you turn it on.', sw('geoAuto', s.geoAutoUpdate))}
        ${row('Look up server names (reverse DNS)', 'When an IP address has no known name, ask your DNS server for one. Turn off to make no extra lookups.', sw('reverseDns', s.reverseDns))}
      </section>

      <section class="card" id="sec-usage">
        <div class="card-h"><h2>${icon('pie', 16)} Monthly data usage</h2><span class="sub">for internet plans with a data allowance</span></div>
        <div id="usage-now"></div>
        ${row('Monthly allowance', 'Your plan’s data cap, counted the way providers do (1 GB = 1000 MB). Leave it at 0 if your plan has none; usage is still tracked. Counts traffic to and from the internet that Ready Network Watch recorded, so excluded traffic and time it wasn’t running are left out.',
          `<input class="input" type="number" min="0" max="1000000" step="any" id="usageCap" style="width:100px" value="${s.usageCapGb || 0}"><span class="muted">GB</span>`)}
        ${row('Month starts on day', 'The day your provider resets the count, usually your billing date.',
          `<select class="input" id="usageDay">${Array.from({ length: 28 }, (_, i) => `<option value="${i + 1}" ${(s.usageCycleDay || 1) === i + 1 ? 'selected' : ''}>${i + 1}</option>`).join('')}</select>`)}
        ${row('Alert at 80% and 100%', 'Once each month, when an allowance is set.', sw('alertUsage', s.alertUsage))}
      </section>

      <section class="card" id="sec-alerts">
        <div class="card-h"><h2>${icon('bell', 16)} Alerts</h2></div>
        ${row('New apps', 'When a program uses the network for the first time.', sw('alertNewApps', s.alertNewApps))}
        ${row('New countries', 'When your PC contacts a country for the first time.', sw('alertNewCountries', s.alertNewCountries))}
        ${row('Inbound connections', 'When a computer on the internet connects to a program on this PC.', sw('alertInbound', s.alertInbound))}
        ${row('Unsigned programs', 'When a program without a valid digital signature uses the network.', sw('alertUnsigned', s.alertUnsigned))}
        ${row('Upload spikes', 'When one app uploads more than this in a single minute.', `<input class="input" type="number" min="1" max="100000" id="uploadAlert" style="width:90px" value="${s.uploadAlertMbPerMin}"><span class="muted">MB / minute</span>`)}
        ${row('Windows notifications', 'Show a notification for warnings (informational alerts stay in the list).', sw('notifyAlerts', s.notifyAlerts))}
      </section>

      <section class="card" id="sec-widget">
        <div class="card-h"><h2>${icon('widget', 16)} Desktop widget</h2><span class="sub">a small live map for your desktop</span></div>
        ${row('Show widget', inHost ? 'Drag it by its top edge; it snaps to screen edges. Right-click it for options, double-click to open this dashboard.' : 'The widget appears on the PC running Ready Network Watch.', sw('widgetVisible', w.visible))}
        ${row('Show on the widget', 'Turn off what you don’t need; the map uses the space that is left.',
          `<div class="checks">${[['showMap', 'Map'], ['showSpeed', 'Traffic speed'], ['showConnections', 'Open connections'], ['showUsage', 'Data used this month'], ['showSent', 'Most data sent (top 5)'], ['showReceived', 'Most data received (top 5)']]
            .map(([k, l]) => `<label class="check"><input type="checkbox" data-wshow="${k}" ${w[k] ?? !['showSent', 'showReceived'].includes(k) ? 'checked' : ''}> ${l}</label>`).join('')}</div>`)}
        ${row('Placement', 'Pinned keeps it above other windows (the pin button on the widget switches this). "On the desktop" keeps it behind your windows, like a wallpaper gadget.',
          `<select class="input" id="widgetMode"><option value="top" ${w.mode === 'top' ? 'selected' : ''}>Pinned on top</option><option value="normal" ${w.mode === 'normal' ? 'selected' : ''}>Normal window</option><option value="desktop" ${w.mode === 'desktop' ? 'selected' : ''}>On the desktop (behind windows)</option></select>`)}
        ${row('Size', `Drag any edge or corner of the widget to resize it, up to 880 × 1000. Now ${w.w || 400} × ${w.h || 440}.`,
          `<button class="btn" data-a="widgetReset">${icon('fit', 14)} Reset size and position</button>`)}
      </section>

      <section class="card" id="sec-look">
        <div class="card-h"><h2>${icon('sliders', 16)} Appearance & units</h2></div>
        ${row('Theme', 'Applies to the dashboard, the widget and the companion window on this PC.', `<select class="input" id="theme">${THEMES.map(([k, l]) => `<option value="${k}" ${(s.theme || 'dark') === k ? 'selected' : ''}>${l}</option>`).join('')}</select>`)}
        ${row('Speed units', 'Bytes (MB/s) like file sizes, or bits (Mbps) like your internet plan.', seg('units', [['bytes', 'MB/s'], ['bits', 'Mbps']], s.units))}
      </section>

      <section class="card" id="sec-startup">
        <div class="card-h"><h2>${icon('clock', 16)} Startup & window</h2></div>
        ${row('Start with Windows', m.startup === 'task' ? 'Starts with administrator rights at sign-in (scheduled task).' : m.startup === 'run' ? 'Starts at sign-in in limited mode. Enable this while running as administrator to start with full capture.' : 'Monitor from the moment you sign in.', sw('startup', m.startup !== 'off'))}
        ${row('Start minimized', 'Start in the system tray instead of opening this window.', sw('startMinimized', s.startMinimized))}
        ${row('Closing the window keeps monitoring', 'The window hides to the system tray; use Exit in the tray menu to quit.', sw('closeToTray', s.closeToTray))}
      </section>

      <section class="card" id="sec-data">
        <div class="card-h"><h2>${icon('lock', 16)} Data & privacy</h2></div>
        <div class="about"><p>Everything Ready Network Watch records stays in a database on this PC. It doesn't send your traffic anywhere. The only requests it makes itself are the optional ones you start or turn on (location database downloads and updates, threat-list downloads on the Threat lists page, location detection, internet speed tests), reverse DNS lookups, which you can turn off above, and a daily check of GitHub for a new version of Ready Network Watch, which you can turn off under Updates.</p></div>
        ${row('Internet speed tests', s.speedTestConsent
          ? 'You agreed that Measurement Lab (M-Lab) runs the internet test and publishes each result, including your public IP address, as open data. Withdrawing stops future tests; results already published stay public.'
          : 'Not agreed yet. The Network page asks before your first internet speed test. Local network tests never leave your network.',
          s.speedTestConsent ? `<button class="btn" data-a="consentOff">Withdraw agreement</button>` : `<span class="badge cat">Not agreed</span>`)}
        ${row('Minute-by-minute detail', 'Fine-grained history used for short reports.', `<input class="input" type="number" min="1" max="30" id="minuteRetention" style="width:70px" value="${s.minuteRetentionDays}"><span class="muted">days</span>`)}
        ${row('Hourly history', 'Kept for long-range reports.', `<input class="input" type="number" min="7" max="1825" id="hourRetention" style="width:80px" value="${s.hourRetentionDays}"><span class="muted">days</span>`)}
        ${row('History database', `<span class="mono">${esc(m.dbPath || '')}</span>`, `<b>${fmtBytes(m.dbBytes || 0)}</b><button class="btn" data-a="folder">${icon('folder', 14)} Open folder</button><a class="btn" href="/api/export.csv?from=${Date.now() - 30 * 86_400_000}&to=${Date.now()}" download>${icon('download', 14)} Export 30 days</a>`)}
        ${row('Reset this session', 'Clears the live map and counters. History is kept.', `<button class="btn" data-a="reset">Reset</button>`)}
        ${row('Delete all history', 'Permanently removes all recorded traffic and alerts.', `<button class="btn danger" data-a="clear">Delete…</button>`)}
      </section>

      <section class="card" id="sec-watch">
        <div class="card-h"><h2>${icon('eye', 16)} Watch list</h2><span class="sub">alerts for companies and countries</span></div>
        <div class="about"><p>Get an alert when an app connects to a server owned by a company, or located in a country, on this list (at most once an hour for each app). To stop seeing a company or country altogether, exclude it below instead.</p></div>
        <div id="watch"></div>
        ${row('Add', 'A country, or a company as the location database names it (like <span class="mono">Amazon.com, Inc.</span>). You can also use Watch in a server’s details.',
          `<select class="input" id="wKind"><option value="country">Country</option><option value="org">Company</option></select><input class="input" id="wValue" style="width:220px" list="wList" autocomplete="off"><datalist id="wList"></datalist><button class="btn" data-a="wAdd">${icon('plus', 14)} Watch</button>`)}
      </section>

      <section class="card" id="sec-exclusions">
        <div class="card-h"><h2>${icon('eyeOff', 16)} Exclusions</h2><span class="sub">traffic Ready Network Watch ignores</span></div>
        <div class="about"><p>Excluded traffic isn't counted, mapped, recorded or alerted on, and reports leave out history recorded before you excluded it. It is not blocked: use a firewall rule for that. A host name also covers its subdomains, so <span class="mono">example.com</span> includes <span class="mono">cdn.example.com</span>.</p></div>
        <div id="ex"></div>
        ${row('Add', 'An IP address, a host name, an app by its program file name (like <span class="mono">chrome.exe</span>), a company or a country. You can also right-click a server on the widget, or use Exclude in a server’s or app’s details.',
          `<select class="input" id="exKind"><option value="ip">IP address</option><option value="host">Host name</option><option value="app">App</option><option value="org">Company</option><option value="country">Country</option></select><input class="input" id="exValue" style="width:200px" placeholder="203.0.113.7" list="exApps" autocomplete="off"><datalist id="exApps"></datalist><button class="btn" data-a="exAdd">${icon('plus', 14)} Exclude</button>`)}
      </section>

      <section class="card" id="sec-firewall">
        <div class="card-h"><h2>${icon('block', 16)} Firewall rules</h2><span class="sub">blocks you created from Ready Network Watch</span></div>
        <div id="fw"></div>
      </section>

      <section class="card" id="sec-updates">
        <div class="card-h"><h2>${icon('download', 16)} Updates</h2><span class="sub">new versions from GitHub</span></div>
        <div id="upd"></div>
        ${row('Check for new versions automatically', `A minute after Ready Network Watch starts, then once a day. It asks <span class="mono">api.github.com</span> for the latest release of <a href="${REPO}" data-ext>seenixh/ReadyNetworkWatch</a>; nothing about this PC or its traffic is sent. New versions install only when you say so.`, sw('checkUpdates', s.checkForUpdates !== false))}
      </section>

      <section class="card about" id="sec-about">
        <div class="card-h"><h2>${icon('info', 16)} About</h2></div>
        <p><b>Ready Network Watch ${esc(m.version || '')}</b> · listening on 127.0.0.1:${m.port} (this PC only) · data in <span class="mono">${esc(m.dataDir || '')}</span></p>
        <p>Source code, releases and problem reports: <a href="${REPO}" data-ext>github.com/seenixh/ReadyNetworkWatch</a> · <a href="${REPO}/issues" data-ext>Report a problem</a>.
          Made by seenixh, with Claude (Anthropic's AI model) as co-developer.</p>
        <p>IP geolocation by <a href="https://db-ip.com" data-ext>DB-IP</a>, licensed under <a href="https://creativecommons.org/licenses/by/4.0/" data-ext>CC BY 4.0</a>. Country shapes from <a href="https://www.naturalearthdata.com" data-ext>Natural Earth</a> (public domain).</p>
        <p>Threat lists: <a href="https://www.spamhaus.org/blocklists/do-not-route-or-peer/" data-ext>Spamhaus DROP</a> © The Spamhaus Project, and <a href="https://feodotracker.abuse.ch" data-ext>Feodo Tracker</a> by abuse.ch (CC0). Internet speed tests by <a href="https://www.measurementlab.net" data-ext>Measurement Lab (M-Lab)</a> NDT; M-Lab publishes test results as open data.</p>
        <p>Built with .NET, WebView2, Microsoft.Diagnostics.Tracing.TraceEvent (MIT), MaxMind.Db (Apache 2.0) and SQLite (public domain).</p>
      </section>
    </div>`;

  renderGeo();
  renderUsage();
  renderWatch();
  renderExclusions();
  renderFirewall();
  bind();
  if (!isRemote()) renderUpdates();
  if (isRemote()) remoteMode();
  else {
    renderPcsCard();
    clearInterval(st.pcsTimer);
    st.pcsTimer = setInterval(renderPcsCard, 5000);
  }
  st.unsub?.();
  st.unsub = live.subscribe(() => { if (st && live.usage !== st.usageShown) renderUsage(); });
}

// ---------------------------------------------------------------- updates

/** This PC's copy: what GitHub has, and installing a new version (a paired PC's companion updates itself). */
async function renderUpdates(u) {
  if (!st) return;
  u ||= await api('/api/update').catch(() => null);
  const box = st?.el.querySelector('#upd');
  if (!box || !u) return;
  const busy = ['downloading', 'starting'].includes(u.phase);
  const a = u.available;
  let html;
  if (busy) {
    html = row(esc(u.message || 'Installing…'), u.phase === 'downloading' ? `${Math.round((u.progress || 0) * 100)}% · checked against its published checksum before it runs`
      : 'Windows asks for permission; Setup then closes Ready Network Watch, updates it and starts it again.',
      `<div class="progress" style="width:200px"><i style="width:${(u.progress || 0) * 100}%"></i></div>`);
  } else if (a) {
    const when = a.published ? ` Released ${new Date(a.published).toLocaleDateString(undefined, { day: 'numeric', month: 'long', year: 'numeric' })}.` : '';
    html = row(`${icon('download', 14)} Version ${esc(a.version)} is available`,
      `You have ${esc(u.current)}.${when} <a href="${esc(a.url)}" data-ext>What's new</a>${a.size ? ` · ${fmtBytes(a.size)} download` : ''}`
        + (u.phase === 'failed' || u.phase === 'started' ? `<br><span style="color:${u.phase === 'failed' ? 'var(--critical-text)' : 'var(--text-2)'}">${esc(u.message || '')}</span>` : ''),
      `<button class="btn primary" data-u="install" ${u.demo ? 'disabled title="Demo mode doesn\'t install updates"' : ''}>${icon('download', 14)} Download and install</button>`);
  } else {
    const status = u.checking ? 'Checking GitHub for a new version…'
      : u.outcome === 'upToDate' ? `You have the latest version.${u.checkedAt ? ` Checked ${esc(fmtAgo(u.checkedAt))}.` : ''}`
      : u.outcome === 'none' ? 'No versions have been published on GitHub yet.'
      : u.outcome === 'failed' ? `<span style="color:var(--serious)">${esc(u.error || 'The update check failed.')}</span>`
      : u.demo ? 'Demo mode doesn\'t check on its own. Check now to see what GitHub has.' : 'Not checked yet.';
    html = row(`Ready Network Watch ${esc(u.current)}`, status,
      `<button class="btn" data-u="check" ${u.checking ? 'disabled' : ''}>${icon('refresh', 14)} Check now</button>`);
  }
  if (box.dataset.html !== html) {
    box.dataset.html = html;
    box.innerHTML = html;
    box.querySelectorAll('a[data-ext]').forEach(x => x.onclick = e => { e.preventDefault(); openExternal(x.href); });
    box.querySelector('[data-u=check]')?.addEventListener('click', async e => {
      e.currentTarget.disabled = true;
      const r = await post('/api/update', { action: 'check' }).catch(err => ({ ok: false, message: err.message }));
      if (r.state) renderUpdates(r.state); else toast(r.message || 'The update check failed.', 'error', 5000);
    });
    box.querySelector('[data-u=install]')?.addEventListener('click', async () => {
      if (!await confirmBox(`Install Ready Network Watch ${a.version}?`,
        'It is downloaded from GitHub and checked against its published checksum. Then Windows asks for permission, and Setup closes Ready Network Watch, updates it and starts it again. Your history and settings are kept.', 'Install')) return;
      const r = await post('/api/update', { action: 'install' }).catch(err => ({ ok: false, message: err.message }));
      if (!r.ok) toast(r.message || 'The update could not start.', 'error', 6000);
      renderUpdates(r.state);
    });
  }
  clearTimeout(st.updTimer);
  if (busy || u.checking) st.updTimer = setTimeout(() => renderUpdates(), 800);
}

// ---------------------------------------------------------------- paired PCs

function renderPcsCard() {
  const box = st?.el.querySelector('#pcs-card');
  if (!box) return;
  const html = pc.devices.length ? `<div class="pcs-card">${pc.devices.map(d => `
    <div class="pcs-row">
      <i class="pc-dot ${d.revoked ? 'bad' : d.online ? 'on' : 'off'}"></i>
      <div class="grow"><b>${esc(d.name)}</b>${d.machine && d.machine !== d.name ? ` <span class="dim">(${esc(d.machine)})</span>` : ''}
        <div class="dim">${d.revoked ? 'No longer accepts this PC: remove it and pair again' : d.online ? 'Online' : `Offline${d.lastSeen ? ' · last data ' + esc(fmtAgo(d.lastSeen)) : ''}`}
          · ${esc(d.host)}${d.version ? ' · version ' + esc(d.version) : ''}${d.online ? (d.readOnly ? ' · view only' : ' · changes allowed') : ''}${d.paused ? ' · paused' : ''}
          ${d.geoSending ? ' · sending the location database…' : ''}</div></div>
      <button class="btn sm" data-pc-show="${esc(d.id)}">${icon('eye', 13)} Show</button>
      <button class="btn sm" data-pc-rename="${esc(d.id)}">${icon('edit', 13)} Rename</button>
      <button class="btn sm" data-pc-remove="${esc(d.id)}">${icon('x', 13)} Remove</button>
    </div>`).join('')}</div>` : '<div class="empty" style="padding:14px">No PCs paired yet.</div>';
  if (box.dataset.html === html) return;
  box.dataset.html = html;
  box.innerHTML = html;
  const dev = id => pc.devices.find(d => d.id === id);
  box.querySelectorAll('[data-pc-show]').forEach(b => b.onclick = () => selectPc(b.dataset.pcShow));
  box.querySelectorAll('[data-pc-rename]').forEach(b => b.onclick = async () => { await renamePc(dev(b.dataset.pcRename)); renderPcsCard(); });
  box.querySelectorAll('[data-pc-remove]').forEach(b => b.onclick = async () => { await removePc(dev(b.dataset.pcRemove)); renderPcsCard(); });
}

/**
 * Settings of a paired PC: only what belongs to that PC (capture, alerts, watch list, exclusions,
 * firewall blocks). Look, units, the widget, the location database and the data allowance stay on this PC.
 */
function remoteMode() {
  const r = remoteInfo(), name = pcLabel();
  const self = esc(pc.selfName || 'this PC');
  // Reverse DNS belongs to the PC that records; it sits with the location database, which a companion doesn't manage.
  const rdns = st.el.querySelector('#reverseDns')?.closest('.set-row');
  if (rdns) st.el.querySelector('#sec-capture').append(rdns);
  for (const id of ['home', 'geo', 'usage', 'widget', 'look', 'startup', 'data', 'updates', 'about']) st.el.querySelector('#sec-' + id)?.remove();
  st.el.querySelector('#notifyAlerts')?.closest('.set-row')?.remove();
  const admin = st.el.querySelector('#sec-capture [data-a=admin]');
  if (admin) admin.outerHTML = `<span class="badge warning" title="Restart it as administrator on ${esc(name)} itself (tray icon → Restart as administrator)">${icon('warn', 12)} Limited mode</span>`;
  const note = h('section', { class: 'card remote-note' });
  note.innerHTML = `<div class="card-h"><h2>${icon('pc', 16)} Settings of ${esc(name)}</h2><span class="grow"></span>
      <button class="btn sm" data-a="pcSelf">Show ${self}</button></div>
    <p class="muted" style="margin:0">These settings belong to ${esc(name)} and are saved there. Appearance, units, the widget, the location database
      and the monthly allowance (which counts all PCs) are set on ${self}.
      ${r?.readOnly ? `<br><b>View only:</b> to change them from here, turn on <b>Allow paired PCs to make changes</b> in the companion on ${esc(name)}.` : ''}</p>`;
  st.el.querySelector('.settings').prepend(note);
  note.querySelector('[data-a=pcSelf]').onclick = () => selectPc('');
  if (r?.readOnly) st.el.querySelectorAll('.settings section:not(.remote-note) :is(input, select, button, textarea)').forEach(x => { x.disabled = true; });
}

// ---------------------------------------------------------------- monthly usage

function renderUsage() {
  const box = st?.el.querySelector('#usage-now');
  if (!box) return;
  const u = live.usage;
  st.usageShown = u;
  if (!u) { box.innerHTML = row('This month', 'Working it out…', ''); return; }
  const start = new Date(u.start), end = new Date(u.end);
  const when = `Since ${start.toLocaleDateString(undefined, { month: 'long', day: 'numeric' })} · resets ${end.toLocaleDateString(undefined, { month: 'long', day: 'numeric' })} (${u.daysLeft} day${u.daysLeft === 1 ? '' : 's'} left)`;
  const pct = u.cap ? Math.min(100, u.used / u.cap * 100) : 0;
  const cls = u.cap && u.used >= u.cap ? 'crit' : u.cap && u.used >= u.cap * 0.8 ? 'warn' : '';
  box.innerHTML = row(`${fmtDec(u.used)} used${u.cap ? ` of ${fmtDec(u.cap)} <span class="dim" style="font-weight:400">(${Math.round(u.used / u.cap * 100)}%)</span>` : ''}`,
    `${when}${u.projected ? ` · on track for about ${fmtDec(u.projected)}` : ''}`,
    u.cap ? `<div class="usage-bar ${cls}" style="width:220px"><i style="width:${pct}%"></i></div>` : `<a class="btn" href="#/network">${icon('pie', 14)} Details</a>`);
}

// ---------------------------------------------------------------- watch list

const W_KIND = { org: 'Company', country: 'Country' };

function renderWatch() {
  const box = st?.el.querySelector('#watch');
  if (!box) return;
  const rules = [...(st.s.watch || [])].sort((a, b) => b.added - a.added);
  box.innerHTML = rules.length ? `<table class="tbl compact"><thead><tr><th>Watching</th><th>Kind</th><th>Added</th><th></th></tr></thead><tbody>
    ${rules.map(r => `<tr><td>${r.kind === 'country' ? `<span class="cc">${esc(r.value)}</span> ${esc(countryName(r.value))}` : esc(r.label || r.value)}</td>
      <td><span class="badge cat">${W_KIND[r.kind] || esc(r.kind)}</span></td><td class="dim">${r.added ? esc(fmtTime(r.added, true)) : ''}</td>
      <td class="num"><button class="btn sm" data-unwatch="${esc(r.kind)}" data-v="${esc(r.value)}">Remove</button></td></tr>`).join('')}</tbody></table>`
    : '<div class="empty">Not watching any company or country.</div>';
  box.querySelectorAll('[data-unwatch]').forEach(b => b.onclick = async () => {
    const r = await action('unwatch', { kind: b.dataset.unwatch, value: b.dataset.v });
    toast(r.message || 'Removed', r.ok ? 'ok' : 'error', 4000);
    await render();
  });
}

async function addWatch() {
  const kind = st.el.querySelector('#wKind').value, input = st.el.querySelector('#wValue');
  const text = input.value.trim();
  if (!text) { input.focus(); return; }
  let value = text, label = text;
  if (kind === 'country') {
    value = toCountryCode(text);
    if (!value) { toast('Choose a country from the list, or type its two-letter code.', 'error', 5000); return; }
    label = countryName(value);
  }
  const r = await action('watch', { kind, value, label });
  toast(r.message || (r.ok ? 'Watching' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  if (r.ok) await render();
}

/** "2026-12" → "December 2026" */
function editionName(ed) {
  const [y, m] = (ed || '').split('-').map(Number);
  return y && m ? new Date(Date.UTC(y, m - 1, 1)).toLocaleString(undefined, { month: 'long', year: 'numeric', timeZone: 'UTC' }) : '';
}

function renderGeo() {
  const g = st.m.geo || {};
  const body = st.el.querySelector('#geo-body');
  if (g.status === 'downloading') {
    body.innerHTML = row(`Downloading… ${Math.round((g.progress || 0) * 100)}%`, esc(g.detail || ''), `<div class="progress" style="width:200px"><i style="width:${(g.progress || 0) * 100}%"></i></div>`);
    if (!st.geoTimer) st.geoTimer = setInterval(async () => {
      const m = await getMeta(true);
      if (!st) return;
      st.m.geo = m.geo; st.m.home = m.home;
      renderGeo();
      if (m.geo.status !== 'downloading') {
        clearInterval(st.geoTimer); st.geoTimer = null;
        const ed = editionName(m.geo.edition);
        const [msg, kind] = m.geo.result === 'current' ? [`You already have the newest edition${ed ? ` (${ed})` : ''}. Nothing was downloaded.`, 'ok']
          : m.geo.status === 'ready' && m.geo.result !== 'error' ? [`Location database installed${ed ? `: ${ed} edition` : ''}`, 'ok']
          : ['Download failed: ' + (m.geo.detail || ''), 'error'];
        toast(msg, kind, 6000);
        if (m.geo.result === 'installed') live.reset();
      }
    }, 700);
    return;
  }
  const ready = g.city;
  const ed = editionName(g.edition);
  const parts = `city ${g.city ? '✓' : '✗'} · network owner ${g.asn ? '✓' : '✗'}`;
  let title, desc, button;
  if (ready && g.upToDate) {
    title = `${icon('check', 14)} Up to date`;
    desc = `DB-IP Lite, ${ed || 'current'} edition · ${parts}. A new edition comes out each month; you can update here once it does.`;
    button = `<button class="btn" data-a="geo" disabled title="You have this month's edition">${icon('check', 14)} Up to date</button>`;
  } else if (ready) {
    title = `${icon('check', 14)} Installed`;
    desc = `DB-IP Lite${ed ? `, ${ed} edition` : ''} · ${parts}. A newer monthly edition should be available (about 70 MB).`;
    button = `<button class="btn primary" data-a="geo">${icon('download', 14)} Update</button>`;
  } else {
    title = 'Not installed';
    desc = `Downloads <span class="mono">dbip-city-lite</span> and <span class="mono">dbip-asn-lite</span> from download.db-ip.com (about 70 MB, ~130 MB unpacked). Lookups then run entirely on this PC.${g.status === 'error' ? `<br><span style="color:var(--critical-text)">Last attempt failed: ${esc(g.detail || '')}</span>` : ''}`;
    button = `<button class="btn primary" data-a="geo">${icon('download', 14)} Download</button>`;
  }
  body.innerHTML = row(title, desc, button);
  body.querySelector('[data-a=geo]').onclick = async () => {
    await post('/api/geo/download');
    st.m.geo = { ...st.m.geo, status: 'downloading', progress: 0 };
    renderGeo();
  };
}

const EX_KIND = { ip: 'IP address', host: 'Host name', app: 'App', org: 'Company', country: 'Country' };

function renderExclusions() {
  const rules = [...(st.s.exclusions || [])].sort((a, b) => b.added - a.added);
  const ex = st.el.querySelector('#ex');
  ex.innerHTML = rules.length ? `<table class="tbl compact"><thead><tr><th>Excluded</th><th>Kind</th><th>Added</th><th></th></tr></thead><tbody>
    ${rules.map(r => `<tr><td>${r.kind === 'country' ? `<span class="cc">${esc(r.value)}</span> ${esc(countryName(r.value))}` : r.kind === 'org' ? esc(r.value) : `<span class="mono">${esc(r.value)}</span>`}${r.label && r.kind !== 'country' && r.label.toLowerCase() !== r.value.toLowerCase() ? ` <span class="dim">· ${esc(r.label)}</span>` : ''}</td>
      <td><span class="badge cat">${EX_KIND[r.kind] || esc(r.kind)}</span></td><td class="dim">${r.added ? esc(fmtTime(r.added, true)) : ''}</td>
      <td class="num"><button class="btn sm" data-unex="${esc(r.kind)}" data-v="${esc(r.value)}">Remove</button></td></tr>`).join('')}</tbody></table>`
    : '<div class="empty">Nothing is excluded.</div>';
  ex.querySelectorAll('[data-unex]').forEach(b => b.onclick = async () => {
    const r = await action('unexclude', { kind: b.dataset.unex, value: b.dataset.v });
    toast(r.message || 'Removed', r.ok ? 'ok' : 'error', 4000);
    await render();
  });
}

/** Adds a rule from the Settings form. */
async function addExclusion() {
  const kind = st.el.querySelector('#exKind').value, input = st.el.querySelector('#exValue');
  let value = input.value.trim(), label = '';
  if (!value) { input.focus(); return; }
  if (kind === 'country') {
    const cc = toCountryCode(value);
    if (!cc) { toast('Choose a country from the list, or type its two-letter code.', 'error', 5000); return; }
    value = cc; label = countryName(cc);
  }
  const app = kind === 'app' ? live.apps.get(value) : null;
  if (app) label = app.desc || app.name;
  const r = await action('exclude', { kind, value, label });
  toast(r.message || (r.ok ? 'Excluded' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
  if (r.ok) await render();
}

function renderFirewall() {
  const rules = st.s.firewallRules || [];
  const fw = st.el.querySelector('#fw');
  fw.innerHTML = rules.length ? `<table class="tbl compact"><thead><tr><th>Rule</th><th>Blocks</th><th>Created</th><th></th></tr></thead><tbody>
    ${rules.map(r => `<tr><td>${esc(r.name)}</td><td><span class="badge cat">${r.kind === 'app' ? 'App' : 'IP'}</span> <span class="mono">${esc(r.target)}</span></td><td class="dim">${esc(fmtTime(r.created, true))}</td>
      <td class="num"><button class="btn sm" data-unblock="${esc(r.name)}">Remove</button></td></tr>`).join('')}</tbody></table>`
    : '<div class="empty">No blocks. Block an app from its page, or a server from its details panel.</div>';
  fw.querySelectorAll('[data-unblock]').forEach(b => b.onclick = async () => {
    const r = await action('unblock', { name: b.dataset.unblock });
    toast(r.message || (r.ok ? 'Removed' : 'Failed'), r.ok ? 'ok' : 'error', 5000);
    if (r.ok) render();
  });
}

function bind() {
  const el = st.el;
  const $ = s => el.querySelector(s);
  const save = async (patch, msg = 'Saved') => {
    try { st.s = await saveSettings(patch); toast(msg, 'ok', 1500); } catch (e) { toast('Could not save: ' + e.message, 'error'); }
  };
  const bindSwitch = (id, key, invert = false) => { const x = $('#' + id); if (x) x.onchange = () => save({ [key]: invert ? !x.checked : x.checked }); };
  bindSwitch('showLoopback', 'hideLoopback', true);
  bindSwitch('reverseDns', 'reverseDns');
  for (const k of ['alertNewApps', 'alertNewCountries', 'alertInbound', 'alertUnsigned', 'notifyAlerts', 'startMinimized', 'closeToTray', 'alertUsage']) bindSwitch(k, k);
  bindSwitch('geoAuto', 'geoAutoUpdate');
  bindSwitch('checkUpdates', 'checkForUpdates');
  $('#usageCap').onchange = e => {
    const v = Math.max(0, Math.min(1_000_000, +e.target.value || 0)); e.target.value = v;
    save({ usageCapGb: v }).then(() => setTimeout(() => live.poll(), 600));
  };
  $('#usageDay').onchange = e => save({ usageCycleDay: +e.target.value }).then(() => setTimeout(() => live.poll(), 600));

  // Watch list
  const wKind = $('#wKind'), wValue = $('#wValue');
  wKind.onchange = () => {
    wValue.placeholder = wKind.value === 'country' ? 'Country, like Germany' : 'Company, like Amazon.com, Inc.';
    wValue.value = '';
    fillList($('#wList'), wKind.value);
  };
  wKind.onchange();
  wValue.onkeydown = e => { if (e.key === 'Enter') addWatch(); };
  const num = (id, key, lo, hi) => { $('#' + id).onchange = e => { const v = Math.max(lo, Math.min(hi, +e.target.value || lo)); e.target.value = v; save({ [key]: v }); }; };
  num('uploadAlert', 'uploadAlertMbPerMin', 1, 100000);
  num('minuteRetention', 'minuteRetentionDays', 1, 30);
  num('hourRetention', 'hourRetentionDays', 7, 1825);

  // Exclusions
  const kindSel = $('#exKind'), exInput = $('#exValue');
  kindSel.onchange = () => {
    exInput.placeholder = { ip: '203.0.113.7', host: 'example.com', app: 'chrome.exe', org: 'Company, like Criteo SA', country: 'Country, like Russia' }[kindSel.value];
    if (['app', 'org', 'country'].includes(kindSel.value)) { exInput.setAttribute('list', 'exApps'); fillList($('#exApps'), kindSel.value); }
    else exInput.removeAttribute('list');
  };
  kindSel.onchange();
  exInput.onkeydown = e => { if (e.key === 'Enter') addExclusion(); };

  // Widget
  $('#widgetVisible').onchange = async e => { await action('widget', { visible: e.target.checked }); };
  $('#widgetMode').onchange = e => save({ widget: { mode: e.target.value } });
  el.querySelectorAll('[data-wshow]').forEach(c => c.onchange = () => save({ widget: { [c.dataset.wshow]: c.checked } }));

  // Appearance
  $('#theme')?.addEventListener('change', async e => { await save({ theme: e.target.value }); window.dispatchEvent(new Event('ta-settings')); });
  segBind('#units', async k => { await save({ units: k }); window.dispatchEvent(new Event('ta-settings')); });

  // Startup
  $('#startup').onchange = async e => {
    const r = await action('startup', { enabled: e.target.checked });
    toast(r.message || 'Done', r.ok === false ? 'error' : 'ok', 5000);
    render();
  };

  // Buttons
  el.querySelectorAll('[data-a]').forEach(b => {
    const a = b.dataset.a;
    if (a === 'geo') return;
    b.onclick = async () => {
      switch (a) {
        case 'admin': action('restartAdmin'); break;
        case 'pcAdd': addPcDialog(); break;
        case 'pause': await action(live.meta.paused ? 'resume' : 'pause'); await live.poll(); render(); break;
        case 'pick': location.hash = '#/map'; toast('Right-click anywhere on the map and choose "Set my location here".', 'info', 7000); break;
        case 'detect': {
          b.disabled = true;
          const r = await action('detectHome');
          toast(r.message || (r.ok ? 'Location set' : 'Failed'), r.ok ? 'ok' : 'error', 6000);
          getMeta(true); render(); break;
        }
        case 'savehome': {
          const lat = parseFloat($('#lat').value), lon = parseFloat($('#lon').value);
          if (!(Math.abs(lat) <= 85 && Math.abs(lon) <= 180)) { toast('Enter a latitude between -85 and 85 and a longitude between -180 and 180.', 'error', 5000); return; }
          await action('setHome', { lat, lon, label: 'Custom location' });
          toast('Location saved', 'ok'); getMeta(true); render(); break;
        }
        case 'folder': action('openPath', { path: 'data' }); break;
        case 'exAdd': addExclusion(); break;
        case 'wAdd': addWatch(); break;
        case 'consentOff':
          await action('speedConsent', { accept: false });
          toast('Agreement withdrawn. Internet speed tests will ask again.', 'ok', 4000); render(); break;
        case 'widgetReset':
          st.s = await saveSettings({ widget: { x: -1, y: -1, w: 400, h: 440 } });
          toast('Widget moved back to the bottom-right corner', 'ok'); render(); break;
        case 'reset':
          if (await confirmBox('Reset this session?', 'Clears the live map, counters and connection list. Your history and reports are kept.', 'Reset')) { await action('resetSession'); live.reset(); toast('Session reset', 'ok'); }
          break;
        case 'clear':
          if (await confirmBox('Delete all history?', 'This permanently deletes every recorded minute, hour and alert from this PC. It cannot be undone.', 'Delete everything', true)) {
            await action('clearHistory'); toast('History deleted', 'ok'); render();
          }
          break;
      }
    };
  });
  el.querySelectorAll('a[data-ext]').forEach(a => a.onclick = e => { e.preventDefault(); openExternal(a.href); });
}

function segBind(sel, fn) {
  const c = st.el.querySelector(sel);
  c.onclick = e => {
    const b = e.target.closest('button'); if (!b) return;
    c.querySelectorAll('button').forEach(x => x.classList.toggle('on', x === b));
    fn(b.dataset.k);
  };
}
