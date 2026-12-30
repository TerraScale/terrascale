package tech.terrascale.sdk

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.intOrNull
import java.util.Calendar
import java.util.GregorianCalendar
import java.util.Locale
import java.util.TimeZone

enum class TerraScaleErrorKind {
    HTTP,
    NETWORK,
    TIMEOUT,
    ABORTED,
    PARSE,
    INVALID,
}

enum class TerraScaleErrorCategory {
    VALIDATION,
    UNAUTHORIZED,
    PLAN_LIMIT_EXCEEDED,
    FORBIDDEN,
    NOT_FOUND,
    CONFLICT,
    PAYLOAD_TOO_LARGE,
    RATE_LIMITED,
    SERVICE_UNAVAILABLE,
    SERVER,
    UNEXPECTED,
    NETWORK,
    TIMEOUT,
    ABORTED,
    PARSE,
    INVALID,
}

val NON_RETRYABLE_ERROR_CODES: Set<String> = setOf(
    "feature_unavailable",
    "billing_not_configured",
    "provider_not_configured",
    "tiering_disabled",
    "query_timeout",
    "transaction_timeout",
)

const val REQUEST_ID_HEADER: String = "x-request-id"
const val REGION_HEADER: String = "x-terrascale-region"
const val FAILOVER_HEADER: String = "x-terrascale-failover"

data class ErrorOperation(
    val index: Int,
    val collection: String? = null,
    val id: String? = null,
)

class TerraScaleError(
    val kind: TerraScaleErrorKind,
    val code: String,
    override val message: String,
    val status: Int? = null,
    val requestId: String? = null,
    val retryAfterSeconds: Int? = null,
    retryable: Boolean? = null,
    val outcomeUnknown: Boolean = false,
    val region: String? = null,
    val failover: List<String>? = null,
    cause: Throwable? = null,
    val operation: ErrorOperation? = null,
) : RuntimeException(message, cause) {
    val category: TerraScaleErrorCategory = categorizeError(kind, status)
    private val retryableOverride: Boolean? = retryable

    val isRetryable: Boolean
        get() {
            retryableOverride?.let { return it }
            if (outcomeUnknown || NON_RETRYABLE_ERROR_CODES.contains(code)) {
                return false
            }
            return when (category) {
                TerraScaleErrorCategory.RATE_LIMITED,
                TerraScaleErrorCategory.SERVICE_UNAVAILABLE,
                TerraScaleErrorCategory.NETWORK,
                TerraScaleErrorCategory.TIMEOUT,
                -> true
                TerraScaleErrorCategory.SERVER -> status == 502 || status == 504
                TerraScaleErrorCategory.VALIDATION,
                TerraScaleErrorCategory.UNAUTHORIZED,
                TerraScaleErrorCategory.PLAN_LIMIT_EXCEEDED,
                TerraScaleErrorCategory.FORBIDDEN,
                TerraScaleErrorCategory.NOT_FOUND,
                TerraScaleErrorCategory.CONFLICT,
                TerraScaleErrorCategory.PAYLOAD_TOO_LARGE,
                TerraScaleErrorCategory.UNEXPECTED,
                TerraScaleErrorCategory.ABORTED,
                TerraScaleErrorCategory.PARSE,
                TerraScaleErrorCategory.INVALID,
                -> false
            }
        }

    val isNotFound: Boolean get() = category == TerraScaleErrorCategory.NOT_FOUND
    val isUnauthorized: Boolean get() = category == TerraScaleErrorCategory.UNAUTHORIZED
    val isForbidden: Boolean get() = category == TerraScaleErrorCategory.FORBIDDEN
    val isConflict: Boolean get() = category == TerraScaleErrorCategory.CONFLICT
    val isPreconditionFailed: Boolean get() = status == 412 || code == "precondition_failed"
    val isValidation: Boolean get() = category == TerraScaleErrorCategory.VALIDATION
    val isRateLimited: Boolean get() = category == TerraScaleErrorCategory.RATE_LIMITED

    fun withRetryInfo(retryable: Boolean, outcomeUnknown: Boolean): TerraScaleError {
        return TerraScaleError(
            kind = kind,
            code = code,
            message = message,
            status = status,
            requestId = requestId,
            retryAfterSeconds = retryAfterSeconds,
            retryable = retryable,
            outcomeUnknown = outcomeUnknown,
            region = region,
            failover = failover,
            cause = cause,
            operation = operation,
        )
    }

    override fun toString(): String {
        val sb = StringBuilder("TerraScaleError(").append(code)
        if (status != null) {
            sb.append(", status=").append(status)
        }
        if (!requestId.isNullOrEmpty()) {
            sb.append(", requestId=").append(requestId)
        }
        sb.append("): ").append(message)
        return sb.toString()
    }
}

