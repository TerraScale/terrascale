using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale.Cli;

internal static class FirebaseImporter
{
    internal static async Task<MigrationStepOutcome> ImportAsync(
        MigrationOptions options,
        MigrationSink sink,
        CancellationToken ct)
    {
        if (Directory.Exists(options.InputPath))
        {
            return new MigrationError($"Expected a Firebase Realtime Database JSON file, but '{options.InputPath}' is a directory.");
        }

        if (!File.Exists(options.InputPath))
        {
            return new MigrationError($"Firebase export file not found: '{options.InputPath}'.");
        }

        await using var stream = new FileStream(
            options.InputPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            MigrationLimits.InitialJsonBufferBytes,
            useAsync: true);

        var cursor = new StreamingJsonCursor(stream);
        var recordBuffer = new ArrayBufferWriter<byte>(4096);
        using var writer = new Utf8JsonWriter(recordBuffer, new JsonWriterOptions { SkipValidation = false });
        var matchedOnly = options.Only is not null ? new HashSet<string>(StringComparer.Ordinal) : null;

        if (options.Collection is not null && options.Only is { Count: > 1 })
        {
            return new MigrationError("When combining --collection with --only, specify a single source node in --only.");
        }

        var first = await cursor.ReadAsync(materialize: true, ct);
        switch (first)
        {
            case JsonEof:
                return new MigrationError($"Firebase export '{options.InputPath}' is empty.");
            case MigrationError error:
                return error;
            case JsonToken token:
                if (options.Collection is { } explicitCollection && options.Only is null)
                {
                    if (await ImportCollectionValueAsync(
                        cursor,
                        token,
                        explicitCollection,
                        explicitCollection,
                        options,
                        sink,
                        recordBuffer,
                        writer,
                        ct) is MigrationError colErr)
                    {
                        return colErr;
                    }
                }
                else
                {
                    if (token.Type != JsonTokenType.StartObject)
                    {
                        return new MigrationError(
                            "Firebase export root must be a JSON object of collections. Pass --collection NAME to import a root array or single collection file.");
                    }

                    var discovered = 0;
                    while (true)
                    {
                        var propRead = await cursor.ReadAsync(materialize: true, ct);
                        switch (propRead)
                        {
                            case MigrationError propError:
                                return propError;
                            case JsonEof:
                                return new MigrationError("Unexpected end of Firebase JSON export inside root object.");
                            case JsonToken { Type: JsonTokenType.EndObject }:
                                goto AfterRoot;
                            case JsonToken { Type: JsonTokenType.PropertyName } propToken:
                                var sourceKey = propToken.StringValue!;
                                var valRead = await cursor.ReadAsync(materialize: true, ct);
                                switch (valRead)
                                {
                                    case MigrationError valError:
                                        return valError;
                                    case JsonEof:
                                        return new MigrationError($"Unexpected end of Firebase JSON export reading '{sourceKey}'.");
                                    case JsonToken valueToken:
                                        var derivedCollection = MigrationIdentity.DeriveCollectionName(sourceKey);
                                        if (options.Only is { } onlySet
                                            && !onlySet.Contains(sourceKey)
                                            && !onlySet.Contains(derivedCollection))
                                        {
                                            if (await SkipValueAsync(cursor, valueToken, ct) is MigrationError skipErr)
                                            {
                                                return skipErr;
                                            }
                                            break;
                                        }

                                        matchedOnly?.Add(sourceKey);
                                        matchedOnly?.Add(derivedCollection);

                                        if (valueToken.Type == JsonTokenType.Null)
                                        {
                                            break;
                                        }

                                        discovered++;
                                        var targetCollection = options.Collection ?? derivedCollection;
                                        if (await ImportCollectionValueAsync(
                                            cursor,
                                            valueToken,
                                            targetCollection,
                                            sourceKey,
                                            options,
                                            sink,
                                            recordBuffer,
                                            writer,
                                            ct) is MigrationError importErr)
                                        {
                                            return importErr;
                                        }
                                        break;
                                }
                                break;
                            case JsonToken unexpected:
                                return new MigrationError($"Unexpected JSON token '{unexpected.Type}' inside Firebase root object.");
                        }
                    }

                AfterRoot:
                    if (options.Only is { } requested)
                    {
                        foreach (var name in requested)
                        {
                            if (!matchedOnly!.Contains(name))
                            {
                                return new MigrationError($"Firebase export does not contain requested top-level node '{name}'.");
                            }
                        }
                    }

                    if (discovered == 0)
                    {
                        return new MigrationError("Firebase export contains no collections to migrate.");
                    }
                }
                break;
        }

        var trailing = await cursor.ReadAsync(materialize: false, ct);
        return trailing switch
        {
            JsonEof => await sink.FlushAsync(ct),
            MigrationError error => error,
            JsonToken extra => new MigrationError($"Unexpected trailing JSON token '{extra.Type}' after root value."),
        };
    }

