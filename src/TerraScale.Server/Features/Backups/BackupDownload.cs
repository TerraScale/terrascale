using Microsoft.Net.Http.Headers;

namespace TerraScale.Server.Features.Backups;

public sealed class BackupDownload(Stream content, long length, string sha256, string fileName) : IResult, IAsyncDisposable
{
    public const string ContentType = "application/zstd";

    public const string Sha256Header = "X-TerraScale-Sha256";

    public long Length => length;

    public string Sha256 => sha256;

    public string FileName => fileName;

    public Stream Content => content;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        await using (content)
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
            await content.CopyToAsync(response.Body, httpContext.RequestAborted);
        }
    }

    public ValueTask DisposeAsync() => content.DisposeAsync();
}
