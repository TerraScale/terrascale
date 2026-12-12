use axum::{Json, Router, extract::State, http::HeaderName, routing::get};
use serde_json::json;
use tokio::{net::TcpListener, signal};
use tower_http::request_id::{MakeRequestUuid, PropagateRequestIdLayer, SetRequestIdLayer};

#[tokio::main(flavor = "current_thread")]
async fn main() -> std::io::Result<()> {
    let region = std::env::var("TS_REGION").unwrap_or_else(|_| "local".into());
    let request_id = HeaderName::from_static("x-request-id");
    let app = Router::new()
        .route("/", get(greet))
        .route("/health/ready", get(|| async { "ready\n" }))
        .route("/api/region", get(location))
        .layer(PropagateRequestIdLayer::new(request_id.clone()))
        .layer(SetRequestIdLayer::new(request_id, MakeRequestUuid))
        .with_state(region);

    let port = std::env::var("PORT")
        .ok()
        .and_then(|value| value.trim().parse::<u16>().ok())
        .filter(|&port| port != 0)
        .unwrap_or(8080);
    let listener = TcpListener::bind((std::net::Ipv4Addr::UNSPECIFIED, port)).await?;
    axum::serve(listener, app)
        .with_graceful_shutdown(shutdown())
        .await
}

async fn greet(State(region): State<String>) -> String {
    format!("Hello from {region}!\n")
}

async fn location(State(region): State<String>) -> Json<serde_json::Value> {
    Json(json!({ "region": region }))
}

async fn shutdown() {
    #[cfg(unix)]
    if let Ok(mut terminate) = signal::unix::signal(signal::unix::SignalKind::terminate()) {
        tokio::select! {
            _ = terminate.recv() => (),
            _ = signal::ctrl_c() => (),
        }
        return;
    }
    let _ = signal::ctrl_c().await;
}
