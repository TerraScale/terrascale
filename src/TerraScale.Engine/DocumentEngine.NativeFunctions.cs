using System.Runtime.CompilerServices;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    static DocumentEngine() => RuntimeHelpers.RunClassConstructor(typeof(NativeFunctions).TypeHandle);
}
