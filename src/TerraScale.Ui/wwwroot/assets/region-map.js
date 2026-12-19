(() => {
  const SVG_NS = 'http://www.w3.org/2000/svg';
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
  const regionInputSelector = '#databases-create-regions input[name="regions"], .ts-region-card input[type="checkbox"], .ts-region-card input[type="radio"], input[data-region-input]';

  function clamp(value, min, max) {
    return Math.min(max, Math.max(min, value));
  }

  function fmt(value) {
    return Number(value.toFixed(2)).toString();
  }

  function highlight(map, pin, subtle) {
    if (!map || !pin) return;
    const waves = map.querySelector('.ts-region-waves');
    if (!waves) return;
    waves.getAnimations({ subtree: true }).forEach(animation => animation.cancel());
    if (reducedMotion.matches) return;

    waves.style.setProperty('--origin-x', pin.style.left);
    waves.style.setProperty('--origin-y', pin.style.top);
    const isHex = map.classList.contains('ts-region-map-hex');
    const peak = subtle ? (isHex ? 0.62 : 0.55) : (isHex ? 0.98 : 0.92);
    const duration = subtle ? (isHex ? 680 : 720) : (isHex ? 860 : 880);
    const endScale = isHex ? (subtle ? 1.05 : 1.32) : 1;
    const delayStep = isHex ? 170 : 210;
    Array.from(waves.children).forEach((ring, index) => {
      ring.animate([
        { transform: isHex ? 'scale(0.16)' : 'scale(0.1)', opacity: 0 },
        { opacity: index ? peak * 0.76 : peak, offset: 0.22 },
        { opacity: index ? peak * 0.46 : peak * 0.74, offset: 0.62 },
        { transform: 'scale(' + endScale + ')', opacity: 0 }
      ], { duration, delay: index * delayStep, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    });

    if (isHex && !subtle) {
      const hex = pin.querySelector('.ts-region-hex');
      if (hex) {
        hex.getAnimations().forEach(animation => animation.cancel());
        hex.animate([
          { transform: 'scale(1)' },
          { transform: 'scale(1.36)', offset: 0.35 },
          { transform: 'scale(1)' }
        ], { duration: 320, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
      }
    }
  }

  function focusArcs(map, code) {
    if (!map) return;
    const arcsSvg = map.querySelector('.ts-region-arcs');
    if (!arcsSvg) return;
    const normalized = (code || '').toLowerCase();
    arcsSvg.classList.toggle('has-focus', Boolean(normalized));
    arcsSvg.querySelectorAll('.ts-region-arc-group').forEach(group => {
      const from = (group.dataset.arcFrom || '').toLowerCase();
      const to = (group.dataset.arcTo || '').toLowerCase();
      group.classList.toggle('is-arc-active', Boolean(normalized) && (from === normalized || to === normalized));
    });
  }

  function pinCoords(pin) {
    const rawX = Number(pin.dataset.mapX);
    const rawY = Number(pin.dataset.mapY);
    const x = Number.isFinite(rawX) ? rawX : (parseFloat(pin.style.left) * 119) / 100;
    const y = Number.isFinite(rawY) ? rawY : (parseFloat(pin.style.top) * 60) / 100;
    return {
      code: (pin.value || pin.dataset.region || '').toLowerCase(),
      x,
      y,
      name: pin.dataset.regionName || pin.getAttribute('aria-label') || '',
      country: pin.dataset.regionCountry || '',
      flag: pin.dataset.regionFlag || ''
    };
  }

  function createArcSpec(from, to, outward, centerX, centerY) {
    const mx = (from.x + to.x) / 2;
    const my = (from.y + to.y) / 2;
    const dx = to.x - from.x;
    const dy = to.y - from.y;
    const dist = Math.hypot(dx, dy);
    const lift = clamp(dist * 0.22, 3.2, 11.5);
    let cx;
    let cy;
    if (outward && dist > 0.001) {
      let nx = -dy / dist;
      let ny = dx / dist;
      const dot = (mx - centerX) * nx + (my - centerY) * ny;
      if (dot < 0) {
        nx = -nx;
        ny = -ny;
      }
      cx = clamp(mx + nx * lift, 2, 117);
      cy = clamp(my + ny * lift, 2, 58);
    } else {
      cx = mx;
      cy = clamp(my - lift, 2, 58);
    }
    const key = [from.code, to.code].sort().join(':');
    const path = 'M ' + fmt(from.x) + ' ' + fmt(from.y) + ' Q ' + fmt(cx) + ' ' + fmt(cy) + ' ' + fmt(to.x) + ' ' + fmt(to.y);
    return { key, from: from.code, to: to.code, path };
  }

  function buildArcSpecs(activePins) {
    if (activePins.length < 2) return [];
    const centerX = activePins.reduce((acc, item) => acc + item.x, 0) / activePins.length;
    const centerY = activePins.reduce((acc, item) => acc + item.y, 0) / activePins.length;
    const arcs = [];
    const fullMesh = activePins.length <= 5;
    for (let i = 0; i < activePins.length; i++) {
      const limit = fullMesh ? activePins.length : Math.min(activePins.length, i + 2);
      for (let j = i + 1; j < limit; j++) {
        arcs.push(createArcSpec(activePins[i], activePins[j], activePins.length >= 3, centerX, centerY));
      }
    }
    if (!fullMesh) {
      arcs.push(createArcSpec(activePins[0], activePins[activePins.length - 1], true, centerX, centerY));
    }
    return arcs;
  }

  function animateArcDraw(arcsSvg, pathEl, glowEl) {
    if (reducedMotion.matches) return;
    const svgLen = typeof pathEl.getTotalLength === 'function' ? pathEl.getTotalLength() : 0;
    if (svgLen <= 0) return;
    const rectWidth = arcsSvg.getBoundingClientRect().width;
    const scale = rectWidth > 0 ? rectWidth / 119 : 4;
    const pxLen = Math.max(24, Math.ceil(svgLen * scale));
    const dash = pxLen + ' ' + pxLen;
    pathEl.animate([
      { strokeDasharray: dash, strokeDashoffset: pxLen, opacity: 0.2 },
      { strokeDasharray: dash, strokeDashoffset: 0, opacity: 0.96 }
    ], { duration: 520, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    glowEl.animate([
      { strokeDasharray: dash, strokeDashoffset: pxLen, opacity: 0 },
      { strokeDasharray: dash, strokeDashoffset: 0, opacity: 0.28 }
    ], { duration: 520, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
  }

  function rebuildPickerArcs(map, animate) {
    if (!map) return;
    const arcsSvg = map.querySelector('.ts-region-arcs');
    if (!arcsSvg) return;
    const activePins = Array.from(map.querySelectorAll('button.ts-region-pin'))
      .filter(pin => pin.classList.contains('is-active') || pin.classList.contains('active') || pin.getAttribute('aria-pressed') === 'true')
      .map(pinCoords)
      .filter(item => item.code && Number.isFinite(item.x) && Number.isFinite(item.y));

    const specs = buildArcSpecs(activePins);
    const existing = new Map();
    arcsSvg.querySelectorAll('.ts-region-arc-group').forEach(group => {
      const key = [(group.dataset.arcFrom || '').toLowerCase(), (group.dataset.arcTo || '').toLowerCase()].sort().join(':');
      existing.set(key, group);
    });

    const nextKeys = new Set(specs.map(spec => spec.key));
    existing.forEach((group, key) => {
      if (!nextKeys.has(key)) group.remove();
    });

    const gradId = arcsSvg.dataset.arcGradient || arcsSvg.querySelector('linearGradient')?.id || '';
    for (const spec of specs) {
      const current = existing.get(spec.key);
      if (current) {
        current.dataset.arcFrom = spec.from;
        current.dataset.arcTo = spec.to;
        const glow = current.querySelector('.ts-region-arc-glow');
        const arc = current.querySelector('.ts-region-arc');
        if (glow) glow.setAttribute('d', spec.path);
        if (arc) arc.setAttribute('d', spec.path);
        continue;
      }

      const group = document.createElementNS(SVG_NS, 'g');
      group.setAttribute('class', 'ts-region-arc-group');
      group.dataset.arcFrom = spec.from;
      group.dataset.arcTo = spec.to;

      const glow = document.createElementNS(SVG_NS, 'path');
      glow.setAttribute('class', 'ts-region-arc-glow');
      glow.setAttribute('d', spec.path);
      glow.setAttribute('vector-effect', 'non-scaling-stroke');

      const arc = document.createElementNS(SVG_NS, 'path');
      arc.setAttribute('class', 'ts-region-arc');
      arc.setAttribute('d', spec.path);
      if (gradId) arc.setAttribute('stroke', 'url(#' + gradId + ')');
      arc.setAttribute('vector-effect', 'non-scaling-stroke');

      group.appendChild(glow);
      group.appendChild(arc);
      arcsSvg.appendChild(group);
      if (animate) animateArcDraw(arcsSvg, arc, glow);
    }
  }

  function showTooltip(pin) {
    const text = pin.dataset.regionTooltip || pin.getAttribute('aria-label');
    if (!text) return;
    let tip = pin.querySelector('.ts-region-tooltip');
    if (!tip) {
      tip = document.createElement('span');
      tip.className = 'ts-region-tooltip';
      tip.setAttribute('role', 'tooltip');
      pin.appendChild(tip);
    }
    tip.textContent = text;
    tip.hidden = false;
    placeTooltip(pin, tip);
  }

  function tooltipBounds(pin) {
    const map = pin.closest('.ts-region-map');
    const viewport = { left: 0, top: 0, right: document.documentElement.clientWidth, bottom: document.documentElement.clientHeight };
    if (!map) return viewport;
    const rect = map.getBoundingClientRect();
    const style = getComputedStyle(map);
    const inset = 6;
    return {
      left: Math.max(viewport.left, rect.left + parseFloat(style.borderLeftWidth) + inset),
      top: Math.max(viewport.top, rect.top + parseFloat(style.borderTopWidth) + inset),
      right: Math.min(viewport.right, rect.right - parseFloat(style.borderRightWidth) - inset),
      bottom: Math.min(viewport.bottom, rect.bottom - parseFloat(style.borderBottomWidth) - inset)
    };
  }

  function placeTooltip(pin, tip) {
    tip.style.removeProperty('--tip-shift-x');
    tip.style.removeProperty('--tip-shift-y');
    tip.classList.remove('is-wrapped');
    tip.style.removeProperty('max-width');
    const bounds = tooltipBounds(pin);
    const available = Math.max(0, Math.floor(bounds.right - bounds.left));
    if (tip.getBoundingClientRect().width > available) {
      tip.style.maxWidth = available + 'px';
      tip.classList.add('is-wrapped');
    }
    const rect = tip.getBoundingClientRect();
    let x = 0;
    let y = 0;
    if (rect.left < bounds.left) x = bounds.left - rect.left;
    else if (rect.right > bounds.right) x = bounds.right - rect.right;
    if (rect.top < bounds.top) y = bounds.top - rect.top;
    else if (rect.bottom > bounds.bottom) y = bounds.bottom - rect.bottom;
    if (x) tip.style.setProperty('--tip-shift-x', Math.round(x) + 'px');
    if (y) tip.style.setProperty('--tip-shift-y', Math.round(y) + 'px');
  }

  function visibleTooltip(pin) {
    const tip = pin?.querySelector('.ts-region-tooltip');
    return tip && !tip.hidden ? tip : null;
  }

  function hideTooltip(pin) {
    const tip = pin?.querySelector('.ts-region-tooltip');
    if (tip) tip.hidden = true;
  }

  function pickerScope(map) {
    const target = map.dataset.regionPicker;
    const byId = target ? document.getElementById(target) : null;
    if (byId && byId !== map) return byId;
    return map.parentElement?.closest('#databases-create-regions, [data-region-picker], fieldset, form') || null;
  }

  function scopeForInput(input) {
    return input.closest('#databases-create-regions, [data-region-picker], fieldset, form') || null;
  }

  function mapForInput(input) {
    const scope = scopeForInput(input);
    if (!scope) return null;
    const inner = scope.querySelector('.ts-region-map');
    if (inner) return inner;
    return scope.id ? document.querySelector('.ts-region-map[data-region-picker="' + CSS.escape(scope.id) + '"]') : null;
  }

  function collectScopeSelection(scope, map) {
    const checkedInputs = Array.from(scope.querySelectorAll('input[name="regions"], input[data-region-input], .ts-region-card input[type="checkbox"], .ts-region-card input[type="radio"]'))
      .filter(input => input.checked && input.value);
    const seen = new Set();
    const selected = [];
    const regions = [];
    for (const input of checkedInputs) {
      const code = input.value.toLowerCase();
      if (seen.has(code)) continue;
      seen.add(code);
      selected.push(code);
      const pin = map ? Array.from(map.querySelectorAll('button.ts-region-pin')).find(item => (item.value || '').toLowerCase() === code) : null;
      const card = input.closest('.ts-region-card');
      const cardFlag = card?.querySelector('.ts-region-flag')?.getAttribute('src') || '';
      const cardName = card?.querySelector('.ts-region-name')?.textContent?.trim() || '';
      const cardCountry = card?.querySelector('.ts-region-detail')?.textContent?.trim() || '';
      regions.push({
        code,
        name: pin?.dataset.regionName || cardName || code.toUpperCase(),
        country: pin?.dataset.regionCountry || cardCountry || '',
        flag: pin?.dataset.regionFlag || cardFlag || ''
      });
    }
    const meshMode = selected.length === 0 ? 'plan-default' : selected.length === 1 ? 'single-region' : 'multi-region-mesh';
    return {
      selected,
      regions,
      count: selected.length,
      meshMode,
      hasBackupAnchor: selected.includes('gru')
    };
  }

  function emitRegionsChange(scope, map, changedCode, checked) {
    if (!scope) return;
    const state = collectScopeSelection(scope, map);
    scope.dispatchEvent(new CustomEvent('ts-regions-change', {
      bubbles: true,
      detail: {
        selected: state.selected,
        regions: state.regions,
        count: state.count,
        meshMode: state.meshMode,
        hasBackupAnchor: state.hasBackupAnchor,
        changed: changedCode || null,
        checked: typeof checked === 'boolean' ? checked : null
      }
    }));
  }

  function syncCardState(input, options) {
    const animate = options?.animate !== false;
    const emit = options?.emit !== false;
    const rebuild = options?.rebuild !== false;
    const card = input.closest('.ts-region-card');
    if (card) {
      card.classList.toggle('is-selected', input.checked);
      card.classList.toggle('active', input.checked);
    }
    const scope = scopeForInput(input);
    const map = mapForInput(input);
    const code = (input.value || '').toLowerCase();
    let pin = null;
    if (map) {
      map.querySelectorAll('button.ts-region-pin, button.ts-region-name').forEach(item => {
        if ((item.value || '').toLowerCase() !== code) return;
        item.classList.toggle('is-selected', input.checked);
        item.setAttribute('aria-pressed', String(input.checked));
        if (item.classList.contains('ts-region-pin')) {
          item.classList.toggle('active', input.checked);
          item.classList.toggle('is-active', input.checked);
          pin = item;
        }
      });
      if (rebuild) rebuildPickerArcs(map, animate);
      if (pin && animate) {
        highlight(map, pin, false);
        const activeCount = map.querySelectorAll('button.ts-region-pin.is-active').length;
        focusArcs(map, activeCount === 1 && input.checked ? code : '');
      }
    }
    if (scope && emit) {
      emitRegionsChange(scope, map, code, input.checked);
    }
    return pin;
  }

  function findRegionInput(map, code) {
    const scope = pickerScope(map);
    if (!scope) return null;
    return Array.from(scope.querySelectorAll('input[name="regions"], input[data-region-input], .ts-region-card input[type="checkbox"], .ts-region-card input[type="radio"]'))
      .find(item => item.value.toLowerCase() === code) || null;
  }

  function syncAllScopes() {
    const scopes = new Set();
    document.querySelectorAll(regionInputSelector).forEach(input => {
      const scope = scopeForInput(input);
      if (scope) scopes.add(scope);
    });
    scopes.forEach(scope => {
      const inputs = Array.from(scope.querySelectorAll(regionInputSelector));
      let map = null;
      inputs.forEach(input => {
        if (!map) map = mapForInput(input);
        syncCardState(input, { animate: false, emit: false, rebuild: false });
      });
      if (map) rebuildPickerArcs(map, false);
      emitRegionsChange(scope, map, null, null);
    });
  }

  document.addEventListener('click', event => {
    const button = event.target?.closest?.('button.ts-region-pin, button.ts-region-name');
    if (!button) return;
    const map = button.closest('.ts-region-map');
    if (!map) return;
    const code = (button.value || '').toLowerCase();
    const input = findRegionInput(map, code);
    if (input) {
      input.click();
      return;
    }

    map.querySelectorAll('button.ts-region-pin, button.ts-region-name').forEach(item => {
      const pressed = (item.value || '').toLowerCase() === code;
      if (item.hasAttribute('aria-pressed')) {
        item.setAttribute('aria-pressed', String(pressed));
      }
      item.classList.toggle('is-selected', pressed);
      const card = item.closest('.ts-region-card');
      if (card) card.classList.toggle('is-selected', pressed);
    });
    const selectedPin = Array.from(map.querySelectorAll('.ts-region-pin'))
      .find(item => (item.value || '').toLowerCase() === code);
    highlight(map, selectedPin, false);
    focusArcs(map, code);
  });

  document.addEventListener('change', event => {
    const input = event.target;
    if (!input?.matches?.(regionInputSelector)) {
      return;
    }
    if (input.type === 'radio') {
      const group = input.closest('fieldset, form') || document;
      const scope = scopeForInput(input);
      const map = mapForInput(input);
      let checkedPin = null;
      group.querySelectorAll('input[type="radio"][name="' + CSS.escape(input.name) + '"]').forEach(radio => {
        const pin = syncCardState(radio, { animate: false, emit: false, rebuild: false });
        if (radio.checked && pin) checkedPin = pin;
      });
      if (map) {
        rebuildPickerArcs(map, true);
        if (checkedPin) highlight(map, checkedPin, false);
        focusArcs(map, input.checked ? (input.value || '').toLowerCase() : '');
      }
      if (scope) emitRegionsChange(scope, map, (input.value || '').toLowerCase(), input.checked);
    } else {
      syncCardState(input, { animate: true, emit: true, rebuild: true });
    }
  });

  document.addEventListener('pointerenter', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    const map = pin.closest('.ts-region-map');
    showTooltip(pin);
    highlight(map, pin, true);
    focusArcs(map, pin.value || pin.dataset.region);
  }, true);

  document.addEventListener('pointerleave', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    if (!pin.matches(':focus-visible')) {
      hideTooltip(pin);
      const map = pin.closest('.ts-region-map');
      const selected = map ? map.querySelectorAll('.ts-region-pin.is-selected') : [];
      focusArcs(map, selected.length === 1 ? (selected[0].value || selected[0].dataset.region) : '');
    }
  }, true);

  document.addEventListener('focusin', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    const map = pin.closest('.ts-region-map');
    showTooltip(pin);
    highlight(map, pin, true);
    focusArcs(map, pin.value || pin.dataset.region);
  });

  document.addEventListener('focusout', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    hideTooltip(pin);
    const map = pin.closest('.ts-region-map');
    const selected = map ? map.querySelectorAll('.ts-region-pin.is-selected') : [];
    focusArcs(map, selected.length === 1 ? (selected[0].value || selected[0].dataset.region) : '');
  });

  document.addEventListener('keydown', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    if (event.key === 'Escape') {
      if (!visibleTooltip(pin)) return;
      event.preventDefault();
      event.stopPropagation();
      hideTooltip(pin);
      return;
    }
    if (!['ArrowRight', 'ArrowDown', 'ArrowLeft', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
    const stage = pin.closest('.ts-region-stage');
    if (!stage) return;
    const pins = Array.from(stage.querySelectorAll('button.ts-region-pin'));
    if (pins.length < 2) return;
    event.preventDefault();
    const index = pins.indexOf(pin);
    let next = index;
    if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = (index + 1) % pins.length;
    else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = (index - 1 + pins.length) % pins.length;
    else if (event.key === 'Home') next = 0;
    else if (event.key === 'End') next = pins.length - 1;
    pins[next].focus();
  });

  addEventListener('resize', () => {
    document.querySelectorAll('.ts-region-pin > .ts-region-tooltip:not([hidden])').forEach(tip => placeTooltip(tip.parentElement, tip));
  });

  document.addEventListener('DOMContentLoaded', syncAllScopes);
})();
