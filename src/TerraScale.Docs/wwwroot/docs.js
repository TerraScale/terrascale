(() => {
  const offset = 112;
  let frame = 0;

  function update() {
    frame = 0;
    const toc = document.getElementById('docs-toc');
    if (!toc) return;
    const links = Array.from(toc.querySelectorAll('a[href^="#"]'));
    if (links.length === 0) return;
    let current = links[0];
    const atEnd = window.innerHeight + window.scrollY >= document.documentElement.scrollHeight - 4;
    for (const link of links) {
      const target = document.getElementById(link.getAttribute('href').slice(1));
      if (!target) continue;
      if (atEnd || target.getBoundingClientRect().top - offset <= 0) current = link;
    }
    for (const link of links) {
      const on = link === current;
      link.classList.toggle('active', on);
      if (on) link.setAttribute('aria-current', 'location');
      else link.removeAttribute('aria-current');
    }
  }

  function schedule() {
    if (!frame) frame = requestAnimationFrame(update);
  }

  function revealActiveNav() {
    const sidebar = document.getElementById('docs-sidebar');
    const active = sidebar && sidebar.querySelector('.docs-nav-link.active');
    if (!sidebar || !active) return;
    const top = active.offsetTop - sidebar.clientHeight / 3;
    if (active.offsetTop + active.offsetHeight > sidebar.scrollTop + sidebar.clientHeight || active.offsetTop < sidebar.scrollTop) {
      sidebar.scrollTop = Math.max(0, top);
    }
  }

  const httpSections = new Set([
    'use-the-http-api', 'pick-a-target', 'register-and-sign-in', 'create-a-project-and-a-key-over-http',
    'create-a-database-and-a-collection', 'insert-documents', 'read-with-plain-gets',
    'query-with-a-json-body', 'keep-a-query-live', 'explore-the-api'
  ]);

  function followMovedSection() {
    if (location.pathname !== '/docs/quickstart') return;
    const id = location.hash.slice(1);
    if (!httpSections.has(id) && !/^quickstart-(cg|code)-[0-9]+$/.test(id)) return;
    const hash = id === 'use-the-http-api' ? '' : location.hash;
    location.replace('/docs/http-api' + location.search + hash);
  }

  let lastPage;
  function syncPage() {
    followMovedSection();
    const article = document.getElementById('docs-article');
    const page = article?.dataset.pageHref;
    if (!page || lastPage === page) return;
    lastPage = page;
    const canonical = document.querySelector('link[rel="canonical"]');
    canonical.href = new URL(page, canonical.href).href;
    document.querySelector('meta[property="og:url"]').content = canonical.href;
    document.querySelector('meta[property="og:title"]').content = article.dataset.pageTitle;
    for (const meta of document.querySelectorAll('meta[name="description"], meta[property="og:description"]')) {
      meta.content = article.dataset.pageDescription;
    }
  }

  function start() {
    syncPage();
    schedule();
    revealActiveNav();
    const observer = new MutationObserver(() => {
      syncPage();
      schedule();
      requestAnimationFrame(revealActiveNav);
    });
    const main = document.querySelector('.docs-main');
    if (main) observer.observe(main, { childList: true, subtree: true, attributes: true, attributeFilter: ['data-page-href'] });
  }

  window.addEventListener('scroll', schedule, { passive: true });
  window.addEventListener('resize', schedule);
  window.addEventListener('hashchange', () => {
    followMovedSection();
    schedule();
  });
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})();
