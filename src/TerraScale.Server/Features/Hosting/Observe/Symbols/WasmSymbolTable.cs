using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed record WasmResolvedFrame(
    string? Function,
    string? File,
    int? Line,
    int? Column,
    bool Inlined);

public sealed partial class WasmSymbolTable
{
    public const string CodeBaseSectionName = "terrascale:code_base";

    private readonly long? _codeBaseOffset;
    private readonly Dictionary<int, string> _functionNames;
    private readonly DwarfUnit[] _units;

    private WasmSymbolTable(long? codeBaseOffset, Dictionary<int, string> functionNames, DwarfUnit[] units)
    {
        _codeBaseOffset = codeBaseOffset;
        _functionNames = functionNames;
        _units = units;
    }

    public long? CodeBaseOffset => _codeBaseOffset;
    public int FunctionNameCount => _functionNames.Count;
    public int DwarfUnitCount => _units.Length;
    public bool HasDwarf => _units.Length > 0;

    public static WasmSymbolParseResult Parse(ReadOnlyMemory<byte> bytes, TimeSpan? timeout = null)
    {
        var span = bytes.Span;
        if (span.Length < 8)
        {
            return new SymbolParseFailure("invalid_wasm", "Wasm symbol file is truncated.");
        }

        if (span.Length > AppSymbolLimits.MaxSymbolFileBytes)
        {
            return new SymbolParseFailure("wasm_too_large", $"Wasm symbol file exceeds {AppSymbolLimits.MaxSymbolFileBytes} bytes.");
        }

        if (span[0] != 0x00 || span[1] != 0x61 || span[2] != 0x73 || span[3] != 0x6d
            || span[4] != 0x01 || span[5] != 0x00 || span[6] != 0x00 || span[7] != 0x00)
        {
            return new SymbolParseFailure("invalid_wasm", "Symbol file must be a core WebAssembly 1.0 binary or .wasm.sym sidecar.");
        }

        var budget = timeout ?? AppSymbolLimits.MaxDwarfParseTime;
        var started = Stopwatch.GetTimestamp();

        long? codeBaseOffset = null;
        var customSections = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var pos = 8;
        var customCount = 0;

        while (pos < span.Length)
        {
            if (Stopwatch.GetElapsedTime(started) > budget)
            {
                return new SymbolParseFailure("parse_timeout", "Wasm symbol parsing timed out.");
            }

            var sectionId = span[pos++];
            if (!TryReadUleb128(span, ref pos, out var sectionSize) || sectionSize > (ulong)(span.Length - pos))
            {
                return new SymbolParseFailure("invalid_wasm", "Wasm symbol section length is out of bounds.");
            }

            var payloadStart = pos;
            var payloadEnd = pos + (int)sectionSize;
            if (sectionId == 10 && codeBaseOffset is null)
            {
                codeBaseOffset = payloadStart;
            }
            else if (sectionId == 0)
            {
                if (++customCount > AppSymbolLimits.MaxWasmCustomSections)
                {
                    return new SymbolParseFailure("too_many_sections", "Wasm symbol file has too many custom sections.");
                }

                var namePos = payloadStart;
                if (!TryReadUleb128(span, ref namePos, out var nameLen) || nameLen > (ulong)(payloadEnd - namePos))
                {
                    return new SymbolParseFailure("invalid_wasm", "Wasm custom section name is out of bounds.");
                }

                var name = Encoding.UTF8.GetString(span.Slice(namePos, (int)nameLen));
                var sectionBody = bytes.Slice(namePos + (int)nameLen, payloadEnd - (namePos + (int)nameLen));
                if (name == CodeBaseSectionName)
                {
                    var cbSpan = sectionBody.Span;
                    var cbPos = 0;
                    if (TryReadUleb128(cbSpan, ref cbPos, out var parsedBase) && parsedBase <= int.MaxValue)
                    {
                        codeBaseOffset = (long)parsedBase;
                    }
                }
                else if (name == "name" || name.StartsWith(".debug_", StringComparison.Ordinal))
                {
                    customSections[name] = sectionBody;
                }
            }

            pos = payloadEnd;
        }

        var functionNames = new Dictionary<int, string>();
        if (customSections.TryGetValue("name", out var nameSection))
        {
            if (!ParseNameSection(nameSection.Span, functionNames, started, budget, out var nameError))
            {
                return nameError!;
            }
        }

        DwarfUnit[] units = [];
        if (customSections.TryGetValue(".debug_info", out var debugInfo)
            && customSections.TryGetValue(".debug_abbrev", out var debugAbbrev))
        {
            var sections = new DwarfSections(
                new DwarfBudget(started, budget),
                debugInfo.Span,
                debugAbbrev.Span,
                customSections.TryGetValue(".debug_line", out var dLine) ? dLine.Span : ReadOnlySpan<byte>.Empty,
                customSections.TryGetValue(".debug_str", out var dStr) ? dStr.Span : ReadOnlySpan<byte>.Empty,
                customSections.TryGetValue(".debug_line_str", out var dLineStr) ? dLineStr.Span : ReadOnlySpan<byte>.Empty,
                customSections.TryGetValue(".debug_str_offsets", out var dStrOff) ? dStrOff.Span : ReadOnlySpan<byte>.Empty,
                customSections.TryGetValue(".debug_ranges", out var dRanges) ? dRanges.Span : ReadOnlySpan<byte>.Empty,
                customSections.TryGetValue(".debug_rnglists", out var dRngLists) ? dRngLists.Span : ReadOnlySpan<byte>.Empty);

            var dwarfResult = ParseDwarf(sections, started, budget);
            if (dwarfResult.Error is { } dwarfError)
            {
                return dwarfError;
            }

            units = dwarfResult.Units;
        }

        return new WasmSymbolTable(codeBaseOffset, functionNames, units);
    }

