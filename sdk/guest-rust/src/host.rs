use std::cell::{Cell, RefCell};
use std::sync::Once;

use serde::de::DeserializeOwned;
use serde::Serialize;

use crate::error::{Error, Result};
use crate::frame::{decode_host_envelope, truncate_utf8, Format, Frame, MAX_ERROR_TEXT};
use crate::types::InstanceInfo;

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
    static CURRENT_INSTANCE: RefCell<Option<InstanceInfo>> = const { RefCell::new(None) };
}

pub fn current_format() -> Format {
    CURRENT_FORMAT.with(Cell::get)
}

pub fn set_current_format(format: Format) {
    CURRENT_FORMAT.with(|cell| cell.set(format));
}

pub fn current_instance() -> Option<InstanceInfo> {
    CURRENT_INSTANCE.with(|cell| cell.borrow().clone())
}

pub fn set_current_instance(instance: Option<InstanceInfo>) {
    CURRENT_INSTANCE.with(|cell| {
        *cell.borrow_mut() = instance;
    });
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
            #[cfg(not(target_arch = "wasm32"))]
            crate::clients::telemetry::record_panic_message(Some(message));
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
    if let Some(message) = crate::clients::telemetry::take_panic_message() {
        return Error::Panic(message);
    }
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
    let value =
        result.ok_or_else(|| Error::internal(format!("{} returned null result", host.as_str())))?;
    Ok((value, body))
}

pub fn call_unit<T: Serialize>(host: HostFn, meta: &T, body: &[u8]) -> Result<()> {
    let _ = call_frame::<T, serde_json::Value>(host, meta, body)?;
    Ok(())
}

pub fn read_input() -> Vec<u8> {
    platform::read_input_bytes().unwrap_or_default()
}

pub fn read_input_bytes() -> Result<Vec<u8>> {
    platform::read_input_bytes()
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
                message: format!(
                    "host function {} is unavailable on non-wasm target",
                    host.as_str()
                ),
                retryable: false,
            }),
        })
    }

    pub fn read_input_bytes() -> Result<Vec<u8>> {
        Ok(Vec::new())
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
    use super::HostFn;
    use crate::error::{Error, Result};
    use crate::frame::{truncate_utf8_slice, MAX_ERROR_TEXT};

    #[link(wasm_import_module = "terrascale")]
    extern "C" {
        fn input_len() -> i32;
        fn input_read(ptr: *mut u8);
        fn output_write(ptr: *const u8, len: i32);
        fn error_write(ptr: *const u8, len: i32);
        fn response_read(ptr: *mut u8);
        fn ts_db(ptr: *const u8, len: i32) -> i32;
        fn ts_files(ptr: *const u8, len: i32) -> i32;
        fn ts_queues(ptr: *const u8, len: i32) -> i32;
        fn ts_jobs(ptr: *const u8, len: i32) -> i32;
        fn ts_auth(ptr: *const u8, len: i32) -> i32;
        fn ts_secrets(ptr: *const u8, len: i32) -> i32;
        fn ts_http_fetch(ptr: *const u8, len: i32) -> i32;
        fn ts_crypto(ptr: *const u8, len: i32) -> i32;
        fn ts_realtime(ptr: *const u8, len: i32) -> i32;
        fn ts_log(ptr: *const u8, len: i32) -> i32;
        fn ts_app_call(ptr: *const u8, len: i32) -> i32;
        fn ts_telemetry(ptr: *const u8, len: i32) -> i32;
    }

    pub fn call_raw(host: HostFn, input: &[u8]) -> Result<Vec<u8>> {
        let len = i32::try_from(input.len())
            .map_err(|_| Error::invalid_request("host call frame exceeds i32::MAX bytes"))?;
        let ptr = input.as_ptr();
        let resp_len = unsafe {
            match host {
                HostFn::Db => ts_db(ptr, len),
                HostFn::Files => ts_files(ptr, len),
                HostFn::Queues => ts_queues(ptr, len),
                HostFn::Jobs => ts_jobs(ptr, len),
                HostFn::Auth => ts_auth(ptr, len),
                HostFn::Secrets => ts_secrets(ptr, len),
                HostFn::HttpFetch => ts_http_fetch(ptr, len),
                HostFn::Crypto => ts_crypto(ptr, len),
                HostFn::Realtime => ts_realtime(ptr, len),
                HostFn::Log => ts_log(ptr, len),
                HostFn::AppCall => ts_app_call(ptr, len),
                HostFn::Telemetry => ts_telemetry(ptr, len),
            }
        };
        if resp_len < 0 {
            return Err(Error::internal(format!(
                "{} returned negative length {}",
                host.as_str(),
                resp_len
            )));
        }
        let out_len = resp_len as usize;
        if out_len == 0 {
            return Err(Error::internal(format!(
                "{} returned no response",
                host.as_str()
            )));
        }
        let mut buf = Vec::new();
        buf.try_reserve_exact(out_len)
            .map_err(|err| Error::internal(format!("response allocation failed: {}", err)))?;
        buf.resize(out_len, 0);
        unsafe { response_read(buf.as_mut_ptr()) };
        Ok(buf)
    }

    pub fn read_input_bytes() -> Result<Vec<u8>> {
        let raw_len = unsafe { input_len() };
        if raw_len < 0 {
            return Err(Error::Frame("input length must not be negative".to_owned()));
        }
        let len = raw_len as usize;
        if len == 0 {
            return Ok(Vec::new());
        }
        let mut buf = Vec::new();
        buf.try_reserve_exact(len)
            .map_err(|err| Error::internal(format!("input allocation failed: {}", err)))?;
        buf.resize(len, 0);
        unsafe { input_read(buf.as_mut_ptr()) };
        Ok(buf)
    }

    pub fn write_output(bytes: &[u8]) -> Result<()> {
        let len = i32::try_from(bytes.len())
            .map_err(|_| Error::Frame("output frame exceeds i32::MAX bytes".to_owned()))?;
        unsafe {
            output_write(bytes.as_ptr(), len);
        }
        Ok(())
    }

    pub fn set_error(message: &str) {
        let truncated = truncate_utf8_slice(message, MAX_ERROR_TEXT);
        let bytes = truncated.as_bytes();
        if let Ok(len) = i32::try_from(bytes.len()) {
            unsafe {
                error_write(bytes.as_ptr(), len);
            }
        }
    }
}
