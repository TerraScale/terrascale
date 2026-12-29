package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import kotlin.math.max
import kotlin.math.min

sealed interface QueueDecision {
    data object Ack : QueueDecision
    data class Retry(val delayMs: Long = 0L) : QueueDecision
}

data class QueueConsumeOptions(
    val concurrency: Int = 1,
    val waitMs: Long = DEFAULT_QUEUE_WAIT_MS,
    val visibilitySeconds: Int? = null,
    val autoExtend: Boolean = true,
    val maxMessages: Long? = null,
    val retryDelayMs: ((attempt: Int, cause: Throwable) -> Long)? = null,
    val fixedRetryDelayMs: Long? = null,
    val onError: ((TerraScaleError) -> Unit)? = null,
    val onHandlerError: ((Throwable, String) -> Unit)? = null,
)

data class QueueConsumeSummary(
    val received: Long,
    val acknowledged: Long,
    val retried: Long,
    val failed: Long,
    val leaseLost: Long,
)

private const val CONSUME_MIN_BACKOFF_MS: Long = 250L
private const val CONSUME_MAX_BACKOFF_MS: Long = 30_000L
private const val CONSUME_MAX_RETRY_DELAY_MS: Long = 300_000L
private const val CONSUME_EXTEND_RETRY_MS: Long = 2_000L
private const val CONSUME_MIN_EXTEND_DELAY_MS: Long = 200L
private const val CONSUME_ACK_MAX_IN_FLIGHT: Int = 4
private const val CONSUME_MAX_FETCHERS: Int = 4

private fun defaultRetryDelayMs(attempt: Int): Long {
    val shift = (attempt - 1).coerceIn(0, 16)
    return min(CONSUME_MAX_RETRY_DELAY_MS, 1000L shl shift)
}

private fun retryDelayFor(options: QueueConsumeOptions, attempt: Int, cause: Throwable): Long {
    val configured = options.fixedRetryDelayMs ?: options.retryDelayMs?.invoke(attempt, cause)
    val value = configured ?: defaultRetryDelayMs(attempt)
    return if (value > 0L) value else 0L
}

private fun truncateErrorText(cause: Throwable): String {
    val raw = cause.message?.takeIf { it.isNotEmpty() } ?: cause::class.simpleName ?: "handler_error"
    return if (raw.length > MAX_QUEUE_ERROR_LENGTH) raw.substring(0, MAX_QUEUE_ERROR_LENGTH) else raw
}

private fun parseExpiryMs(expiresAt: String, fallbackVisibilitySeconds: Int): Long {
    return try {
        Instant.parse(expiresAt).toEpochMilli()
    } catch (_: Exception) {
        System.currentTimeMillis() + fallbackVisibilitySeconds * 1000L
    }
}

private fun computeNextExtendAtMs(expiresAt: String, fallbackVisibilitySeconds: Int): Long {
    val now = System.currentTimeMillis()
    val expiry = parseExpiryMs(expiresAt, fallbackVisibilitySeconds)
    val remaining = expiry - now
    val delay = (remaining / 2L).coerceAtLeast(CONSUME_MIN_EXTEND_DELAY_MS)
    return now + delay
}

private class ActiveLease(
    val id: String,
    val lease: String,
    @Volatile var nextExtendAtMs: Long,
    @Volatile var extending: Boolean = false,
    val done: AtomicBoolean = AtomicBoolean(false),
    val lost: AtomicBoolean = AtomicBoolean(false),
)

