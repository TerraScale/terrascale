using TerraScale.Ui.Runtime;

namespace TerraScale.Dashboard.Components;

public sealed record PanelTab(string Key, string Label, CollectionCount? Count = null, CountNoun? Noun = null, string? Tone = null, string? ToneLabel = null, string? Icon = null);