fun categorizeError(kind: TerraScaleErrorKind, status: Int?): TerraScaleErrorCategory {
    return when (kind) {
        TerraScaleErrorKind.NETWORK -> TerraScaleErrorCategory.NETWORK
        TerraScaleErrorKind.TIMEOUT -> TerraScaleErrorCategory.TIMEOUT
        TerraScaleErrorKind.ABORTED -> TerraScaleErrorCategory.ABORTED
        TerraScaleErrorKind.PARSE -> TerraScaleErrorCategory.PARSE
        TerraScaleErrorKind.INVALID -> TerraScaleErrorCategory.INVALID
        TerraScaleErrorKind.HTTP -> categorizeHttpStatus(status ?: 0)
    }
}

fun categorizeHttpStatus(status: Int): TerraScaleErrorCategory {
    return when (status) {
        400, 416, 422 -> TerraScaleErrorCategory.VALIDATION
        401 -> TerraScaleErrorCategory.UNAUTHORIZED
        402 -> TerraScaleErrorCategory.PLAN_LIMIT_EXCEEDED
        403 -> TerraScaleErrorCategory.FORBIDDEN
        404 -> TerraScaleErrorCategory.NOT_FOUND
        409, 412 -> TerraScaleErrorCategory.CONFLICT
        413 -> TerraScaleErrorCategory.PAYLOAD_TOO_LARGE
        429 -> TerraScaleErrorCategory.RATE_LIMITED
        503 -> TerraScaleErrorCategory.SERVICE_UNAVAILABLE
        else -> if (status >= 500) TerraScaleErrorCategory.SERVER else TerraScaleErrorCategory.UNEXPECTED
    }
}

internal fun fallbackHttpCode(status: Int): String {
    return when (status) {
        400 -> "bad_request"
        401 -> "unauthorized"
        402 -> "plan_limit_exceeded"
        403 -> "forbidden"
        404 -> "not_found"
        409 -> "conflict"
        412 -> "precondition_failed"
        413 -> "payload_too_large"
        416 -> "invalid_range"
        429 -> "rate_limited"
        503 -> "service_unavailable"
        else -> if (status >= 500) "server_error" else "http_error"
    }
}

private val errorJson = Json { ignoreUnknownKeys = true }
private val htmlTitleRegex = Regex("<title[^>]*>([^<]*)</title>", RegexOption.IGNORE_CASE)
private val whitespaceRegex = Regex("\\s+")
private val controlCharsRegex = Regex("[\\u0000-\\u0008\\u000B\\u000C\\u000E-\\u001F\\u007F]")
private val imfFixDateRegex = Regex(
    "^[A-Za-z]{3},\\s+(\\d{2})\\s+([A-Za-z]{3})\\s+(\\d{4})\\s+(\\d{2}):(\\d{2}):(\\d{2})\\s+GMT$",
)
private val httpMonths = mapOf(
    "jan" to Calendar.JANUARY,
    "feb" to Calendar.FEBRUARY,
    "mar" to Calendar.MARCH,
    "apr" to Calendar.APRIL,
    "may" to Calendar.MAY,
    "jun" to Calendar.JUNE,
    "jul" to Calendar.JULY,
    "aug" to Calendar.AUGUST,
    "sep" to Calendar.SEPTEMBER,
    "oct" to Calendar.OCTOBER,
    "nov" to Calendar.NOVEMBER,
    "dec" to Calendar.DECEMBER,
)

internal fun parseHttpError(
    status: Int,
    reasonPhrase: String?,
    headers: Map<String, String>,
    bodyText: String,
): TerraScaleError {
    val normalized = HashMap<String, String>(headers.size * 2)
    for ((key, value) in headers) {
        normalized[lowercaseAscii(key)] = value
    }
    val parsed = tryParseJsonElement(bodyText)
    val outer = parsed as? JsonObject
    val nested = outer?.get("error") as? JsonObject
    val body = nested ?: outer
    val code = pickString(body, "code", "error") ?: fallbackHttpCode(status)
    val message = pickString(body, "message", "error_description", "detail", "title")
        ?: (if (body == null) plainMessage(status, reasonPhrase, normalized["content-type"], bodyText) else null)
        ?: statusMessage(status, reasonPhrase)
    val headerRequestId = normalized[REQUEST_ID_HEADER]?.trim()?.takeIf { it.isNotEmpty() }
    val requestId = pickString(body, "requestId") ?: headerRequestId
    val region = normalized[REGION_HEADER]?.trim()?.takeIf { it.isNotEmpty() }
    val failover = parseFailoverRegions(normalized[FAILOVER_HEADER])
    return TerraScaleError(
        kind = TerraScaleErrorKind.HTTP,
        code = code,
        message = message,
        status = status,
        requestId = requestId,
        retryAfterSeconds = parseRetryAfterSeconds(normalized["retry-after"]),
        region = region,
        failover = failover,
        operation = pickOperation(body) ?: pickOperation(outer),
    )
}

