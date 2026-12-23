(function () {
  if (window.tsDialogs) return;

  const fieldSelector = 'input:not([type="hidden"]):not([disabled]):not([readonly]), select:not([disabled]), textarea:not([disabled]):not([readonly])';
  const tabbableSelector = 'a[href], button:enabled, input:enabled:not([type="hidden"]), select:enabled, textarea:enabled, summary, [tabindex]:not([tabindex="-1"])';
  const dismissSelector = '[data-dialog-close], [data-slideover-close], [data-modal-close]';
  const bodySelector = '[data-dialog-body], .ts-slideover-body, .ts-modal-body, .modal-body';
  const openSelector = 'dialog[open], [data-dialog-inline]';
  const states = new WeakMap();
  const stack = [];
  let lastFocus = null;
  let lastPointer = null;
  let escapeHandledAt = -1;
  let inlineWatch = null;

  function isOpen(dialog) {
    if (!dialog.isConnected) return false;
    if (dialog instanceof HTMLDialogElement) return dialog.open;
    return dialog.hasAttribute('data-dialog-inline') && dialog.getClientRects().length > 0;
  }

  function shown(el) {
    return el.getClientRects().length > 0 && !el.closest('[hidden], [inert]');
  }

  function topDialog() {
    for (let i = stack.length - 1; i >= 0; i--) {
      const dialog = stack[i];
      if (isOpen(dialog)) return dialog;
      stack.splice(i, 1);
      if (!(dialog instanceof HTMLDialogElement) || !dialog.isConnected) onClose(dialog);
    }
    return null;
  }

  function rescueFocus() {
    const top = topDialog();
    const active = document.activeElement;
    if (!top || active && active !== document.body && active !== document.documentElement && !(top.contains(active) && active.matches(':disabled'))) return;
    if (!top.hasAttribute('tabindex')) top.tabIndex = -1;
    top.focus({ preventScroll: true });
  }

  function formOf(dialog) {
    return dialog.querySelector('form');
  }

  function submitOf(dialog) {
    return dialog.querySelector('form [data-dialog-submit], form button[type="submit"]');
  }

  function tabbables(root) {
    return [...root.querySelectorAll(tabbableSelector)].filter(el =>
      el.tabIndex >= 0 && shown(el) &&
      !(el.matches('input[type="radio"]') && !el.checked && root.querySelector(`input[type="radio"][name="${CSS.escape(el.name)}"]:checked`)));
  }

  function snapshot(form) {
    if (!form) return '';
    return JSON.stringify([...form.elements]
      .filter(el => el.matches?.(fieldSelector) && !el.matches('[data-confirm-input]'))
      .map(el => el.type === 'checkbox' || el.type === 'radio' ? el.checked
        : el.type === 'file' ? [...el.files].map(file => file.name + ':' + file.size).join('|')
        : el.value));
  }

  function labelOf(field) {
    const fieldset = field.closest('fieldset');
    const label = field.labels?.[0] || (field.type === 'checkbox' || field.type === 'radio' ? fieldset?.querySelector('legend') : null);
    const text = (label?.textContent || field.getAttribute('aria-label') || '').replace(/\*/g, '').replace(/\s+/g, ' ').trim();
    return text || 'This field';
  }

  function containerOf(field) {
    return field.closest('.ts-field, fieldset, .ts-form-field') || field.parentElement;
  }

  function messageOf(field) {
    const v = field.validity;
    if (field.dataset.errorMessage && !v.valueMissing) return field.dataset.errorMessage;
    if (v.customError) return field.validationMessage;
    if (v.valueMissing) {
      if (field.type === 'checkbox' || field.type === 'radio') return `Choose ${labelOf(field).toLowerCase()}.`;
      if (field.type === 'file') return 'Choose a file.';
      return `${labelOf(field)} is required.`;
    }
    if (v.typeMismatch && field.type === 'url') return 'Enter a full URL, starting with https://.';
    if (v.typeMismatch && field.type === 'email') return 'Enter an email address, like name@example.com.';
    if (v.patternMismatch || v.tooShort || v.tooLong) {
      const hint = containerOf(field)?.querySelector('.ts-hint')?.textContent.trim();
      if (field.title) return field.title;
      if (hint) return `Check the format: ${hint}`;
    }
    return field.validationMessage;
  }

  function describedBy(field, id, add) {
    const ids = (field.getAttribute('aria-describedby') || '').split(/\s+/).filter(Boolean).filter(x => x !== id);
    if (add) ids.unshift(id);
    if (ids.length) field.setAttribute('aria-describedby', ids.join(' '));
    else field.removeAttribute('aria-describedby');
  }

  function errorId(field) {
    if (!field.id) field.id = 'ts-field-' + Math.random().toString(36).slice(2, 9);
    return field.id + '-dialog-error';
  }

  function showFieldError(field) {
    const container = containerOf(field);
    if (!container) return;
    const message = messageOf(field);
    const id = errorId(field);
    let error = document.getElementById(id);
    const duplicate = [...container.querySelectorAll('.ts-field-error:not([data-dialog-field-error])')]
      .some(el => shown(el) && el.textContent.trim() === message);
    if (!error && !duplicate) {
      error = document.createElement('p');
      error.id = id;
      error.className = 'ts-field-error ts-dialog-field-error';
      error.dataset.dialogFieldError = '';
      const anchor = container.querySelector(':scope > .ts-field-control') || (container === field.parentElement ? field : null);
      if (anchor) anchor.after(error);
      else if (container.querySelector(':scope > legend')) container.querySelector(':scope > legend').after(error);
      else container.prepend(error);
    }
    if (error) {
      error.textContent = message;
      describedBy(field, id, true);
    }
    field.setAttribute('aria-invalid', 'true');
    field.dataset.dialogInvalid = '';
    container.classList.add('is-invalid');
  }

  function clearFieldError(field) {
    const id = errorId(field);
    document.getElementById(id)?.remove();
    describedBy(field, id, false);
    field.removeAttribute('aria-invalid');
    delete field.dataset.dialogInvalid;
    containerOf(field)?.classList.remove('is-invalid');
  }

  function recheck(form) {
    for (const field of form.querySelectorAll('[data-dialog-invalid]')) {
      if (field.validity.valid) clearFieldError(field);
      else showFieldError(field);
    }
  }

  function blockedReason(dialog, submit) {
    if (submit.dataset.disabledReason?.trim()) return submit.dataset.disabledReason.trim();
    const confirm = dialog.querySelector('[data-confirm-input]');
    if (confirm && confirm.value.trim() !== (confirm.dataset.confirmInput || '')) return `Type ${confirm.dataset.confirmInput} to confirm.`;
    const form = formOf(dialog);
    const invalid = form && [...form.querySelectorAll(fieldSelector)].find(el => !el.validity.valid && shown(el.closest('fieldset') || el));
    if (invalid) return messageOf(invalid);
    return 'Complete the form to continue.';
  }

  function syncBlocked(dialog) {
    const hint = dialog.querySelector('[data-dialog-hint]');
    const submit = submitOf(dialog);
    if (!hint || !submit) return;
    const form = formOf(dialog);
    const busy = submit.getAttribute('aria-busy') === 'true' || form?.getAttribute('aria-busy') === 'true' || submit.classList.contains('is-loading');
    const confirm = dialog.querySelector('[data-confirm-input]');
    const expected = confirm?.dataset.confirmInput || '';
    const typing = !!confirm && confirm.value.trim() !== expected;
    const reason = submit.disabled && !busy ? blockedReason(dialog, submit) : '';
    const wrong = typing && !expected.startsWith(confirm.value.trim());
    const text = reason && wrong ? `This does not match ${expected}.` : reason;
    hint.classList.toggle('sr-only', !!text && typing && !wrong);
    const slot = hint.querySelector('[data-dialog-hint-text]');
    if (slot && slot.textContent !== text) slot.textContent = text;
    hint.hidden = !text;
    describedBy(submit, hint.id, !!text);
  }

  function announce(dialog, text) {
    const live = dialog.querySelector('[data-dialog-live]');
    if (!live || !text) return;
    live.textContent = '';
    requestAnimationFrame(() => { live.textContent = text; });
  }

  function syncScroll(dialog) {
    const body = dialog.querySelector(bodySelector);
    if (!body) return;
    const split = body.closest('.ts-dialog-split');
    const scroller = split && split.scrollHeight > split.clientHeight + 1 ? split : body;
    dialog.toggleAttribute('data-scrolled', scroller.scrollTop > 0);
    dialog.toggleAttribute('data-more-below', scroller.scrollTop + scroller.clientHeight < scroller.scrollHeight - 1);
  }

  function initialTarget(dialog) {
    const explicit = dialog.dataset.dialogInitialFocus || states.get(dialog)?.focus;
    if (explicit) {
      const el = dialog.querySelector(explicit);
      if (el && shown(el)) return el;
    }
    const body = dialog.querySelector(bodySelector) || dialog;
    const field = [...body.querySelectorAll(fieldSelector)].find(el =>
      shown(el) && !(el.type === 'radio' && !el.checked && body.querySelector(`input[type="radio"][name="${CSS.escape(el.name)}"]:checked`)));
    if (field) return field;
    const auto = [...dialog.querySelectorAll('[autofocus]')].find(shown);
    if (auto) return auto;
    const safe = dialog.querySelector('[data-dialog-cancel]');
    if (safe && shown(safe)) return safe;
    return tabbables(body)[0] || tabbables(dialog)[0] || null;
  }

  function focusInitial(dialog) {
    const active = document.activeElement;
    const settled = active && active !== dialog && dialog.contains(active) && !active.matches(dismissSelector);
    if (settled) return;
    initialTarget(dialog)?.focus({ preventScroll: true });
  }

  function keepTopInView(dialog) {
    const body = dialog.querySelector(bodySelector);
    const active = document.activeElement;
    if (!body || !body.contains(active) || body.scrollHeight <= body.clientHeight + 1) return;
    body.scrollTop = 0;
    if (active.getBoundingClientRect().bottom > body.getBoundingClientRect().bottom) dialog.focus({ preventScroll: true });
  }

  function openerFallback(dialog) {
    const id = CSS.escape(dialog.id || '');
    if (!id) return null;
    return [...document.querySelectorAll(`[data-dialog-open="${id}"], [data-slideover-open="${id}"], [aria-controls="${id}"]`)]
      .find(el => shown(el) && !el.closest('dialog')) || null;
  }

  function onOpen(dialog) {
    if (states.has(dialog)) return;
    const candidate = [lastPointer, lastFocus].find(el => el?.isConnected && !dialog.contains(el) && el !== document.body);
    const opener = candidate || null;
    const section = opener?.parentElement?.closest('[id]:not(#ts-main):not(body)');
    const state = { opener, openerId: opener?.id || '', sectionId: section?.id || '', snapshot: '', touched: false, returnFocus: null };
    states.set(dialog, state);
    stack.push(dialog);
    lastPointer = null;
    document.dispatchEvent(new CustomEvent('ts-dialog-open', { detail: { dialog, opener } }));
    requestAnimationFrame(() => {
      if (!isOpen(dialog)) return;
      focusInitial(dialog);
      keepTopInView(dialog);
      syncScroll(dialog);
      syncBlocked(dialog);
      requestAnimationFrame(() => {
        state.snapshot = snapshot(formOf(dialog));
        syncBlocked(dialog);
      });
    });
    resizer?.observe(dialog);
    const body = dialog.querySelector(bodySelector);
    if (body) resizer?.observe(body);
  }

  function onClose(dialog) {
    const state = states.get(dialog);
    if (!state) return;
    states.delete(dialog);
    if (!(dialog instanceof HTMLDialogElement)) {
      dialog.removeAttribute('data-dialog-inline');
      if (!stack.some(d => !(d instanceof HTMLDialogElement))) {
        inlineWatch?.disconnect();
        inlineWatch = null;
      }
    }
    const index = stack.indexOf(dialog);
    if (index >= 0) stack.splice(index, 1);
    hideDiscard(dialog, false);
    dialog.removeAttribute('data-scrolled');
    dialog.removeAttribute('data-more-below');
    for (const field of dialog.querySelectorAll('[data-dialog-invalid]')) clearFieldError(field);
    const top = topDialog();
    document.dispatchEvent(new CustomEvent('ts-dialog-close', { detail: { dialog, top: top && top !== dialog ? top : null } }));
    if (top && top !== dialog) {
      const above = states.get(top);
      if (above && state && (!above.opener?.isConnected || dialog.contains(above.opener))) {
        above.opener = state.opener;
        above.openerId = state.openerId;
        above.sectionId = state.sectionId;
      }
      queueMicrotask(() => {
        if (top.contains(document.activeElement) && document.activeElement !== top) return;
        const back = above?.lastInside;
        (back?.isConnected && top.contains(back) && shown(back) ? back : initialTarget(top))?.focus({ preventScroll: true });
      });
      return;
    }
    queueMicrotask(() => returnFocus(dialog, state, 12));
  }

  function returnTargets(dialog, state) {
    const same = state?.openerId ? document.getElementById(state.openerId) : null;
    const section = state?.sectionId ? document.getElementById(state.sectionId) : null;
    return [
      state?.opener?.isConnected ? state.opener : null,
      same,
      openerFallback(dialog),
      section && !dialog.contains(section) ? tabbables(section)[0] : null,
      document.getElementById('ts-main'),
    ].filter(el => el && el.isConnected && shown(el));
  }

  function returnFocus(dialog, state, tries) {
    const active = document.activeElement;
    const settled = active && active !== document.body && !(dialog.isConnected && dialog.contains(active)) && !active.matches('.skip-link');
    if (settled || topDialog()) return;
    for (const target of returnTargets(dialog, state)) {
      target.focus({ preventScroll: true });
      if (document.activeElement === target) return;
    }
    if (tries > 0) requestAnimationFrame(() => returnFocus(dialog, state, tries - 1));
  }

  function isBusy(dialog) {
    return dialog.getAttribute('aria-busy') === 'true' || !!dialog.querySelector('form[aria-busy="true"]');
  }

  function lock(dialog, busy) {
    const body = dialog.querySelector(bodySelector);
    if (!body) return;
    if (busy === body.hasAttribute('data-dialog-locked')) return;
    if (busy) {
      if (body.contains(document.activeElement)) dialog.focus({ preventScroll: true });
      body.setAttribute('data-dialog-locked', '');
      body.inert = true;
    } else {
      body.removeAttribute('data-dialog-locked');
      body.inert = false;
    }
  }

  function isDirty(dialog) {
    const state = states.get(dialog);
    if (!state || !dialog.hasAttribute('data-dialog-guard')) return false;
    if (dialog.getAttribute('data-dialog-guard') === 'always') return !state.bypass;
    if (!state.touched) return false;
    const form = formOf(dialog);
    if (!form || form.getAttribute('aria-busy') === 'true') return false;
    return snapshot(form) !== state.snapshot;
  }

  function discardBox(dialog) {
    const box = dialog.querySelector('[data-dialog-discard]');
    if (box || dialog instanceof HTMLDialogElement) return box;
    const dismiss = [...dialog.querySelectorAll('button')].filter(el => (el.getAttribute('data-on:click') || '').includes('remove()') && shown(el)).pop();
    const actions = dialog.querySelector('.modal-footer, .ts-modal-footer') || dismiss?.parentElement;
    if (!actions) return null;
    actions.setAttribute('data-dialog-actions', '');
    const id = (dialog.id || 'ts-dialog') + '-discard';
    const made = document.createElement('div');
    made.className = 'ts-dialog-discard';
    made.dataset.dialogDiscard = '';
    made.hidden = true;
    const text = document.createElement('p');
    text.className = 'ts-dialog-discard-text';
    text.id = id;
    const title = document.createElement('span');
    title.className = 'ts-dialog-discard-title';
    title.textContent = dialog.dataset.dialogDiscardTitle || 'Discard your changes?';
    const desc = document.createElement('span');
    desc.className = 'ts-dialog-discard-desc';
    desc.textContent = dialog.dataset.dialogDiscardText || 'What you entered in this dialog will be lost.';
    text.append(title, desc);
    const row = document.createElement('div');
    row.className = 'ts-dialog-actions';
    const keep = document.createElement('button');
    keep.type = 'button';
    keep.className = 'ts-btn ts-btn-ghost ts-btn-sm btn btn-ghost btn-sm';
    keep.dataset.dialogKeep = '';
    keep.textContent = dialog.dataset.dialogKeepLabel || 'Keep editing';
    const drop = document.createElement('button');
    drop.type = 'button';
    drop.className = 'ts-btn ts-btn-danger ts-btn-sm btn btn-danger btn-sm';
    drop.dataset.dialogDiscardConfirm = '';
    drop.textContent = dialog.dataset.dialogDiscardLabel || 'Discard changes';
    for (const button of [keep, drop]) button.setAttribute('aria-describedby', id);
    row.append(keep, drop);
    made.append(text, row);
    actions.before(made);
    return made;
  }

  function showDiscard(dialog) {
    const box = discardBox(dialog);
    if (!box) {
      dialog.close();
      return;
    }
    const state = states.get(dialog);
    if (state && box.hidden) state.returnFocus = document.activeElement;
    box.hidden = false;
    (box.parentElement.querySelector(':scope > [data-dialog-actions]') || box.nextElementSibling)?.setAttribute('hidden', '');
    dialog.setAttribute('data-discarding', '');
    box.querySelector('[data-dialog-keep]')?.focus({ preventScroll: true });
  }

  function hideDiscard(dialog, refocus) {
    const box = discardBox(dialog);
    if (!box || box.hidden) return;
    box.hidden = true;
    (box.parentElement.querySelector(':scope > [data-dialog-actions]') || box.nextElementSibling)?.removeAttribute('hidden');
    dialog.removeAttribute('data-discarding');
    if (!refocus) return;
    const state = states.get(dialog);
    const back = state?.returnFocus;
    (back?.isConnected && dialog.contains(back) && shown(back) ? back : initialTarget(dialog))?.focus({ preventScroll: true });
  }

  function requestClose(dialog) {
    if (isDirty(dialog)) {
      showDiscard(dialog);
      return false;
    }
    if (dialog instanceof HTMLDialogElement) dialog.close();
    return true;
  }

  function openInline(el, focus, options) {
    const dialog = el?.closest?.('[role="dialog"], [role="alertdialog"]') || el;
    if (!dialog || states.has(dialog)) return;
    dialog.setAttribute('data-dialog-inline', '');
    if (!dialog.hasAttribute('data-dialog-guard')) dialog.setAttribute('data-dialog-guard', options?.guard === 'always' || options?.guard === true ? 'always' : '');
    if (!dialog.hasAttribute('tabindex')) dialog.tabIndex = -1;
    lastPointer = lastPointer || lastFocus;
    onOpen(dialog);
    const state = states.get(dialog);
    if (state && focus) state.focus = focus;
    if (!inlineWatch) {
      inlineWatch = new MutationObserver(() => {
        for (const d of [...stack]) if (!(d instanceof HTMLDialogElement) && !isOpen(d)) {
          stack.splice(stack.indexOf(d), 1);
          onClose(d);
        }
      });
      inlineWatch.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['style', 'hidden'] });
    }
  }

  function closeInline(el) {
    const dialog = el?.closest?.('[data-dialog-inline]') || el;
    if (!dialog || !states.has(dialog)) return;
    const index = stack.indexOf(dialog);
    if (index >= 0) stack.splice(index, 1);
    onClose(dialog);
  }

  function allowDismiss(el) {
    const dialog = el?.closest?.('[data-dialog-inline]');
    if (!dialog) return true;
    const state = states.get(dialog);
    if (state?.bypass) return true;
    if (isBusy(dialog)) return false;
    if (!isDirty(dialog)) return true;
    if (state) state.pending = el instanceof HTMLButtonElement ? el : null;
    showDiscard(dialog);
    return false;
  }

  function discardInline(dialog) {
    const state = states.get(dialog);
    if (!state) return;
    state.bypass = true;
    const pending = state.pending?.isConnected ? state.pending : null;
    hideDiscard(dialog, false);
    if (pending) pending.click();
    else window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
  }

  function sync(dialog) {
    if (!dialog || !states.has(dialog)) return;
    lock(dialog, isBusy(dialog));
    syncBlocked(dialog);
  }

  function markSaved(dialog) {
    const state = states.get(dialog);
    if (!state) return;
    state.touched = false;
    state.snapshot = snapshot(formOf(dialog));
  }

  function open(dialog) {
    if (!dialog || dialog.open) return;
    const top = topDialog();
    if (top && top !== dialog) return;
    const confirm = dialog.querySelector('[data-confirm-input]');
    if (confirm) {
      confirm.value = '';
      confirm.dispatchEvent(new Event('input', { bubbles: true }));
    }
    dialog.showModal();
    onOpen(dialog);
  }

  const resizer = typeof ResizeObserver === 'function'
    ? new ResizeObserver(entries => {
      for (const entry of entries) {
        const dialog = entry.target.closest('dialog');
        if (dialog?.open) syncScroll(dialog);
      }
    })
    : null;

  document.addEventListener('focusin', e => {
    const owner = e.target.closest?.(openSelector);
    if (!owner) {
      lastFocus = e.target;
      if (lastPointer && !lastPointer.contains(e.target) && !e.target.contains?.(lastPointer)) lastPointer = null;
    } else {
      const state = states.get(owner);
      if (state && e.target !== owner) state.lastInside = e.target;
    }
  }, true);

  document.addEventListener('pointerdown', e => {
    const target = e.target.closest?.('button, a[href], summary, input, select, textarea, [role="button"], [role="tab"], [role="menuitem"], [role="option"], [role="link"]');
    if (target && !target.closest(openSelector)) lastPointer = target;
  }, true);

  document.addEventListener('click', e => {
    const trigger = e.target.closest?.('[data-dialog-open]');
    if (trigger) {
      e.preventDefault();
      lastPointer = trigger;
      open(document.getElementById(trigger.dataset.dialogOpen));
      return;
    }
    const dialog = e.target.closest?.(openSelector);
    if (!dialog) return;
    if (e.target.closest('[data-dialog-keep]')) {
      e.preventDefault();
      hideDiscard(dialog, true);
      return;
    }
    if (e.target.closest('[data-dialog-discard-confirm]')) {
      e.preventDefault();
      if (!(dialog instanceof HTMLDialogElement)) {
        discardInline(dialog);
        return;
      }
      const state = states.get(dialog);
      if (state) state.touched = false;
      const form = formOf(dialog);
      dialog.close();
      form?.reset();
      return;
    }
    if (!(dialog instanceof HTMLDialogElement)) return;
    const backdrop = e.target === dialog;
    const dismiss = backdrop || e.target.closest(dismissSelector);
    if (!dismiss) return;
    if (isBusy(dialog) || backdrop && (isDirty(dialog) || dialog.hasAttribute('data-discarding'))) {
      e.preventDefault();
      e.stopImmediatePropagation();
      return;
    }
    if (!isDirty(dialog)) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    showDiscard(dialog);
  }, true);

  window.addEventListener('keydown', e => {
    if (e.isComposing) return;
    const dialog = topDialog();
    if (!dialog) return;
    if (e.key === 'Escape') {
      escapeHandledAt = -1;
      if (!e.isTrusted && states.get(dialog)?.bypass) return;
      if (isBusy(dialog)) {
        escapeHandledAt = e.timeStamp;
        e.preventDefault();
        e.stopImmediatePropagation();
      } else if (dialog.hasAttribute('data-discarding')) {
        escapeHandledAt = e.timeStamp;
        e.preventDefault();
        e.stopImmediatePropagation();
        hideDiscard(dialog, true);
      } else if (isDirty(dialog)) {
        escapeHandledAt = e.timeStamp;
        e.preventDefault();
        e.stopImmediatePropagation();
        showDiscard(dialog);
      }
      return;
    }
    if (e.key === 'Enter' && (e.metaKey || e.ctrlKey) && !e.altKey && !e.shiftKey) {
      const form = formOf(dialog);
      const submit = submitOf(dialog);
      if (!form || !submit || !dialog.querySelector('[data-kbd-mod]')) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      if (dialog.hasAttribute('data-discarding') || form.getAttribute('aria-busy') === 'true') return;
      if (submit.disabled) {
        syncBlocked(dialog);
        announce(dialog, dialog.querySelector('[data-dialog-hint-text]')?.textContent || '');
        return;
      }
      form.requestSubmit(submit);
      return;
    }
    if (e.key !== 'Tab' || e.altKey || e.ctrlKey || e.metaKey) return;
    const items = tabbables(dialog);
    if (!items.length) {
      e.preventDefault();
      return;
    }
    const first = items[0];
    const last = items[items.length - 1];
    const active = document.activeElement;
    const outside = !dialog.contains(active) || active === dialog;
    if (outside || (e.shiftKey ? active === first : active === last)) {
      e.preventDefault();
      e.stopImmediatePropagation();
      (e.shiftKey ? last : first).focus();
    }
  }, true);

  document.addEventListener('cancel', e => {
    const dialog = e.target;
    if (!(dialog instanceof HTMLDialogElement)) return;
    if (escapeHandledAt >= 0 && e.timeStamp - escapeHandledAt < 250) {
      e.preventDefault();
      return;
    }
    if (isBusy(dialog)) {
      e.preventDefault();
    } else if (dialog.hasAttribute('data-discarding')) {
      e.preventDefault();
      hideDiscard(dialog, true);
    } else if (isDirty(dialog)) {
      e.preventDefault();
      showDiscard(dialog);
    }
  }, true);

  document.addEventListener('close', e => {
    if (e.target instanceof HTMLDialogElement && !e.target.open) onClose(e.target);
  }, true);

  function markTouched(e) {
    if (e.isTrusted) touch(e.target);
  }

  function touch(field) {
    const dialog = field.closest?.(openSelector);
    if (!dialog) return;
    const state = states.get(dialog);
    if (state) state.touched = true;
    const form = field.form;
    queueMicrotask(() => {
      if (form && form.closest('dialog') === dialog) recheck(form);
      syncBlocked(dialog);
    });
  }

  document.addEventListener('input', markTouched, true);
  document.addEventListener('change', markTouched, true);

  document.addEventListener('invalid', e => {
    const field = e.target;
    const form = field.form;
    if (!form || !form.closest('dialog')) return;
    e.preventDefault();
    showFieldError(field);
    if (!form.__tsInvalidFocus) {
      form.__tsInvalidFocus = true;
      setTimeout(() => { form.__tsInvalidFocus = false; }, 0);
      field.scrollIntoView({ block: 'nearest' });
      field.focus({ preventScroll: true });
    }
  }, true);

  document.addEventListener('scroll', e => {
    const target = e.target;
    if (target instanceof Element && target.matches(`${bodySelector}, .ts-dialog-split`)) {
      const dialog = target.closest('dialog[open]');
      if (dialog) syncScroll(dialog);
    }
  }, true);

  document.addEventListener('submit', e => {
    const form = e.target;
    const dialog = form.closest?.('dialog');
    if (!dialog || e.defaultPrevented) return;
    if (form.getAttribute('aria-busy') === 'true') return;
    if (!form.hasAttribute('data-on:submit__prevent') && !form.hasAttribute('data-on:submit')) {
      form.setAttribute('aria-busy', 'true');
      const submit = submitOf(dialog);
      if (submit) {
        submit.classList.add('is-loading');
        submit.setAttribute('aria-busy', 'true');
        queueMicrotask(() => { submit.disabled = true; });
      }
    }
  });

  new MutationObserver(records => {
    const touched = new Set();
    for (const record of records) {
      const el = record.target;
      if (el instanceof HTMLDialogElement && record.attributeName === 'open') {
        if (el.open) onOpen(el);
        continue;
      }
      const dialog = el.closest?.(openSelector);
      if (dialog && states.has(dialog)) touched.add(dialog);
    }
    for (const dialog of touched) {
      lock(dialog, isBusy(dialog));
      syncBlocked(dialog);
    }
    if (touched.size) {
      rescueFocus();
      requestAnimationFrame(rescueFocus);
    }
  }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ['open', 'disabled', 'aria-busy', 'data-disabled-reason'] });

  for (const dialog of document.querySelectorAll('dialog[open]')) onOpen(dialog);

  window.tsDialogs = { open, requestClose, top: topDialog, isDirty, syncBlocked, sync, markSaved, openInline, closeInline, allowDismiss, touch };
})();
