using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;
using ZstdSharp;

namespace TerraScale.Server.Features.Replication;

public readonly record struct PeerUnreachable(string PeerNode, string Reason, long StartedAt);

public readonly record struct PeerRejected(string PeerNode, int StatusCode, string Reason, long StartedAt);

public readonly record struct SnapshotDownloaded(string FilePath, long SizeBytes);

public readonly union PushOpsOutcome(ReplicationPushResponse, PeerUnreachable, PeerRejected);

public readonly union PullOpsOutcome(ReplicationPullResponse, PeerUnreachable, PeerRejected);

public readonly record struct PeerRouteMissing(string PeerNode);

public readonly union FileOpLogPullOutcome(FileOpLogPageResponse, PeerRouteMissing, PeerUnreachable, PeerRejected);

public readonly union FileSnapshotPullOutcome(FileSnapshotPageResponse, PeerRouteMissing, PeerUnreachable, PeerRejected);

public readonly union PeerStatusOutcome(ReplicationStatusResponse, PeerUnreachable, PeerRejected);

public readonly union PeerChangeIndexOutcome(ChangeIndexPage, PeerUnreachable, PeerRejected);

public readonly union SnapshotDownloadOutcome(SnapshotDownloaded, PeerUnreachable, PeerRejected);

public readonly record struct BlobDownloaded(string TempPath, long SizeBytes, string Sha256);

public readonly record struct PeerBlobNotFound(string Key);

public readonly record struct PeerBlobIoFailure(string Message);

public readonly union BlobDownloadOutcome(BlobDownloaded, PeerBlobNotFound, PeerBlobIoFailure, PeerUnreachable, PeerRejected);

public readonly union PeerDecodeOutcome(DecodedPayload, PeerRejected);

public sealed partial class PeerHttpClient : IDisposable
{
    private const string TimeoutReason = "Request timed out.";
    private const int SmallJsonThreshold = 16384;

    private readonly HttpClient _http;
    private readonly ReplicationConfig _config;
    private readonly ReplicationWireMetrics _metrics;
    private readonly TimeProvider _timeProvider;
    private readonly PeerDiscovery _discovery;

    public PeerHttpClient(ReplicationConfig config, ReplicationWireMetrics metrics, PeerDiscovery discovery, TimeProvider timeProvider)
    {
        _config = config;
        _discovery = discovery;
        _metrics = metrics;
        _timeProvider = timeProvider;
        _http = InternalPeerHttpFactory.CreateClient();
        _streamCleanup = timeProvider.CreateTimer(static state => ((PeerHttpClient)state!).CloseIdleStreams(),
            this, PushStream.Idle, PushStream.Idle);
    }

    public ValueTask<PushOpsOutcome> PushOpsAsync(PeerDescriptor peer, ReplicationPushRequest request, CancellationToken cancellationToken) =>
        PushOpsEncodedAsync(peer, ReplicationCompression.EncodeJson(request), cancellationToken);

    public ValueTask<PushOpsOutcome> PushOpsEncodedAsync(PeerDescriptor peer, EncodedReplicationPayload encoded, CancellationToken cancellationToken) =>
        peer.Region != _config.Region && encoded.WirePayload.Length <= PushStream.MaxPushBytes
            && _pushFeatures.TryGetValue(peer.Node, out var caps) && caps.PushStream
            ? SendStreamAsync(peer, encoded, cancellationToken)
            : PushHttpAsync(peer, encoded, cancellationToken);

    private ValueTask<PushOpsOutcome> PushHttpAsync(PeerDescriptor peer, EncodedReplicationPayload encoded, CancellationToken cancellationToken) =>
        ExchangeAsync<ReplicationPushResponse, PushOpsOutcome>(
            peer,
            token => PostEncodedAsync(peer, "internal/replication/push", encoded, ReplicationWireKind.Push, token),
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            missing: null,
            cancellationToken);

