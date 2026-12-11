(function () {
  function initCommandPalette() {
    var dialog = document.getElementById('ts-search-dialog');
    if (!dialog) return;
    var input = document.getElementById('ts-search-input');
    var list = document.getElementById('ts-search-results');
    var empty = document.getElementById('ts-search-empty');
    var trigger = document.getElementById('ts-search-toggle');

    function visibleItems() {
      if (!list) return [];
      return Array.prototype.slice.call(list.querySelectorAll('[data-search-item]')).filter(function (el) {
        return !el.hidden;
      });
    }

    function filter(q) {
      var needle = (q || '').trim().toLowerCase();
      var shown = 0;
      if (!list) return;
      var items = list.querySelectorAll('[data-search-item]');
      items.forEach(function (el) {
        var hay = (el.getAttribute('data-search-text') || el.textContent || '').toLowerCase();
        var match = !needle || hay.indexOf(needle) !== -1;
        el.hidden = !match;
        el.classList.remove('active');
        if (match) shown++;
      });
      if (empty) empty.hidden = shown > 0;
      var vis = visibleItems();
      if (vis.length > 0) vis[0].classList.add('active');
    }

    function openPalette() {
      if (typeof dialog.showModal === 'function') {
        if (!dialog.open) dialog.showModal();
      } else {
        dialog.setAttribute('open', '');
      }
      if (input) {
        input.value = '';
        filter('');
        input.focus();
      }
    }

    function closePalette() {
      if (typeof dialog.close === 'function' && dialog.open) {
        dialog.close();
      } else {
        dialog.removeAttribute('open');
      }
    }

    if (trigger) {
      trigger.addEventListener('click', openPalette);
    }

    dialog.addEventListener('click', function (e) {
      if (e.target === dialog) closePalette();
    });

    if (input) {
      input.addEventListener('input', function () {
        filter(input.value);
      });
      input.addEventListener('keydown', function (e) {
        var vis = visibleItems();
        if (vis.length === 0) return;
        var idx = vis.findIndex(function (el) { return el.classList.contains('active'); });
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          if (idx >= 0) vis[idx].classList.remove('active');
          var next = vis[(idx + 1) % vis.length];
          next.classList.add('active');
          next.scrollIntoView({ block: 'nearest' });
        } else if (e.key === 'ArrowUp') {
          e.preventDefault();
          if (idx >= 0) vis[idx].classList.remove('active');
          var prev = vis[(idx - 1 + vis.length) % vis.length];
          prev.classList.add('active');
          prev.scrollIntoView({ block: 'nearest' });
        } else if (e.key === 'Enter') {
          e.preventDefault();
          var active = vis[idx >= 0 ? idx : 0];
          closePalette();
          if (active) active.click();
        }
      });
    }

    if (list) {
      list.addEventListener('click', function (e) {
        if (e.target && e.target.closest('[data-search-item]')) {
          closePalette();
        }
      });
    }

    window.addEventListener('keydown', function (e) {
      if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
        e.preventDefault();
        if (dialog.open) closePalette();
        else openPalette();
      } else if (e.key === 'Escape') {
        document.querySelectorAll('details.ts-quick-create[open]').forEach(function (d) {
          d.removeAttribute('open');
        });
      }
    });
  }

  function initMenusAndTabs() {
    document.addEventListener('click', function (e) {
      var target = e.target;
      document.querySelectorAll('details.ts-quick-create[open]').forEach(function (d) {
        if (!d.contains(target) || (target && target.closest && target.closest('a.ts-menu-item'))) {
          d.removeAttribute('open');
        }
      });

      var tab = target && target.closest ? target.closest('.ts-tabs a[href^="#"]') : null;
      if (tab) {
        var nav = tab.closest('.ts-tabs');
        if (nav) {
          nav.querySelectorAll('.ts-tab').forEach(function (a) {
            var current = a === tab;
            a.classList.toggle('active', current);
            if (current) a.setAttribute('aria-current', 'location');
            else a.removeAttribute('aria-current');
          });
        }
      }
    });
  }

  function initCopyButtons() {
    document.addEventListener('click', function (e) {
      var btn = e.target && e.target.closest ? e.target.closest('[data-copy-value]') : null;
      if (!btn) return;
      var value = btn.getAttribute('data-copy-value') || '';
      var label = btn.querySelector('[data-copy-label]');
      var prev = label ? label.textContent : '';
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(value).then(function () {
          btn.setAttribute('data-copied', 'true');
          if (label) label.textContent = 'Copied';
          setTimeout(function () {
            btn.removeAttribute('data-copied');
            if (label) label.textContent = prev;
          }, 1600);
        }).catch(function () {});
      }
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
      if (input && e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length > 0) {
        try {
          input.files = e.dataTransfer.files;
          input.dispatchEvent(new Event('change', { bubbles: true }));
        } catch (err) {}
        var f = e.dataTransfer.files[0];
        if (meta && f) {
          meta.textContent = f.name + ' (' + formatBytes(f.size) + ')';
        }
      }
    });

    document.addEventListener('change', function (e) {
      var input = e.target;
      if (!input || input.type !== 'file') return;
      var zone = input.closest('.ts-files-drop');
      if (!zone) return;
      var meta = zone.querySelector('[data-drop-meta]');
      if (meta && input.files && input.files.length > 0) {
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
      if (!groups[url]) groups[url] = [];
      groups[url].push(chip);
    });

    var urls = Object.keys(groups);
    if (!urls.length) return;
    var results = [];
    var tasks = urls.map(function (url) {
      var sep = url.indexOf('?') >= 0 ? '&' : '?';
      var target = url + sep + 'p=' + Date.now();
      var controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
      var timer = controller ? setTimeout(function () { controller.abort(); }, 3000) : null;
      var t0 = performance.now();
      return fetch(target, { mode: 'cors', cache: 'no-store', credentials: 'omit', signal: controller ? controller.signal : undefined })
        .then(function () {
          if (timer) clearTimeout(timer);
          var ms = Math.max(1, Math.round(performance.now() - t0));
          var state = ms < 100 ? 'good' : ms < 250 ? 'fair' : 'slow';
          groups[url].forEach(function (chip) {
            chip.setAttribute('data-ping-state', state);
            var text = chip.querySelector('[data-ping-text]');
            if (text) text.textContent = ms + ' ms';
          });
          results.push({ url: url, ms: ms });
        })
        .catch(function () {
          if (timer) clearTimeout(timer);
          groups[url].forEach(function (chip) {
            chip.setAttribute('data-ping-state', 'unknown');
            var text = chip.querySelector('[data-ping-text]');
            if (text) text.textContent = 'Unavailable';
          });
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

  function boot() {
    initCommandPalette();
    initMenusAndTabs();
    initCopyButtons();
    initDropzones();
    pingRegions();
    var observer = new MutationObserver(function () {
      pingRegions();
    });
    observer.observe(document.body, { childList: true, subtree: true });
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
})();
