namespace TerraScale.Ui.Runtime;

public sealed record ReleaseStage(string Label, string Description, string CssClass, string? Spoken = null)
{
    public static readonly ReleaseStage New = new("New", "New feature", "ts-badge-new-feature");

    public static readonly ReleaseStage Alpha = new("Alpha", "Alpha feature, early and may change", "ts-badge-alpha", "early and may change");
}
