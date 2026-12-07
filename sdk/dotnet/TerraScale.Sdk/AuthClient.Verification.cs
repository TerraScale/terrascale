using System.Text;

namespace TerraScale.Sdk;

public sealed record VerifyEmailRequest(string Token)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)));
}

public sealed record EmailVerifiedResponse(bool Verified);

public sealed record ResendVerificationResponse(bool Sent, bool AlreadyVerified);

public sealed record ForgotPasswordRequest(string Email);

public sealed record ForgotPasswordResponse(bool Accepted, string Message);

public sealed record ResetPasswordRequest(string Token, string NewPassword)
{
    private bool PrintMembers(StringBuilder builder) =>
        SdkRedaction.Print(builder, (nameof(Token), SdkRedaction.Secret(Token)), (nameof(NewPassword), SdkRedaction.Secret(NewPassword)));
}

public sealed record PasswordResetResponse(bool Reset, int RevokedSessions);

public readonly union VerifyEmailOutcome(EmailVerifiedResponse, ApiFailure) : ISdkOutcome<VerifyEmailOutcome>
{
    static VerifyEmailOutcome ISdkOutcome<VerifyEmailOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ResendVerificationOutcome(ResendVerificationResponse, ApiFailure) : ISdkOutcome<ResendVerificationOutcome>
{
    static ResendVerificationOutcome ISdkOutcome<ResendVerificationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ForgotPasswordOutcome(ForgotPasswordResponse, ApiFailure) : ISdkOutcome<ForgotPasswordOutcome>
{
    static ForgotPasswordOutcome ISdkOutcome<ForgotPasswordOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ResetPasswordOutcome(PasswordResetResponse, ApiFailure) : ISdkOutcome<ResetPasswordOutcome>
{
    static ResetPasswordOutcome ISdkOutcome<ResetPasswordOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class AuthClient
{
    public Task<VerifyEmailOutcome> VerifyEmailAsync(string token, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<VerifyEmailRequest, EmailVerifiedResponse, VerifyEmailOutcome>(
            HttpMethod.Post,
            "auth/verify-email",
            new VerifyEmailRequest(token),
            SdkWireJsonContext.Default.VerifyEmailRequest,
            SdkWireJsonContext.Default.EmailVerifiedResponse,
            static body => body,
            cancellationToken);

    public Task<ResendVerificationOutcome> ResendVerificationAsync(CancellationToken cancellationToken = default) =>
        _transport.PostEmptyAsync<ResendVerificationResponse, ResendVerificationOutcome>(
            "auth/resend-verification",
            SdkWireJsonContext.Default.ResendVerificationResponse,
            static body => body,
            cancellationToken);

    public Task<ForgotPasswordOutcome> ForgotPasswordAsync(string email, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ForgotPasswordRequest, ForgotPasswordResponse, ForgotPasswordOutcome>(
            HttpMethod.Post,
            "auth/forgot-password",
            new ForgotPasswordRequest(email),
            SdkWireJsonContext.Default.ForgotPasswordRequest,
            SdkWireJsonContext.Default.ForgotPasswordResponse,
            static body => body,
            cancellationToken);

    public Task<ResetPasswordOutcome> ResetPasswordAsync(string token, string newPassword, CancellationToken cancellationToken = default) =>
        _transport.SendBodyAsync<ResetPasswordRequest, PasswordResetResponse, ResetPasswordOutcome>(
            HttpMethod.Post,
            "auth/reset-password",
            new ResetPasswordRequest(token, newPassword),
            SdkWireJsonContext.Default.ResetPasswordRequest,
            SdkWireJsonContext.Default.PasswordResetResponse,
            static body => body,
            cancellationToken);
}
