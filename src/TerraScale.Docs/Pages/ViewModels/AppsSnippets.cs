namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsSnippets
{
    public const string ManageDomain = """
        ./ts domain add "$APP_HOST" --app practice-club --path /team
        ./ts domain list
        ./ts domain verify "$ROUTE_ID"
        """;

    public const string Registry = """
        WORKER_IMAGE=$(./ts registry push worker ./worker-oci --tag candidate)
        ./ts registry list worker
        """;

    public const string ManageService = """
        ./ts container list
        ./ts container deploy worker --image "$WORKER_IMAGE" --expected-version "$VERSION"
        ./ts container status worker
        ./ts container usage
        """;

    public const string Routes = """
        [
          { "host": "club.example", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "site" },
          { "host": "club.example", "path": "/team", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "practice-club" },
          { "host": "*.club.example", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "practice-club" },
          { "host": "partner.example", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "practice-club" }
        ]
        """;

    public const string Start = """
        ./ts new ../practice-club
        ./ts dev ../practice-club
        """;

    public const string App = """
        using TerraScale.Apps;
        using static TerraScale.Apps.UI;

        public static class App
        {
            public static Response Handle(Request request)
            {
                var goal = request.Number("goal", 5);
                if (request.Path == "/api/goal")
                {
                    if (request.Method == "POST")
                    {
                        if (!request.IsAdmin)
                            return Response.Text("Admin required", 403);
                        if (!int.TryParse(request.Body, out goal) || goal is < 1 or > 50)
                            return Response.Text("Use a goal from 1 to 50", 422);
                        request.Set("goal", goal);
                    }
                    return Response.Json($"{{\"goal\":{goal}}}");
                }

                if (request.Path != "/")
                    return Response.Text("Not found", 404);
                if (request.UserId.Length == 0)
                    return Page("Practice club", Text($"Goal: {goal} sessions"),
                        Link("Create account", "/_auth/register"), Link("Sign in", "/_auth/login"));

                var sessions = request.Collection("sessions", request.UserId);
                if (request.Method == "POST" && request.Action == "log" && sessions.Rows.Count < goal)
                    sessions.Add(("time", request.UnixTime.ToString()));

                return Page("Practice club",
                    Metric("My sessions", $"{sessions.Rows.Count} / {goal}"),
                    Button("Log session", "log", disabled: sessions.Rows.Count >= goal),
                    Files("My recordings", "recordings"), Link("Sign out", "/_auth/logout"));
            }
        }
        """;

    public const string Database = """
        if (request.Path == "/api/mine")
        {
            if (request.UserId.Length == 0)
                return Response.Text("Sign in first", 401);
            if (!request.HasDatabase)
                return Response.Text("No database attached", 503);
            if (request.Method == "POST")
            {
                var json = $"{{\"member\":\"{request.UserId}\",\"at\":{request.UnixTime}}}";
                return Response.Text("Recorded").Insert("practice", request.InvocationId, json);
            }
            if (request.Documents == null)
                return Response.Query("practice", "member", request.UserId, limit: 20);
            return Response.Json($"{{\"onPage\":{request.Documents.Rows.Count}}}");
        }
        """;

    public const string Check = """
        curl -sS http://127.0.0.1:5080/api/goal
        curl -i --data '7' http://127.0.0.1:5080/api/goal
        """;

    public const string Deploy = """
        ./ts build ../practice-club
        read -rp 'TerraScale API URL: ' TS_API_URL
        read -rp 'Project ID: ' TS_PROJECT_ID
        read -rsp 'Project API key: ' TS_API_KEY
        printf '\n'
        export TS_API_URL TS_PROJECT_ID TS_API_KEY
        ./ts deploy --name practice-club --wasm ../practice-club/bin/practice-club.wasm
        ./ts status practice-club
        """;

    public const string Invoke = """
        printf '7' | ./ts invoke /api/goal --name practice-club
        """;

    public const string Rollback = """
        ./ts rollback practice-club
        ./ts status practice-club
        """;

    public const string Jobs = """
        import { createClient } from '@terrascale/sdk'
        import { createJobQueue } from '@terrascale/sdk/jobs'

        type Jobs = {
          sendReminder: { memberId: string }
          weeklyReport: null
        }

        const ts = createClient({ url: 'https://terrascale.tech', apiKey: process.env.TS_KEY ?? null })
        const jobs = createJobQueue<Jobs>(ts.db('club_jobs'))

        const ready = await jobs.setup()
        if (!ready.ok) throw new Error(`${ready.error.code}: ${ready.error.message}`)

        const reminder = await jobs.after(15 * 60_000, 'sendReminder', { memberId: 'm_42' }, { id: 'reminder-m_42', maxAttempts: 5, retryDelayMs: 30_000 })
        const weekly = await jobs.every(7 * 24 * 3_600_000, 'weeklyReport', null, { id: 'weekly-report' })
        for (const scheduled of [reminder, weekly]) {
          if (!scheduled.ok && scheduled.error.code !== 'job_exists') throw new Error(scheduled.error.message)
        }

        const current = await jobs.get('reminder-m_42')
        if (current.ok && current.data?.name === 'sendReminder' && current.data.payload.memberId === 'm_0') {
          await jobs.cancel(current.data.id)
        }

        const worker = jobs.worker(
          {
            sendReminder: ({ memberId }, job) => sendReminderOnce(memberId, job.id, job.signal),
            weeklyReport: (_payload, job) => buildWeeklyReport(job.scheduledAt, job.signal),
          },
          { leaseMs: 60_000, concurrency: 4, pollMs: 5_000 },
        )

        const stop = new AbortController()
        process.once('SIGTERM', () => stop.abort())
        const stopped = await worker.run(stop.signal)
        if (!stopped.ok) throw new Error(`${stopped.error.code}: ${stopped.error.message}`)
        """;

    public const string TypedProject = """
        dotnet pack sdk/dotnet/TerraScale.Sdk.Core -c Release -o ../terrascale-packages
        dotnet add ../practice-club package TerraScale.Sdk.Core --version 0.1.0 --source ../terrascale-packages
        """;

    public const string TypedProperty = """
        <PropertyGroup>
          <TerraScaleAppDocuments>true</TerraScaleAppDocuments>
        </PropertyGroup>
        """;

    public const string TypedDatabase = """
        if (request.Path == "/api/mine")
        {
            if (request.UserId.Length == 0)
                return Response.Text("Sign in first", 401);
            if (!request.HasDatabase)
                return Response.Text("No database attached", 503);
            if (request.Method == "POST")
                return Response.Text("Recorded").Insert(request.InvocationId, new Practice(request.UserId, request.UnixTime));
            if (request.Read<Practice>() is not { } page)
                return Response.Query(DocumentQuery.For<Practice>().Equal("member", request.UserId).OrderByDescending("at").Take(20));
            return Response.Json($"{{\"onPage\":{page.Rows.Count},\"unreadable\":{page.Undecodable.Count}}}");
        }

        [TerraScaleCollection("practice")]
        public sealed record Practice(string Member, long At);
        """;

    public const string Queue = """
        if (request.Path == "/api/remind" && request.Method == "POST")
        {
            if (request.UserId.Length == 0)
                return Response.Text("Sign in first", 401);
            var key = $"remind:{request.UserId}:{request.UnixTime / 86400}";
            var payload = $"{{\"member\":\"{request.UserId}\"}}";
            return Queues.Prepare(request, "reminders", payload, new EnqueueOptions { IdempotencyKey = key }) switch
            {
                QueueRejected rejected => Response.Text(rejected.Message, 422),
                QueueMessage message when request.Results is null => Response.FindQueued(message),
                QueueMessage message when message.ExistsIn(request) => Response.Text("Already queued"),
                QueueMessage message => Response.Text("Queued", 202).Enqueue(message),
            };
        }
        """;

    public const string BrowserAssets = """
        practice-club/
          App.cs
          dist/browser/
            netwasm.browser.mjs
            scripts/chart.js
            styles/chart.css
        """;
}
