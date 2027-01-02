using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorStore
{
    private async Task<AppErrorLocalSummaryOutcome> ReadSummaryFromConnectionAsync(
        SqliteConnection conn, AppKey key, ErrorTrendWindow window, string? tenantId, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, MutablePartialIssue>(StringComparer.Ordinal);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT fingerprint, total_count, dropped_count, first_seen_ms, last_seen_ms,
                       first_release, last_release, releases_json, user_hll, tenant_hll,
                       last_type, last_title, last_culprit, last_level, last_source
                FROM app_error_counts
                WHERE project_id = @p AND app_name = @a;
                """;
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var fp = reader.GetString(0);
                var item = new MutablePartialIssue(fp)
                {
                    Count = reader.GetInt64(1),
                    DroppedCount = reader.GetInt64(2),
                    FirstSeenMs = reader.GetInt64(3),
                    LastSeenMs = reader.GetInt64(4),
                    FirstRelease = reader.GetString(5),
                    LastRelease = reader.GetString(6),
                    Type = reader.GetString(10),
                    Title = reader.GetString(11),
                    Culprit = reader.GetString(12),
                    Level = reader.GetString(13),
                    Source = reader.GetString(14),
                };
                item.AddReleasesFromJson(reader.GetString(7));
                if (!reader.IsDBNull(8))
                {
                    item.Users.MergeFrom((byte[])reader.GetValue(8));
                }

                if (!reader.IsDBNull(9))
                {
                    item.Tenants.MergeFrom((byte[])reader.GetValue(9));
                }

                map[fp] = item;
            }
        }

        var bucketTable = window.UseMinutes ? "app_error_minutes" : "app_error_hours";
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"""
                SELECT fingerprint, bucket_epoch, count
                FROM {bucketTable}
                WHERE project_id = @p AND app_name = @a AND bucket_epoch >= @from AND bucket_epoch < @to;
                """;
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@from", window.StartEpoch);
            cmd.Parameters.AddWithValue("@to", window.EndEpoch);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var fp = reader.GetString(0);
                if (map.TryGetValue(fp, out var item))
                {
                    var floored = window.Floor(reader.GetInt64(1));
                    item.Trend[floored] = item.Trend.GetValueOrDefault(floored) + reader.GetInt64(2);
                }
            }
        }

        var live = sink.SnapshotLive(key);
        for (var i = 0; i < live.Count; i++)
        {
            MergeLiveDelta(map, live[i], window);
        }

        var list = new List<AppErrorPartialIssue>(map.Count);
        foreach (var item in map.Values)
        {
            list.Add(item.ToPartial());
        }

        List<string>? matches = null;
        if (tenantId is not null)
        {
            matches = [];
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT fingerprint FROM app_error_events WHERE project_id = @p AND app_name = @a AND tenant_id = @t;";
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@t", tenantId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                matches.Add(reader.GetString(0));
            }
        }

        return new AppErrorLocalSummary(list, matches);
    }

    private async Task<AppErrorLocalDetailOutcome> ReadDetailFromConnectionAsync(
        SqliteConnection conn, AppKey key, string fingerprint, ErrorTrendWindow window, int limit, CancellationToken cancellationToken)
    {
        MutablePartialIssue? issue = null;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT total_count, dropped_count, first_seen_ms, last_seen_ms,
                       first_release, last_release, releases_json, user_hll, tenant_hll,
                       last_type, last_title, last_culprit, last_level, last_source
                FROM app_error_counts
                WHERE project_id = @p AND app_name = @a AND fingerprint = @f;
                """;
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@f", fingerprint);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                issue = new MutablePartialIssue(fingerprint)
                {
                    Count = reader.GetInt64(0),
                    DroppedCount = reader.GetInt64(1),
                    FirstSeenMs = reader.GetInt64(2),
                    LastSeenMs = reader.GetInt64(3),
                    FirstRelease = reader.GetString(4),
                    LastRelease = reader.GetString(5),
                    Type = reader.GetString(9),
                    Title = reader.GetString(10),
                    Culprit = reader.GetString(11),
                    Level = reader.GetString(12),
                    Source = reader.GetString(13),
                };
                issue.AddReleasesFromJson(reader.GetString(6));
                if (!reader.IsDBNull(7))
                {
                    issue.Users.MergeFrom((byte[])reader.GetValue(7));
                }

                if (!reader.IsDBNull(8))
                {
                    issue.Tenants.MergeFrom((byte[])reader.GetValue(8));
                }
            }
        }

        if (issue is not null)
        {
            var bucketTable = window.UseMinutes ? "app_error_minutes" : "app_error_hours";
            await using var bcmd = conn.CreateCommand();
            bcmd.CommandText =
                $"""
                SELECT bucket_epoch, count
                FROM {bucketTable}
                WHERE project_id = @p AND app_name = @a AND fingerprint = @f AND bucket_epoch >= @from AND bucket_epoch < @to;
                """;
            bcmd.Parameters.AddWithValue("@p", key.ProjectId);
            bcmd.Parameters.AddWithValue("@a", key.Name);
            bcmd.Parameters.AddWithValue("@f", fingerprint);
            bcmd.Parameters.AddWithValue("@from", window.StartEpoch);
            bcmd.Parameters.AddWithValue("@to", window.EndEpoch);
            await using var reader = await bcmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var floored = window.Floor(reader.GetInt64(0));
                issue.Trend[floored] = issue.Trend.GetValueOrDefault(floored) + reader.GetInt64(1);
            }
        }

        var live = sink.SnapshotLive(key, fingerprint);
        if (live.Count > 0)
        {
            var map = new Dictionary<string, MutablePartialIssue>(StringComparer.Ordinal);
            if (issue is not null)
            {
                map[fingerprint] = issue;
            }

            MergeLiveDelta(map, live[0], window);
            issue = map[fingerprint];
        }

        var events = new List<AppErrorEventDetail>(Math.Min(limit, 100));
        await using (var ecmd = conn.CreateCommand())
        {
            ecmd.CommandText =
                """
                SELECT event_id, occurred_at_ms, release, trigger, source, level, type, message,
                       method, route_path, status, error_code, tenant_id, user_hash, request_id, trace_id, payload_json
                FROM app_error_events
                WHERE project_id = @p AND app_name = @a AND fingerprint = @f
                ORDER BY occurred_at_ms DESC
                LIMIT @lim;
                """;
            ecmd.Parameters.AddWithValue("@p", key.ProjectId);
            ecmd.Parameters.AddWithValue("@a", key.Name);
            ecmd.Parameters.AddWithValue("@f", fingerprint);
            ecmd.Parameters.AddWithValue("@lim", Math.Clamp(limit, 1, 100));
            await using var reader = await ecmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var payload = JsonSerializer.Deserialize<StoredEventPayload>(PayloadCodec.DecodeStringOrRaw(reader.GetValue(16)), ServerJson.Options);
                events.Add(new AppErrorEventDetail(
                    EventId: reader.GetString(0),
                    IssueId: fingerprint,
                    Fingerprint: fingerprint,
                    App: key.Name,
                    Release: reader.GetString(2),
                    Trigger: reader.GetString(3),
                    Source: reader.GetString(4),
                    Level: reader.GetString(5),
                    Type: reader.GetString(6),
                    Message: reader.GetString(7),
                    Method: reader.GetString(8),
                    RoutePath: reader.GetString(9),
                    Status: reader.IsDBNull(10) ? null : reader.GetInt32(10),
                    ErrorCode: reader.IsDBNull(11) ? null : reader.GetString(11),
                    Stack: payload?.Stack,
                    Frames: payload?.Frames ?? [],
                    Logs: payload?.Logs ?? [],
                    HostCalls: payload?.HostCalls ?? [],
                    Tags: payload?.Tags ?? EmptyMap,
                    Extra: payload?.Extra ?? EmptyMap,
                    TenantId: reader.IsDBNull(12) ? null : reader.GetString(12),
                    UserHash: reader.IsDBNull(13) ? null : reader.GetString(13),
                    RequestId: reader.IsDBNull(14) ? null : reader.GetString(14),
                    TraceId: reader.IsDBNull(15) ? null : reader.GetString(15),
                    OccurredAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                    Node: config.Node,
                    Region: config.Region));
            }
        }

        return new AppErrorLocalDetail(issue?.ToPartial(), events);
    }

    private async Task<AppErrorLocalSpikeOutcome> ReadSpikeFromConnectionAsync(
        SqliteConnection conn, AppKey key, long recentSinceEpoch, long baselineSinceEpoch, long baselineEndEpoch, CancellationToken cancellationToken)
    {
        long recent = 0;
        long baseline = 0;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(SUM(count), 0) FROM app_error_minutes WHERE project_id = @p AND app_name = @a AND bucket_epoch >= @since;";
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@since", recentSinceEpoch);
            if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long r)
            {
                recent = r;
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(SUM(count), 0) FROM app_error_hours WHERE project_id = @p AND app_name = @a AND bucket_epoch >= @from AND bucket_epoch < @to;";
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@from", baselineSinceEpoch);
            cmd.Parameters.AddWithValue("@to", baselineEndEpoch);
            if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long b)
            {
                baseline = b;
            }
        }

        var live = sink.SnapshotLive(key);
        for (var i = 0; i < live.Count; i++)
        {
            foreach (var (ep, cnt) in live[i].MinuteCounts)
            {
                if (ep >= recentSinceEpoch)
                {
                    recent += cnt;
                }
            }
        }

        var baselineHours = Math.Max(1L, (baselineEndEpoch - baselineSinceEpoch) / ErrorTrendWindow.HourStep);
        return new AppErrorLocalSpike(recent, baseline, baselineHours);
    }

    private static void MergeLiveDelta(Dictionary<string, MutablePartialIssue> map, in AppErrorIssueDelta delta, ErrorTrendWindow window)
    {
        if (!map.TryGetValue(delta.Fingerprint, out var item))
        {
            item = new MutablePartialIssue(delta.Fingerprint);
            map[delta.Fingerprint] = item;
        }

        item.Count += delta.Count;
        item.DroppedCount += delta.DroppedCount;
        if (item.FirstSeenMs == 0 || (delta.FirstSeenMs > 0 && delta.FirstSeenMs < item.FirstSeenMs))
        {
            item.FirstSeenMs = delta.FirstSeenMs;
            if (item.FirstRelease.Length == 0)
            {
                item.FirstRelease = delta.FirstRelease;
            }
        }

        if (delta.LastSeenMs >= item.LastSeenMs)
        {
            item.LastSeenMs = delta.LastSeenMs;
            item.LastRelease = delta.LastRelease;
            item.Type = delta.Type;
            item.Title = delta.Title;
            item.Culprit = delta.Culprit;
            item.Level = delta.Level;
            item.Source = delta.Source;
        }

        for (var i = 0; i < delta.Releases.Count; i++)
        {
            item.AddRelease(delta.Releases[i]);
        }

        item.Users.MergeFrom(delta.UserSketch);
        item.Tenants.MergeFrom(delta.TenantSketch);

        var sourceBuckets = window.UseMinutes ? delta.MinuteCounts : delta.HourCounts;
        foreach (var (ep, cnt) in sourceBuckets)
        {
            if (ep >= window.StartEpoch && ep < window.EndEpoch)
            {
                var floored = window.Floor(ep);
                item.Trend[floored] = item.Trend.GetValueOrDefault(floored) + cnt;
            }
        }
    }

    private sealed class MutablePartialIssue(string fingerprint)
    {
        private readonly HashSet<string> _releases = new(StringComparer.Ordinal);
        public long Count { get; set; }
        public long DroppedCount { get; set; }
        public long FirstSeenMs { get; set; }
        public long LastSeenMs { get; set; }
        public string FirstRelease { get; set; } = string.Empty;
        public string LastRelease { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Culprit { get; set; } = string.Empty;
        public string Level { get; set; } = "error";
        public string Source { get; set; } = "auto";
        public ErrorDistinctSketch Users { get; } = new();
        public ErrorDistinctSketch Tenants { get; } = new();
        public Dictionary<long, long> Trend { get; } = [];

        public void AddRelease(string release)
        {
            if (!string.IsNullOrEmpty(release) && _releases.Count < 32)
            {
                _releases.Add(release);
            }
        }

        public void AddReleasesFromJson(string json)
        {
            try
            {
                var items = JsonSerializer.Deserialize<List<string>>(json, ServerJson.Options);
                if (items is not null)
                {
                    for (var i = 0; i < items.Count; i++)
                    {
                        AddRelease(items[i]);
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        public AppErrorPartialIssue ToPartial()
        {
            var trend = new List<AppErrorPartialBucket>(Trend.Count);
            foreach (var (ep, cnt) in Trend)
            {
                trend.Add(new AppErrorPartialBucket(ep, cnt));
            }

            trend.Sort(static (a, b) => a.BucketEpoch.CompareTo(b.BucketEpoch));
            var userBytes = Users.Encode();
            var tenantBytes = Tenants.Encode();
            return new AppErrorPartialIssue(
                fingerprint, Count, DroppedCount, FirstSeenMs, LastSeenMs,
                FirstRelease, LastRelease, _releases.ToArray(),
                userBytes.Length == 0 ? string.Empty : Convert.ToBase64String(userBytes),
                tenantBytes.Length == 0 ? string.Empty : Convert.ToBase64String(tenantBytes),
                Type, Title, Culprit, Level, Source, trend);
        }
    }
}
