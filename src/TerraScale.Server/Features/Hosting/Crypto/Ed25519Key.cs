using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Geralt;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting;

internal static class Ed25519Key
{
    public const string Oid = "1.3.101.112";

    public static bool TrySign(ReadOnlySpan<char> pemText, ReadOnlySpan<byte> data, out byte[]? signature, out HostFailure? failure)
    {
        signature = null;
        failure = null;

        if (!TryFindPemBlock(pemText, "PRIVATE KEY", out var der))
        {
            failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
            return false;
        }

        byte[]? seed = null;
        byte[]? publicKey = null;
        byte[]? privateKey = null;
        try
        {
            if (!TryReadPkcs8Seed(der, out seed))
            {
                failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
                return false;
            }

            publicKey = new byte[Ed25519.PublicKeySize];
            privateKey = new byte[Ed25519.PrivateKeySize];
            Ed25519.GenerateKeyPair(publicKey, privateKey, seed);
            var sig = new byte[Ed25519.SignatureSize];
            Ed25519.Sign(sig, data, privateKey);
            signature = sig;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(der);
            if (seed is not null)
            {
                CryptographicOperations.ZeroMemory(seed);
            }

            if (publicKey is not null)
            {
                CryptographicOperations.ZeroMemory(publicKey);
            }

            if (privateKey is not null)
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
        }
    }

    public static bool TryVerifyPem(ReadOnlySpan<char> pemText, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, out bool valid, out HostFailure? failure)
    {
        valid = false;
        failure = null;

        if (TryFindPemBlock(pemText, "PUBLIC KEY", out var spkiDer))
        {
            try
            {
                if (!TryReadSpkiPublicKey(spkiDer, out var publicKey))
                {
                    failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
                    return false;
                }

                valid = VerifyRaw(data, signature, publicKey);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(spkiDer);
            }
        }

        if (TryFindPemBlock(pemText, "CERTIFICATE", out _))
        {
            try
            {
                using var cert = X509Certificate2.CreateFromPem(pemText);
                return TryVerifyCertificate(cert, data, signature, out valid, out failure);
            }
            catch (CryptographicException)
            {
                failure = HostFailure.Invalid("Secret does not contain a valid certificate.");
                return false;
            }
        }

        if (TryFindPemBlock(pemText, "PRIVATE KEY", out var pkcs8Der))
        {
            byte[]? seed = null;
            byte[]? publicKey = null;
            byte[]? privateKey = null;
            try
            {
                if (!TryReadPkcs8Seed(pkcs8Der, out seed))
                {
                    failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
                    return false;
                }

                publicKey = new byte[Ed25519.PublicKeySize];
                privateKey = new byte[Ed25519.PrivateKeySize];
                Ed25519.GenerateKeyPair(publicKey, privateKey, seed);
                valid = VerifyRaw(data, signature, publicKey);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pkcs8Der);
                if (seed is not null)
                {
                    CryptographicOperations.ZeroMemory(seed);
                }

                if (publicKey is not null)
                {
                    CryptographicOperations.ZeroMemory(publicKey);
                }

                if (privateKey is not null)
                {
                    CryptographicOperations.ZeroMemory(privateKey);
                }
            }
        }

        failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
        return false;
    }

    public static bool TryVerifyCertificate(X509Certificate2 certificate, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, out bool valid, out HostFailure? failure)
    {
        valid = false;
        failure = null;

        if (!string.Equals(certificate.PublicKey.Oid.Value, Oid, StringComparison.Ordinal))
        {
            failure = HostFailure.Invalid("Secret key type does not match algorithm 'ed25519'.");
            return false;
        }

        var raw = certificate.PublicKey.EncodedKeyValue.RawData;
        if (raw.Length != Ed25519.PublicKeySize)
        {
            failure = HostFailure.Invalid("Invalid Ed25519 public key.");
            return false;
        }

        valid = VerifyRaw(data, signature, raw);
        return true;
    }

    private static bool VerifyRaw(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey)
    {
        if (signature.Length != Ed25519.SignatureSize || publicKey.Length != Ed25519.PublicKeySize)
        {
            return false;
        }

        return Ed25519.Verify(signature, data, publicKey);
    }

    private static bool TryFindPemBlock(ReadOnlySpan<char> pemText, string expectedLabel, out byte[] der)
    {
        der = [];
        ReadOnlySpan<char> remaining = pemText;
        while (PemEncoding.TryFind(remaining, out var fields))
        {
            var label = remaining[fields.Label];
            if (label.Equals(expectedLabel, StringComparison.Ordinal))
            {
                var buffer = new byte[fields.DecodedDataLength];
                if (Convert.TryFromBase64Chars(remaining[fields.Base64Data], buffer, out var written))
                {
                    der = written == buffer.Length ? buffer : buffer[..written];
                    if (written != buffer.Length)
                    {
                        CryptographicOperations.ZeroMemory(buffer);
                    }

                    return true;
                }

                CryptographicOperations.ZeroMemory(buffer);
                return false;
            }

            remaining = remaining[fields.Location.End..];
        }

        return false;
    }

    private static bool TryReadPkcs8Seed(ReadOnlySpan<byte> der, out byte[] seed)
    {
        seed = [];
        var derCopy = der.ToArray();
        try
        {
            var reader = new AsnReader(derCopy, AsnEncodingRules.DER);
            var keyInfo = reader.ReadSequence();
            if (reader.HasData)
            {
                return false;
            }

            var version = keyInfo.ReadInteger();
            if (version != 0 && version != 1)
            {
                return false;
            }

            var algorithm = keyInfo.ReadSequence();
            var oid = algorithm.ReadObjectIdentifier();
            if (!string.Equals(oid, Oid, StringComparison.Ordinal) || algorithm.HasData)
            {
                return false;
            }

            var privateKeyOctet = keyInfo.ReadOctetString();
            try
            {
                var inner = new AsnReader(privateKeyOctet, AsnEncodingRules.DER);
                var rawSeed = inner.ReadOctetString();
                if (inner.HasData || rawSeed.Length != Ed25519.SeedSize)
                {
                    CryptographicOperations.ZeroMemory(rawSeed);
                    return false;
                }

                seed = rawSeed;
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKeyOctet);
            }
        }
        catch (AsnContentException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derCopy);
        }
    }

    private static bool TryReadSpkiPublicKey(ReadOnlySpan<byte> der, out byte[] publicKey)
    {
        publicKey = [];
        try
        {
            var reader = new AsnReader(der.ToArray(), AsnEncodingRules.DER);
            var spki = reader.ReadSequence();
            if (reader.HasData)
            {
                return false;
            }

            var algorithm = spki.ReadSequence();
            var oid = algorithm.ReadObjectIdentifier();
            if (!string.Equals(oid, Oid, StringComparison.Ordinal) || algorithm.HasData)
            {
                return false;
            }

            var rawKey = spki.ReadBitString(out var unusedBits);
            if (spki.HasData || unusedBits != 0 || rawKey.Length != Ed25519.PublicKeySize)
            {
                return false;
            }

            publicKey = rawKey;
            return true;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }
}