private class LeaseExtender<T>(
    private val queue: QueueHandle<T>,
    private val visibilitySeconds: Int?,
    private val fallbackVisibility: Int,
    private val leaseLostCount: AtomicLong,
    private val onError: ((TerraScaleError) -> Unit)?,
    private val scope: CoroutineScope,
) {
    private val leases = ConcurrentHashMap<String, ActiveLease>()
    private val wakeup = Channel<Unit>(Channel.CONFLATED)

    fun register(id: String, lease: String, expiresAt: String): ActiveLease {
        val nextAt = computeNextExtendAtMs(expiresAt, fallbackVisibility)
        val active = ActiveLease(id = id, lease = lease, nextExtendAtMs = nextAt)
        leases[id] = active
        val delayMs = nextAt - System.currentTimeMillis()
        if (delayMs <= 2_000L) {
            wakeup.trySend(Unit)
        }
        return active
    }

    fun unregister(active: ActiveLease) {
        active.done.set(true)
        leases.remove(active.id, active)
    }

    suspend fun run() {
        while (currentCoroutineContext().isActive) {
            val now = System.currentTimeMillis()
            var earliest = Long.MAX_VALUE
            for (active in leases.values) {
                if (active.done.get() || active.lost.get() || active.extending) {
                    continue
                }
                val due = active.nextExtendAtMs
                if (due <= now) {
                    active.extending = true
                    scope.launch {
                        extendOne(active)
                    }
                } else if (due < earliest) {
                    earliest = due
                }
            }
            val sleepMs = if (earliest == Long.MAX_VALUE) {
                1_000L
            } else {
                (earliest - System.currentTimeMillis()).coerceIn(50L, 1_000L)
            }
            withTimeoutOrNull(sleepMs) {
                wakeup.receive()
            }
        }
    }

    private suspend fun extendOne(active: ActiveLease) {
        if (active.done.get() || active.lost.get()) {
            active.extending = false
            return
        }
        try {
            val extended = queue.extend(
                active.id,
                active.lease,
                if (visibilitySeconds != null) QueueExtendOptions(visibilitySeconds = visibilitySeconds) else null,
            )
            if (!active.done.get()) {
                val next = extended.expiresAt
                    ?: Instant.now().plusSeconds(fallbackVisibility.toLong()).toString()
                active.nextExtendAtMs = computeNextExtendAtMs(next, fallbackVisibility)
            }
        } catch (ce: CancellationException) {
            throw ce
        } catch (error: TerraScaleError) {
            if (error.code == QUEUE_CODE_LEASE_LOST) {
                if (active.lost.compareAndSet(false, true)) {
                    leaseLostCount.incrementAndGet()
                }
                leases.remove(active.id, active)
            } else if (!active.done.get()) {
                onError?.invoke(error)
                active.nextExtendAtMs = System.currentTimeMillis() + CONSUME_EXTEND_RETRY_MS
            }
        } finally {
            active.extending = false
            if (!active.done.get() && !active.lost.get()) {
                wakeup.trySend(Unit)
            }
        }
    }
}

private class ConsumeAckBatcher<T>(
    private val queue: QueueHandle<T>,
    private val scope: CoroutineScope,
    private val acknowledged: AtomicLong,
    private val leaseLost: AtomicLong,
    private val onError: ((TerraScaleError) -> Unit)?,
) {
    private val lock = Any()
    private val pending = ArrayDeque<QueueLeaseRef>()
    private var inFlight = 0
    private var closed = false
    private val idleSignal = Channel<Unit>(Channel.CONFLATED)

    fun enqueue(ref: QueueLeaseRef) {
        val batch: List<QueueLeaseRef>?
        synchronized(lock) {
            pending.addLast(ref)
            batch = popBatchIfSlotLocked()
        }
        if (batch != null) {
            dispatch(batch)
        }
    }

    fun enqueueBatch(refs: List<QueueLeaseRef>) {
        if (refs.isEmpty()) return
        val toSend = ArrayList<List<QueueLeaseRef>>()
        synchronized(lock) {
            for (ref in refs) {
                pending.addLast(ref)
            }
            while (true) {
                val batch = popBatchIfSlotLocked() ?: break
                toSend.add(batch)
            }
        }
        for (batch in toSend) {
            dispatch(batch)
        }
    }

    suspend fun flushAndClose() {
        val toSend = ArrayList<List<QueueLeaseRef>>()
        synchronized(lock) {
            closed = true
            while (true) {
                val batch = popBatchIfSlotLocked() ?: break
                toSend.add(batch)
            }
        }
        for (batch in toSend) {
            dispatch(batch)
        }
        while (true) {
            val done = synchronized(lock) { inFlight == 0 && pending.isEmpty() }
            if (done) return
            idleSignal.receive()
        }
    }

    private fun popBatchIfSlotLocked(): List<QueueLeaseRef>? {
        if (inFlight >= CONSUME_ACK_MAX_IN_FLIGHT || pending.isEmpty()) {
            return null
        }
        val count = min(pending.size, MAX_QUEUE_BATCH)
        val out = ArrayList<QueueLeaseRef>(count)
        repeat(count) {
            out.add(pending.removeFirst())
        }
        inFlight++
        return out
    }

    private fun dispatch(batch: List<QueueLeaseRef>) {
        scope.launch {
            try {
                val result = withContext(NonCancellable) {
                    queue.ackBatch(batch)
                }
                acknowledged.addAndGet(result.acknowledged.toLong())
                if (result.lost.isNotEmpty()) {
                    leaseLost.addAndGet(result.lost.size.toLong())
                }
            } catch (error: TerraScaleError) {
                if (error.code == QUEUE_CODE_LEASE_LOST) {
                    leaseLost.addAndGet(batch.size.toLong())
                } else {
                    onError?.invoke(error)
                }
            } finally {
                val next: List<QueueLeaseRef>?
                val isIdle: Boolean
                synchronized(lock) {
                    inFlight--
                    next = popBatchIfSlotLocked()
                    isIdle = inFlight == 0 && pending.isEmpty()
                }
                if (next != null) {
                    dispatch(next)
                } else if (isIdle) {
                    idleSignal.trySend(Unit)
                }
            }
        }
    }
}

