package tech.terrascale.sdk

import kotlinx.serialization.json.JsonPrimitive
import java.net.URI
import java.util.Locale

private val HEX_UPPER = "0123456789ABCDEF".toCharArray()
private val HEX_LOWER = "0123456789abcdef".toCharArray()

private val HEADER_NAME_CHARS = BooleanArray(128).apply {
    for (c in '0'..'9') this[c.code] = true
    for (c in 'A'..'Z') this[c.code] = true
    for (c in 'a'..'z') this[c.code] = true
    for (c in "!#$%&'*+-.^_`|~") this[c.code] = true
}

private val UNRESERVED_CHARS = BooleanArray(128).apply {
    for (c in '0'..'9') this[c.code] = true
    for (c in 'A'..'Z') this[c.code] = true
    for (c in 'a'..'z') this[c.code] = true
    this['-'.code] = true
    this['.'.code] = true
    this['_'.code] = true
    this['~'.code] = true
}

private const val MAX_LONG_BEFORE_MUL = Long.MAX_VALUE / 10L
private const val MAX_LONG_LAST_DIGIT = (Long.MAX_VALUE % 10L).toInt()

internal fun isValidHeaderName(name: String): Boolean {
    val len = name.length
    if (len == 0) {
        return false
    }
    var i = 0
    while (i < len) {
        val code = name[i].code
        if (code >= 128 || !HEADER_NAME_CHARS[code]) {
            return false
        }
        i++
    }
    return true
}

internal fun isValidHeaderValue(value: String): Boolean {
    var i = 0
    val len = value.length
    while (i < len) {
        val code = value[i].code
        val allowed = code == 0x09 || (code in 0x20..0x7E) || (code in 0x80..0xFF)
        if (!allowed) {
            return false
        }
        i++
    }
    return true
}

internal fun equalsIgnoreCaseAscii(a: String, lowerB: String): Boolean {
    val len = a.length
    if (len != lowerB.length) {
        return false
    }
    var i = 0
    while (i < len) {
        val c = a[i].code
        val lc = if (c in 65..90) c + 32 else c
        if (lc != lowerB[i].code) {
            return false
        }
        i++
    }
    return true
}

internal fun lowercaseAscii(value: String): String {
    val len = value.length
    var i = 0
    while (i < len) {
        val c = value[i].code
        if (c in 65..90) {
            val chars = value.toCharArray()
            while (i < len) {
                val ch = chars[i].code
                if (ch in 65..90) {
                    chars[i] = (ch + 32).toChar()
                }
                i++
            }
            return String(chars)
        }
        if (c >= 128) {
            return value.lowercase(Locale.ROOT)
        }
        i++
    }
    return value
}

internal fun parseNonNegativeAsciiLong(text: String, start: Int, end: Int): Long {
    if (start >= end) {
        return -1L
    }
    var acc = 0L
    var i = start
    while (i < end) {
        val d = text[i].code - 48
        if (d < 0 || d > 9) {
            return -1L
        }
        if (acc > MAX_LONG_BEFORE_MUL || (acc == MAX_LONG_BEFORE_MUL && d > MAX_LONG_LAST_DIGIT)) {
            return -1L
        }
        acc = acc * 10L + d
        i++
    }
    return acc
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
    val len = segment.length
    if (len == 0) {
        return "empty path segments are not allowed."
    }
    if (len == 1 && segment[0] == '.') {
        return "'.' and '..' path segments are not allowed."
    }
    if (len == 2 && segment[0] == '.' && segment[1] == '.') {
        return "'.' and '..' path segments are not allowed."
    }
    var i = 0
    while (i < len) {
        val ch = segment[i]
        val code = ch.code
        if (code == '\\'.code) {
            return "backslashes are not allowed."
        }
        if (code <= 0x1F || code == 0x7F) {
            return "control characters are not allowed."
        }
        if (Character.isSurrogate(ch)) {
            if (!Character.isHighSurrogate(ch) || i + 1 >= len || !Character.isLowSurrogate(segment[i + 1])) {
                return "lone UTF-16 surrogates are not allowed."
            }
            i += 2
            continue
        }
        i++
    }
    return null
}

private fun firstNonUnreserved(value: String): Int {
    val len = value.length
    var i = 0
    while (i < len) {
        val code = value[i].code
        if (code >= 128 || !UNRESERVED_CHARS[code]) {
            return i
        }
        i++
    }
    return -1
}

private fun throwInvalidSegment(segment: String, problem: String): Nothing {
    throw TerraScaleError(
        kind = TerraScaleErrorKind.INVALID,
        code = "validation_error",
        message = "Invalid path segment ${JsonPrimitive(segment)}: $problem",
    )
}