    private static async Task<MigrationStepOutcome> ImportCollectionValueAsync(
        StreamingJsonCursor cursor,
        JsonToken collectionToken,
        string collection,
        string sourceName,
        MigrationOptions options,
        MigrationSink sink,
        ArrayBufferWriter<byte> recordBuffer,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (await sink.RegisterCollectionAsync(collection, sourceName, ct) is MigrationError regErr)
        {
            return regErr;
        }

        if (collectionToken.Type == JsonTokenType.StartObject)
        {
            while (true)
            {
                var next = await cursor.ReadAsync(materialize: true, ct);
                switch (next)
                {
                    case MigrationError error:
                        return error;
                    case JsonEof:
                        return new MigrationError($"Unexpected end of Firebase JSON export inside '{sourceName}'.");
                    case JsonToken { Type: JsonTokenType.EndObject }:
                        return await sink.FlushAsync(ct);
                    case JsonToken { Type: JsonTokenType.PropertyName } keyToken:
                        var recordKey = keyToken.StringValue!;
                        var recRead = await cursor.ReadAsync(materialize: true, ct);
                        switch (recRead)
                        {
                            case MigrationError recErr:
                                return recErr;
                            case JsonEof:
                                return new MigrationError($"Unexpected end of Firebase JSON export reading '{sourceName}/{recordKey}'.");
                            case JsonToken recToken:
                                if (await EmitRecordAsync(cursor, recToken, collection, sourceName, recordKey, options, sink, recordBuffer, writer, ct) is MigrationError emitErr)
                                {
                                    return emitErr;
                                }
                                break;
                        }
                        break;
                    case JsonToken unexpected:
                        return new MigrationError($"Unexpected JSON token '{unexpected.Type}' inside Firebase node '{sourceName}'.");
                }
            }
        }

        if (collectionToken.Type == JsonTokenType.StartArray)
        {
            long index = 0;
            while (true)
            {
                var next = await cursor.ReadAsync(materialize: true, ct);
                switch (next)
                {
                    case MigrationError error:
                        return error;
                    case JsonEof:
                        return new MigrationError($"Unexpected end of Firebase JSON export inside array '{sourceName}'.");
                    case JsonToken { Type: JsonTokenType.EndArray }:
                        return await sink.FlushAsync(ct);
                    case JsonToken elemToken:
                        var recordKey = index.ToString(CultureInfo.InvariantCulture);
                        index++;
                        if (await EmitRecordAsync(cursor, elemToken, collection, sourceName, recordKey, options, sink, recordBuffer, writer, ct) is MigrationError emitErr)
                        {
                            return emitErr;
                        }
                        break;
                }
            }
        }

        if (collectionToken.Type == JsonTokenType.Null)
        {
            sink.RecordSkippedNull(collection);
            return new MigrationSuccess();
        }

        if (await EmitRecordAsync(cursor, collectionToken, collection, sourceName, "root", options, sink, recordBuffer, writer, ct) is MigrationError scalarErr)
        {
            return scalarErr;
        }

        return await sink.FlushAsync(ct);
    }

