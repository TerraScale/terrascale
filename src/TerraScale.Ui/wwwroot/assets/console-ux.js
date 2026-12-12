(function () {
  function initCommandPalette() {
    var dialog = document.getElementById('ts-search-dialog');
    if (!dialog) return;
    var input = document.getElementById('ts-search-input');
    var list = document.getElementById('ts-search-results');
    var empty = document.getElementById('ts-search-empty');
    if (!input || !list) return;
    var items = Array.from(list.querySelectorAll('[data-search-item]'));

    function selectItem(active) {
      items.forEach(function (item) {
        item.classList.toggle('active', item === active);
        item.setAttribute('aria-selected', String(item === active));
      });
      if (active) {
        input.setAttribute('aria-activedescendant', active.id);
        active.scrollIntoView({ block: 'nearest' });
      } else {
        input.removeAttribute('aria-activedescendant');
      }
    }

    function filter() {
      var needle = input.value.trim().toLowerCase();
      var actions = new Set(Array.from(document.querySelectorAll('.ts-quick-create .ts-menu-item'), function (link) { return link.href; }));
      items.forEach(function (item) {
        var haystack = item.dataset.searchText || item.textContent;
        item.hidden = (item.hasAttribute('data-create-action') && !actions.has(item.href)) || !haystack.toLowerCase().includes(needle);
      });
      var first = items.find(function (item) { return !item.hidden; });
      if (empty) empty.hidden = !!first;
      selectItem(first);
    }

    function modalOpen() {
      return document.querySelector('dialog[open], .confirm-dialog[open]') ||
        Array.from(document.querySelectorAll('[aria-modal="true"]')).some(function (modal) {
          return modal.getClientRects().length > 0;
        });
    }

    function openPalette() {
      if (modalOpen()) return;
      if (typeof dialog.showModal === 'function') {
        dialog.showModal();
      } else {
        dialog.setAttribute('open', '');
      }
      input.value = '';
      filter();
      input.focus();
    }

    function closePalette() {
      if (typeof dialog.close === 'function' && dialog.open) {
        dialog.close();
      } else {
        dialog.removeAttribute('open');
      }
    }

    document.addEventListener('click', function (e) {
      if (e.target.closest('#ts-search-toggle')) openPalette();
    });

    dialog.addEventListener('click', function (e) {
      if (e.target === dialog || e.target.closest('[data-search-item]')) closePalette();
    });

    input.addEventListener('input', filter);
    input.addEventListener('keydown', function (e) {
      if (!['ArrowDown', 'ArrowUp', 'Enter'].includes(e.key)) return;
      var visible = items.filter(function (item) { return !item.hidden; });
      if (!visible.length) return;
      e.preventDefault();
      var index = visible.findIndex(function (item) { return item.classList.contains('active'); });
      if (e.key === 'Enter') {
        visible[Math.max(0, index)].click();
        return;
      }
      var step = e.key === 'ArrowDown' ? 1 : -1;
      selectItem(visible[(index + step + visible.length) % visible.length]);
    });

    window.addEventListener('keydown', function (e) {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        openPalette();
      } else if (e.key === 'Escape' && !e.defaultPrevented && !modalOpen()) {
        var menu = document.querySelector('details.ts-quick-create[open]');
        if (menu) {
          if (menu.contains(document.activeElement)) menu.querySelector('summary').focus();
          menu.open = false;
          return;
        }
        var toggle = document.querySelector('.sidebar-toggle[aria-expanded="true"]');
        if (toggle && toggle.getClientRects().length) {
          toggle.click();
          toggle.focus();
        }
      }
    });
  }

  var focusHashes = ['#projects-create', '#projects-seed', '#databases-create', '#files-create', '#keys-api-form', '#webhooks-create'];
  var pendingHash = '';

  function requestSection() {
    pendingHash = location.hash;
    requestAnimationFrame(syncSection);
  }

  function syncSection() {
    var hash = location.hash;
    var section = hash ? document.getElementById(hash.slice(1)) : null;
    var tabs = Array.from(document.querySelectorAll('#ts-tab nav.ts-tabs a.ts-tab[href^="#"]'));
    var active = tabs.find(function (tab) {
      var target = document.getElementById(tab.hash.slice(1));
      return target && section && target.contains(section);
    });
    tabs.forEach(function (tab) {
      var current = tab === (active || tabs[0]);
      tab.classList.toggle('active', current);
      if (current && tab.getAttribute('aria-current') !== 'location') tab.setAttribute('aria-current', 'location');
      else if (!current) tab.removeAttribute('aria-current');
    });
    if (!section || pendingHash !== hash || section.closest('[inert], [aria-busy="true"]')) return;
    if (!focusHashes.includes(hash)) {
      if (active) section.scrollIntoView({ block: 'start' });
      pendingHash = '';
      return;
    }
    var fields = section.querySelectorAll('#projects-seed-heading, input:enabled:not([type="hidden"])');
    for (var field of fields) {
      if (field.closest('[hidden], [inert]')) continue;
      for (var details = field.closest('details:not([open])'); details; details = field.closest('details:not([open])')) {
        details.open = true;
      }
      if (!field.getClientRects().length || getComputedStyle(field).visibility !== 'visible') continue;
      pendingHash = '';
      section.scrollIntoView({ block: 'start' });
      field.focus({ preventScroll: true });
      return;
    }
  }

  function initMenusAndTabs() {
    window.addEventListener('hashchange', requestSection);
    window.addEventListener('popstate', requestSection);
    requestSection();
    document.addEventListener('click', function (e) {
      var target = e.target;
      var link = target.closest('a[href]');
      if (link && link.hash && link.href === location.href && e.button === 0 && !e.metaKey && !e.ctrlKey && !e.altKey && !e.shiftKey) {
        requestSection();
      }
      document.querySelectorAll('details.ts-quick-create[open]').forEach(function (d) {
        if (!d.contains(target) || (target && target.closest && target.closest('a.ts-menu-item'))) {
          d.removeAttribute('open');
        }
      });
    });
  }

  async function copyText(value, button) {
    try {
      await navigator.clipboard.writeText(value);
      return true;
    } catch {
      var field = document.createElement('textarea');
      field.value = value;
      field.readOnly = true;
      field.style.cssText = 'position:fixed;inset:0;opacity:0;pointer-events:none';
      var previous = document.activeElement;
      try {
        (button.closest('dialog, [role="dialog"]') || document.body).appendChild(field);
        field.select();
        return document.execCommand('copy');
      } catch {
        return false;
      } finally {
        field.remove();
        if (previous) previous.focus({ preventScroll: true });
      }
    }
  }

  function initCopyButtons() {
    var feedback = new WeakMap();
    document.addEventListener('click', async function (e) {
      var button = e.target.closest('[data-copy-value], button[data-copy]');
      if (!button) return;
      var value = button.dataset.copyValue ?? button.dataset.copy;
      var success = await copyText(value, button);
      var label = button.querySelector('[data-copy-label]') || button;
      var original = feedback.get(button) || { text: label.textContent, aria: button.getAttribute('aria-label') };
      clearTimeout(original.timer);
      label.textContent = success ? 'Copied' : 'Copy failed';
      button.setAttribute('aria-label', label.textContent);
      button.setAttribute('data-copied', String(success));
      original.timer = setTimeout(function () {
        label.textContent = original.text;
        if (original.aria === null) button.removeAttribute('aria-label');
        else button.setAttribute('aria-label', original.aria);
        button.removeAttribute('data-copied');
        feedback.delete(button);
      }, success ? 1600 : 2400);
      feedback.set(button, original);
    });
  }

  function formatBytes(n) {
    if (!Number.isFinite(n) || n < 0) return '0 B';
    var units = ['B', 'KB', 'MB', 'GB'];
    var i = 0;
    while (n >= 1024 && i < units.length - 1) {
      n /= 1024;
      i++;
    }
    return (i === 0 ? n : n.toFixed(1)) + ' ' + units[i];
  }

  function initDropzones() {
    document.addEventListener('dragover', function (e) {
      var zone = e.target && e.target.closest ? e.target.closest('.ts-files-drop') : null;
      if (!zone) return;
      e.preventDefault();
      zone.setAttribute('data-dragging', 'true');
    });

    document.addEventListener('dragleave', function (e) {
      var zone = e.target && e.target.closest ? e.target.closest('.ts-files-drop') : null;
      if (!zone) return;
      if (!zone.contains(e.relatedTarget)) {
        zone.removeAttribute('data-dragging');
      }
    });

    document.addEventListener('drop', function (e) {
      var zone = e.target && e.target.closest ? e.target.closest('.ts-files-drop') : null;
      if (!zone) return;
      e.preventDefault();
      zone.removeAttribute('data-dragging');
      var input = zone.querySelector('input[type="file"]');
      var meta = zone.querySelector('[data-drop-meta]');
      var files = e.dataTransfer && e.dataTransfer.files;
      if (!input || !files || !files.length) return;
      var first = files[0];
      var multiple = files.length > 1;
      try {
        if (multiple) {
          var selection = new DataTransfer();
          selection.items.add(first);
          input.files = selection.files;
        } else {
          input.files = files;
        }
      } catch {
        input.value = '';
      }
      input.dispatchEvent(new Event('change', { bubbles: true }));
      if (meta && (multiple || !input.files.length)) {
        meta.setAttribute('role', 'alert');
        meta.setAttribute('aria-live', 'polite');
        var warning = multiple ? 'Multiple files dropped — only 1 file can be uploaded at a time. ' : '';
        meta.textContent = warning + (input.files.length ? 'Selected: ' + first.name + '.' : 'Please select a file manually.');
      }
    });

    document.addEventListener('change', function (e) {
      var input = e.target;
      if (!input || input.type !== 'file') return;
      var zone = input.closest('.ts-files-drop');
      if (!zone) return;
      var meta = zone.querySelector('[data-drop-meta]');
      if (meta && input.files && input.files.length > 0) {
        meta.removeAttribute('role');
        meta.removeAttribute('aria-live');
        var f = input.files[0];
        meta.textContent = f.name + ' (' + formatBytes(f.size) + ')';
      }
    });
  }

  function pingRegions() {
    var chips = Array.prototype.slice.call(document.querySelectorAll('[data-region-ping]:not([data-ping-started])'));
    if (!chips.length) return;
    var groups = Object.create(null);
    chips.forEach(function (chip) {
      var url = chip.getAttribute('data-region-ping');
      if (!url) return;
      chip.setAttribute('data-ping-started', '1');
      chip.removeAttribute('data-fastest');
      if (!groups[url]) groups[url] = [];
      groups[url].push(chip);
    });

    var urls = Object.keys(groups);
    if (!urls.length) return;
    var results = [];
    var tasks = urls.map(async function (url) {
      var sep = url.indexOf('?') >= 0 ? '&' : '?';
      var target = url + sep + 'p=' + Date.now();
      var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
      var timer = controller ? setTimeout(function () { controller.abort(); }, 3000) : null;
      var t0 = performance.now();
      var res;
      try {
        res = await fetch(target, { mode: 'cors', cache: 'no-store', credentials: 'omit', signal: controller ? controller.signal : undefined });
      } catch {
        res = null;
      } finally {
        if (timer) clearTimeout(timer);
      }
      var state = 'unknown';
      var message = 'Unavailable';
      if (res && res.ok) {
        var ms = Math.max(1, Math.round(performance.now() - t0));
        state = ms < 100 ? 'good' : ms < 250 ? 'fair' : 'slow';
        message = ms + ' ms';
        results.push({ url: url, ms: ms });
      }
      groups[url].forEach(function (chip) {
        chip.setAttribute('data-ping-state', state);
        var text = chip.querySelector('[data-ping-text]');
        if (text) text.textContent = message;
      });
    });

    Promise.all(tasks).then(function () {
      if (results.length < 2) return;
      results.sort(function (a, b) { return a.ms - b.ms; });
      var fastest = results[0];
      groups[fastest.url].forEach(function (chip) {
        chip.setAttribute('data-fastest', 'true');
        var text = chip.querySelector('[data-ping-text]');
        if (text) text.textContent = fastest.ms + ' ms · fastest';
      });
    });
  }

  class ChartGroup extends HTMLElement {
    constructor() {
      super();
      this.points = new WeakMap();
      this.observer = new MutationObserver(() => {
        const times = this.querySelector('.chart-time')?.dataset.readings.split('|');
        const previous = times?.indexOf(this.time) ?? -1;
        this.show(previous < 0 ? null : previous, true);
      });
      this.addEventListener('input', event => {
        if (event.target.matches('.chart-picker')) this.show(event.target.valueAsNumber);
      });
      this.addEventListener('focusin', event => {
        if (event.target.matches('.chart-picker')) this.show(event.target.valueAsNumber);
      });
      this.addEventListener('pointermove', event => {
        if (event.pointerType !== 'mouse' || event.buttons || !event.target.matches('.chart-picker')) return;
        const rect = event.target.getBoundingClientRect();
        if (!rect.width) return;
        const offset = (event.clientX - rect.left) / rect.width;
        this.show(Math.floor(offset * (Number(event.target.max) + 1)));
      });
      this.addEventListener('pointerout', event => {
        if (event.target.matches('.chart-picker') && !this.matches(':focus-within')) this.show(null);
      });
      this.addEventListener('focusout', event => {
        if (!this.contains(event.relatedTarget)) this.show(null);
      });
    }

    connectedCallback() {
      this.observer.observe(this, { subtree: true, attributes: true, attributeFilter: ['data-readings', 'max'] });
    }

    disconnectedCallback() {
      this.observer.disconnect();
    }

    show(index, refresh) {
      if (this.index === index && !refresh) return;
      this.index = index;
      this.toggleAttribute('data-inspecting', index !== null);
      for (const input of this.querySelectorAll('.chart-picker')) {
        const max = Number(input.max);
        const point = index === null ? max : Math.max(0, Math.min(index, max));
        const chart = input.closest('figure');
        chart.style.setProperty('--chart-position', (point + 0.5) * 100 / (max + 1) + '%');
        input.valueAsNumber = point;
        const description = [];
        for (const label of chart.querySelectorAll('[data-readings]')) {
          let values = this.points.get(label);
          if (!values || refresh) {
            values = label.dataset.readings.split('|');
            this.points.set(label, values);
          }
          const text = values[point];
          if (label.firstChild) label.firstChild.data = text;
          description.push(label.dataset.series ? label.dataset.series + ' ' + text : text);
        }
        this.time = index === null ? null : description[0];
        input.setAttribute('aria-valuetext', description.join(', '));
      }
    }
  }

  customElements.define('ts-chart-group', ChartGroup);

  function boot() {
    initCommandPalette();
    initMenusAndTabs();
    initCopyButtons();
    initDropzones();
    pingRegions();
    var observer = new MutationObserver(function () {
      pingRegions();
      syncSection();
    });
    observer.observe(document.body, { childList: true, subtree: true, attributeFilter: ['aria-busy', 'inert', 'aria-current'] });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
})();
