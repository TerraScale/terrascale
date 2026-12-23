(function () {
  const formSelector = 'form[data-field-errors]';
  const fieldSelector = 'input:not([type="hidden"]), select, textarea';
  let pressing = false;
  let waiting = null;

  function containerOf(field) {
    return field.closest('.ts-field, fieldset') || field.parentElement;
  }

  function labelOf(field) {
    const text = (field.labels?.[0]?.textContent || field.getAttribute('aria-label') || '').replace(/\*/g, '').replace(/\s+/g, ' ').trim();
    return text || 'This field';
  }

  function missingCharacters(field) {
    return field.minLength > 0 && field.value.length > 0 ? Math.max(0, field.minLength - field.value.length) : 0;
  }

  function mismatched(field) {
    const other = field.dataset.match && document.getElementById(field.dataset.match);
    return !!other && field.value.length > 0 && field.value !== other.value;
  }

  function messageOf(field) {
    if (field.disabled || !field.willValidate) return '';
    const validity = field.validity;
    if (validity.valueMissing) return field.dataset.errorRequired || labelOf(field) + ' is required.';
    if (missingCharacters(field) > 0) return field.dataset.errorShort || field.validationMessage;
    if (mismatched(field)) return field.dataset.errorMatch || 'The two values are not the same.';
    if (validity.valid) return '';
    return field.dataset.errorMessage || field.title || field.validationMessage;
  }

  function describedBy(field, id, add) {
    const ids = (field.getAttribute('aria-describedby') || '').split(/\s+/).filter(x => x && x !== id);
    if (add) ids.unshift(id);
    if (ids.length) field.setAttribute('aria-describedby', ids.join(' '));
    else field.removeAttribute('aria-describedby');
  }

  function show(field, message, announce) {
    const container = containerOf(field);
    const id = field.id + '-error';
    let error = document.getElementById(id);
    if (!error) {
      error = document.createElement('p');
      error.id = id;
      error.className = 'ts-field-error';
      const control = container.querySelector(':scope > .ts-field-control');
      if (control) control.after(error);
      else container.append(error);
    }
    if (announce) error.setAttribute('role', 'alert');
    else error.removeAttribute('role');
    if (error.textContent !== message) error.textContent = message;
    describedBy(field, id, true);
    field.setAttribute('aria-invalid', 'true');
    container.classList.add('is-invalid');
  }

  function clear(field) {
    const id = field.id + '-error';
    document.getElementById(id)?.remove();
    describedBy(field, id, false);
    field.removeAttribute('aria-invalid');
    containerOf(field).classList.remove('is-invalid');
  }

  function count(field) {
    const counter = document.getElementById(field.id + '-remaining');
    if (!counter) return;
    const missing = field.getAttribute('aria-invalid') === 'true' ? 0 : missingCharacters(field);
    counter.hidden = missing === 0;
    counter.textContent = missing === 1 ? counter.dataset.one : counter.dataset.many.replace('{n}', missing);
  }

  function check(field, announce) {
    const message = messageOf(field);
    if (message) show(field, message, announce);
    else clear(field);
    count(field);
    return !message;
  }

  function fieldsOf(form) {
    return [...form.elements].filter(field => field.matches(fieldSelector));
  }

  function fieldIn(target) {
    return target instanceof Element && target.matches(fieldSelector) && target.form?.matches(formSelector) ? target : null;
  }

  document.addEventListener('input', event => {
    const field = fieldIn(event.target);
    if (!field) return;
    if (field.getAttribute('aria-invalid') === 'true') check(field, false);
    else count(field);
    for (const other of fieldsOf(field.form)) {
      if (other.dataset.match === field.id && other.getAttribute('aria-invalid') === 'true') check(other, false);
    }
  }, true);

  function leave(field) {
    if (!field.isConnected || !field.value || containerOf(field).contains(document.activeElement)) return;
    check(field, true);
  }

  document.addEventListener('focusout', event => {
    const field = fieldIn(event.target) || fieldIn(event.target.closest?.('.ts-field')?.querySelector(fieldSelector));
    if (!field || !document.hasFocus()) return;
    if (pressing) waiting = field;
    else setTimeout(() => leave(field), 0);
  }, true);

  document.addEventListener('pointerdown', () => { pressing = true; }, true);

  function released() {
    pressing = false;
    const field = waiting;
    waiting = null;
    if (field) setTimeout(() => leave(field), 0);
  }

  document.addEventListener('pointerup', released, true);
  document.addEventListener('pointercancel', released, true);

  document.addEventListener('submit', event => {
    const form = event.target;
    if (!form.matches?.(formSelector)) return;
    for (const code of form.querySelectorAll('[data-otp-input]')) {
      const compact = code.value.replace(/\s+/g, '');
      const digits = compact.replace(/-/g, '');
      code.value = /^\d+$/.test(digits) ? digits : compact;
    }
    const wrong = fieldsOf(form).filter(field => !check(field, false));
    if (wrong.length === 0) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    wrong[0].focus();
  }, true);

  document.addEventListener('ts-clear-error', event => {
    const field = fieldIn(event.target);
    if (field) clear(field);
  });

  document.addEventListener('invalid', event => {
    if (fieldIn(event.target)) event.preventDefault();
  }, true);
})();
