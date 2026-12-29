using System.Buffers.Binary;
using System.Text;

namespace TerraScale.Cli.Apps;

internal sealed record WasmDebugStats(long TotalBytes, long DebugBytes, bool HasGoBuildId)
{
    internal double DebugRatio => TotalBytes > 0 ? (double)DebugBytes / TotalBytes : 0;
}

internal static class AppWasmInspect
{
    private const long MinDebugBytes = 128 * 1024;
    private const double MinDebugRatio = 0.20;
    private static int warned;

    internal static void SuggestStripIfNeeded(string wasmPath, string? buildCommand, bool json)
    {
        if (json)
        {
            return;
        }

        var isGoBuild = buildCommand is not null
            && buildCommand.Contains("go build", StringComparison.OrdinalIgnoreCase)
            && !buildCommand.Contains("tinygo build", StringComparison.OrdinalIgnoreCase);

        if (isGoBuild && buildCommand!.Contains("-ldflags", StringComparison.OrdinalIgnoreCase) && buildCommand.Contains("-s", StringComparison.Ordinal) && buildCommand.Contains("-w", StringComparison.Ordinal))
        {
            return;
        }

        var stats = InspectDebugSections(wasmPath);
        if (stats is null || (!isGoBuild && !stats.HasGoBuildId))
        {
            return;
        }

        if (stats.DebugBytes < MinDebugBytes && stats.DebugRatio < MinDebugRatio)
        {
            return;
        }

        if (Interlocked.Exchange(ref warned, 1) != 0)
        {
            return;
        }

        var pct = (int)Math.Round(stats.DebugRatio * 100);
        Console.Error.WriteLine(
            AppAnsi.Yellow($"tip: debug sections are {AppCliOutput.FormatBytes(stats.DebugBytes)} ({pct}% of {AppCliOutput.FormatBytes(stats.TotalBytes)}). Add -ldflags=\"-s -w\" to your Go build to shrink the module.", error: true));
    }

    internal static WasmDebugStats? InspectDebugSections(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: false);
            var total = stream.Length;
            if (total < 8)
            {
                return null;
            }

            Span<byte> header = stackalloc byte[8];
            if (stream.Read(header) != 8)
            {
                return null;
            }

            if (header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6d)
            {
                return null;
            }

            long debugBytes = 0;
            var hasGoBuildId = false;
            var nameBuffer = new byte[256];

            while (stream.Position < total)
            {
                var sectionId = stream.ReadByte();
                if (sectionId < 0)
                {
                    break;
                }

                if (!TryReadUleb128(stream, out var sectionSize))
                {
                    break;
                }

                var payloadStart = stream.Position;
                if (sectionSize > (ulong)(total - payloadStart))
                {
                    break;
                }

                if (sectionId == 0)
                {
                    if (TryReadUleb128(stream, out var nameLen) && nameLen > 0 && nameLen <= (ulong)nameBuffer.Length)
                    {
                        var read = stream.Read(nameBuffer, 0, (int)nameLen);
                        if (read == (int)nameLen)
                        {
                            var name = Encoding.UTF8.GetString(nameBuffer, 0, read);
                            if (name.StartsWith(".debug_", StringComparison.Ordinal)
                                || name is "name" or "sourceMappingURL"
                                || name.StartsWith("debug", StringComparison.Ordinal))
                            {
                                debugBytes += (long)sectionSize;
                            }

                            if (name == "go:buildid" || name.StartsWith("go.", StringComparison.Ordinal))
                            {
                                hasGoBuildId = true;
                            }
                        }
                    }
                }

                var nextPos = payloadStart + (long)sectionSize;
                if (nextPos > total)
                {
                    break;
                }

                stream.Position = nextPos;
            }

            _ = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            return new WasmDebugStats(total, debugBytes, hasGoBuildId);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool TryReadUleb128(Stream stream, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (shift <= 63)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                return false;
            }

            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }
}