private fun pickOperation(body: JsonObject?): ErrorOperation? {
    val raw = body?.get("operation") as? JsonObject ?: return null
    val index = (raw["index"] as? JsonPrimitive)?.intOrNull ?: return null
    return ErrorOperation(index, pickString(raw, "collection"), pickString(raw, "id"))
}

private fun tryParseJsonElement(text: String): JsonElement? {
    if (text.isBlank()) {
        return null
    }
    return try {
        errorJson.parseToJsonElement(text)
    } catch (_: Exception) {
        null
    }
}

private fun pickString(obj: JsonObject?, vararg keys: String): String? {
    if (obj == null) {
        return null
    }
    for (key in keys) {
        val primitive = obj[key] as? JsonPrimitive ?: continue
        if (primitive.isString && primitive.content.isNotEmpty()) {
            return primitive.content
        }
    }
    return null
}

private fun statusMessage(status: Int, reasonPhrase: String?): String {
    val trimmed = reasonPhrase?.trim()
    return if (!trimmed.isNullOrEmpty()) trimmed else "Request failed with status $status."
}

private fun plainMessage(status: Int, reasonPhrase: String?, contentType: String?, text: String): String? {
    val trimmed = text.trim()
    if (trimmed.isEmpty()) {
        return null
    }
    val lowerType = (contentType ?: "").lowercase(Locale.ROOT)
    if (lowerType.contains("html") || lowerType.contains("xml") || trimmed.startsWith("<")) {
        val rawTitle = htmlTitleRegex.find(trimmed)?.groupValues?.getOrNull(1)
            ?.replace(whitespaceRegex, " ")
            ?.trim()
            ?: ""
        val summary = if (rawTitle.isNotEmpty()) rawTitle else statusMessage(status, reasonPhrase)
        return "Upstream returned an HTML error page (HTTP $status): ${summary.take(200)}"
    }
    return trimmed.replace(controlCharsRegex, "").take(500)
}

private fun parseFailoverRegions(raw: String?): List<String>? {
    if (raw.isNullOrBlank()) {
        return null
    }
    val parts = raw.split(",").map { it.trim() }.filter { it.isNotEmpty() }
    return if (parts.isEmpty()) null else parts
}

private fun parseRetryAfterSeconds(raw: String?): Int? {
    val trimmed = raw?.trim() ?: return null
    if (trimmed.isEmpty()) {
        return null
    }
    var allDigits = true
    for (i in 0 until trimmed.length) {
        val d = trimmed[i].code - 48
        if (d < 0 || d > 9) {
            allDigits = false
            break
        }
    }
    if (allDigits) {
        val parsed = parseNonNegativeAsciiLong(trimmed, 0, trimmed.length)
        if (parsed < 0L) {
            return Int.MAX_VALUE
        }
        return parsed.coerceIn(0L, Int.MAX_VALUE.toLong()).toInt()
    }
    val targetMs = parseHttpDateEpochMs(trimmed) ?: return null
    val diffMs = targetMs - System.currentTimeMillis()
    if (diffMs <= 0L) {
        return 0
    }
    val seconds = if (diffMs > Long.MAX_VALUE - 999L) Long.MAX_VALUE / 1000L else (diffMs + 999L) / 1000L
    return seconds.coerceIn(0L, Int.MAX_VALUE.toLong()).toInt()
}

private fun parseHttpDateEpochMs(value: String): Long? {
    val match = imfFixDateRegex.matchEntire(value) ?: return null
    val day = match.groupValues[1].toIntOrNull() ?: return null
    val month = httpMonths[match.groupValues[2].lowercase(Locale.ROOT)] ?: return null
    val year = match.groupValues[3].toIntOrNull() ?: return null
    val hour = match.groupValues[4].toIntOrNull() ?: return null
    val minute = match.groupValues[5].toIntOrNull() ?: return null
    val second = match.groupValues[6].toIntOrNull() ?: return null
    val calendar = GregorianCalendar(TimeZone.getTimeZone("UTC"), Locale.US)
    calendar.isLenient = false
    calendar.set(year, month, day, hour, minute, second)
    calendar.set(Calendar.MILLISECOND, 0)
    return try {
        calendar.timeInMillis
    } catch (_: IllegalArgumentException) {
        null
    }
}
