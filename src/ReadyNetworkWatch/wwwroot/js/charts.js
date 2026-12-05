// Lightweight SVG/HTML charts that follow one system: thin marks, recessive axes, hover readouts, table views.
import { esc, fmtBytes, fmtRate, fmtNum, fmtPct, tip, hideTip, clamp, cssVar } from './util.js';

const NS = 'http://www.w3.org/2000/svg';

function niceMax(v) {
  if (v <= 0) return 1;
  const p = Math.pow(10, Math.floor(Math.log10(v)));
  for (const m of [1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10]) if (m * p >= v) return m * p;
  return 10 * p;
}

/**
 * Mirrored area chart: download above the baseline, upload below, sharing one axis (bytes or bytes/sec).
 * data: { t: [ms], down: [n], up: [n] }; opts: { rate: bool, height, compact, xFmt }
 */
export class MirrorChart {
  constructor(el, opts = {}) {
    this.el = el;
    this.opts = { height: 220, compact: false, rate: false, ...opts };
    this.el.classList.add('mchart');
    this.svg = document.createElementNS(NS, 'svg');
    this.el.append(this.svg);
    this.data = { t: [], down: [], up: [] };
    this.ro = new ResizeObserver(() => this.render());
    this.ro.observe(el);
    this.svg.addEventListener('pointermove', e => this.hover(e));
    this.svg.addEventListener('pointerleave', () => { this.cross?.setAttribute('opacity', 0); this.dots?.forEach(d => d.setAttribute('opacity', 0)); hideTip(); });
  }

  set(data) { this.data = data; this.render(); }
  destroy() { this.ro.disconnect(); this.el.innerHTML = ''; }

  fmtV(v) { return this.opts.rate ? fmtRate(v) : fmtBytes(v); }

  render() {
    const { t, down, up } = this.data;
    const W = this.el.clientWidth || 600, H = this.opts.height;
    const compact = this.opts.compact;
    const padL = compact ? 4 : 64, padR = compact ? 4 : 12, padT = compact ? 4 : 10, padB = compact ? 4 : 24;
    const iw = Math.max(10, W - padL - padR), ih = H - padT - padB;
    const svg = this.svg;
    svg.setAttribute('width', W); svg.setAttribute('height', H); svg.setAttribute('viewBox', `0 0 ${W} ${H}`);
    svg.innerHTML = '';
    if (!t.length) {
      svg.innerHTML = `<text x="${W / 2}" y="${H / 2}" text-anchor="middle" class="ax-label">No data in this range yet</text>`;
      return;
    }
    const maxD = niceMax(Math.max(1, ...down)), maxU = niceMax(Math.max(1, ...up));
    // Both halves share one scale so areas are comparable; upload usually smaller.
    const max = Math.max(maxD, maxU);
    // Split the height by the two maxima (so both share one scale), but never squeeze a half below 20%.
    const mid = padT + ih * clamp(maxD / (maxD + maxU) || 0.5, compact ? 0.3 : 0.2, compact ? 0.7 : 0.8);
    const scale = Math.max(maxD / (mid - padT), maxU / (padT + ih - mid));
    const x = i => padL + (t.length === 1 ? iw / 2 : (i / (t.length - 1)) * iw);
    const yD = v => mid - v / scale;
    const yU = v => mid + v / scale;
    this.geom = { x, yD, yU, padL, iw, mid };

    let g = '';
    if (!compact) {
      // gridlines at clean values
      const ticks = [];
      const stepD = niceMax((mid - padT) * scale / 2.2);
      for (let v = stepD; v <= (mid - padT) * scale + 1; v += stepD) ticks.push([yD(v), v]);
      const stepU = niceMax((padT + ih - mid) * scale / 1.2);
      for (let v = stepU; v <= (padT + ih - mid) * scale + 1; v += stepU) ticks.push([yU(v), v]);
      for (const [yy, v] of ticks) {
        if (yy < padT - 1 || yy > padT + ih + 1) continue;
        g += `<line x1="${padL}" x2="${W - padR}" y1="${yy}" y2="${yy}" class="grid"/>`;
        g += `<text x="${padL - 8}" y="${yy + 4}" text-anchor="end" class="ax-label">${esc(this.fmtV(v))}</text>`;
      }
      // x ticks
      const n = Math.max(2, Math.floor(iw / 110));
      const span = t[t.length - 1] - t[0];
      for (let k = 0; k <= n; k++) {
        const i = Math.round((k / n) * (t.length - 1));
        const d = new Date(t[i]);
        const label = this.opts.xFmt ? this.opts.xFmt(t[i], span) : span > 2 * 86400000
          ? d.toLocaleDateString([], { month: 'short', day: 'numeric' })
          : d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
        g += `<text x="${x(i)}" y="${H - 6}" text-anchor="${k === 0 ? 'start' : k === n ? 'end' : 'middle'}" class="ax-label">${esc(label)}</text>`;
      }
    }
    const lineD = down.map((v, i) => `${x(i).toFixed(1)},${yD(v).toFixed(1)}`).join(' L');
    const lineU = up.map((v, i) => `${x(i).toFixed(1)},${yU(v).toFixed(1)}`).join(' L');
    g += `<path class="area down" d="M${x(0)},${mid} L${lineD} L${x(t.length - 1)},${mid} Z"/>`;
    g += `<path class="area up" d="M${x(0)},${mid} L${lineU} L${x(t.length - 1)},${mid} Z"/>`;
    g += `<path class="line down" d="M${lineD}"/>`;
    g += `<path class="line up" d="M${lineU}"/>`;
    g += `<line x1="${padL}" x2="${W - padR}" y1="${mid}" y2="${mid}" class="baseline"/>`;
    if (!compact) {
      g += `<text x="${padL + 6}" y="${padT + 12}" class="ax-label strong">↓ Download</text>`;
      g += `<text x="${padL + 6}" y="${padT + ih - 4}" class="ax-label strong">↑ Upload</text>`;
    }
    g += `<line class="cross" x1="0" x2="0" y1="${padT}" y2="${padT + ih}" opacity="0"/>`;
    g += `<circle class="dot down" r="4" opacity="0"/><circle class="dot up" r="4" opacity="0"/>`;
    svg.innerHTML = g;
    this.cross = svg.querySelector('.cross');
    this.dots = [...svg.querySelectorAll('.dot')];
  }

