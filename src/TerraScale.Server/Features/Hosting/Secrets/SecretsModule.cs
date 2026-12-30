using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Secrets;

public sealed class SecretsModule(IAppSecrets secrets) : IAppHostModule
{
    public const string ModuleName = "ts_secrets";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public string Name => ModuleName;

    public async ValueTask<HostCallResult> CallAsync(AppInvocation invocation, HostRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }

        if (!string.Equals(request.Op, "get", StringComparison.Ordinal))
        {
            return HostFailure.Invalid("Unsupported secrets operation.");
        }

        if (request.Meta.ValueKind != JsonValueKind.Object
            || !request.Meta.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || nameElement.GetString() is not { } name
            || !AppSecretNames.IsValid(name))
        {
            return HostFailure.Invalid("Invalid secret name.");
        }

        var result = await secrets.OpenAsync(invocation.Key, name, cancellationToken).ConfigureAwait(false);
        switch (result)
        {
            case AppSecret secret:
                try
                {
                    if (secret.Kind != AppSecretKind.Text)
                    {
                        return HostFailure.Forbidden("This secret cannot be read by guest code.");
                    }

                    var value = StrictUtf8.GetString(secret.Value);
                    AppSecretRedaction.Remember(invocation, value);
                    return new HostAnswer(JsonSerializer.SerializeToElement(new SecretGetAnswer(value), HostingJson.Options));
                }
                catch (DecoderFallbackException)
                {
                    return HostFailure.Internal();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(secret.Value);
                }
            case HostFailure failure:
                return failure;
        }

        return HostFailure.Internal();
    }

    private sealed record SecretGetAnswer(string Value);
}