    private static async Task<MigrationStepOutcome> EmitRecordAsync(
        StreamingJsonCursor cursor,
        JsonToken firstToken,
        string collection,
        string sourceName,
        string recordKey,
        MigrationOptions options,
        MigrationSink sink,
        ArrayBufferWriter<byte> recordBuffer,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (firstToken.Type == JsonTokenType.Null)
        {
            sink.RecordSkippedNull(collection);
            return new MigrationSuccess();
        }

        var location = $"{sourceName}/{recordKey}";
        recordBuffer.ResetWrittenCount();
        writer.Reset(recordBuffer);
        string? extractedId = null;

        if (firstToken.Type == JsonTokenType.StartObject)
        {
            writer.WriteStartObject();
            while (true)
            {
                var propRead = await cursor.ReadAsync(materialize: true, ct);
                switch (propRead)
                {
                    case MigrationError error:
                        return error;
                    case JsonEof:
                        return new MigrationError($"Unexpected end of Firebase JSON export inside '{location}'.");
                    case JsonToken { Type: JsonTokenType.EndObject }:
                        writer.WriteEndObject();
                        goto DoneWriting;
                    case JsonToken { Type: JsonTokenType.PropertyName } propToken:
                        var propName = propToken.StringValue!;
                        var valRead = await cursor.ReadAsync(materialize: true, ct);
                        switch (valRead)
                        {
                            case MigrationError valErr:
                                return valErr;
                            case JsonEof:
                                return new MigrationError($"Unexpected end of Firebase JSON export reading '{location}.{propName}'.");
                            case JsonToken valToken:
                                var isCustomIdField = options.IdField is not null
                                    && string.Equals(propName, options.IdField, StringComparison.Ordinal);
                                if (isCustomIdField)
                                {
                                    extractedId = ExtractScalarId(valToken);
                                }

                                if (string.Equals(propName, "id", StringComparison.Ordinal))
                                {
                                    if (!isCustomIdField)
                                    {
                                        sink.RecordDroppedIdField(collection);
                                    }
                                    if (await SkipValueAsync(cursor, valToken, ct) is MigrationError skipIdErr)
                                    {
                                        return skipIdErr;
                                    }
                                    break;
                                }

                                writer.WritePropertyName(propName);
                                if (await WriteValueAsync(cursor, valToken, writer, recordBuffer, 1, location, ct) is MigrationError writeErr)
                                {
                                    return writeErr;
                                }
                                break;
                        }
                        break;
                    case JsonToken unexpected:
                        return new MigrationError($"Unexpected JSON token '{unexpected.Type}' inside '{location}'.");
                }
            }
        }
        else
        {
            if (options.IdField is not null)
            {
                return new MigrationError($"Record at '{location}' is not a JSON object and cannot supply --id-field '{options.IdField}'.");
            }

            sink.RecordWrappedScalar(collection);
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            if (await WriteValueAsync(cursor, firstToken, writer, recordBuffer, 1, location, ct) is MigrationError wrapErr)
            {
                return wrapErr;
            }
            writer.WriteEndObject();
        }

    DoneWriting:
        writer.Flush();

        if (recordBuffer.WrittenCount > MigrationLimits.MaxDocumentBytes)
        {
            return new MigrationError(
                $"Record at '{location}' is {recordBuffer.WrittenCount} bytes, exceeding the {MigrationLimits.MaxDocumentBytes}-byte limit.");
        }

        string rawId;
        if (options.IdField is not null)
        {
            if (string.IsNullOrEmpty(extractedId))
            {
                return new MigrationError($"Record at '{location}' is missing a non-empty scalar value for --id-field '{options.IdField}'.");
            }
            rawId = extractedId;
        }
        else
        {
            rawId = recordKey;
        }

        var (docId, normalized) = MigrationIdentity.ResolveDocumentId(rawId);
        return await sink.AddDocumentAsync(collection, docId, normalized, recordBuffer.WrittenMemory, location, ct);
    }

