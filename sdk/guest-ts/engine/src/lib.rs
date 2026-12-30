use base64::{engine::general_purpose::STANDARD, Engine};
use rquickjs::Exception;
use rquickjs::{prelude::Func, Context, Ctx, Function, Runtime, TypedArray, Value};
use sha2::Digest;
use std::cell::RefCell;

#[link(wasm_import_module = "wasi_snapshot_preview1")]
unsafe extern "C" {
    fn random_get(ptr: *mut u8, len: usize) -> i32;
}

#[link(wasm_import_module = "terrascale")]
unsafe extern "C" {
    fn input_len() -> i32;
    fn input_read(ptr: i32);
    fn output_write(ptr: i32, len: i32);
    fn error_write(ptr: i32, len: i32);
    fn ts_db(ptr: i32, len: i32) -> i32;
    fn ts_files(ptr: i32, len: i32) -> i32;
    fn ts_queues(ptr: i32, len: i32) -> i32;
    fn ts_jobs(ptr: i32, len: i32) -> i32;
    fn ts_auth(ptr: i32, len: i32) -> i32;
    fn ts_secrets(ptr: i32, len: i32) -> i32;
    fn ts_http_fetch(ptr: i32, len: i32) -> i32;
    fn ts_crypto(ptr: i32, len: i32) -> i32;
    fn ts_realtime(ptr: i32, len: i32) -> i32;
    fn ts_log(ptr: i32, len: i32) -> i32;
    fn ts_app_call(ptr: i32, len: i32) -> i32;
    fn ts_telemetry(ptr: i32, len: i32) -> i32;
    fn response_read(ptr: i32);
}

thread_local! {
    static GENERATION: std::cell::Cell<u64> = const {std::cell::Cell::new(0)};
    static SOURCE: RefCell<Vec<u8>> = const {RefCell::new(Vec::new())};
    static ENGINE: RefCell<Option<(Runtime, Context)>> = const { RefCell::new(None) };
}

fn write_err(msg: &str) {
    let bytes = msg.as_bytes();
    let len = bytes.len().min(4096);
    unsafe { error_write(bytes.as_ptr() as i32, len as i32) };
}

fn format_js_error(ctx: &Ctx<'_>, err: rquickjs::Error) -> String {
    if err.is_exception() {
        let val = ctx.catch();
        if let Some(ex) = val.as_exception() {
            let msg = ex.message().unwrap_or_default();
            let stack = ex.stack().unwrap_or_default();
            if stack.is_empty() {
                return msg;
            }
            return format!("{msg}\n{stack}");
        }
        return format!("{val:?}");
    }
    err.to_string()
}

fn js_ts_input<'js>(ctx: Ctx<'js>) -> rquickjs::Result<TypedArray<'js, u8>> {
    let len = unsafe { input_len() }.max(0) as usize;
    let mut buf = vec![0u8; len];
    if len > 0 {
        unsafe { input_read(buf.as_mut_ptr() as i32) };
    }
    TypedArray::new(ctx, buf)
}

fn js_ts_output(bytes: TypedArray<'_, u8>) {
    let slice = unsafe { bytes.as_bytes() }.unwrap_or(&[]);
    unsafe { output_write(slice.as_ptr() as i32, slice.len() as i32) };
}

fn host<'js>(
    ctx: Ctx<'js>,
    name: String,
    bytes: TypedArray<'js, u8>,
) -> rquickjs::Result<TypedArray<'js, u8>> {
    let slice = unsafe { bytes.as_bytes() }.unwrap_or(&[]);
    let f = match name.as_str() {
        "ts_db" => ts_db,
        "ts_files" => ts_files,
        "ts_queues" => ts_queues,
        "ts_jobs" => ts_jobs,
        "ts_auth" => ts_auth,
        "ts_secrets" => ts_secrets,
        "ts_http_fetch" => ts_http_fetch,
        "ts_crypto" => ts_crypto,
        "ts_realtime" => ts_realtime,
        "ts_log" => ts_log,
        "ts_app_call" => ts_app_call,
        "ts_telemetry" => ts_telemetry,
        _ => return Err(Exception::throw_type(&ctx, "Unknown host function")),
    };
    let rlen = unsafe { f(slice.as_ptr() as i32, slice.len() as i32) };
    let mut out = vec![0u8; rlen.max(0) as usize];
    if !out.is_empty() {
        unsafe { response_read(out.as_mut_ptr() as i32) };
    }
    TypedArray::new(ctx, out)
}

