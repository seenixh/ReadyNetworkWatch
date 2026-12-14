// The Updates card: this PC's copy of Ready Network Watch (or of the companion) and new versions from GitHub Releases.
// Shown in Settings › Updates and in the companion's window. The engine checks, downloads and verifies; the card shows
// what it knows and passes on the clicks. Updates go in only when Download and install is clicked (Setup needs
// administrator rights), and Setup opens the app again afterwards on this card, which then says how it went.
import { api, post, saveSettings } from './api.js';
import { esc, icon, fmtBytes, toast } from './util.js';

const BUSY = ['downloading', 'starting', 'waiting', 'closing'];

/** "today at 9:56 PM", "yesterday at 9:56 PM", "on December 3 at 9:56 PM" */
function when(t) {
  const d = new Date(t), now = new Date();
  const time = d.toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });
  const day = new Date(now.getFullYear(), now.getMonth(), now.getDate());
  const diff = Math.round((day - new Date(d.getFullYear(), d.getMonth(), d.getDate())) / 86_400_000);
  if (diff === 0) return `today at ${time}`;
  if (diff === 1) return `yesterday at ${time}`;
  return `on ${d.toLocaleDateString(undefined, { month: 'long', day: 'numeric', ...(d.getFullYear() !== now.getFullYear() ? { year: 'numeric' } : {}) })} at ${time}`;
}

const row = (title, desc, ctl = '', cls = '') =>
  `<div class="set-row ${cls}"><div><div class="t">${title}</div>${desc ? `<div class="d">${desc}</div>` : ''}</div>${ctl ? `<div class="ctl">${ctl}</div>` : ''}</div>`;

/**
 * Puts the Updates card into <section> el and keeps it current. openUrl opens a web page outside the app.
 * onState(state) hears each state (for a "new version" note elsewhere). Returns { refresh, destroy, state }.
 */
