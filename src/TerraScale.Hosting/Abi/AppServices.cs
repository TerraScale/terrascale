using System.Text.Json;

namespace TerraScale.Hosting;

public enum AppSecretKind
{
    Text,
    Pkcs12,
    Pem,
}

public sealed record AppSecret(string Name, AppSecretKind Kind, long Version, byte[] Value)
{
    public bool Preview { get; init; }
}
public readonly union AppSecretResult(AppSecret, HostFailure);

public interface IAppSecrets
{
    ValueTask<AppSecretResult> OpenAsync(AppKey key, string name, CancellationToken cancellationToken);
}

public sealed record AppOutboundRequest(
    AppKey Key,
    IReadOnlyList<string> Allow,
    string Method,
    string Url,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    IReadOnlyList<KeyValuePair<string, string>> SecretHeaders,
    string? ClientCertificate,
    ReadOnlyMemory<byte> Body,
    TimeSpan HeaderTimeout);

public readonly union AppOutboundResult(HttpResponseMessage, HostFailure);

public interface IAppOutbound
{
    ValueTask<AppOutboundResult> SendAsync(AppOutboundRequest request, CancellationToken cancellationToken);
}

public sealed record AppRoomMessage(string Room, string Name, JsonElement Data, ReadOnlyMemory<byte> Body, bool Binary = false);

public interface IAppRoomListener
{
    void Receive(AppRoomMessage message);
}

public interface IAppRooms
{
    IDisposable Join(AppKey key, string room, IAppRoomListener listener);

    void Publish(AppKey key, AppRoomMessage message, IAppRoomListener? except = null);
}
