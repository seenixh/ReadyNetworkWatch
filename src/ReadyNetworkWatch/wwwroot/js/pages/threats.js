// Threat lists: opt-in public blocklists of servers used for spam, malware and botnets, and the servers on them that
// the PC shown talked to this session. Everything here is off until the user turns it on: the warnings and each list.
import { api, post, live, getSettings, saveSettings, remoteInfo, pcLabel } from '../api.js';
import { esc, icon, appIcon, fmtNum, fmtAgo, fmtBytes, toast } from '../util.js';
import { openHost, appName } from '../details.js';

let st = null;

const sw = (id, on) => `<label class="switch"><input type="checkbox" id="${id}" ${on ? 'checked' : ''}><span></span></label>`;
const row = (title, desc, ctl) => `<div class="set-row"><div><div class="t">${title}</div>${desc ? `<div class="d">${desc}</div>` : ''}</div><div class="ctl">${ctl}</div></div>`;

export async function mount(el, { setTitle }) {
  setTitle('Threat lists', 'Warnings when an app on your PC talks to a known-bad server');
  st = { el, s: null, hitsKey: '' };
  el.innerHTML = `
    <div class="page-pad settings threats">
      <section class="card" id="thr-main">
        <div class="card-h"><h2>${icon('shieldAlert', 16)} Threat lists</h2><span class="sub">warnings about known-bad servers</span></div>
        <div class="about"><p>Ready Network Watch can download public blocklists of servers used for spam, malware and botnets, and warn you
          when an app connects to one. Checks run on the PC that records the traffic: nothing about your traffic is sent anywhere.
          Everything here is off until you turn it on: the warnings, and each list. While the warnings are on, the lists you choose
          are downloaded from their publishers every few hours (a few hundred KB).</p></div>
        <div id="thr-enabled"></div>
        <div id="thr"></div>
      </section>
      <section class="card" id="thr-hits">
        <div class="card-h"><h2>${icon('alert', 16)} Blocklisted servers this session</h2><span class="grow"></span>
          <a class="btn sm" href="#/alerts">${icon('bell', 14)} Alerts</a></div>
        <div id="hits"></div>
      </section>
    </div>`;
  st.s = await getSettings(true).catch(() => ({}));
  if (!st) return;
  await render();
  renderHits();
  st.unsub = live.subscribe(() => renderHits());
}

export function unmount() { clearTimeout(st?.timer); st?.unsub?.(); st = null; }

/** A paired PC that only allows viewing: show its lists, but nothing can be switched from here. */
const viewOnly = () => !!remoteInfo()?.readOnly;

async function render() {
  if (!st) return;
  const t = st.s.threats || {};
  const stat = await api('/api/threats').catch(() => null);
  if (!st) return;
  const ro = viewOnly();
  const anyList = !!(t.spamhaus || t.feodo || t.customUrls?.length || stat?.demo);

  st.el.querySelector('#thr-enabled').innerHTML = row('Warn about known-bad servers',
    stat?.demo ? 'Demo mode uses a made-up sample list instead of downloading.'
      : t.enabled && !anyList ? '<span style="color:var(--serious)">On, but no list is chosen yet: turn on at least one list below.</span>'
        : 'Off until you turn it on. Choose the lists below; nothing is downloaded while this is off.',
    sw('thrEnabled', t.enabled === true))
    + (ro ? `<p class="muted" style="margin:8px 0 0">${icon('info', 13)} View only: to change these from here, turn on <b>Allow paired PCs to make changes</b> in the companion on ${esc(pcLabel())}.</p>` : '');

  const src = id => stat?.sources?.find(x => x.id === id);
  const status = (on, ...ids) => {
    if (!on) return '<span class="dim">Off</span>';
    if (!t.enabled) return '<span class="dim">Chosen · turn on the warnings above to use it</span>';
    const xs = ids.map(src).filter(Boolean);
    if (!xs.length) return '<span class="dim">Not in use</span>';
    const err = xs.find(x => x.error)?.error;
    const upd = Math.max(0, ...xs.map(x => x.updated || 0));
    const n = xs.reduce((a, x) => a + (x.entries || 0), 0);
    return `${err ? `<span style="color:var(--serious)">${esc(err)}</span> · ` : ''}${upd ? `${fmtNum(n)} entr${n === 1 ? 'y' : 'ies'} · updated ${esc(fmtAgo(upd))}` : stat.updating ? 'Downloading…' : 'Not downloaded yet'}`;
  };
  const builtIn = stat?.demo
    ? [row('Sample list (demo)', `Made-up entries, so you can see a warning in demo mode. ${status(true, 'demo')}`, '')]
    : [
      row(`Spamhaus DROP <span class="dim" style="font-weight:400">· spamhaus.org</span>`, `Networks hijacked or run by spammers and cyber-criminals (IPv4 and IPv6). ${status(t.spamhaus === true, 'spamhaus-v4', 'spamhaus-v6')}`, sw('thrSpamhaus', t.spamhaus === true)),
      row(`Feodo Tracker <span class="dim" style="font-weight:400">· abuse.ch</span>`, `Botnet command-and-control servers. Often empty, which means no active ones are known right now. ${status(t.feodo === true, 'feodo')}`, sw('thrFeodo', t.feodo === true)),
    ];
  const custom = (t.customUrls || []).map(u => {
    const s = stat?.sources?.find(x => x.url === u);
    return row(`<span class="mono" style="font-weight:400;word-break:break-all">${esc(u)}</span>`, `Added by you. ${s ? status(true, s.id) : status(true)}`,
      `<button class="btn sm" data-thr-del="${esc(u)}">Remove</button>`);
  });
  const box = st.el.querySelector('#thr');
  box.innerHTML = builtIn.join('') + custom.join('') + (stat?.demo ? '' : row('Add a list', 'The https:// address of a plain-text list with one IP address, network (like <span class="mono">198.51.100.0/24</span>) or host name per line. Hosts files work too. Some lists need a free key in the address.',
      `<input class="input" id="thrUrl" style="width:240px" placeholder="https://…/blocklist.txt" autocomplete="off"><button class="btn" data-a="thrAdd">${icon('plus', 14)} Add</button>`))
    + row('Update now', t.enabled ? `${stat?.total ? `${fmtNum(stat.total)} entries in use.` : ''} Lists refresh on their own every few hours; a list is never fetched more than once an hour.` : 'Turn the warnings on first.',
      `<button class="btn" data-a="thrUpdate" ${t.enabled && anyList && !stat?.updating ? '' : 'disabled'}>${icon('refresh', 14)} ${stat?.updating ? 'Updating…' : 'Update'}</button>`);

  bind(t);
  if (ro) st.el.querySelectorAll('#thr-main :is(input, button)').forEach(x => { x.disabled = true; });
  clearTimeout(st.timer);
  if (stat?.updating) st.timer = setTimeout(render, 1500);
}

