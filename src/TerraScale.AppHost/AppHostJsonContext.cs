using System.Text.Json.Serialization;

namespace TerraScale.AppHost;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<PeerFileEntry>))]
internal sealed partial class AppHostJsonContext : JsonSerializerContext;
