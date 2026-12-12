package tech.terrascale.sdk

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

data class TokenRequest(val refresh: Boolean)

fun interface TokenProvider {
    suspend fun getToken(request: TokenRequest): String?
}

internal class TokenSource(private val provider: TokenProvider) {
    private val mutex = Mutex()
    private var current: CompletableDeferred<String?>? = null
    private var refreshing: CompletableDeferred<String?>? = null

    @Volatile
    private var lastValue: String? = null

    val last: String?
        get() = lastValue

    suspend fun get(): String? {
        var owned = false
        val deferred: CompletableDeferred<String?> = mutex.withLock {
            refreshing?.let { return@withLock it }
            current?.let { return@withLock it }
            val created = CompletableDeferred<String?>()
            current = created
            owned = true
            created
        }
        if (!owned) {
            return deferred.await()
        }
        return executeAndComplete(deferred, refresh = false)
    }

    suspend fun refresh(): String? {
        var owned = false
        val deferred: CompletableDeferred<String?> = mutex.withLock {
            refreshing?.let { return@withLock it }
            val created = CompletableDeferred<String?>()
            refreshing = created
            owned = true
            created
        }
        if (!owned) {
            return deferred.await()
        }
        return executeAndComplete(deferred, refresh = true)
    }

    private suspend fun executeAndComplete(
        deferred: CompletableDeferred<String?>,
        refresh: Boolean,
    ): String? {
        try {
            val raw = provider.getToken(TokenRequest(refresh = refresh))
            val normalized = if (raw.isNullOrEmpty()) null else raw
            lastValue = normalized
            deferred.complete(normalized)
            return normalized
        } catch (ce: CancellationException) {
            deferred.cancel(ce)
            throw ce
        } catch (error: TerraScaleError) {
            deferred.completeExceptionally(error)
            throw error
        } catch (cause: Throwable) {
            val wrapped = TerraScaleError(
                kind = TerraScaleErrorKind.NETWORK,
                code = "token_unavailable",
                message = "The token provider failed: ${cause.message ?: cause}",
                cause = cause,
            )
            deferred.completeExceptionally(wrapped)
            throw wrapped
        } finally {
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
}