export function mountUpdates(el, { openUrl, onState } = {}) {
  let state = null, timer = 0, gone = false;
  el.classList.add('upd-card');
  el.innerHTML = `
    <div class="card-h"><h2>${icon('download', 16)} Updates and source code</h2></div>
    <p class="upd-intro d"></p>
    <div class="upd-ver"></div>
    <div class="upd-lines" aria-live="polite"></div>
    <div class="upd-new" hidden>
      <div class="upd-new-h"></div>
      <div class="upd-notes" tabindex="0" aria-label="What's new"></div>
      <div class="upd-prog" hidden><div class="progress"><i></i></div><span class="d"></span></div>
      <div class="upd-acts"></div>
      <p class="upd-how d"></p>
    </div>
    ${row('Check for updates automatically', 'About once a day, in the background.',
      '<label class="switch"><input type="checkbox" id="upd-auto"><span></span></label>')}
    <p class="upd-click d">Updates are installed only when you click <b>Download and install</b>, because Setup needs administrator rights.</p>
    ${row('What a check sends', 'Only a request to GitHub for the newest release, like opening the releases page in a browser. Nothing about you, this PC or its traffic.')}
    ${row('Source code', '<a href="https://github.com/seenixh/ReadyNetworkWatch" data-ext>github.com/seenixh/ReadyNetworkWatch</a>',
      `<a class="btn" href="https://github.com/seenixh/ReadyNetworkWatch/releases" data-ext>${icon('external', 14)} All releases</a>
       <a class="btn" href="https://github.com/seenixh/ReadyNetworkWatch/issues" data-ext>${icon('external', 14)} Report a problem or suggest an idea</a>`)}`;
  const $ = s => el.querySelector(s);
  const set = (sel, html) => { const x = $(sel); if (x.dataset.html !== html) { x.dataset.html = html; x.innerHTML = html; } return x; };
  const open = url => openUrl ? openUrl(url) : window.open(url, '_blank', 'noopener');

  async function refresh(next) {
    if (gone) return;
    state = next || await api('/api/update', { local: true }).catch(() => state);
    if (gone || !state) return;
    render();
    onState?.(state);
    clearTimeout(timer);
    timer = setTimeout(() => refresh(), state.checking || BUSY.includes(state.phase) ? 700 : 10_000);
  }

  function render() {
    const u = state, a = u.available, busy = BUSY.includes(u.phase), downloading = u.phase === 'downloading';
    $('.upd-intro').textContent = `New versions of ${u.product} are published on GitHub. The app can look for them and install one when you click.`;
    set('.upd-ver', row(`Version ${esc(u.current)}`,
      u.lastChecked ? `Last checked ${esc(when(u.lastChecked))}.` : 'Not checked yet.',
      `<button class="btn" data-u="check" ${u.checking || busy ? 'disabled' : ''}>${icon('refresh', 14)} Check for updates</button>`));
    set('.upd-lines', [
      u.updated ? `<p class="upd-ok">${icon('check', 14)} ${esc(u.updated)}</p>` : '',
      u.status ? `<p class="d">${esc(u.status)}</p>` : '',
      u.problem ? `<p class="upd-problem">${icon('alert', 14)} ${esc(u.problem)}</p>` : '',
      u.demo && !a && !u.status && !u.problem ? '<p class="d">Demo mode doesn\'t check on its own or install updates.</p>' : '',
    ].join(''));

    const auto = $('#upd-auto');
    if (document.activeElement !== auto) auto.checked = u.auto !== false;

    const box = $('.upd-new');
    box.hidden = !a;
    if (!a) return;
    const released = a.published ? `Released ${new Date(a.published).toLocaleDateString(undefined, { month: 'long', day: 'numeric', year: 'numeric' })}` : '';
    set('.upd-new-h', `<b>Version ${esc(a.version)} is available${a.skipped ? ' (skipped)' : ''}</b>
      <span class="d">${[released, a.size ? `${fmtBytes(a.size)} download` : ''].filter(Boolean).join(' · ')}</span>`);
    const notes = $('.upd-notes');
    const text = a.notes || 'No notes were published for this version.';
    if (notes.textContent !== text) notes.textContent = text;
    const prog = $('.upd-prog');
    prog.hidden = !downloading;
    prog.querySelector('i').style.width = `${Math.round((u.progress || 0) * 100)}%`;
    prog.querySelector('span').textContent = downloading ? `${Math.round((u.progress || 0) * 100)}%` : '';
    set('.upd-acts', `
      <button class="btn primary" data-u="install" ${u.demo || (busy && !downloading) ? 'disabled' : ''}>${icon(downloading ? 'x' : 'download', 14)} ${downloading ? 'Cancel' : busy ? 'Installing…' : 'Download and install'}</button>
      <button class="btn" data-u="page">${icon('external', 14)} Release page</button>
      <button class="btn" data-u="skip" ${busy ? 'disabled' : ''}>${a.skipped ? 'Don’t skip it' : 'Skip this version'}</button>`);
    $('.upd-how').textContent = u.how || '';
  }

  el.addEventListener('click', async e => {
    const ext = e.target.closest('a[data-ext]');
    if (ext) { e.preventDefault(); open(ext.href); return; }
    const b = e.target.closest('[data-u]');
    if (!b || b.disabled) return;
    const what = b.dataset.u;
    if (what === 'page') { if (state?.available?.url) open(state.available.url); return; }
    b.disabled = true;
    const r = await post('/api/update', { action: what }, { local: true }).catch(err => ({ ok: false, message: err.message }));
    if (r.ok === false && r.message) toast(r.message, 'error', 6000);
    refresh(r.state);
  });
  el.addEventListener('change', async e => {
    if (e.target.id !== 'upd-auto') return;
    const on = e.target.checked;
    try {
      await saveSettings({ checkForUpdates: on }, { local: true });
      toast(on ? `${state?.product || 'Ready Network Watch'} checks for new versions about once a day.` : 'Automatic update checks are off.', 'ok', 3000);
    } catch (err) { toast('Could not save: ' + err.message, 'error'); }
    refresh();
  });

  refresh();
  return {
    refresh,
    get state() { return state; },
    destroy() { gone = true; clearTimeout(timer); },
  };
}
