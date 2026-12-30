using System.Text;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Edge;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public static class AppPreviewHeaders
{
    public const string RobotsHeaderName = "X-Robots-Tag";
    public const string RobotsHeaderValue = "noindex, nofollow, noarchive";
    public const string RobotsTxtBody = "User-agent: *\nDisallow: /\n";
    private static readonly byte[] RobotsTxtBytes = Encoding.UTF8.GetBytes(RobotsTxtBody);

    public static void Apply(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers[RobotsHeaderName] = RobotsHeaderValue;
    }

    public static async ValueTask<bool> TryHandlePreviewAsync(
        AppOrigins origins,
        HttpContext context,
        string host,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origins);
        ArgumentNullException.ThrowIfNull(context);
        if (!AppPreviewAddress.IsPreviewHost(origins, host))
        {
            return false;
        }

        Apply(context.Response);
        var method = context.Request.Method;
        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            && string.Equals(path, "/robots.txt", StringComparison.OrdinalIgnoreCase))
        {
            await WriteRobotsTxtAsync(context, cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    internal static async ValueTask WriteRobotsTxtAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/plain; charset=utf-8";
        Apply(response);
        response.ContentLength = RobotsTxtBytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(RobotsTxtBytes, cancellationToken).ConfigureAwait(false);
        }
    }
}

internal sealed class AppPreviewEdgeStage(AppOrigins origins) : IAppEdgeStage
{
    public int Order => 5;

    public ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken) =>
        AppPreviewHeaders.TryHandlePreviewAsync(origins, request.Http, request.Host, request.Path, cancellationToken);
}
