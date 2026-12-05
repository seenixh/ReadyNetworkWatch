// Shared helpers: DOM, escaping, formatting, icons, tooltip.

export const $ = (sel, root = document) => root.querySelector(sel);
export const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];

/** Escape untrusted text for use inside HTML template strings. */
export function esc(v) {
  if (v === null || v === undefined) return '';
  return String(v).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

/** Tiny element builder: h('div', {class:'x', onclick: fn}, 'text', child) */
export function h(tag, attrs = {}, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k === 'style' && typeof v === 'object') Object.assign(el.style, v);
    else if (k === 'html') el.innerHTML = v;
    else if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2), v);
    else if (k === 'dataset') Object.assign(el.dataset, v);
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const kid of kids.flat(Infinity)) {
    if (kid === null || kid === undefined || kid === false) continue;
    el.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  }
  return el;
}

export const clamp = (v, a, b) => Math.max(a, Math.min(b, v));
export const sum = (arr, f = x => x) => arr.reduce((s, x) => s + (f(x) || 0), 0);

export function debounce(fn, ms) {
  let t;
  return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); };
}

export function cssVar(name, el = document.documentElement) {
  return getComputedStyle(el).getPropertyValue(name).trim();
}

// ---------------------------------------------------------------- formatting

/** units: bytes | bits; pc: the paired PC being shown ('' = this PC), added to plain links such as app icons. */
export const prefs = { units: 'bytes', pc: '' };
/** "&pc=…" for URLs the browser loads itself (images, downloads), which can't carry the PC header. */
export const pcParam = () => prefs.pc ? `&pc=${encodeURIComponent(prefs.pc)}` : '';

export function fmtBytes(b) {
  if (b === null || b === undefined || isNaN(b)) return '—';
  const u = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  let i = 0; b = Math.max(0, b);
  while (b >= 1024 && i < u.length - 1) { b /= 1024; i++; }
  return (i === 0 ? Math.round(b) : b >= 100 ? b.toFixed(0) : b >= 10 ? b.toFixed(1) : b.toFixed(2)) + ' ' + u[i];
}

export function fmtRate(bps) {
  if (bps === null || bps === undefined || isNaN(bps)) return '—';
  if (prefs.units === 'bits') {
    let v = bps * 8; const u = ['bps', 'Kbps', 'Mbps', 'Gbps']; let i = 0;
    while (v >= 1000 && i < u.length - 1) { v /= 1000; i++; }
    return (i === 0 ? Math.round(v) : v >= 100 ? v.toFixed(0) : v.toFixed(1)) + ' ' + u[i];
  }
  return fmtBytes(bps) + '/s';
}

export function fmtNum(n) {
  if (n === null || n === undefined) return '—';
  if (Math.abs(n) >= 1e6) return (n / 1e6).toFixed(n >= 1e7 ? 0 : 1) + 'M';
  if (Math.abs(n) >= 1e4) return (n / 1e3).toFixed(n >= 1e5 ? 0 : 1) + 'K';
  return Math.round(n).toLocaleString();
}

export function fmtDur(ms) {
  if (ms === null || ms === undefined || ms < 0) return '—';
  const s = Math.floor(ms / 1000);
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  if (m < 60) return `${m}m ${s % 60}s`;
  const hh = Math.floor(m / 60);
  if (hh < 24) return `${hh}h ${m % 60}m`;
  return `${Math.floor(hh / 24)}d ${hh % 24}h`;
}

export function fmtAgo(t, now = Date.now()) {
  if (!t) return '—';
  const d = now - t;
  if (d < 3000) return 'just now';
  if (d < 60_000) return `${Math.round(d / 1000)}s ago`;
  if (d < 3_600_000) return `${Math.round(d / 60_000)}m ago`;
  if (d < 86_400_000) return `${Math.round(d / 3_600_000)}h ago`;
  return `${Math.round(d / 86_400_000)}d ago`;
}

export function fmtTime(t, withDate = false) {
  if (!t) return '—';
  const d = new Date(t);
  const time = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: withDate ? undefined : '2-digit' });
  if (!withDate) return time;
  const today = new Date();
  if (d.toDateString() === today.toDateString()) return 'Today ' + time;
  return d.toLocaleDateString([], { month: 'short', day: 'numeric' }) + ' ' + time;
}

