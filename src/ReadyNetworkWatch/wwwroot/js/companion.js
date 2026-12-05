// The companion's own window: what this PC shares, with whom, and pairing with a main app.
import { REPO, api, post, action, live, getSettings, saveSettings } from './api.js';
import { $, esc, icon, fmtRate, fmtDec, fmtAgo, toast, confirmBox, netIcon } from './util.js';

const main = $('#c-main');
let st = null, upd = null, auto = true, busy = false, shownKey = '', updTimer = 0;

async function applyTheme() {
  const s = await getSettings().catch(() => ({}));
  let theme = s.theme || 'dark';
  if (theme === 'system') theme = matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark';
  document.documentElement.dataset.theme = theme;
}

async function refresh() {
  try {
    [st, upd] = await Promise.all([api('/api/companion'), api('/api/update').catch(() => upd)]);
    auto = upd ? upd.auto !== false : auto;
    render();
    // While an update downloads, follow its progress more closely.
    clearTimeout(updTimer);
    if (['downloading', 'starting'].includes(upd?.phase) || upd?.checking) updTimer = setTimeout(refresh, 800);
  }
  catch (e) { main.innerHTML = `<div class="card">${icon('alert')} Can't reach the companion's engine (${esc(e.message)}).</div>`; }
}

async function companion(actionName, extra = {}) {
  if (busy) return;
  busy = true;
  try {
    const r = await post('/api/companion', { action: actionName, ...extra });
    if (r.status) { st = r.status; render(); }
    return r;
  } catch (e) { toast(e.message, 'error'); }
  finally { busy = false; }
}

function modePill() {
  const m = live.meta;
  const [cls, text] = !live.connected ? ['off', 'Not responding']
    : m.paused ? ['paused', 'Paused']
    : m.demo ? ['demo', 'Demo data']
    : m.mode === 'etw' ? ['', 'Monitoring']
    : m.mode === 'polling' ? ['limited', 'Limited mode'] : ['', 'Starting…'];
  const pill = $('#c-mode');
  pill.className = 'modepill ' + cls;
  pill.querySelector('span').textContent = text;
  pill.title = m.modeDetail || '';
}

/** The live numbers, updated in place (rebuilding the page every second would swallow clicks). */
function updateLive() {
  const set = (id, v) => { const el = document.getElementById(id); if (el) el.textContent = v; };
  set('c-down', fmtRate(live.rate.down));
  set('c-up', fmtRate(live.rate.up));
  set('c-month', live.usage ? fmtDec(live.usage.used) : '—');
  set('c-conns', live.totals.active ?? '—');
}

