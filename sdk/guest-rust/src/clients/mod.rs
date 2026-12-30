pub mod query;
pub use query::{
    AggregateFunction, AggregateMetric, AggregateRequest, AggregateResponse, Filter, FilterNode,
    SearchRequest, SortDirection, SortSpec, VectorSearchHit, VectorSearchRequest, VectorSearchResponse,
};
pub mod apps;
pub mod db;
pub mod files;
pub mod jobs;
pub mod queues;
pub mod services;
pub mod telemetry;

pub use apps::{
    AppDescription, CallerInfo, DescribeBuilder, LocalizedLabel, MenuEntry, PermissionEntry,
    PermissionLabel, RegistryApp, ToolEntry, ToolInput, ToolOutput,
};

pub use db::{
    BulkCount, BulkInsertResult, Collection, Db, DeleteResult, Document, QueryPage, QueryRequest,
    ReadOptions, TenantResolution, TransactionOp, TransactionResultItem, TransactionResponse,
    UpdateOptions,
};
pub use files::{ByteRange, FileListPage, FileObject, Files, PutOptions};
pub use jobs::{JobCancelResult, JobRecord, JobSchedule, JobScheduleResult, Jobs};
pub use queues::{
    QueueAckResult, QueueDeadLetterResult, QueueExtendResult, QueueMessage, QueueRetryResult,
    QueueSendOptions, QueueSendResult, Queues,
};
pub use services::{
    Auth, CertificateInfo, Crypto, FeatureDecision, FetchRequest, FetchResponse, HashAlg, HmacAlg,
    HttpFetch, Log, LogLevel, LogResult, Realtime, Secrets, SessionInfo, SignAlg, SignedXml,
    XmlSignAlg,
};
pub use telemetry::{
    script_tag, script_tag_with, set_tag, set_tags, CaptureOptions, MetricKind, Telemetry,
    TelemetryLevel,
};

pub fn db(binding: impl Into<String>) -> Db {
    Db::new(binding)
}

pub fn db_main() -> Db {
    Db::main()
}

pub fn files(binding: impl Into<String>) -> Files {
    Files::new(binding)
}

pub fn queues(queue: impl Into<String>) -> Queues {
    Queues::new(queue)
}

pub fn jobs() -> Jobs {
    Jobs
}

pub fn auth() -> Auth {
    Auth
}

pub fn secrets() -> Secrets {
    Secrets
}

pub fn http() -> HttpFetch {
    HttpFetch
}

pub fn crypto() -> Crypto {
    Crypto
}

pub fn realtime() -> Realtime {
    Realtime
}

pub fn log() -> Log {
    Log
}

pub fn telemetry() -> Telemetry {
    Telemetry
}
