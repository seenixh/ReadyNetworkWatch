// Canvas world map: Miller projection, smooth zoom/pan, screen-space clustering with spiderfying of
// co-located endpoints, animated arcs/particles from "home", and a choropleth mode for reports.
import { clamp, cssVar } from './util.js';

const DEG = Math.PI / 180;
const YMAX = 1.25 * Math.log(Math.tan(Math.PI / 4 + 0.4 * (Math.PI / 2)));

export function project(lon, lat) {
  lat = clamp(lat, -89.5, 89.5);
  return [(lon + 180) / 360, (YMAX - 1.25 * Math.log(Math.tan(Math.PI / 4 + 0.4 * lat * DEG))) / (2 * Math.PI)];
}

export function unproject(x, y) {
  const yM = YMAX - y * 2 * Math.PI;
  return [x * 360 - 180, (2.5 * Math.atan(Math.exp(0.8 * yM)) - 0.625 * Math.PI) / DEG];
}

const TOP = project(0, 83.5)[1];
const BOTTOM = project(0, -57)[1];

// ---------------------------------------------------------------- world outlines (shared cache)
const worlds = {};
export function loadWorld(res) {
  worlds[res] ??= fetch(`data/world-${res}.json`).then(r => r.json()).then(data => data.c.map(c => {
    const path = new Path2D();
    let x0 = 1e9, y0 = 1e9, x1 = -1e9, y1 = -1e9;
    for (const poly of c.p) {
      for (const ring of poly) {
        for (let i = 0; i < ring.length; i += 2) {
          const [x, y] = project(ring[i], ring[i + 1]);
          const X = x * 1000, Y = y * 1000;
          if (i === 0) path.moveTo(X, Y); else path.lineTo(X, Y);
          if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y;
        }
        path.closePath();
      }
    }
    return { iso: c.i, name: c.n, continent: c.ct, path, bbox: [x0, y0, x1, y1], label: project(c.lx, c.ly) };
  }));
  return worlds[res];
}

function hexToRgb(hex) {
  const m = /^#?([\da-f]{2})([\da-f]{2})([\da-f]{2})$/i.exec(hex || '');
  return m ? [parseInt(m[1], 16), parseInt(m[2], 16), parseInt(m[3], 16)] : [128, 128, 128];
}
const rgba = (hex, a) => { const [r, g, b] = hexToRgb(hex); return `rgba(${r},${g},${b},${a})`; };

function quad(p0, c, p1, t) {
  const u = 1 - t;
  return [u * u * p0[0] + 2 * u * t * c[0] + t * t * p1[0], u * u * p0[1] + 2 * u * t * c[1] + t * t * p1[1]];
}

export class WorldMap {
  /**
   * opts: mode 'traffic'|'choropleth', compact (widget), simple (small same-size dots coloured by direction, no clusters),
   *       arcs, particles, labels, fps, maxZoom, onHover, onSelect, onContext
   */
  constructor(el, opts = {}) {
    this.el = el;
    this.opts = { mode: 'traffic', compact: false, arcs: true, particles: true, labels: true, fps: 30, maxZoom: 60, colorBy: 'activity', ...opts };
    el.classList.add('wm');
    this.base = document.createElement('canvas');
    this.over = document.createElement('canvas');
    this.base.className = 'wm-base';
    this.over.className = 'wm-over';
    el.append(this.base, this.over);
    this.bctx = this.base.getContext('2d');
    this.octx = this.over.getContext('2d');
    this.hit = document.createElement('canvas').getContext('2d');
    this.view = { k: 1, x: 0, y: 0 };
    this.target = null;
    this.points = [];
    this.items = [];
    this.home = null;
    this.highlightId = null;
    this.spider = null;
    this.particles = new Map();
    this.pulses = [];
    this.choro = null;
    this.hoverCountry = null;
    this.dirtyBase = true;
    this.dirtyCluster = true;
    this.world = null;
    this.worldHi = null;
    this.last = performance.now();
    this.lastFrame = 0;
    this.fitted = false;
    this.readColors();

    loadWorld('110m').then(w => { this.world = w; this.dirtyBase = true; });
    if (!this.opts.compact) loadWorld('50m').then(w => { this.worldHi = w; this.dirtyBase = true; });

    this.ro = new ResizeObserver(() => this.resize());
    this.ro.observe(el);
    this.bindEvents();
    this.raf = requestAnimationFrame(t => this.frame(t));
  }