internal suspend fun <T> consumeQueue(
    queue: QueueHandle<T>,
    options: QueueConsumeOptions,
    handler: suspend (QueueMessage<T>) -> QueueDecision,
): QueueConsumeSummary {
    if (options.concurrency < 1) {
        throw queueInvalid("concurrency must be at least 1.")
    }
    requireLongInRange("waitMs", options.waitMs, 0L, MAX_QUEUE_WAIT_MS)
    requireIntInRange("visibilitySeconds", options.visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
    if (options.maxMessages != null && options.maxMessages < 1L) {
        throw queueInvalid("maxMessages must be at least 1.")
    }

    val concurrency = options.concurrency
    val waitMs = options.waitMs
    val maxMessages = options.maxMessages ?: Long.MAX_VALUE
    val fallbackVisibility = options.visibilitySeconds ?: DEFAULT_QUEUE_VISIBILITY_SECONDS
    val maxPrefetch = if (concurrency <= 1) 0 else min(concurrency, MAX_QUEUE_RECEIVE)

    val receivedCount = AtomicLong(0L)
    val acknowledgedCount = AtomicLong(0L)
    val retriedCount = AtomicLong(0L)
    val failedCount = AtomicLong(0L)
    val leaseLostCount = AtomicLong(0L)
    val totalHandlerMs = AtomicLong(0L)
    val finishedHandlers = AtomicLong(0L)

    val stateLock = Any()
    var inFlight = 0
    var reservedFetch = 0
    var stopped = false
    val readyBuffer = ArrayDeque<QueueMessage<T>>()
    val stateChanged = Channel<Unit>(Channel.CONFLATED)
    val fatalErrorRef = AtomicReference<TerraScaleError?>(null)

    val workerSupervisor = SupervisorJob()
    val workerScope = CoroutineScope(currentCoroutineContext().minusKey(Job) + workerSupervisor)
    val ackBatcher = ConsumeAckBatcher(queue, workerScope, acknowledgedCount, leaseLostCount, options.onError)
    val leaseExtender = if (options.autoExtend) {
        LeaseExtender(queue, options.visibilitySeconds, fallbackVisibility, leaseLostCount, options.onError, workerScope)
    } else {
        null
    }
    val extenderJob = leaseExtender?.let { ext -> workerScope.launch { ext.run() } }

    fun allowedPrefetchLocked(): Int {
        if (maxPrefetch == 0) return 0
        val count = finishedHandlers.get()
        if (count == 0L) return maxPrefetch
        val avgMs = totalHandlerMs.get() / count
        val safeBudgetMs = fallbackVisibility * 250L
        return if (avgMs * concurrency < safeBudgetMs) maxPrefetch else 0
    }

    val releaseJobs = ConcurrentHashMap.newKeySet<Job>()

    fun releaseMessages(messages: List<QueueMessage<T>>) {
        if (messages.isEmpty()) return
        for (msg in messages) {
            val rJob = workerScope.launch(start = CoroutineStart.LAZY) {
                try {
                    withContext(NonCancellable) {
                        queue.retry(msg.id, msg.lease, QueueRetryOptions(delayMs = 0L))
                    }
                } catch (_: Throwable) {
                }
            }
            rJob.invokeOnCompletion { releaseJobs.remove(rJob) }
            releaseJobs.add(rJob)
            rJob.start()
        }
    }

    val fetcherCount = if (concurrency <= 1) {
        1
    } else {
        min(CONSUME_MAX_FETCHERS, max(2, (concurrency + MAX_QUEUE_RECEIVE - 1) / MAX_QUEUE_RECEIVE))
    }

    val activeHandlers = ConcurrentHashMap.newKeySet<Job>()

    fun dispatchReadyLocked() {
        while (!stopped && inFlight < concurrency && readyBuffer.isNotEmpty()) {
            val message = readyBuffer.removeFirst()
            inFlight++
            lateinit var job: Job
            job = workerScope.launch(start = CoroutineStart.LAZY) {
                val activeLease = leaseExtender?.register(message.id, message.lease, message.expiresAt)
                val startedAt = System.nanoTime()
                var decision: QueueDecision = QueueDecision.Ack
                var thrown: Throwable? = null
                try {
                    decision = handler(message)
                } catch (cause: Throwable) {
                    thrown = cause
                } finally {
                    val elapsedMs = (System.nanoTime() - startedAt) / 1_000_000L
                    totalHandlerMs.addAndGet(elapsedMs)
                    finishedHandlers.incrementAndGet()
                    if (activeLease != null) {
                        leaseExtender.unregister(activeLease)
                    }
                }

                try {
                    if (activeLease != null && activeLease.lost.get()) {
                        return@launch
                    }
                    if (thrown is CancellationException && synchronized(stateLock) { stopped }) {
                        try {
                            withContext(NonCancellable) {
                                queue.retry(message.id, message.lease, QueueRetryOptions(delayMs = 0L))
                            }
                        } catch (_: Throwable) {
                        }
                        return@launch
                    }
                    if (thrown != null) {
                        failedCount.incrementAndGet()
                        options.onHandlerError?.invoke(thrown, message.id)
                        val retryDelay = retryDelayFor(options, message.attempt, thrown)
                        val errorText = truncateErrorText(thrown)
                        try {
                            withContext(NonCancellable) {
                                queue.retry(
                                    message.id,
                                    message.lease,
                                    QueueRetryOptions(
                                        delayMs = if (retryDelay > 0L) retryDelay else null,
                                        error = errorText,
                                    ),
                                )
                            }
                            retriedCount.incrementAndGet()
                        } catch (error: TerraScaleError) {
                            if (error.code == QUEUE_CODE_LEASE_LOST) {
                                if (activeLease == null || activeLease.lost.compareAndSet(false, true)) {
                                    leaseLostCount.incrementAndGet()
                                }
                            } else {
                                options.onError?.invoke(error)
                            }
                        }
                    } else if (decision is QueueDecision.Retry) {
                        val retryDelay = if (decision.delayMs > 0L) decision.delayMs else null
                        try {
                            withContext(NonCancellable) {
                                queue.retry(
                                    message.id,
                                    message.lease,
                                    QueueRetryOptions(delayMs = retryDelay),
                                )
                            }
                            retriedCount.incrementAndGet()
                        } catch (error: TerraScaleError) {
                            if (error.code == QUEUE_CODE_LEASE_LOST) {
                                if (activeLease == null || activeLease.lost.compareAndSet(false, true)) {
                                    leaseLostCount.incrementAndGet()
                                }
                            } else {
                                options.onError?.invoke(error)
                            }
                        }
                    } else {
                        ackBatcher.enqueue(message.ref)
                    }
                } finally {
                    activeHandlers.remove(job)
                    synchronized(stateLock) {
                        inFlight--
                        dispatchReadyLocked()
                    }
                    stateChanged.trySend(Unit)
                }
            }
            activeHandlers.add(job)
            job.start()
        }
    }

    val parentContext = currentCoroutineContext()
    val fetcherJobs = ArrayList<Job>(fetcherCount)
    val drainDone = Channel<Unit>(Channel.CONFLATED)

    for (f in 0 until fetcherCount) {
        fetcherJobs.add(
            workerScope.launch {
                var backoffMs = CONSUME_MIN_BACKOFF_MS
                while (parentContext.isActive) {
                    val reqLimit: Int
                    synchronized(stateLock) {
                        if (stopped) return@launch
                        val held = inFlight + readyBuffer.size + reservedFetch
                        val target = concurrency + allowedPrefetchLocked()
                        val remainingMax = if (maxMessages == Long.MAX_VALUE) {
                            Long.MAX_VALUE
                        } else {
                            maxMessages - (receivedCount.get() + reservedFetch)
                        }
                        if (remainingMax <= 0L) {
                            if (receivedCount.get() >= maxMessages) {
                                drainDone.trySend(Unit)
                                return@launch
                            }
                            reqLimit = 0
                        } else {
                            val room = min(MAX_QUEUE_RECEIVE.toLong(), min((target - held).toLong(), remainingMax)).toInt()
                            if (room > 0) {
                                reservedFetch += room
                                reqLimit = room
                            } else {
                                reqLimit = 0
                            }
                        }
                    }
                    if (reqLimit <= 0) {
                        withTimeoutOrNull(50L) {
                            stateChanged.receive()
                        }
                        continue
                    }

                    val messages = try {
                        queue.receive(
                            QueueReceiveOptions(
                                limit = reqLimit,
                                waitMs = waitMs,
                                visibilitySeconds = options.visibilitySeconds,
                            ),
                        )
                    } catch (_: CancellationException) {
                        synchronized(stateLock) {
                            reservedFetch -= reqLimit
                        }
                        stateChanged.trySend(Unit)
                        return@launch
                    } catch (error: TerraScaleError) {
                        synchronized(stateLock) {
                            reservedFetch -= reqLimit
                        }
                        if (error.kind == TerraScaleErrorKind.ABORTED || !parentContext.isActive) {
                            stateChanged.trySend(Unit)
                            return@launch
                        }
                        if (!error.isRetryable) {
                            fatalErrorRef.compareAndSet(null, error)
                            synchronized(stateLock) { stopped = true }
                            drainDone.trySend(Unit)
                            return@launch
                        }
                        options.onError?.invoke(error)
                        val wait = max(backoffMs, (error.retryAfterSeconds ?: 0) * 1000L)
                        backoffMs = min(CONSUME_MAX_BACKOFF_MS, backoffMs * 2L)
                        try {
                            delay(wait)
                        } catch (_: CancellationException) {
                            return@launch
                        }
                        continue
                    }

                    backoffMs = CONSUME_MIN_BACKOFF_MS
                    var toRelease: List<QueueMessage<T>>? = null
                    synchronized(stateLock) {
                        reservedFetch -= reqLimit
                        if (stopped || !parentContext.isActive) {
                            toRelease = messages
                        } else if (messages.isNotEmpty()) {
                            receivedCount.addAndGet(messages.size.toLong())
                            for (msg in messages) {
                                readyBuffer.addLast(msg)
                            }
                            dispatchReadyLocked()
                            if (receivedCount.get() >= maxMessages) {
                                drainDone.trySend(Unit)
                            }
                        }
                    }
                    val release = toRelease
                    if (release != null) {
                        releaseMessages(release)
                        return@launch
                    }
                    stateChanged.trySend(Unit)
                }
            },
        )
    }

    try {
        while (parentContext.isActive) {
            val done = synchronized(stateLock) { stopped || receivedCount.get() >= maxMessages }
            if (done) break
            withTimeoutOrNull(100L) {
                drainDone.receive()
            }
        }
    } finally {
        withContext(NonCancellable) {
            val bufferedToRelease = ArrayList<QueueMessage<T>>()
            synchronized(stateLock) {
                stopped = true
                while (readyBuffer.isNotEmpty()) {
                    bufferedToRelease.add(readyBuffer.removeFirst())
                }
            }
            for (fetcher in fetcherJobs) {
                fetcher.cancel()
            }
            for (fetcher in fetcherJobs) {
                fetcher.join()
            }
            if (bufferedToRelease.isNotEmpty()) {
                releaseMessages(bufferedToRelease)
            }
            for (handlerJob in activeHandlers.toList()) {
                handlerJob.join()
            }
            for (releaseJob in releaseJobs.toList()) {
                releaseJob.join()
            }
            extenderJob?.cancel()
            extenderJob?.join()
            ackBatcher.flushAndClose()
            workerScope.cancel()
            stateChanged.close()
            drainDone.close()
        }
    }

    fatalErrorRef.get()?.let { throw it }

    return QueueConsumeSummary(
        received = receivedCount.get(),
        acknowledged = acknowledgedCount.get(),
        retried = retriedCount.get(),
        failed = failedCount.get(),
        leaseLost = leaseLostCount.get(),
    )
}
