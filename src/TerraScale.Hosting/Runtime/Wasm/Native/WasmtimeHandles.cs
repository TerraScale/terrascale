using Microsoft.Win32.SafeHandles;

namespace TerraScale.Hosting.Runtime.Wasm.Native;

internal sealed class WasmtimeEngineHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public WasmtimeEngineHandle() : base(ownsHandle: true)
    {
    }

    internal WasmtimeEngineHandle(nint handle) : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.EngineDelete(handle);
        return true;
    }
}

internal sealed class WasmtimeLinkerHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public WasmtimeLinkerHandle() : base(ownsHandle: true)
    {
    }

    internal WasmtimeLinkerHandle(nint handle) : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.LinkerDelete(handle);
        return true;
    }
}

internal sealed class WasmtimeModuleHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public WasmtimeModuleHandle() : base(ownsHandle: true)
    {
    }

    internal WasmtimeModuleHandle(nint handle) : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.ModuleDelete(handle);
        return true;
    }
}

internal sealed class WasmtimeInstancePreHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public WasmtimeInstancePreHandle() : base(ownsHandle: true)
    {
    }

    internal WasmtimeInstancePreHandle(nint handle) : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.InstancePreDelete(handle);
        return true;
    }
}

internal sealed class WasmtimeStoreHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public WasmtimeStoreHandle() : base(ownsHandle: true)
    {
    }

    internal WasmtimeStoreHandle(nint handle) : base(ownsHandle: true)
    {
        SetHandle(handle);
    }

    protected override bool ReleaseHandle()
    {
        WasmtimeNative.StoreDelete(handle);
        return true;
    }
}
