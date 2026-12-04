using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Logging;

namespace TerraScale.Endpoints.Razor;

public sealed class RazorFragmentRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
{
    private static readonly IReadOnlyDictionary<string, object?> NoParameters = new Dictionary<string, object?>(StringComparer.Ordinal);

    public async ValueTask<string> RenderAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        cancellationToken.ThrowIfCancellationRequested();
        var view = ToParameterView(parameters);
        await using var html = new HtmlRenderer(services, loggerFactory);
        return await html.Dispatcher.InvokeAsync(async () =>
        {
            var root = await html.RenderComponentAsync<TComponent>(view).ConfigureAwait(false);
            return root.ToHtmlString();
        }).ConfigureAwait(false);
    }

    internal static ParameterView ToParameterView(IReadOnlyDictionary<string, object?>? parameters) =>
        parameters is null or { Count: 0 }
            ? ParameterView.Empty
            : ParameterView.FromDictionary(parameters as IDictionary<string, object?> ?? new Dictionary<string, object?>(parameters, StringComparer.Ordinal));

    internal static IReadOnlyDictionary<string, object?> OrEmpty(IReadOnlyDictionary<string, object?>? parameters) => parameters ?? NoParameters;
}