  readColors() {
    const v = n => cssVar(n, this.el);
    this.c = {
      ocean: v('--map-ocean') || '#101114', land: v('--map-land') || '#24272e', border: v('--map-border') || '#34373f',
      grat: v('--map-grat') || 'rgba(255,255,255,.04)', surface: v('--surface-1') || '#191919', text1: v('--text-1') || '#efefef',
      text2: v('--text-2') || '#9c9c9c', down: v('--down') || '#338ced', up: v('--up') || '#e76624', idle: v('--idle') || '#6f7480',
      s1: v('--series-1') || '#338ced', s2: v('--series-2') || '#e76624', s3: v('--series-3') || '#00a888',
      neutral: v('--neutral') || '#5c5f66', seq: [1, 2, 3, 4, 5, 6].map(i => v(`--seq-${i}`)).filter(Boolean),
      hover: v('--map-hover') || '#3a3f4a',
    };
    this.dirtyBase = true;
  }

  destroy() {
    cancelAnimationFrame(this.raf);
    this.ro.disconnect();
    // Remove only the map's own canvases: the page may keep overlays (legend, notices) in the same container.
    this.base.remove();
    this.over.remove();
    this.destroyed = true;
  }

  // ---------------------------------------------------------------- view

  resize() {
    const r = this.el.getBoundingClientRect();
    // Showing the whole world (not zoomed in)? Then keep showing the whole world at the new size.
    const wasFit = this.fitted && !this.target && this.view.k <= this.minK() * 1.001;
    this.w = Math.max(10, r.width); this.h = Math.max(10, r.height);
    this.dpr = window.devicePixelRatio || 1;
    for (const c of [this.base, this.over]) {
      c.width = Math.round(this.w * this.dpr); c.height = Math.round(this.h * this.dpr);
      c.style.width = this.w + 'px'; c.style.height = this.h + 'px';
    }
    if (!this.fitted || wasFit) { this.fit(false); this.fitted = true; }
    else this.clampView(this.view);
    this.dirtyBase = true; this.dirtyCluster = true;
  }

  /** Visible area: the canvas minus whatever floating panels cover (opts.pad → {l, r, t, b} in px). */
  area() {
    const p = { l: 0, r: 0, t: 0, b: 0, ...(typeof this.opts.pad === 'function' ? this.opts.pad() : this.opts.pad) };
    const aw = this.w - p.l - p.r, ah = this.h - p.t - p.b;
    // Never let panels squeeze the map into a sliver; fall back to the full canvas.
    return aw < this.w * 0.45 || ah < this.h * 0.45 ? { x: 0, y: 0, w: this.w, h: this.h } : { x: p.l, y: p.t, w: aw, h: ah };
  }
  minK() { const a = this.area(); return Math.min(a.w / 1.0, a.h / (BOTTOM - TOP)) * 0.98; }
  get zoom() { return this.view.k / this.minK(); }

  fit(animate = true) {
    const k = this.minK(), a = this.area();
    const v = { k, x: a.x + (a.w - k) / 2, y: a.y + (a.h - (BOTTOM - TOP) * k) / 2 - TOP * k };
    this.setView(v, animate);
  }

  clampView(v) {
    const kMin = this.minK(), a = this.area();
    v.k = clamp(v.k, kMin, kMin * this.opts.maxZoom);
    const ww = v.k, wh = (BOTTOM - TOP) * v.k;
    if (ww <= a.w) v.x = a.x + (a.w - ww) / 2; else v.x = clamp(v.x, a.x + a.w - ww, a.x);
    const top = TOP * v.k;
    if (wh <= a.h) v.y = a.y + (a.h - wh) / 2 - top; else v.y = clamp(v.y, a.y + a.h - wh - top, a.y - top);
    return v;
  }

  setView(v, animate) {
    this.clampView(v);
    if (animate) { this.target = { ...v, from: { ...this.view }, t0: performance.now(), dur: 450 }; this.emitHover(null); }
    else { this.view = v; this.target = null; this.dirtyBase = true; this.dirtyCluster = true; this.spider = null; }
    this.rehover = true;   // what's under the cursor changed: re-pick once the view settles
  }

  zoomAt(sx, sy, factor, animate = false) {
    const v = this.view;
    const k = clamp(v.k * factor, this.minK(), this.minK() * this.opts.maxZoom);
    const ux = (sx - v.x) / v.k, uy = (sy - v.y) / v.k;
    this.setView({ k, x: sx - ux * k, y: sy - uy * k }, animate);
  }

  flyTo(lon, lat, zoom) {
    const [ux, uy] = project(lon, lat);
    const k = this.minK() * clamp(zoom, 1, this.opts.maxZoom), a = this.area();
    this.setView({ k, x: a.x + a.w / 2 - ux * k, y: a.y + a.h / 2 - uy * k }, true);
  }

  toScreen(ux, uy) { return [ux * this.view.k + this.view.x, uy * this.view.k + this.view.y]; }
  toLonLat(sx, sy) { return unproject((sx - this.view.x) / this.view.k, (sy - this.view.y) / this.view.k); }

