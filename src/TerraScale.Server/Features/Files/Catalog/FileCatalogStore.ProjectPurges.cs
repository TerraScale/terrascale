using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int ProjectPurgeBatchSize = 20;
    private int _projectPurgeRequested = 1;
    private long _nextProjectPurgeCheck;
    private string? _projectPurgeCursor;

    internal async ValueTask DrainProjectPurgesAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetTimestamp();
        if (Interlocked.Exchange(ref _projectPurgeRequested, 0) == 0 && now < _nextProjectPurgeCheck)
        {
            return;
        }

        _nextProjectPurgeCheck = now + 5 * _timeProvider.TimestampFrequency;
        var result = await _engine.QueryAsync(
            SystemStore.SystemDb,
            SystemStore.ProjectFilePurgesCol,
            new QueryRequest(Sort: [new SortSpec("id")], Limit: ProjectPurgeBatchSize, Cursor: _projectPurgeCursor, IncludeTotal: false),
            cancellationToken);
        var page = result switch
        {
            QueryResponse items => items,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
        if (page is null)
        {
            LogProjectPurgeFailed(_logger, "batch", "Could not load pending project file purges.");
            return;
        }

        _projectPurgeCursor = page.Items.Count == ProjectPurgeBatchSize ? page.NextCursor : null;
        foreach (var job in page.Items)
        {
            var projectId = SystemDocuments.ReadRequiredString(job, "project_id");
            var project = await _engine.GetDocumentAsync(SystemStore.SystemDb, SystemStore.ProjectsCol, projectId, cancellationToken: cancellationToken);
            var error = project switch
            {
                DocumentNotFound => await PurgeAndAcknowledgeAsync(job.Id, projectId, cancellationToken),
                StoredDocument => "The project still exists.",
                CollectionNotFound => "The projects collection is unavailable.",
                EngineValidationFailure => "The project ID is invalid.",
                StorageFailure => "Could not confirm project deletion.",
            };
            if (error is not null)
            {
                LogProjectPurgeFailed(_logger, projectId, error);
            }
        }

        if (_projectPurgeCursor is not null)
        {
            Interlocked.Exchange(ref _projectPurgeRequested, 1);
            NotifyJobsEnqueued();
        }
    }

    private async ValueTask<string?> PurgeAndAcknowledgeAsync(string jobId, string projectId, CancellationToken cancellationToken) =>
        await DeleteProjectFilesAsync(projectId, cancellationToken) switch
        {
            bool committed when committed => await _engine.DeleteDocumentAsync(
                SystemStore.SystemDb, SystemStore.ProjectFilePurgesCol, jobId, cancellationToken) switch
            {
                DocumentDeleted => null,
                DocumentNotFound => null,
                CollectionNotFound => "The project purge queue is unavailable.",
                ForeignKeyFailure => "Could not acknowledge the project purge.",
                StorageFailure => "Could not acknowledge the project purge.",
            },
            bool => "The file catalog purge did not commit.",
            FileCatalogStorageError => "The file catalog purge failed.",
        };
}
