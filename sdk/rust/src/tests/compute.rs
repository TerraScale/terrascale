use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use crate::apps::{
    AppDatabase, AppPlacement, DeployAppRequest, HostedAppInfo, InvokeAppRequest, RollbackAppRequest,
};
use crate::client::{ClientOptions, TerraScaleClient};
use crate::error::{
    ErrorKind, SdkError, APP_CATALOG_PENDING, APP_CATALOG_REFRESHING, APP_OUTCOME_UNCONFIRMED,
    APP_PRIMARY_REQUIRED, APP_REGION_EXCLUDED, HOSTING_DISABLED, PROJECT_EMAIL_UNAVAILABLE, QUEUE_FULL,
};
use crate::handler::{HandlerFuture, HeaderMap, HttpRequest, HttpResponse, Method, StatusCode};
use crate::queues::{EnqueueJobRequest, ProjectEmailRequest, QueueJob, QueueJobStatus};
use crate::stacks::{DeployStackRequest, RollbackStackRequest, StackInfo, StackService, StackSpec};
use crate::transport::{RequestOptions, DEFAULT_TIMEOUT, NO_PROGRESS_TIMEOUT};
use crate::{
    APP_PRIMARY_REGION_HEADER, APP_REGION_HEADER, MAX_APP_COMPONENT_BYTES, MAX_APP_PACKAGE_BYTES,
};

#[derive(Debug, Clone)]
struct Seen {
    method: Method,
    path: String,
    body: String,
}

fn mock_client(
    seen: &Arc<Mutex<Vec<Seen>>>,
    responder: impl Fn(&Method, &str, &str) -> (StatusCode, Value) + Send + Sync + 'static,
) -> TerraScaleClient {
    let seen = Arc::clone(seen);
    let responder = Arc::new(responder);
    let handler = move |request: HttpRequest| -> HandlerFuture {
        let method = request.method.clone();
        let path = request.path().to_owned();
        let body = String::from_utf8_lossy(&request.body).into_owned();
        let seen = Arc::clone(&seen);
        let responder = Arc::clone(&responder);
        Box::pin(async move {
            seen.lock().unwrap().push(Seen { method: method.clone(), path: path.clone(), body: body.clone() });
            let (status, payload) = responder(&method, &path, &body);
            Ok(HttpResponse::from_bytes(status, HeaderMap::new(), payload.to_string()))
        })
    };
    TerraScaleClient::new(ClientOptions::new("http://fixture.invalid").token("t").max_attempts(3).handler(handler)).unwrap()
}

fn sample_app_json() -> Value {
    json!({
        "projectId": "p1",
        "name": "club",
        "url": "https://club.apps.example",
        "version": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "updatedAt": "2026-12-12T10:00:00Z",
        "releases": [{
            "version": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "createdAt": "2026-12-12T10:00:00Z",
            "bytes": 4,
            "database": { "name": "main", "id": "db-1", "readOnly": true },
            "placement": { "regions": ["fra", "gru"], "primaryRegion": "gru" }
        }]
    })
}

fn sample_stack_json(status: &str, aliases: Value) -> Value {
    json!({
        "projectId": "p1",
        "name": "practice",
        "url": "https://practice.stacks.example",
        "version": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
        "status": status,
        "updatedAt": "2026-12-12T10:00:00Z",
        "regions": [{ "region": "gru", "desired": 2, "ready": 0, "status": status }],
        "releases": [{
            "version": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            "createdAt": "2026-12-12T10:00:00Z",
            "services": ["api", "web"],
            "replicas": 2,
            "stateful": false
        }],
        "usage": { "cpuMilli": 500, "memoryMiB": 512, "cpuMilliSeconds": 1000, "memoryMiBSeconds": 2048 },
        "activeVersion": null,
        "error": "Waiting for a worker to reconnect and confirm shutdown.",
        "aliases": aliases
    })
}

