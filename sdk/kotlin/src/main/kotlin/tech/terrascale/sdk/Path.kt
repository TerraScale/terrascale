package tech.terrascale.sdk

import kotlinx.serialization.json.JsonPrimitive
import java.net.URI
import java.nio.charset.StandardCharsets
import java.util.Locale

private val headerNameRegex = Regex("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$")
private val hexDigits = "0123456789ABCDEF".toCharArray()

internal fun isValidHeaderName(name: String): Boolean = headerNameRegex.matches(name)

internal fun isValidHeaderValue(value: String): Boolean {
    for (i in 0 until value.length) {
        val code = value[i].code
        val allowed = code == 0x09 || (code in 0x20..0x7E) || (code in 0x80..0xFF)
        if (!allowed) {
            return false
        }
    }
    return true
}

internal fun trimTrailingSlashes(value: String): String {
    var end = value.length
    while (end > 0 && value[end - 1] == '/') {
        end--
    }
    return if (end == value.length) value else value.substring(0, end)
}

internal fun validateAndNormalizeBaseUrl(rawUrl: String): String {
    val trimmed = trimTrailingSlashes(rawUrl.trim())
    val uri = try {
        URI(trimmed)
    } catch (_: Exception) {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "invalid_request",
            message = "Base URL must be a valid http or https URL.",
        )
    }
    val scheme = uri.scheme?.lowercase(Locale.ROOT)
    if ((scheme != "http" && scheme != "https") || uri.host.isNullOrEmpty()) {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "invalid_request",
            message = "Base URL must be a valid http or https URL.",
        )
    }
    return trimmed
}

internal fun pathSegmentProblem(segment: String): String? {
    if (segment.isEmpty()) {
        return "empty path segments are not allowed."
    }
    if (segment == "." || segment == "..") {
        return "'.' and '..' path segments are not allowed."
    }
    if (segment.contains('\\')) {
        return "backslashes are not allowed."
    }
    var i = 0
    while (i < segment.length) {
        val ch = segment[i]
        val code = ch.code
        if (code <= 0x1F || code == 0x7F) {
            return "control characters are not allowed."
        }
        if (Character.isSurrogate(ch)) {
            if (!Character.isHighSurrogate(ch) || i + 1 >= segment.length || !Character.isLowSurrogate(segment[i + 1])) {
                return "lone UTF-16 surrogates are not allowed."
            }
            i += 2
            continue
        }
        i++
    }
    return null
}

internal fun encodePathSegment(segment: String): String {
    val problem = pathSegmentProblem(segment)
    if (problem != null) {
        throw TerraScaleError(
            kind = TerraScaleErrorKind.INVALID,
            code = "validation_error",
            message = "Invalid path segment ${JsonPrimitive(segment)}: $problem",
        )
    }
    return percentEncodeRfc3986(segment)
}

internal fun buildScopedPath(projectId: String?, vararg segments: String): String {
    val all = ArrayList<String>(segments.size + 2)
    if (!projectId.isNullOrEmpty()) {
        all.add("projects")
        all.add(projectId)
    }
    for (segment in segments) {
        all.add(segment)
    }
    return "/" + all.joinToString("/") { encodePathSegment(it) }
}

internal fun appendPathSegment(basePath: String, segment: String): String {
    return "$basePath/${encodePathSegment(segment)}"
}

internal fun encodeQueryString(params: List<Pair<String, String>>): String {
    if (params.isEmpty()) {
        return ""
    }
    val sb = StringBuilder()
    for ((index, pair) in params.withIndex()) {
        sb.append(if (index == 0) '?' else '&')
        sb.append(percentEncodeRfc3986(pair.first))
        sb.append('=')
        sb.append(percentEncodeRfc3986(pair.second))
    }
    return sb.toString()
}

internal fun buildRequestUrl(baseUrl: String, path: String, query: List<Pair<String, String>>): String {
    return "$baseUrl$path${encodeQueryString(query)}"
}

internal fun percentEncodeRfc3986(value: String): String {
    val bytes = value.toByteArray(StandardCharsets.UTF_8)
    val sb = StringBuilder(bytes.size)
    for (b in bytes) {
        val code = b.toInt() and 0xFF
        if (isUnreservedByte(code)) {
            sb.append(code.toChar())
        } else {
            sb.append('%')
            sb.append(hexDigits[(code ushr 4) and 0x0F])
            sb.append(hexDigits[code and 0x0F])
        }
    }
    return sb.toString()
}

private fun isUnreservedByte(byte: Int): Boolean {
    return (byte in 0x41..0x5A) ||
        (byte in 0x61..0x7A) ||
        (byte in 0x30..0x39) ||
        byte == 0x2D ||
        byte == 0x2E ||
        byte == 0x5F ||
        byte == 0x7E
}
