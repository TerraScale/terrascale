use std::cell::RefCell;
use std::rc::Rc;

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use terrascale_app::clients::{
    apps, auth, crypto, db_main, files, http, jobs, log, queues, realtime, secrets, ByteRange,
    FetchRequest, HashAlg, HmacAlg, JobSchedule, LocalizedLabel, MenuEntry, PutOptions,
    QueryRequest, QueueSendOptions, SignAlg, ToolEntry, TransactionOp, UpdateOptions, XmlSignAlg,
};
use terrascale_app::shared_asset;
use terrascale_app::directives::{
    Live, LiveMode, Proxy, ProxyEvent, RenderOutput, Socket, SocketOutput,
};
use terrascale_app::error::{Error, ErrorCode};
use terrascale_app::exports::execute_frame;
use terrascale_app::frame::{decode_value, encode_value, Format, Frame, HEADER_SIZE};
use terrascale_app::host::{set_current_format, set_mock_handler, HostFn};
use terrascale_app::router::Router;
use terrascale_app::types::{
    CronEvent, PaymentConfirmInput, PaymentQuoteInput, PaymentQuoteOutput, QueueEvent, Request,
    Response,
};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Note {
    title: String,
    count: u32,
}

fn mock_reply<T: Serialize>(format: Format, result: &T, body: &[u8]) -> terrascale_app::Result<Vec<u8>> {
    let envelope = json!({
        "ok": true,
        "result": serde_json::to_value(result)?,
    });
    let frame = Frame::from_meta(format, &envelope, body.to_vec())?;
    frame.encode()
}

fn mock_error(format: Format, code: &str, message: &str, retryable: bool) -> terrascale_app::Result<Vec<u8>> {
    let envelope = json!({
        "ok": false,
        "error": {
            "code": code,
            "message": message,
            "retryable": retryable,
        }
    });
    let frame = Frame::from_meta(format, &envelope, Vec::new())?;
    frame.encode()
}

