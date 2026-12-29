using System.Security.Cryptography;
using System.Text.Json;

namespace TerraScale.Server.Infrastructure;

internal static class TenantIdentity
{
    internal const string DatabasePrefix = "tsdb_";

    internal static string TenantId(string projectId, string type, string externalId) =>
        Digest("tenant", projectId, type, externalId);

    internal static string LaterTenantId() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    internal static string DatabaseId(string projectId, string tenantId, TenantDatabaseSpec spec) =>
        Digest("database", projectId, tenantId, spec.Environment, spec.Service, spec.Name);

    internal static string DatabaseName(string databaseId) => DatabasePrefix + databaseId;

    internal static string PersonalExternalId(string appId, string userId) =>
        Digest("personal", appId, userId);

    private static string Digest(params string[] fields)
    {
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields, ServerJson.Options));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}
