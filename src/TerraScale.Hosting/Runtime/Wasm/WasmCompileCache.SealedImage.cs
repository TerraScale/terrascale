using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TerraScale.Hosting;

public sealed partial class WasmCompileCache
{
    private sealed unsafe partial class SealedImage : IDisposable
    {
        private const uint CloseOnExec = 1;
        private const uint AllowSealing = 2;
        private const int AddSeals = 1033;
        private const int SealWriteGrowShrinkAndSeal = 15;
        private const int ReadOnly = 1;
        private const int MapPrivate = 2;

        private readonly SafeFileHandle handle;
        private readonly nuint length;

        private SealedImage(SafeFileHandle handle, nint mapping, nuint length)
        {
            this.handle = handle;
            this.length = length;
            Data = (byte*)mapping;
            Path = "/proc/self/fd/" + handle.DangerousGetHandle().ToString(CultureInfo.InvariantCulture);
        }

        public byte* Data { get; }

        public string Path { get; }

        public static SealedImage? TryCreate(SafeFileHandle source, int length)
        {
            SafeFileHandle? file = null;
            try
            {
                var fd = Create("terrascale-wasm", CloseOnExec | AllowSealing);
                if (fd < 0)
                {
                    return null;
                }

                file = new SafeFileHandle(fd, ownsHandle: true);
                long offset = HeaderLength;
                var size = (nuint)length;
                if (SendFile(file, source, ref offset, size) != length
                    || Control(file, AddSeals, SealWriteGrowShrinkAndSeal) != 0
                    || RandomAccess.GetLength(file) != length)
                {
                    return null;
                }

                var mapping = Map(0, size, ReadOnly, MapPrivate, file, 0);
                if (mapping == -1)
                {
                    return null;
                }

                var image = new SealedImage(file, mapping, size);
                file = null;
                return image;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
            finally
            {
                file?.Dispose();
            }
        }

        public void Dispose()
        {
            _ = Unmap((nint)Data, length);
            handle.Dispose();
        }

        [LibraryImport("libc", EntryPoint = "memfd_create", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int Create(string name, uint flags);

        [LibraryImport("libc", EntryPoint = "sendfile")]
        private static partial nint SendFile(SafeFileHandle destination, SafeFileHandle source, ref long offset, nuint size);

        [LibraryImport("libc", EntryPoint = "fcntl")]
        private static partial int Control(SafeFileHandle file, int command, int flags);

        [LibraryImport("libc", EntryPoint = "mmap")]
        private static partial nint Map(nint address, nuint size, int protection, int flags, SafeFileHandle file, long offset);

        [LibraryImport("libc", EntryPoint = "munmap")]
        private static partial int Unmap(nint address, nuint size);
    }
}