fn with_mock<F, R>(f: F) -> (Vec<(HostFn, Frame)>, R)
where
    F: FnOnce() -> R,
{
    let seen: Rc<RefCell<Vec<(HostFn, Frame)>>> = Rc::new(RefCell::new(Vec::new()));
    let seen_clone = Rc::clone(&seen);
    set_mock_handler(Some(Box::new(move |host, raw| {
        let frame = Frame::decode(raw)?;
        let format = frame.format;
        let meta: Value = frame.decode_meta()?;
        let op = meta.get("op").and_then(Value::as_str).unwrap_or("");
        seen_clone.borrow_mut().push((host, frame.clone()));

        match (host, op) {
            (HostFn::Db, "get") => mock_reply(
                format,
                &json!({
                    "id": "n1",
                    "createdAt": "2026-01-01T00:00:00Z",
                    "updatedAt": "2026-01-01T00:00:00Z",
                    "data": { "title": "hello", "count": 3 }
                }),
                &[],
            ),
            (HostFn::Db, "getMany") => mock_reply(
                format,
                &json!([
                    { "id": "n1", "createdAt": "t", "updatedAt": "t", "data": { "title": "a", "count": 1 } },
                    null
                ]),
                &[],
            ),
            (HostFn::Db, "query") | (HostFn::Db, "search") => mock_reply(
                format,
                &json!({
                    "items": [{ "id": "n1", "createdAt": "t", "updatedAt": "t", "data": { "title": "a", "count": 1 } }],
                    "nextCursor": "c2",
                    "total": 1
                }),
                &[],
            ),
            (HostFn::Db, "insert") | (HostFn::Db, "update") | (HostFn::Db, "upsert") => mock_reply(
                format,
                &json!({
                    "id": "n1",
                    "createdAt": "t",
                    "updatedAt": "t2",
                    "data": { "title": "updated", "count": 4 }
                }),
                &[],
            ),
            (HostFn::Db, "delete") => mock_reply(format, &json!({ "deleted": true }), &[]),
            (HostFn::Db, "bulkInsert") => {
                mock_reply(format, &json!({ "count": 2, "ids": ["a", "b"] }), &[])
            }
            (HostFn::Db, "bulkUpdate") | (HostFn::Db, "bulkDelete") => {
                mock_reply(format, &json!({ "count": 2 }), &[])
            }
            (HostFn::Db, "transaction") => mock_reply(
                format,
                &json!({ "results": [{ "collection": "notes", "id": "n1", "missing": false }] }),
                &[],
            ),
            (HostFn::Db, "aggregate") | (HostFn::Db, "vectorSearch") => {
                mock_reply(format, &json!({ "rows": [] }), &[])
            }
            (HostFn::Db, "tenant") => mock_reply(
                format,
                &json!({ "tenantId": "t1", "externalId": "acme", "database": "tenant" }),
                &[],
            ),
            (HostFn::Files, "put") => mock_reply(
                format,
                &json!({
                    "key": "k", "sizeBytes": 3, "sha256": "abc", "contentType": "text/plain",
                    "etag": "e1", "updatedAt": "t"
                }),
                &[],
            ),
            (HostFn::Files, "get") => mock_reply(
                format,
                &json!({
                    "key": "k", "sizeBytes": 3, "sha256": "abc", "contentType": "text/plain",
                    "etag": "e1", "updatedAt": "t"
                }),
                b"xyz",
            ),
            (HostFn::Files, "head") => mock_reply(format, &Value::Null, &[]),
            (HostFn::Files, "list") => {
                mock_reply(format, &json!({ "items": [], "nextCursor": null }), &[])
            }
            (HostFn::Files, "delete") => mock_reply(format, &json!({ "deleted": true }), &[]),
            (HostFn::Queues, "send") => {
                mock_reply(format, &json!({ "id": "q1", "deduplicated": false }), &[])
            }
            (HostFn::Queues, "receive") => mock_reply(
                format,
                &json!({
                    "messages": [{
                        "id": "q1", "queue": "orders", "payload": { "title": "p", "count": 9 },
                        "attempt": 1, "maxAttempts": 5, "enqueuedAt": "t", "expiresAt": "t2", "lease": "l1"
                    }]
                }),
                &[],
            ),
            (HostFn::Queues, "ack") => mock_reply(format, &json!({ "id": "q1", "acked": true }), &[]),
            (HostFn::Queues, "retry") => {
                mock_reply(format, &json!({ "id": "q1", "retried": true, "attempt": 2 }), &[])
            }
            (HostFn::Queues, "deadLetter") => {
                mock_reply(format, &json!({ "id": "q1", "deadLettered": true }), &[])
            }
            (HostFn::Queues, "extend") => {
                mock_reply(format, &json!({ "id": "q1", "lease": "l2", "expiresAt": "t3" }), &[])
            }
            (HostFn::Jobs, "schedule") => {
                mock_reply(format, &json!({ "id": "j1", "dueAt": "t", "deduplicated": false }), &[])
            }
            (HostFn::Jobs, "cancel") => {
                mock_reply(format, &json!({ "id": "j1", "cancelled": true }), &[])
            }
            (HostFn::Jobs, "get") => mock_reply(
                format,
                &json!({ "id": "j1", "export": "on_job", "payload": { "title": "j", "count": 2 } }),
                &[],
            ),
            (HostFn::Auth, "session") => mock_reply(
                format,
                &json!({
                    "user": { "id": "u1", "email": "a@example.com" },
                    "tenant": { "id": "t1", "externalId": "acme", "slug": "acme" }
                }),
                &[],
            ),
            (HostFn::Auth, "feature") => mock_reply(format, &json!({ "enabled": true }), &[]),
            (HostFn::Secrets, "get") => mock_reply(format, &json!({ "value": "topsecret" }), &[]),
            (HostFn::HttpFetch, "fetch") => mock_reply(
                format,
                &json!({ "status": 200, "headers": [["content-type", "application/xml"]] }),
                b"<ok/>",
            ),
            (HostFn::Crypto, "signXml") => mock_reply(
                format,
                &json!({ "certificateNotAfter": "2027-01-01T00:00:00Z" }),
                b"<signed/>",
            ),
            (HostFn::Crypto, "sign") => mock_reply(format, &json!({}), b"sig"),
            (HostFn::Crypto, "verify") => mock_reply(format, &json!({ "valid": true }), &[]),
            (HostFn::Crypto, "certificate") => mock_reply(
                format,
                &json!({
                    "subject": "CN=test", "issuer": "CN=ca", "serialNumber": "01",
                    "notBefore": "2025-01-01T00:00:00Z", "notAfter": "2027-01-01T00:00:00Z"
                }),
                &[],
            ),
            (HostFn::Crypto, "hash") => mock_reply(format, &json!({}), b"hash"),
            (HostFn::Crypto, "hmac") => mock_reply(format, &json!({}), b"mac"),
            (HostFn::Crypto, "random") => mock_reply(format, &json!({}), &[1, 2, 3, 4]),
            (HostFn::Realtime, "publish") => {
                mock_reply(format, &json!({ "delivered": "accepted" }), &[])
            }
            (HostFn::Log, "write") => {
                mock_reply(format, &json!({ "accepted": true, "truncated": false }), &[])
            }
            (HostFn::AppCall, "call") => {
                mock_reply(format, &json!({ "result": { "issued": true } }), b"pdf")
            }
            (HostFn::AppCall, "registry") => mock_reply(
                format,
                &json!({
                    "apps": [{
                        "app": "billing",
                        "mount": "/billing",
                        "version": "v1",
                        "menu": [{
                            "id": "home",
                            "path": "/billing",
                            "label": { "pt-BR": "Faturamento", "en": "Billing" }
                        }],
                        "permissions": [{ "id": "billing.read", "label": "Read billing" }],
                        "tools": [{
                            "name": "get_invoice",
                            "export": "tool_get_invoice",
                            "description": { "pt-BR": "Buscar fatura", "en": "Get invoice" },
                            "input": { "type": "object" }
                        }]
                    }]
                }),
                &[],
            ),
            _ => mock_error(format, "invalid_request", "unexpected op", false),
        }
    })));
    let out = f();
    set_mock_handler(None);
    let recorded = seen.borrow().clone();
    (recorded, out)
}

