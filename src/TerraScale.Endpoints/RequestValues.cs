using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Primitives;

namespace TerraScale.Endpoints;

internal delegate void ScalarWriter(Utf8JsonWriter writer, string? raw);

internal sealed class ParameterPlan
{
    private readonly ScalarWriter scalar;
    private readonly ScalarWriter? element;

    internal ParameterPlan(int index, JsonPropertyInfo property)
    {
        Index = index;
        Property = property;
        Name = property.Name;
        EncodedName = JsonEncodedText.Encode(property.Name);
        QueryOnly = RequestValues.IsQueryOnly(property);
        (scalar, element) = RequestValues.Compile(property);
    }

    internal int Index { get; }

    internal JsonPropertyInfo Property { get; }

    internal string Name { get; }

    internal JsonEncodedText EncodedName { get; }

    internal bool QueryOnly { get; }

    internal void Write(Utf8JsonWriter writer, StringValues values, bool fromRoute)
    {
        writer.WritePropertyName(EncodedName);
        if (element is null)
        {
            scalar(writer, values.Count == 0 ? null : values[^1]);
            return;
        }

        if (fromRoute && values.Count == 1 && values[0] is { } segment)
        {
            values = segment.Split(',');
        }

        writer.WriteStartArray();
        foreach (var value in values)
        {
            element(writer, value);
        }

        writer.WriteEndArray();
    }
}

internal sealed class ParameterValues
{
    private readonly StringValues[] values;
    private readonly ParameterSource[] sources;
    private readonly ParameterPlan[] order;

    internal ParameterValues(int count)
    {
        values = new StringValues[count];
        sources = new ParameterSource[count];
        order = new ParameterPlan[count];
    }

    internal int RouteCount { get; private set; }

    internal int Count { get; private set; }

    internal void SetRoute(ParameterPlan plan, string? value)
    {
        if (sources[plan.Index] == ParameterSource.None)
        {
            sources[plan.Index] = ParameterSource.Route;
            order[Count++] = plan;
            RouteCount = Count;
        }

        values[plan.Index] = value;
    }

    internal void AddQuery(ParameterPlan plan, string value)
    {
        switch (sources[plan.Index])
        {
            case ParameterSource.Route:
                return;
            case ParameterSource.None:
                sources[plan.Index] = ParameterSource.Query;
                order[Count++] = plan;
                values[plan.Index] = value;
                return;
            case ParameterSource.Query:
                values[plan.Index] = StringValues.Concat(values[plan.Index], value);
                return;
        }
    }

    internal ParameterPlan this[int position] => order[position];

    internal StringValues ValueOf(ParameterPlan plan) => values[plan.Index];

    internal bool IsRouteBound(string name, StringComparison comparison)
    {
        for (var i = 0; i < RouteCount; i++)
        {
            if (string.Equals(order[i].Name, name, comparison))
            {
                return true;
            }
        }

        return false;
    }
}

internal enum ParameterSource : byte
{
    None,
    Route,
    Query,
}

internal static class RequestValues
{
    private static readonly ScalarWriter WriteString = static (writer, raw) =>
    {
        if (raw is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(raw);
        }
    };

    internal static bool IsQueryOnly(JsonPropertyInfo property) =>
        property.AttributeProvider?.IsDefined(typeof(QueryOnlyAttribute), inherit: true) == true
        || property.AssociatedParameter?.AttributeProvider?.IsDefined(typeof(QueryOnlyAttribute), inherit: true) == true;

    internal static bool CanBindFromString(JsonPropertyInfo property)
    {
        var options = property.Options;
        if (property.CustomConverter is not null)
        {
            return true;
        }

        if (IsStructuredNode(property.PropertyType))
        {
            return false;
        }

        if (!options.TryGetTypeInfo(property.PropertyType, out var info))
        {
            return true;
        }

        return info.Kind == JsonTypeInfoKind.None
            || (info.Kind == JsonTypeInfoKind.Enumerable
                && info.ElementType is { } elementType
                && !IsStructuredNode(elementType)
                && (!options.TryGetTypeInfo(elementType, out var element) || element.Kind == JsonTypeInfoKind.None));
    }

    private static bool IsStructuredNode(Type type) => type == typeof(JsonObject) || type == typeof(JsonArray);

    internal static (ScalarWriter Scalar, ScalarWriter? Element) Compile(JsonPropertyInfo property)
    {
        var type = property.PropertyType;
        var options = property.Options;
        if (property.CustomConverter is { } custom)
        {
            return (Scalar(type, IsBuiltIn(custom), options, custom), null);
        }

        if (!options.TryGetTypeInfo(type, out var info))
        {
            return (Scalar(type, builtIn: false, options), null);
        }

        if (info.Kind != JsonTypeInfoKind.Enumerable || type == typeof(string) || !IsBuiltIn(info.Converter) || info.ElementType is not { } elementType)
        {
            return (Scalar(type, IsBuiltIn(options, type, info.Converter), options), null);
        }

        var elementBuiltIn = options.TryGetTypeInfo(elementType, out var element) && IsBuiltIn(options, elementType, element.Converter);
        var compiled = Scalar(elementType, elementBuiltIn, options);
        return (compiled, compiled);
    }

