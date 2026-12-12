namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string ResultHelpers = """
        import { isErr, isOk, matchResult, unwrapOr } from '@terrascale/sdk'

        const loaded = await postsCol.get(post.id)

        if (isOk(loaded)) {
          console.log(loaded.data.data.title)
        }
        if (isErr(loaded) && loaded.error.code === 'document_not_found') {
          console.log('deleted meanwhile')
        }

        const label = matchResult(
          loaded,
          (doc) => doc.data.title,
          (error) => `error (${error.code})`
        )

        const openCount = unwrapOr(await postsCol.count({ published: true }), 0)
        """;

    public const string FilterShortcuts = """
        const trending = unwrap(
          await postsCol
            .query()
            .whereEq('published', true)
            .whereGte('views', 100)
            .whereNotIn('author_id', ['spam-bot'])
            .whereStartsWith('title', 'How')
            .whereIsNotNull('rating')
            .sort('views', 'desc')
            .limit(20)
            .run()
        )

        const latest = unwrap(await postsCol.query().whereEq('author_id', ada.id).sort('createdAt', 'desc').first())
        """;

    public const string StreamPages = """
        const controller = new AbortController()
        const newest = postsCol.query().whereEq('published', true).sort('createdAt', 'desc').limit(100).includeTotal(false)

        for await (const page of newest.streamPages({ signal: controller.signal })) {
          if (!page.ok) {
            console.error(page.error.code)
            break
          }
          console.log(page.data.items.length, page.data.nextCursor)
        }

        for await (const item of newest.streamItems()) {
          if (!item.ok) {
            console.error(item.error.code)
            break
          }
          console.log(item.data.id, item.data.data.title)
        }
        """;

    public const string StreamCursorPages = """
        import { streamCursorPages } from '@terrascale/sdk'

        for await (const page of streamCursorPages((cursor) => ts.projects.listPage({ limit: 50, cursor: cursor ?? null }))) {
          if (!page.ok) {
            break
          }
          for (const p of page.data.items) {
            console.log(p.id, p.name)
          }
        }
        """;

    public const string LiveCache = """
        import { createLiveCache } from '@terrascale/sdk'

        const cache = createLiveCache(db, { graceMs: 300, maxQueriesPerSession: 16 })

        const top = cache.acquireQuery(posts, { where: { published: true }, sort: ['-views'], limit: 20 })
        const same = cache.acquireQuery(posts, { limit: 20, sort: ['-views'], where: { published: true } })
        console.log(top.key === same.key)

        const release = top.retain()
        const stop = top.handle.subscribe(() => console.log(top.handle.get().items.length))

        const one = cache.acquireDoc(posts, post.id)
        const releaseOne = one.retain()

        const stopInvalidate = cache.onInvalidate('posts', () => console.log('posts changed'))
        const bumped = cache.mutate.update('posts', post.id, { views: 1 })
        await bumped.settled

        stop()
        release()
        releaseOne()
        stopInvalidate()
        cache.close()
        """;

    public const string ReactProviders = """
        'use client'

        import { useState, type ReactNode } from 'react'
        import { createClient } from '@terrascale/sdk'
        import { TerraScaleProvider } from '@terrascale/sdk/react'

        export function Providers({ token, projectId, children }: { token: string; projectId: string; children: ReactNode }) {
          const [state] = useState(() => {
            const client = createClient({ url: process.env.NEXT_PUBLIC_TS_URL ?? 'https://terrascale.tech', token })
            return { client, db: client.db(projectId, 'main') }
          })
          return (
            <TerraScaleProvider client={state.client} database={state.db} liveOptions={{ graceMs: 300 }}>
              {children}
            </TerraScaleProvider>
          )
        }
        """;

    public const string ReactLayout = """
        import type { ReactNode } from 'react'
        import { cookies } from 'next/headers'
        import { redirect } from 'next/navigation'
        import { Providers } from './providers'

        export default async function SignedInLayout({ children }: { children: ReactNode }) {
          const token = (await cookies()).get('ts_token')?.value
          if (!token) {
            redirect('/login')
          }
          return (
            <Providers token={token} projectId={process.env.TS_PROJECT ?? ''}>
              {children}
            </Providers>
          )
        }
        """;

    public const string ReactSchema = """
        import { defineCollection, field } from '@terrascale/sdk'

        export const posts = defineCollection({
          name: 'posts',
          mode: 'hybrid',
          fields: {
            title: field.text({ required: true, searchable: true, maxLength: 200 }),
            views: field.whole({ min: 0, defaultValue: '0' }),
            published: field.bool(),
            author_id: field.ref('authors', { required: true })
          }
        })

        export const topPostsQuery = { where: { published: true }, sort: ['-views'], limit: 20 } as const
        """;

    public const string ReactServerPage = """
        import { createClient } from '@terrascale/sdk'
        import { posts } from '@/lib/schema'
        import { PostList } from './post-list'

        export default async function PostsPage() {
          const ts = createClient({ url: process.env.TS_URL ?? 'https://terrascale.tech', apiKey: process.env.TS_KEY ?? null })
          const page = await ts
            .db('main')
            .collection(posts)
            .query()
            .whereEq('published', true)
            .sort('views', 'desc')
            .limit(20)
            .includeTotal(false)
            .run()
          return <PostList initial={page.ok ? page.data.items : []} />
        }
        """;

    public const string ReactLiveQuery = """
        'use client'

        import type { InferStoredDocument } from '@terrascale/sdk'
        import { useLiveQuery } from '@terrascale/sdk/react'
        import { posts, topPostsQuery } from '@/lib/schema'

        export function PostList({ initial }: { initial: readonly InferStoredDocument<typeof posts>[] }) {
          const { items, isLive, error } = useLiveQuery(posts, topPostsQuery, {
            initialData: initial,
            keepPreviousData: true
          })
          if (error !== null) {
            return <p>{error.message}</p>
          }
          return (
            <ul data-live={isLive}>
              {items.map((row) => (
                <li key={row.id} style={{ opacity: row.pending ? 0.5 : 1 }}>
                  {row.data.title} ({row.data.views})
                </li>
              ))}
            </ul>
          )
        }
        """;

    public const string ReactLiveQuerySelect = """
        const { data: count, isLoading } = useLiveQuery(posts, topPostsQuery, {
          select: (snapshot) => snapshot.items.length,
          enabled: visible
        })
        """;

    public const string ReactLiveDoc = """
        'use client'

        import { useLiveDoc } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function PostEditor({ id }: { id: string | null }) {
          const { data, isLoading, update, remove } = useLiveDoc(posts, id, { include: ['author'] })
          if (isLoading) {
            return <p>Loading</p>
          }
          if (data === null) {
            return <p>Not found</p>
          }
          return (
            <article>
              <h1>{data.data.title}</h1>
              <button onClick={() => update({ views: (data.data.views ?? 0) + 1 })}>+1</button>
              <button onClick={() => remove()}>Delete</button>
            </article>
          )
        }
        """;

    public const string ReactLiveAggregate = """
        'use client'

        import { useLiveAggregate } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function AuthorStats() {
          const { rows, isLive } = useLiveAggregate(posts, {
            where: { published: true },
            groupBy: ['author_id'],
            metrics: [
              { as: 'posts', function: 'count' },
              { as: 'views', function: 'sum', field: 'views' }
            ]
          })
          return (
            <ul data-live={isLive}>
              {rows.map((row) => (
                <li key={String(row.author_id)}>
                  {String(row.author_id)}: {String(row.posts)} posts, {String(row.views)} views
                </li>
              ))}
            </ul>
          )
        }
        """;

    public const string ReactLiveSearch = """
        'use client'

        import { useState } from 'react'
        import { useLiveSearch } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function PostSearch() {
          const [text, setText] = useState('')
          const { items, isLoading } = useLiveSearch(posts, text, {
            debounceMs: 200,
            minLength: 2,
            where: { published: true },
            limit: 10
          })
          return (
            <>
              <input value={text} onChange={(event) => setText(event.target.value)} />
              {isLoading ? <p>Searching</p> : items.map((row) => <p key={row.id}>{row.data.title}</p>)}
            </>
          )
        }
        """;

    public const string ReactMutation = """
        'use client'

        import { useMutation } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function NewPost({ authorId }: { authorId: string }) {
          const { insert, update, isPending, pendingCount, error, reset } = useMutation(posts)

          async function publish() {
            const created = await insert({ title: 'Draft', author_id: authorId, published: true, views: 0 })
            if (created.ok) {
              await update(created.data.id, { views: 1 }, { unset: ['rating'] })
            }
          }

          return (
            <>
              <button disabled={isPending} onClick={publish}>Publish ({pendingCount} pending)</button>
              {error !== null && <p onClick={reset}>{error.code}</p>}
            </>
          )
        }
        """;

    public const string ReactUseQuery = """
        'use client'

        import { useQuery } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function Archive() {
          const { items, total, hasNextPage, isLoading, isFetchingNextPage, error, refetch, fetchNextPage } = useQuery(
            posts,
            { where: { published: true }, sort: ['-createdAt'], limit: 20, total: true },
            { keepPreviousData: true, refetchOnFocus: true, refetchOnReconnect: true }
          )
          if (isLoading) {
            return <p>Loading</p>
          }
          if (error !== null) {
            return <p>{error.code}</p>
          }
          return (
            <>
              {items.map((doc) => <p key={doc.id}>{doc.data.title}</p>)}
              <p>{items.length} of {total ?? '?'}</p>
              {hasNextPage && (
                <button disabled={isFetchingNextPage} onClick={() => fetchNextPage()}>Load more</button>
              )}
              <button onClick={() => refetch()}>Refresh</button>
            </>
          )
        }
        """;

    public const string ReactLowLevel = """
        import { useLive, useSignal } from '@terrascale/sdk/react'

        const count = useLive(top, (snapshot) => snapshot.items.length)
        const firstTitle = useLive(
          top,
          (snapshot) => snapshot.items[0]?.data.title ?? null,
          (left, right) => left === right
        )
        const names = useSignal(titles, (list) => list.join(', '))
        """;
}
