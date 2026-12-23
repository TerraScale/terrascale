(function () {
  if (window.tsFocusSettle) return;

  const tabbableSelector = 'a[href], button:enabled, input:enabled:not([type="hidden"]), select:enabled, textarea:enabled, summary, [tabindex]:not([tabindex="-1"])';
  const rowSelector = 'tr, li, [role="row"]';
  const datastarAttr = /^data-(on|show|class|attr|signals|text|bind|indicator|init|effect|ref|computed|preserve|filter|style|ignore|json|persist|scroll|view|replace|query|on-|dialog|slideover|modal|loading|kbd)/;
  const idToken = /[-_][0-9A-HJKMNP-TV-Z]{26}(?:[-_]|$)|[-_][0-9a-f]{8}-[0-9a-f]{4}-|[-_]\d+$/;
  const windowMs = 6000;
  let ctx = null;
  let timer = 0;
  let linger = null;
  let pendingNav = null;

  function shown(el) {
    if (!el?.isConnected || !el.getClientRects().length || el.closest('[hidden], [inert], dialog, [data-dialog-inline], .ts-modal-backdrop')) return false;
    const closed = el.closest('details:not([open])');
    return !closed || !!closed.querySelector(':scope > summary')?.contains(el);
  }

  function inView(el) {
    const box = el.getBoundingClientRect();
    return box.bottom > 0 && box.top < innerHeight && box.right > 0 && box.left < innerWidth;
  }

  function tabbables(root) {
    return [...root.querySelectorAll(tabbableSelector)].filter(el => el.tabIndex >= 0 && shown(el));
  }

  function main() {
    return document.getElementById('ts-main') || document.querySelector('main') || document.body;
  }

  function lost() {
    const active = document.activeElement;
    if (!active || active === document.body || active === document.documentElement || active === main() || !active.isConnected) return true;
    if (!active.getClientRects().length || active.closest('dialog:not([open])')) return true;
    return active !== ctx?.placed && active.matches('div, section, article, form, [role="tabpanel"], [role="region"]') && !active.matches('[role="button"], [role="link"], [role="option"], [role="menuitem"], [role="tab"], [contenteditable="true"]');
  }

  function rowOf(el) {
    for (let node = el?.parentElement; node && node !== document.body && !node.matches('main'); node = node.parentElement) {
      if (node.matches(rowSelector)) return node;
      const token = node.id ? idToken.exec(node.id)?.[0].replace(/^[-_]|[-_]$/g, '') : '';
      if (!token) continue;
      let row = node;
      for (let up = node.parentElement; up && up !== document.body && !up.matches('main'); up = up.parentElement) if (up.id && up.id.includes(token)) row = up;
      return row;
    }
    return null;
  }

  function inItem(el, root) {
    for (let node = el; node && node !== root; node = node.parentElement) if (node.matches(rowSelector) || node.id && idToken.test(node.id)) return true;
    return false;
  }

  function keyOf(row) {
    if (!row) return '';
    if (row.id) return '#' + row.id;
    const data = [...row.attributes].filter(a => a.name.startsWith('data-') && !datastarAttr.test(a.name) && a.value).map(a => a.name + '=' + a.value);
    if (data.length) return data.join('&');
    const cell = row.querySelector('th, td, a, strong, h3') || row;
    return 'text=' + (cell.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 80);
  }

  function rowsNear(row) {
    const next = [];
    const prev = [];
    for (let node = row.nextElementSibling; node && next.length < 4; node = node.nextElementSibling) if (node.getClientRects().length) next.push(keyOf(node));
    for (let node = row.previousElementSibling; node && prev.length < 4; node = node.previousElementSibling) if (node.getClientRects().length) prev.push(keyOf(node));
    return next.concat(prev);
  }

  function findRow(key) {
    if (!key) return null;
    if (key.startsWith('#')) {
      const el = document.getElementById(key.slice(1));
      return shown(el) ? el : null;
    }
    return [...main().querySelectorAll(rowSelector + ', [id]')].find(el => shown(el) && keyOf(el) === key) || null;
  }

  function headingOf(el) {
    const before = h => h.compareDocumentPosition(el) & Node.DOCUMENT_POSITION_FOLLOWING;
    for (let node = el?.parentElement; node && node !== document.body; node = node.parentElement) {
      const heads = [...node.querySelectorAll('h1, h2, h3')].filter(h => before(h) && !h.closest('dialog, [data-dialog-inline]') && !inItem(h, node) && h.textContent.trim());
      if (heads.length) {
        const head = heads[heads.length - 1];
        return { id: head.id, text: head.textContent.trim().replace(/\s+/g, ' ') };
      }
    }
    return null;
  }

  function findHeading(sig) {
    if (!sig) return null;
    const byId = sig.id ? document.getElementById(sig.id) : null;
    if (shown(byId)) return byId;
    return [...main().querySelectorAll('h1, h2, h3')].find(h => shown(h) && !inItem(h, main()) && h.textContent.trim().replace(/\s+/g, ' ') === sig.text) || null;
  }

  function pageHeading() {
    return [...main().querySelectorAll('h1')].find(shown) || null;
  }

  function ancestors(el) {
    const ids = [];
    for (let node = el.parentElement?.closest('[id]'); node && ids.length < 5 && !node.matches('main, body'); node = node.parentElement?.closest('[id]')) ids.push(node.id);
    return ids;
  }

  function reachable(el) {
    if (!el?.isConnected) return null;
    if (shown(el)) return el;
    const summary = el.closest('details:not([open])')?.querySelector(':scope > summary');
    return summary && shown(summary) ? summary : null;
  }

  function signature(el) {
    if (!el) return null;
    const row = rowOf(el);
    return {
      el,
      id: el.id || '',
      tag: el.tagName,
      name: el.getAttribute('name') || '',
      value: el.getAttribute('value') || '',
      href: el.getAttribute('href') || '',
      action: el.form?.getAttribute('action') || '',
      opens: el.getAttribute('data-dialog-open') || el.getAttribute('data-slideover-open') || el.getAttribute('aria-controls') || '',
      label: (el.getAttribute('aria-label') || el.textContent || '').trim().replace(/\s+/g, ' '),
      row: keyOf(row),
      index: row ? tabbables(row).indexOf(el) : -1,
      sections: ancestors(el),
    };
  }

  function findOpener(sig) {
    if (!sig) return null;
    if (reachable(sig.el)) return reachable(sig.el);
    const byId = sig.id ? reachable(document.getElementById(sig.id)) : null;
    if (byId) return byId;
    const same = [...main().querySelectorAll(sig.tag)].filter(el => reachable(el) && keyOf(rowOf(el)) === sig.row
      && (el.getAttribute('name') || '') === sig.name && (el.getAttribute('value') || '') === sig.value
      && (el.getAttribute('href') || '') === sig.href && (el.form?.getAttribute('action') || '') === sig.action
      && (el.getAttribute('data-dialog-open') || el.getAttribute('data-slideover-open') || el.getAttribute('aria-controls') || '') === sig.opens);
    const labelled = same.find(el => (el.getAttribute('aria-label') || el.textContent || '').trim().replace(/\s+/g, ' ') === sig.label);
    if (labelled) return reachable(labelled);
    if (same.length === 1 && (sig.action || sig.opens || sig.name)) return reachable(same[0]);
    if (sig.row) {
      const row = findRow(sig.row);
      if (row) return tabbables(row)[Math.max(0, sig.index)] || null;
    }
    return null;
  }

  function itemIds() {
    const ids = new Set();
    for (const el of main().querySelectorAll('[id]')) if (el.matches(rowSelector) || idToken.test(el.id)) ids.add(el.id);
    return ids;
  }

  function created() {
    if (!ctx?.ids) return null;
    const fresh = [...main().querySelectorAll('[id]')].filter(el => !ctx.ids.has(el.id) && (el.matches(rowSelector) || idToken.test(el.id)) && shown(el));
    const outer = fresh.filter(el => !fresh.some(other => other !== el && other.contains(el)));
    return outer.length === 1 ? outer[0] : null;
  }

  function focusable(el, inner) {
    if (!el) return null;
    if (el.matches(tabbableSelector) && el.tabIndex >= 0) return el;
    const first = inner ? tabbables(el)[0] : null;
    if (first) return first;
    if (!el.hasAttribute('tabindex')) el.tabIndex = -1;
    return el;
  }

  function target() {
    const marked = [...document.querySelectorAll('[data-focus-result]')].find(shown);
    if (marked) {
      marked.removeAttribute('data-focus-result');
      return { el: focusable(marked, true), rank: 0 };
    }
    const fresh = created();
    if (fresh && inView(fresh)) return { el: focusable(fresh, true), rank: 1 };
    if (location.pathname !== ctx.path.split('?')[0]) return { el: focusable(pageHeading(), false), rank: 1 };
    const opener = findOpener(ctx.opener);
    if (opener && (!ctx.opener.row || findRow(ctx.opener.row))) return { el: opener, rank: 2 };
    if (ctx.opener?.row && !findRow(ctx.opener.row)) {
      for (const key of ctx.near) {
        const row = findRow(key);
        if (row) return { el: focusable(row, true), rank: 2 };
      }
      const head = findHeading(ctx.heading);
      if (head) return { el: focusable(head, false), rank: 2 };
    }
    if (opener) return { el: opener, rank: 2 };
    if (location.pathname + location.search !== ctx.path) return { el: focusable(pageHeading(), false), rank: 2 };
    for (const id of ctx.opener?.sections || []) {
      const section = document.getElementById(id);
      const first = section && !section.closest('dialog, [data-dialog-inline]') ? tabbables(section)[0] : null;
      if (first) return { el: first, rank: 3 };
    }
    return { el: focusable(pageHeading(), false), rank: 4 };
  }

  const verbs = new Set(['add', 'apply', 'archive', 'cancel', 'change', 'connect', 'create', 'delete', 'deploy', 'disable', 'disconnect', 'drop', 'edit', 'enable', 'export', 'generate', 'import', 'invite', 'leave', 'publish', 'regenerate', 'register', 'remove', 'rename', 'replace', 'reset', 'restore', 'revoke', 'rotate', 'run', 'save', 'seed', 'send', 'start', 'stop', 'transfer', 'turn', 'update', 'upload']);
  const irregular = { send: 'sent', leave: 'left', reset: 'reset', run: 'run', stop: 'stopped', drop: 'dropped' };

  function sentence(button) {
    if (!button) return null;
    const copy = button.cloneNode(true);
    for (const extra of copy.querySelectorAll('kbd, [data-kbd-mod], [aria-hidden="true"], .sr-only')) extra.remove();
    const words = (copy.textContent || '').trim().replace(/[.…]+$/, '').split(/\s+/).filter(Boolean);
    const verb = (words.shift() || '').toLowerCase();
    if (!verbs.has(verb)) return null;
    let past = irregular[verb] || (verb.endsWith('e') ? verb + 'd' : /[^aeiou]y$/.test(verb) ? verb.slice(0, -1) + 'ied' : verb + 'ed');
    if (verb === 'turn' && /^(on|off)$/i.test(words[0] || '')) past += ' ' + words.shift().toLowerCase();
    const rest = words.join(' ');
    const text = rest ? `${rest} ${past}.` : `${past}.`;
    return text.charAt(0).toUpperCase() + text.slice(1);
  }

  function announce(message) {
    let region = document.getElementById('ts-live-announcer');
    if (!region) {
      region = document.createElement('div');
      region.id = 'ts-live-announcer';
      region.className = 'sr-only';
      region.setAttribute('aria-live', 'polite');
      region.setAttribute('aria-atomic', 'true');
      document.body.appendChild(region);
    }
    region.textContent = '';
    setTimeout(() => { region.textContent = message; }, 150);
  }

  function settle() {
    if (!ctx || ctx.open) return stop();
    if (performance.now() > ctx.until) return stop(true);
    if (window.tsDialogs?.top()) return;
    const active = document.activeElement;
    const wasOurs = active === ctx.placed || active === ctx.opener?.el;
    if (!lost() && !wasOurs) return stop();
    const next = target();
    if (!next.el || next.el === active) return;
    if (!lost() && next.rank >= ctx.rank) return;
    next.el.focus({ preventScroll: !next.el.matches('h1, h2, h3') && inView(next.el) });
    if (document.activeElement !== next.el) return;
    if (!inView(next.el)) next.el.scrollIntoView({ block: 'nearest' });
    ctx.placed = next.el;
    ctx.rank = next.rank;
    if (ctx.done) {
      const toast = document.querySelector('#ts-toast .toast, #ts-toast [role="status"], #ts-toast [role="alert"]');
      if (!toast) announce(ctx.done);
      ctx.done = null;
    }
  }

  function stop(keep) {
    clearInterval(timer);
    timer = 0;
    linger = keep && ctx && !ctx.open ? ctx : null;
    if (ctx && !ctx.open) ctx = null;
  }

  function arm() {
    ctx.open = false;
    ctx.submitAt = 0;
    ctx.until = performance.now() + windowMs;
    ctx.closedAt = Date.now();
    ctx.rank = 9;
    ctx.placed = null;
    if (!timer) timer = setInterval(settle, 100);
    requestAnimationFrame(settle);
  }

  document.addEventListener('ts-dialog-open', e => {
    linger = null;
    if (ctx && (ctx.open || timer)) {
      ctx.open = true;
      return;
    }
    const opener = e.detail?.opener;
    const sig = signature(opener && !opener.closest('dialog, [data-dialog-inline]') ? opener : null);
    const row = sig?.el ? rowOf(sig.el) : null;
    ctx = {
      open: true,
      path: location.pathname + location.search,
      opener: sig,
      near: row ? rowsNear(row) : [],
      heading: headingOf(row || sig?.el),
      ids: itemIds(),
    };
  });

  document.addEventListener('ts-dialog-close', e => {
    if (pendingNav && pendingNav.dialog === e.detail?.dialog) {
      const to = pendingNav.to;
      pendingNav = null;
      if (!e.detail?.top) {
        ctx = null;
        history.replaceState(history.state, '', to);
        window.dispatchEvent(new PopStateEvent('popstate', { state: history.state }));
        return;
      }
    }
    if (!ctx || e.detail?.top) return;
    arm();
  });

  document.addEventListener('datastar-fetch', e => {
    if (e.detail?.type !== 'finished' || !ctx) return;
    if (ctx.open) requestAnimationFrame(() => window.tsDialogs?.top());
    else if (timer) ctx.until = Math.max(ctx.until, performance.now() + 2500);
  });

  document.addEventListener('submit', e => {
    const form = e.target;
    const owner = form.closest?.('dialog, [data-dialog-inline]') || document.querySelector('#ts-confirm[open]');
    if (owner) submitted.add(owner);
    if (!ctx?.open) return;
    const confirm = document.querySelector('#ts-confirm[open]');
    const dialog = form.closest?.('dialog, [data-dialog-inline]');
    const button = confirm && !dialog
      ? confirm.querySelector('[data-confirm-submit], [data-dialog-submit], button[type="submit"]')
      : dialog ? e.submitter || dialog.querySelector('[data-dialog-submit], button[type="submit"]') : null;
    if (!button) return;
    ctx.done = sentence(button);
    ctx.submitAt = performance.now();
  }, true);

  for (const type of ['keydown', 'pointerdown']) {
    document.addEventListener(type, e => {
      if (!e.isTrusted) return;
      if (type === 'keydown' && ['Shift', 'Control', 'Alt', 'Meta'].includes(e.key)) return;
      linger = null;
      if (!ctx) return;
      if (ctx.open) {
        if (ctx.submitAt && performance.now() - ctx.submitAt > 300) ctx.done = null;
        return;
      }
      stop();
    }, true);
  }

  const submitted = new WeakSet();

  function guarded() {
    const top = window.tsDialogs?.top();
    if (!top || !window.tsDialogs.isDirty(top)) return null;
    return top.getAttribute('data-dialog-guard') === 'always' || !submitted.has(top) ? top : null;
  }

  document.addEventListener('input', e => {
    const dialog = e.target.closest?.('dialog, [data-dialog-inline]');
    if (dialog) submitted.delete(dialog);
  }, true);

  document.addEventListener('click', e => {
    if (pendingNav && e.target.closest?.('[data-dialog-keep]')) pendingNav = null;
  }, true);

  document.addEventListener('keydown', e => {
    if (pendingNav && e.key === 'Escape' && pendingNav.dialog.hasAttribute('data-discarding')) pendingNav = null;
  }, true);

  let here = location.href;
  const push = history.pushState;
  for (const name of ['pushState', 'replaceState']) {
    const original = history[name];
    history[name] = function () {
      const result = original.apply(this, arguments);
      here = location.href;
      return result;
    };
  }

  window.addEventListener('popstate', e => {
    if (!e.isTrusted) {
      here = location.href;
      return;
    }
    const dialog = guarded();
    if (!dialog) {
      pendingNav = null;
      here = location.href;
      return;
    }
    e.stopImmediatePropagation();
    const to = location.pathname + location.search + location.hash;
    push.call(history, history.state, '', here);
    pendingNav = { dialog, to };
    window.tsDialogs.requestClose(dialog);
  }, true);

  window.addEventListener('beforeunload', e => {
    if (!guarded()) return;
    e.preventDefault();
    e.returnValue = '';
  });

  const storeKey = 'ts-focus-settle';

  window.addEventListener('pagehide', () => {
    const c = ctx && (ctx.open || timer) ? ctx : linger && Date.now() - linger.closedAt < 20000 ? linger : null;
    if (!c) return;
    const { el, ...opener } = c.opener || {};
    try {
      sessionStorage.setItem(storeKey, JSON.stringify({ at: Date.now(), done: c.done || null, path: c.path, opener: c.opener ? opener : null, near: c.near, heading: c.heading, ids: [...c.ids] }));
    } catch {
    }
  });

  function restore() {
    let saved = null;
    try {
      saved = JSON.parse(sessionStorage.getItem(storeKey) || 'null');
      sessionStorage.removeItem(storeKey);
    } catch {
    }
    if (!saved || Date.now() - saved.at > 20000 || !location.pathname.startsWith('/app')) return;
    ctx = { open: false, path: saved.path, opener: saved.opener ? { ...saved.opener, el: null } : null, near: saved.near || [], heading: saved.heading, ids: new Set(saved.ids || []), done: saved.done || null };
    arm();
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', restore, { once: true });
  else restore();

  function cancel() {
    if (ctx) ctx.open = false;
    stop();
    ctx = null;
  }

  window.tsFocusSettle = { settle, cancel };
})();
