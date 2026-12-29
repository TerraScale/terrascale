using System.Text;

namespace TerraScale.Cli.Apps;

internal sealed record WasmStripOutput(
    string StrippedPath,
    string? SymbolPath,
    long OriginalBytes,
    long StrippedBytes,
    long SymbolBytes,
    long? CodeBaseOffset);

internal static class AppWasmSymbols
{
    private const string CodeBaseSectionName = "terrascale:code_base";

    private static readonly HashSet<string> KeptDebugSections = new(StringComparer.Ordinal)
    {
        "name",
        ".debug_abbrev",
        ".debug_info",
        ".debug_line",
        ".debug_line_str",
        ".debug_str",
        ".debug_str_offsets",
        ".debug_ranges",
        ".debug_rnglists",
        ".debug_aranges",
    };

    private static readonly HashSet<string> StrippedDebugSections = new(StringComparer.Ordinal)
    {
        "name",
        "sourceMappingURL",
        ".debug_abbrev",
        ".debug_info",
        ".debug_line",
        ".debug_line_str",
        ".debug_str",
        ".debug_str_offsets",
        ".debug_ranges",
        ".debug_rnglists",
        ".debug_aranges",
        ".debug_pubnames",
        ".debug_pubtypes",
        ".debug_loc",
        ".debug_loclists",
        ".debug_macinfo",
        ".debug_macro",
    };

    private static readonly byte[] WasmMagic = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    internal static WasmStripOutput? ExtractAndStrip(string wasmPath, string outputDir)
    {
        var input = File.ReadAllBytes(wasmPath);
        if (input.Length < 8 || !input.AsSpan(0, 8).SequenceEqual(WasmMagic))
        {
            return null;
        }

        Directory.CreateDirectory(outputDir);
        using var strippedStream = new MemoryStream(input.Length);
        using var symbolStream = new MemoryStream();
        strippedStream.Write(WasmMagic);
        symbolStream.Write(WasmMagic);

        long? codeBaseOffset = null;
        var hasSymbols = false;
        var strippedAny = false;
        var pos = 8;

        while (pos < input.Length)
        {
            var sectionStart = pos;
            var sectionId = input[pos++];
            if (!TryReadUleb128(input, ref pos, out var sectionSize) || sectionSize > (ulong)(input.Length - pos))
            {
                return null;
            }

            var payloadStart = pos;
            var payloadEnd = pos + (int)sectionSize;

            if (sectionId == 10 && codeBaseOffset is null)
            {
                codeBaseOffset = payloadStart;
            }

            if (sectionId == 0)
            {
                var namePos = payloadStart;
                if (!TryReadUleb128(input, ref namePos, out var nameLen) || nameLen > (ulong)(payloadEnd - namePos))
                {
                    return null;
                }

                var name = Encoding.UTF8.GetString(input, namePos, (int)nameLen);
                if (KeptDebugSections.Contains(name))
                {
                    hasSymbols = true;
                    symbolStream.Write(input, sectionStart, payloadEnd - sectionStart);
                }

                if (StrippedDebugSections.Contains(name))
                {
                    strippedAny = true;
                    pos = payloadEnd;
                    continue;
                }
            }

            strippedStream.Write(input, sectionStart, payloadEnd - sectionStart);
            pos = payloadEnd;
        }

        if (!strippedAny)
        {
            return new WasmStripOutput(wasmPath, null, input.Length, input.Length, 0, codeBaseOffset);
        }

        var fileName = Path.GetFileNameWithoutExtension(wasmPath);
        var strippedPath = Path.Combine(outputDir, $"{fileName}.stripped.wasm");
        File.WriteAllBytes(strippedPath, strippedStream.ToArray());

        string? symbolPath = null;
        long symbolBytes = 0;
        if (hasSymbols)
        {
            using var finalSym = new MemoryStream((int)symbolStream.Length + 32);
            finalSym.Write(WasmMagic);
            if (codeBaseOffset is { } cb)
            {
                WriteCustomSection(finalSym, CodeBaseSectionName, EncodeUleb128((ulong)cb));
            }

            var existing = symbolStream.ToArray();
            finalSym.Write(existing, 8, existing.Length - 8);
            var symData = finalSym.ToArray();
            symbolPath = Path.Combine(outputDir, $"{fileName}.wasm.sym");
            File.WriteAllBytes(symbolPath, symData);
            symbolBytes = symData.Length;
        }

        return new WasmStripOutput(strippedPath, symbolPath, input.Length, strippedStream.Length, symbolBytes, codeBaseOffset);
    }

    private static void WriteCustomSection(Stream target, string name, byte[] payload)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var nameLen = EncodeUleb128((ulong)nameBytes.Length);
        var totalSize = EncodeUleb128((ulong)(nameLen.Length + nameBytes.Length + payload.Length));
        target.WriteByte(0);
        target.Write(totalSize);
        target.Write(nameLen);
        target.Write(nameBytes);
        target.Write(payload);
    }

    private static byte[] EncodeUleb128(ulong value)
    {
        var bytes = new List<byte>(10);
        do
        {
            var b = (byte)(value & 0x7f);
            value >>= 7;
            if (value != 0)
            {
                b |= 0x80;
            }

            bytes.Add(b);
        }
        while (value != 0);
        return bytes.ToArray();
    }

    private static bool TryReadUleb128(byte[] data, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length && shift <= 63)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }
}
