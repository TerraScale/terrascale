using TerraScale.Dashboard.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public sealed record SecretDetail(string Label, string Value);

public sealed record SecretReveal(string Title, string Message, string SecretLabel, string Secret, IReadOnlyList<SecretDetail> Details)
{
    public string? QuickConnectProjectId { get; init; }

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
