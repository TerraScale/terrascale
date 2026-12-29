using System.Runtime.InteropServices;

namespace TerraScale.Hosting.Runtime.Wasm.Native;

internal static class WasmtimeConstants
{
    public const string Version = "51.0.2";
    public const byte StrategyAuto = 0;
    public const byte StrategyCranelift = 1;
    public const byte StrategyWinch = 2;

    public const byte OptLevelNone = 0;
    public const byte OptLevelSpeed = 1;
    public const byte OptLevelSpeedAndSize = 2;

    public const byte ProfilingStrategyNone = 0;

    public const byte ExternFunc = 0;
    public const byte ExternGlobal = 1;
    public const byte ExternTable = 2;
    public const byte ExternMemory = 3;
    public const byte ExternSharedMemory = 4;
    public const byte ExternTag = 5;

    public const byte WasmValI32 = 0;
    public const byte WasmValI64 = 1;
    public const byte WasmValF32 = 2;
    public const byte WasmValF64 = 3;

    public const byte WasmExternFunc = 0;
    public const byte WasmExternGlobal = 1;
    public const byte WasmExternTable = 2;
    public const byte WasmExternMemory = 3;
    public const byte WasmExternTag = 4;

    public const byte UpdateDeadlineContinue = 0;
    public const byte UpdateDeadlineYield = 1;
}

internal enum WasmtimeTrapCode : byte
{
    StackOverflow = 0,
    MemoryOutOfBounds = 1,
    HeapMisaligned = 2,
    TableOutOfBounds = 3,
    IndirectCallToNull = 4,
    BadSignature = 5,
    IntegerOverflow = 6,
    IntegerDivisionByZero = 7,
    BadConversionToInteger = 8,
    UnreachableCodeReached = 9,
    Interrupt = 10,
    OutOfFuel = 11,
    AtomicWaitNonSharedMemory = 12,
    NullReference = 13,
    ArrayOutOfBounds = 14,
    AllocationTooLarge = 15,
    CastFailure = 16,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WasmByteVec
{
    public nuint Size;
    public byte* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WasmPtrVec
{
    public nuint Size;
    public nint* Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WasmtimeNativeInstance
{
    public ulong StoreId;
    public nuint Private;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WasmtimeFunc
{
    public ulong StoreId;
    public nint Private;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeTable
{
    [FieldOffset(0)] public ulong StoreId;
    [FieldOffset(8)] public uint Private1;
    [FieldOffset(16)] public uint Private2;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeMemory
{
    [FieldOffset(0)] public ulong StoreId;
    [FieldOffset(8)] public uint Private1;
    [FieldOffset(16)] public uint Private2;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeGlobal
{
    [FieldOffset(0)] public ulong StoreId;
    [FieldOffset(8)] public uint Private1;
    [FieldOffset(12)] public uint Private2;
    [FieldOffset(16)] public uint Private3;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeTag
{
    [FieldOffset(0)] public ulong StoreId;
    [FieldOffset(8)] public uint Private1;
    [FieldOffset(16)] public uint Private2;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WasmtimeExternUnion
{
    [FieldOffset(0)] public WasmtimeFunc Func;
    [FieldOffset(0)] public WasmtimeGlobal Global;
    [FieldOffset(0)] public WasmtimeTable Table;
    [FieldOffset(0)] public WasmtimeMemory Memory;
    [FieldOffset(0)] public nint SharedMemory;
    [FieldOffset(0)] public WasmtimeTag Tag;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
internal struct WasmtimeExtern
{
    [FieldOffset(0)] public byte Kind;
    [FieldOffset(8)] public WasmtimeExternUnion Of;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct WasmtimeValRaw
{
    [FieldOffset(0)] public int I32;
    [FieldOffset(0)] public long I64;
    [FieldOffset(0)] public float F32;
    [FieldOffset(0)] public double F64;
    [FieldOffset(0)] public ulong Lo;
    [FieldOffset(8)] public ulong Hi;
    [FieldOffset(0)] public nint FuncRef;
}
