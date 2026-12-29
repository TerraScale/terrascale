using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public readonly record struct TenantKeysRevoked(int Revoked, int Narrowed, DateTimeOffset TokensNotBefore);

public readonly union TenantKeysRevokeOutcome(TenantKeysRevoked, SystemStorageError);

public sealed partial class SystemStore
{
    public const string TenantTokenCutoffsCol = "tenant_token_cutoffs";

    private const string CutoffNotBeforeField = "not_before";
    private const int RevokeScanPage = 500;

    private readonly union CutoffReadOutcome(TenantTokenCutoff, SystemStorageError);

    private enum KeyRevision
    {
        Unchanged,
        Narrowed,
        Revoked,
    }

    private readonly union KeyRevisionOutcome(KeyRevision, SystemStorageError);

    private ValueTask EnsureTenantTokenCutoffsAsync(CancellationToken cancellationToken) =>
        EnsureCollectionAsync(new CreateCollectionRequest(
            TenantTokenCutoffsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Text, Required: true),
                new FieldDefinition(CutoffNotBeforeField, FieldType.DateTime, Required: true),
            ],
            Indexes: [new IndexDefinition("cutoff_not_before", [CutoffNotBeforeField])]), cancellationToken);

    public static readonly TimeSpan TenantCutoffRetention = TimeSpan.FromHours(2);

    public ValueTask<int> PruneTenantCutoffsAsync(DateTimeOffset before, CancellationToken cancellationToken) =>
        DeleteMatchingAsync(TenantTokenCutoffsCol, new FilterNode(FilterOperator.Lt, CutoffNotBeforeField, ToElement(FormatInstant(before))), CutoffNotBeforeField, cancellationToken);

    public async ValueTask<TenantKeysRevokeOutcome> RevokeTenantKeysAsync(string projectId, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        return await WriteTenantCutoffAsync(projectId, tenantId, timeProvider.GetUtcNow(), cancellationToken) switch
        {
            TenantTokenCutoff cutoff => await ForgetAndReviseAsync(projectId, tenantId, cutoff, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<TenantKeysRevokeOutcome> ForgetAndReviseAsync(string projectId, string tenantId, TenantTokenCutoff cutoff, CancellationToken cancellationToken)
    {
        await ForgetTenantReachAsync(tenantId, cancellationToken);
        return await ReviseTenantKeysAsync(projectId, tenantId, cutoff, cancellationToken);
    }

    private async ValueTask<TenantKeysRevokeOutcome> ReviseTenantKeysAsync(string projectId, string tenantId, TenantTokenCutoff cutoff, CancellationToken cancellationToken)
    {
        var revoked = 0;
        var narrowed = 0;
        string? after = null;
        while (true)
        {
            var page = await QueryProjectKeysAsync(projectId, after, cancellationToken);
            if (page is SystemStorageError pageFailure)
            {
                return pageFailure;
            }

            var docs = page switch
            {
                IReadOnlyList<StoredDocument> items => items,
                SystemStorageError => [],
            };
            foreach (var doc in docs.Where(doc => ListsTenant(StoredTenantAccess(doc), tenantId)))
            {
                switch (await ReviseKeyForDeletedTenantAsync(projectId, doc.Id, tenantId, cancellationToken))
                {
                    case KeyRevision.Revoked:
                        revoked++;
                        break;
                    case KeyRevision.Narrowed:
                        narrowed++;
                        break;
                    case KeyRevision:
                        break;
                    case SystemStorageError failure:
                        return failure;
                }
            }

            if (docs.Count < RevokeScanPage)
            {
                return new TenantKeysRevoked(revoked, narrowed, DateTimeOffset.FromUnixTimeSeconds(cutoff.NotBefore));
            }

            after = docs[^1].Id;
        }
    }

    private async ValueTask<LedgerItemsOutcome> QueryProjectKeysAsync(string projectId, string? after, CancellationToken cancellationToken)
    {
        List<FilterNode> filters = [EqFilter("project_id", projectId)];
        if (after is not null)
        {
            filters.Add(new FilterNode(FilterOperator.Gt, "id", ToElement(after)));
        }

        return await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: filters),
                Sort: [new SortSpec("id")],
                Limit: RevokeScanPage,
                IncludeTotal: false),
            cancellationToken) switch
        {
            QueryResponse response => (LedgerItemsOutcome)response.Items,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static ApiKeyTenantAccess StoredTenantAccess(StoredDocument doc) =>
        ApiKeyTenantAccess.Resolve(OptionalString(doc, ApiKeyTenantAccessField), StoredScopes(doc));

    private static bool ListsTenant(ApiKeyTenantAccess access, string tenantId) =>
        access.Mode == TenantAccessMode.Selected && access.TenantIds.Contains(tenantId, StringComparer.Ordinal);

    private async ValueTask<KeyRevisionOutcome> ReviseKeyForDeletedTenantAsync(string projectId, string keyId, string tenantId, CancellationToken cancellationToken)
    {
        using var gate = await _apiKeyGates.AcquireAsync(keyId, cancellationToken);
        return await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc when ListsTenant(StoredTenantAccess(doc), tenantId) => await ReviseHeldKeyAsync(projectId, doc, tenantId, cancellationToken),
            StoredDocument or DocumentNotFound => KeyRevision.Unchanged,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<KeyRevisionOutcome> ReviseHeldKeyAsync(string projectId, StoredDocument doc, string tenantId, CancellationToken cancellationToken)
    {
        var access = StoredTenantAccess(doc);
        var remaining = access.TenantIds.Where(id => !string.Equals(id, tenantId, StringComparison.Ordinal)).ToArray();
        var empty = remaining.Length + access.Types.Count + access.ExternalIdPrefixes.Count == 0;
        if (empty && !ReachesProjectDatabases(doc))
        {
            return await RevokeHeldApiKeyAsync(projectId, doc.Id, cancellationToken) switch
            {
                ApiKeyRevoked => KeyRevision.Revoked,
                SystemNotFound => KeyRevision.Unchanged,
                SystemStorageError failure => failure,
            };
        }

        var next = empty ? ApiKeyTenantAccess.ExplicitNone : access with { TenantIds = remaining };
        return await engine.UpdateDocumentAsync(
            SystemDb,
            ApiKeysCol,
            doc.Id,
            BuildJson(new Dictionary<string, object?> { [ApiKeyTenantAccessField] = next.ToStored() }),
            partial: true,
            cancellationToken) switch
        {
            StoredDocument => KeyRevision.Narrowed,
            DocumentNotFound => KeyRevision.Unchanged,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<CutoffReadOutcome> WriteTenantCutoffAsync(string projectId, string tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var existing = await ReadTenantCutoffAsync(tenantId, cancellationToken);
        if (existing is SystemStorageError failure)
        {
            return failure;
        }

        var previous = existing switch
        {
            TenantTokenCutoff cutoff => cutoff.NotBefore,
            SystemStorageError => 0,
        };
        var seconds = Math.Max(previous, now.ToUnixTimeSeconds());
        var written = await engine.UpsertDocumentAsync(
            SystemDb,
            TenantTokenCutoffsCol,
            tenantId,
            BuildJson(new Dictionary<string, object?>
            {
                ["project_id"] = projectId,
                [CutoffNotBeforeField] = FormatInstant(DateTimeOffset.FromUnixTimeSeconds(seconds)),
            }),
            cancellationToken);
        return written switch
        {
            StoredDocument => new TenantTokenCutoff(seconds),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<CutoffReadOutcome> ReadTenantCutoffAsync(string tenantId, CancellationToken cancellationToken) =>
        await engine.GetDocumentAsync(SystemDb, TenantTokenCutoffsCol, tenantId, cancellationToken: cancellationToken) switch
        {
            StoredDocument doc => new TenantTokenCutoff(OptionalInstant(doc, CutoffNotBeforeField)?.ToUnixTimeSeconds() ?? 0),
            DocumentNotFound => new TenantTokenCutoff(0),
            EngineValidationFailure => new TenantTokenCutoff(0),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };

    private async ValueTask<CutoffReadOutcome> LoadTenantCutoffAsync(string tenantId, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        return await ReadTenantCutoffAsync(tenantId, cancellationToken) switch
        {
            TenantTokenCutoff cutoff => authCache.RememberTenantCutoff(tenantId, cutoff, epoch),
            SystemStorageError failure => failure,
        };
    }
}
