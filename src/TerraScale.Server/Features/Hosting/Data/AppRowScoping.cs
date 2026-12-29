using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed record AppScopedFilter(FilterNode? Where, AppRowScope? RowScope);

public readonly union AppScopedFilterResult(AppScopedFilter, HostFailure);

public static class AppRowScoping
{
    private const string CursorPrefix = "ts1.";
    private const int CursorTagLength = 32;
    private const string UnsetProperty = "$unset";
    private const int MaxFilterWalkDepth = 64;

    public static AppScopedFilterResult ScopeWatchFilter(AppDataTarget target, FilterNode? where)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.RowScope is { } scope
            ? ScopeFilter(scope, where)
            : new AppScopedFilter(where, null);
    }

    public static bool MatchesTenantPayload(AppRowScope scope, ReadOnlyMemory<byte> serializedPayloadUtf8)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (serializedPayloadUtf8.IsEmpty)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(serializedPayloadUtf8);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (root.TryGetProperty("document", out var document) && document.ValueKind == JsonValueKind.Object)
            {
                if (document.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object)
                {
                    return MatchesTenantObject(scope, nested);
                }

                return MatchesTenantObject(scope, document);
            }

            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                return MatchesTenantObject(scope, data);
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsReservedTenantField(string name) =>
        name is "id" or "createdAt" or "updatedAt" or "_data" or "_extra";

    internal static HostFailure? ValidateCollectionSchema(CollectionDefinition schema, AppRowScope scope)
    {
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return HostFailure.Forbidden(
                $"Collection '{schema.Name}' cannot be accessed under tenant scope because it is schemaless and does not declare Text field '{scope.TenantField}'. " +
                $"Use Schema or Hybrid mode with Text field '{scope.TenantField}' and an index starting with '{scope.TenantField}' (for example, fields: [\"{scope.TenantField}\"] or [\"{scope.TenantField}\", ...]).");
        }

        FieldDefinition? tenantField = null;
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (string.Equals(schema.Fields[i].Name, scope.TenantField, StringComparison.Ordinal))
            {
                tenantField = schema.Fields[i];
                break;
            }
        }

        if (tenantField is null)
        {
            return HostFailure.Forbidden(
                $"Collection '{schema.Name}' cannot be accessed under tenant scope because it does not declare field '{scope.TenantField}'. " +
                $"Add a Text field '{scope.TenantField}' and an index starting with '{scope.TenantField}' (for example, fields: [\"{scope.TenantField}\"] or [\"{scope.TenantField}\", ...]).");
        }

        if (tenantField.Type != FieldType.Text)
        {
            return HostFailure.Forbidden(
                $"Collection '{schema.Name}' cannot be accessed under tenant scope because field '{scope.TenantField}' has type {tenantField.Type} instead of Text.");
        }

        if (!HasTenantLeadingIndex(schema, tenantField))
        {
            return HostFailure.Forbidden(
                $"Collection '{schema.Name}' cannot be accessed under tenant scope because it has no index leading with '{scope.TenantField}'. " +
                $"Create an index whose first field is '{scope.TenantField}' (for example, fields: [\"{scope.TenantField}\"] or [\"{scope.TenantField}\", ...]).");
        }

        return null;
    }

    internal static AppScopedFilterResult ScopeFilter(AppRowScope scope, FilterNode? where)
    {
        if (ValidateNoRelations(where, 0) is { } failure)
        {
            return failure;
        }

        var tenantPredicate = TenantEquals(scope);
        var combined = where is null
            ? tenantPredicate
            : new FilterNode(FilterOperator.And, Children: [tenantPredicate, where]);
        return new AppScopedFilter(combined, scope);
    }

    internal static FilterNode TenantEquals(AppRowScope scope) =>
        new(FilterOperator.Eq, scope.TenantField, JsonSerializer.SerializeToElement(scope.TenantId));

    internal static FilterNode TenantAndId(AppRowScope scope, string id) =>
        new(FilterOperator.And, Children:
        [
            TenantEquals(scope),
            new FilterNode(FilterOperator.Eq, "id", JsonSerializer.SerializeToElement(id)),
        ]);

    internal static FilterNode TenantAndIds(AppRowScope scope, IReadOnlyList<string> ids) =>
        new(FilterOperator.And, Children:
        [
            TenantEquals(scope),
            new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids)),
        ]);

    internal static HostFailure? ValidateNoRelations(FilterNode? node, int depth = 0)
    {
        if (node is null)
        {
            return null;
        }

        if (depth > MaxFilterWalkDepth)
        {
            return HostFailure.Invalid("Filter nesting depth exceeds the allowed limit.");
        }

        if (node.Op == FilterOperator.Relation || !string.IsNullOrEmpty(node.RelationName) || node.RelationFilter is not null)
        {
            return HostFailure.Forbidden("Relation filters are not allowed on tenant-scoped shared databases.");
        }

        if (node.Children is { } children)
        {
            for (var i = 0; i < children.Count; i++)
            {
                if (ValidateNoRelations(children[i], depth + 1) is { } childFailure)
                {
                    return childFailure;
                }
            }
        }

        if (node.Args is { } args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (ValidateNoRelations(args[i], depth + 1) is { } argFailure)
                {
                    return argFailure;
                }
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoRelations(ExprNode? expr, int depth = 0)
    {
        if (expr is null)
        {
            return null;
        }

        if (depth > MaxFilterWalkDepth)
        {
            return HostFailure.Invalid("Expression nesting depth exceeds the allowed limit.");
        }

        if (expr.Predicate is { } predicate && ValidateNoRelations(predicate, depth + 1) is { } predFailure)
        {
            return predFailure;
        }

        if (expr.Args is { } args)
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (ValidateNoRelations(args[i], depth + 1) is { } argFailure)
                {
                    return argFailure;
                }
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoRelations(IReadOnlyList<SortSpec>? sort)
    {
        if (sort is null)
        {
            return null;
        }

        for (var i = 0; i < sort.Count; i++)
        {
            if (sort[i]?.Expr is { } expr && ValidateNoRelations(expr) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoRelations(IReadOnlyList<string>? select)
    {
        if (select is not SelectEntries entries)
        {
            return null;
        }

        for (var i = 0; i < entries.Computed.Count; i++)
        {
            if (ValidateNoRelations(entries.Computed[i].Expr) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoRelationsInGroupBy(IReadOnlyList<string>? groupBy)
    {
        if (groupBy is not GroupByEntries entries)
        {
            return null;
        }

        for (var i = 0; i < entries.Expressions.Count; i++)
        {
            if (entries.Expressions[i] is { } expr && ValidateNoRelations(expr) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoRelations(IReadOnlyList<AggregateMetric>? metrics)
    {
        if (metrics is null)
        {
            return null;
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            if (metrics[i]?.Expr is { } expr && ValidateNoRelations(expr) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    internal static HostFailure? ValidateNoInclude(IReadOnlyList<IncludeSpec>? include) =>
        include is { Count: > 0 }
            ? HostFailure.Forbidden("include is not allowed on tenant-scoped shared databases.")
            : null;

    internal static HostFailure? ScopeWritePayload(
        AppRowScope scope,
        JsonElement data,
        out JsonElement scoped,
        out ReadOnlyMemory<byte> scopedUtf8)
    {
        scoped = default;
        scopedUtf8 = default;
        if (data.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("data must be a JSON object.");
        }

        var tenantCount = 0;
        var unsetCount = 0;
        foreach (var prop in data.EnumerateObject())
        {
            var name = prop.Name;
            if (string.Equals(name, scope.TenantField, StringComparison.Ordinal))
            {
                tenantCount++;
                if (tenantCount > 1)
                {
                    return HostFailure.Forbidden($"Field '{scope.TenantField}' cannot appear more than once.");
                }

                if (prop.Value.ValueKind != JsonValueKind.String
                    || !string.Equals(prop.Value.GetString(), scope.TenantId, StringComparison.Ordinal))
                {
                    return HostFailure.Forbidden($"Field '{scope.TenantField}' must match the active tenant.");
                }

                continue;
            }

            if (MatchesTenantFieldVariant(name, scope.TenantField))
            {
                return HostFailure.Forbidden($"Field '{name}' conflicts with tenant field '{scope.TenantField}'.");
            }

            if (string.Equals(name.Trim(), UnsetProperty, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(name, UnsetProperty, StringComparison.Ordinal))
                {
                    return HostFailure.Forbidden($"Field '{name}' is not allowed on a tenant-scoped write.");
                }

                unsetCount++;
                if (unsetCount > 1)
                {
                    return HostFailure.Invalid("'$unset' cannot appear more than once.");
                }

                if (ValidateUnset(prop.Value, scope.TenantField) is { } unsetFailure)
                {
                    return unsetFailure;
                }
            }
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in data.EnumerateObject())
            {
                if (string.Equals(prop.Name, scope.TenantField, StringComparison.Ordinal))
                {
                    continue;
                }

                prop.WriteTo(writer);
            }

            writer.WriteString(scope.TenantField, scope.TenantId);
            writer.WriteEndObject();
        }

        var bytes = buffer.WrittenSpan.ToArray();
        using var doc = JsonDocument.Parse(bytes);
        scoped = doc.RootElement.Clone();
        scopedUtf8 = bytes;
        return null;
    }

    internal static string SealCursor(
        byte[] key,
        AppKey appKey,
        string engineKey,
        string collection,
        string kind,
        AppRowScope scope,
        string rawCursor)
    {
        Span<byte> mac = stackalloc byte[CursorTagLength];
        ComputeCursorMac(key, appKey, engineKey, collection, kind, scope, rawCursor, mac);
        return string.Concat(CursorPrefix, Base64Url.EncodeToString(mac), ".", rawCursor);
    }

    internal static bool TryUnsealCursor(
        byte[] key,
        AppKey appKey,
        string engineKey,
        string collection,
        string kind,
        AppRowScope scope,
        string sealedCursor,
        out string rawCursor)
    {
        rawCursor = string.Empty;
        if (!sealedCursor.StartsWith(CursorPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = sealedCursor.AsSpan(CursorPrefix.Length);
        var dot = rest.IndexOf('.');
        if (dot <= 0 || dot + 1 >= rest.Length)
        {
            return false;
        }

        var tagChars = rest[..dot];
        var payloadSpan = rest[(dot + 1)..];
        Span<byte> provided = stackalloc byte[CursorTagLength];
        if (!Base64Url.TryDecodeFromChars(tagChars, provided, out var decodedLen) || decodedLen != CursorTagLength)
        {
            return false;
        }

        var candidate = payloadSpan.ToString();
        Span<byte> expected = stackalloc byte[CursorTagLength];
        ComputeCursorMac(key, appKey, engineKey, collection, kind, scope, candidate, expected);
        if (!CryptographicOperations.FixedTimeEquals(provided, expected))
        {
            return false;
        }

        rawCursor = candidate;
        return true;
    }

    internal static byte[] DeriveCursorKey(byte[] masterKey) =>
        masterKey is { Length: > 0 }
            ? HMACSHA256.HashData(masterKey, "terrascale:app-row-cursor:v1"u8)
            : RandomNumberGenerator.GetBytes(32);

    internal static HostFailure SanitizeScopedUnique(int? operationIndex = null) =>
        HostFailure.Conflict(Prefix(operationIndex, "The write conflicted with a collection constraint."));

    internal static HostFailure SanitizeScopedForeignKey(int? operationIndex = null) =>
        HostFailure.Conflict(Prefix(operationIndex, "The write violated a reference constraint."));

    private static string Prefix(int? operationIndex, string message) =>
        operationIndex is { } index ? $"Operation {index}: {message}" : message;

    private static bool MatchesTenantObject(AppRowScope scope, JsonElement obj)
    {
        var matched = false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, scope.TenantField, StringComparison.Ordinal))
            {
                if (prop.Value.ValueKind != JsonValueKind.String
                    || !string.Equals(prop.Value.GetString(), scope.TenantId, StringComparison.Ordinal))
                {
                    return false;
                }

                matched = true;
            }
        }

        return matched;
    }

    private static bool HasTenantLeadingIndex(CollectionDefinition schema, FieldDefinition tenantField)
    {
        if (tenantField.Unique)
        {
            return true;
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            if (schema.Indexes[i].Fields is [var first, ..]
                && string.Equals(first, tenantField.Name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesTenantFieldVariant(string name, string tenantField)
    {
        var trimmed = name.AsSpan().Trim();
        if (trimmed.Equals(tenantField.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.Length > tenantField.Length
            && trimmed[tenantField.Length] == '.'
            && trimmed[..tenantField.Length].Equals(tenantField.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static HostFailure? ValidateUnset(JsonElement unsetElement, string tenantField)
    {
        if (unsetElement.ValueKind != JsonValueKind.Array)
        {
            return HostFailure.Invalid("'$unset' must be an array of field names.");
        }

        foreach (var item in unsetElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } fieldName)
            {
                return HostFailure.Invalid("Every entry in '$unset' must be a non-empty field name.");
            }

            if (MatchesTenantFieldVariant(fieldName, tenantField))
            {
                return HostFailure.Forbidden($"Field '{tenantField}' cannot be unset.");
            }
        }

        return null;
    }

    private static void ComputeCursorMac(
        byte[] key,
        AppKey appKey,
        string engineKey,
        string collection,
        string kind,
        AppRowScope scope,
        string rawCursor,
        Span<byte> destination)
    {
        var payload = string.Concat(
            appKey.ProjectId, "\0",
            appKey.Name, "\0",
            engineKey, "\0",
            collection, "\0",
            kind, "\0",
            scope.TenantField, "\0",
            scope.TenantId, "\0",
            rawCursor);
        var byteCount = Encoding.UTF8.GetByteCount(payload);
        byte[]? rented = null;
        Span<byte> utf8 = byteCount <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            var written = Encoding.UTF8.GetBytes(payload, utf8);
            HMACSHA256.HashData(key, utf8[..written], destination);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
