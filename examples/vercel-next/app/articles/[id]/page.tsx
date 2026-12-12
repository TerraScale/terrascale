import Link from 'next/link';
import { notFound } from 'next/navigation';
import { isValidArticleId } from '@/lib/schema';
import { getPublicArticle } from '@/lib/terrascale';

export const dynamic = 'force-dynamic';

export default async function ArticleDetailPage({
  params,
}: {
  readonly params: Promise<{ readonly id: string }>;
}) {
  const { id } = await params;
  if (!isValidArticleId(id)) {
    notFound();
  }
  const result = await getPublicArticle(id);
  if (!result.ok) {
    if (result.error.status === 404 || result.error.status === 400) {
      notFound();
    }
    return (
      <section className="panel" role="alert">
        <h1>Article unavailable</h1>
        <p className="muted">{result.error.message}</p>
        <p style={{ marginTop: '1rem' }}>
          <Link href="/">Back to catalog</Link>
        </p>
      </section>
    );
  }

  const article = result.data;
  return (
    <article className="panel">
      <div className="card-meta">
        <span>{article.category}</span>
        <span>{article.publishedAt}</span>
        <span>slug: {article.slug}</span>
      </div>
      <h1>{article.title}</h1>
      <p>{article.summary}</p>
      <p className="muted" style={{ marginTop: '1rem' }}>
        Updated {article.updatedAt}
      </p>
      <p style={{ marginTop: '1.25rem' }}>
        <Link href="/">Back to catalog</Link>
      </p>
    </article>
  );
}
