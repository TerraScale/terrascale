use serde_json::{json, Value};
use std::cell::RefCell;
use terrascale_app::clients::{
    AppDescription, DescribeBuilder, LocalizedLabel, MenuEntry, QueryRequest, ToolEntry,
    UpdateOptions,
};
use terrascale_app::{
    db_main, escape_html, sign_in_url, sign_out_url, telemetry, CronEvent, Error, HostFn, Live,
    PaymentConfirmInput, PaymentQuoteInput, PaymentQuoteOutput, Proxy, QueueEvent, Request,
    Response, Result, Router, Socket, StartEvent, StopEvent,
};

thread_local! {
    static STARTED: RefCell<String> = const { RefCell::new(String::new()) };
}

fn start(event: StartEvent) -> Result<()> {
    STARTED.with(|id| id.replace(event.instance.id));
    Ok(())
}

fn stop(_: StopEvent) -> Result<()> {
    STARTED.with(|id| id.borrow_mut().clear());
    Ok(())
}

fn upload(_: Request) -> Result<Response> {
    Ok(Response::ok())
}

fn describe() -> Result<AppDescription> {
    let label = LocalizedLabel::new("Notas", "Notes");
    Ok(DescribeBuilder::new()
        .menu(MenuEntry::new("notes", "/notes", label.clone()))
        .permission("read", "Read")
        .tool(ToolEntry::new(
            "lookup",
            "handle_tool",
            label,
            json!({"type":"object"}),
        ))
        .build())
}

fn quote(reference: String) -> PaymentQuoteOutput {
    PaymentQuoteOutput::new(reference, 125, "usd", "Note")
}
fn payment_quote_handler(input: PaymentQuoteInput) -> Result<PaymentQuoteOutput> {
    Ok(quote(input.reference))
}
fn confirm(receipt: &str) -> Result<()> {
    if receipt.is_empty() {
        return Err(Error::InvalidRequest("missing receipt".into()));
    }
    Ok(())
}
fn payment_confirm_handler(input: PaymentConfirmInput) -> Result<()> {
    confirm(&input.receipt)
}
fn consume(payload: String) -> String {
    payload
}
fn queue_handler(input: QueueEvent<String>) -> Result<()> {
    consume(input.payload);
    Ok(())
}
pub fn job(payload: Value) -> Value {
    payload
}
fn cron(name: String) -> String {
    name
}
fn cron_handler(input: CronEvent) -> Result<()> {
    cron(input.name);
    Ok(())
}

terrascale_app::export_on_start!(start);
terrascale_app::export_on_stop!(stop);
terrascale_app::export_upload!(upload);
terrascale_app::export_describe_manifest!(describe);
terrascale_app::export_payment_quote!(payment_quote_handler);
terrascale_app::export_payment_confirm!(payment_confirm_handler);
terrascale_app::export_queue!(queue_handler);
terrascale_app::export_cron!(cron_handler);

fn host(request: Request) -> Result<Response> {
    let input: Value = request.json()?;
    let module = [
        HostFn::Db,
        HostFn::Files,
        HostFn::Queues,
        HostFn::Jobs,
        HostFn::Auth,
        HostFn::Secrets,
        HostFn::HttpFetch,
        HostFn::Crypto,
        HostFn::Realtime,
        HostFn::Log,
        HostFn::AppCall,
        HostFn::Telemetry,
    ]
    .into_iter()
    .find(|host| Some(host.as_str()) == request.param("module"));
    let Some(module) = module else {
        return Ok(Response::text(400, "unknown module"));
    };
    if input["op"].as_str() != request.param("op") {
        return Ok(Response::text(400, "invalid operation"));
    }
    let bytes = request
        .header("X-Probe-Body")
        .unwrap_or_default()
        .as_bytes();
    match terrascale_app::host::call_frame::<_, Value>(module, &input, bytes) {
        Ok((result, body)) => {
            let result = if module == HostFn::Secrets {
                json!({"value":"[redacted]"})
            } else {
                result.unwrap_or_default()
            };
            Response::json(200, &json!({"result":result,"bytes":body.len()}))
        }
        Err(error) => Response::json(200, &json!({"code":error.code()})),
    }
}

