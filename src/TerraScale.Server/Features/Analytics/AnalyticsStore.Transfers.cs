using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    internal bool TryTransfers(string scope, Dictionary<string, long> transfers, string? channel = null, long total = 0)
    {
        _gate.Wait();
        try
        {
            if (_connection is not { } connection)
            {
                return false;
            }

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
        catch (SqliteException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }
}
