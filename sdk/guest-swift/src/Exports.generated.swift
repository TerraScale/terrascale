import FoundationEssentials

struct HandleInputUploadsItem: Decodable {
    var field: String
    var fileName: String
    var key: String
    var bucket: String
    var sizeBytes: Int64
    var sha256: String
    var contentType: String
}

typealias HandleInputUser = AuthSessionResultUser

typealias HandleInputTenant = AuthSessionResultTenant

struct HandleInputInstance: Decodable {
    var id: String
    var calls: Int64?
    var startedAt: String?
    var key: String?
}

struct HandleInput: Decodable {
    var id: String
    var method: String
    var path: String
    var query: String
    var headers: [[String]]
    var cookies: [String: JSONValue]
    var host: String
    var scheme: String
    var mount: String
    var ip: String
    var app: String
    var version: String
    var uploads: [HandleInputUploadsItem]
    var fields: [String: JSONValue]
    var time: String
    var sharedAssets: [String: JSONValue]?
    var user: HandleInputUser?
    var tenant: HandleInputTenant?
    var instance: HandleInputInstance?
}

struct HandleOutputCookiesItem: Encodable {
    var name: String
    var value: String
    var path: String?
    var domain: String?
    var maxAge: Int64?
    var httpOnly: Bool?
    var secure: Bool?
    var sameSite: String?
}

struct HandleOutput: Encodable {
    var status: Int64
    var headers: [[String]]?
    var cookies: [HandleOutputCookiesItem]?
    var directive: [String: JSONValue]?
}

@_cdecl("handle")
public func exportHandle() -> Int32 {
    serve(handle)
}

typealias BeforeUploadInputUploadsItem = HandleInputUploadsItem

typealias BeforeUploadInputUser = AuthSessionResultUser

typealias BeforeUploadInputTenant = AuthSessionResultTenant

typealias BeforeUploadInputInstance = HandleInputInstance

struct BeforeUploadInput: Decodable {
    var id: String
    var method: String
    var path: String
    var query: String
    var headers: [[String]]
    var cookies: [String: JSONValue]
    var host: String
    var scheme: String
    var mount: String
    var ip: String
    var app: String
    var version: String
    var uploads: [BeforeUploadInputUploadsItem]
    var fields: [String: JSONValue]
    var time: String
    var sharedAssets: [String: JSONValue]?
    var user: BeforeUploadInputUser?
    var tenant: BeforeUploadInputTenant?
    var instance: BeforeUploadInputInstance?
}

typealias BeforeUploadOutput = HandleOutput

#if TS_before_upload
@_cdecl("before_upload")
public func exportBeforeUpload() -> Int32 {
    serve(beforeUpload)
}
#endif

typealias OnWsConnectInput = BeforeUploadInput

typealias OnWsConnectOutput = HandleOutput

#if TS_on_ws_connect
@_cdecl("on_ws_connect")
public func exportOnWsConnect() -> Int32 {
    serve(onWsConnect)
}
#endif

typealias OnWsMessageInputUser = AuthSessionResultUser

typealias OnWsMessageInputTenant = AuthSessionResultTenant

typealias OnWsMessageInputInstance = HandleInputInstance

struct OnWsMessageInput: Decodable {
    var connection: String
    var rooms: [String]
    var state: JSONValue?
    var binary: Bool
    var user: OnWsMessageInputUser?
    var tenant: OnWsMessageInputTenant?
    var instance: OnWsMessageInputInstance?
}

struct OnWsMessageOutput: Encodable {
    var actions: [[String: JSONValue]]
    var state: JSONValue?
    var parts: [Int64]?
}

#if TS_on_ws_message
@_cdecl("on_ws_message")
public func exportOnWsMessage() -> Int32 {
    invoke(onWsMessage as (Packet<OnWsMessageInput>) throws -> Packet<OnWsMessageOutput>)
}
#endif

typealias OnWsCloseInputInstance = HandleInputInstance

