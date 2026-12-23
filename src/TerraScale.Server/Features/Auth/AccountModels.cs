using System.Text.Json.Serialization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthBusy(TimeSpan RetryAfter);

public readonly record struct AuthThrottled(TimeSpan RetryAfter);

public readonly record struct AccountLocked(DateTimeOffset RetryAt);

public readonly union AccountRegisterOutcome(AuthResponse, SystemConflict, SystemValidation, AuthBusy, SystemStorageError);

public readonly union AccountLoginOutcome(UserInfo, SystemValidation, AuthThrottled, AuthBusy, AccountLocked, SystemStorageError);

public readonly union SessionIssueOutcome(AuthResponse, SystemStorageError);

public readonly record struct PasswordAccepted(string UserId);

public readonly record struct PasswordNotSet(string UserId);

public readonly union PasswordCheckOutcome(PasswordAccepted, PasswordNotSet, WrongPassword, AccountLocked, AuthThrottled, AuthBusy, UserNotFound, SystemStorageError);

public readonly union UserSessionIssueOutcome(AuthResponse, UserNotFound, SystemStorageError);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record UpdateProfileRequest(string Name);

public sealed record PasswordChangedResponse(bool Changed, int RevokedSessions);

public sealed record SessionInfo(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool Current, string? Browser, string? System, string? Country);

public sealed record SessionListResponse(IReadOnlyList<SessionInfo> Items);

public sealed record SessionsRevokedResponse(int Revoked);

public sealed record AccountDeletedResponse(string Id, int DeletedProjects, bool Deleted = true);

public readonly record struct WrongPassword(string Message);

public readonly union PasswordChangeOutcome(PasswordChangedResponse, SystemValidation, WrongPassword, AccountLocked, AuthThrottled, AuthBusy, UserNotFound, SystemStorageError);

public readonly union SessionListOutcome(IReadOnlyList<SessionInfo>, SystemStorageError);

public readonly union SessionRevokeOutcome(bool, SystemNotFound, SystemStorageError);

public readonly union SessionsRevokeAllOutcome(int, SystemStorageError);

public readonly union ProfileUpdateOutcome(UserInfo, SystemValidation, UserNotFound, SystemStorageError);

public readonly union AccountDeleteOutcome(AccountDeletedResponse, UserNotFound, SystemConflict, SystemBusy, SystemStorageError);

public sealed record UpdateOAuthClientRequest(string? Name = null, IReadOnlyList<string>? RedirectUris = null);

public sealed record OAuthRevokeRequest(
    [property: JsonPropertyName("token")] string? Token = null,
    [property: JsonPropertyName("token_type_hint")] string? TokenTypeHint = null,
    [property: JsonPropertyName("client_id")] string? ClientId = null,
    [property: JsonPropertyName("client_secret")] string? ClientSecret = null);

public sealed record OAuthRevokeResponse(bool Revoked);

public sealed record VerifyEmailRequest(string Token);

public sealed record EmailVerifiedResponse(bool Verified);

public sealed record ResendVerificationResponse(bool Sent, bool AlreadyVerified);

public sealed record ForgotPasswordRequest(string Email);

public sealed record ForgotPasswordResponse(bool Accepted, string Message);

public sealed record ResetPasswordRequest(string Token, string NewPassword);

public sealed record PasswordResetResponse(bool Reset, int RevokedSessions);

public sealed record LoginCodeRequest(string Email);

public sealed record LoginCodeRequestedResponse(bool Accepted, string Message);

public sealed record VerifyLoginCodeRequest(string Email, string Code);

public sealed record MagicLinkRequest(string Email);

public sealed record MagicLinkRequestedResponse(bool Accepted, string Message);

public sealed record VerifyMagicLinkRequest(string Token);

public sealed record EmailChangeRequest(string NewEmail, string? Password = null, string? Code = null);

public sealed record EmailChangePendingResponse(bool Pending, string NewEmail, DateTimeOffset ExpiresAt);

public sealed record ConfirmEmailChangeRequest(string Code);

public sealed record EmailChangedResponse(string Email, int RevokedSessions);
