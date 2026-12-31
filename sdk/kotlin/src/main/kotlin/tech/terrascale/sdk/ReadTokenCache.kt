package tech.terrascale.sdk

import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.longOrNull
import java.nio.charset.StandardCharsets
import java.util.Base64

const val READ_TOKEN_HEADER: String = "x-terrascale-read-token"

private const val EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS: Long = 30L

internal data class CachedReadToken(
    val projectId: String,
    val token: String,
    val expiresAtSeconds: Long,
)

internal fun parseEdgeReadToken(raw: String?): CachedReadToken? {
    if (raw.isNullOrEmpty() || !isValidHeaderValue(raw)) {
        return null
    }
    val dot1 = raw.indexOf('.')
    if (dot1 != 2 || raw[0] != 'v' || raw[1] != '0') {
        return null
    }
    val dot2 = raw.indexOf('.', dot1 + 1)
    if (dot2 <= dot1 + 1 || dot2 >= raw.length - 1 || raw.indexOf('.', dot2 + 1) >= 0) {
        return null
    }
    val payload = raw.substring(dot1 + 1, dot2)
    val decoded = try {
        String(Base64.getUrlDecoder().decode(payload), StandardCharsets.UTF_8)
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

    @Volatile
    private var empty: Boolean = true

    fun get(projectKey: String, bearer: String?, nowSeconds: Long = System.currentTimeMillis() / 1000L): CachedReadToken? {
        if (empty) {
            return null
        }
        return synchronized(lock) {
            if (bearer != owner) {
                return null
            }
            val entry = entries[projectKey] ?: return null
            if (entry.expiresAtSeconds > nowSeconds + EDGE_READ_TOKEN_REFRESH_MARGIN_SECONDS) {
                entry
            } else {
                entries.remove(projectKey)
                empty = entries.isEmpty()
                null
            }
        }
    }

    fun observe(
        raw: String?,
        inferredProject: Boolean,
        bearer: String?,
        nowSeconds: Long = System.currentTimeMillis() / 1000L,
    ) {
        if (raw.isNullOrEmpty()) {
            return
        }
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
            empty = entries.isEmpty()
        }
    }

    fun evict(projectKey: String, token: String) {
        if (empty) {
            return
        }
        synchronized(lock) {
            val current = entries[projectKey]
            if (current != null && current.token == token) {
                entries.remove(projectKey)
            }
            if (projectKey.isEmpty()) {
                val it = entries.entries.iterator()
                while (it.hasNext()) {
                    if (it.next().value.token == token) {
                        it.remove()
                    }
                }
                empty = entries.isEmpty()
                return
            }
            val inferred = entries[""]
            if (inferred != null && inferred.token == token) {
                entries.remove("")
            }
            empty = entries.isEmpty()
        }
    }

    fun clear() {
        if (empty) {
            return
        }
        synchronized(lock) {
            entries.clear()
            empty = true
        }
    }

    private fun putLocked(key: String, entry: CachedReadToken) {
        val existing = entries[key]
        if (existing == null || entry.expiresAtSeconds >= existing.expiresAtSeconds) {
            entries[key] = entry
        }
    }
}

private fun nextSlash(path: String, start: Int, end: Int): Int {
    var i = start
    while (i < end) {
        if (path[i] == '/') {
            return i
        }
        i++
    }
    return -1
}

