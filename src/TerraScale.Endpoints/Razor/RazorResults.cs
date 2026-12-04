using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.HttpResults;

namespace TerraScale.Endpoints.Razor;

public static class RazorResults
{
    public static RazorComponentResult<TComponent> Page<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        int statusCode = StatusCodes.Status200OK)
        where TComponent : IComponent =>
        new(RazorFragmentRenderer.OrEmpty(parameters)) { StatusCode = RazorResponses.ValidStatus(statusCode) };

    public static Razor<TComponent> Fragment<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        int statusCode = StatusCodes.Status200OK)
        where TComponent : IComponent =>
        new(parameters, statusCode);
}

public sealed record RazorPage<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
    IReadOnlyDictionary<string, object?>? Parameters = null,
    int StatusCode = StatusCodes.Status200OK) : IEndpointResponse<RazorPage<TComponent>>
    where TComponent : IComponent
{
    static void IEndpointResponse<RazorPage<TComponent>>.DescribeResponses(Action<Type?, int, string?> addProduces) => RazorResponses.Describe(addProduces);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        return RazorResults.Page<TComponent>(Parameters, StatusCode).ExecuteAsync(httpContext);
    }
}

public sealed record Razor<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TComponent>(
    IReadOnlyDictionary<string, object?>? Parameters = null,
    int StatusCode = StatusCodes.Status200OK) : IEndpointResponse<Razor<TComponent>>
    where TComponent : IComponent
{
    static void IEndpointResponse<Razor<TComponent>>.DescribeResponses(Action<Type?, int, string?> addProduces) => RazorResponses.Describe(addProduces);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var renderer = httpContext.RequestServices.GetRequiredService<RazorFragmentRenderer>();
        var html = await renderer.RenderAsync<TComponent>(Parameters, httpContext.RequestAborted).ConfigureAwait(false);
        var response = httpContext.Response;
        response.StatusCode = RazorResponses.ValidStatus(StatusCode);
        response.ContentType = RazorResponses.HtmlContentType;
        await response.WriteAsync(html, httpContext.RequestAborted).ConfigureAwait(false);
    }
}

internal static class RazorResponses
{
    internal const string HtmlContentType = "text/html; charset=utf-8";

    internal static void Describe(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(string), StatusCodes.Status200OK, "text/html");
    }

    internal static int ValidStatus(int statusCode) =>
        statusCode is < 100 or > 599
            ? throw new ArgumentOutOfRangeException(nameof(statusCode), "The response status code must be between 100 and 599.")
            : statusCode;
}
