using System.Text;

namespace TerraScale.Sdk;

public sealed record EmailChangeRequest(string NewEmail, string? Password = null, string? Code = null)
{
    private bool PrintMembers(StringBuilder builder) => SdkRedaction.Print(
        builder,
        (nameof(NewEmail), NewEmail),
        (nameof(Password), SdkRedaction.Secret(Password)),
        (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record EmailChangePendingResponse(bool Pending, string NewEmail, DateTimeOffset ExpiresAt);

public sealed record ConfirmEmailChangeRequest(string Code)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Code), SdkRedaction.Secret(Code)));
}

public sealed record EmailChangedResponse(string Email, int RevokedSessions);

public readonly union RequestEmailChangeOutcome(EmailChangePendingResponse, ApiFailure) : ISdkOutcome<RequestEmailChangeOutcome>
{
    static RequestEmailChangeOutcome ISdkOutcome<RequestEmailChangeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ConfirmEmailChangeOutcome(EmailChangedResponse, ApiFailure) : ISdkOutcome<ConfirmEmailChangeOutcome>
{
    static ConfirmEmailChangeOutcome ISdkOutcome<ConfirmEmailChangeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AuthClient
{
    public Task<RequestEmailChangeOutcome> RequestEmailChangeAsync(
        string newEmail,
        AccountStepUp? stepUp = null,
        CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<EmailChangeRequest, EmailChangePendingResponse, RequestEmailChangeOutcome>(
            HttpMethod.Post,
            "auth/email-change",
            new EmailChangeRequest(newEmail, stepUp?.Password, stepUp?.Code),
            SdkWireJsonContext.Default.EmailChangeRequest,
            SdkWireJsonContext.Default.EmailChangePendingResponse,
            static body => body,
            cancellationToken);

    public Task<ConfirmEmailChangeOutcome> ConfirmEmailChangeAsync(string code, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ConfirmEmailChangeRequest, EmailChangedResponse, ConfirmEmailChangeOutcome>(
            HttpMethod.Post,
            "auth/email-change/confirm",
            new ConfirmEmailChangeRequest(code),
            SdkWireJsonContext.Default.ConfirmEmailChangeRequest,
            SdkWireJsonContext.Default.EmailChangedResponse,
            static body => body,
            cancellationToken);
}
