using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed class ImportQueuesEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, QueueService queues, QueueAuthority authority) : EndpointWithoutRequest<IResult>
{
    private const int MaxLineBytes = 1024 * 1024;
    private const int BatchSize = 250;

    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectBase + "/import");
        Alias(QueueEndpointSupport.DatabaseBase + "/import");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Import queues from export");
        Description("Streams an NDJSON database export (from GET .../export?includeQueues=true) and restores queue settings, waiting, delayed and dead messages, and still-valid deduplication keys. Collection document lines and the end line are ignored. Importing the same file again skips messages and keys that already exist. Requires the admin scope or role.");
        Produces<QueueImportResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (db.Database.IsPlatform || PlatformIdentity.IsProtectedDatabase(db.Project.Id, db.Database.Name))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "protected_database", "Queues require an application database.");
        }

        var settings = new List<QueueImportSettings>(16);
        var messages = new List<QueueImportMessage>(BatchSize);
        var dedupKeys = new List<QueueImportDedup>(BatchSize);
        var touchedQueues = new HashSet<string>(StringComparer.Ordinal);
        long totalQueues = 0;
        long totalMessagesImported = 0;
        long totalMessagesSkipped = 0;
        long totalDedupImported = 0;
        long totalDedupSkipped = 0;

        using var reader = new StreamReader(HttpContext.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
        var lineBuffer = new StringBuilder(1024);
        var readBuffer = new char[16 * 1024];

        while (true)
        {
            var read = await reader.ReadAsync(readBuffer.AsMemory(), cancellationToken);
            if (read == 0)
            {
                if (lineBuffer.Length > 0)
                {
                    var finalErr = await ProcessLineAsync(lineBuffer.ToString());
                    if (finalErr is not null) { return finalErr; }
                    lineBuffer.Clear();
                }
                break;
            }

            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (readBuffer[i] != '\n')
                {
                    continue;
                }

                var len = i - start;
                if (lineBuffer.Length + len > MaxLineBytes)
                {
                    return QueueEndpointSupport.Invalid("Export line exceeds maximum allowed size of 1 MiB.");
                }

                lineBuffer.Append(readBuffer, start, len);
                var line = lineBuffer.ToString();
                lineBuffer.Clear();
                start = i + 1;

                var err = await ProcessLineAsync(line);
                if (err is not null) { return err; }
            }

            if (start < read)
            {
                var tail = read - start;
                if (lineBuffer.Length + tail > MaxLineBytes)
                {
                    return QueueEndpointSupport.Invalid("Export line exceeds maximum allowed size of 1 MiB.");
                }
                lineBuffer.Append(readBuffer, start, tail);
            }
        }

        if (settings.Count > 0 || messages.Count > 0 || dedupKeys.Count > 0)
        {
            var flushErr = await FlushAsync();
            if (flushErr is not null) { return flushErr; }
        }

        foreach (var queueName in touchedQueues)
        {
            queues.Notify(db.EngineKey, queueName);
        }

        if (totalMessagesImported > 0 || totalDedupImported > 0)
        {
            QueueEndpointSupport.Work(HttpContext, written: (int)Math.Min(int.MaxValue, totalMessagesImported + totalDedupImported));
        }

        return Results.Json(
            new QueueImportResponse(totalQueues, totalMessagesImported, totalMessagesSkipped, totalDedupImported, totalDedupSkipped),
            ServerJson.Options);

        async ValueTask<IResult?> ProcessLineAsync(string rawLine)
        {
            var span = rawLine.AsSpan().Trim();
            if (span.IsEmpty)
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(span.ToString());
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return QueueEndpointSupport.Invalid("Each export line must be a JSON object.");
                }

                if (!root.TryGetProperty("type", out var typeProp) || typeProp.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                switch (typeProp.GetString())
                {
                    case "queue":
                        if (!TryParseQueueSettings(root, out var qSettings, out var qErr))
                        {
                            return QueueEndpointSupport.Invalid(qErr);
                        }
                        settings.Add(qSettings);
                        touchedQueues.Add(qSettings.Name);
                        break;
                    case "queueMessage":
                        if (!TryParseQueueMessage(root, out var msg, out var mErr))
                        {
                            return QueueEndpointSupport.Invalid(mErr);
                        }
                        messages.Add(msg);
                        touchedQueues.Add(msg.Queue);
                        break;
                    case "queueDedup":
                        if (!TryParseQueueDedup(root, out var dedup, out var dErr))
                        {
                            return QueueEndpointSupport.Invalid(dErr);
                        }
                        dedupKeys.Add(dedup);
                        touchedQueues.Add(dedup.Queue);
                        break;
                    default:
                        return null;
                }
            }
            catch (JsonException)
            {
                return QueueEndpointSupport.Invalid("Malformed JSON line in export stream.");
            }

            if (settings.Count >= BatchSize || messages.Count >= BatchSize || dedupKeys.Count >= BatchSize)
            {
                return await FlushAsync();
            }

            return null;
        }

        async ValueTask<IResult?> FlushAsync()
        {
            var batch = new QueueImportBatch([.. settings], [.. messages], [.. dedupKeys]);
            settings.Clear();
            messages.Clear();
            dedupKeys.Clear();

            using var queueOp = authority.EnterOperation();
            if (!queueOp.Allowed)
            {
                return db.Database.IsStrong ? StrongAuthority.Unavailable(HttpContext) : authority.UnavailableWithRetry(HttpContext, db.Database);
            }
            var outcome = await engine.ImportQueuesAsync(db.EngineKey, batch, cancellationToken);
            if (outcome is StorageFailure sf && string.Equals(sf.Detail, DocumentEngine.QueueOwnerUnavailableDetail, StringComparison.Ordinal))
            {
                return db.Database.IsStrong ? StrongAuthority.Unavailable(HttpContext) : authority.UnavailableWithRetry(HttpContext, db.Database);
            }
            return outcome switch
            {
                QueueImportResult res => RecordImport(res),
                QueueFailure fail => QueueEndpointSupport.Failure(fail),
                StorageFailure storage => RequestAuth.MapEngineError(storage),
            };
        }

        IResult? RecordImport(QueueImportResult res)
        {
            totalQueues += res.Queues;
            totalMessagesImported += res.MessagesImported;
            totalMessagesSkipped += res.MessagesSkipped;
            totalDedupImported += res.DedupKeysImported;
            totalDedupSkipped += res.DedupKeysSkipped;
            return null;
        }
    }

    private static bool TryParseQueueSettings(JsonElement root, out QueueImportSettings result, out string error)
    {
        result = default!;
        error = string.Empty;
        if (!root.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String || nameProp.GetString() is not { } name)
        {
            error = "queue line requires a string name.";
            return false;
        }
        var maxAttempts = root.TryGetProperty("maxAttempts", out var attProp) && attProp.TryGetInt32(out var att) ? att : 5;
        var visibility = root.TryGetProperty("visibilitySeconds", out var visProp) && visProp.TryGetInt32(out var vis) ? vis : 30;
        QueueOptions? options = null;
        if (root.TryGetProperty("options", out var optionsProp) && !QueueOptions.TryParse(optionsProp, out options))
        {
            error = "queue options must be an object as in an export.";
            return false;
        }
        result = new QueueImportSettings(name, maxAttempts, visibility, options);
        return true;
    }

    private static bool TryParseQueueMessage(JsonElement root, out QueueImportMessage result, out string error)
    {
        result = default!;
        error = string.Empty;
        if (!root.TryGetProperty("queue", out var queueProp) || queueProp.ValueKind != JsonValueKind.String || queueProp.GetString() is not { } queue
            || !root.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String || idProp.GetString() is not { } id
            || !root.TryGetProperty("state", out var stateProp) || stateProp.ValueKind != JsonValueKind.String || stateProp.GetString() is not { } state
            || !root.TryGetProperty("body", out var bodyProp))
        {
            error = "queueMessage line requires queue, id, state and body.";
            return false;
        }
        var group = root.TryGetProperty("group", out var grpProp) && grpProp.ValueKind == JsonValueKind.String ? grpProp.GetString() : null;
        var attempts = root.TryGetProperty("attempts", out var attProp) && attProp.TryGetInt32(out var att) ? att : 0;
        var lastError = root.TryGetProperty("lastError", out var errProp) && errProp.ValueKind == JsonValueKind.String ? errProp.GetString() : null;
        var deadReason = root.TryGetProperty("deadReason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String ? reasonProp.GetString() : null;
        if (!TryReadTimestamp(root, "enqueuedAt", out var enqueuedAt) || !TryReadTimestamp(root, "dueAt", out var dueAt))
        {
            error = "queueMessage line requires valid enqueuedAt and dueAt timestamps.";
            return false;
        }
        var bodyClone = bodyProp.Clone();
        Dictionary<string, JsonElement>? extraFields = null;
        if (root.TryGetProperty("extra", out var extraProp) && extraProp.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in extraProp.EnumerateObject())
            {
                (extraFields ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[prop.Name] = prop.Value.Clone();
            }
        }
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is "type" or "queue" or "id" or "state" or "body" or "group" or "attempts" or "lastError" or "deadReason" or "enqueuedAt" or "dueAt" or "extra")
            {
                continue;
            }
            (extraFields ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal)).TryAdd(prop.Name, prop.Value.Clone());
        }
        result = new QueueImportMessage(queue, id, state, bodyClone, group, attempts, lastError, deadReason, enqueuedAt, dueAt, ExtraFields: extraFields);
        return true;
    }

    private static bool TryParseQueueDedup(JsonElement root, out QueueImportDedup result, out string error)
    {
        result = default!;
        error = string.Empty;
        if (!root.TryGetProperty("queue", out var queueProp) || queueProp.ValueKind != JsonValueKind.String || queueProp.GetString() is not { } queue
            || !root.TryGetProperty("key", out var keyProp) || keyProp.ValueKind != JsonValueKind.String || keyProp.GetString() is not { } key
            || !root.TryGetProperty("messageId", out var idProp) || idProp.ValueKind != JsonValueKind.String || idProp.GetString() is not { } messageId
            || !TryReadTimestamp(root, "expiresAt", out var expiresAt))
        {
            error = "queueDedup line requires queue, key, messageId and valid expiresAt.";
            return false;
        }
        result = new QueueImportDedup(queue, key, messageId, expiresAt);
        return true;
    }

    private static bool TryReadTimestamp(JsonElement root, string name, out DateTimeOffset value)
    {
        value = default;
        if (!root.TryGetProperty(name, out var prop))
        {
            return false;
        }
        if (prop.ValueKind == JsonValueKind.String && prop.GetString() is { } text)
        {
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var ms))
        {
            value = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return true;
        }
        return false;
    }
}
