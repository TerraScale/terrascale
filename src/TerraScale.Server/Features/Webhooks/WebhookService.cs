using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union WebhookEventsOutcome(string[], WebhookInvalid);

public readonly union WebhookDescriptionOutcome(string, WebhookInvalid);

public sealed class WebhookService(
    WebhookStore store,
    WebhookSsrfGuard guard,
    WebhookSigner signer,
    WebhookDispatcher dispatcher,
    WebhookConfig config,
    SystemStore systemStore,
    TimeProvider time) : IDisposable
{
    public static readonly TimeSpan PreviousSecretGrace = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _createGate = new(1, 1);

    public async ValueTask<WebhookCreateOutcome> CreateAsync(
        string projectId,
        CreateWebhookRequest? request,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return new WebhookInvalid("Request body is required.");
        }

        var events = NormalizeEvents(request.Events);
        return events switch
        {
            string[] types => WebhookScopes.Normalize(request.Database) switch
            {
                WebhookScope scope => await CreateWithEventsAsync(projectId, request, types, scope, createdBy, cancellationToken),
                WebhookInvalid invalid => invalid,
            },
            WebhookInvalid invalid => invalid,
        };
    }

    private async ValueTask<WebhookCreateOutcome> CreateWithEventsAsync(
        string projectId,
        CreateWebhookRequest request,
        string[] events,
        WebhookScope scope,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        if (WebhookScopes.CheckEvents(scope, events) is { } invalidEvents)
        {
            return invalidEvents;
        }

        var description = NormalizeDescription(request.Description);
        return description switch
        {
            string text => await WebhookScopes.ResolveAsync(systemStore, projectId, scope, cancellationToken) switch
            {
                WebhookScope resolved => await CreateCheckedAsync(projectId, request.Url, events, text, request.Enabled, resolved, createdBy, cancellationToken),
                WebhookInvalid invalid => invalid,
                WebhookDatabaseNotFound missing => missing,
                WebhookStorageFailure failure => failure,
            },
            WebhookInvalid invalid => invalid,
        };
    }

    public async ValueTask<WebhookListOutcome> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var listed = await store.GetProjectWebhooksAsync(projectId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<WebhookRecord> records => new WebhookListResponse([.. records.Select(static record => record.ToInfo())]),
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookLookupOutcome> GetAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => record.ToInfo(),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookUpdateOutcome> UpdateAsync(
        string projectId,
        string webhookId,
        UpdateWebhookRequest? request,
        CancellationToken cancellationToken,
        CredentialAuthor? updatedBy = null)
    {
        if (request is null)
        {
            return new WebhookInvalid("Request body is required.");
        }

        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => await ApplyUpdateAsync(record, request, updatedBy, cancellationToken),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookDeleteOutcome> DeleteAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => await store.DeleteWebhookAsync(record.ProjectId, record.Id, cancellationToken),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookDeliveryListOutcome> ListDeliveriesAsync(
        string projectId,
        string webhookId,
        int limit,
        CancellationToken cancellationToken,
        string? before = null)
    {
        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => await ListRecordDeliveriesAsync(record, limit, before, cancellationToken),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookRotateOutcome> RotateSecretAsync(string projectId, string webhookId, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => await RotateRecordSecretAsync(record, rotatedBy, cancellationToken),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookRedeliverOutcome> RedeliverAsync(string projectId, string webhookId, string deliveryId, CancellationToken cancellationToken)
    {
        var found = await FindAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record => await dispatcher.RedeliverAsync(record, deliveryId, cancellationToken),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public ValueTask<WebhookTestOutcome> TestAsync(string projectId, string webhookId, CancellationToken cancellationToken) =>
        dispatcher.SendTestPingAsync(projectId, webhookId, cancellationToken);

    public void Dispose() => _createGate.Dispose();

    public static WebhookEventsOutcome NormalizeEvents(IReadOnlyList<string>? events)
    {
        if (events is null || events.Count == 0)
        {
            return new WebhookInvalid($"At least one event is required. Allowed events: {string.Join(", ", WebhookEventTypes.Subscribable)}.");
        }

        var normalized = new List<string>(events.Count);
        foreach (var raw in events)
        {
            var eventType = raw?.Trim() ?? string.Empty;
            if (!WebhookEventTypes.IsSubscribable(eventType))
            {
                return new WebhookInvalid($"Unknown webhook event '{eventType}'. Allowed events: {string.Join(", ", WebhookEventTypes.Subscribable)}.");
            }

            if (!normalized.Contains(eventType, StringComparer.Ordinal))
            {
                normalized.Add(eventType);
            }
        }

        return normalized.ToArray();
    }

    public static WebhookDescriptionOutcome NormalizeDescription(string? description)
    {
        var trimmed = description?.Trim() ?? string.Empty;
        return trimmed.Length > WebhookStore.MaxDescriptionLength
            ? new WebhookInvalid($"Description must be at most {WebhookStore.MaxDescriptionLength} characters.")
            : trimmed;
    }

    private async ValueTask<WebhookCreateOutcome> CreateCheckedAsync(
        string projectId,
        string? url,
        string[] events,
        string description,
        bool enabled,
        WebhookScope scope,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        var checkedUrl = await guard.ValidateUrlAsync(url, cancellationToken);
        return checkedUrl switch
        {
            SsrfAllowed allowed => await InsertAsync(projectId, allowed.Uri.AbsoluteUri, events, description, enabled, scope, createdBy, cancellationToken),
            SsrfBlocked blocked => new WebhookInvalid(blocked.Reason),
        };
    }

    private async ValueTask<WebhookCreateOutcome> InsertAsync(
        string projectId,
        string url,
        string[] events,
        string description,
        bool enabled,
        WebhookScope scope,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        await _createGate.WaitAsync(cancellationToken);
        try
        {
            var counted = await store.CountWebhooksAsync(projectId, cancellationToken);
            return counted switch
            {
                long count when count >= config.MaxPerProject =>
                    new WebhookLimitExceeded($"Project already has the maximum of {config.MaxPerProject} webhooks."),
                long => await InsertRecordAsync(projectId, url, events, description, enabled, scope, createdBy, cancellationToken),
                WebhookStorageFailure failure => failure,
            };
        }
        finally
        {
            _createGate.Release();
        }
    }

    private async ValueTask<WebhookCreateOutcome> InsertRecordAsync(
        string projectId,
        string url,
        string[] events,
        string description,
        bool enabled,
        WebhookScope scope,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        var secret = signer.CreateSecret();
        var inserted = await store.InsertWebhookAsync(
            projectId,
            url,
            secret,
            events,
            enabled,
            description.Length == 0 ? null : description,
            scope.Database,
            createdBy,
            cancellationToken);
        return inserted switch
        {
            WebhookRecord record => new CreatedWebhookResponse(
                record.Id,
                record.ProjectId,
                record.Url,
                secret.Value,
                record.SecretPrefix,
                record.Events,
                record.Enabled,
                record.Description,
                record.CreatedAt,
                record.UpdatedAt,
                record.Database),
            WebhookNotFound missing => new WebhookStorageFailure(missing.Message),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookUpdateOutcome> ApplyUpdateAsync(
        WebhookRecord record,
        UpdateWebhookRequest request,
        CredentialAuthor? updatedBy,
        CancellationToken cancellationToken)
    {
        if (WebhookScopes.CheckUnchanged(record, request.Database) is { } immutable)
        {
            return immutable;
        }

        var changes = new Dictionary<string, object?>();
        IReadOnlyList<string> subscribed = record.Events;
        if (request.Events is not null)
        {
            var events = NormalizeEvents(request.Events);
            var invalidEvents = events switch
            {
                string[] types => WebhookScopes.CheckEvents(new WebhookScope(record.Database), types)?.Message
                    ?? Record(changes, "events", subscribed = types),
                WebhookInvalid invalid => invalid.Message,
            };
            if (invalidEvents is not null)
            {
                return new WebhookInvalid(invalidEvents);
            }
        }

        if (request.Description is not null)
        {
            var description = NormalizeDescription(request.Description);
            var invalidDescription = description switch
            {
                string text => Record(changes, "description", text.Length == 0 ? null : text),
                WebhookInvalid invalid => invalid.Message,
            };
            if (invalidDescription is not null)
            {
                return new WebhookInvalid(invalidDescription);
            }
        }

        if (request.Enabled is { } enabled)
        {
            changes["enabled"] = enabled;
        }

        if (request.Url is not null)
        {
            var checkedUrl = await guard.ValidateUrlAsync(request.Url, cancellationToken);
            var invalidUrl = checkedUrl switch
            {
                SsrfAllowed allowed => Record(changes, "url", allowed.Uri.AbsoluteUri),
                SsrfBlocked blocked => blocked.Reason,
            };
            if (invalidUrl is not null)
            {
                return new WebhookInvalid(invalidUrl);
            }

            if (updatedBy is { } author)
            {
                changes[CredentialAttribution.Field] = author.Actor;
                author.WriteTo(changes);
            }
        }

        if (changes.Count == 0)
        {
            return record.ToInfo();
        }

        var updated = await store.UpdateWebhookAsync(record, changes, subscribed, request.Enabled is true && !record.Enabled, cancellationToken);
        return updated switch
        {
            WebhookRecord next => next.ToInfo(),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookDeliveryListOutcome> ListRecordDeliveriesAsync(WebhookRecord record, int limit, string? before, CancellationToken cancellationToken)
    {
        var listed = await store.ListWebhookDeliveriesAsync(record.Id, limit, before, cancellationToken);
        return listed switch
        {
            IReadOnlyList<WebhookDeliveryRecord> deliveries => await PageWithCursorAsync(record, deliveries, limit, cancellationToken),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookDeliveryListOutcome> PageWithCursorAsync(
        WebhookRecord record,
        IReadOnlyList<WebhookDeliveryRecord> deliveries,
        int limit,
        CancellationToken cancellationToken)
    {
        var items = deliveries.Select(static delivery => delivery.ToInfo()).ToArray();
        if (deliveries.Count == 0 || deliveries.Count < limit)
        {
            return new WebhookDeliveryListResponse(items);
        }

        var older = await store.ListWebhookDeliveriesAsync(record.Id, 1, deliveries[^1].Id, cancellationToken);
        return older switch
        {
            IReadOnlyList<WebhookDeliveryRecord> { Count: > 0 } => new WebhookDeliveryListResponse(items) { NextCursor = deliveries[^1].Id },
            IReadOnlyList<WebhookDeliveryRecord> => new WebhookDeliveryListResponse(items),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRotateOutcome> RotateRecordSecretAsync(WebhookRecord record, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var secret = signer.CreateSecret();
        var expiresAt = time.GetUtcNow() + PreviousSecretGrace;
        var changes = new Dictionary<string, object?>
        {
            ["secret_enc"] = secret.Encrypted,
            ["secret_prefix"] = secret.Prefix,
            ["previous_secret_enc"] = record.SecretEnc,
            ["previous_secret_expires_at"] = WebhookStore.FormatTimestamp(expiresAt),
        };
        if (rotatedBy is { } author)
        {
            changes[CredentialAttribution.Field] = author.Actor;
            author.WriteTo(changes);
        }

        var updated = await store.UpdateWebhookAsync(record, changes, cancellationToken);
        return updated switch
        {
            WebhookRecord next => new RotatedWebhookSecretResponse(next.Id, secret.Value, next.SecretPrefix, expiresAt),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRecordOutcome> FindAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var found = await store.GetWebhookWithListeningAsync(webhookId, cancellationToken);
        return found switch
        {
            WebhookRecord record when string.Equals(record.ProjectId, projectId, StringComparison.Ordinal) => record,
            WebhookRecord => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    private static string? Record(Dictionary<string, object?> changes, string field, object? value)
    {
        changes[field] = value;
        return null;
    }
}
