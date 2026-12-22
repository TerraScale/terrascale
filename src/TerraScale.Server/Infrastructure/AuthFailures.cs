using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public enum FailureScope
{
    Login,
    Mfa,
}

public readonly record struct FailureState(int Active, DateTimeOffset? RetryAt);

public readonly union FailureStateOutcome(FailureState, SystemStorageError);

public readonly union FailurePruneOutcome(int, SystemStorageError);

public sealed partial class AuthFailures(DocumentEngine engine, AuthLedger ledger, TimeProvider timeProvider) : IServerInitializer
{
    public const string Collection = "auth_failures";

    public const int Threshold = 10;

    public const int MaxDoublings = 16;

    public static readonly TimeSpan BaseDelay = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(24);

    public static readonly TimeSpan Memory = TimeSpan.FromDays(30);

    private static string AuthDb => PlatformStorage.AuthDb;
    private const string UserIdField = "user_id";
    private const string NodeField = "node";
    private const string ExpiresAtField = "expires_at";
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int RecordedPerNode = Threshold + MaxDoublings;
    private const int MaxRowsPerAccount = 256;
    private const int PruneBatch = 200;
    private const int MaxPrunePages = 500;

    private static readonly string[] FailuresFields = ["login_failures", "mfa_failures"];

    private static readonly string[] ResetFields = ["login_reset_hlc", "mfa_reset_hlc"];

    private readonly record struct Failure(long Hlc, long WallMs);

    private sealed record Row(string Id, string Node, Failure[][] Failures, long[] Resets);

    private readonly union RowsOutcome(IReadOnlyList<Row>, SystemStorageError);

    int IServerInitializer.Order => 6;

