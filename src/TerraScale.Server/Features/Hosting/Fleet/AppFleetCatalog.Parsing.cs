using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed partial class AppFleetCatalog
{
    private static RawAppEntry? TryParseStoredApp(StoredDocument doc)
    {
        if (!doc.Data.TryGetValue("project_id", out var projectEl)
            || !doc.Data.TryGetValue("name", out var nameEl)
            || !doc.Data.TryGetValue("releases", out var releasesEl))
        {
            return null;
        }

        doc.Data.TryGetValue(AppRolloutStore.RolloutField, out var rolloutEl);
        doc.Data.TryGetValue(AppRolloutStore.PreviewsField, out var previewsEl);
        doc.Data.TryGetValue(AppRolloutStore.TenantPinsField, out var pinsEl);
        return ParseAppFields(doc.Id, doc.CreatedAt, projectEl, nameEl, releasesEl, rolloutEl, previewsEl, pinsEl);
    }

    private static RawAppEntry? TryParseCommitApp(string docId, string payload, string entryCreatedAt)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            DateTimeOffset docCreatedAt = default;
            if (root.TryGetProperty("createdAt", out var createdEl) && TryReadTimestamp(createdEl, out var parsedCreated))
            {
                docCreatedAt = parsedCreated;
            }
            else if (DateTimeOffset.TryParse(entryCreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fallbackCreated))
            {
                docCreatedAt = fallbackCreated;
            }

            var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            if (!data.TryGetProperty("project_id", out var projectEl)
                || !data.TryGetProperty("name", out var nameEl)
                || !data.TryGetProperty("releases", out var releasesEl))
            {
                return null;
            }

            data.TryGetProperty(AppRolloutStore.RolloutField, out var rolloutEl);
            data.TryGetProperty(AppRolloutStore.PreviewsField, out var previewsEl);
            data.TryGetProperty(AppRolloutStore.TenantPinsField, out var pinsEl);
            return ParseAppFields(docId, docCreatedAt, projectEl, nameEl, releasesEl, rolloutEl, previewsEl, pinsEl);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RawAppEntry? ParseAppFields(
        string docId,
        DateTimeOffset docCreatedAt,
        JsonElement projectEl,
        JsonElement nameEl,
        JsonElement releasesEl,
        JsonElement rolloutEl,
        JsonElement previewsEl,
        JsonElement pinsEl)
    {
        if (projectEl.ValueKind != JsonValueKind.String
            || projectEl.GetString() is not { } projectId
            || !Identifiers.IsValidDocumentId(projectId)
            || nameEl.ValueKind != JsonValueKind.String
            || nameEl.GetString() is not { } appName
            || !AppOrigins.IsValidName(appName)
            || releasesEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var releaseCount = releasesEl.GetArrayLength();
        if (releaseCount < 1)
        {
            return null;
        }

        var key = new AppKey(projectId, appName);
        if (!string.Equals(docId, key.Id, StringComparison.Ordinal))
        {
            return null;
        }

        var first = releasesEl[0];
        if (first.ValueKind != JsonValueKind.Object
            || !first.TryGetProperty("version", out var versionEl)
            || versionEl.ValueKind != JsonValueKind.String
            || versionEl.GetString() is not { } version
            || !AppOrigins.IsValidVersion(version)
            || !first.TryGetProperty("createdAt", out var deployedEl)
            || !TryReadTimestamp(deployedEl, out var deployedAt))
        {
            return null;
        }

        var createdAt = docCreatedAt;
        if (createdAt == default)
        {
            var oldest = releasesEl[releaseCount - 1];
            createdAt = oldest.ValueKind == JsonValueKind.Object
                && oldest.TryGetProperty("createdAt", out var oldestEl)
                && TryReadTimestamp(oldestEl, out var oldestCreated)
                    ? oldestCreated
                    : deployedAt;
        }

        var hasModule = first.TryGetProperty("moduleSha256", out var moduleShaEl) && moduleShaEl.ValueKind == JsonValueKind.String;
        var hasManifest = first.TryGetProperty("manifest", out var manifestEl) && manifestEl.ValueKind == JsonValueKind.Object;
        var needsRedeploy = !hasModule || !hasManifest
            || (first.TryGetProperty("needsRedeploy", out var nrEl) && nrEl.ValueKind == JsonValueKind.True);

        long moduleBytes = 0;
        if (first.TryGetProperty("moduleBytes", out var modBytesEl) && modBytesEl.ValueKind == JsonValueKind.Number)
        {
            modBytesEl.TryGetInt64(out moduleBytes);
        }
        else if (first.TryGetProperty("bytes", out var legacyBytesEl) && legacyBytesEl.ValueKind == JsonValueKind.Number)
        {
            legacyBytesEl.TryGetInt64(out moduleBytes);
        }

        long assetBytes = 0;
        if (first.TryGetProperty("assetBytes", out var assetBytesEl) && assetBytesEl.ValueKind == JsonValueKind.Number)
        {
            assetBytesEl.TryGetInt64(out assetBytes);
        }

        var instances = "fresh";
        string[] manifestHosts = [];
        string[] manifestRouteKeys = [];
        var tenancy = false;
        var crons = 0;
        var queues = 0;

        if (hasManifest)
        {
            ReadManifestSummary(
                manifestEl,
                out instances,
                out manifestHosts,
                out manifestRouteKeys,
                out tenancy,
                out crons,
                out queues);
        }

        int? rolloutPercent = null;
        if (rolloutEl.ValueKind == JsonValueKind.Object
            && rolloutEl.TryGetProperty("percentage", out var pctEl)
            && pctEl.ValueKind == JsonValueKind.Number
            && pctEl.TryGetInt32(out var pct)
            && pct is >= 0 and <= 100)
        {
            rolloutPercent = pct;
        }

        var previewExpiries = ReadPreviewExpiries(previewsEl);
        var pins = ReadPinCount(pinsEl);

        return new RawAppEntry(
            key.Id,
            projectId,
            appName,
            version,
            deployedAt,
            createdAt,
            releaseCount,
            needsRedeploy,
            instances,
            Math.Max(0, moduleBytes),
            Math.Max(0, assetBytes),
            manifestHosts,
            manifestRouteKeys,
            tenancy,
            crons,
            queues,
            rolloutPercent,
            previewExpiries,
            pins);
    }

    private static void ReadManifestSummary(
        JsonElement manifest,
        out string instances,
        out string[] hosts,
        out string[] routeKeys,
        out bool tenancy,
        out int crons,
        out int queues)
    {
        instances = manifest.TryGetProperty("instances", out var instEl)
            && ((instEl.ValueKind == JsonValueKind.String && instEl.ValueEquals("long-lived"u8))
                || (instEl.ValueKind == JsonValueKind.Object && instEl.TryGetProperty("mode", out var mode)
                    && mode.ValueKind == JsonValueKind.String && mode.ValueEquals("long-lived"u8)))
                ? "long-lived"
                : "fresh";

        tenancy = false;
        if (manifest.TryGetProperty("tenancy", out var tenancyEl) && tenancyEl.ValueKind == JsonValueKind.Object)
        {
            tenancy = !tenancyEl.TryGetProperty("required", out var reqEl)
                || reqEl.ValueKind != JsonValueKind.False;
        }

        if (!tenancy && manifest.TryGetProperty("databases", out var dbsEl) && dbsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var db in dbsEl.EnumerateObject())
            {
                if (db.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if ((db.Value.TryGetProperty("tenant", out var tEl) && tEl.ValueKind == JsonValueKind.True)
                    || (db.Value.TryGetProperty("scope", out var sEl)
                        && sEl.ValueKind == JsonValueKind.String
                        && string.Equals(sEl.GetString(), "tenant", StringComparison.OrdinalIgnoreCase)))
                {
                    tenancy = true;
                    break;
                }
            }
        }

        var hostSet = new HashSet<string>(StringComparer.Ordinal);
        var routeSet = new HashSet<string>(StringComparer.Ordinal);
        if (manifest.TryGetProperty("routes", out var routesEl) && routesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var route in routesEl.EnumerateArray())
            {
                if (route.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (route.TryGetProperty("host", out var hostEl)
                    && hostEl.ValueKind == JsonValueKind.String
                    && hostEl.GetString() is { Length: > 0 } rawHost)
                {
                    var normalizedHost = rawHost.Trim().TrimEnd('.').ToLowerInvariant();
                    if (normalizedHost.Length > 0)
                    {
                        var path = route.TryGetProperty("path", out var pathEl)
                            && pathEl.ValueKind == JsonValueKind.String
                            && pathEl.GetString() is { Length: > 0 } rawPath
                                ? rawPath
                                : "/";
                        hostSet.Add(normalizedHost);
                        routeSet.Add(normalizedHost + "\n" + path);
                    }
                }
            }
        }

        hosts = hostSet.Count == 0 ? [] : [.. hostSet];
        routeKeys = routeSet.Count == 0 ? [] : [.. routeSet];
        crons = manifest.TryGetProperty("crons", out var cronsEl) && cronsEl.ValueKind == JsonValueKind.Array
            ? cronsEl.GetArrayLength()
            : 0;
        queues = manifest.TryGetProperty("queues", out var queuesEl) && queuesEl.ValueKind == JsonValueKind.Array
            ? queuesEl.GetArrayLength()
            : 0;
    }

    private static DateTimeOffset[] ReadPreviewExpiries(JsonElement previewsEl)
    {
        if (previewsEl.ValueKind != JsonValueKind.Array || previewsEl.GetArrayLength() == 0)
        {
            return [];
        }

        var list = new List<DateTimeOffset>(previewsEl.GetArrayLength());
        foreach (var item in previewsEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("expiresAt", out var expiresEl)
                && TryReadTimestamp(expiresEl, out var expiresAt))
            {
                list.Add(expiresAt);
            }
        }

        return list.Count == 0 ? [] : [.. list];
    }

    private static int ReadPinCount(JsonElement pinsEl)
    {
        if (pinsEl.ValueKind != JsonValueKind.Object
            || !pinsEl.TryGetProperty("pins", out var mapEl)
            || mapEl.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        var count = 0;
        foreach (var _ in mapEl.EnumerateObject())
        {
            count++;
        }

        return count;
    }

    private static bool TryParseCommitProjectName(string payload, out string name)
    {
        name = string.Empty;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            if (data.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
            {
                name = nameEl.GetString() ?? string.Empty;
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DomainClaimEntry? TryParseStoredDomainClaim(StoredDocument doc)
    {
        var projectId = ReadStringField(doc, "project_id");
        var host = ReadStringField(doc, "host");
        return !string.IsNullOrEmpty(projectId) && !string.IsNullOrEmpty(host)
            ? new DomainClaimEntry(host.Trim().TrimEnd('.').ToLowerInvariant(), projectId)
            : null;
    }

    private static DomainClaimEntry? TryParseCommitDomainClaim(string payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            if (data.TryGetProperty("project_id", out var projectEl) && projectEl.ValueKind == JsonValueKind.String
                && data.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                && projectEl.GetString() is { Length: > 0 } projectId
                && hostEl.GetString() is { Length: > 0 } host)
            {
                return new DomainClaimEntry(host.Trim().TrimEnd('.').ToLowerInvariant(), projectId);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DomainRouteEntry? TryParseStoredDomainRoute(StoredDocument doc)
    {
        var projectId = ReadStringField(doc, "project_id");
        var app = ReadStringField(doc, "app");
        var host = ReadStringField(doc, "host");
        var path = ReadStringField(doc, "path");
        return !string.IsNullOrEmpty(projectId) && !string.IsNullOrEmpty(app)
            && !string.IsNullOrEmpty(host) && !string.IsNullOrEmpty(path)
                ? new DomainRouteEntry(projectId, app, host.Trim().TrimEnd('.').ToLowerInvariant(), path)
                : null;
    }

    private static DomainRouteEntry? TryParseCommitDomainRoute(string payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var data = root.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            if (data.TryGetProperty("project_id", out var projectEl) && projectEl.ValueKind == JsonValueKind.String
                && data.TryGetProperty("app", out var appEl) && appEl.ValueKind == JsonValueKind.String
                && data.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                && data.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String
                && projectEl.GetString() is { Length: > 0 } projectId
                && appEl.GetString() is { Length: > 0 } app
                && hostEl.GetString() is { Length: > 0 } host
                && pathEl.GetString() is { Length: > 0 } path)
            {
                return new DomainRouteEntry(projectId, app, host.Trim().TrimEnd('.').ToLowerInvariant(), path);
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadStringField(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryReadTimestamp(JsonElement el, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return el.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
            && timestamp != default;
    }
}
