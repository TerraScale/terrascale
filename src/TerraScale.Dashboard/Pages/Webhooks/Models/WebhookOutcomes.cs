namespace TerraScale.Dashboard.Pages.Webhooks.Models;

public sealed record CreateWebhookInput(string Url, string Description, IReadOnlyList<string> Events, bool Enabled);

public sealed record UpdateWebhookInput(string WebhookId, string Url, string Description, IReadOnlyList<string> Events);
