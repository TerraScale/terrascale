use serde::{Deserialize, Serialize};

use crate::collection::{filter_json, joined, Collection};
use crate::error::{SdkError, SdkResult};
use crate::files::{content_disposition_file_name, DownloadedObject};
use crate::filter::FilterNode;
use crate::handler::{Bytes, ResponseBody};
use crate::models::SortSpec;
use crate::transport::{Call, RequestOptions, JSON_MEDIA_TYPE};

pub const COLLECTION_EXPORT_MAX_LIMIT: u32 = 50_000;
pub const NDJSON_MEDIA_TYPE: &str = "application/x-ndjson";

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum CollectionExportFormat {
    #[default]
    Ndjson,
    Json,
}

impl CollectionExportFormat {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Ndjson => "ndjson",
            Self::Json => "json",
        }
    }

    pub const fn media_type(self) -> &'static str {
        match self {
            Self::Ndjson => NDJSON_MEDIA_TYPE,
            Self::Json => JSON_MEDIA_TYPE,
        }
    }

    pub fn parse(raw: &str) -> Option<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "" | "ndjson" => Some(Self::Ndjson),
            "json" => Some(Self::Json),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct CollectionExportOptions {
    pub format: CollectionExportFormat,
    pub filter: Option<FilterNode>,
    pub sort: Vec<SortSpec>,
    pub select: Vec<String>,
    pub limit: Option<u32>,
    pub request: RequestOptions,
}

#[derive(Debug)]
pub struct DownloadedExport {
    pub collection: String,
    pub format: CollectionExportFormat,
    pub file_name: Option<String>,
    pub object: DownloadedObject,
}

impl DownloadedExport {
    pub fn status(&self) -> u16 {
        self.object.status
    }

    pub fn content_type(&self) -> &str {
        &self.object.content_type
    }

    pub fn file_name(&self) -> Option<&str> {
        self.file_name.as_deref()
    }

    pub async fn bytes(mut self) -> SdkResult<Bytes> {
        self.object.bytes().await
    }

    pub async fn text(mut self) -> SdkResult<String> {
        self.object.text().await
    }

    pub fn into_stream(self) -> Option<ResponseBody> {
        self.object.into_stream()
    }
}

impl<T> Collection<T> {
    pub async fn export(&self, options: CollectionExportOptions) -> SdkResult<DownloadedExport> {
        let format = options.format;
        if let Some(limit) = options.limit {
            if limit == 0 || limit > COLLECTION_EXPORT_MAX_LIMIT {
                return Err(SdkError::validation_error(format!("limit must be between 1 and {COLLECTION_EXPORT_MAX_LIMIT}.")));
            }
        }
        let sort: Vec<String> = options.sort.iter().map(SortSpec::shorthand).collect();
        let call = Call::get(self.path(&["export"])?, Some(&options.request))
            .long_running()
            .query("format", Some(format.as_str().to_owned()))
            .query("where", filter_json(options.filter.as_ref())?)
            .query("sort", joined(&sort))
            .query("select", joined(&options.select))
            .query("limit", options.limit.map(|v| v.to_string()))
            .accept(format.media_type());
        let response = self.transport().stream(call).await?;
        let object = DownloadedObject::from_response(self.name().to_owned(), response);
        let file_name = object.header("content-disposition").and_then(content_disposition_file_name);
        Ok(DownloadedExport { collection: self.name().to_owned(), format, file_name, object })
    }
}
