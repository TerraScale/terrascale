using System.Runtime.InteropServices;

namespace TerraScale.Engine.Storage;

internal static partial class NativeAllocator
{
    private static int _missing;

    public static void ReturnFreeMemory()
    {
        if (Volatile.Read(ref _missing) != 0 || !OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            _ = Trim(0);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            Volatile.Write(ref _missing, 1);
        }
    }

    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int Trim(nuint pad);
}
