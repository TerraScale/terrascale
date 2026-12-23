(() => {
  const phone = window.matchMedia('(max-width: 640px)');
  const scrollers = '.ts-subtabs, .ts-table-wrap';
  const activeTab = '[aria-current="page"], [aria-selected="true"], .is-active';
  const content = 'a, button, input, select, img, svg, meter, progress';
  const lists = '.ts-table tbody, .ts-bu-plan-table tbody, [data-list]';
  const controls = 'a[href], button:not(:disabled), input:not([type="hidden"], :disabled), select:not(:disabled), summary';
  const typing = 'input:not([type="checkbox"], [type="radio"]), select, textarea, [contenteditable]';
  const ownKeys = '[role="tab"], [role="menuitem"], [role="option"], [role="radio"], [type="radio"], .ts-popover-menu';
  const steps = { ArrowDown: 1, ArrowUp: -1 };
  const shown = new WeakMap();
  const watched = new WeakSet();

  const text = (element) => element.textContent.replace(/\s+/g, ' ').trim();

  const set = (element, name, value) => {
    if (element.getAttribute(name) !== value) element.setAttribute(name, value);
  };

  const drop = (element, name) => {
    if (element.hasAttribute(name)) element.removeAttribute(name);
  };

  const kind = (cell, index, label) => {
    if (['', '—'].includes(text(cell)) && !cell.querySelector(content)) return 'empty';
    if (cell.colSpan > 1) return 'full';
    if (index === 0) return 'title';
    if (!label || label === 'Actions' || label === 'Action') return 'actions';
    return null;
  };

  const labelTable = (table) => {
    const heads = [...(table.tHead?.rows[0]?.cells ?? [])].map(text);
    if (!heads.length) return;
    set(table, 'role', 'table');
    for (const body of table.tBodies) {
      set(body, 'role', 'rowgroup');
      for (const row of body.rows) {
        set(row, 'role', 'row');
        [...row.cells].forEach((cell, index) => {
          const label = heads[index] ?? '';
          const card = kind(cell, index, label);
          set(cell, 'role', cell.tagName === 'TH' ? 'rowheader' : 'cell');
          if (card) set(cell, 'data-card', card);
          else drop(cell, 'data-card');
          if (card) drop(cell, 'data-label');
          else set(cell, 'data-label', label);
        });
      }
    }
  };

  const markEdges = (scroller) => {
    const room = scroller.scrollWidth - scroller.clientWidth;
    const at = Math.abs(scroller.scrollLeft);
    if (room <= 1) drop(scroller, 'data-scroll');
    else set(scroller, 'data-scroll', at <= 1 ? 'start' : at >= room - 1 ? 'end' : 'middle');
  };

  const showActive = (scroller) => {
    const active = scroller.matches('.ts-subtabs') ? scroller.querySelector(activeTab) : null;
    if (!active || !scroller.clientWidth) return;
    const key = active.id || active.getAttribute('href') || text(active);
    if (shown.get(scroller) === key) return;
    shown.set(scroller, key);
    const box = scroller.getBoundingClientRect();
    const tab = active.getBoundingClientRect();
    scroller.scrollLeft += tab.left - box.left - (box.width - tab.width) / 2;
  };

  const sizes = new ResizeObserver((entries) => {
    for (const { target } of entries) {
      showActive(target);
      markEdges(target);
    }
  });

  const drawn = (element) =>
    element.checkVisibility
      ? element.checkVisibility()
      : element.getClientRects().length > 0 || getComputedStyle(element).display === 'contents';

  const visible = (element) => drawn(element) && !element.closest('[inert]');

  const rowsOf = (list) => {
    const selector = list.dataset.list;
    const rows = list.tagName === 'TBODY' ? list.rows : selector ? list.querySelectorAll(selector) : list.children;
    return [...rows].filter((row) => visible(row) && controlsOf(row).length);
  };

  const controlsOf = (row) => [...(row.matches(controls) ? [row] : []), ...row.querySelectorAll(controls)].filter(visible);

  const listsHere = (usable = (list) => rowsOf(list).length) => {
    const scope = document.querySelector('dialog[open]') ?? document.getElementById('ts-workspace-body') ?? document.body;
    const found = [...scope.querySelectorAll(lists)].filter(usable);
    return found.sort((a, b) => Number(!!b.closest('[data-list-main]')) - Number(!!a.closest('[data-list-main]')));
  };

  const enter = (list) => {
    const row = rowsOf(list).find((item) => item.querySelector('[aria-current]') || item.matches('[aria-current]')) ?? rowsOf(list)[0];
    const options = controlsOf(row);
    (options.find((control) => !control.matches('.copy-btn, [data-copy], [data-copy-value]')) ?? options[0]).focus();
  };

  const jump = () => {
    const found = listsHere();
    if (!found.length) return false;
    enter(found[(found.findIndex((list) => list.contains(document.activeElement)) + 1) % found.length]);
    return true;
  };

  const move = (event) => {
    const list = event.target.closest(lists);
    if (!list) return false;
    const rows = rowsOf(list);
    const at = rows.findIndex((row) => row.contains(event.target));
    if (at < 0) return false;
    const step = steps[event.key];
    const next = step ? at + step : event.key === 'Home' ? 0 : rows.length - 1;
    const row = rows[next];
    if (!row || next === at) return !!step;
    const from = controlsOf(rows[at]);
    const same = from.filter((control) => control.className === event.target.className).indexOf(event.target);
    const options = controlsOf(row);
    const alike = options.filter((control) => control.className === event.target.className);
    (alike[same] ?? options[Math.min(from.indexOf(event.target), options.length - 1)] ?? options[0]).focus();
    return true;
  };

  document.addEventListener('click', (event) => {
    const skip = event.target.closest?.('[data-skip-list]');
    if (skip && jump()) event.preventDefault();
  });

  document.addEventListener('keydown', (event) => {
    const { key, target } = event;
    if (event.defaultPrevented || event.isComposing || event.metaKey || event.ctrlKey || event.altKey || event.shiftKey) return;
    if (!(target instanceof Element) || target.closest(ownKeys)) return;
    if (target.matches(typing)) {
      const list = key === 'ArrowDown' && target.type === 'search' && document.getElementById(target.getAttribute('aria-controls') ?? '');
      const first = list && [list, ...list.querySelectorAll(lists)].find((item) => item.matches(lists) && rowsOf(item).length);
      if (!first) return;
      event.preventDefault();
      enter(first);
      return;
    }
    const chord = document.getElementById('ts-chord-hud');
    const done = key.toLowerCase() === 'l' ? (!chord || chord.hidden) && jump()
      : key in steps || key === 'Home' || key === 'End' ? move(event)
      : false;
    if (done) event.preventDefault();
  });

  let waiting = false;

  const measure = () => {
    waiting = false;
    const skip = document.querySelector('[data-skip-list]');
    const empty = !listsHere((list) => visible(list) && list.querySelector(controls)).length;
    if (skip && skip.hidden !== empty) skip.hidden = empty;
    for (const scroller of document.querySelectorAll(scrollers)) {
      if (!watched.has(scroller)) {
        watched.add(scroller);
        sizes.observe(scroller);
      }
      showActive(scroller);
      markEdges(scroller);
    }
  };

  const apply = () => {
    if (phone.matches) document.querySelectorAll('.ts-table-cards > table').forEach(labelTable);
    if (waiting) return;
    waiting = true;
    requestAnimationFrame(measure);
  };

  document.addEventListener('scroll', (event) => {
    if (event.target instanceof Element && event.target.matches(scrollers)) markEdges(event.target);
  }, { capture: true, passive: true });

  phone.addEventListener('change', apply);
  new MutationObserver(apply).observe(document.documentElement, {
    childList: true,
    subtree: true,
    attributes: true,
    attributeFilter: ['aria-current', 'aria-selected', 'data-card', 'data-label', 'data-scroll'],
  });
  apply();
})();
