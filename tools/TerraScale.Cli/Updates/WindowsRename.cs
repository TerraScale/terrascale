using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Cli.Updates;

[SupportedOSPlatform("windows")]
internal static partial class WindowsRename
{
    private const uint DeleteAccess = 0x10000;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const int ReplaceIfExists = 1;
    private const int PosixSemantics = 2;

    internal static unsafe void Replace(string source, string destination)
    {
        using var file = CreateFile(source, DeleteAccess, FileShare.ReadWrite | FileShare.Delete, 0, OpenExisting, 0, 0);
        if (file.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        var bytes = MemoryMarshal.AsBytes(destination.AsSpan());
        var info = new byte[20 + bytes.Length + 2];
        BitConverter.TryWriteBytes(info, ReplaceIfExists | PosixSemantics);
        BitConverter.TryWriteBytes(info.AsSpan(16), bytes.Length);
        bytes.CopyTo(info.AsSpan(20));
        fixed (byte* buffer = info)
        {
            if (!SetFileInformationByHandle(file, FileRenameInfoEx, buffer, (uint)info.Length))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int type, byte* info, uint size);
}
