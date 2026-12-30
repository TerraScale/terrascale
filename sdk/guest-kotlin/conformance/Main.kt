import terrascale.*
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.*

@Serializable
data class Note(val title: String)

fun main() = app {
    get("/ping") { text("pong") }
    get("/hello/:name") { text("Hello " + it.params.getValue("name")) }
    get("/auth") { text(it.requireUser().id) }
    get("/hash") { text(cryptoHash("sha256", "abc".encodeToByteArray()).body.toHexString()) }
    get("/session") { text(authSession().user?.id ?: "anonymous") }
    post("/notes") {
        val notes = collection<Note>("notes")
        val note = notes.insert(Note("hello"))
        text(notes.get(note.id)!!.data.title)
    }
    post("/files") {
        filesPut("files", "test", body = "abc".encodeToByteArray())
        text(filesGet("files", "test", offset = 1, length = 2).body.decodeToString())
    }
    post("/queue") {
        queuesSend(queue = "notes", payload = JsonPrimitive("hello"))
        val message = queuesReceive(queue = "notes").messages.first()
        queuesAck(queue = "notes", id = message.id, lease = message.lease)
        text(message.payload.jsonPrimitive.content)
    }
    post("/room") { text(realtimePublish("notes", "change").delivered) }
    post("/purge") { text(realtimePurgeCache(tags = listOf("notes")).delivered) }
    var instance: String? = null
    onStart { input, _ -> instance = input.instance.id; EventResult(ok = true) }
    onStop { _, _ -> instance = null; EventResult(ok = true) }
    beforeUpload { _, _ -> HandleOutput(200) }
    handleTool { event, _ -> AppCallCallResult(event.payload) }
    get("/instance") { text(if (instance != null && instance == it.input.instance?.id) "started" else "missing") }
    get("/cookie") { text(it.cookie("theme").orEmpty()) }
    post("/form") { text(it.form("title").orEmpty()) }
    post("/escape") { text(escapeHtml(it.body.decodeToString())) }
    get("/shared") { text(it.sharedAsset("theme", "theme.css").orEmpty()) }
    get("/links") { text(signInUrl("/notes") + " " + signOutUrl("/notes")) }
    get("/cache") { text("cached").cachePublic(60) }
    post("/cursor") {
        val notes = collection<Note>("notes")
        repeat(2) { notes.insert(Note("cursor")) }
        var count = 0
        var cursor: String? = null
        do {
            val page = notes.query(Filter.eq("title", "cursor"), limit = 1, cursor = cursor)
            count += page.items.size
            cursor = page.nextCursor
        } while (cursor != null)
        text(count.toString())
    }
    post("/conflict") {
        val notes = collection<Note>("notes")
        val note = notes.insert(Note("original"))
        val patch = buildJsonObject { put("title", "updated") }
        notes.update(note.id, patch, note.updatedAt)
        try {
            notes.update(note.id, patch, note.updatedAt)
            text("missing conflict", 500)
        } catch (e: HostError) { text(e.code) }
    }
    post("/upload") { text(it.input.uploads.first().fileName) }
    get("/live") {
        val d = live("notes").directive!!
        text(d.string("kind") + ":" + d.string("room"))
    }
    get("/socket") {
        val d = socket("notes").directive!!
        text(d.string("kind") + ":" + d.getValue("room").jsonArray.first().jsonPrimitive.content)
    }
    get("/proxy") {
        val d = proxy("https://example.invalid", byteArrayOf(), transform = "transform").directive!!
        text(d.string("kind") + ":" + d.string("transform"))
    }
    val description = DescribeManifestOutput(
        menu = listOf(buildJsonObject { put("id", "notes"); put("path", "/notes"); put("label", localized("Notes", "Notas")) }),
        permissions = listOf(buildJsonObject { put("id", "read"); put("label", localized("Read", "Ler")) }),
        tools = listOf(buildJsonObject { put("name", "lookup"); put("export", "handle_tool"); put("description", localized("Lookup", "Consultar")); put("input", buildJsonObject { put("type", "object") }) })
    )
    describeManifest { _, _ -> description }
    get("/manifest") {
        val item = description.menu!!.first()
        text(listOf(item.string("id"), item.string("path"), description.permissions!!.first().string("id"),
            description.tools!!.first().string("name")).joinToString(":"))
    }
    fun quote(reference: String) = PaymentQuoteOutput(reference, 125, "usd", "Note")
    fun confirm(receipt: String) = PaymentConfirmOutput(if (receipt.isEmpty()) 400 else 200)
    paymentQuote { event, _ -> quote(event.reference) }
    paymentConfirm { event, _ -> confirm(event.receipt) }
    post("/quote") {
        val q = quote(it.body.decodeToString())
        text("${q.reference}:${q.amount}:${q.currency}")
    }
    post("/confirm") { text(confirm(it.body.decodeToString()).status.toString()) }
    fun consume(payload: JsonElement) = payload.jsonPrimitive.content
    fun reminder(payload: JsonElement) = payload.jsonPrimitive.content
    fun tick(name: String) = name.trim()
    onQueueMessage { event, _ -> consume(event.payload); EventResult(ok = true) }
    onJob { event, _ -> reminder(event.payload); EventResult(ok = true) }
    onCron { event, _ -> tick(event.name); EventResult(ok = true) }
    post("/consumer") { text(consume(JsonPrimitive(it.body.decodeToString()))) }
    post("/job") { text(reminder(JsonPrimitive(it.body.decodeToString()))) }
    post("/cron") { text(tick(it.body.decodeToString())) }
    post("/timing-error") {
        val probe = IllegalStateException("probe")
        try {
            span<Response>("failure") { throw probe }
        } catch (e: IllegalStateException) {
            if (e !== probe) throw e
            text("caught")
        }
    }
    post("/timing") { span("notes.duration") { text("timed") } }
    post("/host/:module/:op") { request ->
        val module = request.params.getValue("module")
        val meta = Json.parseToJsonElement(request.body.decodeToString()).jsonObject
        val body = request.input.headers.firstOrNull { it.first().equals("x-probe-body", true) }?.last().orEmpty()
        val response = buildJsonObject {
            try {
                val answer = call(module, request.params.getValue("op"), meta, body.encodeToByteArray())
                put("result", if (module == "ts_secrets") buildJsonObject { put("value", "[redacted]") } else answer.meta)
                put("bytes", answer.body.size)
            } catch (e: HostError) { put("code", e.code) }
        }
        text(response.toString())
    }
}

private fun JsonObject.string(key: String) = getValue(key).jsonPrimitive.content
