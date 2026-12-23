(function () {
  const coverDelay = { page: 120, section: 500 };
  const slowDelay = 8000;
  let current = null;

  const main = () => document.querySelector('#ts-main:not([hidden])') || document.getElementById('ts-main-leaving') || document.getElementById('ts-main');
  const panel = shell => shell?.querySelector(':scope > .ts-nav-state');

  function clearTimers(navigation) {
    clearTimeout(navigation?.cover);
    clearTimeout(navigation?.slow);
  }

  function describe(shell, target) {
    const key = decodeURIComponent(new URL(target, location.href).pathname.split('/')[2] || 'overview').toLowerCase();
    const labels = JSON.parse(panel(shell)?.dataset.tabs || '{}');
    return labels[key] ? { key, label: labels[key] } : null;
  }

  function show(shell, state) {
    if (!shell) return;
    if (current && current.top === undefined) current.top = window.scrollY;
    shell.dataset.nav = state;
    window.scrollTo(0, 0);
  }

  function reasonFor(status) {
    if (!status && !navigator.onLine) return 'Your device is offline. Connect to the internet, and this page loads again by itself.';
    if (status === 401) return 'You are signed out. Select Retry to sign in again.';
    if (status === 403) return 'Your account does not have access to this page. Ask the project owner for access, then select Retry.';
    if (status === 404) return 'The project or item was not found. It may have been deleted, or you may not have access to it.';
    if (status === 429) return 'Too many requests were sent in a short time. Wait a few seconds, then select Retry.';
    if (status >= 500) return 'The server had a problem and could not answer. Your data was not changed. Wait a moment, then select Retry.';
    if (status >= 400) return 'The server did not accept the request. Select Retry, or choose another page from the menu.';
    return 'The console could not reach the server. Check your connection, then select Retry.';
  }

  function start(el, target, kind) {
    clearTimers(current);
    const shell = main();
    const tab = describe(shell, target);
    const retrying = shell?.dataset.nav === 'failed';
    current = { el, kind, retrying, state: 'loading' };
    const navigation = current;
    if (!shell || !tab) return tab?.key;
    const view = panel(shell);
    view.querySelectorAll('[data-nav-title]').forEach(title => { title.textContent = tab.label; });
    view.querySelector('[data-nav-slow]').hidden = true;
    const heading = shell.querySelector('.workspace-title');
    if (heading) heading.textContent = tab.label;
    if (kind === 'page') document.title = tab.label + ' · TerraScale Console';
    const cover = () => { if (current === navigation && navigation.state === 'loading') show(main(), 'loading'); };
    if (shell.dataset.nav) cover();
    else if (coverDelay[kind]) navigation.cover = setTimeout(cover, coverDelay[kind]);
    navigation.slow = setTimeout(() => {
      if (current !== navigation || navigation.state !== 'loading') return;
      cover();
      const note = panel(main())?.querySelector('[data-nav-slow]');
      if (note) note.hidden = false;
    }, slowDelay);
    return tab.key;
  }

  function fail(status) {
    clearTimers(current);
    current.state = 'failed';
    current.offline = !status && !navigator.onLine;
    const shell = main();
    const view = panel(shell);
    if (!view) return;
    const active = document.activeElement;
    const lost = !active || active === document.body || !!active.closest('#ts-workspace-body, .ts-nav-state');
    view.querySelector('[data-nav-reason]').textContent = reasonFor(status);
    show(shell, 'failed');
    if (lost) view.querySelector('#ts-nav-failed-title').focus({ preventScroll: true });
  }

  function track(detail) {
    if (!current || current.state !== 'loading') return '';
    if (detail.type === 'finished' && detail.el === current.el) current.answered = true;
    const failure = detail.type === 'error' || detail.type === 'retries-failed' || detail.type === 'retrying' && !navigator.onLine;
    if (!failure) return '';
    if (detail.el !== current.el) return detail.el?.classList?.contains('live-region-link') ? 'pending' : '';
    if (detail.type === 'retrying') setTimeout(controller => controller?.abort(), 0, window.__tsNav);
    fail(Number(detail.argsRaw?.status) || 0);
    return 'failed';
  }

  const waiting = () => current?.state === 'loading' && !current.answered;

  function settle() {
    if (!current || current.state !== 'loading') return;
    const navigation = current;
    clearTimers(navigation);
    current = null;
    const shells = document.querySelectorAll('.workspace[data-nav]');
    shells.forEach(shell => shell.removeAttribute('data-nav'));
    if (shells.length && navigation.kind !== 'page' && navigation.top) window.scrollTo(0, navigation.top);
    if (navigation.retrying && document.activeElement === document.body) document.getElementById('ts-main')?.focus({ preventScroll: true });
  }

  window.addEventListener('online', () => {
    if (current?.state === 'failed' && current.offline) panel(main())?.querySelector('[data-nav-retry]')?.click();
  });

  window.tsNavigation = { start, track, waiting, settle };
})();