export function fmtPct(v) { return isFinite(v) ? (v * 100 >= 10 ? Math.round(v * 100) : (v * 100).toFixed(1)) + '%' : '—'; }

/** Sizes as internet providers count them (1 GB = 1000 MB), for data allowances. */
export function fmtDec(b) {
  if (b === null || b === undefined || isNaN(b)) return '—';
  const u = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  let i = 0; b = Math.max(0, b);
  while (b >= 1000 && i < u.length - 1) { b /= 1000; i++; }
  return (i === 0 ? Math.round(b) : b >= 100 ? b.toFixed(0) : b >= 10 ? String(+b.toFixed(1)) : String(+b.toFixed(2))) + ' ' + u[i];
}

/** Link speeds and test results, always in bits per second ("940 Mbps"). */
export function fmtBits(bps) {
  if (bps === null || bps === undefined || isNaN(bps)) return '—';
  let v = bps; const u = ['bps', 'Kbps', 'Mbps', 'Gbps', 'Tbps']; let i = 0;
  while (v >= 1000 && i < u.length - 1) { v /= 1000; i++; }
  return (i === 0 ? Math.round(v) : v >= 100 ? v.toFixed(0) : v >= 10 ? String(+v.toFixed(1)) : String(+v.toFixed(2))) + ' ' + u[i];
}

/** Icon for a kind of network: wifi | ethernet | vpn | cellular | … */
export function netIcon(kind, size = 16) {
  return icon({ wifi: 'wifi', ethernet: 'ethernet', vpn: 'vpn', cellular: 'wifi', loopback: 'pc' }[kind] || 'network', size);
}

export function hostLabel(hst) {
  if (!hst) return '';
  return hst.host || hst.ip;
}

/** "rr4---sn-ab5l6nr6.googlevideo.com" → "googlevideo.com" */
export function regDomain(host) {
  if (!host || /^[\d.:a-f]+$/i.test(host)) return null;
  const p = host.replace(/\.$/, '').split('.');
  if (p.length <= 2) return host;
  const two = p.slice(-2).join('.');
  if (/^(co|com|net|org|ac|gov|ne|or)\.[a-z]{2}$/.test(two)) return p.slice(-3).join('.');
  return two;
}

export function placeLabel(hst) {
  if (!hst) return '';
  if (hst.kind === 'lan') return 'Local network';
  if (hst.kind === 'multicast') return 'Multicast / broadcast';
  if (hst.kind === 'loopback') return 'This computer';
  return [hst.city, hst.country].filter(Boolean).join(', ') || 'Unknown location';
}

// ---------------------------------------------------------------- icons (24px stroke icons)

