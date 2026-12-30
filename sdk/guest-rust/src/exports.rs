use std::panic::{catch_unwind, AssertUnwindSafe};

use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

use crate::clients::apps::{
    clear_current_shared_assets, set_current_shared_assets, AppDescription, ToolInput, ToolOutput,
};
use crate::clients::telemetry;
use crate::directives::{ProxyOutput, RenderOutput, SocketOutput};
use crate::error::Result;
use crate::frame::{truncate_utf8, Frame, MAX_ERROR_TEXT};
use crate::host::{
    install_panic_hook, panic_payload_to_error, read_input_bytes, set_current_format,
    set_current_instance, set_error, write_output,
};
use crate::types::{
    CronEvent, InstanceInfo, JobEvent, OkReply, PaymentConfirmInput, PaymentConfirmOutput,
    PaymentQuoteInput, PaymentQuoteOutput, ProxyInput, QueueEvent, RenderInput, Request, Response,
    StartEvent, StopEvent, WsCloseInput, WsMessageInput,
};

#[derive(Deserialize)]
struct InstanceEnvelope {
    #[serde(default)]
    instance: Option<InstanceInfo>,
    #[serde(default)]
    tenant: Option<crate::TenantInfo>,
    #[serde(default)]
    room: Option<String>,
    #[serde(default, rename = "dueAt")]
    due_at: Option<String>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EventContext {
    pub tenant: Option<crate::TenantInfo>,
    pub room: Option<String>,
    pub due_at: Option<String>,
}

thread_local! {
    static EVENT: std::cell::RefCell<EventContext> = std::cell::RefCell::default();
}

pub fn current_event() -> EventContext {
    EVENT.with(|event| event.borrow().clone())
}

struct SharedAssetsGuard;

impl Drop for SharedAssetsGuard {
    fn drop(&mut self) {
        clear_current_shared_assets();
    }
}

struct InstanceGuard;

impl Drop for InstanceGuard {
    fn drop(&mut self) {
        set_current_instance(None);
        EVENT.with(|event| event.take());
    }
}

pub fn execute_frame<F>(raw: &[u8], handler: F) -> std::result::Result<Vec<u8>, String>
where
    F: FnOnce(Frame) -> Result<Frame>,
{
    install_panic_hook();
    telemetry::reset_scope();
    let _instance_guard = InstanceGuard;
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<Vec<u8>> {
        let frame = Frame::decode(raw)?;
        set_current_format(frame.format);
        let meta = frame.decode_meta::<InstanceEnvelope>()?;
        set_current_instance(meta.instance);
        EVENT.with(|event| event.replace(EventContext {
            tenant: meta.tenant,
            room: meta.room,
            due_at: meta.due_at,
        }));
        let output = handler(frame)?;
        output.encode()
    }));
    match result {
        Ok(Ok(bytes)) => Ok(bytes),
        Ok(Err(err)) => {
            telemetry::capture_unhandled_error(&err, "export");
            Err(truncate_utf8(&err.to_string(), MAX_ERROR_TEXT))
        }
        Err(payload) => {
            let msg = truncate_utf8(&panic_payload_to_error(payload).to_string(), MAX_ERROR_TEXT);
            telemetry::capture_panic_message(&msg, "export");
            Err(msg)
        }
    }
}

fn dispatch_io<F>(handler: F) -> i32
where
    F: FnOnce(Frame) -> Result<Frame>,
{
    install_panic_hook();
    let raw = match read_input_bytes() {
        Ok(bytes) => bytes,
        Err(err) => {
            set_error(&err.to_string());
            return 1;
        }
    };
    match execute_frame(&raw, handler) {
        Ok(bytes) => match write_output(&bytes) {
            Ok(()) => 0,
            Err(err) => {
                set_error(&err.to_string());
                1
            }
        },
        Err(message) => {
            set_error(&message);
            1
        }
    }
}

fn encode_reply<T: Serialize>(
    format: crate::frame::Format,
    meta: &T,
    body: Vec<u8>,
) -> Result<Frame> {
    Frame::from_meta(format, meta, body)
}

