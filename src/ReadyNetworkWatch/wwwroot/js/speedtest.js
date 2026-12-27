// Speed tests, shared by the Network page and the widget: state polling, starting tests (with M-Lab consent),
// and small renderers for results and the live readout. All speeds are bits per second.
import { api, post, action, logError } from './api.js';
import { h, esc, icon, fmtBits, fmtAgo, netIcon } from './util.js';
import { openExternal } from './details.js';

export const MLAB_PRIVACY = 'https://www.measurementlab.net/privacy/';

/** Polls /api/speedtest: quickly while a test runs, slowly otherwise, and only while something is listening. */
class SpeedStore {
  constructor() { this.state = null; this.listeners = new Set(); this.timer = null; this.busy = false; }

  subscribe(fn) {
    this.listeners.add(fn);
    if (this.state) fn(this.state);
    this.poll();
    return () => { this.listeners.delete(fn); if (!this.listeners.size) { clearTimeout(this.timer); this.timer = null; } };
  }

  async poll() {
    clearTimeout(this.timer);
    if (this.busy) return;
    this.busy = true;
    try {
      this.state = await api('/api/speedtest');
      for (const fn of this.listeners) { try { fn(this.state); } catch (e) { logError(e); } }
    } catch { }
    finally { this.busy = false; }
    if (this.listeners.size) this.timer = setTimeout(() => this.poll(), this.state?.running ? 300 : document.hidden ? 30_000 : 6_000);
  }

  /** Starts a test; resolves { ok, message } or { consent: true } when the internet test needs the user's agreement first. */
  async start(kind, opts = {}) {
    const r = await post('/api/speedtest/start', { kind, adapter: opts.adapter || null, peer: opts.peer || null, code: opts.code || null, device: opts.device || null });
    if (!r.ok && r.message === 'consent') return { consent: true };
    setTimeout(() => this.poll(), 150);
    return r;
  }

  async cancel() { await post('/api/speedtest/cancel'); setTimeout(() => this.poll(), 200); }

  async consent(accept) { await action('speedConsent', { accept }); await this.poll(); }

  async receiver(on) { const r = await post('/api/speedtest/receiver', { on }); await this.poll(); return r; }
}

export const speed = new SpeedStore();

export const CONSENT_TITLE = 'Run the internet speed test?';
export const CONSENT_TEXT = 'The internet test is run by Measurement Lab (M-Lab), a research group that measures internet performance. '
  + 'It uses about 10 seconds of download and 10 seconds of upload at full speed, which can be several hundred MB on a fast connection. '
  + 'M-Lab publishes every result as open data, including your public IP address. Nothing else from Ready Network Watch is sent.';

/** Asks before the first internet test; resolves true when the user agrees. */
export function consentDialog() {
  return new Promise(resolve => {
    const dlg = h('dialog', { class: 'dlg' });
    dlg.innerHTML = `<h3>${esc(CONSENT_TITLE)}</h3><p>${esc(CONSENT_TEXT)}</p>
      <p><a href="#" data-pp>Read M-Lab’s privacy policy</a> · You can withdraw this in Settings → Data &amp; privacy.</p>
      <div class="dlg-actions"><button class="btn ghost" value="no">Cancel</button><button class="btn primary" value="yes">Agree and run</button></div>`;
    dlg.querySelector('[data-pp]').onclick = e => { e.preventDefault(); openExternal(MLAB_PRIVACY); };
    dlg.addEventListener('click', e => {
      const v = e.target.closest('button')?.value;
      if (v) { dlg.close(); dlg.remove(); resolve(v === 'yes'); }
    });
    dlg.addEventListener('cancel', () => { dlg.remove(); resolve(false); });
    document.body.append(dlg);
    dlg.showModal();
  });
}

/** "Wi-Fi · Home-5G" */
export function adapterLabel(r) {
  const kind = { wifi: 'Wi-Fi', ethernet: 'Ethernet', vpn: 'VPN', cellular: 'Mobile' }[r.adapterKind] || r.adapter || '';
  return [kind, r.network && r.network !== kind ? r.network : ''].filter(Boolean).join(' · ');
}

export const KIND_LABEL = { internet: 'Internet', local: 'To your router', peer: 'To another PC' };

/** The main figures of a result as short HTML ("↓ 412 Mbps ↑ 38 Mbps · 12 ms"). */
export function resultFigures(r) {
  if (r.error) return `<span class="st-err">${esc(r.error)}</span>`;
  const ms = v => v == null ? '' : `${v < 10 ? v.toFixed(1) : Math.round(v)} ms`;
  if (r.kind === 'local') {
    return [r.ping != null ? `<b>${ms(r.ping)}</b> to router` : '', r.jitter != null ? `jitter ${ms(r.jitter)}` : '',
      r.loss != null ? `${r.loss ? r.loss.toFixed(r.loss < 10 ? 1 : 0) : 0}% loss` : '', r.link && !/link/i.test(r.detail || '') ? `link ${fmtBits(r.link)}` : '']
      .filter(Boolean).join(' · ');
  }
  return [`<span class="st-d">↓ <b>${fmtBits(r.down)}</b></span>`, `<span class="st-u">↑ <b>${fmtBits(r.up)}</b></span>`,
    r.ping != null ? `${ms(r.ping)} ping` : '', r.loadedPing != null && r.kind === 'internet' ? `${ms(r.loadedPing)} busy` : '']
    .filter(Boolean).join(' · ');
}

