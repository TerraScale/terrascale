package tech.terrascale.sdk

import okio.BufferedSource
import java.nio.charset.StandardCharsets
import java.util.Arrays

internal const val SSE_EOF = -1
internal const val SSE_NEED_MORE = -2

internal const val EVENT_OTHER = 0
internal const val EVENT_LIVE = 1
internal const val EVENT_ERROR = 2
internal const val EVENT_REVOKED = 3
internal const val EVENT_CLOSED = 4
internal const val EVENT_SHUTDOWN = 5

private val BYTES_DATA = "data".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_EVENT = "event".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_RETRY = "retry".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_LIVE = "live".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_ERROR = "error".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_REVOKED = "revoked".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_CLOSED = "closed".toByteArray(StandardCharsets.US_ASCII)
private val BYTES_SHUTDOWN = "shutdown".toByteArray(StandardCharsets.US_ASCII)

internal fun equalsBytes(a: ByteArray, b: ByteArray, len: Int): Boolean {
    return Arrays.equals(a, 0, len, b, 0, len)
}

private fun equalsBytesRange(buf: ByteArray, start: Int, len: Int, target: ByteArray): Boolean {
    if (len != target.size) {
        return false
    }
    var i = 0
    while (i < len) {
        if (buf[start + i] != target[i]) {
            return false
        }
        i++
    }
    return true
}

private fun classifyEventBytes(buf: ByteArray, start: Int, len: Int): Int = when {
    equalsBytesRange(buf, start, len, BYTES_LIVE) -> EVENT_LIVE
    equalsBytesRange(buf, start, len, BYTES_ERROR) -> EVENT_ERROR
    equalsBytesRange(buf, start, len, BYTES_REVOKED) -> EVENT_REVOKED
    equalsBytesRange(buf, start, len, BYTES_CLOSED) -> EVENT_CLOSED
    equalsBytesRange(buf, start, len, BYTES_SHUTDOWN) -> EVENT_SHUTDOWN
    else -> EVENT_OTHER
}

private fun classifyEventString(value: String): Int = when (value) {
    "live" -> EVENT_LIVE
    "error" -> EVENT_ERROR
    "revoked" -> EVENT_REVOKED
    "closed" -> EVENT_CLOSED
    "shutdown" -> EVENT_SHUTDOWN
    else -> EVENT_OTHER
}

private fun parseRetryBytes(buf: ByteArray, start: Int, end: Int): Long {
    if (start >= end) {
        return -1L
    }
    var acc = 0L
    val limit = Long.MAX_VALUE / 10L
    val lastMax = (Long.MAX_VALUE % 10L).toInt()
    var i = start
    while (i < end) {
        val d = (buf[i].toInt() and 0xFF) - 48
        if (d < 0 || d > 9) {
            return -1L
        }
        if (acc > limit || (acc == limit && d > lastMax)) {
            return -1L
        }
        acc = acc * 10L + d
        i++
    }
    return acc
}

