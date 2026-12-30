(() => {
  const loaded = document.querySelector('meta[name="ts-assets"]')?.content;
  if (!loaded || typeof window.fetch !== 'function') return;
  const stamp = value => {
    const match = /^(\d+)-([0-9a-f]+)$/.exec(value || '');
    return match ? { time: Number(match[1]), hash: match[2] } : null;
  };
  const mine = stamp(loaded);
  const isNewer = served => {
    const theirs = stamp(served);
    if (!mine || !theirs || theirs.hash === mine.hash) return false;
    return mine.time > 0 && theirs.time > 0 ? theirs.time > mine.time : mine.time === 0 && theirs.time === 0;
  };
  let newer = false;
  let leaving = false;
  let writing = 0;
  const nativeFetch = window.fetch;
  window.fetch = function (...args) {
    if (leaving) return new Promise(() => {});
    const request = new URL(args[0] instanceof Request ? args[0].url : String(args[0]), location.href);
    const method = String(args[1]?.method || (args[0] instanceof Request ? args[0].method : 'GET')).toUpperCase();
    const write = method !== 'GET' && method !== 'HEAD';
    if (write) writing++;
    const done = () => { if (write) writing--; };
    return nativeFetch.apply(this, args).then(response => {
      done();
      const served = response.headers.get('x-ts-assets');
      if (!served || !isNewer(served)) return response;
      newer = true;
      if (leaving || request.origin !== location.origin || request.pathname !== '/app/_/navigate' || typed()) return response;
      const to = request.searchParams.get('to') || '';
      leaving = true;
      if (to.startsWith('/') && !to.startsWith('//')) location.assign(to);
      else location.reload();
      return new Promise(() => {});
    }, error => {
      done();
      throw error;
    });
  };

  const typed = () => {
    for (const dialog of document.querySelectorAll('dialog[open], [data-dialog-inline]')) {
      if (window.tsDialogs?.isDirty?.(dialog)) return true;
    }
    if (writing > 0 || document.querySelector('form[aria-busy="true"]')) return true;
    for (const field of document.querySelectorAll('main input, main textarea, main select, dialog[open] select, [data-dialog-inline] select')) {
      if (field.type === 'hidden' || field.type === 'search' || field.readOnly || field.disabled) continue;
      if (field instanceof HTMLSelectElement) {
        if ([...field.options].some(option => option.selected !== option.defaultSelected)) return true;
        continue;
      }
      if (field.type === 'file' ? field.files?.length > 0 : field.type === 'checkbox' || field.type === 'radio' ? field.checked !== field.defaultChecked : field.value !== field.defaultValue) return true;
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

  const idleAfter = 60000;
  const askEvery = 300000;
  const retryAfter = 120000;
  const triedKey = 'ts-assets-refreshed';
  let lastUse = Date.now();
  let lastAsked = Date.now();
  const used = () => { lastUse = Date.now(); };
  for (const event of ['pointerdown', 'pointermove', 'keydown', 'wheel', 'touchstart', 'input']) {
    window.addEventListener(event, used, { capture: true, passive: true });
  }
  const triedLately = () => {
    try { return Date.now() - Number(sessionStorage.getItem(triedKey) || 0) < retryAfter; } catch { return true; }
  };
  const busy = () => typed()
    || document.querySelector('dialog[open], [popover]:popover-open') !== null
    || String(window.getSelection?.() || '').length > 0;
  const refreshIfIdle = () => {
    if (!newer || leaving || triedLately() || busy()) return;
    if (!document.hidden && Date.now() - lastUse < idleAfter) return;
    try { sessionStorage.setItem(triedKey, String(Date.now())); } catch { return; }
    leaving = true;
    location.reload();
  };
  const ask = () => {
    if (newer || leaving || !navigator.onLine || Date.now() - lastAsked < askEvery) return;
    lastAsked = Date.now();
    window.fetch('/app/_/version', { cache: 'no-store' }).catch(() => {});
  };
  document.addEventListener('visibilitychange', () => {
    used();
    ask();
    refreshIfIdle();
  });
  setInterval(() => {
    ask();
    refreshIfIdle();
  }, 15000);
})();
