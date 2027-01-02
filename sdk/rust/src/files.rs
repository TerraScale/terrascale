use bytes::Bytes;
use reqwest::header::{HeaderMap, HeaderName, IF_MATCH, IF_NONE_MATCH, RANGE};
use reqwest::Method;
use serde_json::json;

use crate::error::{SdkError, SdkResult};
use crate::handler::{Reply, ResponseBody};
use crate::models::{BucketInfo, DeletedResponse, ObjectInfo, Page};
use crate::pagination::PageOptions;
use crate::path::{key_path, scoped_path};
use crate::redact::headers_debug;
use crate::transport::{Call, RequestOptions, Transport};

pub const SHA256_HEADER: &str = "x-terrascale-sha256";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ByteRange {
    From { start: u64, end: Option<u64> },
    Suffix(u64),
}

impl ByteRange {
    pub fn header(&self) -> String {
        match self {
            Self::From { start, end: Some(end) } => format!("bytes={start}-{end}"),
            Self::From { start, end: None } => format!("bytes={start}-"),
            Self::Suffix(length) => format!("bytes=-{length}"),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Disposition {
    Inline,
    Attachment,
}

#[derive(Debug, Clone, Default)]
pub struct PutObjectOptions {
    pub content_type: Option<String>,
    pub if_none_match_any: bool,
    pub if_match: Option<String>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct GetObjectOptions {
    pub if_none_match: Option<String>,
    pub if_match: Option<String>,
    pub range: Option<ByteRange>,
    pub disposition: Option<Disposition>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default)]
pub struct UploadLinkOptions {
    pub expires_in: Option<u32>,
    pub content_type: Option<String>,
    pub max_bytes: Option<u64>,
    pub create_only: bool,
}

#[derive(Debug, Clone, Default)]
pub struct CopyObjectOptions {
    pub source_bucket: Option<String>,
    pub if_match: Option<String>,
    pub create_only: bool,
    pub target_if_match: Option<String>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, PartialEq, Eq, serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FileLink {
    pub url: String,
    pub method: String,
    #[serde(default)]
    pub headers: std::collections::BTreeMap<String, String>,
    pub expires_at: String,
}

#[derive(Debug, Clone, Default)]
pub struct ListObjectsOptions {
    pub limit: Option<u32>,
    pub cursor: Option<String>,
    pub prefix: Option<String>,
    pub request: RequestOptions,
}

#[derive(Clone)]
pub struct ObjectMetadata {
    pub key: String,
    pub status: u16,
    pub not_modified: bool,
    pub content_type: Option<String>,
    pub content_length: Option<u64>,
    pub etag: Option<String>,
    pub last_modified: Option<String>,
    pub sha256: Option<String>,
    pub headers: HeaderMap,
}

pub struct DownloadedObject {
    pub key: String,
    pub status: u16,
    pub not_modified: bool,
    pub partial: bool,
    pub content_type: String,
    pub content_length: Option<u64>,
    pub content_range: Option<String>,
    pub etag: Option<String>,
    pub last_modified: Option<String>,
    pub sha256: Option<String>,
    pub headers: HeaderMap,
    response: Option<Reply>,
}

headers_debug!(ObjectMetadata {
    key, status, not_modified, content_type, content_length, etag, last_modified, sha256
} headers { headers });

headers_debug!(DownloadedObject {
    key, status, not_modified, partial, content_type, content_length, content_range, etag, last_modified, sha256
} headers { headers });

fn header_string(headers: &HeaderMap, name: &str) -> Option<String> {
    headers.get(name).and_then(|v| v.to_str().ok()).map(str::to_owned)
}

fn parse_length(headers: &HeaderMap) -> Option<u64> {
    header_string(headers, "content-length").and_then(|v| v.trim().parse().ok())
}

impl DownloadedObject {
    pub(crate) fn from_response(key: String, response: Reply) -> Self {
        let status = response.status().as_u16();
        let headers = response.headers().clone();
        let not_modified = status == 304;
        Self {
            key,
            status,
            not_modified,
            partial: status == 206,
            content_type: header_string(&headers, "content-type").unwrap_or_else(|| String::from("application/octet-stream")),
            content_length: parse_length(&headers),
            content_range: header_string(&headers, "content-range"),
            etag: header_string(&headers, "etag"),
            last_modified: header_string(&headers, "last-modified"),
            sha256: header_string(&headers, SHA256_HEADER),
            headers,
            response: if not_modified { None } else { Some(response) },
        }
    }

    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers.get(name).and_then(|v| v.to_str().ok())
    }

    pub fn body_used(&self) -> bool {
        self.response.is_none() && !self.not_modified
    }

    pub async fn bytes(&mut self) -> SdkResult<Bytes> {
        match self.response.take() {
            None if self.not_modified => Ok(Bytes::new()),
            None => Err(SdkError::invalid_request("The object body has already been consumed.")),
            Some(response) => response.bytes().await,
        }
    }

    pub async fn text(&mut self) -> SdkResult<String> {
        let bytes = self.bytes().await?;
        String::from_utf8(bytes.to_vec()).map_err(|e| SdkError::parse_error(format!("Object body is not valid UTF-8: {e}")))
    }

    pub fn into_stream(mut self) -> Option<ResponseBody> {
        self.response.take().map(Reply::into_body)
    }
}

pub fn content_disposition_file_name(disposition: &str) -> Option<String> {
    let lower = disposition.to_ascii_lowercase();
    if let Some(index) = lower.find("filename*=") {
        let raw = disposition[index + 10..].split(';').next().unwrap_or("").trim();
        let raw = raw.strip_prefix("UTF-8''").or_else(|| raw.strip_prefix("utf-8''")).unwrap_or(raw);
        let raw = raw.trim_matches('"');
        let decoded = percent_decode(raw).unwrap_or_else(|| raw.to_owned());
        if !decoded.is_empty() {
            return Some(decoded);
        }
    }
    let index = lower.find("filename=")?;
    let raw = disposition[index + 9..].trim_start();
    let value = match raw.strip_prefix('"') {
        Some(quoted) => quoted.split('"').next().unwrap_or(""),
        None => raw.split(';').next().unwrap_or("").trim(),
    };
    if value.is_empty() {
        None
    } else {
        Some(value.to_owned())
    }
}

fn percent_decode(text: &str) -> Option<String> {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        if bytes[index] == b'%' {
            let hex = text.get(index + 1..index + 3)?;
            out.push(u8::from_str_radix(hex, 16).ok()?);
            index += 3;
        } else {
            out.push(bytes[index]);
            index += 1;
        }
    }
    String::from_utf8(out).ok()
}

#[derive(Debug, Clone)]
pub struct Files {
    transport: Transport,
    project_id: Option<String>,
    tenant_id: Option<String>,
}

impl Files {
    pub(crate) fn new(transport: Transport, project_id: Option<String>) -> Self {
        Self {
            transport,
            project_id: project_id.filter(|p| !p.is_empty()),
            tenant_id: None,
        }
    }

    pub fn for_tenant(&self, tenant_id: &str) -> Self {
        Self {
            tenant_id: Some(tenant_id.to_owned()),
            ..self.clone()
        }
    }

    fn buckets_path(&self, rest: &[&str]) -> SdkResult<String> {
        let mut segments = Vec::with_capacity(rest.len() + 3);
        if let Some(id) = self.tenant_id.as_deref() {
            if id.len() != 32 || !id.bytes().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c)) {
                return Err(SdkError::validation_error("tenant_id must be a 32-character tenant id."));
            }
            segments.extend(["tenants", id]);
        }
        segments.push("buckets");
        segments.extend_from_slice(rest);
        scoped_path(self.project_id.as_deref(), &segments)
    }

