using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const int UnwantedRecruitsAtOnce = 8;

    private readonly SemaphoreSlim _unwantedRecruits = new(UnwantedRecruitsAtOnce, UnwantedRecruitsAtOnce);

    private async ValueTask RecruitInOrderAsync(StrongDatabase state, Func<PeerDescriptor, bool> accepts, CancellationToken cancellationToken)
    {
        var wanted = state.Wanted.Task;
        var counted = !wanted.IsCompleted && await WaitForPlaceAsync(wanted, cancellationToken).ConfigureAwait(false);
        try
        {
            if (await RecruitAsync(state, accepts, cancellationToken).ConfigureAwait(false) && state.Wanted.Task.IsCompleted)
            {
                state.Wanted = StrongDatabase.NotWanted();
            }
        }
        finally
        {
            if (counted)
            {
                _unwantedRecruits.Release();
            }
        }
    }

    private async ValueTask<bool> WaitForPlaceAsync(Task wanted, CancellationToken cancellationToken)
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var place = _unwantedRecruits.WaitAsync(enough.Token);
        await Task.WhenAny(place, wanted).ConfigureAwait(false);
        await enough.CancelAsync().ConfigureAwait(false);
        try
        {
            await place.ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
