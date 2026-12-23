namespace TerraScale.Server.Features.Discovery;

internal static class DiscoveryText
{
    public static string Origin(ServerConfig config) =>
        string.IsNullOrWhiteSpace(config.PublicUrl) ? "https://terrascale.tech" : config.PublicUrl.TrimEnd('/');

    public static IResult Send(HttpContext context, byte[] payload, string contentType)
    {
        var response = context.Response;
        response.Headers.CacheControl = "public, max-age=3600";
        response.Headers.Vary = "Accept-Encoding";
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            return Results.Bytes(payload, contentType);
        }

        response.ContentType = contentType;
        response.ContentLength = payload.Length;
        return Results.Empty;
    }
}
