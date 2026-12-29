using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Secrets;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class CryptoModule(IAppSecrets secrets, TimeProvider timeProvider) : IAppHostModule
{
    private static readonly JsonElement EmptyResult = JsonSerializer.SerializeToElement(new { }, ServerJson.Options);

    public string Name => "ts_crypto";

    public async ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        return request.Op switch
        {
            "signXml" => await SignXmlAsync(invocation, request, cancellationToken).ConfigureAwait(false),
            "sign" => await SignAsync(invocation, request, cancellationToken).ConfigureAwait(false),
            "verify" => await VerifyAsync(invocation, request, cancellationToken).ConfigureAwait(false),
            "certificate" => await CertificateAsync(invocation, request, cancellationToken).ConfigureAwait(false),
            "hash" => Hash(request),
            "hmac" => await HmacAsync(invocation, request, cancellationToken).ConfigureAwait(false),
            "random" => Random(request),
            _ => HostFailure.Invalid($"Unknown crypto operation '{CryptoOperations.SanitizeLabel(request.Op)}'."),
        };
    }

    private async ValueTask<HostCallResult> SignXmlAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadString(request.Meta, "certificate", out var certificateName)
            || !TryReadString(request.Meta, "referenceId", out var referenceId)
            || !TryReadString(request.Meta, "algorithm", out var algorithm))
        {
            return HostFailure.Invalid("signXml requires certificate, referenceId, and algorithm.");
        }

        bool useSha256;
        switch (algorithm)
        {
            case "rsa-sha1":
                useSha256 = false;
                break;
            case "rsa-sha256":
                useSha256 = true;
                break;
            default:
                return HostFailure.Invalid($"Unsupported XML signature algorithm '{CryptoOperations.SanitizeLabel(algorithm)}'.");
        }

        return await OpenSecretAsync(invocation.Key, certificateName, cancellationToken).ConfigureAwait(false) switch
        {
            AppSecret secret => WithSecretZeroed(secret, opened => SignXmlWithSecret(opened, request.Body, referenceId, useSha256)),
            HostFailure failure => failure,
        };
    }

    private HostCallResult SignXmlWithSecret(AppSecret secret, ReadOnlyMemory<byte> xmlBody, string referenceId, bool useSha256)
    {
        return AppCertificate.Load(secret) switch
        {
            X509Certificate2 certificate => SignXmlWithCertificate(certificate, xmlBody, referenceId, useSha256),
            HostFailure failure => failure,
        };
    }

    private HostCallResult SignXmlWithCertificate(X509Certificate2 certificate, ReadOnlyMemory<byte> xmlBody, string referenceId, bool useSha256)
    {
        using (certificate)
        {
            if (CryptoOperations.ValidateCertificateWindow(certificate, timeProvider) is { } validityFailure)
            {
                return validityFailure;
            }

            return XmlSigner.Sign(xmlBody, referenceId, useSha256, certificate) switch
            {
                XmlSignedDocument signed => new HostAnswer(
                    JsonSerializer.SerializeToElement(
                        new CryptoXmlSignInfo(CryptoOperations.FormatNotAfter(certificate)),
                        ServerJson.Options),
                    signed.Bytes),
                HostFailure failure => failure,
            };
        }
    }

    private async ValueTask<HostCallResult> SignAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadString(request.Meta, "key", out var keyName)
            || !TryReadString(request.Meta, "algorithm", out var algorithm))
        {
            return HostFailure.Invalid("sign requires key and algorithm.");
        }

        if (!CryptoOperations.IsSupportedSignAlgorithm(algorithm))
        {
            return HostFailure.Invalid($"Unsupported signing algorithm '{CryptoOperations.SanitizeLabel(algorithm)}'.");
        }

        return await OpenSecretAsync(invocation.Key, keyName, cancellationToken).ConfigureAwait(false) switch
        {
            AppSecret secret => WithSecretZeroed(secret, opened =>
                CryptoOperations.Sign(opened, algorithm, request.Body, timeProvider) switch
                {
                    CryptoBytesOutcomeValue value => new HostAnswer(EmptyResult, value.Bytes),
                    HostFailure failure => failure,
                }),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> VerifyAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadString(request.Meta, "key", out var keyName)
            || !TryReadString(request.Meta, "algorithm", out var algorithm)
            || !TryReadString(request.Meta, "signature", out var signatureBase64))
        {
            return HostFailure.Invalid("verify requires key, algorithm, and signature.");
        }

        if (!CryptoOperations.IsSupportedSignAlgorithm(algorithm))
        {
            return HostFailure.Invalid($"Unsupported verification algorithm '{CryptoOperations.SanitizeLabel(algorithm)}'.");
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            return HostFailure.Invalid("signature must be valid base64.");
        }

        return await OpenSecretAsync(invocation.Key, keyName, cancellationToken).ConfigureAwait(false) switch
        {
            AppSecret secret => WithSecretZeroed(secret, opened =>
                CryptoOperations.Verify(opened, algorithm, request.Body, signatureBytes) switch
                {
                    CryptoVerifyInfo info => new HostAnswer(JsonSerializer.SerializeToElement(info, ServerJson.Options)),
                    HostFailure failure => failure,
                }),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> CertificateAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadString(request.Meta, "certificate", out var certificateName))
        {
            return HostFailure.Invalid("certificate requires certificate.");
        }

        return await OpenSecretAsync(invocation.Key, certificateName, cancellationToken).ConfigureAwait(false) switch
        {
            AppSecret secret => WithSecretZeroed(secret, static opened =>
                CryptoOperations.ReadCertificateMetadata(opened) switch
                {
                    CryptoCertificateInfo info => new HostAnswer(JsonSerializer.SerializeToElement(info, ServerJson.Options)),
                    HostFailure failure => failure,
                }),
            HostFailure failure => failure,
        };
    }

    private static HostCallResult Hash(HostRequest request)
    {
        if (!TryReadString(request.Meta, "algorithm", out var algorithm))
        {
            return HostFailure.Invalid("hash requires algorithm.");
        }

        return CryptoOperations.Hash(algorithm, request.Body.Span) switch
        {
            CryptoBytesOutcomeValue value => new HostAnswer(EmptyResult, value.Bytes),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<HostCallResult> HmacAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        if (!TryReadString(request.Meta, "secret", out var secretName)
            || !TryReadString(request.Meta, "algorithm", out var algorithm))
        {
            return HostFailure.Invalid("hmac requires secret and algorithm.");
        }

        if (algorithm is not ("sha1" or "sha256" or "sha512"))
        {
            return HostFailure.Invalid($"Unsupported HMAC algorithm '{CryptoOperations.SanitizeLabel(algorithm)}'.");
        }

        return await OpenSecretAsync(invocation.Key, secretName, cancellationToken).ConfigureAwait(false) switch
        {
            AppSecret secret => WithSecretZeroed(secret, opened =>
                CryptoOperations.Hmac(opened, algorithm, request.Body.Span) switch
                {
                    CryptoBytesOutcomeValue value => new HostAnswer(EmptyResult, value.Bytes),
                    HostFailure failure => failure,
                }),
            HostFailure failure => failure,
        };
    }

    private static HostCallResult Random(HostRequest request)
    {
        if (request.Meta.ValueKind != JsonValueKind.Object
            || !request.Meta.TryGetProperty("bytes", out var bytesElement)
            || bytesElement.ValueKind != JsonValueKind.Number
            || !bytesElement.TryGetInt32(out var byteCount))
        {
            return HostFailure.Invalid("random requires an integer bytes field.");
        }

        return CryptoOperations.Random(byteCount) switch
        {
            CryptoBytesOutcomeValue value => new HostAnswer(EmptyResult, value.Bytes),
            HostFailure failure => failure,
        };
    }

    private async ValueTask<AppSecretResult> OpenSecretAsync(AppKey key, string name, CancellationToken cancellationToken)
    {
        try
        {
            return await secrets.OpenAsync(key, name, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private static HostCallResult WithSecretZeroed(AppSecret secret, Func<AppSecret, HostCallResult> action)
    {
        try
        {
            return action(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret.Value);
        }
    }

    private static bool TryReadString(JsonElement meta, string propertyName, out string value)
    {
        value = "";
        if (meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty(propertyName, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        value = text;
        return true;
    }
}
