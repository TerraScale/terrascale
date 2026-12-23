using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public static class WebhooksRoutes
{
    public const string Key = "webhooks";
    public const string WebhookQuery = "webhookId";
    public const string BeforeQuery = "deliveriesBefore";
    public const string DatabaseQuery = DatabaseTargets.DatabaseQuery;
    public const string TenantQuery = DatabaseTargets.TenantQuery;
    public const string CreateFormId = "webhooks-create-form";
    public const string CreateSlideOverId = "webhooks-create";
    public const string EditSlideOverId = "webhooks-edit";
    public const string EditFormId = "webhooks-edit-form";
    public const int DeliveryLimit = 50;

    private const int DeliveryIdLength = 26;
    private const string DeliveryIdAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static readonly IReadOnlyList<string> Events =
    [
        WebhookEventTypes.DocumentCreated,
        WebhookEventTypes.DocumentUpdated,
        WebhookEventTypes.DocumentDeleted,
        WebhookEventTypes.FileUploaded,
        WebhookEventTypes.FileDeleted,
        WebhookEventTypes.BackupCompleted,
        WebhookEventTypes.BackupFailed,
        WebhookEventTypes.BackupRestored,
        WebhookEventTypes.BackupDeleted,
        WebhookEventTypes.DatabaseCreated,
        WebhookEventTypes.DatabaseDeleted,
        WebhookEventTypes.CollectionCreated,
        WebhookEventTypes.CollectionDeleted,
        WebhookEventTypes.BillingUpdated,
        WebhookEventTypes.UsageThreshold,
    ];

    public static readonly IReadOnlyList<string> DefaultCreateEvents =
    [
        WebhookEventTypes.DocumentCreated,
        WebhookEventTypes.DocumentUpdated,
        WebhookEventTypes.DocumentDeleted,
    ];

    public static readonly IReadOnlyList<ScopePillOption> EventOptions =
    [
        new(WebhookEventTypes.DocumentCreated, WebhookEventTypes.DocumentCreated, Group: "Documents"),
        new(WebhookEventTypes.DocumentUpdated, WebhookEventTypes.DocumentUpdated, Group: "Documents"),
        new(WebhookEventTypes.DocumentDeleted, WebhookEventTypes.DocumentDeleted, Group: "Documents"),
        new(WebhookEventTypes.FileUploaded, WebhookEventTypes.FileUploaded, Group: "Files"),
        new(WebhookEventTypes.FileDeleted, WebhookEventTypes.FileDeleted, Group: "Files"),
        new(WebhookEventTypes.BackupCompleted, WebhookEventTypes.BackupCompleted, Group: "Backups"),
        new(WebhookEventTypes.BackupFailed, WebhookEventTypes.BackupFailed, Group: "Backups"),
        new(WebhookEventTypes.BackupRestored, WebhookEventTypes.BackupRestored, Group: "Backups"),
        new(WebhookEventTypes.BackupDeleted, WebhookEventTypes.BackupDeleted, Group: "Backups"),
        new(WebhookEventTypes.DatabaseCreated, WebhookEventTypes.DatabaseCreated, Group: "Schema"),
        new(WebhookEventTypes.DatabaseDeleted, WebhookEventTypes.DatabaseDeleted, Group: "Schema"),
        new(WebhookEventTypes.CollectionCreated, WebhookEventTypes.CollectionCreated, Group: "Schema"),
        new(WebhookEventTypes.CollectionDeleted, WebhookEventTypes.CollectionDeleted, Group: "Schema"),
        new(WebhookEventTypes.BillingUpdated, WebhookEventTypes.BillingUpdated, Group: "Project & billing"),
        new(WebhookEventTypes.UsageThreshold, WebhookEventTypes.UsageThreshold, Group: "Project & billing"),
    ];

    public static readonly IReadOnlyList<string> DatabaseEvents = WebhookEventTypes.DatabaseScoped;

    public static readonly IReadOnlyList<ScopePillOption> DatabaseEventOptions =
        [.. EventOptions.Where(static option => DatabaseEvents.Contains(option.Value, StringComparer.Ordinal))];

    public static IReadOnlyList<ScopePillOption> OptionsFor(string? database) => database is null ? EventOptions : DatabaseEventOptions;

    public static string? DatabaseOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[DatabaseQuery] is { Length: > 0 } database && SchemaForms.IsName(database) ? database : null;
    }

    public static string? TenantOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return DatabaseOf(view) is not null && view[TenantQuery] is { Length: > 0 } raw ? raw : null;
    }

    private static readonly HashSet<string> Collections = new(StringComparer.Ordinal) { "project_members", "webhooks", "webhook_deliveries", "projects" };

    private static readonly Dictionary<string, string> StatusTones = new(StringComparer.Ordinal)
    {
        [WebhookDeliveryStatuses.Delivered] = DashboardTones.Ok,
        [WebhookDeliveryStatuses.Pending] = DashboardTones.Info,
        [WebhookDeliveryStatuses.Retrying] = DashboardTones.Warn,
        [WebhookDeliveryStatuses.Failed] = DashboardTones.Danger,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return string.Equals(live.Kind, DashboardLiveKinds.ProjectDeleted, StringComparison.Ordinal)
            || (string.Equals(live.Kind, DashboardLiveKinds.SystemChange, StringComparison.Ordinal)
                && live.Collection is { } collection
                && Collections.Contains(collection));
    }

    public static string StatusTone(string status) => StatusTones.TryGetValue(status, out var tone) ? tone : DashboardTones.Muted;

    public static string StatusLabel(string status) => status switch
    {
        WebhookDeliveryStatuses.Delivered => "Delivered",
        WebhookDeliveryStatuses.Failed => "Failed",
        WebhookDeliveryStatuses.Retrying => "Retrying",
        WebhookDeliveryStatuses.Pending => "Pending",
        { Length: > 0 } other => string.Create(CultureInfo.InvariantCulture, $"{char.ToUpperInvariant(other[0])}{other.AsSpan(1)}"),
        _ => "Unknown",
    };

    public static string HttpCodeTone(int statusCode) =>
        statusCode is >= 200 and < 300 ? DashboardTones.Ok
        : statusCode is >= 400 and < 500 ? DashboardTones.Warn
        : statusCode >= 500 ? DashboardTones.Danger : DashboardTones.Muted;

    public static string ShortId(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return id.Length > 14 ? $"{id[..6]}…{id[^6..]}" : id;
    }

    public static string? SelectedOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[WebhookQuery] is { Length: > 0 } selected ? selected : null;
    }

    public static string? BeforeOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view[BeforeQuery] is { Length: DeliveryIdLength } before && before.All(DeliveryIdAlphabet.Contains) ? before : null;
    }

    public static string PageUrl(string projectId, string? webhookId, string? before = null, string? database = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseQuery, database), (TenantQuery, database is null ? null : tenant), (WebhookQuery, webhookId), (BeforeQuery, before));

    public static string FragmentUrl(string projectId, string? webhookId, string? before = null, string? database = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (DatabaseQuery, database), (TenantQuery, database is null ? null : tenant), (WebhookQuery, webhookId), (BeforeQuery, before));

    public static string ActionUrl(string action, string projectId, string? webhookId, string? before, string? database = null, string? tenant = null) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.ActionUrl(Key, action, projectId), (DatabaseQuery, database), (TenantQuery, database is null ? null : tenant), (WebhookQuery, webhookId), (BeforeQuery, before));

    public static string NextAttemptText(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return delivery.NextAttemptAt is { } next && delivery.Status is WebhookDeliveryStatuses.Pending or WebhookDeliveryStatuses.Retrying
            ? DashboardFormat.Date(next)
            : "—";
    }

    public static string HostLabel(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : "Selected endpoint";

    public static string EndpointLabel(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.AbsolutePath.Length > 1 ? uri.Host + uri.AbsolutePath : uri.Host
            : "Selected endpoint";

    public static string EndpointPath(string destination)
    {
        if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri))
        {
            return "/";
        }

        return uri.PathAndQuery.Length > 0 ? uri.PathAndQuery : "/";
    }

    public static string DescribeDelivery(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var code = delivery.LastStatusCode is { } status ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" : "no HTTP response";
        var duration = delivery.LastDurationMs is { } ms ? $" in {ms.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty;
        return $"Attempt {delivery.AttemptCount.ToString(CultureInfo.InvariantCulture)}/{delivery.MaxAttempts.ToString(CultureInfo.InvariantCulture)}: {code}{duration}";
    }

    public static string FormatRequestSnippet(WebhookDeliveryInfo delivery, string destination)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("deliveryId", delivery.Id);
            writer.WriteString("eventId", delivery.EventId);
            writer.WriteString("eventType", delivery.EventType);
            writer.WriteString("destination", destination);
            writer.WriteString("createdAt", delivery.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WritePropertyName("headers");
            writer.WriteStartObject();
            writer.WriteString("X-TerraScale-Event", delivery.EventType);
            writer.WriteString("X-TerraScale-Delivery", delivery.Id);
            writer.WriteString("X-TerraScale-Signature", "HMAC-SHA256 (signed with endpoint secret)");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string FormatResponseSnippet(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("status", delivery.Status);
            if (delivery.LastStatusCode is { } httpStatus)
            {
                writer.WriteNumber("httpStatus", httpStatus);
            }
            else
            {
                writer.WriteNull("httpStatus");
            }

            writer.WriteNumber("attemptCount", delivery.AttemptCount);
            writer.WriteNumber("maxAttempts", delivery.MaxAttempts);
            if (delivery.LastDurationMs is { } durationMs)
            {
                writer.WriteNumber("durationMs", durationMs);
            }
            else
            {
                writer.WriteNull("durationMs");
            }

            if (delivery.DeliveredAt is { } deliveredAt)
            {
                writer.WriteString("deliveredAt", deliveredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNull("deliveredAt");
            }

            if (delivery.NextAttemptAt is { } nextAttemptAt)
            {
                writer.WriteString("nextAttemptAt", nextAttemptAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNull("nextAttemptAt");
            }

            if (delivery.LastError is { Length: > 0 } lastError)
            {
                writer.WriteString("lastError", lastError);
            }
            else
            {
                writer.WriteNull("lastError");
            }

            if (delivery.Extra is { Count: > 0 } extra)
            {
                foreach (var entry in extra)
                {
                    writer.WritePropertyName(entry.Key);
                    entry.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