#[tokio::test]
async fn apps_regional_wasm_lifecycle_and_validation() {
    let seen = Arc::new(Mutex::new(Vec::new()));
    let client = mock_client(&seen, |method, path, _| match (method, path) {
        (&Method::GET, "/projects/p1/apps") => (StatusCode::OK, json!({ "items": [sample_app_json()] })),
        (&Method::GET, "/projects/p1/apps/club") => (StatusCode::OK, sample_app_json()),
        (&Method::POST, "/projects/p1/apps/club/deploy") => (StatusCode::OK, sample_app_json()),
        (&Method::POST, "/projects/p1/apps/club/invoke") => {
            (StatusCode::OK, json!({ "status": 200, "body": "secret-reply", "format": "text/plain", "version": "a".repeat(64) }))
        }
        (&Method::POST, "/projects/p1/apps/club/rollback") => (StatusCode::OK, sample_app_json()),
        (&Method::DELETE, "/projects/p1/apps/club") => (StatusCode::OK, json!({ "id": "club" })),
        _ => (StatusCode::NOT_FOUND, json!({ "code": "app_not_found", "message": "missing" })),
    });
    let apps = client.apps("p1");

    let empty = apps.deploy("club", &DeployAppRequest::new(Vec::new()), None).await.unwrap_err();
    assert_eq!(empty.kind, ErrorKind::Invalid);
    let huge = apps
        .deploy("club", &DeployAppRequest::new(vec![0u8; DeployAppRequest::MAX_PACKAGE_BYTES + 1]), None)
        .await
        .unwrap_err();
    assert_eq!(huge.kind, ErrorKind::Invalid);
    assert!(seen.lock().unwrap().is_empty());

    let mut deploy = DeployAppRequest::new(b"\x00asm".to_vec());
    deploy.database = Some("main".into());
    deploy.read_only = true;
    deploy.create_only = true;
    deploy.placement = Some(AppPlacement { regions: vec!["fra".into(), "gru".into()], primary_region: "gru".into() });
    let debug = format!("{deploy:?}");
    assert!(debug.contains("<redacted>"));
    assert!(!debug.contains("asm"));

    let deployed: HostedAppInfo = apps.deploy("club", &deploy, None).await.unwrap();
    assert_eq!(
        deployed.releases[0].database,
        Some(AppDatabase { name: "main".into(), id: "db-1".into(), read_only: true })
    );
    assert_eq!(
        deployed.releases[0].placement,
        Some(AppPlacement { regions: vec!["fra".into(), "gru".into()], primary_region: "gru".into() })
    );

    let list = apps.list(None).await.unwrap();
    assert_eq!(list.items.len(), 1);
    let fetched = apps.get("club", None).await.unwrap();
    assert_eq!(fetched.name, "club");

    let invoke_req = InvokeAppRequest { path: "/api/goal".into(), body: "secret-body".into(), expected_version: Some(fetched.version.clone()) };
    assert!(!format!("{invoke_req:?}").contains("secret-body"));
    let invoked = apps.invoke("club", &invoke_req, None).await.unwrap();
    assert_eq!((invoked.status, invoked.body.as_str(), invoked.format.as_str()), (200, "secret-reply", "text/plain"));
    assert!(!format!("{invoked:?}").contains("secret-reply"));

    let rolled = apps.rollback("club", &RollbackAppRequest { version: None, expected_version: Some(fetched.version) }, None).await.unwrap();
    assert_eq!(rolled.name, "club");

    let deleted = apps.delete("club", None).await.unwrap();
    assert_eq!((deleted.id.as_str(), deleted.deleted), ("club", true));

    let requests = seen.lock().unwrap();
    assert_eq!((requests[0].method.clone(), requests[0].path.as_str()), (Method::POST, "/projects/p1/apps/club/deploy"));
    let deploy_wire: Value = serde_json::from_str(&requests[0].body).unwrap();
    assert_eq!(deploy_wire["component"], json!("AGFzbQ=="));
    assert_eq!(deploy_wire["readOnly"], json!(true));
    assert_eq!(deploy_wire["createOnly"], json!(true));
    assert_eq!(deploy_wire["placement"], json!({ "regions": ["fra", "gru"], "primaryRegion": "gru" }));
}