  // ---------------------------------------------------------------- data

  setHome(home) {
    this.home = home ? { ...home, u: project(home.lon, home.lat) } : null;
  }

  /** points: [{id, lat, lon, weight, rate, up, down, active (0..1), color?, data}] */
  setPoints(points, freshIds) {
    const old = new Map(this.points.map(p => [p.id, p]));
    for (const p of points) {
      const o = old.get(p.id);
      p.u = o && o.lat === p.lat && o.lon === p.lon ? o.u : project(p.lon, p.lat);
      if (freshIds?.has(p.id)) this.pulses.push({ u: p.u, t0: performance.now() });
    }
    this.points = points;
    this.dirtyCluster = true;
  }

  setChoropleth(values, opts = {}) {
    const pos = [...values.values()].filter(v => v > 0);
    this.choro = { values, max: Math.max(1, ...pos), min: Math.max(1, Math.min(...pos)), ...opts };
    this.dirtyBase = true;
  }

  highlight(id) { this.highlightId = id; }

  // ---------------------------------------------------------------- clustering

  /** After the dots are rebuilt, point the hover at the new dot for the same server (or drop it if it is gone). */
  remapHover() {
    const h = this.hoverItem;
    if (!h || h.kind === 'country' || h.kind === 'home') return;
    this.hoverItem = this.items.find(it => it.id === h.id) || null;
  }

  recluster() {
    this.dirtyCluster = false;
    if (this.opts.simple) {
      // Every server is one small dot; quieter ones drawn first so busy ones stay on top.
      this.items = this.points.map(p => {
        const [sx, sy] = this.toScreen(p.u[0], p.u[1]);
        return { kind: 'point', sx, sy, r: 2.6, members: [p], weight: p.weight, rate: p.rate, active: p.active, p, id: p.id };
      }).filter(it => it.sx > -10 && it.sy > -10 && it.sx < this.w + 10 && it.sy < this.h + 10)
        .sort((a, b) => a.active - b.active || a.rate - b.rate);
      this.spider = null;
      this.remapHover();
      return;
    }
    const R = this.opts.compact ? 12 : 20;
    const pts = this.points.map(p => {
      const [sx, sy] = this.toScreen(p.u[0], p.u[1]);
      return { p, sx, sy };
    }).sort((a, b) => b.p.weight - a.p.weight);
    const grid = new Map();
    const key = (gx, gy) => gx * 100003 + gy;
    pts.forEach((q, i) => {
      const k = key(Math.floor(q.sx / R), Math.floor(q.sy / R));
      if (!grid.has(k)) grid.set(k, []);
      grid.get(k).push(i);
    });
    const used = new Uint8Array(pts.length);
    const items = [];
    const maxK = this.minK() * this.opts.maxZoom;
    for (let i = 0; i < pts.length; i++) {
      if (used[i]) continue;
      const a = pts[i];
      if (a.sx < -60 || a.sy < -60 || a.sx > this.w + 60 || a.sy > this.h + 60) { used[i] = 1; continue; }
      const members = [a.p];
      used[i] = 1;
      const gx = Math.floor(a.sx / R), gy = Math.floor(a.sy / R);
      for (let dx = -1; dx <= 1; dx++) for (let dy = -1; dy <= 1; dy++) {
        for (const j of grid.get(key(gx + dx, gy + dy)) || []) {
          if (used[j]) continue;
          const b = pts[j];
          if ((b.sx - a.sx) ** 2 + (b.sy - a.sy) ** 2 <= R * R) { members.push(b.p); used[j] = 1; }
        }
      }
      const weight = members.reduce((s, m) => s + m.weight, 0);
      const rate = members.reduce((s, m) => s + (m.rate || 0), 0);
      const active = Math.max(...members.map(m => m.active || 0));
      let spread = 0;
      for (const m of members) spread = Math.max(spread, Math.abs(m.u[0] - a.p.u[0]) + Math.abs(m.u[1] - a.p.u[1]));
      const colocated = spread * maxK < 6;
      const r = members.length === 1 ? this.radius(a.p.weight, this.opts.compact) : clamp(9 + Math.log2(members.length) * 2.6 + Math.log10(1 + weight) * 0.6, 10, this.opts.compact ? 16 : 24);
      items.push({ kind: members.length === 1 ? 'point' : 'cluster', sx: a.sx, sy: a.sy, r, members, weight, rate, active, colocated, p: a.p, id: members.length === 1 ? a.p.id : 'c:' + a.p.id });
    }
    this.items = items;
    this.remapHover();
    if (this.spider) {
      const anchor = items.find(it => it.id === this.spider.id);
      if (anchor) this.makeSpider(anchor); else this.spider = null;
    }
  }

