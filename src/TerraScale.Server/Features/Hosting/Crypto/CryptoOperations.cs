using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Secrets;

namespace TerraScale.Server.Features.Hosting;

internal sealed record CryptoCertificateInfo(
    string Subject,
    string Issuer,
    string SerialNumber,
    string NotBefore,
    string NotAfter);

internal sealed record CryptoVerifyInfo(bool Valid);
internal sealed record CryptoXmlSignInfo(string CertificateNotAfter);
internal sealed record CryptoBytesOutcomeValue(byte[] Bytes);
internal readonly union CryptoBytesOutcome(CryptoBytesOutcomeValue, HostFailure);
internal readonly union CryptoBoolOutcome(CryptoVerifyInfo, HostFailure);
internal readonly union CryptoCertInfoOutcome(CryptoCertificateInfo, HostFailure);

internal static class CryptoOperations
{
    public const int MaxRandomBytes = 64 * 1024;
    private const string P256Oid = "1.2.840.10045.3.1.7";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static CryptoBytesOutcome Hash(string algorithm, ReadOnlySpan<byte> data)
    {
        switch (algorithm)
        {
            case "sha256":
                return new CryptoBytesOutcomeValue(SHA256.HashData(data));
            case "sha384":
                return new CryptoBytesOutcomeValue(SHA384.HashData(data));
            case "sha512":
                return new CryptoBytesOutcomeValue(SHA512.HashData(data));
            case "sha1":
#pragma warning disable CA5350
                return new CryptoBytesOutcomeValue(SHA1.HashData(data));
#pragma warning restore CA5350
            case "md5":
#pragma warning disable CA5351
                return new CryptoBytesOutcomeValue(MD5.HashData(data));
#pragma warning restore CA5351
            default:
                return HostFailure.Invalid($"Unsupported hash algorithm '{SanitizeLabel(algorithm)}'.");
        }
    }

    public static CryptoBytesOutcome Hmac(AppSecret secret, string algorithm, ReadOnlySpan<byte> data)
    {
        if (secret.Kind != AppSecretKind.Text)
        {
            return HostFailure.Invalid("HMAC requires a text secret.");
        }

        switch (algorithm)
        {
            case "sha1":
#pragma warning disable CA5350
                return new CryptoBytesOutcomeValue(HMACSHA1.HashData(secret.Value, data));
#pragma warning restore CA5350
            case "sha256":
                return new CryptoBytesOutcomeValue(HMACSHA256.HashData(secret.Value, data));
            case "sha512":
                return new CryptoBytesOutcomeValue(HMACSHA512.HashData(secret.Value, data));
            default:
                return HostFailure.Invalid($"Unsupported HMAC algorithm '{SanitizeLabel(algorithm)}'.");
        }
    }

    public static CryptoBytesOutcome Random(int byteCount)
    {
        if (byteCount <= 0)
        {
            return HostFailure.Invalid("bytes must be between 1 and 65536.");
        }

        if (byteCount > MaxRandomBytes)
        {
            return HostFailure.Limit("bytes must be at most 65536.");
        }

        return new CryptoBytesOutcomeValue(RandomNumberGenerator.GetBytes(byteCount));
    }

    public static CryptoCertInfoOutcome ReadCertificateMetadata(AppSecret secret)
    {
        switch (secret.Kind)
        {
            case AppSecretKind.Pkcs12:
                return AppCertificate.Load(secret) switch
                {
                    X509Certificate2 cert => ReadAndDispose(cert),
                    HostFailure failure => failure,
                };
            case AppSecretKind.Pem:
                return ReadCertificateMetadataFromPem(secret.Value);
            case AppSecretKind.Text:
                return HostFailure.Invalid("Secret is not a certificate.");
            default:
                return HostFailure.Invalid("Secret is not a certificate.");
        }
    }