    public ValueTask<PullOpsOutcome> PullOpsAsync(PeerDescriptor peer, string databaseKey, long since, int limit, CancellationToken cancellationToken)
    {
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"internal/replication/pull?db={Uri.EscapeDataString(databaseKey)}&since={since}&limit={limit}");
        return GetJsonAsync<ReplicationPullResponse, PullOpsOutcome>(
            peer,
            path,
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken);
    }

    public ValueTask<FileOpLogPullOutcome> PullFileOpLogAsync(
        PeerDescriptor peer,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"internal/replication/files/oplog?afterSeq={afterSeq}&limit={limit}&node={Uri.EscapeDataString(_config.NodeId)}");
        return GetJsonAsync<FileOpLogPageResponse, FileOpLogPullOutcome>(
            peer,
            path,
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken,
            static missing => missing);
    }

    public ValueTask<FileSnapshotPullOutcome> PullFileSnapshotAsync(
        PeerDescriptor peer,
        FileSnapshotCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"internal/replication/files/snapshot?phase={(int)cursor.Phase}&afterBucketId={Uri.EscapeDataString(cursor.AfterBucketId)}&afterKey={Uri.EscapeDataString(cursor.AfterKey)}&limit={limit}");
        return GetJsonAsync<FileSnapshotPageResponse, FileSnapshotPullOutcome>(
            peer,
            path,
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken,
            static missing => missing);
    }

    public async ValueTask<PeerStatusOutcome> GetStatusAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var outcome = await GetJsonAsync<ReplicationStatusResponse, PeerStatusOutcome>(
            peer,
            "internal/replication/status",
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken);
        if (outcome is ReplicationStatusResponse status)
        {
            NotePeerCapabilities(peer.Node, status.Capabilities);
        }

        return outcome;
    }

    public ValueTask<PeerChangeIndexOutcome> GetChangeIndexAsync(PeerDescriptor peer, ChangeIndexQuery query, CancellationToken cancellationToken) =>
        GetJsonAsync<ChangeIndexPage, PeerChangeIndexOutcome>(
            peer,
            query.ToRelativePath(),
            static found => found,
            static unreachable => unreachable,
            static rejected => rejected,
            cancellationToken);

    private ValueTask<TOutcome> GetJsonAsync<T, TOutcome>(
        PeerDescriptor peer,
        string relativePath,
        Func<T, TOutcome> found,
        Func<PeerUnreachable, TOutcome> unreachable,
        Func<PeerRejected, TOutcome> rejected,
        CancellationToken cancellationToken,
        Func<PeerRouteMissing, TOutcome>? missing = null)
        where T : class =>
        ExchangeAsync(peer, token => GetAsync(peer, relativePath, token), found, unreachable, rejected, missing, cancellationToken);

    private async ValueTask<HttpResponseMessage> GetAsync(PeerDescriptor peer, string relativePath, CancellationToken cancellationToken)
    {
        using var message = CreateRequest(HttpMethod.Get, peer, relativePath);
        return await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private async ValueTask<HttpResponseMessage> PostEncodedAsync(
        PeerDescriptor peer,
        string relativePath,
        EncodedReplicationPayload encoded,
        ReplicationWireKind wireKind,
        CancellationToken cancellationToken)
    {
        var useZstd = encoded.Compressed && AllowsZstdRequest(peer.Node);
        var response = await SendEncodedPostAsync(peer, relativePath, encoded, useZstd, wireKind, cancellationToken);
        if (useZstd && ShouldFallbackFromZstd(peer.Node, response))
        {
            response.Dispose();
            MarkZstdRequestUnsupported(peer.Node);
            return await SendEncodedPostAsync(peer, relativePath, encoded, useZstd: false, wireKind, cancellationToken);
        }

        if (useZstd && response.IsSuccessStatusCode)
        {
            MarkZstdRequestSupported(peer.Node);
        }

        return response;
    }

    private async ValueTask<TOutcome> ExchangeAsync<T, TOutcome>(
        PeerDescriptor peer,
        Func<CancellationToken, ValueTask<HttpResponseMessage>> send,
        Func<T, TOutcome> found,
        Func<PeerUnreachable, TOutcome> unreachable,
        Func<PeerRejected, TOutcome> rejected,
        Func<PeerRouteMissing, TOutcome>? missing,
        CancellationToken cancellationToken)
        where T : class
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            using var response = await send(token);
            NoteResponseEncodings(peer.Node, response);
            if (response.IsSuccessStatusCode)
            {
                return await ReadJsonResponseAsync<T, TOutcome>(peer, response, started, Accept, Refuse, token);
            }

            if (missing is null || !IsTerraScaleRouteMissing(response))
            {
                return Refuse(Rejected(peer, response, started));
            }

            NoteAnswer(peer, answered: true);
            return missing(new PeerRouteMissing(peer.Node));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return unreachable(new PeerUnreachable(peer.Node, ex.Message, started));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return unreachable(new PeerUnreachable(peer.Node, TimeoutReason, started));
        }
        catch (JsonException ex)
        {
            return rejected(new PeerRejected(peer.Node, 0, ex.Message, started));
        }

        TOutcome Accept(T body)
        {
            NoteAnswer(peer, answered: true);
            return found(body);
        }

        TOutcome Refuse(PeerRejected refusal)
        {
            NoteAnswer(peer, Answered(refusal));
            return rejected(refusal);
        }
    }

    public async ValueTask<SnapshotDownloadOutcome> DownloadSnapshotAsync(PeerDescriptor peer, string databaseKey, string destinationFilePath, CancellationToken cancellationToken, bool queuesOnly = false)
    {
        var outcome = await SendSnapshotDownloadAsync(peer, databaseKey, destinationFilePath, queuesOnly, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            SnapshotDownloaded => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<SnapshotDownloadOutcome> SendSnapshotDownloadAsync(PeerDescriptor peer, string databaseKey, string destinationFilePath, bool queuesOnly, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.TransferTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var scope = queuesOnly ? "?scope=queues" : string.Empty;
            using var message = CreateRequest(HttpMethod.Get, peer, $"internal/replication/snapshot/{Uri.EscapeDataString(databaseKey)}{scope}");
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response, started);
            }

            if (ResponseEncoding(response) is not { } encoding)
            {
                return UnsupportedEncoding(peer, response, started);
            }

            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var wire = new BoundedReadStream(source, long.MaxValue, _config.IdleReadTimeout, _timeProvider);
            await using var counting = new CountingStream(wire);
            await using var decoder = ReplicationCompression.CreateDecompressionStream(counting, encoding);
            await using var decoded = new BoundedReadStream(decoder ?? counting, _config.MaxSnapshotBytes, Timeout.InfiniteTimeSpan, _timeProvider);
            await using var target = new FileStream(
                destinationFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous);
            await decoded.CopyToAsync(target, token);
            await target.FlushAsync(token);
            if (decoded.State is BoundedReadOverLimit over)
            {
                await target.DisposeAsync();
                DiscardFile(destinationFilePath);
                return new PeerRejected(peer.Node, StatusCodes.Status413PayloadTooLarge, $"Snapshot exceeded the {over.LimitBytes}-byte limit.", started);
            }

            _metrics.RecordReceived(target.Length, counting.BytesRead);
            return new SnapshotDownloaded(destinationFilePath, target.Length);
        }
        catch (HttpRequestException ex)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException)
        {
            DiscardFile(destinationFilePath);
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiscardFile(destinationFilePath);
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch
        {
            DiscardFile(destinationFilePath);
            throw;
        }
    }

    public async ValueTask<BlobDownloadOutcome> DownloadBlobAsync(PeerDescriptor peer, string projectId, string bucket, string key, CancellationToken cancellationToken)
    {
        var outcome = await SendBlobDownloadAsync(peer, projectId, bucket, key, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            BlobDownloaded => true,
            PeerBlobNotFound => true,
            PeerBlobIoFailure => false,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<BlobDownloadOutcome> SendBlobDownloadAsync(PeerDescriptor peer, string projectId, string bucket, string key, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.TransferTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        var tempPath = Path.Combine(_config.TempDirectory, $"blob.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.download");
        try
        {
            var path = $"internal/replication/blobs/{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(bucket)}/{EscapeKey(key)}";
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new PeerBlobNotFound(key);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response, started);
            }

            if (ResponseEncoding(response) is not { } encoding)
            {
                return UnsupportedEncoding(peer, response, started);
            }

            await using var source = await response.Content.ReadAsStreamAsync(token);
            await using var wire = new BoundedReadStream(source, long.MaxValue, _config.IdleReadTimeout, _timeProvider);
            await using var counting = new CountingStream(wire);
            await using var decoder = ReplicationCompression.CreateDecompressionStream(counting, encoding);
            await using var decoded = new BoundedReadStream(decoder ?? counting, _config.MaxBlobBytes, Timeout.InfiniteTimeSpan, _timeProvider);
            Directory.CreateDirectory(_config.TempDirectory);
            var copied = await StorageStreams.CopyBoundedAsync(decoded, tempPath, long.MaxValue, token);
            if (decoded.State is BoundedReadOverLimit over)
            {
                DiscardFile(tempPath);
                return new PeerRejected(peer.Node, StatusCodes.Status413PayloadTooLarge, $"Blob exceeded the {over.LimitBytes}-byte limit.", started);
            }

            if (copied is not { } file)
            {
                DiscardFile(tempPath);
                return new PeerBlobIoFailure("Blob download could not be buffered.");
            }

            _metrics.RecordReceived(file.SizeBytes, counting.BytesRead);
            return new BlobDownloaded(tempPath, file.SizeBytes, file.Sha256);
        }
        catch (HttpRequestException ex)
        {
            DiscardFile(tempPath);
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            DiscardFile(tempPath);
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (Exception ex) when (ex is ZstdException or InvalidDataException)
        {
            DiscardFile(tempPath);
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            DiscardFile(tempPath);
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (UnauthorizedAccessException ex)
        {
            DiscardFile(tempPath);
            return new PeerBlobIoFailure(ex.Message);
        }
        catch
        {
            DiscardFile(tempPath);
            throw;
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

    public void Dispose()
    {
        _streamCleanup.Dispose();
        _http.Dispose();
        foreach (var session in _streams.Values) { session.Dispose(); }
    }

    private static bool Answered(PeerRejected rejected) => rejected.StatusCode is > 0 and < StatusCodes.Status500InternalServerError;

    private void NoteAnswer(PeerDescriptor peer, bool answered)
    {
        if (answered)
        {
            _discovery.RecordSuccess(peer.Node);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, PeerDescriptor peer, string relativePath)
    {
        var message = new HttpRequestMessage(method, new Uri($"{peer.Url}/{relativePath}", UriKind.Absolute));
        message.Headers.TryAddWithoutValidation(PeerAuth.HeaderName, _config.PeerSecretValue);
        message.Headers.TryAddWithoutValidation(PeerAuth.NodeHeaderName, _config.NodeId);
        message.Headers.TryAddWithoutValidation(PlatformReplication.LayoutHeader, PlatformReplication.LocalLayout);
        message.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(ReplicationCompression.Encoding));
        return message;
    }

    private static WireEncoding? ResponseEncoding(HttpResponseMessage response) =>
        ReplicationCompression.ParseContentEncoding(response.Content.Headers.ContentEncoding) switch
        {
            WireEncoding.Unsupported => null,
            WireEncoding encoding => encoding,
        };

    private static PeerRejected UnsupportedEncoding(PeerDescriptor peer, HttpResponseMessage response, long started) =>
        new(
            peer.Node,
            (int)response.StatusCode,
            $"Unsupported Content-Encoding '{ReplicationCompression.DescribeEncoding(response.Content.Headers.ContentEncoding)}'.",
            started);

    private async ValueTask<TOutcome> ReadJsonResponseAsync<T, TOutcome>(
        PeerDescriptor peer,
        HttpResponseMessage response,
        long started,
        Func<T, TOutcome> found,
        Func<PeerRejected, TOutcome> rejected,
        CancellationToken cancellationToken)
        where T : class
    {
        if (ResponseEncoding(response) is not { } encoding)
        {
            return rejected(UnsupportedEncoding(peer, response, started));
        }

        if (encoding == WireEncoding.Identity && response.Content.Headers.ContentLength is >= 0 and <= SmallJsonThreshold)
        {
            var expected = (int)response.Content.Headers.ContentLength.Value;
            var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, expected));
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var total = 0;
                while (total < expected)
                {
                    var read = await stream.ReadAsync(rented.AsMemory(total, expected - total), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                _metrics.RecordReceived(total, total);
                var parsed = ParseResponse<T>(response, rented.AsSpan(0, total));
                return parsed is not null ? found(parsed) : rejected(EmptyBody(peer, response, started));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        var decoded = await DecodeWithEncodingAsync(peer, response, encoding, started, cancellationToken);
        return decoded switch
        {
            DecodedPayload body => Receive<T>(response, body) is { } parsed ? found(parsed) : rejected(EmptyBody(peer, response, started)),
            PeerRejected refused => rejected(refused),
        };
    }

    private async ValueTask<PeerDecodeOutcome> DecodeWithEncodingAsync(
        PeerDescriptor peer,
        HttpResponseMessage response,
        WireEncoding encoding,
        long started,
        CancellationToken cancellationToken)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var wire = new BoundedReadStream(source, long.MaxValue, _config.IdleReadTimeout, _timeProvider);
        var decoded = await ReplicationCompression.DecodeAsync(
            wire,
            encoding,
            ReplicationCompression.MaxControlBytes,
            ReplicationCompression.MaxControlWireBytes,
            cancellationToken);
        return decoded switch
        {
            DecodedPayload payload => payload,
            ReplicationBodyInvalid invalid => new PeerRejected(peer.Node, 0, invalid.Reason, started),
            ReplicationBodyTooLarge tooLarge => new PeerRejected(peer.Node, StatusCodes.Status413PayloadTooLarge, $"Decoded response exceeds {tooLarge.LimitBytes} bytes.", started),
        };
    }

    private T? Receive<T>(HttpResponseMessage response, DecodedPayload payload)
        where T : class
    {
        _metrics.RecordReceived(payload.Body.Length, payload.WireBytes);
        return ParseResponse<T>(response, payload.Body.Span);
    }

    private static T? ParseResponse<T>(HttpResponseMessage response, ReadOnlySpan<byte> body) where T : class =>
        response.Content.Headers.ContentType?.MediaType == ReplicationAck.MediaType
            ? ReplicationAck.Decode<T>(body)
            : JsonSerializer.Deserialize<T>(body, ServerJson.Options);

    private static PeerRejected Rejected(PeerDescriptor peer, HttpResponseMessage response, long started) =>
        new(peer.Node, (int)response.StatusCode, response.ReasonPhrase is { Length: > 0 } reason ? reason : response.StatusCode.ToString(), started);

    private static bool IsTerraScaleRouteMissing(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.NotFound
        && response.Headers.TryGetValues(TerraScale.Endpoints.RequestIdentity.Header, out var ids)
        && TerraScale.Endpoints.RequestIdentity.IsValid(ids.FirstOrDefault());

    private static PeerRejected EmptyBody(PeerDescriptor peer, HttpResponseMessage response, long started) =>
        new(peer.Node, (int)response.StatusCode, "Empty response body.", started);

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