#[unsafe(no_mangle)]
pub extern "C" fn ts_invocation() -> u64 {
    GENERATION.with(|v| v.get())
}

#[unsafe(no_mangle)]
pub extern "C" fn prepare(len: usize) -> *mut u8 {
    SOURCE.with(|s| {
        let mut source = s.borrow_mut();
        source.resize(len, 0);
        source.as_mut_ptr()
    })
}

fn encode<'js>(ctx: Ctx<'js>, s: String) -> rquickjs::Result<TypedArray<'js, u8>> {
    TypedArray::new(ctx, s.into_bytes())
}

fn decode(ctx: Ctx<'_>, b: TypedArray<'_, u8>, fatal: bool) -> rquickjs::Result<String> {
    let data = unsafe { b.as_bytes() }.unwrap_or_default();
    if fatal {
        std::str::from_utf8(data)
            .map(str::to_owned)
            .map_err(|_| Exception::throw_type(&ctx, "Invalid UTF-8"))
    } else {
        Ok(String::from_utf8_lossy(data).into_owned())
    }
}

fn random<'js>(ctx: Ctx<'js>, len: usize) -> rquickjs::Result<TypedArray<'js, u8>> {
    if len > 65536 {
        return Err(Exception::throw_range(&ctx, "Random byte limit exceeded"));
    }
    let mut data = vec![0u8; len];
    if unsafe { random_get(data.as_mut_ptr(), len) } != 0 {
        return Err(Exception::throw_message(&ctx, "Random source unavailable"));
    }
    TypedArray::new(ctx, data)
}

fn digest<'js>(
    ctx: Ctx<'js>,
    alg: String,
    b: TypedArray<'js, u8>,
) -> rquickjs::Result<TypedArray<'js, u8>> {
    let data = unsafe { b.as_bytes() }.unwrap_or_default();
    let hash = match alg.as_str() {
        "SHA-256" => sha2::Sha256::digest(data).to_vec(),
        "SHA-384" => sha2::Sha384::digest(data).to_vec(),
        "SHA-512" => sha2::Sha512::digest(data).to_vec(),
        _ => return Err(Exception::throw_type(&ctx, "Unsupported digest")),
    };
    TypedArray::new(ctx, hash)
}

fn url_parts(
    ctx: Ctx<'_>,
    s: String,
    base: String,
    field: String,
    value: String,
) -> rquickjs::Result<Vec<String>> {
    use url::quirks as q;
    let mut url = if base.is_empty() {
        url::Url::parse(&s)
    } else {
        url::Url::parse(&base).and_then(|b| b.join(&s))
    }
    .map_err(|_| Exception::throw_type(&ctx, "Invalid URL"))?;
    match field.as_str() {
        "protocol" => {
            let _ = q::set_protocol(&mut url, &value);
        }
        "host" => {
            let _ = q::set_host(&mut url, &value);
        }
        "hostname" => {
            let _ = q::set_hostname(&mut url, &value);
        }
        "port" => {
            let _ = q::set_port(&mut url, &value);
        }
        "pathname" => q::set_pathname(&mut url, &value),
        "search" => q::set_search(&mut url, &value),
        "hash" => q::set_hash(&mut url, &value),
        _ => {}
    }
    Ok(vec![
        url.to_string(),
        q::protocol(&url).into(),
        q::hostname(&url).into(),
        q::port(&url).into(),
        q::pathname(&url).into(),
        q::search(&url).into(),
        q::hash(&url).into(),
        q::origin(&url),
        q::host(&url).into(),
    ])
}

fn query_pairs(text: String) -> Vec<Vec<String>> {
    url::form_urlencoded::parse(text.as_bytes())
        .map(|(k, v)| vec![k.into_owned(), v.into_owned()])
        .collect()
}

