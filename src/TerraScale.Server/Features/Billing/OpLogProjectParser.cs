using System.Text.Json;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Billing;

internal enum TenantIdKind
{
    Absent = 0,
    Present = 1,
    Invalid = 2,
}

internal readonly record struct DatabaseInsertInfo(string ProjectId, TenantIdKind TenantKind, string? TenantId);

internal readonly record struct TenantInsertInfo(string ProjectId, string Type);

internal static class OpLogProjectParser
{
    public static bool IsBenignDdl(string kind) =>
        kind is OpLogKinds.CollectionCreate
            or OpLogKinds.CollectionAddField
            or OpLogKinds.CollectionDescriptionSet
            or OpLogKinds.CollectionAddRelation
            or OpLogKinds.IndexCreate
            or OpLogKinds.IndexDrop;

    public static bool TryReadDatabaseInsert(string payload, out DatabaseInsertInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (!TryGetObjectProperty(document.RootElement, "data", out var data)
                || !TryReadNonEmptyString(data, "project_id", out var projectId))
            {
                return false;
            }

            if (!data.TryGetProperty("tenant_id", out var tenantElement) || tenantElement.ValueKind == JsonValueKind.Null)
            {
                info = new DatabaseInsertInfo(projectId, TenantIdKind.Absent, null);
                return true;
            }

            if (tenantElement.ValueKind == JsonValueKind.String && tenantElement.GetString() is { Length: > 0 } tenantId)
            {
                info = new DatabaseInsertInfo(projectId, TenantIdKind.Present, tenantId);
                return true;
            }

            info = new DatabaseInsertInfo(projectId, TenantIdKind.Invalid, null);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryReadTenantInsert(string payload, out TenantInsertInfo info)
    {
        info = default;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (!TryGetObjectProperty(document.RootElement, "data", out var data)
                || !TryReadNonEmptyString(data, "project_id", out var projectId)
                || !TryReadNonEmptyString(data, "type", out var type))
            {
                return false;
            }

            info = new TenantInsertInfo(projectId, type);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryReadDataString(string payload, string field, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return TryGetObjectProperty(document.RootElement, "data", out var data)
                && TryReadNonEmptyString(data, field, out value);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryReadDeleteRef(string payload, string field, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return TryGetObjectProperty(document.RootElement, "refs", out var refs)
                && TryReadNonEmptyString(refs, field, out value);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static bool TryReadEntryProjectId(OpLogEntry entry, string projectsCollection, out string projectId)
    {
        if (string.Equals(entry.Collection, projectsCollection, StringComparison.Ordinal))
        {
            if (entry.Kind is OpLogKinds.DocumentInsert
                    or OpLogKinds.DocumentUpdate
                    or OpLogKinds.DocumentUpsert
                    or OpLogKinds.DocumentDelete
                && entry.DocId is { Length: > 0 } id)
            {
                projectId = id;
                return true;
            }

            projectId = string.Empty;
            return false;
        }

        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            return TryReadDataString(entry.Payload, "project_id", out projectId);
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            return TryReadDeleteRef(entry.Payload, "project_id", out projectId);
        }

        projectId = string.Empty;
        return false;
    }

    private static bool TryGetObjectProperty(JsonElement root, string name, out JsonElement value)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryReadNonEmptyString(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text)
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
