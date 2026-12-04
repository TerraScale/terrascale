namespace TerraScale.Sdk;

public sealed class AuthClient
{
    private readonly SdkTransport _transport;

    internal AuthClient(SdkTransport transport) => _transport = transport;

    public Task<RegisterOutcome> RegisterAsync(
        string email,
        string password,
        string name,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RegisterRequest, AuthResponse, RegisterOutcome>(
            HttpMethod.Post,
            "auth/register",
            new RegisterRequest(email, password, name),
            static body => body,
            cancellationToken);

    public Task<LoginOutcome> LoginAsync(string email, string password, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<LoginRequest, AuthResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/login",
            new LoginRequest(email, password),
            static body => body,
            cancellationToken);

    public Task<LogoutOutcome> LogoutAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<LogoutResponse, LogoutOutcome>("auth/logout", static body => body, cancellationToken);

    public Task<GetCurrentUserOutcome> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<UserInfo, GetCurrentUserOutcome>("auth/me", static body => body, cancellationToken);
}