fn binary(ctx: Ctx<'_>, s: String, encode: bool) -> rquickjs::Result<String> {
    let invalid = || Exception::throw_type(&ctx, "Invalid base64 input");
    if encode {
        Ok(STANDARD.encode(
            s.chars()
                .map(|c| u8::try_from(c).map_err(|_| invalid()))
                .collect::<rquickjs::Result<Vec<_>>>()?,
        ))
    } else {
        Ok(STANDARD
            .decode(s)
            .map_err(|_| invalid())?
            .into_iter()
            .map(char::from)
            .collect())
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn compile() -> i32 {
    let source = SOURCE.with(|s| std::mem::take(&mut *s.borrow_mut()));
    let rt = Runtime::new().unwrap();
    let ctx = Context::full(&rt).unwrap();
    ctx.with(|ctx| {
        let result = rquickjs::Module::declare(ctx.clone(), "index.js", source).and_then(|m| {
            m.write(rquickjs::WriteOptions {
                strip_source: true,
                ..Default::default()
            })
        });
        match result {
            Ok(bytes) => {
                unsafe { output_write(bytes.as_ptr() as i32, bytes.len() as i32) };
                0
            }
            Err(e) => {
                write_err(&format_js_error(&ctx, e));
                1
            }
        }
    })
}

fn init() -> Result<(Runtime, Context), String> {
    let rt = Runtime::new().map_err(|e| e.to_string())?;
    let ctx = Context::full(&rt).map_err(|e| e.to_string())?;
    ctx.with(|ctx| {
        let g = ctx.globals();
        g.set("__input", Func::from(js_ts_input)).unwrap();
        g.set("__output", Func::from(js_ts_output)).unwrap();
        g.set("__host", Func::from(host)).unwrap();
        g.set("__encode", Func::from(encode)).unwrap();
        g.set("__decode", Func::from(decode)).unwrap();
        g.set("__query", Func::from(query_pairs)).unwrap();
        g.set("__url", Func::from(url_parts)).unwrap();
        g.set("__random", Func::from(random)).unwrap();
        g.set("__digest", Func::from(digest)).unwrap();
        g.set("__binary", Func::from(binary)).unwrap();
        g.set(
            "__log",
            Func::from(|error: bool, s: String| {
                if error {
                    eprintln!("{s}")
                } else {
                    println!("{s}")
                }
            }),
        )
        .unwrap();
        ctx.eval::<(), _>(include_str!("globals.js"))
            .map_err(|e| format_js_error(&ctx, e))?;
        SOURCE
            .with(|s| unsafe { rquickjs::Module::load(ctx.clone(), &s.borrow()) })
            .and_then(|m| m.eval())
            .and_then(|(_, promise)| promise.finish::<()>())
            .map_err(|e| format_js_error(&ctx, e))
    })?;
    Ok((rt, ctx))
}

#[unsafe(no_mangle)]
pub extern "C" fn dispatch(index: i32) -> i32 {
    GENERATION.with(|v| v.set(v.get() + 1));
    ENGINE.with(|cell| {
        let mut engine = cell.borrow_mut();
        if engine.is_none() {
            match init() {
                Ok(pair) => *engine = Some(pair),
                Err(e) => {
                    write_err(&e);
                    return 1;
                }
            }
        }
        let (rt, ctx) = engine.as_ref().unwrap();
        let call_res: Result<i32, String> = ctx.with(|ctx| {
            let g = ctx.globals();
            let func: Function = g.get("__dispatch").map_err(|e| format_js_error(&ctx, e))?;
            let val = func
                .call::<_, Value>((index,))
                .map_err(|e| format_js_error(&ctx, e));
            if let Err(job_err) = ctx.drain_jobs() {
                while ctx.drain_jobs().is_err() {}
                if let Ok(ex) = job_err.into_value(&ctx) {
                    if let Some(e) = ex.as_exception() {
                        return Err(format!(
                            "{}\n{}",
                            e.message().unwrap_or_default(),
                            e.stack().unwrap_or_default()
                        ));
                    }
                    return Err(format!("{ex:?}"));
                }
                return Err("Unhandled promise rejection".to_string());
            }
            let val = val?;
            if let Some(promise) = val.as_promise() {
                match promise.result::<Value>() {
                    Some(Ok(v)) => Ok(v.as_int().unwrap_or(0)),
                    Some(Err(e)) => Err(format_js_error(&ctx, e)),
                    None => Err("Handler returned unresolved Promise".to_string()),
                }
            } else {
                Ok(val.as_int().unwrap_or(0))
            }
        });
        if ts_invocation() % 256 == 0 {
            rt.run_gc();
        }
        match call_res {
            Ok(code) => code,
            Err(msg) => {
                write_err(&msg);
                1
            }
        }
    })
}
