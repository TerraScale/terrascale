using System.Text.Json.Serialization;

namespace TerraScale.Server.Features.Auth;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(UserInfo))]
[JsonSerializable(typeof(AuthResponse))]
[JsonSerializable(typeof(LogoutResponse))]
[JsonSerializable(typeof(DeletedResponse))]
[JsonSerializable(typeof(OpenIdConfigurationResponse))]
[JsonSerializable(typeof(JwkKey))]
[JsonSerializable(typeof(JwksResponse))]
[JsonSerializable(typeof(CreateOAuthClientRequest))]
[JsonSerializable(typeof(OAuthClientInfo))]
[JsonSerializable(typeof(CreatedOAuthClientResponse))]
[JsonSerializable(typeof(OAuthClientListResponse))]
[JsonSerializable(typeof(OAuthTokenRequest))]
[JsonSerializable(typeof(OAuthTokenResponse))]
[JsonSerializable(typeof(OAuthErrorResponse))]
[JsonSerializable(typeof(OidcUserInfoResponse))]
[JsonSerializable(typeof(SocialUserProfile))]
[JsonSerializable(typeof(GoogleTokenResponse))]
[JsonSerializable(typeof(GoogleUserInfoResponse))]
[JsonSerializable(typeof(GitHubTokenResponse))]
[JsonSerializable(typeof(GitHubUserResponse))]
[JsonSerializable(typeof(GitHubEmailResponse[]))]
public partial class AuthJsonContext : JsonSerializerContext;
