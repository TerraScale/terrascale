package tech.terrascale.sdk

private val BOOKMARK_REGEX = Regex("^(.+):([0-9]+):([0-9]+)$", RegexOption.DOT_MATCHES_ALL)
private val DATABASE_SCOPE_REGEX = Regex("^(?:/projects/([^/?]+))?/databases/([^/?]+)")

internal fun bookmarkScope(path: String): String {
    val match = DATABASE_SCOPE_REGEX.find(path) ?: return ""
    return "${match.groupValues[1]}/${match.groupValues[2]}"
}

private data class ParsedBookmark(
    val originNode: String,
    val seq: Long,
    val hlc: Long,
)

private data class BookmarkMark(
    val raw: String,
    val parsed: ParsedBookmark,
)

private fun parseBookmark(raw: String?): ParsedBookmark? {
    val trimmed = raw?.trim() ?: return null
    if (trimmed.isEmpty() || !isValidHeaderValue(trimmed)) {
        return null
    }
    val match = BOOKMARK_REGEX.matchEntire(trimmed) ?: return null
    val seq = match.groupValues[2].toLongOrNull() ?: return null
    val hlc = match.groupValues[3].toLongOrNull() ?: return null
    if (seq < 0L || hlc < 0L) {
        return null
    }
    return ParsedBookmark(match.groupValues[1], seq, hlc)
}

private fun isNewerBookmark(candidate: ParsedBookmark, current: ParsedBookmark?): Boolean {
    if (current == null) {
        return true
    }
    return candidate.hlc > current.hlc || (candidate.hlc == current.hlc && candidate.seq > current.seq)
}

private fun toBookmarkMark(raw: String?): BookmarkMark? {
    val parsed = parseBookmark(raw) ?: return null
    val trimmed = raw?.trim() ?: return null
    return BookmarkMark(trimmed, parsed)
}

private fun newerMark(left: BookmarkMark?, right: BookmarkMark?): BookmarkMark? {
    if (left == null) {
        return right
    }
    if (right == null || !isNewerBookmark(right.parsed, left.parsed)) {
        return left
    }
    return right
}

internal class SessionState(token: String?, bookmark: String?) {
    private val lock = Any()
    private var tokenValue: String? = token
    private val marks = HashMap<String, BookmarkMark>()
    private var pinned: BookmarkMark? = null
    private var latest: BookmarkMark? = null
    private var revisionValue: Long = 1L
    private var nextListenerId: Long = 1L
    private val listeners = LinkedHashMap<Long, () -> Unit>()
    val readTokens = ReadTokenCache()

    init {
        setBookmark(bookmark)
    }

    val token: String?
        get() = synchronized(lock) { tokenValue }

    val bookmark: String?
        get() = synchronized(lock) { latest?.raw }

    val revision: Long
        get() = synchronized(lock) { revisionValue }

    fun bookmarkForScope(scope: String): String? = synchronized(lock) {
        newerMark(marks[scope], pinned)?.raw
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
        val callbacks = synchronized(lock) {
            if (value != tokenValue) {
                revisionValue++
                pinned = null
                latest = null
                marks.clear()
                tokenValue = value
                listeners.values.toList()
            } else {
                tokenValue = value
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
            }
            return
        }
        val trimmed = value.trim()
        if (trimmed.isEmpty()) {
            synchronized(lock) {
                pinned = null
                latest = null
                marks.clear()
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
        val mark = toBookmarkMark(trimmed)
        synchronized(lock) {
            pinned = mark
            latest = mark
            if (mark == null) {
                marks.clear()
            }
        }
    }

    fun observeBookmark(value: String?, scope: String, expectedRevision: Long) {
        val trimmed = value?.trim()?.takeIf { it.isNotEmpty() } ?: return
        synchronized(lock) {
            if (revisionValue != expectedRevision) {
                return
            }
            val current = marks[scope]
            if (current != null && trimmed == current.raw) {
                return
            }
            val mark = toBookmarkMark(trimmed)
            if (mark != null && newerMark(current, mark) === mark) {
                marks[scope] = mark
                latest = newerMark(latest, mark)
            }
        }
    }
}