    private static bool IsBuiltIn(JsonSerializerOptions options, Type type, JsonConverter converter) =>
        IsBuiltIn(converter)
        && (Nullable.GetUnderlyingType(type) is not { } underlying
            || (options.TryGetTypeInfo(underlying, out var underlyingInfo) && IsBuiltIn(underlyingInfo.Converter)));

    private static bool IsBuiltIn(JsonConverter converter) => converter.GetType().Assembly == typeof(JsonSerializer).Assembly;

    private static ScalarWriter Scalar(Type type, bool builtIn, JsonSerializerOptions options, JsonConverter? propertyConverter = null)
    {
        if (!builtIn)
        {
            return WriteString;
        }

        var underlying = Nullable.GetUnderlyingType(type);
        var core = Typed(underlying ?? type, options, propertyConverter);
        if (underlying is null)
        {
            return core;
        }

        return (writer, raw) =>
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                writer.WriteNullValue();
            }
            else
            {
                core(writer, raw);
            }
        };
    }

    private static ScalarWriter Typed(Type target, JsonSerializerOptions options, JsonConverter? propertyConverter)
    {
        if (target == typeof(bool))
        {
            return static (writer, raw) =>
            {
                if (raw is not null && bool.TryParse(raw, out var flag))
                {
                    writer.WriteBooleanValue(flag);
                }
                else
                {
                    WriteString(writer, raw);
                }
            };
        }

        if (target == typeof(Guid))
        {
            return static (writer, raw) =>
            {
                if (raw is not null && Guid.TryParse(raw, out var guid))
                {
                    writer.WriteStringValue(guid);
                }
                else
                {
                    WriteString(writer, raw);
                }
            };
        }

        if (target.IsEnum)
        {
            return ReadsEnumNames(target, options, propertyConverter) ? WriteString : EnumNumber(target);
        }

        return Number(target) is { } number
            ? (writer, raw) =>
            {
                if (raw is null || !number(writer, raw))
                {
                    WriteString(writer, raw);
                }
            }
            : WriteString;
    }

    private static ScalarWriter EnumNumber(Type type)
    {
        var integer = Number(type) ?? throw new InvalidOperationException($"Enum {type.Name} has no integral representation.");
        var unsigned = Type.GetTypeCode(type) == TypeCode.UInt64;
        return (writer, raw) =>
        {
            if (raw is null)
            {
                writer.WriteNullValue();
                return;
            }

            if (integer(writer, raw))
            {
                return;
            }

            if (!Enum.TryParse(type, raw, ignoreCase: true, out var named))
            {
                writer.WriteStringValue(raw);
                return;
            }

            var culture = CultureInfo.InvariantCulture;
            if (unsigned)
            {
                writer.WriteNumberValue(Convert.ToUInt64(named, culture));
            }
            else
            {
                writer.WriteNumberValue(Convert.ToInt64(named, culture));
            }
        };
    }

    private delegate bool NumberWriter(Utf8JsonWriter writer, string raw);

    private static NumberWriter? Number(Type type)
    {
        switch (Type.GetTypeCode(type))
        {
            case >= TypeCode.SByte and <= TypeCode.UInt64:
                return WriteInteger;
            case TypeCode.Decimal:
                return static (writer, raw) =>
                {
                    if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var money))
                    {
                        return false;
                    }

                    writer.WriteNumberValue(money);
                    return true;
                };
            case TypeCode.Single or TypeCode.Double:
                return WriteReal;
        }

        if (type == typeof(Int128) || type == typeof(UInt128))
        {
            return WriteInteger;
        }

        return type == typeof(Half) ? WriteReal : null;
    }

    private static bool WriteInteger(Utf8JsonWriter writer, string raw)
    {
        var culture = CultureInfo.InvariantCulture;
        if (long.TryParse(raw, NumberStyles.Integer, culture, out var small))
        {
            writer.WriteNumberValue(small);
            return true;
        }

        if (ulong.TryParse(raw, NumberStyles.Integer, culture, out var unsigned))
        {
            writer.WriteNumberValue(unsigned);
            return true;
        }

        if (Int128.TryParse(raw, NumberStyles.Integer, culture, out var wide))
        {
            writer.WriteRawValue(wide.ToString(culture), skipInputValidation: true);
            return true;
        }

        if (UInt128.TryParse(raw, NumberStyles.Integer, culture, out var wideUnsigned))
        {
            writer.WriteRawValue(wideUnsigned.ToString(culture), skipInputValidation: true);
            return true;
        }

        return false;
    }

    private static bool WriteReal(Utf8JsonWriter writer, string raw)
    {
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real))
        {
            return false;
        }

        writer.WriteNumberValue(real);
        return true;
    }

    private static bool ReadsEnumNames(Type type, JsonSerializerOptions options, JsonConverter? propertyConverter)
    {
        if (propertyConverter is not null)
        {
            for (var converterType = propertyConverter.GetType(); converterType is not null; converterType = converterType.BaseType)
            {
                if (converterType == typeof(JsonStringEnumConverter)
                    || (converterType.IsGenericType && converterType.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>)))
                {
                    return true;
                }
            }

            return false;
        }

        if (!options.TryGetTypeInfo(type, out var info) || Enum.GetNames(type) is not [var first, ..])
        {
            return false;
        }

        return JsonSerializer.Serialize(Enum.Parse(type, first), info).StartsWith('"');
    }
}
