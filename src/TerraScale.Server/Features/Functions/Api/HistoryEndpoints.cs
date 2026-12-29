using System.Globalization;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class ListInvocationsEndpoint(FunctionsAccess access, FunctionService functions, FunctionHistory history) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/invocations");
        Alias("/functions/{function}/invocations");
        Document("List invocations", "Lists the function's invocations newest first from the servers of every region, filtered by status, trigger, handler, version, from and to, and kept for the plan's history retention (Free 24 hours, Hobby 7 days, Pro 30 days, Enterprise 90 days). Successes above 100 per second per function are sampled. missingRegions names the regions that did not answer in time, whose part is not in the answer. Requires Member, or functions:logs for API keys.");
        Produces<WireList<InvocationSummary>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        int? version = int.TryParse(Query("version"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        var filter = new HistoryFilter(Query("status"), Query("trigger"), Query("handler"), version, Time(Query("from")), Time(Query("to")), Query("environment"));
        return Json(await history.ListAsync(caller.ProjectId, function.Name, filter, Query("cursor"), Limit(), cancellationToken));
    }

    private static DateTimeOffset? Time(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
}

public sealed class GetInvocationEndpoint(FunctionsAccess access, FunctionService functions, FunctionHistory history) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/invocations/{invocation}");
        Alias("/functions/{function}/invocations/{invocation}");
        Document("Get an invocation", "Answers one invocation with its event and output (secrets redacted, output truncated at 64 KiB), logs, host call timeline, error frames and usage, read from the server that ran it in any region. Answers 503 region_unavailable when that server did not answer in time. Requires Member, or functions:logs for API keys.");
        Produces<InvocationDetail>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var id = RouteValue("invocation");
        return await history.GetAsync(caller.ProjectId, function.Name, id, cancellationToken) switch
        {
            InvocationDetail detail => Json(detail),
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class StreamLogsEndpoint(FunctionsAccess access, FunctionService functions, FunctionHistory history, TimeProvider time) : FunctionsEndpoint(access)
{
    public const int MaxLinesPerPoll = 500;

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxStream = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(15);

    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/logs/stream");
        Alias("/functions/{function}/logs/stream");
        Document("Stream logs", "Streams the function's log lines as server-sent events from the servers of every region: event log carries a log line with its invocationId, handler and version, event gap carries { droppedLines } when the client fell behind, and event missing carries { regions } when the regions that do not answer change, with an empty list when all answer again; their lines follow when they answer. A stream ends after 30 minutes; reconnect to continue. Requires Member, or functions:logs for API keys.");
        ProducesSse();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var projectId = caller.ProjectId;
        var context = HttpContext;
        return Sse.Stream(async (client, token) =>
        {
            var until = time.GetUtcNow() + MaxStream;
            var recheckAt = time.GetUtcNow() + RecheckInterval;
            IReadOnlyDictionary<string, long>? cursors = null;
            IReadOnlyList<string> missing = [];
            var since = time.GetUtcNow();
            while (!token.IsCancellationRequested && !client.IsClosed && time.GetUtcNow() < until)
            {
                if (time.GetUtcNow() >= recheckAt)
                {
                    if (!await Access.StillAllowedAsync(context, token))
                    {
                        return;
                    }

                    recheckAt = time.GetUtcNow() + RecheckInterval;
                }

                var tail = await history.TailAsync(projectId, function.Name, cursors, since, token);
                cursors = tail.Cursors;
                if (!missing.SequenceEqual(tail.MissingRegions))
                {
                    missing = tail.MissingRegions;
                    await client.SendEventAsync("missing", [JsonSerializer.Serialize(new { regions = missing }, ServerJson.Options)], cancellationToken: token);
                }

                var lines = tail.Lines;
                if (lines.Count > MaxLinesPerPoll)
                {
                    await client.SendEventAsync("gap", [JsonSerializer.Serialize(new { droppedLines = lines.Count - MaxLinesPerPoll }, ServerJson.Options)], cancellationToken: token);
                    lines = [.. lines.Skip(lines.Count - MaxLinesPerPoll)];
                }

                foreach (var line in lines)
                {
                    var payload = new
                    {
                        at = line.Line.At,
                        level = line.Line.Level,
                        message = line.Line.Message,
                        fields = line.Line.Fields,
                        file = line.Line.File,
                        line = line.Line.Line,
                        invocationId = line.InvocationId,
                        handler = line.Handler,
                        version = line.Version,
                    };
                    await client.SendEventAsync("log", [JsonSerializer.Serialize(payload, ServerJson.Options)], cancellationToken: token);
                }

                if (lines.Count == 0)
                {
                    await client.CommentAsync("keep-alive", token);
                }

                await Task.Delay(PollInterval, time, token);
            }
        });
    }
}

public sealed class GetMetricsEndpoint(FunctionsAccess access, FunctionService functions, FunctionHistory history) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/metrics");
        Alias("/functions/{function}/metrics");
        Document("Get function metrics", "Answers invocation, error, p50 and p95 latency and CPU series for range 1h, 24h (default), 7d or 30d with totals and a breakdown by version, handler and trigger, optionally for one environment, handler or version, from the servers of every region. missingRegions names the regions that did not answer in time, whose part is not in the answer. Requires functions:read for API keys.");
        Produces<FunctionMetrics>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var range = Query("range") ?? "24h";
        if (FunctionHistory.Range(range) is not var (span, bucketMs))
        {
            return Problem(FunctionProblem.Invalid("range is 1h, 24h, 7d or 30d."));
        }

        int? version = int.TryParse(Query("version"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        return Json(await history.MetricsAsync(caller.ProjectId, function.Name, range, bucketMs, span, Query("environment"), Query("handler"), version, 0, cancellationToken));
    }
}

public sealed class ListIssuesEndpoint(FunctionsAccess access, FunctionService functions, FunctionHistory history) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/issues");
        Alias("/functions/{function}/issues");
        Document("List issues", "Lists the function's errors grouped by type and top user code frame, with counts, first and last seen times and the versions they happened in, from the servers of every region. missingRegions names the regions that did not answer in time, whose part is not in the answer. Requires Member, or functions:logs for API keys.");
        Produces<WireList<FunctionIssue>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var answer = await history.IssuesAsync(caller.ProjectId, function.Name, cancellationToken);
        var issues = answer.Items;
        var start = Query("cursor") is { } cursor ? Math.Max(0, issues.ToList().FindIndex(issue => issue.Id == cursor) + 1) : 0;
        var limit = Limit();
        var page = issues.Skip(start).Take(limit).ToList();
        return Json(new WireList<FunctionIssue>(page, start + limit < issues.Count ? page[^1].Id : null, answer.MissingRegions));
    }
}
