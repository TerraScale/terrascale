using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class DbWrites
{
    internal static HostFailure? CheckPayloadSize(HostRequest request, long maxBytes, out long bytesIn)
    {
        bytesIn = AppDataAccess.EstimateInputBytes(request);
        return bytesIn > maxBytes
            ? HostFailure.Limit($"Request payload exceeds the maximum size of {maxBytes} bytes.")
            : null;
    }

    internal static HostFailure SingleQuotaFailure(AppDataBatchReservation batch)
    {
        var failure = batch.ExceededFailure();
        return string.Equals(failure.Code, "quota_exceeded", StringComparison.Ordinal)
            ? HostFailure.Quota("Monthly database operation allowance has been reached.")
            : failure;
    }

    internal static HostFailure MapLargeWriteBusy(LargeWriteBusy busy, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
            ? HostFailure.Timeout()
            : HostFailure.Unavailable($"{busy.Reason} Nothing was written; retry shortly.");

    internal static HostFailure MapDocumentNotFound(DocumentNotFound missing, int? operationIndex = null) =>
        HostFailure.Missing(Prefix(operationIndex, $"Document '{missing.Id}' was not found in '{missing.Collection}'."));

    internal static HostFailure MapPrecondition(PreconditionFailed failed, int? operationIndex = null) =>
        HostFailure.Precondition(Prefix(operationIndex, $"Document '{failed.Id}' in '{failed.Collection}' was modified; current updatedAt is {failed.CurrentUpdatedAt:O}."));

    internal static HostFailure MapValidation(EngineValidationFailure failure, int? operationIndex = null) => failure.Kind switch
    {
        ResponseBudgetExceeded => HostFailure.Limit(Prefix(operationIndex, SanitizeMessage(failure.Message))),
        ExpressionOverflow => HostFailure.Invalid(Prefix(operationIndex, SanitizeMessage(failure.Message))),
        InvalidRequest when IsLimitValidation(failure.Message) => HostFailure.Limit(Prefix(operationIndex, SanitizeMessage(failure.Message))),
        InvalidRequest => HostFailure.Invalid(Prefix(operationIndex, SanitizeMessage(failure.Message))),
    };

    internal static HostFailure MapUnique(UniqueConstraintFailure failure, int? operationIndex = null)
    {
        var fields = ExtractUniqueFields(failure.Detail);
        var message = fields.Count switch
        {
            1 when string.Equals(fields[0], "id", StringComparison.Ordinal) =>
                "Unique constraint failed on field 'id': a document with this id already exists.",
            1 => $"Unique constraint failed on field '{fields[0]}': a document with this value already exists.",
            > 1 => $"Unique constraint failed on fields {FormatFieldList(fields)}: a document with these values already exists.",
            _ => "Unique constraint failed: a document with this unique value already exists.",
        };
        return HostFailure.Conflict(Prefix(operationIndex, message));
    }

    internal static HostFailure MapStorage(StorageFailure failure, int? operationIndex = null)
    {
        if (DocumentEngine.AsExpressionOverflow(failure) is { } overflow)
        {
            return MapValidation(overflow, operationIndex);
        }

        return failure.Kind switch
        {
            StorageTimedOut => HostFailure.Timeout(),
            StorageWriteTimedOut => HostFailure.Timeout(),
            StorageTransactionTimedOut or StorageStrongUndecided => HostFailure.Timeout(),
            StorageStrongUnavailable => HostFailure.Unavailable(Prefix(operationIndex, "The server that owns this database is not reachable; nothing was written. Retry shortly.")),
            StorageContended => HostFailure.Unavailable(Prefix(operationIndex, "The database is busy with other writes; nothing was written. Retry shortly.")),
            StorageNodeRetiring => HostFailure.Unavailable(Prefix(operationIndex, "This server is draining writes; nothing was written. Retry shortly.")),
            StorageFault => HostFailure.Internal(),
        };
    }

    internal static async ValueTask<HostFailure> MapForeignKeyAsync(
        DocumentEngine engine,
        string engineKey,
        string? collection,
        string? documentId,
        JsonElement? payload,
        bool isDelete,
        ForeignKeyFailure failure,
        int? operationIndex,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(failure.Detail)
            && !failure.Detail.Contains("constraint failed", StringComparison.OrdinalIgnoreCase)
            && !ContainsInternalNames(failure.Detail))
        {
            return HostFailure.Conflict(Prefix(operationIndex, failure.Detail));
        }

        if (isDelete)
        {
            var deleteMessage = await DescribeDeleteForeignKeyAsync(engine, engineKey, collection, documentId, cancellationToken).ConfigureAwait(false);
            return HostFailure.Conflict(Prefix(operationIndex, deleteMessage));
        }

        var writeMessage = await DescribeWriteForeignKeyAsync(engine, engineKey, collection, payload, cancellationToken).ConfigureAwait(false);
        return HostFailure.Conflict(Prefix(operationIndex, writeMessage));
    }

    internal static async ValueTask<AppDataWriteResult> MapForeignKeyFailedAsync(
        DocumentEngine engine,
        string engineKey,
        string? collection,
        string? documentId,
        JsonElement? payload,
        bool isDelete,
        ForeignKeyFailure failure,
        int? operationIndex,
        CancellationToken cancellationToken) =>
        AppDataWriteResult.Failed(await MapForeignKeyAsync(
            engine,
            engineKey,
            collection,
            documentId,
            payload,
            isDelete,
            failure,
            operationIndex,
            cancellationToken).ConfigureAwait(false));

    internal static void EnqueuePurgesDirect(CloudflarePurgeQueue queue, AppDataTarget target, IReadOnlyList<AppDataPurgeTarget> purges)
    {
        var projectId = target.Database.ProjectId;
        var databaseName = target.Database.Name;
        for (var i = 0; i < purges.Count; i++)
        {
            var item = purges[i];
            if (string.IsNullOrEmpty(item.Collection))
            {
                continue;
            }

            if (item.AllDocuments)
            {
                queue.EnqueueCollection(projectId, databaseName, item.Collection);
            }
            else if (item.CreatedOnly)
            {
                queue.EnqueueCreatedDocument(projectId, databaseName, item.Collection);
            }
            else
            {
                queue.EnqueueDocument(projectId, databaseName, item.Collection, item.DocumentId);
            }
        }
    }

    internal static bool TryReadObjectProperty(JsonElement meta, string name, out JsonElement value, out HostFailure? error)
    {
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty(name, out value)
            || value.ValueKind != JsonValueKind.Object)
        {
            value = default;
            error = HostFailure.Invalid($"{name} must be a JSON object.");
            return false;
        }

        error = null;
        return true;
    }

    internal static bool TryReadOptionalDocumentId(JsonElement meta, string name, out string? id, out HostFailure? error)
    {
        if (!meta.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            id = null;
            error = null;
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String
            || prop.GetString() is not { Length: > 0 } value
            || !Identifiers.IsValidDocumentId(value))
        {
            id = null;
            error = HostFailure.Invalid($"{name} must be a valid document id.");
            return false;
        }

        id = value;
        error = null;
        return true;
    }

    internal static bool TryReadOptionalBool(JsonElement meta, string name, bool defaultValue, out bool value, out HostFailure? error)
    {
        if (!meta.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            value = defaultValue;
            error = null;
            return true;
        }

        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            error = null;
            return true;
        }

        value = defaultValue;
        error = HostFailure.Invalid($"{name} must be a boolean.");
        return false;
    }

    internal static bool TryReadExpectedUpdatedAt(JsonElement meta, out string? expectedUpdatedAt, out HostFailure? error)
    {
        if (!meta.TryGetProperty("expectedUpdatedAt", out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            expectedUpdatedAt = null;
            error = null;
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String || prop.GetString() is not { Length: > 0 } value || string.IsNullOrWhiteSpace(value))
        {
            expectedUpdatedAt = null;
            error = HostFailure.Invalid("expectedUpdatedAt must be a non-empty ISO-8601 timestamp string.");
            return false;
        }

        expectedUpdatedAt = value;
        error = null;
        return true;
    }

    internal static bool TryReadRequiredFilter(JsonElement meta, out FilterNode? where, out HostFailure? error)
    {
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("where", out var prop)
            || prop.ValueKind != JsonValueKind.Object)
        {
            where = null;
            error = HostFailure.Invalid("where must be a filter object.");
            return false;
        }

        try
        {
            var parsed = prop.Deserialize<FilterNode>(ServerJson.Options);
            if (parsed is null)
            {
                where = null;
                error = HostFailure.Invalid("where must be a filter object.");
                return false;
            }

            where = parsed;
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
        {
            where = null;
            error = HostFailure.Invalid(ex is RequestShapeException shape
                ? SanitizeMessage(shape.Message)
                : "where is not a valid filter.");
            return false;
        }
    }

    private static async ValueTask<string> DescribeWriteForeignKeyAsync(
        DocumentEngine engine,
        string engineKey,
        string? collection,
        JsonElement? payload,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(collection) || cancellationToken.IsCancellationRequested)
        {
            return "Foreign key constraint failed: a referenced document does not exist.";
        }

        GetCollectionOutcome outcome;
        try
        {
            outcome = await engine.GetCollectionAsync(engineKey, collection, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return "Foreign key constraint failed: a referenced document does not exist.";
        }

        return outcome switch
        {
            CollectionDefinition def => FormatWriteForeignKey(def, payload),
            CollectionNotFound => "Foreign key constraint failed: a referenced document does not exist.",
            StorageFailure => "Foreign key constraint failed: a referenced document does not exist.",
        };
    }

    private static string FormatWriteForeignKey(CollectionDefinition definition, JsonElement? payload)
    {
        var allRefs = new List<FieldDefinition>();
        var matchingRefs = new List<FieldDefinition>();
        for (var i = 0; i < definition.Fields.Count; i++)
        {
            var field = definition.Fields[i];
            if (field.Type != FieldType.Ref || string.IsNullOrEmpty(field.RefCollection))
            {
                continue;
            }

            allRefs.Add(field);
            if (payload is { ValueKind: JsonValueKind.Object } obj
                && obj.TryGetProperty(field.Name, out var prop)
                && prop.ValueKind != JsonValueKind.Null)
            {
                matchingRefs.Add(field);
            }
        }

        var chosen = matchingRefs.Count > 0 ? matchingRefs : allRefs;
        if (chosen.Count == 1)
        {
            var single = chosen[0];
            return $"Foreign key constraint failed on field '{single.Name}' referencing '{single.RefCollection}': the referenced document does not exist.";
        }

        if (chosen.Count > 1)
        {
            var parts = new string[chosen.Count];
            for (var i = 0; i < chosen.Count; i++)
            {
                parts[i] = $"'{chosen[i].Name}' (-> '{chosen[i].RefCollection}')";
            }

            return $"Foreign key constraint failed on reference fields {string.Join(", ", parts)}: a referenced document does not exist.";
        }

        return "Foreign key constraint failed: a referenced document does not exist.";
    }

    private static async ValueTask<string> DescribeDeleteForeignKeyAsync(
        DocumentEngine engine,
        string engineKey,
        string? collection,
        string? documentId,
        CancellationToken cancellationToken)
    {
        var subject = documentId is { Length: > 0 } && collection is { Length: > 0 }
            ? $"document '{documentId}' in '{collection}'"
            : collection is { Length: > 0 }
                ? $"one or more documents in '{collection}'"
                : "a document";

        if (string.IsNullOrEmpty(collection) || cancellationToken.IsCancellationRequested)
        {
            return $"Foreign key constraint failed: {subject} is still referenced by another document.";
        }

        ListCollectionsOutcome outcome;
        try
        {
            outcome = await engine.ListCollectionsAsync(engineKey, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return $"Foreign key constraint failed: {subject} is still referenced by another document.";
        }

        return outcome switch
        {
            IReadOnlyList<CollectionDefinition> collections => FormatDeleteForeignKey(subject, collection, collections),
            StorageFailure => $"Foreign key constraint failed: {subject} is still referenced by another document.",
        };
    }

    private static string FormatDeleteForeignKey(string subject, string targetCollection, IReadOnlyList<CollectionDefinition> collections)
    {
        var restrictors = new List<string>();
        for (var i = 0; i < collections.Count; i++)
        {
            var col = collections[i];
            for (var j = 0; j < col.Fields.Count; j++)
            {
                var field = col.Fields[j];
                if (field.Type == FieldType.Ref
                    && field.OnDelete == OnDeleteAction.Restrict
                    && string.Equals(field.RefCollection, targetCollection, StringComparison.Ordinal))
                {
                    restrictors.Add($"'{col.Name}.{field.Name}'");
                }
            }
        }

        return restrictors.Count > 0
            ? $"Foreign key constraint failed: {subject} is still referenced by {string.Join(", ", restrictors)}."
            : $"Foreign key constraint failed: {subject} is still referenced by another document.";
    }

    private static List<string> ExtractUniqueFields(string? detail)
    {
        var fields = new List<string>();
        if (string.IsNullOrWhiteSpace(detail))
        {
            return fields;
        }

        var colon = detail.IndexOf(':');
        if (colon < 0 || colon + 1 >= detail.Length)
        {
            return fields;
        }

        var remainder = detail.AsSpan(colon + 1);
        while (!remainder.IsEmpty)
        {
            var comma = remainder.IndexOf(',');
            var segment = (comma >= 0 ? remainder[..comma] : remainder).Trim();
            remainder = comma >= 0 ? remainder[(comma + 1)..] : default;

            var dot = segment.LastIndexOf('.');
            if (dot < 0 || dot + 1 >= segment.Length)
            {
                continue;
            }

            var column = segment[(dot + 1)..].Trim();
            ReadOnlySpan<char> name;
            if (column.StartsWith("f_", StringComparison.Ordinal) && column.Length > 2)
            {
                name = column[2..];
            }
            else if (column.SequenceEqual("id"))
            {
                name = column;
            }
            else
            {
                continue;
            }

            var end = 0;
            while (end < name.Length && (char.IsAsciiLetterOrDigit(name[end]) || name[end] == '_'))
            {
                end++;
            }

            if (end > 0)
            {
                var text = name[..end].ToString();
                if (!fields.Contains(text, StringComparer.Ordinal))
                {
                    fields.Add(text);
                }
            }
        }

        return fields;
    }

    private static string FormatFieldList(List<string> fields)
    {
        var quoted = new string[fields.Count];
        for (var i = 0; i < fields.Count; i++)
        {
            quoted[i] = $"'{fields[i]}'";
        }

        return string.Join(", ", quoted);
    }

    private static string SanitizeMessage(string? message)
    {
        var sanitized = RequestAuth.SanitizeValidationMessage(message);
        return ContainsInternalNames(sanitized)
            ? "The request violated a schema or data constraint."
            : sanitized;
    }

    private static bool ContainsInternalNames(string message) =>
        message.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ts_c_", StringComparison.OrdinalIgnoreCase)
        || message.Contains("_ts_", StringComparison.OrdinalIgnoreCase)
        || message.Contains(".f_", StringComparison.Ordinal);

    private static bool IsLimitValidation(string? message) =>
        !string.IsNullOrEmpty(message)
        && ((message.Contains("the maximum is ", StringComparison.OrdinalIgnoreCase) && message.Contains(" bytes", StringComparison.OrdinalIgnoreCase))
            || (message.Contains("matches more than ", StringComparison.OrdinalIgnoreCase) && message.Contains(" documents", StringComparison.OrdinalIgnoreCase))
            || message.Contains("cannot contain more than ", StringComparison.OrdinalIgnoreCase));

    private static string Prefix(int? operationIndex, string message) =>
        operationIndex is { } index
            ? $"Operation {index}: {message}"
            : message;
}
