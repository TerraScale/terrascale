using System.Globalization;

namespace TerraScale.Server.Infrastructure.ObjectStorage;

public enum S3BackendMode
{
    Disabled,
    LocalDisk,
    RemoteS3,
}

public sealed record S3Config(
    S3BackendMode Mode,
    Uri? Endpoint,
    string Region,
    string Bucket,
    string AccessKey,
    string SecretKey,
    string Prefix,
    bool ForcePathStyle,
    string LocalDirectory,
    TimeSpan RequestTimeout,
    TimeSpan TransferTimeout)
{
    public const string DefaultRegion = "us-east-1";

    public const string DefaultLocalBucket = "terrascale";

    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan DefaultTransferTimeout = TimeSpan.FromMinutes(30);

    public bool IsEnabled => Mode != S3BackendMode.Disabled;

    public static S3Config Disabled { get; } = new(
        S3BackendMode.Disabled,
        null,
        DefaultRegion,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        true,
        string.Empty,
        DefaultRequestTimeout,
        DefaultTransferTimeout);

    public static S3Config FromEnvironment()
    {
        var endpointRaw = Read("TS_S3_ENDPOINT");
        var region = Read("TS_S3_REGION") is { Length: > 0 } r ? r : DefaultRegion;
        var bucket = Read("TS_S3_BUCKET");
        var accessKey = Read("TS_S3_ACCESS_KEY");
        var secretKey = Read("TS_S3_SECRET_KEY");
        var prefix = NormalizePrefix(Read("TS_S3_PREFIX"));
        if (S3KeyRules.ValidatePrefix(prefix) is { } prefixError)
        {
            throw new InvalidOperationException($"TS_S3_PREFIX is invalid: {prefixError}");
        }
        var forcePathStyle = ParseBool(Read("TS_S3_FORCE_PATH_STYLE"), true);
        var localDir = Read("TS_S3_LOCAL_DIR");
        var requestTimeout = ParseSeconds(Read("TS_S3_REQUEST_TIMEOUT_SECONDS"), DefaultRequestTimeout);
        var transferTimeout = ParseSeconds(Read("TS_S3_TRANSFER_TIMEOUT_SECONDS"), DefaultTransferTimeout);

        if (endpointRaw.Length > 0)
        {
            if (!Uri.TryCreate(endpointRaw, UriKind.Absolute, out var endpoint)
                || (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp)
                || endpoint.Query.Length > 0)
            {
                throw new InvalidOperationException($"TS_S3_ENDPOINT '{endpointRaw}' must be an absolute http(s) URL without a query string.");
            }

            var missing = new List<string>(3);
            if (bucket.Length == 0)
            {
                missing.Add("TS_S3_BUCKET");
            }

            if (accessKey.Length == 0)
            {
                missing.Add("TS_S3_ACCESS_KEY");
            }

            if (secretKey.Length == 0)
            {
                missing.Add("TS_S3_SECRET_KEY");
            }

            if (missing.Count > 0)
            {
                throw new InvalidOperationException($"TS_S3_ENDPOINT is set but {string.Join(", ", missing)} missing.");
            }

            if (!S3KeyRules.IsValidBucketName(bucket))
            {
                throw new InvalidOperationException($"TS_S3_BUCKET '{bucket}' is not a valid bucket name.");
            }

            return new S3Config(
                S3BackendMode.RemoteS3,
                endpoint,
                region,
                bucket,
                accessKey,
                secretKey,
                prefix,
                forcePathStyle,
                string.Empty,
                requestTimeout,
                transferTimeout);
        }

        if (localDir.Length > 0)
        {
            var localBucket = bucket.Length > 0 ? bucket : DefaultLocalBucket;
            if (!S3KeyRules.IsValidBucketName(localBucket))
            {
                throw new InvalidOperationException($"TS_S3_BUCKET '{localBucket}' is not a valid bucket name.");
            }

            return new S3Config(
                S3BackendMode.LocalDisk,
                null,
                region,
                localBucket,
                string.Empty,
                string.Empty,
                prefix,
                forcePathStyle,
                Path.GetFullPath(localDir),
                requestTimeout,
                transferTimeout);
        }

        return Disabled;
    }

    public static string NormalizePrefix(string prefix)
    {
        var trimmed = prefix.Replace('\\', '/').Trim('/');
        return trimmed.Length == 0 ? string.Empty : $"{trimmed}/";
    }

    public string ToObjectKey(string key) => $"{Prefix}{key}";

    public string FromObjectKey(string objectKey) =>
        Prefix.Length > 0 && objectKey.StartsWith(Prefix, StringComparison.Ordinal)
            ? objectKey[Prefix.Length..]
            : objectKey;

    public override string ToString() =>
        $"S3Config {{ Mode = {Mode}, Endpoint = {Endpoint}, Region = {Region}, Bucket = {Bucket}, Prefix = {Prefix}, ForcePathStyle = {ForcePathStyle}, LocalDirectory = {LocalDirectory} }}";

    private static string Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : string.Empty;

    private static bool ParseBool(string raw, bool fallback) => raw.ToUpperInvariant() switch
    {
        "1" or "TRUE" or "YES" or "ON" => true,
        "0" or "FALSE" or "NO" or "OFF" => false,
        _ => fallback,
    };

    private static TimeSpan ParseSeconds(string raw, TimeSpan fallback) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : fallback;
}
