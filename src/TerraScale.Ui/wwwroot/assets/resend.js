(function () {
  for (const button of document.querySelectorAll('[data-resend-wait]')) {
    const wait = Number(button.dataset.resendWait);
    const key = button.dataset.resendKey && 'ts_resend:' + button.dataset.resendKey;
    let readyAt = Date.now() + wait * 1000;
    try {
      if (key && wait > 0) sessionStorage.setItem(key, String(readyAt));
      else if (key) readyAt = Number(sessionStorage.getItem(key)) || 0;
    } catch {}
    const label = button.dataset.resendLabel;
    let timer = 0;

    function update() {
      clearTimeout(timer);
      const left = Math.ceil((readyAt - Date.now()) / 1000);
      button.disabled = left > 0;
      button.textContent = left > 0 ? label + ' in ' + left + (left === 1 ? ' second' : ' seconds') : label;
      if (left > 0) timer = setTimeout(update, 1000);
    }

    button.form.addEventListener('submit', event => {
      if (button.getAttribute('aria-busy') === 'true') {
        event.preventDefault();
        return;
      }
      button.setAttribute('aria-busy', 'true');
      button.classList.add('is-loading');
    });
    window.addEventListener('pageshow', event => {
      if (!event.persisted) return;
      button.removeAttribute('aria-busy');
      button.classList.remove('is-loading');
      update();
    });
    update();
  }
})();
