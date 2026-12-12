import { defineCollection, field, type CollectionFieldKey, type InferStoredDocument } from '@terrascale/sdk';
import {
  ARTICLE_CATEGORIES,
  isArticleCategory,
  type PublicArticle,
} from './public-types.ts';

export {
  ARTICLE_CATEGORIES,
  DEFAULT_ARTICLE_LIMIT,
  isArticleCategory,
  isValidArticleId,
  MAX_ARTICLE_LIMIT,
  MAX_SEARCH_LENGTH,
  parseCategoryParam,
  parseLimitParam,
  parseSearchParam,
  type ArticleCategory,
  type PublicArticle,
} from './public-types.ts';

export const articles = defineCollection({
  name: 'articles',
  mode: 'schema',
  fields: {
    slug: field.text({ required: true, unique: true, minLength: 1, maxLength: 80 }),
    title: field.text({ required: true, minLength: 1, maxLength: 160, searchable: true }),
    summary: field.text({ required: true, minLength: 1, maxLength: 400, searchable: true }),
    category: field.text({ required: true, allowedValues: ARTICLE_CATEGORIES }),
    published: field.bool({ required: true }),
    published_at: field.datetime({ required: true }),
    internal_notes: field.text({ maxLength: 1000 }),
  },
  indexes: [{ name: 'by_published_category_date', fields: ['published', 'category', 'published_at'] }],
});

export type ArticleDocument = InferStoredDocument<typeof articles>;

export type ArticleFieldKey = CollectionFieldKey<typeof articles>;

export const PUBLIC_ARTICLE_SELECT: readonly ArticleFieldKey[] = [
  'slug',
  'title',
  'summary',
  'category',
  'published_at',
];

export const PUBLIC_ARTICLE_GET_SELECT: readonly ArticleFieldKey[] = [
  'slug',
  'title',
  'summary',
  'category',
  'published',
  'published_at',
];

export function toPublicArticle(doc: ArticleDocument): PublicArticle | null {
  const category = doc.data.category;
  if (!isArticleCategory(category)) {
    return null;
  }
  return {
    id: doc.id,
    slug: doc.data.slug,
    title: doc.data.title,
    summary: doc.data.summary,
    category,
    publishedAt: doc.data.published_at,
    updatedAt: doc.updatedAt,
  };
}
