namespace TerraScale.Dashboard.Pages.Keys.Models;

public sealed record CreateApiKeyInput(string Name, IReadOnlyList<string> Scopes, string ExpiresInDays, bool EmailVerified);

public sealed record CreateOAuthClientInput(string Name, string RedirectUrisRaw, IReadOnlyList<string> Scopes, string ClientType);

public sealed record UpdateOAuthClientInput(string ClientId, string Name, string RedirectUrisRaw);