  hover(e) {
    const { t, down, up } = this.data;
    if (!t.length || !this.geom || this.opts.noTip) return;
    const r = this.svg.getBoundingClientRect();
    const px = e.clientX - r.left;
    const { x, yD, yU, padL, iw } = this.geom;
    const i = clamp(Math.round(((px - padL) / iw) * (t.length - 1)), 0, t.length - 1);
    const xx = x(i);
    this.cross.setAttribute('x1', xx); this.cross.setAttribute('x2', xx); this.cross.setAttribute('opacity', 1);
    this.dots[0].setAttribute('cx', xx); this.dots[0].setAttribute('cy', yD(down[i])); this.dots[0].setAttribute('opacity', 1);
    this.dots[1].setAttribute('cx', xx); this.dots[1].setAttribute('cy', yU(up[i])); this.dots[1].setAttribute('opacity', 1);
    const d = new Date(t[i]);
    const when = this.opts.bucketMs >= 86400000 ? d.toLocaleDateString([], { weekday: 'short', month: 'short', day: 'numeric' })
      : d.toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: this.opts.rate ? '2-digit' : undefined });
    tip(`<div class="tt-title">${esc(when)}</div>
      <div class="tt-row"><i class="key down"></i><b>${esc(this.fmtV(down[i]))}</b><span>Download</span></div>
      <div class="tt-row"><i class="key up"></i><b>${esc(this.fmtV(up[i]))}</b><span>Upload</span></div>`, e.clientX, e.clientY);
  }

  tableHtml() {
    const { t, down, up } = this.data;
    const rows = t.map((tt, i) => `<tr><td>${esc(new Date(tt).toLocaleString())}</td><td class="num">${esc(this.fmtV(down[i]))}</td><td class="num">${esc(this.fmtV(up[i]))}</td></tr>`).join('');
    return `<table class="tbl compact"><thead><tr><th>Time</th><th class="num">Download</th><th class="num">Upload</th></tr></thead><tbody>${rows}</tbody></table>`;
  }
}

