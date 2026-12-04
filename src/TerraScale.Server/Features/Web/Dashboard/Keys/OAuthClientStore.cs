using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Keys;

internal sealed record OAuthClientInfo(
    string Id,
    string ProjectId,
    string Name,
    string ClientId,
    string SecretPrefix,
    string RedirectUris,
    string Scopes,
    DateTimeOffset CreatedAt);

internal sealed record CreatedOAuthClient(OAuthClientInfo Client, string ClientSecret);

internal readonly record struct OAuthClientValidation(string Message);

internal readonly record struct OAuthClientStorageError(string Message);

internal readonly record struct OAuthClientNotFound(string Message);

internal readonly union OAuthClientListOutcome(IReadOnlyList<OAuthClientInfo>, OAuthClientStorageError);

internal readonly union OAuthClientCreateOutcome(CreatedOAuthClient, OAuthClientValidation, OAuthClientStorageError);

internal readonly union OAuthClientDeleteOutcome(bool, OAuthClientNotFound, OAuthClientStorageError);

internal readonly union OAuthCollectionOutcome(bool, OAuthClientStorageError);

internal static class OAuthClientStore
{
    public const string DefaultScopes = "openid profile email";

    private const string DatabaseName = "_oauth";
    private const string ClientsCollection = "clients";
    private const string ClientIdPrefix = "ts_cid_";
    private const string ClientSecretPrefix = "ts_csec_";
    private const int ClientIdBytes = 12;
    private const int ClientSecretBytes = 24;
    private const int SecretPrefixLength = 16;
    private const int MaxNameLength = 80;
    private const int MaxRedirectUris = 10;
    private const int ListLimit = 200;

    private static readonly char[] UriSeparators = [',', '\n', '\r', ' ', '\t'];
    private static readonly char[] ScopeSeparators = [',', ' ', '\n', '\r', '\t'];

    public static async ValueTask<OAuthClientListOutcome> ListAsync(DocumentEngine engine, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var result = await engine.QueryAsync(
            DatabaseKey(projectId),
            ClientsCollection,
            new QueryRequest(Sort: [new SortSpec("name")], Limit: ListLimit),
            cancellationToken);
        return result switch
        {
            QueryResponse response => (IReadOnlyList<OAuthClientInfo>)response.Items.Select(doc => ToInfo(projectId, doc)).ToArray(),
            CollectionNotFound => (IReadOnlyList<OAuthClientInfo>)[],
            EngineValidationFailure invalid => new OAuthClientStorageError(invalid.Message),
            StorageFailure failure => new OAuthClientStorageError(failure.Detail),
        };
    }

    public static async ValueTask<OAuthClientCreateOutcome> CreateAsync(
        DocumentEngine engine,
        string projectId,
        string name,
        string redirectUris,
        string scopes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var trimmedName = name.Trim();
        if (trimmedName.Length is < 1 or > MaxNameLength)
        {
            return new OAuthClientValidation($"Client name must be between 1 and {MaxNameLength} characters.");
        }

        if (NormalizeRedirectUris(redirectUris) is not { } normalizedUris)
        {
            return new OAuthClientValidation(
                $"Provide 1 to {MaxRedirectUris} absolute http:// or https:// redirect URIs without fragments, separated by commas or new lines.");
        }

        if (NormalizeScopes(scopes) is not { } normalizedScopes)
        {
            return new OAuthClientValidation("Scopes must be space- or comma-separated tokens of printable ASCII characters.");
        }

        var ensured = await EnsureCollectionAsync(engine, projectId, cancellationToken);
        return ensured switch
        {
            bool => await InsertAsync(engine, projectId, trimmedName, normalizedUris, normalizedScopes, cancellationToken),
            OAuthClientStorageError error => error,
        };
    }

    public static async ValueTask<OAuthClientDeleteOutcome> DeleteAsync(
        DocumentEngine engine,
        string projectId,
        string id,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var deleted = await engine.DeleteDocumentAsync(DatabaseKey(projectId), ClientsCollection, id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new OAuthClientNotFound($"OAuth client '{id}' not found."),
            CollectionNotFound => new OAuthClientNotFound($"OAuth client '{id}' not found."),
            ForeignKeyFailure failure => new OAuthClientStorageError(failure.Detail),
            StorageFailure failure => new OAuthClientStorageError(failure.Detail),
        };
    }

