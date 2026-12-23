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
}

internal static class RazorResponses
{
    internal static int ValidStatus(int statusCode) =>
        statusCode is < 100 or > 599
            ? throw new ArgumentOutOfRangeException(nameof(statusCode), "The response status code must be between 100 and 599.")
            : statusCode;
}