/**
 * Horizontal bar list with a download/upload split. rows: [{label(html), sub, down, up, key, extra}]
 */
export function barList(el, rows, opts = {}) {
  const max = Math.max(1, ...rows.map(r => (r.down || 0) + (r.up || 0)));
  const total = opts.total || rows.reduce((s, r) => s + (r.down || 0) + (r.up || 0), 0);
  el.innerHTML = rows.length ? rows.map((r, i) => {
    const v = (r.down || 0) + (r.up || 0);
    const wD = ((r.down || 0) / max) * 100, wU = ((r.up || 0) / max) * 100;
    return `<div class="bl-row${opts.onClick ? ' click' : ''}" data-i="${i}" tabindex="${opts.onClick ? 0 : -1}">
      <div class="bl-label">${r.label}${r.sub ? `<span class="bl-sub">${r.sub}</span>` : ''}</div>
      <div class="bl-bar"><span class="seg ${opts.count ? 'cnt' : 'down'}" style="width:${wD}%"></span><span class="seg up" style="width:${wU}%"></span></div>
      <div class="bl-val">${esc(opts.fmt ? opts.fmt(v, r) : fmtBytes(v))}${opts.share !== false && total ? `<small>${fmtPct(v / total)}</small>` : ''}</div>
    </div>`;
  }).join('') : `<div class="empty">${esc(opts.empty || 'Nothing recorded in this range.')}</div>`;
  el.querySelectorAll('.bl-row').forEach(row => {
    const r = rows[+row.dataset.i];
    row.addEventListener('pointermove', e => tip(`<div class="tt-title">${r.tipTitle || r.label}</div>
      ${opts.count ? `<div class="tt-row"><b>${esc(fmtNum(r.c ?? r.down ?? 0))}</b><span>connections</span></div>` : `
      <div class="tt-row"><i class="key down"></i><b>${esc(fmtBytes(r.down || 0))}</b><span>Downloaded</span></div>
      <div class="tt-row"><i class="key up"></i><b>${esc(fmtBytes(r.up || 0))}</b><span>Uploaded</span></div>`}
      ${r.extra ? `<div class="tt-foot">${r.extra}</div>` : ''}`, e.clientX, e.clientY));
    row.addEventListener('pointerleave', hideTip);
    if (opts.onClick) {
      row.addEventListener('click', () => opts.onClick(r));
      row.addEventListener('keydown', e => { if (e.key === 'Enter') opts.onClick(r); });
    }
  });
}

/** Weekday × hour heatmap. cells: [[dow, hour, bytes]] (dow 0 = Sunday) */
export function heatmap(el, cells) {
  const days = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'];
  const order = [1, 2, 3, 4, 5, 6, 0];
  const grid = new Map(cells.map(([d, hh, v]) => [d * 24 + hh, v]));
  const pos = cells.map(c => c[2]).filter(v => v > 0);
  const max = Math.max(1, ...pos), min = Math.max(1, Math.min(...pos));
  const steps = [1, 2, 3, 4, 5, 6].map(i => cssVar(`--seq-${i}`));
  // log scale spread between the quietest and busiest hour, so every step of the ramp is used
  const level = v => max <= min ? steps.length - 1 : clamp(Math.floor((Math.log(v / min) / Math.log(max / min)) * steps.length), 0, steps.length - 1);
  let html = '<div class="hm"><div class="hm-corner"></div>';
  for (let hh = 0; hh < 24; hh++) html += `<div class="hm-col">${hh % 3 === 0 ? String(hh).padStart(2, '0') : ''}</div>`;
  order.forEach((d, row) => {
    html += `<div class="hm-row">${days[row]}</div>`;
    for (let hh = 0; hh < 24; hh++) {
      const v = grid.get(d * 24 + hh) || 0;
      const lvl = v <= 0 ? -1 : level(v);
      html += `<div class="hm-cell${lvl < 0 ? ' zero' : ''}" style="${lvl >= 0 ? `background:${steps[lvl]}` : ''}" data-d="${days[row]}" data-h="${hh}" data-v="${v}"></div>`;
    }
  });
  html += '</div><div class="hm-legend"><span>Less</span>' + steps.map(s => `<i style="background:${s}"></i>`).join('') + '<span>More</span></div>';
  el.innerHTML = html;
  el.querySelectorAll('.hm-cell').forEach(c => {
    c.addEventListener('pointermove', e => tip(`<div class="tt-title">${c.dataset.d} ${String(c.dataset.h).padStart(2, '0')}:00–${String(+c.dataset.h + 1).padStart(2, '0')}:00</div>
      <div class="tt-row"><b>${esc(fmtBytes(+c.dataset.v))}</b><span>total traffic</span></div>`, e.clientX, e.clientY));
    c.addEventListener('pointerleave', hideTip);
  });
}

