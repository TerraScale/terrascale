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

    private readonly union KeyRevisionOutcome(bool, SystemStorageError);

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
        var offset = 0;
        while (true)
        {
            var gone = 0;
            var page = await QueryProjectKeysAsync(projectId, offset, cancellationToken);
            if (page is SystemStorageError pageFailure)
            {
                return pageFailure;
            }

            var docs = page switch
            {
                IReadOnlyList<StoredDocument> items => items,
                SystemStorageError => [],
            };
            foreach (var doc in docs)
            {
                var only = IsOnlyTenant(doc, tenantId);
                var revised = await ReviseKeyForDeletedTenantAsync(projectId, doc, tenantId, only, cancellationToken);
                if (revised is SystemStorageError failure)
                {
                    return failure;
                }

                if (revised is true)
                {
                    revoked += only ? 1 : 0;
                    gone += only ? 1 : 0;
                    narrowed += only ? 0 : 1;
                }
            }

            if (docs.Count < RevokeScanPage)
            {
                return new TenantKeysRevoked(revoked, narrowed, DateTimeOffset.FromUnixTimeSeconds(cutoff.NotBefore));
            }

            offset += docs.Count - gone;
        }
    }

    private async ValueTask<LedgerItemsOutcome> QueryProjectKeysAsync(string projectId, int offset, CancellationToken cancellationToken) =>
        await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("id")],
                Limit: RevokeScanPage,
                Offset: offset,
                IncludeTotal: false),
            cancellationToken) switch
        {
            QueryResponse response => (LedgerItemsOutcome)response.Items,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };

    private static bool IsOnlyTenant(StoredDocument doc, string tenantId) =>
        ApiKeyTenantAccess.Resolve(OptionalString(doc, ApiKeyTenantAccessField), StoredScopes(doc)) is
        {
            Mode: TenantAccessMode.Selected,
            TenantIds: [var only],
            Types.Count: 0,
            ExternalIdPrefixes.Count: 0,
        }
        && string.Equals(only, tenantId, StringComparison.Ordinal)
        && !ReachesProjectDatabases(doc);

    private async ValueTask<KeyRevisionOutcome> ReviseKeyForDeletedTenantAsync(string projectId, StoredDocument doc, string tenantId, bool only, CancellationToken cancellationToken)
    {
        var scopes = StoredScopes(doc);
        var access = ApiKeyTenantAccess.Resolve(OptionalString(doc, ApiKeyTenantAccessField), scopes);
        if (access.Mode != TenantAccessMode.Selected || !access.TenantIds.Contains(tenantId, StringComparer.Ordinal))
        {
            return false;
        }

        if (only)
        {
            return await RevokeApiKeyAsync(projectId, doc.Id, cancellationToken) switch
            {
                ApiKeyRevoked => true,
                SystemNotFound => false,
                SystemStorageError failure => failure,
            };
        }

        var remaining = access.TenantIds.Where(id => !string.Equals(id, tenantId, StringComparison.Ordinal)).ToArray();
        var next = remaining.Length + access.Types.Count + access.ExternalIdPrefixes.Count == 0
            ? ApiKeyTenantAccess.ExplicitNone
            : access with { TenantIds = remaining };
        var updated = await engine.UpdateDocumentAsync(
            SystemDb,
            ApiKeysCol,
            doc.Id,
            BuildJson(ScopeFields(scopes, next, ReachesProjectDatabases(doc))),
            partial: true,
            cancellationToken);
        return updated switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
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
