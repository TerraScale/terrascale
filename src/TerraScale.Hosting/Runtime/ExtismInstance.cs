using Extism.Sdk;

namespace TerraScale.Hosting;

public sealed class ExtismInstance : IAppInstance
{
    private readonly Lock gate = new();
    private readonly ExtismModule owner;
    private readonly Plugin plugin;
    private readonly CancellationTokenSource interruptCts = new();
    private bool inFlight;
    private bool interrupted;
    private bool disposeRequested;
    private bool disposed;

    internal ExtismInstance(ExtismModule owner, Plugin plugin)
    {
        this.owner = owner;
        this.plugin = plugin;
    }

    public bool HasExport(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        lock (gate)
        {
            if (disposeRequested || disposed || inFlight)
            {
                return false;
            }

            return plugin.FunctionExists(name);
        }
    }

    public GuestResult Invoke(string exportName, ReadOnlySpan<byte> frame, AppInvocation invocation, CancellationToken hostCalls)
    {
        ArgumentException.ThrowIfNullOrEmpty(exportName);
        ArgumentNullException.ThrowIfNull(invocation);

        CancellationToken interruptToken;
        lock (gate)
        {
            if (disposeRequested || disposed)
            {
                return new GuestFailure(GuestFault.Cancelled, "The application instance was disposed.");
            }

            if (interrupted)
            {
                return new GuestFailure(GuestFault.Cancelled, "The application call was interrupted.");
            }

            if (inFlight)
            {
                return new GuestFailure(GuestFault.Trap, "The application instance is already executing a call.");
            }

            inFlight = true;
            interruptToken = interruptCts.Token;
        }

        try
        {
            var context = new ExtismCallContext(invocation, hostCalls);
            ReadOnlySpan<byte> output = plugin.CallWithHostContext(exportName, frame, context, interruptToken);
            if (output.Length == 0)
            {
                return new GuestFailure(GuestFault.Malformed, "The application returned an empty response.");
            }

            return new GuestOutput(output.ToArray());
        }
        catch (OperationCanceledException)
        {
            return new GuestFailure(GuestFault.Cancelled, "The application call was cancelled.");
        }
        catch (ExtismException ex)
        {
            return ExtismFaults.Classify(ex.Message, WasInterrupted());
        }
        catch (Exception ex)
        {
            return new GuestFailure(GuestFault.Trap, ExtismFaults.Truncate(ex.Message));
        }
        finally
        {
            bool shouldDisposeNow;
            lock (gate)
            {
                inFlight = false;
                shouldDisposeNow = disposeRequested && !disposed;
                if (shouldDisposeNow)
                {
                    disposed = true;
                }
            }

            if (shouldDisposeNow)
            {
                DisposeNative();
            }
        }
    }

    public void Interrupt()
    {
        CancellationTokenSource? toCancel = null;
        lock (gate)
        {
            if (disposed || interrupted)
            {
                return;
            }

            interrupted = true;
            if (!disposeRequested || inFlight)
            {
                toCancel = interruptCts;
            }
        }

        if (toCancel is not null)
        {
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void Dispose()
    {
        bool shouldDisposeNow;
        lock (gate)
        {
            if (disposeRequested || disposed)
            {
                return;
            }

            disposeRequested = true;
            if (inFlight)
            {
                shouldDisposeNow = false;
            }
            else
            {
                disposed = true;
                shouldDisposeNow = true;
            }
        }

        if (shouldDisposeNow)
        {
            DisposeNative();
        }
    }

    private bool WasInterrupted()
    {
        lock (gate)
        {
            return interrupted;
        }
    }

    private void DisposeNative()
    {
        plugin.Dispose();
        interruptCts.Dispose();
        owner.ReleaseInstance();
    }
}
