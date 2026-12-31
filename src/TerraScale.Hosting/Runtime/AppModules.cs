namespace TerraScale.Hosting;

public sealed record AppModuleSource(AppKey Key, string Version, string ModuleSha256, AppManifest Manifest);

public enum GuestFault
{
    Trap,
    Fuel,
    Memory,
    Cancelled,
    MissingExport,
    Reported,
    Malformed,
}

public sealed record GuestOutput(byte[] Frame);
public sealed record GuestFailure(GuestFault Fault, string Message)
{
    internal bool UncaughtException { get; init; }
}
public readonly union GuestResult(GuestOutput, GuestFailure);

public interface IAppInstance : IDisposable
{
    bool HasExport(string name);

    GuestResult Invoke(string exportName, ReadOnlySpan<byte> frame, AppInvocation invocation, CancellationToken hostCalls);

    void Interrupt();
}

public interface IAppModule : IDisposable
{
    IAppInstance CreateInstance();
}

public readonly union AppModuleResult(IAppModule, HostingError);

public sealed record AppBlob(string Sha256, long Bytes);
public sealed record AppBlobEntry(string Sha256, long Bytes, DateTimeOffset UpdatedAt);
public sealed record AppBlobPage(IReadOnlyList<AppBlobEntry> Items, string? NextCursor);
public sealed record AppBlobContent(Stream Content, long Bytes) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

public readonly union AppBlobResult(AppBlob, HostingError);
public readonly union AppBlobReadResult(AppBlobContent, HostingError);
public readonly union AppBlobMissingResult(IReadOnlyList<string>, HostingError);
public readonly union AppBlobListResult(AppBlobPage, HostingError);

public interface IAppBlobs
{
    ValueTask<AppBlobMissingResult> MissingAsync(AppKey key, IReadOnlyList<string> digests, CancellationToken cancellationToken);
    ValueTask<AppBlobResult> PutAsync(AppKey key, string sha256, Stream content, long maxBytes, CancellationToken cancellationToken);
    ValueTask<AppBlobReadResult> OpenAsync(AppKey key, string sha256, long offset, long? length, CancellationToken cancellationToken);
    ValueTask<HostingResult> DeleteAsync(AppKey key, string sha256, CancellationToken cancellationToken);
    ValueTask<AppBlobListResult> ListAsync(AppKey key, int limit, string? cursor, CancellationToken cancellationToken);
}
