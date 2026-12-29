using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth.Passkeys;

internal readonly record struct VerifiedAttestation(string CredentialId, int Algorithm, string PublicKeySpki, long SignCount);

internal readonly record struct VerifiedAssertion(long SignCount, bool UserVerified);

internal readonly union AttestationVerifyOutcome(VerifiedAttestation, PasskeyInvalid);

internal readonly union AssertionVerifyOutcome(VerifiedAssertion, PasskeyInvalid);

internal static class WebAuthnVerifier
{
    public const int AlgEs256 = -7;
    public const int AlgRs256 = -257;

    private const byte FlagUserPresent = 0x01;
    private const byte FlagUserVerified = 0x04;
    private const byte FlagAttestedCredentialData = 0x40;

    public static string ResolveRpId(ServerConfig config) =>
        Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : "localhost";

    public static string ResolveOrigin(ServerConfig config) =>
        Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority)
            : config.PublicUrl.TrimEnd('/');

    public static AttestationVerifyOutcome VerifyAttestation(
        string expectedChallenge,
        string expectedRpId,
        string expectedOrigin,
        string credentialId,
        string clientDataJsonBase64Url,
        string attestationObjectBase64Url)
    {
        if (!CryptoService.TryBase64UrlDecode(credentialId, out var expectedCredIdBytes) || expectedCredIdBytes.Length is 0 or > 1023)
        {
            return new PasskeyInvalid("The passkey credential identifier is invalid.");
        }

        if (!VerifyClientData("webauthn.create", expectedChallenge, expectedOrigin, clientDataJsonBase64Url, out _, out var clientError))
        {
            return new PasskeyInvalid(clientError);
        }

        if (!CryptoService.TryBase64UrlDecode(attestationObjectBase64Url, out var attBytes)
            || !WebAuthnCbor.TryDecode(attBytes, out var attVal, out _)
            || attVal is not CborMap attMap
            || attMap.FindText("authData") is not CborBytes authDataBytes)
        {
            return new PasskeyInvalid("The passkey attestation payload could not be parsed.");
        }

        var authData = authDataBytes.Value.AsSpan();
        if (authData.Length < 55)
        {
            return new PasskeyInvalid("The authenticator data is too short.");
        }

        if (!VerifyRpIdHash(authData, expectedRpId))
        {
            return new PasskeyInvalid("The passkey relying party does not match this site.");
        }

        var flags = authData[32];
        if ((flags & FlagUserPresent) == 0 || (flags & FlagAttestedCredentialData) == 0)
        {
            return new PasskeyInvalid("The authenticator did not attest a credential.");
        }

        var signCount = BinaryPrimitives.ReadUInt32BigEndian(authData.Slice(33, 4));
        var credIdLen = BinaryPrimitives.ReadUInt16BigEndian(authData.Slice(53, 2));
        if (credIdLen == 0 || 55 + credIdLen >= authData.Length)
        {
            return new PasskeyInvalid("The attested credential identifier is malformed.");
        }

        var attestedCredId = authData.Slice(55, credIdLen);
        if (!CryptographicOperations.FixedTimeEquals(attestedCredId, expectedCredIdBytes))
        {
            return new PasskeyInvalid("The credential identifier does not match the attestation data.");
        }

        var coseSpan = authData[(55 + credIdLen)..];
        if (!WebAuthnCbor.TryDecode(coseSpan, out var coseVal, out _) || coseVal is not CborMap coseMap)
        {
            return new PasskeyInvalid("The passkey public key could not be decoded.");
        }

        return ExtractPublicKey(coseMap) switch
        {
            (int alg, byte[] spki) => new VerifiedAttestation(credentialId, alg, CryptoService.Base64UrlEncode(spki), signCount),
            null => new PasskeyInvalid("Unsupported passkey algorithm. Use an ES256 or RS256 passkey."),
        };
    }

    public static AssertionVerifyOutcome VerifyAssertion(
        string expectedChallenge,
        string expectedRpId,
        string expectedOrigin,
        int storedAlgorithm,
        string storedPublicKeySpki,
        long storedSignCount,
        string clientDataJsonBase64Url,
        string authenticatorDataBase64Url,
        string signatureBase64Url)
    {
        if (!VerifyClientData("webauthn.get", expectedChallenge, expectedOrigin, clientDataJsonBase64Url, out var clientDataBytes, out var clientError))
        {
            return new PasskeyInvalid(clientError);
        }

        if (!CryptoService.TryBase64UrlDecode(authenticatorDataBase64Url, out var authData)
            || !CryptoService.TryBase64UrlDecode(signatureBase64Url, out var signature)
            || !CryptoService.TryBase64UrlDecode(storedPublicKeySpki, out var spki))
        {
            return new PasskeyInvalid("The passkey assertion payload is malformed.");
        }

        if (authData.Length < 37)
        {
            return new PasskeyInvalid("The authenticator data is too short.");
        }

        if (!VerifyRpIdHash(authData, expectedRpId))
        {
            return new PasskeyInvalid("The passkey relying party does not match this site.");
        }

        var flags = authData[32];
        if ((flags & FlagUserPresent) == 0)
        {
            return new PasskeyInvalid("User presence was not confirmed by the passkey.");
        }

        var signCount = (long)BinaryPrimitives.ReadUInt32BigEndian(authData.AsSpan(33, 4));
        if ((storedSignCount > 0 || signCount > 0) && signCount <= storedSignCount)
        {
            return new PasskeyInvalid("The passkey signature counter did not advance.");
        }

        var clientHash = SHA256.HashData(clientDataBytes);
        var signedPayload = new byte[authData.Length + clientHash.Length];
        authData.CopyTo(signedPayload, 0);
        clientHash.CopyTo(signedPayload, authData.Length);

        var validSignature = VerifySignature(storedAlgorithm, spki, signedPayload, signature);
        if (!validSignature)
        {
            return new PasskeyInvalid("The passkey signature could not be verified.");
        }

        return new VerifiedAssertion(signCount, (flags & FlagUserVerified) != 0);
    }

    private static bool VerifyClientData(
        string expectedType,
        string expectedChallenge,
        string expectedOrigin,
        string clientDataJsonBase64Url,
        out byte[] rawBytes,
        out string error)
    {
        rawBytes = [];
        error = "The passkey client data is invalid.";
        if (!CryptoService.TryBase64UrlDecode(clientDataJsonBase64Url, out rawBytes) || rawBytes.Length is 0 or > 4096)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
            var challenge = root.TryGetProperty("challenge", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            var origin = root.TryGetProperty("origin", out var oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString() : null;
            if (!string.Equals(type, expectedType, StringComparison.Ordinal))
            {
                error = "The passkey ceremony type does not match.";
                return false;
            }

            if (challenge is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(challenge), Encoding.ASCII.GetBytes(expectedChallenge)))
            {
                error = "The passkey challenge does not match or has expired.";
                return false;
            }

            if (!string.Equals(origin, expectedOrigin, StringComparison.Ordinal))
            {
                error = "The passkey origin does not match this site.";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool VerifyRpIdHash(ReadOnlySpan<byte> authData, string rpId)
    {
        Span<byte> expectedHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(rpId), expectedHash);
        return CryptographicOperations.FixedTimeEquals(authData[..SHA256.HashSizeInBytes], expectedHash);
    }

    public static bool TryReadCose(string attestationObjectBase64Url, out string cose, out bool userVerified)
    {
        cose = string.Empty;
        userVerified = false;
        if (!CryptoService.TryBase64UrlDecode(attestationObjectBase64Url, out var bytes)
            || !WebAuthnCbor.TryDecode(bytes, out var value, out _)
            || value is not CborMap map
            || map.FindText("authData") is not CborBytes { Value: { Length: >= 55 } authData })
        {
            return false;
        }

        var start = 55 + BinaryPrimitives.ReadUInt16BigEndian(authData.AsSpan(53, 2));
        if (start >= authData.Length || !WebAuthnCbor.TryDecode(authData.AsSpan(start), out _, out var consumed))
        {
            return false;
        }

        cose = CryptoService.Base64UrlEncode(authData.AsSpan(start, consumed));
        userVerified = (authData[32] & FlagUserVerified) != 0;
        return true;
    }

    public static (int Algorithm, string Spki)? ReadCoseKey(string? coseBase64Url) =>
        coseBase64Url is { Length: > 0 and <= 2048 } && CryptoService.TryBase64UrlDecode(coseBase64Url, out var bytes)
        && WebAuthnCbor.TryDecode(bytes, out var value, out _) && value is CborMap map && ExtractPublicKey(map) is (int algorithm, byte[] spki)
            ? (algorithm, CryptoService.Base64UrlEncode(spki))
            : null;

    private static (int Algorithm, byte[] Spki)? ExtractPublicKey(CborMap cose)
    {
        if (cose.FindInt(1) is not CborInt kty || cose.FindInt(3) is not CborInt alg)
        {
            return null;
        }

        if (kty.Value == 2 && alg.Value == AlgEs256)
        {
            if (cose.FindInt(-1) is not CborInt { Value: 1 }
                || cose.FindInt(-2) is not CborBytes x
                || cose.FindInt(-3) is not CborBytes y
                || x.Value.Length != 32
                || y.Value.Length != 32)
            {
                return null;
            }

            try
            {
                using var ecdsa = ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = x.Value, Y = y.Value },
                });
                return (AlgEs256, ecdsa.ExportSubjectPublicKeyInfo());
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        if (kty.Value == 3 && alg.Value == AlgRs256)
        {
            if (cose.FindInt(-1) is not CborBytes n
                || cose.FindInt(-2) is not CborBytes e
                || n.Value.Length < 256
                || e.Value.Length is 0 or > 8)
            {
                return null;
            }

            try
            {
                using var rsa = RSA.Create(new RSAParameters { Modulus = n.Value, Exponent = e.Value });
                return (AlgRs256, rsa.ExportSubjectPublicKeyInfo());
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        return null;
    }

    private static bool VerifySignature(int algorithm, byte[] spki, byte[] signedPayload, byte[] signature)
    {
        try
        {
            if (algorithm == AlgEs256)
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
                return ecdsa.VerifyData(signedPayload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }

            if (algorithm == AlgRs256)
            {
                using var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(spki, out _);
                return rsa.VerifyData(signedPayload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
