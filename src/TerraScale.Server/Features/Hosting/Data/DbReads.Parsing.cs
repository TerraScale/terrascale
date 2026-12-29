using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Data;

public sealed partial class DbReads
{
    private static readonly SelectEntriesJsonConverter SelectConverter = new();

    private readonly union DeserializedOutcome<T>(T, HostFailure) where T : class;
    private readonly union ReadOptionsOutcome(DocumentReadOptions, HostFailure);
    private readonly union IdListOutcome(IReadOnlyList<string>, HostFailure);
    private readonly union OptionalTextOutcome(OptionalText, HostFailure);
    private readonly record struct OptionalText(string? Value);

    private static HostFailure? CheckPayloadSize(HostRequest request, out long bytesIn)
    {
        bytesIn = AppDataAccess.EstimateInputBytes(request);
        return bytesIn > RequestBodyLimits.GlobalBytes
            ? HostFailure.Limit("The request body exceeds the maximum allowed size.")
            : null;
    }

    private static DeserializedOutcome<T> DeserializeBody<T>(JsonElement meta)
        where T : class
    {
        if (meta.ValueKind != JsonValueKind.Object)
        {
            return HostFailure.Invalid("The request body must be a JSON object.");
        }

        try
        {
            var value = meta.Deserialize<T>(ServerJson.Options);
            return value is not null
                ? value
                : HostFailure.Invalid("A JSON request body is required.");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
        {
            return HostFailure.Invalid(ex is RequestShapeException shape
                ? RequestAuth.SanitizeValidationMessage(shape.Message)
                : "The JSON request body is invalid.");
        }
    }

    private static HostFailure? ApplyTotalAlias(JsonElement meta, bool currentIncludeTotal, out bool resolvedIncludeTotal)
    {
        resolvedIncludeTotal = currentIncludeTotal;
        if (meta.TryGetProperty("includeTotal", out _))
        {
            return null;
        }

        if (!meta.TryGetProperty("total", out var totalProp) || totalProp.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (totalProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            resolvedIncludeTotal = totalProp.GetBoolean();
            return null;
        }

        return HostFailure.Invalid("total must be a boolean.");
    }

    private static ReadOptionsOutcome ParseReadOptions(JsonElement meta)
    {
        IReadOnlyList<IncludeSpec>? include = null;
        IReadOnlyList<string>? select = null;

        if (meta.TryGetProperty("include", out var includeProp) && includeProp.ValueKind != JsonValueKind.Null)
        {
            if (includeProp.ValueKind == JsonValueKind.String)
            {
                var parsed = DocumentQueryStringParser.ParseRead(new GetDocumentRequest(Include: includeProp.GetString()));
                switch (parsed)
                {
                    case DocumentReadOptions opts:
                        include = opts.Include;
                        break;
                    case DocumentQueryInvalid invalid:
                        return HostFailure.Invalid(invalid.Message);
                }
            }
            else if (includeProp.ValueKind == JsonValueKind.Array)
            {
                try
                {
                    include = includeProp.Deserialize<IReadOnlyList<IncludeSpec>>(ServerJson.Options);
                }
                catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
                {
                    return HostFailure.Invalid(ex is RequestShapeException shape
                        ? RequestAuth.SanitizeValidationMessage(shape.Message)
                        : "include is invalid.");
                }
            }
            else
            {
                return HostFailure.Invalid("include must be an array or comma-separated string.");
            }
        }

        if (meta.TryGetProperty("select", out var selectProp) && selectProp.ValueKind != JsonValueKind.Null)
        {
            if (selectProp.ValueKind == JsonValueKind.String)
            {
                var parsed = DocumentQueryStringParser.ParseRead(new GetDocumentRequest(Select: selectProp.GetString()));
                switch (parsed)
                {
                    case DocumentReadOptions opts:
                        select = opts.Select;
                        break;
                    case DocumentQueryInvalid invalid:
                        return HostFailure.Invalid(invalid.Message);
                }
            }
            else if (selectProp.ValueKind == JsonValueKind.Array)
            {
                try
                {
                    var utf8 = Encoding.UTF8.GetBytes(selectProp.GetRawText());
                    var reader = new Utf8JsonReader(utf8);
                    select = reader.Read()
                        ? SelectConverter.Read(ref reader, typeof(IReadOnlyList<string>), ServerJson.Options)
                        : null;
                }
                catch (Exception ex) when (ex is JsonException or FormatException or OverflowException)
                {
                    return HostFailure.Invalid(ex is RequestShapeException shape
                        ? RequestAuth.SanitizeValidationMessage(shape.Message)
                        : "select is invalid.");
                }
            }
            else
            {
                return HostFailure.Invalid("select must be an array or comma-separated string.");
            }
        }

        return new DocumentReadOptions(include, select);
    }

    private static IdListOutcome ParseIds(JsonElement meta)
    {
        if (!meta.TryGetProperty("ids", out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return HostFailure.Invalid("ids must be an array of document ids.");
        }

        var count = prop.GetArrayLength();
        if (count > MaxGetManyIds)
        {
            return HostFailure.Limit($"getMany accepts at most {MaxGetManyIds} ids.");
        }

        var ids = new string[count];
        var index = 0;
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not { Length: > 0 } id
                || !Identifiers.IsValidDocumentId(id))
            {
                return HostFailure.Invalid("Every entry in ids must be a valid document id.");
            }

            ids[index++] = id;
        }

        return ids;
    }

    private static List<string> DeduplicateIds(IReadOnlyList<string> ids)
    {
        var seen = new HashSet<string>(ids.Count, StringComparer.Ordinal);
        var distinct = new List<string>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            if (seen.Add(ids[i]))
            {
                distinct.Add(ids[i]);
            }
        }

        return distinct;
    }

