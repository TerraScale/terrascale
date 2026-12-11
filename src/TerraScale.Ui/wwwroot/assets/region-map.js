(() => {
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');

  function highlight(map, pin) {
    const waves = map.querySelector('.ts-region-waves');
    waves.getAnimations({ subtree: true }).forEach(animation => animation.cancel());
    if (reducedMotion.matches) return;

    waves.style.setProperty('--origin-x', pin.style.left);
    waves.style.setProperty('--origin-y', pin.style.top);
    Array.from(waves.children).forEach((ring, index) => {
      ring.animate([
        { transform: 'scale(0.08)', opacity: 0 },
        { opacity: index ? 0.75 : 1, offset: 0.23 },
        { opacity: index ? 0.6 : 0.95, offset: 0.66 },
        { transform: 'scale(1)', opacity: 0 }
      ], { duration: 860, delay: index * 240, easing: 'ease-out' });
    });
  }

  document.addEventListener('click', event => {
    const button = event.target.closest('button.ts-region-pin, button.ts-region-name');
    if (!button) return;
    const map = button.closest('.ts-region-map');
    const picker = map.closest('#databases-create-regions');
    if (picker) {
      const input = Array.from(picker.querySelectorAll('input[name="regions"]'))
        .find(item => item.value.toLowerCase() === button.value);
      input?.click();
      return;
    }

    map.querySelectorAll('button[aria-pressed]').forEach(item => {
      item.setAttribute('aria-pressed', String(item.value === button.value));
    });
    highlight(map, map.querySelector('.ts-region-pin[aria-pressed="true"]'));
  });

  document.addEventListener('change', event => {
    const input = event.target;
    if (!input.matches('#databases-create-regions input[name="regions"]')) return;
    const map = input.closest('fieldset').querySelector('.ts-region-map');
    const pin = Array.from(map.querySelectorAll('.ts-region-pin'))
      .find(item => item.value === input.value.toLowerCase());
    if (!pin) return;
    pin.classList.toggle('active', input.checked);
    pin.setAttribute('aria-pressed', String(input.checked));
    highlight(map, pin);
  });
})();
