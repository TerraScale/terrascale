(() => {
  const phone = window.matchMedia('(max-width: 640px)');
  const scrollers = '.ts-subtabs, .ts-table-scroll';
  const activeTab = '[aria-current="page"], [aria-selected="true"], .is-active';
  const content = 'a, button, input, select, img, svg, meter, progress';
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

  let waiting = false;

  const measure = () => {
    waiting = false;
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