    private static AppDataReadResult BuildOrderedGetMany(IReadOnlyList<string> requestedIds, IReadOnlyList<StoredDocument> found)
    {
        var byId = new Dictionary<string, StoredDocument>(found.Count, StringComparer.Ordinal);
        for (var i = 0; i < found.Count; i++)
        {
            byId[found[i].Id] = found[i];
        }

        var lengths = new Dictionary<string, int>(StringComparer.Ordinal);
        long bytes = requestedIds.Count + 1;
        foreach (var id in requestedIds)
        {
            if (!lengths.TryGetValue(id, out var length))
            {
                length = AppDataAccess.SerializedLength(byId.GetValueOrDefault(id));
                lengths.Add(id, length);
            }
            bytes += length;
            if (bytes > AppPlatformLimits.MaxHostCallBytes)
            {
                return AppDataReadResult.Failed(HostFailure.Limit("Ask for fewer documents or use select to reduce the response size."));
            }
        }

        var ordered = new StoredDocument?[requestedIds.Count];
        for (var i = 0; i < requestedIds.Count; i++)
        {
            ordered[i] = byId.GetValueOrDefault(requestedIds[i]);
        }

        return AppDataReadResult.Ok(AppDataAccess.ToJsonElement(ordered, out var bytesOut), found.Count, bytesOut);
    }

    private static JsonElement SerializeQueryPage(QueryResponse page, out long bytesOut)
    {
        if (page.Total >= 0)
        {
            return AppDataAccess.ToJsonElement(page, out bytesOut);
        }

        var shape = new Dictionary<string, object?>(4, StringComparer.Ordinal)
        {
            ["items"] = page.Items,
            ["limit"] = page.Limit,
            ["offset"] = page.Offset,
        };
        if (page.NextCursor is not null)
        {
            shape["nextCursor"] = page.NextCursor;
        }

        return AppDataAccess.ToJsonElement(shape, out bytesOut);
    }

    private static OptionalTextOutcome ReadOptionalString(JsonElement meta, string property)
    {
        if (!meta.TryGetProperty(property, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return new OptionalText(null);
        }

        return prop.ValueKind == JsonValueKind.String
            ? new OptionalText(prop.GetString())
            : HostFailure.Invalid($"{property} must be a string.");
    }
}
