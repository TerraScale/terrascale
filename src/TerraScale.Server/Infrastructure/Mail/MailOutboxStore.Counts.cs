using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutboxStore
{
    private static readonly string[] CountedStatuses = [MailOutboxStatus.Pending, MailOutboxStatus.Retrying, MailOutboxStatus.Failed];

    private readonly Lock _countsGate = new();
    private MailOutboxCounts _cachedCounts;

    public MailOutboxCounts CachedCounts
    {
        get
        {
            lock (_countsGate)
            {
                return _cachedCounts;
            }
        }
    }

    public async ValueTask<MailOutboxCountsOutcome> GetCountsAsync(CancellationToken cancellationToken)
    {
        var aggregated = await engine.AggregateAsync(
            SystemStore.SystemDb,
            CollectionName,
            new AggregateRequest(
                Where: new FilterNode(FilterOperator.In, "status", JsonSerializer.SerializeToElement(CountedStatuses, ServerJson.Options)),
                GroupBy: ["status"],
                Metrics: [new AggregateMetric("count", AggregateFunction.Count)]),
            cancellationToken);
        return aggregated switch
        {
            AggregateResponse response => CacheCounts(ParseCounts(response)),
            CollectionNotFound => CacheCounts(new MailOutboxCounts(0, 0, 0)),
            EngineValidationFailure v => new MailOutboxStorageFailure(v.Message),
            StorageFailure s => new MailOutboxStorageFailure(s.Detail),
        };
    }

    private MailOutboxRecord OnInserted(StoredDocument document)
    {
        AdjustCounts(MailOutboxStatus.Pending, 1);
        return ToRecord(document);
    }

    private void AdjustCounts(string status, int delta)
    {
        lock (_countsGate)
        {
            _cachedCounts = status switch
            {
                MailOutboxStatus.Pending => _cachedCounts with { Pending = Math.Max(0, _cachedCounts.Pending + delta) },
                MailOutboxStatus.Retrying => _cachedCounts with { Retrying = Math.Max(0, _cachedCounts.Retrying + delta) },
                MailOutboxStatus.Failed => _cachedCounts with { Failed = Math.Max(0, _cachedCounts.Failed + delta) },
                _ => _cachedCounts,
            };
        }
    }

    private MailOutboxCounts CacheCounts(MailOutboxCounts counts)
    {
        lock (_countsGate)
        {
            _cachedCounts = counts;
        }

        return counts;
    }

    private static MailOutboxCounts ParseCounts(AggregateResponse response)
    {
        var pending = 0;
        var retrying = 0;
        var failed = 0;
        foreach (var row in response.Rows)
        {
            if (!row.TryGetValue("status", out var statusElement)
                || statusElement.ValueKind != JsonValueKind.String
                || statusElement.GetString() is not { Length: > 0 } status
                || !row.TryGetValue("count", out var countElement)
                || countElement.ValueKind != JsonValueKind.Number
                || !countElement.TryGetInt64(out var rawCount))
            {
                continue;
            }

            var count = (int)Math.Clamp(rawCount, 0L, int.MaxValue);
            if (string.Equals(status, MailOutboxStatus.Pending, StringComparison.Ordinal))
            {
                pending = count;
            }
            else if (string.Equals(status, MailOutboxStatus.Retrying, StringComparison.Ordinal))
            {
                retrying = count;
            }
            else if (string.Equals(status, MailOutboxStatus.Failed, StringComparison.Ordinal))
            {
                failed = count;
            }
        }

        return new MailOutboxCounts(pending, retrying, failed);
    }
}
