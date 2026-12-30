using Microsoft.AspNetCore.Http.HttpResults;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.Abuse;

internal static class AppSuspensionPage
{
    public const string PublicMessage = "This application has been temporarily suspended.";
    private const string ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";

    internal static async Task WriteAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var requestId = AppEdgeHeaders.EnsureRequestId(context);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers["X-Robots-Tag"] = "noindex";
        context.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;

        if (AcceptsHtml(context.Request))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                var page = new RazorComponentResult<AppSuspensionNotice>(new { RequestId = requestId })
                {
                    StatusCode = StatusCodes.Status403Forbidden,
                };
                await page.ExecuteAsync(context).ConfigureAwait(false);
            }

            return;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new { code = AppSuspensionErrorCodes.AppSuspended, message = PublicMessage, requestId },
            HostingJson.Options);
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = payload.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool AcceptsHtml(HttpRequest request)
    {
        if (string.Equals(request.Headers["Sec-Fetch-Mode"], "navigate", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = request.Headers.Accept;
        for (var i = 0; i < accept.Count; i++)
        {
            if (accept[i] is { } value && value.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
