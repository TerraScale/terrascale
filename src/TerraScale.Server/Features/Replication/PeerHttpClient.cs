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
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(3),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public ValueTask<PushOpsOutcome> PushOpsAsync(PeerDescriptor peer, ReplicationPushRequest request, CancellationToken cancellationToken) =>
        PushOpsEncodedAsync(peer, ReplicationCompression.EncodeJson(request), cancellationToken);

    public async ValueTask<PushOpsOutcome> PushOpsEncodedAsync(PeerDescriptor peer, EncodedReplicationPayload encoded, CancellationToken cancellationToken)
    {
        var outcome = await SendPushEncodedAsync(peer, encoded, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            ReplicationPushResponse => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<PushOpsOutcome> SendPushEncodedAsync(PeerDescriptor peer, EncodedReplicationPayload encoded, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var useZstd = encoded.Compressed && AllowsZstdRequest(peer.Node);
            var response = await SendEncodedPostAsync(peer, "internal/replication/push", encoded, useZstd, ReplicationWireKind.Push, token);
            if (useZstd && ShouldFallbackFromZstd(peer.Node, response))
            {
                response.Dispose();
                MarkZstdRequestUnsupported(peer.Node);
                response = await SendEncodedPostAsync(peer, "internal/replication/push", encoded, useZstd: false, ReplicationWireKind.Push, token);
            }
            else if (useZstd && response.IsSuccessStatusCode)
            {
                MarkZstdRequestSupported(peer.Node);
            }

            using (response)
            {
                NoteResponseEncodings(peer.Node, response);
                if (!response.IsSuccessStatusCode)
                {
                    return Rejected(peer, response, started);
                }

                return await ReadJsonResponseAsync<ReplicationPushResponse, PushOpsOutcome>(
                    peer,
                    response,
                    started,
                    static parsed => parsed,
                    static rejected => rejected,
                    token);
            }
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    public async ValueTask<PullOpsOutcome> PullOpsAsync(PeerDescriptor peer, string databaseKey, long since, int limit, CancellationToken cancellationToken)
    {
        var outcome = await SendPullAsync(peer, databaseKey, since, limit, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            ReplicationPullResponse => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<PullOpsOutcome> SendPullAsync(PeerDescriptor peer, string databaseKey, long since, int limit, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var path = string.Create(
                CultureInfo.InvariantCulture,
                $"internal/replication/pull?db={Uri.EscapeDataString(databaseKey)}&since={since}&limit={limit}");
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return Rejected(peer, response, started);
            }

            return await ReadJsonResponseAsync<ReplicationPullResponse, PullOpsOutcome>(
                peer,
                response,
                started,
                static parsed => parsed,
                static rejected => rejected,
                token);
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    public async ValueTask<FileOpLogPullOutcome> PullFileOpLogAsync(
        PeerDescriptor peer,
        long afterSeq,
        int limit,
        CancellationToken cancellationToken)
    {
        var outcome = await SendFileOpLogPullAsync(peer, afterSeq, limit, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            FileOpLogPageResponse => true,
            PeerRouteMissing => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<FileOpLogPullOutcome> SendFileOpLogPullAsync(PeerDescriptor peer, long afterSeq, int limit, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var path = string.Create(
                CultureInfo.InvariantCulture,
                $"internal/replication/files/oplog?afterSeq={afterSeq}&limit={limit}&node={Uri.EscapeDataString(_config.NodeId)}");
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return IsTerraScaleRouteMissing(response) ? new PeerRouteMissing(peer.Node) : Rejected(peer, response, started);
            }

            return await ReadJsonResponseAsync<FileOpLogPageResponse, FileOpLogPullOutcome>(
                peer,
                response,
                started,
                static parsed => parsed,
                static rejected => rejected,
                token);
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    public async ValueTask<FileSnapshotPullOutcome> PullFileSnapshotAsync(
        PeerDescriptor peer,
        FileSnapshotCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        var outcome = await SendFileSnapshotPullAsync(peer, cursor, limit, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            FileSnapshotPageResponse => true,
            PeerRouteMissing => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<FileSnapshotPullOutcome> SendFileSnapshotPullAsync(
        PeerDescriptor peer,
        FileSnapshotCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            var path = string.Create(
                CultureInfo.InvariantCulture,
                $"internal/replication/files/snapshot?phase={(int)cursor.Phase}&afterBucketId={Uri.EscapeDataString(cursor.AfterBucketId)}&afterKey={Uri.EscapeDataString(cursor.AfterKey)}&limit={limit}");
            using var message = CreateRequest(HttpMethod.Get, peer, path);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return IsTerraScaleRouteMissing(response) ? new PeerRouteMissing(peer.Node) : Rejected(peer, response, started);
            }

            return await ReadJsonResponseAsync<FileSnapshotPageResponse, FileSnapshotPullOutcome>(
                peer,
                response,
                started,
                static parsed => parsed,
                static rejected => rejected,
                token);
        }
        catch (HttpRequestException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PeerUnreachable(peer.Node, TimeoutReason, started);
        }
        catch (JsonException ex)
        {
            return new PeerRejected(peer.Node, 0, ex.Message, started);
        }
        catch (IOException ex)
        {
            return new PeerUnreachable(peer.Node, ex.Message, started);
        }
    }

    public async ValueTask<PeerStatusOutcome> GetStatusAsync(PeerDescriptor peer, CancellationToken cancellationToken)
    {
        var outcome = await GetJsonAsync<ReplicationStatusResponse, PeerStatusOutcome>(peer, "internal/replication/status", static found => found, static unreachable => unreachable, static rejected => rejected, cancellationToken);
        if (outcome is ReplicationStatusResponse status)
        {
            NotePeerCapabilities(peer.Node, status.Capabilities);
        }

        NoteAnswer(peer, outcome switch
        {
            ReplicationStatusResponse => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    public async ValueTask<PeerChangeIndexOutcome> GetChangeIndexAsync(PeerDescriptor peer, ChangeIndexQuery query, CancellationToken cancellationToken)
    {
        var outcome = await GetJsonAsync<ChangeIndexPage, PeerChangeIndexOutcome>(peer, query.ToRelativePath(), static found => found, static unreachable => unreachable, static rejected => rejected, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            ChangeIndexPage => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<TOutcome> GetJsonAsync<T, TOutcome>(
        PeerDescriptor peer,
        string relativePath,
        Func<T, TOutcome> found,
        Func<PeerUnreachable, TOutcome> unreachable,
        Func<PeerRejected, TOutcome> rejected,
        CancellationToken cancellationToken)
        where T : class
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.RpcTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            using var message = CreateRequest(HttpMethod.Get, peer, relativePath);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);
            NoteResponseEncodings(peer.Node, response);
            if (!response.IsSuccessStatusCode)
            {
                return rejected(Rejected(peer, response, started));
            }

            return await ReadJsonResponseAsync<T, TOutcome>(peer, response, started, found, rejected, token);
        }
        catch (HttpRequestException ex)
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
        catch (IOException ex)
        {
            return unreachable(new PeerUnreachable(peer.Node, ex.Message, started));
        }
    }

    public async ValueTask<SnapshotDownloadOutcome> DownloadSnapshotAsync(PeerDescriptor peer, string databaseKey, string destinationFilePath, CancellationToken cancellationToken)
    {
        var outcome = await SendSnapshotDownloadAsync(peer, databaseKey, destinationFilePath, cancellationToken);
        NoteAnswer(peer, outcome switch
        {
            SnapshotDownloaded => true,
            PeerUnreachable => false,
            PeerRejected rejected => Answered(rejected),
        });
        return outcome;
    }

    private async ValueTask<SnapshotDownloadOutcome> SendSnapshotDownloadAsync(PeerDescriptor peer, string databaseKey, string destinationFilePath, CancellationToken cancellationToken)
    {
        var started = _timeProvider.GetTimestamp();
        using var timeout = new CancellationTokenSource(_config.TransferTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        try
        {
            using var message = CreateRequest(HttpMethod.Get, peer, $"internal/replication/snapshot/{Uri.EscapeDataString(databaseKey)}");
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

    public void Dispose() => _http.Dispose();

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
                var parsed = JsonSerializer.Deserialize<T>(rented.AsSpan(0, total), ServerJson.Options);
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
            DecodedPayload body => Receive<T>(body) is { } parsed ? found(parsed) : rejected(EmptyBody(peer, response, started)),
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

    private T? Receive<T>(DecodedPayload payload)
        where T : class
    {
        _metrics.RecordReceived(payload.Body.Length, payload.WireBytes);
        return JsonSerializer.Deserialize<T>(payload.Body.Span, ServerJson.Options);
    }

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
