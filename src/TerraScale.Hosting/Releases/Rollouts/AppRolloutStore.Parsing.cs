using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutStore
{
    private static AppRolloutRecordsResult ReadPage(QueryResponse page, string projectId)
    {
        var records = new List<AppRolloutRecord>(page.Items.Count);
        for (var i = 0; i < page.Items.Count; i++)
        {
            if (Read(page.Items[i], projectId) is not { } record)
            {
                return HostingError.Storage();
            }

            records.Add(record);
        }

        return records;
    }

    private static AppRolloutRecordResult ReadRecord(StoredDocument document, AppKey key) =>
        Read(document, key.ProjectId) is { } record && record.Key == key ? record : HostingError.Storage();

    private static AppRolloutRecord? ReadAnyProject(StoredDocument document)
    {
        if (!document.Data.TryGetValue("project_id", out var project)
            || project.ValueKind != JsonValueKind.String
            || project.GetString() is not { } projectId)
        {
            return null;
        }

        return Read(document, projectId);
    }

    private static AppRolloutRecord? Read(StoredDocument document, string projectId)
    {
        if (!document.Data.TryGetValue("project_id", out var project) || project.ValueKind != JsonValueKind.String
            || !project.ValueEquals(projectId) || !Identifiers.IsValidDocumentId(projectId)
            || !document.Data.TryGetValue("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { } appName || !AppOrigins.IsValidName(appName)
            || !document.Data.TryGetValue("releases", out var releasesEl) || releasesEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var count = releasesEl.GetArrayLength();
        if (count is < 1 or > AppReleaseLimits.MaxReleases)
        {
            return null;
        }

        var key = new AppKey(projectId, appName);
        if (document.Id != key.Id || document.UpdatedAt == default)
        {
            return null;
        }

        var releases = new AppReleaseRecord[count];
        var versions = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in releasesEl.EnumerateArray())
        {
            var parsed = ReadRelease(item);
            if (parsed is null || !versions.Add(parsed.Version))
            {
                return null;
            }

            releases[index++] = parsed;
        }

        IReadOnlyList<AppPreviewRecord> previews = [];
        if (document.Data.TryGetValue(PreviewsField, out var previewsEl)
            && previewsEl.ValueKind != JsonValueKind.Null
            && previewsEl.ValueKind != JsonValueKind.Undefined)
        {
            if (ReadPreviews(previewsEl) is not { } parsedPreviews)
            {
                return null;
            }

            previews = parsedPreviews;
        }

        AppRolloutState? rollout = null;
        if (document.Data.TryGetValue(RolloutField, out var rolloutEl)
            && rolloutEl.ValueKind != JsonValueKind.Null
            && rolloutEl.ValueKind != JsonValueKind.Undefined)
        {
            rollout = ReadRollout(rolloutEl);
            if (rollout is null)
            {
                return null;
            }
        }

        AppRollbackGuardState? guard = null;
        if (document.Data.TryGetValue(RollbackGuardField, out var guardEl)
            && guardEl.ValueKind != JsonValueKind.Null
            && guardEl.ValueKind != JsonValueKind.Undefined)
        {
            guard = ReadRollbackGuard(guardEl);
            if (guard is null)
            {
                return null;
            }
        }

        AppTenantPinsState? tenantPins = null;
        if (document.Data.TryGetValue(TenantPinsField, out var pinsEl)
            && pinsEl.ValueKind != JsonValueKind.Null
            && pinsEl.ValueKind != JsonValueKind.Undefined)
        {
            tenantPins = ReadTenantPins(pinsEl);
            if (tenantPins is null)
            {
                return null;
            }
        }

        try
        {
            if (document.Data.TryGetValue(KeyedField, out var keyed) && keyed.ValueKind != JsonValueKind.Null)
            {
                var items = keyed.Deserialize<AppPreviewRecord[]>(HostingJson.Options);
                if (items is null || items.Any(p => !AppPreviewAddress.ValidKey(p.Key) || p.Release?.Version != p.Version))
                {
                    return null;
                }
                previews = [.. previews, .. items];
            }
            var pending = document.Data.TryGetValue(PendingField, out var data) && data.ValueKind != JsonValueKind.Null
                ? data.Deserialize<PreviewDataSet[]>(HostingJson.Options) : null;
            return new AppRolloutRecord(key, releases, previews, rollout, guard, document.UpdatedAt, tenantPins, pending);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AppTenantPinsState? ReadTenantPins(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!el.TryGetProperty("pins", out var pinsEl) || pinsEl.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("releases", out var relsEl) || relsEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var releases = new Dictionary<string, AppReleaseRecord>(StringComparer.Ordinal);
        foreach (var prop in relsEl.EnumerateObject())
        {
            if (!AppOrigins.IsValidVersion(prop.Name)
                || ReadRelease(prop.Value) is not { NeedsRedeploy: false } parsed
                || !string.Equals(parsed.Version, prop.Name, StringComparison.Ordinal))
            {
                return null;
            }

            releases[prop.Name] = parsed;
        }

        var pins = new Dictionary<string, AppTenantPinRecord>(StringComparer.Ordinal);
        foreach (var prop in pinsEl.EnumerateObject())
        {
            if (pins.Count >= AppRolloutLimits.MaxTenantPins || string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var item = prop.Value;
            if (!item.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.String
                || verEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
                || !releases.ContainsKey(version)
                || !item.TryGetProperty("pinnedAt", out var pinnedAtEl) || !TryReadTimestamp(pinnedAtEl, out var pinnedAt))
            {
                return null;
            }

            string? reason = null;
            if (item.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind != JsonValueKind.Null)
            {
                if (reasonEl.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                reason = reasonEl.GetString();
            }

            string? setBy = null;
            if (item.TryGetProperty("setBy", out var setByEl) && setByEl.ValueKind != JsonValueKind.Null)
            {
                if (setByEl.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                setBy = setByEl.GetString();
            }

            pins[prop.Name] = new AppTenantPinRecord(prop.Name, version, pinnedAt, reason, setBy);
        }

        return pins.Count == 0 ? null : new AppTenantPinsState(pins, releases);
    }

    private static AppPreviewRecord[]? ReadPreviews(JsonElement previewsEl)
    {
        if (previewsEl.ValueKind != JsonValueKind.Array || previewsEl.GetArrayLength() > AppRolloutLimits.MaxPreviews)
        {
            return null;
        }

        var list = new List<AppPreviewRecord>(previewsEl.GetArrayLength());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in previewsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!item.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.String
                || verEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
                || !seen.Add(version)
                || !item.TryGetProperty("createdAt", out var createdEl) || !TryReadTimestamp(createdEl, out var createdAt)
                || !item.TryGetProperty("expiresAt", out var expiresEl) || !TryReadTimestamp(expiresEl, out var expiresAt)
                || !item.TryGetProperty("release", out var releaseEl)
                || ReadRelease(releaseEl) is not { NeedsRedeploy: false } release
                || !string.Equals(release.Version, version, StringComparison.Ordinal))
            {
                return null;
            }

            var shortVer = item.TryGetProperty("shortVersion", out var shortEl) && shortEl.ValueKind == JsonValueKind.String
                && shortEl.GetString() is { Length: AppPreviewAddress.ShortVersionLength } sv
                && version.StartsWith(sv, StringComparison.Ordinal)
                    ? sv
                    : AppPreviewAddress.ShortVersion(version);

            if (!TryReadStringMap(item, "databaseOverrides", out var dbOverrides)
                || !TryReadStringMap(item, "bucketOverrides", out var bucketOverrides))
            {
                return null;
            }

            var secrets = item.TryGetProperty("secrets", out var policy) && policy.ValueKind == JsonValueKind.String
                && policy.GetString() is "fallback" or "production" ? policy.GetString()! : "preview";
            list.Add(new AppPreviewRecord(version, shortVer, createdAt, expiresAt, release, dbOverrides, bucketOverrides, Secrets: secrets));
        }

        return [.. list];
    }

    private static AppRolloutState? ReadRollout(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!el.TryGetProperty("baselineVersion", out var baseEl) || baseEl.ValueKind != JsonValueKind.String
            || baseEl.GetString() is not { } baseline || !AppOrigins.IsValidVersion(baseline)
            || !el.TryGetProperty("candidate", out var candEl)
            || ReadRelease(candEl) is not { NeedsRedeploy: false } candidate
            || !el.TryGetProperty("percentage", out var pctEl) || pctEl.ValueKind != JsonValueKind.Number
            || !pctEl.TryGetInt32(out var percentage) || percentage is < 0 or > 100
            || !el.TryGetProperty("startedAt", out var startedEl) || !TryReadTimestamp(startedEl, out var startedAt)
            || !el.TryGetProperty("updatedAt", out var updatedEl) || !TryReadTimestamp(updatedEl, out var updatedAt)
            || !el.TryGetProperty("salt", out var saltEl) || saltEl.ValueKind != JsonValueKind.String
            || saltEl.GetString() is not { Length: > 0 and <= 128 } salt)
        {
            return null;
        }

        return new AppRolloutState(baseline, candidate, percentage, startedAt, updatedAt, salt);
    }

    private static AppRollbackGuardState? ReadRollbackGuard(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            var state = el.Deserialize<AppRollbackGuardState>(HostingJson.Options);
            if (state is null
                || !AppOrigins.IsValidVersion(state.TargetVersion)
                || !AppOrigins.IsValidVersion(state.PreviousVersion)
                || state.ArmedAt == default
                || state.ExpiresAt == default
                || state.Policy is null)
            {
                return null;
            }

            return state;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AppReleaseRecord? ReadRelease(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!item.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String
            || versionEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
            || !item.TryGetProperty("createdAt", out var createdAtEl) || !TryReadTimestamp(createdAtEl, out var createdAt))
        {
            return null;
        }

        var hasModule = item.TryGetProperty("moduleSha256", out var moduleShaEl) && moduleShaEl.ValueKind == JsonValueKind.String;
        var hasManifest = item.TryGetProperty("manifest", out var manifestEl) && manifestEl.ValueKind == JsonValueKind.Object;
        if (!hasModule || !hasManifest)
        {
            long legacyBytes = 0;
            if (item.TryGetProperty("bytes", out var bytesEl) && bytesEl.ValueKind == JsonValueKind.Number)
            {
                bytesEl.TryGetInt64(out legacyBytes);
            }

            if (legacyBytes < 0)
            {
                return null;
            }

            return new AppReleaseRecord(version, createdAt, null, legacyBytes, null, null, 0, 0, NeedsRedeploy: true)
            {
                LegacyRaw = item.Clone(),
            };
        }

        var moduleSha = moduleShaEl.GetString();
        if (!AppOrigins.IsValidVersion(moduleSha)
            || !item.TryGetProperty("moduleBytes", out var moduleBytesEl) || moduleBytesEl.ValueKind != JsonValueKind.Number
            || !moduleBytesEl.TryGetInt64(out var moduleBytes)
            || moduleBytes is < 8 or > AppPlatformLimits.MaxModuleBytes)
        {
            return null;
        }

        string? assetIndexSha = null;
        if (item.TryGetProperty("assetIndexSha256", out var indexEl) && indexEl.ValueKind != JsonValueKind.Null)
        {
            if (indexEl.ValueKind != JsonValueKind.String || indexEl.GetString() is not { } parsedSha || !AppOrigins.IsValidVersion(parsedSha))
            {
                return null;
            }

            assetIndexSha = parsedSha;
        }

        var assetCount = 0;
        if (item.TryGetProperty("assetCount", out var countEl) && countEl.ValueKind != JsonValueKind.Null)
        {
            if (countEl.ValueKind != JsonValueKind.Number || !countEl.TryGetInt32(out assetCount)
                || assetCount is < 0 or > AppPlatformLimits.MaxAssets)
            {
                return null;
            }
        }

        long assetBytes = 0;
        if (item.TryGetProperty("assetBytes", out var assetBytesEl) && assetBytesEl.ValueKind != JsonValueKind.Null)
        {
            if (assetBytesEl.ValueKind != JsonValueKind.Number || !assetBytesEl.TryGetInt64(out assetBytes)
                || assetBytes < 0 || assetBytes > AppPlatformLimits.MaxAssetBundleBytes)
            {
                return null;
            }
        }

        if (assetCount > 0 && assetIndexSha is null)
        {
            return null;
        }

        return new AppReleaseRecord(
            version,
            createdAt,
            moduleSha,
            moduleBytes,
            manifestEl.Clone(),
            assetIndexSha,
            assetCount,
            assetBytes,
            NeedsRedeploy: false,
            Timings: AppDeployment.Read(item));
    }

    private static bool TryReadTimestamp(JsonElement el, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return el.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
            && timestamp != default;
    }

    private static bool TryReadStringMap(
        JsonElement parent,
        string propertyName,
        out IReadOnlyDictionary<string, string>? map)
    {
        map = null;
        if (!parent.TryGetProperty(propertyName, out var el)
            || el.ValueKind == JsonValueKind.Null
            || el.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String || prop.Value.GetString() is not { Length: > 0 } val)
            {
                return false;
            }

            dict[prop.Name] = val;
        }

        map = dict.Count > 0 ? dict : null;
        return true;
    }

    private static bool ValidReleases(IReadOnlyList<AppReleaseRecord> releases)
    {
        if (releases.Count is < 1 or > AppReleaseLimits.MaxReleases)
        {
            return false;
        }

        var versions = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < releases.Count; i++)
        {
            var release = releases[i];
            if (release is null || !AppOrigins.IsValidVersion(release.Version) || release.CreatedAt == default
                || !versions.Add(release.Version))
            {
                return false;
            }

            if (release.NeedsRedeploy)
            {
                if (release.ModuleBytes < 0)
                {
                    return false;
                }

                continue;
            }

            if (!AppOrigins.IsValidVersion(release.ModuleSha256)
                || release.ModuleBytes is < 8 or > AppPlatformLimits.MaxModuleBytes
                || release.Manifest is not { ValueKind: JsonValueKind.Object }
                || release.AssetCount is < 0 or > AppPlatformLimits.MaxAssets
                || release.AssetBytes < 0 || release.AssetBytes > AppPlatformLimits.MaxAssetBundleBytes
                || (release.AssetIndexSha256 is not null && !AppOrigins.IsValidVersion(release.AssetIndexSha256))
                || (release.AssetCount > 0 && release.AssetIndexSha256 is null))
            {
                return false;
            }
        }

        return true;
    }
}