    public static HostFailure? ValidateCertificateWindow(X509Certificate2 certificate, TimeProvider timeProvider)
    {
        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        if (nowUtc < certificate.NotBefore.ToUniversalTime())
        {
            return HostFailure.Precondition("Certificate is not yet valid.");
        }

        if (nowUtc > certificate.NotAfter.ToUniversalTime())
        {
            return HostFailure.Precondition("Certificate has expired.");
        }

        return null;
    }

    public static string FormatNotAfter(X509Certificate2 certificate) =>
        new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);

    public static CryptoBytesOutcome Sign(AppSecret secret, string algorithm, ReadOnlyMemory<byte> data, TimeProvider timeProvider)
    {
        if (!IsSupportedSignAlgorithm(algorithm))
        {
            return HostFailure.Invalid($"Unsupported signing algorithm '{SanitizeLabel(algorithm)}'.");
        }

        return secret.Kind switch
        {
            AppSecretKind.Pkcs12 => SignWithPkcs12(secret, algorithm, data.Span, timeProvider),
            AppSecretKind.Pem => SignWithPemBytes(secret.Value, algorithm, data.Span),
            AppSecretKind.Text => HostFailure.Invalid("Signing requires a pem or pkcs12 secret."),
            _ => HostFailure.Invalid("Signing requires a pem or pkcs12 secret."),
        };
    }

    public static CryptoBoolOutcome Verify(AppSecret secret, string algorithm, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> signature)
    {
        if (!IsSupportedSignAlgorithm(algorithm))
        {
            return HostFailure.Invalid($"Unsupported verification algorithm '{SanitizeLabel(algorithm)}'.");
        }

        return secret.Kind switch
        {
            AppSecretKind.Pkcs12 => VerifyWithPkcs12(secret, algorithm, data.Span, signature.Span),
            AppSecretKind.Pem => VerifyWithPemBytes(secret.Value, algorithm, data.Span, signature.Span),
            AppSecretKind.Text => HostFailure.Invalid("Verification requires a pem or pkcs12 secret."),
            _ => HostFailure.Invalid("Verification requires a pem or pkcs12 secret."),
        };
    }

    public static bool IsSupportedSignAlgorithm(string algorithm) =>
        algorithm is "rsa-pkcs1-sha256" or "rsa-pss-sha256" or "ecdsa-p256-sha256" or "ed25519";

    public static string SanitizeLabel(string value)
    {
        const int maxLength = 64;
        var span = value.AsSpan();
        if (span.Length > maxLength)
        {
            span = span[..maxLength];
        }

        var builder = new StringBuilder(span.Length);
        foreach (var ch in span)
        {
            builder.Append(char.IsControl(ch) ? '?' : ch);
        }

        return builder.ToString();
    }

    private static CryptoCertInfoOutcome ReadAndDispose(X509Certificate2 certificate)
    {
        using (certificate)
        {
            return ToCertificateInfo(certificate);
        }
    }

    private static CryptoCertificateInfo ToCertificateInfo(X509Certificate2 certificate) =>
        new(
            certificate.Subject,
            certificate.Issuer,
            certificate.SerialNumber,
            new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture),
            FormatNotAfter(certificate));

    private static CryptoBytesOutcome SignWithPkcs12(AppSecret secret, string algorithm, ReadOnlySpan<byte> data, TimeProvider timeProvider)
    {
        return AppCertificate.Load(secret) switch
        {
            X509Certificate2 cert => SignWithCertificate(cert, algorithm, data, timeProvider),
            HostFailure failure => failure,
        };
    }

    private static CryptoBytesOutcome SignWithCertificate(X509Certificate2 cert, string algorithm, ReadOnlySpan<byte> data, TimeProvider timeProvider)
    {
        using (cert)
        {
            if (ValidateCertificateWindow(cert, timeProvider) is { } validityFailure)
            {
                return validityFailure;
            }

            switch (algorithm)
            {
                case "rsa-pkcs1-sha256":
                    return SignRsa(cert.GetRSAPrivateKey(), data, RSASignaturePadding.Pkcs1, algorithm);
                case "rsa-pss-sha256":
                    return SignRsa(cert.GetRSAPrivateKey(), data, RSASignaturePadding.Pss, algorithm);
                case "ecdsa-p256-sha256":
                    return SignEcdsaP256(cert.GetECDsaPrivateKey(), data);
                case "ed25519":
                    return HostFailure.Invalid("PKCS#12 Ed25519 signing is not supported; use a pem secret.");
                default:
                    return HostFailure.Invalid($"Unsupported signing algorithm '{SanitizeLabel(algorithm)}'.");
            }
        }
    }

    private static CryptoBytesOutcome SignWithPem(ReadOnlySpan<char> pem, string algorithm, ReadOnlySpan<byte> data)
    {
        if (HasPemLabel(pem, "ENCRYPTED PRIVATE KEY"))
        {
            return HostFailure.Invalid("Encrypted PEM private keys are not supported.");
        }

        if (!HasPrivateKeyPemBlock(pem))
        {
            return HostFailure.Invalid("PEM secret does not contain a private key.");
        }

        switch (algorithm)
        {
            case "rsa-pkcs1-sha256":
                return SignRsaPem(pem, data, RSASignaturePadding.Pkcs1, algorithm);
            case "rsa-pss-sha256":
                return SignRsaPem(pem, data, RSASignaturePadding.Pss, algorithm);
            case "ecdsa-p256-sha256":
                return SignEcdsaP256Pem(pem, data);
            case "ed25519":
                return Ed25519Key.TrySign(pem, data, out var sig, out var failure) && sig is not null
                    ? new CryptoBytesOutcomeValue(sig)
                    : failure ?? HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
            default:
                return HostFailure.Invalid($"Unsupported signing algorithm '{SanitizeLabel(algorithm)}'.");
        }
    }

    private static CryptoBoolOutcome VerifyWithPkcs12(AppSecret secret, string algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        return AppCertificate.Load(secret) switch
        {
            X509Certificate2 cert => VerifyWithCertificate(cert, algorithm, data, signature),
            HostFailure failure => failure,
        };
    }

    private static CryptoBoolOutcome VerifyWithCertificate(X509Certificate2 cert, string algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        using (cert)
        {
            switch (algorithm)
            {
                case "rsa-pkcs1-sha256":
                    return VerifyRsa(cert.GetRSAPublicKey(), data, signature, RSASignaturePadding.Pkcs1, algorithm);
                case "rsa-pss-sha256":
                    return VerifyRsa(cert.GetRSAPublicKey(), data, signature, RSASignaturePadding.Pss, algorithm);
                case "ecdsa-p256-sha256":
                    return VerifyEcdsaP256(cert.GetECDsaPublicKey(), data, signature);
                case "ed25519":
                    return Ed25519Key.TryVerifyCertificate(cert, data, signature, out var valid, out var failure)
                        ? new CryptoVerifyInfo(valid)
                        : failure ?? HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
                default:
                    return HostFailure.Invalid($"Unsupported verification algorithm '{SanitizeLabel(algorithm)}'.");
            }
        }
    }

    private static CryptoBoolOutcome VerifyWithPem(ReadOnlySpan<char> pem, string algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (algorithm == "ed25519")
        {
            return Ed25519Key.TryVerifyPem(pem, data, signature, out var valid, out var failure)
                ? new CryptoVerifyInfo(valid)
                : failure ?? HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
        }

        if (HasPemLabel(pem, "CERTIFICATE"))
        {
            try
            {
                using var cert = X509Certificate2.CreateFromPem(pem);
                return algorithm switch
                {
                    "rsa-pkcs1-sha256" => VerifyRsa(cert.GetRSAPublicKey(), data, signature, RSASignaturePadding.Pkcs1, algorithm),
                    "rsa-pss-sha256" => VerifyRsa(cert.GetRSAPublicKey(), data, signature, RSASignaturePadding.Pss, algorithm),
                    "ecdsa-p256-sha256" => VerifyEcdsaP256(cert.GetECDsaPublicKey(), data, signature),
                    _ => HostFailure.Invalid($"Unsupported verification algorithm '{SanitizeLabel(algorithm)}'."),
                };
            }
            catch (CryptographicException)
            {
                return HostFailure.Invalid("Secret does not contain a valid certificate.");
            }
        }

        switch (algorithm)
        {
            case "rsa-pkcs1-sha256":
                return VerifyRsaPem(pem, data, signature, RSASignaturePadding.Pkcs1, algorithm);
            case "rsa-pss-sha256":
                return VerifyRsaPem(pem, data, signature, RSASignaturePadding.Pss, algorithm);
            case "ecdsa-p256-sha256":
                return VerifyEcdsaP256Pem(pem, data, signature);
            default:
                return HostFailure.Invalid($"Unsupported verification algorithm '{SanitizeLabel(algorithm)}'.");
        }
    }

    private static CryptoBytesOutcome SignRsaPem(ReadOnlySpan<char> pem, ReadOnlySpan<byte> data, RSASignaturePadding padding, string algorithm)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            return SignRsa(rsa, data, padding, algorithm);
        }
        catch (CryptographicException)
        {
            rsa.Dispose();
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }
        catch (ArgumentException)
        {
            rsa.Dispose();
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }
    }

    private static CryptoBytesOutcome SignRsa(RSA? rsa, ReadOnlySpan<byte> data, RSASignaturePadding padding, string algorithm)
    {
        if (rsa is null)
        {
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }

        using (rsa)
        {
            try
            {
                return new CryptoBytesOutcomeValue(rsa.SignData(data, HashAlgorithmName.SHA256, padding));
            }
            catch (CryptographicException)
            {
                return HostFailure.Invalid($"Failed to sign with algorithm '{algorithm}'.");
            }
        }
    }

    private static CryptoBytesOutcome SignEcdsaP256Pem(ReadOnlySpan<char> pem, ReadOnlySpan<byte> data)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            return SignEcdsaP256(ecdsa, data);
        }
        catch (CryptographicException)
        {
            ecdsa.Dispose();
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }
        catch (ArgumentException)
        {
            ecdsa.Dispose();
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }
    }

    private static CryptoBytesOutcome SignEcdsaP256(ECDsa? ecdsa, ReadOnlySpan<byte> data)
    {
        if (ecdsa is null)
        {
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }

        using (ecdsa)
        {
            if (!IsP256(ecdsa))
            {
                return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
            }

            try
            {
                return new CryptoBytesOutcomeValue(ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            }
            catch (CryptographicException)
            {
                return HostFailure.Invalid("Failed to sign with algorithm 'ecdsa-p256-sha256'.");
            }
        }
    }

    private static CryptoBoolOutcome VerifyRsaPem(ReadOnlySpan<char> pem, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, RSASignaturePadding padding, string algorithm)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            return VerifyRsa(rsa, data, signature, padding, algorithm);
        }
        catch (CryptographicException)
        {
            rsa.Dispose();
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }
        catch (ArgumentException)
        {
            rsa.Dispose();
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }
    }

    private static CryptoBoolOutcome VerifyRsa(RSA? rsa, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, RSASignaturePadding padding, string algorithm)
    {
        if (rsa is null)
        {
            return HostFailure.Invalid($"Secret key type does not match algorithm '{algorithm}'.");
        }

        using (rsa)
        {
            try
            {
                return new CryptoVerifyInfo(rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, padding));
            }
            catch (CryptographicException)
            {
                return new CryptoVerifyInfo(false);
            }
        }
    }

    private static CryptoBoolOutcome VerifyEcdsaP256Pem(ReadOnlySpan<char> pem, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportFromPem(pem);
            return VerifyEcdsaP256(ecdsa, data, signature);
        }
        catch (CryptographicException)
        {
            ecdsa.Dispose();
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }
        catch (ArgumentException)
        {
            ecdsa.Dispose();
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }
    }

    private static CryptoBoolOutcome VerifyEcdsaP256(ECDsa? ecdsa, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (ecdsa is null)
        {
            return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
        }

        using (ecdsa)
        {
            if (!IsP256(ecdsa))
            {
                return HostFailure.Invalid("Secret key type does not match algorithm 'ecdsa-p256-sha256'.");
            }

            try
            {
                return new CryptoVerifyInfo(ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
            }
            catch (CryptographicException)
            {
                return new CryptoVerifyInfo(false);
            }
        }
    }

    private static bool IsP256(ECDsa ecdsa)
    {
        if (ecdsa.KeySize != 256)
        {
            return false;
        }

        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
        return string.Equals(parameters.Curve.Oid?.Value, P256Oid, StringComparison.Ordinal)
            || string.Equals(parameters.Curve.Oid?.FriendlyName, "nistP256", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parameters.Curve.Oid?.FriendlyName, "ECDSA_P256", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parameters.Curve.Oid?.FriendlyName, "secp256r1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPrivateKeyPemBlock(ReadOnlySpan<char> pem) =>
        HasPemLabel(pem, "PRIVATE KEY") || HasPemLabel(pem, "RSA PRIVATE KEY") || HasPemLabel(pem, "EC PRIVATE KEY");

    private static bool HasPemLabel(ReadOnlySpan<char> pem, string expectedLabel)
    {
        var remaining = pem;
        while (PemEncoding.TryFind(remaining, out var fields))
        {
            if (remaining[fields.Label].Equals(expectedLabel, StringComparison.Ordinal))
            {
                return true;
            }

            remaining = remaining[fields.Location.End..];
        }

        return false;
    }

    private static CryptoCertInfoOutcome ReadCertificateMetadataFromPem(byte[] utf8Bytes)
    {
        var maxChars = StrictUtf8.GetMaxCharCount(utf8Bytes.Length);
        var rented = ArrayPool<char>.Shared.Rent(maxChars);
        var count = 0;
        try
        {
            count = StrictUtf8.GetChars(utf8Bytes, rented);
            using var cert = X509Certificate2.CreateFromPem(rented.AsSpan(0, count));
            return ToCertificateInfo(cert);
        }
        catch (DecoderFallbackException)
        {
            return HostFailure.Invalid("PEM secret must be valid UTF-8.");
        }
        catch (CryptographicException)
        {
            return HostFailure.Invalid("Secret does not contain a valid certificate.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(rented.AsSpan(0, count)));
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static CryptoBytesOutcome SignWithPemBytes(byte[] utf8Bytes, string algorithm, ReadOnlySpan<byte> data)
    {
        var maxChars = StrictUtf8.GetMaxCharCount(utf8Bytes.Length);
        var rented = ArrayPool<char>.Shared.Rent(maxChars);
        var count = 0;
        try
        {
            count = StrictUtf8.GetChars(utf8Bytes, rented);
            return SignWithPem(rented.AsSpan(0, count), algorithm, data);
        }
        catch (DecoderFallbackException)
        {
            return HostFailure.Invalid("PEM secret must be valid UTF-8.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(rented.AsSpan(0, count)));
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static CryptoBoolOutcome VerifyWithPemBytes(byte[] utf8Bytes, string algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        var maxChars = StrictUtf8.GetMaxCharCount(utf8Bytes.Length);
        var rented = ArrayPool<char>.Shared.Rent(maxChars);
        var count = 0;
        try
        {
            count = StrictUtf8.GetChars(utf8Bytes, rented);
            return VerifyWithPem(rented.AsSpan(0, count), algorithm, data, signature);
        }
        catch (DecoderFallbackException)
        {
            return HostFailure.Invalid("PEM secret must be valid UTF-8.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(rented.AsSpan(0, count)));
            ArrayPool<char>.Shared.Return(rented);
        }
    }
}
