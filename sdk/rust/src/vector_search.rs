use serde::{Deserialize, Serialize};

use crate::error::{SdkError, SdkResult};
use crate::filter::FilterNode;
use crate::transport::RequestOptions;

pub const VECTOR_SEARCH_MAX_LIMIT: u32 = 1000;

#[derive(Debug, Clone, Default)]
pub struct VectorSearchOptions {
    pub filter: Option<FilterNode>,
    pub limit: Option<u32>,
    pub request: RequestOptions,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct VectorSearchRequest {
    pub field: String,
    pub vector: Vec<f64>,
    #[serde(default, rename = "where", skip_serializing_if = "Option::is_none")]
    pub filter: Option<FilterNode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub limit: Option<u32>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct VectorSearchHit {
    pub id: String,
    pub score: f64,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct VectorSearchResponse {
    #[serde(default)]
    pub items: Vec<VectorSearchHit>,
}

impl VectorSearchRequest {
    pub(crate) fn build(field: &str, vector: &[f64], options: Option<&VectorSearchOptions>) -> SdkResult<Self> {
        if field.trim().is_empty() {
            return Err(SdkError::validation_error("field must be a non-empty field name."));
        }
        if vector.is_empty() {
            return Err(SdkError::validation_error("vector must be a non-empty array of numbers."));
        }
        if vector.iter().any(|value| !value.is_finite()) {
            return Err(SdkError::validation_error("vector must contain only finite numbers."));
        }
        let limit = options.and_then(|o| o.limit);
        if let Some(limit) = limit {
            if !(1..=VECTOR_SEARCH_MAX_LIMIT).contains(&limit) {
                return Err(SdkError::validation_error(format!("limit must be an integer between 1 and {VECTOR_SEARCH_MAX_LIMIT}.")));
            }
        }
        Ok(Self { field: field.to_owned(), vector: vector.to_vec(), filter: options.and_then(|o| o.filter.clone()), limit })
    }
}
