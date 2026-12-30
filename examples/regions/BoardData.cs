using System.Text.Json.Serialization;

public sealed record Edit(string Visitor, string Token, int Index, int X, int Y, int Color, string Text);
public sealed record BoardNote(string Token, int Index, int X, int Y, int Color, string Text, long Expires);
public sealed record Snapshot(BoardNote[] Board);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Edit))]
[JsonSerializable(typeof(BoardNote))]
[JsonSerializable(typeof(Snapshot))]
internal sealed partial class BoardJson : JsonSerializerContext;