struct OnWsCloseInput: Decodable {
    var connection: String
    var rooms: [String]
    var state: JSONValue?
    var code: Int64
    var instance: OnWsCloseInputInstance?
}

struct OnWsCloseOutput: Encodable {
    var actions: [[String: JSONValue]]?
    var state: JSONValue?
    var parts: [Int64]?
}

#if TS_on_ws_close
@_cdecl("on_ws_close")
public func exportOnWsClose() -> Int32 {
    invoke(onWsClose as (Packet<OnWsCloseInput>) throws -> Packet<OnWsCloseOutput>)
}
#endif

struct RenderInputChangesItem: Decodable {
    var database: String
    var collection: String
    var id: String
    var op: String
}

struct RenderInputMessage: Decodable {
    var event: String
    var data: JSONValue?
}

typealias RenderInputUser = AuthSessionResultUser

typealias RenderInputTenant = AuthSessionResultTenant

typealias RenderInputInstance = HandleInputInstance

struct RenderInput: Decodable {
    var event: String
    var changes: [RenderInputChangesItem]?
    var message: RenderInputMessage?
    var state: JSONValue?
    var path: String
    var query: String
    var version: String
    var user: RenderInputUser?
    var tenant: RenderInputTenant?
    var instance: RenderInputInstance?
    var room: String?
}

struct RenderOutput: Encodable {
    var events: [[String: JSONValue]]
    var state: JSONValue?
}

#if TS_render
@_cdecl("render")
public func exportRender() -> Int32 {
    invoke(render as (Packet<RenderInput>) throws -> Packet<RenderOutput>)
}
#endif

typealias TransformInputInstance = HandleInputInstance

struct TransformInput: Decodable {
    var event: String
    var data: String
    var index: Int64
    var state: JSONValue?
    var instance: TransformInputInstance?
}

struct TransformOutput: Encodable {
    var events: [[String: JSONValue]]
    var state: JSONValue?
    var done: Bool?
}

#if TS_transform
@_cdecl("transform")
public func exportTransform() -> Int32 {
    invoke(transform as (Packet<TransformInput>) throws -> Packet<TransformOutput>)
}
#endif

typealias OnQueueMessageInputInstance = HandleInputInstance

typealias OnQueueMessageInputTenant = AuthSessionResultTenant

struct OnQueueMessageInput: Decodable {
    var queue: String
    var id: String
    var attempt: Int64
    var payload: JSONValue
    var instance: OnQueueMessageInputInstance?
    var tenant: OnQueueMessageInputTenant?
}

struct OnQueueMessageOutput: Encodable {
    var ok: Bool?
}

#if TS_on_queue_message
@_cdecl("on_queue_message")
public func exportOnQueueMessage() -> Int32 {
    invoke(onQueueMessage as (Packet<OnQueueMessageInput>) throws -> Packet<OnQueueMessageOutput>)
}
#endif

typealias OnJobInputInstance = HandleInputInstance

typealias OnJobInputTenant = AuthSessionResultTenant

struct OnJobInput: Decodable {
    var id: String
    var export: String
    var attempt: Int64
    var payload: JSONValue
    var dueAt: String
    var instance: OnJobInputInstance?
    var tenant: OnJobInputTenant?
}

typealias OnJobOutput = OnQueueMessageOutput

#if TS_on_job
@_cdecl("on_job")
public func exportOnJob() -> Int32 {
    invoke(onJob as (Packet<OnJobInput>) throws -> Packet<OnJobOutput>)
}
#endif

typealias OnCronInputTenant = AuthSessionResultTenant

typealias OnCronInputInstance = HandleInputInstance

struct OnCronInput: Decodable {
    var name: String
    var scheduledAt: String
    var attempt: Int64
    var tenant: OnCronInputTenant?
    var instance: OnCronInputInstance?
}

typealias OnCronOutput = OnQueueMessageOutput

#if TS_on_cron
@_cdecl("on_cron")
public func exportOnCron() -> Int32 {
    invoke(onCron as (Packet<OnCronInput>) throws -> Packet<OnCronOutput>)
}
#endif

