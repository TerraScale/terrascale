package tech.terrascale.sdk

import java.net.URI

private val READ_POST_SUFFIXES = arrayOf(
    "/query",
    "/search",
    "/vector-search",
    "/aggregate",
    "/live",
    "/database-directory/resolve",
    "/projects/invites/preview",
)

private fun isRedirectStatus(status: Int): Boolean = when (status) {
    301, 302, 303, 307, 308 -> true
    else -> false
}

private fun endsWithAt(text: String, end: Int, suffix: String): Boolean {
    val sLen = suffix.length
    if (end < sLen) {
        return false
    }
    return text.regionMatches(end - sLen, suffix, 0, sLen)
}

internal fun isWrite(method: String, url: String): Boolean = when (method) {
    "GET", "HEAD" -> false
    "POST" -> {
        val q = url.indexOf('?')
        val end = if (q < 0) url.length else q
        var matched = false
        for (i in 0 until READ_POST_SUFFIXES.size) {
            if (endsWithAt(url, end, READ_POST_SUFFIXES[i])) {
                matched = true
                break
            }
        }
        !matched
    }
    else -> true
}

internal fun redirectError(method: String, path: String, url: String, response: HttpResponseData): TerraScaleError? {
    return redirectError(method, path, url, response.statusCode, response.headers["location"])
}

internal fun redirectError(
    method: String,
    path: String,
    url: String,
    statusCode: Int,
    location: String?,
): TerraScaleError? {
    if (!isRedirectStatus(statusCode) || !isWrite(method, url)) {
        return null
    }
    val target = location?.let { runCatching { URI(url).resolve(it) }.getOrNull() }
    val message = if (target?.host == null) {
        "This address redirects to another address. Use the final address as the base URL."
    } else {
        val port = if (target.port < 0) "" else ":${target.port}"
        val route = path.substringBefore('?')
        val landing = target.rawPath.orEmpty()
        val prefix = if (landing.endsWith(route)) landing.removeSuffix(route) else ""
        "This address redirects to ${target.scheme}://${target.host}$port$prefix. Use that as the base URL."
    }
    return TerraScaleError(
        kind = TerraScaleErrorKind.HTTP,
        code = "redirected",
        message = message,
        status = statusCode,
    )
}