/** One history line: icon, what was tested and where, figures, when. */
export function resultRow(r, now = Date.now()) {
  const where = r.kind === 'internet' ? (r.server || 'M-Lab') : r.kind === 'peer' ? r.server : adapterLabel(r);
  return `<div class="st-row" data-id="${r.id}">
    <span class="st-ic">${r.kind === 'internet' ? icon('globe', 15) : r.kind === 'peer' ? icon('pc', 15) : netIcon(r.adapterKind, 15)}</span>
    <span class="st-what"><b>${esc(KIND_LABEL[r.kind] || r.kind)}</b><span class="dim">${esc(where || '')}${r.kind !== 'local' && adapterLabel(r) ? ` · via ${esc(adapterLabel(r))}` : ''}</span>${r.detail ? `<span class="st-detail dim">${esc(r.detail)}</span>` : ''}</span>
    <span class="st-fig">${resultFigures(r)}</span>
    <span class="st-when dim" title="${esc(new Date(r.t).toLocaleString())}">${esc(fmtAgo(r.t, now))}</span>
  </div>`;
}

/** The newest result of each kind (local tests: one per adapter). */
export function latest(history) {
  const out = [], seen = new Set();
  for (const r of history || []) {
    const k = r.kind === 'local' ? `local|${r.adapter}` : r.kind;
    if (seen.has(k)) continue;
    seen.add(k); out.push(r);
  }
  return out;
}

const PHASE = { locate: 'Finding a server', ping: 'Measuring latency', download: 'Download', upload: 'Upload', done: 'Done', error: 'Failed', cancelled: 'Stopped' };

/**
 * Live readout of the running (or just finished) test: phase, a big current figure, a progress bar and the
 * samples so far (download and upload on one shared scale).
 */
export function progressHtml(cur, compact = false) {
  if (!cur) return '';
  const running = !cur.ended;
  const phase = PHASE[cur.phase] || cur.phase;
  let big;
  if (running && cur.kind === 'local' && cur.pings?.length) {
    const last = cur.pings[cur.pings.length - 1];
    big = `<b>${last < 10 ? last.toFixed(1) : Math.round(last)}</b><small>ms</small>`;
  } else if (!running && cur.kind === 'local' && cur.results?.some(r => r.ping != null)) {
    const pings = cur.results.filter(r => r.ping != null).map(r => r.ping);
    const best = Math.min(...pings);
    big = `<b>${best < 10 ? best.toFixed(1) : Math.round(best)}</b><small>ms to router${pings.length > 1 ? ' (best connection)' : ''}</small>`;
  } else if (cur.now > 0) {
    const [v, u] = fmtBits(cur.now).split(' ');
    big = `<b>${v}</b><small>${u}</small>`;
  } else if (!running && cur.results?.length && cur.kind !== 'local') {
    const r = cur.results[0];
    const [v, u] = fmtBits(r.down).split(' ');
    big = `<b>${v}</b><small>${u} down</small>`;
  } else big = `<b class="dim">—</b>`;
  const samples = cur.kind === 'local' ? null : [...(cur.down || []), ...(cur.up || [])];
  const max = Math.max(1, ...(samples || [1]));
  const bars = samples?.length ? `<div class="st-samples">${(cur.down || []).map(v => `<i class="d" style="height:${Math.max(4, v / max * 100)}%"></i>`).join('')}${(cur.up || []).map(v => `<i class="u" style="height:${Math.max(4, v / max * 100)}%"></i>`).join('')}</div>` : '';
  return `<div class="st-live ${compact ? 'compact' : ''} ${cur.phase}">
    <div class="st-phase">${running ? '<span class="st-spin"></span>' : ''}<span>${esc(running ? cur.label || phase : cur.error || `${KIND_LABEL[cur.kind] || ''} · finished`)}</span>${cur.server ? `<span class="dim trunc">${esc(cur.kind === 'local' ? `router ${cur.server}` : cur.server)}</span>` : ''}</div>
    <div class="st-big ${cur.phase === 'upload' ? 'u' : 'd'}">${big}</div>
    ${running ? `<div class="progress"><i style="width:${Math.round((cur.pct || 0) * 100)}%"></i></div>` : ''}
    ${bars}
  </div>`;
}
