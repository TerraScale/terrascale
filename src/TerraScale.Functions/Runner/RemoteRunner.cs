using System.Threading.Channels;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public sealed class RemoteRunner
{
    private readonly Channel<Frame> inbox = Channel.CreateUnbounded<Frame>(new UnboundedChannelOptions { SingleReader = true });
    private readonly LauncherLink link;
    private readonly LinkedList<string> loaded = new();
    private readonly Lock gate = new();

    internal RemoteRunner(LauncherLink link, uint id, string projectId, FunctionLanguage language)
    {
        this.link = link;
        Id = id;
        ProjectId = projectId;
        Language = language;
    }

    public uint Id { get; }

    public string ProjectId { get; }

    public FunctionLanguage Language { get; }

    public bool Lost { get; private set; }

    public string? LostReason { get; private set; }

    public bool Holds(string sha256)
    {
        lock (gate)
        {
            return loaded.Contains(sha256);
        }
    }

    public void MarkLoaded(string sha256, int capacity)
    {
        lock (gate)
        {
            _ = loaded.Remove(sha256);
            _ = loaded.AddFirst(sha256);
            while (loaded.Count > capacity)
            {
                loaded.RemoveLast();
            }
        }
    }

    public void Forget(string sha256)
    {
        lock (gate)
        {
            _ = loaded.Remove(sha256);
        }
    }

    public ValueTask<bool> SendAsync(Frame frame, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Lost ? ValueTask.FromResult(false) : link.SendAsync(frame.WithRunner(Id), cancellationToken);
    }

    public ValueTask<Frame> ReceiveAsync(CancellationToken cancellationToken) => inbox.Reader.ReadAsync(cancellationToken);

    public void Drain()
    {
        while (inbox.Reader.TryRead(out _))
        {
        }
    }

    public void Retire()
    {
        Lost = true;
        LostReason = "retiring";
    }

    public void Stop() => _ = link.SendAsync(Frame.Create(FrameKind.Stop, Id, 0, new StopMessage("stopped by the server")), CancellationToken.None).AsTask();

    internal void Deliver(Frame frame)
    {
        if (frame.Kind == FrameKind.Exited)
        {
            Lost = true;
            LostReason ??= frame.Read<ExitedMessage>() is FrameHeaderValue<ExitedMessage> exited ? exited.Value.Reason : "exited";
        }
        else if (frame.Kind == FrameKind.Retiring)
        {
            Lost = true;
            LostReason = "retiring";
        }

        _ = inbox.Writer.TryWrite(frame);
    }
}
