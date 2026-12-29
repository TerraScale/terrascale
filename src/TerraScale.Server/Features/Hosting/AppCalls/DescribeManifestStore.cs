using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public sealed class DescribeManifestStore(DocumentEngine engine, HostingDatabase database)
{
    public const string Collection = "hosted_app_descriptions";
    private const int DeletePageSize = 200;

    public static CreateCollectionRequest Definitions(FieldDefinition project) =>
        new(
            Collection,
            CollectionMode.Schema,
            [
                project,
                new FieldDefinition("app_id", FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                new FieldDefinition("version", FieldType.Text, Required: true, MinLength: 64, MaxLength: 64),
                new FieldDefinition("sha256", FieldType.Text, Required: true, MinLength: 64, MaxLength: 64),
                new FieldDefinition("byte_length", FieldType.Whole, Required: true, Min: 0, Max: DescribeManifestLimits.MaxBytes),
                new FieldDefinition("described", FieldType.Json, Required: true),
            ],
            [
                new IndexDefinition("hosted_app_descriptions_app_version", ["app_id", "version"], Unique: true),
                new IndexDefinition("hosted_app_descriptions_project", ["project_id"]),
            ]);

    public static string DocumentId(string appId, string version) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{appId}:{version}")));

    public async ValueTask<StoredAppDescriptionResult> GetAsync(
        AppKey key,
        string version,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("Release version must be a lowercase SHA-256 digest.");
        }

        var id = DocumentId(key.Id, version);
        return await engine.GetDocumentAsync(database.DatabaseKey, Collection, id, cancellationToken: cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => Read(document, key, version),
            DocumentNotFound or CollectionNotFound => HostingError.Missing(),
            EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<StoredAppDescriptionResult> SaveAsync(
        AppKey key,
        string version,
        AppDescribedManifest described,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(described);
        if (!AppOrigins.IsValidVersion(version))
        {
            return HostingError.Invalid("Release version must be a lowercase SHA-256 digest.");
        }

        var (bytes, sha256) = DescribeManifestValidator.SerializeWithDigest(described);
        if (bytes.Length > DescribeManifestLimits.MaxBytes)
        {
            return HostingError.Invalid($"Normalized describe_manifest output exceeds the {DescribeManifestLimits.MaxBytes} byte limit.");
        }

        var id = DocumentId(key.Id, version);
        var describedElement = JsonSerializer.Deserialize<JsonElement>(bytes, HostingJson.Options);
        var payload = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["project_id"] = key.ProjectId,
                ["app_id"] = key.Id,
                ["version"] = version,
                ["sha256"] = sha256,
                ["byte_length"] = bytes.Length,
                ["described"] = describedElement,
            },
            HostingJson.Options);

        return await engine.InsertDocumentAsync(database.DatabaseKey, Collection, payload, id, cancellationToken).ConfigureAwait(false) switch
        {
            StoredDocument document => Read(document, key, version),
            UniqueConstraintFailure => await GetAsync(key, version, cancellationToken).ConfigureAwait(false),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var deleted = 0;
        var where = new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(key.Id, HostingJson.Options));

        while (!cancellationToken.IsCancellationRequested)
        {
            var pageOutcome = await engine.QueryAsync(
                database.DatabaseKey,
                Collection,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: DeletePageSize, IncludeTotal: false),
                cancellationToken).ConfigureAwait(false);
            if (pageOutcome is not QueryResponse page || page.Items.Count == 0)
            {
                break;
            }

            var removedAny = false;
            for (var i = 0; i < page.Items.Count; i++)
            {
                var docId = page.Items[i].Id;
                var delOutcome = await engine.DeleteDocumentAsync(database.DatabaseKey, Collection, docId, cancellationToken).ConfigureAwait(false);
                if (delOutcome is DocumentDeleted)
                {
                    deleted++;
                    removedAny = true;
                }
            }

            if (!removedAny)
            {
                break;
            }
        }

        return deleted;
    }

    private static StoredAppDescriptionResult Read(StoredDocument document, AppKey key, string version)
    {
        if (!document.Data.TryGetValue("project_id", out var projectEl)
            || projectEl.ValueKind != JsonValueKind.String
            || !projectEl.ValueEquals(key.ProjectId)
            || !document.Data.TryGetValue("app_id", out var appEl)
            || appEl.ValueKind != JsonValueKind.String
            || !appEl.ValueEquals(key.Id)
            || !document.Data.TryGetValue("version", out var versionEl)
            || versionEl.ValueKind != JsonValueKind.String
            || !versionEl.ValueEquals(version)
            || !document.Data.TryGetValue("sha256", out var shaEl)
            || shaEl.ValueKind != JsonValueKind.String
            || shaEl.GetString() is not { } sha256
            || !AppOrigins.IsValidVersion(sha256)
            || !document.Data.TryGetValue("byte_length", out var lenEl)
            || lenEl.ValueKind != JsonValueKind.Number
            || !lenEl.TryGetInt32(out var byteLength)
            || byteLength is < 0 or > DescribeManifestLimits.MaxBytes
            || !document.Data.TryGetValue("described", out var describedEl)
            || describedEl.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Storage();
        }

        try
        {
            var described = describedEl.Deserialize<AppDescribedManifest>(HostingJson.Options);
            if (described is null)
            {
                return HostingError.Storage();
            }

            return new StoredAppDescription(key, version, sha256, byteLength, described);
        }
        catch (JsonException)
        {
            return HostingError.Storage();
        }
    }
}