/** Tall segmented bar (one whole split into parts) + legend list. parts: [{label, value, color}] */
export function segmented(el, parts, opts = {}) {
  const total = parts.reduce((s, p) => s + p.value, 0) || 1;
  const bar = parts.filter(p => p.value > 0).map(p => {
    const share = p.value / total;
    return `<span class="sg" style="flex:${share};background:${p.color}" data-l="${esc(p.label)}" data-v="${p.value}">${share > 0.09 ? `<em style="color:${p.ink || '#fff'}">${fmtPct(share)}</em>` : ''}</span>`;
  }).join('');
  el.innerHTML = `<div class="segbar">${bar}</div><div class="seg-legend">${parts.map(p => `<span><i style="background:${p.color}"></i>${esc(p.label)} <b>${esc(opts.fmt ? opts.fmt(p.value) : fmtBytes(p.value))}</b></span>`).join('')}</div>`;
  el.querySelectorAll('.sg').forEach(s => {
    s.addEventListener('pointermove', e => tip(`<div class="tt-title">${s.dataset.l}</div><div class="tt-row"><b>${esc(opts.fmt ? opts.fmt(+s.dataset.v) : fmtBytes(+s.dataset.v))}</b><span>${fmtPct(+s.dataset.v / total)} of total</span></div>`, e.clientX, e.clientY));
    s.addEventListener('pointerleave', hideTip);
  });
}

