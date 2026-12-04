using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;

namespace TerraScale.Server.Features.Backups;

public sealed class BackupDownload(Stream content, long length, string sha256, string fileName, IAsyncDisposable? owner = null)
    : IEndpointResponse<BackupDownload>, IAsyncDisposable
{
    public const string ContentType = "application/zstd";

    public const string Sha256Header = "X-TerraScale-Sha256";

    private const int CopyBufferBytes = 81920;

    public long Length => length;

    public string Sha256 => sha256;

    public string FileName => fileName;

    public Stream Content => content;

    public bool? Verified { get; private set; }

    static void IEndpointResponse<BackupDownload>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        addProduces(typeof(byte[]), StatusCodes.Status200OK, ContentType);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        await using (this)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = ContentType;
            response.ContentLength = length;
            response.Headers[Sha256Header] = sha256;
            response.Headers.CacheControl = "no-store";
            response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(fileName);
            response.Headers.ContentDisposition = disposition.ToString();
            Verified = await CopyVerifiedAsync(response.Body, httpContext.RequestAborted);
            if (Verified != true)
            {
                httpContext.Abort();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await content.DisposeAsync();
        if (owner is not null)
        {
            await owner.DisposeAsync();
        }
    }

    private async Task<bool> CopyVerifiedAsync(Stream destination, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[CopyBufferBytes];
        long copied = 0;
        while (true)
        {
            var read = await content.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            copied += read;
            if (copied > length)
            {
                return false;
            }

            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return copied == length
            && string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase);
    }
}