  radius(weight, compact) {
    const base = compact ? 2.5 : 3.5;
    const span = compact ? 5 : 9;
    return base + span * clamp((Math.log10(1 + weight) - 3) / 6, 0, 1);
  }

  makeSpider(cluster) {
    const n = cluster.members.length;
    const items = [];
    const ring = Math.max(26, 10 + n * 3.2);
    cluster.members.forEach((m, i) => {
      let rr = ring, ang = (i / n) * Math.PI * 2 - Math.PI / 2;
      if (n > 14) { rr = 22 + 7 * Math.sqrt(i + 1) * 2.2; ang = i * 2.39996; }   // golden-angle spiral for big groups
      items.push({ kind: 'point', sx: cluster.sx + Math.cos(ang) * rr, sy: cluster.sy + Math.sin(ang) * rr, r: Math.max(4.5, this.radius(m.weight)), members: [m], p: m, id: m.id, weight: m.weight, rate: m.rate, active: m.active, spider: true });
    });
    this.spider = { id: cluster.id, cx: cluster.sx, cy: cluster.sy, items };
  }

  // ---------------------------------------------------------------- events

  bindEvents() {
    const o = this.over;
    let drag = null, moved = false;
    o.addEventListener('wheel', e => {
      e.preventDefault();
      const r = o.getBoundingClientRect();
      this.zoomAt(e.clientX - r.left, e.clientY - r.top, Math.exp(-e.deltaY * 0.0016));
    }, { passive: false });
    o.addEventListener('pointerdown', e => {
      if (e.button !== 0) return;
      drag = { x: e.clientX, y: e.clientY, vx: this.view.x, vy: this.view.y };
      moved = false; this.dragging = true;
      o.setPointerCapture(e.pointerId);
    });
    o.addEventListener('pointermove', e => {
      const r = o.getBoundingClientRect();
      const sx = e.clientX - r.left, sy = e.clientY - r.top;
      this.pointer = { sx, sy, e };
      if (drag) {
        const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
        if (Math.abs(dx) + Math.abs(dy) > 3) moved = true;
        if (moved) {
          this.setView({ k: this.view.k, x: drag.vx + dx, y: drag.vy + dy }, false);
          this.emitHover(null, e);
          o.style.cursor = 'grabbing';
          return;
        }
      }
      this.handleHover(sx, sy, e);
    });
    o.addEventListener('pointerup', e => {
      o.style.cursor = '';
      const wasDrag = drag && moved;
      drag = null; this.dragging = false;
      if (wasDrag) return;
      const r = o.getBoundingClientRect();
      this.handleClick(e.clientX - r.left, e.clientY - r.top, e);
    });
    o.addEventListener('pointerleave', e => {
      this.pointer = null;
      if (drag) return;
      // forget what was under the cursor, so no hover ring or country highlight is left behind
      this.hoverItem = null; o.style.cursor = '';
      if (this.hoverCountry) { this.hoverCountry = null; this.dirtyBase = true; }
      this.emitHover(null, e);
    });
    o.addEventListener('dblclick', e => {
      const r = o.getBoundingClientRect();
      this.zoomAt(e.clientX - r.left, e.clientY - r.top, 2.2, true);
    });
    o.addEventListener('contextmenu', e => {
      if (!this.opts.onContext) return;
      e.preventDefault();
      const r = o.getBoundingClientRect();
      const [lon, lat] = this.toLonLat(e.clientX - r.left, e.clientY - r.top);
      this.opts.onContext({ lon, lat, clientX: e.clientX, clientY: e.clientY });
    });
    o.tabIndex = 0;
    o.addEventListener('keydown', e => {
      const step = 80;
      if (e.key === '+' || e.key === '=') this.zoomAt(this.w / 2, this.h / 2, 1.6, true);
      else if (e.key === '-') this.zoomAt(this.w / 2, this.h / 2, 1 / 1.6, true);
      else if (e.key === 'ArrowLeft') this.setView({ ...this.view, x: this.view.x + step }, true);
      else if (e.key === 'ArrowRight') this.setView({ ...this.view, x: this.view.x - step }, true);
      else if (e.key === 'ArrowUp') this.setView({ ...this.view, y: this.view.y + step }, true);
      else if (e.key === 'ArrowDown') this.setView({ ...this.view, y: this.view.y - step }, true);
      else if (e.key === '0' || e.key === 'Home') this.fit();
      else return;
      e.preventDefault();
    });
  }

