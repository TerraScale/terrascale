using System.Text;
using Microsoft.Net.Http.Headers;

namespace TerraScale.Server.Features.Hosting.Edge.Updates;

internal sealed class AppUpdateStage : IAppEdgeStage
{
    public int Order => 7;

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        var script = string.Equals(request.Path, AppUpdateScript.ScriptPath, StringComparison.Ordinal);
        if (!script && !string.Equals(request.Path, AppUpdateScript.VersionPath, StringComparison.Ordinal))
        {
            return false;
        }

        var http = request.Http;
        var headers = http.Response.Headers;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            headers[HeaderNames.Allow] = "GET, HEAD";
            return true;
        }

        if (script)
        {
            headers[HeaderNames.CacheControl] = "public, max-age=3600";
            headers[HeaderNames.ETag] = AppUpdateScript.ETag;
            if (http.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var known)
                && string.Equals(known.ToString().Trim(), AppUpdateScript.ETag, StringComparison.Ordinal))
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return true;
            }

            await WriteAsync(http, AppUpdateScript.ContentType, AppUpdateScript.Bytes, cancellationToken).ConfigureAwait(false);
            return true;
        }

        headers[HeaderNames.CacheControl] = "no-store";
        await WriteAsync(http, "text/plain; charset=utf-8", Encoding.ASCII.GetBytes(request.Release.Release.Version), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static async ValueTask WriteAsync(HttpContext http, string contentType, byte[] body, CancellationToken cancellationToken)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = contentType;
        http.Response.ContentLength = body.Length;
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await http.Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
    }
}