internal fun eligibleReadProjectKey(method: String, path: String): String? {
    if (method != "GET") {
        return null
    }
    val len = path.length
    if (len < 30 || path[0] != '/') {
        return null
    }
    var end = len
    var q = 0
    while (q < len) {
        if (path[q] == '?') {
            end = q
            break
        }
        q++
    }
    var pos = 0
    var projectStart = -1
    var projectEnd = -1
    val c1 = path[1]
    if (c1 == 'p') {
        if (end <= 10 || !path.startsWith("/projects/")) {
            return null
        }
        projectStart = 10
        val slash = nextSlash(path, 10, end)
        if (slash <= 10) {
            return null
        }
        projectEnd = slash
        pos = slash
    } else if (c1 != 'd') {
        return null
    }
    if (end - pos < 11 || !path.startsWith("/databases/", pos)) {
        return null
    }
    val dbStart = pos + 11
    val dbSlash = nextSlash(path, dbStart, end)
    if (dbSlash <= dbStart || path.startsWith("tsdb_", dbStart)) {
        return null
    }
    if (end - dbSlash < 13 || !path.startsWith("/collections/", dbSlash)) {
        return null
    }
    val colStart = dbSlash + 13
    val colSlash = nextSlash(path, colStart, end)
    if (colSlash <= colStart) {
        return null
    }
    val tailStart = colSlash + 1
    val tailLen = end - tailStart
    val tailValid = when (tailLen) {
        5 -> path.startsWith("count", tailStart)
        6 -> path.startsWith("search", tailStart)
        9 -> path.startsWith("documents", tailStart)
        else -> tailLen > 10 && path.startsWith("documents/", tailStart) && nextSlash(path, tailStart + 10, end) < 0
    }
    if (!tailValid) {
        return null
    }
    if (projectStart < 0) {
        return ""
    }
    return percentDecodeSegment(path, projectStart, projectEnd)
}

internal fun isInferredProjectPath(path: String): Boolean = path.startsWith("/databases/")

private fun percentDecodeSegment(value: String, start: Int, end: Int): String {
    var i = start
    while (i < end) {
        if (value[i] == '%') {
            return percentDecodeSlow(value, start, end, i)
        }
        i++
    }
    return value.substring(start, end)
}

private fun percentDecodeSlow(value: String, start: Int, end: Int, firstPct: Int): String {
    val maxBytes = (end - start) * 3
    val out = ByteArray(maxBytes)
    var outLen = 0
    var i = start
    while (i < firstPct) {
        val ch = value[i]
        outLen = writeUtf8Char(out, outLen, ch, value, i, end)
        i += if (Character.isHighSurrogate(ch) && i + 1 < end && Character.isLowSurrogate(value[i + 1])) 2 else 1
    }
    while (i < end) {
        val ch = value[i]
        if (ch == '%' && i + 2 < end) {
            val hi = hexDigit(value[i + 1])
            val lo = hexDigit(value[i + 2])
            if (hi >= 0 && lo >= 0) {
                out[outLen++] = ((hi shl 4) or lo).toByte()
                i += 3
                continue
            }
        }
        outLen = writeUtf8Char(out, outLen, ch, value, i, end)
        i += if (Character.isHighSurrogate(ch) && i + 1 < end && Character.isLowSurrogate(value[i + 1])) 2 else 1
    }
    return String(out, 0, outLen, StandardCharsets.UTF_8)
}

private fun writeUtf8Char(out: ByteArray, pos: Int, ch: Char, value: String, idx: Int, end: Int): Int {
    val code = ch.code
    var p = pos
    if (code < 0x80) {
        out[p++] = code.toByte()
    } else if (code < 0x800) {
        out[p++] = (0xC0 or (code ushr 6)).toByte()
        out[p++] = (0x80 or (code and 0x3F)).toByte()
    } else if (Character.isHighSurrogate(ch) && idx + 1 < end && Character.isLowSurrogate(value[idx + 1])) {
        val cp = Character.toCodePoint(ch, value[idx + 1])
        out[p++] = (0xF0 or (cp ushr 18)).toByte()
        out[p++] = (0x80 or ((cp ushr 12) and 0x3F)).toByte()
        out[p++] = (0x80 or ((cp ushr 6) and 0x3F)).toByte()
        out[p++] = (0x80 or (cp and 0x3F)).toByte()
    } else if (Character.isSurrogate(ch)) {
        out[p++] = '?'.code.toByte()
    } else {
        out[p++] = (0xE0 or (code ushr 12)).toByte()
        out[p++] = (0x80 or ((code ushr 6) and 0x3F)).toByte()
        out[p++] = (0x80 or (code and 0x3F)).toByte()
    }
    return p
}

private fun hexDigit(ch: Char): Int = when (ch) {
    in '0'..'9' -> ch - '0'
    in 'a'..'f' -> ch - 'a' + 10
    in 'A'..'F' -> ch - 'A' + 10
    else -> -1
}
