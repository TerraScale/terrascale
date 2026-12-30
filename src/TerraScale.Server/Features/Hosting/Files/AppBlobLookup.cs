using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Files;

internal static class AppBlobLookup
{
    internal static async ValueTask<AppBlobMissingResult> AcrossServersAsync(
        ReplicationCoordinator coordinator,
        IReadOnlyList<string> digests,
        Func<IReadOnlyList<string>, CancellationToken, ValueTask<AppBlobMissingResult>> findMissingHere,
        CancellationToken cancellationToken)
    {
        var known = await findMissingHere(digests, cancellationToken).ConfigureAwait(false);
        if (known is not IReadOnlyList<string> { Count: > 0 } missing)
        {
            return known;
        }

        await coordinator.CatchUpFilesAsync(
            async token => await findMissingHere(missing, token).ConfigureAwait(false) is IReadOnlyList<string> { Count: 0 },
            cancellationToken).ConfigureAwait(false);
        return await findMissingHere(missing, cancellationToken).ConfigureAwait(false);
    }
}