internal fun encodePathSegment(segment: String): String {
    val len = segment.length
    if (len == 0) {
        throwInvalidSegment(segment, "empty path segments are not allowed.")
    }
    if (len == 1 && segment[0] == '.') {
        throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.")
    }
    if (len == 2 && segment[0] == '.' && segment[1] == '.') {
        throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.")
    }
    val escapeIdx = firstNonUnreserved(segment)
    if (escapeIdx < 0) {
        return segment
    }
    val problem = pathSegmentProblem(segment)
    if (problem != null) {
        throwInvalidSegment(segment, problem)
    }
    return percentEncodeFrom(segment, escapeIdx)
}

private fun appendValidatedPathSegment(sb: StringBuilder, segment: String) {
    val len = segment.length
    if (len == 0) {
        throwInvalidSegment(segment, "empty path segments are not allowed.")
    }
    if (len == 1 && segment[0] == '.') {
        throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.")
    }
    if (len == 2 && segment[0] == '.' && segment[1] == '.') {
        throwInvalidSegment(segment, "'.' and '..' path segments are not allowed.")
    }
    val escapeIdx = firstNonUnreserved(segment)
    if (escapeIdx < 0) {
        sb.append(segment)
        return
    }
    val problem = pathSegmentProblem(segment)
    if (problem != null) {
        throwInvalidSegment(segment, problem)
    }
    appendPercentEncodedFrom(sb, segment, escapeIdx)
}

internal fun buildScopedPath(projectId: String?, vararg segments: String): String {
    var capacity = segments.size * 12 + 4
    if (!projectId.isNullOrEmpty()) {
        capacity += 10 + projectId.length
    }
    val sb = StringBuilder(capacity)
    if (!projectId.isNullOrEmpty()) {
        sb.append("/projects/")
        appendValidatedPathSegment(sb, projectId)
    }
    for (segment in segments) {
        sb.append('/')
        appendValidatedPathSegment(sb, segment)
    }
    return sb.toString()
}

internal fun appendPathSegment(basePath: String, segment: String): String {
    val encoded = encodePathSegment(segment)
    val sb = StringBuilder(basePath.length + 1 + encoded.length)
    sb.append(basePath)
    sb.append('/')
    sb.append(encoded)
    return sb.toString()
}

internal fun encodeQueryStringInto(sb: StringBuilder, params: List<Pair<String, String>>) {
    val size = params.size
    var i = 0
    while (i < size) {
        val pair = params[i]
        sb.append(if (i == 0) '?' else '&')
        appendPercentEncoded(sb, pair.first)
        sb.append('=')
        appendPercentEncoded(sb, pair.second)
        i++
    }
}

internal fun encodeQueryString(params: List<Pair<String, String>>): String {
    if (params.isEmpty()) {
        return ""
    }
    val sb = StringBuilder(params.size * 24)
    encodeQueryStringInto(sb, params)
    return sb.toString()
}

internal fun buildRequestUrl(baseUrl: String, path: String, query: List<Pair<String, String>>): String {
    if (query.isEmpty()) {
        val sb = StringBuilder(baseUrl.length + path.length)
        sb.append(baseUrl)
        sb.append(path)
        return sb.toString()
    }
    val sb = StringBuilder(baseUrl.length + path.length + query.size * 24)
    sb.append(baseUrl)
    sb.append(path)
    encodeQueryStringInto(sb, query)
    return sb.toString()
}

internal fun buildRequestUrl(baseUrl: String, path: String, encodedQuery: String?): String {
    if (encodedQuery.isNullOrEmpty()) {
        return if (path.isEmpty()) baseUrl else baseUrl + path
    }
    val sb = StringBuilder(baseUrl.length + path.length + encodedQuery.length)
    sb.append(baseUrl)
    sb.append(path)
    sb.append(encodedQuery)
    return sb.toString()
}

internal fun percentEncodeRfc3986(value: String): String {
    val escapeIdx = firstNonUnreserved(value)
    if (escapeIdx < 0) {
        return value
    }
    return percentEncodeFrom(value, escapeIdx)
}

internal fun appendPercentEncoded(sb: StringBuilder, value: CharSequence) {
    val len = value.length
    var i = 0
    while (i < len) {
        val code = value[i].code
        if (code >= 128 || !UNRESERVED_CHARS[code]) {
            if (i > 0) {
                sb.append(value, 0, i)
            }
            appendPercentEncodedChars(sb, value, i, len)
            return
        }
        i++
    }
    sb.append(value)
}

internal fun appendPercentEncoded(sb: StringBuilder, value: String) {
    val escapeIdx = firstNonUnreserved(value)
    if (escapeIdx < 0) {
        sb.append(value)
        return
    }
    appendPercentEncodedFrom(sb, value, escapeIdx)
}

