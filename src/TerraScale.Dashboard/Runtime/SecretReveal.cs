using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed record SecretDetail(string Label, string Value);

public sealed record SecretReveal(string Title, string Message, string SecretLabel, string Secret, IReadOnlyList<SecretDetail> Details)
{
    public const string HashedNote = "TerraScale stores only a hash. Copy it now — it cannot be shown again.";

    public const string EncryptedNote = "TerraScale keeps this secret encrypted so it can sign deliveries, but never shows it again. Copy it now.";

    public string? QuickConnectProjectId { get; init; }

    public string StorageNote { get; init; } = HashedNote;

    public const string ElementId = "ts-secret-reveal";

    public ValueTask PatchAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchComponentAsync<SecretRevealBanner>(
            DashboardResponses.Parameters((nameof(SecretRevealBanner.Reveal), this)),
            DashboardTabs.ModalSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
    }
}
