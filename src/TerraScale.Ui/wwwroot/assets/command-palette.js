(() => {
  const DOCS_MIN = 3;
  const PER_GROUP = 8;
  let resources = [];
  let docs = [];
  let docsTimer = 0;
  let docsRequest = null;
  let made = 0;

  const paletteOf = node => node.closest('dialog.ts-cmdk-dialog');
  const words = text => text.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(Boolean);

  function distance(a, b, limit) {
    if (Math.abs(a.length - b.length) > limit) return limit + 1;
    let before = [];
    let last = Array.from({ length: b.length + 1 }, (_, i) => i);
    for (let i = 1; i <= a.length; i++) {
      const row = [i];
      for (let j = 1; j <= b.length; j++) {
        const cost = a[i - 1] === b[j - 1] ? 0 : 1;
        row[j] = Math.min(last[j] + 1, row[j - 1] + 1, last[j - 1] + cost);
        if (i > 1 && j > 1 && a[i - 1] === b[j - 2] && a[i - 2] === b[j - 1]) row[j] = Math.min(row[j], before[j - 2] + 1);
      }
      before = last;
      last = row;
    }
    return last[b.length];
  }

  function near(term, word) {
    const limit = term.length < 4 ? 0 : term.length < 8 ? 1 : 2;
    return limit > 0 && (distance(term, word, limit) <= limit
      || (word.length > term.length && distance(term, word.slice(0, term.length), limit) <= limit));
  }

  function rate(term, list, exact) {
    let best = 0;
    for (const word of list) {
      best = Math.max(best, word === term ? 100
        : word === term + 's' || term === word + 's' ? 95
        : word.startsWith(term) ? 80
        : term.length > 1 && word.includes(term) ? 50
        : !exact && near(term, word) ? 30 : 0);
    }
    return best;
  }

  function score(entry, terms, exact) {
    let total = 0;
    for (const term of terms) {
      const value = Math.max(rate(term, entry.label, exact), rate(term, entry.text, exact) * .45);
      if (!value) return 0;
      total += value;
    }
    return total + (entry.page ? 10 : 0) + (entry.label.length === terms.length && terms.every(term => entry.label.includes(term)) ? 50 : 0);
  }

  const describe = (label, text, page) => ({ label: words(label), text: words(text), page });

  function entryOf(item) {
    return item.__tsEntry ??= describe(item.querySelector('.ts-cmdk-item-label').textContent, item.dataset.cmdkSearch, item.id.includes('-item-tab-'));
  }

  function select(input, active) {
    paletteOf(input).querySelector('[aria-selected="true"]')?.setAttribute('aria-selected', 'false');
    if (!active) {
      input.removeAttribute('aria-activedescendant');
      return;
    }
    active.setAttribute('aria-selected', 'true');
    input.setAttribute('aria-activedescendant', active.id);
    active.scrollIntoView({ block: 'nearest' });
  }

  function build(dialog, kind, found) {
    const item = dialog.querySelector(`template[data-cmdk-template="${kind}"]`).content.firstElementChild.cloneNode(true);
    item.id = `${dialog.id}-found-${made++}`;
    item.href = found.href;
    item.querySelector('.ts-cmdk-item-label').textContent = found.label;
    item.querySelector('.ts-cmdk-item-desc').textContent = found.note;
    return item;
  }

  function fill(dialog, kind, found) {
    const group = dialog.querySelector(`[data-cmdk-found="${kind}"]`);
    if (!group) return 0;
    const best = found.sort((a, b) => b.score - a.score).slice(0, PER_GROUP);
    const key = best.map(item => item.href).join('\n');
    if (group.dataset.key !== key) {
      group.dataset.key = key;
      group.querySelectorAll('[data-cmdk-item]').forEach(item => item.remove());
      group.append(...best.map(item => build(dialog, kind, item)));
    }
    return best[0]?.score ?? 0;
  }

  function matches(list, terms, exact) {
    if (!terms.length) return [];
    return list.map(item => ({ ...item, score: score(item.entry, terms, exact) })).filter(item => item.score);
  }

  function place(parent, nodes) {
    let previous = null;
    for (const node of nodes) {
      const expected = previous ? previous.nextElementSibling : parent.firstElementChild;
      if (expected !== node) previous ? previous.after(node) : parent.prepend(node);
      previous = node;
    }
  }

  function filter(input) {
    const dialog = paletteOf(input);
    const list = dialog.querySelector('[data-cmdk-list]');
    const terms = words(input.value);
    const groups = [...list.querySelectorAll(':scope > [data-cmdk-group]')];
    groups.forEach((group, index) => {
      group.__tsOrder ??= index;
      group.querySelectorAll('[data-cmdk-item]').forEach((item, position) => item.__tsOrder ??= position);
    });
    const local = groups.filter(group => !group.dataset.cmdkFound).map(group => ({ group, items: [...group.querySelectorAll('[data-cmdk-item]')] }));
    const pass = exact => local.some(({ items }) => items.some(item => score(entryOf(item), terms, exact)))
      || matches(resources, terms, exact).length > 0;
    const exact = !terms.length || pass(true);
    const ranks = new Map();
    for (const { group, items } of local) {
      const rated = items.map(item => ({ item, score: terms.length ? score(entryOf(item), terms, exact) : 1 }));
      rated.forEach(entry => { entry.item.hidden = !entry.score; });
      rated.sort((a, b) => b.score - a.score || a.item.__tsOrder - b.item.__tsOrder);
      const label = group.querySelector('.ts-cmdk-group-label');
      place(group, [...(label ? [label] : []), ...rated.map(entry => entry.item)]);
      ranks.set(group, terms.length ? rated[0]?.score ?? 0 : 1);
    }
    for (const kind of ['database', 'collection']) {
      const group = dialog.querySelector(`[data-cmdk-found="${kind}"]`);
      if (group) ranks.set(group, fill(dialog, kind, matches(resources.filter(item => item.kind === kind), terms, exact)));
    }
    const docsGroup = dialog.querySelector('[data-cmdk-found="docs"]');
    if (docsGroup) ranks.set(docsGroup, fill(dialog, 'docs', terms.length ? docs.map((item, index) => ({ ...item, score: 1 - index / 100 })) : []));
    place(list, groups.sort((a, b) => ranks.get(b) - ranks.get(a) || a.__tsOrder - b.__tsOrder));
    const first = list.querySelector('[data-cmdk-item]:not([hidden])');
    dialog.querySelector('[data-cmdk-empty]').hidden = !!first || docsTimer !== 0 || docsRequest !== null;
    list.scrollTop = 0;
    select(input, first);
  }

  async function loadResources(dialog) {
    resources = [];
    const project = document.getElementById('ts-main')?.dataset.project;
    if (!dialog.dataset.cmdkSource || !project) return;
    try {
      const response = await fetch(`${dialog.dataset.cmdkSource}?projectId=${encodeURIComponent(project)}`, { headers: { accept: 'application/json' } });
      if (!response.ok || !dialog.open || document.getElementById('ts-main')?.dataset.project !== project) return;
      resources = (await response.json()).map(item => ({ ...item, entry: describe(item.label, `${item.kind} ${item.note}`, false) }));
      if (dialog.open) refresh(dialog);
    } catch {}
  }

  function refresh(dialog) {
    const input = dialog.querySelector('[data-cmdk-input]');
    const chosen = dialog.querySelector('[data-cmdk-item][aria-selected="true"]');
    const moved = dialog.__tsMoved;
    filter(input);
    if (moved && chosen?.isConnected && !chosen.hidden) select(input, chosen);
  }

  function searchDocs(input) {
    const dialog = paletteOf(input);
    clearTimeout(docsTimer);
    docsTimer = 0;
    docsRequest?.abort();
    docsRequest = null;
    const query = input.value.trim();
    if (!dialog.dataset.cmdkDocs || query.length < DOCS_MIN) {
      docs = [];
      return;
    }
    docsTimer = setTimeout(async () => {
      docsTimer = 0;
      const request = docsRequest = new AbortController();
      let found = [];
      try {
        const response = await fetch(`${dialog.dataset.cmdkDocs}?q=${encodeURIComponent(query)}`, { signal: request.signal });
        if (response.ok) found = (await response.json()).map(hit => ({ label: hit.title, note: hit.section, href: hit.href }));
      } catch {}
      if (docsRequest !== request) return;
      docsRequest = null;
      docs = found;
      if (dialog.open) refresh(dialog);
    }, 160);
  }

  function open() {
    const dialog = document.getElementById('ts-cmdk');
    if (!dialog || window.tsModalOpen?.()) return;
    const menu = document.querySelector('.ts-quick-create[open]');
    if (menu) menu.open = false;
    const input = dialog.querySelector('[data-cmdk-input]');
    input.value = '';
    docs = [];
    dialog.__tsMoved = false;
    dialog.showModal();
    input.focus({ preventScroll: true });
    filter(input);
    loadResources(dialog);
  }

  document.addEventListener('click', e => {
    if (e.target.closest('[data-cmdk-open]')) open();
    const dialog = paletteOf(e.target);
    if (dialog && (e.target === dialog || e.target.closest('[data-cmdk-item], [data-cmdk-close]'))) dialog.close();
  });

  document.addEventListener('input', e => {
    if (!e.target.matches('[data-cmdk-input]')) return;
    paletteOf(e.target).__tsMoved = false;
    searchDocs(e.target);
    filter(e.target);
  });

  window.addEventListener('keydown', e => {
    if (e.isComposing || e.defaultPrevented || !document.getElementById('ts-cmdk')) return;
    const dialog = document.querySelector('dialog.ts-cmdk-dialog[open]');
    if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k' && !e.altKey) {
      e.preventDefault();
      if (!e.repeat) dialog ? dialog.close() : open();
    } else if (dialog && e.key === 'Escape') {
      e.preventDefault();
      dialog.close();
    } else if (dialog && e.target.matches('[data-cmdk-input]') && ['ArrowDown', 'ArrowUp', 'Enter'].includes(e.key)) {
      e.preventDefault();
      const items = [...dialog.querySelectorAll('[data-cmdk-item]:not([hidden])')];
      if (!items.length) return;
      const index = items.findIndex(item => item.getAttribute('aria-selected') === 'true');
      if (e.key === 'Enter') {
        if (!e.repeat) items[Math.max(index, 0)].click();
      } else {
        const step = e.key === 'ArrowDown' ? 1 : -1;
        dialog.__tsMoved = true;
        select(e.target, items[(index + step + items.length) % items.length]);
      }
    }
  });
})();