  pick(sx, sy) {
    if (this.spider) {
      let best = null, bd = 1e9;
      for (const it of this.spider.items) {
        const d = Math.hypot(it.sx - sx, it.sy - sy);
        if (d <= Math.max(12, it.r + 6) && d < bd) { best = it; bd = d; }
      }
      if (best) return best;
    }
    let best = null, bd = 1e9;
    const reach = this.opts.simple ? 7 : 12;
    for (const it of this.items) {
      const d = Math.hypot(it.sx - sx, it.sy - sy);
      if (d <= Math.max(reach, it.r + 6) && (d < bd || (d === bd && this.opts.simple))) { best = it; bd = d; }
    }
    if (best) return best;
    if (this.home) {
      const [hx, hy] = this.toScreen(...this.home.u);
      if (Math.hypot(hx - sx, hy - sy) < 12) return { kind: 'home', sx: hx, sy: hy, home: this.home };
    }
    if (this.opts.mode === 'choropleth' || this.opts.countryHover) return this.pickCountry(sx, sy);
    return null;
  }

  pickCountry(sx, sy) {
    const world = this.zoom > 2.2 && this.worldHi ? this.worldHi : this.world;
    if (!world) return null;
    const ux = (sx - this.view.x) / this.view.k, uy = (sy - this.view.y) / this.view.k;
    for (const c of world) {
      const [x0, y0, x1, y1] = c.bbox;
      if (ux < x0 || ux > x1 || uy < y0 || uy > y1) continue;
      if (this.hit.isPointInPath(c.path, ux * 1000, uy * 1000)) return { kind: 'country', iso: c.iso, name: c.name, value: this.choro?.values.get(c.iso) || 0, sx, sy };
    }
    return null;
  }

  handleHover(sx, sy, e) {
    const it = this.pick(sx, sy);
    this.over.style.cursor = it && it.kind !== 'country' ? 'pointer' : '';
    const iso = it?.kind === 'country' ? it.iso : null;
    if (iso !== this.hoverCountry) { this.hoverCountry = iso; this.dirtyBase = true; }
    this.hoverItem = it;
    this.emitHover(it, e);
  }

  emitHover(it, e) { this.opts.onHover?.(it, e); }

  handleClick(sx, sy, e) {
    const it = this.pick(sx, sy);
    if (!it) { if (this.spider) { this.spider = null; } this.opts.onSelect?.(null, e); return; }
    if (it.kind === 'cluster') {
      if (it.colocated || this.zoom >= this.opts.maxZoom * 0.9) { this.makeSpider(it); return; }
      // zoom until the members separate: estimate from their spread
      let spread = 0;
      for (const m of it.members) spread = Math.max(spread, Math.hypot(m.u[0] - it.p.u[0], m.u[1] - it.p.u[1]));
      const need = spread > 0 ? clamp((40 / (spread * this.view.k)), 1.8, 12) : 3;
      const cx = it.members.reduce((s, m) => s + m.u[0], 0) / it.members.length;
      const cy = it.members.reduce((s, m) => s + m.u[1], 0) / it.members.length;
      const k = clamp(this.view.k * need, this.minK(), this.minK() * this.opts.maxZoom);
      const a = this.area(); this.setView({ k, x: a.x + a.w / 2 - cx * k, y: a.y + a.h / 2 - cy * k }, true);
      return;
    }
    this.opts.onSelect?.(it, e);
  }

  // ---------------------------------------------------------------- rendering

  frame(t) {
    if (this.destroyed) return;
    this.raf = requestAnimationFrame(tt => this.frame(tt));
    const minDt = 1000 / (document.hidden ? 2 : this.opts.fps);
    if (t - this.lastFrame < minDt) return;
    const dt = Math.min(0.1, (t - this.last) / 1000);
    this.last = t; this.lastFrame = t;
    if (!this.w) return;

    if (this.target) {
      const p = clamp((t - this.target.t0) / this.target.dur, 0, 1);
      const e = 1 - Math.pow(1 - p, 3);
      const f = this.target.from;
      // interpolate in log-scale for k so zooming feels uniform
      const k = Math.exp(Math.log(f.k) + (Math.log(this.target.k) - Math.log(f.k)) * e);
      const cxF = (this.w / 2 - f.x) / f.k, cyF = (this.h / 2 - f.y) / f.k;
      const cxT = (this.w / 2 - this.target.x) / this.target.k, cyT = (this.h / 2 - this.target.y) / this.target.k;
      const cx = cxF + (cxT - cxF) * e, cy = cyF + (cyT - cyF) * e;
      this.view = { k, x: this.w / 2 - cx * k, y: this.h / 2 - cy * k };
      if (p >= 1) { this.view = { k: this.target.k, x: this.target.x, y: this.target.y }; this.target = null; }
      this.dirtyBase = true; this.dirtyCluster = true; this.spider = null;
    }
    if (this.dirtyBase) this.renderBase();
    if (this.dirtyCluster) this.recluster();
    if (this.rehover && !this.target && !this.dragging) {
      this.rehover = false;
      if (this.pointer) this.handleHover(this.pointer.sx, this.pointer.sy, this.pointer.e);
    }
    this.renderOverlay(t, dt);
  }

