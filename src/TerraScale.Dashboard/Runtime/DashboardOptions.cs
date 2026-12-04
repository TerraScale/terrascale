namespace TerraScale.Dashboard.Runtime;

public sealed record DashboardOptions(
    Uri ApiBaseUri,
    Uri PublicUri,
    string Region,
    string Node,
    bool GoogleEnabled,
    bool GitHubEnabled,
    bool StripeEnabled)
{
    public static DashboardOptions ForLoopback(
        int port,
        string publicUrl,
        string region,
        string node,
        bool googleEnabled,
        bool gitHubEnabled,
        bool stripeEnabled)
    {
        var api = new Uri($"http://127.0.0.1:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/", UriKind.Absolute);
        var publicUri = Uri.TryCreate(publicUrl, UriKind.Absolute, out var parsed) ? parsed : api;
        return new DashboardOptions(api, publicUri, region, node, googleEnabled, gitHubEnabled, stripeEnabled);
    }
}