#[test]
fn frame_roundtrip_json_and_msgpack() {
    for format in [Format::Json, Format::MessagePack] {
        let meta = json!({ "method": "POST", "path": "/invoices", "nested": { "n": 42 } });
        let body = vec![0u8, 1, 2, 255];
        let frame = Frame::from_meta(format, &meta, body.clone()).unwrap();
        let bytes = frame.encode().unwrap();
        assert_eq!(bytes[0], format.as_byte());
        assert_eq!(&bytes[1..4], &[0, 0, 0]);
        assert!(bytes.len() > HEADER_SIZE);
        let decoded = Frame::decode(&bytes).unwrap();
        assert_eq!(decoded.format, format);
        assert_eq!(decoded.body, body);
        let out: Value = decoded.decode_meta().unwrap();
        assert_eq!(out, meta);
    }

    assert!(Frame::decode(&[1, 0, 0]).is_err());
    assert!(Frame::decode(&[9, 0, 0, 0, 2, 0, 0, 0, b'{', b'}']).is_err());
    assert!(Frame::decode(&[1, 1, 0, 0, 2, 0, 0, 0, b'{', b'}']).is_err());
    assert!(Frame::decode(&[1, 0, 0, 0, 0, 0, 0, 0]).is_err());
}

#[test]
fn error_codes_map_exhaustively() {
    let all = [
        ("invalid_request", ErrorCode::InvalidRequest, 400),
        ("not_found", ErrorCode::NotFound, 404),
        ("conflict", ErrorCode::Conflict, 409),
        ("precondition_failed", ErrorCode::PreconditionFailed, 412),
        ("forbidden", ErrorCode::Forbidden, 403),
        ("limit_exceeded", ErrorCode::LimitExceeded, 429),
        ("quota_exceeded", ErrorCode::QuotaExceeded, 402),
        ("unavailable", ErrorCode::Unavailable, 503),
        ("wrong_region", ErrorCode::WrongRegion, 409),
        ("timeout", ErrorCode::Timeout, 504),
        ("blocked_address", ErrorCode::BlockedAddress, 403),
        ("upstream_failed", ErrorCode::UpstreamFailed, 502),
        ("internal", ErrorCode::Internal, 500),
    ];
    for (raw, expected, status) in all {
        let err = Error::from_host(raw, "msg", true);
        assert_eq!(err.code(), raw);
        assert_eq!(err.error_code(), Some(expected));
        assert_eq!(err.http_status(), status);
        assert_eq!(err.message(), "msg");
    }
    let unknown = Error::from_host("custom_code", "boom", false);
    assert_eq!(unknown.code(), "custom_code");
    assert_eq!(unknown.error_code(), None);
}

