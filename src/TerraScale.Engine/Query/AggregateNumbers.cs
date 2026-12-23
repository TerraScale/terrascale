using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

[JsonConverter(typeof(StrictEnumConverter<AggregateNumbers>))]
public enum AggregateNumbers
{
    Json,
    Text,
}
