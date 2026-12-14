using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly record struct WebhookScope(string? Database);

public readonly union WebhookScopeOutcome(WebhookScope, WebhookInvalid);

public readonly union WebhookScopeLookupOutcome(WebhookScope, WebhookInvalid, WebhookDatabaseNotFound, WebhookStorageFailure);

public static class WebhookScopes
{
    public const string DatabaseEventsMessage = "Database webhooks can subscribe to document, collection, backup and database.deleted events.";

    public const string ImmutableMessage = "A webhook's database cannot be changed. Delete the webhook and create a new one for the other database.";

    public static WebhookScopeOutcome Normalize(string? database)
    {
        var trimmed = database?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return new WebhookScope(null);
        }

        return Identifiers.IsValidName(trimmed)
            ? new WebhookScope(trimmed)
            : new WebhookInvalid($"Database '{trimmed}' is not a valid database name. Names must match ^[a-z][a-z0-9_]{{0,62}}$.");
    }

    public static WebhookInvalid? CheckEvents(WebhookScope scope, IReadOnlyList<string> events)
    {
        if (scope.Database is null)
        {
            return null;
        }

        foreach (var eventType in events)
        {
            if (!WebhookEventTypes.IsDatabaseScoped(eventType))
            {
                return new WebhookInvalid($"Event '{eventType}' is not available on database webhooks. {DatabaseEventsMessage}");
            }
        }

        return null;
    }

    public static WebhookInvalid? CheckUnchanged(WebhookRecord record, string? requested)
    {
        if (requested is null)
        {
            return null;
        }

        var normalized = requested.Trim();
        var current = record.Database ?? string.Empty;
        return string.Equals(normalized, current, StringComparison.Ordinal) ? null : new WebhookInvalid(ImmutableMessage);
    }

    public static async ValueTask<WebhookScopeLookupOutcome> ResolveAsync(
        SystemStore systemStore,
        string projectId,
        WebhookScope scope,
        CancellationToken cancellationToken)
    {
        if (scope.Database is not { } database)
        {
            return scope;
        }

        if (PlatformIdentity.IsProtectedDatabase(projectId, database))
        {
            return new WebhookInvalid("The internal system database cannot have webhooks.");
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => Databases.TenantAccess.Verify(projectId, info) switch
            {
                Databases.OrdinaryDatabaseBinding => new WebhookScope(info.Name),
                Databases.VerifiedTenantBinding => new WebhookScope(info.Name),
                Databases.TenantBindingMismatch => new WebhookDatabaseNotFound($"Database '{database}' not found in this project."),
            },
            SystemNotFound => new WebhookDatabaseNotFound($"Database '{database}' not found in this project."),
            SystemStorageError failure => new WebhookStorageFailure(failure.Message),
        };
    }
}
