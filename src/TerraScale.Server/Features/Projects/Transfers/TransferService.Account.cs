using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record AccountClosePayload(bool Commit);

public sealed record AccountTransfersClosed(int Open, int Cancelled);

public sealed partial class TransferService
{
    public const string SenderDeletedReason = "sender_account_deleted";
    public const string ReceiverDeletedReason = "receiver_account_deleted";
    public const string SupportTransferOpenCode = "support_transfer_open";

    public async ValueTask<ProjectAuthorityReply> CloseAccountAsync(ProjectAuthorityCommand command, AccountClosePayload payload, CancellationToken cancellationToken)
    {
        var sent = await store.ListFromUserAsync(command.ActorUserId, cancellationToken);
        if (sent is SystemStorageError sentFailure)
        {
            return ProjectRouter.Storage(sentFailure);
        }

        var received = await ReceivedAsync(command.ActorEmail, cancellationToken);
        if (received is SystemStorageError receivedFailure)
        {
            return ProjectRouter.Storage(receivedFailure);
        }

        var open = Open(sent, received);
        if (open.Any(transfer => transfer.Kind == TransferKinds.Admin && string.Equals(transfer.FromUserId, command.ActorUserId, StringComparison.Ordinal)))
        {
            return ProjectRouter.Error(
                StatusCodes.Status409Conflict,
                SupportTransferOpenCode,
                "TerraScale support is moving one of your projects to another account, so your account cannot be deleted yet. You can delete it once that transfer is done. To contest it, reply to the email about it or write to support@terrascale.tech.");
        }

        if (!payload.Commit)
        {
            return ProjectRouter.Ok(new AccountTransfersClosed(open.Count, 0));
        }

        var cancelled = 0;
        foreach (var transfer in open)
        {
            var ended = await EndAsync(transfer, TransferStates.Cancelled, command, string.Equals(transfer.FromUserId, command.ActorUserId, StringComparison.Ordinal) ? SenderDeletedReason : ReceiverDeletedReason, cancellationToken);
            if (ended.Status != StatusCodes.Status200OK)
            {
                return ended;
            }

            cancelled++;
        }

        return ProjectRouter.Ok(new AccountTransfersClosed(open.Count, cancelled));
    }

    private async ValueTask<TransferListOutcome> ReceivedAsync(string? email, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(email) is not { } normalized)
        {
            IReadOnlyList<ProjectTransfer> none = [];
            return none;
        }

        return await store.ListToEmailAsync(normalized, cancellationToken);
    }

    private static List<ProjectTransfer> Open(TransferListOutcome sent, TransferListOutcome received) =>
        [.. Items(sent).Concat(Items(received)).Where(static transfer => transfer.IsOpen).DistinctBy(static transfer => transfer.Id, StringComparer.Ordinal)];

    private static IReadOnlyList<ProjectTransfer> Items(TransferListOutcome outcome) => outcome switch
    {
        IReadOnlyList<ProjectTransfer> items => items,
        SystemStorageError => [],
    };
}
