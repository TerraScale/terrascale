using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

internal sealed class SharedAssetBlobsAdapter(SharedAssetBlobs inner) : IAppBlobs
{
    public ValueTask<AppBlobMissingResult> MissingAsync(AppKey key, IReadOnlyList<string> digests, CancellationToken cancellationToken) =>
        inner.MissingAsync(ToBundleKey(key), digests, cancellationToken);

    public ValueTask<AppBlobResult> PutAsync(AppKey key, string sha256, Stream content, long maxBytes, CancellationToken cancellationToken) =>
        inner.PutAsync(ToBundleKey(key), sha256, content, maxBytes, cancellationToken);

    public ValueTask<AppBlobReadResult> OpenAsync(AppKey key, string sha256, long offset, long? length, CancellationToken cancellationToken) =>
        inner.OpenAsync(ToBundleKey(key), sha256, offset, length, cancellationToken);

    public ValueTask<AppBlobListResult> ListAsync(AppKey key, int limit, string? cursor, CancellationToken cancellationToken) =>
        inner.ListAsync(ToBundleKey(key), limit, cursor, cancellationToken);

    public ValueTask<HostingResult> DeleteAsync(AppKey key, string sha256, CancellationToken cancellationToken) =>
        inner.DeleteAsync(ToBundleKey(key), sha256, cancellationToken);

    private static SharedAssetBundleKey ToBundleKey(AppKey key) => new(key.ProjectId, key.Name);
}
