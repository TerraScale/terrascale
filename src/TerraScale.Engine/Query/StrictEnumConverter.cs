using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

public sealed class StrictEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(null, allowIntegerValues: false)
    where TEnum : struct, Enum;
