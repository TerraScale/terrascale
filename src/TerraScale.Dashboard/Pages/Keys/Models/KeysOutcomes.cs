using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Keys.Models;

public sealed record CreateApiKeyInput(string Name, IReadOnlyList<string> Scopes, string ExpiresInDays);

public sealed record CreateOAuthClientInput(string Name, string RedirectUrisRaw, IReadOnlyList<string> Scopes, string ClientType);

public sealed record UpdateOAuthClientInput(string ClientId, string Name, string RedirectUrisRaw);

public readonly record struct KeysRevealed(SecretReveal Reveal, string? ResetFormId, string Tone, string Message, string Title);

public readonly record struct KeysMutated(string? ResetFormId, string Tone, string Message, string Title);

public readonly record struct KeysValidationFailed(string Title, string Message);

public readonly record struct KeysApiFailed(ApiFailure Failure);

public readonly union KeysCommandOutcome(KeysRevealed, KeysMutated, KeysValidationFailed, KeysApiFailed);
