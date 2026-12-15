using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.DashboardPreferences;
using TerraScale.Server.Features.Tenancy;

namespace TerraScale.Server.Infrastructure;

internal readonly record struct DecodedTenantCursor(string SearchName, string Id);

internal readonly union TenantCursorOutcome(DecodedTenantCursor, SystemValidation);

internal static class TenantDirectoryCursorCodec
{
    private const int CurrentVersion = 1;
    private const int MaxCursorLength = 2048;
    private const int MaxKeyValueLength = 128;

    internal static string Encode(string searchName, string id)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v"u8, CurrentVersion);
            writer.WriteString("s"u8, searchName);
            writer.WriteString("i"u8, id);
            writer.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    internal static TenantCursorOutcome Decode(string rawCursor)
    {
        if (rawCursor.Length is 0 or > MaxCursorLength || !Base64Url.IsValid(rawCursor))
        {
            return new SystemValidation("cursor is invalid.");
        }

        var maxDecoded = Base64Url.GetMaxDecodedLength(rawCursor.Length);
        byte[]? rented = null;
        Span<byte> decoded = maxDecoded <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(maxDecoded));
        try
        {
            if (!Base64Url.TryDecodeFromChars(rawCursor, decoded, out var written))
            {
                return new SystemValidation("cursor is invalid.");
            }

            JsonElement root;
            try
            {
                var reader = new Utf8JsonReader(decoded[..written]);
                root = JsonElement.ParseValue(ref reader);
                if (reader.Read())
                {
                    return new SystemValidation("cursor is invalid.");
                }
            }
            catch (JsonException)
            {
                return new SystemValidation("cursor is invalid.");
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionValue)
                || versionValue != CurrentVersion
                || !root.TryGetProperty("s", out var searchElement)
                || searchElement.ValueKind != JsonValueKind.String
                || searchElement.GetString() is not { Length: > 0 and <= MaxKeyValueLength } searchName
                || !root.TryGetProperty("i", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || idElement.GetString() is not { Length: > 0 and <= MaxKeyValueLength } id)
            {
                return new SystemValidation("cursor is invalid.");
            }

            return new DecodedTenantCursor(searchName, id);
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

public sealed partial class SystemStore
{
    private readonly record struct TenantDocMissing;

    private readonly union TenantDocsOutcome(IReadOnlyList<StoredDocument>, SystemValidation, SystemStorageError);

    private readonly union TenantDocLookupOutcome(StoredDocument, TenantDocMissing, SystemStorageError);

    private readonly union TenantDatabaseCountsOutcome(IReadOnlyDictionary<string, long>, SystemStorageError);

    private const int ExternalIdMatchLimit = 100;

    private static readonly SortSpec[] TenantDirectorySort =
    [
        new(TenantSearchField),
        new("id"),
    ];

    private static readonly SortSpec[] TenantExternalIdSort =
    [
        new("id"),
    ];

    private static readonly IReadOnlyDictionary<string, long> EmptyTenantDatabaseCounts =
        new Dictionary<string, long>(0, StringComparer.Ordinal);

    internal ValueTask<TenantPageOutcome> ListTenantsAsync(
        string projectId,
        string? search,
        string? type,
        int limit,
        string? cursor,
        CancellationToken cancellationToken) =>
        ListTenantsAsync(projectId, search, type, limit, cursor, platformOwnerUserId: null, cancellationToken);

    internal ValueTask<TenantPageOutcome> ListTenantsAsync(
        string projectId,
        string? search,
        string? type,
        int limit,
        string? cursor,
        string? platformOwnerUserId,
        CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 999)
        {
            return ValueTask.FromResult<TenantPageOutcome>(new SystemValidation("limit is out of range."));
        }

        if (cursor is { Length: > 0 } rawCursor)
        {
            return TenantDirectoryCursorCodec.Decode(rawCursor) switch
            {
                SystemValidation invalid => ValueTask.FromResult<TenantPageOutcome>(invalid),
                DecodedTenantCursor decoded => ExecuteListTenantsAsync(projectId, search, type, limit, decoded, platformOwnerUserId, cancellationToken),
            };
        }

        return ExecuteListTenantsAsync(projectId, search, type, limit, null, platformOwnerUserId, cancellationToken);
    }

    private ValueTask<TenantPageOutcome> ExecuteListTenantsAsync(
        string projectId,
        string? search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        string? platformOwnerUserId,
        CancellationToken cancellationToken) =>
        search is { Length: > 0 }
            ? SearchTenantsIndexedAsync(projectId, search, type, limit, after, platformOwnerUserId, cancellationToken)
            : ListTenantsBrowseAsync(projectId, type, limit, after, cancellationToken);

    private async ValueTask<TenantPageOutcome> ListTenantsBrowseAsync(
        string projectId,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        CancellationToken cancellationToken)
    {
        List<FilterNode> filters = [EqFilter("project_id", projectId)];
        if (type is { Length: > 0 })
        {
            filters.Add(EqFilter("type", type));
        }

        if (after is { } cursor)
        {
            filters.Add(GteFilter(TenantSearchField, cursor.SearchName));
            filters.Add(KeysetAfter2(TenantSearchField, cursor.SearchName, "id", cursor.Id));
        }

        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: filters),
            Sort: TenantDirectorySort,
            Limit: limit + 1,
            IncludeTotal: false);
        var res = await QueryTenantDocsAsync(query, cancellationToken);
        return res switch
        {
            IReadOnlyList<StoredDocument> docs => await BuildTenantPageAsync(projectId, docs, limit, cancellationToken),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantPageOutcome> SearchTenantsIndexedAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        string? platformOwnerUserId,
        CancellationToken cancellationToken)
    {
        var prefix = TenantSearchKey(search);
        var prefixUpper = prefix + DirectoryPrefixBound;

        if (after is { } skipCheck && CompareBinary(skipCheck.SearchName, prefixUpper) > 0)
        {
            return await MergeExactMatchesAsync(projectId, search, type, limit, after, platformOwnerUserId, [], cancellationToken);
        }

        List<FilterNode> prefixFilters = [EqFilter("project_id", projectId)];
        if (type is { Length: > 0 })
        {
            prefixFilters.Add(EqFilter("type", type));
        }

        if (after is { } cursor && CompareBinary(cursor.SearchName, prefix) >= 0)
        {
            prefixFilters.Add(GteFilter(TenantSearchField, cursor.SearchName));
            prefixFilters.Add(LteFilter(TenantSearchField, prefixUpper));
            prefixFilters.Add(KeysetAfter2(TenantSearchField, cursor.SearchName, "id", cursor.Id));
        }
        else
        {
            prefixFilters.Add(GteFilter(TenantSearchField, prefix));
            prefixFilters.Add(LteFilter(TenantSearchField, prefixUpper));
        }

        var prefixOutcome = await QueryTenantDocsAsync(
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: prefixFilters),
                Sort: TenantDirectorySort,
                Limit: limit + 1,
                IncludeTotal: false),
            cancellationToken);

        return prefixOutcome switch
        {
            IReadOnlyList<StoredDocument> docs => await MergeExactMatchesAsync(projectId, search, type, limit, after, platformOwnerUserId, docs, cancellationToken),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantPageOutcome> MergeExactMatchesAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        string? platformOwnerUserId,
        IReadOnlyList<StoredDocument> prefixDocs,
        CancellationToken cancellationToken)
    {
        List<FilterNode> externalFilters = [EqFilter("project_id", projectId)];
        var externalLimit = ExternalIdMatchLimit;
        if (type is { Length: > 0 })
        {
            externalFilters.Add(EqFilter("type", type));
            externalLimit = 1;
        }

        externalFilters.Add(EqFilter("external_id", search));
        var externalOutcome = await QueryTenantDocsAsync(
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: externalFilters),
                Sort: TenantExternalIdSort,
                Limit: externalLimit,
                IncludeTotal: false),
            cancellationToken);
        return externalOutcome switch
        {
            IReadOnlyList<StoredDocument> externalDocs => await MergeIdAndConsoleMatchesAsync(
                projectId,
                search,
                type,
                limit,
                after,
                platformOwnerUserId,
                prefixDocs,
                externalDocs,
                cancellationToken),
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantPageOutcome> MergeIdAndConsoleMatchesAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        string? platformOwnerUserId,
        IReadOnlyList<StoredDocument> prefixDocs,
        IReadOnlyList<StoredDocument> externalDocs,
        CancellationToken cancellationToken) =>
        await LookupTenantDocByIdAsync(projectId, search, type, cancellationToken) switch
        {
            StoredDocument exactIdDoc => await MergeConsoleMatchAsync(
                projectId,
                search,
                type,
                limit,
                after,
                platformOwnerUserId,
                prefixDocs,
                externalDocs,
                exactIdDoc,
                cancellationToken),
            TenantDocMissing => await MergeConsoleMatchAsync(
                projectId,
                search,
                type,
                limit,
                after,
                platformOwnerUserId,
                prefixDocs,
                externalDocs,
                null,
                cancellationToken),
            SystemStorageError error => error,
        };

    private async ValueTask<TenantPageOutcome> MergeConsoleMatchAsync(
        string projectId,
        string search,
        string? type,
        int limit,
        DecodedTenantCursor? after,
        string? platformOwnerUserId,
        IReadOnlyList<StoredDocument> prefixDocs,
        IReadOnlyList<StoredDocument> externalDocs,
        StoredDocument? exactIdDoc,
        CancellationToken cancellationToken) =>
        await LookupConsoleAuthTenantDocAsync(projectId, search, type, platformOwnerUserId, cancellationToken) switch
        {
            StoredDocument consoleAuthDoc => await MergeTenantSearchPagesAsync(
                projectId,
                prefixDocs,
                CombineExactMatches(externalDocs, exactIdDoc, consoleAuthDoc),
                after,
                limit,
                cancellationToken),
            TenantDocMissing when externalDocs.Count == 0 && exactIdDoc is null =>
                await BuildTenantPageAsync(projectId, prefixDocs, limit, cancellationToken),
            TenantDocMissing => await MergeTenantSearchPagesAsync(
                projectId,
                prefixDocs,
                CombineExactMatches(externalDocs, exactIdDoc, null),
                after,
                limit,
                cancellationToken),
            SystemStorageError error => error,
        };

    private static IReadOnlyList<StoredDocument> CombineExactMatches(
        IReadOnlyList<StoredDocument> externalDocs,
        StoredDocument? exactIdDoc,
        StoredDocument? consoleAuthDoc)
    {
        if (exactIdDoc is null && consoleAuthDoc is null)
        {
            return externalDocs;
        }

        var combined = new List<StoredDocument>(externalDocs.Count + 2);
        for (var i = 0; i < externalDocs.Count; i++)
        {
            combined.Add(externalDocs[i]);
        }

        if (exactIdDoc is not null)
        {
            combined.Add(exactIdDoc);
        }

        if (consoleAuthDoc is not null)
        {
            combined.Add(consoleAuthDoc);
        }

        return combined;
    }

    private async ValueTask<TenantDocLookupOutcome> LookupTenantDocByIdAsync(
        string projectId,
        string tenantId,
        string? type,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(tenantId))
        {
            return new TenantDocMissing();
        }

        var found = await engine.GetDocumentAsync(SystemDb, TenantsCol, tenantId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "project_id"), projectId, StringComparison.Ordinal)
                && (type is not { Length: > 0 } || string.Equals(GetOptionalString(doc, "type"), type, StringComparison.Ordinal)) => doc,
            StoredDocument => new TenantDocMissing(),
            DocumentNotFound => new TenantDocMissing(),
            EngineValidationFailure => new TenantDocMissing(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<TenantDocLookupOutcome> LookupConsoleAuthTenantDocAsync(
        string projectId,
        string search,
        string? type,
        string? platformOwnerUserId,
        CancellationToken cancellationToken)
    {
        if (!PlatformIdentity.IsPlatformProject(projectId)
            || platformOwnerUserId is not { Length: > 0 }
            || (type is { Length: > 0 } && !string.Equals(type, TenancyRules.PersonType, StringComparison.Ordinal)))
        {
            return new TenantDocMissing();
        }

        var normalizedEmail = AccountRules.NormalizeEmail(search);
        if (normalizedEmail is null && !Identifiers.IsValidDocumentId(search))
        {
            return new TenantDocMissing();
        }

        if (!await IsVerifiedPlatformOwnerAsync(platformOwnerUserId, cancellationToken))
        {
            return new TenantDocMissing();
        }

        var userOutcome = normalizedEmail is not null
            ? await FindUserByEmailAsync(normalizedEmail, cancellationToken)
            : await GetConsoleUserAsync(search, cancellationToken);
        return userOutcome switch
        {
            UserInfo user => await LookupConsoleTenantForUserAsync(projectId, search, user.Id, cancellationToken),
            UserNotFound => new TenantDocMissing(),
            SystemStorageError error => error,
        };
    }

    private ValueTask<TenantDocLookupOutcome> LookupConsoleTenantForUserAsync(
        string projectId,
        string search,
        string userId,
        CancellationToken cancellationToken)
    {
        var consoleTenantId = DashboardPreferencesSchema.PersonalTenantId(userId);
        return string.Equals(consoleTenantId, search, StringComparison.Ordinal)
            ? ValueTask.FromResult<TenantDocLookupOutcome>(new TenantDocMissing())
            : LookupTenantDocByIdAsync(projectId, consoleTenantId, TenancyRules.PersonType, cancellationToken);
    }

    private async ValueTask<TenantDocsOutcome> QueryTenantDocsAsync(QueryRequest query, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(SystemDb, TenantsCol, query, cancellationToken);
        return res switch
        {
            QueryResponse page => (TenantDocsOutcome)page.Items,
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private ValueTask<TenantPageOutcome> BuildTenantPageAsync(
        string projectId,
        IReadOnlyList<StoredDocument> docs,
        int limit,
        CancellationToken cancellationToken)
    {
        var hasMore = docs.Count > limit;
        var count = hasMore ? limit : docs.Count;
        if (count == 0)
        {
            return ValueTask.FromResult<TenantPageOutcome>(new TenantListResponse([], null));
        }

        var pageDocs = new StoredDocument[count];
        for (var i = 0; i < count; i++)
        {
            pageDocs[i] = docs[i];
        }

        var nextCursor = hasMore
            ? TenantDirectoryCursorCodec.Encode(GetString(pageDocs[count - 1], TenantSearchField), pageDocs[count - 1].Id)
            : null;
        return FinalizeTenantPageAsync(projectId, pageDocs, nextCursor, cancellationToken);
    }

    private ValueTask<TenantPageOutcome> MergeTenantSearchPagesAsync(
        string projectId,
        IReadOnlyList<StoredDocument> prefixDocs,
        IReadOnlyList<StoredDocument> exactDocs,
        DecodedTenantCursor? after,
        int limit,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(prefixDocs.Count + exactDocs.Count, StringComparer.Ordinal);
        var merged = new List<(StoredDocument Doc, string SearchName)>(prefixDocs.Count + exactDocs.Count);
        for (var i = 0; i < prefixDocs.Count; i++)
        {
            var doc = prefixDocs[i];
            if (seen.Add(doc.Id))
            {
                merged.Add((doc, GetString(doc, TenantSearchField)));
            }
        }

        for (var i = 0; i < exactDocs.Count; i++)
        {
            var doc = exactDocs[i];
            var searchName = GetString(doc, TenantSearchField);
            if (after is { } cursor && CompareKey(searchName, doc.Id, cursor.SearchName, cursor.Id) <= 0)
            {
                continue;
            }

            if (seen.Add(doc.Id))
            {
                merged.Add((doc, searchName));
            }
        }

        if (merged.Count > 1)
        {
            merged.Sort(static (a, b) => CompareKey(a.SearchName, a.Doc.Id, b.SearchName, b.Doc.Id));
        }

        var hasMore = merged.Count > limit;
        var count = hasMore ? limit : merged.Count;
        if (count == 0)
        {
            return ValueTask.FromResult<TenantPageOutcome>(new TenantListResponse([], null));
        }

        var pageDocs = new StoredDocument[count];
        for (var i = 0; i < count; i++)
        {
            pageDocs[i] = merged[i].Doc;
        }

        var nextCursor = hasMore
            ? TenantDirectoryCursorCodec.Encode(merged[count - 1].SearchName, merged[count - 1].Doc.Id)
            : null;
        return FinalizeTenantPageAsync(projectId, pageDocs, nextCursor, cancellationToken);
    }

    private async ValueTask<TenantPageOutcome> FinalizeTenantPageAsync(
        string projectId,
        StoredDocument[] pageDocs,
        string? nextCursor,
        CancellationToken cancellationToken)
    {
        var tenantIds = new string[pageDocs.Length];
        for (var i = 0; i < pageDocs.Length; i++)
        {
            tenantIds[i] = pageDocs[i].Id;
        }

        var counted = await CountDatabasesByTenantAsync(projectId, tenantIds, cancellationToken);
        return counted switch
        {
            IReadOnlyDictionary<string, long> counts => BuildCountedTenantResponse(pageDocs, counts, nextCursor),
            SystemStorageError error => error,
        };
    }

    private static TenantListResponse BuildCountedTenantResponse(
        StoredDocument[] pageDocs,
        IReadOnlyDictionary<string, long> counts,
        string? nextCursor)
    {
        var items = new TenantInfo[pageDocs.Length];
        for (var i = 0; i < pageDocs.Length; i++)
        {
            var doc = pageDocs[i];
            items[i] = ToTenantInfo(doc, counts.GetValueOrDefault(doc.Id, 0L));
        }

        return new TenantListResponse(items, nextCursor);
    }

    private async ValueTask<TenantDatabaseCountsOutcome> CountDatabasesByTenantAsync(
        string projectId,
        string[] tenantIds,
        CancellationToken cancellationToken)
    {
        if (tenantIds.Length == 0)
        {
            return (TenantDatabaseCountsOutcome)EmptyTenantDatabaseCounts;
        }

        if (tenantIds.Length <= QueryLimits.MaxInValues)
        {
            return await AggregateTenantDatabaseChunkAsync(projectId, tenantIds, null, cancellationToken);
        }

        var counts = new Dictionary<string, long>(tenantIds.Length, StringComparer.Ordinal);
        for (var offset = 0; offset < tenantIds.Length; offset += QueryLimits.MaxInValues)
        {
            var chunkLength = Math.Min(QueryLimits.MaxInValues, tenantIds.Length - offset);
            var chunk = new string[chunkLength];
            Array.Copy(tenantIds, offset, chunk, 0, chunkLength);
            var outcome = await AggregateTenantDatabaseChunkAsync(projectId, chunk, counts, cancellationToken);
            var failure = outcome switch
            {
                IReadOnlyDictionary<string, long> => (SystemStorageError?)null,
                SystemStorageError error => error,
            };
            if (failure is { } stop)
            {
                return stop;
            }
        }

        return (TenantDatabaseCountsOutcome)counts;
    }

    private async ValueTask<TenantDatabaseCountsOutcome> AggregateTenantDatabaseChunkAsync(
        string projectId,
        string[] chunk,
        Dictionary<string, long>? target,
        CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemDb,
            DatabasesCol,
            new AggregateRequest(
                Where: new FilterNode(
                    FilterOperator.And,
                    Children:
                    [
                        EqFilter("project_id", projectId),
                        new FilterNode(FilterOperator.In, "tenant_id", JsonSerializer.SerializeToElement(chunk, ServerJson.Options)),
                    ]),
                GroupBy: ["tenant_id"],
                Metrics: [new AggregateMetric("count", AggregateFunction.Count)]),
            cancellationToken);
        return aggregated switch
        {
            AggregateResponse response => (TenantDatabaseCountsOutcome)ReadTenantDatabaseCounts(response, target),
            CollectionNotFound => (TenantDatabaseCountsOutcome)EmptyTenantDatabaseCounts,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static IReadOnlyDictionary<string, long> ReadTenantDatabaseCounts(
        AggregateResponse response,
        Dictionary<string, long>? target)
    {
        if (response.Rows.Count == 0)
        {
            return target is not null ? target : EmptyTenantDatabaseCounts;
        }

        var counts = target ?? new Dictionary<string, long>(response.Rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < response.Rows.Count; i++)
        {
            var row = response.Rows[i];
            if (row.TryGetValue("tenant_id", out var tenantElement)
                && tenantElement.ValueKind == JsonValueKind.String
                && tenantElement.GetString() is { Length: > 0 } tenantId
                && row.TryGetValue("count", out var countElement)
                && countElement.ValueKind == JsonValueKind.Number
                && countElement.TryGetInt64(out var count))
            {
                counts[tenantId] = count;
            }
        }

        return counts;
    }

    private static int CompareKey(string searchA, string idA, string searchB, string idB)
    {
        var order = CompareBinary(searchA, searchB);
        return order != 0 ? order : CompareBinary(idA, idB);
    }

    private static int CompareBinary(string a, string b)
    {
        if (Ascii.IsValid(a) && Ascii.IsValid(b))
        {
            return string.CompareOrdinal(a, b);
        }

        var enumA = a.EnumerateRunes();
        var enumB = b.EnumerateRunes();
        while (true)
        {
            var hasA = enumA.MoveNext();
            var hasB = enumB.MoveNext();
            if (!hasA || !hasB)
            {
                return hasA.CompareTo(hasB);
            }

            var diff = enumA.Current.Value.CompareTo(enumB.Current.Value);
            if (diff != 0)
            {
                return diff;
            }
        }
    }
}
