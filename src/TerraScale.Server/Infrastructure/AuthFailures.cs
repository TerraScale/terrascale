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

public sealed class AuthFailures(DocumentEngine engine, AuthLedger ledger, TimeProvider timeProvider) : IServerInitializer
{
    public const string Collection = "auth_failures";

    public const int Threshold = 10;

    public const int MaxDoublings = 16;

    public static readonly TimeSpan BaseDelay = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan MaxDelay = TimeSpan.FromHours(24);

    public static readonly TimeSpan Memory = TimeSpan.FromDays(30);

    private const string SystemDb = SystemStore.SystemDb;
    private const string UserIdField = "user_id";
    private const string NodeField = "node";
    private const string ExpiresAtField = "expires_at";
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
    private const int RecordedPerNode = Threshold + MaxDoublings;
    private const int MaxRowsPerAccount = 256;
    private const int PruneBatch = 200;
    private const int MaxPrunePages = 500;
    private const int HlcLogicalBits = 16;

    private static readonly string[] FailuresFields = ["login_failures", "mfa_failures"];

    private static readonly string[] ResetFields = ["login_reset_hlc", "mfa_reset_hlc"];

    private readonly SemaphoreSlim[] _stripes = [.. Enumerable.Range(0, 64).Select(static _ => new SemaphoreSlim(1, 1))];

    private sealed record Row(string Id, string Node, long[][] Failures, long[] Resets);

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
        var created = await engine.CreateCollectionAsync(SystemDb, Definition(), cancellationToken);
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

    public async ValueTask<FailureStateOutcome> RecordAsync(string userId, FailureScope scope, CancellationToken cancellationToken)
    {
        var stripe = Stripe(userId);
        await stripe.WaitAsync(cancellationToken);
        try
        {
            var rows = await ReadRowsAsync(userId, cancellationToken);
            return rows switch
            {
                IReadOnlyList<Row> current => await RecordAmongAsync(userId, scope, current, cancellationToken),
                SystemStorageError failure => failure,
            };
        }
        finally
        {
            stripe.Release();
        }
    }

    public async ValueTask<SystemStorageError?> ClearAsync(string userId, FailureScope scope, FailureState observed, CancellationToken cancellationToken)
    {
        if (observed.Active == 0)
        {
            return null;
        }

        var stripe = Stripe(userId);
        await stripe.WaitAsync(cancellationToken);
        try
        {
            var rows = await ReadRowsAsync(userId, cancellationToken);
            return rows switch
            {
                IReadOnlyList<Row> current => await WriteAsync(userId, Cleared(OwnRow(userId, current), scope), cancellationToken),
                SystemStorageError failure => failure,
            };
        }
        finally
        {
            stripe.Release();
        }
    }

    public async ValueTask<FailurePruneOutcome> PruneExpiredAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                Before(now),
                new FilterNode(FilterOperator.Or, Children: [Eq(NodeField, ledger.NodeId), Before(now - Memory)]),
            ]);
        var pruned = 0;
        for (var page = 0; page < MaxPrunePages; page++)
        {
            var found = await engine.QueryAsync(SystemDb, Collection, new QueryRequest(Where: filter, Limit: PruneBatch, IncludeTotal: false), cancellationToken);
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
            var outcome = await engine.DeleteDocumentAsync(SystemDb, Collection, doc.Id, cancellationToken);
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
        failures[index] = [.. Live(own.Failures[index], reset).Append(ledger.NextHlc()).TakeLast(RecordedPerNode)];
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
        var pending = rows.SelectMany(row => Live(row.Failures[index], marker)).DefaultIfEmpty(0L).Min();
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
        var failures = rows.SelectMany(row => Live(row.Failures[index], reset)).Order().ToArray();
        DateTimeOffset? retryAt = null;
        for (var rank = Threshold; rank <= failures.Length; rank++)
        {
            var until = WallTime(failures[rank - 1]).Add(LockoutDelay(rank));
            if (retryAt is not { } latest || until > latest)
            {
                retryAt = until;
            }
        }

        return new FailureState(failures.Length, retryAt is { } at && at > timeProvider.GetUtcNow() ? at : null);
    }

    private IEnumerable<long> Live(long[] failures, long reset)
    {
        var oldest = (timeProvider.GetUtcNow() - Memory).ToUnixTimeMilliseconds();
        return failures.Where(hlc => hlc > reset && (hlc >> HlcLogicalBits) > oldest);
    }

    private static DateTimeOffset WallTime(long hlc) => DateTimeOffset.FromUnixTimeMilliseconds(hlc >> HlcLogicalBits);

    private Row OwnRow(string userId, IReadOnlyList<Row> rows)
    {
        var id = RowId(userId);
        return rows.FirstOrDefault(row => row.Id == id) ?? new Row(id, ledger.NodeId, [[], []], [0L, 0L]);
    }

    private string RowId(string userId) =>
        "af_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(userId + "|" + ledger.NodeId)))[..40];

    private SemaphoreSlim Stripe(string userId) =>
        _stripes[(int)((uint)StringComparer.Ordinal.GetHashCode(userId) % (uint)_stripes.Length)];

    private async ValueTask<RowsOutcome> ReadRowsAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(SystemDb, Collection, new QueryRequest(Where: Eq(UserIdField, userId), Limit: MaxRowsPerAccount, IncludeTotal: false), cancellationToken);
        return found switch
        {
            QueryResponse response => response.Items.Select(Parse).ToArray(),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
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
            values[FailuresFields[i]] = row.Failures[i];
            values[ResetFields[i]] = row.Resets[i];
        }

        var written = await engine.UpsertDocumentAsync(SystemDb, Collection, row.Id, SystemDocuments.BuildJson(values), cancellationToken);
        return written switch
        {
            StoredDocument => null,
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static Row Parse(StoredDocument doc) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, NodeField),
            [.. FailuresFields.Select(field => ReadHlcs(doc, field))],
            [.. ResetFields.Select(field => SystemDocuments.ReadLong(doc, field))]);

    private static long[] ReadHlcs(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Array
            ? [.. element.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out _)).Select(static item => item.GetInt64())]
            : [];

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
