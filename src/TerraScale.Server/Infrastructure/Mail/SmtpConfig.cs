using System.Globalization;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed record SmtpConfig(
    string Host,
    int Port,
    string Username,
    string Password,
    string From,
    string FromName,
    bool StartTls,
    string? CaptureDirectory)
{
    public const int DefaultPort = 587;
    public const int ImplicitTlsPort = 465;
    public const string DefaultFrom = "no-reply@terrascale.tech";
    public const string DefaultFromName = "TerraScale";

    public bool SmtpEnabled => Host.Length > 0;

    public bool CaptureEnabled => !SmtpEnabled && CaptureDirectory is { Length: > 0 };

    public bool IsConfigured => SmtpEnabled || CaptureEnabled;

    public bool ImplicitTls => Port == ImplicitTlsPort;

    public static SmtpConfig FromEnvironment()
    {
        var host = Read("TS_SMTP_HOST") ?? string.Empty;
        var port = ReadPort();
        var from = Read("TS_SMTP_FROM") ?? DefaultFrom;
        var fromName = Read("TS_SMTP_FROM_NAME") ?? DefaultFromName;
        if (MailHeaders.ValidateAddress(from) is { } fromProblem)
        {
            throw new InvalidOperationException($"TS_SMTP_FROM is invalid: {fromProblem}");
        }

        if (MailHeaders.ValidateText(fromName) is { } nameProblem)
        {
            throw new InvalidOperationException($"TS_SMTP_FROM_NAME is invalid: {nameProblem}");
        }

        if (host.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new InvalidOperationException("TS_SMTP_HOST must be a host name or IP address.");
        }

        return new SmtpConfig(
            host,
            port,
            ServerConfig.ReadSecret(["TS_SMTP_USERNAME"], ["TS_SMTP_USERNAME_FILE"]),
            ServerConfig.ReadSecret(["TS_SMTP_PASSWORD"], ["TS_SMTP_PASSWORD_FILE"]),
            from,
            fromName,
            ReadBool("TS_SMTP_STARTTLS", fallback: true),
            Read("TS_SMTP_CAPTURE_DIR"));
    }

    private static string? Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw && raw.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static int ReadPort()
    {
        if (Read("TS_SMTP_PORT") is not { } raw)
        {
            return DefaultPort;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port
            : throw new InvalidOperationException($"TS_SMTP_PORT '{raw}' must be a TCP port between 1 and 65535.");
    }

    private static bool ReadBool(string name, bool fallback) => Read(name) switch
    {
        null => fallback,
        var value when value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" => true,
        var value when value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0" => false,
        var value => throw new InvalidOperationException($"{name} '{value}' must be true or false."),
    };
}
