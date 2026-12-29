package tech.terrascale.sdk

private const val MAX_COW_SCOPES = 16
private val MULTI_SCOPE_FALLBACK = Any()

internal fun bookmarkScope(path: String): String {
    val len = path.length
    if (len < 12 || path[0] != '/') {
        return ""
    }
    var pos = 0
    var projectEnd = 0
    val c1 = path[1]
    if (c1 == 'p') {
        if (len < 22 || !path.startsWith("/projects/")) {
            return ""
        }
        var i = 10
        while (i < len) {
            val c = path[i]
            if (c == '?') {
                return ""
            }
            if (c == '/') {
                break
            }
            i++
        }
        if (i == 10 || i + 11 >= len) {
            return ""
        }
        projectEnd = i
        pos = i
        if (!path.startsWith("/databases/", pos)) {
            return ""
        }
    } else if (c1 == 'd') {
        if (!path.startsWith("/databases/")) {
            return ""
        }
    } else {
        return ""
    }
    val dbStart = pos + 11
    var dbEnd = dbStart
    while (dbEnd < len) {
        val c = path[dbEnd]
        if (c == '/' || c == '?') {
            break
        }
        dbEnd++
    }
    if (dbEnd == dbStart) {
        return ""
    }
    val pLen = if (projectEnd > 0) projectEnd - 10 else 0
    val dLen = dbEnd - dbStart
    val chars = CharArray(pLen + 1 + dLen)
    if (pLen > 0) {
        path.toCharArray(chars, 0, 10, projectEnd)
    }
    chars[pLen] = '/'
    path.toCharArray(chars, pLen + 1, dbStart, dbEnd)
    return String(chars)
}

private class BookmarkMark(
    val raw: String,
    val seq: Long,
    val hlc: Long,
)

private class SingleScopeMark(
    val scope: String,
    val mark: BookmarkMark,
)

internal class CachedBearer(
    val token: String,
    val header: String,
    val valid: Boolean,
)

private fun trimSlice(raw: String): String {
    val len = raw.length
    if (len == 0) {
        return ""
    }
    if (raw[0].code > 32 && raw[len - 1].code > 32) {
        return raw
    }
    var start = 0
    while (start < len && (raw[start].code <= 32 || raw[start].isWhitespace())) {
        start++
    }
    var end = len
    while (end > start && (raw[end - 1].code <= 32 || raw[end - 1].isWhitespace())) {
        end--
    }
    return when {
        start == 0 && end == len -> raw
        start >= end -> ""
        else -> raw.substring(start, end)
    }
}

private fun parseBookmarkMark(trimmed: String): BookmarkMark? {
    val len = trimmed.length
    if (len < 5 || !isValidHeaderValue(trimmed)) {
        return null
    }
    val secondColon = trimmed.lastIndexOf(':')
    if (secondColon <= 2 || secondColon >= len - 1) {
        return null
    }
    val firstColon = trimmed.lastIndexOf(':', secondColon - 1)
    if (firstColon <= 0 || firstColon >= secondColon - 1) {
        return null
    }
    val seq = parseNonNegativeAsciiLong(trimmed, firstColon + 1, secondColon)
    if (seq < 0L) {
        return null
    }
    val hlc = parseNonNegativeAsciiLong(trimmed, secondColon + 1, len)
    if (hlc < 0L) {
        return null
    }
    return BookmarkMark(trimmed, seq, hlc)
}

private fun isNewerMark(candidate: BookmarkMark, current: BookmarkMark?): Boolean {
    if (current == null) {
        return true
    }
    return candidate.hlc > current.hlc || (candidate.hlc == current.hlc && candidate.seq > current.seq)
}

private fun newerMark(left: BookmarkMark?, right: BookmarkMark?): BookmarkMark? {
    if (left == null) {
        return right
    }
    if (right == null || !isNewerMark(right, left)) {
        return left
    }
    return right
}

private fun buildCachedBearer(token: String?): CachedBearer? {
    if (token.isNullOrEmpty()) {
        return null
    }
    return CachedBearer(
        token = token,
        header = "Bearer $token",
        valid = isValidHeaderValue(token),
    )
}

internal class SessionState(token: String?, bookmark: String?) {
    private val lock = Any()

    @Volatile
    private var tokenValue: String? = token

    @Volatile
    private var bearerValue: CachedBearer? = buildCachedBearer(token)

    private val marks = HashMap<String, BookmarkMark>()

