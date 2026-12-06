using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class FilterNodeJsonConverter : JsonConverter<FilterNode>
{
    public override FilterNode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        FilterJson.Read(ref reader);

    public override void Write(Utf8JsonWriter writer, FilterNode value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        FilterJson.Write(writer, value);
    }
}
