namespace TerraScale.Storage;

internal abstract class ObjectBackend
{
    public abstract ValueTask<ObjectPutOutcome> PutStreamAsync(
        string key,
        string objectKey,
        Stream content,
        ObjectPutOptions options,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectPutOutcome> PutFileAsync(
        string key,
        string objectKey,
        string filePath,
        ObjectPutOptions options,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectPutOutcome> PutBytesAsync(
        string key,
        string objectKey,
        ReadOnlyMemory<byte> payload,
        ObjectPutOptions options,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectStreamOutcome> OpenReadAsync(
        string key,
        string objectKey,
        ObjectGetOptions options,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectBytesOutcome> GetBytesAsync(
        string key,
        string objectKey,
        long maxBytes,
        bool skipSidecar,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectHeadOutcome> HeadAsync(string key, string objectKey, CancellationToken cancellationToken);

    public abstract ValueTask<ObjectDeleteOutcome> DeleteAsync(string key, string objectKey, CancellationToken cancellationToken);

    public abstract ValueTask<BatchDeleteOutcome> DeleteBatchAsync(
        IReadOnlyList<(string Key, string ObjectKey)> items,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectListPageOutcome> ListPageAsync(
        ObjectListOptions options,
        string objectPrefix,
        CancellationToken cancellationToken);

    public abstract ValueTask<ObjectDeleteOutcome> AbortMultipartUploadAsync(
        string key,
        string objectKey,
        string uploadId,
        CancellationToken cancellationToken);

    public virtual bool TryGetRecentHealthy(TimeSpan maxAge, out DateTimeOffset checkedAt, out double latencyMs)
    {
        checkedAt = default;
        latencyMs = 0;
        return false;
    }
}
