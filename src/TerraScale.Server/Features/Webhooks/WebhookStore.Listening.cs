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

    private async ValueTask<WebhookRecordOutcome> ResolveAsync(StoredDocument document, CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync([document], cancellationToken);
        return resolved switch
        {
            IReadOnlyList<WebhookRecord> { Count: > 0 } records => records[0],
            IReadOnlyList<WebhookRecord> => new WebhookNotFound($"Webhook '{document.Id}' not found."),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRecordsOutcome> ResolveAsync(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        var read = await engine.ReadDocumentVersionsAsync(
            SystemStore.SystemDb,
            WebhooksCollection,
            [.. documents.Select(static document => document.Id)],
            cancellationToken);
        return read switch
        {
            IReadOnlyList<DocumentVersion> versions => ToWebhooks(documents, versions),
            DatabaseNotLocal => new WebhookStorageFailure("The system database is not on local disk."),
            StorageFailure failure => new WebhookStorageFailure(failure.Detail),
        };
    }

    private WebhookRecord[] ToWebhooks(IReadOnlyList<StoredDocument> documents, IReadOnlyList<DocumentVersion> versions)
    {
        var byId = versions.ToDictionary(static version => version.DocumentId, StringComparer.Ordinal);
        return [.. documents.Select(document => ToWebhook(document, byId.GetValueOrDefault(document.Id), true))];
    }

    private static Dictionary<string, long>? NotResolved(out bool malformed)
    {
        malformed = false;
        return null;
    }

    private static Dictionary<string, long>? ReadListening(StoredDocument document, DocumentVersion? version, out bool malformed)
    {
        if (ReadJsonField(document, ListeningField, out malformed) is not { } element)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(ListeningNode, out var node)
            || node.ValueKind != JsonValueKind.String
            || !element.TryGetProperty(ListeningSince, out var since)
            || since.ValueKind != JsonValueKind.Object)
        {
            malformed = true;
            return null;
        }

        if (version is not null && !string.Equals(version.OriginNode, node.GetString(), StringComparison.Ordinal))
        {
            return null;
        }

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
}
