using System.Globalization;
using System.Text;

namespace TerraScale.Sdk;

internal static class SdkRedaction
{
    public const string Redacted = "[redacted]";

    public static string? Secret(string? value) => value is null ? null : Redacted;

    public static string? Secrets(IReadOnlyList<string>? values) =>
        values is null ? null : string.Create(CultureInfo.InvariantCulture, $"[{values.Count} redacted]");

    public static string? Secrets(IReadOnlyDictionary<string, string>? values) =>
        values is null ? null : string.Create(CultureInfo.InvariantCulture, $"[{values.Count} redacted]");

    public static bool Print(StringBuilder builder, params ReadOnlySpan<(string Name, object? Value)> members)
    {
        for (var i = 0; i < members.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }
            builder.Append(members[i].Name).Append(" = ").Append(members[i].Value);
        }
        return true;
    }
}
