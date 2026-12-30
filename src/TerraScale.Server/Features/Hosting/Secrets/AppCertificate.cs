using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public readonly union AppCertificateResult(X509Certificate2, HostFailure);

public static class AppCertificate
{
    internal const byte EnvelopeFormatVersion = 1;
    internal const int HeaderSize = 5;
    internal const int MaxPasswordBytes = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static AppCertificateResult Load(AppSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Kind != AppSecretKind.Pkcs12)
        {
            return HostFailure.Invalid("The secret is not a PKCS#12 certificate.");
        }

        if (!TryUnpackEnvelope(secret.Value, out var pkcs12Bytes, out var passwordUtf8))
        {
            return HostFailure.Internal();
        }

        return LoadPkcs12(pkcs12Bytes, passwordUtf8);
    }

    internal static byte[] PackEnvelope(ReadOnlySpan<byte> pkcs12Bytes, ReadOnlySpan<byte> passwordUtf8)
    {
        if (pkcs12Bytes.IsEmpty)
        {
            throw new ArgumentException("PKCS#12 content cannot be empty.", nameof(pkcs12Bytes));
        }

        if (passwordUtf8.Length > MaxPasswordBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(passwordUtf8));
        }

        var envelope = new byte[HeaderSize + passwordUtf8.Length + pkcs12Bytes.Length];
        envelope[0] = EnvelopeFormatVersion;
        BinaryPrimitives.WriteInt32LittleEndian(envelope.AsSpan(1, 4), passwordUtf8.Length);
        passwordUtf8.CopyTo(envelope.AsSpan(HeaderSize, passwordUtf8.Length));
        pkcs12Bytes.CopyTo(envelope.AsSpan(HeaderSize + passwordUtf8.Length));
        return envelope;
    }

    internal static bool TryUnpackEnvelope(
        ReadOnlySpan<byte> envelope,
        out ReadOnlySpan<byte> pkcs12Bytes,
        out ReadOnlySpan<byte> passwordUtf8)
    {
        pkcs12Bytes = default;
        passwordUtf8 = default;
        if (envelope.Length <= HeaderSize || envelope[0] != EnvelopeFormatVersion)
        {
            return false;
        }

        var passwordLength = BinaryPrimitives.ReadInt32LittleEndian(envelope.Slice(1, 4));
        if (passwordLength < 0 || passwordLength > MaxPasswordBytes)
        {
            return false;
        }

        var dataOffset = HeaderSize + passwordLength;
        if (dataOffset >= envelope.Length)
        {
            return false;
        }

        passwordUtf8 = envelope.Slice(HeaderSize, passwordLength);
        pkcs12Bytes = envelope[dataOffset..];
        return true;
    }

    internal static AppCertificateResult LoadPkcs12(ReadOnlySpan<byte> pkcs12Bytes, ReadOnlySpan<byte> passwordUtf8)
    {
        if (pkcs12Bytes.IsEmpty || passwordUtf8.Length > MaxPasswordBytes)
        {
            return HostFailure.Invalid("The PKCS#12 certificate or password is invalid.");
        }

        char[]? rented = null;
        try
        {
            var maxChars = StrictUtf8.GetMaxCharCount(passwordUtf8.Length);
            Span<char> passwordChars = maxChars <= 256
                ? stackalloc char[maxChars]
                : (rented = ArrayPool<char>.Shared.Rent(maxChars));
            var charCount = 0;
            try
            {
                if (!passwordUtf8.IsEmpty)
                {
                    charCount = StrictUtf8.GetChars(passwordUtf8, passwordChars);
                }

                var cert = X509CertificateLoader.LoadPkcs12(
                    pkcs12Bytes,
                    passwordChars[..charCount],
                    X509KeyStorageFlags.EphemeralKeySet);
                if (!cert.HasPrivateKey)
                {
                    cert.Dispose();
                    return HostFailure.Invalid("The PKCS#12 certificate does not include a private key.");
                }

                return cert;
            }
            finally
            {
                passwordChars[..charCount].Clear();
                if (rented is not null)
                {
                    CryptographicOperations.ZeroMemory(
                        System.Runtime.InteropServices.MemoryMarshal.AsBytes(rented.AsSpan(0, maxChars)));
                    ArrayPool<char>.Shared.Return(rented);
                }
            }
        }
        catch (DecoderFallbackException)
        {
            return HostFailure.Invalid("The PKCS#12 password is not valid UTF-8.");
        }
        catch (CryptographicException)
        {
            return HostFailure.Invalid("The PKCS#12 certificate could not be loaded with the supplied password.");
        }
    }
}