    private static async Task<MigrationStepOutcome> WriteValueAsync(
        StreamingJsonCursor cursor,
        JsonToken token,
        Utf8JsonWriter writer,
        ArrayBufferWriter<byte> buffer,
        int depth,
        string location,
        CancellationToken ct)
    {
        if (depth > MigrationLimits.MaxJsonDepth)
        {
            return new MigrationError($"Record at '{location}' exceeds the maximum JSON nesting depth of {MigrationLimits.MaxJsonDepth}.");
        }

        switch (token.Type)
        {
            case JsonTokenType.String:
                writer.WriteStringValue(token.StringValue);
                return CheckSize(writer, buffer, location);
            case JsonTokenType.Number:
                writer.WriteRawValue(token.RawNumber!, skipInputValidation: true);
                return CheckSize(writer, buffer, location);
            case JsonTokenType.True:
                writer.WriteBooleanValue(true);
                return CheckSize(writer, buffer, location);
            case JsonTokenType.False:
                writer.WriteBooleanValue(false);
                return CheckSize(writer, buffer, location);
            case JsonTokenType.Null:
                writer.WriteNullValue();
                return CheckSize(writer, buffer, location);
            case JsonTokenType.StartObject:
                writer.WriteStartObject();
                while (true)
                {
                    var next = await cursor.ReadAsync(materialize: true, ct);
                    switch (next)
                    {
                        case MigrationError error:
                            return error;
                        case JsonEof:
                            return new MigrationError($"Unexpected end of Firebase JSON export inside '{location}'.");
                        case JsonToken { Type: JsonTokenType.EndObject }:
                            writer.WriteEndObject();
                            return CheckSize(writer, buffer, location);
                        case JsonToken { Type: JsonTokenType.PropertyName } propToken:
                            writer.WritePropertyName(propToken.StringValue!);
                            var valRead = await cursor.ReadAsync(materialize: true, ct);
                            switch (valRead)
                            {
                                case MigrationError valErr:
                                    return valErr;
                                case JsonEof:
                                    return new MigrationError($"Unexpected end of Firebase JSON export inside '{location}'.");
                                case JsonToken valToken:
                                    if (await WriteValueAsync(cursor, valToken, writer, buffer, depth + 1, location, ct) is MigrationError nestedErr)
                                    {
                                        return nestedErr;
                                    }
                                    break;
                            }
                            break;
                        case JsonToken unexpected:
                            return new MigrationError($"Unexpected JSON token '{unexpected.Type}' inside '{location}'.");
                    }
                }
            case JsonTokenType.StartArray:
                writer.WriteStartArray();
                while (true)
                {
                    var next = await cursor.ReadAsync(materialize: true, ct);
                    switch (next)
                    {
                        case MigrationError error:
                            return error;
                        case JsonEof:
                            return new MigrationError($"Unexpected end of Firebase JSON export inside array at '{location}'.");
                        case JsonToken { Type: JsonTokenType.EndArray }:
                            writer.WriteEndArray();
                            return CheckSize(writer, buffer, location);
                        case JsonToken elemToken:
                            if (await WriteValueAsync(cursor, elemToken, writer, buffer, depth + 1, location, ct) is MigrationError elemErr)
                            {
                                return elemErr;
                            }
                            break;
                    }
                }
            default:
                return new MigrationError($"Unexpected JSON token '{token.Type}' inside '{location}'.");
        }
    }

    private static MigrationStepOutcome CheckSize(Utf8JsonWriter writer, ArrayBufferWriter<byte> buffer, string location)
    {
        var total = buffer.WrittenCount + writer.BytesPending;
        return total > MigrationLimits.MaxDocumentBytes
            ? new MigrationError($"Record at '{location}' exceeds the {MigrationLimits.MaxDocumentBytes}-byte document size limit.")
            : new MigrationSuccess();
    }

