using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class OverviewSnippets
{
    public static readonly DocsCodeTab[] FirstDatabase =
    [
        new("TypeScript", "TypeScript", """
            import { createClient, defineCollection, field } from '@terrascale/sdk'

            const ts = createClient({
              url: 'https://terrascale.tech',
              apiKey: process.env.TS_KEY ?? null,
            })
            await ts.databases.create('main')

            const db = ts.db('main')
            const posts = defineCollection({
              name: 'posts',
              mode: 'hybrid',
              fields: {
                title: field.text({ required: true }),
                views: field.whole(),
              },
            })
            await db.createCollection(posts)

            await db.collection(posts).insert({ title: 'Hello', views: 42 })

            const popular = await db.collection(posts).query()
              .where({ views: { gte: 10 } })
              .sort('views', 'desc')
              .run()
            """),
        new("curl", "Shell", """
            curl -X POST $TS_URL/databases \
              -H "Authorization: Bearer $TS_KEY" -H 'Content-Type: application/json' \
              -d '{"name":"main"}'

            curl -X POST $TS_URL/databases/main/collections \
              -H "Authorization: Bearer $TS_KEY" -H 'Content-Type: application/json' \
              -d '{"name":"posts","mode":"Hybrid","fields":[{"name":"title","type":"Text"},{"name":"views","type":"Whole"}]}'

            curl -X POST $TS_URL/databases/main/collections/posts/documents \
              -H "Authorization: Bearer $TS_KEY" -H 'Content-Type: application/json' \
              -d '{"title":"Hello TerraScale","views":42}'

            curl -G $TS_URL/databases/main/collections/posts/documents \
              -H "Authorization: Bearer $TS_KEY" \
              --data-urlencode 'where={"views":{"$gte":10}}'
            """),
    ];
}
