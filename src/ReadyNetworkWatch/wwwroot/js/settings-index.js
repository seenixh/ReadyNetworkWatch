// Beside the Settings cards: a list of them that follows the scrolling and goes to the one clicked, under a search box
// that finds a setting by the words on it, in its description or among its choices (Ctrl+F). Enter or a click goes to
// a setting found and lights it up for a moment; the arrow keys go through the list, the page following; Esc clears.
// In a narrow window the list and the search box make way for the cards (see .set-wrap in app.css).
import { esc } from './util.js';

/** How far into the page a section's title has to be scrolled to count as the one showing. */
const SHOWING_FROM = 24;
const RANK = { TITLE: 0, PHRASE: 1, WORDS: 2, WITH_PATH: 3, MORE: 4, TEXT: 5 };

/**
 * index: the <aside> with .set-find input, .set-find-x button, .set-none note and .set-list; page: the element
 * holding the section.card elements; scroller: what scrolls them.
 */
export function attachIndex({ index, page, scroller }) {
  const input = index.querySelector('.set-find input');
  const clear = index.querySelector('.set-find-x');
  const none = index.querySelector('.set-none');
  const list = index.querySelector('.set-list');
  let sections = [];          // { title, icon, target }
  let shown = [];             // what the list shows: sections, or settings found
  let selected = -1;
  // The section last chosen in the list, and where that scrolled to: it stays chosen while the page is still there,
  // even for a short section near the end that can't scroll up to the top.
  let goal = null, goalTop = 0, goalUntil = 0;
  let ring = null, ringTimer = 0, spyFrame = 0, follow = null;

  const searching = () => input.value.trim().length > 0;
  const visible = el => el && el.getClientRects().length > 0;
  /** How far down the scrolling content an element is. */
  const topOf = el => el.getBoundingClientRect().top - scroller.getBoundingClientRect().top + scroller.scrollTop;

  // ------------------------------------------------------------------ the list of sections

  function rebuild() {
    sections = [...page.querySelectorAll(':scope > section.card')].filter(visible).map(sec => {
      const h2 = sec.querySelector('.card-h h2, :scope > h2');
      return { title: (h2?.textContent || '').trim(), icon: h2?.querySelector('svg')?.outerHTML || '', target: sec, flash: sec.querySelector('.card-h') || sec };
    }).filter(s => s.title);
    if (searching()) search(); else showSections();
  }

  function showSections() {
    shown = sections;
    none.hidden = true;
    list.setAttribute('aria-label', 'Settings sections');
    draw();
    sync();
  }

  function draw() {
    list.innerHTML = shown.map((e, i) => `<button type="button" class="set-item${e.result ? ' found' : ''}" role="option" data-i="${i}"
        title="${esc(e.tip || e.title)}" tabindex="-1">${e.result ? '' : e.icon}<span><span class="tt">${esc(e.title)}</span>${e.hint ? `<span class="hint">${esc(e.hint)}</span>` : ''}</span></button>`).join('');
    selected = -1;
  }

  function select(i, { scrollList = true } = {}) {
    selected = i;
    list.querySelectorAll('.set-item').forEach((b, j) => { b.classList.toggle('on', j === i); b.setAttribute('aria-selected', j === i); });
    const b = list.children[i];
    if (b && scrollList) b.scrollIntoView({ block: 'nearest' });
    return b;
  }

  /** Marks the section showing at the top of the page (the last one, at the very end). */
  function sync() {
    if (searching() || !sections.length) return;
    const offset = scroller.scrollTop;
    let current = null;
    if (goal) {
      if (Math.abs(offset - goalTop) < 2) current = goal;
      else if (Date.now() < goalUntil) return;      // still scrolling there
      else goal = null;
    }
    if (!current) {
      const max = scroller.scrollHeight - scroller.clientHeight;
      if (max > 0 && offset >= max - 2) current = sections[sections.length - 1];
      else {
        current = sections[0];
        for (const s of sections) { if (topOf(s.target) > offset + SHOWING_FROM) break; current = s; }
      }
    }
    const i = shown.indexOf(current);
    if (i !== selected) select(i);
  }

  scroller.addEventListener('scroll', () => {
    cancelAnimationFrame(spyFrame);
    spyFrame = requestAnimationFrame(sync);
  }, { passive: true });

  /** Scrolls to a section or a setting found; a setting found lights up for a moment. */
  function goTo(e) {
    if (!e) return;
    const heading = !e.result || e.kind === 'title';
    // A section goes to the top; a setting goes a little way down, with what's above it in view.
    const top = Math.max(0, topOf(e.target) - (heading ? 12 : 96));
    const max = scroller.scrollHeight - scroller.clientHeight;
    goal = e.result ? null : e;
    goalTop = Math.min(top, Math.max(0, max));
    goalUntil = Date.now() + 900;
    scroller.scrollTo({ top, behavior: 'smooth' });
    if (e.result) flash(e.flash || e.target);
    else followSection(e);
  }

  /** Cards above that are still filling in (lists that load) move a section down: keep going to it for a moment. */
  function followSection(e) {
    follow?.disconnect();
    const until = Date.now() + 2000;
    follow = new ResizeObserver(() => {
      if (goal !== e || Date.now() > until) { follow?.disconnect(); follow = null; return; }
      const top = Math.max(0, topOf(e.target) - 12);
      goalTop = Math.min(top, Math.max(0, scroller.scrollHeight - scroller.clientHeight));
      goalUntil = Date.now() + 900;
      scroller.scrollTo({ top, behavior: 'smooth' });
    });
    follow.observe(page);
  }

  list.addEventListener('click', e => {
    const b = e.target.closest('.set-item');
    if (!b) return;
    const i = +b.dataset.i;
    select(i, { scrollList: false });
    goTo(shown[i]);
  });

  list.addEventListener('keydown', e => {
    const i = selected;
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (e.key === 'ArrowUp' && i <= 0 && searching()) { input.focus(); return; }
      const next = Math.max(0, Math.min(shown.length - 1, i + (e.key === 'ArrowDown' ? 1 : -1)));
      select(next)?.focus();
      goTo(shown[next]);
    } else if (e.key === 'Home' || e.key === 'End') {
      e.preventDefault();
      const next = e.key === 'Home' ? 0 : shown.length - 1;
      select(next)?.focus();
      goTo(shown[next]);
    } else if (e.key === 'Escape' && searching()) {
      e.preventDefault();
      setQuery('');
      input.focus();
    } else if ((e.key === 'Enter' || e.key === ' ') && shown[i]) {
      e.preventDefault();
      goTo(shown[i]);
    }
  });

  // ------------------------------------------------------------------ search

  function setQuery(q) {
    input.value = q;
    onInput();
  }

  function onInput() {
    clear.hidden = input.value.length === 0;
    if (!searching()) { showSections(); return; }
    search();
  }

  function search() {
    shown = find(input.value);
    draw();
    list.setAttribute('aria-label', 'Settings found');
    none.hidden = shown.length > 0;
  }

  input.addEventListener('input', onInput);
  input.addEventListener('keydown', e => {
    if (e.key === 'Escape' && input.value) { e.preventDefault(); e.stopPropagation(); setQuery(''); }
    else if (e.key === 'Enter' && searching() && shown.length) { e.preventDefault(); goTo(shown[selected >= 0 ? selected : 0]); }
    else if (e.key === 'ArrowDown' && shown.length) {
      e.preventDefault();
      // Into the list: the first setting found, or the section showing.
      const i = searching() || selected < 0 ? 0 : selected;
      select(i)?.focus();
      if (searching()) goTo(shown[i]);
    }
  });
  clear.addEventListener('click', () => { setQuery(''); input.focus(); });

  const onKey = e => {
    if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === 'f' && visible(index)) {
      e.preventDefault();
      input.focus();
      input.select();
    }
  };
  document.addEventListener('keydown', onKey);

  /**
   * Everything the search can find, in page order: section titles, settings (a row's name, with its choices, buttons
   * and tooltips), the descriptions under them, and other text (notes, statuses, the entries of a list).
   */
  function findables() {
    const all = [];
    for (const s of sections) {
      all.push({ kind: 'title', label: s.title, target: s.target, flash: s.flash });
      for (const el of s.target.querySelectorAll('.set-row, .about p, p.d, tbody tr, .pcs-row')) {
        if (!visible(el)) continue;
        if (el.matches('.set-row')) {
          const label = (el.querySelector('.t')?.textContent || '').replace(/\s+/g, ' ').trim();
          if (!label) continue;
          const more = [];
          el.querySelectorAll('.ctl option').forEach(o => more.push(o.textContent.trim()));
          el.querySelectorAll('.ctl button, .ctl a.btn, .ctl .check, .ctl .badge').forEach(b => more.push(b.textContent.replace(/\s+/g, ' ').trim()));
          el.querySelectorAll('[title], [placeholder], [aria-label]').forEach(x => {
            for (const k of ['title', 'placeholder', 'aria-label']) if (x.getAttribute(k)) more.push(x.getAttribute(k));
          });
          all.push({ kind: 'setting', label, path: s.title, target: el, more: more.filter(Boolean) });
          const d = el.querySelector('.d')?.textContent.replace(/\s+/g, ' ').trim();
          if (d) all.push({ kind: 'text', label, path: s.title, target: el, more: [d] });
        } else {
          // Text that isn't one setting's: found as its section, saying where the words are.
          const text = el.textContent.replace(/\s+/g, ' ').trim();
          if (text) all.push({ kind: 'text', label: s.title, path: s.title, target: el, more: [text], labelIsPlace: true });
        }
      }
    }
    return all;
  }

  /**
   * The settings that have every word typed, the best first: section titles, then settings named by the words as
   * typed, then by the words in any order, then by the words and their section, then by their choices or tooltips,
   * then by their descriptions and other text. A section's name alone doesn't find its settings: the section is found.
   */
  function find(query) {
    const words = query.toLowerCase().split(/\s+/).filter(Boolean);
    const phrase = words.join(' ');
    const ranked = [];
    let order = 0;
    for (const f of findables()) {
      order++;
      const label = f.labelIsPlace ? '' : f.label.toLowerCase(), path = (f.path || '').toLowerCase();
      const inLabel = words.every(w => label.includes(w));
      let rank, said = null;
      if (f.kind === 'title') {
        if (!inLabel) continue;
        rank = RANK.TITLE;
      } else if (f.kind === 'setting' && label.includes(phrase)) rank = RANK.PHRASE;
      else if (f.kind === 'setting' && inLabel) rank = RANK.WORDS;
      else if (f.kind === 'setting' && words.every(w => label.includes(w) || path.includes(w)) && words.some(w => label.includes(w))) rank = RANK.WITH_PATH;
      else {
        // Every word somewhere in it, one at least in its own words. What's said is the choice, tooltip or text with the
        // most of the words that aren't in its name or section (for other text, of all the words).
        const more = (f.more || []).join(' ').toLowerCase();
        if (!words.every(w => label.includes(w) || path.includes(w) || more.includes(w))) continue;
        if (!words.some(w => label.includes(w) || more.includes(w))) continue;
        const missing = words.filter(w => !label.includes(w) && !path.includes(w));
        const want = missing.length ? missing : f.labelIsPlace ? words : [];
        let best = 0;
        for (const m of want.length ? f.more || [] : []) {
          const low = m.toLowerCase(), n = want.filter(w => low.includes(w)).length;
          if (n > best || (n && n === best && m.length < said.length)) { best = n; said = m; }  // ties: the shortest
        }
        rank = f.kind === 'setting' ? RANK.MORE : RANK.TEXT;
      }
      const hint = f.kind === 'title' ? f.path
        : said == null ? f.path
        : f.kind === 'setting' && said.length <= 40 ? `${f.path} · ${said}` : snippet(said, words);
      ranked.push({ rank, order, e: { result: true, kind: f.kind, title: f.label, hint, tip: f.label, target: f.target, flash: f.flash || f.target } });
    }
    // One line for each place on the page, the best reason it was found.
    const places = new Set(), results = [];
    for (const { e } of ranked.sort((a, b) => a.rank - b.rank || a.order - b.order)) {
      if (places.has(e.flash) || results.length >= 60) continue;
      places.add(e.flash);
      results.push(e);
    }
    return results;
  }

  /** A few words of a long text around the first word looked for. */
  function snippet(text, words) {
    const low = text.toLowerCase();
    const at = Math.min(...words.map(w => low.indexOf(w)).filter(i => i >= 0), Infinity);
    const from = !isFinite(at) || at <= 30 ? 0 : text.lastIndexOf(' ', at - 24) + 1;
    let part = text.slice(from);
    if (part.length > 110) {
      const cut = part.lastIndexOf(' ', 110);
      part = part.slice(0, cut > 40 ? cut : 110) + '…';
    }
    return (from > 0 ? '…' : '') + part;
  }

  // ------------------------------------------------------------------ lighting up what the search went to

  /** A rounded outline in the accent color, faintly filled, around a setting, fading after a moment. */
  function flash(el) {
    ring?.remove();
    clearTimeout(ringTimer);
    const pr = page.getBoundingClientRect(), r = el.getBoundingClientRect();
    ring = document.createElement('div');
    ring.className = 'find-ring';
    Object.assign(ring.style, { left: `${r.left - pr.left - 6}px`, top: `${r.top - pr.top - 3}px`, width: `${r.width + 12}px`, height: `${r.height + 6}px` });
    page.append(ring);
    const mine = ring;
    ringTimer = setTimeout(() => { mine.remove(); if (ring === mine) ring = null; }, 2300);
  }

  return {
    rebuild,
    /** The page was drawn again: the sections and any search start over (scrolling stays where it was). */
    refresh: rebuild,
    /** Goes to a section (a section.card), as a click on it in the list does. False if it isn't in the list. */
    goToSection(el) {
      const e = sections.find(s => s.target === el);
      if (!e) return false;
      if (searching()) setQuery('');
      select(shown.indexOf(e));
      goTo(e);
      return true;
    },
    destroy() { document.removeEventListener('keydown', onKey); clearTimeout(ringTimer); cancelAnimationFrame(spyFrame); follow?.disconnect(); },
  };
}
