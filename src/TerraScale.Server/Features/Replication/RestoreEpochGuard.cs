using TerraScale.Engine;

namespace TerraScale.Server.Features.Replication;

public static class RestoreEpochGuard
{
    public const string MismatchCode = "restore_epoch_mismatch";

    public static async ValueTask<IResult?> RefuseUnadoptedExportAsync(ReplicationCoordinator coordinator, string databaseKey, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        var view = await coordinator.ReadRestoreEpochViewAsync(databaseKey, cancellationToken);
        if (view is RestoreEpochView { AwaitingAdoption: true } epochs)
        {
            coordinator.RequestCatchUp(databaseKey);
            return PeerAuth.ErrorResult(
                StatusCodes.Status409Conflict,
                MismatchCode,
                $"This node holds {databaseKey} at restore epoch {epochs.LocalApplied} but epoch {epochs.Authoritative} is authoritative and has not been adopted here yet; its copy is not served until it catches up.");
        }

        return view switch
        {
            RestoreEpochView => null,
            StorageFailure failure => PeerAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Detail),
        };
    }
}
