use serde::de::DeserializeOwned;
use serde::Serialize;

use crate::error::SdkResult;
use crate::path::scoped_path;
use crate::transport::{Call, RequestOptions, Transport};

#[derive(Clone)]
pub struct Functions {
    transport: Transport,
    project_id: Option<String>,
}

impl Functions {
    pub(crate) fn new(transport: Transport, project_id: Option<String>) -> Self {
        Self { transport, project_id }
    }

    pub async fn call<A: Serialize + ?Sized, R: DeserializeOwned>(
        &self,
        function: &str,
        handler: &str,
        args: &A,
        environment: Option<&str>,
        idempotency_key: Option<&str>,
        options: Option<&RequestOptions>,
    ) -> SdkResult<R> {
        let path = scoped_path(
            self.project_id.as_deref(),
            &["functions", function, "handlers", handler, "call"],
        )?;
        let mut req_opts = options.cloned().unwrap_or_default();
        if let Some(key) = idempotency_key.filter(|k| !k.is_empty()) {
            req_opts = req_opts.header("Idempotency-Key", key)?;
        }
        let call = Call::post(path, Some(&req_opts))
            .query("environment", environment.filter(|e| !e.is_empty()).map(str::to_owned))
            .json(args)?;
        self.transport.json(call).await
    }
}
