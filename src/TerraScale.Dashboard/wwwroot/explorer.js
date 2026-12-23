(function () {
  if (window.tsExplorerInspector) return;

  let current = '';
  let target = '';
  let queued = false;

  function panel() {
    return document.getElementById('explorer-inspector');
  }

  function rows() {
    return [...document.querySelectorAll('#explorer-grid-table tbody tr[data-doc-id]')];
  }

  function rowFor(id) {
    return id ? rows().find(row => row.dataset.docId === id) || null : null;
  }

  function mark(id) {
    for (const row of document.querySelectorAll('#explorer-grid-table tr.is-inspected')) {
      if (row.dataset.docId === id) continue;
      row.classList.remove('is-inspected');
      row.querySelector('[data-inspect]')?.setAttribute('aria-expanded', 'false');
    }
    const row = rowFor(id);
    if (!row) return;
    row.classList.add('is-inspected');
    row.querySelector('[data-inspect]')?.setAttribute('aria-expanded', 'true');
  }

  function text(el, selector, value) {
    const target = el.querySelector(selector);
    if (target && target.textContent !== value) target.textContent = value;
  }

  function fill(el, row) {
    const id = row.dataset.docId || '';
    el.dataset.inspectDocId = id;
    text(el, '[data-inspector-id]', id);
    text(el, '[data-inspector-created]', row.dataset.docCreated || '—');
    text(el, '[data-inspector-updated]', row.dataset.docUpdated || '—');
    const json = row.dataset.docJson || '{}';
    const code = el.querySelector('#explorer-inspector-snippet code');
    if (code && code.dataset.json !== json) {
      code.dataset.json = json;
      if (window.__tsHighlightJson) window.__tsHighlightJson(code, json);
      else code.textContent = json;
    }
    const copy = el.querySelector('[data-inspector-copy]');
    if (copy) copy.dataset.copyValue = id;
    el.querySelector('[data-inspector-gone]').hidden = true;
    el.querySelector('[data-inspector-edit]').disabled = false;
    const all = rows();
    const index = all.indexOf(row);
    for (const step of el.querySelectorAll('[data-inspector-step]')) {
      const next = index + Number(step.dataset.inspectorStep);
      step.disabled = next < 0 || next >= all.length;
    }
  }

  function open(row, focus) {
    const el = panel();
    if (!el || !row) return;
    current = row.dataset.docId || '';
    target = el.dataset.inspectorTarget || '';
    fill(el, row);
    mark(current);
    el.hidden = false;
    if (focus) el.querySelector('#explorer-inspector-title')?.focus({ preventScroll: true });
    if (window.matchMedia('(min-width: 1101px)').matches) {
      requestAnimationFrame(() => {
        const box = el.getBoundingClientRect();
        if (box.top < 0 || box.bottom > window.innerHeight) el.scrollIntoView({ block: box.height > window.innerHeight ? 'start' : 'nearest' });
      });
    } else {
      requestAnimationFrame(() => row.scrollIntoView({ block: 'nearest' }));
    }
  }

  function close(returnFocus) {
    const el = panel();
    if (!el || el.hidden) return;
    const id = current;
    current = '';
    el.hidden = true;
    delete el.dataset.inspectDocId;
    mark('');
    if (returnFocus === false) return;
    const opener = rowFor(id)?.querySelector('[data-inspect]');
    (opener || document.getElementById('explorer-grid-table'))?.focus({ preventScroll: false });
  }

  function step(delta) {
    const all = rows();
    const index = all.indexOf(rowFor(current));
    const next = all[index + delta];
    if (index < 0 || !next) return;
    open(next, false);
    requestAnimationFrame(() => next.scrollIntoView({ block: 'nearest' }));
  }

  function sync() {
    queued = false;
    const el = panel();
    if (!el || el.hidden || !current) return;
    if ((el.dataset.inspectorTarget || '') !== target) {
      const inside = el.contains(document.activeElement);
      close(false);
      if (inside) document.getElementById('explorer-grid-table')?.focus({ preventScroll: true });
      return;
    }
    const row = rowFor(current);
    if (row) {
      fill(el, row);
      mark(current);
      return;
    }
    el.querySelector('[data-inspector-gone]').hidden = false;
    el.querySelector('[data-inspector-edit]').disabled = true;
    for (const button of el.querySelectorAll('[data-inspector-step]')) button.disabled = true;
  }

  document.addEventListener('click', e => {
    const trigger = e.target.closest?.('[data-inspect]');
    if (trigger) {
      const row = trigger.closest('tr[data-doc-id]');
      if (!row) return;
      e.preventDefault();
      const el = panel();
      if (el && !el.hidden && current === row.dataset.docId) close(true);
      else open(row, true);
      return;
    }
    if (!e.target.closest?.('#explorer-inspector')) return;
    if (e.target.closest('[data-inspector-close]')) {
      e.preventDefault();
      close(true);
      return;
    }
    const stepper = e.target.closest('[data-inspector-step]');
    if (stepper) {
      e.preventDefault();
      step(Number(stepper.dataset.inspectorStep));
    }
  });

  document.addEventListener('keydown', e => {
    if (e.defaultPrevented || e.isComposing || window.tsDialogs?.top()) return;
    const el = panel();
    if (!el || el.hidden || !el.contains(document.activeElement)) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      close(true);
    } else if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && e.altKey) {
      e.preventDefault();
      step(e.key === 'ArrowUp' ? -1 : 1);
    }
  });

  new MutationObserver(() => {
    if (queued || !current) return;
    queued = true;
    requestAnimationFrame(sync);
  }).observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ['data-doc-json', 'data-inspector-target'] });

  window.tsExplorerInspector = { open: row => open(row, true), close, step };
})();
