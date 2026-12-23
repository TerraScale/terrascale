package tech.terrascale.sdk

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.longOrNull
import java.io.ByteArrayOutputStream
import java.nio.charset.StandardCharsets
import java.util.Base64

const val READ_TOKEN_HEADER: String = "x-terrascale-read-token"

private const val EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS: Long = 30L
private val ELIGIBLE_READ_PATH_REGEX = Regex(
    "^(?:/projects/([^/?]+))?/databases/[^/?]+/collections/[^/?]+/(?:documents(?:/[^/?]+)?|count|search)$",
)

internal data class CachedReadToken(
    val projectId: String,
    val token: String,
    val expiresAtSeconds: Long,
)

internal fun parseEdgeReadToken(raw: String?): CachedReadToken? {
    if (raw.isNullOrEmpty() || raw.contains('\r') || raw.contains('\n') || !isValidHeaderValue(raw)) {
        return null
    }
    val parts = raw.split('.')
    if (parts.size != 3 || parts[0] != "v0" || parts[1].isEmpty() || parts[2].isEmpty()) {
        return null
    }
    val decoded = try {
        String(Base64.getUrlDecoder().decode(parts[1]), StandardCharsets.UTF_8)
    } catch (_: IllegalArgumentException) {
        return null
    }
    val obj = try {
        defaultTerraScaleJson.parseToJsonElement(decoded) as? JsonObject
    } catch (_: Exception) {
        return null
    } ?: return null
    val projectId = (obj["p"] as? JsonPrimitive)?.takeIf { it.isString }?.content
    val scope = (obj["s"] as? JsonPrimitive)?.takeIf { it.isString }?.content
    val expPrimitive = obj["exp"] as? JsonPrimitive
    val exp = if (expPrimitive != null && !expPrimitive.isString && expPrimitive.booleanOrNull == null) {
        expPrimitive.longOrNull
    } else {
        null
    }
    if (projectId.isNullOrEmpty() || scope != "read" || exp == null || exp <= 0L) {
        return null
    }
    return CachedReadToken(projectId = projectId, token = raw, expiresAtSeconds = exp)
}

internal class ReadTokenCache {
    private val lock = Any()
    private val entries = HashMap<String, CachedReadToken>()
    private var owner: String? = null

    fun get(projectKey: String, bearer: String?, nowSeconds: Long = System.currentTimeMillis() / 1000L): CachedReadToken? =
        synchronized(lock) {
            if (bearer != owner) {
                return null
            }
            val entry = entries[projectKey] ?: return null
            if (entry.expiresAtSeconds > nowSeconds + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS) {
                entry
            } else {
                entries.remove(projectKey)
                null
            }
        }

    fun observe(
        raw: String?,
        inferredProject: Boolean,
        bearer: String?,
        nowSeconds: Long = System.currentTimeMillis() / 1000L,
    ) {
        val entry = parseEdgeReadToken(raw) ?: return
        if (entry.expiresAtSeconds <= nowSeconds + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS) {
            return
        }
        synchronized(lock) {
            if (bearer != owner) {
                entries.clear()
                owner = bearer
            }
            putLocked(entry.projectId, entry)
            if (inferredProject) {
                putLocked("", entry)
            }
        }
    }

    fun evict(projectKey: String, token: String) {
        synchronized(lock) {
            val current = entries[projectKey]
            if (current != null && current.token == token) {
                entries.remove(projectKey)
            }
            if (projectKey.isEmpty()) {
                val staleKeys = entries.filterValues { it.token == token }.keys.toList()
                for (key in staleKeys) {
                    entries.remove(key)
                }
                return
            }
            val inferred = entries[""]
            if (inferred != null && inferred.token == token) {
                entries.remove("")
            }
        }
    }

    fun clear() {
        synchronized(lock) {
            entries.clear()
        }
    }

    private fun putLocked(key: String, entry: CachedReadToken) {
        val existing = entries[key]
        if (existing == null || entry.expiresAtSeconds >= existing.expiresAtSeconds) {
            entries[key] = entry
        }
    }
}

internal fun eligibleReadProjectKey(method: String, path: String): String? {
    if (method != "GET") {
        return null
    }
    val route = path.substringBefore('?')
    val match = ELIGIBLE_READ_PATH_REGEX.matchEntire(route) ?: return null
    val segment = match.groupValues[1]
    if (segment.isEmpty()) {
        return ""
    }
    return percentDecodeSegment(segment)
}

internal fun isInferredProjectPath(path: String): Boolean = path.startsWith("/databases/")

private fun percentDecodeSegment(value: String): String {
    if (!value.contains('%')) {
        return value
    }
    val out = ByteArrayOutputStream(value.length)
    var i = 0
    while (i < value.length) {
        val ch = value[i]
        if (ch == '%' && i + 2 < value.length) {
            val hi = hexDigit(value[i + 1])
            val lo = hexDigit(value[i + 2])
            if (hi >= 0 && lo >= 0) {
                out.write((hi shl 4) or lo)
                i += 3
                continue
            }
        }
        val bytes = ch.toString().toByteArray(StandardCharsets.UTF_8)
        out.write(bytes, 0, bytes.size)
        i++
    }
    return String(out.toByteArray(), StandardCharsets.UTF_8)
}

private fun hexDigit(ch: Char): Int = when (ch) {
    in '0'..'9' -> ch - '0'
    in 'a'..'f' -> ch - 'a' + 10
    in 'A'..'F' -> ch - 'A' + 10
    else -> -1
}
