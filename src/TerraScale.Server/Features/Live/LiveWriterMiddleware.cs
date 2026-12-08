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
        return (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method))
            && context.Request.Headers[StreamHeader].ToString() is { Length: > 0 and <= MaxStreamIdLength } streamId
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