    public static IReadOnlyList<string> SplitRedirectUris(string stored) =>
        stored.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async ValueTask<OAuthCollectionOutcome> EnsureCollectionAsync(
        DocumentEngine engine,
        string projectId,
        CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(
            DatabaseKey(projectId),
            new CreateCollectionRequest(
                ClientsCollection,
                CollectionMode.Schema,
                [
                    new FieldDefinition("name", FieldType.Text, Required: true),
                    new FieldDefinition("client_id", FieldType.Text, Required: true, Unique: true),
                    new FieldDefinition("secret_prefix", FieldType.Text, Required: true),
                    new FieldDefinition("secret_hash", FieldType.Text, Required: true),
                    new FieldDefinition("redirect_uris", FieldType.Text, Required: true),
                    new FieldDefinition("scopes", FieldType.Text, Required: true),
                ]),
            cancellationToken);
        return created switch
        {
            CollectionDefinition => true,
            CollectionAlreadyExists => true,
            EngineValidationFailure invalid => new OAuthClientStorageError(invalid.Message),
            StorageFailure failure => new OAuthClientStorageError(failure.Detail),
        };
    }

    private static async ValueTask<OAuthClientCreateOutcome> InsertAsync(
        DocumentEngine engine,
        string projectId,
        string name,
        string redirectUris,
        string scopes,
        CancellationToken cancellationToken)
    {
        var clientId = ClientIdPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(ClientIdBytes));
        var clientSecret = ClientSecretPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(ClientSecretBytes));
        var payload = BuildPayload(
            name,
            clientId,
            clientSecret[..SecretPrefixLength],
            HashSecret(clientSecret),
            redirectUris,
            scopes);
        var inserted = await engine.InsertDocumentAsync(DatabaseKey(projectId), ClientsCollection, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedOAuthClient(ToInfo(projectId, doc), clientSecret),
            EngineValidationFailure invalid => new OAuthClientValidation(invalid.Message),
            UniqueConstraintFailure conflict => new OAuthClientStorageError(conflict.Detail),
            CollectionNotFound missing => new OAuthClientStorageError($"Collection '{missing.Name}' is missing."),
            DocumentNotFound missing => new OAuthClientStorageError($"Document '{missing.Id}' is missing."),
            ForeignKeyFailure failure => new OAuthClientStorageError(failure.Detail),
            StorageFailure failure => new OAuthClientStorageError(failure.Detail),
        };
    }

    private static string? NormalizeRedirectUris(string raw)
    {
        var entries = raw.Split(UriSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length is < 1 or > MaxRedirectUris)
        {
            return null;
        }

        List<string> accepted = [];
        foreach (var entry in entries)
        {
            if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                || uri.Fragment.Length > 0
                || uri.Host.Length == 0)
            {
                return null;
            }

            if (!accepted.Contains(entry, StringComparer.Ordinal))
            {
                accepted.Add(entry);
            }
        }

        return string.Join('\n', accepted);
    }

    private static string? NormalizeScopes(string raw)
    {
        var tokens = raw.Split(ScopeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return DefaultScopes;
        }

        List<string> accepted = [];
        foreach (var token in tokens)
        {
            foreach (var character in token)
            {
                if (character is < '!' or > '~' or '"' or '\\')
                {
                    return null;
                }
            }

            if (!accepted.Contains(token, StringComparer.Ordinal))
            {
                accepted.Add(token);
            }
        }

        return string.Join(' ', accepted);
    }

    private static string HashSecret(string secret) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static JsonElement BuildPayload(
        string name,
        string clientId,
        string secretPrefix,
        string secretHash,
        string redirectUris,
        string scopes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("client_id", clientId);
            writer.WriteString("secret_prefix", secretPrefix);
            writer.WriteString("secret_hash", secretHash);
            writer.WriteString("redirect_uris", redirectUris);
            writer.WriteString("scopes", scopes);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static OAuthClientInfo ToInfo(string projectId, StoredDocument doc) =>
        new(
            doc.Id,
            projectId,
            GetString(doc, "name"),
            GetString(doc, "client_id"),
            GetString(doc, "secret_prefix"),
            GetString(doc, "redirect_uris"),
            GetString(doc, "scopes"),
            doc.CreatedAt);

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String && element.GetString() is { } text
            ? text
            : throw new UnreachableException($"OAuth client document is missing string field '{field}'.");

    private static string DatabaseKey(string projectId) => SystemStore.ProjectDbKey(projectId, DatabaseName);
}
