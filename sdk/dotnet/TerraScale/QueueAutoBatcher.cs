using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace TerraScale;

internal readonly record struct QueueBatchKey(
    string Path,
    string CredentialKey,
    TimeSpan Timeout,
    int MaxAttempts,
    bool Retryable,
    bool IsAck);

internal sealed partial class QueueBatcherPool
{
    internal const int MaxInFlight = 16;
    internal const int MaxBatchMessages = 250;
    internal const int MaxBatchBytes = 1_900_000;

    private static readonly ApiFailure DisposedFailure =
        new TransportFailure("The TerraScale client was disposed before the request was sent.", OutcomeUnknown: false);

    private static readonly ApiFailure LeaseLostFailure =
        new Conflict(ApiErrorCodes.LeaseLost, "The message lease is no longer active.");

    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, SendQueueMessageOutcome> ParseSentDelegate =
        NativeQueueClient.ParseSent;

    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, SendQueueBatchOutcome> ParseBatchDelegate =
        NativeQueueClient.ParseBatch;

    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, QueueMutationOutcome> ParseAckDelegate =
        NativeQueueClient.ParseMutation;

    private static readonly Func<ReadOnlyMemory<byte>, HttpResponseMessage, QueueAckBatchOutcome> ParseAckBatchDelegate =
        NativeQueueClient.ParseAckBatch;

    private readonly Lock _gate = new();
    private readonly Dictionary<QueueBatchKey, SendQueueBatcher> _senders = [];
    private readonly Dictionary<QueueBatchKey, AckQueueBatcher> _ackers = [];
    private bool _closed;

