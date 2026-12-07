using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Live;

public sealed class LiveWriterMiddleware(RequestDelegate next)
{
    public const string StreamHeader = "X-TerraScale-Live-Stream";

    private const int MaxStreamIdLength = 64;

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await next(context);
        if (!HttpMethods.IsPost(context.Request.Method)
            && !HttpMethods.IsPut(context.Request.Method)
            && !HttpMethods.IsPatch(context.Request.Method)
            && !HttpMethods.IsDelete(context.Request.Method))
        {
            return;
        }

        if (context.Response.StatusCode is < 200 or > 299
            || context.Request.Headers[StreamHeader].ToString() is not { Length: > 0 and <= MaxStreamIdLength } streamId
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
