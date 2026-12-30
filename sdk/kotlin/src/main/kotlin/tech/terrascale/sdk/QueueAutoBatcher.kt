package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import java.util.concurrent.atomic.AtomicBoolean

internal const val DEFAULT_QUEUE_BATCH_IN_FLIGHT: Int = 16
internal const val MAX_AUTO_BATCH_BYTES: Int = 1_900_000
private const val BATCH_WRAPPER_OVERHEAD_BYTES: Int = 13
private val BATCH_PREFIX: ByteArray = "{\"messages\":[".toByteArray(Charsets.UTF_8)
private val BATCH_SUFFIX: ByteArray = "]}".toByteArray(Charsets.UTF_8)

internal data class BatchCredential(
    val revision: Long,
    val token: String?,
    val fromProvider: Boolean,
)

private data class BatchLaneKey(
    val queuePath: String,
    val isAck: Boolean,
    val idempotent: Boolean,
    val revision: Long,
    val token: String?,
    val fromProvider: Boolean,
)

private fun clientClosedError(): TerraScaleError = TerraScaleError(
    kind = TerraScaleErrorKind.ABORTED,
    code = "aborted",
    message = "Client was closed.",
)

private fun leaseLostError(): TerraScaleError = TerraScaleError(
    kind = TerraScaleErrorKind.HTTP,
    code = QUEUE_CODE_LEASE_LOST,
    message = "The message lease is no longer active.",
    status = 409,
    retryable = false,
    outcomeUnknown = false,
)

private interface PendingBatchItem {
    val byteLength: Int
    val isCancelled: Boolean
    val ackId: String?
    fun fail(error: TerraScaleError)
}

private class PendingSendItem(
    val payloadBytes: ByteArray,
    val deferred: CompletableDeferred<QueueSent>,
    private val cancelled: AtomicBoolean = AtomicBoolean(false),
) : PendingBatchItem {
    override val byteLength: Int get() = payloadBytes.size
    override val isCancelled: Boolean get() = cancelled.get()
    override val ackId: String? get() = null

    fun markCancelled() {
        cancelled.set(true)
    }

    override fun fail(error: TerraScaleError) {
        deferred.completeExceptionally(error)
    }
}

private class PendingAckItem(
    val id: String,
    val lease: String,
    val payloadBytes: ByteArray,
    val deferred: CompletableDeferred<QueueMutation>,
    private val cancelled: AtomicBoolean = AtomicBoolean(false),
) : PendingBatchItem {
    override val byteLength: Int get() = payloadBytes.size
    override val isCancelled: Boolean get() = cancelled.get()
    override val ackId: String get() = id

    fun markCancelled() {
        cancelled.set(true)
    }

    override fun fail(error: TerraScaleError) {
        deferred.completeExceptionally(error)
    }
}

private class BatchLane(
    val key: BatchLaneKey,
    val transport: TerraScaleTransport,
) {
    val pending = ArrayDeque<PendingBatchItem>()
    var inFlight: Int = 0
}

