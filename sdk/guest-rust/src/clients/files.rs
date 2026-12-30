use serde::{Deserialize, Serialize};

use crate::error::Result;
use crate::host::{call_frame, call_required, HostFn};

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileObject {
    pub key: String,
    pub size_bytes: u64,
    pub sha256: String,
    #[serde(default)]
    pub content_type: String,
    #[serde(default)]
    pub etag: String,
    #[serde(default)]
    pub updated_at: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileListPage {
    pub items: Vec<FileObject>,
    #[serde(default)]
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct PutOptions {
    pub content_type: Option<String>,
    pub if_none_match: Option<bool>,
}

impl PutOptions {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn content_type(mut self, content_type: impl Into<String>) -> Self {
        self.content_type = Some(content_type.into());
        self
    }

    pub fn create_only(mut self) -> Self {
        self.if_none_match = Some(true);
        self
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct ByteRange {
    pub offset: Option<u64>,
    pub length: Option<u64>,
}

impl ByteRange {
    pub fn new(offset: u64, length: u64) -> Self {
        Self {
            offset: Some(offset),
            length: Some(length),
        }
    }

    pub fn from(offset: u64) -> Self {
        Self {
            offset: Some(offset),
            length: None,
        }
    }
}

#[derive(Debug, Clone)]
pub struct Files {
    bucket: String,
}

impl Files {
    pub fn new(bucket: impl Into<String>) -> Self {
        Self {
            bucket: bucket.into(),
        }
    }

    pub fn bucket(&self) -> &str {
        &self.bucket
    }

    pub fn put(&self, key: &str, bytes: &[u8], options: &PutOptions) -> Result<FileObject> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            bucket: &'a str,
            key: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            content_type: Option<&'a str>,
            #[serde(skip_serializing_if = "Option::is_none")]
            if_none_match: Option<bool>,
        }
        let req = Req {
            op: "put",
            bucket: &self.bucket,
            key,
            content_type: options.content_type.as_deref(),
            if_none_match: options.if_none_match,
        };
        let (obj, _) = call_required(HostFn::Files, &req, bytes)?;
        Ok(obj)
    }

    pub fn get(&self, key: &str, range: Option<ByteRange>) -> Result<(FileObject, Vec<u8>)> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            bucket: &'a str,
            key: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            offset: Option<u64>,
            #[serde(skip_serializing_if = "Option::is_none")]
            length: Option<u64>,
        }
        let req = Req {
            op: "get",
            bucket: &self.bucket,
            key,
            offset: range.and_then(|r| r.offset),
            length: range.and_then(|r| r.length),
        };
        call_required(HostFn::Files, &req, &[])
    }

    pub fn head(&self, key: &str) -> Result<Option<FileObject>> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            bucket: &'a str,
            key: &'a str,
        }
        let req = Req {
            op: "head",
            bucket: &self.bucket,
            key,
        };
        let (obj, _) = call_frame::<_, FileObject>(HostFn::Files, &req, &[])?;
        Ok(obj)
    }

    pub fn list(
        &self,
        prefix: Option<&str>,
        limit: Option<u32>,
        cursor: Option<&str>,
    ) -> Result<FileListPage> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            bucket: &'a str,
            #[serde(skip_serializing_if = "Option::is_none")]
            prefix: Option<&'a str>,
            #[serde(skip_serializing_if = "Option::is_none")]
            limit: Option<u32>,
            #[serde(skip_serializing_if = "Option::is_none")]
            cursor: Option<&'a str>,
        }
        let req = Req {
            op: "list",
            bucket: &self.bucket,
            prefix,
            limit,
            cursor,
        };
        let (page, _) = call_required(HostFn::Files, &req, &[])?;
        Ok(page)
    }

    pub fn delete(&self, key: &str) -> Result<bool> {
        #[derive(Serialize)]
        #[serde(rename_all = "camelCase")]
        struct Req<'a> {
            op: &'static str,
            bucket: &'a str,
            key: &'a str,
        }
        #[derive(Deserialize)]
        struct Res {
            deleted: bool,
        }
        let req = Req {
            op: "delete",
            bucket: &self.bucket,
            key,
        };
        let (res, _): (Res, _) = call_required(HostFn::Files, &req, &[])?;
        Ok(res.deleted)
    }
}
