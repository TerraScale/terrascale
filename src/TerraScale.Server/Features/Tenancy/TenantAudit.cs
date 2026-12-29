using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record TenantAuditActor(string Type, string Id, string Label, string? IpAddress = null)
{
    public static TenantAuditActor System { get; } = new(AuditActors.System, AuditActors.System, AuditActors.System);
}

public sealed partial class TenantAudit(DocumentEngine engine, RequestAuth auth, TimeProvider timeProvider, ILogger<TenantAudit> logger)
{
    public async ValueTask<TenantAuditActor> ActorAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ip = context.Connection.RemoteIpAddress is { } address
            ? (address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString())
            : null;
        var caller = await auth.ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => new TenantAuditActor(AuditActors.User, user.UserId, user.Email, ip),
            AuthenticatedApiKey key => new TenantAuditActor(
                AuditActors.ApiKey,
                key.KeyId,
                AuditActors.KeyLabel(key.Name),
                ip),
            UnauthorizedCaller => TenantAuditActor.System with { IpAddress = ip },
        };
    }

    internal JsonElement Entry(
        string projectId,
        TenantAuditActor actor,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var values = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["actor_type"] = Bounded(actor.Type, AuditStore.MaxActionLength),
            ["actor_id"] = Bounded(actor.Id, AuditStore.MaxLabelLength),
            ["actor_label"] = Bounded(actor.Label, AuditStore.MaxLabelLength),
            ["action"] = action,
            ["target_type"] = targetType,
            ["target_id"] = Bounded(targetId, AuditStore.MaxLabelLength),
            ["created_at"] = SystemDocuments.Timestamp(timeProvider.GetUtcNow()),
        };
        if (Clean(metadata) is { Count: > 0 } clean)
        {
            values["metadata_json"] = JsonSerializer.Serialize(clean, ServerJson.Options);
        }

        if (actor.IpAddress is { Length: > 0 } ip)
        {
            values["ip_address"] = Bounded(ip, AuditStore.MaxLabelLength);
        }

        return SystemDocuments.BuildJson(values);
    }

    public async ValueTask RecordAsync(
        string projectId,
        TenantAuditActor actor,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            AuditStore.Collection,
            Entry(projectId, actor, action, targetType, targetId, metadata),
            cancellationToken: CancellationToken.None);
        var failure = inserted switch
        {
            StoredDocument => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            DocumentNotFound dnf => $"document '{dnf.Id}' vanished",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            LogRecordFailed(logger, action, projectId, failure);
        }
    }

    private static Dictionary<string, string>? Clean(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is not { Count: > 0 })
        {
            return null;
        }

        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (clean.Count >= AuditStore.MaxMetadataEntries)
            {
                break;
            }

            if (key.Length is > 0 and <= AuditStore.MaxActionLength && value is { Length: > 0 })
            {
                clean[key] = Bounded(value, AuditStore.MaxMetadataValueLength);
            }
        }

        return clean;
    }

    private static string Bounded(string value, int max) => value.Length <= max ? value : value[..max];

    [LoggerMessage(EventId = 8150, Level = LogLevel.Warning, Message = "Tenancy audit record {Action} for project {ProjectId} was not stored: {Detail}")]
    private static partial void LogRecordFailed(ILogger logger, string action, string projectId, string detail);
}