    private static async Task<MigrationStepOutcome> SkipValueAsync(
        StreamingJsonCursor cursor,
        JsonToken firstToken,
        CancellationToken ct)
    {
        if (firstToken.Type is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
        {
            return new MigrationSuccess();
        }

        var depth = 1;
        while (depth > 0)
        {
            var next = await cursor.ReadAsync(materialize: false, ct);
            switch (next)
            {
                case MigrationError error:
                    return error;
                case JsonEof:
                    return new MigrationError("Unexpected end of Firebase JSON export while skipping excluded node.");
                case JsonToken token:
                    if (token.Type is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        depth++;
                        if (depth > MigrationLimits.MaxJsonDepth)
                        {
                            return new MigrationError($"Firebase JSON exceeds maximum nesting depth of {MigrationLimits.MaxJsonDepth}.");
                        }
                    }
                    else if (token.Type is JsonTokenType.EndObject or JsonTokenType.EndArray)
                    {
                        depth--;
                    }
                    break;
            }
        }

        return new MigrationSuccess();
    }

    private static string? ExtractScalarId(JsonToken token) => token.Type switch
    {
        JsonTokenType.String => token.StringValue,
        JsonTokenType.Number => Encoding.UTF8.GetString(token.RawNumber!),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => null,
    };

    private readonly record struct JsonToken(JsonTokenType Type, string? StringValue, byte[]? RawNumber);

    private readonly record struct JsonEof;

    private readonly union JsonReadOutcome(JsonToken, JsonEof, MigrationError);

    private sealed class StreamingJsonCursor(Stream stream)
    {
        private static readonly JsonReaderOptions ReaderOptions = new()
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = MigrationLimits.MaxJsonDepth,
        };

        private byte[] _buffer = new byte[MigrationLimits.InitialJsonBufferBytes];
        private int _start;
        private int _length;
        private bool _isFinalBlock;
        private bool _bomChecked;
        private JsonReaderState _state = new(ReaderOptions);

        internal async ValueTask<JsonReadOutcome> ReadAsync(bool materialize, CancellationToken ct)
        {
            while (true)
            {
                if (_length == 0 && !_isFinalBlock)
                {
                    if (await FillAsync(ct) is MigrationError fillErr)
                    {
                        return fillErr;
                    }
                }

                if (TryReadBuffered(materialize, out var outcome))
                {
                    return outcome;
                }

                if (_isFinalBlock)
                {
                    return new JsonEof();
                }

                if (await FillAsync(ct) is MigrationError moreErr)
                {
                    return moreErr;
                }
            }
        }

        private bool TryReadBuffered(bool materialize, out JsonReadOutcome outcome)
        {
            var reader = new Utf8JsonReader(_buffer.AsSpan(_start, _length), _isFinalBlock, _state);
            try
            {
                if (!reader.Read())
                {
                    outcome = default;
                    return false;
                }

                var tokenType = reader.TokenType;
                string? stringValue = null;
                byte[]? rawNumber = null;

                if (materialize)
                {
                    if (tokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                    {
                        stringValue = reader.GetString()!;
                        if (MigrationIdentity.HasUnpairedSurrogate(stringValue))
                        {
                            outcome = new MigrationError("Firebase JSON contains an unpaired UTF-16 surrogate escape.");
                            return true;
                        }
                    }
                    else if (tokenType == JsonTokenType.Number)
                    {
                        if (!reader.TryGetInt64(out _) && (!reader.TryGetDouble(out var number) || !double.IsFinite(number)))
                        {
                            outcome = new MigrationError("Firebase JSON contains a non-finite number.");
                            return true;
                        }
                        rawNumber = reader.ValueSpan.ToArray();
                    }
                }

                var consumed = (int)reader.BytesConsumed;
                _start += consumed;
                _length -= consumed;
                _state = reader.CurrentState;
                outcome = new JsonToken(tokenType, stringValue, rawNumber);
                return true;
            }
            catch (JsonException error)
            {
                outcome = new MigrationError($"Invalid Firebase JSON at byte {error.BytePositionInLine} (line {error.LineNumber + 1}): {error.Message}");
                return true;
            }
        }

        private async ValueTask<MigrationStepOutcome> FillAsync(CancellationToken ct)
        {
            if (_start > 0)
            {
                if (_length > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _length);
                }
                _start = 0;
            }

            if (_length == _buffer.Length)
            {
                if (_buffer.Length >= MigrationLimits.MaxJsonBufferBytes)
                {
                    return new MigrationError(
                        $"A single JSON token exceeds the {MigrationLimits.MaxJsonBufferBytes}-byte streaming buffer limit.");
                }

                var nextSize = Math.Min(MigrationLimits.MaxJsonBufferBytes, _buffer.Length * 2);
                Array.Resize(ref _buffer, nextSize);
            }

            var read = await stream.ReadAsync(_buffer.AsMemory(_length, _buffer.Length - _length), ct);
            if (read == 0)
            {
                _isFinalBlock = true;
                return new MigrationSuccess();
            }

            _length += read;
            if (!_bomChecked && _length >= 3)
            {
                _bomChecked = true;
                if (_buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
                {
                    _start = 3;
                    _length -= 3;
                }
            }
            else if (!_bomChecked && _length > 0 && _buffer[0] != 0xEF)
            {
                _bomChecked = true;
            }

            return new MigrationSuccess();
        }
    }
}
