namespace TerraScale.Docs.Pages.ViewModels;

internal static class QuickstartSchemaTypesSnippets
{
    public const string Commands = """
        ts login
        ts schema generate --from main
        ts schema types --out schema.ts
        """;

    public const string Usage = """
        import { createClient } from 'terrascale'
        import { tasks } from './schema.js'

        const ts = createClient({ url: process.env.TS_URL ?? 'https://terrascale.tech', apiKey: process.env.TS_KEY ?? null })
        const db = ts.db('main')

        const open = await db.collection(tasks).query().whereEq('done', false).sort('due_at', 'desc').limit(20).run()
        if (!open.ok) throw new Error(open.error.message)
        for (const task of open.data.items) console.log(task.id, task.data.title)
        """;
}
