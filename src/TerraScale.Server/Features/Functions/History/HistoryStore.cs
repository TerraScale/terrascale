using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Functions.History;

public sealed class HistoryStore(ServerConfig server, TimeProvider time) : IAsyncDisposable
{
    public const string FileName = "_functions_history.db";
    public const int MaxLogLinesPerRead = 500;
    public const int MaxInvocationsPerProject = 10_000;
    public const int MaxLogsPerProject = 50_000;
    public const int MaxIssuesPerProject = 1_000;
    public const long DefaultMaxDatabaseBytes = 256L * 1024 * 1024;
    public const string MaxDatabaseMibVariable = "TS_FUNCTIONS_HISTORY_MAX_MIB";
    private const int TrimEveryAppends = 50;

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly long maxDatabaseBytes = ReadMaxDatabaseBytes();
    private SqliteConnection? connection;
    private int appendsSinceTrim;

    public string DatabasePath => Path.Combine(server.DataDirectory, FileName);

    public long MaxDatabaseBytes => maxDatabaseBytes;

    public long DatabaseSizeBytes()
    {
        try
        {
            long total = 0;
            foreach (var path in new[] { DatabasePath, DatabasePath + "-wal" })
            {
                if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                }
            }

            return total;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long ReadMaxDatabaseBytes() =>
        long.TryParse(Environment.GetEnvironmentVariable(MaxDatabaseMibVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && mib >= 8
            ? Math.Min(mib, 4096) * 1024L * 1024
            : DefaultMaxDatabaseBytes;

    public async ValueTask AppendAsync(IReadOnlyList<HistoryEntry> entries, IReadOnlyList<HistoryEntry> countedOnly, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var conn = await OpenAsync(cancellationToken);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
            foreach (var entry in entries)
            {
                await InsertAsync(conn, tx, entry, cancellationToken);
            }

            foreach (var entry in entries.Concat(countedOnly))
            {
                await CountAsync(conn, tx, entry, cancellationToken);
                await LastRunAsync(conn, tx, entry, cancellationToken);
                if (entry.IssueKey is { } issue && entry.Detail.Error is { } error)
                {
                    await IssueAsync(conn, tx, entry.ProjectId, entry.Detail, issue, error, cancellationToken);
                }
            }

            await tx.CommitAsync(cancellationToken);
            if (++appendsSinceTrim >= TrimEveryAppends || DatabaseSizeBytes() > maxDatabaseBytes)
            {
                appendsSinceTrim = 0;
                await TrimLockedAsync(conn, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async ValueTask InsertAsync(SqliteConnection conn, SqliteTransaction tx, HistoryEntry entry, CancellationToken cancellationToken)
    {
        var detail = entry.Detail;
        await using (var command = conn.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                INSERT OR REPLACE INTO invocations (id, project_id, function, handler, version_number, environment, trigger, status, started_ms, retain_until_ms, detail)
                VALUES (@id, @project, @function, @handler, @version, @environment, @trigger, @status, @started, @retain, @detail);
                """;
            command.Parameters.AddWithValue("@id", detail.Id);
            command.Parameters.AddWithValue("@project", entry.ProjectId);
            command.Parameters.AddWithValue("@function", detail.Function);
            command.Parameters.AddWithValue("@handler", detail.Handler);
            command.Parameters.AddWithValue("@version", detail.Version.Number);
            command.Parameters.AddWithValue("@environment", detail.Environment);
            command.Parameters.AddWithValue("@trigger", detail.Trigger);
            command.Parameters.AddWithValue("@status", detail.Status);
            command.Parameters.AddWithValue("@started", detail.StartedAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@retain", entry.RetainUntil.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@detail", JsonSerializer.Serialize(detail with { Logs = [] }, HistoryRetention.Json));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var line in detail.Logs)
        {
            await using var command = conn.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO logs (invocation_id, project_id, function, handler, version_number, at_ms, retain_until_ms, line)
                VALUES (@id, @project, @function, @handler, @version, @at, @retain, @line);
                """;
            command.Parameters.AddWithValue("@id", detail.Id);
            command.Parameters.AddWithValue("@project", entry.ProjectId);
            command.Parameters.AddWithValue("@function", detail.Function);
            command.Parameters.AddWithValue("@handler", detail.Handler);
            command.Parameters.AddWithValue("@version", detail.Version.Number);
            command.Parameters.AddWithValue("@at", line.At.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@retain", entry.RetainUntil.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@line", JsonSerializer.Serialize(line, HistoryRetention.Json));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async ValueTask CountAsync(SqliteConnection conn, SqliteTransaction tx, HistoryEntry entry, CancellationToken cancellationToken)
    {
        var detail = entry.Detail;
        var minute = detail.StartedAt.ToUnixTimeMilliseconds() / 60_000 * 60_000;
        var bucket = HistoryRetention.LatencyBucket(detail.WallMs);
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            INSERT INTO call_counts (project_id, function, minute_ms, environment, handler, version_number, trigger, invocations, errors, cpu_ms, hist)
            VALUES (@project, @function, @minute, @environment, @handler, @version, @trigger, 1, @error, @cpu, json_set('[0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0]', '$[{bucket}]', 1))
            ON CONFLICT(project_id, function, minute_ms, environment, handler, version_number, trigger) DO UPDATE SET
                invocations = invocations + 1,
                errors = errors + excluded.errors,
                cpu_ms = cpu_ms + excluded.cpu_ms,
                hist = json_set(hist, '$[{bucket}]', json_extract(hist, '$[{bucket}]') + 1);
            """;
        command.Parameters.AddWithValue("@project", entry.ProjectId);
        command.Parameters.AddWithValue("@function", detail.Function);
        command.Parameters.AddWithValue("@minute", minute);
        command.Parameters.AddWithValue("@environment", detail.Environment);
        command.Parameters.AddWithValue("@handler", detail.Handler);
        command.Parameters.AddWithValue("@version", detail.Version.Number);
        command.Parameters.AddWithValue("@trigger", detail.Trigger);
        command.Parameters.AddWithValue("@error", IsError(detail.Status) ? 1 : 0);
        command.Parameters.AddWithValue("@cpu", detail.CpuMs);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask LastRunAsync(SqliteConnection conn, SqliteTransaction tx, HistoryEntry entry, CancellationToken cancellationToken)
    {
        var detail = entry.Detail;
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO last_runs (project_id, function, environment, handler, started_ms, status)
            VALUES (@project, @function, @environment, @handler, @started, @status)
            ON CONFLICT(project_id, function, environment, handler) DO UPDATE SET started_ms = excluded.started_ms, status = excluded.status
            WHERE excluded.started_ms >= started_ms;
            """;
        command.Parameters.AddWithValue("@project", entry.ProjectId);
        command.Parameters.AddWithValue("@function", detail.Function);
        command.Parameters.AddWithValue("@environment", detail.Environment);
        command.Parameters.AddWithValue("@handler", detail.Handler);
        command.Parameters.AddWithValue("@started", detail.StartedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@status", detail.Status);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async ValueTask IssueAsync(SqliteConnection conn, SqliteTransaction tx, string projectId, InvocationDetail detail, string key, InvocationError error, CancellationToken cancellationToken)
    {
        var top = error.Frames.FirstOrDefault(static frame => frame.IsUserCode) is { } frame ? new IssueFrame(frame.Function, frame.File, frame.Line) : null;
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO issues (project_id, function, issue_key, type, message, top_frame, first_ms, last_ms, count, versions)
            VALUES (@project, @function, @key, @type, @message, @top, @at, @at, 1, json_array(@version))
            ON CONFLICT(project_id, function, issue_key) DO UPDATE SET
                message = excluded.message,
                first_ms = MIN(first_ms, excluded.first_ms),
                last_ms = MAX(last_ms, excluded.last_ms),
                count = count + 1,
                versions = CASE WHEN EXISTS (SELECT 1 FROM json_each(versions) WHERE value = @version) THEN versions ELSE json_insert(versions, '$[#]', @version) END;
            """;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@function", detail.Function);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@type", error.Type);
        command.Parameters.AddWithValue("@message", error.Message.Length > 500 ? error.Message[..500] : error.Message);
        command.Parameters.AddWithValue("@top", top is null ? DBNull.Value : JsonSerializer.Serialize(top, HistoryRetention.Json));
        command.Parameters.AddWithValue("@at", detail.StartedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("@version", detail.Version.Number);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static bool IsError(string status) => status is "failed" or "limit_exceeded";

    public async ValueTask<IReadOnlyList<InvocationSummary>> ListAsync(string projectId, string function, HistoryFilter filter, DateTimeOffset? before, string? beforeId, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            var where = new List<string> { "project_id = @project", "function = @function", "retain_until_ms > @now" };
            command.Parameters.AddWithValue("@project", projectId);
            command.Parameters.AddWithValue("@function", function);
            command.Parameters.AddWithValue("@now", time.GetUtcNow().ToUnixTimeMilliseconds());
            Add(where, command, "status", filter.Status);
            Add(where, command, "trigger", filter.Trigger);
            Add(where, command, "handler", filter.Handler);
            Add(where, command, "environment", filter.Environment);
            if (filter.Version is { } version)
            {
                where.Add("version_number = @version");
                command.Parameters.AddWithValue("@version", version);
            }

            if (filter.From is { } from)
            {
                where.Add("started_ms >= @from");
                command.Parameters.AddWithValue("@from", from.ToUnixTimeMilliseconds());
            }

            if (filter.To is { } to)
            {
                where.Add("started_ms <= @to");
                command.Parameters.AddWithValue("@to", to.ToUnixTimeMilliseconds());
            }

            if (before is { } cursor)
            {
                where.Add("(started_ms < @before OR (started_ms = @before AND id < @beforeId))");
                command.Parameters.AddWithValue("@before", cursor.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("@beforeId", beforeId ?? string.Empty);
            }

            command.CommandText = $"SELECT detail FROM invocations WHERE {string.Join(" AND ", where)} ORDER BY started_ms DESC, id DESC LIMIT @limit;";
            command.Parameters.AddWithValue("@limit", limit);
            var items = new List<InvocationSummary>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (JsonSerializer.Deserialize<InvocationDetail>(reader.GetString(0), HistoryRetention.Json) is { } detail)
                {
                    items.Add(Summary(detail));
                }
            }

            return (IReadOnlyList<InvocationSummary>)items;
        }, cancellationToken);
    }

    private static void Add(List<string> where, SqliteCommand command, string column, string? value)
    {
        if (value is { Length: > 0 })
        {
            where.Add($"{column} = @{column}");
            command.Parameters.AddWithValue("@" + column, value);
        }
    }

    public static InvocationSummary Summary(InvocationDetail detail) => new(
        detail.Id, detail.Function, detail.Handler, detail.Version, detail.Environment, detail.Trigger, detail.DeliveryId, detail.Attempt,
        detail.Status, detail.StartedAt, detail.WallMs, detail.CpuMs, detail.PeakMemoryBytes, detail.HostCalls, detail.ErrorMessage);

    public async ValueTask<InvocationDetail?> GetAsync(string projectId, string function, string id, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            InvocationDetail? detail;
            await using (var command = conn.CreateCommand())
            {
                command.CommandText = "SELECT detail FROM invocations WHERE id = @id AND project_id = @project AND function = @function AND retain_until_ms > @now;";
                command.Parameters.AddWithValue("@id", id);
                command.Parameters.AddWithValue("@project", projectId);
                command.Parameters.AddWithValue("@function", function);
                command.Parameters.AddWithValue("@now", time.GetUtcNow().ToUnixTimeMilliseconds());
                detail = await command.ExecuteScalarAsync(cancellationToken) is string json
                    ? JsonSerializer.Deserialize<InvocationDetail>(json, HistoryRetention.Json)
                    : null;
            }

            if (detail is null)
            {
                return null;
            }

            var lines = new List<LogLine>();
            await using (var command = conn.CreateCommand())
            {
                command.CommandText = "SELECT line FROM logs WHERE invocation_id = @id ORDER BY seq;";
                command.Parameters.AddWithValue("@id", id);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (JsonSerializer.Deserialize<LogLine>(reader.GetString(0), HistoryRetention.Json) is { } line)
                    {
                        lines.Add(line);
                    }
                }
            }

            return detail with { Logs = lines };
        }, cancellationToken);

    public async ValueTask<HistoryLogPage> LogsAsync(string projectId, string function, long? afterSeq, DateTimeOffset? since, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            if (afterSeq is null)
            {
                command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM logs;";
                var through = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L, CultureInfo.InvariantCulture);
                if (since is null)
                {
                    return new HistoryLogPage(server.Node, through, []);
                }

                command.CommandText = "SELECT COALESCE(MIN(seq) - 1, @through) FROM logs WHERE at_ms >= @since;";
                command.Parameters.AddWithValue("@since", since.Value.ToUnixTimeMilliseconds());
                command.Parameters.AddWithValue("@through", through);
                afterSeq = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? through, CultureInfo.InvariantCulture);
                command.Parameters.Clear();
            }

            command.CommandText = "SELECT seq, invocation_id, handler, version_number, line FROM logs WHERE seq > @after AND project_id = @project AND function = @function ORDER BY seq LIMIT @limit;";
            command.Parameters.AddWithValue("@after", afterSeq.Value);
            command.Parameters.AddWithValue("@project", projectId);
            command.Parameters.AddWithValue("@function", function);
            command.Parameters.AddWithValue("@limit", MaxLogLinesPerRead);
            var lines = new List<HistoryLogLine>();
            var last = afterSeq.Value;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    last = reader.GetInt64(0);
                    if (JsonSerializer.Deserialize<LogLine>(reader.GetString(4), HistoryRetention.Json) is { } line)
                    {
                        lines.Add(new HistoryLogLine(last, reader.GetString(1), reader.GetString(2), reader.GetInt32(3), line));
                    }
                }
            }

            if (lines.Count < MaxLogLinesPerRead)
            {
                command.Parameters.Clear();
                command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM logs;";
                last = Math.Max(last, Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken) ?? 0L, CultureInfo.InvariantCulture));
            }

            return new HistoryLogPage(server.Node, last, lines);
        }, cancellationToken);

    public async ValueTask<IReadOnlyList<HistoryCountRow>> CountsAsync(string projectId, string function, DateTimeOffset since, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            command.CommandText = "SELECT minute_ms, handler, version_number, trigger, invocations, errors, cpu_ms, hist, environment FROM call_counts WHERE project_id = @project AND function = @function AND minute_ms >= @since;";
            command.Parameters.AddWithValue("@project", projectId);
            command.Parameters.AddWithValue("@function", function);
            command.Parameters.AddWithValue("@since", since.ToUnixTimeMilliseconds() / 60_000 * 60_000);
            var rows = new List<HistoryCountRow>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new HistoryCountRow(
                    reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6),
                    JsonSerializer.Deserialize<long[]>(reader.GetString(7)) ?? [], reader.GetString(8)));
            }

            return (IReadOnlyList<HistoryCountRow>)rows;
        }, cancellationToken);

    public async ValueTask<HistoryTotals> TotalsAsync(string projectId, string function, DateTimeOffset since, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            var only = function.Length > 0 ? " AND function = @function" : string.Empty;
            await using var command = conn.CreateCommand();
            command.Parameters.AddWithValue("@project", projectId);
            command.Parameters.AddWithValue("@function", function);
            command.Parameters.AddWithValue("@since", since.ToUnixTimeMilliseconds() / 60_000 * 60_000);
            command.CommandText = $"SELECT function, environment, SUM(invocations), SUM(errors) FROM call_counts WHERE project_id = @project{only} AND minute_ms >= @since GROUP BY function, environment;";
            var counts = new List<HistoryTotalRow>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    counts.Add(new HistoryTotalRow(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
                }
            }

            command.CommandText = $"SELECT function, environment, handler, started_ms, status FROM last_runs WHERE project_id = @project{only};";
            var runs = new List<HistoryLastRunRow>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    runs.Add(new HistoryLastRunRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), reader.GetString(4)));
                }
            }

            return new HistoryTotals(counts, runs);
        }, cancellationToken);

    public async ValueTask<IReadOnlyList<HistoryIssueRow>> IssuesAsync(string projectId, string function, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            command.CommandText = "SELECT issue_key, type, message, top_frame, first_ms, last_ms, count, versions FROM issues WHERE project_id = @project AND function = @function ORDER BY last_ms DESC LIMIT 500;";
            command.Parameters.AddWithValue("@project", projectId);
            command.Parameters.AddWithValue("@function", function);
            var rows = new List<HistoryIssueRow>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new HistoryIssueRow(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<IssueFrame>(reader.GetString(3), HistoryRetention.Json),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
                    reader.GetInt64(6), JsonSerializer.Deserialize<int[]>(reader.GetString(7)) ?? []));
            }

            return (IReadOnlyList<HistoryIssueRow>)rows;
        }, cancellationToken);

    public async ValueTask<IReadOnlyList<string>> ProjectsAsync(CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            command.CommandText = "SELECT project_id FROM invocations UNION SELECT project_id FROM call_counts UNION SELECT project_id FROM issues UNION SELECT project_id FROM last_runs;";
            var projects = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                projects.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)projects;
        }, cancellationToken);

    public async ValueTask<IReadOnlyList<string>> FunctionsAsync(string projectId, CancellationToken cancellationToken) =>
        await ReadAsync(async conn =>
        {
            await using var command = conn.CreateCommand();
            command.CommandText = "SELECT function FROM invocations WHERE project_id = @project UNION SELECT function FROM call_counts WHERE project_id = @project UNION SELECT function FROM last_runs WHERE project_id = @project;";
            command.Parameters.AddWithValue("@project", projectId);
            var functions = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                functions.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)functions;
        }, cancellationToken);

    public async ValueTask PurgeAsync(string projectId, string? function, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var conn = await OpenAsync(cancellationToken);
            await using var command = conn.CreateCommand();
            var filter = function is null ? "project_id = @project" : "project_id = @project AND function = @function";
            command.CommandText = $"DELETE FROM invocations WHERE {filter}; DELETE FROM logs WHERE {filter}; DELETE FROM call_counts WHERE {filter}; DELETE FROM last_runs WHERE {filter}; DELETE FROM issues WHERE {filter};";
            command.Parameters.AddWithValue("@project", projectId);
            if (function is not null)
            {
                command.Parameters.AddWithValue("@function", function);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
            await ReclaimSpaceAsync(conn, force: true, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask ExpireAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var conn = await OpenAsync(cancellationToken);
            var now = time.GetUtcNow();
            await using var command = conn.CreateCommand();
            command.CommandText = """
                DELETE FROM invocations WHERE retain_until_ms <= @now;
                DELETE FROM logs WHERE retain_until_ms <= @now;
                DELETE FROM call_counts WHERE minute_ms < @counts;
                DELETE FROM issues WHERE last_ms < @counts;
                """;
            command.Parameters.AddWithValue("@now", now.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("@counts", (now - HistoryRetention.Counts).ToUnixTimeMilliseconds());
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            var trimmed = await TrimLockedAsync(conn, cancellationToken);
            await ReclaimSpaceAsync(conn, force: deleted > 0 || trimmed, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<bool> TrimLockedAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var changed = false;
        changed |= await TrimPerProjectAsync(conn, "invocations", MaxInvocationsPerProject, "SELECT id FROM invocations WHERE project_id = @project ORDER BY started_ms ASC, id ASC LIMIT @excess", "id", cancellationToken);
        changed |= await TrimPerProjectAsync(conn, "logs", MaxLogsPerProject, "SELECT seq FROM logs WHERE project_id = @project ORDER BY seq ASC LIMIT @excess", "seq", cancellationToken);
        changed |= await TrimPerProjectAsync(conn, "issues", MaxIssuesPerProject, "SELECT issue_key FROM issues WHERE project_id = @project ORDER BY last_ms ASC LIMIT @excess", "issue_key", cancellationToken);
        var target = maxDatabaseBytes * 85 / 100;
        for (var round = 0; round < 64 && DatabaseSizeBytes() > maxDatabaseBytes; round++)
        {
            await using var command = conn.CreateCommand();
            command.CommandText = """
                DELETE FROM logs WHERE seq IN (SELECT seq FROM logs ORDER BY seq ASC LIMIT 1000);
                DELETE FROM invocations WHERE id IN (SELECT id FROM invocations ORDER BY started_ms ASC, id ASC LIMIT 500);
                """;
            var removed = await command.ExecuteNonQueryAsync(cancellationToken);
            if (removed == 0)
            {
                break;
            }

            changed = true;
            await ReclaimSpaceAsync(conn, force: true, cancellationToken);
            if (DatabaseSizeBytes() <= target)
            {
                break;
            }
        }

        if (changed)
        {
            await ReclaimSpaceAsync(conn, force: true, cancellationToken);
        }

        return changed;
    }

    private static async ValueTask<bool> TrimPerProjectAsync(SqliteConnection conn, string table, int limit, string pickSql, string keyColumn, CancellationToken cancellationToken)
    {
        var over = new List<(string Project, long Excess)>();
        await using (var find = conn.CreateCommand())
        {
            find.CommandText = $"SELECT project_id, COUNT(*) FROM {table} GROUP BY project_id HAVING COUNT(*) > @limit;";
            find.Parameters.AddWithValue("@limit", limit);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                over.Add((reader.GetString(0), reader.GetInt64(1) - limit));
            }
        }

        foreach (var (project, excess) in over)
        {
            await using var delete = conn.CreateCommand();
            delete.CommandText = table == "issues"
                ? $"DELETE FROM issues WHERE project_id = @project AND issue_key IN ({pickSql});"
                : $"DELETE FROM {table} WHERE {keyColumn} IN ({pickSql});";
            delete.Parameters.AddWithValue("@project", project);
            delete.Parameters.AddWithValue("@excess", excess);
            _ = await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        return over.Count > 0;
    }

    private static async ValueTask ReclaimSpaceAsync(SqliteConnection conn, bool force, CancellationToken cancellationToken)
    {
        if (!force)
        {
            return;
        }

        await using var command = conn.CreateCommand();
        command.CommandText = "PRAGMA incremental_vacuum; PRAGMA wal_checkpoint(TRUNCATE);";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async ValueTask<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> read, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await read(await OpenAsync(cancellationToken));
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (connection is { } open)
        {
            return open;
        }

        Directory.CreateDirectory(server.DataDirectory);
        var isNew = !File.Exists(DatabasePath) || new FileInfo(DatabasePath).Length == 0;
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken);
            await using var command = conn.CreateCommand();
            command.CommandText = """
                PRAGMA auto_vacuum = INCREMENTAL;
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                CREATE TABLE IF NOT EXISTS invocations (
                    id TEXT PRIMARY KEY, project_id TEXT NOT NULL, function TEXT NOT NULL, handler TEXT NOT NULL, version_number INTEGER NOT NULL,
                    environment TEXT NOT NULL, trigger TEXT NOT NULL, status TEXT NOT NULL, started_ms INTEGER NOT NULL, retain_until_ms INTEGER NOT NULL, detail TEXT NOT NULL
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_invocations_function ON invocations(project_id, function, started_ms DESC, id DESC);
                CREATE INDEX IF NOT EXISTS idx_invocations_retain ON invocations(retain_until_ms);
                CREATE TABLE IF NOT EXISTS logs (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT, invocation_id TEXT NOT NULL, project_id TEXT NOT NULL, function TEXT NOT NULL, handler TEXT NOT NULL,
                    version_number INTEGER NOT NULL, at_ms INTEGER NOT NULL, retain_until_ms INTEGER NOT NULL, line TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_logs_invocation ON logs(invocation_id, seq);
                CREATE INDEX IF NOT EXISTS idx_logs_function ON logs(project_id, function, seq);
                CREATE INDEX IF NOT EXISTS idx_logs_at ON logs(at_ms);
                CREATE INDEX IF NOT EXISTS idx_logs_retain ON logs(retain_until_ms);
                DROP TABLE IF EXISTS counts;
                CREATE TABLE IF NOT EXISTS call_counts (
                    project_id TEXT NOT NULL, function TEXT NOT NULL, minute_ms INTEGER NOT NULL, environment TEXT NOT NULL, handler TEXT NOT NULL, version_number INTEGER NOT NULL, trigger TEXT NOT NULL,
                    invocations INTEGER NOT NULL, errors INTEGER NOT NULL, cpu_ms INTEGER NOT NULL, hist TEXT NOT NULL,
                    PRIMARY KEY (project_id, function, minute_ms, environment, handler, version_number, trigger)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_call_counts_minute ON call_counts(project_id, minute_ms);
                CREATE TABLE IF NOT EXISTS last_runs (
                    project_id TEXT NOT NULL, function TEXT NOT NULL, environment TEXT NOT NULL, handler TEXT NOT NULL, started_ms INTEGER NOT NULL, status TEXT NOT NULL,
                    PRIMARY KEY (project_id, function, environment, handler)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS issues (
                    project_id TEXT NOT NULL, function TEXT NOT NULL, issue_key TEXT NOT NULL, type TEXT NOT NULL, message TEXT NOT NULL, top_frame TEXT,
                    first_ms INTEGER NOT NULL, last_ms INTEGER NOT NULL, count INTEGER NOT NULL, versions TEXT NOT NULL,
                    PRIMARY KEY (project_id, function, issue_key)
                ) WITHOUT ROWID;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            if (!isNew)
            {
                await using var check = conn.CreateCommand();
                check.CommandText = "PRAGMA auto_vacuum;";
                var mode = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
                if (mode == 0 && File.Exists(DatabasePath) && new FileInfo(DatabasePath).Length <= 64L * 1024 * 1024)
                {
                    await using var migrate = conn.CreateCommand();
                    migrate.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
                    _ = await migrate.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }

        connection = conn;
        return conn;
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is { } conn)
        {
            connection = null;
            await conn.DisposeAsync();
        }

        gate.Dispose();
    }
}
