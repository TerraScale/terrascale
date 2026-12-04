using System.Globalization;
using System.Text.Json;

namespace TerraScale.Server.Features.Web.WebShared;

public readonly record struct InvalidSignalPayload(string Message);

public readonly union SignalDocumentOutcome(JsonDocument, InvalidSignalPayload);

public readonly union JsonElementOutcome(JsonElement, InvalidSignalPayload);

public static class WebSignals
{
    private const string EmptyObject = "{}";

    public static async ValueTask<SignalDocumentOutcome> ReadDocumentAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsDelete(request.Method))
        {
            var raw = WebSession.QueryValue(context, "datastar");
            return ParseDocument(raw.Length == 0 ? EmptyObject : raw);
        }

        if (request.ContentLength == 0)
        {
            return JsonDocument.Parse(EmptyObject);
        }

        if (!request.HasJsonContentType())
        {
            return new InvalidSignalPayload("Expected a JSON signals payload.");
        }

        try
        {
            return await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return new InvalidSignalPayload("Invalid JSON payload.");
        }
    }

    public static JsonElementOutcome ParseElement(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return new InvalidSignalPayload(ex.Message);
        }
    }

    public static string GetString(JsonElement root, string name) =>
        GetRawString(root, name).Trim();

    public static string GetRawString(JsonElement root, string name) =>
        TryGetProperty(root, name, out var property)
            && property.ValueKind == JsonValueKind.String
            && property.GetString() is { } text
            ? text
            : string.Empty;

    public static bool GetBool(JsonElement root, string name) =>
        TryGetProperty(root, name, out var property) && property.ValueKind == JsonValueKind.True;

    public static int GetInt(JsonElement root, string name, int fallback)
    {
        if (!TryGetProperty(root, name, out var property))
        {
            return fallback;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number))
        {
            return number;
        }

        if (property.ValueKind == JsonValueKind.String
            && int.TryParse(property.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement property)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out property))
        {
            return true;
        }

        property = default;
        return false;
    }

    private static SignalDocumentOutcome ParseDocument(string raw)
    {
        try
        {
            return JsonDocument.Parse(raw);
        }
        catch (JsonException)
        {
            return new InvalidSignalPayload("Invalid JSON payload.");
        }
    }
}
