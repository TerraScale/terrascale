using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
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
        new((writer, cancellationToken) => writer.PatchComponentAsync<TComponent>(parameters, selector, mode, cancellationToken));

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
        return new((writer, cancellationToken) => writer.RedirectAsync(url, cancellationToken));
    }

    public static DatastarResponse Script(string script, bool autoRemove = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(script);
        return new((writer, cancellationToken) => writer.ExecuteScriptAsync(script, autoRemove, cancellationToken));
    }
}

public sealed class DatastarResponse : IEndpointResponse<DatastarResponse>
{
    private readonly Func<DatastarWriter, CancellationToken, ValueTask> handler;

    public DatastarResponse(Func<DatastarWriter, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        this.handler = handler;
    }

    static void IEndpointResponse<DatastarResponse>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(string), StatusCodes.Status200OK, "text/event-stream");
    }

    public DatastarResponse Then(Func<DatastarWriter, CancellationToken, ValueTask> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var first = handler;
        return new(async (writer, cancellationToken) =>
        {
            await first(writer, cancellationToken).ConfigureAwait(false);
            await next(writer, cancellationToken).ConfigureAwait(false);
        });
    }

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var services = httpContext.RequestServices;
        var renderer = services.GetRequiredService<RazorFragmentRenderer>();
        var json = EndpointJson.GetSerializerOptions(services);
        return new SseResult((client, cancellationToken) =>
            handler(new DatastarWriter(client, renderer, json), cancellationToken).AsTask()).ExecuteAsync(httpContext);
    }
}
