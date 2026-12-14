using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformMigrator
{
    private const string InspectStep = "inspect";
    private const string InspectRunId = "inspect";
    private const string SystemHandleId = "00000000000000000000000002";
    private const string SystemHandleName = "system";
    private const int HandleScanLimit = 100;
    private const int DeferredScanLimit = 20;

    private static readonly string[] InspectStores =
        [PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.AuthDb, PlatformMigrationLayout.DashboardDb];

    private static readonly (string Label, string Id, string Name)[] InspectHandles =
    [
        ("system", SystemHandleId, SystemHandleName),
        ("auth", PlatformMigrationLayout.ReservedAuthDatabaseId, PlatformMigrationLayout.ReservedAuthDatabaseName),
        ("dashboard", PlatformMigrationLayout.ReservedDashboardDatabaseId, PlatformMigrationLayout.ReservedDashboardDatabaseName),
    ];

    private readonly record struct InspectText(string? Value, string? Failure);

    private readonly record struct InspectRows(IReadOnlyList<StoredDocument> Rows, string? Failure);

    private readonly record struct InspectMatch(int Match, string? Failure);

    private enum InspectLayout
    {
        Legacy,
        Split,
        Unknown,
    }

    public async ValueTask<MigrationOutcome> InspectAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(_options.DataDirectory, "dbs")))
        {
            return new MigrationFailed(InspectStep, $"'{_options.DataDirectory}' is not a TerraScale data directory.");
        }

        if (!Live.DatabaseExists(PlatformMigrationLayout.SystemDb))
        {
            return new MigrationFailed(InspectStep, $"{PlatformMigrationLayout.SystemDb} does not exist in this data directory.");
        }

        var present = InspectStores.Where(Live.DatabaseExists).ToArray();
        var checks = new List<MigrationCheck> { InspectFenceCheck() };
        var (layout, layoutCheck) = await InspectLayoutAsync(present, cancellationToken);
        checks.Add(layoutCheck);
        foreach (var databaseKey in present)
        {
            checks.Add(InspectSizeCheck(databaseKey));
            checks.Add(await InspectIntegrityAsync(databaseKey, cancellationToken));
            checks.Add(await InspectPositionAsync(databaseKey, cancellationToken));
            checks.Add(await InspectDeferredAsync(databaseKey, cancellationToken));
        }

        checks.Add(await InspectBacklogAsync(cancellationToken));
        checks.Add(await InspectOwnerAsync(layout, present, cancellationToken));
        checks.AddRange(await InspectHandlesAsync(layout, cancellationToken));

        var comparisons = new List<CollectionComparison>();
        foreach (var databaseKey in present)
        {
            var (collections, listFailure) = Split(await ListCollectionsAsync(Live, databaseKey, cancellationToken));
            if (listFailure is not null)
            {
                checks.Add(Fail($"collections:{databaseKey}", listFailure));
                continue;
            }

            foreach (var collection in collections)
            {
                var (comparison, failure) = Split(await InspectCollectionAsync(databaseKey, collection.Name, cancellationToken));
                if (comparison is null)
                {
                    checks.Add(Fail($"collection:{databaseKey}.{collection.Name}", failure ?? "unreadable"));
                    continue;
                }

                comparisons.Add(comparison);
            }
        }

        var platform = comparisons.Where(static comparison => !string.Equals(comparison.SourceDb, PlatformMigrationLayout.DashboardDb, StringComparison.Ordinal)).ToArray();
        var dashboard = comparisons.Where(static comparison => string.Equals(comparison.SourceDb, PlatformMigrationLayout.DashboardDb, StringComparison.Ordinal)).ToArray();
        checks.Add(Pass("content_digest", $"{CombinedDigest(platform)} over {Count(platform.Length)} collections and {Count(platform.Sum(static comparison => comparison.SourceDocuments))} documents of {PlatformMigrationLayout.SystemDb} and {PlatformMigrationLayout.AuthDb}, comparable across layouts"));
        if (present.Contains(PlatformMigrationLayout.DashboardDb, StringComparer.Ordinal))
        {
            checks.Add(Pass("dashboard_digest", $"{CombinedDigest(dashboard)} over {Count(dashboard.Length)} collections and {Count(dashboard.Sum(static comparison => comparison.SourceDocuments))} documents"));
        }

        var report = new MigrationReport(InspectStep, InspectRunId, MigrationPhase.Planned, checks, [], comparisons);
        return report.Passed
            ? report
            : new MigrationRefused(report, string.Join("; ", checks.Where(static check => !check.Passed).Select(static check => $"{check.Name}: {check.Detail}")));
    }

    private MigrationCheck InspectFenceCheck() =>
        PlatformMigrationFence.Read(_options.DataDirectory) switch
        {
            PlatformMigrationFenceRecord fence => Pass("fence", $"held by run '{fence.RunId}' since {Timestamp(fence.FencedAt)} at phase {fence.Phase}"),
            PlatformFenceAbsent => Pass("fence", "absent"),
            PlatformFenceUnreadable unreadable => Fail("fence", unreadable.Detail),
        };

    private async ValueTask<(InspectLayout Layout, MigrationCheck Check)> InspectLayoutAsync(string[] present, CancellationToken cancellationToken)
    {
        var has = present.ToHashSet(StringComparer.Ordinal);
        var stores = string.Join(", ", present);
        var marker = await PlatformMigrationLayout.ReadLayoutAsync(Live, PlatformMigrationLayout.SystemDb, cancellationToken);
        return marker switch
        {
            StoredDocument document => SplitLayoutCheck(document, has, stores),
            CollectionNotFound or DocumentNotFound => await LegacyLayoutCheckAsync(has, stores, cancellationToken),
            EngineValidationFailure invalid => (InspectLayout.Unknown, Fail("store_layout", invalid.Message)),
            StorageFailure storage => (InspectLayout.Unknown, Fail("store_layout", storage.Detail)),
        };
    }

    private static (InspectLayout Layout, MigrationCheck Check) SplitLayoutCheck(StoredDocument document, HashSet<string> has, string stores)
    {
        var layoutName = ReadString(document, PlatformMigrationLayout.LayoutField);
        var source = ReadString(document, PlatformMigrationLayout.SourceField);
        if (!string.Equals(layoutName, PlatformMigrationLayout.SplitLayoutName, StringComparison.Ordinal) || !PlatformMigrationLayout.IsRecognizedSource(source))
        {
            return (InspectLayout.Unknown, Fail("store_layout", $"{PlatformMigrationLayout.SystemDb} holds an unrecognized layout record; stores present: {stores}"));
        }

        if (!has.Contains(PlatformMigrationLayout.AuthDb))
        {
            return (InspectLayout.Split, Fail("store_layout", $"split ({source}) is recorded but {PlatformMigrationLayout.AuthDb} is missing; stores present: {stores}"));
        }

        var dashboardNote = has.Contains(PlatformMigrationLayout.DashboardDb) ? string.Empty : $"; {PlatformMigrationLayout.DashboardDb} is not created yet";
        return (InspectLayout.Split, Pass("store_layout", $"split ({source}); stores present: {stores}{dashboardNote}"));
    }

    private async ValueTask<(InspectLayout Layout, MigrationCheck Check)> LegacyLayoutCheckAsync(HashSet<string> has, string stores, CancellationToken cancellationToken)
    {
        if (!has.Contains(PlatformMigrationLayout.AuthDb))
        {
            return (InspectLayout.Legacy, Pass("store_layout", $"legacy; stores present: {stores}"));
        }

        var (authCollections, failure) = Split(await ListCollectionsAsync(Live, PlatformMigrationLayout.AuthDb, cancellationToken));
        return failure is not null
            ? (InspectLayout.Legacy, Fail("store_layout", failure))
            : authCollections.Count == 0
                ? (InspectLayout.Legacy, Pass("store_layout", $"legacy with an empty {PlatformMigrationLayout.AuthDb}; stores present: {stores}"))
                : (InspectLayout.Legacy, Fail("store_layout", $"legacy but {PlatformMigrationLayout.AuthDb} holds {Count(authCollections.Count)} collections; stores present: {stores}"));
    }

    private MigrationCheck InspectSizeCheck(string databaseKey)
    {
        var name = $"physical_size:{databaseKey}";
        try
        {
            var path = Live.ResolveDatabasePath(databaseKey);
            var main = FileSize(path);
            var wal = FileSize($"{path}-wal");
            var shm = FileSize($"{path}-shm");
            return Pass(name, $"{Count(main + wal + shm)} bytes (file {Count(main)}, write-ahead log {Count(wal)}, shared memory {Count(shm)}) in {(string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "dbs", StringComparison.Ordinal) ? "flat" : "sharded")} placement");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(name, ex.Message);
        }
    }

    private static long FileSize(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    private async ValueTask<MigrationCheck> InspectIntegrityAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var name = $"integrity:{databaseKey}";
        return await Live.CheckIntegrityAsync(databaseKey, cancellationToken) switch
        {
            DatabaseIntegrityOk => Pass(name, "quick check passed"),
            DatabaseIntegrityMissing => Fail(name, "missing"),
            DatabaseIntegrityCorrupt corrupt => Fail(name, corrupt.Detail),
            StorageFailure failure => Fail(name, failure.Detail),
        };
    }

    private async ValueTask<MigrationCheck> InspectPositionAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var name = $"source_position:{databaseKey}";
        var (summary, failure) = Split(await SummaryAsync(Live, databaseKey, cancellationToken));
        if (summary is null)
        {
            return Fail(name, failure ?? "unreadable");
        }

        var peers = summary.PeerCursors
            .OrderBy(static peer => peer.PeerNode, StringComparer.Ordinal)
            .Select(static peer => $"{peer.PeerNode}@{Count(peer.LastSeq)}")
            .ToArray();
        return Pass(name, $"restore epoch {Count(summary.RestoreEpoch)}, last seq {Count(summary.LastSeq)}, max hlc {Count(summary.MaxHlc)}, peer cursors {(peers.Length == 0 ? "none" : string.Join(", ", peers))}");
    }

    private async ValueTask<MigrationCheck> InspectDeferredAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var name = $"pending_transactions:{databaseKey}";
        return await Live.ListDeferredOpsAsync(databaseKey, DeferredScanLimit, cancellationToken) switch
        {
            IReadOnlyList<DeferredOpInfo> { Count: 0 } => Pass(name, "no deferred changes"),
            IReadOnlyList<DeferredOpInfo> deferred => Fail(name, $"{Count(deferred.Count)}{(deferred.Count >= DeferredScanLimit ? " or more" : string.Empty)} deferred changes waiting; let replication settle first"),
            StorageFailure failure => Fail(name, failure.Detail),
        };
    }

    private async ValueTask<MigrationCheck> InspectBacklogAsync(CancellationToken cancellationToken) =>
        await Live.GetReplicationBacklogAsync(cancellationToken) switch
        {
            ReplicationBacklog backlog => backlog.RetryFailure is null && backlog.PendingDeleteFailure is null
                ? Pass("replication_backlog", BacklogDetail(backlog))
                : Fail("replication_backlog", $"{BacklogDetail(backlog)}; a retry or pending delete reports a failure"),
            StorageFailure failure => Fail("replication_backlog", failure.Detail),
        };

    private static string BacklogDetail(ReplicationBacklog backlog) =>
        $"parked {Count(backlog.Parked)}, dead letters {Count(backlog.DeadLetters)}, databases with backlog {Count(backlog.DatabasesWithBacklog)}, pending database deletes {Count(backlog.PendingDatabaseDeletes)}, stopped streams {Count(backlog.StoppedStreams)}";

    private async ValueTask<MigrationCheck> InspectOwnerAsync(InspectLayout layout, string[] present, CancellationToken cancellationToken)
    {
        const string name = "platform_owner";
        var project = await Live.GetDocumentAsync(PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.ProjectsCollection, PlatformMigrationLayout.ReservedProjectId, cancellationToken: cancellationToken);
        var owner = project switch
        {
            StoredDocument document => new InspectText(ReadString(document, "owner_id"), null),
            DocumentNotFound or CollectionNotFound => new InspectText(null, "the platform project record is missing"),
            EngineValidationFailure invalid => new InspectText(null, invalid.Message),
            StorageFailure failure => new InspectText(null, failure.Detail),
        };
        if (owner.Failure is { } ownerFailure)
        {
            return Fail(name, ownerFailure);
        }

        var ownerId = owner.Value;
        if (ownerId is not { Length: > 0 })
        {
            return Fail(name, "the platform project has no owner");
        }

        var usersDb = layout == InspectLayout.Split ? PlatformMigrationLayout.AuthDb : PlatformMigrationLayout.SystemDb;
        if (!present.Contains(usersDb, StringComparer.Ordinal))
        {
            return Fail(name, $"{usersDb} holding the owner account is missing");
        }

        var user = await Live.GetDocumentAsync(usersDb, PlatformMigrationLayout.UsersCollection, ownerId, cancellationToken: cancellationToken);
        return user switch
        {
            StoredDocument document when document.Data.TryGetValue("email_verified", out var verified) && verified.ValueKind == JsonValueKind.True =>
                Pass(name, $"the platform project owner exists in {usersDb}.{PlatformMigrationLayout.UsersCollection} with a verified email"),
            StoredDocument => Fail(name, $"the platform project owner in {usersDb}.{PlatformMigrationLayout.UsersCollection} has no verified email"),
            DocumentNotFound or CollectionNotFound => Fail(name, $"the platform project owner is missing from {usersDb}.{PlatformMigrationLayout.UsersCollection}"),
            EngineValidationFailure invalid => Fail(name, invalid.Message),
            StorageFailure failure => Fail(name, failure.Detail),
        };
    }

    private async ValueTask<IReadOnlyList<MigrationCheck>> InspectHandlesAsync(InspectLayout layout, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(PlatformMigrationLayout.ReservedProjectId, ServerJson.Options));
        var request = new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Limit: HandleScanLimit, IncludeTotal: false);
        var queried = await Live.QueryAsync(PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.DatabasesCollection, request, cancellationToken);
        var listed = queried switch
        {
            QueryResponse page => new InspectRows(page.Items, null),
            CollectionNotFound => new InspectRows([], null),
            EngineValidationFailure invalid => new InspectRows([], invalid.Message),
            StorageFailure failure => new InspectRows([], failure.Detail),
        };
        if (listed.Failure is { } listFailure)
        {
            return [Fail("platform_handles", listFailure)];
        }

        var rows = listed.Rows;
        var checks = new List<MigrationCheck>();
        foreach (var (label, id, handleName) in InspectHandles)
        {
            var checkName = $"platform_handle:{label}";
            var byId = await Live.GetDocumentAsync(PlatformMigrationLayout.SystemDb, PlatformMigrationLayout.DatabasesCollection, id, cancellationToken: cancellationToken);
            var handle = byId switch
            {
                StoredDocument document => new InspectMatch(string.Equals(ReadString(document, "project_id"), PlatformMigrationLayout.ReservedProjectId, StringComparison.Ordinal)
                    && string.Equals(ReadString(document, "name"), handleName, StringComparison.Ordinal) ? 1 : -1, null),
                DocumentNotFound or CollectionNotFound => new InspectMatch(0, null),
                EngineValidationFailure invalid => new InspectMatch(0, invalid.Message),
                StorageFailure storage => new InspectMatch(0, storage.Detail),
            };
            var idMatches = handle.Match;
            var readFailure = handle.Failure;
            if (readFailure is not null)
            {
                checks.Add(Fail(checkName, readFailure));
                continue;
            }

            var named = rows.Count(row => string.Equals(ReadString(row, "name"), handleName, StringComparison.Ordinal));
            var strays = rows.Count(row => string.Equals(ReadString(row, "name"), handleName, StringComparison.Ordinal) && !string.Equals(row.Id, id, StringComparison.Ordinal));
            var detail = $"{Count(named)} records named '{handleName}' in the platform project; reserved record {(idMatches switch { 1 => "present", -1 => "present with a different project or name", _ => "absent" })}";
            var expectedAbsent = layout == InspectLayout.Legacy && !string.Equals(label, "system", StringComparison.Ordinal);
            checks.Add((idMatches, strays, expectedAbsent) switch
            {
                (-1, _, _) => Fail(checkName, detail),
                (_, > 0, _) => Fail(checkName, $"{detail}; another record uses the reserved name"),
                (1, _, true) => Fail(checkName, $"{detail}; the legacy layout serves no such database"),
                (0, _, false) when !string.Equals(label, "system", StringComparison.Ordinal) => Pass(checkName, $"{detail}; created at the next split boot"),
                _ => Pass(checkName, detail),
            });
        }

        if (rows.Count >= HandleScanLimit)
        {
            checks.Add(Pass("platform_handles", $"scanned the first {Count(HandleScanLimit)} platform project database records"));
        }

        return checks;
    }

    private async ValueTask<ComparisonRead> InspectCollectionAsync(string databaseKey, string collection, CancellationToken cancellationToken)
    {
        var cursor = new DocumentCursor(Live, databaseKey, collection, _options.BatchSize);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;
        while (true)
        {
            var (document, failure) = Unpack(await cursor.NextAsync(cancellationToken));
            if (failure is not null)
            {
                return new StepFailure(failure);
            }

            if (document is null)
            {
                break;
            }

            count++;
            digest.AppendData(ContentHash(document));
        }

        return new CollectionComparison(collection, databaseKey, databaseKey, count, count, 0, 0, 0, [], Convert.ToHexStringLower(digest.GetHashAndReset()));
    }

    private static byte[] ContentHash(StoredDocument document)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", document.Id);
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            foreach (var key in document.Data.Keys.Order(StringComparer.Ordinal))
            {
                if (document.Data[key].ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                writer.WritePropertyName(key);
                WriteCanonical(writer, document.Data[key]);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return SHA256.HashData(buffer.WrittenSpan);
    }
}
