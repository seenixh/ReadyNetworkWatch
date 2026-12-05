// "Monitored PCs" in the sidebar: this PC first, then the companion PCs paired with it. Clicking one shows its data
// on every page. Also the header's PC name, the Add a PC dialog and the right-click menu (rename, remove).
import { pc, api, post, loadDevices, selectPc, live, remoteInfo } from './api.js';
import { $, h, esc, icon, toast, confirmBox, fmtAgo } from './util.js';

/** Where the newest alert already seen is remembered, per PC (this PC keeps the key it always had). */
export const seenKey = (id = pc.id) => id ? `ta-alerts-seen:${id}` : 'ta-alerts-seen';

function unseen(id, alerts) {
  const seen = +localStorage.getItem(seenKey(id)) || 0;
  return (alerts || []).filter(a => a.id > seen && a.severity !== 'info').length;
}

function state(d) {
  if (d.self) return ['on', 'Online'];
  if (d.revoked) return ['bad', 'No longer accepts this PC'];
  return d.online ? ['on', 'Online'] : ['off', 'Offline'];
}

function hoverText(d) {
  if (d.self) return `${d.name} — this PC`;
  const [, st] = state(d);
  const lines = [`${d.name}${d.machine && d.machine !== d.name ? ` (${d.machine})` : ''}`, `${st} · ${d.host}`];
  if (d.lastSeen) lines.push(`Last data ${fmtAgo(d.lastSeen)}`);
  if (!d.online && d.error) lines.push(d.error);
  if (d.online && d.readOnly) lines.push('View only (changes are off in its companion)');
  if (d.paused) lines.push('Monitoring is paused there');
  return lines.join('\n');
}

/** The sidebar list. Called when the PCs' state changes and on every live update (for the alert counts). */
export function renderPcs() {
  const list = $('#pc-list');
  if (!list || !pc.loaded) return;
  const rows = [{ id: '', name: pc.selfName || 'This PC', self: true, alerts: pc.selfAlerts }, ...pc.devices];
  const html = rows.map(d => {
    const on = d.self ? !pc.id : d.id === pc.id;
    // The selected PC's alerts come from the live feed (fresher than the 5-second PC list).
    const n = unseen(d.id, on && live.alerts.length ? live.alerts : d.alerts);
    const [cls] = state(d);
    return `<a class="pc${on ? ' on' : ''}" href="#" data-id="${esc(d.id)}" title="${esc(hoverText(d))}" ${on ? 'aria-current="true"' : ''}>
      <i class="pc-dot ${cls}"></i><span class="pc-name">${esc(d.name)}</span>${d.self ? '<span class="pc-self">· this PC</span>' : ''}
      ${n ? `<span class="count hot" title="${n} new alert${n === 1 ? '' : 's'}">${n}</span>` : ''}</a>`;
  }).join('');
  if (list.dataset.html !== html) { list.innerHTML = html; list.dataset.html = html; }
}

/** The PC name beside the page title, so it's always clear whose traffic is on screen. */
export function renderChip() {
  const chip = $('#pc-chip');
  if (!chip) return;
  const r = remoteInfo();
  chip.hidden = !pc.devices.length && !pc.id;
  if (chip.hidden) return;
  const name = r?.name || pc.name || pc.selfName;
  chip.className = 'pc-chip' + (pc.id ? ' remote' : '');
  chip.innerHTML = `${icon('pc', 14)}<span>${esc(name)}</span>${r?.readOnly && r.online ? '<em>view only</em>' : ''}`;
  chip.title = pc.id ? `Showing ${name}${r?.readOnly ? '. View only: turn on “Allow paired PCs to make changes” in its companion to block, pause or change settings from here.' : ''}`
    : `Showing ${name} (this PC)`;
}

export async function refreshPcs() {
  try { await loadDevices(); }
  catch { return; }
  // The PC shown was removed (here or from another window): back to this PC.
  if (pc.id && !pc.devices.some(d => d.id === pc.id)) selectPc('');
  renderPcs();
  renderChip();
}

// ---------------------------------------------------------------- clicks and the right-click menu

$('#pc-list')?.addEventListener('click', e => {
  const a = e.target.closest('a.pc');
  if (!a) return;
  e.preventDefault();
  selectPc(a.dataset.id);
});

