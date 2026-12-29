namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal sealed record AppAssetOptions
{
    public int MaxIndexCacheEntries { get; init; } = 256;
    public long MaxIndexCacheBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxHistoryCacheEntries { get; init; } = 1024;
    public int MaxVerifiedDigests { get; init; } = 16_384;
    public int MaxMemoryVerifyBytes { get; init; } = 1024 * 1024;
    public long MaxSpoolVerifyBytes { get; init; } = 128L * 1024 * 1024;
    public int MinCompressBytes { get; init; } = 256;
    public long MaxCompressBytes { get; init; } = 16L * 1024 * 1024;
    public long MaxDiskCacheBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxDiskCacheEntries { get; init; } = 10_000;
    public string? CacheDirectory { get; init; }
}
