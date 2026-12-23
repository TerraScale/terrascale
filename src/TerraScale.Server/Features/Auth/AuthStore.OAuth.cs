using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct OAuthClientRecord(OAuthClientInfo Info, string SecretHash);

public readonly record struct OAuthClientNotFound(string ClientId);

public readonly record struct OAuthClientDeleted(string ClientId, string Name);

public readonly record struct OAuthClientIsPublic(string ClientId);

public readonly record struct OAuthClientGrants(IReadOnlyList<string> AuthorizationIds, IReadOnlyList<string> TokenIds);

public readonly union OAuthClientGrantsOutcome(OAuthClientGrants, SystemStorageError);

public readonly union OAuthClientRecordsOutcome(IReadOnlyList<OAuthClientInfo>, SystemStorageError);

public readonly union OAuthClientCreateOutcome(CreatedOAuthClientResponse, SystemValidation, SystemStorageError);

public readonly union OAuthClientListOutcome(ItemPage<OAuthClientInfo>, SystemStorageError);

public readonly union OAuthClientLookupOutcome(OAuthClientRecord, OAuthClientNotFound, SystemStorageError);

public readonly union OAuthClientDeleteOutcome(OAuthClientDeleted, OAuthClientNotFound, SystemStorageError);

public readonly union OAuthClientUpdateOutcome(OAuthClientInfo, OAuthClientNotFound, SystemValidation, SystemStorageError);

public readonly union ClientSecretCheckOutcome(bool, SystemStorageError);

public readonly union OAuthClientRotateOutcome(CreatedOAuthClientResponse, OAuthClientNotFound, OAuthClientIsPublic, SystemStorageError);

public sealed partial class AuthStore
{
    public const string PkceMethod = "S256";

    private const int MaxRedirectUris = 10;
    private const int MaxClientNameLength = 80;
    private const int ClientPurgePageSize = 500;
    private const int MaxClientPurgePages = 200;

    private readonly union IdListOutcome(IReadOnlyList<string>, SystemStorageError);