internal class SseByteReader(
    private val source: BufferedSource,
    maxEventBytes: Int,
) {
    private val maxEventBytes: Int = maxEventBytes.coerceAtLeast(1)
    private val readBuf = ByteArray(16384)
    private var readPos = 0
    private var readEnd = 0
    private var eof = false
    private var pendingCr = false

    private var lineBuf = ByteArray(512)
    private var lineLen = 0

    var dataBuf = ByteArray(2048)
        private set
    var dataLen = 0
        private set
    private var hasData = false
    private var eventKind = EVENT_OTHER
    private var hasEvent = false
    var retryMs: Long? = null
        private set

    fun fill(): Boolean {
        if (eof) {
            return false
        }
        readPos = 0
        val n = source.read(readBuf, 0, readBuf.size)
        if (n < 0) {
            readEnd = 0
            eof = true
            return false
        }
        readEnd = n
        return true
    }

    fun finishAtEof() {
        eof = true
    }

    fun tryNextEvent(): Int {
        val maxLineBytes = if (maxEventBytes > Int.MAX_VALUE - 64) Int.MAX_VALUE else maxEventBytes + 64
        while (true) {
            var i = readPos
            val end = readEnd
            while (i < end) {
                val b = readBuf[i]
                if (pendingCr) {
                    pendingCr = false
                    if (b == '\n'.code.toByte()) {
                        i++
                        readPos = i
                        continue
                    }
                }
                if (b == '\n'.code.toByte() || b == '\r'.code.toByte()) {
                    val segStart = readPos
                    val segLen = i - segStart
                    pendingCr = b == '\r'.code.toByte()
                    readPos = i + 1
                    val dispatched = if (lineLen == 0) {
                        processLine(readBuf, segStart, segLen)
                    } else {
                        appendLineBytes(readBuf, segStart, segLen, maxLineBytes)
                        val totalLen = lineLen
                        lineLen = 0
                        processLine(lineBuf, 0, totalLen)
                    }
                    if (dispatched != SSE_NEED_MORE) {
                        return dispatched
                    }
                    i = readPos
                    continue
                }
                i++
            }
            val rem = end - readPos
            if (rem > 0) {
                appendLineBytes(readBuf, readPos, rem, maxLineBytes)
                readPos = end
            }
            if (eof) {
                return SSE_EOF
            }
            return SSE_NEED_MORE
        }
    }

    private fun appendLineBytes(src: ByteArray, offset: Int, len: Int, maxLineBytes: Int) {
        val next = lineLen + len
        if (next > maxLineBytes) {
            throw TerraScaleError(
                kind = TerraScaleErrorKind.PARSE,
                code = "event_too_large",
                message = "A live event line exceeded WatchOptions.maxEventBytes ($maxLineBytes).",
            )
        }
        if (next > lineBuf.size) {
            var newSize = lineBuf.size * 2
            if (newSize < next) {
                newSize = next
            }
            lineBuf = lineBuf.copyOf(newSize)
        }
        System.arraycopy(src, offset, lineBuf, lineLen, len)
        lineLen = next
    }

    private fun processLine(buf: ByteArray, start: Int, len: Int): Int {
        if (len == 0) {
            if (hasData) {
                val kind = if (hasEvent) eventKind else EVENT_OTHER
                hasData = false
                hasEvent = false
                eventKind = EVENT_OTHER
                return kind
            }
            hasEvent = false
            eventKind = EVENT_OTHER
            dataLen = 0
            return SSE_NEED_MORE
        }
        if (buf[start] == ':'.code.toByte()) {
            return SSE_NEED_MORE
        }
        val end = start + len
        var colon = -1
        var i = start
        while (i < end) {
            if (buf[i] == ':'.code.toByte()) {
                colon = i
                break
            }
            i++
        }
        val fieldLen = if (colon < 0) len else colon - start
        var valStart = if (colon < 0) end else colon + 1
        if (valStart < end && buf[valStart] == ' '.code.toByte()) {
            valStart++
        }
        val valLen = end - valStart
        when {
            equalsBytesRange(buf, start, fieldLen, BYTES_DATA) -> {
                if (!hasData) {
                    dataLen = 0
                }
                val extra = if (hasData) 1 else 0
                val nextLen = dataLen + extra + valLen
                if (nextLen > maxEventBytes) {
                    throw TerraScaleError(
                        kind = TerraScaleErrorKind.PARSE,
                        code = "event_too_large",
                        message = "A live event exceeded WatchOptions.maxEventBytes ($maxEventBytes).",
                    )
                }
                if (nextLen > dataBuf.size) {
                    var newSize = dataBuf.size * 2
                    if (newSize < nextLen) {
                        newSize = nextLen
                    }
                    if (newSize > maxEventBytes) {
                        newSize = maxEventBytes
                    }
                    dataBuf = dataBuf.copyOf(newSize)
                }
                if (hasData) {
                    dataBuf[dataLen++] = '\n'.code.toByte()
                }
                System.arraycopy(buf, valStart, dataBuf, dataLen, valLen)
                dataLen += valLen
                hasData = true
            }
            equalsBytesRange(buf, start, fieldLen, BYTES_EVENT) -> {
                eventKind = classifyEventBytes(buf, valStart, valLen)
                hasEvent = true
            }
            equalsBytesRange(buf, start, fieldLen, BYTES_RETRY) -> {
                val parsed = parseRetryBytes(buf, valStart, end)
                if (parsed >= 0L) {
                    retryMs = parsed
                }
            }
        }
        return SSE_NEED_MORE
    }
}

internal class SseLineReader(private val stream: StreamingHttpResponse, maxEventBytes: Int) {
    private val maxEventBytes: Int = maxEventBytes.coerceAtLeast(1)
    private val data = StringBuilder(256)
    var retryMs: Long? = null
        private set
    var lastData: String = ""
        private set

    fun next(): Int {
        var eventKind = EVENT_OTHER
        var hasEvent = false
        data.setLength(0)
        var hasData = false
        var dataBytes = 0
        while (true) {
            val remaining = (maxEventBytes - dataBytes).coerceAtLeast(1)
            val lineLimit = if (remaining > Int.MAX_VALUE - 64) Int.MAX_VALUE else remaining + 64
            val line = stream.readLine(lineLimit) ?: return SSE_EOF
            if (line.isEmpty()) {
                if (hasData) {
                    lastData = data.toString()
                    return if (hasEvent) eventKind else EVENT_OTHER
                }
                eventKind = EVENT_OTHER
                hasEvent = false
                dataBytes = 0
                continue
            }
            if (line[0] == ':') {
                continue
            }
            val colon = line.indexOf(':')
            val valStart = when {
                colon < 0 -> line.length
                colon + 1 < line.length && line[colon + 1] == ' ' -> colon + 2
                else -> colon + 1
            }
            if (colon == 4 && line.startsWith("data")) {
                val lineBytes = utf8ByteLength(line, valStart, line.length)
                val nextBytes = dataBytes + lineBytes + (if (hasData) 1 else 0)
                if (nextBytes > maxEventBytes) {
                    throw TerraScaleError(
                        kind = TerraScaleErrorKind.PARSE,
                        code = "event_too_large",
                        message = "A live event exceeded WatchOptions.maxEventBytes ($maxEventBytes).",
                    )
                }
                if (hasData) {
                    data.append('\n')
                }
                data.append(line, valStart, line.length)
                dataBytes = nextBytes
                hasData = true
            } else if (colon == 5 && line.startsWith("event")) {
                eventKind = classifyEventString(if (valStart == line.length) "" else line.substring(valStart))
                hasEvent = true
            } else if (colon == 5 && line.startsWith("retry")) {
                val parsed = parseNonNegativeAsciiLong(line, valStart, line.length)
                if (parsed >= 0L) {
                    retryMs = parsed
                }
            }
        }
    }
}

private fun utf8ByteLength(s: String, start: Int, end: Int): Int {
    var i = start
    var bytes = 0
    while (i < end) {
        val ch = s[i]
        val code = ch.code
        if (code < 0x80) {
            bytes++
            i++
        } else if (code < 0x800) {
            bytes += 2
            i++
        } else if (Character.isHighSurrogate(ch) && i + 1 < end && Character.isLowSurrogate(s[i + 1])) {
            bytes += 4
            i += 2
        } else {
            bytes += 3
            i++
        }
    }
    return bytes
}
