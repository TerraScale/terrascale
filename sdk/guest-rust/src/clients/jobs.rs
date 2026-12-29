use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};

use crate::error::Result;
use crate::host::{call_required, HostFn};

#[derive(Debug, Clone, PartialEq)]
pub enum JobSchedule {
    Immediate,
    RunAt(String),
    DelaySeconds(f64),
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JobScheduleResult {
    pub id: String,
    #[serde(default)]
    pub due_at: Option<String>,
    #[serde(default)]
    pub deduplicated: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JobCancelResult {
    pub id: String,
    pub cancelled: bool,
    #[serde(default)]
    pub already_cancelled: bool,
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JobRecord<T> {
    pub id: String,
    pub export: String,
    pub payload: T,
    #[serde(default)]
    pub due_at: String,
    #[serde(default)]
    pub state: String,
    #[serde(default)]
    pub attempts: u32,
    #[serde(default)]
    pub max_attempts: u32,
    #[serde(default)]
    pub created_at: String,
    #[serde(default)]
    pub updated_at: String,
    #[serde(default)]
    pub dedupe_key: Option<String>,
    #[serde(default)]
    pub last_error: Option<String>,
    #[serde(default)]
    pub finished_at: Option<String>,
}

#[derive(Debug, Clone, Copy, Default)]
pub struct Jobs;

impl Jobs {
    pub fn schedule<T: Serialize>(
        &self,
        export: &str,
        payload: &T,
        when: JobSchedule,
        dedupe_key: Option<&str>,
        max_attempts: Option<u32>,
    ) -> Result<JobScheduleResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a, P> {
            op: &'static str,
            export: &'a str,
            payload: &'a P,
            #[serde(skip_serializing_if = "Option::is_none")]
            run_at: Option<&'a str>,
            #[serde(skip_serializing_if = "Option::is_none")]
            delay_seconds: Option<f64>,
            #[serde(skip_serializing_if = "Option::is_none")]
            dedupe_key: Option<&'a str>,
            #[serde(skip_serializing_if = "Option::is_none")]
            max_attempts: Option<u32>,
        }
        let (run_at, delay_seconds) = match &when {
            JobSchedule::Immediate => (None, None),
            JobSchedule::RunAt(ts) => (Some(ts.as_str()), None),
            JobSchedule::DelaySeconds(s) => (None, Some(*s)),
        };
        let req = Req {
            op: "schedule",
            export,
            payload,
            run_at,
            delay_seconds,
            dedupe_key,
            max_attempts,
        };
        let (res, _) = call_required(HostFn::Jobs, &req, &[])?;
        Ok(res)
    }

    pub fn cancel(&self, id: &str) -> Result<JobCancelResult> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            id: &'a str,
        }
        let req = Req { op: "cancel", id };
        let (res, _) = call_required(HostFn::Jobs, &req, &[])?;
        Ok(res)
    }

    pub fn get<T: DeserializeOwned>(&self, id: &str) -> Result<JobRecord<T>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            id: &'a str,
        }
        let req = Req { op: "get", id };
        let (res, _) = call_required(HostFn::Jobs, &req, &[])?;
        Ok(res)
    }
}
