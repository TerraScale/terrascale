using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Dashboard.Runtime;

public sealed record DashboardOptions(
    Uri ApiBaseUri,
    Uri PublicUri,
    string Region,
    string Node,
    bool GoogleEnabled,
    bool GitHubEnabled,
    bool StripeEnabled,
    long MaxUploadBytes,
    string ConsoleSecret)
{
    public const long MultipartOverheadBytes = 1_048_576L;

    public const string ConsoleHeader = "X-TerraScale-Console-Internal";

    private const int ConsoleSecretBytes = 32;

    public static DashboardOptions ForLoopback(
        int port,
        string publicUrl,
        string region,
        string node,
        bool googleEnabled,
        bool gitHubEnabled,
        bool stripeEnabled,
        long maxUploadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxUploadBytes, 0L);
        var api = new Uri($"http://127.0.0.1:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}/", UriKind.Absolute);
        var publicUri = Uri.TryCreate(publicUrl, UriKind.Absolute, out var parsed) ? parsed : api;
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(ConsoleSecretBytes));
        return new DashboardOptions(api, publicUri, region, node, googleEnabled, gitHubEnabled, stripeEnabled, maxUploadBytes, secret);
    }

    public const long DefaultRequestBodyBytes = 30_000_000L;

    public const long DefaultMultipartBodyBytes = 134_217_728L;

    public static long RequestBodyLimit(long maxUploadBytes) => Math.Max(DefaultRequestBodyBytes, maxUploadBytes + MultipartOverheadBytes);

    public static long MultipartBodyLimit(long maxUploadBytes) => Math.Max(DefaultMultipartBodyBytes, maxUploadBytes + (2 * MultipartOverheadBytes));

    public bool IsConsoleInternal(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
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

    public override string ToString() => $"DashboardOptions {{ ApiBaseUri = {ApiBaseUri}, PublicUri = {PublicUri}, Region = {Region}, Node = {Node} }}";
}
