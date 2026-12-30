namespace TerraScale;

public enum AppDeployStage
{
    Hashing,
    CheckingBlobs,
    Uploading,
    Activating,
    Done,
}

public sealed record AppBlobUploadProgress(
    string Sha256,
    long BytesRead,
    long BytesCompressed,
    long? TotalBytes);

public sealed record AppDeployProgress(
    AppDeployStage Stage,
    int BlobsTotal,
    int BlobsUploaded,
    long BytesTotal,
    long BytesUploaded,
    string? CurrentPath = null);

public sealed record AppDeployOptions
{
    public string? ManifestPath { get; init; }

    public string? ModulePath { get; init; }

    public string? AssetsDirectory { get; init; }

    public string? ExpectedVersion { get; init; }

    public bool CreateOnly { get; init; }

    public int MaxConcurrency { get; init; } = 4;

    public int MaxUploadAttempts { get; init; } = 3;

    public bool? Compress { get; init; }

    public IProgress<AppDeployProgress>? Progress { get; init; }
}
