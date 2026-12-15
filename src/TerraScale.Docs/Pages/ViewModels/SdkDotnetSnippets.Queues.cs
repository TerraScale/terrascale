namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Queues = """
        var queues = client.Database("main").Queues(new QueueOptions { Tenant = "acme", ConsumerId = "mailer-1" });
        Console.WriteLine(await queues.EnsureAsync() switch
        {
            QueueStoreReady ready => $"store {ready.Collection} ready",
            ApiFailure failure => failure.Code,
        });

        var emails = queues.Queue<WelcomeEmail>("emails");
        Console.WriteLine(await emails.EnqueueAsync(new WelcomeEmail("ada@example.com"), new EnqueueOptions { IdempotencyKey = "welcome:ada" }) switch
        {
            QueueEnqueued queued => $"queued {queued.Id}",
            QueueDuplicate duplicate => $"already queued ({duplicate.State})",
            ApiFailure failure => failure.Code,
        });

        Console.WriteLine(await emails.LeaseAsync() switch
        {
            QueueLease<WelcomeEmail> lease => Mailer.Describe(await emails.AckAsync(lease)),
            QueueEmpty => "nothing to send",
            ApiFailure failure => failure.Code,
        });

        public static class Mailer
        {
            public static string Describe(AckOutcome outcome) => outcome switch
            {
                QueueAcked acked => $"acknowledged {acked.Id}",
                QueueLeaseLost lost => $"lease expired for {lost.Id}; another worker may deliver it",
                ApiFailure failure => failure.Code,
            };
        }

        [TerraScaleDocument]
        public sealed record WelcomeEmail(string To);
        """;
}