    public IReadOnlyList<WasmResolvedFrame> Resolve(long? fileOffset, int? functionIndex, string? fallbackFunction)
    {
        if (fileOffset is { } rawOffset && _codeBaseOffset is { } baseOffset && rawOffset >= baseOffset && _units.Length > 0)
        {
            var codeOffset = (uint)Math.Min(uint.MaxValue, rawOffset - baseOffset);
            var dwarfFrames = ResolveDwarf(codeOffset);
            if (dwarfFrames.Count == 0 && codeOffset > 0)
            {
                dwarfFrames = ResolveDwarf(codeOffset - 1);
            }

            if (dwarfFrames.Count > 0)
            {
                return dwarfFrames;
            }
        }

        if (functionIndex is { } idx && _functionNames.TryGetValue(idx, out var name))
        {
            return [new WasmResolvedFrame(CleanFunctionName(name), null, null, null, Inlined: false)];
        }

        if (!string.IsNullOrEmpty(fallbackFunction) && !fallbackFunction.StartsWith("<wasm function ", StringComparison.Ordinal))
        {
            return [new WasmResolvedFrame(CleanFunctionName(fallbackFunction), null, null, null, Inlined: false)];
        }

        return [];
    }

    private List<WasmResolvedFrame> ResolveDwarf(uint codeOffset)
    {
        var results = new List<WasmResolvedFrame>();
        for (var u = 0; u < _units.Length; u++)
        {
            var unit = _units[u];
            var lineMatch = LookupLine(unit.Lines, codeOffset);
            var scope = FindDeepestScope(unit.Scopes, codeOffset);
            if (scope is null && lineMatch is null)
            {
                continue;
            }

            string? innerFile = null;
            int? innerLine = null;
            int? innerCol = null;
            if (lineMatch is { } row)
            {
                innerFile = ResolveFile(unit.Files, row.FileIndex);
                innerLine = row.Line > 0 ? (int)row.Line : null;
                innerCol = row.Column > 0 ? (int)row.Column : null;
            }

            if (scope is null)
            {
                results.Add(new WasmResolvedFrame(null, innerFile, innerLine, innerCol, Inlined: false));
                return results;
            }

            var current = scope;
            var currentFile = innerFile;
            var currentLine = innerLine;
            var currentCol = innerCol;
            var steps = 0;
            while (current is not null && steps++ < AppSymbolLimits.MaxDwarfInlinedDepth)
            {
                var fnName = current.Name is not null ? CleanFunctionName(current.Name) : null;
                results.Add(new WasmResolvedFrame(fnName, currentFile, currentLine, currentCol, current.IsInlined));
                if (!current.IsInlined || current.ParentIndex < 0 || current.ParentIndex >= unit.Scopes.Length)
                {
                    break;
                }

                currentFile = current.CallFile > 0 ? ResolveFile(unit.Files, current.CallFile) : currentFile;
                currentLine = current.CallLine > 0 ? current.CallLine : currentLine;
                currentCol = current.CallColumn > 0 ? current.CallColumn : null;
                current = unit.Scopes[current.ParentIndex];
            }

            return results;
        }

        return results;
    }

    private static DwarfScope? FindDeepestScope(DwarfScope[] scopes, uint address)
    {
        DwarfScope? best = null;
        var bestDepth = -1;
        var bestSpan = ulong.MaxValue;
        for (var i = 0; i < scopes.Length; i++)
        {
            var scope = scopes[i];
            if (address < scope.MinAddress || address >= scope.MaxAddress)
            {
                continue;
            }

            var matched = false;
            var matchedSpan = ulong.MaxValue;
            for (var r = 0; r < scope.Ranges.Length; r++)
            {
                var range = scope.Ranges[r];
                if (address >= range.Start && address < range.End)
                {
                    matched = true;
                    var len = (ulong)range.End - range.Start;
                    if (len < matchedSpan)
                    {
                        matchedSpan = len;
                    }
                }
            }

            if (!matched)
            {
                continue;
            }

            if (scope.Depth > bestDepth || (scope.Depth == bestDepth && matchedSpan < bestSpan))
            {
                best = scope;
                bestDepth = scope.Depth;
                bestSpan = matchedSpan;
            }
        }

        return best;
    }