    @Volatile
    private var marksRef: Any? = null

    @Volatile
    private var pinned: BookmarkMark? = null

    @Volatile
    private var latest: BookmarkMark? = null

    @Volatile
    private var revisionValue: Long = 1L

    private var nextListenerId: Long = 1L
    private val listeners = LinkedHashMap<Long, () -> Unit>()
    val readTokens = ReadTokenCache()

    init {
        setBookmark(bookmark)
    }

    val token: String?
        get() = tokenValue

    val cachedBearer: CachedBearer?
        get() = bearerValue

    val bookmark: String?
        get() = latest?.raw

    val revision: Long
        get() = revisionValue

    fun bookmarkForScope(scope: String): String? {
        val ref = marksRef
        val p = pinned
        return when (ref) {
            null -> p?.raw
            is SingleScopeMark -> (if (ref.scope == scope) newerMark(ref.mark, p) else p)?.raw
            is Map<*, *> -> {
                @Suppress("UNCHECKED_CAST")
                val m = (ref as Map<String, BookmarkMark>)[scope]
                newerMark(m, p)?.raw
            }
            else -> synchronized(lock) {
                newerMark(marks[scope], pinned)?.raw
            }
        }
    }

    fun onSessionChange(listener: () -> Unit): () -> Unit {
        val id = synchronized(lock) {
            val assigned = nextListenerId++
            listeners[assigned] = listener
            assigned
        }
        return {
            synchronized(lock) {
                listeners.remove(id)
            }
        }
    }

    fun setToken(value: String?) {
        readTokens.clear()
        val nextBearer = buildCachedBearer(value)
        val callbacks = synchronized(lock) {
            if (value != tokenValue) {
                revisionValue++
                pinned = null
                latest = null
                marks.clear()
                marksRef = null
                tokenValue = value
                bearerValue = nextBearer
                if (listeners.isEmpty()) emptyList() else listeners.values.toList()
            } else {
                tokenValue = value
                bearerValue = nextBearer
                emptyList()
            }
        }
        for (callback in callbacks) {
            callback()
        }
    }

    fun setBookmark(value: String?) {
        if (value == null) {
            synchronized(lock) {
                pinned = null
                latest = null
                marks.clear()
                marksRef = null
            }
            return
        }
        val trimmed = trimSlice(value)
        if (trimmed.isEmpty()) {
            synchronized(lock) {
                pinned = null
                latest = null
                marks.clear()
                marksRef = null
            }
            return
        }
        if (!isValidHeaderValue(trimmed)) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.INVALID,
                code = "invalid_request",
                message = "The bookmark is not a valid HTTP header value.",
            )
        }
        val mark = parseBookmarkMark(trimmed)
        synchronized(lock) {
            pinned = mark
            latest = mark
            if (mark == null) {
                marks.clear()
                marksRef = null
            }
        }
    }

    fun observeBookmark(value: String?, scope: String, expectedRevision: Long) {
        if (value == null || value.isEmpty() || revisionValue != expectedRevision) {
            return
        }
        val ref = marksRef
        val currentSnapshot = when (ref) {
            null -> null
            is SingleScopeMark -> if (ref.scope == scope) ref.mark else null
            is Map<*, *> -> {
                @Suppress("UNCHECKED_CAST")
                (ref as Map<String, BookmarkMark>)[scope]
            }
            else -> null
        }
        if (currentSnapshot != null && value == currentSnapshot.raw) {
            return
        }
        val trimmed = trimSlice(value)
        if (trimmed.isEmpty()) {
            return
        }
        if (currentSnapshot != null && trimmed == currentSnapshot.raw) {
            return
        }
        val mark = parseBookmarkMark(trimmed) ?: return
        if (ref !== MULTI_SCOPE_FALLBACK && !isNewerMark(mark, currentSnapshot)) {
            return
        }
        synchronized(lock) {
            if (revisionValue != expectedRevision) {
                return
            }
            val current = marks[scope]
            if (current != null && trimmed == current.raw) {
                return
            }
            if (isNewerMark(mark, current)) {
                marks[scope] = mark
                marksRef = when {
                    marks.size == 1 -> SingleScopeMark(scope, mark)
                    marks.size <= MAX_COW_SCOPES -> HashMap(marks)
                    else -> MULTI_SCOPE_FALLBACK
                }
                latest = newerMark(latest, mark)
            }
        }
    }
}
