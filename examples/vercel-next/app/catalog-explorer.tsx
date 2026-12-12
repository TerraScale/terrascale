'use client';

import Link from 'next/link';
import { useState, type FormEvent } from 'react';
import {
  ARTICLE_CATEGORIES,
  DEFAULT_ARTICLE_LIMIT,
  MAX_SEARCH_LENGTH,
  type ArticleCategory,
  type PublicArticle,
} from '@/lib/public-types';

interface CatalogExplorerProps {
  readonly initialItems: readonly PublicArticle[];
  readonly initialTotal: number;
}

interface ArticlesApiResponse {
  readonly items?: readonly PublicArticle[];
  readonly total?: number;
  readonly error?: { readonly message?: string };
}

export function CatalogExplorer({ initialItems, initialTotal }: CatalogExplorerProps) {
  const [items, setItems] = useState<readonly PublicArticle[]>(initialItems);
  const [total, setTotal] = useState<number>(initialTotal);
  const [category, setCategory] = useState<ArticleCategory | null>(null);
  const [searchInput, setSearchInput] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function load(nextCategory: ArticleCategory | null, nextQuery: string): Promise<void> {
    setLoading(true);
    setError(null);
    const params = new URLSearchParams();
    params.set('limit', String(DEFAULT_ARTICLE_LIMIT));
    if (nextCategory !== null) {
      params.set('category', nextCategory);
    }
    const trimmed = nextQuery.trim();
    if (trimmed.length > 0) {
      params.set('q', trimmed);
    }
    try {
      const response = await fetch(`/api/articles?${params.toString()}`, {
        method: 'GET',
        headers: { accept: 'application/json' },
      });
      const payload = (await response.json()) as ArticlesApiResponse;
      if (!response.ok || !Array.isArray(payload.items)) {
        setError(payload.error?.message ?? 'Failed to load public articles.');
        return;
      }
      setItems(payload.items);
      setTotal(typeof payload.total === 'number' ? payload.total : payload.items.length);
    } catch {
      setError('Network error while loading public articles.');
    } finally {
      setLoading(false);
    }
  }

  function handleCategoryClick(nextCategory: ArticleCategory | null): void {
    setCategory(nextCategory);
    void load(nextCategory, searchInput);
  }

  function handleSearchSubmit(event: FormEvent<HTMLFormElement>): void {
    event.preventDefault();
    void load(category, searchInput);
  }

  return (
    <section>
      <div className="controls">
        <div className="chips" role="group" aria-label="Filter by category">
          <button
            type="button"
            className="chip"
            data-active={category === null}
            onClick={() => handleCategoryClick(null)}
          >
            all
          </button>
          {ARTICLE_CATEGORIES.map((value) => (
            <button
              key={value}
              type="button"
              className="chip"
              data-active={category === value}
              onClick={() => handleCategoryClick(value)}
            >
              {value}
            </button>
          ))}
        </div>
        <form className="search-form" onSubmit={handleSearchSubmit}>
          <input
            type="search"
            className="search-input"
            value={searchInput}
            maxLength={MAX_SEARCH_LENGTH}
            placeholder="Search public articles"
            aria-label="Search public articles"
            onChange={(event) => setSearchInput(event.target.value)}
          />
          <button type="submit" className="search-button" disabled={loading}>
            {loading ? 'Loading...' : 'Search'}
          </button>
        </form>
      </div>

      <p className="muted" style={{ marginBottom: '1rem' }}>
        Showing {items.length} of {total} published article{total === 1 ? '' : 's'}
      </p>

      {error !== null ? (
        <div className="panel" role="alert">
          <p className="muted">{error}</p>
        </div>
      ) : items.length === 0 ? (
        <div className="panel">
          <p className="muted">No published articles match this filter.</p>
        </div>
      ) : (
        <ul className="list">
          {items.map((article) => (
            <li key={article.id} className="card">
              <div className="card-meta">
                <span>{article.category}</span>
                <span>{article.publishedAt}</span>
              </div>
              <h2>
                <Link href={`/articles/${encodeURIComponent(article.id)}`}>{article.title}</Link>
              </h2>
              <p className="muted">{article.summary}</p>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
