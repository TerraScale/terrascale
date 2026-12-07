using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale.Server.Infrastructure.Mail;

public static class MailMime
{
    private const int Base64LineLength = 76;
    private const int MaxMessageIdKeyLength = 64;
    private static readonly SearchValues<char> MessageIdKeyChars =
        SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_.");

    public static string Compose(OutgoingMail mail, MailConfig config, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(mail);
        ArgumentNullException.ThrowIfNull(config);
        var boundary = "ts-alt-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var domain = MailHeaders.DomainOf(config.From);
        var builder = new StringBuilder(mail.Text.Length * 2 + mail.Html.Length * 2 + 1024);
        Header(builder, "From", $"{MailHeaders.EncodeDisplayName(config.FromName)} <{config.From}>");
        Header(builder, "To", $"<{mail.To}>");
        if (config.ReplyTo is { Length: > 0 } replyTo && MailHeaders.ValidateAddress(replyTo) is null)
        {
            Header(builder, "Reply-To", $"<{replyTo}>");
        }

        Header(builder, "Subject", MailHeaders.EncodeText(mail.Subject));
        Header(builder, "Date", now.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture));
        Header(builder, "Message-ID", $"<{MessageIdLocalPart(mail.IdempotencyKey)}@{domain}>");
        Header(builder, "MIME-Version", "1.0");
        Header(builder, "Auto-Submitted", "auto-generated");
        if (mail.IdempotencyKey is { Length: > 0 } idempotencyKey && MailHeaders.IsSafeHeaderToken(idempotencyKey))
        {
            Header(builder, "X-Entity-Ref-ID", idempotencyKey);
        }

        Header(builder, "Content-Type", $"multipart/alternative; boundary=\"{boundary}\"");
        builder.Append("\r\n");
        Part(builder, boundary, "text/plain; charset=utf-8", mail.Text);
        Part(builder, boundary, "text/html; charset=utf-8", mail.Html);
        builder.Append("--").Append(boundary).Append("--\r\n");
        return builder.ToString();
    }

    public static string DotStuff(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var normalized = message.ReplaceLineEndings("\r\n");
        var builder = new StringBuilder(normalized.Length + 16);
        var lineStart = true;
        foreach (var c in normalized)
        {
            if (lineStart && c == '.')
            {
                builder.Append('.');
            }

            builder.Append(c);
            lineStart = c == '\n';
        }

        if (!normalized.EndsWith("\r\n", StringComparison.Ordinal))
        {
            builder.Append("\r\n");
        }

        return builder.ToString();
    }

    private static string MessageIdLocalPart(string? idempotencyKey) =>
        idempotencyKey is { Length: > 0 and <= MaxMessageIdKeyLength } key && !key.AsSpan().ContainsAnyExcept(MessageIdKeyChars)
            ? key
            : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static void Header(StringBuilder builder, string name, string value) =>
        builder.Append(name).Append(": ").Append(value).Append("\r\n");

    private static void Part(StringBuilder builder, string boundary, string contentType, string body)
    {
        builder.Append("--").Append(boundary).Append("\r\n");
        Header(builder, "Content-Type", contentType);
        Header(builder, "Content-Transfer-Encoding", "base64");
        builder.Append("\r\n");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body.ReplaceLineEndings("\r\n")));
        for (var offset = 0; offset < encoded.Length; offset += Base64LineLength)
        {
            builder.Append(encoded.AsSpan(offset, Math.Min(Base64LineLength, encoded.Length - offset))).Append("\r\n");
        }
    }
}
