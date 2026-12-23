using System.Runtime.InteropServices;
using System.Text;

namespace TerraScale.Sandbox;

public static partial class Gvisor
{
    private const int FieldBytes = 65;
    private const string OldRelease = "4.4.0";
    private const string ReleaseSuffix = "-gvisor";
    private const string Version = "#1 SMP Sun Jan 10 15:06:54 PST 2016";

    public static bool Detected()
    {
        var buffer = new byte[FieldBytes * 6];
        if (Uname(buffer) != 0)
        {
            return false;
        }

        var release = Field(buffer, 2);
        return (string.Equals(release, OldRelease, StringComparison.Ordinal) || release.EndsWith(ReleaseSuffix, StringComparison.Ordinal))
            && string.Equals(Field(buffer, 3), Version, StringComparison.Ordinal);
    }

    public static string Describe()
    {
        var buffer = new byte[FieldBytes * 6];
        return Uname(buffer) == 0 ? $"{Field(buffer, 0)} {Field(buffer, 2)} {Field(buffer, 3)}" : "uname failed";
    }

    private static string Field(byte[] buffer, int index)
    {
        var span = buffer.AsSpan(index * FieldBytes, FieldBytes);
        var end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }

    [LibraryImport("libc", EntryPoint = "uname", SetLastError = true)]
    private static partial int Uname([Out] byte[] buffer);
}
