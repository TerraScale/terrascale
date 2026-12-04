namespace TerraScale.Sdk;

public readonly record struct Unauthorized(string Message);

public readonly record struct Forbidden(string Message);

public readonly record struct InvalidCredentials(string Message);

public readonly record struct EmailTaken(string Message);

public readonly record struct ValidationFailed(string Message);

public readonly union RegisterOutcome(
    AuthResponse,
    ValidationFailed,
    EmailTaken,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<RegisterOutcome>
{
    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "validation_error" => new ValidationFailed(error.Message),
        "conflict" => new EmailTaken(error.Message),
        _ => error.Unexpected(),
    };

    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union LoginOutcome(
    AuthResponse,
    InvalidCredentials,
    ValidationFailed,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<LoginOutcome>
{
    static LoginOutcome ISdkOutcome<LoginOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "invalid_credentials" => new InvalidCredentials(error.Message),
        "validation_error" => new ValidationFailed(error.Message),
        _ => error.Unexpected(),
    };

    static LoginOutcome ISdkOutcome<LoginOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static LoginOutcome ISdkOutcome<LoginOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static LoginOutcome ISdkOutcome<LoginOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static LoginOutcome ISdkOutcome<LoginOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union LogoutOutcome(
    LogoutResponse,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<LogoutOutcome>
{
    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromError(SdkErrorReply error) => error.Unexpected();

    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public readonly union GetCurrentUserOutcome(
    UserInfo,
    Unauthorized,
    Forbidden,
    ServerFailure,
    TransportFailure,
    RequestTimedOut,
    UnexpectedResponse) : ISdkOutcome<GetCurrentUserOutcome>
{
    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromError(SdkErrorReply error) => error.Code switch
    {
        "unauthorized" => new Unauthorized(error.Message),
        "forbidden" => new Forbidden(error.Message),
        _ => error.Unexpected(),
    };

    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromServerFailure(ServerFailure failure) => failure;

    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromTransportFailure(TransportFailure failure) => failure;

    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromTimeout(RequestTimedOut timeout) => timeout;

    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromUnexpected(UnexpectedResponse response) => response;
}

public sealed class AuthClient
{
    private readonly SdkTransport _transport;

    internal AuthClient(SdkTransport transport) => _transport = transport;

    public Task<RegisterOutcome> RegisterAsync(
        string email,
        string password,
        string name,
        CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<AuthResponse, RegisterOutcome>(
            HttpMethod.Post,
            "auth/register",
            SdkTransport.Json(new RegisterRequest(email, password, name), SdkJsonContext.Default.RegisterRequest),
            SdkJsonContext.Default.AuthResponse,
            static body => body,
            cancellationToken);

    public Task<LoginOutcome> LoginAsync(string email, string password, CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<AuthResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/login",
            SdkTransport.Json(new LoginRequest(email, password), SdkJsonContext.Default.LoginRequest),
            SdkJsonContext.Default.AuthResponse,
            static body => body,
            cancellationToken);

    public Task<LogoutOutcome> LogoutAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<LogoutResponse, LogoutOutcome>(
            HttpMethod.Post,
            "auth/logout",
            null,
            SdkJsonContext.Default.LogoutResponse,
            static body => body,
            cancellationToken);

    public Task<GetCurrentUserOutcome> GetCurrentUserAsync(CancellationToken cancellationToken = default) =>
        _transport.SendJsonAsync<UserInfo, GetCurrentUserOutcome>(
            HttpMethod.Get,
            "auth/me",
            null,
            SdkJsonContext.Default.UserInfo,
            static body => body,
            cancellationToken);
}