private fun appendPercentEncodedChars(sb: StringBuilder, value: CharSequence, firstEscape: Int, len: Int) {
    var i = firstEscape
    while (i < len) {
        val ch = value[i]
        val code = ch.code
        if (code < 128) {
            if (UNRESERVED_CHARS[code]) {
                sb.append(ch)
            } else {
                appendPctByte(sb, code)
            }
            i++
        } else if (code < 0x800) {
            appendPctByte(sb, 0xC0 or (code ushr 6))
            appendPctByte(sb, 0x80 or (code and 0x3F))
            i++
        } else if (Character.isHighSurrogate(ch) && i + 1 < len && Character.isLowSurrogate(value[i + 1])) {
            val cp = Character.toCodePoint(ch, value[i + 1])
            appendPctByte(sb, 0xF0 or (cp ushr 18))
            appendPctByte(sb, 0x80 or ((cp ushr 12) and 0x3F))
            appendPctByte(sb, 0x80 or ((cp ushr 6) and 0x3F))
            appendPctByte(sb, 0x80 or (cp and 0x3F))
            i += 2
        } else if (Character.isSurrogate(ch)) {
            appendPctByte(sb, 0x3F)
            i++
        } else {
            appendPctByte(sb, 0xE0 or (code ushr 12))
            appendPctByte(sb, 0x80 or ((code ushr 6) and 0x3F))
            appendPctByte(sb, 0x80 or (code and 0x3F))
            i++
        }
    }
}

private fun percentEncodeFrom(value: String, firstEscape: Int): String {
    val sb = StringBuilder(value.length + (value.length - firstEscape) * 2)
    appendPercentEncodedFrom(sb, value, firstEscape)
    return sb.toString()
}

private fun appendPercentEncodedFrom(sb: StringBuilder, value: String, firstEscape: Int) {
    if (firstEscape > 0) {
        sb.append(value, 0, firstEscape)
    }
    val len = value.length
    var i = firstEscape
    while (i < len) {
        val ch = value[i]
        val code = ch.code
        if (code < 128) {
            if (UNRESERVED_CHARS[code]) {
                sb.append(ch)
            } else {
                appendPctByte(sb, code)
            }
            i++
        } else if (code < 0x800) {
            appendPctByte(sb, 0xC0 or (code ushr 6))
            appendPctByte(sb, 0x80 or (code and 0x3F))
            i++
        } else if (Character.isHighSurrogate(ch) && i + 1 < len && Character.isLowSurrogate(value[i + 1])) {
            val cp = Character.toCodePoint(ch, value[i + 1])
            appendPctByte(sb, 0xF0 or (cp ushr 18))
            appendPctByte(sb, 0x80 or ((cp ushr 12) and 0x3F))
            appendPctByte(sb, 0x80 or ((cp ushr 6) and 0x3F))
            appendPctByte(sb, 0x80 or (cp and 0x3F))
            i += 2
        } else if (Character.isSurrogate(ch)) {
            appendPctByte(sb, 0x3F)
            i++
        } else {
            appendPctByte(sb, 0xE0 or (code ushr 12))
            appendPctByte(sb, 0x80 or ((code ushr 6) and 0x3F))
            appendPctByte(sb, 0x80 or (code and 0x3F))
            i++
        }
    }
}

private fun appendPctByte(sb: StringBuilder, byteValue: Int) {
    sb.append('%')
    sb.append(HEX_UPPER[(byteValue ushr 4) and 0x0F])
    sb.append(HEX_UPPER[byteValue and 0x0F])
}

internal fun appendJsonString(sb: StringBuilder, value: String) {
    val len = value.length
    var i = 0
    while (i < len) {
        val code = value[i].code
        if (code < 0x20 || code == '"'.code || code == '\\'.code) {
            sb.append('"')
            if (i > 0) {
                sb.append(value, 0, i)
            }
            appendJsonStringSlow(sb, value, i, len)
            sb.append('"')
            return
        }
        i++
    }
    sb.append('"')
    sb.append(value)
    sb.append('"')
}

private fun appendJsonStringSlow(sb: StringBuilder, value: String, start: Int, len: Int) {
    var i = start
    while (i < len) {
        val ch = value[i]
        val code = ch.code
        when (code) {
            '"'.code -> sb.append("\\\"")
            '\\'.code -> sb.append("\\\\")
            '\b'.code -> sb.append("\\b")
            '\n'.code -> sb.append("\\n")
            '\r'.code -> sb.append("\\r")
            '\t'.code -> sb.append("\\t")
            in 0..0x1F -> {
                sb.append("\\u00")
                sb.append(HEX_LOWER[(code ushr 4) and 0x0F])
                sb.append(HEX_LOWER[code and 0x0F])
            }
            else -> sb.append(ch)
        }
        i++
    }
}
