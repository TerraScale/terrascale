using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Live;

public sealed class LiveWriterMiddleware(RequestDelegate next)
{
    public const string StreamHeader = "X-TerraScale-Live-Stream";

    private const int MaxStreamIdLength = 64;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            return next(context);
        }

        if (HttpMethods.IsPost(method))
        {
            if (ParsedDatabaseRouteFeature.GetOrParse(context) is { } parsed
                && (parsed.IsReadOnlyPostPath || parsed.IsCountEndpoint))
            {
                return next(context);
            }
        }
        else if (!HttpMethods.IsPut(method) && !HttpMethods.IsPatch(method) && !HttpMethods.IsDelete(method))
        {
            return next(context);
        }

        if (!context.Request.Headers.TryGetValue(StreamHeader, out var values) || values.Count == 0)
        {
            return next(context);
        }

        var streamId = values.Count == 1 ? values[0] : values.ToString();
        return streamId is { Length: > 0 and <= MaxStreamIdLength }
            ? InvokeWriterAsync(context, streamId)
            : next(context);
    }

    private async Task InvokeWriterAsync(HttpContext context, string streamId)
    {
        await next(context);
        if (context.Response.StatusCode is < 200 or > 299
            || context.RequestServices.GetService<LiveRegistry>() is not { } registry
            || context.RequestServices.GetService<RequestAuth>() is not { } auth)
        {
            return;
        }

        var caller = await auth.ResolveCallerAsync(context, context.RequestAborted);
        var key = caller switch
        {
            AuthenticatedApiKey apiKey => $"k:{apiKey.KeyId}",
            AuthenticatedUser user => $"u:{user.UserId}",
            UnauthorizedCaller => null,
        };
        if (key is not null)
        {
            registry.RequestWatermark(streamId, key);
        }
    }
}
