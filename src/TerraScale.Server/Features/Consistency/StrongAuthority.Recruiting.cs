using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Consistency;

public sealed partial class StrongAuthority
{
    private const int RecruitsAtOnce = 8;
    private static readonly TimeSpan CopiesWait = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _recruits = new(RecruitsAtOnce, RecruitsAtOnce);
    private readonly long _startedAt;
    private int _hasCopies;

    internal bool HasCopies => Alone || Volatile.Read(ref _hasCopies) == 1;

    private async ValueTask RecruitInOrderAsync(StrongDatabase state, Func<PeerDescriptor, bool> accepts, CancellationToken cancellationToken)
    {
        await _recruits.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RecruitAsync(state, accepts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _recruits.Release();
        }
    }

    internal int CountWaitingFor(string node) => _discovery.Find(node) is { } peer
        ? _databases.Values.Count(state => state.Serving && state.Entry is { Backup: null } && DatabaseRegions.AllowsRegion(state.Regions ?? [], peer.Region))
        : 0;

    private async ValueTask CheckCopiesAsync(CancellationToken cancellationToken)
    {
        if (HasCopies)
        {
            return;
        }

        if (_time.GetElapsedTime(_startedAt) < CopiesWait)
        {
            if (!AcceptsRoles)
            {
                return;
            }

            var answers = await Task.WhenAll(_discovery.GetPeers().Select(peer => _peers.PingAsync(peer, cancellationToken).AsTask())).ConfigureAwait(false);
            if (Array.Exists(answers, static answer => answer is { Waiting: > 0 }))
            {
                return;
            }
        }

        Volatile.Write(ref _hasCopies, 1);
    }
}
