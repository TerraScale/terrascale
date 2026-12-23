using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public sealed class StaticAssetVersionMiddleware(RequestDelegate next, DashboardAssets assets)
{
    public const string VersionHeader = "X-TS-Assets";
    public const string FallbackHeader = "X-TS-Asset-Fallback";
    private const string NoStore = "no-store";
    private const string ConsolePath = "/app";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var console = request.Path.StartsWithSegments(ConsolePath, StringComparison.OrdinalIgnoreCase);
        var asset = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
            ? assets.Stale(request.Path.Value ?? string.Empty)
            : new NotFingerprinted();
        var fallback = false;
        switch (asset)
        {
            case OlderOrNewerAsset older:
                request.Path = older.CurrentRoute;
                fallback = true;
                break;
            case NotFingerprinted:
            case CurrentAsset:
            case UnknownAsset:
                break;
        }

        var fileLike = Path.HasExtension(request.Path.Value);
        var version = console ? assets.Version : string.Empty;
        context.Response.OnStarting(() =>
        {
            var response = context.Response;
            if (console)
            {
                response.Headers[VersionHeader] = version;
            }

            if (fallback)
            {
                response.Headers.CacheControl = NoStore;
                response.Headers[FallbackHeader] = "1";
            }
            else if (fileLike && response.StatusCode == StatusCodes.Status404NotFound)
            {
                response.Headers.CacheControl = NoStore;
            }

            return Task.CompletedTask;
        });
        return next(context);
    }
}
