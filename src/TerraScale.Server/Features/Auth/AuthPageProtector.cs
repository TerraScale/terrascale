using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class AuthPageProtector(CryptoService crypto) : IAuthPageProtector
{
    private const string Prefix = "auth-page:v1:";

    public string Protect(string state) => crypto.EncryptSecret(Prefix + state);

    public string? Read(string value) =>
        crypto.DecryptSecret(value) is string text && text.StartsWith(Prefix, StringComparison.Ordinal)
            ? text[Prefix.Length..]
            : null;
}
