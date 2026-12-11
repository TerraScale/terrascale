using System.Text;

namespace TerraScale.Sdk;

public sealed record LoginCodeRequest(string Email);

public sealed record LoginCodeRequestedResponse(bool Accepted, string Message);

public sealed record VerifyLoginCodeRequest(string Email, string Code)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Email), Email), (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record MagicLinkRequest(string Email);

public sealed record MagicLinkRequestedResponse(bool Accepted, string Message);

public sealed record VerifyMagicLinkRequest(string Token)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)));
}

public readonly union RequestLoginCodeOutcome(LoginCodeRequestedResponse, ApiFailure) : ISdkOutcome<RequestLoginCodeOutcome>
{
    static RequestLoginCodeOutcome ISdkOutcome<RequestLoginCodeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RequestMagicLinkOutcome(MagicLinkRequestedResponse, ApiFailure) : ISdkOutcome<RequestMagicLinkOutcome>
{
    static RequestMagicLinkOutcome ISdkOutcome<RequestMagicLinkOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AuthClient
{
    public Task<RequestLoginCodeOutcome> RequestLoginCodeAsync(string email, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<LoginCodeRequest, LoginCodeRequestedResponse, RequestLoginCodeOutcome>(
            HttpMethod.Post,
            "auth/login/code",
            new LoginCodeRequest(email),
            SdkWireJsonContext.Default.LoginCodeRequest,
            SdkWireJsonContext.Default.LoginCodeRequestedResponse,
            static body => body,
            cancellationToken);

    public Task<LoginOutcome> VerifyLoginCodeAsync(string email, string code, CancellationToken cancellationToken = default) =>
        VerifyLoginCodeAsync(email, code, persistToken: false, cancellationToken);

    public Task<LoginOutcome> VerifyLoginCodeAsync(string email, string code, bool persistToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<VerifyLoginCodeRequest, LoginWireResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/login/code/verify",
            new VerifyLoginCodeRequest(email, code),
            SdkWireJsonContext.Default.VerifyLoginCodeRequest,
            SdkWireJsonContext.Default.LoginWireResponse,
            body => MapLogin(body, persistToken),
            cancellationToken);

    public Task<RequestMagicLinkOutcome> RequestMagicLinkAsync(string email, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<MagicLinkRequest, MagicLinkRequestedResponse, RequestMagicLinkOutcome>(
            HttpMethod.Post,
            "auth/login/magic",
            new MagicLinkRequest(email),
            SdkWireJsonContext.Default.MagicLinkRequest,
            SdkWireJsonContext.Default.MagicLinkRequestedResponse,
            static body => body,
            cancellationToken);

    public Task<LoginOutcome> VerifyMagicLinkAsync(string token, CancellationToken cancellationToken = default) =>
        VerifyMagicLinkAsync(token, persistToken: false, cancellationToken);

    public Task<LoginOutcome> VerifyMagicLinkAsync(string token, bool persistToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<VerifyMagicLinkRequest, LoginWireResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/login/magic/verify",
            new VerifyMagicLinkRequest(token),
            SdkWireJsonContext.Default.VerifyMagicLinkRequest,
            SdkWireJsonContext.Default.LoginWireResponse,
            body => MapLogin(body, persistToken),
            cancellationToken);
}
