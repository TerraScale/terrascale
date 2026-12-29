package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.yield
import java.time.Instant
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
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
private const val CONSUME_MIN_EXTEND_DELAY_MS: Long = 500L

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

private fun computeExtendDelayMs(expiresAt: String, fallbackVisibilitySeconds: Int): Long {
    val parsed = try {
        Instant.parse(expiresAt).toEpochMilli()
    } catch (_: Exception) {
        null
    }
    val remaining = if (parsed != null) {
        parsed - System.currentTimeMillis()
    } else {
        fallbackVisibilitySeconds * 1000L
    }
    return (remaining / 2L).coerceAtLeast(CONSUME_MIN_EXTEND_DELAY_MS)
}

private class AckBatcher<T>(
    private val queue: QueueHandle<T>,
    private val concurrency: Int,
    private val inFlight: AtomicInteger,
    private val acknowledged: AtomicLong,
    private val leaseLost: AtomicLong,
    private val onError: ((TerraScaleError) -> Unit)?,
) {
    private val lock = Mutex()
    private val pending = ArrayDeque<QueueLeaseRef>()
    private val signal = Channel<Unit>(Channel.CONFLATED)
    @Volatile
    private var closed = false

    suspend fun enqueue(ref: QueueLeaseRef) {
        lock.withLock {
            pending.addLast(ref)
        }
        signal.trySend(Unit)
    }

    suspend fun run() {
        while (true) {
            signal.receive()
            if (concurrency > 1 && !closed) {
                val shouldYield = lock.withLock { pending.size in 1 until MAX_QUEUE_BATCH }
                if (shouldYield && inFlight.get() > 0) {
                    yield()
                }
            }
            drainAll()
            val done = lock.withLock { closed && pending.isEmpty() }
            if (done) {
                return
            }
        }
    }

    suspend fun closeAndFlush() {
        closed = true
        signal.trySend(Unit)
    }

    private suspend fun drainAll() {
        while (true) {
            val batch = lock.withLock {
                if (pending.isEmpty()) {
                    return@withLock null
                }
                val count = min(pending.size, MAX_QUEUE_BATCH)
                val out = ArrayList<QueueLeaseRef>(count)
                repeat(count) {
                    out.add(pending.removeFirst())
                }
                out
            } ?: return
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
            }
        }
    }
}

