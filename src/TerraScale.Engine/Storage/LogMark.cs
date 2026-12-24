using System.Buffers.Binary;

namespace TerraScale.Engine.Storage;

internal static class LogMark
{
    private const int HeaderBytes = 32;
    private const int FrameHeaderBytes = 24;
    private const int PageSizeOffset = 8;

    public static byte[]? Read(string databasePath)
    {
        try
        {
            using var log = File.OpenHandle($"{databasePath}-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var mark = new byte[HeaderBytes + FrameHeaderBytes];
            if (RandomAccess.Read(log, mark.AsSpan(0, HeaderBytes), 0) != HeaderBytes)
            {
                return null;
            }

            var pageSize = BinaryPrimitives.ReadUInt32BigEndian(mark.AsSpan(PageSizeOffset));
            RandomAccess.Read(log, mark.AsSpan(HeaderBytes), HeaderBytes + FrameHeaderBytes + pageSize);
            return mark;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool SameLog(byte[]? left, byte[]? right) =>
        left is not null && right is not null && left.AsSpan(0, HeaderBytes).SequenceEqual(right.AsSpan(0, HeaderBytes));
}
