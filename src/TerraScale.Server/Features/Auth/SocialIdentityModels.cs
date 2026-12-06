namespace TerraScale.Server.Features.Auth;

public sealed record SocialIdentityInfo(string Provider, string Email, DateTimeOffset CreatedAt);

public sealed record SocialIdentityListResponse(IReadOnlyList<SocialIdentityInfo> Items, IReadOnlyList<string> AvailableProviders);

public sealed record SocialIdentityUnlinkedResponse(string Provider, bool Unlinked);
