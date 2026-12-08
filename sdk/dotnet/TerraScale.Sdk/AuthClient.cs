namespace TerraScale.Sdk;

public sealed partial class AuthClient
{
    private const string NextQuery = "next";

    private const int MaxReturnUrlLength = 2048;

    private readonly SdkTransport _transport;

    internal AuthClient(SdkTransport transport) => _transport = transport;

    public Task<RegisterOutcome> RegisterAsync(
        string email,
        string password,
        string name,
        CancellationToken cancellationToken = default) =>
        RegisterAsync(email, password, name, persistToken: false, cancellationToken);

    public Task<RegisterOutcome> RegisterAsync(
        string email,
        string password,
        string name,
        bool persistToken,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RegisterRequest, AuthResponse, RegisterOutcome>(
            HttpMethod.Post,
            "auth/register",
            new RegisterRequest(email, password, name),
            SdkWireJsonContext.Default.RegisterRequest,
            SdkWireJsonContext.Default.AuthResponse,
            body => Persist(body, persistToken),
            cancellationToken);

    public Task<LoginOutcome> LoginAsync(string email, string password, CancellationToken cancellationToken = default) =>
        LoginAsync(email, password, persistToken: false, cancellationToken);

    public Task<LoginOutcome> LoginAsync(string email, string password, bool persistToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<LoginRequest, LoginWireResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/login",
            new LoginRequest(email, password),
            SdkWireJsonContext.Default.LoginRequest,
            SdkWireJsonContext.Default.LoginWireResponse,
            body => MapLogin(body, persistToken),
            cancellationToken);

    public Task<LogoutOutcome> LogoutAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<LogoutResponse, LogoutOutcome>("auth/logout", SdkWireJsonContext.Default.LogoutResponse, static body => body, cancellationToken);

    public Task<GetCurrentUserOutcome> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<UserInfo, GetCurrentUserOutcome>("auth/me", SdkWireJsonContext.Default.UserInfo, static body => body, cancellationToken);

    public Task<ChangePasswordOutcome> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ChangePasswordRequest, PasswordChangedResponse, ChangePasswordOutcome>(
            HttpMethod.Post,
            "auth/password",
            new ChangePasswordRequest(currentPassword, newPassword),
            SdkWireJsonContext.Default.ChangePasswordRequest,
            SdkWireJsonContext.Default.PasswordChangedResponse,
            static body => body,
            cancellationToken);

    public Task<ListSessionsOutcome> ListSessionsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<AccountSession>, ListSessionsOutcome>("auth/sessions", SdkWireJsonContext.Default.ItemsResponseAccountSession, static body => body.Items, cancellationToken);

    public Task<RevokeSessionOutcome> RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<DeletedResponse, RevokeSessionOutcome>(
            $"auth/sessions/{SdkPath.Segment(sessionId)}",
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);

    public Task<LogoutAllOutcome> LogoutAllAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<SessionsRevokedResponse, LogoutAllOutcome>("auth/logout-all", SdkWireJsonContext.Default.SessionsRevokedResponse, static body => body, cancellationToken);

    public Task<UpdateMeOutcome> UpdateMeAsync(string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<UpdateProfileRequest, UserInfo, UpdateMeOutcome>(
            HttpMethod.Patch,
            "auth/me",
            new UpdateProfileRequest(name),
            SdkWireJsonContext.Default.UpdateProfileRequest,
            SdkWireJsonContext.Default.UserInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteMeOutcome> DeleteMeAsync(CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<AccountDeletedResponse, DeleteMeOutcome>("auth/me", SdkWireJsonContext.Default.AccountDeletedResponse, static body => body, cancellationToken);

    public Task<DeleteMeOutcome> DeleteMeAsync(AccountStepUp stepUp, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<AccountStepUp, AccountDeletedResponse, DeleteMeOutcome>(
            HttpMethod.Delete,
            "auth/me",
            stepUp,
            SdkWireJsonContext.Default.AccountStepUp,
            SdkWireJsonContext.Default.AccountDeletedResponse,
            static body => body,
            cancellationToken);

    public Task<GetStepUpRequirementsOutcome> GetStepUpRequirementsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<AccountStepUpRequirements, GetStepUpRequirementsOutcome>(
            "auth/me/step-up",
            SdkWireJsonContext.Default.AccountStepUpRequirements,
            static body => body,
            cancellationToken);

    public SocialStartUrlOutcome SocialStartUrl(string provider, string? next = null)
    {
        var path = $"auth/social/{SdkPath.Segment(provider)}/start";
        if (SdkPath.Validate(path) is { } invalid)
        {
            return invalid;
        }
        if (next is not null && !IsSafeReturnUrl(next))
        {
            return (ApiFailure)new ValidationFailed(ApiErrorCodes.InvalidReturnUrl, "next must be a relative path starting with a single '/'.");
        }
        return _transport.ResolveUri(SdkPath.WithQuery(path, (NextQuery, next)));
    }

    private AuthResponse Persist(AuthResponse body, bool persistToken)
    {
        if (persistToken)
        {
            _transport.Session.Token = body.Token;
        }
        return body;
    }

    private static bool IsSafeReturnUrl(string value) =>
        value.Length is > 0 and <= MaxReturnUrlLength
        && value[0] == '/'
        && (value.Length == 1 || value[1] != '/')
        && !value.Contains('\\', StringComparison.Ordinal)
        && !value.Any(char.IsControl);
}
