using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public sealed partial class AppSecretStore
{
    private static bool TryPreparePlaintext(
        AppSecretInput input,
        out byte[] plaintext,
        out DateTimeOffset? certNotAfter,
        out string error)
    {
        plaintext = [];
        certNotAfter = null;
        error = string.Empty;
        switch (input.Kind)
        {
            case AppSecretKind.Text:
            {
                if (input.Password is not null)
                {
                    error = "A password is only allowed for pkcs12 secrets.";
                    return false;
                }

                if (input.Value.Length is 0 or > AppSecretLimits.MaxPlainBytes)
                {
                    error = $"A secret value must be between 1 and {AppSecretLimits.MaxPlainBytes} bytes.";
                    return false;
                }

                if (!IsValidUtf8(input.Value.Span))
                {
                    error = "A text secret must be valid UTF-8.";
                    return false;
                }

                plaintext = input.Value.ToArray();
                return true;
            }
            case AppSecretKind.Pem:
            {
                if (input.Password is not null)
                {
                    error = "A password is only allowed for pkcs12 secrets.";
                    return false;
                }

                if (input.Value.Length is 0 or > AppSecretLimits.MaxPlainBytes)
                {
                    error = $"A secret value must be between 1 and {AppSecretLimits.MaxPlainBytes} bytes.";
                    return false;
                }

                if (!AppSecretPem.TryValidate(input.Value.Span, out certNotAfter, out error))
                {
                    return false;
                }

                plaintext = input.Value.ToArray();
                return true;
            }
            case AppSecretKind.Pkcs12:
            {
                if (input.Value.IsEmpty)
                {
                    error = "A pkcs12 secret cannot be empty.";
                    return false;
                }

                var password = input.Password ?? string.Empty;
                var passwordMax = StrictUtf8.GetMaxByteCount(password.Length);
                if (password.Length > AppSecretLimits.MaxPasswordBytes || passwordMax > AppSecretLimits.MaxPasswordBytes * 4)
                {
                    error = $"The PKCS#12 password must be at most {AppSecretLimits.MaxPasswordBytes} UTF-8 bytes.";
                    return false;
                }

                var passwordUtf8 = new byte[passwordMax];
                try
                {
                    var written = StrictUtf8.GetBytes(password, passwordUtf8);
                    if (written > AppSecretLimits.MaxPasswordBytes)
                    {
                        error = $"The PKCS#12 password must be at most {AppSecretLimits.MaxPasswordBytes} UTF-8 bytes.";
                        return false;
                    }

                    var pwSpan = passwordUtf8.AsSpan(0, written);
                    var packedLength = AppCertificate.HeaderSize + pwSpan.Length + input.Value.Length;
                    if (packedLength > AppSecretLimits.MaxPlainBytes)
                    {
                        error = $"A pkcs12 secret envelope must be at most {AppSecretLimits.MaxPlainBytes} bytes.";
                        return false;
                    }

                    switch (AppCertificate.LoadPkcs12(input.Value.Span, pwSpan))
                    {
                        case X509Certificate2 cert:
                            using (cert)
                            {
                                certNotAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                            }

                            plaintext = AppCertificate.PackEnvelope(input.Value.Span, pwSpan);
                            return true;
                        case HostFailure failure:
                            error = failure.Message;
                            return false;
                    }

                    error = "The PKCS#12 certificate could not be loaded.";
                    return false;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(passwordUtf8);
                }
            }
            default:
                error = "Unsupported secret kind.";
                return false;
        }
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static JsonElement BuildPayload(
        string projectId,
        string appId,
        string name,
        string kind,
        long version,
        SealedAppSecret sealedSecret,
        int byteLength,
        DateTimeOffset? certNotAfter,
        DateTimeOffset updatedAt,
        string updatedBy)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["project_id"] = projectId,
            ["app_id"] = appId,
            ["name"] = name,
            ["kind"] = kind,
            ["version"] = version,
            ["key_id"] = sealedSecret.KeyId,
            ["sealed"] = sealedSecret.Ciphertext,
            ["byte_length"] = byteLength,
            ["updated_at"] = updatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["updated_by"] = updatedBy,
        };
        if (certNotAfter is { } notAfter)
        {
            fields["cert_not_after"] = notAfter.ToString("O", CultureInfo.InvariantCulture);
        }

        return JsonSerializer.SerializeToElement(fields, HostingJson.Options);
    }

    private static AppSecretMetaResult ToMetadata(StoredDocument document, bool preview) =>
        ReadMetadata(document) is { } meta ? meta with { Preview = preview } : HostingError.Storage();

    private static AppSecretMetadata? ReadMetadata(StoredDocument document)
    {
        if (ReadString(document, "name") is not { } name
            || ReadString(document, "kind") is not { } kind
            || !AppSecretKinds.TryParse(kind, out _)
            || !TryReadLong(document, "version", out var version)
            || !TryReadInt(document, "byte_length", out var byteLength)
            || ReadString(document, "updated_by") is not { } updatedBy)
        {
            return null;
        }

        DateTimeOffset updatedAt;
        if (ReadString(document, "updated_at") is { } rawUpdatedAt
            && DateTimeOffset.TryParse(rawUpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedUpdated))
        {
            updatedAt = parsedUpdated;
        }
        else
        {
            updatedAt = document.UpdatedAt;
        }

        DateTimeOffset? certNotAfter = null;
        if (document.Data.TryGetValue("cert_not_after", out var rawNotAfter) && rawNotAfter.ValueKind == JsonValueKind.String)
        {
            if (DateTimeOffset.TryParse(rawNotAfter.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedNotAfter))
            {
                certNotAfter = parsedNotAfter;
            }
            else
            {
                return null;
            }
        }

        return new AppSecretMetadata(name, kind, version, byteLength, certNotAfter, updatedAt, updatedBy);
    }

    private static bool MatchesProjectAndApp(StoredDocument document, string projectId, string appId) =>
        string.Equals(ReadString(document, "project_id"), projectId, StringComparison.Ordinal)
        && string.Equals(ReadString(document, "app_id"), appId, StringComparison.Ordinal);

    private static bool MatchesOwner(StoredDocument document, string projectId, string appId, string name) =>
        MatchesProjectAndApp(document, projectId, appId)
        && string.Equals(ReadString(document, "name"), name, StringComparison.Ordinal);

    private static bool TryReadKind(StoredDocument document, out AppSecretKind kind)
    {
        kind = default;
        return ReadString(document, "kind") is { } raw && AppSecretKinds.TryParse(raw, out kind);
    }

    private static bool TryReadLong(StoredDocument document, string field, out long value)
    {
        if (document.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadInt(StoredDocument document, string field, out int value)
    {
        if (document.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static string? ReadString(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, HostingJson.Options));

    private static HostingError SecretMissing() => new(404, "secret_not_found", "The secret was not found.");
}
