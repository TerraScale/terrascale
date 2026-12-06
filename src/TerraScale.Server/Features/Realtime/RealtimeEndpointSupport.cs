using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union RealtimeFilterOutcome(RealtimeStreamFilter, ApiBadRequest);

public readonly union RealtimeOpenFailure(ApiBadRequest, ApiServiceUnavailable);

public sealed record ProjectEventsRequest(
    [property: Description(RealtimeEndpointSupport.EventsDescription)] IReadOnlyList<string>? Events = null,
    [property: Description(RealtimeEndpointSupport.DocumentIdDescription)] string? DocumentId = null);

public sealed record ChangeStreamRequest(
    [property: Description(RealtimeEndpointSupport.EventsDescription)] IReadOnlyList<string>? Events = null,
    [property: Description(RealtimeEndpointSupport.DocumentIdDescription)] string? DocumentId = null,
    [property: Description("Replay changes after this op-log sequence number. A Last-Event-ID header takes precedence.")] string? AfterSeq = null);

public static class RealtimeEndpointSupport
{
    public const string LastEventIdHeader = "Last-Event-ID";

    public const string EventsDescription = "Only stream these document events: insert, update, delete (repeat the parameter or separate with commas).";

    public const string DocumentIdDescription = "Only stream changes to this document id.";

    public static RealtimeCursorOutcome ParseCursor(HttpContext context, string? afterSeq) =>
        RealtimeCursorParser.Parse(context.Request.Headers[LastEventIdHeader].ToString(), afterSeq);

    public static RealtimeFilterOutcome ParseFilter(IReadOnlyList<string>? requestedEvents, string? requestedDocumentId)
    {
        HashSet<string>? events = null;
        if (requestedEvents is { Count: > 0 } && string.Join(',', requestedEvents) is { Length: > 0 } list)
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
        if (requestedDocumentId is { Length: > 0 } id)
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
