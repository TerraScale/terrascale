namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkGoSnippets
{
    public const string ConsumeQueue = """
        func processNext(ctx context.Context, db *terrascale.Database, save func(string, terrascale.Document) error) error {
            queues, err := db.Queues(&terrascale.QueueOptions{Tenant: "shop"})
            if err != nil {
                return err
            }
            orders, err := terrascale.QueueOf[terrascale.Document](queues, "orders")
            if err != nil {
                return err
            }
            lease, err := orders.Lease(ctx, 30*time.Second)
            if err != nil || lease == nil {
                return err
            }
            if err := save(lease.ID, lease.Payload); err != nil {
                return err
            }
            _, err = orders.Ack(ctx, lease)
            return err
        }
        """;
}
