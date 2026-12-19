using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed class BackupDownload : IEndpointResponse<BackupDownload>, IAsyncDisposable
{
    public const string ContentType = "application/zstd";

    public const string Sha256Header = "X-TerraScale-Sha256";

    private const int CopyBufferBytes = 81920;

    private readonly IAsyncDisposable? _owner;
    private readonly bool _preVerified;
    private Stream? _content;

    public BackupDownload(Stream content, long length, string sha256, string fileName, IAsyncDisposable? owner = null)
    {
        _content = content ?? throw new ArgumentNullException(nameof(content));
        Length = length;
        Sha256 = sha256;
        FileName = fileName;
        _owner = owner;
    }

    private BackupDownload(string localFilePath, long length, string sha256, string fileName, IAsyncDisposable? owner, bool preVerified)
    {
        LocalFilePath = localFilePath;
        Length = length;
        Sha256 = sha256;
        FileName = fileName;
        _owner = owner;
        _preVerified = preVerified;
    }

    public static BackupDownload ForLocalFile(
        string localFilePath,
        long length,
        string sha256,
        string fileName,
        IAsyncDisposable? owner = null,
        bool preVerified = false) =>
        new(localFilePath, length, sha256, fileName, owner, preVerified);

    public long Length { get; }

    public string Sha256 { get; }

    public string FileName { get; }

    public string? LocalFilePath { get; }

    public Stream Content => _content ??= OpenLocalStream();

    public bool? Verified { get; private set; }

    static void IEndpointResponse<BackupDownload>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        addProduces(typeof(byte[]), StatusCodes.Status200OK, ContentType);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        await using (this)
        {
            if (LocalFilePath is { } localPath)
            {
                if (!_preVerified && !await VerifyLocalFileAsync(localPath, Length, Sha256, httpContext.RequestAborted))
                {
                    Verified = false;
                    await RequestAuth.ErrorResult(
                        StatusCodes.Status500InternalServerError,
                        "backup_corrupt",
                        "Backup artifact failed integrity verification.").ExecuteAsync(httpContext);
                    return;
                }

                ApplyResponseHeaders(httpContext.Response, includeContentLength: true);
                await LocalFileResponseWriter.WriteAsync(httpContext, localPath, 0, Length, httpContext.RequestAborted);
                Verified = true;
                return;
            }

            ApplyResponseHeaders(httpContext.Response, includeContentLength: false);
            Verified = await CopyVerifiedAsync(httpContext.Response.Body, httpContext.RequestAborted);
            if (Verified != true)
            {
                httpContext.Abort();
            }
        }
    }

    private void ApplyResponseHeaders(HttpResponse response, bool includeContentLength)
    {
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = ContentType;
        if (includeContentLength)
        {
            response.ContentLength = Length;
        }
        response.Headers[Sha256Header] = Sha256;
        response.Headers.CacheControl = "no-store";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(FileName);
        response.Headers.ContentDisposition = disposition.ToString();
    }

    internal static async Task<bool> VerifyLocalFileAsync(string localPath, long expectedLength, string expectedSha256, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            await using var stream = new FileStream(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                StorageStreams.BufferBytes,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > expectedLength)
                {
                    return false;
                }

                hash.AppendData(buffer, 0, read);
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(digest);
            return total == expectedLength
                && string.Equals(Convert.ToHexStringLower(digest), expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_content is not null)
        {
            await _content.DisposeAsync();
        }

        if (_owner is not null)
        {
            await _owner.DisposeAsync();
        }
    }

    private FileStream OpenLocalStream() =>
        new(
            LocalFilePath!,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            StorageStreams.BufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private async Task<bool> CopyVerifiedAsync(Stream destination, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            long copied = 0;
            while (true)
            {
                var read = await Content.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                copied += read;
                if (copied > Length)
                {
                    return false;
                }

                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(digest);
            return copied == Length
                && string.Equals(Convert.ToHexStringLower(digest), Sha256, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
