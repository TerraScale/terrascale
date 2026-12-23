using TerraScale.Ui.Runtime;

namespace TerraScale.Ui.Components;

public sealed record CommandPaletteItem(
    string Id,
    string Label,
    string? Href = null,
    string? Group = null,
    string? Description = null,
    string? Shortcut = null,
    string? Icon = null,
    string? Keywords = null,
    string? OnClick = null,
    string? HrefExpression = null,
    ReleaseStage? Stage = null);

public sealed record ScopePillOption(
    string Value,
    string Label,
    string? Description = null,
    string? Group = null,
    bool Disabled = false,
    bool Danger = false,
    bool Warn = false);

public sealed record BreakdownBarItem(
    string Label,
    string Value,
    double SharePercent,
    string? Detail = null,
    string Tone = "accent");

public enum DialogSize
{
    Auto,
    Compact,
    Panel,
}

public static class DialogSizes
{
    public static DialogSize Resolve(DialogSize size, DialogSize fallback) => size switch
    {
        DialogSize.Auto => fallback,
        DialogSize.Compact or DialogSize.Panel => size,
        _ => fallback,
    };

    public static string ClassName(DialogSize size) => size switch
    {
        DialogSize.Compact => "ts-dialog-compact",
        DialogSize.Auto or DialogSize.Panel => "ts-dialog-panel",
        _ => "ts-dialog-panel",
    };
}