  renderBase() {
    this.dirtyBase = false;
    const ctx = this.bctx, c = this.c, { k, x, y } = this.view, dpr = this.dpr;
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.fillStyle = c.ocean;
    ctx.fillRect(0, 0, this.base.width, this.base.height);
    // graticule every 30°
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.strokeStyle = c.grat; ctx.lineWidth = 1;
    ctx.beginPath();
    for (let lon = -180; lon <= 180; lon += 30) {
      const [sx] = this.toScreen(project(lon, 0)[0], 0);
      ctx.moveTo(sx, this.toScreen(0, TOP)[1]); ctx.lineTo(sx, this.toScreen(0, BOTTOM)[1]);
    }
    for (let lat = -60; lat <= 90; lat += 30) {
      const sy = this.toScreen(0, project(0, lat)[1])[1];
      ctx.moveTo(this.toScreen(0, 0)[0], sy); ctx.lineTo(this.toScreen(1, 0)[0], sy);
    }
    ctx.stroke();

    const world = this.zoom > 2.2 && this.worldHi ? this.worldHi : this.world;
    if (!world) return;
    const s = k / 1000;
    ctx.setTransform(dpr * s, 0, 0, dpr * s, dpr * x, dpr * y);
    ctx.lineWidth = (this.opts.compact ? 0.6 : 0.8) / s;
    ctx.lineJoin = 'round';
    const vx0 = -x / k, vy0 = -y / k, vx1 = (this.w - x) / k, vy1 = (this.h - y) / k;
    const choro = this.opts.mode === 'choropleth' && this.choro;
    for (const ctry of world) {
      const [bx0, by0, bx1, by1] = ctry.bbox;
      if (bx1 < vx0 || bx0 > vx1 || by1 < vy0 || by0 > vy1) continue;
      let fill = c.land;
      if (choro) {
        const v = this.choro.values.get(ctry.iso) || 0;
        if (v > 0) {
          const steps = c.seq.length ? c.seq : ['#1b3a5c', '#1f5a94', '#2370cd', '#338ced', '#6aabf1', '#b6d5f8'];
          // log scale spread between the smallest and largest country, so the ramp's steps are all used
          const { min, max } = this.choro;
          const tt = max <= min ? 1 : this.choro.log ? Math.log(v / min) / Math.log(max / min) : (v - min) / (max - min);
          fill = steps[clamp(Math.floor(tt * steps.length), 0, steps.length - 1)];
        }
      }
      if (ctry.iso && ctry.iso === this.hoverCountry) fill = choro ? fill : c.hover;
      ctx.fillStyle = fill;
      ctx.fill(ctry.path);
      ctx.strokeStyle = ctry.iso && ctry.iso === this.hoverCountry ? c.text2 : c.border;
      ctx.stroke(ctry.path);
    }
  }

  colorFor(it) {
    const c = this.c;
    if (this.opts.simple) return it.p.dir === 'out' ? c.up : it.p.dir === 'in' ? c.down : c.idle;
    if (it.members.length === 1 && it.p.color) return it.p.color;
    if (this.opts.colorBy === 'direction') {
      let up = 0, down = 0;
      for (const m of it.members) { up += m.up || 0; down += m.down || 0; }
      const share = up + down > 0 ? up / (up + down) : 0.5;
      return share > 0.6 ? c.up : share < 0.4 ? c.down : c.neutral;
    }
    if (this.opts.colorBy === 'app' && it.members.length > 1) {
      const colors = new Set(it.members.map(m => m.color || c.neutral));
      return colors.size === 1 ? [...colors][0] : c.neutral;
    }
    return it.active > 0.66 ? c.down : it.active > 0.2 ? rgba(c.down, 0.62) : c.idle;
  }