typealias OnStartInputTenant = AuthSessionResultTenant

typealias OnStartInputInstance = HandleInputInstance

struct OnStartInput: Decodable {
    var tenant: OnStartInputTenant?
    var version: String
    var instance: OnStartInputInstance
}

typealias OnStartOutput = OnQueueMessageOutput

#if TS_on_start
@_cdecl("on_start")
public func exportOnStart() -> Int32 {
    invoke(onStart as (Packet<OnStartInput>) throws -> Packet<OnStartOutput>)
}
#endif

struct OnStopInput: Decodable {
    var reason: String
}

typealias OnStopOutput = OnQueueMessageOutput

#if TS_on_stop
@_cdecl("on_stop")
public func exportOnStop() -> Int32 {
    invoke(onStop as (Packet<OnStopInput>) throws -> Packet<OnStopOutput>)
}
#endif

typealias PaymentQuoteInputUser = AuthSessionResultUser

typealias PaymentQuoteInputTenant = AuthSessionResultTenant

typealias PaymentQuoteInputInstance = HandleInputInstance

struct PaymentQuoteInput: Decodable {
    var reference: String
    var page: String
    var user: PaymentQuoteInputUser?
    var tenant: PaymentQuoteInputTenant?
    var instance: PaymentQuoteInputInstance?
}

struct PaymentQuoteOutput: Encodable {
    var reference: String
    var amount: Int64
    var currency: String
    var title: String
    var language: String?
    var status: Int64?
}

#if TS_payment_quote
@_cdecl("payment_quote")
public func exportPaymentQuote() -> Int32 {
    invoke(paymentQuote as (Packet<PaymentQuoteInput>) throws -> Packet<PaymentQuoteOutput>)
}
#endif

typealias PaymentConfirmInputInstance = HandleInputInstance

typealias PaymentConfirmInputTenant = AuthSessionResultTenant

struct PaymentConfirmInput: Decodable {
    var reference: String
    var receipt: String
    var amount: Int64
    var currency: String
    var mode: String
    var userId: String
    var page: String
    var invocationId: String
    var instance: PaymentConfirmInputInstance?
    var tenant: PaymentConfirmInputTenant?
}

struct PaymentConfirmOutput: Encodable {
    var status: Int64
    var reference: String?
    var receipt: String?
    var amount: Int64?
    var currency: String?
}

#if TS_payment_confirm
@_cdecl("payment_confirm")
public func exportPaymentConfirm() -> Int32 {
    invoke(paymentConfirm as (Packet<PaymentConfirmInput>) throws -> Packet<PaymentConfirmOutput>)
}
#endif

typealias DescribeManifestInputInstance = HandleInputInstance

struct DescribeManifestInput: Decodable {
    var instance: DescribeManifestInputInstance?
}

struct DescribeManifestOutput: Encodable {
    var menu: [[String: JSONValue]]?
    var permissions: [[String: JSONValue]]?
    var tools: [[String: JSONValue]]?
}

#if TS_describe_manifest
@_cdecl("describe_manifest")
public func exportDescribeManifest() -> Int32 {
    invoke(describeManifest as (Packet<DescribeManifestInput>) throws -> Packet<DescribeManifestOutput>)
}
#endif

struct HandleToolInputCaller: Decodable {
    var app: String
}

typealias HandleToolInputUser = AuthSessionResultUser

typealias HandleToolInputTenant = AuthSessionResultTenant

typealias HandleToolInputInstance = HandleInputInstance

struct HandleToolInput: Decodable {
    var payload: JSONValue
    var caller: HandleToolInputCaller
    var user: HandleToolInputUser?
    var tenant: HandleToolInputTenant?
    var instance: HandleToolInputInstance?
}

struct HandleToolOutput: Encodable {
    var result: JSONValue
}

#if TS_handle_tool
@_cdecl("handle_tool")
public func exportHandleTool() -> Int32 {
    invoke(handleTool as (Packet<HandleToolInput>) throws -> Packet<HandleToolOutput>)
}
#endif
