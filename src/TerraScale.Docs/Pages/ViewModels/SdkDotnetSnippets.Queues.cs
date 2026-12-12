namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkDotnetSnippets
{
    public const string Enqueue = """
        var reminders = client.Queue<Reminder>(projectId, "reminders");
        Console.WriteLine(await reminders.EnqueueAsync("appointment:42", new Reminder("42")) switch
        {
            QueueJob job => $"{job.Id} {job.Status}",
            ApiFailure error => error.Code,
        });
        """;

    public const string QueueWorker = """
        Console.WriteLine(await reminders.LeaseAsync(seconds: 60) switch
        {
            NoJobAvailable => "No reminders due",
            JobLease<Reminder> lease => await ProcessAsync(lease),
            ApiFailure error => error.Code,
        });

        async Task<string> ProcessAsync(JobLease<Reminder> lease)
        {
            var email = client.Email(projectId);
            var message = new ProjectEmailRequest(
                $"reminder:{lease.Job.Id}", "member@example.test",
                "Appointment reminder", $"Upcoming appointment {lease.Payload.AppointmentId}");

            return await email.SendAsync(message) switch
            {
                QueueJob mail => await reminders.CompleteAsync(lease.Job.Id, lease.Receipt) switch
                {
                    QueueJob job => $"{job.Status}, email job {mail.Id}",
                    ApiFailure error => error.Code,
                },
                ApiFailure error => await reminders.ReleaseAsync(lease.Job.Id, lease.Receipt, 300) switch
                {
                    QueueJob job => $"{error.Code}, retry at {job.AvailableAt:u}",
                    ApiFailure release => release.Code,
                },
            };
        }
        """;
}
