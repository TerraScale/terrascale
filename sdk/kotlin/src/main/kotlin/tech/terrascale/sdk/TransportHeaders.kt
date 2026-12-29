package tech.terrascale.sdk

internal fun validateAndCopyHeaders(headers: Map<String, String>): Map<String, String> {
    if (headers.isEmpty()) {
        return emptyMap()
    }
    val copy = LinkedHashMap<String, String>(headers.size * 2)
    for ((name, value) in headers) {
        if (!isValidHeaderName(name) || !isValidHeaderValue(value)) {
            val subject = if (isValidHeaderName(name)) "The $name header" else "A header"
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_request",
                message = "$subject has a name or value that is not valid in HTTP; the request was not sent.",
            )
        }
        val lower = lowercaseAscii(name)
        copy.keys.removeAll { equalsIgnoreCaseAscii(it, lower) }
        copy[name] = value
    }
    return copy
}

internal fun mergeHeaders(base: Map<String, String>, extra: Map<String, String>?): Map<String, String> {
    if (extra.isNullOrEmpty()) {
        return base
    }
    val validated = validateAndCopyHeaders(extra)
    if (base.isEmpty()) {
        return validated
    }
    val merged = LinkedHashMap<String, String>((base.size + validated.size) * 2)
    merged.putAll(base)
    for ((name, value) in validated) {
        val lower = lowercaseAscii(name)
        merged.keys.removeAll { equalsIgnoreCaseAscii(it, lower) }
        merged[name] = value
    }
    return merged
}

internal fun hasHeader(headers: Map<String, String>, lowerName: String): Boolean {
    if (headers.isEmpty()) {
        return false
    }
    for (key in headers.keys) {
        if (equalsIgnoreCaseAscii(key, lowerName)) {
            return true
        }
    }
    return false
}
