using System.Globalization;
using System.Text;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed record SmtpTransportConfig(
    string Host,
    int Port,
    string Username,
    string Password,
    bool StartTls)
{
    public const int DefaultPort = 587;
    public const int ImplicitTlsPort = 465;

    public bool Enabled => Host.Length > 0;

    public bool ImplicitTls => Port == ImplicitTlsPort;

    public string ProviderName =>
        Host.EndsWith(".oraclecloud.com", StringComparison.OrdinalIgnoreCase)
            ? "oci-smtp"
            : "smtp";

    public override string ToString()
    {
        var builder = new StringBuilder(nameof(SmtpTransportConfig));
        builder.Append(" { Host = ").Append(Host);
        builder.Append(", Port = ").Append(Port.ToString(CultureInfo.InvariantCulture));
        builder.Append(", Username = ").Append(Username);
        builder.Append(", Password = [redacted]");
        builder.Append(", StartTls = ").Append(StartTls);
        builder.Append(" }");
        return builder.ToString();
    }
}

public sealed record CloudflareMailConfig(
    string AccountId,
    string ApiToken,
    string BaseUrl)
{
    public const string DefaultBaseUrl = "https://api.cloudflare.com";

    public bool Enabled => AccountId.Length > 0 && ApiToken.Length > 0;

    public override string ToString() =>
        $"{nameof(CloudflareMailConfig)} {{ AccountId = {AccountId}, ApiToken = [redacted], BaseUrl = {BaseUrl} }}";
}

