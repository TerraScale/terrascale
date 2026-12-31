using System.Buffers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public static class AppSecretLimits
{
    public const int MaxPerApp = 200;
    public const int MaxPlainBytes = AppPlatformLimits.MaxSecretBytes;
    public const int MaxPasswordBytes = AppCertificate.MaxPasswordBytes;
    public const int MaxUpdatedByLength = 128;
}

public static partial class AppSecretNames
{
    public static bool IsValid(string? name) =>
        name is { Length: >= 1 and <= 64 } && SecretNameRegex().IsMatch(name);

    [GeneratedRegex("^[A-Z_][A-Z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SecretNameRegex();
}

public static class AppSecretKinds
{
    public const string Text = "text";
    public const string Pkcs12 = "pkcs12";
    public const string Pem = "pem";

    public static bool TryParse(string? raw, out AppSecretKind kind)
    {
        switch (raw)
        {
            case Text:
                kind = AppSecretKind.Text;
                return true;
            case Pkcs12:
                kind = AppSecretKind.Pkcs12;
                return true;
            case Pem:
                kind = AppSecretKind.Pem;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static string Format(AppSecretKind kind) => kind switch
    {
        AppSecretKind.Text => Text,
        AppSecretKind.Pkcs12 => Pkcs12,
        AppSecretKind.Pem => Pem,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

public sealed record AppSecretMetadata(
    string Name,
    string Kind,
    long Version,
    int ByteLength,
    DateTimeOffset? CertificateNotAfter,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    bool Preview = false);

public sealed record AppSecretListResponse(IReadOnlyList<AppSecretMetadata> Items);

public sealed record AppSecretDeletedResponse(string Name, bool Deleted);

public sealed record PutAppSecretRequest(string Kind, string? Value = null, string? Password = null);

public sealed record AppSecretInput(AppSecretKind Kind, ReadOnlyMemory<byte> Value, string? Password = null);

public sealed record AppSecretStoreOptions(TimeSpan? CacheTtl = null, int? MaxCacheEntries = null);

public readonly union AppSecretMetaResult(AppSecretMetadata, HostingError);

public readonly union AppSecretListResult(AppSecretListResponse, HostingError);

public readonly union AppSecretDeleteResult(AppSecretDeletedResponse, HostingError);

internal static class AppSecretPem
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static bool TryValidate(ReadOnlySpan<byte> utf8Bytes, out DateTimeOffset? earliestNotAfter, out string error)
    {
        earliestNotAfter = null;
        error = string.Empty;
        if (utf8Bytes.IsEmpty)
        {
            error = "The PEM value cannot be empty.";
            return false;
        }

        char[]? rentedChars = null;
        var maxChars = StrictUtf8.GetMaxCharCount(utf8Bytes.Length);
        Span<char> chars = maxChars <= 512
            ? stackalloc char[maxChars]
            : (rentedChars = ArrayPool<char>.Shared.Rent(maxChars));
        var charCount = 0;
        try
        {
            try
            {
                charCount = StrictUtf8.GetChars(utf8Bytes, chars);
            }
            catch (DecoderFallbackException)
            {
                error = "The PEM value is not valid UTF-8.";
                return false;
            }

            var remaining = chars[..charCount];
            var blockCount = 0;
            while (true)
            {
                if (!PemEncoding.TryFind(remaining, out var fields))
                {
                    if (!remaining.IsWhiteSpace())
                    {
                        error = blockCount == 0
                            ? "The PEM value must contain a valid certificate or private key."
                            : "The PEM value contains unexpected data outside PEM blocks.";
                        return false;
                    }

                    break;
                }

                if (!remaining[..fields.Location.Start.Value].IsWhiteSpace())
                {
                    error = "The PEM value contains unexpected data outside PEM blocks.";
                    return false;
                }

                var label = remaining[fields.Label];
                var base64 = remaining[fields.Base64Data];
                if (!TryValidateBlock(label, base64, ref earliestNotAfter, out error))
                {
                    return false;
                }

                blockCount++;
                remaining = remaining[fields.Location.End.Value..];
            }

            if (blockCount == 0)
            {
                error = "The PEM value must contain a valid certificate or private key.";
                return false;
            }

            return true;
        }
        finally
        {
            chars[..charCount].Clear();
            if (rentedChars is not null)
            {
                CryptographicOperations.ZeroMemory(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(rentedChars.AsSpan(0, maxChars)));
                ArrayPool<char>.Shared.Return(rentedChars);
            }
        }
    }

    private static bool TryValidateBlock(
        ReadOnlySpan<char> label,
        ReadOnlySpan<char> base64,
        ref DateTimeOffset? earliestNotAfter,
        out string error)
    {
        error = string.Empty;
        var der = ArrayPool<byte>.Shared.Rent(Math.Max(1, base64.Length));
        var written = 0;
        try
        {
            if (!Convert.TryFromBase64Chars(base64, der, out written) || written == 0)
            {
                error = "The PEM block is not valid base64.";
                return false;
            }

            var derSpan = der.AsSpan(0, written);
            if (label.Equals("CERTIFICATE", StringComparison.Ordinal))
            {
                using var cert = X509CertificateLoader.LoadCertificate(derSpan);
                var notAfter = new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                if (earliestNotAfter is null || notAfter < earliestNotAfter)
                {
                    earliestNotAfter = notAfter;
                }

                return true;
            }

            if (label.Equals("PRIVATE KEY", StringComparison.Ordinal))
            {
                return TryLoadPkcs8PrivateKey(derSpan, out error);
            }

            if (label.Equals("RSA PRIVATE KEY", StringComparison.Ordinal))
            {
                using var rsa = RSA.Create();
                rsa.ImportRSAPrivateKey(derSpan, out _);
                return true;
            }

            if (label.Equals("EC PRIVATE KEY", StringComparison.Ordinal))
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportECPrivateKey(derSpan, out _);
                return true;
            }

            error = "The PEM value must contain only CERTIFICATE or unencrypted PRIVATE KEY blocks.";
            return false;
        }
        catch (CryptographicException)
        {
            error = "The PEM block could not be parsed as a valid certificate or private key.";
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der.AsSpan(0, written));
            ArrayPool<byte>.Shared.Return(der);
        }
    }

    private static bool TryLoadPkcs8PrivateKey(ReadOnlySpan<byte> der, out string error)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(der, out _);
            error = string.Empty;
            return true;
        }
        catch (CryptographicException)
        {
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(der, out _);
            error = string.Empty;
            return true;
        }
        catch (CryptographicException)
        {
        }

        error = "The PKCS#8 PEM block could not be parsed as a supported private key.";
        return false;
    }
}