#[test]
fn router_methods_params_wildcard_middleware() {
    let router = Router::new()
        .layer(|req, next| {
            let mut resp = next.run(req)?;
            resp.set_header("x-mw", "1");
            Ok(resp)
        })
        .get("/invoices/:id", |req| {
            let id = req.param("id").unwrap_or("");
            Response::json(200, &json!({ "id": id, "q": req.query_param("lang") }))
        })
        .get("/assets/*path", |req| {
            Ok(Response::text(200, req.param("path").unwrap_or("")))
        });

    let mut req = Request {
        method: "GET".to_owned(),
        path: "/invoices/inv-99".to_owned(),
        query: "lang=pt%2DBR".to_owned(),
        ..Default::default()
    };
    let resp = router.serve(req.clone());
    assert_eq!(resp.status, 200);
    assert_eq!(resp.header_value("x-mw"), Some("1"));
    assert_eq!(
        serde_json::from_slice::<Value>(&resp.body).unwrap(),
        json!({ "id": "inv-99", "q": "pt-BR" })
    );

    req.method = "HEAD".to_owned();
    let head = router.serve(req.clone());
    assert_eq!(head.status, 200);
    assert!(head.body.is_empty());

    req.method = "DELETE".to_owned();
    let not_allowed = router.serve(req);
    assert_eq!(not_allowed.status, 405);
    assert_eq!(not_allowed.header_value("allow"), Some("GET, HEAD"));

    let asset = router.serve(Request {
        method: "GET".to_owned(),
        path: "/assets/js/app.js".to_owned(),
        ..Default::default()
    });
    assert_eq!(asset.body, b"js/app.js");

    let missing = router.serve(Request {
        method: "GET".to_owned(),
        path: "/nope".to_owned(),
        ..Default::default()
    });
    assert_eq!(missing.status, 404);
}