public sealed record MailConfig(
    string From,
    string FromName,
    string? ReplyTo,
    SmtpTransportConfig Smtp,
    CloudflareMailConfig Cloudflare,
    string? CaptureDirectory,
    MailRoutingStrategy Strategy,
    string PrimaryProvider,
    int MaxConcurrency,
    int MaxAttempts,
    TimeSpan StepTimeout)
{
    public const string DefaultFrom = "no-reply@terrascale.tech";
    public const string DefaultFromName = "TerraScale";
    public const int DefaultMaxConcurrency = 4;
    public const int DefaultMaxAttempts = 8;
    public const int DefaultTimeoutSeconds = 10;

    public bool HasLiveProvider => Cloudflare.Enabled || Smtp.Enabled;

    public bool CaptureEnabled => !HasLiveProvider && CaptureDirectory is { Length: > 0 };

    public bool IsConfigured => HasLiveProvider || CaptureEnabled;

    public static MailConfig FromEnvironment()
    {
        var from = ReadFirst("TS_MAIL_FROM", "TS_SMTP_FROM") ?? new Setting("TS_MAIL_FROM", DefaultFrom);
        if (MailHeaders.ValidateAddress(from.Value) is { } fromProblem)
        {
            throw new InvalidOperationException($"{from.Name} is invalid: {fromProblem}");
        }

        var fromName = ReadFirst("TS_MAIL_FROM_NAME", "TS_SMTP_FROM_NAME") ?? new Setting("TS_MAIL_FROM_NAME", DefaultFromName);
        if (MailHeaders.ValidateText(fromName.Value) is { } nameProblem)
        {
            throw new InvalidOperationException($"{fromName.Name} is invalid: {nameProblem}");
        }

        var replyTo = ReadFirst("TS_MAIL_REPLY_TO", "TS_SMTP_REPLY_TO");
        if (replyTo is { } reply && MailHeaders.ValidateAddress(reply.Value) is { } replyProblem)
        {
            throw new InvalidOperationException($"{reply.Name} is invalid: {replyProblem}");
        }

        var host = Read("TS_SMTP_HOST") ?? string.Empty;
        if (host.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new InvalidOperationException("TS_SMTP_HOST must be a host name or IP address.");
        }

        var smtp = new SmtpTransportConfig(
            host,
            ReadInt("TS_SMTP_PORT", SmtpTransportConfig.DefaultPort, 1, 65535),
            ServerConfig.ReadSecret(["TS_SMTP_USERNAME"], ["TS_SMTP_USERNAME_FILE"], allowEmpty: true),
            ServerConfig.ReadSecret(["TS_SMTP_PASSWORD"], ["TS_SMTP_PASSWORD_FILE"], allowEmpty: true),
            ReadBool("TS_SMTP_STARTTLS", fallback: true));

        var cfAccountId = Read("TS_CF_ACCOUNT_ID") ?? string.Empty;
        var cfApiToken = ServerConfig.ReadSecret(["TS_CF_API_TOKEN"], ["TS_CF_API_TOKEN_FILE"], allowEmpty: true);
        if ((cfAccountId.Length > 0) != (cfApiToken.Length > 0))
        {
            throw new InvalidOperationException("TS_CF_ACCOUNT_ID and TS_CF_API_TOKEN must both be set to enable Cloudflare Email Service.");
        }

        if (cfAccountId.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '/'))
        {
            throw new InvalidOperationException("TS_CF_ACCOUNT_ID contains invalid characters.");
        }

        var cfBaseUrl = Read("TS_CF_API_BASE_URL") ?? CloudflareMailConfig.DefaultBaseUrl;
        if (!Uri.TryCreate(cfBaseUrl, UriKind.Absolute, out var parsedBase) || (parsedBase.Scheme != Uri.UriSchemeHttps && parsedBase.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"TS_CF_API_BASE_URL '{cfBaseUrl}' must be an absolute HTTP or HTTPS URL.");
        }

        if (parsedBase.Scheme != Uri.UriSchemeHttps && !MailHeaders.IsLoopbackHost(parsedBase.Host))
        {
            throw new InvalidOperationException("TS_CF_API_BASE_URL must use HTTPS unless it points at a loopback host.");
        }

        var cloudflare = new CloudflareMailConfig(cfAccountId, cfApiToken, cfBaseUrl.TrimEnd('/'));
        var captureDir = Read("TS_MAIL_CAPTURE_DIR") ?? Read("TS_SMTP_CAPTURE_DIR");

        return new MailConfig(
            from.Value,
            fromName.Value,
            replyTo?.Value,
            smtp,
            cloudflare,
            captureDir,
            ReadStrategy(),
            ReadPrimary(),
            ReadInt("TS_MAIL_MAX_CONCURRENCY", DefaultMaxConcurrency, 1, 32),
            ReadInt("TS_MAIL_MAX_ATTEMPTS", DefaultMaxAttempts, 1, 20),
            TimeSpan.FromSeconds(ReadInt("TS_MAIL_TIMEOUT_SECONDS", DefaultTimeoutSeconds, 1, 120)));
    }

    public override string ToString() =>
        $"{nameof(MailConfig)} {{ From = {From}, FromName = {FromName}, ReplyTo = {ReplyTo}, Smtp = {Smtp}, Cloudflare = {Cloudflare}, "
        + $"CaptureDirectory = {CaptureDirectory}, Strategy = {Strategy}, PrimaryProvider = {PrimaryProvider}, MaxConcurrency = {MaxConcurrency}, "
        + $"MaxAttempts = {MaxAttempts}, StepTimeout = {StepTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)}s }}";

    private readonly record struct Setting(string Name, string Value);

    private static Setting? ReadFirst(string primary, string legacy)
    {
        if (Read(primary) is { } primaryValue)
        {
            return new Setting(primary, primaryValue);
        }

        return Read(legacy) is { } legacyValue ? new Setting(legacy, legacyValue) : null;
    }

    private static string? Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw && raw.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static int ReadInt(string name, int fallback, int min, int max)
    {
        if (Read(name) is not { } raw)
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException($"{name} '{raw}' must be an integer between {min} and {max}.");
    }

    private static bool ReadBool(string name, bool fallback) => Read(name) switch
    {
        null => fallback,
        var value when value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" => true,
        var value when value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0" => false,
        var value => throw new InvalidOperationException($"{name} '{value}' must be true or false."),
    };

    private static MailRoutingStrategy ReadStrategy() => Read("TS_MAIL_STRATEGY") switch
    {
        null => MailRoutingStrategy.Failover,
        var value when value.Equals("failover", StringComparison.OrdinalIgnoreCase) => MailRoutingStrategy.Failover,
        var value when value.Equals("round_robin", StringComparison.OrdinalIgnoreCase) || value.Equals("round-robin", StringComparison.OrdinalIgnoreCase) => MailRoutingStrategy.RoundRobin,
        var value => throw new InvalidOperationException($"TS_MAIL_STRATEGY '{value}' must be 'failover' or 'round_robin'."),
    };

    private static string ReadPrimary() => Read("TS_MAIL_PRIMARY") switch
    {
        null => "cloudflare",
        var value when value.Equals("cloudflare", StringComparison.OrdinalIgnoreCase) => "cloudflare",
        var value when value.Equals("smtp", StringComparison.OrdinalIgnoreCase) || value.Equals("oci", StringComparison.OrdinalIgnoreCase) || value.Equals("oci-smtp", StringComparison.OrdinalIgnoreCase) => "smtp",
        var value => throw new InvalidOperationException($"TS_MAIL_PRIMARY '{value}' must be 'cloudflare' or 'smtp'."),
    };
}
