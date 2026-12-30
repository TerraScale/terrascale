using System.Buffers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.AppCalls;

public static partial class DescribeManifestValidator
{
    private static readonly FrozenSet<string> RootKeys = FrozenSet.Create(
        StringComparer.Ordinal, "menu", "permissions", "tools");

    private static readonly FrozenSet<string> MenuKeys = FrozenSet.Create(
        StringComparer.Ordinal, "id", "path", "icon", "order", "label", "permission");

    private static readonly FrozenSet<string> PermissionKeys = FrozenSet.Create(
        StringComparer.Ordinal, "id", "label");

    private static readonly FrozenSet<string> ToolKeys = FrozenSet.Create(
        StringComparer.Ordinal, "name", "export", "description", "input", "permission");

    private static readonly FrozenSet<string> LocaleKeys = FrozenSet.Create(
        StringComparer.Ordinal, "pt-BR", "en");

    private static readonly FrozenSet<string> SchemaTypes = FrozenSet.Create(
        StringComparer.Ordinal, "object", "array", "string", "number", "integer", "boolean", "null");

    private static readonly SearchValues<char> IdChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789._-");

    private static readonly SearchValues<char> PermissionChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789._:-");

    private static readonly SearchValues<char> IconChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_-");

    private static readonly SearchValues<char> ExportTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly SearchValues<char> DisallowedPathChars =
        SearchValues.Create("\\:?#");

    private static readonly Uri ProbeBaseUri = new("https://app.invalid", UriKind.Absolute);

    public static DescribeManifestValidationResult Validate(
        JsonElement meta,
        ReadOnlyMemory<byte> body,
        AppManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (!body.IsEmpty)
        {
            return HostingError.Invalid(
                "describe_manifest must return an empty body and place menu, permissions and tools in the metadata object.");
        }

        if (meta.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid("describe_manifest must return a JSON object.");
        }

        var rawBytes = Encoding.UTF8.GetByteCount(meta.GetRawText());
        if (rawBytes > DescribeManifestLimits.MaxBytes)
        {
            return HostingError.Invalid(
                $"describe_manifest output exceeds the {DescribeManifestLimits.MaxBytes} byte limit.");
        }

        var rootError = ReadObjectProperties(meta, "describe_manifest", RootKeys, out var root);
        if (rootError is not null)
        {
            return rootError;
        }

        var menuResult = ReadMenu(root, manifest);
        if (menuResult.Error is not null)
        {
            return menuResult.Error;
        }

        var permsResult = ReadPermissions(root);
        if (permsResult.Error is not null)
        {
            return permsResult.Error;
        }

        var toolsResult = ReadTools(root, manifest);
        if (toolsResult.Error is not null)
        {
            return toolsResult.Error;
        }

        var described = new AppDescribedManifest(menuResult.Items, permsResult.Items, toolsResult.Items);
        var encoded = SerializeCanonical(described);
        if (encoded.Length > DescribeManifestLimits.MaxBytes)
        {
            return HostingError.Invalid(
                $"Normalized describe_manifest output exceeds the {DescribeManifestLimits.MaxBytes} byte limit.");
        }

        return described;
    }

    public static (byte[] Bytes, string Sha256) SerializeWithDigest(AppDescribedManifest described)
    {
        ArgumentNullException.ThrowIfNull(described);
        var bytes = SerializeCanonical(described);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (bytes, sha);
    }

    public static bool IsForbiddenExport(string exportName) =>
        exportName is "handle" or "render" or DescribeManifestLimits.ExportName
        || exportName.StartsWith("on_", StringComparison.Ordinal)
        || exportName.StartsWith("payment_", StringComparison.Ordinal);

    private static byte[] SerializeCanonical(AppDescribedManifest described) =>
        JsonSerializer.SerializeToUtf8Bytes(described, HostingJson.Options);