#[tokio::test]
async fn stacks_wire_parity_stopping_state_and_null_collections() {
    let seen = Arc::new(Mutex::new(Vec::new()));
    let client = mock_client(&seen, |method, path, _| match (method, path) {
        (&Method::GET, "/projects/p1/stacks") => {
            (StatusCode::OK, json!({ "items": [sample_stack_json("stopping", Value::Null)] }))
        }
        (&Method::GET, "/projects/p1/stacks/practice") => {
            (StatusCode::OK, sample_stack_json("stopping", json!(["https://alt.stacks.example"])))
        }
        (&Method::POST, "/projects/p1/stacks/practice/deploy") => {
            (StatusCode::OK, sample_stack_json("deploying", json!([])))
        }
        (&Method::POST, "/projects/p1/stacks/practice/rollback") => {
            (StatusCode::OK, sample_stack_json("deploying", json!([])))
        }
        (&Method::DELETE, "/projects/p1/stacks/practice") => {
            (StatusCode::OK, json!({ "id": "practice", "deleted": true }))
        }
        _ => (StatusCode::NOT_FOUND, json!({ "code": "stack_not_found", "message": "missing" })),
    });
    let stacks = client.stacks("p1");

    let mut web = StackService::new("web", "ghcr.io/example/web@sha256:0000").http(8080, "/health/ready");
    web.environment.insert("API_URL".into(), "http://api:8080".into());
    web.secrets.insert("DB_PASS".into(), "secret_ref".into());
    web.depends_on.push("api".into());
    web.volumes.push("data:/data".into());
    web.command.push("--serve".into());
    let service_debug = format!("{web:?}");
    assert!(!service_debug.contains("http://api:8080"));
    assert!(!service_debug.contains("secret_ref"));
    assert!(!service_debug.contains("--serve"));

    let mut deploy = DeployStackRequest::new(StackSpec::new("practice", ["gru", "fra"], vec![web]));
    deploy.create_only = true;
    deploy.expected_version = Some("v1".into());
    let deployed = stacks.deploy(&deploy, None).await.unwrap();
    assert_eq!(deployed.status, "deploying");
    assert_eq!(deployed.usage.memory_mib, 512);
    assert_eq!(deployed.usage.memory_mib_seconds, 2048);

    let list = stacks.list(None).await.unwrap();
    assert_eq!(list.items.len(), 1);
    assert_eq!(list.items[0].status, "stopping");
    assert_eq!(list.items[0].regions[0].status, "stopping");
    assert!(list.items[0].aliases.is_empty());

    let stopping: StackInfo = stacks.get("practice", None).await.unwrap();
    assert_eq!(stopping.status, "stopping");
    assert_eq!(stopping.aliases, vec![String::from("https://alt.stacks.example")]);
    assert_eq!(stopping.active_version, None);
    assert!(stopping.error.is_some());

    let rolled = stacks
        .rollback("practice", &RollbackStackRequest { version: Some("v0".into()), expected_version: None }, None)
        .await
        .unwrap();
    assert_eq!(rolled.name, "practice");

    let deleted = stacks.delete("practice", None).await.unwrap();
    assert_eq!((deleted.id.as_str(), deleted.deleted), ("practice", true));

    let bad_spec = DeployStackRequest::new(StackSpec::new("..", ["gru"], vec![]));
    assert_eq!(stacks.deploy(&bad_spec, None).await.unwrap_err().kind, ErrorKind::Invalid);

    let wire: Value = serde_json::from_str(&seen.lock().unwrap()[0].body).unwrap();
    let svc = &wire["spec"]["services"][0];
    assert_eq!(svc["cpuMilli"], json!(250));
    assert_eq!(svc["memoryMiB"], json!(256));
    assert_eq!(svc["readyPath"], json!("/health/ready"));
    assert_eq!(svc["dependsOn"], json!(["api"]));
    assert_eq!(wire["createOnly"], json!(true));
    assert_eq!(wire["expectedVersion"], json!("v1"));

    let null_svc: StackService = serde_json::from_value(json!({
        "name": "worker",
        "image": "ghcr.io/example/worker@sha256:1111",
        "port": null,
        "readyPath": null,
        "command": null,
        "environment": null,
        "secrets": null,
        "dependsOn": null,
        "volumes": null,
        "cpuMilli": 250,
        "memoryMiB": 256,
        "user": null
    }))
    .unwrap();
    assert!(null_svc.command.is_empty());
    assert!(null_svc.environment.is_empty());
    assert!(null_svc.secrets.is_empty());
    assert!(null_svc.depends_on.is_empty());
    assert!(null_svc.volumes.is_empty());
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Reminder {
    appointment_id: String,
}

#[tokio::test]
async fn queues_and_project_email_wire_parity_and_unconfirmed_status() {
    let seen = Arc::new(Mutex::new(Vec::new()));
    let lease_mode = Arc::new(Mutex::new("ok"));
    let mode_for_handler = Arc::clone(&lease_mode);
    let client = mock_client(&seen, move |method, path, _| match (method, path) {
        (&Method::POST, "/projects/p1/queues/reminders/jobs") => (
            StatusCode::OK,
            json!({
                "id": "p1_job1",
                "queue": "reminders",
                "status": "pending",
                "availableAt": "2026-12-12T10:00:00Z",
                "attempts": 0,
                "createdAt": "2026-12-12T10:00:00Z",
                "completedAt": null
            }),
        ),
        (&Method::POST, "/projects/p1/queues/reminders/lease") => match *mode_for_handler.lock().unwrap() {
            "empty" => (StatusCode::OK, json!({ "job": null, "receipt": null, "payload": null, "expiresAt": null })),
            "wrong_queue" => (
                StatusCode::OK,
                json!({
                    "job": {
                        "id": "p1_job1",
                        "queue": "other",
                        "status": "leased",
                        "availableAt": "2026-12-12T10:01:00Z",
                        "attempts": 1,
                        "createdAt": "2026-12-12T10:00:00Z"
                    },
                    "receipt": "r1",
                    "payload": { "appointmentId": "42" },
                    "expiresAt": "2026-12-12T10:01:00Z"
                }),
            ),
            _ => (
                StatusCode::OK,
                json!({
                    "job": {
                        "id": "p1_job1",
                        "queue": "reminders",
                        "status": "leased",
                        "availableAt": "2026-12-12T10:01:00Z",
                        "attempts": 1,
                        "createdAt": "2026-12-12T10:00:00Z"
                    },
                    "receipt": "r1-secret",
                    "payload": { "appointmentId": "42" },
                    "expiresAt": "2026-12-12T10:01:00Z"
                }),
            ),
        },
        (&Method::POST, "/projects/p1/queues/reminders/jobs/p1_job1/complete") => (
            StatusCode::OK,
            json!({
                "id": "p1_job1",
                "queue": "reminders",
                "status": "completed",
                "availableAt": "2026-12-12T10:00:00Z",
                "attempts": 1,
                "createdAt": "2026-12-12T10:00:00Z",
                "completedAt": "2026-12-12T10:00:05Z"
            }),
        ),
        (&Method::POST, "/projects/p1/queues/reminders/jobs/p1_job1/release") => (
            StatusCode::OK,
            json!({
                "id": "p1_job1",
                "queue": "reminders",
                "status": "pending",
                "availableAt": "2026-12-12T10:05:00Z",
                "attempts": 1,
                "createdAt": "2026-12-12T10:00:00Z"
            }),
        ),
        (&Method::POST, "/projects/p1/email") => (
            StatusCode::OK,
            json!({
                "id": "p1_mail1",
                "queue": "ts-email",
                "status": "pending",
                "availableAt": "2026-12-12T10:00:00Z",
                "attempts": 0,
                "createdAt": "2026-12-12T10:00:00Z"
            }),
        ),
        (&Method::GET, "/projects/p1/queues/ts-email/jobs/p1_mail1") => (
            StatusCode::OK,
            json!({
                "id": "p1_mail1",
                "queue": "ts-email",
                "status": "unconfirmed",
                "availableAt": "2026-12-12T10:00:00Z",
                "attempts": 1,
                "createdAt": "2026-12-12T10:00:00Z",
                "completedAt": "2026-12-12T10:00:10Z"
            }),
        ),
        (&Method::POST, "/projects/p1/queues/ts-email/jobs/p1_mail1/cancel") => (
            StatusCode::OK,
            json!({
                "id": "p1_mail1",
                "queue": "ts-email",
                "status": "cancelled",
                "availableAt": "2026-12-12T10:00:00Z",
                "attempts": 0,
                "createdAt": "2026-12-12T10:00:00Z",
                "completedAt": "2026-12-12T10:00:10Z"
            }),
        ),
        _ => (StatusCode::NOT_FOUND, json!({ "code": "job_not_found", "message": "missing" })),
    });

    let queue = client.queue("p1", "reminders");
    let enq = EnqueueJobRequest::new("appointment:42", Reminder { appointment_id: "42".into() }).delay_seconds(15);
    let enq_debug = format!("{enq:?}");
    assert!(!enq_debug.contains("appointment:42"));
    let job: QueueJob = queue.enqueue(&enq, None).await.unwrap();
    assert_eq!(job.status, QueueJobStatus::Pending);
    assert_eq!(job.completed_at, None);

    let leased = queue.lease::<Reminder>(60, None).await.unwrap().unwrap();
    assert_eq!(leased.payload.appointment_id, "42");
    let lease_debug = format!("{leased:?}");
    assert!(!lease_debug.contains("r1-secret"));
    assert!(!lease_debug.contains("42"));

    let completed = queue.complete(&leased.job.id, &leased.receipt, None).await.unwrap();
    assert_eq!(completed.status, QueueJobStatus::Completed);
    let released = queue.release(&leased.job.id, &leased.receipt, 300, None).await.unwrap();
    assert_eq!(released.status, QueueJobStatus::Pending);

    *lease_mode.lock().unwrap() = "empty";
    assert!(queue.lease::<Reminder>(30, None).await.unwrap().is_none());

    *lease_mode.lock().unwrap() = "wrong_queue";
    assert_eq!(queue.lease::<Reminder>(30, None).await.unwrap_err().kind, ErrorKind::Parse);

    let email = client.email("p1");
    let req = ProjectEmailRequest::new("k1", "a@example.test", "Hi", "Secret body").delay_seconds(5);
    let req_debug = format!("{req:?}");
    assert!(!req_debug.contains("a@example.test"));
    assert!(!req_debug.contains("Secret body"));
    let queued_mail = email.send(&req, None).await.unwrap();
    assert_eq!(queued_mail.queue, "ts-email");
    let status = email.get("p1_mail1", None).await.unwrap();
    assert_eq!(status.status, QueueJobStatus::Unconfirmed);
    let cancelled = email.cancel("p1_mail1", None).await.unwrap();
    assert_eq!(cancelled.status, QueueJobStatus::Cancelled);

    for (variant, expected) in [
        (QueueJobStatus::Pending, "pending"),
        (QueueJobStatus::Leased, "leased"),
        (QueueJobStatus::Completed, "completed"),
        (QueueJobStatus::Cancelled, "cancelled"),
        (QueueJobStatus::Failed, "failed"),
        (QueueJobStatus::Unconfirmed, "unconfirmed"),
    ] {
        assert_eq!(variant.as_str(), expected);
        assert_eq!(serde_json::to_value(variant).unwrap(), json!(expected));
        assert_eq!(serde_json::from_value::<QueueJobStatus>(json!(expected)).unwrap(), variant);
    }
}

#[test]
fn compute_and_mail_503_codes_classify_retryability_safely() {
    assert_eq!(APP_REGION_HEADER, "x-app-region");
    assert_eq!(APP_PRIMARY_REGION_HEADER, "x-app-primary-region");
    assert_eq!(MAX_APP_PACKAGE_BYTES, 1024 * 1024);
    assert_eq!(MAX_APP_COMPONENT_BYTES, 4 * 1024 * 1024);
    assert_eq!(DeployAppRequest::MAX_PACKAGE_BYTES, MAX_APP_PACKAGE_BYTES);
    assert_eq!(DeployAppRequest::MAX_COMPONENT_BYTES, MAX_APP_COMPONENT_BYTES);

    for (status, code) in [
        (503, HOSTING_DISABLED),
        (503, PROJECT_EMAIL_UNAVAILABLE),
        (503, APP_REGION_EXCLUDED),
        (503, APP_PRIMARY_REQUIRED),
        (503, APP_CATALOG_REFRESHING),
        (429, QUEUE_FULL),
    ] {
        for idempotent in [false, true] {
            let err = SdkError::new(ErrorKind::Http, code, "blocked", Some(status)).classify(idempotent);
            assert!(!err.is_retryable(), "{code} must not auto-retry");
            assert!(!err.is_outcome_unknown(), "{code} must not mark outcome unknown");
        }
    }
    for code in [APP_OUTCOME_UNCONFIRMED, APP_CATALOG_PENDING] {
        for idempotent in [false, true] {
            let err = SdkError::new(ErrorKind::Http, code, "unconfirmed", Some(503)).classify(idempotent);
            assert!(!err.is_retryable());
            assert!(err.is_outcome_unknown());
        }
    }
}

#[tokio::test]
async fn queue_and_email_retry_classification_and_queue_full_contract() {
    let job = |queue: &str, status: &str| {
        json!({
            "id": "p1_job1",
            "queue": queue,
            "status": status,
            "availableAt": "2026-12-12T10:00:00Z",
            "attempts": 1,
            "createdAt": "2026-12-12T10:00:00Z"
        })
    };

    let make_retry_client = |fail_once: Arc<AtomicUsize>, ok_body: Value| {
        let calls = Arc::new(AtomicUsize::new(0));
        let calls_for_handler = Arc::clone(&calls);
        let handler = move |_request: HttpRequest| -> HandlerFuture {
            let n = calls_for_handler.fetch_add(1, Ordering::SeqCst);
            let remaining = fail_once.load(Ordering::SeqCst);
            let ok_body = ok_body.clone();
            Box::pin(async move {
                if n < remaining {
                    Ok(HttpResponse::from_bytes(
                        StatusCode::SERVICE_UNAVAILABLE,
                        HeaderMap::new(),
                        json!({ "code": "queue_unavailable", "message": "busy" }).to_string(),
                    ))
                } else {
                    Ok(HttpResponse::from_bytes(StatusCode::OK, HeaderMap::new(), ok_body.to_string()))
                }
            })
        };
        let client = TerraScaleClient::new(
            ClientOptions::new("http://fixture.invalid").token("t").max_attempts(3).handler(handler),
        )
        .unwrap();
        (client, calls)
    };

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("reminders", "pending"));
    let res = client.queue("p1", "reminders").enqueue(&EnqueueJobRequest::new("k1", json!({"n":1})), None).await;
    assert!(res.is_ok());
    assert_eq!(calls.load(Ordering::SeqCst), 2);

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("reminders", "pending"));
    let err = client.queue("p1", "reminders").enqueue(&EnqueueJobRequest::new("   ", json!({"n":1})), None).await.unwrap_err();
    assert_eq!(calls.load(Ordering::SeqCst), 1);
    assert!(!err.is_retryable());
    assert!(err.is_outcome_unknown());

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("reminders", "completed"));
    assert!(client.queue("p1", "reminders").complete("p1_job1", "r1", None).await.is_ok());
    assert_eq!(calls.load(Ordering::SeqCst), 2);

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("reminders", "pending"));
    let err = client.queue("p1", "reminders").release("p1_job1", "r1", 10, None).await.unwrap_err();
    assert_eq!(calls.load(Ordering::SeqCst), 1);
    assert!(!err.is_retryable());
    assert!(err.is_outcome_unknown());

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("reminders", "cancelled"));
    assert!(client.queue("p1", "reminders").cancel("p1_job1", None).await.is_ok());
    assert_eq!(calls.load(Ordering::SeqCst), 2);

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("ts-email", "pending"));
    let mail = ProjectEmailRequest::new("m1", "a@example.test", "Hi", "Body");
    assert!(client.email("p1").send(&mail, None).await.is_ok());
    assert_eq!(calls.load(Ordering::SeqCst), 2);

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("ts-email", "pending"));
    let blank_mail = ProjectEmailRequest::new("", "a@example.test", "Hi", "Body");
    let err = client.email("p1").send(&blank_mail, None).await.unwrap_err();
    assert_eq!(calls.load(Ordering::SeqCst), 1);
    assert!(!err.is_retryable());
    assert!(err.is_outcome_unknown());

    let (client, calls) = make_retry_client(Arc::new(AtomicUsize::new(1)), job("ts-email", "cancelled"));
    assert!(client.email("p1").cancel("p1_job1", None).await.is_ok());
    assert_eq!(calls.load(Ordering::SeqCst), 2);

    let seen = Arc::new(Mutex::new(Vec::new()));
    let full_client = mock_client(&seen, |_, _, _| {
        (StatusCode::TOO_MANY_REQUESTS, json!({ "code": "queue_full", "message": "limit reached" }))
    });
    let err = full_client
        .queue("p1", "reminders")
        .enqueue(&EnqueueJobRequest::new("k-full", json!({"n":1})), None)
        .await
        .unwrap_err();
    assert_eq!(err.status, Some(429));
    assert_eq!(err.code, QUEUE_FULL);
    assert!(!err.is_retryable());
    assert!(!err.is_outcome_unknown());
    assert_eq!(seen.lock().unwrap().len(), 1);

    let mail_err = full_client.email("p1").send(&mail, None).await.unwrap_err();
    assert_eq!(mail_err.code, QUEUE_FULL);
    assert!(!mail_err.is_retryable());
    assert_eq!(seen.lock().unwrap().len(), 2);
}

