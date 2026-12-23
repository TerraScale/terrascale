using TerraScale.Server.Infrastructure;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Projects.Transfers;

public static class TransferLag
{
    public static string? Join(IEnumerable<PeerDescriptor> peers)
    {
        var parts = peers.Select(static peer => $"{peer.Node}@{peer.Region}").ToArray();
        return parts.Length == 0 ? null : string.Join(',', parts);
    }

    public static IReadOnlyList<string> Nodes(string? lagging) =>
        Split(lagging).Select(static part => part.Split('@')[0]).ToArray();

    public static IReadOnlyList<string> Regions(string? lagging) =>
        Split(lagging)
            .Select(static part => part.Split('@') is [_, var region] ? region.ToUpperInvariant() : part)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public static string Describe(IReadOnlyList<string> regions) =>
        regions.Count == 1 ? $"the server in {regions[0]}" : $"the servers in {string.Join(", ", regions)}";

    private static string[] Split(string? lagging) =>
        (lagging ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed partial class TransferSwitch
{
    private async ValueTask<ProjectTransfer> RecordLagAsync(ProjectTransfer done, CancellationToken cancellationToken)
    {
        var lagging = await LaggingPeersAsync(done, authority.Peers, cancellationToken);
        var patch = new Dictionary<string, object?>
        {
            ["lagging_nodes"] = TransferLag.Join(lagging),
            ["caught_up_at"] = lagging.Count == 0 ? TransferStore.Stamp(time.GetUtcNow()) : null,
        };
        if (lagging.Count > 0)
        {
            LogLagging(logger, done.Id, string.Join(", ", lagging.Select(static peer => peer.Node)));
        }

        return await store.UpdateAsync(done, patch, cancellationToken) switch
        {
            ProjectTransfer updated => updated,
            TransferNotFound or TransferConflict or SystemStorageError => done with
            {
                LaggingNodes = TransferLag.Join(lagging),
                CaughtUpAt = lagging.Count == 0 ? time.GetUtcNow() : null,
            },
        };
    }

    private async ValueTask CheckCatchUpAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var waiting = TransferLag.Nodes(transfer.LaggingNodes);
        var peers = authority.Peers.Where(peer => waiting.Contains(peer.Node, StringComparer.Ordinal)).ToArray();
        var lagging = await LaggingPeersAsync(transfer, peers, cancellationToken);
        if (lagging.Count == peers.Length && peers.Length == waiting.Count)
        {
            return;
        }

        var updated = await store.UpdateAsync(transfer, new Dictionary<string, object?>
        {
            ["lagging_nodes"] = TransferLag.Join(lagging),
            ["caught_up_at"] = lagging.Count == 0 ? TransferStore.Stamp(time.GetUtcNow()) : null,
        }, cancellationToken);
        if (lagging.Count == 0 && updated is ProjectTransfer caughtUp)
        {
            LogCaughtUp(logger, transfer.Id);
            await mail.CaughtUpAsync(caughtUp, TransferLag.Regions(transfer.LaggingNodes), cancellationToken);
        }
    }

    private async ValueTask<IReadOnlyList<PeerDescriptor>> LaggingPeersAsync(ProjectTransfer transfer, IReadOnlyList<PeerDescriptor> peers, CancellationToken cancellationToken)
    {
        var replies = await Task.WhenAll(peers.Select(async peer =>
            (Peer: peer, Reply: await client.FenceAsync(peer, new FenceRequest(transfer.Id, transfer.Version, Confirm: false), cancellationToken))));
        return replies.Where(static pair => pair.Reply is not { LocalState: null }).Select(static pair => pair.Peer).ToArray();
    }

    [LoggerMessage(EventId = 8343, Level = LogLevel.Warning, Message = "Transfer {TransferId} switched while nodes {Nodes} had not seen it yet; they keep the fence until they catch up")]
    private static partial void LogLagging(ILogger logger, string transferId, string nodes);

    [LoggerMessage(EventId = 8344, Level = LogLevel.Information, Message = "Every node now has the switch of transfer {TransferId}")]
    private static partial void LogCaughtUp(ILogger logger, string transferId);
}
