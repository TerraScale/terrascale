namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkRustSnippets
{
    public const string Queues = """
        use terrascale_sdk::{EnqueueJobRequest, ProjectEmailRequest};

        #[derive(serde::Serialize, serde::Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Reminder {
            appointment_id: String,
        }

        let reminders = client.queue(&project_id, "reminders");
        let request = EnqueueJobRequest::new("appointment:42", Reminder {
            appointment_id: "42".into(),
        });
        let queued = reminders.enqueue(&request, None).await?;
        println!("Job {} is {:?}", queued.id, queued.status);
        """;

    public const string QueueWorker = """
        if let Some(lease) = reminders.lease::<Reminder>(60, None).await? {
            let email = client.email(&project_id);
            let message = ProjectEmailRequest::new(
                format!("reminder:{}", lease.job.id),
                "member@example.test",
                "Appointment reminder",
                format!("Upcoming appointment {}", lease.payload.appointment_id),
            );
            match email.send(&message, None).await {
                Ok(mail) => {
                    reminders.complete(&lease.job.id, &lease.receipt, None).await?;
                    println!("Email job {}", mail.id);
                }
                Err(error) => {
                    reminders.release(&lease.job.id, &lease.receipt, 300, None).await?;
                    return Err(error);
                }
            }
        }
        """;
}
