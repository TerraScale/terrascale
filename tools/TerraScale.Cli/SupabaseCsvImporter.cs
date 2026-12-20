using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TerraScale.Cli;

internal static class SupabaseCsvImporter
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static async Task<MigrationStepOutcome> ImportAsync(
        MigrationOptions options,
        MigrationSink sink,
        CancellationToken ct) =>
        ResolveCsvFiles(options) switch
        {
            MigrationError error => error,
            CsvTargets resolved => await ImportAllFilesAsync(resolved.Items, options, sink, ct),
        };

    private static async Task<MigrationStepOutcome> ImportAllFilesAsync(
        List<(string FilePath, string SourceName, string Collection)> targets,
        MigrationOptions options,
        MigrationSink sink,
        CancellationToken ct)
    {
        var recordBuffer = new ArrayBufferWriter<byte>(4096);
        using var writer = new Utf8JsonWriter(recordBuffer, new JsonWriterOptions { SkipValidation = false });
        foreach (var (filePath, sourceName, collection) in targets)
        {
            if (await ImportFileAsync(filePath, sourceName, collection, options, sink, recordBuffer, writer, ct) is MigrationError fileErr)
            {
                return fileErr;
            }
        }

        return await sink.FlushAsync(ct);
    }

    private static CsvTargetsOutcome ResolveCsvFiles(MigrationOptions options)
    {
        if (File.Exists(options.InputPath))
        {
            if (options.Only is not null)
            {
                var stem = Path.GetFileNameWithoutExtension(options.InputPath);
                var fileName = Path.GetFileName(options.InputPath);
                var derived = MigrationIdentity.DeriveCollectionName(stem);
                if (!options.Only.Contains(stem) && !options.Only.Contains(fileName) && !options.Only.Contains(derived))
                {
                    return new MigrationError($"CSV file '{fileName}' does not match --only filter.");
                }
            }

            var sourceName = Path.GetFileNameWithoutExtension(options.InputPath);
            var collection = options.Collection ?? MigrationIdentity.DeriveCollectionName(sourceName);
            return new CsvTargets([(options.InputPath, sourceName, collection)]);
        }

        if (!Directory.Exists(options.InputPath))
        {
            return new MigrationError($"Supabase CSV path not found: '{options.InputPath}'.");
        }

        if (options.Collection is not null)
        {
            return new MigrationError("--collection can only be used with a single CSV file. Use --only to filter a directory of CSV files.");
        }

        var allCsv = Directory.EnumerateFiles(options.InputPath, "*", SearchOption.TopDirectoryOnly)
            .Where(static path => path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static path => Path.GetFileName(path), StringComparer.Ordinal)
            .ToList();

        if (allCsv.Count == 0)
        {
            return new MigrationError($"No .csv files found in directory '{options.InputPath}'.");
        }

        var selected = new List<(string FilePath, string SourceName, string Collection)>();
        var matchedOnly = options.Only is not null ? new HashSet<string>(StringComparer.Ordinal) : null;

        foreach (var path in allCsv)
        {
            var fileName = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(path);
            var collection = MigrationIdentity.DeriveCollectionName(stem);

            if (options.Only is { } onlySet)
            {
                if (!onlySet.Contains(stem) && !onlySet.Contains(fileName) && !onlySet.Contains(collection))
                {
                    continue;
                }
                matchedOnly!.Add(stem);
                matchedOnly.Add(fileName);
                matchedOnly.Add(collection);
            }

            selected.Add((path, stem, collection));
        }

        if (options.Only is { } requested)
        {
            foreach (var name in requested)
            {
                if (!matchedOnly!.Contains(name))
                {
                    var available = string.Join(", ", allCsv.Select(static p => Path.GetFileNameWithoutExtension(p)));
                    return new MigrationError($"CSV table '{name}' not found in '{options.InputPath}'. Available CSV files: {available}.");
                }
            }
        }

        return new CsvTargets(selected);
    }

    private static async Task<MigrationStepOutcome> ImportFileAsync(
        string filePath,
        string sourceName,
        string collection,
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

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16 * 1024,
            useAsync: true);

        using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);
        var csv = new StreamingCsvReader(reader, options.CsvDelimiter, Path.GetFileName(filePath));

        var headerOutcome = await csv.ReadRowAsync(ct);
        return headerOutcome switch
        {
            CsvEof => new MigrationError($"CSV file '{filePath}' is empty."),
            MigrationError error => error,
            CsvRow header => await ImportRowsAsync(filePath, collection, header, csv, options, sink, recordBuffer, writer, ct),
        };
    }

    private static async Task<MigrationStepOutcome> ImportRowsAsync(
        string filePath,
        string collection,
        CsvRow header,
        StreamingCsvReader csv,
        MigrationOptions options,
        MigrationSink sink,
        ArrayBufferWriter<byte> recordBuffer,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {

        var headers = new string[header.Fields.Count];
        var seenHeaders = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < header.Fields.Count; i++)
        {
            var colName = header.Fields[i].Value.Trim();
            if (colName.Length == 0)
            {
                return new MigrationError($"Empty column header at column {i + 1} in '{Path.GetFileName(filePath)}'.");
            }
            if (MigrationIdentity.HasUnpairedSurrogate(colName))
            {
                return new MigrationError($"Column header {i + 1} in '{Path.GetFileName(filePath)}' contains an invalid UTF-16 surrogate.");
            }
            if (!seenHeaders.Add(colName))
            {
                return new MigrationError($"Duplicate column header '{colName}' in '{Path.GetFileName(filePath)}'.");
            }
            headers[i] = colName;
        }

        var idColumnIndex = FindIdColumn(headers, options.IdField);
        if (options.IdField is not null && idColumnIndex < 0)
        {
            return new MigrationError(
                $"Column '{options.IdField}' requested by --id-field was not found in '{Path.GetFileName(filePath)}'. Available columns: {string.Join(", ", headers)}.");
        }

        long dataRowNumber = 0;
        while (true)
        {
            var next = await csv.ReadRowAsync(ct);
            if (next is CsvRow blank && blank.Fields.Count == 1 && !blank.Fields[0].Quoted && blank.Fields[0].Value.Length == 0)
            {
                continue;
            }

            var step = next switch
            {
                CsvEof => await sink.FlushAsync(ct),
                MigrationError error => error,
                CsvRow row => await ImportDataRowAsync(
                    filePath,
                    collection,
                    headers,
                    idColumnIndex,
                    ++dataRowNumber,
                    row,
                    options,
                    sink,
                    recordBuffer,
                    writer,
                    ct),
            };

            if (next is CsvEof || step is MigrationError)
            {
                return step;
            }
        }
    }

    private static async Task<MigrationStepOutcome> ImportDataRowAsync(
        string filePath,
        string collection,
        string[] headers,
        int idColumnIndex,
        long dataRowNumber,
        CsvRow row,
        MigrationOptions options,
        MigrationSink sink,
        ArrayBufferWriter<byte> recordBuffer,
        Utf8JsonWriter writer,
        CancellationToken ct)
    {
        if (row.Fields.Count != headers.Length)
        {
            return new MigrationError(
                $"Column count mismatch in '{Path.GetFileName(filePath)}' at line {row.StartLine}: expected {headers.Length} columns, found {row.Fields.Count}.");
        }

        var location = $"{Path.GetFileName(filePath)}:{row.StartLine}";
        string docId;
        bool normalized;
        if (idColumnIndex >= 0)
        {
            var idCell = row.Fields[idColumnIndex];
            if (idCell.IsNull || idCell.Value.Length == 0)
            {
                if (options.IdField is not null)
                {
                    return new MigrationError($"Empty value for --id-field '{options.IdField}' at {location}.");
                }
                docId = MigrationIdentity.RowFallbackId(dataRowNumber, hasIdColumn: true);
                normalized = false;
            }
            else
            {
                (docId, normalized) = MigrationIdentity.ResolveDocumentId(idCell.Value, allowMissingIds: options.IdField is null);
            }
        }
        else
        {
            docId = MigrationIdentity.RowFallbackId(dataRowNumber, hasIdColumn: false);
            normalized = false;
        }

        recordBuffer.ResetWrittenCount();
        writer.Reset(recordBuffer);
        writer.WriteStartObject();
        for (var i = 0; i < headers.Length; i++)
        {
            var name = headers[i];
            if (string.Equals(name, "id", StringComparison.Ordinal))
            {
                if (i == idColumnIndex)
                {
                    continue;
                }
                name = MigrationIdentity.SourceIdField;
            }

            var cell = row.Fields[i];
            if (MigrationIdentity.HasUnpairedSurrogate(cell.Value))
            {
                return new MigrationError($"Field '{name}' at {location} contains an unpaired UTF-16 surrogate.");
            }

            writer.WritePropertyName(name);
            WriteCsvCell(writer, cell, options.ParseCsvValues);
            if (recordBuffer.WrittenCount + writer.BytesPending > MigrationLimits.MaxDocumentBytes)
            {
                return new MigrationError($"Row at {location} exceeds the {MigrationLimits.MaxDocumentBytes}-byte document limit.");
            }
        }
        writer.WriteEndObject();
        writer.Flush();

        return await sink.AddDocumentAsync(collection, docId, normalized, recordBuffer.WrittenMemory, location, ct);
    }

    private static int FindIdColumn(string[] headers, string? requestedIdField)
    {
        var target = requestedIdField ?? "id";
        for (var i = 0; i < headers.Length; i++)
        {
            if (string.Equals(headers[i], target, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < headers.Length; i++)
        {
            if (string.Equals(headers[i], target, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static void WriteCsvCell(Utf8JsonWriter writer, CsvCell cell, bool parseValues)
    {
        if (cell.IsNull)
        {
            writer.WriteNullValue();
            return;
        }

        if (!parseValues || cell.Value.Length == 0)
        {
            writer.WriteStringValue(cell.Value);
            return;
        }

        var value = cell.Value;
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "t", StringComparison.Ordinal))
        {
            writer.WriteBooleanValue(true);
            return;
        }

        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "f", StringComparison.Ordinal))
        {
            writer.WriteBooleanValue(false);
            return;
        }

        if (IsCanonicalInteger(value) && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
        {
            writer.WriteNumberValue(whole);
            return;
        }

        if (IsCanonicalDecimal(value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
        {
            writer.WriteNumberValue(real);
            return;
        }

        if ((value[0] == '{' && value[^1] == '}') || (value[0] == '[' && value[^1] == ']'))
        {
            if (TryWriteEmbeddedJson(writer, value))
            {
                return;
            }
        }

        writer.WriteStringValue(value);
    }

    private static bool IsCanonicalInteger(string value)
    {
        var start = value[0] == '-' ? 1 : 0;
        if (start >= value.Length)
        {
            return false;
        }
        if (value[start] == '0')
        {
            return value.Length == start + 1 && start == 0;
        }
        for (var i = start; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCanonicalDecimal(string value)
    {
        var i = value[0] == '-' ? 1 : 0;
        if (i >= value.Length)
        {
            return false;
        }

        if (value[i] == '0')
        {
            i++;
        }
        else if (value[i] is >= '1' and <= '9')
        {
            while (i < value.Length && value[i] is >= '0' and <= '9')
            {
                i++;
            }
        }
        else
        {
            return false;
        }

        var hasDot = false;
        if (i < value.Length && value[i] == '.')
        {
            hasDot = true;
            i++;
            var fracStart = i;
            while (i < value.Length && value[i] is >= '0' and <= '9')
            {
                i++;
            }
            if (i == fracStart)
            {
                return false;
            }
        }

        var hasExp = false;
        if (i < value.Length && value[i] is 'e' or 'E')
        {
            hasExp = true;
            i++;
            if (i < value.Length && value[i] is '+' or '-')
            {
                i++;
            }
            var expStart = i;
            while (i < value.Length && value[i] is >= '0' and <= '9')
            {
                i++;
            }
            if (i == expStart)
            {
                return false;
            }
        }

        return (hasDot || hasExp) && i == value.Length;
    }

    private static bool TryWriteEmbeddedJson(Utf8JsonWriter writer, string value)
    {
        try
        {
            using var parsed = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = MigrationLimits.MaxJsonDepth });
            if (parsed.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                return false;
            }
            if (!AllNumbersFinite(parsed.RootElement, 0))
            {
                return false;
            }
            parsed.RootElement.WriteTo(writer);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool AllNumbersFinite(JsonElement element, int depth)
    {
        if (depth > MigrationLimits.MaxJsonDepth)
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt64(out _) || (element.TryGetDouble(out var d) && double.IsFinite(d));
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (!AllNumbersFinite(prop.Value, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (!AllNumbersFinite(item, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            default:
                return true;
        }
    }

    private readonly record struct CsvTargets(List<(string FilePath, string SourceName, string Collection)> Items);

    private readonly union CsvTargetsOutcome(CsvTargets, MigrationError);

    private readonly record struct CsvCell(string Value, bool Quoted)
    {
        internal bool IsNull => !Quoted && Value.Length == 0;
    }

    private readonly record struct CsvRow(long StartLine, List<CsvCell> Fields);

    private readonly record struct CsvEof;

    private readonly union CsvRowOutcome(CsvRow, CsvEof, MigrationError);

    private sealed class StreamingCsvReader(StreamReader reader, char delimiter, string fileName)
    {
        private readonly char[] _buffer = new char[16 * 1024];
        private readonly StringBuilder _cell = new(128);
        private int _pos;
        private int _len;
        private bool _eof;
        private long _line = 1;

        internal async ValueTask<CsvRowOutcome> ReadRowAsync(CancellationToken ct)
        {
            try
            {
                var peek = await PeekCharAsync(ct);
                if (peek < 0)
                {
                    return new CsvEof();
                }

                var startLine = _line;
                var fields = new List<CsvCell>();
                var rowChars = 0;

                while (true)
                {
                    if (fields.Count >= MigrationLimits.MaxCsvColumns)
                    {
                        return new MigrationError($"Row at '{fileName}:{startLine}' exceeds the {MigrationLimits.MaxCsvColumns}-column limit.");
                    }

                    _cell.Clear();
                    var first = await PeekCharAsync(ct);
                    if (first == '"')
                    {
                        await ReadCharAsync(ct);
                        var fieldLine = _line;
                        while (true)
                        {
                            var ch = await ReadCharAsync(ct);
                            if (ch < 0)
                            {
                                return new MigrationError($"Unterminated quoted field in '{fileName}' starting at line {fieldLine}.");
                            }

                            if (ch == '"')
                            {
                                var afterQuote = await PeekCharAsync(ct);
                                if (afterQuote == '"')
                                {
                                    await ReadCharAsync(ct);
                                    _cell.Append('"');
                                    rowChars++;
                                    if (rowChars > MigrationLimits.MaxDocumentBytes)
                                    {
                                        return new MigrationError($"Row at '{fileName}:{startLine}' exceeds the {MigrationLimits.MaxDocumentBytes}-byte limit.");
                                    }
                                    continue;
                                }

                                if (afterQuote == delimiter)
                                {
                                    await ReadCharAsync(ct);
                                    fields.Add(new CsvCell(_cell.ToString(), Quoted: true));
                                    break;
                                }

                                if (afterQuote is '\r' or '\n' or < 0)
                                {
                                    await ConsumeLineBreakAsync(ct);
                                    fields.Add(new CsvCell(_cell.ToString(), Quoted: true));
                                    return new CsvRow(startLine, fields);
                                }

                                return new MigrationError($"Unexpected character '{(char)afterQuote}' after closing quote in '{fileName}' at line {_line}.");
                            }

                            if (ch == '\r')
                            {
                                _line++;
                                _cell.Append('\r');
                                rowChars++;
                                if (await PeekCharAsync(ct) == '\n')
                                {
                                    await ReadCharAsync(ct);
                                    _cell.Append('\n');
                                    rowChars++;
                                }
                            }
                            else
                            {
                                if (ch == '\n')
                                {
                                    _line++;
                                }
                                _cell.Append((char)ch);
                                rowChars++;
                            }

                            if (rowChars > MigrationLimits.MaxDocumentBytes)
                            {
                                return new MigrationError($"Row at '{fileName}:{startLine}' exceeds the {MigrationLimits.MaxDocumentBytes}-byte limit.");
                            }
                        }
                    }
                    else
                    {
                        while (true)
                        {
                            var ch = await PeekCharAsync(ct);
                            if (ch < 0)
                            {
                                fields.Add(new CsvCell(_cell.ToString(), Quoted: false));
                                return new CsvRow(startLine, fields);
                            }

                            if (ch == delimiter)
                            {
                                await ReadCharAsync(ct);
                                fields.Add(new CsvCell(_cell.ToString(), Quoted: false));
                                break;
                            }

                            if (ch is '\r' or '\n')
                            {
                                await ConsumeLineBreakAsync(ct);
                                fields.Add(new CsvCell(_cell.ToString(), Quoted: false));
                                return new CsvRow(startLine, fields);
                            }

                            if (ch == '"')
                            {
                                return new MigrationError($"Unexpected quote inside unquoted field in '{fileName}' at line {_line}, column {fields.Count + 1}.");
                            }

                            await ReadCharAsync(ct);
                            _cell.Append((char)ch);
                            rowChars++;
                            if (rowChars > MigrationLimits.MaxDocumentBytes)
                            {
                                return new MigrationError($"Row at '{fileName}:{startLine}' exceeds the {MigrationLimits.MaxDocumentBytes}-byte limit.");
                            }
                        }
                    }
                }
            }
            catch (DecoderFallbackException)
            {
                return new MigrationError($"Invalid UTF-8 byte sequence in '{fileName}' near line {_line}.");
            }
        }

        private async ValueTask ConsumeLineBreakAsync(CancellationToken ct)
        {
            var ch = await PeekCharAsync(ct);
            if (ch == '\r')
            {
                await ReadCharAsync(ct);
                if (await PeekCharAsync(ct) == '\n')
                {
                    await ReadCharAsync(ct);
                }
                _line++;
            }
            else if (ch == '\n')
            {
                await ReadCharAsync(ct);
                _line++;
            }
        }

        private async ValueTask<int> PeekCharAsync(CancellationToken ct)
        {
            if (_pos >= _len && !await FillAsync(ct))
            {
                return -1;
            }
            return _buffer[_pos];
        }

        private async ValueTask<int> ReadCharAsync(CancellationToken ct)
        {
            if (_pos >= _len && !await FillAsync(ct))
            {
                return -1;
            }
            return _buffer[_pos++];
        }

        private async ValueTask<bool> FillAsync(CancellationToken ct)
        {
            if (_eof)
            {
                return false;
            }

            _pos = 0;
            _len = await reader.ReadAsync(_buffer.AsMemory(), ct);
            if (_len == 0)
            {
                _eof = true;
                return false;
            }

            return true;
        }
    }
}
