export const ARTICLE_CATEGORIES = ['guides', 'changelog', 'architecture'] as const;

export type ArticleCategory = (typeof ARTICLE_CATEGORIES)[number];

export const DEFAULT_ARTICLE_LIMIT = 10;

export const MAX_ARTICLE_LIMIT = 20;

export const MAX_SEARCH_LENGTH = 80;

const ARTICLE_ID_PATTERN = /^[a-zA-Z0-9_-]{1,64}$/;

export interface PublicArticle {
  readonly id: string;
  readonly slug: string;
  readonly title: string;
  readonly summary: string;
  readonly category: ArticleCategory;
  readonly publishedAt: string;
  readonly updatedAt: string;
}

export function isArticleCategory(value: string): value is ArticleCategory {
  return (ARTICLE_CATEGORIES as readonly string[]).includes(value);
}

export function isValidArticleId(value: string): boolean {
  return ARTICLE_ID_PATTERN.test(value);
}

export function parseCategoryParam(
  raw: string | null,
): { readonly ok: true; readonly value: ArticleCategory | null } | { readonly ok: false; readonly message: string } {
  if (raw === null || raw.trim() === '') {
    return { ok: true, value: null };
  }
  const normalized = raw.trim().toLowerCase();
  if (!isArticleCategory(normalized)) {
    return { ok: false, message: `category must be one of: ${ARTICLE_CATEGORIES.join(', ')}` };
  }
  return { ok: true, value: normalized };
}

export function parseLimitParam(
  raw: string | null,
): { readonly ok: true; readonly value: number } | { readonly ok: false; readonly message: string } {
  if (raw === null || raw.trim() === '') {
    return { ok: true, value: DEFAULT_ARTICLE_LIMIT };
  }
  if (!/^\d+$/.test(raw.trim())) {
    return { ok: false, message: `limit must be an integer between 1 and ${MAX_ARTICLE_LIMIT}` };
  }
  const parsed = Number.parseInt(raw.trim(), 10);
  if (!Number.isSafeInteger(parsed) || parsed < 1 || parsed > MAX_ARTICLE_LIMIT) {
    return { ok: false, message: `limit must be an integer between 1 and ${MAX_ARTICLE_LIMIT}` };
  }
  return { ok: true, value: parsed };
}

export function parseSearchParam(
  raw: string | null,
): { readonly ok: true; readonly value: string | null } | { readonly ok: false; readonly message: string } {
  if (raw === null) {
    return { ok: true, value: null };
  }
  const trimmed = raw.trim();
  if (trimmed === '') {
    return { ok: true, value: null };
  }
  if (trimmed.length > MAX_SEARCH_LENGTH) {
    return { ok: false, message: `q must be at most ${MAX_SEARCH_LENGTH} characters` };
  }
  return { ok: true, value: trimmed };
}
