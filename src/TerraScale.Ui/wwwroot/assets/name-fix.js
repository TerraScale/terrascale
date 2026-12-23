(function () {
  const rule = /^\[a-z\]\[a-z0-9_\]\{0,(\d+)\}$/;

  function limitOf(field) {
    if (!(field instanceof HTMLInputElement)) return 0;
    const match = rule.exec(field.getAttribute('pattern') || '');
    return match ? Number(match[1]) + 1 : 0;
  }

  function suggest(value, limit) {
    let text = value.normalize('NFKD').replace(/[\u0300-\u036f]/g, '').toLowerCase()
      .replace(/[^a-z0-9_]+/g, '_').replace(/_+/g, '_').replace(/^_|_$/g, '');
    const lead = /^[^a-z]+/.exec(text);
    if (lead) {
      const rest = text.slice(lead[0].length).replace(/^_+/, '');
      const moved = lead[0].replace(/^_+|_+$/g, '');
      text = rest ? (moved ? rest + '_' + moved : rest) : (moved ? 'name_' + moved : '');
    }
    return text.slice(0, limit).replace(/_+$/, '');
  }

  function buttonOf(field) {
    return field.id ? document.getElementById(field.id + '-name-fix') : null;
  }

  function hide(field) {
    buttonOf(field)?.remove();
  }

  function show(field, name) {
    const container = field.closest('.ts-field');
    if (!container) return;
    if (!field.id) field.id = 'ts-name-' + Math.random().toString(36).slice(2, 9);
    let button = buttonOf(field);
    if (!button) {
      button = document.createElement('button');
      button.type = 'button';
      button.id = field.id + '-name-fix';
      button.className = 'ts-btn ts-btn-ghost ts-btn-sm ts-name-fix';
      button.addEventListener('click', () => {
        field.value = button.dataset.name;
        field.setCustomValidity('');
        hide(field);
        field.dispatchEvent(new Event('input', { bubbles: true }));
        field.dispatchEvent(new Event('change', { bubbles: true }));
        window.tsDialogs?.touch(field);
        field.focus();
      });
      const hint = container.querySelector(':scope > .ts-hint');
      if (hint) hint.before(button);
      else container.append(button);
    }
    button.dataset.name = name;
    const code = document.createElement('code');
    code.textContent = name;
    button.replaceChildren('Use ', code);
  }

  function tidy(field) {
    const value = field.value;
    const tidied = value.replace(/[A-Z]/g, c => c.toLowerCase()).replace(/[ -]/g, '_');
    if (tidied === value) return false;
    const start = field.selectionStart;
    const end = field.selectionEnd;
    field.value = tidied;
    if (start !== null && end !== null) field.setSelectionRange(start, end);
    return true;
  }

  function refresh(field, limit) {
    const value = field.value;
    const fits = new RegExp('^(?:' + field.getAttribute('pattern') + ')$').test(value);
    if (!value || fits) {
      hide(field);
      return;
    }
    const name = suggest(value, limit);
    if (name && name !== value) show(field, name);
    else hide(field);
  }

  document.addEventListener('input', e => {
    const field = e.target;
    const limit = limitOf(field);
    if (!limit) return;
    if (!e.isComposing) tidy(field);
    refresh(field, limit);
  }, true);

  document.addEventListener('compositionend', e => {
    const field = e.target;
    const limit = limitOf(field);
    if (!limit) return;
    if (tidy(field)) field.dispatchEvent(new Event('input', { bubbles: true }));
  }, true);
})();
