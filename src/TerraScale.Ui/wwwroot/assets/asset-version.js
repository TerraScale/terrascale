(() => {
  const loaded = document.querySelector('meta[name="ts-assets"]')?.content;
  if (!loaded || typeof window.fetch !== 'function') return;
  let newer = false;
  let leaving = false;
  const nativeFetch = window.fetch;
  window.fetch = function (...args) {
    if (leaving) return new Promise(() => {});
    const request = new URL(args[0] instanceof Request ? args[0].url : String(args[0]), location.href);
    return nativeFetch.apply(this, args).then(response => {
      const served = response.headers.get('x-ts-assets');
      if (!served || served === loaded) return response;
      newer = true;
      if (leaving || request.origin !== location.origin || request.pathname !== '/app/_/navigate' || typed()) return response;
      const to = request.searchParams.get('to') || '';
      leaving = true;
      if (to.startsWith('/') && !to.startsWith('//')) location.assign(to);
      else location.reload();
      return new Promise(() => {});
    });
  };

  const typed = () => {
    for (const dialog of document.querySelectorAll('dialog[open], [data-dialog-inline]')) {
      if (window.tsDialogs?.isDirty?.(dialog)) return true;
    }
    for (const field of document.querySelectorAll('main input, main textarea')) {
      if (field.type === 'hidden' || field.type === 'search' || field.readOnly || field.disabled) continue;
      if (field.type === 'checkbox' || field.type === 'radio' ? field.checked !== field.defaultChecked : field.value !== field.defaultValue) return true;
    }
    return false;
  };

  const nativePush = history.pushState;
  history.pushState = function (state, title, url) {
    if (newer && !leaving && url != null && !typed()) {
      const target = new URL(String(url), location.href);
      if (target.origin === location.origin) {
        leaving = true;
        location.assign(target.href);
        return undefined;
      }
    }
    return nativePush.apply(this, arguments);
  };

  window.addEventListener('popstate', () => {
    if (!newer || leaving || typed()) return;
    leaving = true;
    location.reload();
  }, true);
})();