  renderOverlay(t, dt) {
    const ctx = this.octx, c = this.c, dpr = this.dpr;
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.clearRect(0, 0, this.over.width, this.over.height);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    if (this.opts.mode !== 'traffic') { this.drawHome(ctx, t); return; }

    const home = this.home ? this.toScreen(...this.home.u) : null;
    const items = this.spider ? this.items.filter(i => i.id !== this.spider.id).concat(this.spider.items) : this.items;
    const hl = this.highlightId;
    const hov = this.hoverItem;

    // arcs
    if (home && this.opts.arcs) {
      for (const it of items) {
        const emph = (hl && it.members.some(m => m.id === hl)) || it === hov;
        if (!emph && it.active < 0.05 && !this.opts.allArcs) continue;
        const ctrl = this.arcCtrl(home, [it.sx, it.sy]);
        ctx.beginPath();
        ctx.moveTo(home[0], home[1]);
        ctx.quadraticCurveTo(ctrl[0], ctrl[1], it.sx, it.sy);
        ctx.strokeStyle = emph ? rgba(c.text1, 0.8) : rgba(c.down, 0.12 + 0.35 * it.active);
        ctx.lineWidth = emph ? 1.6 : 1;
        ctx.stroke();
      }
    }

    // particles: blue travels remote → home (download), orange travels home → remote (upload)
    if (home && this.opts.particles) {
      const alive = new Set();
      for (const it of items) {
        if (!(it.rate > 0)) continue;
        alive.add(it.id);
        let up = 0, down = 0;
        for (const m of it.members) { up += m.up || 0; down += m.down || 0; }
        const n = clamp(Math.ceil(Math.log10(Math.max(1, it.rate) / 300)), 1, this.opts.compact ? 3 : 6);
        let ps = this.particles.get(it.id);
        if (!ps || ps.length !== n) {
          ps = Array.from({ length: n }, (_, i) => ({ p: (i + Math.random() * 0.5) / n, out: Math.random() < up / Math.max(1, up + down) }));
          this.particles.set(it.id, ps);
        }
        const ctrl = this.arcCtrl(home, [it.sx, it.sy]);
        const len = Math.hypot(it.sx - home[0], it.sy - home[1]) + 1;
        const speed = clamp(140 / len, 0.15, 1.4);
        for (const q of ps) {
          q.p += dt * speed;
          if (q.p >= 1) { q.p -= 1; q.out = Math.random() < up / Math.max(1, up + down); }
          const tt = q.out ? q.p : 1 - q.p;
          const [px, py] = quad(home, ctrl, [it.sx, it.sy], tt);
          ctx.beginPath();
          ctx.arc(px, py, this.opts.compact ? 1.6 : 2.2, 0, Math.PI * 2);
          ctx.fillStyle = q.out ? c.up : c.down;
          ctx.fill();
        }
      }
      for (const id of this.particles.keys()) if (!alive.has(id)) this.particles.delete(id);
    }

    // spider legs
    if (this.spider) {
      ctx.strokeStyle = rgba(c.text2, 0.5); ctx.lineWidth = 1;
      for (const it of this.spider.items) {
        ctx.beginPath(); ctx.moveTo(this.spider.cx, this.spider.cy); ctx.lineTo(it.sx, it.sy); ctx.stroke();
      }
      ctx.beginPath(); ctx.arc(this.spider.cx, this.spider.cy, 3, 0, Math.PI * 2); ctx.fillStyle = c.text2; ctx.fill();
    }

    if (this.opts.simple) { this.drawSimpleDots(ctx, items, hov); this.drawHome(ctx, t); return; }

    // dots and clusters (smallest last so they stay on top)
    const sorted = [...items].sort((a, b) => b.r - a.r);
    for (const it of sorted) {
      const col = this.colorFor(it);
      if (it.active > 0.66 && !this.opts.compact) {
        const pulse = 0.5 + 0.5 * Math.sin(t / 380 + it.sx);
        ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r + 4 + pulse * 4, 0, Math.PI * 2);
        ctx.fillStyle = rgba(c.down, 0.10 + 0.08 * pulse); ctx.fill();
      }
      ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r + 2, 0, Math.PI * 2);
      ctx.fillStyle = c.surface; ctx.fill();
      ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r, 0, Math.PI * 2);
      ctx.fillStyle = col; ctx.fill();
      if (it.kind === 'cluster') {
        ctx.fillStyle = '#ffffff';
        ctx.font = `600 ${this.opts.compact ? 9 : 11}px "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif`;
        ctx.textAlign = 'center'; ctx.textBaseline = 'middle';
        ctx.fillText(String(it.members.length), it.sx, it.sy + 0.5);
      }
      const isHl = (hl && it.members.some(m => m.id === hl)) || it === hov;
      if (isHl) {
        ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r + 5, 0, Math.PI * 2);
        ctx.strokeStyle = c.text1; ctx.lineWidth = 2; ctx.stroke();
      }
    }

    // new-endpoint pulses
    const now = performance.now();
    this.pulses = this.pulses.filter(p => now - p.t0 < 1600);
    for (const p of this.pulses) {
      const f = (now - p.t0) / 1600;
      const [sx, sy] = this.toScreen(p.u[0], p.u[1]);
      ctx.beginPath(); ctx.arc(sx, sy, 4 + f * 26, 0, Math.PI * 2);
      ctx.strokeStyle = rgba(c.up, 0.9 * (1 - f)); ctx.lineWidth = 2; ctx.stroke();
    }

    if (this.opts.labels && !this.opts.compact) this.drawLabels(ctx, items);
    this.drawHome(ctx, t);
  }

  /** Widget style: one small dot per server, coloured incoming (blue) / outgoing (orange), dimmer when idle. */
  drawSimpleDots(ctx, items, hov) {
    const c = this.c;
    for (const it of items) {
      ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r + 1, 0, Math.PI * 2);
      ctx.fillStyle = rgba(c.ocean, 0.9); ctx.fill();
      ctx.beginPath(); ctx.arc(it.sx, it.sy, it.r, 0, Math.PI * 2);
      ctx.fillStyle = rgba(this.colorFor(it), 0.35 + 0.65 * clamp(it.active, 0, 1)); ctx.fill();
    }
    if (hov && hov.kind === 'point') {
      ctx.beginPath(); ctx.arc(hov.sx, hov.sy, hov.r + 3.5, 0, Math.PI * 2);
      ctx.strokeStyle = c.text1; ctx.lineWidth = 1.5; ctx.stroke();
    }
  }

  arcCtrl(a, b) {
    const mx = (a[0] + b[0]) / 2, my = (a[1] + b[1]) / 2;
    const dx = b[0] - a[0], dy = b[1] - a[1];
    const d = Math.hypot(dx, dy);
    let nx = -dy / (d || 1), ny = dx / (d || 1);
    if (ny > 0) { nx = -nx; ny = -ny; }           // always bow upwards
    const lift = Math.min(d * 0.28, 220);
    return [mx + nx * lift, my + ny * lift];
  }

  drawHome(ctx, t) {
    if (!this.home) return;
    const c = this.c;
    const [hx, hy] = this.toScreen(...this.home.u);
    if (this.opts.simple) {
      ctx.beginPath(); ctx.arc(hx, hy, 4.5, 0, Math.PI * 2); ctx.strokeStyle = c.text1; ctx.lineWidth = 1.2; ctx.stroke();
      ctx.beginPath(); ctx.arc(hx, hy, 1.8, 0, Math.PI * 2); ctx.fillStyle = c.text1; ctx.fill();
      return;
    }
    const pulse = (t % 2400) / 2400;
    ctx.beginPath(); ctx.arc(hx, hy, 5 + pulse * 14, 0, Math.PI * 2);
    ctx.strokeStyle = rgba(c.text1, 0.5 * (1 - pulse)); ctx.lineWidth = 1.5; ctx.stroke();
    ctx.beginPath(); ctx.arc(hx, hy, 6, 0, Math.PI * 2); ctx.fillStyle = c.surface; ctx.fill();
    ctx.beginPath(); ctx.arc(hx, hy, 4, 0, Math.PI * 2); ctx.fillStyle = c.text1; ctx.fill();
    if (!this.opts.compact) {
      ctx.font = '600 11px "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif';
      ctx.textAlign = 'left'; ctx.textBaseline = 'middle';
      ctx.lineWidth = 3; ctx.strokeStyle = c.ocean; ctx.strokeText('You', hx + 9, hy);
      ctx.fillStyle = c.text1; ctx.fillText('You', hx + 9, hy);
    }
  }

  drawLabels(ctx, items) {
    const zoom = this.zoom;
    const max = zoom < 1.5 ? 6 : zoom < 4 ? 14 : 40;
    const cand = items.filter(it => it.kind === 'point' && it.p.label).sort((a, b) => b.weight - a.weight).slice(0, max * 2);
    const placed = [];
    ctx.font = '11px "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif';
    ctx.textAlign = 'left'; ctx.textBaseline = 'middle';
    let n = 0;
    for (const it of cand) {
      if (n >= max) break;
      const text = it.p.label;
      const w = ctx.measureText(text).width;
      const x = it.sx + it.r + 5, y = it.sy;
      const box = [x - 2, y - 8, x + w + 2, y + 8];
      if (box[2] > this.w || placed.some(b => !(box[2] < b[0] || box[0] > b[2] || box[3] < b[1] || box[1] > b[3]))) continue;
      if (items.some(o => o !== it && o.sx > box[0] - o.r && o.sx < box[2] + o.r && Math.abs(o.sy - y) < o.r + 6)) continue;
      placed.push(box);
      ctx.lineWidth = 3; ctx.strokeStyle = this.c.ocean; ctx.strokeText(text, x, y);
      ctx.fillStyle = this.c.text2; ctx.fillText(text, x, y);
      n++;
    }
  }
}