$('#pc-list')?.addEventListener('contextmenu', e => {
  const a = e.target.closest('a.pc');
  if (!a) return;
  e.preventDefault();
  const d = pc.devices.find(x => x.id === a.dataset.id);
  document.querySelector('.ctx-menu')?.remove();
  const menu = h('div', { class: 'panel ctx-menu', style: { left: e.clientX + 'px', top: e.clientY + 'px' } });
  menu.innerHTML = `<button data-a="show">${icon('eye', 14)} Show ${esc(d?.name || pc.selfName)}</button>`
    + (d ? `<button data-a="rename">${icon('edit', 14)} Rename…</button><button data-a="remove">${icon('x', 14)} Remove and stop viewing…</button>
       <div class="dim" style="font-size:11px;padding:4px 10px">${esc(d.host)} · ${d.version ? 'version ' + esc(d.version) : 'version unknown'}</div>`
      : `<button data-a="add">${icon('plus', 14)} Add a PC…</button>`);
  document.body.append(menu);
  const r = menu.getBoundingClientRect();
  if (r.bottom > innerHeight - 8) menu.style.top = Math.max(8, innerHeight - r.height - 8) + 'px';
  const close = () => { menu.remove(); document.removeEventListener('pointerdown', outside, true); };
  const outside = ev => { if (!menu.contains(ev.target)) close(); };
  setTimeout(() => document.addEventListener('pointerdown', outside, true));
  menu.addEventListener('click', async ev => {
    const act = ev.target.closest('button')?.dataset.a;
    if (!act) return;
    close();
    if (act === 'show') selectPc(a.dataset.id);
    else if (act === 'add') addPcDialog();
    else if (act === 'rename') renamePc(d);
    else if (act === 'remove') removePc(d);
  });
});

$('#pc-add')?.addEventListener('click', () => addPcDialog());

export async function renamePc(d) {
  const name = await askText(`Rename ${d.name}`, 'The name shown for this PC in Ready Network Watch. The PC itself keeps its Windows name.', d.name, 'Rename');
  if (name == null) return;
  const r = await post('/api/devices/rename', { id: d.id, name }, { local: true });
  if (!r.ok) { toast(r.message || 'Not renamed', 'error'); return; }
  await refreshPcs();
}

export async function removePc(d) {
  const ok = await confirmBox(`Remove ${d.name}?`,
    `This PC stops showing ${d.name}'s traffic, and ${d.name} is told to forget this PC (if it is on the network now). ${d.name} keeps recording its own history. To see it again, pair again with a new code.`,
    'Remove', true);
  if (!ok) return;
  await post('/api/devices/remove', { id: d.id }, { local: true });
  if (pc.id === d.id) selectPc('');
  localStorage.removeItem(seenKey(d.id));
  await refreshPcs();
  toast(`${d.name} was removed.`, 'ok');
}

/** A small text prompt (resolves to the text, or null when cancelled). */
function askText(title, body, value, okLabel) {
  return new Promise(resolve => {
    const dlg = h('dialog', { class: 'dlg' });
    dlg.innerHTML = `<h3></h3><p></p><input class="input" maxlength="40" style="width:100%"><div class="dlg-actions"><button class="btn ghost" value="no">Cancel</button><button class="btn primary" value="yes"></button></div>`;
    dlg.querySelector('h3').textContent = title;
    dlg.querySelector('p').textContent = body;
    dlg.querySelector('[value=yes]').textContent = okLabel;
    const input = dlg.querySelector('input');
    input.value = value || '';
    const done = v => { dlg.close(); dlg.remove(); resolve(v); };
    dlg.addEventListener('click', e => {
      const v = e.target.closest('button')?.value;
      if (v === 'yes') done(input.value.trim() || null); else if (v) done(null);
    });
    input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); done(input.value.trim() || null); } });
    dlg.addEventListener('cancel', () => { dlg.remove(); resolve(null); });
    document.body.append(dlg);
    dlg.showModal();
    input.select();
  });
}

// ---------------------------------------------------------------- Add a PC

