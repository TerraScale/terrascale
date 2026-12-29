using System.Diagnostics;

namespace TerraScale.Server.Features.Hosting.Observe.Symbols;

public sealed partial class WasmSymbolTable
{
    private static bool ReadAttrValue(
        DwarfSections sections,
        ReadOnlySpan<byte> span,
        ref int pos,
        int unitStart,
        int unitEnd,
        byte addrSize,
        AbbrevAttr attr,
        uint strOffsetsBase,
        out string? strVal,
        out ulong numVal,
        out bool isConst)
    {
        strVal = null;
        numVal = 0;
        isConst = false;

        switch (attr.Form)
        {
            case 0x01:
                if (pos + addrSize > unitEnd)
                {
                    return false;
                }
                numVal = addrSize == 8 ? ReadU64(span, ref pos) : ReadU32(span, ref pos);
                return true;
            case 0x03:
                if (pos + 2 > unitEnd)
                {
                    return false;
                }
                var b2 = ReadU16(span, ref pos);
                if (pos + b2 > unitEnd)
                {
                    return false;
                }
                pos += b2;
                return true;
            case 0x04:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                var b4 = ReadU32(span, ref pos);
                if (b4 > (uint)(unitEnd - pos))
                {
                    return false;
                }
                pos += (int)b4;
                return true;
            case 0x05:
                if (pos + 2 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU16(span, ref pos);
                isConst = true;
                return true;
            case 0x06:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU32(span, ref pos);
                isConst = true;
                return true;
            case 0x07:
                if (pos + 8 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU64(span, ref pos);
                isConst = true;
                return true;
            case 0x08:
                strVal = ReadCString(span, ref pos);
                return true;
            case 0x09:
                if (!TryReadUleb128(span, ref pos, out var blkLen) || blkLen > (ulong)(unitEnd - pos))
                {
                    return false;
                }
                pos += (int)blkLen;
                return true;
            case 0x0a:
                if (pos >= unitEnd)
                {
                    return false;
                }
                var b1 = span[pos++];
                if (pos + b1 > unitEnd)
                {
                    return false;
                }
                pos += b1;
                return true;
            case 0x0b:
                if (pos >= unitEnd)
                {
                    return false;
                }
                numVal = span[pos++];
                isConst = true;
                return true;
            case 0x0c:
                if (pos >= unitEnd)
                {
                    return false;
                }
                numVal = span[pos++];
                isConst = true;
                return true;
            case 0x0d:
                if (!TryReadSleb128(span, ref pos, out var sv))
                {
                    return false;
                }
                numVal = unchecked((ulong)sv);
                isConst = true;
                return true;
            case 0x0e:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                strVal = ReadStringAt(sections.DebugStr, ReadU32(span, ref pos));
                return true;
            case 0x0f:
                return TryReadUleb128(span, ref pos, out numVal) && (isConst = true);
            case 0x10:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU32(span, ref pos);
                return true;
            case 0x11:
                if (pos >= unitEnd)
                {
                    return false;
                }
                numVal = (ulong)(unitStart + span[pos++]);
                return true;
            case 0x12:
                if (pos + 2 > unitEnd)
                {
                    return false;
                }
                numVal = (ulong)(unitStart + ReadU16(span, ref pos));
                return true;
            case 0x13:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                numVal = (ulong)(unitStart + (int)ReadU32(span, ref pos));
                return true;
            case 0x14:
                if (pos + 8 > unitEnd)
                {
                    return false;
                }
                numVal = (ulong)(unitStart + (long)ReadU64(span, ref pos));
                return true;
            case 0x15:
                if (!TryReadUleb128(span, ref pos, out var relRef))
                {
                    return false;
                }
                numVal = (ulong)(unitStart + (long)relRef);
                return true;
            case 0x17:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU32(span, ref pos);
                return true;
            case 0x18:
                if (!TryReadUleb128(span, ref pos, out var elen) || elen > (ulong)(unitEnd - pos))
                {
                    return false;
                }
                pos += (int)elen;
                return true;
            case 0x19:
                numVal = 1;
                isConst = true;
                return true;
            case 0x1a:
                if (!TryReadUleb128(span, ref pos, out numVal))
                {
                    return false;
                }
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, (uint)numVal));
                return true;
            case 0x1b:
                if (!TryReadUleb128(span, ref pos, out numVal))
                {
                    return false;
                }
                return true;
            case 0x1c:
                if (pos + 8 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU64(span, ref pos);
                return true;
            case 0x1e:
                if (pos + 16 > unitEnd)
                {
                    return false;
                }
                pos += 16;
                return true;
            case 0x1f:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                strVal = ReadStringAt(sections.DebugLineStr, ReadU32(span, ref pos));
                return true;
            case 0x20:
                if (pos + 8 > unitEnd)
                {
                    return false;
                }
                numVal = ReadU64(span, ref pos);
                return true;
            case 0x21:
                numVal = unchecked((ulong)attr.ImplicitConst);
                isConst = true;
                return true;
            case 0x22 or 0x23:
                return TryReadUleb128(span, ref pos, out numVal);
            case 0x25:
                if (!TryReadUleb128(span, ref pos, out numVal))
                {
                    return false;
                }
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, (uint)numVal));
                return true;
            case 0x26:
                if (pos + 1 > unitEnd)
                {
                    return false;
                }
                var idx1 = span[pos++];
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, idx1));
                return true;
            case 0x27:
                if (pos + 2 > unitEnd)
                {
                    return false;
                }
                var idx2 = ReadU16(span, ref pos);
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, idx2));
                return true;
            case 0x28:
                if (pos + 3 > unitEnd)
                {
                    return false;
                }
                var idx3 = (uint)(span[pos] | (span[pos + 1] << 8) | (span[pos + 2] << 16));
                pos += 3;
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, idx3));
                return true;
            case 0x29:
                if (pos + 4 > unitEnd)
                {
                    return false;
                }
                var idx4 = ReadU32(span, ref pos);
                strVal = ReadStringAt(sections.DebugStr, ResolveStrOffset(sections.DebugStrOffsets, strOffsetsBase, idx4));
                return true;
            default:
                return false;
        }
    }

    private static uint ResolveStrOffset(ReadOnlySpan<byte> strOffsets, uint baseOffset, uint index)
    {
        var pos = (int)baseOffset + (int)index * 4;
        if (pos < 0 || pos + 4 > strOffsets.Length)
        {
            return 0;
        }

        return ReadU32(strOffsets, ref pos);
    }

    private static (string[] Files, LineRow[] Rows) ParseLineProgram(
        DwarfSections sections,
        int offset,
        string compDir,
        ref int totalLineOps,
        long started,
        TimeSpan budget,
        out SymbolParseFailure? error)
    {
        error = null;
        var span = sections.DebugLine;
        var pos = offset;
        if (pos + 6 > span.Length)
        {
            return ([], []);
        }

        var unitLen = ReadU32(span, ref pos);
        if (unitLen >= 0xfffffff0u || unitLen > (uint)(span.Length - pos))
        {
            return ([], []);
        }

        var end = pos + (int)unitLen;
        if (unitLen < 2)
        {
            return ([], []);
        }

        span = span[..end];
        var version = ReadU16(span, ref pos);
        if (version == 5 && pos + 2 <= end)
        {
            pos += 2;
        }

        if (pos + 4 > end)
        {
            return ([], []);
        }

        var headerLen = ReadU32(span, ref pos);
        if (headerLen > (uint)(end - pos))
        {
            return ([], []);
        }

        var programStart = pos + (int)headerLen;
        if (pos + (version >= 4 ? 6 : 5) > programStart)
        {
            return ([], []);
        }

        var minInstLen = span[pos++];
        if (version >= 4 && pos < programStart)
        {
            _ = span[pos++];
        }

        var defaultIsStmt = span[pos++] != 0;
        var lineBase = unchecked((sbyte)span[pos++]);
        var lineRange = span[pos++];
        var opcodeBase = span[pos++];
        if (lineRange == 0 || opcodeBase == 0 || pos + opcodeBase - 1 > programStart)
        {
            return ([], []);
        }

        pos += opcodeBase - 1;
        var dirs = new List<string> { compDir };
        var files = new List<string>();

        if (version <= 4)
        {
            files.Add(string.Empty);
            while (pos < programStart && span[pos] != 0)
            {
                if (dirs.Count >= AppSymbolLimits.MaxSourceMapSources || !sections.Budget.Allow())
                {
                    error = sections.Budget.Failure ?? new SymbolParseFailure("too_many_paths", "DWARF path table exceeds entry limit.");
                    return ([], []);
                }

                dirs.Add(ReadCString(span[..programStart], ref pos));
            }

            if (pos < programStart)
            {
                pos++;
            }

            while (pos < programStart && span[pos] != 0)
            {
                if (files.Count >= AppSymbolLimits.MaxSourceMapSources || !sections.Budget.Allow())
                {
                    error = sections.Budget.Failure ?? new SymbolParseFailure("too_many_paths", "DWARF path table exceeds entry limit.");
                    return ([], []);
                }

                var fileName = ReadCString(span[..programStart], ref pos);
                _ = TryReadUleb128(span, ref pos, out var dirIdx);
                _ = TryReadUleb128(span, ref pos, out _);
                _ = TryReadUleb128(span, ref pos, out _);
                files.Add(JoinPath(dirIdx < (ulong)dirs.Count ? dirs[(int)dirIdx] : compDir, fileName));
            }
        }
        else if (version == 5)
        {
            dirs.Clear();
            ReadV5PathTable(sections, span, ref pos, programStart, compDir, dirs, isFiles: false, null);
            ReadV5PathTable(sections, span, ref pos, programStart, compDir, files, isFiles: true, dirs);
        }

        var rows = new List<LineRow>();
        pos = programStart;
        var addr = 0u;
        var file = 1u;
        var line = 1u;
        var column = 0u;
        var isStmt = defaultIsStmt;

        while (pos < end)
        {
            if (!sections.Budget.Allow())
            {
                error = sections.Budget.Failure;
                return ([], []);
            }

            if (++totalLineOps > AppSymbolLimits.MaxDwarfLineOps)
            {
                error = new SymbolParseFailure("too_many_line_ops", "DWARF line program exceeds maximum operation limit.");
                return ([], []);
            }

            if ((totalLineOps & 4095) == 0 && Stopwatch.GetElapsedTime(started) > budget)
            {
                error = new SymbolParseFailure("parse_timeout", "DWARF line program parsing timed out.");
                return ([], []);
            }

            var opcode = span[pos++];
            if (opcode == 0)
            {
                if (!TryReadUleb128(span, ref pos, out var extLen) || extLen > (ulong)(end - pos) || extLen == 0)
                {
                    break;
                }

                var extEnd = pos + (int)extLen;
                var subOp = span[pos++];
                switch (subOp)
                {
                    case 1:
                        rows.Add(new LineRow(addr, file, line, column, EndSequence: true));
                        addr = 0;
                        file = 1;
                        line = 1;
                        column = 0;
                        isStmt = defaultIsStmt;
                        break;
                    case 2:
                        if (extEnd - pos == 4)
                        {
                            addr = ReadU32(span, ref pos);
                        }
                        else if (extEnd - pos == 8)
                        {
                            addr = (uint)ReadU64(span, ref pos);
                        }
                        break;
                    case 4:
                        if (TryReadUleb128(span, ref pos, out var disc))
                        {
                            _ = disc;
                        }
                        break;
                }

                pos = extEnd;
            }
            else if (opcode < opcodeBase)
            {
                switch (opcode)
                {
                    case 1:
                        rows.Add(new LineRow(addr, file, line, column, EndSequence: false));
                        break;
                    case 2:
                        if (TryReadUleb128(span, ref pos, out var adv))
                        {
                            addr += (uint)adv * minInstLen;
                        }
                        break;
                    case 3:
                        if (TryReadSleb128(span, ref pos, out var lineAdv))
                        {
                            line = (uint)Math.Max(0, (long)line + lineAdv);
                        }
                        break;
                    case 4:
                        if (TryReadUleb128(span, ref pos, out var fileIdx))
                        {
                            file = (uint)fileIdx;
                        }
                        break;
                    case 5:
                        if (TryReadUleb128(span, ref pos, out var colIdx))
                        {
                            column = (uint)colIdx;
                        }
                        break;
                    case 6:
                        isStmt = !isStmt;
                        break;
                    case 7:
                    case 11:
                        break;
                    case 8:
                        addr += (uint)((255 - opcodeBase) / lineRange) * minInstLen;
                        break;
                    case 9:
                        if (pos + 2 <= end)
                        {
                            addr += ReadU16(span, ref pos);
                        }
                        break;
                    case 10:
                        break;
                    case 12:
                        if (TryReadUleb128(span, ref pos, out _))
                        {
                        }
                        break;
                }
            }
            else
            {
                var adjusted = opcode - opcodeBase;
                addr += (uint)(adjusted / lineRange) * minInstLen;
                line = (uint)Math.Max(0, (long)line + lineBase + (adjusted % lineRange));
                rows.Add(new LineRow(addr, file, line, column, EndSequence: false));
            }

            if (sections.Budget.Rows + rows.Count > 500_000)
            {
                error = new SymbolParseFailure("too_many_rows", "DWARF line row limit exceeded.");
                return ([], []);
            }
        }

        sections.Budget.Rows += rows.Count;
        if (rows.Count > 1)
        {
            rows.Sort(static (a, b) =>
            {
                var cmp = a.Address.CompareTo(b.Address);
                if (cmp != 0)
                {
                    return cmp;
                }

                return a.EndSequence.CompareTo(b.EndSequence);
            });
        }

        return (files.ToArray(), rows.ToArray());
    }

    private static void ReadV5PathTable(
        DwarfSections sections,
        ReadOnlySpan<byte> span,
        ref int pos,
        int limit,
        string compDir,
        List<string> target,
        bool isFiles,
        List<string>? dirs)
    {
        if (pos >= limit)
        {
            return;
        }

        span = span[..limit];
        var fmtCount = span[pos++];
        if (fmtCount == 0)
        {
            return;
        }

        var formats = new (ulong Content, ulong Form)[fmtCount];
        for (var i = 0; i < fmtCount; i++)
        {
            if (!TryReadUleb128(span, ref pos, out var content) || !TryReadUleb128(span, ref pos, out var form))
            {
                return;
            }

            formats[i] = (content, form);
        }

        if (!TryReadUleb128(span, ref pos, out var count) || count > AppSymbolLimits.MaxSourceMapSources)
        {
            return;
        }

        for (ulong i = 0; i < count; i++)
        {
            var path = string.Empty;
            ulong dirIdx = 0;
            for (var f = 0; f < formats.Length; f++)
            {
                if (pos >= limit || !sections.Budget.Allow())
                {
                    return;
                }

                var before = pos;
                var (content, form) = formats[f];
                string? s = null;
                ulong n = 0;
                switch (form)
                {
                    case 0x08:
                        s = ReadCString(span, ref pos);
                        break;
                    case 0x0e:
                        if (pos + 4 <= limit)
                        {
                            s = ReadStringAt(sections.DebugStr, ReadU32(span, ref pos));
                        }
                        break;
                    case 0x1f:
                        if (pos + 4 <= limit)
                        {
                            s = ReadStringAt(sections.DebugLineStr, ReadU32(span, ref pos));
                        }
                        break;
                    case 0x0b:
                        if (pos < limit)
                        {
                            n = span[pos++];
                        }
                        break;
                    case 0x05:
                        if (pos + 2 <= limit)
                        {
                            n = ReadU16(span, ref pos);
                        }
                        break;
                    case 0x06:
                        if (pos + 4 <= limit)
                        {
                            n = ReadU32(span, ref pos);
                        }
                        break;
                    case 0x0f:
                        _ = TryReadUleb128(span, ref pos, out n);
                        break;
                    case 0x1e:
                        if (pos + 16 <= limit)
                        {
                            pos += 16;
                        }
                        break;
                    default:
                        return;
                }

                if (pos <= before)
                {
                    return;
                }

                if (content == 1 && s is not null)
                {
                    path = s;
                }
                else if (content == 2)
                {
                    dirIdx = n;
                }
            }

            if (isFiles)
            {
                var dir = dirs is not null && dirIdx < (ulong)dirs.Count ? dirs[(int)dirIdx] : compDir;
                target.Add(JoinPath(dir, path));
            }
            else
            {
                target.Add(path);
            }
        }
    }

    private static string JoinPath(string dir, string file)
    {
        if (string.IsNullOrEmpty(file))
        {
            return string.Empty;
        }

        if (file.StartsWith('/') || string.IsNullOrEmpty(dir))
        {
            return SymbolPathRules.CleanSourcePath(file);
        }

        return SymbolPathRules.CleanSourcePath($"{dir.TrimEnd('/')}/{file}");
    }
}
