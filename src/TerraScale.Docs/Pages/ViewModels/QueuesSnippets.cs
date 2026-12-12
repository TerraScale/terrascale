namespace TerraScale.Docs.Pages.ViewModels;

internal static class QueuesSnippets
{
    public const string Worker = """
        const base = new URL("/projects/" + process.env.TS_PROJECT_ID + "/", process.env.TS_API_URL)
        const queue = "queues/reminders"
        async function post(path, data) {
          const response = await fetch(new URL(path, base), {
            method: "POST",
            headers: {
              Authorization: "Bearer " + process.env.TS_API_KEY,
              "Content-Type": "application/json"
            },
            body: JSON.stringify(data)
          })
          if (!response.ok) throw new Error("Queue request failed with " + response.status)
          return response.json()
        }

        const job = await post(queue + "/jobs", {
          key: "booking:42",
          payload: { booking: 42 }
        })
        console.log(job.id, job.status)

        const lease = await post(queue + "/lease", { seconds: 60 })
        if (lease.job) {
          console.log("Processing booking", lease.payload.booking)
          const result = await post(queue + "/jobs/" + lease.job.id + "/complete", {
            receipt: lease.receipt
          })
          console.log(result.status)
        }
        """;

    public const string Email = """
        {
          "key": "booking:42:confirmation",
          "to": "demo@example.test",
          "subject": "Your booking",
          "text": "Booking 42 is confirmed.",
          "delaySeconds": 60
        }
        """;
}