    public static TimeSpan LockoutDelay(long failures)
    {
        var exponent = Math.Clamp(failures - Threshold, 0, MaxDoublings);
        var seconds = BaseDelay.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxDelay.TotalSeconds));
    }

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(AuthDb, Definition(), cancellationToken);
        return created switch
        {
            CollectionDefinition => new StartupReady(),
            CollectionAlreadyExists => new StartupReady(),
            EngineValidationFailure v => new StartupFailed(nameof(AuthFailures), v.Message),
            StorageFailure s => new StartupFailed(nameof(AuthFailures), s.Detail),
        };
    }

    public async ValueTask<FailureStateOutcome> CheckAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(userId, cancellationToken);
        return rows switch
        {
            IReadOnlyList<Row> found => await EvaluateAsync(userId, scope, found, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private static readonly TimeSpan AbandonedPruneMargin = TimeSpan.FromDays(1);

    public async ValueTask<FailurePruneOutcome> PruneExpiredAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Before(now),
                new FilterNode(FilterOperator.Or, Children: [Eq(NodeField, ledger.NodeId), Before(now - AbandonedPruneMargin)]),
            ]);
        var pruned = 0;
        for (var page = 0; page < MaxPrunePages; page++)
        {
            var found = await engine.QueryAsync(AuthDb, Collection, new QueryRequest(Where: filter, Limit: PruneBatch, IncludeTotal: false), cancellationToken);
            var batch = found switch
            {
                QueryResponse response => await DeleteAllAsync(response.Items, cancellationToken),
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (batch is SystemStorageError failure)
            {
                return failure;
            }

            var count = batch is int deleted ? deleted : 0;
            pruned += count;
            if (found is not QueryResponse { Items.Count: PruneBatch })
            {
                break;
            }
        }

        return pruned;
    }

    private async ValueTask<FailurePruneOutcome> DeleteAllAsync(IReadOnlyList<StoredDocument> docs, CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var doc in docs)
        {
            var outcome = await engine.DeleteDocumentAsync(AuthDb, Collection, doc.Id, cancellationToken);
            SystemStorageError? failure = outcome switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } stop)
            {
                return stop;
            }

            deleted += outcome is DocumentDeleted ? 1 : 0;
        }

        return deleted;
    }

    internal async ValueTask<FailureStateOutcome> RecordInTurnAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(userId, cancellationToken);
        return rows switch
        {
            IReadOnlyList<Row> current => await RecordAmongAsync(userId, scope, current, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    internal async ValueTask<SystemStorageError?> ClearInTurnAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        var rows = await ReadRowsAsync(userId, cancellationToken);
        return rows switch
        {
            IReadOnlyList<Row> current => await WriteAsync(userId, Cleared(OwnRow(userId, current), scope), cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<FailureStateOutcome> RecordAmongAsync(string userId, FailureScope scope, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        var reset = await ResetHlcAsync(userId, scope, rows, cancellationToken);
        return reset switch
        {
            long hlc => await AppendAsync(userId, scope, rows, hlc, cancellationToken),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<FailureStateOutcome> AppendAsync(string userId, FailureScope scope, IReadOnlyList<Row> rows, long reset, CancellationToken cancellationToken)
    {
        var own = OwnRow(userId, rows);
        var index = (int)scope;
        var failures = own.Failures.ToArray();
        var recorded = new Failure(ledger.NextHlc(), timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        failures[index] = [.. Live(own.Failures[index], reset).Append(recorded).TakeLast(RecordedPerNode)];
        var updated = own with { Failures = failures };
        if (await WriteAsync(userId, updated, cancellationToken) is { } writeFailure)
        {
            return writeFailure;
        }

        return Decide(rows.Where(row => row.Id != updated.Id).Append(updated), scope, reset);
    }

    private Row Cleared(Row own, FailureScope scope)
    {
        var index = (int)scope;
        var failures = own.Failures.ToArray();
        var resets = own.Resets.ToArray();
        failures[index] = [];
        resets[index] = ledger.NextHlc();
        return own with { Failures = failures, Resets = resets };
    }

    private async ValueTask<FailureStateOutcome> EvaluateAsync(string userId, FailureScope scope, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        var reset = await ResetHlcAsync(userId, scope, rows, cancellationToken);
        return reset switch
        {
            long hlc => Decide(rows, scope, hlc),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<LedgerCutOutcome> ResetHlcAsync(string userId, FailureScope scope, IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        var index = (int)scope;
        var marker = rows.Select(row => row.Resets[index]).DefaultIfEmpty(0L).Max();
        var pending = rows.SelectMany(row => Live(row.Failures[index], marker)).Select(static failure => failure.Hlc).DefaultIfEmpty(0L).Min();
        if (scope != FailureScope.Login || pending == 0L)
        {
            return marker;
        }

        var cut = await ledger.LatestPasswordReplacementAsync(userId, pending, cancellationToken);
        return cut switch
        {
            long replaced => Math.Max(marker, replaced),
            SystemStorageError failure => failure,
        };
    }

    private FailureState Decide(IEnumerable<Row> rows, FailureScope scope, long reset)
    {
        var index = (int)scope;
        var failures = rows.SelectMany(row => Live(row.Failures[index], reset)).Select(static failure => failure.WallMs).Order().ToArray();
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return new FailureState(failures.Length, LockedUntilMs(failures) is { } until && until > now ? DateTimeOffset.FromUnixTimeMilliseconds(until) : null);
    }

    private IEnumerable<Failure> Live(Failure[] failures, long reset)
    {
        var oldest = (timeProvider.GetUtcNow() - Memory).ToUnixTimeMilliseconds();
        return failures.Where(failure => failure.Hlc > reset && failure.WallMs > oldest);
    }

    private Row OwnRow(string userId, IReadOnlyList<Row> rows)
    {
        var id = RowId(userId);
        return rows.FirstOrDefault(row => row.Id == id) ?? new Row(id, ledger.NodeId, [[], []], [0L, 0L]);
    }

    private string RowId(string userId) =>
        "af_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "|" + ledger.NodeId)))[..40];

    private async ValueTask<RowsOutcome> ReadRowsAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(AuthDb, Collection, new QueryRequest(Where: Eq(UserIdField, userId), Limit: MaxRowsPerAccount, IncludeTotal: false), cancellationToken);
        return found switch
        {
            QueryResponse { Items.Count: 0 } => Array.Empty<Row>(),
            QueryResponse response when response.Items.Count < MaxRowsPerAccount => response.Items.Select(Parse).ToArray(),
            QueryResponse response => await WithOwnRowAsync(userId, [.. response.Items.Select(Parse)], cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<RowsOutcome> WithOwnRowAsync(string userId, Row[] rows, CancellationToken cancellationToken)
    {
        if (rows.Length < MaxRowsPerAccount)
        {
            return rows;
        }

        var ownId = RowId(userId);
        if (rows.Any(row => row.Id == ownId))
        {
            return rows;
        }

        var own = await engine.GetDocumentAsync(AuthDb, Collection, ownId, cancellationToken: cancellationToken);
        return own switch
        {
            StoredDocument doc => (Row[])[.. rows, Parse(doc)],
            DocumentNotFound => rows,
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<SystemStorageError?> WriteAsync(string userId, Row row, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [UserIdField] = userId,
            [NodeField] = row.Node,
            [ExpiresAtField] = SystemDocuments.Timestamp(timeProvider.GetUtcNow().Add(Memory)),
        };
        for (var i = 0; i < FailuresFields.Length; i++)
        {
            values[FailuresFields[i]] = row.Failures[i].Select(static failure => new[] { failure.Hlc, failure.WallMs }).ToArray();
            values[ResetFields[i]] = row.Resets[i];
        }

        var written = await engine.UpsertDocumentAsync(AuthDb, Collection, row.Id, SystemDocuments.BuildJson(values), cancellationToken);
        SystemStorageError? failure = written switch
        {
            StoredDocument => null,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
        MarkRecorded(failure is null);
        return failure;
    }

    private static Row Parse(StoredDocument doc) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, NodeField),
            [.. FailuresFields.Select(field => ReadFailures(doc, field))],
            [.. ResetFields.Select(field => SystemDocuments.ReadLong(doc, field))]);

    private static Failure[] ReadFailures(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Array
            ? [.. element.EnumerateArray().Where(IsFailurePair).Select(static pair => new Failure(pair[0].GetInt64(), pair[1].GetInt64()))]
            : [];

    private static bool IsFailurePair(JsonElement item) =>
        item.ValueKind == JsonValueKind.Array
        && item.GetArrayLength() == 2
        && item[0].ValueKind == JsonValueKind.Number && item[0].TryGetInt64(out _)
        && item[1].ValueKind == JsonValueKind.Number && item[1].TryGetInt64(out _);

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition(UserIdField, FieldType.Text, Required: true),
            new FieldDefinition(NodeField, FieldType.Text, Required: true),
            new FieldDefinition(FailuresFields[0], FieldType.Json),
            new FieldDefinition(ResetFields[0], FieldType.Whole),
            new FieldDefinition(FailuresFields[1], FieldType.Json),
            new FieldDefinition(ResetFields[1], FieldType.Whole),
            new FieldDefinition(ExpiresAtField, FieldType.DateTime, Required: true),
        ],
        [
            new IndexDefinition("auth_failures_user", [UserIdField]),
            new IndexDefinition("auth_failures_expiry", [ExpiresAtField]),
        ]);

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static FilterNode Before(DateTimeOffset instant) =>
        new(FilterOperator.Lt, ExpiresAtField, SystemDocuments.ToElement(instant.UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture)));
}
