namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string WatchHandle = """
        const top = postsCol.query().whereEq('published', true).sort('views', 'desc').limit(20).watch()

        const stop = top.subscribe(() => {
          const { items, status, error } = top.get()
          console.log(status, items.map((row) => row.data.title), error?.code)
        })

        stop()
        top.close()
        """;

    public const string WatchSubscribe = """
        import { createLiveCache } from '@terrascale/sdk'

        const published = postsCol.query().whereEq('published', true).sort('views', 'desc').limit(20)

        const unsubscribe = published.subscribe((snapshot) => {
          console.log(snapshot.status, snapshot.items.length)
        })

        const cache = createLiveCache(db, { graceMs: 300 })
        const controller = new AbortController()
        published.subscribe((snapshot) => console.log(snapshot.total), { cache, signal: controller.signal })

        unsubscribe()
        controller.abort()
        """;

    public const string WatchSvelte = """
        <script lang="ts">
          import { postsCol } from '$lib/terrascale'

          export let authorId: string

          $: posts = postsCol.query().whereEq('author_id', authorId).sort('views', 'desc').limit(20)
        </script>

        {#if $posts.error}
          <p role="alert">{$posts.error.message}</p>
        {:else}
          {#each $posts.items as row (row.id)}
            <p>{row.data.title}</p>
          {/each}
        {/if}
        """;

    public const string WatchVue = """
        import { onScopeDispose, shallowRef, watchEffect } from 'vue'
        import type { InferStoredDocument, LiveSnapshot } from '@terrascale/sdk'
        import { postsCol } from '@/lib/terrascale'
        import type { posts } from '@/lib/schema'

        export function useAuthorPosts(authorId: () => string) {
          const snapshot = shallowRef<LiveSnapshot<InferStoredDocument<typeof posts>['data']> | null>(null)
          let stop = (): void => undefined
          watchEffect(() => {
            stop()
            stop = postsCol.query().whereEq('author_id', authorId()).limit(20).subscribe((next) => {
              snapshot.value = next
            })
          })
          onScopeDispose(() => stop())
          return snapshot
        }
        """;

    public const string WatchSolid = """
        import { createMemo, createSignal, For, onCleanup } from 'solid-js'
        import { postsCol } from '~/lib/terrascale'

        export function AuthorPosts(props: { authorId: string }) {
          const titles = createMemo(() => {
            const [read, write] = createSignal<string[]>([])
            const query = postsCol.query().whereEq('author_id', props.authorId).sort('views', 'desc').limit(20)
            onCleanup(query.subscribe(({ items }) => write(items.map((row) => row.data.title))))
            return read
          })
          return <For each={titles()()}>{(title) => <p>{title}</p>}</For>
        }
        """;

    public const string ReactUseWatch = """
        'use client'

        import { useDatabase, useWatch } from '@terrascale/sdk/react'
        import type { InferStoredDocument } from '@terrascale/sdk'
        import { posts } from '@/lib/schema'

        export function AuthorPosts({ authorId, initial }: { authorId: string | null; initial: readonly InferStoredDocument<typeof posts>[] }) {
          const postsCol = useDatabase().collection(posts)
          const { items, isLoading, isLive, error } = useWatch(
            authorId === null ? null : postsCol.query().whereEq('author_id', authorId).sort('views', 'desc').limit(20),
            { initialData: initial, keepPreviousData: true }
          )
          const { data: count } = useWatch(postsCol.query().whereEq('published', true).limit(500), {
            select: (snapshot) => snapshot.items.length
          })
          if (error !== null) {
            return <p role="alert">{error.message}</p>
          }
          if (isLoading) {
            return <p>Loading</p>
          }
          return (
            <ul data-live={isLive} data-published={count}>
              {items.map((row) => <li key={row.id}>{row.data.title}</li>)}
            </ul>
          )
        }
        """;
}
