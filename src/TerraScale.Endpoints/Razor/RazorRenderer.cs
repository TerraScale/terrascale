using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;

namespace TerraScale.Endpoints.Razor;

public sealed class RazorFragmentRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : IAsyncDisposable
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>(StringComparer.Ordinal);

    private readonly Lock gate = new();
    private HtmlRenderer? renderer;
    private bool disposed;

    public async ValueTask<string> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        cancellationToken.ThrowIfCancellationRequested();
        var html = Renderer();
        var view = ToParameterView(parameters);
        return await html.Dispatcher.InvokeAsync(async () =>
        {
            var root = await html.RenderComponentAsync<TComponent>(view).ConfigureAwait(false);
            return root.ToHtmlString();
        }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        HtmlRenderer? owned;
        lock (gate)
        {
            disposed = true;
            owned = renderer;
            renderer = null;
        }

        if (owned is not null)
        {
            await owned.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static ParameterView ToParameterView(IReadOnlyDictionary<string, object?>? parameters) =>
        parameters is null or { Count: 0 }
            ? ParameterView.Empty
            : ParameterView.FromDictionary(parameters as IDictionary<string, object?> ?? new Dictionary<string, object?>(parameters, StringComparer.Ordinal));

    internal static IReadOnlyDictionary<string, object?> OrEmpty(IReadOnlyDictionary<string, object?>? parameters) => parameters ?? NoParameters;

    private HtmlRenderer Renderer()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return renderer ??= new HtmlRenderer(services, loggerFactory);
        }
    }
}
