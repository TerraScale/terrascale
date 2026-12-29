use std::cell::Cell;
use std::sync::Once;

use serde::de::DeserializeOwned;
use serde::Serialize;

use crate::error::{Error, Result};
use crate::frame::{decode_host_envelope, truncate_utf8, Format, Frame, MAX_ERROR_TEXT};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HostFn {
    Db,
    Files,
    Queues,
    Jobs,
    Auth,
    Secrets,
    HttpFetch,
    Crypto,
    Realtime,
    Log,
    AppCall,
    Telemetry,
}

impl HostFn {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Db => "ts_db",
            Self::Files => "ts_files",
            Self::Queues => "ts_queues",
            Self::Jobs => "ts_jobs",
            Self::Auth => "ts_auth",
            Self::Secrets => "ts_secrets",
            Self::HttpFetch => "ts_http_fetch",
            Self::Crypto => "ts_crypto",
            Self::Realtime => "ts_realtime",
            Self::Log => "ts_log",
            Self::AppCall => "ts_app_call",
            Self::Telemetry => "ts_telemetry",
        }
    }
}

thread_local! {
    static CURRENT_FORMAT: Cell<Format> = const { Cell::new(Format::Json) };
}

pub fn current_format() -> Format {
    CURRENT_FORMAT.with(Cell::get)
}

pub fn set_current_format(format: Format) {
    CURRENT_FORMAT.with(|cell| cell.set(format));
}

static PANIC_HOOK_ONCE: Once = Once::new();

pub fn install_panic_hook() {
    PANIC_HOOK_ONCE.call_once(|| {
        std::panic::set_hook(Box::new(|info| {
            let loc = info
                .location()
                .map(|l| format!("{}:{}:{}", l.file(), l.line(), l.column()));
            crate::clients::telemetry::record_panic_location(loc);
            let message = format_panic_message(info);
            set_error(&message);
            #[cfg(target_arch = "wasm32")]
            crate::clients::telemetry::capture_panic_message(&message, "panic");
        }));
    });
}

fn format_panic_message(info: &std::panic::PanicHookInfo<'_>) -> String {
    let payload = if let Some(s) = info.payload().downcast_ref::<&str>() {
        (*s).to_owned()
    } else if let Some(s) = info.payload().downcast_ref::<String>() {
        s.clone()
    } else {
        "guest panicked".to_owned()
    };
    let text = match info.location() {
        Some(loc) => format!("panic at {}:{}: {}", loc.file(), loc.line(), payload),
        None => format!("panic: {}", payload),
    };
    truncate_utf8(&text, MAX_ERROR_TEXT)
}

pub fn panic_payload_to_error(payload: Box<dyn std::any::Any + Send>) -> Error {
    let text = if let Some(s) = payload.downcast_ref::<&str>() {
        format!("panic: {}", s)
    } else if let Some(s) = payload.downcast_ref::<String>() {
        format!("panic: {}", s)
    } else {
        "panic: guest panicked".to_owned()
    };
    Error::Panic(truncate_utf8(&text, MAX_ERROR_TEXT))
}

pub fn call_raw(host: HostFn, input: &[u8]) -> Result<Vec<u8>> {
    platform::call_raw(host, input)
}

pub fn call_frame<T: Serialize, R: DeserializeOwned>(
    host: HostFn,
    meta: &T,
    body: &[u8],
) -> Result<(Option<R>, Vec<u8>)> {
    let format = current_format();
    let frame = Frame::from_meta(format, meta, body.to_vec())?;
    let encoded = frame.encode()?;
    let response_bytes = call_raw(host, &encoded)?;
    let response_frame = Frame::decode(&response_bytes)?;
    let result = decode_host_envelope::<R>(&response_frame)?;
    Ok((result, response_frame.body))
}

pub fn call_required<T: Serialize, R: DeserializeOwned>(
    host: HostFn,
    meta: &T,
    body: &[u8],
) -> Result<(R, Vec<u8>)> {
    let (result, body) = call_frame::<T, R>(host, meta, body)?;
    let value = result.ok_or_else(|| {
        Error::internal(format!("{} returned null result", host.as_str()))
    })?;
    Ok((value, body))
}

pub fn call_unit<T: Serialize>(host: HostFn, meta: &T, body: &[u8]) -> Result<()> {
    let _ = call_frame::<T, serde_json::Value>(host, meta, body)?;
    Ok(())
}

pub fn read_input() -> Vec<u8> {
    platform::read_input()
}

pub fn write_output(bytes: &[u8]) -> Result<()> {
    platform::write_output(bytes)
}

pub fn set_error(message: &str) {
    platform::set_error(message);
}

#[cfg(not(target_arch = "wasm32"))]
pub type MockHandler = Box<dyn Fn(HostFn, &[u8]) -> Result<Vec<u8>>>;

#[cfg(not(target_arch = "wasm32"))]
mod platform {
    use std::cell::RefCell;

