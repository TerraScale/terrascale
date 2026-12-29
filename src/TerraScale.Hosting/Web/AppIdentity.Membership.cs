namespace TerraScale.Hosting;

public sealed partial class AppIdentity
{
    public ValueTask<AppLoginResult> LoginAsync(AppKey key, string email, string password, bool register, CancellationToken ct) =>
        LoginAsync(key, email, password, register, null, ct);
}
