namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Queues = """
        using TerraScale.Sdk;

        [TerraScaleDocument]
        public sealed record Reminder(string Member);

        public static class Reminders
        {
            public static async Task<string> EnqueueAsync(DatabaseClient db, string member, string key)
            {
                var reminders = db.Queues().Queue<Reminder>("reminders");
                var options = new EnqueueOptions { IdempotencyKey = key };
                return await reminders.EnqueueAsync(new Reminder(member), options) switch
                {
                    QueueEnqueued queued => $"queued {queued.Id}",
                    QueueDuplicate duplicate => $"already queued ({duplicate.State})",
                    ApiFailure failure => failure.Code,
                };
            }

            public static async Task<string> ProcessNextAsync(DatabaseClient db, Func<string, Reminder, Task> save)
            {
                var reminders = db.Queues().Queue<Reminder>("reminders");
                return await reminders.LeaseAsync() switch
                {
                    QueueLease<Reminder> lease => await SaveAndAckAsync(lease),
                    QueueEmpty => "empty",
                    ApiFailure failure => failure.Code,
                };

                async Task<string> SaveAndAckAsync(QueueLease<Reminder> lease)
                {
                    await save(lease.Id, lease.Payload);
                    return await reminders.AckAsync(lease) switch
                    {
                        QueueAcked acked => $"acknowledged {acked.Id}",
                        QueueLeaseLost lost => $"lease lost for {lost.Id}",
                        ApiFailure failure => failure.Code,
                    };
                }
            }
        }
        """;
}
