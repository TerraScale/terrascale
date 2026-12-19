let headings = [];
let links = [];
let current;
let scheduled = false;

function updateSection() {
  scheduled = false;
  if (!headings.length) return;
  let start = 0;
  let end = headings.length;
  while (start < end) {
    const middle = Math.floor((start + end) / 2);
    if (headings[middle].getBoundingClientRect().top <= 112) start = middle + 1;
    else end = middle;
  }
  const id = (headings[start - 1] ?? headings[0])?.id;
  if (current === id) return;
  current = id;
  for (const link of links) {
    const active = link.hash.slice(1) === id;
    if (!active) {
      link.removeAttribute('aria-current');
      link.classList.remove('is-active');
      continue;
    }
    link.setAttribute('aria-current', 'location');
    link.classList.add('is-active');
    const rail = link.closest('.docs-toc-desktop, .ts-legal-toc');
    if (!rail || !rail.offsetWidth) continue;
    const scroller = rail.closest('.docs-toc, .ts-legal-rail');
    const frame = scroller.getBoundingClientRect();
    const bounds = link.getBoundingClientRect();
    const bottom = frame.bottom - (scroller.querySelector('.ts-legal-rail-actions')?.offsetHeight || 0);
    if (bounds.top < frame.top) scroller.scrollTop += bounds.top - frame.top - 12;
    else if (bounds.bottom > bottom) scroller.scrollTop += bounds.bottom - bottom + 12;
  }
}

function scheduleUpdate() {
  if (scheduled) return;
  scheduled = true;
  requestAnimationFrame(updateSection);
}

function bindSections() {
  links = document.querySelectorAll('.docs-toc-link, .ts-legal-toc-link, .ts-legal-toc-mobile-link');
  headings = Array.from(new Set(Array.from(links, link => document.getElementById(link.hash.slice(1))).filter(Boolean)));
  current = null;
  scheduleUpdate();
}

window.addEventListener('scroll', scheduleUpdate, { passive: true });
window.addEventListener('resize', scheduleUpdate);
new ResizeObserver(scheduleUpdate).observe(document.body);
document.addEventListener('ts-docs-navigated', bindSections);
bindSections();