const ICON_PATHS = {
  globe: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.6 2.8 3.9 5.8 3.9 9s-1.3 6.2-3.9 9c-2.6-2.8-3.9-5.8-3.9-9S9.4 5.8 12 3z"/>',
  list: '<path d="M8 6h13M8 12h13M8 18h13"/><circle cx="4" cy="6" r="1"/><circle cx="4" cy="12" r="1"/><circle cx="4" cy="18" r="1"/>',
  apps: '<rect x="3.5" y="3.5" width="7" height="7" rx="1.5"/><rect x="13.5" y="3.5" width="7" height="7" rx="1.5"/><rect x="3.5" y="13.5" width="7" height="7" rx="1.5"/><rect x="13.5" y="13.5" width="7" height="7" rx="1.5"/>',
  chart: '<path d="M4 20V10M10 20V4M16 20v-7M21 20H3"/>',
  bell: '<path d="M6 9a6 6 0 1 1 12 0c0 5 2 6.5 2 6.5H4S6 14 6 9z"/><path d="M10 19a2 2 0 0 0 4 0"/>',
  sliders: '<path d="M4 6h10M18 6h2M4 12h4M12 12h8M4 18h12M20 18h0"/><circle cx="16" cy="6" r="2"/><circle cx="10" cy="12" r="2"/><circle cx="18" cy="18" r="2"/>',
  down: '<path d="M12 4v15M6 13l6 6 6-6"/>',
  up: '<path d="M12 20V5M6 11l6-6 6 6"/>',
  pause: '<path d="M8 5v14M16 5v14"/>',
  play: '<path d="M7 4.5v15l12-7.5z"/>',
  search: '<circle cx="11" cy="11" r="6.5"/><path d="M16 16l4.5 4.5"/>',
  plus: '<path d="M12 5v14M5 12h14"/>',
  minus: '<path d="M5 12h14"/>',
  home: '<path d="M4 11l8-7 8 7v9h-5v-6H9v6H4z"/>',
  fit: '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>',
  external: '<path d="M14 4h6v6M20 4l-9 9M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5"/>',
  folder: '<path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/>',
  shield: '<path d="M12 3l8 3v6c0 4.5-3.4 8-8 9-4.6-1-8-4.5-8-9V6z"/>',
  block: '<circle cx="12" cy="12" r="8.5"/><path d="M6 6l12 12"/>',
  x: '<path d="M6 6l12 12M18 6L6 18"/>',
  warn: '<path d="M12 4l9 16H3z"/><path d="M12 10v4M12 17.5v.01"/>',
  info: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6M12 7.5v.01"/>',
  alert: '<circle cx="12" cy="12" r="9"/><path d="M12 7v6M12 16.5v.01"/>',
  check: '<path d="M5 12.5l4.5 4.5L19 7.5"/>',
  copy: '<rect x="8" y="8" width="12" height="12" rx="2"/><path d="M16 8V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h2"/>',
  download: '<path d="M12 4v11M7 10l5 5 5-5M5 20h14"/>',
  refresh: '<path d="M20 11a8 8 0 1 0-2.3 5.7M20 5v6h-6"/>',
  pin: '<path d="M12 21s-6.5-6-6.5-11a6.5 6.5 0 0 1 13 0c0 5-6.5 11-6.5 11z"/><circle cx="12" cy="10" r="2.3"/>',
  pinned: '<path d="M9 3h6l-1 6 3.5 3.5V14h-11v-1.5L10 9z" fill="currentColor"/><path d="M12 14v7"/>',
  unpinned: '<g transform="rotate(40 12 12)"><path d="M9 3h6l-1 6 3.5 3.5V14h-11v-1.5L10 9z"/><path d="M12 14v7"/></g>',
  layers: '<path d="M12 4l9 5-9 5-9-5z"/><path d="M3 14l9 5 9-5"/>',
  arrowsIn: '<path d="M4 8h12M12 4l4 4-4 4M20 16H8M12 12l-4 4 4 4"/>',
  clock: '<circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/>',
  lock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
  widget: '<rect x="3.5" y="4.5" width="17" height="15" rx="2.5"/><path d="M3.5 9h17"/>',
  print: '<path d="M7 9V4h10v5M7 17H5a1 1 0 0 1-1-1v-5a2 2 0 0 1 2-2h12a2 2 0 0 1 2 2v5a1 1 0 0 1-1 1h-2"/><rect x="7" y="14" width="10" height="6"/>',
  table: '<rect x="3.5" y="4.5" width="17" height="15" rx="1.5"/><path d="M3.5 9.5h17M3.5 14.5h17M9.5 9.5v10"/>',
  network: '<rect x="9" y="3" width="6" height="5" rx="1"/><rect x="3" y="16" width="6" height="5" rx="1"/><rect x="15" y="16" width="6" height="5" rx="1"/><path d="M12 8v4M6 16v-4h12v4"/>',
  eye: '<path d="M2.5 12S6 5 12 5s9.5 7 9.5 7-3.5 7-9.5 7S2.5 12 2.5 12z"/><circle cx="12" cy="12" r="3"/>',
  shieldAlert: '<path d="M12 3l8 3v6c0 4.5-3.4 8-8 9-4.6-1-8-4.5-8-9V6z"/><path d="M12 8v5M12 16.5v.01"/>',
  gauge: '<path d="M4.2 17.5a9 9 0 1 1 15.6 0"/><path d="M12 14l4.5-5"/><circle cx="12" cy="14.2" r="1.4"/><path d="M6.5 11.5l1 .5M12 6.8v1.2M17.5 11.5l-1 .5"/>',
  wifi: '<path d="M2.5 9.5a14 14 0 0 1 19 0M5.6 13a9.4 9.4 0 0 1 12.8 0M8.7 16.4a4.8 4.8 0 0 1 6.6 0"/><path d="M12 19.6v.01"/>',
  ethernet: '<rect x="4" y="7" width="16" height="12" rx="1.5"/><path d="M8.5 7V4.5h7V7M8 12v3M11 12v3M13 12v3M16 12v3"/>',
  vpn: '<path d="M12 3l8 3v6c0 4.5-3.4 8-8 9-4.6-1-8-4.5-8-9V6z"/><rect x="9" y="11" width="6" height="5" rx="1"/><path d="M10.2 11V9.6a1.8 1.8 0 0 1 3.6 0V11"/>',
  pie: '<path d="M12 3.5a8.5 8.5 0 1 0 8.5 8.5H12z"/><path d="M15 3.8A8.6 8.6 0 0 1 20.2 9H15z"/>',
  pc: '<rect x="3" y="4" width="18" height="12" rx="1.5"/><path d="M8 20h8M12 16v4"/>',
  link: '<path d="M10 14a4 4 0 0 0 5.7 0l3-3a4 4 0 0 0-5.7-5.7l-1 1"/><path d="M14 10a4 4 0 0 0-5.7 0l-3 3a4 4 0 0 0 5.7 5.7l1-1"/>',
  edit: '<path d="M4 20h4L19 9l-4-4L4 16z"/><path d="M14 6l4 4"/>',
  eyeOff: '<path d="M3 3l18 18"/><path d="M10.6 5.1A10 10 0 0 1 12 5c5.5 0 9 7 9 7a16 16 0 0 1-2.6 3.4M6.4 6.4C4.1 8 3 12 3 12s3.5 7 9 7a9.6 9.6 0 0 0 4.3-1"/><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2"/>',
};