    public async ValueTask<OAuthClientCreateOutcome> CreateOAuthClientAsync(
        string projectId,
        CreateOAuthClientRequest request,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        if (NormalizeClientName(request.Name) is not { } name)
        {
            return new SystemValidation($"OAuth client name must be between 1 and {MaxClientNameLength} characters.");
        }
        if (ValidateRedirectUris(request.RedirectUris) is not { } distinctUris)
        {
            return RedirectUrisInvalid();
        }

        var scopes = OAuthScopes.Parse(request.Scopes is { Length: > 0 } requestedScopes ? requestedScopes : OAuthScopes.Default);
        if (!OAuthScopes.AreSupported(scopes))
        {
            return new SystemValidation($"Scopes must be a space-separated subset of: {string.Join(' ', OAuthScopes.Supported)}.");
        }

        var clientId = $"tsc_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        var secret = request.IsPublic ? null : crypto.GenerateSecretToken("ts_cs");
        var secretHash = secret is null ? string.Empty : crypto.HashToken(secret);
        var payload = Payload(writer =>
        {
            writer.WriteString("project_id", projectId);
            writer.WriteString("client_id", clientId);
            writer.WriteString("client_secret_hash", secretHash);
            writer.WriteString("name", name);
            WriteRedirectUris(writer, distinctUris);
            writer.WriteString("scopes", OAuthScopes.Join(scopes));
            writer.WriteBoolean("is_public", request.IsPublic);
            if (createdBy is { } author)
            {
                writer.WriteString(CredentialAttribution.Field, author.Actor);
                author.WriteTo(writer);
            }
        });
        if (PlatformStorage.IsSplit && await ProjectMissingAsync(projectId, cancellationToken) is { } missing)
        {
            return missing switch
            {
                SystemValidation invalid => invalid,
                SystemStorageError s => s,
            };
        }

        var inserted = await InsertAsync(OAuthClientsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedOAuthClientResponse(ToClientInfo(doc), secret),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    private readonly union ProjectMissing(SystemValidation, SystemStorageError);

    private async ValueTask<ProjectMissing?> ProjectMissingAsync(string projectId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument => null,
            DocumentNotFound => new SystemValidation("The project no longer exists."),
            EngineValidationFailure => new SystemValidation("The project no longer exists."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<OAuthClientListOutcome> ListOAuthClientsAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            AuthDb,
            OAuthClientsCol,
            new QueryRequest(
                Where: Eq("project_id", projectId),
                Sort: [new SortSpec("name"), new SortSpec("id")],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return found switch
        {
            QueryResponse r => await ActivePageAsync(r, page, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<OAuthClientRecordsOutcome> ListOAuthClientsCreatedByAsync(
        string projectId,
        IReadOnlyList<string> creators,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(creators);
        if (creators.Count == 0)
        {
            return (IReadOnlyList<OAuthClientInfo>)[];
        }

        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Eq("project_id", projectId),
                new FilterNode(
                    FilterOperator.Or,
                    Children:
                    [
                        new FilterNode(FilterOperator.In, CredentialAttribution.Field, JsonSerializer.SerializeToElement(creators, ServerJson.Options)),
                        new FilterNode(FilterOperator.In, CredentialAuthor.UserField, JsonSerializer.SerializeToElement(creators, ServerJson.Options)),
                    ]),
            ]);
        var clients = new List<OAuthClientInfo>();
        for (var page = 0; page < MaxClientPurgePages; page++)
        {
            var found = await FindManyAsync(
                OAuthClientsCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: ClientPurgePageSize, Offset: clients.Count, IncludeTotal: false),
                cancellationToken);
            if (found is SystemStorageError failure)
            {
                return failure;
            }

            var batch = found is IReadOnlyList<StoredDocument> docs ? docs : [];
            foreach (var doc in batch)
            {
                clients.Add(ToClientInfo(doc));
            }

            if (batch.Count < ClientPurgePageSize)
            {
                break;
            }
        }

        await revoked.WhenLoadedAsync(cancellationToken);
        return clients.Where(client => !IsRevoked(client)).ToArray();
    }

    private async ValueTask<OAuthClientListOutcome> ActivePageAsync(QueryResponse response, PageRequest page, CancellationToken cancellationToken)
    {
        await revoked.WhenLoadedAsync(cancellationToken);
        return new ItemPage<OAuthClientInfo>(
            [.. response.Items.Select(ToClientInfo).Where(client => !IsRevoked(client))],
            CursorPagination.NextCursor(page, response.Items.Count, response.Total));
    }

    private async ValueTask<OAuthClientLookupOutcome> UnlessDeniedAsync(OAuthClientRecord client, CancellationToken cancellationToken)
    {
        await revoked.WhenLoadedAsync(cancellationToken);
        return IsRevoked(client.Info) ? new OAuthClientNotFound(client.Info.ClientId) : client;
    }

    private bool IsRevoked(OAuthClientInfo client)
    {
        if (!revoked.IsClientRevoked(client.ClientId))
        {
            return false;
        }

        revoked.Sweep(new ClientSweep(client.ClientId));
        return true;
    }

    public async ValueTask<RevokedEraseOutcome> EraseRevokedClientAsync(string clientId, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(OAuthClientsCol, Eq("client_id", clientId), cancellationToken);
        return found switch
        {
            StoredDocument doc => await EraseRevokedClientDocumentAsync(doc, cancellationToken),
            NoMatchingDocument => false,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<RevokedEraseOutcome> EraseRevokedClientDocumentByIdAsync(string documentId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(AuthDb, OAuthClientsCol, documentId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await EraseRevokedClientDocumentAsync(doc, cancellationToken),
            DocumentNotFound => false,
            CollectionNotFound => false,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<RevokedEraseOutcome> EraseRevokedClientDocumentAsync(StoredDocument doc, CancellationToken cancellationToken)
    {
        var clientId = GetString(doc, "client_id");
        if (!revoked.IsClientRevoked(clientId))
        {
            return false;
        }

        var removed = await RemoveAsync(OAuthClientsCol, doc.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => await PurgeClientGrantsAsync(doc.Id, clientId, GetString(doc, "name"), cancellationToken) switch
            {
                OAuthClientDeleted => true,
                OAuthClientNotFound => true,
                SystemStorageError s => s,
            },
            DocumentNotFound => false,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientGrantsOutcome> ListClientGrantsAsync(string applicationId, CancellationToken cancellationToken)
    {
        var authorizations = await ListGrantIdsAsync(OAuthGrantStore.AuthorizationsCol, applicationId, cancellationToken);
        if (authorizations is SystemStorageError authorizationFailure)
        {
            return authorizationFailure;
        }

        var tokens = await ListGrantIdsAsync(OAuthGrantStore.TokensCol, applicationId, cancellationToken);
        return tokens switch
        {
            IReadOnlyList<string> tokenIds => new OAuthClientGrants(authorizations is IReadOnlyList<string> authorizationIds ? authorizationIds : [], tokenIds),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<IdListOutcome> ListGrantIdsAsync(string collection, string applicationId, CancellationToken cancellationToken)
    {
        var filter = Eq(OAuthGrantStore.ApplicationIdField, applicationId);
        var found = await FindManyAsync(collection,
            new QueryRequest(Where: filter, Select: ["id"], Limit: DocumentEngine.MaxTransactionOperations, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => docs.Select(static doc => doc.Id).ToArray(),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<OAuthClientLookupOutcome> GetOAuthClientByClientIdAsync(string clientId, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(OAuthClientsCol, Eq("client_id", clientId), cancellationToken);
        return found switch
        {
            StoredDocument doc => await UnlessDeniedAsync(new OAuthClientRecord(ToClientInfo(doc), GetString(doc, "client_secret_hash")), cancellationToken),
            NoMatchingDocument => new OAuthClientNotFound(clientId),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientLookupOutcome> GetOAuthClientByIdAsync(string id, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(AuthDb, OAuthClientsCol, id, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await UnlessDeniedAsync(new OAuthClientRecord(ToClientInfo(doc), GetString(doc, "client_secret_hash")), cancellationToken),
            DocumentNotFound => new OAuthClientNotFound(id),
            EngineValidationFailure => new OAuthClientNotFound(id),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<OAuthClientUpdateOutcome> UpdateOAuthClientAsync(
        string projectId,
        string clientId,
        UpdateOAuthClientRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Name is null && request.RedirectUris is null)
        {
            return new SystemValidation("Provide name and/or redirectUris to update.");
        }

        var name = request.Name is null ? null : NormalizeClientName(request.Name);
        if (request.Name is not null && name is null)
        {
            return new SystemValidation($"OAuth client name must be between 1 and {MaxClientNameLength} characters.");
        }

        var redirectUris = request.RedirectUris is null ? null : ValidateRedirectUris(request.RedirectUris);
        if (request.RedirectUris is not null && redirectUris is null)
        {
            return RedirectUrisInvalid();
        }

        var lookup = await GetOwnedClientAsync(projectId, clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => await ApplyClientUpdateAsync(client.Info, name, redirectUris, cancellationToken),
            OAuthClientNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientRotateOutcome> RotateOAuthClientSecretAsync(
        string projectId,
        string clientId,
        CredentialAuthor? rotatedBy,
        CancellationToken cancellationToken)
    {
        var lookup = await GetOwnedClientAsync(projectId, clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when client.Info.IsPublic => new OAuthClientIsPublic(client.Info.ClientId),
            OAuthClientRecord client => await StoreRotatedSecretAsync(client, rotatedBy, cancellationToken),
            OAuthClientNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientDeleteOutcome> DeleteOAuthClientAsync(
        string projectId,
        string clientId,
        CancellationToken cancellationToken)
    {
        var lookup = await GetOwnedClientAsync(projectId, clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => await RemoveOAuthClientAsync(client.Info, cancellationToken),
            OAuthClientNotFound notFound => notFound,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ClientSecretCheckOutcome> VerifyClientSecretAsync(OAuthClientRecord client, string secret, CancellationToken cancellationToken)
    {
        if (client.SecretHash.Length == 0 || secret.Length == 0)
        {
            return false;
        }

        var current = await ledger.CurrentClientSecretAsync(client.Info.ClientId, client.SecretHash, cancellationToken);
        return current switch
        {
            RotatedSecret rotated => SecretMatches(rotated.SecretHash, secret),
            NoRotatedSecret => SecretMatches(client.SecretHash, secret),
            SystemStorageError s => s,
        };
    }

    private bool SecretMatches(string secretHash, string secret)
    {
        var stored = Encoding.ASCII.GetBytes(secretHash);
        var matches = CryptographicOperations.FixedTimeEquals(stored, Encoding.ASCII.GetBytes(crypto.HashToken(secret)));
        var legacy = CryptographicOperations.FixedTimeEquals(stored, Encoding.ASCII.GetBytes(crypto.LegacyHashToken(secret)));
        return matches | legacy;
    }

    private async ValueTask<OAuthClientLookupOutcome> GetOwnedClientAsync(string projectId, string clientId, CancellationToken cancellationToken)
    {
        var lookup = await GetOAuthClientByClientIdAsync(clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when string.Equals(client.Info.ProjectId, projectId, StringComparison.Ordinal) => client,
            OAuthClientRecord => new OAuthClientNotFound(clientId),
            OAuthClientNotFound notFound => notFound,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<OAuthClientUpdateOutcome> ApplyClientUpdateAsync(
        OAuthClientInfo client,
        string? name,
        string[]? redirectUris,
        CancellationToken cancellationToken)
    {
        var payload = Payload(writer =>
        {
            if (name is not null)
            {
                writer.WriteString("name", name);
            }
            if (redirectUris is not null)
            {
                WriteRedirectUris(writer, redirectUris);
            }
        });
        var updated = await UpdateAsync(OAuthClientsCol, client.Id, payload, cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToClientInfo(doc),
            DocumentNotFound => new OAuthClientNotFound(client.ClientId),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<OAuthClientRotateOutcome> StoreRotatedSecretAsync(OAuthClientRecord client, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var secret = crypto.GenerateSecretToken("ts_cs");
        var secretHash = crypto.HashToken(secret);
        var committed = await engine.ExecuteTransactionAsync(
            AuthDb,
            new TransactionRequest(
            [
                new TransactionOperation(
                    TransactionOpKind.Update,
                    OAuthClientsCol,
                    client.Info.Id,
                    Payload(writer =>
                    {
                        writer.WriteString("client_secret_hash", secretHash);
                        if (rotatedBy is { } author)
                        {
                            writer.WriteString(CredentialAttribution.Field, author.Actor);
                            author.WriteTo(writer);
                        }
                    })),
                ledger.RotateClientSecret(client.Info.ClientId, secretHash, client.SecretHash),
            ]),
            cancellationToken);
        return committed switch
        {
            TransactionResponse => new CreatedOAuthClientResponse(client.Info, secret),
            DocumentNotFound => new OAuthClientNotFound(client.Info.ClientId),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private async ValueTask<OAuthClientDeleteOutcome> RemoveOAuthClientAsync(OAuthClientInfo client, CancellationToken cancellationToken)
    {
        if (await ledger.WriteAsync([ledger.DenyClient(client.ClientId)], cancellationToken) is { } denyFailure)
        {
            return denyFailure;
        }

        var removed = await RemoveAsync(OAuthClientsCol, client.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => await PurgeClientGrantsAsync(client.Id, client.ClientId, client.Name, cancellationToken),
            DocumentNotFound => await PurgeClientGrantsAsync(client.Id, client.ClientId, client.Name, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<OAuthClientDeleteOutcome> PurgeClientGrantsAsync(string applicationId, string clientId, string name, CancellationToken cancellationToken)
    {
        return await oauthGrants.DeleteApplicationGrantsAsync(applicationId, cancellationToken) switch
        {
            long => new OAuthClientDeleted(clientId, name),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<PurgeOutcome> PurgeByFilterAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var purged = 0;
        for (var page = 0; page < MaxClientPurgePages; page++)
        {
            var found = await FindManyAsync(collection, new QueryRequest(Where: filter, Select: ["id"], Limit: ClientPurgePageSize, IncludeTotal: false), cancellationToken);
            if (found is SystemStorageError failure)
            {
                return failure;
            }

            var batch = found is IReadOnlyList<StoredDocument> docs ? docs : [];
            foreach (var doc in batch)
            {
                var removed = await RemoveAsync(collection, doc.Id, cancellationToken);
                if (removed is SystemStorageError removeFailure)
                {
                    return removeFailure;
                }

                purged++;
            }

            if (batch.Count < ClientPurgePageSize)
            {
                return purged;
            }
        }

        return purged;
    }

    private static string? NormalizeClientName(string? rawName) =>
        rawName?.Trim() is { Length: >= 1 and <= MaxClientNameLength } name && !name.Any(char.IsControl) ? name : null;

    private static string[]? ValidateRedirectUris(IReadOnlyList<string>? redirectUris) =>
        redirectUris is { Count: >= 1 and <= MaxRedirectUris } uris && uris.All(static uri => uri is not null && IsValidRedirectUri(uri))
            ? uris.Distinct(StringComparer.Ordinal).ToArray()
            : null;

    private static SystemValidation RedirectUrisInvalid() =>
        new($"Between 1 and {MaxRedirectUris} redirect URIs are required; each must be an absolute https URI (http only for loopback) without user info or a fragment.");

    private static void WriteRedirectUris(Utf8JsonWriter writer, string[] redirectUris)
    {
        writer.WriteStartArray("redirect_uris");
        foreach (var uri in redirectUris)
        {
            writer.WriteStringValue(uri);
        }

        writer.WriteEndArray();
    }

    private static bool IsValidRedirectUri(string uri) =>
        uri.Length is > 0 and <= 2048
        && !char.IsWhiteSpace(uri[0])
        && !char.IsWhiteSpace(uri[^1])
        && !uri.Any(char.IsControl)
        && !HasAuthorityAtSign(uri)
        && Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Fragment.Length == 0
        && parsed.UserInfo.Length == 0
        && (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) && parsed.IsLoopback));

    private static bool HasAuthorityAtSign(string uri)
    {
        var schemeEnd = uri.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return true;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = uri.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = authorityEnd < 0 ? uri.AsSpan(authorityStart) : uri.AsSpan(authorityStart, authorityEnd - authorityStart);
        return authority.Contains('@');
    }

    private static OAuthClientInfo ToClientInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "client_id"),
            GetString(doc, "name"),
            GetStringArray(doc, "redirect_uris"),
            GetString(doc, "scopes"),
            GetBool(doc, "is_public"),
            doc.CreatedAt);
}