#[test]
fn all_ten_host_clients_work_in_both_formats() {
    for format in [Format::Json, Format::MessagePack] {
        set_current_format(format);
        let (calls, result) = with_mock(|| -> terrascale_app::Result<()> {
            let db = db_main();
            let notes = db.collection::<Note>("notes");
            let doc = notes.get("n1")?.unwrap();
            assert_eq!(doc.data.title, "hello");
            let many = notes.get_many(&["n1", "n2"])?;
            assert_eq!(many.len(), 2);
            assert!(many[1].is_none());
            let page = notes.query(&QueryRequest::new().limit(10).total(true))?;
            assert_eq!(page.next_cursor.as_deref(), Some("c2"));
            let _ = notes.insert(&Note { title: "a".to_owned(), count: 1 })?;
            let _ = notes.update_with("n1", &json!({ "count": 4 }), &UpdateOptions::new().replace(false))?;
            let _ = notes.upsert("n1", &Note { title: "a".to_owned(), count: 1 })?;
            assert!(notes.delete("n1")?.deleted);
            assert_eq!(notes.bulk_insert(&[Note { title: "a".to_owned(), count: 1 }])?.count, 2);
            assert_eq!(notes.bulk_update(json!({}), &json!({ "count": 2 }))?.count, 2);
            assert_eq!(notes.bulk_delete(json!({}))?.count, 2);
            let _ = notes.search(json!({ "q": "a" }))?;
            let _ = notes.aggregate(json!({ "groupBy": ["title"] }))?;
            let _ = notes.vector_search(json!({ "field": "e", "vector": [0.1] }))?;
            let _ = db.transaction(vec![TransactionOp::delete("notes", "n1", None::<&str>)], true)?;
            assert_eq!(db.tenant(Some("acme"))?.database, "tenant");

            let f = files("uploads");
            let _ = f.put("k", b"xyz", &PutOptions::new().content_type("text/plain").create_only())?;
            let (_, bytes) = f.get("k", Some(ByteRange::new(0, 3)))?;
            assert_eq!(bytes, b"xyz");
            assert!(f.head("k")?.is_none());
            let _ = f.list(Some("in/"), Some(10), None)?;
            assert!(f.delete("k")?);

            let q = queues("orders");
            let _ = q.send_with(&Note { title: "p".to_owned(), count: 9 }, &QueueSendOptions::new().dedupe_key("k1"))?;
            let msgs = q.receive::<Note>(Some(1), Some(30.0))?;
            assert_eq!(msgs[0].payload.count, 9);
            assert!(q.ack("q1", "l1")?.acked);
            assert!(q.retry("q1", "l1", Some(5.0), Some("err"))?.retried);
            assert!(q.dead_letter("q1", "l1", Some("bad"))?.dead_lettered);
            assert_eq!(q.extend("q1", "l1", 60.0)?.lease, "l2");

            let j = jobs();
            let _ = j.schedule("on_job", &json!({}), JobSchedule::DelaySeconds(10.0), Some("d1"), Some(3))?;
            assert!(j.cancel("j1")?.cancelled);
            assert_eq!(j.get::<Note>("j1")?.data_eq(), 2);

            let session = auth().session()?;
            assert_eq!(session.user.unwrap().id, "u1");
            assert!(auth().feature("flag")?.enabled);

            assert_eq!(secrets().get("api_key")?, "topsecret");

            let fetched = http().fetch(
                &FetchRequest::new("https://tax.example/nfe")
                    .method("POST")
                    .client_certificate("nfe-cert")
                    .secret_header("authorization", "Bearer {{TOKEN}}")
                    .body(b"<xml/>".to_vec()),
            )?;
            assert_eq!(fetched.status, 200);
            assert_eq!(fetched.body, b"<ok/>");

            let c = crypto();
            let signed = c.sign_xml("nfe-cert", "NFe1", XmlSignAlg::RsaSha256, b"<NFe/>")?;
            assert_eq!(signed.xml, b"<signed/>");
            assert_eq!(c.sign("k", SignAlg::Ed25519, b"m")?, b"sig");
            assert!(c.verify("k", SignAlg::Ed25519, b"m", b"sig")?);
            assert_eq!(c.certificate("nfe-cert")?.serial_number, "01");
            assert_eq!(c.hash(HashAlg::Sha256, b"m")?, b"hash");
            assert_eq!(c.hmac("s", HmacAlg::Sha256, b"m")?, b"mac");
            assert_eq!(c.random(4)?, vec![1, 2, 3, 4]);

            realtime().publish("room:1", "updated", Some(&json!({ "ok": true })), b"")?;
            assert!(log().info("done")?.accepted);
            Ok(())
        });
        assert!(result.is_ok(), "format {:?} failed: {:?}", format, result);
        assert!(calls.len() >= 30);
    }
    set_current_format(Format::Json);
}

