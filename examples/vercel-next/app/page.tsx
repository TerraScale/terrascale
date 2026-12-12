import { DEFAULT_ARTICLE_LIMIT } from '@/lib/schema';
import { getPublicCatalog, getRuntimeConfigStatus } from '@/lib/terrascale';
import { CatalogExplorer } from './catalog-explorer';

export const dynamic = 'force-dynamic';

export default async function HomePage() {
  const status = getRuntimeConfigStatus();
  const catalog = status.configured ? await getPublicCatalog({ limit: DEFAULT_ARTICLE_LIMIT }) : null;

  return (
    <>
      <header className="header">
        <h1>TerraScale + Vercel Next.js Starter</h1>
        <p className="muted">
          Server-only API key bindings, explicit public field projection, and CDN-friendly canonical GET reads on database{' '}
          <code>{status.database}</code>.
        </p>
      </header>

      {!status.configured ? (
        <section className="panel">
          <h2>Configure server environment</h2>
          <p className="muted">
            Set server-only environment variables in <code>.env.local</code> or your Vercel project settings:
          </p>
          <ul className="code-list">
            <li>
              <code>TS_URL=https://terrascale.tech</code>
            </li>
            <li>
              <code>TS_DATABASE=main</code>
            </li>
            <li>
              <code>TS_KEY=ts_key_...</code>
            </li>
          </ul>
          <p className="muted" style={{ marginTop: '0.75rem' }}>
            Then run <code>npm run seed</code> to create the <code>articles</code> collection and sample documents.
          </p>
        </section>
      ) : catalog === null || !catalog.ok ? (
        <section className="panel" role="alert">
          <h2>Unable to load catalog</h2>
          <p className="muted">{catalog?.error.message ?? 'Unexpected error while loading public articles.'}</p>
        </section>
      ) : (
        <CatalogExplorer initialItems={catalog.data.items} initialTotal={catalog.data.total} />
      )}
    </>
  );
}
