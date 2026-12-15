(function () {
  window.tsDatabaseHref = function (href, loading) {
    if (loading || !/^\/app\/(databases|explorer|webhooks|metrics|analytics)\/?$/.test(location.pathname)) return href;
    var current = new URLSearchParams(location.search);
    var target = new URL(href, location.origin);
    var project = target.searchParams.get('projectId');
    if (!project || project !== current.get('projectId') || target.pathname === location.pathname) return href;
    var database = current.get('db');
    var tenant = current.get('tenant');
    if (!/^tsdb_[0-9a-f]{32}$/.test(database || '') || !/^[a-zA-Z0-9_-]{1,128}$/.test(tenant || '')) return href;
    target.searchParams.set('db', database);
    target.searchParams.set('tenant', tenant);
    return target.pathname + target.search;
  };

  window.tsMessagingHref = function (href, section, loading) {
    if (loading) return href;
    var current = new URLSearchParams(location.search);
    var target = new URL(href, location.origin);
    var project = target.searchParams.get('projectId');
    var database = current.get('db');
    if (!project || project !== current.get('projectId') || !database) return href;
    if (!/^[a-zA-Z0-9_-]{1,128}$/.test(database)) return href;
    target.searchParams.set('db', database);
    var tenant = current.get('tenant');
    if (tenant && /^[a-zA-Z0-9_-]{1,128}$/.test(tenant)) target.searchParams.set('tenant', tenant);
    return target.pathname + target.search + '#db-' + section;
  };

  var storageKey = 'ts_console_variants';
  var root = document.documentElement;
  var namePattern = /^[a-z]{2,16}$/;
  var valuePattern = /^[a-z]$/;

  function read() {
    try {
      var saved = JSON.parse(localStorage.getItem(storageKey) || '{}');
      return saved && typeof saved === 'object' && !Array.isArray(saved) ? saved : {};
    } catch {
      return {};
    }
  }

  function write(choices) {
    try { localStorage.setItem(storageKey, JSON.stringify(choices)); } catch {}
  }

  function applyAttributes(choices) {
    Object.keys(choices).forEach(function (name) {
      var value = choices[name];
      if (namePattern.test(name) && typeof value === 'string' && valuePattern.test(value)) {
        root.setAttribute('data-v-' + name, value);
      }
    });
  }

  var reviewKey = 'ts_console_variants_review';
  var reviewParam = new URLSearchParams(location.search).get('variants');
  try {
    if (reviewParam === '1') localStorage.setItem(reviewKey, '1');
    if (reviewParam === '0') localStorage.removeItem(reviewKey);
    if (localStorage.getItem(reviewKey) === '1') root.setAttribute('data-variant-review', '');
  } catch {}

  applyAttributes(read());

  function groups() {
    var found = {};
    document.querySelectorAll('input[data-variant]').forEach(function (input) {
      found[input.dataset.variant] = true;
    });
    return Object.keys(found);
  }

  function current() {
    var saved = read();
    var result = {};
    groups().forEach(function (name) {
      var value = saved[name];
      var exists = typeof value === 'string' && document.querySelector('input[data-variant="' + name + '"][value="' + value + '"]');
      result[name] = exists ? value : 'a';
    });
    return result;
  }

  function syncDeveloperLinks() {
    var collapsible = root.getAttribute('data-v-nav') === 'c';
    document.querySelectorAll('details.sidebar-dev').forEach(function (details) {
      if (!collapsible) details.open = true;
    });
  }

  function syncPanel(choices) {
    Object.keys(choices).forEach(function (name) {
      var input = document.querySelector('input[data-variant="' + name + '"][value="' + choices[name] + '"]');
      if (!input) return;
      input.checked = true;
      var description = document.querySelector('[data-variant-desc="' + name + '"]');
      if (description) description.textContent = input.dataset.description || '';
    });
  }

  function applyAll(choices) {
    applyAttributes(choices);
    syncPanel(choices);
    syncDeveloperLinks();
  }

  function summary(choices) {
    return Object.keys(choices).map(function (name) {
      var input = document.querySelector('input[data-variant="' + name + '"][value="' + choices[name] + '"]');
      var legend = input && input.closest('fieldset') ? input.closest('fieldset').querySelector('legend') : null;
      return (legend ? legend.textContent.trim() : name) + ': ' + choices[name].toUpperCase() + (input ? ' (' + input.dataset.label + ')' : '');
    }).join('\n');
  }

  function closePopovers(except) {
    document.querySelectorAll('details.ts-popover[open]').forEach(function (details) {
      if (details !== except) details.open = false;
    });
  }

  function visibleItems(menu) {
    return Array.from(menu.querySelectorAll('a[href], button:not([disabled]), input[data-picker-filter]')).filter(function (item) {
      return !item.hidden && !item.closest('[hidden]') && item.getClientRects().length > 0;
    });
  }

  function filterPicker(input) {
    var menu = input.closest('.ts-picker-menu');
    if (!menu) return;
    var terms = input.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    var any = false;
    menu.querySelectorAll('[data-picker-group]').forEach(function (group) {
      var shown = 0;
      group.querySelectorAll('[data-picker-item]').forEach(function (item) {
        var text = item.dataset.search || '';
        var match = terms.every(function (term) { return text.indexOf(term) !== -1; });
        item.hidden = !match;
        if (match) shown++;
      });
      group.hidden = shown === 0;
      if (shown > 0) any = true;
    });
    var empty = menu.querySelector('[data-picker-empty]');
    if (empty) empty.hidden = any;
  }

  function init() {
    var initial = current();
    applyAll(initial);
    write(Object.assign(read(), initial));

    document.addEventListener('change', function (event) {
      var input = event.target;
      if (!input || !input.matches || !input.matches('input[data-variant]')) return;
      var choices = Object.assign(current(), read());
      choices[input.dataset.variant] = input.value;
      write(choices);
      applyAll(choices);
    });

    document.addEventListener('click', function (event) {
      var target = event.target;
      if (!target || !target.closest) return;
      if (target.closest('[data-variant-reset]')) {
        var reset = {};
        groups().forEach(function (name) { reset[name] = 'a'; });
        write(reset);
        applyAll(reset);
        return;
      }
      var copy = target.closest('[data-variant-copy]');
      if (copy) {
        var text = summary(current());
        var label = copy.querySelector('span');
        var done = function () {
          if (!label) return;
          var previous = label.textContent;
          label.textContent = 'Copied';
          setTimeout(function () { label.textContent = previous; }, 1600);
        };
        if (navigator.clipboard) navigator.clipboard.writeText(text).then(done, function () {});
        return;
      }
      document.querySelectorAll('details.ts-popover[open]').forEach(function (details) {
        if (!details.contains(target)) {
          details.open = false;
          return;
        }
        var item = target.closest('a[href], button[type="submit"]');
        if (item && !item.closest('summary')) details.open = false;
      });
    });

    document.addEventListener('toggle', function (event) {
      var details = event.target;
      if (!details || !details.matches || !details.matches('details.ts-popover') || !details.open) return;
      closePopovers(details);
      var filter = details.querySelector('input[data-picker-filter]');
      if (filter) {
        filter.value = '';
        filterPicker(filter);
      }
      requestAnimationFrame(function () {
        var focus = filter && filter.getClientRects().length > 0 ? filter : details.querySelector('[aria-current="true"], .ts-popover-menu a[href]');
        if (focus && window.matchMedia('(pointer: fine)').matches) focus.focus({ preventScroll: true });
      });
    }, true);

    document.addEventListener('input', function (event) {
      var input = event.target;
      if (input && input.matches && input.matches('input[data-picker-filter]')) filterPicker(input);
    });

    document.addEventListener('keydown', function (event) {
      var details = event.target && event.target.closest ? event.target.closest('details.ts-popover[open]') : null;
      if (!details) return;
      var menu = details.querySelector('.ts-popover-menu');
      if (event.key === 'Escape') {
        event.preventDefault();
        details.open = false;
        var summaryEl = details.querySelector('summary');
        if (summaryEl) summaryEl.focus();
        return;
      }
      if (!menu || !menu.contains(event.target)) {
        if (event.key === 'ArrowDown' && menu) {
          event.preventDefault();
          var first = visibleItems(menu)[0];
          if (first) first.focus();
        }
        return;
      }
      if (event.key === 'Enter' && event.target.matches('input[data-picker-filter]')) {
        event.preventDefault();
        var match = Array.from(menu.querySelectorAll('[data-picker-item]')).find(function (item) { return !item.hidden; });
        if (match) match.click();
        return;
      }
      if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
      var items = visibleItems(menu);
      var index = items.indexOf(event.target);
      if (index === -1) return;
      event.preventDefault();
      var next = event.key === 'ArrowDown' ? Math.min(items.length - 1, index + 1) : Math.max(0, index - 1);
      items[next].focus();
    });
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
  else init();
})();