function render() {
  if (!st || st.role === 'main') return;
  const pairingOpen = st.pairing && st.pairing.until > Date.now();
  const key = JSON.stringify([st, upd, live.meta.paused, live.meta.mode, pairingOpen ? Math.ceil((st.pairing.until - Date.now()) / 60000) : 0]);
  if (key === shownKey) { updateLive(); return; }
  shownKey = key;
  $('#c-sub').textContent = `This PC: ${st.name}. Its traffic is recorded here; the PCs you pair with can view it over your local network.`;
  const m = live.meta, u = live.usage;
  const pairing = st.pairing && st.pairing.until > Date.now() ? st.pairing : null;
  const mins = pairing ? Math.max(0, Math.ceil((pairing.until - Date.now()) / 60000)) : 0;
  const addr = st.addresses?.length
    ? st.addresses.map(a => `<span class="comp-addr">${netIcon(a.kind, 14)}<span class="mono">${esc(a.ip)}</span><span class="dim">${esc(a.network || a.adapter)}</span></span>`).join('')
    : '<span class="dim">No network connection</span>';
  const fw = {
    ok: [true, 'Windows Firewall lets PCs on your local network connect (ports 47820 and 47821).'],
    added: [true, 'Windows Firewall lets PCs on your local network connect (ports 47820 and 47821).'],
    demo: [true, 'Demo mode: only this PC can connect, so the firewall is left alone.'],
    missing: [false, "The firewall rule couldn't be added, so other PCs may not be able to connect."],
    unknown: [false, 'Not running as administrator, so the firewall rule could not be checked. Windows may ask whether to allow the companion on private networks.'],
  }[st.firewall] || [false, ''];

  const a = upd?.available, updBusy = ['downloading', 'starting'].includes(upd?.phase);
  const updNote = upd?.checking ? 'Checking GitHub for a new version…'
    : upd?.outcome === 'upToDate' ? 'You have the latest version.'
    : upd?.outcome === 'none' ? 'No versions have been published on GitHub yet.'
    : upd?.outcome === 'failed' ? (upd.error || 'The update check failed.') : '';

  main.innerHTML = `
    ${a ? `<div class="card comp-update">${icon('download')}<div class="grow"><b>Version ${esc(a.version)} of the companion is available.</b> You have ${esc(upd.current)}.
        <a href="${esc(a.url)}" data-ext>What's new</a>
        ${updBusy ? `<div class="muted" style="margin-top:6px">${esc(upd.message || '')}${upd.phase === 'downloading' ? ` ${Math.round((upd.progress || 0) * 100)}%` : ''}</div>`
          : upd.phase === 'failed' || upd.phase === 'started' ? `<div class="muted" style="margin-top:6px">${esc(upd.message || '')}</div>` : ''}
        <div style="margin-top:8px"><button class="btn sm primary" data-a="updInstall" ${updBusy || upd.demo ? 'disabled' : ''}>${icon('download', 14)} Update</button></div></div></div>` : ''}
    ${!st.listening ? `<div class="card comp-warn">${icon('alert')}<div><b>Other PCs can't connect.</b> ${esc(st.error || 'The companion is not listening on the network.')}</div></div>` : ''}
    ${m.mode === 'polling' && !m.demo ? `<div class="card comp-warn">${icon('warn')}<div><b>Limited mode.</b> Without administrator rights Windows only shows which apps connect where, not how much data they move.
      <div style="margin-top:8px"><button class="btn sm primary" data-a="admin">${icon('shield', 14)} Restart as administrator</button></div></div></div>` : ''}

    <section class="card">
      <div class="card-h"><h2>This PC right now</h2><span class="grow"></span>
        <button class="btn sm" data-a="pause">${icon(m.paused ? 'play' : 'pause', 14)} ${m.paused ? 'Resume monitoring' : 'Pause monitoring'}</button></div>
      <div class="comp-stats">
        <div><span class="muted">Download</span><b><i class="k down"></i><span id="c-down">${fmtRate(live.rate.down)}</span></b></div>
        <div><span class="muted">Upload</span><b><i class="k up"></i><span id="c-up">${fmtRate(live.rate.up)}</span></b></div>
        <div><span class="muted">Internet this month</span><b id="c-month">${u ? fmtDec(u.used) : '—'}</b></div>
        <div><span class="muted">Open connections</span><b id="c-conns">${live.totals.active ?? '—'}</b></div>
      </div>
    </section>

    <section class="card">
      <div class="card-h"><h2>Pair with a PC</h2></div>
      ${pairing ? `
        <div class="comp-code-wrap">
          <div class="comp-code" aria-label="Pairing code">${esc(pairing.code.slice(0, 3))}<span></span>${esc(pairing.code.slice(3))}</div>
          <div class="muted">Valid for ${mins} more minute${mins === 1 ? '' : 's'}, for one PC.</div>
        </div>
        <ol class="comp-steps">
          <li>On the PC with the full Ready Network Watch app, click <b>+ Add a PC</b> under <b>Monitored PCs</b> in the sidebar.</li>
          <li>Choose <b>${esc(st.name)}</b> from the list (or type one of this PC's addresses below).</li>
          <li>Type the code above.</li>
        </ol>
        <div class="row-end"><button class="btn sm ghost" data-a="stopPair">Cancel</button></div>`
      : `<p class="muted" style="margin:0 0 12px">Show a one-time code, then type it into the Ready Network Watch app on the PC that should see this PC's traffic. Nothing is shared until you do.</p>
         <button class="btn primary" data-a="pair">${icon('link', 14)} Show a pairing code</button>`}
      <div class="comp-net">
        <div><span class="muted">This PC's addresses</span><div class="comp-addrs">${addr}</div></div>
        <div class="comp-fw ${fw[0] ? 'ok' : 'bad'}">${icon(fw[0] ? 'check' : 'warn', 14)}<span>${esc(fw[1])}</span></div>
      </div>
    </section>

    <section class="card">
      <div class="card-h"><h2>Who can see this PC</h2><span class="sub">${st.mains.length ? `${st.mains.length} PC${st.mains.length === 1 ? '' : 's'}` : ''}</span></div>
      ${st.mains.length ? `<div class="comp-mains">${st.mains.map(p => `
        <div class="comp-main-row">
          ${icon('pc', 18)}
          <div class="grow"><b>${esc(p.name)}</b><div class="dim">${p.lastSeen ? `Last looked ${fmtAgo(p.lastSeen)}` : 'Not connected yet'}${p.address ? ` · ${esc(p.address)}` : ''} · paired ${new Date(p.pairedAt).toLocaleDateString()}</div></div>
          <button class="btn sm" data-remove="${esc(p.id)}" data-name="${esc(p.name)}">Remove</button>
        </div>`).join('')}</div>`
      : '<p class="muted" style="margin:0">No PC can see this one yet.</p>'}
      <label class="comp-allow">
        <span class="switch"><input type="checkbox" id="c-allow" ${st.allowChanges ? 'checked' : ''}><span></span></span>
        <span><b>Allow paired PCs to make changes</b><br><span class="muted">Pause monitoring, block apps and addresses, exclusions, threat lists and alert settings.
          When off, paired PCs can only look.</span></span>
      </label>
    </section>

    <section class="card comp-foot muted">
      <div>${icon('globe', 14)} ${st.geo?.city ? `Places on the map come from the location database the paired PC sent (DB-IP ${esc(st.geo.edition || '')}).`
        : st.mains.length ? 'The paired PC sends its location database the next time it connects.' : 'The paired PC sends its location database after pairing, so this PC never downloads one.'}</div>
      <div>${icon('shield', 14)} Traffic history stays on this PC. Paired PCs read it over your local network through an encrypted connection; nothing goes to the internet.</div>
      <div class="dim comp-ver">Version ${esc(st.version)}${st.demo ? ' · demo mode' : ''} · <a href="${REPO}" data-ext>github.com/seenixh/ReadyNetworkWatch</a>
        · <button class="linkish" data-a="updCheck" ${upd?.checking ? 'disabled' : ''}>Check for updates</button>${updNote ? ` <span>${esc(updNote)}</span>` : ''}</div>
      <label class="check dim"><input type="checkbox" id="c-autoupd" ${auto ? 'checked' : ''}> Check GitHub for a new version a minute after start and then once a day (nothing about this PC is sent)</label>
    </section>`;
  main.querySelectorAll('a[data-ext]').forEach(x => x.onclick = e => { e.preventDefault(); action('openUrl', { url: x.href }); });
}

main.addEventListener('click', async e => {
  const b = e.target.closest('button');
  if (!b) return;
  if (b.dataset.a === 'pair') await companion('pair');
  else if (b.dataset.a === 'stopPair') await companion('stopPairing');
  else if (b.dataset.a === 'admin') action('restartAdmin');
  else if (b.dataset.a === 'updCheck') {
    b.disabled = true;
    const r = await post('/api/update', { action: 'check' }).catch(e => ({ message: e.message }));
    if (r.state) { upd = r.state; render(); } else toast(r.message || 'The update check failed.', 'error');
  }
  else if (b.dataset.a === 'updInstall') {
    const ok = await confirmBox(`Update the companion to ${upd.available.version}?`, 'It is downloaded from GitHub and checked against its published checksum. Then Windows asks for permission, and Setup closes the companion, updates it and starts it again. Pairings and history are kept.', 'Update');
    if (!ok) return;
    const r = await post('/api/update', { action: 'install' }).catch(e => ({ ok: false, message: e.message }));
    if (!r.ok) toast(r.message || 'The update could not start.', 'error', 6000);
    refresh();
  }
  else if (b.dataset.a === 'pause') { await action(live.meta.paused ? 'resume' : 'pause'); await live.poll(); render(); }
  else if (b.dataset.remove) {
    const ok = await confirmBox(`Remove ${b.dataset.name}?`, `${b.dataset.name} will no longer be able to see this PC's traffic. To see it again, it has to pair again with a new code.`, 'Remove', true);
    if (ok) { await companion('remove', { id: b.dataset.remove }); toast(`${b.dataset.name} can no longer see this PC.`, 'ok'); }
  }
});
main.addEventListener('change', async e => {
  if (e.target.id === 'c-autoupd') {
    auto = e.target.checked;
    await saveSettings({ checkForUpdates: auto }).catch(err => toast(err.message, 'error'));
    toast(auto ? 'The companion checks for new versions once a day.' : 'Automatic update checks are off.', 'ok');
    refresh();
  }
  else if (e.target.id === 'c-allow') {
    await companion('allowChanges', { on: e.target.checked });
    toast(e.target.checked ? 'Paired PCs can now make changes here.' : 'Paired PCs can now only look.', 'ok');
  }
});

// Live numbers once a second; the companion status (pairing, paired PCs) every few seconds.
let lastStatus = 0;
live.subscribe(() => {
  modePill();
  if (Date.now() - lastStatus > 3000) { lastStatus = Date.now(); refresh(); }
  else if (st) render();
});
window.chrome?.webview?.addEventListener('message', () => refresh());
applyTheme();
refresh();
live.start(1000);
