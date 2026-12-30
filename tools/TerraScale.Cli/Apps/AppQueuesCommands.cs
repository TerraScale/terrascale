using TerraScale;

namespace TerraScale.Cli.Apps;

internal static class AppQueuesCommands
{
    private const int BatchSize = 100;

    internal static async Task<int> ListAsync(AppsClient apps, string projectId, string appName, bool json, CancellationToken ct)
    {
        return await apps.GetTriggersAsync(projectId, appName, ct).ConfigureAwait(false) switch
        {
            AppTriggersResponse res => WriteList(res, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "queues", json),
        };
    }

    private static int WriteList(AppTriggersResponse res, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        if (res.Queues.Count == 0)
        {
            Console.WriteLine("No queues declared.");
            return AppExitCodes.Ok;
        }

        Console.WriteLine("QUEUE\tDATABASE\tWAITING\tRUNNING\tDEAD\tMAX\tCONC\tEXPORT");
        foreach (var q in res.Queues)
        {
            var dead = q.Dead > 0 ? AppAnsi.Red(q.Dead.ToString(System.Globalization.CultureInfo.InvariantCulture)) : "0";
            var db = q.DatabaseAvailable ? q.Database : AppAnsi.Yellow($"{q.Database} (unavailable)");
            Console.WriteLine($"{q.Name}\t{db}\t{q.Waiting}\t{q.Running}\t{dead}\t{q.MaxAttempts}\t{q.Concurrency}\t{q.Export}");
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> FailedAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string queue,
        int limit,
        string? cursor,
        bool includePayload,
        bool json,
        CancellationToken ct)
    {
        return await apps.ListDeadMessagesAsync(projectId, appName, queue, limit, cursor, includePayload, ct).ConfigureAwait(false) switch
        {
            AppDeadMessageListResponse res => WriteFailed(res, includePayload, json),
            ApiFailure failure => AppCliOutput.WriteApiFailure(failure, "queues failed", json),
        };
    }

    private static int WriteFailed(AppDeadMessageListResponse res, bool includePayload, bool json)
    {
        if (json)
        {
            return AppCliOutput.WriteJson(res);
        }

        if (res.Items.Count == 0)
        {
            Console.WriteLine($"No failed messages in queue '{res.Queue}'.");
            return AppExitCodes.Ok;
        }

        if (includePayload)
        {
            Console.Error.WriteLine(AppAnsi.Yellow("note: message payloads are untrusted data supplied by callers.", error: true));
        }

        Console.WriteLine("ID\tATTEMPTS\tFAILED\tSIZE\tTENANT\tERROR");
        foreach (var item in res.Items)
        {
            var failedAt = item.FailedAt?.ToString("u") ?? "-";
            var tenant = item.TenantId ?? "-";
            var error = item.LastError ?? item.Reason ?? "-";
            Console.WriteLine($"{item.Id}\t{item.Attempts}/{item.MaxAttempts}\t{failedAt}\t{AppCliOutput.FormatBytes(item.SizeBytes)}\t{tenant}\t{error}");
            if (includePayload && item.Payload is not null)
            {
                var suffix = item.PayloadTruncated == true ? " (truncated)" : "";
                Console.WriteLine($"  payload{suffix}: {item.Payload}");
            }
        }

        if (!string.IsNullOrEmpty(res.NextCursor))
        {
            Console.Error.WriteLine(AppAnsi.Dim($"more available; pass --cursor {res.NextCursor}", error: true));
        }

        return AppExitCodes.Ok;
    }

    internal static async Task<int> RetryAsync(
        AppsClient apps,
        string projectId,
        string appName,
        string queue,
        IReadOnlyList<string> ids,
        bool retryAll,
        bool json,
        CancellationToken ct)
    {
        var targets = new List<string>(ids);
        if (retryAll)
        {
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                var pageOutcome = await apps.ListDeadMessagesAsync(projectId, appName, queue, limit: 200, cursor, includePayload: false, ct).ConfigureAwait(false);
                if (pageOutcome is ApiFailure failure)
                {
                    return AppCliOutput.WriteApiFailure(failure, "queues retry", json);
                }

                var page = pageOutcome switch
                {
                    AppDeadMessageListResponse p => p,
                    ApiFailure => throw new InvalidOperationException(),
                };
                foreach (var item in page.Items)
                {
                    if (seen.Add(item.Id))
                    {
                        targets.Add(item.Id);
                    }
                }

                if (string.IsNullOrEmpty(page.NextCursor) || page.Items.Count == 0)
                {
                    break;
                }

                cursor = page.NextCursor;
            }
        }

        if (targets.Count == 0)
        {
            if (json)
            {
                return AppCliOutput.WriteJson(new RetryAppDeadMessagesResponse(queue, [], []));
            }

            Console.WriteLine($"No failed messages to retry in queue '{queue}'.");
            return AppExitCodes.Ok;
        }

        var retried = new List<string>(targets.Count);
        var skipped = new List<AppDeadMessageSkipped>();
        for (var i = 0; i < targets.Count; i += BatchSize)
        {
            var chunk = targets.Skip(i).Take(BatchSize).ToArray();
            var outcome = await apps.RetryDeadMessagesAsync(projectId, appName, queue, chunk, ct).ConfigureAwait(false);
            if (outcome is ApiFailure failure)
            {
                return AppCliOutput.WriteApiFailure(failure, "queues retry", json);
            }

            var res = outcome switch
            {
                RetryAppDeadMessagesResponse r => r,
                ApiFailure => throw new InvalidOperationException(),
            };
            retried.AddRange(res.Retried);
            skipped.AddRange(res.Skipped);
        }

        var combined = new RetryAppDeadMessagesResponse(queue, retried, skipped);
        if (json)
        {
            return AppCliOutput.WriteJson(combined);
        }

        Console.WriteLine($"{AppAnsi.Green("Retried")} {retried.Count} message(s) in queue '{queue}'{(skipped.Count > 0 ? $", {skipped.Count} skipped" : "")}.");
        foreach (var s in skipped)
        {
            Console.Error.WriteLine(AppAnsi.Yellow($"skipped {s.Id}: {s.Reason}", error: true));
        }

        return AppExitCodes.Ok;
    }
}
