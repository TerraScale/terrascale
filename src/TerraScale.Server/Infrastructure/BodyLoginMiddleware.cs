using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;

namespace TerraScale.Server.Infrastructure;

public sealed class BodyLoginMiddleware(RequestDelegate next, RequestAuth auth)
{
    public const long FreeBytes = 16L * 1024;
    public const long OpenRouteBytes = 64L * 1024;

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (request.ContentLength is <= FreeBytes
            || context.Features.Get<IHttpRequestBodyDetectionFeature>() is not { CanHaveBody: true }
            || context.GetEndpoint() is not { } endpoint
            || request.Path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase)
            || request.Path.StartsWithSegments("/v2", StringComparison.OrdinalIgnoreCase)
            || request.Path.StartsWithSegments("/fn", StringComparison.OrdinalIgnoreCase))
        {
            return next(context);
        }

        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            return RequestBodyLimits.IsUploadRoute(request)
                ? next(context)
                : RequireLoginAsync(context, FreeBytes, static unknown => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, unknown.Code, unknown.Reason));
        }

        return request.ContentLength is <= OpenRouteBytes || HasOwnLimit(context)
            ? next(context)
            : RequireLoginAsync(context, OpenRouteBytes, static _ => RequestAuth.ErrorResult(StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"The request body limit of this route is {OpenRouteBytes} bytes without a login."));
    }

    private static bool HasOwnLimit(HttpContext context) =>
        context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { MaxRequestBodySize: < RequestBodyLimits.GlobalBytes };

    private async Task RequireLoginAsync(HttpContext context, long freeBytes, Func<UnauthorizedCaller, IResult> refuse)
    {
        if (await auth.ResolveCallerAsync(context, context.RequestAborted) is not UnauthorizedCaller unknown)
        {
            await next(context);
        }
        else if (context.Request.ContentLength is null)
        {
            await CountAsync(context, freeBytes, refuse(unknown));
        }
        else
        {
            await RefuseAsync(context, refuse(unknown));
        }
    }

    private async Task CountAsync(HttpContext context, long limit, IResult refusal)
    {
        var original = context.Request.Body;
        await using var counted = new CountedBody(original, limit);
        context.Request.Body = counted;
        try
        {
            await next(context);
        }
        catch (BadHttpRequestException) when (counted.Exceeded && !context.Response.HasStarted)
        {
            await RefuseAsync(context, refusal);
        }
        finally
        {
            context.Request.Body = original;
        }
    }

    private static Task RefuseAsync(HttpContext context, IResult refusal)
    {
        context.Response.Headers.CacheControl = "no-store";
        return refusal.ExecuteAsync(context);
    }

    private sealed class CountedBody(Stream inner, long limit) : Stream
    {
        private long _read;

        public bool Exceeded { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await inner.ReadAsync(buffer, cancellationToken);
            _read += count;
            if (_read <= limit)
            {
                return count;
            }

            Exceeded = true;
            throw new BadHttpRequestException("The request body is larger than this caller may send.", StatusCodes.Status413PayloadTooLarge);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }
    }
}