pub fn run_on_start<F>(handler: F) -> i32
where
    F: FnOnce(StartEvent) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let event: StartEvent = frame.decode_meta()?;
        handler(event)?;
        encode_reply(format, &OkReply::default(), Vec::new())
    })
}

pub fn run_on_stop<F>(handler: F) -> i32
where
    F: FnOnce(StopEvent) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let event: StopEvent = frame.decode_meta()?;
        handler(event)?;
        encode_reply(format, &OkReply::default(), Vec::new())
    })
}

pub fn run_handle<F>(handler: F) -> i32
where
    F: FnOnce(Request) -> Result<Response>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let mut req: Request = frame.decode_meta()?;
        req.body = frame.body;
        set_current_shared_assets(&req.shared_assets);
        let _guard = SharedAssetsGuard;
        let outcome = catch_unwind(AssertUnwindSafe(|| handler(req)));
        let resp = match outcome {
            Ok(Ok(resp)) => resp,
            Ok(Err(err)) => {
                telemetry::capture_unhandled_error(&err, "http");
                Response::text(500, "internal error")
            }
            Err(payload) => {
                let msg =
                    truncate_utf8(&panic_payload_to_error(payload).to_string(), MAX_ERROR_TEXT);
                telemetry::capture_panic_message(&msg, "http");
                Response::text(500, "internal error")
            }
        };
        let (meta, body) = resp.into_meta();
        encode_reply(format, &meta, body)
    })
}

pub fn run_upload<F>(handler: F) -> i32
where
    F: FnOnce(Request) -> Result<Response>,
{
    run_handle(handler)
}

pub fn run_ws_connect<F>(handler: F) -> i32
where
    F: FnOnce(Request) -> Result<Response>,
{
    run_handle(handler)
}

pub fn run_cron<F>(handler: F) -> i32
where
    F: FnOnce(CronEvent) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let event: CronEvent = frame.decode_meta()?;
        handler(event)?;
        encode_reply(format, &OkReply::default(), Vec::new())
    })
}

pub fn run_queue<T, F>(handler: F) -> i32
where
    T: DeserializeOwned,
    F: FnOnce(QueueEvent<T>) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let event: QueueEvent<T> = frame.decode_meta()?;
        handler(event)?;
        encode_reply(format, &OkReply::default(), Vec::new())
    })
}

pub fn run_job<T, F>(handler: F) -> i32
where
    T: DeserializeOwned,
    F: FnOnce(JobEvent<T>) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let event: JobEvent<T> = frame.decode_meta()?;
        handler(event)?;
        encode_reply(format, &OkReply::default(), Vec::new())
    })
}

pub fn run_payment_quote<F>(handler: F) -> i32
where
    F: FnOnce(PaymentQuoteInput) -> Result<PaymentQuoteOutput>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let input: PaymentQuoteInput = frame.decode_meta()?;
        let quote = handler(input)?;
        quote.validate()?;
        encode_reply(format, &quote, Vec::new())
    })
}

pub fn run_payment_confirm<F>(handler: F) -> i32
where
    F: FnOnce(PaymentConfirmInput) -> Result<()>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let input: PaymentConfirmInput = frame.decode_meta()?;
        let reply = PaymentConfirmOutput {
            status: 200,
            reference: input.reference.clone(),
            receipt: input.receipt.clone(),
            amount: input.amount,
            currency: input.currency.clone(),
        };
        handler(input)?;
        encode_reply(format, &reply, Vec::new())
    })
}

pub fn run_render<F>(handler: F) -> i32
where
    F: FnOnce(RenderInput) -> Result<RenderOutput>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let input: RenderInput = frame.decode_meta()?;
        let output = handler(input)?;
        encode_reply(format, &output, Vec::new())
    })
}

pub fn run_proxy_transform<F>(handler: F) -> i32
where
    F: FnOnce(ProxyInput) -> Result<ProxyOutput>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let input: ProxyInput = frame.decode_meta()?;
        let output = handler(input)?;
        encode_reply(format, &output, Vec::new())
    })
}