#[tokio::test(start_paused = true)]
async fn apps_deploy_and_rollback_allow_peer_forwarding_window() {
    let delay = DEFAULT_TIMEOUT + Duration::from_secs(15);
    assert!(delay < NO_PROGRESS_TIMEOUT);

    let make_delayed = |wait: Duration, body: Value| {
        let handler = move |_request: HttpRequest| -> HandlerFuture {
            let body = body.clone();
            Box::pin(async move {
                tokio::time::sleep(wait).await;
                Ok(HttpResponse::from_bytes(StatusCode::OK, HeaderMap::new(), body.to_string()))
            })
        };
        TerraScaleClient::new(
            ClientOptions::new("http://fixture.invalid").token("t").max_attempts(1).handler(handler),
        )
        .unwrap()
    };

    let client = make_delayed(delay, sample_app_json());
    let apps = client.apps("p1");
    let deploy = DeployAppRequest::new(b"\x00asm".to_vec());
    assert_eq!(apps.deploy("club", &deploy, None).await.unwrap().name, "club");
    assert_eq!(apps.rollback("club", &RollbackAppRequest::default(), None).await.unwrap().name, "club");

    let explicit_short = RequestOptions::new().timeout(Duration::from_secs(5));
    let short_err = apps.deploy("club", &deploy, Some(&explicit_short)).await.unwrap_err();
    assert_eq!(short_err.kind, ErrorKind::Timeout);
    assert!(!short_err.is_retryable());
    assert!(short_err.is_outcome_unknown());

    let stalled_client = make_delayed(NO_PROGRESS_TIMEOUT + Duration::from_secs(5), sample_app_json());
    let stalled_err = stalled_client.apps("p1").deploy("club", &deploy, None).await.unwrap_err();
    assert_eq!(stalled_err.kind, ErrorKind::Timeout);
    assert!(!stalled_err.is_retryable());
    assert!(stalled_err.is_outcome_unknown());
}