function bind(t) {
  const el = st.el;
  const save = async (patch, msg = 'Saved') => {
    try { st.s = await saveSettings({ threats: patch }); toast(msg, 'ok', 2500); } catch (e) { toast('Could not save: ' + e.message, 'error'); return; }
    await render();
    clearTimeout(st?.timer);
    if (st) st.timer = setTimeout(render, 2500);   // downloads start in the background
  };
  el.querySelector('#thrEnabled').onchange = e => {
    const on = e.target.checked;
    const anyList = t.spamhaus || t.feodo || t.customUrls?.length;
    save({ enabled: on }, !on ? 'Threat lists off' : anyList ? 'Threat lists on. Downloading them…' : 'Threat lists on. Now choose at least one list.');
  };
  el.querySelector('#thrSpamhaus')?.addEventListener('change', e => save({ spamhaus: e.target.checked }));
  el.querySelector('#thrFeodo')?.addEventListener('change', e => save({ feodo: e.target.checked }));
  el.querySelectorAll('[data-thr-del]').forEach(b => b.onclick = () => save({ customUrls: (t.customUrls || []).filter(x => x !== b.dataset.thrDel) }));
  const addUrl = () => {
    const input = el.querySelector('#thrUrl'), u = input.value.trim();
    if (!/^https:\/\/[^\s/]+\.[^\s]+$/i.test(u)) { toast('Enter a full https:// address.', 'error', 4000); input.focus(); return; }
    save({ customUrls: [...(t.customUrls || []), u] });
  };
  el.querySelector('[data-a=thrAdd]')?.addEventListener('click', addUrl);
  el.querySelector('#thrUrl')?.addEventListener('keydown', e => { if (e.key === 'Enter') addUrl(); });
  el.querySelector('[data-a=thrUpdate]')?.addEventListener('click', async () => {
    await post('/api/threats/update');
    toast('Checking the lists for updates…', 'info', 2500);
    clearTimeout(st.timer);
    st.timer = setTimeout(render, 800);
  });
}

/** Servers on a list that the PC talked to since Ready Network Watch started there (from the live session). */
function renderHits() {
  if (!st) return;
  const t = st.s?.threats || {};
  const hits = [...live.hosts.values()].filter(h => h.thr).sort((a, b) => (b.l || 0) - (a.l || 0));
  const key = JSON.stringify([t.enabled, hits.map(h => [h.ip, h.l, h.s, h.r, h.ac])]);
  if (key === st.hitsKey) return;
  st.hitsKey = key;
  const box = st.el.querySelector('#hits');
  if (!hits.length) {
    box.innerHTML = `<div class="empty" style="padding:14px 0">${t.enabled
      ? `None so far. ${esc(pcLabel('Your PC'))} hasn't talked to a server on your lists since Ready Network Watch started.`
      : 'Turn on the warnings above to check servers against the lists.'}</div>`;
    return;
  }
  box.innerHTML = `<div class="table-wrap"><table class="tbl"><thead><tr><th>Server</th><th>List</th><th>App</th><th class="num">Data</th><th>Last active</th></tr></thead><tbody>
    ${hits.map(h => {
      const app = h.apps?.[0];
      return `<tr class="click" data-ip="${esc(h.ip)}">
        <td><span class="trunc" style="display:block;max-width:260px" title="${esc(h.host || h.ip)}">${esc(h.host || h.ip)}</span><span class="sub mono">${esc(h.ip)}${h.cc ? ` · ${esc(h.cc)}` : ''}</span></td>
        <td><span class="badge critical">${icon('shieldAlert', 12)} ${esc(h.thr)}</span></td>
        <td>${app ? `<span class="nowrap">${appIcon(app, 16)} ${esc(appName(app))}${h.apps.length > 1 ? ` <span class="dim">+${h.apps.length - 1}</span>` : ''}</span>` : '<span class="dim">—</span>'}</td>
        <td class="num">${fmtBytes((h.s || 0) + (h.r || 0))}</td>
        <td class="nowrap">${(h.ac || 0) > 0 ? 'open now' : esc(fmtAgo(h.l))}</td></tr>`;
    }).join('')}</tbody></table></div>`;
  box.querySelectorAll('tr[data-ip]').forEach(r => r.onclick = () => openHost(r.dataset.ip));
}
