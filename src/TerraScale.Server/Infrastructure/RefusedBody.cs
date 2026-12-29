using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

internal static class RefusedBody
{
    private const long MaxDiscardBytes = LargeWrites.MaxBodyBytes;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    public static async ValueTask DiscardAsync(HttpContext context, long declared, TimeProvider time)
    {
        if (declared > MaxDiscardBytes
            || context.Request.Headers.Expect.Count > 0
            || context.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { IsReadOnly: false } bodySize)
        {
            return;
        }

        bodySize.MaxRequestBodySize = declared;
        using var limit = new CancellationTokenSource(MaxWait, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, limit.Token);
        try
        {
            await context.Request.Body.CopyToAsync(Stream.Null, linked.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            return;
        }
    }
}