export function icon(name, size = 16, cls = '') {
  return `<svg class="ic ${cls}" width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${ICON_PATHS[name] || ''}</svg>`;
}

const noIcon = new Set();
export function appIcon(key, size = 20) {
  const k = encodeURIComponent(key || '');
  const letter = esc((key || '?').replace(/^svchost\.exe.*/i, 'S').charAt(0).toUpperCase());
  const nk = (prefs.pc || '') + '|' + (key || '');
  const img = noIcon.has(nk) ? '' : `<img src="/api/icon?app=${k}${pcParam()}" alt="" width="${size}" height="${size}" loading="lazy" data-k="${esc(nk)}">`;
  return `<span class="appic" style="width:${size}px;height:${size}px">${img}<b>${letter}</b></span>`;
}
// Icons that fail to load fall back to the letter badge (no inline handlers: CSP blocks them),
// and are remembered so re-rendered tables don't ask again.
document.addEventListener('error', e => {
  if (e.target?.tagName === 'IMG' && e.target.parentElement?.classList.contains('appic')) {
    noIcon.add(e.target.dataset.k || '');
    e.target.remove();
  }
}, true);

export function sigBadge(sig, pub) {
  if (sig === 'valid') return `<span class="badge good" title="Digitally signed${pub ? ' by ' + esc(pub) : ''}">${icon('check', 12)} Signed</span>`;
  if (sig === 'unsigned') return `<span class="badge warning" title="This file has no digital signature">${icon('warn', 12)} Unsigned</span>`;
  if (sig === 'invalid') return `<span class="badge critical" title="The digital signature failed verification">${icon('alert', 12)} Invalid signature</span>`;
  return '';
}

export function sevBadge(sev) {
  const map = { info: ['info', 'Info'], warning: ['warn', 'Warning'], serious: ['alert', 'Serious'], critical: ['alert', 'Critical'] };
  const [ic, label] = map[sev] || map.info;
  return `<span class="badge ${esc(sev)}">${icon(ic, 12)} ${label}</span>`;
}

// ---------------------------------------------------------------- tooltip (one shared element)

