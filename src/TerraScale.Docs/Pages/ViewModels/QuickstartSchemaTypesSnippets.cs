namespace TerraScale.Docs.Pages.ViewModels;

internal static class QuickstartSchemaTypesSnippets
{
    public const string Commands = """
        export TS_API_URL="${TS_URL:-https://terrascale.tech}"
        export TS_PROJECT_ID=YOUR_PROJECT_ID
        export TS_API_KEY="$TS_KEY"
        dotnet run --project tools/TerraScale.Cli -c Release -- schema generate --from main
        dotnet run --project tools/TerraScale.Cli -c Release -- schema types --out schema.ts
        """;

    public const string Usage = """
        import { createClient } from '@terrascale/sdk'
        import { tasks } from './schema.js'

        const ts = createClient({ url: process.env.TS_URL ?? 'https://terrascale.tech', apiKey: process.env.TS_KEY ?? null })
        const db = ts.db('main')

        const open = await db.collection(tasks).query().whereEq('done', false).sort('due_at', 'desc').limit(20).run()
        if (!open.ok) throw new Error(open.error.message)
        for (const task of open.data.items) console.log(task.id, task.data.title)
        """;
}
