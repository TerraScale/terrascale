namespace TerraScale.Ui.Components;

public static class RegionLatency
{
    public static string? HealthUrl(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            ? $"{uri.GetLeftPart(UriPartial.Authority)}/health"
            : null;
}