/** Two-column Sankey: apps → countries. flows: [{left, leftLabel, right, rightLabel, v}] */
export function sankey(el, flows, opts = {}) {
  const W = el.clientWidth || 700, H = opts.height || 360;
  const maxNodes = 8;
  const sumBy = (key) => { const m = new Map(); for (const f of flows) m.set(f[key], (m.get(f[key]) || 0) + f.v); return m; };
  const topL = [...sumBy('left').entries()].sort((a, b) => b[1] - a[1]).slice(0, maxNodes).map(x => x[0]);
  const topR = [...sumBy('right').entries()].sort((a, b) => b[1] - a[1]).slice(0, maxNodes).map(x => x[0]);
  const fold = new Map();
  for (const f of flows) {
    const l = topL.includes(f.left) ? f.left : '__other';
    const r = topR.includes(f.right) ? f.right : '__other';
    const k = l + '→' + r;
    const cur = fold.get(k) || { left: l, right: r, leftLabel: l === '__other' ? 'Other apps' : f.leftLabel, rightLabel: r === '__other' ? 'Other places' : f.rightLabel, v: 0 };
    cur.v += f.v; fold.set(k, cur);
  }
  const links = [...fold.values()].filter(l => l.v > 0);
  const total = links.reduce((s, l) => s + l.v, 0);
  if (!total) { el.innerHTML = '<div class="empty">Nothing recorded in this range.</div>'; return; }
  const nodes = (side) => {
    const m = new Map();
    for (const l of links) { const k = l[side]; const lab = l[side + 'Label']; m.set(k, { key: k, label: lab, v: (m.get(k)?.v || 0) + l.v }); }
    return [...m.values()].sort((a, b) => (a.key === '__other') - (b.key === '__other') || b.v - a.v);
  };
  const L = nodes('left'), R = nodes('right');
  const gap = 8, nodeW = 10, labelW = Math.min(170, W * 0.24);
  const x0 = labelW, x1 = W - labelW - nodeW;
  const layout = (arr) => {
    const avail = H - gap * (arr.length - 1) - 8;
    let y = 4;
    for (const n of arr) { n.h = Math.max(2, (n.v / total) * avail); n.y = y; n.off = 0; y += n.h + gap; }
  };
  layout(L); layout(R);
  const lmap = new Map(L.map(n => [n.key, n])), rmap = new Map(R.map(n => [n.key, n]));
  const colors = [1, 2, 3, 4, 5, 6, 7, 8].map(i => cssVar(`--series-${i}`));
  const other = cssVar('--neutral');
  L.forEach((n, i) => n.color = n.key === '__other' ? other : colors[i % 8]);
  let paths = '';
  links.sort((a, b) => (lmap.get(a.left).y - lmap.get(b.left).y) || (rmap.get(a.right).y - rmap.get(b.right).y));
  links.forEach((l, i) => {
    const a = lmap.get(l.left), b = rmap.get(l.right);
    // band thickness at each end is the link's share of that node's height
    const hA = (l.v / a.v) * a.h, hB = (l.v / b.v) * b.h;
    const ta = a.y + a.off, tb = b.y + b.off;
    a.off += hA; b.off += hB;
    const cx = (x0 + nodeW + x1) / 2;
    paths += `<path class="sk-link" data-i="${i}" fill="${a.color}" d="M${x0 + nodeW},${ta} C${cx},${ta} ${cx},${tb} ${x1},${tb} L${x1},${tb + hB} C${cx},${tb + hB} ${cx},${ta + hA} ${x0 + nodeW},${ta + hA} Z"/>`;
  });
  let nodesSvg = '';
  for (const n of L) {
    nodesSvg += `<rect x="${x0}" y="${n.y}" width="${nodeW}" height="${n.h}" rx="2" fill="${n.color}"/>`;
    nodesSvg += `<text x="${x0 - 8}" y="${n.y + n.h / 2 + 4}" text-anchor="end" class="sk-label">${esc(trimText(n.label, 26))}</text>`;
  }
  for (const n of R) {
    nodesSvg += `<rect x="${x1}" y="${n.y}" width="${nodeW}" height="${n.h}" rx="2" fill="${cssVar('--text-2')}"/>`;
    nodesSvg += `<text x="${x1 + nodeW + 8}" y="${n.y + n.h / 2 + 4}" class="sk-label">${esc(trimText(n.label, 26))}</text>`;
  }
  el.innerHTML = `<svg width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" class="sankey">${paths}${nodesSvg}</svg>`;
  el.querySelectorAll('.sk-link').forEach(p => {
    const l = links[+p.dataset.i];
    p.addEventListener('pointermove', e => tip(`<div class="tt-title">${esc(l.leftLabel)} → ${esc(l.rightLabel)}</div><div class="tt-row"><b>${esc(fmtBytes(l.v))}</b><span>${fmtPct(l.v / total)} of all traffic</span></div>`, e.clientX, e.clientY));
    p.addEventListener('pointerleave', hideTip);
  });
}

function trimText(s, n) { s = String(s || ''); return s.length > n ? s.slice(0, n - 1) + '…' : s; }

/**
 * Vertical columns (one per day), stacked when there are several series. One shared axis, thin bars with a 1px
 * surface gap between stacked parts, an optional dashed guide (like a daily budget) and a hover readout per column.
 * cols: [{ t, label, tip, parts: { [seriesKey]: value } }]; opts: { series: [{ key, label, color }], fmt, height, ref: { value, label }, empty, mark }
 */
