using System.Text;

namespace TerraScale.Sdk;

public sealed record PasskeyDescriptor(string Id, string Type, IReadOnlyList<string>? Transports = null);

public sealed record PasskeyLoginOptionsRequest(string? Email = null);

public sealed record PasskeyLoginOptionsResponse(
    string ChallengeId,
    string Challenge,
    string RpId,
    int TimeoutMs,
    string UserVerification,
    IReadOnlyList<PasskeyDescriptor> AllowCredentials);

public sealed record PasskeyLoginVerifyRequest(
    string ChallengeId,
    string CredentialId,
    string ClientDataJson,
    string AuthenticatorData,
    string Signature,
    string? UserHandle = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(ChallengeId), SdkRedaction.Secret(ChallengeId)),
        (nameof(CredentialId), CredentialId),
        (nameof(Signature), SdkRedaction.Secret(Signature)));
}

public sealed record PasskeyInfo(string Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

public sealed record PasskeyRpInfo(string Id, string Name);

public sealed record PasskeyUserEntity(string Id, string Name, string DisplayName);

public sealed record PasskeyCredParam(string Type, int Alg);

public sealed record PasskeyRegisterOptionsResponse(
    string ChallengeId,
    string Challenge,
    PasskeyRpInfo Rp,
    PasskeyUserEntity User,
    IReadOnlyList<PasskeyCredParam> PubKeyCredParams,
    IReadOnlyList<PasskeyDescriptor> ExcludeCredentials,
    int TimeoutMs,
    string Attestation);

public sealed record PasskeyRegisterVerifyRequest(
    string ChallengeId,
    string? Name,
    string CredentialId,
    string ClientDataJson,
    string AttestationObject,
    IReadOnlyList<string>? Transports = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(ChallengeId), SdkRedaction.Secret(ChallengeId)),
        (nameof(Name), Name),
        (nameof(CredentialId), CredentialId));
}

public sealed record RenamePasskeyRequest(string Name);

public sealed record PasskeyDeletedResponse(bool Deleted);

public readonly union PasskeyLoginOptionsOutcome(PasskeyLoginOptionsResponse, ApiFailure) : ISdkOutcome<PasskeyLoginOptionsOutcome>
{
    static PasskeyLoginOptionsOutcome ISdkOutcome<PasskeyLoginOptionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListPasskeysOutcome(IReadOnlyList<PasskeyInfo>, ApiFailure) : ISdkOutcome<ListPasskeysOutcome>
{
    static ListPasskeysOutcome ISdkOutcome<ListPasskeysOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PasskeyRegisterOptionsOutcome(PasskeyRegisterOptionsResponse, ApiFailure) : ISdkOutcome<PasskeyRegisterOptionsOutcome>
{
    static PasskeyRegisterOptionsOutcome ISdkOutcome<PasskeyRegisterOptionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PasskeyInfoOutcome(PasskeyInfo, ApiFailure) : ISdkOutcome<PasskeyInfoOutcome>
{
    static PasskeyInfoOutcome ISdkOutcome<PasskeyInfoOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeletePasskeyOutcome(PasskeyDeletedResponse, ApiFailure) : ISdkOutcome<DeletePasskeyOutcome>
{
    static DeletePasskeyOutcome ISdkOutcome<DeletePasskeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AuthClient
{
    public Task<PasskeyLoginOptionsOutcome> BeginPasskeyLoginAsync(string? email = null, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PasskeyLoginOptionsRequest, PasskeyLoginOptionsResponse, PasskeyLoginOptionsOutcome>(
            HttpMethod.Post,
            "auth/passkeys/login/options",
            new PasskeyLoginOptionsRequest(email),
            SdkWireJsonContext.Default.PasskeyLoginOptionsRequest,
            SdkWireJsonContext.Default.PasskeyLoginOptionsResponse,
            static body => body,
            cancellationToken);

    public Task<LoginOutcome> CompletePasskeyLoginAsync(PasskeyLoginVerifyRequest request, CancellationToken cancellationToken = default) =>
        CompletePasskeyLoginAsync(request, persistToken: false, cancellationToken);

    public Task<LoginOutcome> CompletePasskeyLoginAsync(PasskeyLoginVerifyRequest request, bool persistToken, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PasskeyLoginVerifyRequest, LoginWireResponse, LoginOutcome>(
            HttpMethod.Post,
            "auth/passkeys/login/verify",
            request,
            SdkWireJsonContext.Default.PasskeyLoginVerifyRequest,
            SdkWireJsonContext.Default.LoginWireResponse,
            body => MapLogin(body, persistToken),
            cancellationToken);

    public Task<ListPasskeysOutcome> ListPasskeysAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<ItemsResponse<PasskeyInfo>, ListPasskeysOutcome>(
            "auth/passkeys",
            SdkWireJsonContext.Default.ItemsResponsePasskeyInfo,
            static body => body.Items,
            cancellationToken);

    public Task<PasskeyRegisterOptionsOutcome> BeginPasskeyRegisterAsync(CancellationToken cancellationToken = default) =>
        BeginPasskeyRegisterAsync(new AccountStepUp(), cancellationToken);

    public Task<PasskeyRegisterOptionsOutcome> BeginPasskeyRegisterAsync(AccountStepUp stepUp, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<AccountStepUp, PasskeyRegisterOptionsResponse, PasskeyRegisterOptionsOutcome>(
            HttpMethod.Post,
            "auth/passkeys/register/options",
            stepUp,
            SdkWireJsonContext.Default.AccountStepUp,
            SdkWireJsonContext.Default.PasskeyRegisterOptionsResponse,
            static body => body,
            cancellationToken);

    public Task<PasskeyInfoOutcome> CompletePasskeyRegisterAsync(PasskeyRegisterVerifyRequest request, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<PasskeyRegisterVerifyRequest, PasskeyInfo, PasskeyInfoOutcome>(
            HttpMethod.Post,
            "auth/passkeys/register/verify",
            request,
            SdkWireJsonContext.Default.PasskeyRegisterVerifyRequest,
            SdkWireJsonContext.Default.PasskeyInfo,
            static body => body,
            cancellationToken);

    public Task<PasskeyInfoOutcome> RenamePasskeyAsync(string id, string name, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<RenamePasskeyRequest, PasskeyInfo, PasskeyInfoOutcome>(
            HttpMethod.Patch,
            $"auth/passkeys/{SdkPath.Segment(id)}",
            new RenamePasskeyRequest(name),
            SdkWireJsonContext.Default.RenamePasskeyRequest,
            SdkWireJsonContext.Default.PasskeyInfo,
            static body => body,
            cancellationToken);

    public Task<DeletePasskeyOutcome> DeletePasskeyAsync(string id, CancellationToken cancellationToken = default) =>
        _transport.DeleteAsync<PasskeyDeletedResponse, DeletePasskeyOutcome>(
            $"auth/passkeys/{SdkPath.Segment(id)}",
            SdkWireJsonContext.Default.PasskeyDeletedResponse,
            static body => body,
            cancellationToken);
}