    private static (AppMenuEntry[] Items, HostingError? Error) ReadMenu(
        Dictionary<string, JsonElement> root,
        AppManifest manifest)
    {
        if (!root.TryGetValue("menu", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return ([], null);
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return ([], HostingError.Invalid("describe_manifest.menu must be an array."));
        }

        var count = el.GetArrayLength();
        if (count > DescribeManifestLimits.MaxMenuItems)
        {
            return ([], HostingError.Invalid($"describe_manifest.menu may contain at most {DescribeManifestLimits.MaxMenuItems} items."));
        }

        var mountPrefixes = CollectMountPrefixes(manifest);
        var seenIds = new HashSet<string>(count, StringComparer.Ordinal);
        var items = new AppMenuEntry[count];
        var index = 0;

        foreach (var entry in el.EnumerateArray())
        {
            var location = $"describe_manifest.menu[{index}]";
            var err = ReadObjectProperties(entry, location, MenuKeys, out var props);
            if (err is not null)
            {
                return ([], err);
            }

            if (!TryReadRequiredString(props, "id", location, out var id, out err))
            {
                return ([], err);
            }

            if (!IsValidId(id))
            {
                return ([], HostingError.Invalid($"{location}.id must match ^[a-z][a-z0-9._-]{{0,{DescribeManifestLimits.MaxIdLength - 1}}}$."));
            }

            if (!seenIds.Add(id))
            {
                return ([], HostingError.Invalid($"{location}.id '{id}' is duplicated in describe_manifest.menu."));
            }

            if (!TryReadRequiredString(props, "path", location, out var path, out err))
            {
                return ([], err);
            }

            if (!IsValidMenuPath(path, mountPrefixes, out var pathReason))
            {
                return ([], HostingError.Invalid($"{location}.path {pathReason}"));
            }

            string? icon = null;
            if (props.TryGetValue("icon", out var iconEl) && iconEl.ValueKind != JsonValueKind.Null)
            {
                if (iconEl.ValueKind != JsonValueKind.String
                    || iconEl.GetString() is not { } iconValue
                    || !IsValidIcon(iconValue))
                {
                    return ([], HostingError.Invalid($"{location}.icon must match ^[a-z0-9][a-z0-9_-]{{0,{DescribeManifestLimits.MaxIconLength - 1}}}$."));
                }

                icon = iconValue;
            }

            var order = 0;
            if (props.TryGetValue("order", out var orderEl) && orderEl.ValueKind != JsonValueKind.Null)
            {
                if (orderEl.ValueKind != JsonValueKind.Number
                    || !orderEl.TryGetInt32(out order)
                    || order < DescribeManifestLimits.MinOrder
                    || order > DescribeManifestLimits.MaxOrder)
                {
                    return ([], HostingError.Invalid($"{location}.order must be an integer between {DescribeManifestLimits.MinOrder} and {DescribeManifestLimits.MaxOrder}."));
                }
            }

            var labelResult = ReadLocalizedText(props, "label", location, DescribeManifestLimits.MaxMenuLabelLength, allowPlainString: false);
            if (labelResult.Error is not null)
            {
                return ([], labelResult.Error);
            }

            var permResult = ReadOptionalPermission(props, location);
            if (permResult.Error is not null)
            {
                return ([], permResult.Error);
            }

            items[index++] = new AppMenuEntry(id, path, icon, order, labelResult.Value!, permResult.Value);
        }

        return (items, null);
    }

    private static (AppPermissionEntry[] Items, HostingError? Error) ReadPermissions(Dictionary<string, JsonElement> root)
    {
        if (!root.TryGetValue("permissions", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return ([], null);
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return ([], HostingError.Invalid("describe_manifest.permissions must be an array."));
        }

        var count = el.GetArrayLength();
        if (count > DescribeManifestLimits.MaxPermissions)
        {
            return ([], HostingError.Invalid($"describe_manifest.permissions may contain at most {DescribeManifestLimits.MaxPermissions} items."));
        }

        var seenIds = new HashSet<string>(count, StringComparer.Ordinal);
        var items = new AppPermissionEntry[count];
        var index = 0;

        foreach (var entry in el.EnumerateArray())
        {
            var location = $"describe_manifest.permissions[{index}]";
            var err = ReadObjectProperties(entry, location, PermissionKeys, out var props);
            if (err is not null)
            {
                return ([], err);
            }

            if (!TryReadRequiredString(props, "id", location, out var id, out err))
            {
                return ([], err);
            }

            if (!IsValidPermissionId(id))
            {
                return ([], HostingError.Invalid($"{location}.id must match ^[a-z][a-z0-9._:-]{{0,{DescribeManifestLimits.MaxPermissionIdLength - 1}}}$."));
            }

            if (!seenIds.Add(id))
            {
                return ([], HostingError.Invalid($"{location}.id '{id}' is duplicated in describe_manifest.permissions."));
            }

            var labelResult = ReadLocalizedText(props, "label", location, DescribeManifestLimits.MaxPermissionLabelLength, allowPlainString: true);
            if (labelResult.Error is not null)
            {
                return ([], labelResult.Error);
            }

            items[index++] = new AppPermissionEntry(id, labelResult.Value!);
        }

        return (items, null);
    }

    private static (AppToolEntry[] Items, HostingError? Error) ReadTools(
        Dictionary<string, JsonElement> root,
        AppManifest manifest)
    {
        if (!root.TryGetValue("tools", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return ([], null);
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return ([], HostingError.Invalid("describe_manifest.tools must be an array."));
        }

        var count = el.GetArrayLength();
        if (count > DescribeManifestLimits.MaxTools)
        {
            return ([], HostingError.Invalid($"describe_manifest.tools may contain at most {DescribeManifestLimits.MaxTools} items."));
        }

        var exposed = new HashSet<string>(manifest.Exposes.Count, StringComparer.Ordinal);
        for (var i = 0; i < manifest.Exposes.Count; i++)
        {
            exposed.Add(manifest.Exposes[i]);
        }

        var seenNames = new HashSet<string>(count, StringComparer.Ordinal);
        var items = new AppToolEntry[count];
        var index = 0;

        foreach (var entry in el.EnumerateArray())
        {
            var location = $"describe_manifest.tools[{index}]";
            var err = ReadObjectProperties(entry, location, ToolKeys, out var props);
            if (err is not null)
            {
                return ([], err);
            }

            if (!TryReadRequiredString(props, "name", location, out var name, out err))
            {
                return ([], err);
            }

            if (!IsValidId(name))
            {
                return ([], HostingError.Invalid($"{location}.name must match ^[a-z][a-z0-9._-]{{0,{DescribeManifestLimits.MaxIdLength - 1}}}$."));
            }

            if (!seenNames.Add(name))
            {
                return ([], HostingError.Invalid($"{location}.name '{name}' is duplicated in describe_manifest.tools."));
            }

            if (!TryReadRequiredString(props, "export", location, out var exportName, out err))
            {
                return ([], err);
            }

            if (!IsValidExportName(exportName))
            {
                return ([], HostingError.Invalid($"{location}.export must match ^[a-z][a-z0-9_]{{0,63}}$."));
            }

            if (IsForbiddenExport(exportName))
            {
                return ([], HostingError.Invalid($"{location}.export '{exportName}' cannot be exposed as a tool."));
            }

            if (!exposed.Contains(exportName))
            {
                return ([], HostingError.Invalid($"{location}.export '{exportName}' must be listed in manifest.exposes."));
            }

            var descriptionResult = ReadLocalizedText(props, "description", location, DescribeManifestLimits.MaxToolDescriptionLength, allowPlainString: false);
            if (descriptionResult.Error is not null)
            {
                return ([], descriptionResult.Error);
            }

            if (!props.TryGetValue("input", out var inputEl))
            {
                return ([], HostingError.Invalid($"{location}.input is required and must be a JSON Schema object."));
            }

            var schemaError = ValidateJsonSchema(inputEl, $"{location}.input");
            if (schemaError is not null)
            {
                return ([], schemaError);
            }

            var permResult = ReadOptionalPermission(props, location);
            if (permResult.Error is not null)
            {
                return ([], permResult.Error);
            }

            items[index++] = new AppToolEntry(name, exportName, descriptionResult.Value!, inputEl.Clone(), permResult.Value, Untrusted: true);
        }

        return (items, null);
    }

}
