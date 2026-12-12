using System.Text.Json;

namespace TerraScale.Hosting;

public sealed record AppReservation(IDisposable? Lease);
public readonly union AppReservationResult(AppReservation, HostingError);
public delegate ValueTask<AppReservationResult> ReserveAppStorage(string projectId, long growth, CancellationToken ct);

public sealed class AppQuota(ReserveAppStorage? reserve = null)
{
    public async ValueTask<HostingResult> WriteAsync(
        AppKey key, long growth, Func<CancellationToken, ValueTask<HostingResult>> write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(write);
        if (reserve is null || growth <= 0)
        {
            return await write(ct);
        }

        return await reserve(key.ProjectId, growth, ct) switch
        {
            AppReservation reservation => await CommitAsync(reservation, write, ct),
            HostingError error => error,
        };
    }

    internal static long Growth(AppSnapshot snapshot, IReadOnlyDictionary<string, string> state) =>
        JsonSerializer.SerializeToUtf8Bytes(state, HostingJson.Options).Length -
        (snapshot.UpdatedAt is null ? 0 : JsonSerializer.SerializeToUtf8Bytes(snapshot.State, HostingJson.Options).Length);

    private static async ValueTask<HostingResult> CommitAsync(
        AppReservation reservation, Func<CancellationToken, ValueTask<HostingResult>> write, CancellationToken ct)
    {
        using var lease = reservation.Lease;
        return await write(ct);
    }
}
