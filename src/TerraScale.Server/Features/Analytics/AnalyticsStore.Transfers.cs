using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    internal bool TryTransfers(string scope, Dictionary<string, long> transfers, string? channel = null, long total = 0)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        _gate.Wait();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var connection = _connection ?? EnsureOpenAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            return ExecuteTransfers(connection, scope, transfers, channel, total);
        }
        catch (SqliteException)
        {
            ResetConnectionSync();
            return false;
        }
        catch (IOException)
        {
            ResetConnectionSync();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async ValueTask<bool> TryTransfersAsync(
        string scope,
        Dictionary<string, long> transfers,
        string? channel = null,
        long total = 0,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var connection = await EnsureOpenAsync(cancellationToken);
            return await ExecuteTransfersAsync(connection, scope, transfers, channel, total, cancellationToken);
        }
        catch (SqliteException)
        {
            await ResetConnectionAsync();
            return false;
        }
        catch (IOException)
        {
            await ResetConnectionAsync();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool ExecuteTransfers(
        SqliteConnection connection,
        string scope,
        Dictionary<string, long> transfers,
        string? channel,
        long total)
    {
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("@scope", scope);
        if (channel is null)
        {
            command.CommandText = "SELECT channel, amount FROM operation_transfers WHERE scope = @scope";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                transfers[reader.GetString(0)] = reader.GetInt64(1);
            }

            return true;
        }

        command.CommandText = """
            INSERT INTO operation_transfers(scope, channel, amount) VALUES (@scope, @channel, @amount)
            ON CONFLICT(scope, channel) DO UPDATE SET amount = excluded.amount WHERE amount = @previous
            """;
        command.Parameters.AddWithValue("@channel", channel);
        command.Parameters.AddWithValue("@amount", total);
        command.Parameters.AddWithValue("@previous", transfers.GetValueOrDefault(channel));
        if (command.ExecuteNonQuery() != 1)
        {
            return false;
        }

        transfers[channel] = total;
        return true;
    }

    private static async ValueTask<bool> ExecuteTransfersAsync(
        SqliteConnection connection,
        string scope,
        Dictionary<string, long> transfers,
        string? channel,
        long total,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("@scope", scope);
        if (channel is null)
        {
            command.CommandText = "SELECT channel, amount FROM operation_transfers WHERE scope = @scope";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                transfers[reader.GetString(0)] = reader.GetInt64(1);
            }

            return true;
        }

        command.CommandText = """
            INSERT INTO operation_transfers(scope, channel, amount) VALUES (@scope, @channel, @amount)
            ON CONFLICT(scope, channel) DO UPDATE SET amount = excluded.amount WHERE amount = @previous
            """;
        command.Parameters.AddWithValue("@channel", channel);
        command.Parameters.AddWithValue("@amount", total);
        command.Parameters.AddWithValue("@previous", transfers.GetValueOrDefault(channel));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return false;
        }

        transfers[channel] = total;
        return true;
    }

    private void ResetConnectionSync()
    {
        if (_connection is { } conn)
        {
            _connection = null;
            conn.Dispose();
        }
    }
}
