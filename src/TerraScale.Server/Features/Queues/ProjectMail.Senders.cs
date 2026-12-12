using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Queues;

public sealed partial class ProjectMail
{
    private static readonly JsonSerializerOptions SenderOptions = new(ServerJson.Options)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Sender(string ProjectId, string From, string FromName, string? CaptureDirectory = null,
        string? Host = null, int Port = 587, string? Username = null, string? PasswordFile = null);

    private static Dictionary<string, IMailTransport> LoadSenders(bool local, MailConfig platformMail, TimeProvider clock, ILoggerFactory logs)
    {
        var senders = new Dictionary<string, IMailTransport>(StringComparer.Ordinal);
        var path = Environment.GetEnvironmentVariable("TS_PROJECT_MAIL_FILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            return senders;
        }

        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || new FileInfo(path).Length > 256 * 1024)
        {
            throw new InvalidOperationException("Set TS_PROJECT_MAIL_FILE to an absolute path to a small JSON array.");
        }

        var entries = JsonSerializer.Deserialize<Sender[]>(File.ReadAllBytes(path), SenderOptions) ?? throw InvalidSender();
        var usedFroms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedCaptureDirs = new HashSet<string>(StringComparer.Ordinal);
        var usedPasswordFiles = new HashSet<string>(StringComparer.Ordinal);
        var usedCredentials = new HashSet<string>(StringComparer.Ordinal);
        byte[]? platformPasswordHash = platformMail.Smtp.Enabled && platformMail.Smtp.Password.Length > 0
            ? SHA256.HashData(Encoding.UTF8.GetBytes(platformMail.Smtp.Password))
            : null;

        foreach (var sender in entries)
        {
            if (sender is null || sender.ProjectId is not { Length: 26 } || !sender.ProjectId.All(char.IsAsciiLetterOrDigit)
                || senders.ContainsKey(sender.ProjectId)
                || MailHeaders.ValidateAddress(sender.From) is not null
                || !HasValidDomainLabels(sender.From)
                || !usedFroms.Add(sender.From.Trim())
                || string.IsNullOrWhiteSpace(sender.FromName)
                || MailHeaders.ValidateText(sender.FromName) is not null)
            {
                throw InvalidSender();
            }

            SmtpTransportConfig smtp;
            if (sender.CaptureDirectory is { } directory)
            {
                if (!local || !Path.IsPathFullyQualified(directory) || sender.Host is not null
                    || sender.Username is not null || sender.PasswordFile is not null
                    || !usedCaptureDirs.Add(Path.GetFullPath(directory)))
                {
                    throw InvalidSender();
                }
                smtp = new SmtpTransportConfig("", 0, "", "", false);
            }
            else
            {
                if (local
                    || sender.From.Equals(platformMail.From, StringComparison.OrdinalIgnoreCase)
                    || sender.Host is not { Length: > 0 and <= 253 } host
                    || !IsValidProductionSmtpHost(host)
                    || sender.Port is not (465 or 587)
                    || string.IsNullOrWhiteSpace(sender.Username)
                    || MailHeaders.HasInjection(sender.Username)
                    || sender.Username.Any(char.IsControl)
                    || string.IsNullOrWhiteSpace(sender.PasswordFile)
                    || !Path.IsPathFullyQualified(sender.PasswordFile)
                    || !File.Exists(sender.PasswordFile)
                    || new FileInfo(sender.PasswordFile).Length is <= 0 or > 16 * 1024)
                {
                    throw InvalidSender();
                }

                var canonicalPasswordFile = Path.GetFullPath(sender.PasswordFile);
                var credentialKey = host.ToLowerInvariant() + "\0" + sender.Username.Trim().ToLowerInvariant();
                if (!usedPasswordFiles.Add(canonicalPasswordFile) || !usedCredentials.Add(credentialKey))
                {
                    throw InvalidSender();
                }

                if (platformMail.Smtp.Enabled
                    && host.Equals(platformMail.Smtp.Host, StringComparison.OrdinalIgnoreCase)
                    && sender.Username.Equals(platformMail.Smtp.Username, StringComparison.OrdinalIgnoreCase))
                {
                    throw InvalidSender();
                }

                var password = File.ReadAllText(sender.PasswordFile).TrimEnd('\r', '\n');
                if (string.IsNullOrWhiteSpace(password))
                {
                    throw InvalidSender();
                }

                if (platformPasswordHash is not null
                    && CryptographicOperations.FixedTimeEquals(platformPasswordHash, SHA256.HashData(Encoding.UTF8.GetBytes(password))))
                {
                    throw InvalidSender();
                }

                smtp = new SmtpTransportConfig(host, sender.Port, sender.Username, password, sender.Port == 587);
            }

            var config = new MailConfig(sender.From, sender.FromName, null, smtp, new CloudflareMailConfig("", "", ""),
                sender.CaptureDirectory, MailRoutingStrategy.Failover, smtp.ProviderName, 1, MaxAttempts, TimeSpan.FromSeconds(15));
            senders.Add(sender.ProjectId, sender.CaptureDirectory is not null
                ? new CaptureMailTransport(config, clock, logs.CreateLogger<CaptureMailTransport>())
                : new SmtpMailTransport(config, clock, logs.CreateLogger<SmtpMailTransport>()));
        }
        return senders;
    }

    private static bool IsValidProductionSmtpHost(string host)
    {
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || MailHeaders.IsLoopbackHost(host))
        {
            return false;
        }

        var trimmed = host.TrimEnd('.');
        if (trimmed.Length == 0
            || trimmed.StartsWith('.')
            || trimmed.Contains("..", StringComparison.Ordinal)
            || !trimmed.Contains('.', StringComparison.Ordinal)
            || trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool HasValidDomainLabels(string address)
    {
        var at = address.LastIndexOf('@');
        if (at <= 0 || at >= address.Length - 1)
        {
            return false;
        }

        var domain = address.AsSpan(at + 1);
        return !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..", StringComparison.Ordinal);
    }

    private static InvalidOperationException InvalidSender() =>
        new("Invalid TS_PROJECT_MAIL_FILE entry. Use one sender per project, local capture in development, and separate TLS SMTP credentials in production.");
}
