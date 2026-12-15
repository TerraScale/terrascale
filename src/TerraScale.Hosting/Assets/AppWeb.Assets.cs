using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    public ValueTask<string?> BrowserEntryAsync(AppKey key, string version, CancellationToken ct) =>
        apps.BrowserEntryAsync(key, version, ct);

    private async ValueTask<bool> AssetAsync(HttpContext context, AppKey key, CancellationToken ct)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        if (!path.StartsWith(AppAssets.Prefix + "/", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path.AsSpan(AppAssets.Prefix.Length + 1);
        var separator = rest.IndexOf('/');
        if (separator < 0)
        {
            return false;
        }

        var version = rest[..separator].ToString();
        var found = await apps.GetAssetAsync(key, version, rest[(separator + 1)..].ToString(), ct);
        if (found is AppAssetsAbsent)
        {
            return false;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            context.Response.Headers.Allow = "GET, HEAD";
            await ErrorAsync(context, new HostingError(405, "method_not_allowed", "Use GET to load application assets."));
            return true;
        }

        await (found switch
        {
            AppAsset asset => SendAssetAsync(context, version, asset),
            AppAssetsAbsent => Task.CompletedTask,
            HostingError error => ErrorAsync(context, error),
        });
        return true;
    }

    private static Task SendAssetAsync(HttpContext context, string version, AppAsset asset)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "public, max-age=31536000, immutable";
        headers["X-App-Version"] = version;
        return Results.Bytes(asset.Bytes, asset.MediaType, entityTag: new EntityTagHeaderValue($"\"{version}\""))
            .ExecuteAsync(context);
    }
}
