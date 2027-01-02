using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Hosting;
using TerraScale.Server.Features.StorageMigration;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed partial class AppAnalyticsStore
{
    private bool _autoVacuumChecked;

    private async ValueTask EnsureIncrementalAutoVacuumAsync(SqliteConnection conn, CancellationToken ct)
    {
        if (_autoVacuumChecked)
        {
            return;
        }

        if (await SqliteVacuumGuard.TryConvertOrVacuumAsync(
            conn,
            DatabasePath,
            runEvenIfIncremental: false,
            restoreTempStoreMemory: false,
            ct).ConfigureAwait(false))
        {
            _autoVacuumChecked = true;
        }
    }

    private static async Task UpsertDayAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        AppAnalyticsDayDelta delta,
        CancellationToken ct)
    {
        var existingVisitors = new AppHyperLogLog(AppHyperLogLog.AppPrecision);
        var existingLcp = new AppVitalHistogram(AppVitalHistogram.LcpMaxValue);
        var existingInp = new AppVitalHistogram(AppVitalHistogram.InpMaxValue);
        var existingCls = new AppVitalHistogram(AppVitalHistogram.ClsMaxValue);

        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT visitor_hll, lcp_hist, inp_hist, cls_hist
                FROM app_analytics_daily
                WHERE day = @day AND project_id = @project AND app_name = @app;
                """;
            sel.Parameters.AddWithValue("@day", delta.Day);
            sel.Parameters.AddWithValue("@project", delta.Key.ProjectId);
            sel.Parameters.AddWithValue("@app", delta.Key.Name);
            await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var stmt = reader.Handle!;
                if (!reader.IsDBNull(0))
                {
                    existingVisitors.MergeEncoded(raw.sqlite3_column_blob(stmt, 0));
                }
                if (!reader.IsDBNull(1))
                {
                    existingLcp.MergeEncoded(raw.sqlite3_column_blob(stmt, 1));
                }
                if (!reader.IsDBNull(2))
                {
                    existingInp.MergeEncoded(raw.sqlite3_column_blob(stmt, 2));
                }
                if (!reader.IsDBNull(3))
                {
                    existingCls.MergeEncoded(raw.sqlite3_column_blob(stmt, 3));
                }
            }
        }

        existingVisitors.MergeFrom(delta.Totals.Visitors);
        existingLcp.MergeFrom(delta.Totals.Lcp);
        existingInp.MergeFrom(delta.Totals.Inp);
        existingCls.MergeFrom(delta.Totals.Cls);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO app_analytics_daily (
                day, project_id, app_name, page_views, visits, bounces, time_sum_ms, time_samples, events,
                visitor_hll, lcp_hist, inp_hist, cls_hist)
            VALUES (@day, @project, @app, @pv, @visits, @bounces, @timeSum, @timeSamples, @events, @hll, @lcp, @inp, @cls)
            ON CONFLICT(day, project_id, app_name) DO UPDATE SET
                page_views = page_views + excluded.page_views,
                visits = MAX(0, visits + excluded.visits),
                bounces = MAX(0, bounces + excluded.bounces),
                time_sum_ms = time_sum_ms + excluded.time_sum_ms,
                time_samples = time_samples + excluded.time_samples,
                events = events + excluded.events,
                visitor_hll = excluded.visitor_hll,
                lcp_hist = excluded.lcp_hist,
                inp_hist = excluded.inp_hist,
                cls_hist = excluded.cls_hist;
            """;
        cmd.Parameters.AddWithValue("@day", delta.Day);
        cmd.Parameters.AddWithValue("@project", delta.Key.ProjectId);
        cmd.Parameters.AddWithValue("@app", delta.Key.Name);
        cmd.Parameters.AddWithValue("@pv", delta.Totals.PageViews);
        cmd.Parameters.AddWithValue("@visits", delta.Totals.Visits);
        cmd.Parameters.AddWithValue("@bounces", delta.Totals.Bounces);
        cmd.Parameters.AddWithValue("@timeSum", delta.Totals.TimeSumMs);
        cmd.Parameters.AddWithValue("@timeSamples", delta.Totals.TimeSamples);
        cmd.Parameters.AddWithValue("@events", delta.Totals.Events);
        cmd.Parameters.AddWithValue("@hll", existingVisitors.Encode());
        cmd.Parameters.AddWithValue("@lcp", existingLcp.EncodeSparse());
        cmd.Parameters.AddWithValue("@inp", existingInp.EncodeSparse());
        cmd.Parameters.AddWithValue("@cls", existingCls.EncodeSparse());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertDimAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string day,
        AppKey key,
        AppAnalyticsDimKey dimKey,
        AppAnalyticsLocalDimBucket bucket,
        CancellationToken ct)
    {
        var merged = new AppHyperLogLog(AppHyperLogLog.DimPrecision);
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT visitor_hll FROM app_analytics_dims
                WHERE day = @day AND project_id = @project AND app_name = @app AND dim_kind = @kind AND dim_key = @key;
                """;
            sel.Parameters.AddWithValue("@day", day);
            sel.Parameters.AddWithValue("@project", key.ProjectId);
            sel.Parameters.AddWithValue("@app", key.Name);
            sel.Parameters.AddWithValue("@kind", dimKey.Kind);
            sel.Parameters.AddWithValue("@key", dimKey.Key);
            await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0))
            {
                merged.MergeEncoded(raw.sqlite3_column_blob(reader.Handle!, 0));
            }
        }

        merged.MergeFrom(bucket.Visitors);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO app_analytics_dims (
                day, project_id, app_name, dim_kind, dim_key, count, visits, time_sum_ms, time_samples, visitor_hll)
            VALUES (@day, @project, @app, @kind, @key, @count, @visits, @timeSum, @timeSamples, @hll)
            ON CONFLICT(day, project_id, app_name, dim_kind, dim_key) DO UPDATE SET
                count = count + excluded.count,
                visits = visits + excluded.visits,
                time_sum_ms = time_sum_ms + excluded.time_sum_ms,
                time_samples = time_samples + excluded.time_samples,
                visitor_hll = excluded.visitor_hll;
            """;
        cmd.Parameters.AddWithValue("@day", day);
        cmd.Parameters.AddWithValue("@project", key.ProjectId);
        cmd.Parameters.AddWithValue("@app", key.Name);
        cmd.Parameters.AddWithValue("@kind", dimKey.Kind);
        cmd.Parameters.AddWithValue("@key", dimKey.Key);
        cmd.Parameters.AddWithValue("@count", bucket.Count);
        cmd.Parameters.AddWithValue("@visits", bucket.Visits);
        cmd.Parameters.AddWithValue("@timeSum", bucket.TimeSumMs);
        cmd.Parameters.AddWithValue("@timeSamples", bucket.TimeSamples);
        cmd.Parameters.AddWithValue("@hll", merged.Encode());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertEventAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string day,
        AppKey key,
        string eventName,
        AppAnalyticsLocalEventBucket bucket,
        CancellationToken ct)
    {
        var merged = new AppHyperLogLog(AppHyperLogLog.DimPrecision);
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT visitor_hll FROM app_analytics_events
                WHERE day = @day AND project_id = @project AND app_name = @app AND event_name = @name;
                """;
            sel.Parameters.AddWithValue("@day", day);
            sel.Parameters.AddWithValue("@project", key.ProjectId);
            sel.Parameters.AddWithValue("@app", key.Name);
            sel.Parameters.AddWithValue("@name", eventName);
            await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && !reader.IsDBNull(0))
            {
                merged.MergeEncoded(raw.sqlite3_column_blob(reader.Handle!, 0));
            }
        }

        merged.MergeFrom(bucket.Visitors);

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO app_analytics_events (day, project_id, app_name, event_name, count, visitor_hll)
            VALUES (@day, @project, @app, @name, @count, @hll)
            ON CONFLICT(day, project_id, app_name, event_name) DO UPDATE SET
                count = count + excluded.count,
                visitor_hll = excluded.visitor_hll;
            """;
        cmd.Parameters.AddWithValue("@day", day);
        cmd.Parameters.AddWithValue("@project", key.ProjectId);
        cmd.Parameters.AddWithValue("@app", key.Name);
        cmd.Parameters.AddWithValue("@name", eventName);
        cmd.Parameters.AddWithValue("@count", bucket.Count);
        cmd.Parameters.AddWithValue("@hll", merged.Encode());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertEventPropAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string day,
        AppKey key,
        string eventName,
        string propKey,
        string propValue,
        long count,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO app_analytics_event_props (day, project_id, app_name, event_name, prop_key, prop_value, count)
            VALUES (@day, @project, @app, @name, @pk, @pv, @count)
            ON CONFLICT(day, project_id, app_name, event_name, prop_key, prop_value) DO UPDATE SET
                count = count + excluded.count;
            """;
        cmd.Parameters.AddWithValue("@day", day);
        cmd.Parameters.AddWithValue("@project", key.ProjectId);
        cmd.Parameters.AddWithValue("@app", key.Name);
        cmd.Parameters.AddWithValue("@name", eventName);
        cmd.Parameters.AddWithValue("@pk", propKey);
        cmd.Parameters.AddWithValue("@pv", propValue);
        cmd.Parameters.AddWithValue("@count", count);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static string SchemaSql() =>
        """
        PRAGMA auto_vacuum = INCREMENTAL;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA wal_autocheckpoint = 0;

        CREATE TABLE IF NOT EXISTS app_analytics_daily (
            day TEXT NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            page_views INTEGER NOT NULL DEFAULT 0,
            visits INTEGER NOT NULL DEFAULT 0,
            bounces INTEGER NOT NULL DEFAULT 0,
            time_sum_ms INTEGER NOT NULL DEFAULT 0,
            time_samples INTEGER NOT NULL DEFAULT 0,
            events INTEGER NOT NULL DEFAULT 0,
            visitor_hll BLOB NOT NULL,
            lcp_hist BLOB NOT NULL,
            inp_hist BLOB NOT NULL,
            cls_hist BLOB NOT NULL,
            PRIMARY KEY (day, project_id, app_name)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_analytics_daily_app ON app_analytics_daily (project_id, app_name, day);

        CREATE TABLE IF NOT EXISTS app_analytics_dims (
            day TEXT NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            dim_kind TEXT NOT NULL,
            dim_key TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0,
            visits INTEGER NOT NULL DEFAULT 0,
            time_sum_ms INTEGER NOT NULL DEFAULT 0,
            time_samples INTEGER NOT NULL DEFAULT 0,
            visitor_hll BLOB NOT NULL,
            PRIMARY KEY (day, project_id, app_name, dim_kind, dim_key)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_analytics_dims_app ON app_analytics_dims (project_id, app_name, day, dim_kind);

        CREATE TABLE IF NOT EXISTS app_analytics_events (
            day TEXT NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            event_name TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0,
            visitor_hll BLOB NOT NULL,
            PRIMARY KEY (day, project_id, app_name, event_name)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_analytics_events_app ON app_analytics_events (project_id, app_name, day);

        CREATE TABLE IF NOT EXISTS app_analytics_event_props (
            day TEXT NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            event_name TEXT NOT NULL,
            prop_key TEXT NOT NULL,
            prop_value TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (day, project_id, app_name, event_name, prop_key, prop_value)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_analytics_event_props_app ON app_analytics_event_props (project_id, app_name, day, event_name);
        """;
}
