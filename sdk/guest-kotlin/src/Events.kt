package terrascale

import kotlinx.serialization.*
import kotlinx.serialization.json.*

@Serializable
data class HandleInputUploadsItem(
    val field: String,
    val fileName: String,
    val key: String,
    val bucket: String,
    val sizeBytes: Int,
    val sha256: String,
    val contentType: String
)

@Serializable
data class HandleInputInstance(
    val id: String,
    val calls: Int? = null,
    val startedAt: String? = null,
    val key: String? = null
)

@Serializable
data class HandleInput(
    val id: String,
    val method: String,
    val path: String,
    val query: String,
    val headers: List<List<String>>,
    val cookies: JsonObject,
    val host: String,
    val scheme: String,
    val mount: String,
    val ip: String,
    val app: String,
    val version: String,
    val uploads: List<HandleInputUploadsItem>,
    val fields: JsonObject,
    val time: String,
    val sharedAssets: JsonObject = JsonObject(emptyMap()),
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

@Serializable
data class HandleOutputCookiesItem(
    val name: String,
    val value: String,
    val path: String? = null,
    val domain: String? = null,
    val maxAge: Int? = null,
    val httpOnly: Boolean? = null,
    val secure: Boolean? = null,
    val sameSite: String? = null
)

@Serializable
data class HandleOutput(
    val status: Int,
    val headers: List<List<String>>? = null,
    val cookies: List<HandleOutputCookiesItem>? = null,
    val directive: JsonObject? = null
)

fun App.handle(handler: (HandleInput, ByteArray) -> HandleOutput) = register("handle") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class BeforeUploadInput(
    val id: String,
    val method: String,
    val path: String,
    val query: String,
    val headers: List<List<String>>,
    val cookies: JsonObject,
    val host: String,
    val scheme: String,
    val mount: String,
    val ip: String,
    val app: String,
    val version: String,
    val uploads: List<HandleInputUploadsItem>,
    val fields: JsonObject,
    val time: String,
    val sharedAssets: JsonObject = JsonObject(emptyMap()),
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

fun App.beforeUpload(handler: (BeforeUploadInput, ByteArray) -> HandleOutput) = register("before_upload") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

fun App.onWsConnect(handler: (BeforeUploadInput, ByteArray) -> HandleOutput) = register("on_ws_connect") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnWsMessageInput(
    val connection: String,
    val rooms: List<String>,
    val state: JsonElement? = null,
    val binary: Boolean,
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

@Serializable
data class OnWsMessageOutput(
    val actions: List<JsonObject>,
    val state: JsonElement? = null,
    val parts: List<Int>? = null
)

fun App.onWsMessage(handler: (OnWsMessageInput, ByteArray) -> OnWsMessageOutput) = register("on_ws_message") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnWsCloseInput(
    val connection: String,
    val rooms: List<String>,
    val state: JsonElement? = null,
    val code: Int,
    val instance: HandleInputInstance? = null
)

@Serializable
data class OnWsCloseOutput(
    val actions: List<JsonObject>? = null,
    val state: JsonElement? = null,
    val parts: List<Int>? = null
)

fun App.onWsClose(handler: (OnWsCloseInput, ByteArray) -> OnWsCloseOutput) = register("on_ws_close") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class RenderInputChangesItem(
    val database: String,
    val collection: String,
    val id: String,
    val op: String
)

@Serializable
data class RenderInputMessage(
    val event: String,
    val data: JsonElement? = null
)

@Serializable
data class RenderInput(
    val event: String,
    val changes: List<RenderInputChangesItem>? = null,
    val message: RenderInputMessage? = null,
    val state: JsonElement? = null,
    val path: String,
    val query: String,
    val version: String,
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null,
    val room: String? = null
)

@Serializable
data class RenderOutput(
    val events: List<JsonObject>,
    val state: JsonElement? = null
)

fun App.render(handler: (RenderInput, ByteArray) -> RenderOutput) = register("render") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class TransformInput(
    val event: String,
    val data: String,
    val index: Int,
    val state: JsonElement? = null,
    val instance: HandleInputInstance? = null
)

@Serializable
data class TransformOutput(
    val events: List<JsonObject>,
    val state: JsonElement? = null,
    val done: Boolean? = null
)

fun App.transform(handler: (TransformInput, ByteArray) -> TransformOutput) = register("transform") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnQueueMessageInput(
    val queue: String,
    val id: String,
    val attempt: Int,
    val payload: JsonElement,
    val instance: HandleInputInstance? = null,
    val tenant: AuthSessionResultTenant? = null
)

@Serializable
data class EventResult(
    val ok: Boolean? = null
)

fun App.onQueueMessage(handler: (OnQueueMessageInput, ByteArray) -> EventResult) = register("on_queue_message") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnJobInput(
    val id: String,
    val export: String,
    val attempt: Int,
    val payload: JsonElement,
    val dueAt: String,
    val instance: HandleInputInstance? = null,
    val tenant: AuthSessionResultTenant? = null
)

fun App.onJob(handler: (OnJobInput, ByteArray) -> EventResult) = register("on_job") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnCronInput(
    val name: String,
    val scheduledAt: String,
    val attempt: Int,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

fun App.onCron(handler: (OnCronInput, ByteArray) -> EventResult) = register("on_cron") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnStartInput(
    val tenant: AuthSessionResultTenant? = null,
    val version: String,
    val instance: HandleInputInstance
)

fun App.onStart(handler: (OnStartInput, ByteArray) -> EventResult) = register("on_start") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class OnStopInput(
    val reason: String
)

fun App.onStop(handler: (OnStopInput, ByteArray) -> EventResult) = register("on_stop") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class PaymentQuoteInput(
    val reference: String,
    val page: String,
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

@Serializable
data class PaymentQuoteOutput(
    val reference: String,
    val amount: Int,
    val currency: String,
    val title: String,
    val language: String? = null,
    val status: Int? = null
)

fun App.paymentQuote(handler: (PaymentQuoteInput, ByteArray) -> PaymentQuoteOutput) = register("payment_quote") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class PaymentConfirmInput(
    val reference: String,
    val receipt: String,
    val amount: Int,
    val currency: String,
    val mode: String,
    val userId: String,
    val page: String,
    val invocationId: String,
    val instance: HandleInputInstance? = null,
    val tenant: AuthSessionResultTenant? = null
)

@Serializable
data class PaymentConfirmOutput(
    val status: Int,
    val reference: String? = null,
    val receipt: String? = null,
    val amount: Int? = null,
    val currency: String? = null
)

fun App.paymentConfirm(handler: (PaymentConfirmInput, ByteArray) -> PaymentConfirmOutput) = register("payment_confirm") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class DescribeManifestInput(
    val instance: HandleInputInstance? = null
)

@Serializable
data class DescribeManifestOutput(
    val menu: List<JsonObject>? = null,
    val permissions: List<JsonObject>? = null,
    val tools: List<JsonObject>? = null
)

fun App.describeManifest(handler: (DescribeManifestInput, ByteArray) -> DescribeManifestOutput) = register("describe_manifest") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}

@Serializable
data class HandleToolInputCaller(
    val app: String
)

@Serializable
data class HandleToolInput(
    val payload: JsonElement,
    val caller: HandleToolInputCaller,
    val user: AuthSessionResultUser? = null,
    val tenant: AuthSessionResultTenant? = null,
    val instance: HandleInputInstance? = null
)

fun App.handleTool(handler: (HandleToolInput, ByteArray) -> AppCallCallResult) = register("handle_tool") { meta, bytes ->
    Output(wire.encodeToJsonElement(handler(wire.decodeFromJsonElement(meta), bytes)))
}