    private static LineRow? LookupLine(LineRow[] rows, uint address)
    {
        if (rows.Length == 0)
        {
            return null;
        }

        var low = 0;
        var high = rows.Length - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            if (rows[mid].Address <= address)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (found < 0 || rows[found].EndSequence)
        {
            return null;
        }

        return rows[found];
    }

    private static string? ResolveFile(string[] files, uint fileIndex)
    {
        var idx = (int)fileIndex;
        if (idx < 0 || idx >= files.Length)
        {
            return null;
        }

        var file = files[idx];
        return string.IsNullOrEmpty(file) ? null : file;
    }

    private static bool ParseNameSection(
        ReadOnlySpan<byte> span,
        Dictionary<int, string> functionNames,
        long started,
        TimeSpan budget,
        out SymbolParseFailure? error)
    {
        error = null;
        var pos = 0;
        while (pos < span.Length)
        {
            if (Stopwatch.GetElapsedTime(started) > budget)
            {
                error = new SymbolParseFailure("parse_timeout", "Wasm name section parsing timed out.");
                return false;
            }

            var subId = span[pos++];
            if (!TryReadUleb128(span, ref pos, out var subLen) || subLen > (ulong)(span.Length - pos))
            {
                error = new SymbolParseFailure("invalid_name_section", "Wasm name subsection length is out of bounds.");
                return false;
            }

            var subEnd = pos + (int)subLen;
            if (subId == 1)
            {
                if (!TryReadUleb128(span, ref pos, out var count) || count > AppSymbolLimits.MaxWasmFunctions)
                {
                    error = new SymbolParseFailure("too_many_functions", "Wasm name section exceeds maximum function count.");
                    return false;
                }

                for (ulong i = 0; i < count; i++)
                {
                    if ((i & 1023) == 0 && Stopwatch.GetElapsedTime(started) > budget)
                    {
                        error = new SymbolParseFailure("parse_timeout", "Wasm name section parsing timed out.");
                        return false;
                    }

                    if (!TryReadUleb128(span, ref pos, out var funcIdx) || funcIdx > int.MaxValue)
                    {
                        error = new SymbolParseFailure("invalid_name_section", "Invalid function index in Wasm name section.");
                        return false;
                    }

                    if (!TryReadUleb128(span, ref pos, out var strLen) || strLen > (ulong)(subEnd - pos))
                    {
                        error = new SymbolParseFailure("invalid_name_section", "Function name length exceeds subsection bounds.");
                        return false;
                    }

                    var name = Encoding.UTF8.GetString(span.Slice(pos, (int)strLen));
                    pos += (int)strLen;
                    functionNames[(int)funcIdx] = name;
                }
            }

            pos = subEnd;
        }

        return true;
    }

    internal static string CleanFunctionName(string name)
    {
        if (name.Length > 19 && name[^19] == ':' && name[^18] == ':' && name[^17] == 'h')
        {
            var isHex = true;
            for (var i = name.Length - 16; i < name.Length; i++)
            {
                if (!char.IsAsciiHexDigitLower(name[i]))
                {
                    isHex = false;
                    break;
                }
            }

            if (isHex)
            {
                return name[..^19];
            }
        }

        return name;
    }

    private static bool TryReadUleb128(ReadOnlySpan<byte> span, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < span.Length && shift <= 63)
        {
            var b = span[pos++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }

    private static bool TryReadSleb128(ReadOnlySpan<byte> span, ref int pos, out long value)
    {
        value = 0;
        var shift = 0;
        byte b = 0;
        while (pos < span.Length && shift < 64)
        {
            b = span[pos++];
            value |= (long)(b & 0x7f) << shift;
            shift += 7;
            if ((b & 0x80) == 0)
            {
                break;
            }
        }

        if (shift < 64 && (b & 0x40) != 0)
        {
            value |= -(1L << shift);
        }

        return (b & 0x80) == 0;
    }

    private static uint ReadU32(ReadOnlySpan<byte> span, ref int pos)
    {
        var value = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos, 4));
        pos += 4;
        return value;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> span, ref int pos)
    {
        var value = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
        pos += 2;
        return value;
    }

    private static ulong ReadU64(ReadOnlySpan<byte> span, ref int pos)
    {
        var value = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos, 8));
        pos += 8;
        return value;
    }

    private static string ReadCString(ReadOnlySpan<byte> span, ref int pos)
    {
        var bytes = span.Slice(pos, Math.Min(span.Length - pos, 4097));
        var length = bytes.IndexOf((byte)0);
        if (length < 0)
        {
            pos = span.Length;
            return string.Empty;
        }

        pos += length + 1;
        return Encoding.UTF8.GetString(bytes[..length]);
    }

    private static string ReadStringAt(ReadOnlySpan<byte> section, uint offset)
    {
        if (offset >= section.Length)
        {
            return string.Empty;
        }

        var pos = (int)offset;
        var limit = Math.Min(section.Length, pos + 4096);
        var end = pos;
        while (end < limit && section[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(section.Slice(pos, end - pos));
    }
}