internal suspend fun <T> consumeQueue(
    queue: QueueHandle<T>,
    options: QueueConsumeOptions,
    handler: suspend (QueueMessage<T>) -> QueueDecision,
): QueueConsumeSummary {
    requireIntInRange("concurrency", options.concurrency, 1, MAX_QUEUE_RECEIVE)
    requireLongInRange("waitMs", options.waitMs, 0L, MAX_QUEUE_WAIT_MS)
    requireIntInRange("visibilitySeconds", options.visibilitySeconds, 1, MAX_QUEUE_VISIBILITY_SECONDS)
    if (options.maxMessages != null && options.maxMessages < 1L) {
        throw queueInvalid("maxMessages must be at least 1.")
    }

    val concurrency = options.concurrency
    val waitMs = options.waitMs
    val maxMessages = options.maxMessages ?: Long.MAX_VALUE
    val fallbackVisibility = options.visibilitySeconds ?: DEFAULT_QUEUE_VISIBILITY_SECONDS

    val receivedCount = AtomicLong(0L)
    val acknowledgedCount = AtomicLong(0L)
    val retriedCount = AtomicLong(0L)
    val failedCount = AtomicLong(0L)
    val leaseLostCount = AtomicLong(0L)
    val inFlight = AtomicInteger(0)

    val workerSupervisor = SupervisorJob()
    val workerScope = CoroutineScope(currentCoroutineContext().minusKey(Job) + workerSupervisor)
    val slotReleased = Channel<Unit>(Channel.CONFLATED)
    val ackBatcher = AckBatcher(queue, concurrency, inFlight, acknowledgedCount, leaseLostCount, options.onError)
    val flusherJob = workerScope.launch { ackBatcher.run() }

    val runningJobs = ArrayList<Job>(concurrency)
    var fatalError: TerraScaleError? = null
    var backoffMs = CONSUME_MIN_BACKOFF_MS

    try {
        while (currentCoroutineContext().isActive && receivedCount.get() < maxMessages) {
            runningJobs.removeAll { !it.isActive }
            val currentRunning = inFlight.get()
            if (currentRunning >= concurrency) {
                slotReleased.receive()
                continue
            }
            val remainingTotal = maxMessages - receivedCount.get()
            val room = min((concurrency - currentRunning).toLong(), remainingTotal).toInt()
            val messages = try {
                queue.receive(
                    QueueReceiveOptions(
                        limit = room,
                        waitMs = waitMs,
                        visibilitySeconds = options.visibilitySeconds,
                    ),
                )
            } catch (_: CancellationException) {
                break
            } catch (error: TerraScaleError) {
                if (error.kind == TerraScaleErrorKind.ABORTED || !currentCoroutineContext().isActive) {
                    break
                }
                if (!error.isRetryable) {
                    fatalError = error
                    break
                }
                options.onError?.invoke(error)
                val wait = maxOf(backoffMs, (error.retryAfterSeconds ?: 0) * 1000L)
                backoffMs = min(CONSUME_MAX_BACKOFF_MS, backoffMs * 2L)
                try {
                    delay(wait)
                } catch (_: CancellationException) {
                    break
                }
                continue
            }

            backoffMs = CONSUME_MIN_BACKOFF_MS
            for (message in messages) {
                receivedCount.incrementAndGet()
                inFlight.incrementAndGet()
                val job = workerScope.launch {
                    val lost = AtomicBoolean(false)
                    val extenderJob = if (options.autoExtend) {
                        launch {
                            var expiresAt = message.expiresAt
                            while (isActive) {
                                val sleepMs = computeExtendDelayMs(expiresAt, fallbackVisibility)
                                delay(sleepMs)
                                try {
                                    val extended = queue.extend(
                                        message.id,
                                        message.lease,
                                        if (options.visibilitySeconds != null) {
                                            QueueExtendOptions(visibilitySeconds = options.visibilitySeconds)
                                        } else {
                                            null
                                        },
                                    )
                                    expiresAt = extended.expiresAt ?: Instant.now().plusMillis(sleepMs * 2L).toString()
                                } catch (ce: CancellationException) {
                                    throw ce
                                } catch (error: TerraScaleError) {
                                    if (error.code == QUEUE_CODE_LEASE_LOST) {
                                        lost.set(true)
                                        leaseLostCount.incrementAndGet()
                                        return@launch
                                    }
                                    options.onError?.invoke(error)
                                    expiresAt = Instant.now().plusMillis(CONSUME_EXTEND_RETRY_MS * 2L).toString()
                                }
                            }
                        }
                    } else {
                        null
                    }

                    var decision: QueueDecision = QueueDecision.Ack
                    var thrown: Throwable? = null
                    try {
                        decision = handler(message)
                    } catch (cause: Throwable) {
                        thrown = cause
                    } finally {
                        extenderJob?.cancel()
                        extenderJob?.join()
                    }

                    try {
                        if (lost.get()) {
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
                                    leaseLostCount.incrementAndGet()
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
                                    leaseLostCount.incrementAndGet()
                                } else {
                                    options.onError?.invoke(error)
                                }
                            }
                        } else {
                            ackBatcher.enqueue(message.ref)
                        }
                    } finally {
                        inFlight.decrementAndGet()
                        slotReleased.trySend(Unit)
                    }
                }
                runningJobs.add(job)
            }
        }
    } finally {
        withContext(NonCancellable) {
            for (job in runningJobs) {
                job.join()
            }
            ackBatcher.closeAndFlush()
            flusherJob.join()
            workerScope.cancel()
            slotReleased.close()
        }
    }

    fatalError?.let { throw it }

    return QueueConsumeSummary(
        received = receivedCount.get(),
        acknowledged = acknowledgedCount.get(),
        retried = retriedCount.get(),
        failed = failedCount.get(),
        leaseLost = leaseLostCount.get(),
    )
}