trait JobHelper {
    fn data_eq(&self) -> u32;
}

impl JobHelper for terrascale_app::clients::JobRecord<Note> {
    fn data_eq(&self) -> u32 {
        self.payload.count
    }
}

#[test]
fn directives_and_binary_socket_frames() {
    let live = Live::new("render_fn")
        .watch_collection("invoices")
        .room("inv:1")
        .share("public")
        .signals(&json!({ "count": 1 }))
        .unwrap()
        .html("<div>1</div>")
        .selector("#box")
        .into_response()
        .unwrap();
    assert_eq!(live.directive.unwrap()["kind"], "live");

    let proxy = Proxy::new("https://api.example/stream")
        .method("POST")
        .secret_header("authorization", "Bearer {{KEY}}")
        .transform("xform")
        .idle_timeout_ms(5000)
        .body(b"hi".to_vec())
        .into_response()
        .unwrap();
    assert_eq!(proxy.directive.unwrap()["kind"], "proxy");
    assert_eq!(proxy.body, b"hi");

    let render = RenderOutput::new()
        .elements("<p>ok</p>", Some("#out"), Some(LiveMode::Inner))
        .signals(&json!({ "ready": true }))
        .unwrap()
        .event("toast", &json!({ "msg": "saved" }))
        .unwrap();
    assert_eq!(render.events.len(), 3);

    let sock = Socket::new().room("r1").subprotocol("v1").into_response().unwrap();
    assert_eq!(sock.directive.unwrap()["kind"], "socket");

    let (meta, body) = SocketOutput::new()
        .join("r2")
        .send_text(None::<&str>, "hi")
        .send_binary(Some("c1"), b"\x01\x02")
        .broadcast_binary("r2", b"\x03\x04\x05", true)
        .into_meta();
    assert_eq!(meta.parts, vec![2, 3]);
    assert_eq!(body, b"\x01\x02\x03\x04\x05");

    let encoded = encode_value(Format::MessagePack, &ProxyEvent::named("msg", "hi")).unwrap();
    let decoded: Value = decode_value(Format::MessagePack, &encoded).unwrap();
    assert_eq!(decoded, json!({ "event": "msg", "data": "hi" }));
}

#[test]
fn panic_in_app_code_becomes_clean_error() {
    let raw = Frame::from_meta(
        Format::Json,
        &CronEvent {
            name: "nightly".to_owned(),
            scheduled_at: "2026-01-01T03:00:00Z".to_owned(),
            attempt: 1,
        },
        Vec::new(),
    )
    .unwrap()
    .encode()
    .unwrap();

    let res = execute_frame(&raw, |_| panic!("boom from app"));
    assert!(matches!(res, Err(message) if message.contains("sdk_tests.rs:") && message.ends_with("boom from app")));

    let queue_raw = Frame::from_meta(
        Format::MessagePack,
        &QueueEvent {
            tenant: None,
            queue: "invoices".to_owned(),
            id: "m1".to_owned(),
            attempt: 1,
            payload: json!({ "id": "inv-1" }),
        },
        Vec::new(),
    )
    .unwrap()
    .encode()
    .unwrap();
    let qres = execute_frame(&queue_raw, |frame| {
        let ev: QueueEvent<Value> = frame.decode_meta()?;
        assert_eq!(ev.queue, "invoices");
        Frame::from_meta(frame.format, &json!({ "ok": true }), Vec::new())
    });
    assert!(qres.is_ok());
}