let tipEl;
export function tip(html, x, y) {
  tipEl ??= document.getElementById('tooltip') || document.body.appendChild(h('div', { id: 'tooltip', class: 'tooltip', role: 'tooltip' }));
  if (html !== undefined) tipEl.innerHTML = html;
  tipEl.classList.add('show');
  const pad = 14, w = tipEl.offsetWidth, ht = tipEl.offsetHeight;
  let left = x + pad, top = y + pad;
  if (left + w > window.innerWidth - 8) left = x - w - pad;
  if (top + ht > window.innerHeight - 8) top = Math.max(8, window.innerHeight - ht - 8);
  if (left < 8) left = 8;
  tipEl.style.transform = `translate(${Math.round(left)}px, ${Math.round(top)}px)`;
}
export function hideTip() { tipEl?.classList.remove('show'); }

// ---------------------------------------------------------------- toast

export function toast(msg, kind = 'info', ms = 3500) {
  let host = document.getElementById('toasts');
  if (!host) { host = h('div', { id: 'toasts' }); document.body.append(host); }
  const t = h('div', { class: `toast ${kind}`, html: `${icon(kind === 'error' ? 'alert' : kind === 'ok' ? 'check' : 'info', 16)}<span></span>` });
  t.querySelector('span').textContent = msg;
  host.append(t);
  setTimeout(() => { t.classList.add('out'); setTimeout(() => t.remove(), 300); }, ms);
}

/** Modal confirmation; resolves true/false. */
export function confirmBox(title, body, okLabel = 'Confirm', danger = false) {
  return new Promise(resolve => {
    const dlg = h('dialog', { class: 'dlg' });
    dlg.innerHTML = `<h3></h3><p></p><div class="dlg-actions"><button class="btn ghost" value="no">Cancel</button><button class="btn ${danger ? 'danger' : 'primary'}" value="yes"></button></div>`;
    dlg.querySelector('h3').textContent = title;
    dlg.querySelector('p').textContent = body;
    dlg.querySelector('[value=yes]').textContent = okLabel;
    dlg.addEventListener('click', e => {
      const v = e.target.closest('button')?.value;
      if (v) { dlg.close(); dlg.remove(); resolve(v === 'yes'); }
    });
    dlg.addEventListener('cancel', () => { dlg.remove(); resolve(false); });
    document.body.append(dlg);
    dlg.showModal();
  });
}

/** A dialog with several choices (each { value, label, primary? }) and Cancel; resolves to the chosen value or null. */
export function chooseBox(title, body, choices) {
  return new Promise(resolve => {
    const dlg = h('dialog', { class: 'dlg' });
    dlg.innerHTML = `<h3></h3><p></p><div class="dlg-choices"></div><div class="dlg-actions"><button class="btn ghost" data-v="">Cancel</button></div>`;
    dlg.querySelector('h3').textContent = title;
    dlg.querySelector('p').textContent = body;
    const bar = dlg.querySelector('.dlg-choices');
    for (const c of choices) {
      const b = document.createElement('button');
      b.className = 'btn' + (c.primary ? ' primary' : '');
      b.dataset.v = c.value; b.textContent = c.label;
      bar.append(b);
    }
    dlg.addEventListener('click', e => {
      const b = e.target.closest('button[data-v]');
      if (b) { dlg.close(); dlg.remove(); resolve(b.dataset.v || null); }
    });
    dlg.addEventListener('cancel', () => { dlg.remove(); resolve(null); });
    document.body.append(dlg);
    dlg.showModal();
  });
}

/** Small inline SVG sparkline. */
export function sparkline(values, w = 80, ht = 22, cls = 'spark') {
  if (!values || values.length < 2) return `<svg class="${cls}" width="${w}" height="${ht}"></svg>`;
  const max = Math.max(1, ...values);
  const step = w / (values.length - 1);
  const pts = values.map((v, i) => `${(i * step).toFixed(1)},${(ht - 2 - (v / max) * (ht - 4)).toFixed(1)}`);
  return `<svg class="${cls}" width="${w}" height="${ht}" viewBox="0 0 ${w} ${ht}" aria-hidden="true"><path class="spark-area" d="M0,${ht} L${pts.join(' L')} L${w},${ht} Z"/><path class="spark-line" d="M${pts.join(' L')}"/></svg>`;
}

export function copyText(s) {
  navigator.clipboard?.writeText(s).then(() => toast('Copied to clipboard', 'ok', 1800), () => toast('Copy failed', 'error'));
}
