using System.Text.RegularExpressions;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    public const char InternalBucketMark = '_';
    public const string HostedAppsBucketName = "hosted_apps";

    public static bool IsInternalBucket(string? name) => name is { Length: > 0 } && name[0] == InternalBucketMark;

    public static bool IsManagedBucket(string? name) =>
        IsInternalBucket(name) || string.Equals(name, HostedAppsBucketName, StringComparison.Ordinal);

    public async ValueTask<CatalogBucketCreateOutcome> CreateInternalBucketAsync(
        string projectId,
        string name,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new FileCatalogValidation("Project ID is required.");
        }

        if (LocalWriteRefusal is { } refused)
        {
            return refused;
        }

        if (!InternalBucketName().IsMatch(name ?? string.Empty))
        {
            return new FileCatalogValidation("Internal bucket name must match ^_[a-z][a-z0-9_]{0,61}$.");
        }

        var now = _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        var payloadJson = SerializeBucketPutPayload(name!, nowMs);

        return await _db.WriteAsync<CatalogBucketCreateOutcome>(
            async (conn, tx, ct) =>
            {
                var hlc = _clock.Next();
                var id = await ResolveBucketIdLockedAsync(conn, tx, projectId, BucketIdFor(projectId, name!), name!, ct);
                if (!await InsertBucketLockedAsync(conn, tx, id, projectId, name!, nowMs, hlc, _nodeId, ct))
                {
                    await tx.RollbackAsync(ct);
                    return new FileCatalogConflict($"Bucket '{name}' already exists.");
                }

                var seq = await AppendOpLogAsync(conn, tx, hlc, _nodeId, FileOpKind.BucketPut, projectId, id, null, null, null, payloadJson, ct);
                await tx.CommitAsync(ct);
                var record = new FileBucketRecord(id, projectId, name!, 0, 0, DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
                OnBucketCreatedLocked(record, hlc, _nodeId);
                NotifyLocalCommit(seq, hlc);
                return record;
            },
            ex => FileCatalogDb.IsUniqueViolation(ex)
                ? new FileCatalogConflict($"Bucket '{name}' already exists.")
                : new FileCatalogStorageError($"Failed to create bucket '{name}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    [GeneratedRegex("^_[a-z][a-z0-9_]{0,61}$", RegexOptions.CultureInvariant)]
    private static partial Regex InternalBucketName();
}
