using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed class AppStateStore(DocumentEngine engine, HostingDatabase database)
{
    internal static string StateId(AppKey key, string partition) => partition.Length == 0
        ? key.Id
        : key.Id + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(partition)));

    public ValueTask<SnapshotResult> ReadAsync(AppKey key, CancellationToken cancellationToken) =>
        ReadAsync(key, "", cancellationToken);

    internal async ValueTask<SnapshotResult> ReadAsync(AppKey key, string partition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        return await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.State, StateId(key, partition),
            cancellationToken: cancellationToken) switch
        {
            StoredDocument document => ReadSnapshot(document, key),
            DocumentNotFound => new AppSnapshot(new Dictionary<string, string>(StringComparer.Ordinal), null),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    internal async ValueTask<HostingResult> WriteAsync(
        AppKey key,
        string partition,
        IReadOnlyDictionary<string, string> state,
        DateTimeOffset? expectedUpdatedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (state is null || state.Any(static pair => !IsValidString(pair.Key) || !IsValidString(pair.Value)))
        {
            return HostingError.Invalid("Application state must contain valid string keys and values.");
        }

        var payload = JsonSerializer.SerializeToElement(new { project_id = key.ProjectId, app_id = key.Id, state }, HostingJson.Options);
        if (JsonMarshal.GetRawUtf8Value(payload.GetProperty("state")).Length > HostingLimits.MaxStateBytes)
        {
            return HostingError.Invalid($"Application state exceeds {HostingLimits.MaxStateBytes} bytes.");
        }

        if (expectedUpdatedAt is null)
        {
            return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.State, payload,
                StateId(key, partition), cancellationToken) switch
            {
                StoredDocument => new HostingSuccess(),
                UniqueConstraintFailure => HostingError.DataConflict(),
                ForeignKeyFailure => HostingError.Missing(),
                CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
            };
        }

        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.State,
            StateId(key, partition),
            payload,
            partial: false,
            expectedUpdatedAt.Value.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken) switch
        {
            StoredDocument => new HostingSuccess(),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => HostingError.DataConflict(),
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private static SnapshotResult ReadSnapshot(StoredDocument document, AppKey key)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(key.ProjectId)
            || !document.Data.TryGetValue("app_id", out var app) || app.ValueKind != JsonValueKind.String
            || !app.ValueEquals(key.Id)
            || !document.Data.TryGetValue("state", out var json) || json.ValueKind != JsonValueKind.Object
            || JsonMarshal.GetRawUtf8Value(json).Length > HostingLimits.MaxStateBytes)
        {
            return HostingError.Storage();
        }

        var state = new Dictionary<string, string>(json.GetPropertyCount(), StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || !state.TryAdd(property.Name, property.Value.GetString()!))
            {
                return HostingError.Storage();
            }
        }

        return new AppSnapshot(state, document.UpdatedAt);
    }

    private static bool IsValidString(string? value)
    {
        if (value is null)
        {
            return false;
        }

        for (var index = 0; index < value.Length;)
        {
            if (!Rune.TryGetRuneAt(value, index, out var rune))
            {
                return false;
            }

            index += rune.Utf16SequenceLength;
        }

        return true;
    }
}
