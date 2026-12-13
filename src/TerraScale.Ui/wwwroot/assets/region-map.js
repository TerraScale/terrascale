(() => {
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');

  function highlight(map, pin, subtle) {
    if (!map || !pin) return;
    const waves = map.querySelector('.ts-region-waves');
    if (!waves) return;
    waves.getAnimations({ subtree: true }).forEach(animation => animation.cancel());
    if (reducedMotion.matches) return;

    waves.style.setProperty('--origin-x', pin.style.left);
    waves.style.setProperty('--origin-y', pin.style.top);
    const peak = subtle ? 0.55 : 0.92;
    const duration = subtle ? 720 : 880;
    Array.from(waves.children).forEach((ring, index) => {
      ring.animate([
        { transform: 'scale(0.1)', opacity: 0 },
        { opacity: index ? peak * 0.72 : peak, offset: 0.24 },
        { opacity: index ? peak * 0.48 : peak * 0.78, offset: 0.64 },
        { transform: 'scale(1)', opacity: 0 }
      ], { duration, delay: index * 210, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    });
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
  }

  function hideTooltip(pin) {
    const tip = pin?.querySelector('.ts-region-tooltip');
    if (tip) tip.hidden = true;
  }

  function syncCardState(input) {
    const card = input.closest('.ts-region-card');
    if (card) {
      card.classList.toggle('is-selected', input.checked);
      card.classList.toggle('active', input.checked);
    }
    const scope = input.closest('fieldset, form, [data-region-picker], #databases-create-regions');
    const map = scope?.querySelector('.ts-region-map');
    if (!map) return;
    const code = input.value.toLowerCase();
    const pin = Array.from(map.querySelectorAll('.ts-region-pin'))
      .find(item => (item.value || '').toLowerCase() === code);
    if (!pin) return;
    pin.classList.toggle('active', input.checked);
    pin.classList.toggle('is-selected', input.checked);
    pin.setAttribute('aria-pressed', String(input.checked));
    highlight(map, pin, false);
    focusArcs(map, input.checked ? code : '');
  }

  function findRegionInput(map, code) {
    const scope = map.closest('#databases-create-regions, [data-region-picker], fieldset, form');
    if (!scope) return null;
    return Array.from(scope.querySelectorAll('input[name="regions"], input[data-region-input]'))
      .find(item => item.value.toLowerCase() === code);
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
    if (!input?.matches?.('#databases-create-regions input[name="regions"], .ts-region-card input[type="checkbox"], .ts-region-card input[type="radio"], input[data-region-input]')) {
      return;
    }
    if (input.type === 'radio') {
      const group = input.closest('fieldset, form') || document;
      group.querySelectorAll('input[type="radio"][name="' + CSS.escape(input.name) + '"]').forEach(syncCardState);
    } else {
      syncCardState(input);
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
      const selected = map?.querySelector('.ts-region-pin.is-selected');
      focusArcs(map, selected ? (selected.value || selected.dataset.region) : '');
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
    const selected = map?.querySelector('.ts-region-pin.is-selected');
    focusArcs(map, selected ? (selected.value || selected.dataset.region) : '');
  });

  document.addEventListener('keydown', event => {
    const pin = event.target?.closest?.('.ts-region-pin');
    if (!pin) return;
    if (event.key === 'Escape') {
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

  document.addEventListener('DOMContentLoaded', () => {
    document.querySelectorAll('.ts-region-card input:checked').forEach(syncCardState);
  });
})();
