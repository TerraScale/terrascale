namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string Queues = """
        type Reminder = { appointmentId: string }
        const reminders = ts.queue<Reminder>(projectId, 'reminders')
        const queued = await reminders.enqueue({
          key: 'appointment:42',
          payload: { appointmentId: '42' }
        })
        if (queued.ok) console.log(queued.data.id, queued.data.status)
        else console.error(queued.error.code)
        """;

    public const string QueueWorker = """
        const claim = await reminders.lease({ seconds: 60 })
        if (!claim.ok) console.error(claim.error.code)
        else if (claim.data !== null) {
          const { job, payload, receipt } = claim.data
          const email = ts.email(projectId)
          const sent = await email.send({
            key: 'reminder:' + job.id,
            to: 'member@example.test',
            subject: 'Appointment reminder',
            text: 'Upcoming appointment ' + payload.appointmentId
          })
          const result = sent.ok
            ? await reminders.complete(job.id, { receipt })
            : await reminders.release(job.id, { receipt, delaySeconds: 300 })
          if (sent.ok) console.log('Email job', sent.data.id)
          else console.error(sent.error.code)
          if (!result.ok) console.error(result.error.code)
        }
        """;
}
