package tech.terrascale.sdk

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.coroutineScope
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

private const val CONSUME_MIN_BACKOFF_MS: Long = 100L
private const val CONSUME_STOP_GRACE_MS: Long = 2_000L
private const val CONSUME_MAX_BACKOFF_MS: Long = 5_000L
private const val CONSUME_MAX_RETRY_DELAY_MS: Long = 300_000L
private const val CONSUME_EXTEND_RETRY_MS: Long = 1_000L
private const val CONSUME_MIN_EXTEND_DELAY_MS: Long = 500L
private const val CONSUME_ACK_MAX_IN_FLIGHT: Int = 10
private const val CONSUME_ACK_BATCH_THRESHOLD: Int = 100
private const val CONSUME_MAX_RECEIVERS: Int = 12
private const val CONSUME_MAX_AHEAD: Int = 4_000
private const val CONSUME_AHEAD_TIME_NANOS: Long = 500_000_000L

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

private class QueuedItem<T>(
    val message: QueueMessage<T>,
    val activeLease: ActiveLease?,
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

    private val renewalSlots = Semaphore(16)

    fun registerBatch(messages: List<QueueMessage<T>>, ready: ArrayDeque<QueuedItem<T>>) {
        var lastExpiry: String? = null
        var nextAt = 0L
        var earliest = Long.MAX_VALUE
        for (msg in messages) {
            if (lastExpiry != msg.expiresAt || msg.expiresAt.isEmpty()) {
                lastExpiry = msg.expiresAt
                nextAt = computeNextExtendAtMs(msg.expiresAt, fallbackVisibility)
                earliest = min(earliest, nextAt)
            }
            val active = ActiveLease(id = msg.id, lease = msg.lease, nextExtendAtMs = nextAt)
            leases[msg.id] = active
            ready.addLast(QueuedItem(msg, active))
        }
        if (earliest - System.currentTimeMillis() <= 2_000L) wakeup.trySend(Unit)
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
                    renewalSlots.acquire()
                    active.extending = true
                    scope.launch {
                        try {
                            extendOne(active)
                        } finally {
                            renewalSlots.release()
                        }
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
    private var closing = false
    private val idleSignal = Channel<Unit>(Channel.CONFLATED)

    fun enqueue(ref: QueueLeaseRef) {
        val batch: List<QueueLeaseRef>?
        synchronized(lock) {
            pending.addLast(ref)
            batch = popBatchIfEligibleLocked()
        }
        if (batch != null) {
            dispatch(batch)
        }
    }

    suspend fun flushAndClose() {
        val toSend = ArrayList<List<QueueLeaseRef>>()
        synchronized(lock) {
            closing = true
            while (true) {
                val batch = popBatchIfEligibleLocked() ?: break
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

    private fun popBatchIfEligibleLocked(): List<QueueLeaseRef>? {
        if (pending.isEmpty()) {
            return null
        }
        val canSend = inFlight == 0 ||
            (inFlight < CONSUME_ACK_MAX_IN_FLIGHT && (closing || pending.size >= CONSUME_ACK_BATCH_THRESHOLD))
        if (!canSend) {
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
                    next = popBatchIfEligibleLocked()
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

private fun isTransientReceiveError(error: TerraScaleError): Boolean {
    if (error.isRetryable) {
        return true
    }
    if (NON_RETRYABLE_ERROR_CODES.contains(error.code)) {
        return false
    }
    return error.kind == TerraScaleErrorKind.NETWORK ||
        error.kind == TerraScaleErrorKind.TIMEOUT ||
        (error.kind == TerraScaleErrorKind.HTTP &&
            (error.status == 429 || error.status == 502 || error.status == 503 || error.status == 504))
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
    val base = concurrency + min(concurrency, MAX_QUEUE_RECEIVE)
    val ceiling = max(base, CONSUME_MAX_AHEAD)

    val receivedCount = AtomicLong(0L)
    val acknowledgedCount = AtomicLong(0L)
    val retriedCount = AtomicLong(0L)
    val failedCount = AtomicLong(0L)
    val leaseLostCount = AtomicLong(0L)
    val handlerNanos = AtomicLong(0L)
    val backlog = AtomicBoolean(false)

    val stateLock = Any()
    var inFlight = 0
    var requested = 0
    var stopFetching = false
    var cancelled = false
    val readyBuffer = ArrayDeque<QueuedItem<T>>()
    val wakeMain = Channel<Unit>(Channel.CONFLATED)
    val wakeExtra = Channel<Unit>(CONSUME_MAX_RECEIVERS - 1)
    val drainDone = Channel<Unit>(Channel.CONFLATED)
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

    fun wakeReceivers() {
        wakeMain.trySend(Unit)
        if (backlog.get()) {
            wakeExtra.trySend(Unit)
        }
    }

    fun wakeAll() {
        wakeMain.trySend(Unit)
        repeat(CONSUME_MAX_RECEIVERS - 1) {
            wakeExtra.trySend(Unit)
        }
    }

    fun capacity(): Int {
        val spent = handlerNanos.get()
        if (spent <= 0L || ceiling == base) {
            return base
        }
        val ahead = (concurrency.toLong() * CONSUME_AHEAD_TIME_NANOS) / spent
        return min(max(ahead, base.toLong()), ceiling.toLong()).toInt()
    }

    fun observeHandler(spentNanos: Long) {
        val sample = max(spentNanos, 1L)
        while (true) {
            val last = handlerNanos.get()
            val next = when {
                last <= 0L -> sample
                sample < last -> max(last - (last - sample) / 8L, 1L)
                else -> last + (sample - last + 1L) / 2L
            }
            if (handlerNanos.compareAndSet(last, next)) {
                return
            }
        }
    }

    fun reserveSlotsLocked(): Int {
        val held = requested + readyBuffer.size + inFlight
        val cap = capacity()
        var take = min(MAX_QUEUE_RECEIVE, cap - held)
        if (maxMessages != Long.MAX_VALUE) {
            val remaining = maxMessages - (receivedCount.get() + requested)
            if (remaining < take.toLong()) {
                take = remaining.toInt()
            }
        }
        if (take <= 0) {
            return 0
        }
        val threshold = min(MAX_QUEUE_RECEIVE, (cap + 1) / 2)
        if (held > 0 && take < threshold) {
            if (maxMessages == Long.MAX_VALUE) {
                return 0
            }
            val remaining = maxMessages - (receivedCount.get() + requested)
            if (remaining >= threshold.toLong()) {
                return 0
            }
        }
        requested += take
        return take
    }

    val receiveScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    val releaseJobs = ConcurrentHashMap.newKeySet<Job>()

    fun releaseMessages(messages: List<QueueMessage<T>>) {
        if (messages.isEmpty()) return
        for (part in messages.chunked(MAX_QUEUE_BATCH)) {
            val rJob = workerScope.launch(start = CoroutineStart.LAZY) {
                withContext(NonCancellable) { handBack(queue, part) }
            }
            rJob.invokeOnCompletion { releaseJobs.remove(rJob) }
            releaseJobs.add(rJob)
            rJob.start()
        }
    }

    val activeHandlers = ConcurrentHashMap.newKeySet<Job>()

    fun dispatchReadyLocked() {
        while (!cancelled && inFlight < concurrency && readyBuffer.isNotEmpty()) {
            val item = readyBuffer.removeFirst()
            val message = item.message
            val activeLease = item.activeLease
            if (activeLease != null && activeLease.lost.get()) {
                leaseExtender?.unregister(activeLease)
                continue
            }
            inFlight++
            lateinit var job: Job
            job = workerScope.launch(start = CoroutineStart.LAZY) {
                val startedAt = System.nanoTime()
                var decision: QueueDecision = QueueDecision.Ack
                var thrown: Throwable? = null
                try {
                    decision = handler(message)
                } catch (cause: Throwable) {
                    thrown = cause
                } finally {
                    observeHandler(System.nanoTime() - startedAt)
                    if (activeLease != null) {
                        leaseExtender?.unregister(activeLease)
                    }
                }

                try {
                    if (activeLease != null && activeLease.lost.get()) {
                        return@launch
                    }
                    if (thrown is CancellationException && synchronized(stateLock) { cancelled }) {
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
                        if (stopFetching && readyBuffer.isEmpty() && inFlight == 0) {
                            drainDone.trySend(Unit)
                        }
                    }
                    wakeReceivers()
                }
            }
            activeHandlers.add(job)
            job.start()
        }
    }

    val parentContext = currentCoroutineContext()
    val receiverJobs = ArrayList<Job>(CONSUME_MAX_RECEIVERS)

    for (r in 0 until CONSUME_MAX_RECEIVERS) {
        val extra = r > 0
        val recvWait = if (extra) 0L else waitMs
        val wake = if (extra) wakeExtra else wakeMain
        receiverJobs.add(
            workerScope.launch {
                var failures = 0
                while (parentContext.isActive) {
                    val reqLimit: Int
                    synchronized(stateLock) {
                        if (stopFetching) return@launch
                        if (receivedCount.get() >= maxMessages) {
                            stopFetching = true
                            wakeAll()
                            return@launch
                        }
                        reqLimit = if (!extra || backlog.get()) reserveSlotsLocked() else 0
                    }
                    if (reqLimit <= 0) {
                        wake.receive()
                        continue
                    }

                    val call = receiveScope.async {
                        queue.receive(
                            QueueReceiveOptions(
                                limit = reqLimit,
                                waitMs = recvWait,
                                visibilitySeconds = options.visibilitySeconds,
                            ),
                        )
                    }
                    val messages = try {
                        call.await()
                    } catch (_: CancellationException) {
                        withContext(NonCancellable) {
                            if (extra || backlog.get()) {
                                val late = withTimeoutOrNull(CONSUME_STOP_GRACE_MS) { runCatching { call.await() }.getOrNull() }
                                if (late != null) releaseMessages(late)
                            }
                            call.cancel()
                        }
                        synchronized(stateLock) {
                            requested -= reqLimit
                        }
                        wakeAll()
                        return@launch
                    } catch (error: TerraScaleError) {
                        synchronized(stateLock) {
                            requested -= reqLimit
                        }
                        if (error.kind == TerraScaleErrorKind.ABORTED || !parentContext.isActive) {
                            wakeAll()
                            return@launch
                        }
                        if (!isTransientReceiveError(error)) {
                            fatalErrorRef.compareAndSet(null, error)
                            synchronized(stateLock) {
                                stopFetching = true
                                cancelled = true
                            }
                            wakeAll()
                            drainDone.trySend(Unit)
                            return@launch
                        }
                        options.onError?.invoke(error)
                        failures++
                        val backoff = min(CONSUME_MAX_BACKOFF_MS, CONSUME_MIN_BACKOFF_MS shl min(failures, 6))
                        val wait = max(backoff, (error.retryAfterSeconds ?: 0) * 1000L)
                        try {
                            delay(wait)
                        } catch (_: CancellationException) {
                            return@launch
                        }
                        continue
                    }

                    failures = 0
                    backlog.set(messages.size == reqLimit)
                    var toRelease: List<QueueMessage<T>>? = null
                    synchronized(stateLock) {
                        requested -= reqLimit
                        if (cancelled || !parentContext.isActive) {
                            toRelease = messages
                        } else if (messages.isNotEmpty()) {
                            receivedCount.addAndGet(messages.size.toLong())
                            if (leaseExtender != null) {
                                leaseExtender.registerBatch(messages, readyBuffer)
                            } else {
                                for (msg in messages) readyBuffer.addLast(QueuedItem(msg, null))
                            }
                            dispatchReadyLocked()
                            if (receivedCount.get() >= maxMessages) {
                                stopFetching = true
                                wakeAll()
                                if (readyBuffer.isEmpty() && inFlight == 0) {
                                    drainDone.trySend(Unit)
                                }
                                return@launch
                            }
                        }
                    }
                    val release = toRelease
                    if (release != null) {
                        releaseMessages(release)
                        wakeAll()
                        return@launch
                    }
                    wakeReceivers()
                }
            },
        )
    }

    try {
        while (parentContext.isActive) {
            val done = synchronized(stateLock) {
                cancelled || (stopFetching && readyBuffer.isEmpty() && inFlight == 0)
            }
            if (done) break
            withTimeoutOrNull(100L) {
                drainDone.receive()
            }
        }
    } finally {
        withContext(NonCancellable) {
            val bufferedToRelease = ArrayList<QueueMessage<T>>()
            synchronized(stateLock) {
                stopFetching = true
                if (!parentContext.isActive || fatalErrorRef.get() != null) {
                    cancelled = true
                }
                if (cancelled) {
                    while (readyBuffer.isNotEmpty()) {
                        val item = readyBuffer.removeFirst()
                        if (item.activeLease != null) {
                            leaseExtender?.unregister(item.activeLease)
                        }
                        bufferedToRelease.add(item.message)
                    }
                } else {
                    dispatchReadyLocked()
                }
            }
            wakeAll()
            for (receiver in receiverJobs) {
                receiver.cancel()
            }
            for (receiver in receiverJobs) {
                receiver.join()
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
            receiveScope.cancel()
            wakeMain.close()
            wakeExtra.close()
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

private suspend fun <T> handBack(queue: QueueHandle<T>, messages: List<QueueMessage<T>>) {
    try {
        queue.release(messages.map { it.ref })
    } catch (error: TerraScaleError) {
        if (error.status != 404 && error.status != 405) return
        val slots = Semaphore(16)
        coroutineScope {
            for (message in messages) {
                launch {
                    slots.withPermit {
                        runCatching { queue.retry(message.id, message.lease, QueueRetryOptions(delayMs = 0L)) }
                    }
                }
            }
        }
    }
}
