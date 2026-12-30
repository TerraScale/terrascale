(() => {
  const isUlid = (value) => /^[0-9A-HJKMNP-TV-Z]{26}$/i.test((value || '').trim());

  let activeSource = null;
  let activeUrl = '';
  let popstateAbort = null;
  let authHalted = false;
  let probeInFlight = false;
  let lastHealthyAt = null;
  let retryTimer = null;

  const clearRetryTimer = () => {
    if (retryTimer !== null) {
      clearTimeout(retryTimer);
      retryTimer = null;
    }
  };

  const stopStream = () => {
    clearRetryTimer();
    if (activeSource) {
      activeSource.close();
      activeSource = null;
      activeUrl = '';
    }
  };

  const pageRoot = () => document.getElementById('queues-page');

  const pageActive = () => Boolean(pageRoot()) && !document.hidden;

  const dialogOpen = () => Boolean(document.querySelector('#queues-page dialog[open]'));

  const hasLiveData = () => Boolean(document.querySelector('#queues-page [data-has-data="1"]'));

  const formatTime = (date) => {
    const hh = String(date.getUTCHours()).padStart(2, '0');
    const mm = String(date.getUTCMinutes()).padStart(2, '0');
    const ss = String(date.getUTCSeconds()).padStart(2, '0');
    return `${hh}:${mm}:${ss} UTC`;
  };

  const clearStaleBanner = () => {
    if (authHalted) return;
    const slot = document.getElementById('queues-stale-slot');
    if (slot) slot.replaceChildren();
  };

  const showBanner = (id, tone, title, text, buttonLabel, onClick) => {
    const slot = document.getElementById('queues-stale-slot');
    if (!slot) return;
    const existing = document.getElementById(id);
    if (existing) {
      const textEl = existing.querySelector('.ts-callout-text');
      if (textEl) textEl.textContent = text;
      return;
    }
    const callout = document.createElement('div');
    callout.id = id;
    callout.className = `ts-callout ts-callout-${tone} ts-q-stale-banner`;
    callout.setAttribute('role', 'status');

    const body = document.createElement('div');
    body.className = 'ts-callout-body';
    const strong = document.createElement('strong');
    strong.className = 'ts-callout-title';
    strong.textContent = title;
    const p = document.createElement('p');
    p.className = 'ts-callout-text';
    p.textContent = text;
    body.append(strong, p);
    callout.append(body);

    if (buttonLabel && onClick) {
      const actions = document.createElement('div');
      actions.className = 'ts-callout-actions';
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'ts-btn ts-btn-secondary ts-btn-sm btn btn-secondary btn-sm';
      btn.textContent = buttonLabel;
      btn.addEventListener('click', onClick);
      actions.append(btn);
      callout.append(actions);
    }

    slot.replaceChildren(callout);
  };

  const showStaleBanner = (message) => {
    const when = lastHealthyAt ? ` from ${formatTime(lastHealthyAt)}` : '';
    showBanner(
      'queues-stale-banner',
      'warn',
      'Live refresh paused — showing older numbers',
      message || `Could not refresh queue data. Keeping the last readings${when}.`,
      'Retry',
      () => {
        authHalted = false;
        stopStream();
        syncStream(true);
      }
    );
  };

  const isLoginRedirect = (text) =>
    /location\.(?:assign|replace)\(\s*["']\/login/i.test(text || '')
    || /href=["']\/login/i.test(text || '');

  const showAuthLostBanner = () => {
    authHalted = true;
    stopStream();
    showBanner(
      'queues-auth-lost-banner',
      'danger',
      'Session ended or access changed',
      'Your session or permissions no longer allow reading queues here.',
      'Sign in',
      () => location.assign(`/login?next=${encodeURIComponent(location.pathname + location.search)}`)
    );
  };

  const probeFailure = (streamUrl) => {
    if (probeInFlight || authHalted) return;
    probeInFlight = true;
    const fragmentUrl = streamUrl.replace('/app/_/stream/queues', '/app/_/tabs/queues');
    fetch(fragmentUrl, {
      headers: { 'Datastar-Request': 'true' },
      cache: 'no-store',
    })
      .then(async (res) => {
        if (res.status === 401 || res.status === 403 || (res.redirected && res.url.includes('/login'))) {
          showAuthLostBanner();
          return;
        }
        const body = await res.text();
        if (isLoginRedirect(body)) {
          showAuthLostBanner();
          return;
        }
        if (hasLiveData()) {
          showStaleBanner(`Refresh returned HTTP ${res.status}. Keeping previous queue readings.`);
        }
        clearRetryTimer();
        retryTimer = setTimeout(() => {
          retryTimer = null;
          if (pageActive() && !authHalted) syncStream(true);
        }, 5000);
      })
      .catch(() => {
        if (hasLiveData()) {
          showStaleBanner();
        }
        clearRetryTimer();
        retryTimer = setTimeout(() => {
          retryTimer = null;
          if (pageActive() && !authHalted) syncStream(true);
        }, 5000);
      })
      .finally(() => {
        probeInFlight = false;
      });
  };

  const findIncomingQueuesRoot = (fragment) => {
    if (fragment.id === 'queues-page') return fragment;
    return fragment.querySelector('#queues-page');
  };

  const applyPatchPayload = (detail, preserveLiveState) => {
    const lines = (detail || '').split('\n');
    let selector = '';
    let mode = 'outer';
    const chunks = [];
    for (const line of lines) {
      if (line.startsWith('selector ')) selector = line.slice(9).trim();
      else if (line.startsWith('mode ')) mode = line.slice(5).trim();
      else if (line.startsWith('elements ')) chunks.push(line.slice(9));
    }
    if (!selector || !chunks.length) return;
    const target = document.querySelector(selector);
    if (!target) return;

    const joined = chunks.join('\n');
    if (isLoginRedirect(joined)) {
      showAuthLostBanner();
      return;
    }
    const template = document.createElement('template');
    template.innerHTML = joined;
    const incoming = template.content.firstElementChild;
    if (!incoming) return;

    const incomingQueues = findIncomingQueuesRoot(incoming);
    if (!incomingQueues) {
      if (!preserveLiveState && target.id !== 'queues-page') {
        if (mode === 'inner') target.replaceChildren(...template.content.childNodes);
        else target.replaceWith(incoming);
      }
      return;
    }

    const currentQueues = pageRoot();
    if (!currentQueues) {
      if (mode === 'inner') target.replaceChildren(...template.content.childNodes);
      else target.replaceWith(incoming);
      syncSelectionUi();
      return;
    }

    const incomingNoPerm = Boolean(incomingQueues.querySelector('#queues-noperm, #queue-noperm'));
    if (incomingNoPerm) {
      authHalted = true;
      stopStream();
      currentQueues.replaceWith(incomingQueues);
      syncSelectionUi();
      return;
    }

    const incomingHasError = Boolean(incomingQueues.querySelector('#queues-error, #queue-error'));
    const incomingHasData = Boolean(incomingQueues.querySelector('[data-has-data="1"]'));
    const incomingNotFound = Boolean(incomingQueues.querySelector('#queue-error[data-status="404"]'));
    if (preserveLiveState && incomingHasError && !incomingHasData && !incomingNotFound && hasLiveData()) {
      showStaleBanner();
      return;
    }

    if (preserveLiveState) {
      const currentInspector = document.getElementById('queue-msg-inspector');
      const incomingInspector = incomingQueues.querySelector('#queue-msg-inspector');
      let restoreInspectorScroll = null;
      if (currentInspector && incomingInspector) {
        const curId = currentInspector.querySelector('.ts-q-inspector-id')?.textContent?.trim();
        const incId = incomingInspector.querySelector('.ts-q-inspector-id')?.textContent?.trim();
        if (curId && curId === incId && currentInspector.scrollTop > 0) {
          restoreInspectorScroll = currentInspector.scrollTop;
        }
      }
      const currentSettingsForm = document.getElementById('queues-settings-form');
      const incomingSettingsForm = incomingQueues.querySelector('#queues-settings-form');
      const settingsValues = [];
      let settingsDirty = false;
      if (currentSettingsForm && incomingSettingsForm) {
        currentSettingsForm.querySelectorAll('input[id]').forEach((input) => {
          const defaultVal = input.defaultValue ?? '';
          const val = input.value ?? '';
          const toggled = input.type === 'checkbox';
          if (toggled ? input.checked !== input.defaultChecked : val !== defaultVal) settingsDirty = true;
          settingsValues.push({ id: input.id, value: val, checked: toggled ? input.checked : null });
        });
      }
      const currentFilter = document.getElementById('queue-msg-filter');
      const currentSearch = document.getElementById('queues-search-input');
      const activeId = document.activeElement?.id || '';
      const filterVal = currentFilter?.value ?? '';
      const searchVal = currentSearch?.value ?? '';
      const selStart = document.activeElement?.selectionStart;
      const checkedIds = new Set(
        [...document.querySelectorAll('.ts-q-msg-check:checked')].map((cb) => cb.dataset.msgId)
      );
      const openDetails = new Set(
        [...currentQueues.querySelectorAll('details[data-preserve-attr="open"][open]')]
          .map((d) => d.id || d.className)
      );

      currentQueues.replaceWith(incomingQueues);
      if (restoreInspectorScroll !== null) {
        const nextInspector = document.getElementById('queue-msg-inspector');
        if (nextInspector) nextInspector.scrollTop = restoreInspectorScroll;
      }
      if (incomingNotFound) {
        clearStaleBanner();
        stopStream();
      } else {
        clearStaleBanner();
        lastHealthyAt = new Date();
      }

      if (settingsDirty) {
        settingsValues.forEach(({ id, value, checked }) => {
          const el = document.getElementById(id);
          if (el && checked !== null) {
            el.checked = checked;
            el.setAttribute('aria-checked', String(checked));
          } else if (el) {
            el.value = value;
          }
        });
      }

      const restoredFilter = document.getElementById('queue-msg-filter');
      if (restoredFilter && filterVal) {
        restoredFilter.value = filterVal;
        const lookupBtn = document.getElementById('queue-exact-id-btn');
        if (lookupBtn) lookupBtn.hidden = !isUlid(filterVal);
      }
      const restoredSearch = document.getElementById('queues-search-input');
      if (restoredSearch && searchVal) restoredSearch.value = searchVal;

      document.querySelectorAll('.ts-q-msg-check').forEach((cb) => {
        if (checkedIds.has(cb.dataset.msgId)) cb.checked = true;
      });
      if (openDetails.size > 0) {
        document.querySelectorAll('#queues-page details[data-preserve-attr="open"]').forEach((d) => {
          if (openDetails.has(d.id || d.className)) d.open = true;
        });
      }

      syncSelectionUi();
      if (activeId) {
        const el = document.getElementById(activeId);
        if (el && (el.tagName === 'INPUT' || el.tagName === 'SELECT' || el.tagName === 'TEXTAREA' || el.tagName === 'SEARCH')) {
          el.focus({ preventScroll: true });
          if (typeof selStart === 'number') {
            try { el.setSelectionRange(selStart, selStart); } catch {}
          }
        }
      }
    } else {
      currentQueues.replaceWith(incomingQueues);
      if (incomingHasData) {
        clearStaleBanner();
        lastHealthyAt = new Date();
      }
      syncSelectionUi();
    }
  };

  const applySseText = (text, preserveLiveState) => {
    const blocks = (text || '').split(/\r?\n\r?\n/);
    for (const block of blocks) {
      let eventName = '';
      const dataLines = [];
      for (const line of block.split(/\r?\n/)) {
        if (line.startsWith('event:')) eventName = line.slice(6).trim();
        else if (line.startsWith('data:')) dataLines.push(line.slice(5).replace(/^ /, ''));
      }
      if (eventName === 'datastar-patch-elements' && dataLines.length) {
        applyPatchPayload(dataLines.join('\n'), preserveLiveState);
      }
    }
  };

  const syncStream = (forceRestart = false) => {
    const root = pageRoot();
    if (!root || !pageActive() || authHalted) {
      stopStream();
      return;
    }
    const url = root.dataset.streamUrl || '';
    if (!url) {
      stopStream();
      return;
    }
    if (!forceRestart && activeSource && activeUrl === url && activeSource.readyState !== EventSource.CLOSED) {
      return;
    }
    stopStream();
    activeUrl = url;
    const source = new EventSource(url);
    activeSource = source;
    source.addEventListener('datastar-patch-elements', (event) => {
      if (dialogOpen() || !pageActive()) return;
      applyPatchPayload(event.data || '', true);
    });
    source.addEventListener('open', () => {
      if (!pageActive() || authHalted) return;
      probeSessionSilently(url);
    });
    source.addEventListener('error', () => {
      if (!pageActive() || authHalted) return;
      if (source.readyState === EventSource.CLOSED) {
        stopStream();
      } else if (hasLiveData()) {
        showStaleBanner();
      }
      probeFailure(url);
    });
  };

  const syncSelectionUi = () => {
    const selected = [...document.querySelectorAll('.ts-q-msg-check:checked')]
      .map((cb) => cb.dataset.msgId)
      .filter(Boolean);
    const bar = document.getElementById('queue-bulk-bar');
    const count = document.getElementById('queue-bulk-count');
    const field = document.getElementById('queue-bulk-ids');
    if (bar && count && field) {
      const nextHidden = selected.length === 0;
      const nextText = selected.length === 1 ? '1 dead letter selected' : `${selected.length} dead letters selected`;
      const nextValue = selected.join(',');
      if (bar.hidden !== nextHidden) bar.hidden = nextHidden;
      if (count.textContent !== nextText) count.textContent = nextText;
      if (field.value !== nextValue) field.value = nextValue;
    }
    const allBox = document.getElementById('queue-check-all');
    if (allBox) {
      const boxes = [...document.querySelectorAll('.ts-q-msg-check')];
      const nextChecked = boxes.length > 0 && boxes.every((cb) => cb.checked);
      if (allBox.checked !== nextChecked) allBox.checked = nextChecked;
    }
  };

  const syncDialogHelpers = () => {
    const purgeInput = document.getElementById('queue-purge-confirm-input');
    const purgeSubmit = document.getElementById('queue-purge-submit');
    const purgeHint = document.getElementById('queue-purge-hint');
    const purgeExpected = document.getElementById('queue-purge-expected');
    if (purgeInput && purgeSubmit && purgeExpected) {
      const expected = purgeExpected.value || '';
      const ok = purgeInput.value.trim() === expected && expected.length > 0;
      purgeSubmit.disabled = !ok;
      if (purgeHint) purgeHint.textContent = ok ? '' : `Type ${expected} to confirm.`;
    }
    const delInput = document.getElementById('queue-delete-confirm-input');
    const delForce = document.getElementById('queue-delete-force');
    const delSubmit = document.getElementById('queue-delete-submit');
    const delHint = document.getElementById('queue-delete-hint');
    const delExpected = document.getElementById('queue-delete-expected');
    const delCount = document.getElementById('queue-delete-total');
    if (delInput && delSubmit && delExpected && delCount) {
      const expected = delExpected.value || '';
      const total = Number(delCount.value || '0');
      const forceOk = total === 0 || Boolean(delForce?.checked);
      const nameOk = delInput.value.trim() === expected && expected.length > 0;
      delSubmit.disabled = !(forceOk && nameOk);
      if (delHint) {
        delHint.textContent = !forceOk
          ? 'Check force delete to remove a non-empty queue.'
          : !nameOk ? `Type ${expected} to confirm.` : '';
      }
    }
  };

  const fetchRouteFromLocation = () => {
    const root = pageRoot();
    if (!root || !pageActive()) return;
    const params = new URLSearchParams(location.search);
    if (!params.get('projectId')) return;
    if (popstateAbort) popstateAbort.abort();
    popstateAbort = new AbortController();
    const next = new URL('/app/_/tabs/queues', location.origin);
    ['projectId', 'db', 'queue', 'tab', 'state', 'message', 'range', 'q', 'sort', 'cursor'].forEach((k) => {
      const v = params.get(k);
      if (v) next.searchParams.set(k, v);
    });
    fetch(next.toString(), {
      headers: { 'Datastar-Request': 'true' },
      signal: popstateAbort.signal,
    })
      .then((res) => {
        if (res.status === 401 || res.status === 403) {
          showAuthLostBanner();
          return '';
        }
        return res.ok ? res.text() : '';
      })
      .then((text) => {
        if (text) applySseText(text, false);
        const liveRoot = pageRoot();
        if (liveRoot) {
          const streamNext = new URL('/app/_/stream/queues', location.origin);
          ['projectId', 'db', 'queue', 'tab', 'state', 'message', 'range', 'q', 'sort', 'cursor'].forEach((k) => {
            const v = params.get(k);
            if (v) streamNext.searchParams.set(k, v);
          });
          liveRoot.setAttribute('data-stream-url', streamNext.pathname + streamNext.search);
        }
        syncStream(true);
      })
      .catch(() => {});
  };

  const setSelectOrValue = (id, value) => {
    const el = document.getElementById(id);
    if (el && value) el.value = value;
  };

  const probeSessionSilently = (streamUrl) => {
    const fragmentUrl = streamUrl.replace('/app/_/stream/queues', '/app/_/tabs/queues');
    fetch(fragmentUrl, {
      headers: { 'Datastar-Request': 'true' },
      cache: 'no-store',
    })
      .then(async (res) => {
        if (res.status === 401 || res.status === 403 || (res.redirected && res.url.includes('/login'))) {
          showAuthLostBanner();
          return;
        }
        if (isLoginRedirect(await res.text())) {
          showAuthLostBanner();
        }
      })
      .catch(() => {});
  };

  document.addEventListener('submit', (event) => {
    const form = event.target;
    if (!(form instanceof HTMLFormElement)) return;
    const filterInput = form.querySelector('#queue-msg-filter');
    if (!(filterInput instanceof HTMLInputElement)) return;
    const val = filterInput.value.trim();
    if (!val || !isUlid(val)) {
      event.preventDefault();
    }
  });

  document.addEventListener('change', (event) => {
    const target = event.target;
    if (target instanceof HTMLSelectElement && target.hasAttribute('data-q-autosubmit')) {
      target.form?.requestSubmit();
      return;
    }
    if (!(target instanceof HTMLInputElement)) return;
    if (target.id === 'queue-check-all') {
      document.querySelectorAll('.ts-q-msg-check').forEach((cb) => { cb.checked = target.checked; });
      syncSelectionUi();
    } else if (target.classList.contains('ts-q-msg-check')) {
      syncSelectionUi();
    } else if (target.id === 'queue-delete-force') {
      syncDialogHelpers();
    }
  });

  document.addEventListener('input', (event) => {
    const target = event.target;
    if (!(target instanceof HTMLInputElement)) return;
    if (target.id === 'queue-purge-confirm-input' || target.id === 'queue-delete-confirm-input') {
      syncDialogHelpers();
    } else if (target.id === 'queue-msg-filter') {
      const val = target.value.trim();
      const lookupBtn = document.getElementById('queue-exact-id-btn');
      if (lookupBtn) lookupBtn.hidden = !isUlid(val);
    }
  });

  document.addEventListener('click', (event) => {
    const target = event.target instanceof Element ? event.target : null;
    if (!target) return;
    if (target.closest('#queue-bulk-clear')) {
      document.querySelectorAll('.ts-q-msg-check').forEach((cb) => { cb.checked = false; });
      syncSelectionUi();
      return;
    }
    const sendBtn = target.closest('[data-queue-send-open], [data-queue-send-db]');
    if (sendBtn) {
      setSelectOrValue('queue-send-db', sendBtn.dataset.queueSendDb || '');
      const nameInput = document.getElementById('queue-send-name');
      if (nameInput && sendBtn.dataset.queueSendOpen) {
        nameInput.value = sendBtn.dataset.queueSendOpen;
      }
      return;
    }
    const purgeBtn = target.closest('[data-queue-purge-open]');
    if (purgeBtn) {
      const qDb = purgeBtn.dataset.queuePurgeDb || '';
      const qName = purgeBtn.dataset.queuePurgeQueue || '';
      const qState = purgeBtn.dataset.queuePurgeState || 'dead';
      const qCount = purgeBtn.dataset.queuePurgeCount || '0';
      setSelectOrValue('queue-purge-db', qDb);
      setSelectOrValue('queue-purge-queue', qName);
      setSelectOrValue('queue-purge-state', qState);
      setSelectOrValue('queue-purge-expected', qName);
      const targetEl = document.getElementById('queue-purge-target');
      const codeEl = document.getElementById('queue-purge-code');
      const msgEl = document.getElementById('queue-purge-msg');
      const titleEl = document.getElementById('queues-purge-modal-title');
      const confirmEl = document.getElementById('queue-purge-confirm-input');
      if (targetEl) targetEl.textContent = qDb ? `${qDb} / ${qName}` : qName;
      if (codeEl) codeEl.textContent = qName;
      if (msgEl) {
        msgEl.textContent = `This permanently removes ${qCount} ${qState} ${qCount === '1' ? 'message' : 'messages'} from ${qName}. This cannot be undone.`;
      }
      if (titleEl) titleEl.textContent = `Purge ${qState} messages?`;
      if (confirmEl) confirmEl.value = '';
      syncDialogHelpers();
      return;
    }
    const replayAllBtn = target.closest('[data-queue-replay-all-open]');
    if (replayAllBtn) {
      const qDb = replayAllBtn.dataset.queueReplayAllDb || '';
      const qName = replayAllBtn.dataset.queueReplayAllQueue || '';
      const qCount = replayAllBtn.dataset.queueReplayAllCount || '0';
      setSelectOrValue('queue-replay-all-db', qDb);
      setSelectOrValue('queue-replay-all-queue', qName);
      const targetEl = document.getElementById('queue-replay-all-target');
      const msgEl = document.getElementById('queue-replay-all-msg');
      if (targetEl) targetEl.textContent = qDb ? `${qDb} / ${qName}` : qName;
      if (msgEl) {
        msgEl.textContent = `Move all ${qCount} dead ${qCount === '1' ? 'message' : 'messages'} back to ready in ${qName}?`;
      }
      return;
    }
    const delBtn = target.closest('[data-queue-delete-open]');
    if (delBtn) {
      const qDb = delBtn.dataset.queueDeleteDb || '';
      const qName = delBtn.dataset.queueDeleteQueue || '';
      const total = Number(delBtn.dataset.queueDeleteTotal || '0');
      setSelectOrValue('queue-delete-db', qDb);
      setSelectOrValue('queue-delete-queue', qName);
      setSelectOrValue('queue-delete-expected', qName);
      const totalEl = document.getElementById('queue-delete-total');
      if (totalEl) totalEl.value = String(total);
      const targetEl = document.getElementById('queue-delete-target');
      const codeEl = document.getElementById('queue-delete-code');
      const confirmEl = document.getElementById('queue-delete-confirm-input');
      if (targetEl) targetEl.textContent = qDb ? `${qDb} / ${qName}` : qName;
      if (codeEl) codeEl.textContent = qName;
      if (confirmEl) confirmEl.value = '';
      const forceBox = document.getElementById('queue-delete-force-box');
      const forceCheck = document.getElementById('queue-delete-force');
      if (forceCheck) forceCheck.checked = false;
      if (forceBox) forceBox.hidden = total === 0;
      const msg = document.getElementById('queue-delete-msg');
      if (msg) {
        msg.textContent = total > 0
          ? `${qName} still has ${total.toLocaleString('en-US')} messages. Check force delete to remove the queue and drop them permanently.`
          : `${qName} is empty. Deleting it removes its settings and frees the name.`;
      }
      syncDialogHelpers();
    }
  });

  document.addEventListener('visibilitychange', () => syncStream(false));
  window.addEventListener('pagehide', stopStream);
  window.addEventListener('popstate', fetchRouteFromLocation);

  let syncQueued = false;
  let lastSessionProbe = 0;
  const sessionCheckTimer = setInterval(() => {
    if (!pageActive() || authHalted || !activeUrl) return;
    const now = Date.now();
    if (now - lastSessionProbe < 5000) return;
    lastSessionProbe = now;
    probeSessionSilently(activeUrl);
  }, 5000);
  window.addEventListener('pagehide', () => clearInterval(sessionCheckTimer));
  new MutationObserver(() => {
    if (syncQueued) return;
    syncQueued = true;
    queueMicrotask(() => {
      syncQueued = false;
      if (!pageRoot()) {
        authHalted = false;
        lastHealthyAt = null;
        stopStream();
        return;
      }
      if (authHalted) {
        if (!document.getElementById('queues-auth-lost-banner')) {
          showAuthLostBanner();
        }
        return;
      }
      if (hasLiveData() && !lastHealthyAt) lastHealthyAt = new Date();
      syncStream(false);
      syncSelectionUi();
    });
  }).observe(document.documentElement, {
    childList: true,
    subtree: true,
    attributes: true,
    attributeFilter: ['data-stream-url'],
  });

  if (hasLiveData()) lastHealthyAt = new Date();
  syncStream(false);
})();
