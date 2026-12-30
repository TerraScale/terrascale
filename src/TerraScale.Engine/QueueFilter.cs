using System.Text.Json;

namespace TerraScale.Engine;

public static class QueueFilter
{
    public const int MaxFields = 20;
    public const int MaxBytes = 4_096;
    private const int MaxValues = 100;

    public static string? Problem(JsonElement filter)
    {
        if (filter.ValueKind != JsonValueKind.Object)
        {
            return "filter must be a JSON object of field names and the values they may have.";
        }

        if (filter.GetRawText().Length > MaxBytes)
        {
            return $"filter must not be longer than {MaxBytes} characters.";
        }

        var fields = 0;
        foreach (var field in filter.EnumerateObject())
        {
            if (++fields > MaxFields)
            {
                return $"filter must not have more than {MaxFields} fields.";
            }

            if (field.Name.Length == 0)
            {
                return "filter has an empty field name.";
            }

            if (ConditionProblem(field.Name, field.Value) is { } problem)
            {
                return problem;
            }
        }

        return fields == 0 ? "filter needs at least one field; leave it out to receive every message." : null;
    }

    public static bool Matches(JsonElement filter, JsonElement body)
    {
        foreach (var field in filter.EnumerateObject())
        {
            var found = TryFind(body, field.Name, out var value);
            if (!Holds(field.Value, found, value))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ConditionProblem(string name, JsonElement condition)
    {
        switch (condition.ValueKind)
        {
            case JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                return null;
            case JsonValueKind.Array:
                if (condition.GetArrayLength() is 0 or > MaxValues)
                {
                    return $"filter.{name} needs 1 to {MaxValues} values.";
                }

                foreach (var item in condition.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array || ConditionProblem(name, item) is not null)
                    {
                        return $"filter.{name} must list plain values or conditions such as {{\"gte\": 100}}.";
                    }
                }

                return null;
            default:
                var any = false;
                foreach (var test in condition.EnumerateObject())
                {
                    any = true;
                    var fits = test.Name switch
                    {
                        "eq" or "ne" => test.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array),
                        "in" or "nin" => test.Value.ValueKind == JsonValueKind.Array && test.Value.GetArrayLength() is > 0 and <= MaxValues,
                        "gt" or "gte" or "lt" or "lte" => test.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String,
                        "prefix" => test.Value.ValueKind == JsonValueKind.String,
                        "exists" => test.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        _ => false,
                    };
                    if (!fits)
                    {
                        return $"filter.{name}.{test.Name} is not a condition with a fitting value. Use eq, ne, in, nin, gt, gte, lt, lte, prefix or exists.";
                    }
                }

                return any ? null : $"filter.{name} has no condition.";
        }
    }

    private static bool TryFind(JsonElement body, string name, out JsonElement value)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out value))
        {
            return true;
        }

        value = body;
        var rest = name.AsSpan();
        while (true)
        {
            var dot = rest.IndexOf('.');
            var part = dot < 0 ? rest : rest[..dot];
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value))
            {
                value = default;
                return false;
            }

            if (dot < 0)
            {
                return true;
            }

            rest = rest[(dot + 1)..];
        }
    }

    private static bool Holds(JsonElement condition, bool found, JsonElement value)
    {
        switch (condition.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in condition.EnumerateArray())
                {
                    if (Holds(item, found, value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Object:
                foreach (var test in condition.EnumerateObject())
                {
                    if (!HoldsTest(test.Name, test.Value, found, value))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return found && HasValue(value, condition);
        }
    }

    private static bool HoldsTest(string test, JsonElement wanted, bool found, JsonElement value) => test switch
    {
        "eq" => found && HasValue(value, wanted),
        "ne" => !found || !HasValue(value, wanted),
        "in" => found && HasAny(value, wanted),
        "nin" => !found || !HasAny(value, wanted),
        "gt" => found && Compare(value, wanted) is > 0,
        "gte" => found && Compare(value, wanted) is >= 0,
        "lt" => found && Compare(value, wanted) is < 0,
        "lte" => found && Compare(value, wanted) is <= 0,
        "prefix" => found && value.ValueKind == JsonValueKind.String && value.GetString()!.StartsWith(wanted.GetString()!, StringComparison.Ordinal),
        "exists" => found == wanted.GetBoolean(),
        _ => false,
    };

    private static bool HasAny(JsonElement value, JsonElement wanted)
    {
        foreach (var item in wanted.EnumerateArray())
        {
            if (HasValue(value, item))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasValue(JsonElement value, JsonElement wanted)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return JsonElement.DeepEquals(value, wanted);
        }

        foreach (var item in value.EnumerateArray())
        {
            if (JsonElement.DeepEquals(item, wanted))
            {
                return true;
            }
        }

        return false;
    }

    private static int? Compare(JsonElement value, JsonElement wanted) => (value.ValueKind, wanted.ValueKind) switch
    {
        (JsonValueKind.Number, JsonValueKind.Number) => value.GetDouble().CompareTo(wanted.GetDouble()),
        (JsonValueKind.String, JsonValueKind.String) => string.CompareOrdinal(value.GetString(), wanted.GetString()),
        _ => null,
    };
}
