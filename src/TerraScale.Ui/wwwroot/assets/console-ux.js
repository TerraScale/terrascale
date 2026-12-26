(function () {
  function getAnnouncer() {
    var el = document.getElementById('ts-live-announcer');
    if (el) return el;
    el = document.createElement('div');
    el.id = 'ts-live-announcer';
    el.className = 'sr-only';
    el.setAttribute('aria-live', 'polite');
    el.setAttribute('aria-atomic', 'true');
    document.body.appendChild(el);
    return el;
  }

  function announce(message) {
    var el = getAnnouncer();
    el.textContent = '';
    requestAnimationFrame(function () {
      el.textContent = message;
    });
  }

  function initThemeFallback() {
    if (window.__tsTheme) return;
    var system = window.matchMedia('(prefers-color-scheme: dark)');
    var key = 'ts_auth_theme';
    function read() {
      try {
        var saved = localStorage.getItem(key);
        return saved === 'light' || saved === 'system' ? saved : 'dark';
      } catch {
        return 'dark';
      }
    }
    function resolve(choice) {
      return choice === 'system' ? (system.matches ? 'dark' : 'light') : choice;
    }
    function apply(choice) {
      var resolved = resolve(choice);
      document.documentElement.dataset.theme = resolved;
      var meta = document.querySelector('meta[name="theme-color"]');
      if (meta) meta.setAttribute('content', resolved === 'light' ? '#f5f5f4' : '#090a0c');
      document.querySelectorAll('[data-theme-toggle]').forEach(function (btn) {
        var val = btn.getAttribute('data-theme-value');
        if (val) {
          var active = choice === val;
          btn.setAttribute('aria-pressed', String(active));
          btn.classList.toggle('is-active', active);
        } else {
          btn.setAttribute('aria-pressed', String(resolved === 'light'));
        }
      });
    }
    document.addEventListener('click', function (e) {
      var toggle = e.target && e.target.closest ? e.target.closest('[data-theme-toggle]') : null;
      if (!toggle) return;
      var val = toggle.getAttribute('data-theme-value');
      var next = val === 'dark' || val === 'light' || val === 'system'
        ? val
        : (resolve(read()) === 'dark' ? 'light' : 'dark');
      try { localStorage.setItem(key, next); } catch {}
      apply(next);
    });
  }

  function modalOpen() {
    return document.querySelector('dialog[open], .confirm-dialog[open]') ||
      Array.from(document.querySelectorAll('[aria-modal="true"]')).some(function (modal) {
        return modal.getClientRects().length > 0;
      });
  }

  function initEscapeKey() {
    window.addEventListener('keydown', e => {
      if (e.isComposing || e.defaultPrevented || e.key !== 'Escape' || modalOpen()) return;
      const menu = document.querySelector('details.ts-quick-create[open]');
      if (menu) {
        menu.open = false;
        menu.querySelector('summary').focus();
        return;
      }
      const toggle = document.querySelector('.sidebar-toggle[aria-expanded="true"]');
      if (toggle?.getClientRects().length) {
        toggle.click();
        toggle.focus();
      }
    });
  }

  function syncEvents(drawer, preset) {
    const count = drawer.querySelector('[data-event-count]');
    if (!count) return;
    const events = [...drawer.querySelectorAll('input[name=events]')];
    if (!events.length) return;
    if (preset) {
      for (const event of events) {
        event.checked = preset === 'all' || (preset === 'documents' && event.value.startsWith('document.'));
      }
    }
    const total = events.filter(event => event.checked).length;
    const message = total ? '' : 'Choose at least one event.';
    events[0].setCustomValidity(message);
    count.textContent = message || total + ' of ' + events.length + ' events selected';
    count.classList.toggle('ts-field-error', !total);
  }

  function openDrawer(drawer) {
    if (!drawer || modalOpen()) return;
    drawer.showModal();
    syncEvents(drawer);
    const fields = drawer.querySelectorAll('input:enabled:not([type="hidden"]), select:enabled, textarea:enabled');
    const first = [...fields].find(field => field.getClientRects().length);
    drawer.querySelector('.ts-slideover-body').scrollTop = 0;
    if (first) first.focus();
  }

  function initSlideOvers() {
    document.addEventListener('change', e => {
      if (e.target.matches('input[name=events]')) syncEvents(e.target.form);
    });
    document.addEventListener('click', e => {
      const preset = e.target.closest('[data-event-preset]');
      if (preset) syncEvents(preset.form, preset.dataset.eventPreset);
    });
    document.addEventListener('click', e => {
      const link = e.target.closest('a.ts-menu-item, a[data-cmdk-item]');
      if (!link?.hash || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      const frame = document.getElementById('database-frame-header');
      if (link.hash === '#explorer-insert-drawer') {
        if (frame?.dataset.documentsHref) link.setAttribute('href', frame.dataset.documentsHref + link.hash);
      } else if (link.hash === '#databases-create-collection-slideover') {
        const local = document.getElementById('databases-create-collection-slideover');
        if (local && !local.closest('[inert]')) link.setAttribute('href', location.pathname + location.search + link.hash);
        else if (frame?.dataset.database) {
          const target = new URL(link.href);
          target.searchParams.set('db', frame.dataset.database);
          link.setAttribute('href', target.pathname + target.search + target.hash);
        }
      }
      const section = hashTarget(link.hash);
      const drawer = section?.matches('dialog.ts-slideover') ? section : section?.querySelector('dialog.ts-slideover');
      if (!drawer || link.pathname !== location.pathname || drawer.closest('[inert]')) return;
      if (new URL(link.href).searchParams.get('projectId') !== new URL(location.href).searchParams.get('projectId')) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      link.closest('dialog')?.close();
      const menu = link.closest('details');
      if (menu) menu.open = false;
      openDrawer(drawer);
    }, true);
    document.addEventListener('click', e => {
      const trigger = e.target.closest('[data-slideover-open]');
      if (trigger) openDrawer(document.getElementById(trigger.dataset.slideoverOpen));
      const dialog = e.target.closest('dialog[open]');
      if (!dialog || dialog.matches('.ts-cmdk-dialog')) return;
      if (e.target.closest('[data-slideover-close], [data-modal-close]') || e.target === dialog) dialog.close();
    });

    document.addEventListener('close', e => {
      if (!e.target.matches?.('dialog') || e.target.open) return;
      const form = e.target.querySelector('form');
      if (form?.__tsSaved) {
        form.__tsSaved = false;
        form.reset();
      }
      const confirm = e.target.querySelector('[data-confirm-input]');
      if (confirm) {
        confirm.value = '';
        confirm.dispatchEvent(new Event('input', { bubbles: true }));
      }
    }, true);

    document.addEventListener('reset', e => {
      const form = e.target;
      if (!form.matches?.('.ts-slideover-form, .ts-dialog-form')) return;
      const drawer = form.closest('dialog');
      if (drawer?.open) drawer.close();
      const error = form.querySelector('[data-drawer-error]');
      if (error) error.hidden = true;
      if (form.getAttribute('aria-busy') !== 'true') setSubmitBusy(form, false);
      const slot = form.querySelector('[data-replace-slot]');
      if (slot) {
        slot.hidden = true;
        slot.replaceChildren();
      }
      queueMicrotask(() => {
        for (const field of form.querySelectorAll('[data-bind], [data-region-picker] input')) {
          field.dispatchEvent(new Event('input', { bubbles: true }));
          field.dispatchEvent(new Event('change', { bubbles: true }));
        }
        form.querySelector('[data-scope-picker]')?.dispatchEvent(new Event('change'));
      });
    });

    function errorSlot(form) {
      const slot = document.createElement('div');
      slot.className = 'ts-dialog-error ts-dialog-error-inline';
      slot.setAttribute('role', 'alert');
      slot.dataset.drawerError = '';
      slot.hidden = true;
      const submit = form.querySelector('button[type="submit"]');
      const row = submit?.parentElement && submit.parentElement !== form ? submit.parentElement : null;
      if (row) row.before(slot);
      else form.append(slot);
      return slot;
    }

    function setSubmitBusy(form, busy) {
      const button = form.querySelector('button[data-dialog-submit], button[type="submit"][data-busy-label]') || form.querySelector('button[type="submit"]');
      if (!button) return;
      const label = button.querySelector('[data-submit-label]');
      if (busy) {
        if (label && button.dataset.busyLabel && button.dataset.idleLabel === undefined) {
          button.dataset.idleLabel = label.textContent;
          label.textContent = button.dataset.busyLabel;
        }
      } else if (label && button.dataset.idleLabel !== undefined) {
        label.textContent = button.dataset.idleLabel;
        delete button.dataset.idleLabel;
      }
      if (busy && document.activeElement === button) button.closest('dialog, [data-dialog-inline]')?.focus({ preventScroll: true });
      if (busy) {
        if (!button.disabled) button.dataset.busyDisabled = '';
        button.disabled = true;
      } else if (button.dataset.busyDisabled !== undefined) {
        delete button.dataset.busyDisabled;
        button.disabled = false;
      }
      button.classList.toggle('is-loading', busy);
      if (busy) button.setAttribute('aria-busy', 'true');
      else button.removeAttribute('aria-busy');
    }

    function alertsOf(form) {
      return [...form.querySelectorAll('.error-banner:is(.ts-callout-danger, .ts-callout-warn), .ts-field-error[role="alert"]:not([data-dialog-field-error])')];
    }

    function newAlert(form) {
      const before = form.__tsAlerts;
      if (!before) return null;
      return alertsOf(form).find(alert => !before.has(alert) && alert.textContent.trim() && alert.getClientRects().length > 0) || null;
    }

    function lastField(form) {
      const field = form.__tsFocusBefore;
      return field && field.isConnected && form.contains(field) && !field.disabled ? field : null;
    }

    var labelNoise = ['your', 'this', 'that', 'with', 'from', 'have', 'required', 'optional', 'current', 'enter', 'choose', 'select', 'new'];

    function namedField(form, alert) {
      var text = (alert.textContent || '').toLowerCase();
      var best = null;
      var bestLength = 0;
      form.querySelectorAll('input:not([type="hidden"]):enabled, textarea:enabled, select:enabled').forEach(function (field) {
        var label = (field.labels && field.labels[0] ? field.labels[0].textContent : field.getAttribute('aria-label')) || '';
        (label.toLowerCase().match(/[a-z]{4,}/g) || []).forEach(function (word) {
          var stem = word.replace(/s$/, '');
          if (stem.length < 4 || labelNoise.indexOf(word) >= 0 || text.indexOf(stem) < 0 || stem.length <= bestLength) return;
          best = field;
          bestLength = stem.length;
        });
      });
      return best;
    }

    function describedField(form, alert) {
      for (let node = alert; node && node !== form; node = node.parentElement) {
        if (!node.id) continue;
        const field = [...form.querySelectorAll('[aria-describedby]')]
          .find(el => el.getAttribute('aria-describedby').split(/\s+/).includes(node.id) && !el.disabled && el.type !== 'hidden');
        if (field) return field;
      }
      return null;
    }

    const loadingFill = { title: '.ts-dialog-title', target: '.ts-dialog-target-name', label: '[data-dialog-submit] [data-submit-label]', message: '.confirm-message' };

    function loadingDialog(form, type) {
      const slot = document.getElementById('ts-modal');
      if (!slot) return;
      if (type === 'started') {
        const template = document.getElementById(form.dataset.dialogLoading);
        if (!(template instanceof HTMLTemplateElement) || slot.children.length) return;
        const host = template.content.firstElementChild?.cloneNode(true);
        if (!host) return;
        for (const [key, selector] of Object.entries(loadingFill)) {
          const value = form.dataset['loading' + key[0].toUpperCase() + key.slice(1)];
          const node = value ? host.querySelector(selector) : null;
          if (node) node.textContent = value;
        }
        slot.append(host);
        const dialog = host.querySelector('dialog');
        form.__tsAfterLoading = null;
        dialog?.addEventListener('close', () => setTimeout(() => { form.__tsAfterLoading = document.activeElement; }, 300), { once: true });
        if (dialog && window.tsDialogs) window.tsDialogs.open(dialog);
      } else if (type === 'finished') {
        const hosts = [...slot.querySelectorAll(':scope > [data-dialog-loading]')];
        for (const host of hosts) {
          const dialog = host.querySelector('dialog');
          if (dialog?.open) dialog.close();
          host.remove();
        }
        if (!hosts.length) return;
        setTimeout(() => {
          const active = document.activeElement;
          const back = form.querySelector('button[type="submit"]');
          if (back && !back.disabled && !document.querySelector('dialog[open]') && (!active || active === document.body || active === form.__tsAfterLoading)) back.focus();
        }, 350);
      }
    }

    document.addEventListener('datastar-fetch', e => {
      const { el, type, argsRaw } = e.detail;
      if (!(el instanceof HTMLFormElement)) return;
      if (el.dataset.dialogLoading) loadingDialog(el, type);
      const dialog = el.closest('dialog, [data-dialog-inline], [role="dialog"], [role="alertdialog"]');
      const native = dialog instanceof HTMLDialogElement;
      if (!el.matches('.ts-slideover-form, .ts-dialog-form') && (!dialog || native)) return;
      const open = native ? dialog.open : !!dialog?.isConnected && dialog.getClientRects().length > 0;
      if (type === 'finished') {
        el.removeAttribute('aria-busy');
        setSubmitBusy(el, false);
        window.tsDialogs?.sync(dialog);
        const alert = open ? newAlert(el) : null;
        if (alert) el.__tsFailed = true;
        if (el.__tsFailed && open) {
          const active = document.activeElement;
          if (!active || active === document.body || active === dialog) {
            const chosen = el.__tsErrorField?.isConnected ? el.__tsErrorField : null;
            const field = chosen || describedField(el, alert) || (alert && namedField(el, alert)) || lastField(el)
              || el.querySelector('[aria-invalid="true"]:not([type="hidden"]), input:not([type="hidden"]):enabled, textarea:enabled, select:enabled')
              || el.querySelector('button[type="submit"]:enabled');
            field?.scrollIntoView({ block: 'nearest' });
            field?.focus({ preventScroll: true });
          }
        }
        if (!el.__tsFailed) {
          el.__tsSaved = true;
          if (native && open && dialog.hasAttribute('data-dialog-close-on-success')) dialog.close();
          else if (open) window.tsDialogs?.markSaved(dialog);
          else {
            el.__tsSaved = false;
            el.reset();
          }
        }
      }
      if (!open) return;
      const error = el.querySelector('[data-drawer-error]') || dialog.querySelector('[data-drawer-error]') || (native ? null : errorSlot(el));
      if (type === 'started') {
        el.__tsFailed = false;
        el.__tsSaved = false;
        el.__tsErrorField = null;
        el.__tsAlerts = new Set(alertsOf(el));
        const before = document.activeElement;
        el.__tsFocusBefore = before && el.contains(before) && before.matches('input:not([type="hidden"]), textarea, select') ? before : null;
        if (error) error.hidden = true;
        el.setAttribute('aria-busy', 'true');
        setSubmitBusy(el, true);
      } else if (type === 'error' || type === 'retries-failed' || argsRaw?.selector === '#ts-toast') {
        if (!error) return;
        queueMicrotask(() => {
          const toast = document.querySelector('#ts-toast .toast:last-child:is(.toast-warn, .toast-danger) .ts-toast-message');
          if (el.querySelector('[data-replace-slot]:not([hidden])')) return;
          if (!toast && argsRaw?.selector === '#ts-toast') return;
          el.__tsFailed = true;
          error.textContent = toast?.textContent || 'Request failed. Check your connection and try again.';
          error.hidden = false;
          toast?.closest('.toast')?.remove();
          window.tsDialogs?.sync(dialog);
          const active = document.activeElement;
          const field = namedField(el, error) || lastField(el) || el.querySelector('input:not([type="hidden"]):enabled, textarea:enabled, select:enabled');
          el.__tsErrorField = field;
          if (field && (!active || active === document.body || active === el.closest('dialog') || active.matches('button[type="submit"]') && el.contains(active))) {
            field.focus({ preventScroll: true });
          }
        });
      }
    });
    document.addEventListener('submit', e => {
      const replacement = e.target.querySelector('[data-replace-slot]:not([hidden])');
      if (replacement && !replacement.contains(e.submitter)) {
        e.preventDefault();
        e.stopImmediatePropagation();
        replacement.querySelector('button')?.focus();
        return;
      }
      if (e.target.matches?.('.ts-slideover-form[aria-busy="true"], .ts-dialog-form[aria-busy="true"], [data-dialog-inline] form[aria-busy="true"]')) {
        e.preventDefault();
        e.stopImmediatePropagation();
      }
    }, true);
  }

  function initSidebarCollapse() {
    var key = 'ts_sidebar_collapsed';
    function apply(collapsed) {
      document.body.classList.toggle('sidebar-collapsed', collapsed);
      document.querySelectorAll('[data-sidebar-toggle]').forEach(function (btn) {
        btn.setAttribute('aria-expanded', String(!collapsed));
        btn.title = collapsed ? 'Expand sidebar' : 'Collapse sidebar';
        btn.setAttribute('aria-label', btn.title);
      });
    }
    try {
      if (localStorage.getItem(key) === '1') apply(true);
    } catch {}
    window.addEventListener('storage', e => {
      if (e.key === key || e.key === null) apply(e.newValue === '1');
    });
    const header = document.querySelector('.app-shell');
    if (!header) return;
    const sync = () => {
      apply(document.body.classList.contains('sidebar-collapsed'));
      syncKeycaps();
    };
    sync();
    new MutationObserver(sync).observe(header, { subtree: true, attributes: true, attributeFilter: ['data-tab', 'data-project'] });
    document.addEventListener('click', function (e) {
      var btn = e.target && e.target.closest ? e.target.closest('[data-sidebar-toggle]') : null;
      if (!btn) return;
      var next = !document.body.classList.contains('sidebar-collapsed');
      apply(next);
      try { localStorage.setItem(key, next ? '1' : '0'); } catch {}
    });
  }

  function initOtpInputs() {
    function normalize(input) {
      var cleaned = input.value.replace(/\s+/g, '');
      if (input.value !== cleaned) input.value = cleaned;
    }
    document.addEventListener('paste', function (e) {
      var input = e.target && e.target.matches && e.target.matches('[data-otp-input]') ? e.target : null;
      if (!input) return;
      var text = (e.clipboardData || window.clipboardData)?.getData('text');
      if (!text) return;
      e.preventDefault();
      input.value = text.replace(/\s+/g, '').slice(0, input.maxLength > 0 ? input.maxLength : 12);
      input.dispatchEvent(new Event('input', { bubbles: true }));
    });
    document.addEventListener('submit', function (e) {
      var form = e.target;
      if (!form || !form.querySelectorAll) return;
      form.querySelectorAll('[data-otp-input]').forEach(normalize);
    });
  }

  function initJsonFormatters() {
    const selector = 'textarea.ts-json-textarea:not([readonly]):not([name="documents"])';
    function validate(field, formatting = false) {
      const status = field.closest('[data-json-editor]').querySelector('[data-json-status]');
      const raw = field.value;
      let error = '';
      if (raw.trim()) {
        try {
          const parsed = JSON.parse(raw);
          if (field.name === 'fields' && !Array.isArray(parsed)) error = 'Use a JSON array of field definitions.';
          if (field.name === 'json' && (!parsed || Array.isArray(parsed) || typeof parsed !== 'object')) {
            error = 'Enter one JSON object enclosed in braces.';
          }
        } catch (ex) {
          const position = ex.message.match(/position (\d+)/);
          const lines = position && raw.slice(0, Number(position[1])).split('\n');
          const spot = ex.message.match(/line (\d+) column (\d+)/);
          const where = lines ? ' at line ' + lines.length + ', column ' + (lines.at(-1).length + 1) : spot ? ' at line ' + spot[1] + ', column ' + spot[2] : '';
          const reason = ex.message.replace(/^JSON\.parse: /, '').replace(/\s*(\bin JSON at position \d+.*|\bat line \d+ column \d+ of the JSON data.*)$/, '').replace(/[.\s]*$/, '');
          error = 'Invalid JSON' + where + '.' + (reason ? ' ' + reason.charAt(0).toUpperCase() + reason.slice(1) + '.' : '');
        }
      } else if (field.required || formatting) {
        error = 'Enter JSON first.';
      }
      if (field.name !== 'documents') field.setCustomValidity(error);
      field.setAttribute('aria-invalid', String(!!error));
      status.classList.toggle('ts-field-error', !!error);
      status.textContent = error || (formatting ? 'JSON formatted.' : '');
      return !error;
    }

    function pretty(raw) {
      let depth = 0;
      let previous = '';
      const tokens = raw.match(/"(?:\\.|[^"\\])*"|[^\s"{}[\],:]+|[{}[\],:]/g);
      return tokens.map(token => {
        const closing = token === ']' || token === '}';
        const opening = previous === '[' || previous === '{';
        if (closing) depth--;
        const newline = previous === ',' || opening !== closing;
        const prefix = newline ? '\n' + '  '.repeat(Math.min(depth, 64)) : previous === ':' ? ' ' : '';
        if (token === '[' || token === '{') depth++;
        previous = token;
        return prefix + token;
      }).join('');
    }

    document.addEventListener('input', e => {
      if (e.target.matches(selector) && !e.isComposing) validate(e.target);
    });
    document.addEventListener('keydown', e => {
      const field = e.target;
      if (e.key !== 'Tab' || e.shiftKey || e.altKey || e.ctrlKey || e.metaKey || !field.matches(selector)) return;
      const start = field.selectionStart;
      if (!start || start !== field.selectionEnd || !/^\s*$/.test(field.value.slice(field.value.lastIndexOf('\n', start - 1) + 1, start))) return;
      e.preventDefault();
      field.setRangeText('  ', start, start, 'end');
      field.dispatchEvent(new Event('input', { bubbles: true }));
    });
    document.addEventListener('reset', e => {
      queueMicrotask(() => e.target.querySelectorAll(selector).forEach(field => validate(field)));
    });
    document.addEventListener('click', e => {
      const btn = e.target.closest('[data-json-format]');
      if (!btn) return;
      const field = document.getElementById(btn.dataset.jsonFormat);
      if (!field) return;
      if (field.name === 'documents' && !field.value.trimStart().startsWith('[')) {
        const status = field.closest('[data-json-editor]').querySelector('[data-json-status]');
        const lines = field.value.split('\n').filter(line => line.trim());
        try {
          for (const line of lines) JSON.parse(line);
          if (lines.length) field.value = '[' + lines.join(',') + ']';
        } catch {
          status.textContent = 'Use a JSON array or one complete JSON object per line.';
          status.classList.add('ts-field-error');
          field.focus();
          return;
        }
      }
      if (validate(field, true)) {
        field.value = pretty(field.value);
        field.dispatchEvent(new Event('input', { bubbles: true }));
        validate(field, true);
      } else if (!field.required && !field.value.trim()) {
        field.setCustomValidity('');
      }
      field.focus();
    });
  }

  function initConfirmInputs() {
    function sync(input) {
      var expected = input.getAttribute('data-confirm-input') || input.getAttribute('data-confirm-expected') || '';
      var scope = input.closest('form, dialog, .confirm-dialog, .ts-modal, .modal');
      if (!scope) return;
      var buttons = scope.querySelectorAll('button[type="submit"], [data-confirm-submit]');
      var matched = expected.length === 0 || input.value.trim() === expected.trim();
      buttons.forEach(function (btn) {
        btn.disabled = !matched;
      });
    }
    document.querySelectorAll('[data-confirm-input]').forEach(sync);
    document.addEventListener('input', function (e) {
      if (e.target && e.target.matches && e.target.matches('[data-confirm-input]')) {
        sync(e.target);
      }
    });
  }

  const focusHashes = ['#projects-create', '#projects-seed', '#feature-create-section'];
  const drawerHashes = { '#databases-create': 'databases-create-slideover', '#files-create': 'files-create-bucket-slideover' };

  function hashTarget(hash) {
    if (!hash) return null;
    return (drawerHashes[hash] && document.getElementById(drawerHashes[hash])) || document.getElementById(hash.slice(1));
  }
  var pendingSectionUrl = '';

  function requestSection() {
    pendingSectionUrl = location.hash ? location.href : '';
    requestAnimationFrame(syncSection);
  }

  function syncSection() {
    var hash = location.hash;
    var section = hashTarget(hash);
    var tabs = Array.from(document.querySelectorAll('#ts-tab nav.ts-tabs a.ts-tab[href^="#"], #ts-tab nav.ts-subtabs a.ts-subtab[href^="#"]'));
    var active = tabs.find(function (tab) {
      var target = document.getElementById(tab.hash.slice(1));
      return target && section && (target.contains(section) ||
        (tab.hash === '#account-security' && ['#account-mfa-section', '#account-passkeys-section', '#account-social-section'].includes(hash)));
    });
    tabs.forEach(function (tab) {
      var current = tab === (active || tabs[0]);
      tab.classList.toggle('active', current);
      tab.classList.toggle('is-active', current);
      if (current && tab.getAttribute('aria-current') !== 'location') tab.setAttribute('aria-current', 'location');
      else if (!current) tab.removeAttribute('aria-current');
    });
    if (pendingSectionUrl !== location.href) {
      pendingSectionUrl = '';
      return;
    }
    const region = document.getElementById('ts-tab');
    if (!region || region.closest('[hidden], [inert], [aria-busy="true"]') || region.querySelector('.tab-loading')) return;
    if (!section) {
      pendingSectionUrl = '';
      if (hash === '#databases-create-collection-slideover' || hash === '#explorer-insert-drawer') {
        history.replaceState(history.state, '', location.pathname + location.search);
        region.querySelector('.ts-detail-pane .ts-empty-actions :is(a, button)')?.focus();
      }
      return;
    }
    if (section.closest('[inert], [aria-busy="true"]')) return;
    const drawer = section.matches('dialog.ts-slideover') ? section : null;
    if (drawer) {
      if (modalOpen()) return;
      pendingSectionUrl = '';
      history.replaceState(history.state, '', location.pathname + location.search);
      openDrawer(drawer);
      return;
    }
    if (!focusHashes.includes(hash)) {
      section.scrollIntoView({ block: 'start' });
      pendingSectionUrl = '';
      return;
    }
    var fields = section.querySelectorAll('#projects-seed-heading, input:enabled:not([type="hidden"])');
    for (var field of fields) {
      if (field.closest('[hidden], [inert]')) continue;
      for (var details = field.closest('details:not([open])'); details; details = field.closest('details:not([open])')) {
        details.open = true;
      }
      if (!field.getClientRects().length || getComputedStyle(field).visibility !== 'visible') continue;
      pendingSectionUrl = '';
      section.scrollIntoView({ block: 'start' });
      field.focus({ preventScroll: true });
      return;
    }
  }

  function initMenusAndTabs() {
    const project = document.getElementById('ts-main')?.dataset.project;
    const url = new URL(location.href);
    if (project && !url.searchParams.get('projectId')) {
      url.searchParams.set('projectId', project);
      history.replaceState(history.state, '', url);
    }
    window.addEventListener('hashchange', requestSection);
    window.addEventListener('popstate', requestSection);
    requestSection();
    document.addEventListener('click', function (e) {
      var target = e.target;
      var link = target && target.closest ? target.closest('a[href]') : null;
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

  function resolveCopyValue(button) {
    if (button.hasAttribute('data-copy-value')) return button.dataset.copyValue || '';
    if (button.hasAttribute('data-copy') && button.dataset.copy) return button.dataset.copy;
    var target = copyTarget(button);
    if (target) return 'value' in target ? target.value : (target.textContent || '');
    var block = button.closest('.code-snippet, .ts-code-block, .code-block, .ts-snippet');
    if (block) {
      var code = block.querySelector('pre code, pre');
      if (code) return code.textContent || '';
    }
    return '';
  }

  function copyTarget(button) {
    var targetSelector = button.getAttribute('data-copy-target');
    if (!targetSelector) return null;
    return targetSelector.startsWith('.')
      ? document.querySelector(targetSelector)
      : document.getElementById(targetSelector.replace(/^#/, ''));
  }

  function copySource(button, value) {
    var named = button.getAttribute('data-copy-source');
    if (named) return (button.closest('dialog, [role="dialog"]') || document).querySelector(named);
    var target = copyTarget(button);
    if (target) return target;
    for (var node = button.parentElement, depth = 0; node && depth < 4; node = node.parentElement, depth++) {
      var found = [...node.querySelectorAll('textarea, input, pre code, code, pre, [data-key]')].find(function (candidate) {
        return !button.contains(candidate) && ('value' in candidate ? candidate.value : (candidate.textContent || '')).trim() === value.trim();
      });
      if (found) return found;
    }
    return null;
  }

  function copyField(button, value) {
    var tag = value.includes('\n') ? 'textarea' : 'input';
    var field = button.nextElementSibling && button.nextElementSibling.matches(tag + '.ts-copy-fallback') ? button.nextElementSibling : document.createElement(tag);
    field.className = 'ts-input input mono ts-copy-fallback';
    field.readOnly = true;
    field.value = value;
    field.setAttribute('aria-label', 'Text to copy');
    if (!field.isConnected) {
      button.insertAdjacentElement('afterend', field);
      field.addEventListener('blur', function () { field.remove(); }, { once: true });
    }
    return field;
  }

  function selectForCopy(button, value) {
    var source = copySource(button, value) || copyField(button, value);
    if ('select' in source && 'value' in source) {
      if (source.value !== value) source = copyField(button, value);
      source.focus({ preventScroll: true });
      source.select();
      return true;
    }
    if ((source.textContent || '').trim() !== value.trim()) {
      if (source.hasAttribute('data-text')) source = copyField(button, value);
      else source.textContent = value;
    }
    if ('select' in source) {
      source.focus({ preventScroll: true });
      source.select();
      return true;
    }
    var range = document.createRange();
    range.selectNodeContents(source);
    var selection = document.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
    return true;
  }

  var copyFeedback = new WeakMap();

  async function copyFrom(button, value) {
    if (!button) return false;
    value = value == null ? '' : String(value);
    var success = value ? await copyText(value, button) : false;
    if (!success && value) {
      button.dispatchEvent(new CustomEvent('ts-copy-failed'));
      await new Promise(function (resolve) { requestAnimationFrame(function () { resolve(); }); });
    }
    var selected = !success && value !== '' && selectForCopy(button, value);
    var keys = /Mac|iPhone|iPad/.test(navigator.platform || '') ? '⌘C' : 'Ctrl+C';
    var text = success ? 'Copied' : !value ? 'Nothing to copy' : selected ? 'Selected, press ' + keys : 'Copy blocked by the browser';
    var label = button.querySelector('[data-copy-label]') || button.querySelector(':scope > span:last-of-type') || button;
    var original = copyFeedback.get(button) || { text: label.textContent, aria: button.getAttribute('aria-label') };
    clearTimeout(original.timer);
    label.textContent = text;
    button.setAttribute('aria-label', text);
    button.setAttribute('data-copied', String(success));
    button.classList.toggle('is-copied', success);
    announce(success ? 'Copied to clipboard' : !value ? 'Nothing to copy' : selected ? 'The browser blocked copying. The text is selected, press ' + keys + ' to copy it.' : 'The browser blocked copying.');
    if (success) button.dispatchEvent(new CustomEvent('ts-copied'));
    original.timer = setTimeout(function () {
      label.textContent = original.text;
      if (original.aria === null) button.removeAttribute('aria-label');
      else button.setAttribute('aria-label', original.aria);
      button.removeAttribute('data-copied');
      button.classList.remove('is-copied');
      copyFeedback.delete(button);
    }, success ? 1800 : 6000);
    copyFeedback.set(button, original);
    return success;
  }

  function initCopyButtons() {
    window.tsCopy = copyFrom;
    document.addEventListener('click', function (e) {
      var button = e.target && e.target.closest ? e.target.closest('[data-copy-value], [data-copy], [data-copy-target]') : null;
      if (!button || button.disabled) return;
      copyFrom(button, resolveCopyValue(button));
    });
  }

  function formatBytes(n) {
    if (!Number.isFinite(n) || n < 0) return '0 B';
    var units = ['B', 'KiB', 'MiB', 'GiB'];
    var i = 0;
    while (n >= 1024 && i < units.length - 1) {
      n /= 1024;
      i++;
    }
    return (i === 0 ? n : n.toFixed(1)) + ' ' + units[i];
  }

  function initDropzones() {
    document.addEventListener('reset', e => {
      for (const meta of e.target.querySelectorAll('[data-default-meta]')) {
        meta.textContent = meta.dataset.defaultMeta;
        meta.removeAttribute('role');
        meta.closest('.ts-files-drop').querySelector('input').setCustomValidity('');
      }
    });
    function dropTarget(e) {
      if (!e.dataTransfer?.types.includes('Files')) return null;
      return e.target.closest('.ts-files-drop') || (!modalOpen() && e.target.closest('[data-upload-drawer]'));
    }

    document.addEventListener('dragover', function (e) {
      const target = dropTarget(e);
      if (!target) return;
      e.preventDefault();
      target.setAttribute('data-dragging', 'true');
    });

    document.addEventListener('dragleave', function (e) {
      const target = e.target.closest('[data-dragging]');
      if (target && !target.contains(e.relatedTarget)) target.removeAttribute('data-dragging');
    });

    document.addEventListener('drop', function (e) {
      const target = dropTarget(e);
      if (!target) return;
      e.preventDefault();
      target.removeAttribute('data-dragging');
      const drawer = document.getElementById(target.dataset.uploadDrawer);
      if (drawer) openDrawer(drawer);
      const zone = drawer ? drawer.querySelector('.ts-files-drop') : target;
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
      if (!meta) return;
      if (meta.hasAttribute('data-default-meta')) input.setCustomValidity('');
      if (!input.files?.length) {
        if (meta.dataset.defaultMeta) meta.textContent = meta.dataset.defaultMeta;
        return;
      }
      var f = input.files[0];
      var maxBytes = Number(zone.getAttribute('data-max-bytes') || input.getAttribute('data-max-bytes') || 0);
      if (maxBytes > 0 && f.size > maxBytes) {
        meta.setAttribute('role', 'alert');
        meta.textContent = f.name + ' is ' + f.size.toLocaleString() + ' bytes. The upload limit is ' + maxBytes.toLocaleString() + ' bytes.';
        input.setCustomValidity(meta.textContent);
        return;
      }
      meta.setAttribute('role', 'status');
      meta.textContent = f.name + ' (' + formatBytes(f.size) + ')';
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

  if (!customElements.get('ts-chart-group')) {
    customElements.define('ts-chart-group', ChartGroup);
  }

  const isMacPlatform = /Mac|iPhone|iPad/.test(navigator.platform);

  function syncKeycaps() {
    document.querySelectorAll('[data-kbd-mod]').forEach(el => {
      const suffix = el.dataset.kbdMod || '';
      const label = isMacPlatform ? '⌘' + suffix : 'Ctrl ' + suffix;
      if (el.textContent !== label) el.textContent = label;
    });
  }

  function isEditableTarget(target) {
    if (!target || !target.closest) return false;
    return !!target.closest('input, textarea, select, [contenteditable=""], [contenteditable="true"], [role="textbox"]');
  }

  function shortcutTriggers(key) {
    const scope = document.getElementById('ts-tab');
    return scope ? [...scope.querySelectorAll('[data-shortcut]')]
      .filter(el => el.dataset.shortcut.toLowerCase() === key && isVisibleControl(el)) : [];
  }

  function shortcutOwner(key) {
    const triggers = shortcutTriggers(key);
    return triggers.find(el => el.closest('[role="tabpanel"]')) || triggers[0] || null;
  }

  function syncShortcuts() {
    const seen = new Set();
    document.querySelectorAll('#ts-tab [data-shortcut]').forEach(el => {
      const key = el.dataset.shortcut.toLowerCase();
      if (!key || seen.has(key)) return;
      seen.add(key);
      const triggers = shortcutTriggers(key);
      const owner = shortcutOwner(key);
      triggers.forEach(trigger => {
        const owns = trigger === owner;
        trigger.querySelectorAll('.ts-btn-kbd').forEach(cap => { cap.style.display = owns ? '' : 'none'; });
        if (owns && trigger.getAttribute('aria-keyshortcuts') !== key) trigger.setAttribute('aria-keyshortcuts', key);
        else if (!owns && trigger.hasAttribute('aria-keyshortcuts')) trigger.removeAttribute('aria-keyshortcuts');
      });
    });
  }

  function describeShortcuts(dialog) {
    dialog.querySelectorAll('[data-shortcut-help]').forEach(row => {
      const owner = shortcutOwner(row.dataset.shortcutHelp);
      row.hidden = !owner;
      if (owner) {
        const copy = owner.cloneNode(true);
        copy.querySelectorAll('kbd, svg').forEach(node => node.remove());
        row.firstElementChild.textContent = copy.textContent.trim() || owner.getAttribute('aria-label');
      }
    });
  }

  function isVisibleControl(el) {
    return !!el && !el.disabled && !el.closest('[hidden], [inert]') && el.getClientRects().length > 0;
  }

  function initKeyboardShortcuts() {
    let chordTimer = 0;

    function clearChord() {
      if (chordTimer) {
        clearTimeout(chordTimer);
        chordTimer = 0;
      }
      const hud = document.getElementById('ts-chord-hud');
      if (hud) hud.hidden = true;
    }

    function armChord() {
      clearChord();
      const hud = document.getElementById('ts-chord-hud');
      if (hud) hud.hidden = false;
      chordTimer = window.setTimeout(clearChord, 1600);
    }

    function openShortcutsDialog() {
      const dialog = document.getElementById('ts-shortcuts-dialog');
      if (!dialog) return;
      if (dialog.open) {
        dialog.close();
        return;
      }
      if (modalOpen()) return;
      describeShortcuts(dialog);
      dialog.showModal();
    }
    window.tsOpenShortcuts = openShortcutsDialog;

    document.addEventListener('click', e => {
      if (e.target.closest('[data-shortcuts-open]')) {
        openShortcutsDialog();
        return;
      }
      const dialog = e.target.closest('dialog#ts-shortcuts-dialog');
      if (dialog && (e.target === dialog || e.target.closest('[data-shortcuts-close]'))) {
        dialog.close();
      }
    });

    window.addEventListener('keydown', e => {
      if (e.isComposing || e.defaultPrevented) return;

      if ((e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey && e.key === 'Enter') {
        const form = document.querySelector('dialog[open]')
          ? null
          : e.target?.closest?.('form:has([data-kbd-mod="↵"])');
        if (form && form.getAttribute('aria-busy') !== 'true') {
          e.preventDefault();
          form.requestSubmit();
          return;
        }
      }

      const shortcutsDialog = document.getElementById('ts-shortcuts-dialog');
      if (shortcutsDialog?.open) {
        if (e.key === 'Escape' || e.key === '?') {
          e.preventDefault();
          shortcutsDialog.close();
        }
        return;
      }

      if (e.key === 'Escape' && chordTimer) {
        e.preventDefault();
        clearChord();
        return;
      }

      if (e.metaKey || e.ctrlKey || e.altKey || isEditableTarget(e.target) || modalOpen()) {
        if (chordTimer) clearChord();
        return;
      }

      const key = e.key.toLowerCase();

      if (chordTimer) {
        clearChord();
        const tabKey = document.querySelector(`#ts-shortcuts-dialog [data-go-key="${CSS.escape(key)}"]`)?.dataset.goTab;
        if (!tabKey) return;
        e.preventDefault();
        const navLink = document.querySelector(`aside.sidebar a.nav-item[data-tab="${tabKey}"]`)
          || document.getElementById(`ts-cmdk-item-tab-${tabKey}`);
        if (navLink) navLink.click();
        return;
      }

      if (e.key === '?' || (e.shiftKey && key === '/')) {
        e.preventDefault();
        openShortcutsDialog();
        return;
      }

      if (e.shiftKey) return;

      if (key === 'g') {
        if (!document.getElementById('ts-chord-hud')) return;
        e.preventDefault();
        armChord();
        return;
      }

      if (e.key === '[') {
        const toggle = document.querySelector('[data-sidebar-toggle]');
        if (isVisibleControl(toggle)) {
          e.preventDefault();
          toggle.click();
        }
        return;
      }

      if (e.key === '/') {
        const scope = document.getElementById('ts-tab') || document;
        const input = [...scope.querySelectorAll('input[data-shortcut-focus="/"], input.ts-table-filter-input, input.files-search')]
          .find(isVisibleControl);
        if (input) {
          e.preventDefault();
          input.focus();
          input.select?.();
        }
        return;
      }

      if (key === 'c') {
        const details = document.getElementById('ts-quick-create');
        if (details) {
          e.preventDefault();
          details.open = !details.open;
          if (details.open) {
            requestAnimationFrame(() => details.querySelector('a.ts-menu-item')?.focus({ preventScroll: true }));
          } else {
            details.querySelector('summary')?.focus({ preventScroll: true });
          }
        }
        return;
      }

      if (key === 'p') {
        const picker = document.querySelector('#ts-project-picker details.ts-popover');
        if (picker) {
          e.preventDefault();
          picker.open = !picker.open;
        }
        return;
      }

      if (key === 'n' || key === 'u' || key === 'i' || key === 'r') {
        const trigger = shortcutOwner(key);
        if (trigger) {
          e.preventDefault();
          trigger.click();
        }
      }
    });
  }

  function showNotice() {
    let message = null;
    try {
      message = sessionStorage.getItem('ts-notice');
      sessionStorage.removeItem('ts-notice');
    } catch {}
    const region = document.getElementById('ts-toast');
    if (!message || !region) return;
    const part = (tag, className, text) => {
      const node = document.createElement(tag);
      node.className = className;
      if (text) node.textContent = text;
      return node;
    };
    const toast = part('div', 'ts-toast toast toast-ok toast-timed');
    toast.setAttribute('role', 'status');
    const icon = part('span', 'toast-icon ts-toast-icon', '✓');
    icon.setAttribute('aria-hidden', 'true');
    const body = part('div', 'toast-body ts-toast-body');
    body.append(part('span', 'ts-toast-message', message));
    const close = part('button', 'toast-close ts-toast-close', '×');
    close.type = 'button';
    close.setAttribute('aria-label', 'Dismiss notification');
    close.addEventListener('click', () => {
      toast.classList.add('is-leaving');
      if (getComputedStyle(toast).animationName === 'none') toast.remove();
    });
    const timer = part('span', 'toast-timer');
    timer.setAttribute('aria-hidden', 'true');
    toast.addEventListener('animationend', e => {
      if (e.animationName === 'toast-out') toast.remove();
      else if (e.animationName === 'toast-timer') toast.classList.add('is-leaving');
    });
    toast.append(icon, body, close, timer);
    region.append(toast);
  }

  function boot() {
    initThemeFallback();
    initEscapeKey();
    window.tsModalOpen = modalOpen;
    initSlideOvers();
    initSidebarCollapse();
    initKeyboardShortcuts();
    initOtpInputs();
    initJsonFormatters();
    initConfirmInputs();
    initMenusAndTabs();
    initCopyButtons();
    initDropzones();
    showNotice();
    syncKeycaps();
    syncShortcuts();
    var observer = new MutationObserver(function () {
      syncSection();
      syncKeycaps();
      syncShortcuts();
      document.querySelectorAll('[data-confirm-input]').forEach(function (input) {
        if (!input.dataset.confirmWired) {
          input.dataset.confirmWired = '1';
          input.dispatchEvent(new Event('input', { bubbles: true }));
        }
      });
    });
    observer.observe(document.body, { childList: true, subtree: true, attributeFilter: ['aria-busy', 'inert', 'aria-current', 'aria-selected', 'aria-keyshortcuts', 'hidden'] });
  }

  window.__tsHighlightJson = function (el, text) {
    if (!el) return;
    var src = typeof text === 'string' ? text : '';
    var frag = document.createDocumentFragment();
    var re = /("(?:\\u[a-fA-F0-9]{4}|\\[^u]|[^\\"])*"(?:\s*:)?|\b(?:true|false|null)\b|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)/g;
    var last = 0;
    var m;
    while ((m = re.exec(src)) !== null) {
      if (m.index > last) frag.appendChild(document.createTextNode(src.slice(last, m.index)));
      var tok = m[0];
      var span = document.createElement('span');
      if (tok[0] === '"') {
        if (tok[tok.length - 1] === ':') {
          var colon = tok.lastIndexOf(':');
          span.className = 'tok-type';
          span.textContent = tok.slice(0, colon);
          frag.appendChild(span);
          frag.appendChild(document.createTextNode(tok.slice(colon)));
          last = re.lastIndex;
          continue;
        }
        span.className = 'tok-str';
      } else if (tok === 'true' || tok === 'false' || tok === 'null') {
        span.className = 'tok-kw';
      } else {
        span.className = 'tok-num';
      }
      span.textContent = tok;
      frag.appendChild(span);
      last = re.lastIndex;
    }
    if (last < src.length) frag.appendChild(document.createTextNode(src.slice(last)));
    el.replaceChildren(frag);
  };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
})();
