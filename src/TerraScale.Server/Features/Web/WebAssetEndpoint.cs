using System.Reflection;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web;

public readonly record struct DiskAssetMissing(string Path);

public readonly union DiskAssetOutcome(byte[], DiskAssetMissing);

public sealed class WebAssetEndpoint(IWebHostEnvironment environment) : EndpointWithoutRequest<IResult>
{
    private const string ShortCache = "public, max-age=300";
    private const string ImmutableCache = "public, max-age=31536000, immutable";
    private const string SvgCache = "public, max-age=86400";

    public override void Configure()
    {
        Get("/web/{name}");
        AllowAnonymous();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var name = WebSession.RouteValue(HttpContext, "name");
        return name switch
        {
            "app.css" => await ServeTextAsync(name, WebAssetBundle.AppCssBytes, "text/css; charset=utf-8", ShortCache, cancellationToken),
            "datastar.js" => await ServeTextAsync(
                name,
                WebAssetBundle.DatastarJsBytes,
                "text/javascript; charset=utf-8",
                ImmutableCache,
                cancellationToken),
            "logo-terrascale-white.svg" or "logo-icon-blue.svg" => ServeEmbeddedSvg($"TerraScale.Server.Assets.{name}"),
            _ => Results.NotFound(),
        };
    }

    private async ValueTask<IResult> ServeTextAsync(
        string name,
        ReadOnlyMemory<byte> bundled,
        string contentType,
        string cacheControl,
        CancellationToken cancellationToken)
    {
        var outcome = await ReadDiskAssetAsync(Path.Combine(environment.ContentRootPath, "wwwroot", name), cancellationToken);
        HttpContext.Response.Headers.CacheControl = cacheControl;
        return outcome switch
        {
            byte[] bytes => Results.Bytes(bytes, contentType),
            DiskAssetMissing => Results.Bytes(bundled, contentType),
            null => Results.Bytes(bundled, contentType),
        };
    }

    private IResult ServeEmbeddedSvg(string resourceName)
    {
        if (Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName) is not { } stream)
        {
            return Results.NotFound();
        }

        HttpContext.Response.Headers.CacheControl = SvgCache;
        return Results.Stream(stream, "image/svg+xml");
    }

    private static async ValueTask<DiskAssetOutcome> ReadDiskAssetAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return new DiskAssetMissing(path);
        }

        try
        {
            return await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (IOException)
        {
            return new DiskAssetMissing(path);
        }
        catch (UnauthorizedAccessException)
        {
            return new DiskAssetMissing(path);
        }
    }
}
