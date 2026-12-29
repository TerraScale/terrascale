using Extism.Sdk;

namespace TerraScale.Hosting;

public sealed class ExtismModule : IAppModule
{
    private readonly Lock gate = new();
    private readonly CompiledPlugin compiled;
    private readonly HostFunction[] functions;
    private int activeRefs = 1;
    private bool moduleDisposed;

    internal ExtismModule(CompiledPlugin compiled, HostFunction[] functions)
    {
        this.compiled = compiled;
        this.functions = functions;
    }

    public IAppInstance CreateInstance()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(moduleDisposed, this);
            activeRefs++;
        }

        try
        {
            var plugin = compiled.Instantiate();
            return new ExtismInstance(this, plugin);
        }
        catch
        {
            ReleaseReference();
            throw;
        }
    }

    internal void ReleaseInstance() => ReleaseReference();

    public void Dispose()
    {
        bool shouldRelease;
        lock (gate)
        {
            if (moduleDisposed)
            {
                return;
            }

            moduleDisposed = true;
            shouldRelease = true;
        }

        if (shouldRelease)
        {
            ReleaseReference();
        }
    }

    private void ReleaseReference()
    {
        bool disposeNative;
        lock (gate)
        {
            activeRefs--;
            disposeNative = activeRefs == 0;
        }

        if (disposeNative)
        {
            compiled.Dispose();
            foreach (var function in functions)
            {
                function.Dispose();
            }
        }
    }
}
