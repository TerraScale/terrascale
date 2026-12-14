using Microsoft.Net.Http.Headers;

namespace TerraScale.Server.Features.Files;

public static class ObjectContentTypes
{
    public const string Default = "application/octet-stream";

    private const int MaxLength = 255;

    public static string Normalize(string? candidate)
    {
        if (candidate is not { Length: > 0 and <= MaxLength } value
            || !MediaTypeHeaderValue.TryParse(value, out var parsed)
            || parsed.Type.AsSpan().Contains('*')
            || parsed.SubType.AsSpan().Contains('*'))
        {
            return Default;
        }

        var normalized = parsed.ToString();
        return normalized.Length <= MaxLength ? normalized : Default;
    }
}