pub fn routes(router: Router) -> Router {
    router
        .post("/host/:module/:op", host)
        .get("/cookie", |r| {
            Ok(Response::text(200, r.cookie("theme").unwrap_or_default()))
        })
        .post("/form", |r| {
            Ok(Response::text(
                200,
                r.form_value("title").unwrap_or_default(),
            ))
        })
        .post("/escape", |r| {
            Ok(Response::text(200, escape_html(r.text()?)))
        })
        .get("/shared", |r| {
            Ok(Response::text(
                200,
                r.shared_asset("theme", "theme.css").unwrap_or_default(),
            ))
        })
        .get("/links", |_| {
            Ok(Response::text(
                200,
                format!("{} {}", sign_in_url("/notes"), sign_out_url("/notes")),
            ))
        })
        .get("/cache", |_| {
            Ok(Response::text(200, "cached").cache_public(60, &[]))
        })
        .get("/instance", |r| {
            let started = r
                .instance
                .is_some_and(|instance| STARTED.with(|id| *id.borrow() == instance.id));
            Ok(Response::text(
                200,
                if started { "started" } else { "missing" },
            ))
        })
        .post("/cursor", |_| {
            let notes = db_main().collection::<Value>("notes");
            for _ in 0..2 {
                notes.insert(&json!({"title":"cursor"}))?;
            }
            let mut count = 0;
            for page in notes.pages(QueryRequest::new().where_eq("title", "cursor").limit(1)) {
                count += page?.items.len();
            }
            Ok(Response::text(200, count.to_string()))
        })
        .post("/conflict", |_| {
            let notes = db_main().collection::<Value>("notes");
            let first = notes.insert(&json!({"title":"first"}))?;
            notes.update(&first.id, &json!({"title":"second"}))?;
            let stale = notes.update_with(
                &first.id,
                &json!({"title":"third"}),
                &UpdateOptions::new().expected_updated_at(first.updated_at),
            );
            Ok(Response::text(
                200,
                match stale {
                    Err(error) => error.code().to_owned(),
                    Ok(_) => "unexpected success".into(),
                },
            ))
        })
        .post("/upload", |r| {
            Ok(Response::text(
                200,
                r.uploads
                    .first()
                    .map(|f| f.file_name.as_str())
                    .unwrap_or_default(),
            ))
        })
        .get("/live", |_| {
            directive(json!(Live::new("render").room("notes")), "room")
        })
        .get("/socket", |_| {
            directive(json!(Socket::new().room("notes")), "room")
        })
        .get("/proxy", |_| {
            directive(
                json!(Proxy::new("https://example.invalid/").transform("transform")),
                "transform",
            )
        })
        .get("/manifest", |_| {
            let d = describe()?;
            Ok(Response::text(
                200,
                format!(
                    "{}:{}:{}:{}",
                    d.menu[0].id, d.menu[0].path, d.permissions[0].id, d.tools[0].name
                ),
            ))
        })
        .post("/quote", |r| {
            let q = quote(r.text()?.to_owned());
            Ok(Response::text(
                200,
                format!("{}:{}:{}", q.reference, q.amount, q.currency),
            ))
        })
        .post("/confirm", |r| {
            confirm(r.text()?)?;
            Ok(Response::text(200, "200"))
        })
        .post("/consumer", |r| {
            Ok(Response::text(200, consume(r.text()?.to_owned())))
        })
        .post("/job", |r| {
            Ok(Response::text(
                200,
                job(json!(r.text()?)).as_str().unwrap_or_default(),
            ))
        })
        .post("/cron", |r| {
            Ok(Response::text(200, cron(r.text()?.to_owned())))
        })
        .post("/timing-error", |_| {
            let result = telemetry().span("failure", || Err::<(), _>("probe"));
            let body = if result == Err("probe") { "caught" } else { "unexpected" };
            Ok(Response::text(200, body))
        })
        .post("/timing", |_| {
            telemetry().span("timing", || Ok(Response::text(200, "timed")))
        })
}

fn directive(value: Value, field: &str) -> Result<Response> {
    let item = &value[field];
    let text = item
        .as_str()
        .or_else(|| item[0].as_str())
        .unwrap_or_default();
    Ok(Response::text(
        200,
        format!("{}:{}", value["kind"].as_str().unwrap_or_default(), text),
    ))
}
