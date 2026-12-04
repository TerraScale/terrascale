using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union RealtimeFilterOutcome(RealtimeStreamFilter, ApiBadRequest);

public readonly union RealtimeOpenFailure(ApiBadRequest, ApiServiceUnavailable);

public static class RealtimeEndpointSupport
{
    public const string LastEventIdHeader = "Last-Event-ID";

    public static RealtimeCursorOutcome ParseCursor(HttpContext context) =>
        RealtimeCursorParser.Parse(
            context.Request.Headers[LastEventIdHeader].ToString(),
            context.Request.Query.TryGetValue("afterSeq", out var afterSeq) ? afterSeq.ToString() : null);

    public static RealtimeFilterOutcome ParseFilter(HttpContext context)
    {
        HashSet<string>? events = null;
        if (context.Request.Query.TryGetValue("events", out var rawEvents) && rawEvents.ToString() is { Length: > 0 } list)
        {
            events = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!RealtimeEventTypes.Document.Contains(item, StringComparer.Ordinal))
                {
                    return new ApiBadRequest($"Unknown event '{item}'. Allowed: {string.Join(", ", RealtimeEventTypes.Document)}.", "invalid_events");
                }

                events.Add(item);
            }
        }

        string? documentId = null;
        if (context.Request.Query.TryGetValue("documentId", out var rawId) && rawId.ToString() is { Length: > 0 } id)
        {
            if (!Identifiers.IsValidDocumentId(id))
            {
                return new ApiBadRequest($"Document id '{id}' is invalid.", "invalid_document_id");
            }

            documentId = id;
        }

        return events is null && documentId is null ? RealtimeStreamFilter.All : new RealtimeStreamFilter(events, documentId);
    }

    public static async ValueTask<RealtimeSubscriberIdentity> IdentifyAsync(
        RequestAuth auth,
        HttpContext context,
        string projectId,
        string? databaseId,
        CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        var watch = new List<string> { ChangeStreamHub.WatchKey("projects", projectId) };
        if (databaseId is { Length: > 0 })
        {
            watch.Add(ChangeStreamHub.WatchKey("databases", databaseId));
        }

        var (callerKey, userSession) = caller switch
        {
            AuthenticatedApiKey key => (AddKey(watch, key.KeyId), false),
            AuthenticatedUser user => ($"u:{user.UserId}", true),
            UnauthorizedCaller => ((string?)null, false),
        };
        return new RealtimeSubscriberIdentity(projectId, callerKey, Dashboard: false)
        {
            WatchKeys = watch,
            UserSession = userSession,
        };
    }

    public static bool StillAuthorized(AccessDenied denied) =>
        denied.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound);

    public static ApiServiceUnavailable CapacityExceeded(RealtimeCapacityExceeded full) => new(
        $"Realtime subscriber limit of {full.MaxSubscribers} per {full.Scope} is exhausted.",
        "realtime_capacity_exceeded",
        full.RetryAfter);

    private static string AddKey(List<string> watch, string keyId)
    {
        watch.Add(ChangeStreamHub.WatchKey("api_keys", keyId));
        return $"k:{keyId}";
    }
}
