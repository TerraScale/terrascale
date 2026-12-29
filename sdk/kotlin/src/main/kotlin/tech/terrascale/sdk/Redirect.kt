package tech.terrascale.sdk

import java.net.URI

private val REDIRECT_STATUSES = setOf(301, 302, 303, 307, 308)

private val READ_POST_SUFFIXES = listOf(
    "/query",
    "/search",
    "/vector-search",
    "/aggregate",
    "/live",
    "/database-directory/resolve",
    "/projects/invites/preview",
)

internal fun isWrite(method: String, url: String): Boolean = when (method) {
    "GET", "HEAD" -> false
    "POST" -> READ_POST_SUFFIXES.none { url.substringBefore('?').endsWith(it) }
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
    if (statusCode !in REDIRECT_STATUSES || !isWrite(method, url)) {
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
