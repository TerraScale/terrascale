using System.ComponentModel;
using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union RealtimeFilterOutcome(RealtimeStreamFilter, ApiBadRequest);

public readonly union RealtimeOpenFailure(ApiBadRequest, ApiServiceUnavailable);

public readonly record struct RealtimeEventLimit(long? Bytes);

public readonly union RealtimeEventLimitOutcome(RealtimeEventLimit, ApiBadRequest);

public sealed record ProjectEventsRequest(
    [property: Description(RealtimeEndpointSupport.EventsDescription)] IReadOnlyList<string>? Events = null,
    [property: Description(RealtimeEndpointSupport.DocumentIdDescription)] string? DocumentId = null,
    [property: Description(RealtimeEndpointSupport.MaxEventBytesDescription)] string? MaxEventBytes = null);

public sealed record ChangeStreamRequest(
    [property: Description(RealtimeEndpointSupport.EventsDescription)] IReadOnlyList<string>? Events = null,
    [property: Description(RealtimeEndpointSupport.DocumentIdDescription)] string? DocumentId = null,
    [property: Description("Replay changes after this op-log sequence number. A Last-Event-ID header takes precedence.")] string? AfterSeq = null,
    [property: Description(RealtimeEndpointSupport.MaxEventBytesDescription)] string? MaxEventBytes = null);

public static class RealtimeEndpointSupport
{
    public const string LastEventIdHeader = "Last-Event-ID";

    public const string EventsDescription = "Only stream these document events: insert, update, delete (repeat the parameter or separate with commas).";

    public const string DocumentIdDescription = "Only stream changes to this document id.";

    public const string MaxEventBytesDescription = "Largest SSE event, in UTF-8 bytes including field names and line breaks, that the client accepts (at least 65536). A change whose event would be larger is sent without its document and with documentOmitted: event_too_large.";

    public const long MinEventBytes = 65_536;

    public const string DocumentOmittedTooLarge = "event_too_large";

    public static RealtimeEventLimitOutcome ParseMaxEventBytes(string? raw)
    {
        if (raw is not { Length: > 0 } text)
        {
            return new RealtimeEventLimit(null);
        }

        return long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
            ? ValidateMaxEventBytes(bytes)
            : new ApiBadRequest($"maxEventBytes must be an integer of at least {MinEventBytes}.", "validation_error");
    }

    public static long? EventLimit(HttpContext context) =>
        ParseMaxEventBytes(context.Request.Query["maxEventBytes"].ToString()) switch
        {
            RealtimeEventLimit limit => limit.Bytes,
            ApiBadRequest => null,
        };

    public static RealtimeEventLimitOutcome ValidateMaxEventBytes(long? bytes) => bytes switch
    {
        null => new RealtimeEventLimit(null),
        < MinEventBytes => new ApiBadRequest($"maxEventBytes must be at least {MinEventBytes}.", "validation_error"),
        long value => new RealtimeEventLimit(value),
    };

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

        var (callerKey, userId) = caller switch
        {
            AuthenticatedApiKey { TokenTenantId: { } tenantId } token => (AddKey(watch, token.KeyId) + ":t:" + tenantId, (string?)null),
            AuthenticatedApiKey key => (AddKey(watch, key.KeyId), (string?)null),
            AuthenticatedUser user => ($"u:{user.UserId}", user.UserId),
            UnauthorizedCaller => ((string?)null, (string?)null),
        };
        return new RealtimeSubscriberIdentity(projectId, callerKey, Dashboard: false)
        {
            WatchKeys = watch,
            UserId = userId,
            ExpiresAt = caller is AuthenticatedApiKey { TokenExpiresAt: { } expires } ? expires : null,
        };
    }

    internal static RealtimeEventFeed Feed(HttpContext context, RealtimeStreamSession session, LiveUsageCounter? usage) =>
        new(async (sse, token) =>
        {
            try
            {
                await session.RunAsync(sse, token);
            }
            finally
            {
                if (usage is not null)
                {
                    RequestAuth.ClearAuthorizedProject(context);
                    context.Features.Set<OperationAllowance>(null);
                    usage.Flush();
                }
            }
        });

    public static bool StillAuthorized(AccessDenied denied) =>
        denied.StatusCode is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
        && !string.Equals(denied.Error.Code, Projects.Transfers.OwnershipFence.SwitchingCode, StringComparison.Ordinal);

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
