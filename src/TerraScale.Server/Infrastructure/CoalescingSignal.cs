using System.Threading.Channels;

namespace TerraScale.Server.Infrastructure;

internal readonly struct CoalescingSignal(bool singleReader)
{
    private readonly Channel<bool> _pending = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = singleReader });

    public bool IsPending => _pending.Reader.TryPeek(out _);

    public void Set() => _pending.Writer.TryWrite(true);

    public ValueTask<bool> WaitForSignalAsync(CancellationToken cancellationToken) =>
        _pending.Reader.WaitToReadAsync(cancellationToken);

    public ValueTask<bool> ConsumeAsync(CancellationToken cancellationToken) =>
        _pending.Reader.ReadAsync(cancellationToken);

    public bool TryConsume() => _pending.Reader.TryRead(out _);

    public void Drain()
    {
        while (TryConsume())
        {
        }
    }

    public void Complete() => _pending.Writer.TryComplete();
}
