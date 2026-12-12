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
    if (map.closest('ts-region-picker')) return;

    map.querySelectorAll('button[aria-pressed]').forEach(item => {
      item.setAttribute('aria-pressed', String(item.value === button.value));
    });
    highlight(map, map.querySelector('.ts-region-pin[aria-pressed="true"]'));
  });

  function trails(points) {
    if (points.length < 2) return [];
    const cx = points.reduce((sum, p) => sum + p.x, 0) / points.length;
    const cy = points.reduce((sum, p) => sum + p.y, 0) / points.length;
    points.sort((a, b) => Math.atan2(a.y - cy, a.x - cx) - Math.atan2(b.y - cy, b.x - cx));
    return points.slice(0, points.length === 2 ? 1 : points.length).map((a, index) => {
      const b = points[(index + 1) % points.length];
      const dx = b.x - a.x;
      const dy = b.y - a.y;
      const bend = points.length === 2 && dx > 0 ? -0.48 : 0.48;
      const steps = Math.ceil(Math.hypot(dx, dy));
      return Array.from({ length: steps }, (_, i) => {
        const t = i / steps;
        const offset = t * (1 - t) * bend;
        return { x: a.x + t * dx + offset * dy, y: a.y + t * dy - offset * dx, t };
      });
    });
  }

  function animatePlacement(canvas, points, changed, busy) {
    const ctx = canvas.getContext('2d');
    if (!ctx) return;
    const links = trails(points);
    const style = getComputedStyle(canvas);
    const started = performance.now();
    let frame;
    ctx.setTransform(10, 0, 0, 10, 0, 0);
    function dot(x, y, alpha, grow) {
      ctx.globalAlpha = alpha;
      ctx.beginPath();
      ctx.arc(x, y, 0.24 * (1 + grow), 0, 2 * Math.PI);
      ctx.fill();
    }
    function wave(point, t, radius, width) {
      const reach = radius * (1 - (1 - t) ** 2);
      const amplitude = (1 - t) ** 1.3;
      for (let row = 0; row < 70; row++) {
        const y = row * Math.sqrt(3) / 2;
        if (Math.abs(y - point.y) > reach + width) continue;
        for (let x = row % 2 ? 0 : 0.5; x < 119; x++) {
          const offset = (Math.hypot(x - point.x, y - point.y) - reach) / width;
          if (Math.abs(offset) >= 1) continue;
          const strength = (1 - offset * offset) ** 2 * amplitude;
          dot(x, y, strength * 0.7, strength * 0.55);
        }
      }
    }
    function draw(now) {
      const age = now - started;
      const still = reducedMotion.matches;
      const progress = still || busy ? 1 : Math.min(1, age / 420);
      const beat = busy && !still ? ((age % 1400) / 1400) * 1.3 - 0.15 : -1;
      ctx.clearRect(0, 0, 119, 60);
      ctx.fillStyle = style.color;
      for (const line of links) {
        for (const { x, y, t } of line) {
          if (t > progress * progress * (3 - 2 * progress)) break;
          const gap = Math.min(Math.abs(t - beat), Math.abs(1 - t - beat));
          const grow = gap < 0.14 ? (1 - gap / 0.14) ** 2 : 0;
          dot(x, y, Math.min(1, 0.8 + grow), grow * 0.7);
        }
      }
      if (still) return;
      if (busy && points.length) {
        for (let turn = Math.floor(age / 1150); turn >= 0 && age - turn * 1150 < 1700; turn--) {
          wave(points[turn % points.length], (age - turn * 1150) / 1700, 96, 4.4);
        }
      } else if (changed && age < 820) {
        wave(changed, age / 820, 62, 3.6);
      } else if (progress === 1) return;
      frame = requestAnimationFrame(draw);
    }
    frame = requestAnimationFrame(draw);
    return () => cancelAnimationFrame(frame);
  }

  customElements.define('ts-region-picker', class extends HTMLElement {
    connectedCallback() {
      const form = this.closest('form');
      const dialog = this.closest('dialog');
      if (!form || !dialog) return;
      const live = new AbortController();
      const options = { signal: live.signal };
      const inputs = [...this.querySelectorAll('input[name="regions"]')];
      const status = this.querySelector('[data-region-status]');
      const sync = changedCode => {
        this.stop?.();
        if (!this.isConnected) return;
        const selected = new Set(inputs.filter(input => !input.disabled).map(input => input.value.toLowerCase()));
        status.textContent = selected.size + ' of ' + inputs.length + ' selected';
        for (const location of this.querySelectorAll('[data-location]')) {
          location.hidden = !selected.has(location.dataset.location);
        }
        const points = [];
        let changed;
        for (const pin of this.querySelectorAll('.ts-region-pin, .ts-region-name')) {
          const on = selected.has(pin.value);
          pin.classList.toggle('active', on);
          pin.setAttribute('aria-pressed', String(on));
          if (!pin.classList.contains('ts-region-pin')) continue;
          const point = { x: parseFloat(pin.style.left) * 1.19, y: parseFloat(pin.style.top) * 0.6 };
          if (on) points.push(point);
          if (changedCode === pin.value) changed = point;
        }
        const canvas = this.querySelector('canvas');
        if (canvas && dialog.open) this.stop = animatePlacement(canvas, points, changed, form.inert);
      };
      this.addEventListener('click', event => {
        const pin = event.target.closest('button.ts-region-pin, button.ts-region-name');
        if (!pin) return;
        const input = inputs.find(item => item.value.toLowerCase() === pin.value);
        if (!input) return;
        if (!input.disabled && inputs.every(item => item === input || item.disabled)) {
          status.textContent = 'Keep at least one region selected.';
          return;
        }
        input.disabled = !input.disabled;
        sync(pin.value);
      }, options);
      form.addEventListener('reset', event => queueMicrotask(() => {
        if (event.defaultPrevented) return;
        inputs.forEach(input => { input.disabled = false; });
        sync();
      }), options);
      reducedMotion.addEventListener('change', sync, options);
      const observer = new MutationObserver(() => sync());
      observer.observe(form, { attributes: true, attributeFilter: ['inert'] });
      observer.observe(dialog, { attributes: true, attributeFilter: ['open'] });
      this.dispose = () => {
        live.abort();
        observer.disconnect();
        this.stop?.();
      };
      sync();
    }

    disconnectedCallback() {
      this.dispose?.();
    }
  });

  const regionTimings = new Map();

  async function measureRegion(url) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), 3000);
    const start = performance.now();
    try {
      const response = await fetch(url, {
        method: 'HEAD', mode: 'no-cors', referrerPolicy: 'no-referrer',
        cache: 'no-store', credentials: 'omit', signal: controller.signal
      });
      if (response.ok || response.type === 'opaque') return Math.max(1, Math.round(performance.now() - start));
    } catch {
      return null;
    } finally {
      clearTimeout(timer);
    }
    return null;
  }

  async function sampleLatency(url, first) {
    const ms = await measureRegion(url);
    if (!first || ms === null || document.hidden) return ms;
    return await measureRegion(url) ?? ms;
  }

  async function pingRegions() {
    if (document.hidden) return;
    const readings = document.querySelectorAll('[data-region-ping]');
    if (!readings.length) return;
    const now = performance.now();
    const sample = new Map();
    for (const reading of readings) {
      const url = reading.dataset.regionPing;
      if (!url || sample.has(url)) continue;
      let timing = regionTimings.get(url);
      if (!timing || now - timing.start >= 30000) {
        timing = { start: now, result: sampleLatency(url, !timing) };
        regionTimings.set(url, timing);
      }
      sample.set(url, timing.result);
    }
    const times = new Map(await Promise.all([...sample].map(async ([url, result]) => [url, await result])));
    const measured = [...times.values()].filter(ms => ms !== null);
    const fastest = measured.length > 1 ? Math.min(...measured) : null;
    for (const reading of readings) {
      const ms = times.get(reading.dataset.regionPing);
      if (!reading.isConnected || ms === undefined) continue;
      reading.dataset.pingState = ms === null ? 'unknown' : ms < 100 ? 'good' : ms < 250 ? 'fair' : 'slow';
      if (ms !== null && ms === fastest) reading.dataset.fastest = 'true';
      else delete reading.dataset.fastest;
      const text = reading.querySelector('[data-ping-text]');
      const value = ms === null ? '—' : ms + ' ms';
      if (text && text.textContent !== value) text.textContent = value;
      const pin = reading.closest('.ts-region-pin');
      if (pin) pin.setAttribute('aria-description', ms === null ? 'Latency unavailable' : 'Round trip: ' + value);
    }
  }

  if (document.body.matches('.landing-page, .app-page')) {
    pingRegions();
    document.addEventListener('visibilitychange', pingRegions);
    setInterval(pingRegions, 30000);
    if (document.body.classList.contains('app-page')) {
      const observer = new MutationObserver(records => {
        if (records.some(record => [...record.addedNodes].some(node =>
          node.nodeType === 1 && (node.matches('[data-region-ping]') || node.querySelector('[data-region-ping]'))
        ) || record.type === 'attributes')) pingRegions();
      });
      observer.observe(document.body, { childList: true, subtree: true, attributeFilter: ['data-region-ping'] });
    }
  }
})();
