using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.ContainerDeployments;

internal sealed record DeployIntent(string Image);

internal sealed record RollbackIntent(long? ToVersion, AllowedContainer Entry, ImageRepository? Registry);

internal readonly union LedgerIntent(DeployIntent, RollbackIntent);

internal sealed record LedgerRequest(
    string ProjectId,
    string Service,
    string IdempotencyKey,
    string Fingerprint,
    long ExpectedVersion,
    DateTimeOffset Now,
    LedgerIntent Intent);

internal readonly record struct PlannedRelease(string Image, string Kind, long? RollbackOf);

internal readonly union PlanOutcome(PlannedRelease, ContainerError);

internal sealed partial class ContainerLedger
{
    internal const int MaxReleasesPerDay = 20;
    internal static readonly TimeSpan IdempotencyRetention = TimeSpan.FromDays(7);

    internal async ValueTask<LedgerWriteOutcome> RequestAsync(LedgerRequest request, CancellationToken cancellationToken)
    {
        if (!IsReady)
        {
            return ContainerError.Storage();
        }

        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: false);
            var outcome = await DecideAsync(connection, transaction, request, cancellationToken);
            if (outcome is LedgerWritten { Replayed: false })
            {
                await transaction.CommitAsync(cancellationToken);
                await BackupAsync(cancellationToken);
            }

            return outcome;
        }
        catch (SqliteException)
        {
            return ContainerError.Storage();
        }
    }

    private static async ValueTask<LedgerWriteOutcome> DecideAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LedgerRequest request,
        CancellationToken cancellationToken)
    {
        await using var prior = Command(connection, transaction, request, """
            SELECT fingerprint, version FROM release_requests
            WHERE project_id = @project AND service = @service AND idempotency_key = @key AND created_at >= @since;
            """);
        prior.Parameters.AddWithValue("@key", request.IdempotencyKey);
        prior.Parameters.AddWithValue("@since", FormatTime(request.Now - IdempotencyRetention));
        await using (var reader = await prior.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                return reader.GetString(0) == request.Fingerprint
                    ? new LedgerWritten(reader.GetInt64(1), true)
                    : new ContainerError(StatusCodes.Status422UnprocessableEntity, "idempotency_key_reused",
                        "This Idempotency-Key was already used for a different container request.");
            }
        }

        var snapshot = await SnapshotAsync(connection, transaction, request.ProjectId, request.Service, cancellationToken);
        if (request.ExpectedVersion != snapshot.Version)
        {
            return ContainerError.Conflict("version_conflict",
                $"Expected version {request.ExpectedVersion} but the service is at version {snapshot.Version}.");
        }

        if (snapshot.Requested is { } current && ContainerReleaseState.Of(current, snapshot) is ContainerRollouts.Pending or ContainerRollouts.Applying)
        {
            return ContainerError.Conflict("release_in_progress",
                $"Version {current.Version} has not been applied by the operator yet.");
        }

        await using var recent = Command(connection, transaction, request,
            "SELECT count(*) FROM releases WHERE project_id = @project AND service = @service AND requested_at >= @since;");
        recent.Parameters.AddWithValue("@since", FormatTime(request.Now - TimeSpan.FromDays(1)));
        if ((long)(await recent.ExecuteScalarAsync(cancellationToken) ?? 0L) >= MaxReleasesPerDay)
        {
            return new ContainerError(StatusCodes.Status429TooManyRequests, "release_limit",
                $"A service accepts at most {MaxReleasesPerDay} release requests per day.");
        }

        var plan = request.Intent switch
        {
            DeployIntent deploy => PlanDeploy(snapshot, deploy),
            RollbackIntent rollback => await PlanRollbackAsync(connection, transaction, request, snapshot, rollback, cancellationToken),
        };
        return plan switch
        {
            PlannedRelease release => await InsertAsync(connection, transaction, request, snapshot.Version + 1, release, cancellationToken),
            ContainerError error => error,
        };
    }

    private static PlanOutcome PlanDeploy(LedgerSnapshot snapshot, DeployIntent deploy) =>
        snapshot.Active is { } active && active.Image == deploy.Image
            ? ContainerError.Conflict("release_unchanged", "This image is already the active release.")
            : new PlannedRelease(deploy.Image, ContainerReleaseKinds.Deploy, null);

    private static async ValueTask<PlanOutcome> PlanRollbackAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LedgerRequest request,
        LedgerSnapshot snapshot,
        RollbackIntent rollback,
        CancellationToken cancellationToken)
    {
        if (snapshot.Active is not { } active)
        {
            return ContainerError.Conflict("nothing_to_roll_back", "The operator has not reported an active release for this service.");
        }

        var filter = rollback.ToVersion is null ? " AND r.version < @target" : " AND r.version = @target";
        var target = rollback.ToVersion ?? active.Version;
        var found = await ReleasesAsync(connection, transaction, request.ProjectId, request.Service,
            ActiveFilter + filter + " ORDER BY r.version DESC LIMIT 1;", [("@target", target)], cancellationToken);
        if (found.Count == 0)
        {
            return ContainerError.Conflict("rollback_target_invalid",
                "Roll back only to an earlier release that the operator reported as active.");
        }

        var release = found[0];
        if (release.Version == active.Version || release.Image == active.Image)
        {
            return ContainerError.Conflict("release_unchanged", "That release is already active.");
        }

        return !ContainerReleases.IsPinnedImage(rollback.Entry.Repository, release.Image)
            || !rollback.Entry.Permits(release.Image[(rollback.Entry.Repository.Length + 1)..])
            ? ContainerError.Conflict("digest_not_allowed",
                $"The image of version {release.Version} is not among the digests approved for this service.")
            : rollback.Registry is { } repo && !repo.HasManifest(release.Image[(rollback.Entry.Repository.Length + 1)..])
                ? ContainerError.Conflict("image_missing", "The previous image is missing from the registry.")
                : new PlannedRelease(release.Image, ContainerReleaseKinds.Rollback, release.Version);
    }

    private static async ValueTask<LedgerWriteOutcome> InsertAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LedgerRequest request,
        long version,
        PlannedRelease release,
        CancellationToken cancellationToken)
    {
        await using var insert = Command(connection, transaction, request, """
            INSERT INTO releases (project_id, service, version, image, kind, rollback_of, requested_at)
            VALUES (@project, @service, @version, @image, @kind, @rollback_of, @now);
            INSERT INTO release_requests (project_id, service, idempotency_key, fingerprint, version, created_at)
            VALUES (@project, @service, @key, @fingerprint, @version, @now)
            ON CONFLICT (project_id, service, idempotency_key)
            DO UPDATE SET fingerprint = excluded.fingerprint, version = excluded.version, created_at = excluded.created_at;
            DELETE FROM release_requests WHERE project_id = @project AND service = @service AND created_at < @expired;
            """);
        insert.Parameters.AddWithValue("@version", version);
        insert.Parameters.AddWithValue("@image", release.Image);
        insert.Parameters.AddWithValue("@kind", release.Kind);
        insert.Parameters.AddWithValue("@rollback_of", release.RollbackOf is { } of ? of : DBNull.Value);
        insert.Parameters.AddWithValue("@now", FormatTime(request.Now));
        insert.Parameters.AddWithValue("@key", request.IdempotencyKey);
        insert.Parameters.AddWithValue("@fingerprint", request.Fingerprint);
        insert.Parameters.AddWithValue("@expired", FormatTime(request.Now - IdempotencyRetention));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return new LedgerWritten(version, false);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, LedgerRequest request, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("@project", request.ProjectId);
        command.Parameters.AddWithValue("@service", request.Service);
        return command;
    }
}