    fn object_path(&self, bucket: &str, key: &str) -> SdkResult<String> {
        let base = self.buckets_path(&[bucket, "objects"])?;
        let tail = key_path(key)?;
        Ok(format!("{base}/{tail}"))
    }

    pub async fn list_buckets_page(&self, options: Option<&PageOptions>, request: Option<&RequestOptions>) -> SdkResult<Page<BucketInfo>> {
        self.transport.page(Call::get(self.buckets_path(&[])?, request).files().page(options)).await
    }

    pub async fn list_buckets(&self, options: Option<&PageOptions>, request: Option<&RequestOptions>) -> SdkResult<Vec<BucketInfo>> {
        Ok(self.list_buckets_page(options, request).await?.items)
    }

    pub async fn create_bucket(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<BucketInfo> {
        self.transport.json(Call::post(self.buckets_path(&[])?, options).files().json(&json!({ "name": name }))?).await
    }

    pub async fn delete_bucket(&self, name: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(self.buckets_path(&[name])?, options).files()).await
    }

    pub async fn list_objects_page(&self, bucket: &str, options: Option<&ListObjectsOptions>) -> SdkResult<Page<ObjectInfo>> {
        let call = Call::get(self.buckets_path(&[bucket, "objects"])?, options.map(|o| &o.request))
            .files()
            .query("limit", options.and_then(|o| o.limit).map(|l| l.to_string()))
            .query("cursor", options.and_then(|o| o.cursor.clone()).filter(|c| !c.is_empty()))
            .query("prefix", options.and_then(|o| o.prefix.clone()).filter(|p| !p.is_empty()));
        self.transport.page(call).await
    }

    pub async fn list_objects(&self, bucket: &str, options: Option<&ListObjectsOptions>) -> SdkResult<Vec<ObjectInfo>> {
        Ok(self.list_objects_page(bucket, options).await?.items)
    }

