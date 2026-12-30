using System.Text.Json;

namespace TerraScale;

internal sealed partial class QueueBatcherPool
{
    private sealed class PendingAck(string id, string lease, CancellationToken cancellationToken)
    {
        public readonly string Id = id;
        public readonly string Lease = lease;
        public readonly CancellationToken CancellationToken = cancellationToken;
        public readonly TaskCompletionSource<QueueMutationOutcome> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

        public void Complete(QueueMutationOutcome outcome)
        {
            Registration.Dispose();
            if (Interlocked.CompareExchange(ref State, 2, 0) == 0)
            {
                Tcs.TrySetResult(outcome);
            }
        }
    }

    private sealed class AckQueueBatcher(
        QueueBatcherPool pool,
        QueueBatchKey key,
        SdkTransport transport,
        string ackPath,
        string ackBatchPath,
        Uri? ackUri,
        Uri? ackBatchUri,
        string? dbKey)
    {
        private readonly Lock _lock = new();
        private readonly Queue<PendingAck> _pending = [];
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

        public async Task<QueueMutationOutcome> RunDirectAsync(string id, string lease, CancellationToken cancellationToken)
        {
            try
            {
                return await SendSingleAckCoreAsync(id, lease, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                OnSlotFinished();
            }
        }

        public Task<QueueMutationOutcome> Enqueue(string id, string lease, CancellationToken cancellationToken)
        {
            var entry = new PendingAck(id, lease, cancellationToken);
            if (cancellationToken.CanBeCanceled)
            {
                entry.Registration = cancellationToken.UnsafeRegister(static state => ((PendingAck)state!).TryCancel(), entry);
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
            List<PendingAck> dropped;
            lock (_lock)
            {
                if (_pending.Count == 0)
                {
                    return;
                }
                dropped = new List<PendingAck>(_pending.Count);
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
            List<PendingAck>? batch = null;
            PendingAck? single = null;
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
                    if (_pending.Count == 0)
                    {
                        single = first;
                    }
                    else
                    {
                        batch = [first];
                        HashSet<string>? seenIds = null;
                        while (_pending.Count > 0 && batch.Count < MaxBatchMessages)
                        {
                            var next = _pending.Peek();
                            if (next.IsCancelled)
                            {
                                _pending.Dequeue().Registration.Dispose();
                                continue;
                            }
                            if (batch.Count == 1)
                            {
                                if (string.Equals(next.Id, first.Id, StringComparison.Ordinal))
                                {
                                    break;
                                }
                                seenIds = new HashSet<string>(StringComparer.Ordinal) { first.Id, next.Id };
                            }
                            else if (!seenIds!.Add(next.Id))
                            {
                                break;
                            }
                            _pending.Dequeue();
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

        private async Task DispatchOneAsync(PendingAck entry)
        {
            try
            {
                if (entry.IsCancelled)
                {
                    entry.Registration.Dispose();
                    return;
                }
                entry.Complete(await SendSingleAckAsync(entry.Id, entry.Lease).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                entry.Complete((ApiFailure)new TransportFailure($"POST {ackPath} failed: {ex.Message}", OutcomeUnknown: true));
            }
            finally
            {
                OnSlotFinished();
            }
        }

        private async Task DispatchBatchAsync(List<PendingAck> batch)
        {
            try
            {
                var buffer = new PooledBufferWriter(Math.Min(batch.Count * 96, 32_768));
                QueueAckBatchOutcome outcome;
                try
                {
                    using (var writer = new Utf8JsonWriter(buffer))
                    {
                        writer.WriteStartObject();
                        writer.WriteStartArray("messages"u8);
                        for (var i = 0; i < batch.Count; i++)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("id"u8, batch[i].Id);
                            writer.WriteString("lease"u8, batch[i].Lease);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    outcome = await transport.SendQueueJsonAsync(
                        ackBatchUri,
                        ackBatchPath,
                        dbKey,
                        new PooledJsonContent(buffer),
                        false,
                        null,
                        ParseAckBatchDelegate,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    buffer.Dispose();
                    throw;
                }
                switch (outcome)
                {
                    case QueueAckBatchResponse response:
                        if (response.Lost.Count == 0)
                        {
                            for (var i = 0; i < batch.Count; i++)
                            {
                                batch[i].Complete(new QueueMutation(batch[i].Id));
                            }
                        }
                        else
                        {
                            var lostSet = new HashSet<string>(response.Lost, StringComparer.Ordinal);
                            for (var i = 0; i < batch.Count; i++)
                            {
                                var item = batch[i];
                                item.Complete(lostSet.Contains(item.Id) ? (QueueMutationOutcome)LeaseLostFailure : new QueueMutation(item.Id));
                            }
                        }
                        break;
                    case ApiFailure failure when ShouldSplit(failure):
                        await SplitAndAckAsync(batch).ConfigureAwait(false);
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
                var err = (ApiFailure)new TransportFailure($"POST {ackBatchPath} failed: {ex.Message}", OutcomeUnknown: true);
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

        private async Task SplitAndAckAsync(List<PendingAck> batch)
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

        private async Task ResendSingleAsync(PendingAck item)
        {
            try
            {
                if (item.IsCancelled)
                {
                    item.Registration.Dispose();
                    return;
                }
                item.Complete(await SendSingleAckAsync(item.Id, item.Lease).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                item.Complete((ApiFailure)new TransportFailure($"POST {ackPath} failed: {ex.Message}", OutcomeUnknown: true));
            }
        }

        private Task<QueueMutationOutcome> SendSingleAckAsync(string id, string lease) =>
            SendSingleAckCoreAsync(id, lease, CancellationToken.None);

        private Task<QueueMutationOutcome> SendSingleAckCoreAsync(string id, string lease, CancellationToken cancellationToken)
        {
            var buffer = new PooledBufferWriter(128);
            try
            {
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WriteString("id"u8, id);
                    writer.WriteString("lease"u8, lease);
                    writer.WriteEndObject();
                }
                return transport.SendQueueJsonAsync(ackUri, ackPath, dbKey, new PooledJsonContent(buffer), false, null, ParseAckDelegate, cancellationToken);
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
    }
}
