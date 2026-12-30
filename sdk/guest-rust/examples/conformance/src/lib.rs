mod full;
mod probe;
use serde_json::{json, Value};
use terrascale_app::clients::HashAlg;
use terrascale_app::clients::{ByteRange, PutOptions, QueryRequest};
use terrascale_app::{auth, db_main, files, queues, realtime};
use terrascale_app::{crypto, export_handle, require_user, Request, Response, Result, Router};

fn handle_request(request: Request) -> Result<Response> {
    full::routes(Router::new())
        .get("/probe", |_| probe::probe())
        .get("/ping", |_| Ok(Response::text(200, "pong")))
        .get("/hello/:name", |r: Request| {
            Ok(Response::text(
                200,
                format!("Hello {}", r.param("name").unwrap_or_default()),
            ))
        })
        .get(
            "/auth",
            require_user(|r: Request| {
                Ok(Response::text(
                    200,
                    r.user.map(|u| u.id).unwrap_or_default(),
                ))
            }),
        )
        .get("/hash", |_| {
            let bytes = crypto().hash(HashAlg::Sha256, b"abc")?;
            let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
            Ok(Response::text(200, hex))
        })
        .get("/session", |_| {
            if auth().session()?.user.is_some() {
                return Ok(Response::text(500, "unexpected user"));
            }
            Ok(Response::text(200, "anonymous"))
        })
        .post("/notes", |_| {
            let notes = db_main().collection::<Value>("notes");
            notes.insert(&json!({"title":"hello"}))?;
            let request = QueryRequest::new().where_eq("title", "hello").limit(1);
            for page in notes.pages(request) {
                if let Some(note) = page?.items.first() {
                    return Ok(Response::text(
                        200,
                        note.data["title"].as_str().unwrap_or_default(),
                    ));
                }
            }
            Ok(Response::text(404, "empty"))
        })
        .post("/files", |_| {
            let bucket = files("files");
            bucket.put("sample", b"abcd", &PutOptions::new())?;
            let (_, bytes) = bucket.get("sample", Some(ByteRange::new(1, 2)))?;
            Ok(Response::text(200, std::str::from_utf8(&bytes)?))
        })
        .post("/queue", |_| {
            let inbox = queues("inbox");
            inbox.send(&"hello")?;
            let batch = inbox.receive::<String>(Some(1), Some(60.0))?;
            if let Some(message) = batch.first() {
                inbox.ack(&message.id, &message.lease)?;
                return Ok(Response::text(200, &message.payload));
            }
            Ok(Response::text(500, "empty"))
        })
        .post("/room", |_| {
            realtime().publish("lobby", "note", Some(&"hello"), &[])?;
            Ok(Response::text(200, "accepted"))
        })
        .post("/purge", |_| {
            let result = realtime().purge_cache(&["notes"], &[])?;
            Ok(Response::text(200, result.delivered))
        })
        .dispatch(request)
}

export_handle!(handle_request);

fn scheduled(event: terrascale_app::JobEvent<serde_json::Value>) -> Result<()> {
    full::job(event.payload);
    Ok(())
}

terrascale_app::export_job!(scheduled);

fn echo(
    input: terrascale_app::clients::apps::ToolInput,
) -> Result<terrascale_app::clients::apps::ToolOutput> {
    Ok(terrascale_app::clients::apps::ToolOutput::new(
        input.payload,
    ))
}

terrascale_app::export_tool!(handle_tool, echo);
