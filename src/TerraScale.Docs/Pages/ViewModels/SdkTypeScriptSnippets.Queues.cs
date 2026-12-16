namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string ConsumeQueue = """
        import type { DatabaseClient } from '@terrascale/sdk'
        import { createQueueClient } from '@terrascale/sdk/queues'

        async function processNext(db: DatabaseClient, save: (id: string, payload: unknown) => Promise<void>) {
          const queues = createQueueClient(db)
          const reminders = queues.queue('reminders')
          const result = await reminders.lease()
          if (!result.ok) return result.error
          if (!result.data) return 'empty'

          await save(result.data.id, result.data.payload)
          const ack = await reminders.ack(result.data)
          return ack.ok ? ack.data.status : ack.error
        }
        """;
}
