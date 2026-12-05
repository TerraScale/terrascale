using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Databases;

public sealed class DatabasesTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        DatabasesView.RenderAsync(writer, scope, view[DatabasesView.DatabaseField], timeProvider.GetUtcNow(), null, null, cancellationToken);
}

public sealed class DatabasesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => DatabasesView.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) =>
        (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "databases")
            || live.Kind is DashboardLiveKinds.BackupCompleted
            or DashboardLiveKinds.DatabaseDeleted
            or DashboardLiveKinds.ProjectDeleted;

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        DatabasesView.RenderAsync(writer, scope, view[DatabasesView.DatabaseField], timeProvider.GetUtcNow(), trigger, null, cancellationToken);
}

public sealed class DatabasesCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form["name"];
        if (!SchemaForms.IsName(name))
        {
            return WorkspaceResponses.Invalid("Database names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        var created = await scope.Client.Projects.CreateDatabaseAsync(projectId, name, cancellationToken);
        return created switch
        {
            DatabaseInfo database => DatastarResults.Redirect(DatabasesView.SelectUrl(projectId, database.Name)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, view[DatabasesView.DatabaseField], timeProvider)),
        };
    }
}

public sealed class DatabasesDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        if (name.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a database to delete.");
        }

        var deleted = await scope.Client.Projects.DeleteDatabaseAsync(projectId, name, cancellationToken);
        return deleted switch
        {
            DeletedResponse => WorkspaceResponses.Success("Database deleted", $"{name} and its collections were removed.", DatabasesView.For(scope, string.Empty, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}

public sealed class DatabasesEvictEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "evict";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        if (name.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a database to evict.");
        }

        var evicted = await scope.Client.Database(projectId, name).EvictAsync(cancellationToken);
        return evicted switch
        {
            EvictDatabaseResponse result => WorkspaceResponses.Success(
                "Evicted to S3",
                $"{result.DatabaseName} is now {result.Tier}: {DashboardFormat.Bytes(result.RawBytes)} raw → {DashboardFormat.Bytes(result.CompressedBytes)} zstd.",
                DatabasesView.For(scope, name, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}

public sealed class DatabasesHydrateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "hydrate";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        if (name.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a database to hydrate.");
        }

        var hydrated = await scope.Client.Database(projectId, name).HydrateAsync(cancellationToken);
        return hydrated switch
        {
            HydrateDatabaseResponse result => WorkspaceResponses.Success(
                result.Hydrated ? "Hydrated from S3" : "Already hot",
                result.Hydrated
                    ? $"{result.DatabaseName} is {result.Tier} again: {DashboardFormat.Bytes(result.RawBytes)} restored to local disk."
                    : $"{result.DatabaseName} was already on local disk.",
                DatabasesView.For(scope, name, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}

public sealed class DatabaseBackupCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "backups/create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        var label = form["label"];
        if (name.Length == 0 || label.Length > 120)
        {
            return WorkspaceResponses.Invalid("Choose a database and keep the label under 120 characters.");
        }

        var created = await scope.Client.Database(projectId, name).CreateBackupAsync(label.Length > 0 ? label : null, cancellationToken);
        return created switch
        {
            BackupInfo backup => WorkspaceResponses.Success(
                "Backup created",
                $"{DashboardFormat.Bytes(backup.CompressedBytes)} snapshot at seq {backup.LastSeq} ({backup.Id}).",
                DatabasesView.For(scope, name, timeProvider),
                DatabasesView.BackupFormId),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}

public sealed class DatabaseBackupRestoreEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "backups/restore";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        var backupId = form["backupId"];
        if (name.Length == 0 || backupId.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a backup to restore.");
        }

        var restored = await scope.Client.Database(projectId, name).RestoreBackupAsync(backupId, cancellationToken);
        return restored switch
        {
            RestoreBackupResponse result => WorkspaceResponses.Success(
                "Backup restored",
                $"{result.DatabaseName} restored to seq {result.LastSeq} (epoch {result.RestoreEpoch}).",
                DatabasesView.For(scope, name, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}

public sealed class DatabaseBackupDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => DatabasesView.Key;

    protected override string ActionPath => "backups/delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return NeedProject();
        }

        var name = form[DatabasesView.DatabaseField];
        var backupId = form["backupId"];
        if (name.Length == 0 || backupId.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a backup to delete.");
        }

        var deleted = await scope.Client.Database(projectId, name).DeleteBackupAsync(backupId, cancellationToken);
        return deleted switch
        {
            BackupDeletedResponse => WorkspaceResponses.Success("Backup deleted", $"Backup {backupId} was removed.", DatabasesView.For(scope, name, timeProvider)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, DatabasesView.For(scope, name, timeProvider)),
        };
    }
}
