using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeerUnreachable(string PeerNode, string Reason);

public readonly record struct PeerRejected(string PeerNode, int StatusCode, string Reason);

public readonly record struct SnapshotDownloaded(string FilePath, long SizeBytes);

public readonly union PushOpsOutcome(ReplicationPushResponse, PeerUnreachable, PeerRejected);

public readonly union PullOpsOutcome(ReplicationPullResponse, PeerUnreachable, PeerRejected);

public readonly union PeerStatusOutcome(ReplicationStatusResponse, PeerUnreachable, PeerRejected);

public readonly union SnapshotDownloadOutcome(SnapshotDownloaded, PeerUnreachable, PeerRejected);

public readonly union BlobDownloadOutcome(BlobWritten, BlobNotFound, BlobInvalidKey, BlobIoFailure, PeerUnreachable, PeerRejected);

public sealed class PeerHttpClient : IDisposable
{
    private const string TimeoutReason = "Request timed out.";

    private readonly HttpClient _http;
    private readonly ReplicationConfig _config;
    private readonly FileBlobStore _blobs;

    public PeerHttpClient(ReplicationConfig config, FileBlobStore blobs)
    {
        _config = config;
        _blobs = blobs;
        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    public async ValueTask<PushOpsOutcome> PushOpsAsync(
        PeerDescriptor peer,
        ReplicationPushRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            using var message = CreateRequest(HttpMethod.Post, peer, "internal/replication/push");
            message.Content = JsonContent.Create(request, ReplicationJsonContext.Default.ReplicationPushRequest);
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response);
            }

            var body = await response.Content.ReadFromJsonAsync(ReplicationJsonContext.Default.ReplicationPushResponse, cancellationToken);
            return body is null ? EmptyBody(peer, response) : body;
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public async ValueTask<PullOpsOutcome> PullOpsAsync(
        PeerDescriptor peer,
        string databaseKey,
        long since,
        int limit,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = string.Create(
                CultureInfo.InvariantCulture,
                $"internal/replication/pull?db={Uri.EscapeDataString(databaseKey)}&since={since}&limit={limit}");
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response);
            }

            var body = await response.Content.ReadFromJsonAsync(ReplicationJsonContext.Default.ReplicationPullResponse, cancellationToken);
            return body is null ? EmptyBody(peer, response) : body;
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public async ValueTask<PeerStatusOutcome> GetStatusAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        try
        {
            using var message = CreateRequest(HttpMethod.Get, peer, "internal/replication/status");
            using var response = await _http.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response);
            }

            var body = await response.Content.ReadFromJsonAsync(ReplicationJsonContext.Default.ReplicationStatusResponse, cancellationToken);
            return body is null ? EmptyBody(peer, response) : body;
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public async ValueTask<SnapshotDownloadOutcome> DownloadSnapshotAsync(
        PeerDescriptor peer,
        string databaseKey,
        string destinationFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            using var message = CreateRequest(HttpMethod.Get, peer, $"internal/replication/snapshot/{Uri.EscapeDataString(databaseKey)}");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response);
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = new FileStream(
                destinationFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous);
            await source.CopyToAsync(target, cancellationToken);
            await target.FlushAsync(cancellationToken);
            return new SnapshotDownloaded(destinationFilePath, target.Length);
        }
        catch (HttpRequestException ex)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, TimeoutReason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public async ValueTask<BlobDownloadOutcome> DownloadBlobAsync(
        PeerDescriptor peer,
        string projectId,
        string bucket,
        string key,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = $"internal/replication/blobs/{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(bucket)}/{EscapeKey(key)}";
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new BlobNotFound(key);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response);
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            var written = await _blobs.WriteAsync(projectId, bucket, key, source, cancellationToken);
            return written switch
            {
                BlobWritten ok => ok,
                BlobInvalidKey invalid => invalid,
                BlobIoFailure io => io,
            };
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message);
        }
    }

    public static void DiscardFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }

    public void Dispose() => _http.Dispose();

    private HttpRequestMessage CreateRequest(HttpMethod method, PeerDescriptor peer, string relativePath)
    {
        var message = new HttpRequestMessage(method, new Uri($"{peer.Url}/{relativePath}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _config.PeerSecretValue);
        return message;
    }

    private static PeerRejected Rejected(PeerDescriptor peer, HttpResponseMessage response) =>
        new(peer.Node, (int)response.StatusCode, response.ReasonPhrase is { Length: > 0 } reason ? reason : response.StatusCode.ToString());

    private static PeerRejected EmptyBody(PeerDescriptor peer, HttpResponseMessage response) =>
        new(peer.Node, (int)response.StatusCode, "Empty response body.");

    private static string EscapeKey(string key)
    {
        var segments = key.Replace('\\', '/').TrimStart('/').Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        return string.Join('/', segments);
    }
}
