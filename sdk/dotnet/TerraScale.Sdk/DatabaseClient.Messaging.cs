namespace TerraScale.Sdk;

public sealed partial class DatabaseClient
{
    private readonly Lock _channelsGate = new();
    private ChannelSocket? _sharedChannels;

    public NativeQueueClient Queue(string name) => new(this, name);

    public Task<ListQueuesOutcome> ListQueuesAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<QueueListResponse, ListQueuesOutcome>(
            $"{Path}/queues",
            SdkWireJsonContext.Default.QueueListResponse,
            static list => list,
            cancellationToken);

    public ChannelClient Channel(string name) => new(this, name);

    public Task<ListChannelsOutcome> ListChannelsAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<ChannelListResponse, ListChannelsOutcome>(
            $"{Path}/channels",
            SdkWireJsonContext.Default.ChannelListResponse,
            static list => list,
            cancellationToken);

    public ChannelSocket Realtime(ChannelSocketOptions? options = null) => new(Transport, $"{Path}/channels/socket", options);

    internal ChannelSocket SharedChannels
    {
        get
        {
            lock (_channelsGate)
            {
                if (_sharedChannels is null || _sharedChannels.IsClosed)
                {
                    _sharedChannels = Realtime();
                }
                return _sharedChannels;
            }
        }
    }
}
