using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class TenantSchemaPublisher(
    TenantAuthority authority,
    TenantAuthorityClient client,
    FeatureGateStore features,
    TenantAudit audit,
    SchemaTemplateStore templates)
{
    public async ValueTask<CreateSchemaTemplateResult> PublishAsync(
        HttpContext context, ProjectInfo project, SchemaTemplateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        var actor = await audit.ActorAsync(context, cancellationToken);
        var reply = authority.Resolve() switch
        {
            TenantAuthorityLocal => await PublishLocalAsync(project, request, actor, cancellationToken),
            TenantAuthorityRemote remote => await client.SendAsync(
                remote.Peer,
                new TenantAuthorityCommand(TenantAuthorityKinds.Schema, project.Id, remote.Peer.Node, authority.LocalRegion, actor, Schema: request),
                cancellationToken) switch
            {
                TenantAuthorityReply response => response,
                TenancyAuthorityUnavailable unavailable => TenantAuthorityReplies.Unavailable(unavailable),
            },
            TenancyAuthorityUnavailable unavailable => TenantAuthorityReplies.Unavailable(unavailable),
        };
        return reply switch
        {
            { Status: TenantAuthorityStatuses.Ok, Schema: { } schema } => schema with { Warning = SchemaPlanner.WarnAboutCircle(schema.Collections) },
            { Status: TenantAuthorityStatuses.Conflict, Message: { } message } => new ApiConflict(message, "schema_template_immutable"),
            { Status: TenantAuthorityStatuses.Invalid, Message: { } message } => new ApiBadRequest(message, "validation_error"),
            { Status: TenantAuthorityStatuses.FeatureDisabled } => SchemaVersionEndpointSupport.Disabled(),
            { Status: TenantAuthorityStatuses.Unavailable, Message: { } message, Code: { } code } =>
                new ApiServiceUnavailable(message, code, reply.Retryable ? TenantAuthority.RetryAfter : null),
            { } failure => new ApiInternalError(failure.Message ?? "Schema publication failed.", "storage_error"),
        };
    }

    internal async ValueTask<TenantAuthorityReply> PublishLocalAsync(
        ProjectInfo project, SchemaTemplateRequest request, TenantAuditActor actor, CancellationToken cancellationToken) =>
        await PlatformFeatures.CheckAsync(features, PlatformFeatures.Databases, project.OwnerId, cancellationToken) switch
        {
            PlatformFeatureDisabled => new TenantAuthorityReply(TenantAuthorityStatuses.FeatureDisabled),
            SystemStorageError error => TenantAuthorityReplies.Storage(error),
            PlatformFeatureEnabled => await templates.PublishAsync(project.Id, request, cancellationToken) switch
            {
                SchemaPublished published => await RecordAsync(actor, published.Template),
                StoredSchemaTemplate stored => new TenantAuthorityReply(TenantAuthorityStatuses.Ok, Schema: stored.ToInfo()),
                SchemaTemplateInvalid invalid => new TenantAuthorityReply(TenantAuthorityStatuses.Invalid, invalid.Message),
                SchemaTemplateImmutable conflict => new TenantAuthorityReply(TenantAuthorityStatuses.Conflict, conflict.Message),
                SchemaVersionStorageFailure failure => new TenantAuthorityReply(TenantAuthorityStatuses.Storage, failure.Message),
            },
        };

    private async ValueTask<TenantAuthorityReply> RecordAsync(TenantAuditActor actor, StoredSchemaTemplate template)
    {
        await audit.RecordAsync(template.ProjectId, actor, AuditActions.SchemaPublished, AuditTargets.SchemaTemplate, template.Name,
            AuditStore.Details(("version", template.Version.ToString(CultureInfo.InvariantCulture)), ("digest", template.Digest)));
        return new TenantAuthorityReply(TenantAuthorityStatuses.Ok, Schema: template.ToInfo());
    }
}