export function addPcDialog() {
  const dlg = h('dialog', { class: 'dlg dlg-wide add-pc' });
  dlg.innerHTML = `
    <h3>Add a PC</h3>
    <p class="muted">On the other PC, install Ready Network Watch and choose <b>Companion</b>. Open the companion there, click
      <b>Show a pairing code</b>, then pick the PC here and type its code.</p>
    <div class="add-pc-h"><b>On your network</b><span class="grow"></span><button class="btn sm ghost" data-a="scan">${icon('refresh', 14)} Look again</button></div>
    <div class="add-pc-list" id="ap-list"><div class="dim">Looking for companions…</div></div>
    <label class="add-pc-field"><span>Or its name or IP address</span><input class="input" id="ap-addr" placeholder="e.g. MEDIAPC or 192.168.1.20" autocomplete="off" spellcheck="false"></label>
    <label class="add-pc-field"><span>Pairing code</span><input class="input mono ap-code" id="ap-code" inputmode="numeric" maxlength="7" placeholder="000 000" autocomplete="off"></label>
    <div class="add-pc-msg" id="ap-msg" role="status"></div>
    <div class="dlg-actions"><button class="btn ghost" value="close">Close</button><button class="btn primary" value="pair">${icon('link', 14)} Pair</button></div>`;
  document.body.append(dlg);
  dlg.showModal();
  const addr = dlg.querySelector('#ap-addr'), code = dlg.querySelector('#ap-code'), msg = dlg.querySelector('#ap-msg');
  let found = [], busy = false;

  const say = (text, kind = '') => { msg.className = 'add-pc-msg ' + kind; msg.textContent = text; };

  async function scan() {
    const list = dlg.querySelector('#ap-list');
    list.innerHTML = '<div class="dim"><span class="st-spin"></span> Looking for companions…</div>';
    try { found = (await api('/api/devices/discover', { local: true })).found || []; }
    catch (e) { found = []; }
    if (!dlg.isConnected) return;
    list.innerHTML = found.length ? found.map(f => `
      <button class="add-pc-item${addr.value === f.address ? ' on' : ''}" data-addr="${esc(f.address)}" ${f.paired ? 'disabled' : ''}>
        ${icon('pc', 18)}<span class="grow"><b>${esc(pc.devices.find(d => d.id === f.id)?.name || f.name)}</b><span class="dim">${esc(f.address)}${f.version ? ' · ' + esc(f.version) : ''}</span></span>
        ${f.paired ? '<span class="badge">Already added</span>' : f.pairing ? '<span class="badge good">Showing a code</span>' : ''}
      </button>`).join('')
      : `<div class="dim">No companions answered. Check that the companion is running on the other PC and that both PCs are on the same network, or type its address below.</div>`;
    // One PC showing a code: pick it for the user.
    const open = found.filter(f => f.pairing && !f.paired);
    if (!addr.value && open.length === 1) { addr.value = open[0].address; mark(); code.focus(); }
  }
  function mark() { dlg.querySelectorAll('.add-pc-item').forEach(b => b.classList.toggle('on', b.dataset.addr === addr.value)); }

  async function pair() {
    if (busy) return;
    const c = code.value.replace(/\D/g, '');
    if (!addr.value.trim()) { say('Choose a PC above, or type its name or IP address.', 'bad'); addr.focus(); return; }
    if (c.length !== 6) { say('Type the 6-digit code shown on the other PC.', 'bad'); code.focus(); return; }
    busy = true;
    say('Pairing…');
    dlg.querySelector('[value=pair]').disabled = true;
    try {
      const r = await post('/api/devices/pair', { address: addr.value.trim(), code: c }, { local: true });
      if (!r.ok) { say(r.message || 'Pairing failed.', 'bad'); return; }
      await refreshPcs();
      dlg.close(); dlg.remove();
      toast(r.message, 'ok', 5000);
      if (r.id) selectPc(r.id);
    } catch (e) { say(e.message, 'bad'); }
    finally { busy = false; if (dlg.isConnected) dlg.querySelector('[value=pair]').disabled = false; }
  }

  dlg.addEventListener('click', e => {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.addr) { addr.value = b.dataset.addr; mark(); code.focus(); }
    else if (b.dataset.a === 'scan') scan();
    else if (b.value === 'pair') pair();
    else if (b.value === 'close') { dlg.close(); dlg.remove(); }
  });
  addr.addEventListener('input', mark);
  code.addEventListener('input', () => {
    const d = code.value.replace(/\D/g, '').slice(0, 6);
    code.value = d.length > 3 ? `${d.slice(0, 3)} ${d.slice(3)}` : d;
  });
  code.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); pair(); } });
  dlg.addEventListener('cancel', () => dlg.remove());
  scan();
}
