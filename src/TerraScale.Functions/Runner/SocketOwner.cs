using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TerraScale.Functions.Runner;

internal sealed record FolderState(bool Directory, int Uid, int Permissions);

internal static partial class SocketOwner
{
    private const int AtCurrentDirectory = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxUid = 0x8;
    private const int SocketType = 0xC000;
    private const int DirectoryType = 0x4000;
    private const int TypeMask = 0xF000;
    private const int PermissionMask = 0x1FF;

    public static int EffectiveUid() => (int)GetEffectiveUid();

    public static FolderState? Inspect(string path)
    {
        var buffer = new byte[256];
        if (Statx(AtCurrentDirectory, path, AtSymlinkNoFollow, StatxType | StatxMode | StatxUid, buffer) != 0)
        {
            return null;
        }

        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(28));
        return new FolderState((mode & TypeMask) == DirectoryType, (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20)), mode & PermissionMask);
    }

    public static string? Problem(string path, int expectedUid)
    {
        var buffer = new byte[256];
        if (Statx(AtCurrentDirectory, path, AtSymlinkNoFollow, StatxType | StatxMode | StatxUid, buffer) != 0)
        {
            return $"the functions socket {path} does not exist yet (errno {Marshal.GetLastPInvokeError()})";
        }

        var uid = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20));
        var mode = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(28));
        if ((mode & TypeMask) != SocketType)
        {
            return $"the functions socket path {path} is not a socket";
        }

        return uid == (uint)expectedUid
            ? null
            : $"the functions socket {path} is owned by uid {uid}, not by this server's uid {expectedUid}";
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUid();

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, [Out] byte[] buffer);
}
