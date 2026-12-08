using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookStore
{
    public const string ListeningField = "listening";

    private const string ListeningNode = "node";

    private const string ListeningSince = "since";

    private void StampListening(Dictionary<string, object?> values, WebhookRecord? kept, IReadOnlyList<string> events)
    {
        var stamp = engine.Clock.Next();
        var since = events.Distinct(StringComparer.Ordinal).ToDictionary(
            static type => type,
            type => kept is not null && kept.Events.Contains(type, StringComparer.Ordinal) ? kept.ListeningSince(type) : stamp,
            StringComparer.Ordinal);
        values[ListeningField] = new Dictionary<string, object?>
        {
            [ListeningNode] = engine.NodeId,
            [ListeningSince] = since.ToDictionary(static pair => pair.Key, static pair => pair.Value.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal),
        };
        values[SubscribedAtField] = since.ToDictionary(static pair => pair.Key, static pair => FormatTimestamp(WebhookListening.ToTime(pair.Value)), StringComparer.Ordinal);
    }

    private async ValueTask<WebhookRecordOutcome> ResolveAsync(string webhookId, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync([webhookId], cancellationToken);
        return resolved switch
        {
            IReadOnlyList<WebhookRecord> { Count: > 0 } records => records[0],
            IReadOnlyList<WebhookRecord> => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRecordsOutcome> ResolveAsync(IReadOnlyList<string> webhookIds, CancellationToken cancellationToken)
    {
        var read = await engine.ReadVersionedDocumentsAsync(SystemStore.SystemDb, WebhooksCollection, webhookIds, cancellationToken);
        return read switch
        {
            IReadOnlyList<VersionedDocument> documents => documents.Select(versioned => ToWebhook(versioned.Document, versioned.Version, true)).ToArray(),
            CollectionNotFound => Array.Empty<WebhookRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure failure => new WebhookStorageFailure(failure.Detail),
        };
    }

    private static Dictionary<string, long>? NotResolved(out bool malformed)
    {
        malformed = false;
        return null;
    }

    private static Dictionary<string, long>? ReadListening(StoredDocument document, DocumentVersion? version, out bool malformed)
    {
        var marker = ReadMarker(document, out var markerNode, out malformed);
        if (version is null || string.Equals(version.OriginNode, markerNode, StringComparison.Ordinal))
        {
            return marker;
        }

        var legacy = ReadSubscribedAt(document, out var legacyMalformed);
        malformed |= legacyMalformed;
        if (legacy is null)
        {
            return null;
        }

        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (type, at) in legacy)
        {
            map[type] = marker is not null && marker.TryGetValue(type, out var since) && WebhookListening.ToTime(since) == at
                ? since
                : WebhookListening.FromTime(at);
        }

        return map;
    }

    private static Dictionary<string, long>? ReadMarker(StoredDocument document, out string? node, out bool malformed)
    {
        node = null;
        if (ReadJsonField(document, ListeningField, out malformed) is not { } element)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(ListeningNode, out var nodeElement)
            || nodeElement.ValueKind != JsonValueKind.String
            || !element.TryGetProperty(ListeningSince, out var since)
            || since.ValueKind != JsonValueKind.Object)
        {
            malformed = true;
            return null;
        }

        node = nodeElement.GetString();
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var property in since.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && long.TryParse(property.Value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var hlc))
            {
                map[property.Name] = hlc;
            }
            else
            {
                malformed = true;
            }
        }

        return map;
    }

    private static Dictionary<string, DateTimeOffset>? ReadSubscribedAt(StoredDocument document, out bool malformed)
    {
        if (ReadJsonField(document, SubscribedAtField, out malformed) is not { } element)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            malformed = true;
            return null;
        }

        var map = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
            {
                map[property.Name] = since;
            }
            else
            {
                malformed = true;
            }
        }

        return map;
    }
}