pub fn run_ws_message<F>(handler: F) -> i32
where
    F: FnOnce(WsMessageInput) -> Result<SocketOutput>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let mut input: WsMessageInput = frame.decode_meta()?;
        input.body = frame.body;
        let output = handler(input)?;
        let (meta, body) = output.into_meta();
        encode_reply(format, &meta, body)
    })
}

pub fn run_ws_close<F>(handler: F) -> i32
where
    F: FnOnce(WsCloseInput) -> Result<SocketOutput>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let input: WsCloseInput = frame.decode_meta()?;
        let output = handler(input)?;
        let (meta, body) = output.into_meta();
        encode_reply(format, &meta, body)
    })
}

pub fn run_tool<T, R, F>(handler: F) -> i32
where
    T: DeserializeOwned,
    R: Serialize,
    F: FnOnce(ToolInput<T>) -> Result<ToolOutput<R>>,
{
    #[derive(Serialize)]
    struct ToolEnvelope<Res> {
        result: Res,
    }
    dispatch_io(|frame| {
        let format = frame.format;
        let mut input: ToolInput<T> = frame.decode_meta()?;
        input.body = frame.body;
        let output = handler(input)?;
        encode_reply(
            format,
            &ToolEnvelope {
                result: output.result,
            },
            output.body,
        )
    })
}

pub fn run_describe_manifest<F>(handler: F) -> i32
where
    F: FnOnce() -> Result<AppDescription>,
{
    dispatch_io(|frame| {
        let format = frame.format;
        let description = handler()?;
        encode_reply(format, &description, Vec::new())
    })
}

#[macro_export]
macro_rules! export_on_start {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_start() -> i32 {
            $crate::exports::run_on_start($handler)
        }
    };
}

#[macro_export]
macro_rules! export_on_stop {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_stop() -> i32 {
            $crate::exports::run_on_stop($handler)
        }
    };
}

#[macro_export]
macro_rules! export_handle {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn handle() -> i32 {
            $crate::exports::run_handle($handler)
        }
    };
}

#[macro_export]
macro_rules! export_upload {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn before_upload() -> i32 {
            $crate::exports::run_upload($handler)
        }
    };
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_upload($handler)
        }
    };
}

#[macro_export]
macro_rules! export_cron {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_cron() -> i32 {
            $crate::exports::run_cron($handler)
        }
    };
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_cron($handler)
        }
    };
}

#[macro_export]
macro_rules! export_queue {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_queue_message() -> i32 {
            $crate::exports::run_queue($handler)
        }
    };
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_queue($handler)
        }
    };
}

#[macro_export]
macro_rules! export_job {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_job() -> i32 {
            $crate::exports::run_job($handler)
        }
    };
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_job($handler)
        }
    };
}

#[macro_export]
macro_rules! export_payment_quote {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn payment_quote() -> i32 {
            $crate::exports::run_payment_quote($handler)
        }
    };
}

#[macro_export]
macro_rules! export_payment_confirm {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn payment_confirm() -> i32 {
            $crate::exports::run_payment_confirm($handler)
        }
    };
}

#[macro_export]
macro_rules! export_render {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn render() -> i32 {
            $crate::exports::run_render($handler)
        }
    };
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_render($handler)
        }
    };
}

#[macro_export]
macro_rules! export_proxy_transform {
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_proxy_transform($handler)
        }
    };
}

#[macro_export]
macro_rules! export_ws_connect {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_ws_connect() -> i32 {
            $crate::exports::run_ws_connect($handler)
        }
    };
}

#[macro_export]
macro_rules! export_ws_message {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_ws_message() -> i32 {
            $crate::exports::run_ws_message($handler)
        }
    };
}

#[macro_export]
macro_rules! export_ws_close {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn on_ws_close() -> i32 {
            $crate::exports::run_ws_close($handler)
        }
    };
}

#[macro_export]
macro_rules! export_tool {
    ($name:ident, $handler:path) => {
        #[no_mangle]
        pub extern "C" fn $name() -> i32 {
            $crate::exports::run_tool($handler)
        }
    };
}

#[macro_export]
macro_rules! export_describe_manifest {
    ($handler:path) => {
        #[no_mangle]
        pub extern "C" fn describe_manifest() -> i32 {
            $crate::exports::run_describe_manifest($handler)
        }
    };
}
