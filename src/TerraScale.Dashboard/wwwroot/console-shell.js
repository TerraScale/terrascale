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

  var popoverSelector = 'details.ts-popover, details.ts-quick-create';
  var openPopoverSelector = 'details.ts-popover[open], details.ts-quick-create[open]';
  var menuSelector = '.ts-popover-menu, .ts-quick-create-menu';
  function closePopovers(except) {
    document.querySelectorAll(openPopoverSelector).forEach(function (details) {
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
    var mobileNav = window.matchMedia('(max-width: 1023px)');
    function syncSidebarInert() {
      var sidebar = document.getElementById('ts-sidebar');
      if (!sidebar) return;
      sidebar.inert = sidebar.hasAttribute('data-modal-inert') || (mobileNav.matches && !sidebar.classList.contains('is-open'));
    }
    syncSidebarInert();
    mobileNav.addEventListener('change', syncSidebarInert);

    document.addEventListener('click', function (event) {
      var target = event.target;
      if (!target || !target.closest) return;
      document.querySelectorAll(openPopoverSelector).forEach(function (details) {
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
      if (!details || !details.matches || !details.matches(popoverSelector) || !details.open) return;
      closePopovers(details);
      var filter = details.querySelector('input[data-picker-filter]');
      if (filter) {
        filter.value = '';
        filterPicker(filter);
      }
      requestAnimationFrame(function () {
        var focus = filter && filter.getClientRects().length > 0 ? filter : details.querySelector('[aria-current="true"], .ts-popover-menu a[href], .ts-quick-create-menu a[href]');
        if (focus && window.matchMedia('(pointer: fine)').matches) focus.focus({ preventScroll: true });
      });
    }, true);

    document.addEventListener('input', function (event) {
      var input = event.target;
      if (input && input.matches && input.matches('input[data-picker-filter]')) filterPicker(input);
    });

    document.addEventListener('keydown', function (event) {
      var details = event.target && event.target.closest ? event.target.closest(openPopoverSelector) : null;
      if (!details) return;
      var menu = details.querySelector(menuSelector);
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
