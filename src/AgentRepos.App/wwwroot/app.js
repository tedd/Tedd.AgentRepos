// Small helpers that Blazor cannot do: tooltips in the top layer, dialogs, scrolling and search marks.
(() => {
  'use strict';

  // ---------- errors go to the log file of the app. Blazor writes its errors with console.error. ----------
  const report = (...a) => window.chrome?.webview?.postMessage('error:' + a.map(x => x?.stack || String(x)).join(' ').slice(0, 4000));
  const write = console.error;
  console.error = (...a) => { write.apply(console, a); report(...a); };
  addEventListener('error', e => report(e.error ?? e.message));
  addEventListener('unhandledrejection', e => report(e.reason));

  // ---------- tooltips: any element with data-tip. The first line is the title. ----------
  const tip = document.createElement('div');
  tip.id = 'tip'; tip.popover = 'manual'; tip.setAttribute('role', 'tooltip');
  document.addEventListener('DOMContentLoaded', () => document.body.append(tip));
  let owner = null, timer = 0;

  function show(el) {
    const text = el.dataset.tip;
    if (!text || !el.isConnected) return;
    tip.replaceChildren(...text.split('\n').map((t, i) => { const d = document.createElement(i ? 'div' : 'strong'); d.textContent = t; return d; }));
    // A modal dialog is in the top layer. The popover must be opened after it to be above it.
    if (tip.matches(':popover-open')) tip.hidePopover();
    tip.showPopover();
    const r = el.getBoundingClientRect(), t = tip.getBoundingClientRect(), gap = 6;
    let y = r.bottom + gap; if (y + t.height > innerHeight - 4) y = Math.max(4, r.top - t.height - gap);
    const x = Math.min(Math.max(4, r.left), innerWidth - t.width - 8);
    tip.style.left = x + 'px'; tip.style.top = y + 'px';
  }
  function hide() { clearTimeout(timer); owner = null; if (tip.matches(':popover-open')) tip.hidePopover(); }
  function enter(el, wait) { if (el === owner) return; hide(); owner = el; timer = setTimeout(() => show(el), wait); }
  document.addEventListener('pointerover', e => { const el = e.target.closest?.('[data-tip]'); if (el) enter(el, 250); else if (owner) hide(); });
  document.addEventListener('focusin', e => { const el = e.target.closest?.('[data-tip]'); if (el && el.matches(':focus-visible')) enter(el, 0); });
  document.addEventListener('focusout', hide);
  document.addEventListener('pointerdown', hide, true);
  document.addEventListener('scroll', hide, true);
  document.addEventListener('keydown', e => { if (e.key === 'Escape') hide(); });

  // ---------- keys: Ctrl+F and "/" go to the search field of the page ----------
  document.addEventListener('keydown', e => {
    const typing = /^(INPUT|TEXTAREA|SELECT)$/.test(document.activeElement?.tagName);
    if ((e.ctrlKey && e.key === 'f') || (e.key === '/' && !typing)) {
      const s = document.querySelector('main [data-search]');
      if (s) { e.preventDefault(); s.focus(); s.select(); }
    }
  });

  // ---------- links in chat text must not leave the app page. A click with the middle button is 'auxclick'. ----------
  for (const type of ['click', 'auxclick']) document.addEventListener(type, e => { const a = e.target.closest?.('.md a[href]'); if (a && !/^https?:/i.test(a.getAttribute('href'))) e.preventDefault(); });

  window.ui = {
    openDialog(el) { if (el && !el.open) el.showModal(); },
    closeDialog(el) { if (el?.open) el.close(); },
    // Closes on Escape and on a click beside the dialog, and tells the component.
    watchDialog(el, ref) {
      if (!el || el.dataset.watched) return;
      el.dataset.watched = '1';
      el.addEventListener('close', () => ref.invokeMethodAsync('OnDialogClosed').catch(() => { }));
      el.addEventListener('pointerdown', e => { if (e.target === el) el.close(); });
    },
    scrollTo(id, block) { document.getElementById(id)?.scrollIntoView({ block: block || 'center' }); },
    scrollTop(el) { if (el) el.scrollTop = 0; },
    scrollBottom(el) { if (el) el.scrollTop = el.scrollHeight; },
    focus(sel) { const e = document.querySelector(sel); e?.focus(); },
    // Keeps the visible text in place when older messages are added above it.
    holdPosition(el) { if (el) el.dataset.fromEnd = el.scrollHeight - el.scrollTop; },
    restorePosition(el) { if (el) el.scrollTop = el.scrollHeight - el.dataset.fromEnd; },
    // Marks the search words without a change of the document.
    highlight(root, words) {
      if (!window.CSS?.highlights) return;
      CSS.highlights.delete('hit');
      if (!root || !words?.length) return;
      const ranges = [], walk = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
      const list = words.map(w => w.toLowerCase()).filter(w => w.length > 0);
      for (let n; (n = walk.nextNode()) && ranges.length < 2000;) {
        const t = n.data.toLowerCase();
        for (const w of list) for (let i = t.indexOf(w); i >= 0; i = t.indexOf(w, i + w.length)) { const r = new Range(); r.setStart(n, i); r.setEnd(n, i + w.length); ranges.push(r); }
      }
      if (ranges.length) CSS.highlights.set('hit', new Highlight(...ranges));
    }
  };
})();
