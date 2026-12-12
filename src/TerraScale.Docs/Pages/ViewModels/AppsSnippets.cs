namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsSnippets
{
    public const string Rust = """
        rustup target add wasm32-unknown-unknown
        cargo install wasm-tools --locked
        ./ts new ../rust-counter --template rust-wasm
        ./ts dev ../rust-counter
        """;

    public const string Placement = """
        ./ts deploy ../practice-club --create-only --regions gru,fra --primary gru
        ./ts status practice-club --json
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
}
