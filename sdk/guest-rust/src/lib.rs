#[cfg(all(target_arch = "wasm32", target_os = "unknown"))]
compile_error!("TerraScale guests require wasm32-wasip1 for host randomness and logging. Build with --target wasm32-wasip1.");

pub mod clients;
pub mod directives;
pub mod error;
pub mod exports;
pub mod frame;
pub mod host;
pub mod router;
pub mod types;

pub use clients::telemetry::{auto_update_script, AutoUpdateOptions};
pub use clients::apps::shared_asset;
pub use clients::{
    apps, auth, crypto, db, db_main, files, http, jobs, log, queues, realtime, secrets, telemetry,
    Auth, Collection, Crypto, Db, Files, HttpFetch, Jobs, Log, Queues, Realtime, Secrets,
    Telemetry,
};
pub use directives::{
    Live, LiveEvent, LiveMode, LiveWatch, Proxy, ProxyEvent, ProxyOutput, RenderOutput, Socket,
    SocketAction, SocketOutput,
};
pub use error::{Error, ErrorCode, Result};
pub use exports::{current_event, EventContext};
pub use frame::{Format, Frame, ABI_VERSION, HEADER_SIZE, MAX_ERROR_TEXT, MAX_META_BYTES};
pub use host::{call_raw, current_format, current_instance, install_panic_hook, HostFn};
pub use router::{require_user, Handler, Middleware, Next, Router};
pub use types::{
    Cookie, CronEvent, InstanceInfo, JobEvent, OkReply, PaymentConfirmInput, PaymentConfirmOutput,
    PaymentQuoteInput, PaymentQuoteOutput, ProxyInput, QueueEvent, RenderChange, RenderInput,
    RenderMessage, Request, Response, ResponseMeta, StartEvent, StartInstanceInfo, StopEvent,
    StopReason, TenantInfo, UploadedFile, UserInfo, WsCloseInput, WsMessageInput,
};
pub use clients::services::{sign_in_url, sign_out_url};
pub use types::escape_html;