    public static string ComputeCredentialKey(string? token, IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        if (string.IsNullOrEmpty(token) && headers.Count == 0)
        {
            return string.Empty;
        }
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (!string.IsNullOrEmpty(token))
        {
            hasher.AppendData("t:"u8);
            AppendUtf8(hasher, token);
            hasher.AppendData("\n"u8);
        }
        if (headers.Count > 0)
        {
            var sorted = new List<KeyValuePair<string, string>>(headers.Count);
            for (var i = 0; i < headers.Count; i++)
            {
                sorted.Add(headers[i]);
            }
            sorted.Sort(static (a, b) =>
            {
                var c = StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key);
                return c != 0 ? c : StringComparer.Ordinal.Compare(a.Value, b.Value);
            });
            for (var i = 0; i < sorted.Count; i++)
            {
                hasher.AppendData("h:"u8);
                AppendUtf8(hasher, sorted[i].Key.ToLowerInvariant());
                hasher.AppendData("="u8);
                AppendUtf8(hasher, sorted[i].Value);
                hasher.AppendData("\n"u8);
            }
        }
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static void AppendUtf8(IncrementalHash hasher, string text)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= 512)
        {
            Span<byte> buf = stackalloc byte[maxBytes];
            var len = Encoding.UTF8.GetBytes(text, buf);
            hasher.AppendData(buf[..len]);
            return;
        }
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var len = Encoding.UTF8.GetBytes(text, rented);
            hasher.AppendData(rented.AsSpan(0, len));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public Task<SendQueueMessageOutcome> SendAsync(
        SdkTransport transport,
        string path,
        string sendPath,
        string batchPath,
        Uri? sendUri,
        Uri? batchUri,
        string? dbKey,
        string credentialKey,
        bool retryable,
        PooledBufferWriter buffer,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            buffer.Dispose();
            return Task.FromCanceled<SendQueueMessageOutcome>(cancellationToken);
        }
        var key = new QueueBatchKey(path, credentialKey, transport.Policy.Timeout, transport.Policy.MaxAttempts, retryable, IsAck: false);
        SendQueueBatcher batcher;
        var direct = false;
        Task<SendQueueMessageOutcome>? queuedTask = null;
        lock (_gate)
        {
            if (_closed)
            {
                buffer.Dispose();
                return Task.FromResult<SendQueueMessageOutcome>(DisposedFailure);
            }
            if (!_senders.TryGetValue(key, out batcher!))
            {
                batcher = new SendQueueBatcher(this, key, transport, sendPath, batchPath, sendUri, batchUri, dbKey);
                _senders[key] = batcher;
            }
            direct = batcher.TryAcquireDirect();
            if (!direct)
            {
                var bytes = buffer.WrittenSpan.ToArray();
                buffer.Dispose();
                queuedTask = batcher.Enqueue(bytes, cancellationToken);
            }
        }
        if (direct)
        {
            return batcher.RunDirectAsync(buffer, cancellationToken);
        }
        return queuedTask!;
    }

    public Task<QueueMutationOutcome> AckAsync(
        SdkTransport transport,
        string path,
        string ackPath,
        string ackBatchPath,
        Uri? ackUri,
        Uri? ackBatchUri,
        string? dbKey,
        string credentialKey,
        string id,
        string lease,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<QueueMutationOutcome>(cancellationToken);
        }
        var key = new QueueBatchKey(path, credentialKey, transport.Policy.Timeout, transport.Policy.MaxAttempts, Retryable: false, IsAck: true);
        AckQueueBatcher batcher;
        var direct = false;
        Task<QueueMutationOutcome>? queuedTask = null;
        lock (_gate)
        {
            if (_closed)
            {
                return Task.FromResult<QueueMutationOutcome>(DisposedFailure);
            }
            if (!_ackers.TryGetValue(key, out batcher!))
            {
                batcher = new AckQueueBatcher(this, key, transport, ackPath, ackBatchPath, ackUri, ackBatchUri, dbKey);
                _ackers[key] = batcher;
            }
            direct = batcher.TryAcquireDirect();
            if (!direct)
            {
                queuedTask = batcher.Enqueue(id, lease, cancellationToken);
            }
        }
        if (direct)
        {
            return batcher.RunDirectAsync(id, lease, cancellationToken);
        }
        return queuedTask!;
    }

    public void Close()
    {
        List<SendQueueBatcher>? senders = null;
        List<AckQueueBatcher>? ackers = null;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            if (_senders.Count > 0)
            {
                senders = [.. _senders.Values];
                _senders.Clear();
            }
            if (_ackers.Count > 0)
            {
                ackers = [.. _ackers.Values];
                _ackers.Clear();
            }
        }
        if (senders is not null)
        {
            for (var i = 0; i < senders.Count; i++)
            {
                senders[i].FailPending(DisposedFailure);
            }
        }
        if (ackers is not null)
        {
            for (var i = 0; i < ackers.Count; i++)
            {
                ackers[i].FailPending(DisposedFailure);
            }
        }
    }

    private void RemoveIfCurrent(QueueBatchKey key, SendQueueBatcher batcher)
    {
        lock (_gate)
        {
            if (_senders.TryGetValue(key, out var existing) && ReferenceEquals(existing, batcher) && batcher.IsIdle)
            {
                _senders.Remove(key);
            }
        }
    }

    private void RemoveIfCurrent(QueueBatchKey key, AckQueueBatcher batcher)
    {
        lock (_gate)
        {
            if (_ackers.TryGetValue(key, out var existing) && ReferenceEquals(existing, batcher) && batcher.IsIdle)
            {
                _ackers.Remove(key);
            }
        }
    }

    private static bool ShouldSplit(ApiFailure failure) =>
        failure is ValidationFailed or PayloadTooLarge;

    private sealed class PendingSend(byte[] json, CancellationToken cancellationToken)
    {
        public readonly byte[] Json = json;
        public readonly CancellationToken CancellationToken = cancellationToken;
        public readonly TaskCompletionSource<SendQueueMessageOutcome> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
        public int State;

        public bool IsCancelled => Volatile.Read(ref State) == 1;

        public void TryCancel()
        {
            if (Interlocked.CompareExchange(ref State, 1, 0) == 0)
            {
                Tcs.TrySetCanceled(CancellationToken);
            }
        }

        public void Complete(SendQueueMessageOutcome outcome)
        {
            Registration.Dispose();
            if (Interlocked.CompareExchange(ref State, 2, 0) == 0)
            {
                Tcs.TrySetResult(outcome);
            }
        }
    }

    private sealed class SendQueueBatcher(
        QueueBatcherPool pool,
        QueueBatchKey key,
        SdkTransport transport,
        string sendPath,
        string batchPath,
        Uri? sendUri,
        Uri? batchUri,
        string? dbKey)
    {
        private readonly Lock _lock = new();
        private readonly Queue<PendingSend> _pending = [];
        private int _inFlight;

        public bool IsIdle
        {
            get
            {
                lock (_lock)
                {
                    return _inFlight == 0 && _pending.Count == 0;
                }
            }
        }

        public bool TryAcquireDirect()
        {
            lock (_lock)
            {
                if (_inFlight == 0 && _pending.Count == 0)
                {
                    _inFlight = 1;
                    return true;
                }
                return false;
            }
        }

        public async Task<SendQueueMessageOutcome> RunDirectAsync(PooledBufferWriter buffer, CancellationToken cancellationToken)
        {
            try
            {
                return await transport.SendQueueJsonAsync(
                    sendUri,
                    sendPath,
                    dbKey,
                    new PooledJsonContent(buffer),
                    key.Retryable,
                    null,
                    ParseSentDelegate,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                OnSlotFinished();
            }
        }

        public Task<SendQueueMessageOutcome> Enqueue(byte[] json, CancellationToken cancellationToken)
        {
            var entry = new PendingSend(json, cancellationToken);
            if (cancellationToken.CanBeCanceled)
            {
                entry.Registration = cancellationToken.UnsafeRegister(static state => ((PendingSend)state!).TryCancel(), entry);
            }
            var dispatchImmediate = false;
            lock (_lock)
            {
                if (_inFlight < MaxInFlight && _pending.Count == 0)
                {
                    _inFlight++;
                    dispatchImmediate = true;
                }
                else
                {
                    _pending.Enqueue(entry);
                }
            }
            if (dispatchImmediate)
            {
                _ = DispatchOneAsync(entry);
            }
            return entry.Tcs.Task;
        }

        public void FailPending(ApiFailure failure)
        {
            List<PendingSend> dropped;
            lock (_lock)
            {
                if (_pending.Count == 0)
                {
                    return;
                }
                dropped = new List<PendingSend>(_pending.Count);
                while (_pending.Count > 0)
                {
                    dropped.Add(_pending.Dequeue());
                }
            }
            for (var i = 0; i < dropped.Count; i++)
            {
                dropped[i].Complete(failure);
            }
        }

        private void OnSlotFinished()
        {
            List<PendingSend>? batch = null;
            PendingSend? single = null;
            var becameIdle = false;
            lock (_lock)
            {
                while (_pending.Count > 0 && _pending.Peek().IsCancelled)
                {
                    _pending.Dequeue().Registration.Dispose();
                }
                if (_pending.Count == 0)
                {
                    _inFlight--;
                    becameIdle = _inFlight == 0;
                }
                else
                {
                    var first = _pending.Dequeue();
                    var bytes = first.Json.Length;
                    if (bytes >= MaxBatchBytes || _pending.Count == 0)
                    {
                        single = first;
                    }
                    else
                    {
                        batch = [first];
                        while (_pending.Count > 0 && batch.Count < MaxBatchMessages)
                        {
                            var next = _pending.Peek();
                            if (next.IsCancelled)
                            {
                                _pending.Dequeue().Registration.Dispose();
                                continue;
                            }
                            if (bytes + 1 + next.Json.Length > MaxBatchBytes)
                            {
                                break;
                            }
                            _pending.Dequeue();
                            bytes += 1 + next.Json.Length;
                            batch.Add(next);
                        }
                        if (batch.Count == 1)
                        {
                            single = batch[0];
                            batch = null;
                        }
                    }
                }
            }
            if (becameIdle)
            {
                pool.RemoveIfCurrent(key, this);
                return;
            }
            if (single is not null)
            {
                _ = DispatchOneAsync(single);
            }
            else if (batch is not null)
            {
                _ = DispatchBatchAsync(batch);
            }
        }

        private async Task DispatchOneAsync(PendingSend entry)
        {
            try
            {
                if (entry.IsCancelled)
                {
                    entry.Registration.Dispose();
                    return;
                }
                entry.Complete(await SendRawSingleAsync(entry.Json).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                entry.Complete((ApiFailure)new TransportFailure($"POST {sendPath} failed: {ex.Message}", OutcomeUnknown: true));
            }
            finally
            {
                OnSlotFinished();
            }
        }

        private async Task DispatchBatchAsync(List<PendingSend> batch)
        {
            try
            {
                var totalBytes = 14 + batch.Count;
                for (var i = 0; i < batch.Count; i++)
                {
                    totalBytes += batch[i].Json.Length;
                }
                var buffer = new PooledBufferWriter(totalBytes);
                SendQueueBatchOutcome outcome;
                try
                {
                    buffer.Write("{\"messages\":["u8);
                    for (var i = 0; i < batch.Count; i++)
                    {
                        if (i > 0)
                        {
                            buffer.Write((byte)',');
                        }
                        buffer.Write(batch[i].Json);
                    }
                    buffer.Write("]}"u8);
                    outcome = await transport.SendQueueJsonAsync(
                        batchUri,
                        batchPath,
                        dbKey,
                        new PooledJsonContent(buffer),
                        key.Retryable,
                        null,
                        ParseBatchDelegate,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    buffer.Dispose();
                    throw;
                }
                switch (outcome)
                {
                    case QueueBatchResponse response when response.Messages.Count == batch.Count:
                        for (var i = 0; i < batch.Count; i++)
                        {
                            batch[i].Complete(response.Messages[i]);
                        }
                        break;
                    case QueueBatchResponse:
                        var mismatch = (ApiFailure)new UnexpectedResponse(200, ApiErrorCodes.InvalidJson, "Batch response count did not match request count.");
                        for (var i = 0; i < batch.Count; i++)
                        {
                            batch[i].Complete(mismatch);
                        }
                        break;
                    case ApiFailure failure when ShouldSplit(failure):
                        await SplitAndSendAsync(batch).ConfigureAwait(false);
                        break;
                    case ApiFailure failure:
                        for (var i = 0; i < batch.Count; i++)
                        {
                            batch[i].Complete(failure);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                var err = (ApiFailure)new TransportFailure($"POST {batchPath} failed: {ex.Message}", OutcomeUnknown: true);
                for (var i = 0; i < batch.Count; i++)
                {
                    batch[i].Complete(err);
                }
            }
            finally
            {
                OnSlotFinished();
            }
        }

        private async Task SplitAndSendAsync(List<PendingSend> batch)
        {
            var tasks = new List<Task>(batch.Count);
            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                if (item.IsCancelled)
                {
                    item.Registration.Dispose();
                    continue;
                }
                tasks.Add(ResendSingleAsync(item));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        private async Task ResendSingleAsync(PendingSend item)
        {
            try
            {
                if (item.IsCancelled)
                {
                    item.Registration.Dispose();
                    return;
                }
                item.Complete(await SendRawSingleAsync(item.Json).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                item.Complete((ApiFailure)new TransportFailure($"POST {sendPath} failed: {ex.Message}", OutcomeUnknown: true));
            }
        }

        private Task<SendQueueMessageOutcome> SendRawSingleAsync(byte[] json) =>
            transport.SendQueueJsonAsync(
                sendUri,
                sendPath,
                dbKey,
                new ByteArrayJsonContent(json),
                key.Retryable,
                null,
                ParseSentDelegate,
                CancellationToken.None);
    }

    private sealed class ByteArrayJsonContent : HttpContent
    {
        private static readonly MediaTypeHeaderValue JsonContentType = new(SdkTransport.JsonMediaType);
        private readonly byte[] _bytes;

        public ByteArrayJsonContent(byte[] bytes)
        {
            _bytes = bytes;
            Headers.ContentType = JsonContentType;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            stream.WriteAsync(_bytes.AsMemory(), cancellationToken).AsTask();

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            stream.Write(_bytes);

        protected override bool TryComputeLength(out long length)
        {
            length = _bytes.Length;
            return true;
        }
    }
}
