using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsStore
{
    public async ValueTask<IReadOnlyList<AppTrackedApp>> ListRecentAppsAsync(long sinceEpoch, CancellationToken cancellationToken)
    {
        var seen = new HashSet<AppTrackedApp>(aggregator.ListActiveApps());
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = "SELECT DISTINCT project_id, app_name FROM app_metrics_1m WHERE bucket_epoch >= @since;";
                    command.Parameters.AddWithValue("@since", sinceEpoch);
                    await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        seen.Add(new AppTrackedApp(reader.GetString(0), reader.GetString(1)));
                    }

                    return (IReadOnlyList<AppTrackedApp>)[.. seen];
                },
                _ => (IReadOnlyList<AppTrackedApp>)[.. seen],
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
