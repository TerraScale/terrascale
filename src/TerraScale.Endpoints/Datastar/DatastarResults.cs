using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using StarFederation.Datastar.FSharp;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Endpoints.Datastar;

public static class DatastarResults
{
    public static DatastarResponse Stream(Func<DatastarWriter, CancellationToken, ValueTask> handler) => new(handler);

    public static DatastarResponse Patch<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        string? selector = null,
        DatastarPatchMode mode = DatastarPatchMode.Outer)
        where TComponent : IComponent =>
        new(async (context, cancellationToken) =>
        {
            var html = await context.RequestServices.GetRequiredService<RazorFragmentRenderer>()
                .RenderAsync<TComponent>(parameters, cancellationToken)
                .ConfigureAwait(false);
            return (writer, token) => writer.PatchElementsAsync(html, selector, mode, token);
        });

    public static DatastarResponse Elements(string html, string? selector = null, DatastarPatchMode mode = DatastarPatchMode.Outer)
    {
        ArgumentNullException.ThrowIfNull(html);
        return new((writer, cancellationToken) => writer.PatchElementsAsync(html, selector, mode, cancellationToken));
    }

    public static DatastarResponse Remove(string selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        return new((writer, cancellationToken) => writer.RemoveElementsAsync(selector, cancellationToken));
    }

    public static DatastarResponse Signals(object signals, bool onlyIfMissing = false)
    {
        ArgumentNullException.ThrowIfNull(signals);
        return new((writer, cancellationToken) => writer.PatchSignalsAsync(signals, onlyIfMissing, cancellationToken));
    }

    public static DatastarResponse Redirect(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!DatastarWriter.IsSafeRedirect(url))
        {
            throw new ArgumentException("Datastar redirects must be a relative path or an absolute http(s) URL.", nameof(url));
        }

        return new((writer, cancellationToken) => writer.RedirectAsync(url, cancellationToken));
    }

    public static DatastarResponse Status(int statusCode, string message)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(statusCode, StatusCodes.Status400BadRequest);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new(statusCode, message);
    }

    public static DatastarResponse Script(string script, bool autoRemove = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        return new((writer, cancellationToken) => writer.ExecuteScriptAsync(script, autoRemove, cancellationToken));
    }
}

public sealed class DatastarResponse : IEndpointResponse<DatastarResponse>
{
    private readonly Func<HttpContext, CancellationToken, ValueTask<Func<DatastarWriter, CancellationToken, ValueTask>>> prepare;

    private readonly int rejectStatus;

    private readonly string? rejectMessage;

    public DatastarResponse(Func<DatastarWriter, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        prepare = (_, _) => ValueTask.FromResult(handler);
    }

    internal DatastarResponse(Func<HttpContext, CancellationToken, ValueTask<Func<DatastarWriter, CancellationToken, ValueTask>>> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        this.prepare = prepare;
    }

    internal DatastarResponse(int statusCode, string message)
    {
        prepare = static (_, _) => ValueTask.FromResult<Func<DatastarWriter, CancellationToken, ValueTask>>(static (_, _) => ValueTask.CompletedTask);
        rejectStatus = statusCode;
        rejectMessage = message;
    }

    static void IEndpointResponse<DatastarResponse>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(string), StatusCodes.Status200OK, "text/event-stream");
    }

    public DatastarResponse Then(Func<DatastarWriter, CancellationToken, ValueTask> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (rejectMessage is not null)
        {
            return this;
        }

        var first = prepare;
        return new(async (context, cancellationToken) =>
        {
            var head = await first(context, cancellationToken).ConfigureAwait(false);
            return async (writer, token) =>
            {
                await head(writer, token).ConfigureAwait(false);
                await next(writer, token).ConfigureAwait(false);
            };
        });
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (rejectMessage is { } message)
        {
            httpContext.Response.StatusCode = rejectStatus;
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.ContentType = "text/plain; charset=utf-8";
            await httpContext.Response.WriteAsync(message, httpContext.RequestAborted).ConfigureAwait(false);
            return;
        }

        var services = httpContext.RequestServices;
        var stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted, stopping);
        var cancellationToken = linked.Token;
        var handler = await prepare(httpContext, cancellationToken).ConfigureAwait(false);
        var renderer = services.GetRequiredService<RazorFragmentRenderer>();
        var json = EndpointJson.GetSerializerOptions(services);
        await ServerSentEventGenerator.StartServerEventStreamAsync(httpContext.Response, DatastarWriter.StreamHeaders, cancellationToken).ConfigureAwait(false);
        using var writer = new DatastarWriter(httpContext.Response, renderer, json);
        await handler(writer, cancellationToken).ConfigureAwait(false);
    }
}
