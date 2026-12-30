using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardOptions(
    Uri ApiBaseUri,
    Uri PublicUri,
    string PlatformProjectId,
    bool GoogleEnabled,
    bool GitHubEnabled,
    bool StripeEnabled,
    long MaxUploadBytes,
    string ConsoleSecret)
{
    public const string ConsoleHeader = "X-TerraScale-Console-Internal";

    public bool HostingEnabled { get; init; } = true;

    public bool ContainersEnabled { get; init; } = true;

    public bool ContainerUsageEnabled { get; init; } = true;

    public bool ChannelsEnabled { get; init; }

    private const int ConsoleSecretBytes = 32;

    public static DashboardOptions ForLoopback(
        int port,
        string publicUrl,
        string platformProjectId,
        bool googleEnabled,
        bool gitHubEnabled,
        bool stripeEnabled,
        long maxUploadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxUploadBytes, 0L);
        var api = new Uri($"http://127.0.0.1:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/", UriKind.Absolute);
        var publicUri = Uri.TryCreate(publicUrl, UriKind.Absolute, out var parsed) ? parsed : api;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(ConsoleSecretBytes));
        return new DashboardOptions(api, publicUri, platformProjectId, googleEnabled, gitHubEnabled, stripeEnabled, maxUploadBytes, secret);
    }

    public bool IsConsoleInternal(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Request.Headers.TryGetValue("X-TS-Public", out var forwarded) && forwarded.Count > 0)
        {
            return false;
        }

        if (context.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local))
        {
            return false;
        }

        var presented = context.Request.Headers[ConsoleHeader];
        if (presented.Count != 1 || presented[0] is not { Length: > 0 } value || ConsoleSecret.Length == 0)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(ConsoleSecret));
    }

    public bool IsFirstPaint(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Headers.ContainsKey(FirstPaint.RequestHeader) && IsConsoleInternal(context);
    }

    public override string ToString() => $"DashboardOptions {{ PublicUri = {PublicUri} }}";
}
