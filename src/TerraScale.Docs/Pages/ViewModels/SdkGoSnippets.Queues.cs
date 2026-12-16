namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string ConsumeQueue = """
        func processNext(ctx context.Context, db *terrascale.Database, save func(string, terrascale.Document) error) error {
            queues, err := db.Queues(nil)
            if err != nil {
                return err
            }
            reminders, err := terrascale.QueueOf[terrascale.Document](queues, "reminders")
            if err != nil {
                return err
            }
            lease, err := reminders.Lease(ctx, 30*time.Second)
            if err != nil || lease == nil {
                return err
            }
            if err := save(lease.ID, lease.Payload); err != nil {
                return err
            }
            _, err = reminders.Ack(ctx, lease)
            return err
        }
        """;
}
