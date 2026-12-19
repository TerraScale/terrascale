(function () {
  if (window.__tsBillingUsageInit) return;
  window.__tsBillingUsageInit = true;

  var state = window.__tsBuState || (window.__tsBuState = {
    rail: null,
    usageScope: null,
    estimatorDirty: false,
    estimator: null,
    lastOpener: null
  });

  var PROVIDER_LABELS = {
    stripe: 'Stripe',
    polar: 'Polar',
    infinitepay: 'InfinitePay',
    mercadopago: 'Mercado Pago'
  };

  var CADENCE_NOTES = {
    stripe: 'Monthly recurring \u00b7 card billing',
    polar: 'Monthly recurring \u00b7 global tax-inclusive checkout',
    infinitepay: '30-day prepaid Pix pass \u00b7 no auto-renewal',
    mercadopago: '30-day prepaid pass \u00b7 Pix or card \u00b7 no auto-renewal'
  };

  var DUE_NOTES = {
    stripe: 'Billed monthly via Stripe. Cancel anytime in the billing portal.',
    polar: 'Billed monthly via Polar. Tax-inclusive global checkout.',
    infinitepay: 'One-time 30-day prepaid Pix pass. Does not auto-renew.',
    mercadopago: 'One-time 30-day prepaid pass via Pix or card. Does not auto-renew.'
  };

  var PLAN_RANK = {
    free: 0,
    hobby: 1,
    pro: 2,
    scale: 3,
    enterprise: 4
  };

  var PLAN_TITLES = {
    free: 'Free',
    hobby: 'Hobby',
    pro: 'Pro',
    scale: 'Scale',
    enterprise: 'Enterprise'
  };

  var DEFAULT_CATALOG = {
    free: {
      slug: 'free',
      name: 'Free',
      priceDollars: 0,
      opsMillions: 3,
      storageGiB: 5,
      projects: 1,
      regions: 1,
      extraOpsDollars: 0,
      extraStorageDollars: 0,
      maxOpsMillions: 3,
      maxStorageGiB: 5
    },
    hobby: {
      slug: 'hobby',
      name: 'Hobby',
      priceDollars: 3,
      opsMillions: 10,
      storageGiB: 10,
      projects: 4,
      regions: 1,
      extraOpsDollars: 0,
      extraStorageDollars: 0,
      maxOpsMillions: 10,
      maxStorageGiB: 10
    },
    pro: {
      slug: 'pro',
      name: 'Pro',
      priceDollars: 29,
      opsMillions: 100,
      storageGiB: 50,
      projects: 20,
      regions: 3,
      extraOpsDollars: 0.75,
      extraStorageDollars: 1,
      maxOpsMillions: 500,
      maxStorageGiB: 500
    },
    enterprise: {
      slug: 'enterprise',
      name: 'Enterprise',
      priceDollars: 999,
      opsMillions: Infinity,
      storageGiB: Infinity,
      projects: Infinity,
      regions: Infinity,
      extraOpsDollars: 0,
      extraStorageDollars: 0,
      maxOpsMillions: Infinity,
      maxStorageGiB: Infinity
    }
  };

  var lastUsageUrl = '';
  var lastUpgradeNavKey = '';
  let pendingDialogSubmit = false;
  var tabObserver = null;
  var toastObserver = null;
  var morphRaf = 0;

  function providerDisplayName(id, el) {
    if (el) {
      var explicit = el.getAttribute('data-provider-label') || el.getAttribute('data-label') || el.getAttribute('data-name');
      if (explicit) return explicit;
    }
    var key = (id || '').toLowerCase();
    if (PROVIDER_LABELS[key]) return PROVIDER_LABELS[key];
    return key ? key.charAt(0).toUpperCase() + key.slice(1) : 'Checkout';
  }

  function formatNumber(n) {
    if (!isFinite(n)) return '0';
    var rounded = Math.round(n * 100) / 100;
    if (Math.abs(rounded - Math.round(rounded)) < 0.001) {
      return Math.round(rounded).toLocaleString('en-US');
    }
    return rounded.toLocaleString('en-US', { maximumFractionDigits: 2 });
  }

  function formatUsd(amount) {
    if (!isFinite(amount)) return '$0';
    var rounded = Math.round(amount * 100) / 100;
    if (Math.abs(rounded - Math.round(rounded)) < 0.001) {
      return '$' + Math.round(rounded).toLocaleString('en-US');
    }
    return '$' + rounded.toFixed(2);
  }

  function formatUsdFixed(amount) {
    if (!isFinite(amount)) return '$0.00';
    return '$' + (Math.round(amount * 100) / 100).toFixed(2);
  }

  function formatOpsMillions(millions) {
    if (!isFinite(millions) || millions <= 0) return '0 / mo';
    if (millions < 1) return Math.round(millions * 1000).toLocaleString('en-US') + 'K / mo';
    return formatNumber(millions) + 'M / mo';
  }

  function activeRailProvider() {
    var btn = document.querySelector('[data-bu-rail-pick].is-active, [data-bu-rail-pick][aria-pressed="true"]');
    return btn ? (btn.getAttribute('data-bu-rail-pick') || '').trim() : '';
  }

  function isRailSupported(el, railId) {
    var raw = el.getAttribute('data-supported-rails');
    if (raw === null) {
      var td = el.closest ? el.closest('td') : null;
      var peer = td ? td.querySelector('[data-bu-price-cell][data-supported-rails]') : null;
      if (peer) raw = peer.getAttribute('data-supported-rails');
    }
    if (raw === null) {
      return el.hasAttribute('data-price-' + railId) || el.hasAttribute('data-cadence-' + railId);
    }
    var trimmed = raw.trim();
    if (trimmed === '') return false;
    return trimmed.split(/[\s,]+/).indexOf(railId) !== -1;
  }

  function applyPriceCellForRail(cell, railId, btnNote, matchedBtn) {
    var supported = isRailSupported(cell, railId);
    var priceTarget = cell.querySelector('.ts-bu-plan-price, [data-bu-price-value]') || cell;
    var priceVal;
    if (supported) {
      priceVal = cell.getAttribute('data-price-' + railId);
      if (priceVal === null || priceVal === '') priceVal = cell.getAttribute('data-default-price');
      if (priceVal === null || priceVal === '') priceVal = cell.getAttribute('data-usd');
    } else {
      priceVal = cell.getAttribute('data-default-price');
      if (priceVal === null || priceVal === '') priceVal = cell.getAttribute('data-usd');
    }
    if (priceVal !== null && priceVal !== '') {
      priceTarget.textContent = priceVal;
    }

    var td = cell.closest ? cell.closest('td') : null;
    var cadenceTarget = cell.querySelector('[data-bu-cadence-note], .ts-bu-plan-cadence')
      || (td ? td.querySelector('[data-bu-cadence-note], .ts-bu-plan-cadence') : null);
    if (cadenceTarget && cadenceTarget !== cell) {
      applyCadenceForRail(cadenceTarget, railId, btnNote, supported, cell, matchedBtn);
    }
  }

  function applyCadenceForRail(el, railId, btnNote, supportedOverride, peerCell, matchedBtn) {
    var supported = typeof supportedOverride === 'boolean' ? supportedOverride : isRailSupported(el, railId);
    var val;
    if (supported) {
      val = el.getAttribute('data-cadence-' + railId)
        || (peerCell ? peerCell.getAttribute('data-cadence-' + railId) : null)
        || el.getAttribute('data-note-' + railId)
        || el.getAttribute('data-default-cadence')
        || (peerCell ? peerCell.getAttribute('data-default-cadence') : null)
        || el.getAttribute('data-default')
        || btnNote
        || CADENCE_NOTES[railId]
        || '';
    } else {
      val = (railId ? 'Not available on ' + providerDisplayName(railId, matchedBtn) : '')
        || el.getAttribute('data-default-cadence')
        || (peerCell ? peerCell.getAttribute('data-default-cadence') : null)
        || el.getAttribute('data-default')
        || '';
    }
    if (val) el.textContent = val;
  }

  function applyRailSelection(railId) {
    var provider = (railId || '').trim();
    if (!provider) return;

    var buttons = Array.prototype.slice.call(document.querySelectorAll('[data-bu-rail-pick]'));
    var matchedBtn = buttons.find(function (item) {
      return (item.getAttribute('data-bu-rail-pick') || '').trim() === provider;
    });
    if (!matchedBtn) return;

    var bar = matchedBtn.closest('.ts-bu-rail-bar') || document;
    bar.querySelectorAll('[data-bu-rail-pick]').forEach(function (item) {
      var active = item === matchedBtn;
      item.classList.toggle('is-active', active);
      if (item.hasAttribute('aria-pressed')) item.setAttribute('aria-pressed', active ? 'true' : 'false');
    });

    var plansRoot = matchedBtn.closest('#billing-plans') || document.getElementById('billing-plans') || document;
    plansRoot.querySelectorAll('select[name="provider"]').forEach(function (select) {
      var hasOpt = Array.prototype.some.call(select.options, function (opt) { return opt.value === provider; });
      if (hasOpt) select.value = provider;
    });
    document.querySelectorAll('#billing-upgrade-dialog select[id^="billing-provider-"]').forEach(function (select) {
      var hasOpt = Array.prototype.some.call(select.options, function (opt) { return opt.value === provider; });
      if (hasOpt) select.value = provider;
    });

    var btnNote = matchedBtn.getAttribute('data-cadence-note') || matchedBtn.getAttribute('data-cadence') || '';
    var updatedCadence = new Set();

    plansRoot.querySelectorAll('[data-bu-price-cell]').forEach(function (cell) {
      applyPriceCellForRail(cell, provider, btnNote, matchedBtn);
      var td = cell.closest ? cell.closest('td') : null;
      var cadenceEl = cell.querySelector('[data-bu-cadence-note], .ts-bu-plan-cadence')
        || (td ? td.querySelector('[data-bu-cadence-note], .ts-bu-plan-cadence') : null);
      if (cadenceEl) updatedCadence.add(cadenceEl);
    });

    var cadenceTargets = plansRoot.querySelectorAll('[data-bu-cadence-note]');
    cadenceTargets.forEach(function (el) {
      if (updatedCadence.has(el)) return;
      applyCadenceForRail(el, provider, btnNote, undefined, null, matchedBtn);
    });
    if (cadenceTargets.length === 0) {
      document.querySelectorAll('[data-bu-cadence-note]').forEach(function (el) {
        if (updatedCadence.has(el)) return;
        applyCadenceForRail(el, provider, btnNote, undefined, null, matchedBtn);
      });
    }
  }

  function handleRailPick(btn) {
    var provider = (btn.getAttribute('data-bu-rail-pick') || '').trim();
    if (!provider) return;
    state.rail = provider;
    applyRailSelection(provider);
  }

  function getDialogErrorEl(dialog, createIfMissing) {
    if (!dialog) return null;
    var el = dialog.querySelector('[data-drawer-error]');
    if (el || !createIfMissing) return el;
    el = document.createElement('div');
    el.className = 'ts-drawer-error';
    el.setAttribute('data-drawer-error', '');
    el.setAttribute('role', 'alert');
    el.hidden = true;
    var head = dialog.querySelector('.ts-bu-upgrade-head');
    if (head && head.parentNode) {
      head.parentNode.insertBefore(el, head.nextSibling);
    } else {
      var form = dialog.querySelector('form') || dialog;
      form.insertBefore(el, form.firstChild);
    }
    return el;
  }

  function clearDialogError(dialog) {
    var errEl = getDialogErrorEl(dialog, false);
    if (!errEl) return;
    errEl.hidden = true;
    errEl.textContent = '';
  }

  function showDialogError(dialog, message) {
    if (!dialog || !dialog.open || !message) return;
    var errEl = getDialogErrorEl(dialog, true);
    if (!errEl) return;
    errEl.textContent = message;
    errEl.hidden = false;
  }

  function fetchErrorMessage(status) {
    var code = Number(status || 0);
    if (code === 403) return 'Reload the page and check your access before trying again.';
    if (code === 413) return 'Reduce the size of your request and try again.';
    if (code === 401) return 'Your session has expired. Sign in again to continue.';
    if (code >= 500) return 'Something went wrong starting checkout. Try again in a moment.';
    if (code >= 400) return 'Check your selection and try again.';
    return 'The console could not reach the server. Check your connection and try again.';
  }

  function syncUpgradeDialog(dialog) {
    if (!dialog) return;

    var tiers = Array.prototype.slice.call(dialog.querySelectorAll('[data-bu-modal-tier]'));
    if (tiers.length === 0) return;

    var activeTier = tiers.find(function (t) { return t.classList.contains('is-active') && !t.disabled; })
      || tiers.find(function (t) { return !t.disabled; })
      || tiers[0];

    tiers.forEach(function (t) {
      var active = t === activeTier;
      t.classList.toggle('is-active', active);
      if (t.hasAttribute('aria-pressed')) t.setAttribute('aria-pressed', active ? 'true' : 'false');
    });

    var planSlug = (activeTier.getAttribute('data-bu-modal-tier') || activeTier.getAttribute('data-plan') || '').trim();

    var providers = Array.prototype.slice.call(dialog.querySelectorAll('[data-bu-modal-provider]'));
    providers.forEach(function (opt) {
      var wrap = opt.closest('.ts-bu-provider-option') || opt;
      var hasPlansAttr = opt.hasAttribute('data-plans') || wrap.hasAttribute('data-plans');
      var plansAttr = opt.hasAttribute('data-plans') ? opt.getAttribute('data-plans') : wrap.getAttribute('data-plans');
      var supported = true;
      if (hasPlansAttr) {
        var trimmedPlans = (plansAttr || '').trim();
        if (trimmedPlans === '') {
          supported = false;
        } else {
          supported = trimmedPlans.split(/[\s,]+/).indexOf(planSlug) !== -1;
        }
      }
      wrap.hidden = !supported;
      if (opt !== wrap) opt.hidden = !supported;
      if ('disabled' in opt) opt.disabled = !supported;
      var radio = opt.type === 'radio' ? opt : opt.querySelector('input[type="radio"]');
      if (radio) radio.disabled = !supported;

      var perPlanPrice = opt.getAttribute('data-price-' + planSlug) || wrap.getAttribute('data-price-' + planSlug);
      var priceTarget = wrap.querySelector('[data-bu-provider-price]');
      if (priceTarget && perPlanPrice !== null && perPlanPrice !== '') {
        priceTarget.textContent = perPlanPrice;
      }
    });

    var visibleProviders = providers.filter(function (p) {
      var wrap = p.closest('.ts-bu-provider-option') || p;
      return !wrap.hidden && !p.hidden && !p.disabled;
    });
    var activeProv = visibleProviders.find(function (p) {
      var wrap = p.closest('.ts-bu-provider-option') || p;
      return p.classList.contains('is-active') || wrap.classList.contains('is-active') || p.checked === true;
    })
      || visibleProviders[0]
      || null;

    providers.forEach(function (p) {
      var active = p === activeProv;
      var wrap = p.closest('.ts-bu-provider-option') || p;
      p.classList.toggle('is-active', active);
      if (wrap !== p) wrap.classList.toggle('is-active', active);
      if (p.hasAttribute('aria-pressed')) p.setAttribute('aria-pressed', active ? 'true' : 'false');
      if (wrap !== p && wrap.hasAttribute('aria-pressed')) wrap.setAttribute('aria-pressed', active ? 'true' : 'false');
      var radio = p.type === 'radio' ? p : p.querySelector('input[type="radio"]');
      if (radio) radio.checked = active;
    });

    var provId = activeProv
      ? (activeProv.getAttribute('data-bu-modal-provider') || activeProv.getAttribute('data-provider') || activeProv.value || '').trim()
      : '';

    tiers.forEach(function (tierBtn) {
      var priceEl = tierBtn.querySelector('[data-bu-tier-price]') || tierBtn.querySelector('span');
      if (!priceEl) return;
      var tierPrice = (provId ? tierBtn.getAttribute('data-price-' + provId) : null)
        || tierBtn.getAttribute('data-usd')
        || tierBtn.getAttribute('data-price');
      if (tierPrice !== null && tierPrice !== '') {
        priceEl.textContent = tierPrice;
      }
    });

    var planInput = dialog.querySelector('input[name="planSlug"]');
    if (planInput) planInput.value = planSlug;

    var provInput = dialog.querySelector('input[type="hidden"][name="provider"]')
      || dialog.querySelector('input[name="provider"]:not([type="radio"])');
    if (provInput) provInput.value = provId;

    dialog.querySelectorAll('select[id^="billing-provider-"], select[name="provider"]').forEach(function (sel) {
      if (!provId) return;
      var hasOpt = Array.prototype.some.call(sel.options, function (opt) { return opt.value === provId; });
      if (hasOpt) sel.value = provId;
    });

    var allEls = dialog.querySelectorAll('*');
    for (var i = 0; i < allEls.length; i++) {
      var el = allEls[i];
      var attrs = el.attributes;
      for (var j = 0; j < attrs.length; j++) {
        var name = attrs[j].name;
        if (name.indexOf('data-bu-diff-') !== 0) continue;
        var key = name.slice('data-bu-diff-'.length);
        if (!key) continue;
        var diffVal = activeTier.getAttribute('data-diff-' + key);
        if (diffVal === null) diffVal = activeTier.getAttribute('data-' + key);
        if (diffVal === null) diffVal = el.getAttribute('data-' + planSlug);
        if (diffVal !== null) {
          el.textContent = diffVal;
          var currentVal = el.getAttribute('data-current-val');
          if (currentVal !== null) {
            var nextRaw = activeTier.getAttribute('data-next-' + key);
            var compareVal = nextRaw !== null ? nextRaw : diffVal;
            el.classList.toggle('is-unchanged', compareVal.trim() === currentVal.trim());
          } else {
            el.classList.toggle('is-unchanged', diffVal.indexOf('\u2192') === -1 && diffVal.indexOf('->') === -1);
          }
        }
      }
    }

    var dueAmount = (provId ? activeTier.getAttribute('data-price-' + provId) : null)
      || (activeProv ? activeProv.getAttribute('data-price-' + planSlug) : null)
      || activeTier.getAttribute('data-usd')
      || activeTier.getAttribute('data-price')
      || (activeProv ? activeProv.getAttribute('data-price') : null);

    if (dueAmount !== null && dueAmount !== '') {
      dialog.querySelectorAll('[data-bu-due-amount]').forEach(function (el) {
        el.textContent = dueAmount;
      });
    }

    var dueNote = (activeProv ? activeProv.getAttribute('data-note-' + planSlug) : null)
      || (activeProv ? activeProv.getAttribute('data-note') : null)
      || (activeProv ? activeProv.getAttribute('data-cadence-note') : null)
      || (provId ? activeTier.getAttribute('data-note-' + provId) : null)
      || activeTier.getAttribute('data-note')
      || DUE_NOTES[provId]
      || '';

    if (dueNote) {
      dialog.querySelectorAll('[data-bu-due-note]').forEach(function (el) {
        el.textContent = dueNote;
      });
    }

    var submitBtn = dialog.querySelector('[data-bu-modal-submit], button[type="submit"]');
    if (submitBtn) {
      submitBtn.disabled = visibleProviders.length === 0;
      var nextLabel = 'Continue to ' + providerDisplayName(provId, activeProv) + ' \u2192';
      var explicitLabel = submitBtn.querySelector('[data-bu-submit-label]');
      if (explicitLabel) {
        explicitLabel.textContent = nextLabel;
      } else {
        var labelEl = submitBtn.querySelector('.ts-btn-label') || submitBtn;
        var kbd = labelEl.querySelector('kbd');
        if (kbd) {
          labelEl.textContent = nextLabel + ' ';
          labelEl.appendChild(kbd);
        } else {
          labelEl.textContent = nextLabel;
        }
      }
    }
  }

  function openUpgradeDialog(trigger, event) {
    var requestedPlan = trigger
      ? (trigger.getAttribute('data-plan') || trigger.getAttribute('data-bu-plan') || '').trim().toLowerCase()
      : '';
    if (requestedPlan === 'enterprise') {
      var salesHref = (trigger && trigger.getAttribute('data-sales-href')) || '/support';
      if (trigger && trigger.tagName !== 'A') {
        if (event) event.preventDefault();
        window.location.href = salesHref;
      }
      return;
    }

    var dialog = document.getElementById('billing-upgrade-dialog');
    if (!dialog) return;
    if (event) event.preventDefault();

    if (trigger && trigger.isConnected) {
      state.lastOpener = trigger;
    } else if (document.activeElement && document.activeElement !== document.body && !dialog.contains(document.activeElement)) {
      state.lastOpener = document.activeElement;
    } else {
      state.lastOpener = null;
    }

    pendingDialogSubmit = false;
    clearDialogError(dialog);

    var tiers = Array.prototype.slice.call(dialog.querySelectorAll('[data-bu-modal-tier]'));
    var chosenTier = null;
    if (requestedPlan) {
      chosenTier = tiers.find(function (t) {
        return !t.disabled && (t.getAttribute('data-bu-modal-tier') || t.getAttribute('data-plan') || '').toLowerCase() === requestedPlan;
      });
    }
    if (!chosenTier && !requestedPlan) {
      var activeTierSlug = (dialog.querySelector('[data-bu-modal-tier].is-active')?.getAttribute('data-bu-modal-tier') || '').trim().toLowerCase();
      if (activeTierSlug) {
        chosenTier = tiers.find(function (t) {
          return !t.disabled && (t.getAttribute('data-bu-modal-tier') || t.getAttribute('data-plan') || '').toLowerCase() === activeTierSlug;
        });
      }
    }
    if (!chosenTier) {
      chosenTier = tiers.find(function (t) {
        return !t.disabled && (t.getAttribute('data-bu-modal-tier') || t.getAttribute('data-plan') || '').toLowerCase() === 'pro';
      });
    }
    if (!chosenTier) {
      chosenTier = tiers.find(function (t) { return !t.disabled; }) || tiers[0] || null;
    }
    if (chosenTier) {
      tiers.forEach(function (t) { t.classList.toggle('is-active', t === chosenTier); });
    }

    var row = trigger && trigger.closest ? trigger.closest('tr') : null;
    var rowSelect = row ? row.querySelector('select[name="provider"]') : null;
    var requestedProv = (trigger ? (trigger.getAttribute('data-provider') || trigger.getAttribute('data-bu-provider') || '').trim() : '')
      || (rowSelect ? rowSelect.value : '')
      || state.rail
      || activeRailProvider();

    if (requestedProv) {
      var providers = Array.prototype.slice.call(dialog.querySelectorAll('[data-bu-modal-provider]'));
      var matchProv = providers.find(function (p) {
        return (p.getAttribute('data-bu-modal-provider') || p.getAttribute('data-provider') || '').toLowerCase() === requestedProv.toLowerCase();
      });
      if (matchProv) {
        providers.forEach(function (p) { p.classList.toggle('is-active', p === matchProv); });
      }
    }

    dialog.setAttribute('data-ignore-morph', '');
    syncUpgradeDialog(dialog);

    if (!dialog.open) {
      if (typeof dialog.showModal === 'function') dialog.showModal();
      else dialog.setAttribute('open', '');
    }
  }

  function cloneCatalog(source) {
    var copy = {};
    Object.keys(source).forEach(function (key) {
      copy[key] = Object.assign({}, source[key]);
    });
    return copy;
  }

  function pickNum(obj, keys) {
    for (var i = 0; i < keys.length; i++) {
      var v = obj[keys[i]];
      if (v !== undefined && v !== null && v !== '') {
        var parsed = Number(v);
        if (isFinite(parsed)) return parsed;
      }
    }
    return null;
  }

  function parsePlanCatalog(estimator) {
    var catalog = cloneCatalog(DEFAULT_CATALOG);
    var rawJson = estimator.dataset ? estimator.dataset.planCatalog : estimator.getAttribute('data-plan-catalog');
    if (!rawJson) return catalog;

    var list;
    try {
      list = JSON.parse(rawJson);
    } catch {
      return catalog;
    }
    if (!Array.isArray(list)) return catalog;

    list.forEach(function (entry) {
      if (!entry || typeof entry !== 'object') return;
      var slug = String(entry.slug || entry.Slug || '').trim().toLowerCase();
      if (!slug) return;

      var limits = (entry.limits && typeof entry.limits === 'object')
        ? entry.limits
        : ((entry.Limits && typeof entry.Limits === 'object') ? entry.Limits : entry);
      var base = catalog[slug] || {
        slug: slug,
        name: PLAN_TITLES[slug] || slug.charAt(0).toUpperCase() + slug.slice(1),
        priceDollars: 0,
        opsMillions: Infinity,
        storageGiB: Infinity,
        projects: Infinity,
        regions: Infinity,
        extraOpsDollars: 0,
        extraStorageDollars: 0,
        maxOpsMillions: Infinity,
        maxStorageGiB: Infinity
      };

      var next = Object.assign({}, base);
      var nameVal = entry.name || entry.Name;
      if (typeof nameVal === 'string' && nameVal.trim() !== '') next.name = nameVal.trim();

      var priceCents = pickNum(entry, ['monthlyPriceCents', 'MonthlyPriceCents', 'priceCents', 'baseCents', 'cents']);
      var priceDollars = pickNum(entry, ['priceDollars', 'baseDollars', 'monthlyPrice']);
      if (priceCents !== null) next.priceDollars = priceCents / 100;
      else if (priceDollars !== null) next.priceDollars = priceDollars;

      var opsM = pickNum(entry, ['opsMillions', 'maxOpsMillions', 'includedOpsMillions']);
      if (opsM !== null) {
        next.opsMillions = opsM <= 0 ? Infinity : opsM;
      } else {
        var rawOps = pickNum(limits, ['maxMonthlyRequests', 'MaxMonthlyRequests', 'maxOps', 'opsLimit', 'ops']);
        if (rawOps !== null) {
          next.opsMillions = rawOps <= 0 ? Infinity : (rawOps > 10000 ? rawOps / 1000000 : rawOps);
        }
      }

      var storageGiB = pickNum(entry, ['storageGiB', 'includedStorageGiB']);
      if (storageGiB !== null) {
        next.storageGiB = storageGiB <= 0 ? Infinity : storageGiB;
      } else {
        var rawBytes = pickNum(limits, ['maxStorageBytes', 'MaxStorageBytes', 'storageBytes']);
        if (rawBytes !== null) {
          next.storageGiB = rawBytes <= 0 ? Infinity : (rawBytes > 1048576 ? rawBytes / 1073741824 : rawBytes);
        }
      }

      var projects = pickNum(limits, ['maxProjects', 'MaxProjects', 'projects']);
      if (projects !== null) next.projects = projects <= 0 ? Infinity : projects;

      var regions = pickNum(limits, ['maxRegionsPerDatabase', 'MaxRegionsPerDatabase', 'maxRegions', 'regions']);
      if (regions !== null) next.regions = regions <= 0 ? Infinity : regions;

      var extraOpsCents = pickNum(entry, ['perMillionRequestsCents', 'PerMillionRequestsCents', 'extraOpsCents', 'opsOverageCents']);
      var extraOpsDollars = pickNum(entry, ['extraOpsDollars', 'extraOpsRate']);
      if (extraOpsCents !== null) next.extraOpsDollars = extraOpsCents / 100;
      else if (extraOpsDollars !== null) next.extraOpsDollars = extraOpsDollars;

      var extraStorageCents = pickNum(entry, ['perExtraGiBMonthCents', 'PerExtraGiBMonthCents', 'extraGiBCents', 'extraStorageCents', 'storageOverageCents']);
      var extraStorageDollars = pickNum(entry, ['extraStorageDollars', 'extraStorageRate']);
      if (extraStorageCents !== null) next.extraStorageDollars = extraStorageCents / 100;
      else if (extraStorageDollars !== null) next.extraStorageDollars = extraStorageDollars;

      var hardMaxOps = pickNum(entry, ['maxTotalOpsMillions', 'hardMaxOpsMillions', 'capOpsMillions']);
      if (hardMaxOps !== null) {
        next.maxOpsMillions = hardMaxOps <= 0 ? Infinity : hardMaxOps;
      } else if (next.extraOpsDollars > 0) {
        next.maxOpsMillions = Math.max(next.opsMillions, base.maxOpsMillions || 500);
      } else {
        next.maxOpsMillions = next.opsMillions;
      }

      var hardMaxStorage = pickNum(entry, ['maxTotalStorageGiB', 'hardMaxStorageGiB', 'capStorageGiB', 'maxStorageGiB']);
      var maxExtraStorage = pickNum(entry, ['maxExtraStorageGiB', 'MaxExtraStorageGiB']);
      if (hardMaxStorage !== null) {
        next.maxStorageGiB = hardMaxStorage <= 0 ? Infinity : Math.max(next.storageGiB, hardMaxStorage);
      } else if (maxExtraStorage !== null && isFinite(next.storageGiB)) {
        next.maxStorageGiB = next.storageGiB + maxExtraStorage;
      } else if (next.extraStorageDollars > 0) {
        next.maxStorageGiB = Math.max(next.storageGiB, base.maxStorageGiB || 500);
      } else {
        next.maxStorageGiB = next.storageGiB;
      }

      catalog[slug] = next;
    });

    return catalog;
  }

  function readEstimatorInputs(estimator) {
    var opsInput = estimator.querySelector('[data-bu-est-ops]');
    var storageInput = estimator.querySelector('[data-bu-est-storage]');
    var projectsInput = estimator.querySelector('[data-bu-est-projects]');

    var rawOps = opsInput ? parseFloat(opsInput.value) : 0;
    if (!isFinite(rawOps) || rawOps < 0) rawOps = 0;
    var maxOpsAttr = opsInput ? parseFloat(opsInput.getAttribute('max')) : 0;
    var opsUnit = opsInput ? (opsInput.getAttribute('data-unit') || '') : '';
    var opsMillions = (opsUnit === 'raw' || (opsUnit !== 'millions' && isFinite(maxOpsAttr) && maxOpsAttr > 10000))
      ? rawOps / 1000000
      : rawOps;

    var storageGiB = storageInput ? parseFloat(storageInput.value) : 0;
    if (!isFinite(storageGiB) || storageGiB < 0) storageGiB = 0;

    var projects = projectsInput ? parseInt(projectsInput.value, 10) : 1;
    if (!isFinite(projects) || projects < 1) projects = 1;

    var regions = 1;
    var activeRegBtn = estimator.querySelector('[data-bu-est-regions].is-active, [data-bu-est-regions][aria-pressed="true"]');
    if (activeRegBtn) {
      var parsedReg = parseInt(activeRegBtn.getAttribute('data-bu-est-regions'), 10);
      if (isFinite(parsedReg) && parsedReg >= 1) regions = parsedReg;
    } else {
      var regSelect = estimator.querySelector('select[data-bu-est-regions], input[data-bu-est-regions]');
      if (regSelect) {
        if (regSelect.type === 'checkbox') regions = regSelect.checked ? 3 : 1;
        else regions = parseInt(regSelect.value, 10) || 1;
      }
    }

    return {
      opsInput: opsInput,
      storageInput: storageInput,
      projectsInput: projectsInput,
      opsMillions: opsMillions,
      storageGiB: storageGiB,
      projects: projects,
      regions: regions
    };
  }

  function saveEstimatorState(estimator) {
    var data = readEstimatorInputs(estimator);
    state.estimatorDirty = true;
    state.estimator = {
      ops: data.opsInput ? data.opsInput.value : String(data.opsMillions),
      storage: data.storageInput ? data.storageInput.value : String(data.storageGiB),
      projects: data.projectsInput ? data.projectsInput.value : String(data.projects),
      regions: String(data.regions)
    };
  }

  function restoreEstimatorState(estimator) {
    if (!estimator || !state.estimatorDirty || !state.estimator) return;
    var saved = state.estimator;
    var opsInput = estimator.querySelector('[data-bu-est-ops]');
    var storageInput = estimator.querySelector('[data-bu-est-storage]');
    var projectsInput = estimator.querySelector('[data-bu-est-projects]');

    if (opsInput && saved.ops !== undefined) opsInput.value = saved.ops;
    if (storageInput && saved.storage !== undefined) storageInput.value = saved.storage;
    if (projectsInput && saved.projects !== undefined) projectsInput.value = saved.projects;

    if (saved.regions !== undefined) {
      var regButtons = estimator.querySelectorAll('button[data-bu-est-regions]');
      if (regButtons.length > 0) {
        regButtons.forEach(function (btn) {
          var active = (btn.getAttribute('data-bu-est-regions') || '') === String(saved.regions);
          btn.classList.toggle('is-active', active);
          if (btn.hasAttribute('aria-pressed')) btn.setAttribute('aria-pressed', active ? 'true' : 'false');
        });
      }
    }
    updateEstimator(estimator);
  }

  function formatOpsAria(millions) {
    if (!isFinite(millions) || millions <= 0) return '0 operations per month';
    if (millions < 1) return Math.round(millions * 1000).toLocaleString('en-US') + ' thousand operations per month';
    return formatNumber(millions) + ' million operations per month';
  }

  function syncEstimatorAria(estimator) {
    if (!estimator) return;
    var data = readEstimatorInputs(estimator);
    var opsAria = formatOpsAria(data.opsMillions);
    var storageText = formatNumber(data.storageGiB) + ' GiB';
    var projectsText = data.projects === 1 ? '1 project' : data.projects + ' projects';

    if (data.opsInput && !data.opsInput.hasAttribute('aria-valuetext')) data.opsInput.setAttribute('aria-valuetext', opsAria);
    if (data.storageInput && !data.storageInput.hasAttribute('aria-valuetext')) data.storageInput.setAttribute('aria-valuetext', storageText);
    if (data.projectsInput && !data.projectsInput.hasAttribute('aria-valuetext')) data.projectsInput.setAttribute('aria-valuetext', projectsText);
  }

  function updateEstimator(estimator) {
    if (!estimator) return;

    var data = readEstimatorInputs(estimator);
    var opsMillions = data.opsMillions;
    var storageGiB = data.storageGiB;
    var projects = data.projects;
    var regions = data.regions;

    var opsText = formatOpsMillions(opsMillions);
    var opsAria = formatOpsAria(opsMillions);
    var storageText = formatNumber(storageGiB) + ' GiB';
    var projectsText = projects === 1 ? '1 project' : projects + ' projects';

    if (data.opsInput) {
      data.opsInput.setAttribute('aria-valuetext', opsAria);
      syncPresetChipsForInput(data.opsInput);
    }
    if (data.storageInput) data.storageInput.setAttribute('aria-valuetext', storageText);
    if (data.projectsInput) data.projectsInput.setAttribute('aria-valuetext', projectsText);

    var opsOut = estimator.querySelector('[data-bu-est-ops-out]');
    if (opsOut) opsOut.textContent = opsText;

    var storageOut = estimator.querySelector('[data-bu-est-storage-out]');
    if (storageOut) storageOut.textContent = storageText;

    var projectsOut = estimator.querySelector('[data-bu-est-projects-out]');
    if (projectsOut) projectsOut.textContent = projectsText;

    var catalog = parsePlanCatalog(estimator);
    var freePlan = catalog.free || DEFAULT_CATALOG.free;
    var hobbyPlan = catalog.hobby || DEFAULT_CATALOG.hobby;
    var proPlan = catalog.pro || DEFAULT_CATALOG.pro;
    var enterprisePlan = catalog.enterprise || DEFAULT_CATALOG.enterprise;

    var planSlug;
    var planName;
    var totalText;
    var breakdown;

    if (projects > proPlan.projects || storageGiB > proPlan.maxStorageGiB || opsMillions > proPlan.maxOpsMillions || regions > proPlan.regions) {
      planSlug = 'enterprise';
      planName = enterprisePlan.name;
      totalText = formatUsd(enterprisePlan.priceDollars) + '+ / mo';
      var reasons = [];
      if (opsMillions > proPlan.maxOpsMillions) reasons.push('>' + formatNumber(proPlan.maxOpsMillions) + 'M ops/mo');
      if (storageGiB > proPlan.maxStorageGiB) reasons.push('>' + formatNumber(proPlan.maxStorageGiB) + ' GiB storage');
      if (projects > proPlan.projects) reasons.push('>' + formatNumber(proPlan.projects) + ' projects');
      if (regions > proPlan.regions) reasons.push('>' + formatNumber(proPlan.regions) + ' regions');
      breakdown = 'Exceeds ' + proPlan.name + ' limits (' + reasons.join(', ') + ') \u00b7 Custom ' + enterprisePlan.name + ' agreement';
    } else if (opsMillions <= freePlan.opsMillions && storageGiB <= freePlan.storageGiB && projects <= freePlan.projects && regions <= freePlan.regions) {
      planSlug = 'free';
      planName = freePlan.name;
      totalText = formatUsd(freePlan.priceDollars) + ' / mo';
      breakdown = 'Base ' + freePlan.name + ' ' + formatUsd(freePlan.priceDollars)
        + ' \u00b7 within ' + formatNumber(freePlan.opsMillions) + 'M ops, '
        + formatNumber(freePlan.storageGiB) + ' GiB, '
        + formatNumber(freePlan.projects) + (freePlan.projects === 1 ? ' project, ' : ' projects, ')
        + formatNumber(freePlan.regions) + (freePlan.regions === 1 ? ' region' : ' regions');
    } else if (opsMillions <= hobbyPlan.opsMillions && storageGiB <= hobbyPlan.storageGiB && projects <= hobbyPlan.projects && regions <= hobbyPlan.regions) {
      planSlug = 'hobby';
      planName = hobbyPlan.name;
      totalText = formatUsd(hobbyPlan.priceDollars) + ' / mo';
      breakdown = 'Base ' + hobbyPlan.name + ' ' + formatUsd(hobbyPlan.priceDollars)
        + ' \u00b7 within ' + formatNumber(hobbyPlan.opsMillions) + 'M ops, '
        + formatNumber(hobbyPlan.storageGiB) + ' GiB, '
        + formatNumber(hobbyPlan.projects) + (hobbyPlan.projects === 1 ? ' project, ' : ' projects, ')
        + formatNumber(hobbyPlan.regions) + (hobbyPlan.regions === 1 ? ' region' : ' regions');
    } else {
      planSlug = 'pro';
      planName = proPlan.name;
      var extraOpsM = Math.max(0, opsMillions - proPlan.opsMillions);
      var extraOpsCost = extraOpsM * proPlan.extraOpsDollars;
      var extraStorageGiB = Math.max(0, storageGiB - proPlan.storageGiB);
      var extraStorageCost = extraStorageGiB * proPlan.extraStorageDollars;
      var total = proPlan.priceDollars + extraOpsCost + extraStorageCost;
      totalText = formatUsd(total) + ' / mo';

      var parts = ['Base ' + proPlan.name + ' ' + formatUsd(proPlan.priceDollars)];
      if (extraOpsCost > 0) parts.push('+' + formatUsd(extraOpsCost) + ' extra ops (' + formatNumber(extraOpsM) + 'M)');
      if (extraStorageCost > 0) parts.push('+' + formatUsd(extraStorageCost) + ' extra storage (' + formatNumber(extraStorageGiB) + ' GiB)');
      if (extraOpsCost === 0 && extraStorageCost === 0) {
        parts.push(regions > 1
          ? 'includes ' + formatNumber(proPlan.regions) + '-region replication'
          : 'within ' + formatNumber(proPlan.opsMillions) + 'M ops & ' + formatNumber(proPlan.storageGiB) + ' GiB included');
      }
      breakdown = parts.join(' \u00b7 ');
    }

    var planEl = estimator.querySelector('[data-bu-est-plan]');
    if (planEl) planEl.textContent = planName;

    var totalEl = estimator.querySelector('[data-bu-est-total]');
    if (totalEl) totalEl.textContent = totalText;

    var breakdownEl = estimator.querySelector('[data-bu-est-breakdown]');
    if (breakdownEl) breakdownEl.textContent = breakdown;

    var pageEl = document.querySelector('[data-tab="billing"]');
    var currentPlan = (estimator.getAttribute('data-current-plan')
      || (pageEl ? pageEl.getAttribute('data-plan') : '')
      || 'free').trim().toLowerCase();
    var currentRank = PLAN_RANK[currentPlan] !== undefined ? PLAN_RANK[currentPlan] : 0;
    var fitRank = PLAN_RANK[planSlug] !== undefined ? PLAN_RANK[planSlug] : 0;
    var currentTitle = (catalog[currentPlan] && catalog[currentPlan].name) || PLAN_TITLES[currentPlan] || 'Current';
    const isPrepaid = estimator.dataset.isPrepaid === 'true';

    var statusEl = estimator.querySelector('[data-bu-est-status]');
    if (statusEl) {
      if (planSlug === currentPlan) {
        statusEl.textContent = 'Fits your current ' + planName + ' plan';
      } else if (fitRank < currentRank) {
        statusEl.textContent = 'Covered by your ' + currentTitle + ' plan';
      } else if (planSlug === 'enterprise') {
        statusEl.textContent = 'Requires ' + planName + ' limits';
      } else if (isPrepaid && fitRank > currentRank) {
        statusEl.textContent = 'Upgrade to ' + planName + ' available after your 30-day pass ends';
      } else {
        statusEl.textContent = 'Recommended upgrade from ' + currentTitle;
      }
    }

    var ctaEl = estimator.querySelector('[data-bu-est-cta]');
    var portalEl = estimator.querySelector('[data-bu-est-portal]');
    var hasCheckoutAttr = estimator.hasAttribute('data-checkout-plans');
    var checkoutPlans = hasCheckoutAttr
      ? (estimator.dataset.checkoutPlans || '').trim().split(/[\s,]+/).filter(Boolean)
      : null;
    var hasPortal = estimator.dataset.hasPortal === 'true';
    var providerName = (estimator.dataset.providerName || '').trim();

    var canCheckoutSlug = hasCheckoutAttr
      ? checkoutPlans.indexOf(planSlug) !== -1
      : (estimator.getAttribute('data-can-upgrade') !== 'false' && !(ctaEl && ctaEl.hasAttribute('data-locked')));

    if (fitRank <= currentRank) {
      if (ctaEl) ctaEl.hidden = true;
      if (portalEl) portalEl.hidden = true;
    } else if (planSlug === 'enterprise') {
      if (portalEl) portalEl.hidden = true;
      if (ctaEl) {
        ctaEl.hidden = false;
        ctaEl.setAttribute('data-plan', 'enterprise');
        ctaEl.textContent = 'Contact sales \u2192';
      }
    } else if (isPrepaid) {
      if (ctaEl) ctaEl.hidden = true;
      if (portalEl) portalEl.hidden = true;
    } else if (canCheckoutSlug) {
      if (portalEl) portalEl.hidden = true;
      if (ctaEl) {
        ctaEl.hidden = false;
        ctaEl.setAttribute('data-plan', planSlug);
        ctaEl.textContent = 'Upgrade to ' + planName + ' \u2192';
      }
    } else if (hasPortal && portalEl) {
      if (ctaEl) ctaEl.hidden = true;
      portalEl.hidden = false;
      var portalLabel = portalEl.querySelector('[data-bu-est-portal-label]');
      if (portalLabel && providerName) {
        portalLabel.textContent = 'Upgrade to ' + planName + ' in ' + providerName;
      }
    } else {
      if (ctaEl) ctaEl.hidden = true;
      if (portalEl) portalEl.hidden = true;
    }
  }

  function applyUsageScope(scope) {
    var desired = (scope || 'account').trim().toLowerCase();
    var buttons = Array.prototype.slice.call(document.querySelectorAll('[data-bu-usage-scope]'));
    if (buttons.length === 0) return;

    var matched = buttons.find(function (btn) {
      return (btn.getAttribute('data-bu-usage-scope') || '').trim().toLowerCase() === desired;
    });
    if (!matched) {
      desired = 'account';
      matched = buttons.find(function (btn) {
        return (btn.getAttribute('data-bu-usage-scope') || '').trim().toLowerCase() === 'account';
      }) || buttons[0];
    }

    var group = matched.closest('.ts-bu-scope-seg') || document;
    group.querySelectorAll('[data-bu-usage-scope]').forEach(function (item) {
      var active = item === matched;
      item.classList.toggle('is-active', active);
      if (item.hasAttribute('aria-pressed')) item.setAttribute('aria-pressed', active ? 'true' : 'false');
      if (item.hasAttribute('aria-selected')) item.setAttribute('aria-selected', active ? 'true' : 'false');
    });

    var usageRoot = activeTabRoot('usage') || document.getElementById('usage-tab') || document;
    var panels = usageRoot.querySelectorAll('[data-bu-usage-panel]');
    if (panels.length > 0) {
      panels.forEach(function (el) {
        el.hidden = (el.getAttribute('data-bu-usage-panel') || '').trim().toLowerCase() !== desired;
      });
    } else {
      var showProject = desired === 'project';
      var accountPanel = document.getElementById('usage-account-panel');
      var projectPanel = document.getElementById('usage-project-panel');
      if (accountPanel && projectPanel) {
        accountPanel.hidden = showProject;
        projectPanel.hidden = !showProject;
      } else if (accountPanel) {
        accountPanel.hidden = false;
      } else if (projectPanel) {
        projectPanel.hidden = !showProject;
      }

      var trendAccount = document.getElementById('usage-trend-account');
      var trendProject = document.getElementById('usage-trend-project');
      if (trendAccount && trendProject) {
        trendAccount.hidden = showProject;
        trendProject.hidden = !showProject;
      }
    }
  }

  function handleUsageScope(btn) {
    var scope = (btn.getAttribute('data-bu-usage-scope') || 'account').trim().toLowerCase();
    state.usageScope = scope;
    applyUsageScope(scope);
    try {
      var url = new URL(location.href);
      if (scope === 'project') {
        url.searchParams.set('scope', 'project');
      } else {
        url.searchParams.delete('scope');
      }
      var nextUrl = url.pathname + url.search + url.hash;
      if (nextUrl !== location.pathname + location.search + location.hash) {
        history.replaceState(history.state, '', nextUrl);
      }
      lastUsageUrl = location.pathname + location.search;
    } catch {
      lastUsageUrl = location.pathname + location.search;
    }
  }

  function findTrendChart(el) {
    return el.closest('.ts-bu-trend, [data-bu-trend], section') || document;
  }

  function findTrendBar(chart, target) {
    if (target.classList && target.classList.contains('ts-bu-trend-bar')) return target;
    var group = target.matches('[data-bu-trend-slot]') ? target : target.closest('[data-bu-trend-slot], g');
    if (group) {
      var barInGroup = group.querySelector('.ts-bu-trend-bar');
      if (barInGroup) return barInGroup;
    }
    var next = target.nextElementSibling;
    if (next && next.classList && next.classList.contains('ts-bu-trend-bar')) {
      return next;
    }
    var idx = target.getAttribute('data-bu-trend-slot') || target.getAttribute('data-index');
    if (idx !== null && idx !== '') {
      var match = chart.querySelector('.ts-bu-trend-bar[data-bu-trend-bar="' + idx + '"]')
        || chart.querySelector('[data-bu-trend-bar="' + idx + '"]');
      if (match) return match;
    }
    return null;
  }

  function defaultReadoutFor(readout) {
    var val = readout.getAttribute('data-default-readout');
    if (val !== null) return val;
    val = readout.getAttribute('data-default');
    if (val !== null) return val;
    return null;
  }

  function formatTrendOps(raw) {
    if (raw === null || raw === '') return '0';
    var trimmed = raw.trim();
    if (/^\d+$/.test(trimmed)) {
      return Number(trimmed).toLocaleString('en-US');
    }
    return trimmed;
  }

  function activateTrendSlot(target) {
    var chart = findTrendChart(target);
    var bar = findTrendBar(chart, target);

    chart.querySelectorAll('.ts-bu-trend-bar.is-active, [data-bu-trend-bar].is-active').forEach(function (activeBar) {
      if (activeBar !== bar) activeBar.classList.remove('is-active');
    });
    if (bar) bar.classList.add('is-active');

    var readout = chart.querySelector('[data-bu-trend-readout]');
    if (!readout) return;
    if (defaultReadoutFor(readout) === null) {
      readout.setAttribute('data-default-readout', readout.textContent || '');
    }

    var slotGroup = target.closest('[data-bu-trend-slot]');
    var dateVal = target.getAttribute('data-date')
      || target.getAttribute('data-label')
      || (slotGroup ? (slotGroup.getAttribute('data-date') || slotGroup.getAttribute('data-label')) : null)
      || (bar ? (bar.getAttribute('data-date') || bar.getAttribute('data-label')) : null);
    var opsVal = target.getAttribute('data-ops')
      || target.getAttribute('data-requests')
      || target.getAttribute('data-count')
      || (slotGroup ? (slotGroup.getAttribute('data-ops') || slotGroup.getAttribute('data-requests')) : null)
      || (bar ? (bar.getAttribute('data-ops') || bar.getAttribute('data-requests')) : null);

    if (dateVal !== null && opsVal !== null) {
      readout.textContent = dateVal + ' \u00b7 ' + formatTrendOps(opsVal) + ' ops';
    } else {
      var explicit = target.getAttribute('data-readout')
        || (slotGroup ? slotGroup.getAttribute('data-readout') : null)
        || (bar ? bar.getAttribute('data-readout') : null);
      if (explicit) readout.textContent = explicit;
    }
  }

  function deactivateTrendSlot(target, relatedTarget) {
    var chart = findTrendChart(target);
    var currentGroup = target.closest('[data-bu-trend-slot]');

    if (relatedTarget && relatedTarget instanceof Element) {
      var nextSlot = relatedTarget.closest('[data-bu-trend-slot], [data-bu-trend-bar]');
      if (nextSlot && chart.contains(nextSlot)) {
        if (currentGroup && nextSlot.closest('[data-bu-trend-slot]') === currentGroup) return;
        var currentBar = findTrendBar(chart, target);
        if (currentBar) currentBar.classList.remove('is-active');
        return;
      }
    }

    var bar = findTrendBar(chart, target);
    if (bar) bar.classList.remove('is-active');

    var focused = document.activeElement;
    if (focused && focused instanceof Element && focused !== target && chart.contains(focused)) {
      var focusedSlot = focused.closest('[data-bu-trend-slot], [data-bu-trend-bar]');
      if (focusedSlot) {
        activateTrendSlot(focusedSlot);
        return;
      }
    }

    var readout = chart.querySelector('[data-bu-trend-readout]');
    if (readout) {
      var fallback = defaultReadoutFor(readout);
      if (fallback !== null) readout.textContent = fallback;
    }
  }

  function syncPresetChipsForInput(input) {
    if (!input || !input.id) return;
    var numeric = parseFloat(input.value);
    document.querySelectorAll('[data-bu-preset-target="' + input.id + '"], [data-bu-preset-target="#' + input.id + '"]').forEach(function (chip) {
      var chipVal = chip.getAttribute('data-bu-preset-value');
      if (chipVal === null) chipVal = chip.getAttribute('data-value');
      var matches = chipVal !== null && chipVal !== '' && isFinite(numeric) && Math.abs(parseFloat(chipVal) - numeric) < 0.0001;
      chip.classList.toggle('is-active', matches);
      if (chip.hasAttribute('aria-pressed')) chip.setAttribute('aria-pressed', matches ? 'true' : 'false');
    });
  }

  function readClampedInput(input, fallback) {
    if (!input) return fallback;
    var raw = (input.value || '').trim();
    if (raw === '') return fallback;
    var parsed = parseFloat(raw);
    if (!isFinite(parsed)) return fallback;
    var minAttr = parseFloat(input.getAttribute('min'));
    var maxAttr = parseFloat(input.getAttribute('max'));
    var minVal = isFinite(minAttr) ? minAttr : 0;
    if (parsed < minVal) parsed = minVal;
    if (isFinite(maxAttr) && parsed > maxAttr) parsed = maxAttr;
    return parsed;
  }

  function syncWorstCase() {
    var nodes = document.querySelectorAll('[data-bu-worst-case]');
    if (nodes.length === 0) return;

    var opsInput = document.getElementById('usage-budget-cap') || document.getElementById('budget-cap');
    var storageInput = document.getElementById('usage-storage-extra') || document.getElementById('storage-extra');

    nodes.forEach(function (wc) {
      var baseCents = parseFloat(wc.getAttribute('data-base-cents'));
      var baseAttr = parseFloat(wc.getAttribute('data-base'));
      var baseDollars = isFinite(baseCents) ? baseCents / 100 : (isFinite(baseAttr) ? baseAttr : 29);

      var rateCents = parseFloat(wc.getAttribute('data-storage-rate-cents'));
      var rateAttr = parseFloat(wc.getAttribute('data-storage-rate'));
      var storageRate = isFinite(rateCents) ? rateCents / 100 : (isFinite(rateAttr) ? rateAttr : 1);

      var curOpsCents = parseFloat(wc.getAttribute('data-current-ops-cap-cents'));
      var curOps = parseFloat(wc.getAttribute('data-current-ops-cap'));
      var fallbackOps = isFinite(curOpsCents) ? Math.max(0, curOpsCents / 100) : (isFinite(curOps) ? Math.max(0, curOps) : 0);
      var opsCap = readClampedInput(opsInput, fallbackOps);

      var curStorage = parseFloat(wc.getAttribute('data-current-storage-extra'));
      var fallbackStorage = isFinite(curStorage) ? Math.max(0, curStorage) : 0;
      var storageGiB = readClampedInput(storageInput, fallbackStorage);

      var storageDollars = storageGiB * storageRate;
      var total = baseDollars + opsCap + storageDollars;
      var formula = 'Base Pro ' + formatUsdFixed(baseDollars)
        + ' + ' + formatUsdFixed(opsCap) + ' ops cap'
        + ' + ' + formatUsdFixed(storageDollars) + ' storage extra';

      var totalEl = wc.querySelector('[data-bu-worst-case-total]');
      var breakdownEl = wc.querySelector('[data-bu-worst-case-breakdown]');
      if (totalEl || breakdownEl) {
        if (totalEl) totalEl.textContent = formatUsdFixed(total);
        if (breakdownEl) breakdownEl.textContent = formula;
      } else {
        wc.textContent = formula + ' = ' + formatUsdFixed(total);
      }
    });
  }

  function handlePresetChip(chip) {
    if (chip.disabled) return;
    var targetId = (chip.getAttribute('data-bu-preset-target') || '').replace(/^#/, '');
    var presetVal = chip.getAttribute('data-bu-preset-value');
    if (presetVal === null) presetVal = chip.getAttribute('data-value');

    var group = chip.closest('.ts-bu-preset-chips');
    if (group) {
      group.querySelectorAll('[data-bu-preset-target]').forEach(function (btn) {
        var active = btn === chip;
        btn.classList.toggle('is-active', active);
        if (btn.hasAttribute('aria-pressed')) btn.setAttribute('aria-pressed', active ? 'true' : 'false');
      });
    }

    var input = targetId ? document.getElementById(targetId) : null;
    if (input && presetVal !== null) {
      input.value = presetVal;
      input.dispatchEvent(new Event('input', { bubbles: true }));
    }

    syncWorstCase();
  }

  function activeTabRoot(tabName) {
    var selector = '[data-tab="' + tabName + '"]';
    var visible = document.querySelector('#ts-workspace-body:not([hidden]) ' + selector);
    if (visible) return visible;
    var nodes = document.querySelectorAll(selector);
    for (var i = 0; i < nodes.length; i++) {
      if (!nodes[i].closest('#ts-body-leaving, [hidden], [inert]')) return nodes[i];
    }
    return document.querySelector(selector);
  }

  function handleUpgradeHash() {
    if (location.hash !== '#upgrade') {
      lastUpgradeNavKey = '';
      return;
    }
    var billingPage = activeTabRoot('billing');
    if (!billingPage || billingPage.closest('[hidden], [inert]')) return;
    var tabEl = billingPage.closest('#ts-tab') || document.getElementById('ts-tab');
    if (tabEl && tabEl.querySelector('.tab-loading')) return;

    var navKey = location.pathname + location.search + '#upgrade';
    if (lastUpgradeNavKey === navKey) return;
    lastUpgradeNavKey = navKey;

    history.replaceState(history.state, '', location.pathname + location.search);

    var dialog = document.getElementById('billing-upgrade-dialog');
    if (dialog) {
      openUpgradeDialog(null, null);
    } else {
      var plans = document.getElementById('billing-plans');
      if (plans && typeof plans.scrollIntoView === 'function') {
        plans.scrollIntoView({ behavior: 'smooth', block: 'start' });
      }
    }
  }

  function syncAfterMorph() {
    var usagePage = activeTabRoot('usage');
    if (usagePage && !usagePage.closest('[hidden], [inert]')) {
      var usageUrl = location.pathname + location.search;
      if (usageUrl !== lastUsageUrl) {
        lastUsageUrl = usageUrl;
        var scopeParam = new URLSearchParams(location.search).get('scope');
        state.usageScope = scopeParam === 'project' ? 'project' : 'account';
      }
      if (state.usageScope) {
        applyUsageScope(state.usageScope);
      }
    }

    var billingPage = activeTabRoot('billing');
    if (!billingPage) {
      lastUpgradeNavKey = '';
    } else if (!billingPage.closest('[hidden], [inert]')) {
      if (state.rail) {
        applyRailSelection(state.rail);
      }

      var estimator = billingPage.querySelector('[data-bu-estimator]');
      if (estimator) {
        if (state.estimatorDirty && state.estimator) {
          restoreEstimatorState(estimator);
        } else {
          syncEstimatorAria(estimator);
        }
      }

      handleUpgradeHash();
    }
  }

  function scheduleMorphSync() {
    if (morphRaf) return;
    morphRaf = requestAnimationFrame(function () {
      morphRaf = 0;
      syncAfterMorph();
      if (tabObserver) tabObserver.takeRecords();
    });
  }

  function mirrorToastError(toastNode) {
    var dialog = document.getElementById('billing-upgrade-dialog');
    if (!dialog || !dialog.open) return false;
    if (!toastNode) return false;
    var el = toastNode instanceof Element ? toastNode : toastNode.parentElement;
    if (!el) return false;
    var selector = pendingDialogSubmit
      ? '.toast-danger, .toast-warn, [role="alert"], .toast-info'
      : '.toast-danger, .toast-warn, [role="alert"]';
    var matched = el.matches(selector)
      ? el
      : (el.querySelector(selector) || el.closest(selector));
    if (!matched) return false;
    var msgEl = matched.querySelector('.ts-toast-message') || matched;
    var text = (msgEl.textContent || '').trim();
    if (!text) return false;
    showDialogError(dialog, text);
    return true;
  }

  function attachObservers() {
    var shellRoot = document.querySelector('.app-shell') || document.body;
    if (shellRoot && !tabObserver && typeof MutationObserver === 'function') {
      tabObserver = new MutationObserver(scheduleMorphSync);
      tabObserver.observe(shellRoot, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ['inert', 'aria-busy', 'hidden']
      });
    }

    var toastRegion = document.getElementById('ts-toast');
    if (toastRegion && !toastObserver && typeof MutationObserver === 'function') {
      toastObserver = new MutationObserver(function (mutations) {
        var dialog = document.getElementById('billing-upgrade-dialog');
        if (!dialog || !dialog.open) return;
        var hasCharData = false;
        for (var i = 0; i < mutations.length; i++) {
          var m = mutations[i];
          if (m.type === 'characterData') {
            hasCharData = true;
            mirrorToastError(m.target);
            continue;
          }
          var added = m.addedNodes;
          for (var j = 0; j < added.length; j++) {
            mirrorToastError(added[j]);
          }
        }
        if (hasCharData) {
          mirrorToastError(toastRegion.querySelector('.toast:last-child'));
        }
      });
      toastObserver.observe(toastRegion, { childList: true, subtree: true, characterData: true });
    }
  }

  function init() {
    attachObservers();
    syncAfterMorph();
    if (tabObserver) tabObserver.takeRecords();
  }

  document.addEventListener('click', function (event) {
    var target = event.target;
    if (!target || !target.closest) return;
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;

    var badge = target.closest('#ts-plan-badge[data-bu-plan-badge-upgrade]');
    if (!badge) return;
    var billingRoot = activeTabRoot('billing');
    if (!billingRoot || billingRoot.closest('[hidden], [inert]')) return;

    event.preventDefault();
    event.stopImmediatePropagation();

    var dialog = document.getElementById('billing-upgrade-dialog');
    if (dialog) {
      openUpgradeDialog(badge, event);
    } else {
      var plans = document.getElementById('billing-plans');
      if (plans && typeof plans.scrollIntoView === 'function') {
        plans.scrollIntoView({ behavior: 'smooth', block: 'start' });
      }
    }
  }, true);

  document.addEventListener('click', function (event) {
    var target = event.target;
    if (!target || !target.closest) return;

    if (target.tagName === 'DIALOG' && target.classList.contains('ts-bu-upgrade-dialog') && event.detail !== 0) {
      var rect = target.getBoundingClientRect();
      var outside = event.clientX < rect.left
        || event.clientX > rect.right
        || event.clientY < rect.top
        || event.clientY > rect.bottom;
      if (outside) {
        target.close();
        return;
      }
    }

    var closeBtn = target.closest('[data-bu-modal-close]');
    if (closeBtn) {
      var closeDialog = closeBtn.closest('dialog') || document.getElementById('billing-upgrade-dialog');
      if (closeDialog && typeof closeDialog.close === 'function') closeDialog.close();
      return;
    }

    var openBtn = target.closest('[data-bu-open-upgrade]');
    if (openBtn) {
      openUpgradeDialog(openBtn, event);
      return;
    }

    var tierBtn = target.closest('[data-bu-modal-tier]');
    if (tierBtn && !tierBtn.disabled) {
      var tierDialog = tierBtn.closest('dialog') || document.getElementById('billing-upgrade-dialog');
      if (tierDialog) {
        tierDialog.querySelectorAll('[data-bu-modal-tier]').forEach(function (t) {
          t.classList.toggle('is-active', t === tierBtn);
        });
        clearDialogError(tierDialog);
        syncUpgradeDialog(tierDialog);
      }
      return;
    }

    var provBtn = target.closest('[data-bu-modal-provider]');
    if (provBtn && !provBtn.disabled && !provBtn.hidden) {
      var provDialog = provBtn.closest('dialog') || document.getElementById('billing-upgrade-dialog');
      if (provDialog) {
        provDialog.querySelectorAll('[data-bu-modal-provider]').forEach(function (p) {
          p.classList.toggle('is-active', p === provBtn);
        });
        clearDialogError(provDialog);
        syncUpgradeDialog(provDialog);
      }
      return;
    }

    var railBtn = target.closest('[data-bu-rail-pick]');
    if (railBtn) {
      handleRailPick(railBtn);
      return;
    }

    var regBtn = target.closest('[data-bu-est-regions]');
    if (regBtn && regBtn.tagName === 'BUTTON') {
      var est = regBtn.closest('[data-bu-estimator]');
      if (est) {
        est.querySelectorAll('button[data-bu-est-regions]').forEach(function (btn) {
          var active = btn === regBtn;
          btn.classList.toggle('is-active', active);
          if (btn.hasAttribute('aria-pressed')) btn.setAttribute('aria-pressed', active ? 'true' : 'false');
        });
        saveEstimatorState(est);
        updateEstimator(est);
      }
      return;
    }

    var scopeBtn = target.closest('[data-bu-usage-scope]');
    if (scopeBtn) {
      handleUsageScope(scopeBtn);
      return;
    }

    var presetChip = target.closest('[data-bu-preset-target]');
    if (presetChip) {
      handlePresetChip(presetChip);
    }
  });

  document.addEventListener('input', function (event) {
    var target = event.target;
    if (!target || !target.matches) return;

    if (target.matches('[data-bu-est-ops], [data-bu-est-storage], [data-bu-est-projects]')) {
      var est = target.closest('[data-bu-estimator]');
      if (est) {
        saveEstimatorState(est);
        updateEstimator(est);
      }
      return;
    }

    if (target.id === 'usage-budget-cap' || target.id === 'usage-storage-extra' || target.id === 'budget-cap' || target.id === 'storage-extra') {
      syncPresetChipsForInput(target);
      syncWorstCase();
    }
  });

  document.addEventListener('change', function (event) {
    var target = event.target;
    if (!target || !target.matches) return;

    if (target.matches('[data-bu-est-ops], [data-bu-est-storage], [data-bu-est-projects], [data-bu-est-regions]')) {
      var est = target.closest('[data-bu-estimator]');
      if (est) {
        saveEstimatorState(est);
        updateEstimator(est);
      }
      return;
    }

    if (target.matches('#billing-upgrade-dialog input[type="radio"]')) {
      var provOpt = target.closest('[data-bu-modal-provider]');
      var dialog = target.closest('dialog');
      if (provOpt && dialog) {
        dialog.querySelectorAll('[data-bu-modal-provider]').forEach(function (p) {
          p.classList.toggle('is-active', p === provOpt);
        });
        clearDialogError(dialog);
        syncUpgradeDialog(dialog);
      }
      return;
    }

    if (target.matches('#billing-upgrade-dialog select[id^="billing-provider-"], #billing-upgrade-dialog select[name="provider"]')) {
      var selDialog = target.closest('dialog');
      if (selDialog) {
        var chosen = target.value;
        selDialog.querySelectorAll('[data-bu-modal-provider]').forEach(function (p) {
          var id = (p.getAttribute('data-bu-modal-provider') || p.getAttribute('data-provider') || '').trim();
          p.classList.toggle('is-active', id === chosen);
        });
        clearDialogError(selDialog);
        syncUpgradeDialog(selDialog);
      }
      return;
    }

    if (target.matches('#billing-plans select[name="provider"]')) {
      var row = target.closest('tr');
      if (row) {
        var provider = target.value;
        row.querySelectorAll('[data-bu-price-cell]').forEach(function (cell) {
          applyPriceCellForRail(cell, provider, '');
        });
      }
      return;
    }

    if (target.id === 'usage-budget-cap' || target.id === 'usage-storage-extra' || target.id === 'budget-cap' || target.id === 'storage-extra') {
      syncPresetChipsForInput(target);
      syncWorstCase();
    }
  });

  document.addEventListener('submit', function (event) {
    var target = event.target;
    if (!target || !target.matches) return;
    if (target.matches('#billing-upgrade-dialog form')) {
      pendingDialogSubmit = true;
    }
  }, true);

  document.addEventListener('close', function (event) {
    var target = event.target;
    if (!target || target.id !== 'billing-upgrade-dialog') return;
    pendingDialogSubmit = false;
    target.removeAttribute('data-ignore-morph');
    clearDialogError(target);
    var opener = state.lastOpener;
    state.lastOpener = null;
    if (opener && opener.isConnected) {
      queueMicrotask(function () {
        var active = document.activeElement;
        if (!active || active === document.body || target.contains(active)) {
          opener.focus({ preventScroll: true });
        }
      });
    }
  }, true);

  document.addEventListener('keydown', function (event) {
    if (event.isComposing || event.defaultPrevented) return;
    if ((event.ctrlKey || event.metaKey) && event.key === 'Enter' && !event.altKey) {
      var dialog = document.getElementById('billing-upgrade-dialog');
      if (!dialog || !dialog.open) return;
      var form = dialog.querySelector('form');
      if (!form) return;
      var submitBtn = form.querySelector('[data-bu-modal-submit], button[type="submit"]');
      if (submitBtn && submitBtn.disabled) return;
      event.preventDefault();
      if (typeof form.requestSubmit === 'function') {
        form.requestSubmit(submitBtn || undefined);
      } else {
        form.submit();
      }
    }
  });

  document.addEventListener('datastar-fetch', function (event) {
    var detail = event.detail || {};
    var dialog = document.getElementById('billing-upgrade-dialog');
    if (!dialog || !dialog.open) return;
    var el = detail.el;
    var inDialog = el && dialog.contains(el);
    var type = detail.type;
    var argsRaw = detail.argsRaw || {};

    if (inDialog && type === 'started') {
      pendingDialogSubmit = true;
      clearDialogError(dialog);
      return;
    }

    if ((inDialog && (type === 'error' || type === 'retries-failed' || type === 'finished')) || argsRaw.selector === '#ts-toast') {
      queueMicrotask(function () {
        if (!dialog.open) return;
        var toastRegion = document.getElementById('ts-toast');
        var lastToast = toastRegion ? toastRegion.querySelector('.toast:last-child') : null;
        if (mirrorToastError(lastToast)) return;
        if (inDialog && (type === 'error' || type === 'retries-failed')) {
          showDialogError(dialog, fetchErrorMessage(argsRaw.status));
        }
      });
    }
  });

  document.addEventListener('mouseenter', function (event) {
    var target = event.target;
    if (!(target instanceof Element)) return;
    if (!target.matches('[data-bu-trend-slot], [data-bu-trend-bar]')) return;
    activateTrendSlot(target);
  }, true);

  document.addEventListener('mouseleave', function (event) {
    var target = event.target;
    if (!(target instanceof Element)) return;
    if (!target.matches('[data-bu-trend-slot], [data-bu-trend-bar]')) return;
    deactivateTrendSlot(target, event.relatedTarget);
  }, true);

  document.addEventListener('focusin', function (event) {
    var target = event.target;
    if (!(target instanceof Element)) return;
    var slot = target.closest('[data-bu-trend-slot], [data-bu-trend-bar]');
    if (!slot) return;
    activateTrendSlot(slot);
  });

  document.addEventListener('focusout', function (event) {
    var target = event.target;
    if (!(target instanceof Element)) return;
    var slot = target.closest('[data-bu-trend-slot], [data-bu-trend-bar]');
    if (!slot) return;
    deactivateTrendSlot(slot, event.relatedTarget);
  });

  window.addEventListener('hashchange', function () {
    lastUpgradeNavKey = '';
    handleUpgradeHash();
  });

  window.addEventListener('popstate', function () {
    lastUpgradeNavKey = '';
    scheduleMorphSync();
  });

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