internal class QueueAutoBatcherRegistry(
    private val maxInFlight: Int = DEFAULT_QUEUE_BATCH_IN_FLIGHT,
) {
    private val lock = Any()
    private val lanes = HashMap<BatchLaneKey, BatchLane>()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private var closed = false

    suspend fun enqueueSend(
        transport: TerraScaleTransport,
        queuePath: String,
        payloadBytes: ByteArray,
        idempotent: Boolean,
        credential: BatchCredential,
    ): QueueSent {
        val key = BatchLaneKey(
            queuePath = queuePath,
            isAck = false,
            idempotent = idempotent,
            revision = credential.revision,
            token = credential.token,
            fromProvider = credential.fromProvider,
        )
        val directLane = tryAcquireDirectSlot(key, transport)
        if (directLane != null) {
            return try {
                transport.sendJsonBytes(
                    method = "POST",
                    path = "$queuePath/send",
                    bodyBytes = payloadBytes,
                    idempotent = idempotent,
                    options = null,
                    deserializer = QueueSent.serializer(),
                    expectedRevision = key.revision,
                )
            } finally {
                onBatchFinished(directLane)
            }
        }
        val deferred = CompletableDeferred<QueueSent>()
        val item = PendingSendItem(payloadBytes, deferred)
        val immediate = enqueue(key, transport, item)
        deferred.invokeOnCompletion { cause ->
            if (cause is CancellationException) {
                item.markCancelled()
                removeCancelled(key, item)
            }
        }
        if (immediate != null) {
            dispatchBatch(immediate.first, immediate.second)
        }
        return deferred.await()
    }

    suspend fun enqueueAck(
        transport: TerraScaleTransport,
        queuePath: String,
        id: String,
        lease: String,
        payloadBytes: ByteArray,
        credential: BatchCredential,
    ): QueueMutation {
        val key = BatchLaneKey(
            queuePath = queuePath,
            isAck = true,
            idempotent = false,
            revision = credential.revision,
            token = credential.token,
            fromProvider = credential.fromProvider,
        )
        val directLane = tryAcquireDirectSlot(key, transport)
        if (directLane != null) {
            return try {
                transport.sendJsonBytes(
                    method = "POST",
                    path = "$queuePath/ack",
                    bodyBytes = payloadBytes,
                    idempotent = false,
                    options = null,
                    deserializer = QueueMutation.serializer(),
                    expectedRevision = key.revision,
                )
            } finally {
                onBatchFinished(directLane)
            }
        }
        val deferred = CompletableDeferred<QueueMutation>()
        val item = PendingAckItem(id, lease, payloadBytes, deferred)
        val immediate = enqueue(key, transport, item)
        deferred.invokeOnCompletion { cause ->
            if (cause is CancellationException) {
                item.markCancelled()
                removeCancelled(key, item)
            }
        }
        if (immediate != null) {
            dispatchBatch(immediate.first, immediate.second)
        }
        return deferred.await()
    }

    private fun tryAcquireDirectSlot(
        key: BatchLaneKey,
        transport: TerraScaleTransport,
    ): BatchLane? {
        synchronized(lock) {
            if (closed) {
                throw clientClosedError()
            }
            val existing = lanes[key]
            if (existing == null) {
                val lane = BatchLane(key, transport)
                lane.inFlight = 1
                lanes[key] = lane
                return lane
            }
            if (existing.inFlight < maxInFlight && existing.pending.isEmpty()) {
                existing.inFlight++
                return existing
            }
            return null
        }
    }

    fun close() {
        val drained = ArrayList<PendingBatchItem>()
        synchronized(lock) {
            if (closed) {
                return
            }
            closed = true
            val iter = lanes.values.iterator()
            while (iter.hasNext()) {
                val lane = iter.next()
                while (lane.pending.isNotEmpty()) {
                    drained.add(lane.pending.removeFirst())
                }
                if (lane.inFlight == 0) {
                    iter.remove()
                }
            }
        }
        if (drained.isNotEmpty()) {
            val error = clientClosedError()
            for (item in drained) {
                item.fail(error)
            }
        }
    }

    private fun enqueue(
        key: BatchLaneKey,
        transport: TerraScaleTransport,
        item: PendingBatchItem,
    ): Pair<BatchLane, List<PendingBatchItem>>? {
        synchronized(lock) {
            if (closed) {
                throw clientClosedError()
            }
            val lane = lanes.getOrPut(key) { BatchLane(key, transport) }
            if (lane.inFlight < maxInFlight && lane.pending.isEmpty()) {
                lane.inFlight++
                return lane to listOf(item)
            }
            lane.pending.addLast(item)
            if (lane.inFlight < maxInFlight) {
                val batch = popBatchLocked(lane)
                if (batch != null) {
                    lane.inFlight++
                    return lane to batch
                }
            }
            return null
        }
    }

    private fun removeCancelled(key: BatchLaneKey, item: PendingBatchItem) {
        synchronized(lock) {
            val lane = lanes[key] ?: return
            lane.pending.remove(item)
            if (lane.inFlight == 0 && lane.pending.isEmpty()) {
                lanes.remove(key)
            }
        }
    }

    private fun popBatchLocked(lane: BatchLane): List<PendingBatchItem>? {
        while (lane.pending.isNotEmpty() && lane.pending.first().isCancelled) {
            lane.pending.removeFirst()
        }
        if (lane.pending.isEmpty()) {
            return null
        }
        val first = lane.pending.first()
        if (first.byteLength > MAX_AUTO_BATCH_BYTES) {
            lane.pending.removeFirst()
            return listOf(first)
        }
        val batch = ArrayList<PendingBatchItem>(minOf(lane.pending.size, MAX_QUEUE_BATCH))
        var totalBytes = BATCH_WRAPPER_OVERHEAD_BYTES
        val seenAckIds = if (lane.key.isAck) HashSet<String>(minOf(lane.pending.size, MAX_QUEUE_BATCH)) else null
        val deferredDuplicates = if (lane.key.isAck) ArrayList<PendingBatchItem>() else null
        while (lane.pending.isNotEmpty() && batch.size < MAX_QUEUE_BATCH) {
            val head = lane.pending.first()
            if (head.isCancelled) {
                lane.pending.removeFirst()
                continue
            }
            if (batch.isNotEmpty() && head.byteLength > MAX_AUTO_BATCH_BYTES) {
                break
            }
            val addedBytes = head.byteLength + if (batch.isNotEmpty()) 1 else 0
            if (batch.isNotEmpty() && totalBytes + addedBytes > MAX_AUTO_BATCH_BYTES) {
                break
            }
            lane.pending.removeFirst()
            val ackId = head.ackId
            if (seenAckIds != null && ackId != null && !seenAckIds.add(ackId)) {
                deferredDuplicates!!.add(head)
                continue
            }
            batch.add(head)
            totalBytes += addedBytes
        }
        if (deferredDuplicates != null && deferredDuplicates.isNotEmpty()) {
            for (i in deferredDuplicates.size - 1 downTo 0) {
                lane.pending.addFirst(deferredDuplicates[i])
            }
        }
        return if (batch.isEmpty()) null else batch
    }

    private fun onBatchFinished(lane: BatchLane) {
        val next: List<PendingBatchItem>?
        synchronized(lock) {
            lane.inFlight--
            next = if (!closed) popBatchLocked(lane) else null
            if (next != null) {
                lane.inFlight++
            } else if (lane.inFlight == 0 && lane.pending.isEmpty()) {
                lanes.remove(lane.key)
            }
        }
        if (next != null) {
            dispatchBatch(lane, next)
        }
    }

    private fun dispatchBatch(lane: BatchLane, batch: List<PendingBatchItem>) {
        scope.launch {
            try {
                if (lane.key.isAck) {
                    executeAckBatch(lane, batch)
                } else {
                    executeSendBatch(lane, batch)
                }
            } finally {
                onBatchFinished(lane)
            }
        }
    }

    private suspend fun executeSendBatch(lane: BatchLane, items: List<PendingBatchItem>) {
        val live = filterLive(items)
        if (live.isEmpty()) {
            return
        }
        if (live.size == 1) {
            val single = live[0] as PendingSendItem
            sendSingle(lane, single)
            return
        }
        val body = buildBatchBody(live)
        try {
            val response = lane.transport.sendJsonBytes(
                method = "POST",
                path = "${lane.key.queuePath}/batch",
                bodyBytes = body,
                idempotent = lane.key.idempotent,
                options = null,
                deserializer = QueueBatchSent.serializer(),
                expectedRevision = lane.key.revision,
            )
            if (response.messages.size != live.size) {
                val err = TerraScaleError(
                    kind = TerraScaleErrorKind.PARSE,
                    code = "parse_error",
                    message = "Batch response count ${response.messages.size} did not match request count ${live.size}.",
                )
                for (item in live) {
                    item.fail(err)
                }
                return
            }
            for (i in live.indices) {
                (live[i] as PendingSendItem).deferred.complete(response.messages[i])
            }
        } catch (error: TerraScaleError) {
            if (isContentValidationError(error)) {
                fallbackSendIndividually(lane, live)
            } else {
                for (item in live) {
                    item.fail(error)
                }
            }
        } catch (cause: Throwable) {
            val err = TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "network_error",
                message = "Batch request failed: ${cause.message ?: cause}",
                cause = cause,
            )
            for (item in live) {
                item.fail(err)
            }
        }
    }

    private suspend fun executeAckBatch(lane: BatchLane, items: List<PendingBatchItem>) {
        val live = filterLive(items)
        if (live.isEmpty()) {
            return
        }
        if (live.size == 1) {
            val single = live[0] as PendingAckItem
            ackSingle(lane, single)
            return
        }
        val body = buildBatchBody(live)
        try {
            val response = lane.transport.sendJsonBytes(
                method = "POST",
                path = "${lane.key.queuePath}/ack/batch",
                bodyBytes = body,
                idempotent = false,
                options = null,
                deserializer = QueueAckBatchResponse.serializer(),
                expectedRevision = lane.key.revision,
            )
            val lostSet = if (response.lost.isEmpty()) null else response.lost.toHashSet()
            for (item in live) {
                val ack = item as PendingAckItem
                if (lostSet != null && lostSet.contains(ack.id)) {
                    ack.deferred.completeExceptionally(leaseLostError())
                } else {
                    ack.deferred.complete(QueueMutation(id = ack.id))
                }
            }
        } catch (error: TerraScaleError) {
            if (isContentValidationError(error)) {
                fallbackAckIndividually(lane, live)
            } else {
                for (item in live) {
                    item.fail(error)
                }
            }
        } catch (cause: Throwable) {
            val err = TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "network_error",
                message = "Batch ack request failed: ${cause.message ?: cause}",
                cause = cause,
            )
            for (item in live) {
                item.fail(err)
            }
        }
    }

    private suspend fun fallbackSendIndividually(lane: BatchLane, items: List<PendingBatchItem>) {
        val sem = Semaphore(4)
        val jobs = ArrayList<kotlinx.coroutines.Job>(items.size)
        for (item in items) {
            val send = item as PendingSendItem
            if (send.isCancelled) {
                continue
            }
            jobs.add(
                scope.launch {
                    sem.withPermit {
                        if (!send.isCancelled) {
                            sendSingle(lane, send)
                        }
                    }
                },
            )
        }
        for (job in jobs) {
            job.join()
        }
    }

    private suspend fun fallbackAckIndividually(lane: BatchLane, items: List<PendingBatchItem>) {
        val sem = Semaphore(4)
        val jobs = ArrayList<kotlinx.coroutines.Job>(items.size)
        for (item in items) {
            val ack = item as PendingAckItem
            if (ack.isCancelled) {
                continue
            }
            jobs.add(
                scope.launch {
                    sem.withPermit {
                        if (!ack.isCancelled) {
                            ackSingle(lane, ack)
                        }
                    }
                },
            )
        }
        for (job in jobs) {
            job.join()
        }
    }

    private suspend fun sendSingle(lane: BatchLane, item: PendingSendItem) {
        try {
            val sent = lane.transport.sendJsonBytes(
                method = "POST",
                path = "${lane.key.queuePath}/send",
                bodyBytes = item.payloadBytes,
                idempotent = lane.key.idempotent,
                options = null,
                deserializer = QueueSent.serializer(),
                expectedRevision = lane.key.revision,
            )
            item.deferred.complete(sent)
        } catch (error: TerraScaleError) {
            item.deferred.completeExceptionally(error)
        } catch (cause: Throwable) {
            item.deferred.completeExceptionally(
                TerraScaleError(
                    kind = TerraScaleErrorKind.NETWORK,
                    code = "network_error",
                    message = "Send request failed: ${cause.message ?: cause}",
                    cause = cause,
                ),
            )
        }
    }

    private suspend fun ackSingle(lane: BatchLane, item: PendingAckItem) {
        try {
            val mutation = lane.transport.sendJsonBytes(
                method = "POST",
                path = "${lane.key.queuePath}/ack",
                bodyBytes = item.payloadBytes,
                idempotent = false,
                options = null,
                deserializer = QueueMutation.serializer(),
                expectedRevision = lane.key.revision,
            )
            item.deferred.complete(mutation)
        } catch (error: TerraScaleError) {
            item.deferred.completeExceptionally(error)
        } catch (cause: Throwable) {
            item.deferred.completeExceptionally(
                TerraScaleError(
                    kind = TerraScaleErrorKind.NETWORK,
                    code = "network_error",
                    message = "Ack request failed: ${cause.message ?: cause}",
                    cause = cause,
                ),
            )
        }
    }

    private fun filterLive(items: List<PendingBatchItem>): List<PendingBatchItem> {
        var anyCancelled = false
        for (item in items) {
            if (item.isCancelled) {
                anyCancelled = true
                break
            }
        }
        if (!anyCancelled) {
            return items
        }
        val live = ArrayList<PendingBatchItem>(items.size)
        for (item in items) {
            if (!item.isCancelled) {
                live.add(item)
            }
        }
        return live
    }

    private fun buildBatchBody(items: List<PendingBatchItem>): ByteArray {
        var total = BATCH_PREFIX.size + BATCH_SUFFIX.size
        for (i in items.indices) {
            total += items[i].byteLength + if (i > 0) 1 else 0
        }
        val out = ByteArray(total)
        var pos = 0
        System.arraycopy(BATCH_PREFIX, 0, out, pos, BATCH_PREFIX.size)
        pos += BATCH_PREFIX.size
        for (i in items.indices) {
            if (i > 0) {
                out[pos++] = ','.code.toByte()
            }
            val bytes = when (val item = items[i]) {
                is PendingSendItem -> item.payloadBytes
                is PendingAckItem -> item.payloadBytes
                else -> throw IllegalStateException("Unexpected batch item")
            }
            System.arraycopy(bytes, 0, out, pos, bytes.size)
            pos += bytes.size
        }
        System.arraycopy(BATCH_SUFFIX, 0, out, pos, BATCH_SUFFIX.size)
        return out
    }

    private fun isContentValidationError(error: TerraScaleError): Boolean {
        return error.kind == TerraScaleErrorKind.HTTP && (error.status == 400 || error.status == 413)
    }
}