export function columns(el, cols, opts = {}) {
  const series = opts.series || [{ key: 'v', label: 'Total', color: 'var(--series-1)' }];
  const fmt = opts.fmt || fmtBytes;
  const totals = cols.map(c => series.reduce((s, x) => s + (c.parts[x.key] || 0), 0));
  if (!totals.some(v => v > 0)) { el.innerHTML = `<div class="empty">${esc(opts.empty || 'Nothing recorded yet.')}</div>`; return; }
  const W = Math.max(260, el.clientWidth || 600), H = opts.height || 180;
  const padL = 56, padR = 10, padT = 10, padB = 22;
  const max = niceMax(Math.max(...totals, opts.ref?.value || 0));
  const iw = W - padL - padR, ih = H - padT - padB;
  const slot = iw / cols.length, bw = Math.max(2, Math.min(26, slot * 0.68));
  const y = v => padT + ih - (v / max) * ih;
  let svg = '';
  for (const f of [0, 0.5, 1]) {
    const yy = y(max * f).toFixed(1);
    svg += `<line x1="${padL}" x2="${W - padR}" y1="${yy}" y2="${yy}" class="c-grid"/><text x="${padL - 7}" y="${+yy + 4}" text-anchor="end" class="c-axis">${esc(fmt(max * f))}</text>`;
  }
  const every = Math.max(1, Math.ceil(cols.length / Math.max(2, Math.floor(iw / 64))));
  cols.forEach((c, i) => {
    const x = padL + slot * i + (slot - bw) / 2;
    let acc = 0;
    const parts = series.map(s => ({ s, v: c.parts[s.key] || 0 })).filter(p => p.v > 0);
    parts.forEach((p, j) => {
      const top = y(acc + p.v), bottom = y(acc);
      acc += p.v;
      const hgt = Math.max(1, bottom - top - (j > 0 ? 1 : 0));
      svg += `<rect x="${x.toFixed(1)}" y="${top.toFixed(1)}" width="${bw.toFixed(1)}" height="${hgt.toFixed(1)}" rx="${j === parts.length - 1 ? 2 : 0}" fill="${p.s.color}"/>`;
    });
    if (opts.mark === i) svg += `<rect x="${(padL + slot * i).toFixed(1)}" y="${padT}" width="${slot.toFixed(1)}" height="${ih}" class="c-today"/>`;
    if (i % every === 0) svg += `<text x="${(x + bw / 2).toFixed(1)}" y="${H - 6}" text-anchor="middle" class="c-axis">${esc(c.label)}</text>`;
    svg += `<rect class="c-hit" data-i="${i}" x="${(padL + slot * i).toFixed(1)}" y="${padT}" width="${slot.toFixed(1)}" height="${ih}"/>`;
  });
  if (opts.ref?.value > 0 && opts.ref.value <= max) {
    const yy = y(opts.ref.value).toFixed(1);
    svg += `<line x1="${padL}" x2="${W - padR}" y1="${yy}" y2="${yy}" class="c-ref"/><text x="${W - padR}" y="${+yy - 4}" text-anchor="end" class="c-ref-t">${esc(opts.ref.label)}</text>`;
  }
  el.innerHTML = `<svg class="cols" width="${W}" height="${H}" viewBox="0 0 ${W} ${H}">${svg}</svg>`
    + (series.length > 1 ? `<div class="legend" style="margin-top:6px">${series.map(s => `<span><i class="dot" style="background:${s.color}"></i>${esc(s.label)}</span>`).join('')}</div>` : '');
  el.querySelectorAll('.c-hit').forEach(r => {
    const i = +r.dataset.i, c = cols[i];
    r.addEventListener('pointermove', e => tip(`<div class="tt-title">${esc(c.tip || c.label)}</div>
      ${series.length > 1 ? series.filter(s => c.parts[s.key]).map(s => `<div class="tt-row"><i class="key" style="background:${s.color}"></i><b>${esc(fmt(c.parts[s.key]))}</b><span>${esc(s.label)}</span></div>`).join('') : ''}
      <div class="tt-row"><b>${esc(fmt(totals[i]))}</b><span>${series.length > 1 ? 'in all' : esc(series[0].label)}</span></div>`, e.clientX, e.clientY));
    r.addEventListener('pointerleave', hideTip);
  });
}

/** Generic data table html. cols: [{label, get(row) → html, num}] */
export function tableHtml(rows, cols) {
  return `<table class="tbl compact"><thead><tr>${cols.map(c => `<th class="${c.num ? 'num' : ''}">${esc(c.label)}</th>`).join('')}</tr></thead><tbody>${rows.map(r => `<tr>${cols.map(c => `<td class="${c.num ? 'num' : ''}">${c.get(r)}</td>`).join('')}</tr>`).join('')}</tbody></table>`;
}

export { fmtNum };
