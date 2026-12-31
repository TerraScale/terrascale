namespace TerraScale;

public sealed partial class DatabaseClient
{
    private readonly Lock _channelsGate = new();
    private ChannelSocket? _sharedChannels;

    public NativeQueueClient Queue(string name) => new(this, name, Transport.AutoBatch);

    public NativeQueueClient Queue(string name, bool autoBatch) => new(this, name, autoBatch);

    public TopicClient Topic(string name) => new(Transport, Path, name);

    public Task<ListTopicsOutcome> ListTopicsAsync(CancellationToken cancellationToken = default) =>
        Transport.GetAsync<TopicList, ListTopicsOutcome>($"{Path}/topics", SdkWireJsonContext.Default.TopicList, static topics => topics, cancellationToken);

    public Task<DownloadObjectOutcome> ExportQueuesAsync(CancellationToken cancellationToken = default) =>
        Transport.SendStreamAsync<DownloadObjectOutcome>(
            HttpMethod.Get, $"{Path}/export/queues", CollectionClient.NdjsonMediaType, [],
            static (response, stream) => new DownloadedObject(response, stream, "queues.ndjson"), cancellationToken);

    public Task<ImportQueuesOutcome> ImportQueuesAsync(ReadOnlyMemory<byte> ndjson, CancellationToken cancellationToken = default)
    {
        var content = new ReadOnlyMemoryContent(ndjson);
        content.Headers.ContentType = new("application/x-ndjson");
        return Transport.SendJsonAsync<QueueImportResult, ImportQueuesOutcome>(
            HttpMethod.Post, $"{Path}/queues/import", content, SdkWireJsonContext.Default.QueueImportResult, static result => result, cancellationToken);
    }

    public Task<ListQueuesOutcome> ListQueuesAsync(QueueListOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Limit is < 1 or > 100)
        {
            return Task.FromResult<ListQueuesOutcome>(MessagingNames.Invalid("Limit must be from 1 to 100."));
        }
        var path = $"{Path}/queues";
        var sep = '?';
        if (options?.Limit is { } limit)
        {
            path = $"{path}{sep}limit={limit}";
            sep = '&';
        }
        if (!string.IsNullOrEmpty(options?.Cursor))
        {
            path = $"{path}{sep}cursor={Uri.EscapeDataString(options.Cursor)}";
        }
        return Transport.GetAsync<QueueListResponse, ListQueuesOutcome>(
            path,
            SdkWireJsonContext.Default.QueueListResponse,
            static list => list,
            cancellationToken);
    }

    public Task<ListQueuesOutcome> ListQueuesAsync(CancellationToken cancellationToken) =>
        ListQueuesAsync(null, cancellationToken);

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