#[test]
fn app_calls_registry_describe_and_shared_assets() {
    let desc = apps::describe()
        .menu(
            MenuEntry::new("inv", "/invoices", LocalizedLabel::new("Notas", "Invoices"))
                .icon("receipt")
                .order(10)
                .permission("invoices.read"),
        )
        .permission("invoices.read", "Read invoices")
        .permission("invoices.write", LocalizedLabel::new("Emitir notas", "Issue invoices"))
        .tool(
            ToolEntry::new(
                "issue_invoice",
                "tool_issue_invoice",
                LocalizedLabel::new("Emitir NF-e", "Issue NF-e"),
                json!({ "type": "object" }),
            )
            .permission("invoices.write"),
        )
        .build();
    let encoded_desc = serde_json::to_value(&desc).unwrap();
    assert_eq!(encoded_desc["menu"][0]["label"]["pt-BR"], "Notas");
    assert_eq!(encoded_desc["menu"][0]["label"]["en"], "Invoices");
    assert_eq!(encoded_desc["tools"][0]["export"], "tool_issue_invoice");

    for format in [Format::Json, Format::MessagePack] {
        set_current_format(format);
        let (_, res) = with_mock(|| -> terrascale_app::Result<()> {
            let (val, body): (Value, Vec<u8>) =
                apps::call_with_body("billing", "tool_get_invoice", Some(&json!({ "id": "1" })), b"raw")?;
            assert_eq!(val["issued"], true);
            assert_eq!(body, b"pdf");
            let reg = apps::registry()?;
            assert_eq!(reg.len(), 1);
            assert_eq!(reg[0].app, "billing");
            assert_eq!(reg[0].menu[0].label.pt_br, "Faturamento");
            assert_eq!(reg[0].tools[0].description.en, "Get invoice");
            Ok(())
        });
        assert!(res.is_ok(), "format {:?} failed: {:?}", format, res);
    }
    set_current_format(Format::Json);

    let mut req = Request::default();
    req.shared_assets.insert("theme".to_owned(), "/assets/v/0123456789abcdef/".to_owned());
    assert_eq!(
        req.shared_asset("theme", "/app.css").as_deref(),
        Some("/assets/v/0123456789abcdef/app.css")
    );
    apps::set_current_shared_assets(&req.shared_assets);
    assert_eq!(
        shared_asset("theme", "logo.svg").as_deref(),
        Some("/assets/v/0123456789abcdef/logo.svg")
    );
    assert_eq!(shared_asset("missing", "a.css"), None);
    apps::clear_current_shared_assets();

    let quote_in: PaymentQuoteInput = serde_json::from_value(json!({
        "reference": "ord-1",
        "page": "/checkout",
        "user": { "id": "u1" },
        "tenant": null
    }))
    .unwrap();
    assert_eq!(quote_in.reference, "ord-1");
    let quote_out = PaymentQuoteOutput::new(quote_in.reference, 1500, "brl", "Order #1").language("pt-BR");
    assert!(quote_out.validate().is_ok());
    assert!(PaymentQuoteOutput::new("ord-1", 0, "brl", "Bad").validate().is_err());
    assert!(PaymentQuoteOutput::new("ord-1", 100, "US", "Bad").validate().is_err());

    let confirm_in: PaymentConfirmInput = serde_json::from_value(json!({
        "reference": "ord-1",
        "receipt": "rcpt-1",
        "amount": 1500,
        "currency": "brl",
        "mode": "local",
        "userId": "u1",
        "page": "/checkout",
        "invocationId": "inv-abc"
    }))
    .unwrap();
    assert_eq!(confirm_in.receipt, "rcpt-1");
}

#[test]
fn instance_metadata_is_scoped_to_one_call() -> Result<(), String> {
    for format in [Format::Json, Format::MessagePack] {
        for meta in [
            json!({"instance":{"id":"abc","calls":42,"startedAt":"now","key":"room"}}),
            json!({"reason":"deploy"}),
        ] {
            let raw = Frame::from_meta(format, &meta, Vec::new())
                .and_then(|frame| frame.encode())
                .map_err(|err| err.to_string())?;
            execute_frame(&raw, |frame| {
                let instance = terrascale_app::current_instance();
                assert_eq!(serde_json::to_value(instance)?, meta["instance"]);
                Ok(frame)
            })?;
            assert!(terrascale_app::current_instance().is_none());
        }
    }
    Ok(())
}
