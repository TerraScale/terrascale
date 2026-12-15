using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Sdk;

public sealed class ChannelClient
{
    public const int MaxFrameBytes = 64 * 1024;

    private readonly DatabaseClient _database;
    private readonly string _path;
    private readonly ApiFailure? _invalidName;

    internal ChannelClient(DatabaseClient database, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _database = database;
        Name = name;
        _invalidName = MessagingNames.Validate("channel", name);
        _path = $"{database.Path}/channels/{SdkPath.Segment(name)}";
    }

    public string Name { get; }

    public Task<BroadcastChannelOutcome> BroadcastAsync(string eventName, JsonElement data, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalidName)
        {
            return Task.FromResult<BroadcastChannelOutcome>(invalidName);
        }
        if (string.IsNullOrEmpty(eventName))
        {
            return Task.FromResult<BroadcastChannelOutcome>(MessagingNames.Invalid("Channel event name must not be empty."));
        }
        return _database.Transport.SendBodyAsync<ChannelBroadcastWire, ChannelPublished, BroadcastChannelOutcome>(
            HttpMethod.Post,
            $"{_path}/broadcast",
            new ChannelBroadcastWire(eventName, data.ValueKind == JsonValueKind.Undefined ? ChannelSocket.NullElement : data),
            SdkWireJsonContext.Default.ChannelBroadcastWire,
            SdkWireJsonContext.Default.ChannelPublished,
            static published => published,
            cancellationToken);
    }

    public Task<BroadcastChannelOutcome> BroadcastAsync<T>(string eventName, T data, CancellationToken cancellationToken = default) =>
        BroadcastAsync(eventName, JsonSerializer.SerializeToElement(data, TerraScaleCodecRegistry.ResolveWithCodec<T>(_database.Transport.UserJsonOptions).TypeInfo), cancellationToken);

    public Task<BroadcastChannelOutcome> BroadcastAsync<T>(string eventName, T data, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        return BroadcastAsync(eventName, JsonSerializer.SerializeToElement(data, typeInfo), cancellationToken);
    }

    public ChannelSubscription Subscribe() => _database.SharedChannels.Subscribe(Name);
}