    pub async fn put(&self, bucket: &str, key: &str, body: impl Into<reqwest::Body>, options: Option<&PutObjectOptions>) -> SdkResult<ObjectInfo> {
        let content_type = options
            .and_then(|o| o.content_type.clone())
            .unwrap_or_else(|| String::from("application/octet-stream"));
        let if_none_match = if options.is_some_and(|o| o.if_none_match_any) { Some("*") } else { None };
        let call = Call::new(Method::PUT, self.object_path(bucket, key)?, options.map(|o| &o.request))
            .files()
            .idempotent(if_none_match.is_none() && options.is_none_or(|o| o.if_match.is_none()))
            .long_running()
            .raw(body, content_type)
            .header(IF_NONE_MATCH, if_none_match)?
            .header(IF_MATCH, options.and_then(|o| o.if_match.as_deref()))?;
        self.transport.json(call).await
    }

    pub async fn get(&self, bucket: &str, key: &str, options: Option<&GetObjectOptions>) -> SdkResult<DownloadedObject> {
        let disposition = options.and_then(|o| o.disposition).map(|d| match d {
            Disposition::Inline => String::from("inline"),
            Disposition::Attachment => String::from("attachment"),
        });
        let range = options.and_then(|o| o.range).map(|r| r.header());
        let call = Call::get(self.object_path(bucket, key)?, options.map(|o| &o.request))
            .files()
            .long_running()
            .query("disposition", disposition)
            .allow(&[304])
            .header(IF_NONE_MATCH, options.and_then(|o| o.if_none_match.as_deref()))?
            .header(IF_MATCH, options.and_then(|o| o.if_match.as_deref()))?
            .header(RANGE, range.as_deref())?;
        let response = self.transport.stream(call).await?;
        Ok(DownloadedObject::from_response(key.to_owned(), response))
    }

    pub async fn head(&self, bucket: &str, key: &str, if_none_match: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<ObjectMetadata> {
        self.head_when(bucket, key, HeaderName::from_static("if-none-match"), if_none_match, options).await
    }

    pub async fn head_if_match(&self, bucket: &str, key: &str, etag: &str, options: Option<&RequestOptions>) -> SdkResult<ObjectMetadata> {
        self.head_when(bucket, key, IF_MATCH, Some(etag), options).await
    }

    async fn head_when(&self, bucket: &str, key: &str, condition: HeaderName, etag: Option<&str>, options: Option<&RequestOptions>) -> SdkResult<ObjectMetadata> {
        let call = Call::new(Method::HEAD, self.object_path(bucket, key)?, options)
            .files()
            .allow(&[304])
            .header(condition, etag)?;
        let response = self.transport.stream(call).await?;
        let status = response.status().as_u16();
        let headers = response.headers().clone();
        drop(response);
        Ok(ObjectMetadata {
            key: key.to_owned(),
            status,
            not_modified: status == 304,
            content_type: header_string(&headers, "content-type"),
            content_length: parse_length(&headers),
            etag: header_string(&headers, "etag"),
            last_modified: header_string(&headers, "last-modified"),
            sha256: header_string(&headers, SHA256_HEADER),
            headers,
        })
    }

    pub async fn download_link(&self, bucket: &str, key: &str, expires_in: Option<u32>, options: Option<&RequestOptions>) -> SdkResult<FileLink> {
        self.link(bucket, &json!({ "method": "GET", "key": key, "expiresIn": expires_in }), options).await
    }

    pub async fn upload_link(&self, bucket: &str, key: &str, limits: &UploadLinkOptions, options: Option<&RequestOptions>) -> SdkResult<FileLink> {
        let body = json!({
            "method": "PUT",
            "key": key,
            "expiresIn": limits.expires_in,
            "contentType": limits.content_type,
            "maxBytes": limits.max_bytes,
            "createOnly": limits.create_only,
        });
        self.link(bucket, &body, options).await
    }

    async fn link(&self, bucket: &str, body: &serde_json::Value, options: Option<&RequestOptions>) -> SdkResult<FileLink> {
        self.transport.json(Call::post(self.buckets_path(&[bucket, "links"])?, options).files().json(body)?).await
    }

    pub async fn copy(&self, bucket: &str, source_key: &str, key: &str, options: Option<&CopyObjectOptions>) -> SdkResult<ObjectInfo> {
        let body = json!({
            "sourceKey": source_key,
            "key": key,
            "sourceBucket": options.and_then(|o| o.source_bucket.as_deref()),
            "ifMatch": options.and_then(|o| o.if_match.as_deref()),
            "ifNoneMatch": options.is_some_and(|o| o.create_only).then_some("*"),
            "targetIfMatch": options.and_then(|o| o.target_if_match.as_deref()),
        });
        let call = Call::post(self.buckets_path(&[bucket, "copy"])?, options.map(|o| &o.request)).files().long_running().json(&body)?;
        self.transport.json(call).await
    }

    pub async fn delete(&self, bucket: &str, key: &str, options: Option<&RequestOptions>) -> SdkResult<DeletedResponse> {
        self.transport.json(Call::delete(self.object_path(bucket, key)?, options).files()).await
    }
}
