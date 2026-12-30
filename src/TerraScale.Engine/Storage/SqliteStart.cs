using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal static class SqliteStart
{
    private const int CountMemoryUse = 9;

    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "The setting has to be made before the first connection of the process.")]
    internal static void StopCountingMemoryUse()
    {
        Batteries_V2.Init();
        _ = raw.sqlite3_config(CountMemoryUse, 0);
    }
}
