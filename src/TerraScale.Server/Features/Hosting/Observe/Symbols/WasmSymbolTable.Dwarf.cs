using System.Diagnostics;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed partial class WasmSymbolTable
{
    private sealed class DwarfBudget(long started, TimeSpan timeout)
    {
        private readonly long _initialBytes = GC.GetAllocatedBytesForCurrentThread();
        private int _operations;
        public int Rows;
        public SymbolParseFailure? Failure { get; private set; }

        public bool Allow()
        {
            if (++_operations > 4_000_000)
            {
                Failure = new SymbolParseFailure("too_many_operations", "DWARF operation limit exceeded.");
            }
            else if ((_operations & 127) == 0)
            {
                return Check();
            }

            return Failure is null;
        }

        public bool Check()
        {
            if (Stopwatch.GetElapsedTime(started) > timeout)
            {
                Failure = new SymbolParseFailure("parse_timeout", "DWARF parsing timed out.");
            }
            else if (GC.GetAllocatedBytesForCurrentThread() - _initialBytes > 64 * 1024 * 1024)
            {
                Failure = new SymbolParseFailure("dwarf_too_large", "DWARF memory limit exceeded.");
            }

            return Failure is null;
        }
    }

    private readonly ref struct DwarfSections(
        DwarfBudget budget,
        ReadOnlySpan<byte> debugInfo,
        ReadOnlySpan<byte> debugAbbrev,
        ReadOnlySpan<byte> debugLine,
        ReadOnlySpan<byte> debugStr,
        ReadOnlySpan<byte> debugLineStr,
        ReadOnlySpan<byte> debugStrOffsets,
        ReadOnlySpan<byte> debugRanges,
        ReadOnlySpan<byte> debugRngLists)
    {
        public readonly DwarfBudget Budget = budget;
        public readonly ReadOnlySpan<byte> DebugInfo = debugInfo;
        public readonly ReadOnlySpan<byte> DebugAbbrev = debugAbbrev;
        public readonly ReadOnlySpan<byte> DebugLine = debugLine;
        public readonly ReadOnlySpan<byte> DebugStr = debugStr;
        public readonly ReadOnlySpan<byte> DebugLineStr = debugLineStr;
        public readonly ReadOnlySpan<byte> DebugStrOffsets = debugStrOffsets;
        public readonly ReadOnlySpan<byte> DebugRanges = debugRanges;
        public readonly ReadOnlySpan<byte> DebugRngLists = debugRngLists;
    }

    private readonly record struct AddrRange(uint Start, uint End);
    private readonly record struct LineRow(uint Address, uint FileIndex, uint Line, uint Column, bool EndSequence);
    private readonly record struct AbbrevAttr(ulong Name, ulong Form, long ImplicitConst);

    private sealed record AbbrevEntry(ulong Tag, bool HasChildren, AbbrevAttr[] Attrs);

    private sealed class DieMeta
    {
        public string? Name;
        public string? LinkageName;
        public int AbstractOrigin = -1;
        public int Specification = -1;
    }

    private sealed class DwarfScope
    {
        public string? Name;
        public bool IsInlined;
        public int Depth;
        public int ParentIndex;
        public uint CallFile;
        public int CallLine;
        public int CallColumn;
        public AddrRange[] Ranges = [];
        public uint MinAddress;
        public uint MaxAddress;
    }

    private sealed record DwarfUnit(string[] Files, LineRow[] Lines, DwarfScope[] Scopes);

    private readonly record struct DwarfParseResult(DwarfUnit[] Units, SymbolParseFailure? Error);

    private const ulong TagInlinedSubroutine = 0x1d;
    private const ulong TagCompileUnit = 0x11;
    private const ulong TagSubprogram = 0x2e;

    private const ulong AttrName = 0x03;
    private const ulong AttrStmtList = 0x10;
    private const ulong AttrLowPc = 0x11;
    private const ulong AttrHighPc = 0x12;
    private const ulong AttrCompDir = 0x1b;
    private const ulong AttrAbstractOrigin = 0x31;
    private const ulong AttrSpecification = 0x47;
    private const ulong AttrRanges = 0x55;
    private const ulong AttrCallFile = 0x58;
    private const ulong AttrCallLine = 0x59;
    private const ulong AttrCallColumn = 0x57;
    private const ulong AttrLinkageName = 0x6e;
    private const ulong AttrMipsLinkageName = 0x2007;
    private const ulong AttrStrOffsetsBase = 0x72;
    private const ulong AttrRnglistsBase = 0x74;

    private static DwarfParseResult ParseDwarf(DwarfSections sections, long started, TimeSpan budget)
    {
        var units = new List<DwarfUnit>();
        var allDieMetas = new Dictionary<int, DieMeta>();
        var pendingScopes = new List<(DwarfUnit Unit, (DwarfScope Scope, int DieOffset)[] Scopes)>();
        var pos = 0;
        var unitCount = 0;
        var tables = new Dictionary<uint, Dictionary<ulong, AbbrevEntry>>();
        var totalDies = 0;
        var totalLineOps = 0;

        while (pos + 4 <= sections.DebugInfo.Length)
        {
            if (++unitCount > AppSymbolLimits.MaxDwarfUnits)
            {
                return new DwarfParseResult([], new SymbolParseFailure("too_many_units", "DWARF debug info exceeds unit limit."));
            }

            if (Stopwatch.GetElapsedTime(started) > budget)
            {
                return new DwarfParseResult([], new SymbolParseFailure("parse_timeout", "DWARF parsing timed out."));
            }

            var unitStart = pos;
            var unitLength = ReadU32(sections.DebugInfo, ref pos);
            if (unitLength == 0)
            {
                break;
            }

            if (unitLength >= 0xfffffff0u || unitLength > (uint)(sections.DebugInfo.Length - pos))
            {
                return new DwarfParseResult([], new SymbolParseFailure("invalid_dwarf", "DWARF unit length is invalid or out of bounds."));
            }

            var unitEnd = pos + (int)unitLength;
            if (pos + 2 > unitEnd)
            {
                break;
            }

            var version = ReadU16(sections.DebugInfo, ref pos);
            uint abbrevOffset;
            byte addrSize;
            if (version is >= 2 and <= 4)
            {
                if (pos + 5 > unitEnd)
                {
                    break;
                }

                abbrevOffset = ReadU32(sections.DebugInfo, ref pos);
                addrSize = sections.DebugInfo[pos++];
            }
            else if (version == 5)
            {
                if (pos + 6 > unitEnd)
                {
                    break;
                }

                _ = sections.DebugInfo[pos++];
                addrSize = sections.DebugInfo[pos++];
                abbrevOffset = ReadU32(sections.DebugInfo, ref pos);
            }
            else
            {
                pos = unitEnd;
                continue;
            }

            if (addrSize is not (4 or 8))
            {
                pos = unitEnd;
                continue;
            }

            if (!tables.TryGetValue(abbrevOffset, out var abbrevs))
            {
                abbrevs = ParseAbbrevs(sections.DebugAbbrev, abbrevOffset, sections.Budget, out var abbrevError);
                if (abbrevError is not null)
                {
                    return new DwarfParseResult([], abbrevError);
                }

                tables.Add(abbrevOffset, abbrevs);
            }

            var unit = ParseUnit(sections, unitStart, pos, unitEnd, version, addrSize, abbrevs, allDieMetas, ref totalDies, ref totalLineOps, started, budget, out var unitScopes, out var unitError);
            if (unitError is not null)
            {
                return new DwarfParseResult([], unitError);
            }

            if (unit is not null)
            {
                units.Add(unit);
                pendingScopes.Add((unit, unitScopes));
            }

            pos = unitEnd;
        }

        for (var u = 0; u < pendingScopes.Count; u++)
        {
            var (_, scopes) = pendingScopes[u];
            for (var i = 0; i < scopes.Length; i++)
            {
                if (!sections.Budget.Allow())
                {
                    return new DwarfParseResult([], sections.Budget.Failure);
                }

                var (scope, dieOffset) = scopes[i];
                scope.Name ??= ResolveDieName(allDieMetas, dieOffset);
            }
        }

        return sections.Budget.Check()
            ? new DwarfParseResult(units.ToArray(), null)
            : new DwarfParseResult([], sections.Budget.Failure);
    }

    private static Dictionary<ulong, AbbrevEntry> ParseAbbrevs(
        ReadOnlySpan<byte> abbrevSection,
        uint offset,
        DwarfBudget budget,
        out SymbolParseFailure? error)
    {
        error = null;
        var table = new Dictionary<ulong, AbbrevEntry>();
        if (offset >= abbrevSection.Length)
        {
            return table;
        }

        var pos = (int)offset;
        while (pos < abbrevSection.Length)
        {
            if (!budget.Allow())
            {
                error = budget.Failure;
                return table;
            }

            if (!TryReadUleb128(abbrevSection, ref pos, out var code))
            {
                break;
            }

            if (code == 0)
            {
                break;
            }

            if (!TryReadUleb128(abbrevSection, ref pos, out var tag) || pos >= abbrevSection.Length)
            {
                break;
            }

            var hasChildren = abbrevSection[pos++] != 0;
            var attrs = new List<AbbrevAttr>(8);
            while (pos < abbrevSection.Length)
            {
                if (!TryReadUleb128(abbrevSection, ref pos, out var attrName)
                    || !TryReadUleb128(abbrevSection, ref pos, out var form))
                {
                    break;
                }

                if (attrName == 0 && form == 0)
                {
                    break;
                }

                if (attrs.Count >= 256 || !budget.Allow())
                {
                    error = budget.Failure ?? new SymbolParseFailure("too_many_attributes", "DWARF abbreviation exceeds attribute limit.");
                    return table;
                }

                long implicitConst = 0;
                if (form == 0x21 && !TryReadSleb128(abbrevSection, ref pos, out implicitConst))
                {
                    break;
                }

                attrs.Add(new AbbrevAttr(attrName, form, implicitConst));
            }

            table[code] = new AbbrevEntry(tag, hasChildren, attrs.ToArray());
        }

        return table;
    }

    private static DwarfUnit? ParseUnit(
        DwarfSections sections,
        int unitStart,
        int diePos,
        int unitEnd,
        ushort version,
        byte addrSize,
        Dictionary<ulong, AbbrevEntry> abbrevs,
        Dictionary<int, DieMeta> dieMetas,
        ref int totalDies,
        ref int totalLineOps,
        long started,
        TimeSpan budget,
        out (DwarfScope Scope, int DieOffset)[] unitScopes,
        out SymbolParseFailure? error)
    {
        error = null;
        unitScopes = [];
        var span = sections.DebugInfo[..unitEnd];
        var pos = diePos;
        var scopes = new List<(DwarfScope Scope, int DieOffset)>();
        var scopeStack = new Stack<int>();
        var childDepth = 0;
        var compDir = string.Empty;
        long stmtList = -1;
        uint cuLowPc = 0;
        var hasCuLowPc = false;
        uint strOffsetsBase = 0;
        uint rnglistsBase = 0;

        while (pos < unitEnd)
        {
            if ((totalDies & 1023) == 0 && Stopwatch.GetElapsedTime(started) > budget)
            {
                error = new SymbolParseFailure("parse_timeout", "DWARF DIE parsing timed out.");
                return null;
            }

            if (!sections.Budget.Allow())
            {
                error = sections.Budget.Failure;
                return null;
            }

            var dieOffset = pos;
            if (!TryReadUleb128(span, ref pos, out var abbrevCode))
            {
                break;
            }

            if (abbrevCode == 0)
            {
                if (scopeStack.Count > 0 && scopeStack.Peek() >= 0 && childDepth == scopes[scopeStack.Peek()].Scope.Depth)
                {
                    scopeStack.Pop();
                }

                if (childDepth > 0)
                {
                    childDepth--;
                }

                continue;
            }

            if (++totalDies > AppSymbolLimits.MaxDwarfDies)
            {
                error = new SymbolParseFailure("too_many_dies", "DWARF debug info exceeds maximum DIE count.");
                return null;
            }

            if (!abbrevs.TryGetValue(abbrevCode, out var abbrev))
            {
                break;
            }

            string? name = null;
            string? linkageName = null;
            var abstractOrigin = -1;
            var specification = -1;
            ulong lowPc = 0;
            var hasLowPc = false;
            ulong highPc = 0;
            var hasHighPc = false;
            var highPcIsRelative = false;
            long rangesOffset = -1;
            var rangesIsRnglistx = false;
            uint callFile = 0;
            var callLine = 0;
            var callColumn = 0;

            for (var i = 0; i < abbrev.Attrs.Length; i++)
            {
                if (!sections.Budget.Allow())
                {
                    error = sections.Budget.Failure;
                    return null;
                }

                var attr = abbrev.Attrs[i];
                if (!ReadAttrValue(sections, span, ref pos, unitStart, unitEnd, addrSize, attr, strOffsetsBase, out var strVal, out var numVal, out var isConst))
                {
                    pos = unitEnd;
                    break;
                }

                switch (attr.Name)
                {
                    case AttrName when strVal is not null:
                        name = strVal;
                        break;
                    case AttrLinkageName or AttrMipsLinkageName when strVal is not null:
                        linkageName = strVal;
                        break;
                    case AttrCompDir when abbrev.Tag == TagCompileUnit && strVal is not null:
                        compDir = strVal;
                        break;
                    case AttrStmtList when abbrev.Tag == TagCompileUnit:
                        stmtList = (long)numVal;
                        break;
                    case AttrStrOffsetsBase when abbrev.Tag == TagCompileUnit:
                        strOffsetsBase = (uint)numVal;
                        break;
                    case AttrRnglistsBase when abbrev.Tag == TagCompileUnit:
                        rnglistsBase = (uint)numVal;
                        break;
                    case AttrAbstractOrigin:
                        abstractOrigin = (int)numVal;
                        break;
                    case AttrSpecification:
                        specification = (int)numVal;
                        break;
                    case AttrLowPc:
                        lowPc = numVal;
                        hasLowPc = true;
                        break;
                    case AttrHighPc:
                        highPc = numVal;
                        hasHighPc = true;
                        highPcIsRelative = isConst;
                        break;
                    case AttrRanges:
                        rangesOffset = (long)numVal;
                        rangesIsRnglistx = attr.Form == 0x23;
                        break;
                    case AttrCallFile:
                        callFile = (uint)numVal;
                        break;
                    case AttrCallLine:
                        callLine = (int)numVal;
                        break;
                    case AttrCallColumn:
                        callColumn = (int)numVal;
                        break;
                }
            }

            if (abbrev.Tag == TagCompileUnit && hasLowPc)
            {
                cuLowPc = (uint)lowPc;
                hasCuLowPc = true;
            }

            var isScopeTag = abbrev.Tag is TagSubprogram or TagInlinedSubroutine;
            if (isScopeTag || name is not null || linkageName is not null || abstractOrigin >= 0 || specification >= 0)
            {
                dieMetas[dieOffset] = new DieMeta
                {
                    Name = name,
                    LinkageName = linkageName,
                    AbstractOrigin = abstractOrigin,
                    Specification = specification,
                };
            }

            var pushedScope = false;
            if (isScopeTag)
            {
                var ranges = CollectRanges(sections, version, addrSize, hasCuLowPc ? cuLowPc : 0u, hasLowPc, lowPc, hasHighPc, highPc, highPcIsRelative, rangesOffset, rangesIsRnglistx, rnglistsBase);
                if (sections.Budget.Failure is not null)
                {
                    error = sections.Budget.Failure;
                    return null;
                }

                if (abbrev.Tag == TagInlinedSubroutine && hasLowPc && hasHighPc && highPcIsRelative
                    && lowPc <= uint.MaxValue && highPc == (1UL << 32) - lowPc && scopeStack.Count > 0)
                {
                    foreach (var parentRange in scopes[scopeStack.Peek()].Scope.Ranges)
                    {
                        if (lowPc >= parentRange.Start && lowPc < parentRange.End)
                        {
                            ranges = [new AddrRange((uint)lowPc, parentRange.End)];
                            break;
                        }
                    }
                }

                if (ranges.Length > 0)
                {
                    var minAddr = uint.MaxValue;
                    var maxAddr = 0u;
                    for (var r = 0; r < ranges.Length; r++)
                    {
                        if (ranges[r].Start < minAddr)
                        {
                            minAddr = ranges[r].Start;
                        }

                        if (ranges[r].End > maxAddr)
                        {
                            maxAddr = ranges[r].End;
                        }
                    }

                    var parentIdx = scopeStack.Count > 0 ? scopeStack.Peek() : -1;
                    var scope = new DwarfScope
                    {
                        Name = name ?? linkageName,
                        IsInlined = abbrev.Tag == TagInlinedSubroutine,
                        Depth = childDepth + 1,
                        ParentIndex = parentIdx,
                        CallFile = callFile,
                        CallLine = callLine,
                        CallColumn = callColumn,
                        Ranges = ranges,
                        MinAddress = minAddr,
                        MaxAddress = maxAddr,
                    };
                    var idx = scopes.Count;
                    scopes.Add((scope, dieOffset));
                    if (abbrev.HasChildren)
                    {
                        scopeStack.Push(idx);
                        pushedScope = true;
                    }
                }
            }

            if (abbrev.HasChildren)
            {
                childDepth++;
                if (pushedScope)
                {
                    scopes[scopeStack.Peek()].Scope.Depth = childDepth;
                }
            }
        }

        var resolvedScopes = new DwarfScope[scopes.Count];
        for (var i = 0; i < scopes.Count; i++)
        {
            resolvedScopes[i] = scopes[i].Scope;
        }

        string[] files = [];
        LineRow[] lines = [];
        if (stmtList >= 0 && stmtList < sections.DebugLine.Length)
        {
            var lineTable = ParseLineProgram(sections, (int)stmtList, compDir, ref totalLineOps, started, budget, out error);
            if (error is not null)
            {
                return null;
            }

            files = lineTable.Files;
            lines = lineTable.Rows;
        }

        if (resolvedScopes.Length == 0 && lines.Length == 0)
        {
            return null;
        }

        unitScopes = scopes.ToArray();
        return new DwarfUnit(files, lines, resolvedScopes);
    }

    private static string? ResolveDieName(Dictionary<int, DieMeta> metas, int startOffset)
    {
        var current = startOffset;
        for (var depth = 0; depth < 8; depth++)
        {
            if (!metas.TryGetValue(current, out var meta))
            {
                return null;
            }

            if (!string.IsNullOrEmpty(meta.Name))
            {
                return meta.Name;
            }

            if (!string.IsNullOrEmpty(meta.LinkageName))
            {
                return meta.LinkageName;
            }

            if (meta.AbstractOrigin >= 0 && meta.AbstractOrigin != current)
            {
                current = meta.AbstractOrigin;
                continue;
            }

            if (meta.Specification >= 0 && meta.Specification != current)
            {
                current = meta.Specification;
                continue;
            }

            return null;
        }

        return null;
    }

    private static AddrRange[] CollectRanges(
        DwarfSections sections,
        ushort version,
        byte addrSize,
        uint cuLowPc,
        bool hasLowPc,
        ulong lowPc,
        bool hasHighPc,
        ulong highPc,
        bool highPcIsRelative,
        long rangesOffset,
        bool rangesIsRnglistx,
        uint rnglistsBase)
    {
        if (hasLowPc && hasHighPc)
        {
            var start = (uint)lowPc;
            var end = highPcIsRelative ? start + (uint)highPc : (uint)highPc;
            return end > start ? [new AddrRange(start, end)] : [];
        }

        if (rangesOffset < 0)
        {
            return [];
        }

        var list = new List<AddrRange>();
        if (version <= 4 && rangesOffset < sections.DebugRanges.Length)
        {
            var span = sections.DebugRanges;
            var pos = (int)rangesOffset;
            var baseAddr = cuLowPc;
            var maxSentinel = addrSize == 8 ? ulong.MaxValue : uint.MaxValue;
            while (pos + addrSize * 2 <= span.Length && list.Count < 1024 && sections.Budget.Allow())
            {
                var start = addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos);
                var end = addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos);
                if (start == 0 && end == 0)
                {
                    break;
                }

                if (start == maxSentinel)
                {
                    baseAddr = (uint)end;
                    continue;
                }

                var absStart = baseAddr + (uint)start;
                var absEnd = baseAddr + (uint)end;
                if (absEnd > absStart)
                {
                    list.Add(new AddrRange(absStart, absEnd));
                }
            }
        }
        else if (version == 5 && sections.DebugRngLists.Length > 0)
        {
            var span = sections.DebugRngLists;
            int pos;
            if (rangesIsRnglistx)
            {
                var tablePos = (int)rnglistsBase + (int)rangesOffset * 4;
                if (tablePos < 0 || tablePos + 4 > span.Length)
                {
                    return [];
                }

                var rel = ReadU32(span, ref tablePos);
                pos = (int)rnglistsBase + (int)rel;
            }
            else
            {
                pos = (int)rangesOffset;
            }

            var baseAddr = cuLowPc;
            while (pos >= 0 && pos < span.Length && list.Count < 1024 && sections.Budget.Allow())
            {
                var kind = span[pos++];
                if (kind == 0)
                {
                    break;
                }

                switch (kind)
                {
                    case 0x04:
                        if (!TryReadUleb128(span, ref pos, out var s4) || !TryReadUleb128(span, ref pos, out var l4))
                        {
                            return list.ToArray();
                        }

                        if (l4 > 0)
                        {
                            list.Add(new AddrRange(baseAddr + (uint)s4, baseAddr + (uint)s4 + (uint)l4));
                        }
                        break;
                    case 0x05:
                        if (pos + addrSize > span.Length)
                        {
                            return list.ToArray();
                        }

                        baseAddr = (uint)(addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos));
                        break;
                    case 0x06:
                        if (pos + addrSize * 2 > span.Length)
                        {
                            return list.ToArray();
                        }

                        var st6 = (uint)(addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos));
                        var en6 = (uint)(addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos));
                        if (en6 > st6)
                        {
                            list.Add(new AddrRange(st6, en6));
                        }
                        break;
                    case 0x07:
                        if (pos + addrSize > span.Length || !TryReadUleb128(span, ref pos, out var l7))
                        {
                            return list.ToArray();
                        }

                        var st7 = (uint)(addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos));
                        if (l7 > 0)
                        {
                            list.Add(new AddrRange(st7, st7 + (uint)l7));
                        }
                        break;
                    default:
                        return list.ToArray();
                }
            }
        }

        return list.ToArray();
    }

}
