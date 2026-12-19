package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

data class TokenRequest(val refresh: Boolean)

fun interface TokenProvider {
    suspend fun getToken(request: TokenRequest): String?
}

private class OwnerCancelledException : Exception()

internal class TokenSource(private val provider: TokenProvider) {
    private val mutex = Mutex()
    private var current: CompletableDeferred<String?>? = null
    private var refreshing: CompletableDeferred<String?>? = null
    private var generation: Long = 0L
    private var lastGeneration: Long = 0L

    @Volatile
    private var lastValue: String? = null

    val last: String?
        get() = lastValue

    suspend fun get(): String? {
        while (true) {
            currentCoroutineContext().ensureActive()
            var owned = false
            var callGeneration = 0L
            val deferred: CompletableDeferred<String?> = mutex.withLock {
                refreshing?.let { return@withLock it }
                current?.let { return@withLock it }
                val created = CompletableDeferred<String?>()
                current = created
                callGeneration = ++generation
                owned = true
                created
            }
            if (!owned) {
                try {
                    return deferred.await()
                } catch (_: OwnerCancelledException) {
                    continue
                }
            }
            return executeAndComplete(deferred, refresh = false, callGeneration = callGeneration)
        }
    }

    suspend fun refresh(): String? {
        while (true) {
            currentCoroutineContext().ensureActive()
            var owned = false
            var callGeneration = 0L
            val deferred: CompletableDeferred<String?> = mutex.withLock {
                refreshing?.let { return@withLock it }
                val created = CompletableDeferred<String?>()
                refreshing = created
                callGeneration = ++generation
                owned = true
                created
            }
            if (!owned) {
                try {
                    return deferred.await()
                } catch (_: OwnerCancelledException) {
                    continue
                }
            }
            return executeAndComplete(deferred, refresh = true, callGeneration = callGeneration)
        }
    }

    private suspend fun executeAndComplete(
        deferred: CompletableDeferred<String?>,
        refresh: Boolean,
        callGeneration: Long,
    ): String? {
        try {
            val raw = provider.getToken(TokenRequest(refresh = refresh))
            val normalized = if (raw.isNullOrEmpty()) null else raw
            withContext(NonCancellable) {
                mutex.withLock {
                    if (callGeneration >= lastGeneration) {
                        lastGeneration = callGeneration
                        lastValue = normalized
                    }
                    if (refresh) {
                        if (refreshing === deferred) {
                            refreshing = null
                        }
                    } else if (current === deferred) {
                        current = null
                    }
                }
            }
            deferred.complete(normalized)
            return normalized
        } catch (ce: CancellationException) {
            withContext(NonCancellable) {
                mutex.withLock {
                    if (refresh) {
                        if (refreshing === deferred) {
                            refreshing = null
                        }
                    } else if (current === deferred) {
                        current = null
                    }
                }
                deferred.completeExceptionally(OwnerCancelledException())
            }
            throw ce
        } catch (error: TerraScaleError) {
            clearSlot(deferred, refresh)
            deferred.completeExceptionally(error)
            throw error
        } catch (cause: Throwable) {
            val wrapped = TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "token_unavailable",
                message = "The token provider failed: ${cause.message ?: cause}",
                cause = cause,
            )
            clearSlot(deferred, refresh)
            deferred.completeExceptionally(wrapped)
            throw wrapped
        }
    }

    private suspend fun clearSlot(deferred: CompletableDeferred<String?>, refresh: Boolean) {
        withContext(NonCancellable) {
            mutex.withLock {
                if (refresh) {
                    if (refreshing === deferred) {
                        refreshing = null
                    }
                } else if (current === deferred) {
                    current = null
                }
            }
        }
    }
}
