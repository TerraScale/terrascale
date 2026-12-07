using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public sealed record CreateWebhookInput(string Url, string Description, IReadOnlyList<string> Events);

public sealed record UpdateWebhookInput(string WebhookId, string Url, string Description, IReadOnlyList<string> Events);

public readonly record struct WebhookRevealed(string? SelectedId, SecretReveal Reveal, string? ResetFormId, string Tone, string Message, string Title);

public readonly record struct WebhookMutated(string? SelectedId, string Tone, string Message, string Title);

public readonly record struct WebhookValidationFailed(string Title, string Message);

public readonly record struct WebhookApiFailed(ApiFailure Failure);

public readonly union WebhookCommandOutcome(WebhookRevealed, WebhookMutated, WebhookValidationFailed, WebhookApiFailed);
