using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Identity;

public sealed class AppPinStore(
    DocumentEngine engine,
    HostingDatabase database,
    AppTenants tenants,
    TimeProvider time) : IServerInitializer
{
    public const string TenantPinsField = "tenant_pins";
    public const int DefaultListLimit = 50;
    private const int MaxWriteAttempts = 5;

    public static readonly FieldDefinition TenantPinsFieldDefinition = new(TenantPinsField, FieldType.Json);

    public int Order => 20;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        var ready = await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        return ready
            ? new StartupReady()
            : new StartupFailed("App pins", "Could not add the tenant_pins field to hosted_apps.");
    }

    public async ValueTask<bool> EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(database.DatabaseKey, HostingSchema.Apps, cancellationToken).ConfigureAwait(false);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(static f => string.Equals(f.Name, TenantPinsField, StringComparison.Ordinal)),
            CollectionNotFound or StorageFailure => (bool?)null,
        };
        if (present is null)
        {
            return false;
        }

        if (present.Value)
        {
            return true;
        }

        return await engine.AddFieldAsync(database.DatabaseKey, HostingSchema.Apps, TenantPinsFieldDefinition, cancellationToken).ConfigureAwait(false) switch
        {
            CollectionDefinition => true,
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
    }

    public async ValueTask<AppPinOutcome> GetAsync(AppKey key, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidProjectId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return AppPinError.Invalid("Invalid project ID or app name.");
        }

        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return AppPinError.PinNotFound();
        }

        var loaded = await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StoredDocument doc => ReadPinInfo(doc, key, tenantId),
            DocumentNotFound => AppPinError.AppNotFound(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => AppPinError.Storage(),
        };
    }

    public async ValueTask<AppPinListOutcome> ListAsync(
        AppKey key,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidProjectId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return AppPinError.Invalid("Invalid project ID or app name.");
        }

        var pageSize = limit ?? DefaultListLimit;
        if (pageSize is < 1 or > AppPinLimits.MaxPinsPerApp)
        {
            return AppPinError.Invalid($"limit must be between 1 and {AppPinLimits.MaxPinsPerApp}.");
        }

        var afterTenantId = string.IsNullOrEmpty(cursor) ? null : cursor;
        var loaded = await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
        StoredDocument? doc = null;
        AppPinError? loadError = null;
        switch (loaded)
        {
            case StoredDocument found:
                doc = found;
                break;
            case DocumentNotFound:
                loadError = AppPinError.AppNotFound();
                break;
            case CollectionNotFound:
            case EngineValidationFailure:
            case StorageFailure:
                loadError = AppPinError.Storage();
                break;
        }

        if (doc is null)
        {
            return loadError ?? AppPinError.Storage();
        }

        if (!TryReadState(doc, out var pins, out _))
        {
            return AppPinError.Storage();
        }

        if (pins.Count == 0)
        {
            return new AppPinListResponse(key.ProjectId, key.Name, [], null, 0, AppPinLimits.MaxPinsPerApp);
        }

        var ordered = pins.Values.OrderBy(static p => p.TenantId, StringComparer.Ordinal).ToArray();
        var startIndex = 0;
        if (afterTenantId is not null)
        {
            while (startIndex < ordered.Length && string.CompareOrdinal(ordered[startIndex].TenantId, afterTenantId) <= 0)
            {
                startIndex++;
            }
        }

        var take = Math.Min(pageSize, Math.Max(0, ordered.Length - startIndex));
        var items = new AppPinListItem[take];
        for (var i = 0; i < take; i++)
        {
            var pin = ordered[startIndex + i];
            var (externalId, name) = await ReadTenantLabelAsync(key.ProjectId, pin.TenantId, cancellationToken).ConfigureAwait(false);
            items[i] = new AppPinListItem(pin.TenantId, externalId, name, pin.Version, pin.SetBy, pin.PinnedAt, pin.Reason);
        }

        var nextCursor = startIndex + take < ordered.Length && take > 0 ? items[take - 1].TenantId : null;
        return new AppPinListResponse(key.ProjectId, key.Name, items, nextCursor, pins.Count, AppPinLimits.MaxPinsPerApp);
    }

    private async ValueTask<(string? ExternalId, string? Name)> ReadTenantLabelAsync(
        string projectId,
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return (null, null);
        }

        var outcome = await engine.GetDocumentAsync(
            SystemStore.SystemDb,
            SystemStore.TenantsCol,
            tenantId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            StoredDocument doc when string.Equals(ReadString(doc, "project_id"), projectId, StringComparison.Ordinal) =>
                (ReadString(doc, "external_id"), ReadString(doc, "display_name")),
            StoredDocument or DocumentNotFound or CollectionNotFound or EngineValidationFailure or StorageFailure =>
                (null, null),
        };
    }

    private static string? ReadString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public ValueTask<AppPinOutcome> SetAsync(AppKey key, string tenantId, string version, CancellationToken cancellationToken) =>
        SetAsync(key, tenantId, version, reason: null, setBy: null, cancellationToken);

    public ValueTask<AppPinOutcome> SetAsync(
        AppKey key,
        string tenantId,
        string version,
        string? reason,
        CancellationToken cancellationToken) =>
        SetAsync(key, tenantId, version, reason, setBy: null, cancellationToken);

    public async ValueTask<AppPinOutcome> SetAsync(
        AppKey key,
        string tenantId,
        string version,
        string? reason,
        string? setBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidProjectId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return AppPinError.Invalid("Invalid project ID or app name.");
        }

        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return AppPinError.Invalid("tenantId must be a valid tenant identifier.");
        }

        if (!AppOrigins.IsValidVersion(version))
        {
            return AppPinError.Invalid("version must be a lowercase 64-character SHA-256 release version.");
        }

        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (normalizedReason is { Length: > AppPinLimits.MaxReasonLength })
        {
            return AppPinError.Invalid($"reason must be at most {AppPinLimits.MaxReasonLength} characters.");
        }

        var normalizedSetBy = string.IsNullOrWhiteSpace(setBy) ? null : setBy.Trim();

        var tenantCheck = await tenants.FromIdAsync(key.ProjectId, tenantId, cancellationToken).ConfigureAwait(false);
        switch (tenantCheck)
        {
            case AppTenant:
                break;
            case AppTenantMissing:
                return AppPinError.TenantNotFound();
            case HostingError:
                return AppPinError.Storage();
        }

        var now = time.GetUtcNow();
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var loaded = await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
            StoredDocument? doc = null;
            AppPinError? loadError = null;
            switch (loaded)
            {
                case StoredDocument found:
                    doc = found;
                    break;
                case DocumentNotFound:
                    loadError = AppPinError.AppNotFound();
                    break;
                case CollectionNotFound:
                case EngineValidationFailure:
                case StorageFailure:
                    loadError = AppPinError.Storage();
                    break;
            }

            if (doc is null)
            {
                return loadError ?? AppPinError.Storage();
            }

            if (!TryReadState(doc, out var pins, out var releases))
            {
                return AppPinError.Storage();
            }

            var rawRelease = FindReleaseElement(doc, releases, version, now);
            if (rawRelease is not { } releaseElement)
            {
                return AppPinError.ReleaseNotFound();
            }

            if (!pins.ContainsKey(tenantId) && pins.Count >= AppPinLimits.MaxPinsPerApp)
            {
                return AppPinError.Limit();
            }

            pins[tenantId] = new StoredPin(tenantId, version, now, normalizedReason, normalizedSetBy);
            releases[version] = releaseElement;
            PruneUnusedReleases(pins, releases);

            var payload = BuildUpdatePayload(pins, releases);
            var updated = await engine.UpdateDocumentConditionalAsync(
                database.DatabaseKey,
                HostingSchema.Apps,
                key.Id,
                payload,
                partial: true,
                Stamp(doc.UpdatedAt),
                cancellationToken).ConfigureAwait(false);

            switch (updated)
            {
                case StoredDocument:
                    return new AppPinInfo(key.ProjectId, key.Name, tenantId, version, now, pins.Count, AppPinLimits.MaxPinsPerApp, normalizedReason, normalizedSetBy);
                case PreconditionFailed:
                    continue;
                case DocumentNotFound:
                    return AppPinError.AppNotFound();
                case UniqueConstraintFailure:
                case ForeignKeyFailure:
                case CollectionNotFound:
                case EngineValidationFailure:
                case StorageFailure:
                    return AppPinError.Storage();
            }
        }

        return AppPinError.Conflict();
    }

    public async ValueTask<AppPinDeleteOutcome> DeleteAsync(AppKey key, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidProjectId(key.ProjectId) || !AppOrigins.IsValidName(key.Name))
        {
            return AppPinError.Invalid("Invalid project ID or app name.");
        }

        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return AppPinError.PinNotFound();
        }

        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var loaded = await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Apps, key.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
            StoredDocument? doc = null;
            AppPinError? loadError = null;
            switch (loaded)
            {
                case StoredDocument found:
                    doc = found;
                    break;
                case DocumentNotFound:
                    loadError = AppPinError.AppNotFound();
                    break;
                case CollectionNotFound:
                case EngineValidationFailure:
                case StorageFailure:
                    loadError = AppPinError.Storage();
                    break;
            }

            if (doc is null)
            {
                return loadError ?? AppPinError.Storage();
            }

            if (!TryReadState(doc, out var pins, out var releases))
            {
                return AppPinError.Storage();
            }

            if (!pins.Remove(tenantId))
            {
                return AppPinError.PinNotFound();
            }

            PruneUnusedReleases(pins, releases);
            var payload = BuildUpdatePayload(pins, releases);
            var updated = await engine.UpdateDocumentConditionalAsync(
                database.DatabaseKey,
                HostingSchema.Apps,
                key.Id,
                payload,
                partial: true,
                Stamp(doc.UpdatedAt),
                cancellationToken).ConfigureAwait(false);

            switch (updated)
            {
                case StoredDocument:
                    return new DeletedAppPinResponse(key.ProjectId, key.Name, tenantId, Deleted: true, pins.Count);
                case PreconditionFailed:
                    continue;
                case DocumentNotFound:
                    return AppPinError.AppNotFound();
                case UniqueConstraintFailure:
                case ForeignKeyFailure:
                case CollectionNotFound:
                case EngineValidationFailure:
                case StorageFailure:
                    return AppPinError.Storage();
            }
        }

        return AppPinError.Conflict();
    }

    public static IReadOnlyDictionary<string, AppPinEntry> ReadPins(StoredDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var result = new Dictionary<string, AppPinEntry>(StringComparer.Ordinal);
        if (!TryReadState(document, out var pins, out var releases))
        {
            return result;
        }

        foreach (var (tid, pin) in pins)
        {
            AppReleaseRecord? release = releases.TryGetValue(pin.Version, out var relEl)
                ? ReadReleaseRecord(relEl, pin.Version)
                : null;
            result[tid] = new AppPinEntry(pin.Version, release, pin.PinnedAt, pin.Reason, pin.SetBy);
        }

        return result;
    }

    public static IReadOnlyList<AppReleaseRecord> CollectPinnedReleases(StoredDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!TryReadState(document, out var pins, out var releases) || pins.Count == 0)
        {
            return [];
        }

        var list = new List<AppReleaseRecord>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pin in pins.Values)
        {
            if (seen.Add(pin.Version)
                && releases.TryGetValue(pin.Version, out var relEl)
                && ReadReleaseRecord(relEl, pin.Version) is { NeedsRedeploy: false } release)
            {
                list.Add(release);
            }
        }

        return list;
    }

    private sealed record StoredPin(string TenantId, string Version, DateTimeOffset PinnedAt, string? Reason, string? SetBy);

    private static AppPinOutcome ReadPinInfo(StoredDocument doc, AppKey key, string tenantId)
    {
        if (!TryReadState(doc, out var pins, out _))
        {
            return AppPinError.Storage();
        }

        if (!pins.TryGetValue(tenantId, out var pin))
        {
            return AppPinError.PinNotFound();
        }

        return new AppPinInfo(key.ProjectId, key.Name, tenantId, pin.Version, pin.PinnedAt, pins.Count, AppPinLimits.MaxPinsPerApp, pin.Reason, pin.SetBy);
    }

    private static bool TryReadState(
        StoredDocument doc,
        out Dictionary<string, StoredPin> pins,
        out Dictionary<string, JsonElement> releases)
    {
        pins = new Dictionary<string, StoredPin>(StringComparer.Ordinal);
        releases = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (!doc.Data.TryGetValue(TenantPinsField, out var el)
            || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        if (el.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("pins", out var pinsEl) || pinsEl.ValueKind != JsonValueKind.Object
            || !el.TryGetProperty("releases", out var relsEl) || relsEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in relsEl.EnumerateObject())
        {
            if (!AppOrigins.IsValidVersion(prop.Name) || !IsUsableReleaseElement(prop.Value, prop.Name))
            {
                return false;
            }

            releases[prop.Name] = prop.Value.Clone();
        }

        foreach (var prop in pinsEl.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(prop.Name) || prop.Value.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var item = prop.Value;
            if (!item.TryGetProperty("version", out var verEl) || verEl.ValueKind != JsonValueKind.String
                || verEl.GetString() is not { } version || !AppOrigins.IsValidVersion(version)
                || !releases.ContainsKey(version)
                || !item.TryGetProperty("pinnedAt", out var pinnedAtEl) || !TryReadTimestamp(pinnedAtEl, out var pinnedAt))
            {
                return false;
            }

            string? reason = null;
            if (item.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind != JsonValueKind.Null)
            {
                if (reasonEl.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                reason = reasonEl.GetString();
            }

            string? setBy = null;
            if (item.TryGetProperty("setBy", out var setByEl) && setByEl.ValueKind != JsonValueKind.Null)
            {
                if (setByEl.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                setBy = setByEl.GetString();
            }

            pins[prop.Name] = new StoredPin(prop.Name, version, pinnedAt, reason, setBy);
        }

        return true;
    }

    private static void PruneUnusedReleases(
        Dictionary<string, StoredPin> pins,
        Dictionary<string, JsonElement> releases)
    {
        var referenced = new HashSet<string>(pins.Count, StringComparer.Ordinal);
        foreach (var pin in pins.Values)
        {
            referenced.Add(pin.Version);
        }

        List<string>? unused = null;
        foreach (var version in releases.Keys)
        {
            if (!referenced.Contains(version))
            {
                (unused ??= []).Add(version);
            }
        }

        if (unused is not null)
        {
            for (var i = 0; i < unused.Count; i++)
            {
                releases.Remove(unused[i]);
            }
        }
    }

    private static JsonElement BuildUpdatePayload(
        Dictionary<string, StoredPin> pins,
        Dictionary<string, JsonElement> releases)
    {
        object? value = null;
        if (pins.Count > 0)
        {
            var pinMap = new Dictionary<string, object?>(pins.Count, StringComparer.Ordinal);
            foreach (var (tid, pin) in pins)
            {
                var pinEntry = new Dictionary<string, object?>(5, StringComparer.Ordinal)
                {
                    ["tenantId"] = pin.TenantId,
                    ["version"] = pin.Version,
                    ["pinnedAt"] = pin.PinnedAt.ToString("O", CultureInfo.InvariantCulture),
                    ["reason"] = pin.Reason,
                };
                if (pin.SetBy is not null)
                {
                    pinEntry["setBy"] = pin.SetBy;
                }

                pinMap[tid] = pinEntry;
            }

            value = new Dictionary<string, object?>(2, StringComparer.Ordinal)
            {
                ["pins"] = pinMap,
                ["releases"] = releases,
            };
        }

        return JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(1, StringComparer.Ordinal)
            {
                [TenantPinsField] = value,
            },
            HostingJson.Options);
    }

    private static JsonElement? FindReleaseElement(
        StoredDocument doc,
        Dictionary<string, JsonElement> pinnedReleases,
        string version,
        DateTimeOffset now)
    {
        if (doc.Data.TryGetValue("releases", out var releasesEl) && releasesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in releasesEl.EnumerateArray())
            {
                if (IsUsableReleaseElement(item, version))
                {
                    return item.Clone();
                }
            }
        }

        if (doc.Data.TryGetValue("previews", out var previewsEl) && previewsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in previewsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("expiresAt", out var expiresEl)
                    || !TryReadTimestamp(expiresEl, out var expiresAt)
                    || expiresAt <= now)
                {
                    continue;
                }

                if (item.TryGetProperty("release", out var releaseEl) && IsUsableReleaseElement(releaseEl, version))
                {
                    return releaseEl.Clone();
                }
            }
        }

        if (doc.Data.TryGetValue("rollout", out var rolloutEl)
            && rolloutEl.ValueKind == JsonValueKind.Object
            && rolloutEl.TryGetProperty("candidate", out var candidateEl)
            && IsUsableReleaseElement(candidateEl, version))
        {
            return candidateEl.Clone();
        }

        return pinnedReleases.TryGetValue(version, out var existingRelease)
            ? existingRelease.Clone()
            : null;
    }

    private static bool IsUsableReleaseElement(JsonElement item, string expectedVersion)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("version", out var versionEl)
            || versionEl.ValueKind != JsonValueKind.String
            || !string.Equals(versionEl.GetString(), expectedVersion, StringComparison.Ordinal))
        {
            return false;
        }

        if (!item.TryGetProperty("moduleSha256", out var moduleEl)
            || moduleEl.ValueKind != JsonValueKind.String
            || !AppOrigins.IsValidVersion(moduleEl.GetString()))
        {
            return false;
        }

        return item.TryGetProperty("manifest", out var manifestEl) && manifestEl.ValueKind == JsonValueKind.Object;
    }

    private static AppReleaseRecord? ReadReleaseRecord(JsonElement item, string expectedVersion)
    {
        if (!item.TryGetProperty("createdAt", out var createdAtEl)
            || !TryReadTimestamp(createdAtEl, out var createdAt)
            || !item.TryGetProperty("moduleSha256", out var moduleShaEl)
            || moduleShaEl.ValueKind != JsonValueKind.String
            || moduleShaEl.GetString() is not { } moduleSha
            || !AppOrigins.IsValidVersion(moduleSha)
            || !item.TryGetProperty("moduleBytes", out var moduleBytesEl)
            || moduleBytesEl.ValueKind != JsonValueKind.Number
            || !moduleBytesEl.TryGetInt64(out var moduleBytes)
            || moduleBytes is < 8 or > AppPlatformLimits.MaxModuleBytes
            || !item.TryGetProperty("manifest", out var manifestEl)
            || manifestEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? assetIndexSha = null;
        if (item.TryGetProperty("assetIndexSha256", out var indexEl) && indexEl.ValueKind != JsonValueKind.Null)
        {
            if (indexEl.ValueKind != JsonValueKind.String
                || indexEl.GetString() is not { } parsedSha
                || !AppOrigins.IsValidVersion(parsedSha))
            {
                return null;
            }

            assetIndexSha = parsedSha;
        }

        var assetCount = 0;
        if (item.TryGetProperty("assetCount", out var countEl) && countEl.ValueKind != JsonValueKind.Null)
        {
            if (countEl.ValueKind != JsonValueKind.Number
                || !countEl.TryGetInt32(out assetCount)
                || assetCount is < 0 or > AppPlatformLimits.MaxAssets)
            {
                return null;
            }
        }

        long assetBytes = 0;
        if (item.TryGetProperty("assetBytes", out var assetBytesEl) && assetBytesEl.ValueKind != JsonValueKind.Null)
        {
            if (assetBytesEl.ValueKind != JsonValueKind.Number
                || !assetBytesEl.TryGetInt64(out assetBytes)
                || assetBytes < 0
                || assetBytes > AppPlatformLimits.MaxAssetBundleBytes)
            {
                return null;
            }
        }

        if (assetCount > 0 && assetIndexSha is null)
        {
            return null;
        }

        return new AppReleaseRecord(
            expectedVersion,
            createdAt,
            moduleSha,
            moduleBytes,
            manifestEl.Clone(),
            assetIndexSha,
            assetCount,
            assetBytes,
            NeedsRedeploy: false);
    }

    private static bool TryReadTimestamp(JsonElement el, out DateTimeOffset timestamp)
    {
        timestamp = default;
        return el.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
            && timestamp != default;
    }

    private static string Stamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
}
