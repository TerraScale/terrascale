namespace TerraScale.Ui.Components.Apps;

public sealed record AppPage(
    string Title,
    IReadOnlyList<AppNode> Children,
    string? Description = null,
    string? Brand = null,
    string? Accent = null,
    string? Language = null,
    bool Live = true);

public sealed record AppNode(
    string Kind,
    string? Text = null,
    string? Value = null,
    string? Name = null,
    string? Action = null,
    string? Tone = null,
    IReadOnlyList<AppNode>? Children = null,
    bool Disabled = false,
    bool Required = false);
