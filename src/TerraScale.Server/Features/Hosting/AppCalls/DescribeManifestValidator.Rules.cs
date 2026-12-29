using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public static partial class DescribeManifestValidator
{
    private static HostingError? ValidateJsonSchema(JsonElement schema, string location)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid($"{location} must be a JSON Schema object.");
        }

        var size = Encoding.UTF8.GetByteCount(schema.GetRawText());
        if (size > DescribeManifestLimits.MaxSchemaBytes)
        {
            return HostingError.Invalid($"{location} exceeds the {DescribeManifestLimits.MaxSchemaBytes} byte JSON Schema limit.");
        }

        if (schema.TryGetProperty("type", out var rootType))
        {
            if (rootType.ValueKind != JsonValueKind.String || !string.Equals(rootType.GetString(), "object", StringComparison.Ordinal))
            {
                return HostingError.Invalid($"{location}.type must be \"object\" when specified.");
            }
        }

        var nodes = 0;
        return WalkSchemaNode(schema, location, depth: 1, isSchemaMap: false, ref nodes);
    }

    private static HostingError? WalkSchemaNode(
        JsonElement node,
        string location,
        int depth,
        bool isSchemaMap,
        ref int nodes)
    {
        if (depth > DescribeManifestLimits.MaxSchemaDepth)
        {
            return HostingError.Invalid($"{location} exceeds the maximum JSON Schema depth of {DescribeManifestLimits.MaxSchemaDepth}.");
        }

        nodes++;
        if (nodes > DescribeManifestLimits.MaxSchemaNodes)
        {
            return HostingError.Invalid($"{location} exceeds the maximum JSON Schema node count of {DescribeManifestLimits.MaxSchemaNodes}.");
        }

        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in node.EnumerateObject())
            {
                if (!isSchemaMap)
                {
                    if (string.Equals(prop.Name, "$ref", StringComparison.Ordinal))
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String
                            || prop.Value.GetString() is not { } reference
                            || !reference.StartsWith("#/", StringComparison.Ordinal))
                        {
                            return HostingError.Invalid($"{location}.$ref only allows local '#/' references.");
                        }
                    }
                    else if (string.Equals(prop.Name, "type", StringComparison.Ordinal))
                    {
                        if (!IsValidSchemaType(prop.Value))
                        {
                            return HostingError.Invalid($"{location}.type must be a valid JSON Schema type name or array of type names.");
                        }
                    }
                }

                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var childIsMap = !isSchemaMap
                        && prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Name is "properties" or "patternProperties" or "$defs" or "definitions";
                    var childError = WalkSchemaNode(prop.Value, location, depth + 1, childIsMap, ref nodes);
                    if (childError is not null)
                    {
                        return childError;
                    }
                }
                else
                {
                    nodes++;
                    if (nodes > DescribeManifestLimits.MaxSchemaNodes)
                    {
                        return HostingError.Invalid($"{location} exceeds the maximum JSON Schema node count of {DescribeManifestLimits.MaxSchemaNodes}.");
                    }
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var childError = WalkSchemaNode(item, location, depth + 1, isSchemaMap: false, ref nodes);
                    if (childError is not null)
                    {
                        return childError;
                    }
                }
                else
                {
                    nodes++;
                    if (nodes > DescribeManifestLimits.MaxSchemaNodes)
                    {
                        return HostingError.Invalid($"{location} exceeds the maximum JSON Schema node count of {DescribeManifestLimits.MaxSchemaNodes}.");
                    }
                }
            }
        }

        return null;
    }

    private static bool IsValidSchemaType(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString() is { } name && SchemaTypes.Contains(name);
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            var count = 0;
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name || !SchemaTypes.Contains(name))
                {
                    return false;
                }

                count++;
            }

            return count > 0;
        }

        return false;
    }

    private static (AppLocalizedText? Value, HostingError? Error) ReadLocalizedText(
        Dictionary<string, JsonElement> props,
        string key,
        string location,
        int maxLength,
        bool allowPlainString)
    {
        var field = $"{location}.{key}";
        if (!props.TryGetValue(key, out var el))
        {
            return (null, HostingError.Invalid($"{field} is required."));
        }

        if (allowPlainString && el.ValueKind == JsonValueKind.String)
        {
            if (!TryNormalizeText(el.GetString(), maxLength, out var plain, out var reason))
            {
                return (null, HostingError.Invalid($"{field} {reason}"));
            }

            return (new AppLocalizedText(plain, plain), null);
        }

        var objError = ReadObjectProperties(el, field, LocaleKeys, out var locales);
        if (objError is not null)
        {
            return (null, objError);
        }

        string? ptBr = null;
        if (locales.TryGetValue("pt-BR", out var ptEl) && ptEl.ValueKind != JsonValueKind.Null)
        {
            if (ptEl.ValueKind != JsonValueKind.String)
            {
                return (null, HostingError.Invalid($"{field}.pt-BR must be a string."));
            }

            if (!TryNormalizeText(ptEl.GetString(), maxLength, out var normalized, out var reason))
            {
                return (null, HostingError.Invalid($"{field}.pt-BR {reason}"));
            }

            ptBr = normalized;
        }

        string? en = null;
        if (locales.TryGetValue("en", out var enEl) && enEl.ValueKind != JsonValueKind.Null)
        {
            if (enEl.ValueKind != JsonValueKind.String)
            {
                return (null, HostingError.Invalid($"{field}.en must be a string."));
            }

            if (!TryNormalizeText(enEl.GetString(), maxLength, out var normalized, out var reason))
            {
                return (null, HostingError.Invalid($"{field}.en {reason}"));
            }

            en = normalized;
        }

        if (ptBr is null && en is null)
        {
            return (null, HostingError.Invalid($"{field} must provide \"pt-BR\", \"en\", or both."));
        }

        return (new AppLocalizedText(ptBr ?? en!, en ?? ptBr!), null);
    }

    private static (string? Value, HostingError? Error) ReadOptionalPermission(
        Dictionary<string, JsonElement> props,
        string location)
    {
        if (!props.TryGetValue("permission", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return (null, null);
        }

        if (el.ValueKind != JsonValueKind.String
            || el.GetString() is not { } perm
            || !IsValidPermissionId(perm))
        {
            return (null, HostingError.Invalid($"{location}.permission must match ^[a-z][a-z0-9._:-]{{0,{DescribeManifestLimits.MaxPermissionIdLength - 1}}}$."));
        }

        return (perm, null);
    }

    private static HostingError? ReadObjectProperties(
        JsonElement element,
        string path,
        FrozenSet<string> allowedKeys,
        out Dictionary<string, JsonElement> properties)
    {
        properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid($"{path} must be a JSON object.");
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (!allowedKeys.Contains(prop.Name))
            {
                var allowed = string.Join(", ", allowedKeys.Order(StringComparer.Ordinal));
                return HostingError.Invalid($"{path}.{prop.Name} is not a recognized key. Allowed keys: {allowed}.");
            }

            if (!properties.TryAdd(prop.Name, prop.Value))
            {
                return HostingError.Invalid($"{path}.{prop.Name} is duplicated.");
            }
        }

        return null;
    }

    private static bool TryReadRequiredString(
        Dictionary<string, JsonElement> props,
        string key,
        string location,
        out string value,
        out HostingError? error)
    {
        value = string.Empty;
        error = null;
        if (!props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.String || el.GetString() is not { } text)
        {
            error = HostingError.Invalid($"{location}.{key} is required and must be a string.");
            return false;
        }

        value = text;
        return true;
    }

    private static bool TryNormalizeText(string? raw, int maxLength, out string normalized, out string reason)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            reason = "must be a non-empty string.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > maxLength)
        {
            reason = $"must be at most {maxLength} characters.";
            return false;
        }

        if (HasControlChar(trimmed))
        {
            reason = "must not contain control characters.";
            return false;
        }

        normalized = trimmed;
        reason = string.Empty;
        return true;
    }

    private static string[] CollectMountPrefixes(AppManifest manifest)
    {
        if (manifest.Routes.Count == 0)
        {
            return [string.Empty];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in manifest.Routes)
        {
            var normalized = NormalizeMount(route.Path);
            seen.Add(normalized == "/" ? string.Empty : normalized);
        }

        return [.. seen];
    }

    internal static string NormalizeMount(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return "/";
        }

        var trimmed = path.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        trimmed = trimmed.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private static bool IsValidMenuPath(string path, string[] mountPrefixes, out string reason)
    {
        if (string.IsNullOrEmpty(path) || path.Length > DescribeManifestLimits.MaxPathLength)
        {
            reason = $"must be between 1 and {DescribeManifestLimits.MaxPathLength} characters.";
            return false;
        }

        if (path[0] != '/')
        {
            reason = "must start with '/'.";
            return false;
        }

        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "must not start with '//'.";
            return false;
        }

        if (path.AsSpan().ContainsAny(DisallowedPathChars) || HasControlChar(path) || HasWhitespace(path))
        {
            reason = "must be a clean relative path without scheme, query, fragment, backslash, whitespace or control characters.";
            return false;
        }

        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg == ".." || seg == ".")
            {
                reason = "must not contain '.' or '..' segments.";
                return false;
            }
        }

        for (var i = 0; i < mountPrefixes.Length; i++)
        {
            var prefix = mountPrefixes[i];
            var combined = prefix + path;
            if (!Uri.TryCreate(ProbeBaseUri, combined, out var resolved)
                || !string.Equals(resolved.Scheme, ProbeBaseUri.Scheme, StringComparison.Ordinal)
                || !string.Equals(resolved.Authority, ProbeBaseUri.Authority, StringComparison.Ordinal))
            {
                reason = "must resolve inside the app mount.";
                return false;
            }

            if (prefix.Length > 0)
            {
                var expectedBoundary = prefix + "/";
                if (!string.Equals(resolved.AbsolutePath, prefix, StringComparison.Ordinal)
                    && !resolved.AbsolutePath.StartsWith(expectedBoundary, StringComparison.Ordinal))
                {
                    reason = "must stay inside the app mount.";
                    return false;
                }
            }
        }

        reason = string.Empty;
        return true;
    }

    private static bool IsValidId(string value) =>
        value.Length is >= 1 and <= DescribeManifestLimits.MaxIdLength
        && char.IsAsciiLetterLower(value[0])
        && value.AsSpan(1).IndexOfAnyExcept(IdChars) < 0;

    private static bool IsValidPermissionId(string value) =>
        value.Length is >= 1 and <= DescribeManifestLimits.MaxPermissionIdLength
        && char.IsAsciiLetterLower(value[0])
        && value.AsSpan(1).IndexOfAnyExcept(PermissionChars) < 0;

    private static bool IsValidIcon(string value) =>
        value.Length is >= 1 and <= DescribeManifestLimits.MaxIconLength
        && (char.IsAsciiLetterLower(value[0]) || char.IsAsciiDigit(value[0]))
        && value.AsSpan(1).IndexOfAnyExcept(IconChars) < 0;

    private static bool IsValidExportName(string value) =>
        value.Length is >= 1 and <= 64
        && char.IsAsciiLetterLower(value[0])
        && value.AsSpan(1).IndexOfAnyExcept(ExportTailChars) < 0;

    private static bool HasControlChar(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasWhitespace(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsWhiteSpace(value[i]))
            {
                return true;
            }
        }

        return false;
    }
}
