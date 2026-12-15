namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string ReactPaginatedQuery = """
        'use client'

        import { useDatabase, usePaginatedQuery } from '@terrascale/sdk/react'
        import { posts } from '@/lib/schema'

        export function AuthorFeed({ authorId }: { authorId: string | null }) {
          const postsCol = useDatabase().collection(posts)
          const { results, status, loadMore, total, atLimit, error, connection } = usePaginatedQuery(
            authorId === null ? null : postsCol.query().whereEq('author_id', authorId).sort('views', 'desc'),
            { initialNumItems: 20 }
          )
          if (authorId === null) return <p>Choose an author.</p>
          if (error !== null && results.length === 0) return <p role="alert">{error.message}</p>
          if (status === 'LoadingFirstPage') return <p>Loading</p>
          return (
            <section data-connection={connection}>
              <ul>
                {results.map((row) => <li key={row.id}>{row.data.title}</li>)}
              </ul>
              {status === 'CanLoadMore' && <button onClick={() => loadMore(20)}>Load more</button>}
              {error !== null && <p role="alert">{error.message}</p>}
              {error === null && status === 'LoadingMore' && <p>Loading more</p>}
              {atLimit && <p>Showing the first {results.length} of {total} posts. Narrow the filter to see the rest.</p>}
            </section>
          )
        }
        """;
}
