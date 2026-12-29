using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.ContainerDeployments;

public static class RegistryTokenScopes
{
    public const string Pull = "pull";
    public const string Push = "push";

    public static bool IsValid(string? scope) => scope is Pull or Push;
}

public sealed record RegistryTokenSummary(
    string Id,
    string ProjectId,
    string Service,
    string Label,
    string Scope,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt);

public sealed record RegistryTokenIssued(RegistryTokenSummary Token, string Secret);

public sealed record RegistryTokenGrant(string Id, string ProjectId, string Service, string Scope, string OwnerId);

public readonly union RegistryTokenCreateOutcome(RegistryTokenIssued, ContainerError);
public readonly union RegistryTokenListOutcome(IReadOnlyList<RegistryTokenSummary>, ContainerError);
public readonly union RegistryTokenRevokeOutcome(bool, ContainerError);
public readonly union RegistryTokenCheckOutcome(RegistryTokenGrant, ContainerError);

public sealed class RegistryTokenStore(DocumentEngine engine, SystemStore systemStore, TimeProvider timeProvider)
{
    internal const string Collection = "registry_tokens";
    internal const string TokenPrefix = "tsr_";
    internal const int MaxTokensPerService = 32;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(90);

    internal static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("service", FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
            new FieldDefinition("label", FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
            new FieldDefinition("scope", FieldType.Text, Required: true, AllowedValues: [RegistryTokenScopes.Pull, RegistryTokenScopes.Push]),
            new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true, MinLength: 64, MaxLength: 64),
            new FieldDefinition("created_by", FieldType.Text, Required: true, MaxLength: 64),
            new FieldDefinition("created_at", FieldType.Text, Required: true, MaxLength: 40),
            new FieldDefinition("expires_at", FieldType.Text, MaxLength: 40),
            new FieldDefinition("revoked_at", FieldType.Text, MaxLength: 40),
        ],
        [new IndexDefinition("registry_token_service", ["project_id", "service"])]);

    internal static bool IsRegistryToken(ReadOnlySpan<char> value) => value.StartsWith(TokenPrefix, StringComparison.Ordinal);

    internal async ValueTask<RegistryTokenCreateOutcome> CreateAsync(
        string projectId,
        string service,
        string label,
        string scope,
        string createdBy,
        int? expiresInDays,
        CancellationToken cancellationToken)
    {
        var trimmedLabel = (label ?? string.Empty).Trim();
        if (trimmedLabel.Length is 0 or > 64 || trimmedLabel.Any(char.IsControl))
        {
            return ContainerError.Invalid("Label must be 1-64 printable characters.");
        }

        if (!RegistryTokenScopes.IsValid(scope))
        {
            return ContainerError.Invalid("Scope must be 'pull' or 'push'.");
        }

        if (expiresInDays is <= 0 or > 365)
        {
            return ContainerError.Invalid("expiresInDays must be between 1 and 365.");
        }

        var existingCount = await engine.CountDocumentsAsync(
            SystemStore.SystemDb,
            Collection,
            new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("service", service)]),
            cancellationToken);
        if (existingCount is long total && total >= MaxTokensPerService)
        {
            return new ContainerError(StatusCodes.Status429TooManyRequests, "token_limit",
                $"A service can have at most {MaxTokensPerService} registry tokens.");
        }

        var now = timeProvider.GetUtcNow();
        var expiresAt = expiresInDays is { } days ? now.AddDays(days) : now.Add(DefaultLifetime);
        var secret = TokenPrefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var hash = HashToken(secret);
        var id = Ulid.NewUlid().ToString();
        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["service"] = service,
            ["label"] = trimmedLabel,
            ["scope"] = scope,
            ["token_hash"] = hash,
            ["created_by"] = createdBy,
            ["created_at"] = FormatTime(now),
            ["expires_at"] = FormatTime(expiresAt),
            ["revoked_at"] = null,
        });

        return await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([new TransactionOperation(TransactionOpKind.Create, Collection, id, payload)]),
            cancellationToken) switch
        {
            TransactionResponse => new RegistryTokenIssued(
                new RegistryTokenSummary(id, projectId, service, trimmedLabel, scope, now, expiresAt, null),
                secret),
            DocumentNotFound => ContainerError.Unavailable("Registry token store is unavailable."),
            CollectionNotFound => ContainerError.Unavailable("Registry token store is unavailable."),
            EngineValidationFailure invalid => ContainerError.Invalid(invalid.Message),
            UniqueConstraintFailure => ContainerError.Conflict("token_conflict", "Please retry token creation."),
            ForeignKeyFailure => ContainerError.Missing(),
            StorageFailure => ContainerError.Unavailable("Registry token store is unavailable."),
        };
    }

    internal async ValueTask<RegistryTokenListOutcome> ListAsync(string projectId, string service, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("service", service)]),
            Sort: [new SortSpec("created_at", SortDirection.Desc)],
            Limit: MaxTokensPerService,
            IncludeTotal: false);
        return await engine.QueryAsync(SystemStore.SystemDb, Collection, query, cancellationToken) switch
        {
            QueryResponse page => page.Items.Select(ToSummary).ToArray(),
            CollectionNotFound => Array.Empty<RegistryTokenSummary>(),
            EngineValidationFailure => ContainerError.Unavailable("Registry token store is unavailable."),
            StorageFailure => ContainerError.Unavailable("Registry token store is unavailable."),
        };
    }

    internal async ValueTask<RegistryTokenRevokeOutcome> RevokeAsync(
        string projectId,
        string service,
        string tokenId,
        CancellationToken cancellationToken)
    {
        var got = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, tokenId, cancellationToken: cancellationToken);
        if (got is not StoredDocument doc
            || SystemDocuments.ReadRequiredString(doc, "project_id") != projectId
            || SystemDocuments.ReadRequiredString(doc, "service") != service)
        {
            return got is StorageFailure
                ? ContainerError.Unavailable("Registry token store is unavailable.")
                : new ContainerError(StatusCodes.Status404NotFound, "token_not_found", "Registry token not found.");
        }

        var existingRevoked = SystemDocuments.ReadString(doc, "revoked_at");
        if (existingRevoked is not null)
        {
            return true;
        }

        var patch = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["service"] = service,
            ["label"] = SystemDocuments.ReadRequiredString(doc, "label"),
            ["scope"] = SystemDocuments.ReadRequiredString(doc, "scope"),
            ["token_hash"] = SystemDocuments.ReadRequiredString(doc, "token_hash"),
            ["created_by"] = SystemDocuments.ReadRequiredString(doc, "created_by"),
            ["created_at"] = SystemDocuments.ReadRequiredString(doc, "created_at"),
            ["expires_at"] = SystemDocuments.ReadString(doc, "expires_at"),
            ["revoked_at"] = FormatTime(timeProvider.GetUtcNow()),
        });
        return await engine.UpdateDocumentAsync(SystemStore.SystemDb, Collection, tokenId, patch, partial: false, cancellationToken) switch
        {
            StoredDocument => true,
            DocumentNotFound => false,
            CollectionNotFound => ContainerError.Unavailable("Registry token store is unavailable."),
            EngineValidationFailure invalid => ContainerError.Invalid(invalid.Message),
            UniqueConstraintFailure => ContainerError.Unavailable("Registry token store is unavailable."),
            ForeignKeyFailure => new ContainerError(StatusCodes.Status404NotFound, "token_not_found", "Registry token not found."),
            StorageFailure => ContainerError.Unavailable("Registry token store is unavailable."),
        };
    }

    internal async ValueTask<RegistryTokenCheckOutcome> VerifyAsync(string rawSecret, CancellationToken cancellationToken)
    {
        if (!IsRegistryToken(rawSecret) || rawSecret.Length < 20 || rawSecret.Length > 256)
        {
            return new ContainerError(StatusCodes.Status401Unauthorized, "unauthorized", "Invalid registry token.");
        }

        var hash = HashToken(rawSecret);
        var query = new QueryRequest(Where: Eq("token_hash", hash), Limit: 1, IncludeTotal: false);
        var found = await engine.QueryAsync(SystemStore.SystemDb, Collection, query, cancellationToken);
        if (found is not QueryResponse { Items: [var doc] })
        {
            return found is StorageFailure
                ? ContainerError.Unavailable("Registry token store is unavailable.")
                : new ContainerError(StatusCodes.Status401Unauthorized, "unauthorized", "Invalid registry token.");
        }

        if (SystemDocuments.ReadString(doc, "revoked_at") is not null)
        {
            return new ContainerError(StatusCodes.Status401Unauthorized, "unauthorized", "This registry token has been revoked.");
        }

        if (ParseTime(SystemDocuments.ReadString(doc, "expires_at")) is { } expires && expires <= timeProvider.GetUtcNow())
        {
            return new ContainerError(StatusCodes.Status401Unauthorized, "unauthorized", "This registry token has expired.");
        }

        var projectId = SystemDocuments.ReadRequiredString(doc, "project_id");
        var project = await systemStore.GetProjectFreshAsync(projectId, cancellationToken);
        if (project is not ProjectInfo info)
        {
            return project is SystemStorageError
                ? ContainerError.Unavailable("Project state could not be verified.")
                : new ContainerError(StatusCodes.Status401Unauthorized, "unauthorized", "The project for this registry token no longer exists.");
        }

        return new RegistryTokenGrant(
            doc.Id,
            projectId,
            SystemDocuments.ReadRequiredString(doc, "service"),
            SystemDocuments.ReadRequiredString(doc, "scope"),
            info.OwnerId);
    }

    private static RegistryTokenSummary ToSummary(StoredDocument doc) => new(
        doc.Id,
        SystemDocuments.ReadRequiredString(doc, "project_id"),
        SystemDocuments.ReadRequiredString(doc, "service"),
        SystemDocuments.ReadRequiredString(doc, "label"),
        SystemDocuments.ReadRequiredString(doc, "scope"),
        ParseTime(SystemDocuments.ReadRequiredString(doc, "created_at")) ?? DateTimeOffset.UnixEpoch,
        ParseTime(SystemDocuments.ReadString(doc, "expires_at")),
        ParseTime(SystemDocuments.ReadString(doc, "revoked_at")));

    private static string HashToken(string secret) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseTime(string? value) =>
        value is not null
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));
}
