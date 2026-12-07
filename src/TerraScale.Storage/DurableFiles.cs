using System.Globalization;
using System.Runtime.InteropServices;

namespace TerraScale.Storage;

internal static partial class DurableFiles
{
    private const int LinuxReadOnlyCloseOnExec = 0x80000;

    public static void CreateDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            return;
        }

        var created = new List<string>();
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        while (!Directory.Exists(current))
        {
            created.Add(current);
            current = Path.GetDirectoryName(current) ?? throw new IOException($"Directory '{directory}' has no existing ancestor.");
        }

        Directory.CreateDirectory(directory);
        SyncDirectory(current);
        for (var i = created.Count - 1; i > 0; i--)
        {
            SyncDirectory(created[i]);
        }
    }

    public static void Commit(string stagingPath, string finalPath)
    {
        File.Move(stagingPath, finalPath, overwrite: true);
        SyncDirectory(Path.GetDirectoryName(finalPath) ?? throw new IOException($"Path '{finalPath}' has no parent directory."));
    }

    public static void SyncDirectory(string directory)
    {
        int flags;
        if (OperatingSystem.IsLinux())
        {
            flags = LinuxReadOnlyCloseOnExec;
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD())
        {
            flags = 0;
        }
        else
        {
            return;
        }

        var fd = Open(directory, flags);
        if (fd < 0)
        {
            throw new IOException($"Cannot open directory '{directory}' to sync it (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            if (Fsync(fd) != 0)
            {
                throw new IOException($"Cannot sync directory '{directory}' (errno {Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture)}).");
            }
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
