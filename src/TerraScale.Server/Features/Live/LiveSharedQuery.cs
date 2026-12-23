using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine.Live;

namespace TerraScale.Server.Features.Live;

public sealed record LiveQueryState(long Version, LiveQueryItemOutcome Outcome, int Rows, long EstimatedBytes);

public sealed class LiveSharedQuery
{
    private const int MaxCachedDeltas = 8;
    private const int RowOverheadBytes = 96;
    private const int FieldOverheadBytes = 4;

    private readonly Lock _deltaLock = new();
    private readonly Dictionary<long, LiveQueryDelta?> _deltas = [];
    private long _deltaTarget = -1;

    public LiveSharedQuery(string key, LiveQuerySpec spec)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(spec);
        Key = key;
        Spec = spec;
        Dependencies = new HashSet<string>(StringComparer.Ordinal) { spec.Collection };
        ReplicatedDependencies = new HashSet<string>(StringComparer.Ordinal) { spec.Collection };
    }

    public string Key { get; }

    public LiveQuerySpec Spec { get; }

    public HashSet<string> Dependencies { get; set; }

    public HashSet<string> ReplicatedDependencies { get; set; }

    public bool DependenciesResolved { get; set; }

    public bool Dirty { get; set; }

    public long DirtySeq { get; set; }

    public long MinDirtySeq { get; set; }

    public long DirtyOrder { get; set; }

    public long ChangedSeq { get; set; }

    public LiveWatermark? CurrentThrough { get; set; }

    public LiveBasis? Basis { get; set; }

    public double CostMs { get; private set; }

    public double EvaluationMs { get; private set; }

    public double LastEvaluationMs { get; private set; }

    public double PriorEvaluationMs { get; private set; }

    public double SteadyMs => Math.Min(EvaluationMs, Math.Min(LastEvaluationMs, PriorEvaluationMs));

    public long NextDue { get; set; }

    public bool Deferred { get; set; }

    public bool Failing { get; set; }

    public TimeSpan Backoff { get; set; }

    public long RetryAt { get; set; }

    public string? CapScope { get; set; }

    public long RetainedBytes => Latest?.EstimatedBytes ?? 0;

    public bool StickyFailure => Latest is { Outcome: LiveQueryError { Retryable: false } };

    public int Subscribers { get; set; }

    public long Version { get; private set; }

    public LiveQueryState? Latest { get; private set; }

    public void Sample(double cost, double weight, bool evaluated)
    {
        CostMs = Average(CostMs, cost, weight);
        if (!evaluated)
        {
            return;
        }

        EvaluationMs = Average(EvaluationMs, cost, weight);
        PriorEvaluationMs = LastEvaluationMs;
        LastEvaluationMs = cost;
    }

    private static double Average(double current, double sample, double weight) =>
        current == 0 ? sample : (weight * sample) + ((1 - weight) * current);

    public bool Matches(LiveQueryItemOutcome outcome) => Latest is { } current && SameOutcome(current.Outcome, outcome);

    public void Replace(LiveQueryItemOutcome outcome, int rows, long bytes)
    {
        Version++;
        Latest = new LiveQueryState(Version, outcome, rows, bytes);
    }

    public static (int Rows, long Bytes) Measure(LiveQueryItemOutcome outcome) => outcome switch
    {
        LiveQuerySnapshot snapshot => MeasureSnapshot(snapshot),
        LiveQueryError => (0, 0L),
    };

    public LiveQueryDelta? DeltaFrom(LiveQueryState? previous, LiveQuerySnapshot? previousSnapshot, LiveQueryState target, LiveQuerySnapshot next)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(next);
        if (previous is null || previousSnapshot is null)
        {
            return LiveOrderDiffer.ComputeDelta(null, next);
        }

        lock (_deltaLock)
        {
            if (_deltaTarget != target.Version)
            {
                _deltas.Clear();
                _deltaTarget = target.Version;
            }

            if (_deltas.TryGetValue(previous.Version, out var cached))
            {
                return cached;
            }

            var delta = LiveOrderDiffer.ComputeDelta(previousSnapshot, next);
            if (_deltas.Count >= MaxCachedDeltas)
            {
                _deltas.Clear();
            }

            _deltas[previous.Version] = delta;
            return delta;
        }
    }

    private static bool SameOutcome(LiveQueryItemOutcome current, LiveQueryItemOutcome next) => current switch
    {
        LiveQuerySnapshot before => next switch
        {
            LiveQuerySnapshot after => string.Equals(before.Digest, after.Digest, StringComparison.Ordinal),
            LiveQueryError => false,
        },
        LiveQueryError before => next switch
        {
            LiveQuerySnapshot => false,
            LiveQueryError after => string.Equals(before.Code, after.Code, StringComparison.Ordinal)
                && string.Equals(before.Message, after.Message, StringComparison.Ordinal)
                && before.Retryable == after.Retryable,
        },
    };

    private static (int Rows, long Bytes) MeasureSnapshot(LiveQuerySnapshot snapshot)
    {
        long bytes = snapshot.Digest.Length;
        for (var i = 0; i < snapshot.Rows.Count; i++)
        {
            var row = snapshot.Rows[i];
            bytes += RowOverheadBytes + row.Id.Length + row.Hash.Length + (row.DataBytes ?? FieldsBytes(row.Data));
        }

        if (snapshot.AggregateRows is { } aggregates)
        {
            for (var i = 0; i < aggregates.Count; i++)
            {
                bytes += RowOverheadBytes + FieldsBytes(aggregates[i]);
            }
        }

        return (snapshot.Rows.Count + (snapshot.AggregateRows?.Count ?? 0), bytes);
    }

    private static long FieldsBytes(IReadOnlyDictionary<string, JsonElement> fields)
    {
        long bytes = 0;
        foreach (var (key, value) in fields)
        {
            bytes += FieldOverheadBytes + key.Length + (value.ValueKind == JsonValueKind.Undefined ? 0 : JsonMarshal.GetRawUtf8Value(value).Length);
        }

        return bytes;
    }
}
