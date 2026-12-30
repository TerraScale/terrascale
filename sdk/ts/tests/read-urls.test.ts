import { beforeEach, describe, expect, test } from 'bun:test';
import { createClient } from '../src/client.js';

const base = 'http://sdk.invalid/projects/p/databases/d/collections/posts';
const open = '%7B%22field%22%3A%22status%22%2C%22op%22%3A%22Eq%22%2C%22value%22%3A%22open%22%7D';

const urls: string[] = [];

const posts = createClient({
  url: 'http://sdk.invalid',
  apiKey: 'k',
  fetch: (input, init) => {
    urls.push(`${init?.method ?? 'GET'} ${input}`);
    return Promise.resolve(Response.json({ items: [], total: 0, nextCursor: null, count: 0 }));
  },
}).db('p', 'd').collection('posts');

beforeEach(() => {
  urls.length = 0;
});

describe('GET addresses are the cache key of the CDN, so every caller must build the same one', () => {
  test('get', async () => {
    await posts.get('a', { include: ['author', 'team'], select: ['title', 'score'] });
    await posts.get('a', { select: ['title', 'score'], include: ['author', 'team'] });
    const expected = `GET ${base}/documents/a?include=author%2Cteam&select=title%2Cscore`;
    expect(urls).toEqual([expected, expected]);
  });

  test('getMany', async () => {
    await posts.getMany(['b', 'a'], { select: ['title'], include: ['author'] });
    await posts.getMany(['a', 'b', 'a'], { include: ['author'], select: ['title'] });
    const ids = '%7B%22field%22%3A%22id%22%2C%22op%22%3A%22In%22%2C%22value%22%3A%5B%22a%22%2C%22b%22%5D%7D';
    const expected = `GET ${base}/documents?include=author&includeTotal=false&limit=2&select=title&where=${ids}`;
    expect(urls).toEqual([expected, expected]);
  });

  test('list', async () => {
    await posts.list({
      where: { op: 'Eq', field: 'status', value: 'open' },
      sort: ['-score', 'title'],
      select: ['title', 'score'],
      offset: 5,
      limit: 20,
      includeTotal: false,
      include: ['author', 'team'],
      cursor: 'c1',
    });
    await posts.list({
      cursor: 'c1',
      include: ['author', 'team'],
      includeTotal: false,
      limit: 20,
      offset: 5,
      select: ['title', 'score'],
      sort: ['-score', 'title'],
      where: { value: 'open', field: 'status', op: 'Eq' },
    });
    const expected = `GET ${base}/documents?cursor=c1&include=author%2Cteam&includeTotal=false&limit=20&offset=5&select=title%2Cscore&sort=-score%2Ctitle&where=${open}`;
    expect(urls).toEqual([expected, expected]);
  });

  test('query', async () => {
    await posts.query().whereEq('status', 'open').sort('score', 'desc').select('title').offset(5).limit(20).include('author').cursor('c1').includeTotal(false).run();
    await posts.query().includeTotal(false).cursor('c1').include('author').limit(20).offset(5).select('title').sort('score', 'desc').whereEq('status', 'open').run();
    const expected = `GET ${base}/documents?cursor=c1&include=author&includeTotal=false&limit=20&offset=5&select=title&sort=-score&where=${open}`;
    expect(urls).toEqual([expected, expected]);
  });

  test('count', async () => {
    await posts.count({ op: 'Eq', field: 'status', value: 'open' });
    await posts.count({ value: 'open', field: 'status', op: 'Eq' });
    const expected = `GET ${base}/count?where=${open}`;
    expect(urls).toEqual([expected, expected]);
  });

  test('search', async () => {
    await posts.search('red shoes', { where: { op: 'Eq', field: 'status', value: 'open' }, select: ['title'], offset: 5, limit: 10, includeTotal: false, include: ['author'] });
    await posts.search('red shoes', { include: ['author'], includeTotal: false, limit: 10, offset: 5, select: ['title'], where: { value: 'open', field: 'status', op: 'Eq' } });
    const expected = `GET ${base}/search?include=author&includeTotal=false&limit=10&offset=5&q=red+shoes&select=title&where=${open}`;
    expect(urls).toEqual([expected, expected]);
  });

  test('search with match, languages and scores, and searchIds', async () => {
    await posts.search('red shoes', { scores: true, match: 'any', languages: ['pt', 'en'], limit: 200 });
    await posts.searchIds('red shoes', { offset: 5, match: 'any', limit: 1000, languages: ['en'], includeTotal: false });
    await posts.searchIds('red shoes', { vector: { field: 'embedding', vector: [0.5, 1] } });
    expect(urls).toEqual([
      `GET ${base}/search?languages=pt%2Cen&limit=200&match=any&q=red+shoes&scores=true`,
      `GET ${base}/search?idsOnly=true&includeTotal=false&languages=en&limit=1000&match=any&offset=5&q=red+shoes`,
      `POST ${base}/search`,
    ]);
  });

  test('export', async () => {
    await posts.export({ limit: 100, select: ['title'], sort: ['-score', 'title'], where: { op: 'Eq', field: 'status', value: 'open' }, format: 'json' });
    await posts.export({ format: 'json', where: { value: 'open', field: 'status', op: 'Eq' }, sort: ['-score', 'title'], select: ['title'], limit: 100 });
    const expected = `GET ${base}/export?format=json&where=${open}&sort=-score%2Ctitle&select=title&limit=100`;
    expect(urls).toEqual([expected, expected]);
  });
});
