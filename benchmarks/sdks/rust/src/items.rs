use serde::{Deserialize, Serialize};
use terrascale_sdk::{CollectionMode, CollectionSchema, FieldSpec, SdkError, SdkResult};

use crate::report::BenchError;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Item {
    pub title: String,
    pub category: String,
    pub score: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub active: Option<bool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub views: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tags: Option<Vec<String>>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ItemSummary {
    pub title: String,
    pub score: i64,
}

const WORDS: [&str; 5] = ["alpha", "bravo", "charlie", "delta", "echo"];

impl Item {
    pub fn new(title: impl Into<String>, category: impl Into<String>, score: i64) -> Self {
        Self {
            title: title.into(),
            category: category.into(),
            score,
            active: None,
            views: None,
            tags: None,
        }
    }

    pub fn of(n: i64, categories: i64, category: Option<&str>) -> Self {
        let word = WORDS.get((n % 5) as usize).copied().unwrap_or("alpha");
        Self {
            title: format!("Item {n} {word} benchmark document"),
            category: category.map_or_else(|| format!("cat-{}", n % categories), str::to_string),
            score: n % 100,
            active: Some(n % 2 == 0),
            views: Some((n * 7) % 1000),
            tags: Some(vec![format!("t{}", n % 5), format!("t{}", n % 3)]),
        }
    }
}

pub fn items_schema(name: &str) -> CollectionSchema {
    CollectionSchema::new(name, CollectionMode::Schema)
        .field(
            "title",
            FieldSpec::text()
                .required()
                .length(None, Some(200))
                .searchable(),
        )
        .field("category", FieldSpec::text().required())
        .field(
            "score",
            FieldSpec::whole().required().range(Some(0.0), None),
        )
        .field("active", FieldSpec::boolean())
        .field("views", FieldSpec::whole().range(Some(0.0), None))
        .field("tags", FieldSpec::json())
        .index("by_category", ["category"], false)
        .index("by_score", ["score"], false)
}

pub fn describe(error: &SdkError) -> String {
    match error.status {
        Some(status) => format!("{status} {} {}", error.code, error.message),
        None => format!("{} {}", error.code, error.message),
    }
}

pub trait Must<T> {
    fn must(self, label: &str) -> Result<T, BenchError>;
}

impl<T> Must<T> for SdkResult<T> {
    fn must(self, label: &str) -> Result<T, BenchError> {
        self.map_err(|e| format!("{label}: {}", describe(&e)))
    }
}