    use super::{HostFn, MockHandler};
    use crate::error::{Error, Result};

    thread_local! {
        static MOCK_HANDLER: RefCell<Option<MockHandler>> = const { RefCell::new(None) };
        static LAST_ERROR: RefCell<Option<String>> = const { RefCell::new(None) };
        static LAST_OUTPUT: RefCell<Vec<u8>> = const { RefCell::new(Vec::new()) };
    }

    pub fn set_mock_handler(handler: Option<MockHandler>) {
        MOCK_HANDLER.with(|cell| {
            *cell.borrow_mut() = handler;
        });
    }

    pub fn take_last_error() -> Option<String> {
        LAST_ERROR.with(|cell| cell.borrow_mut().take())
    }

    pub fn take_last_output() -> Vec<u8> {
        LAST_OUTPUT.with(|cell| std::mem::take(&mut *cell.borrow_mut()))
    }

    pub fn call_raw(host: HostFn, input: &[u8]) -> Result<Vec<u8>> {
        MOCK_HANDLER.with(|cell| match cell.borrow().as_ref() {
            Some(handler) => handler(host, input),
            None => Err(Error::Unavailable {
                message: format!("host function {} is unavailable on non-wasm target", host.as_str()),
                retryable: false,
            }),
        })
    }

    pub fn read_input() -> Vec<u8> {
        Vec::new()
    }

    pub fn write_output(bytes: &[u8]) -> Result<()> {
        LAST_OUTPUT.with(|cell| {
            *cell.borrow_mut() = bytes.to_vec();
        });
        Ok(())
    }

    pub fn set_error(message: &str) {
        LAST_ERROR.with(|cell| {
            *cell.borrow_mut() = Some(message.to_owned());
        });
    }
}

#[cfg(not(target_arch = "wasm32"))]
pub fn set_mock_handler(handler: Option<MockHandler>) {
    platform::set_mock_handler(handler);
}

#[cfg(not(target_arch = "wasm32"))]
pub fn take_last_error() -> Option<String> {
    platform::take_last_error()
}

#[cfg(not(target_arch = "wasm32"))]
pub fn take_last_output() -> Vec<u8> {
    platform::take_last_output()
}

#[cfg(target_arch = "wasm32")]
#[allow(unsafe_code)]
mod platform {
    use extism_pdk::{extism, host_fn, Memory};

    use super::HostFn;
    use crate::error::{Error, Result};
    use crate::frame::{truncate_utf8, MAX_ERROR_TEXT};

    #[host_fn]
    extern "ExtismHost" {
        fn ts_db(input: Vec<u8>) -> Vec<u8>;
        fn ts_files(input: Vec<u8>) -> Vec<u8>;
        fn ts_queues(input: Vec<u8>) -> Vec<u8>;
        fn ts_jobs(input: Vec<u8>) -> Vec<u8>;
        fn ts_auth(input: Vec<u8>) -> Vec<u8>;
        fn ts_secrets(input: Vec<u8>) -> Vec<u8>;
        fn ts_http_fetch(input: Vec<u8>) -> Vec<u8>;
        fn ts_crypto(input: Vec<u8>) -> Vec<u8>;
        fn ts_realtime(input: Vec<u8>) -> Vec<u8>;
        fn ts_log(input: Vec<u8>) -> Vec<u8>;
        fn ts_app_call(input: Vec<u8>) -> Vec<u8>;
        fn ts_telemetry(input: Vec<u8>) -> Vec<u8>;
    }

    pub fn call_raw(host: HostFn, input: &[u8]) -> Result<Vec<u8>> {
        let payload = input.to_vec();
        let outcome = unsafe {
            match host {
                HostFn::Db => ts_db(payload),
                HostFn::Files => ts_files(payload),
                HostFn::Queues => ts_queues(payload),
                HostFn::Jobs => ts_jobs(payload),
                HostFn::Auth => ts_auth(payload),
                HostFn::Secrets => ts_secrets(payload),
                HostFn::HttpFetch => ts_http_fetch(payload),
                HostFn::Crypto => ts_crypto(payload),
                HostFn::Realtime => ts_realtime(payload),
                HostFn::Log => ts_log(payload),
                HostFn::AppCall => ts_app_call(payload),
                HostFn::Telemetry => ts_telemetry(payload),
            }
        };
        outcome.map_err(|err| Error::internal(err.to_string()))
    }

    pub fn read_input() -> Vec<u8> {
        unsafe { extism::load_input() }
    }

    pub fn write_output(bytes: &[u8]) -> Result<()> {
        let memory = Memory::from_bytes(bytes).map_err(|err| Error::internal(err.to_string()))?;
        memory.set_output();
        Ok(())
    }

    pub fn set_error(message: &str) {
        let truncated = truncate_utf8(message, MAX_ERROR_TEXT);
        if let Ok(memory) = Memory::from_bytes(truncated.as_bytes()) {
            unsafe {
                extism::error_set(memory.offset());
            }
        }
    }
}
